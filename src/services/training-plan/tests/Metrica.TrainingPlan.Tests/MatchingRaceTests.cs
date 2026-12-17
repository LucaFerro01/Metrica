using Metrica.TestInfrastructure;
using static Metrica.TrainingPlan.Tests.ActivityEvents;

namespace Metrica.TrainingPlan.Tests;

/// <summary>
/// Corse tra le scritture del calendario e gli eventi dei consumatori (REQ-043; rinforzo di T18): l'applicazione e la cancellazione di un piano, e i salvataggi, gli aggiornamenti e
/// le rimozioni di attivita', toccano righe diverse ma con finestre di matching (+-3 giorni) SOVRAPPOSTE (voci a un giorno di distanza). Tutto in parallelo sullo stesso utente:
/// nessuno stallo (il lucchetto consultivo ha un ordine fisso: calendario < piano < voci/abbinamenti/fatti), nessun 500 e nessuna eccezione, e lo stato finale e' coerente
/// con le regole (una voce o un fatto ha al piu' un abbinamento in vigore; nessuna voce punta a un piano mancante; nessuna coppia libera e compatibile e' rimasta scoperta).
/// </summary>
[Collection(InfrastructureCollection.Name)]
[Trait("Area", "Concurrency")]
public sealed class MatchingRaceTests(TimescaleFixture db)
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(90);
    private static readonly DateOnly Start = new(2026, 9, 21);

    private static DateTimeOffset At(DateOnly day, int hour = 10) => new(day.Year, day.Month, day.Day, hour, 0, 0, TimeSpan.Zero);

    private static async Task CompleteAsync(params Task[] tasks)
    {
        var all = Task.WhenAll(tasks);
        var finished = await Task.WhenAny(all, Task.Delay(Deadline));
        Assert.True(finished == all, "stallo: le operazioni in parallelo non sono terminate");
        await all;   // propaga eccezioni (anche i deadlock di PostgreSQL, 40P01)
    }

    /// <summary>Un utente con un piano di 4 settimane applicato dal 21 settembre (voci ai giorni 0 e 3 di ogni settimana) e voci manuali nei giorni intermedi, a un giorno di distanza.</summary>
    private async Task<(Guid User, ApiReply Plan, Guid Template)> SeedAsync(TemplateRig rig)
    {
        var user = Guid.NewGuid();
        var template = (await rig.CreateAsync(user, TemplateSamples.Body("Facile", "run", TemplateSamples.MinimalDocument))).Id;
        var plan = await rig.CreatePlanAsync(user, PlanSamples.Body("Piano", "run", PlanSamples.Small(template.ToString(), template.ToString())));
        await rig.ApplyOkAsync(user, plan.Id, Start.ToString("yyyy-MM-dd"), plan.ETag!);
        for (var offset = 1; offset <= 13; offset += 2)
        {
            await CalendarSql.SeedEntryAsync(db, user, Start.AddDays(offset), $"Manuale {offset}");   // 22, 24 (anche del piano), 26 ... a un giorno dalle voci del piano
        }

        return (user, plan, template);
    }

    private async Task AssertConsistentAsync(Guid user)
    {
        // Al piu' un abbinamento in vigore per voce e per fatto (lo garantiscono gli indici: qui si controlla che il dato lo dica).
        Assert.Equal(0L, (long)(await TrainingPlanSql.ScalarAsync(
            db,
            "SELECT count(*) FROM (SELECT calendar_entry_id FROM training_plan.matches WHERE user_id = @u AND state <> 'dissolved' GROUP BY 1 HAVING count(*) > 1) t", ("u", user)))!);
        Assert.Equal(0L, (long)(await TrainingPlanSql.ScalarAsync(
            db,
            "SELECT count(*) FROM (SELECT activity_fact_id FROM training_plan.matches WHERE user_id = @u AND state <> 'dissolved' GROUP BY 1 HAVING count(*) > 1) t", ("u", user)))!);

        // Nessuna voce punta a un piano mancante.
        Assert.Equal(0L, (long)(await TrainingPlanSql.ScalarAsync(
            db,
            "SELECT count(*) FROM training_plan.calendar_entries e WHERE e.user_id = @u AND e.plan_id IS NOT NULL AND NOT EXISTS (SELECT 1 FROM training_plan.plans p WHERE p.id = e.plan_id)", ("u", user)))!);

        // Ogni abbinamento AUTOMATICO e' dello stesso giorno e dello stesso sport, e di un fatto non cancellato.
        Assert.Equal(0L, (long)(await TrainingPlanSql.ScalarAsync(
            db,
            """
            SELECT count(*) FROM training_plan.matches m
            JOIN training_plan.calendar_entries e ON e.id = m.calendar_entry_id
            JOIN training_plan.activity_facts f ON f.id = m.activity_fact_id
            WHERE m.user_id = @u AND m.state = 'automatic' AND (e.day <> f.day OR e.sport <> f.sport OR f.deleted_at IS NOT NULL)
            """, ("u", user)))!);

        // Nessuna coppia libera e compatibile (stesso giorno, stesso sport, 600 s e 1800 m perfetti) e mai dissolta e' rimasta scoperta: il punto fisso del matching.
        var missed = await TrainingPlanSql.ScalarAsync(
            db,
            """
            SELECT count(*) FROM training_plan.calendar_entries e
            JOIN training_plan.activity_facts f ON f.user_id = e.user_id AND f.day = e.day AND f.sport = e.sport AND f.deleted_at IS NULL
            WHERE e.user_id = @u
              AND NOT EXISTS (SELECT 1 FROM training_plan.matches m WHERE m.calendar_entry_id = e.id AND m.state <> 'dissolved')
              AND NOT EXISTS (SELECT 1 FROM training_plan.matches m WHERE m.activity_fact_id = f.id AND m.state <> 'dissolved')
              AND NOT EXISTS (SELECT 1 FROM training_plan.matches m WHERE m.calendar_entry_id = e.id AND m.activity_fact_id = f.id)
            """, ("u", user));
        Assert.Equal(0L, (long)missed!);
    }

    [Fact]
    public async Task ApplyingAPlan_InParallelWithEventsOnOverlappingWindows_NeverDeadlocksOrFails_AndTheFinalStateIsConsistent()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        for (var round = 0; round < 3; round++)
        {
            var (user, plan, _) = await SeedAsync(rig);
            var second = Start.AddDays(1);   // riapplicazione con un'altra data: sostituisce le voci future non abbinate, in finestre che si sovrappongono a quelle degli eventi

            var tasks = new List<Task>();
            for (var offset = 0; offset < 14; offset++)
            {
                var day = Start.AddDays(offset);
                tasks.Add(Task.Run(() => Apply.StoredAsync(db, user, Snapshot($"ext-{day:MMdd}", start: At(day)), T0.AddMinutes(offset))));
            }

            var apply = Task.Run(() => rig.ApplyAsync(user, plan.Id, second.ToString("yyyy-MM-dd"), "\"2\""));
            tasks.Add(apply);
            tasks.Add(Task.Run(() => Apply.UpdatedAsync(db, user, Snapshot("ext-0922", start: At(Start.AddDays(2))), T0.AddHours(3))));   // un fatto cambia giorno
            tasks.Add(Task.Run(() => Apply.RemovedAsync(db, user, "ext-0925", T0.AddHours(3))));
            await CompleteAsync([.. tasks]);

            Assert.True((await apply).Code is 200 or 409, $"apply: {(await apply).Code} {(await apply).Body}");
            await AssertConsistentAsync(user);
        }
    }

    [Fact]
    public async Task DeletingAPlan_InParallelWithEventsOnOverlappingWindows_NeverDeadlocksOrFails_AndTheFinalStateIsConsistent()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        for (var round = 0; round < 3; round++)
        {
            var (user, plan, _) = await SeedAsync(rig);

            var tasks = new List<Task>();
            for (var offset = 0; offset < 14; offset++)
            {
                var day = Start.AddDays(offset);
                tasks.Add(Task.Run(() => Apply.StoredAsync(db, user, Snapshot($"ext-{day:MMdd}", start: At(day)), T0.AddMinutes(offset))));
            }

            var delete = Task.Run(() => rig.DeletePlanAsync(user, plan.Id, "\"2\""));
            tasks.Add(delete);
            tasks.Add(Task.Run(() => Apply.UpdatedAsync(db, user, Snapshot("ext-0923", start: At(Start.AddDays(1))), T0.AddHours(3))));
            await CompleteAsync([.. tasks]);

            Assert.True((await delete).Code is 204 or 409, $"delete: {(await delete).Code} {(await delete).Body}");
            await AssertConsistentAsync(user);
        }
    }

    [Fact]
    public async Task EntryWritesOnAdjacentDays_InParallelWithEvents_NeverDeadlock_AndTheFinalStateIsConsistent()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var created = new List<ApiReply>();
        for (var offset = 0; offset < 6; offset++)
        {
            created.Add(await rig.CreateEntryAsync(user, CalendarSamples.Run(Start.AddDays(offset).ToString("yyyy-MM-dd"), $"Voce {offset}")));
        }

        var tasks = new List<Task>();
        var moves = new List<Task<ApiReply>>();
        for (var offset = 0; offset < 6; offset++)
        {
            var day = Start.AddDays(offset);
            tasks.Add(Task.Run(() => Apply.StoredAsync(db, user, Snapshot($"ext-{day:MMdd}", start: At(day)), T0.AddMinutes(offset))));
        }

        for (var i = 0; i < 6; i += 2)
        {
            var entry = created[i];
            var target = Start.AddDays(i + 1).ToString("yyyy-MM-dd");
            var move = Task.Run(() => rig.MoveAsync(user, entry.Id, CalendarSamples.DayBody(target), entry.ETag));
            moves.Add(move);
            tasks.Add(move);
        }

        await CompleteAsync([.. tasks]);

        Assert.All(moves.Select(m => m.Result), r => Assert.True(r.Code is 200 or 409, $"{r.Code} {r.Body}"));
        await AssertConsistentAsync(user);
    }

    /// <summary>
    /// Due fatti perfetti per la stessa voce, salvati in parallelo: lo stato finale non dipende dall'ordine di arrivo (DEC-013: spareggio stabile) ed e' quello ottenuto in
    /// sequenza, qualunque sia l'ordine (a parita' di punteggio vince l'attivita' che inizia prima: la B e' un minuto dopo). Si ripete per scoprire gli intrecci rari.
    /// </summary>
    [Fact]
    public async Task TwoFactsCompetingForOneEntry_EndInTheSameStateAsInSequence_WhateverTheArrivalOrder()
    {
        string expected;
        {
            var user = Guid.NewGuid();
            await EntrySeed.RunAsync(db, user, Day, "Voce");
            await Apply.StoredAsync(db, user, Snapshot("ext-a", Guid.Parse("00000000-0000-0000-0000-0000000000a1"), start: T0), T0);
            await Apply.StoredAsync(db, user, Snapshot("ext-b", Guid.Parse("00000000-0000-0000-0000-0000000000b1"), start: T0.AddMinutes(1)), T0);
            expected = await MatchData.StateAsync(db, user);
            Assert.Contains("match|Voce|ext-a|automatic", expected, StringComparison.Ordinal);
        }

        for (var round = 0; round < 12; round++)
        {
            var user = Guid.NewGuid();
            await EntrySeed.RunAsync(db, user, Day, "Voce");
            var a = Task.Run(() => Apply.StoredAsync(db, user, Snapshot("ext-a", Guid.Parse("00000000-0000-0000-0000-0000000000a1"), start: T0), T0));
            var b = Task.Run(() => Apply.StoredAsync(db, user, Snapshot("ext-b", Guid.Parse("00000000-0000-0000-0000-0000000000b1"), start: T0.AddMinutes(1)), T0));
            await CompleteAsync(a, b);

            Assert.Equal(expected, await MatchData.StateAsync(db, user));
            Assert.Single(await MatchData.ActiveAsync(db, user));
        }
    }
}
