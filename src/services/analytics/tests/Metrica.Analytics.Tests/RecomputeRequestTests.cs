using Metrica.Analytics.Formulas;
using Metrica.TestInfrastructure;
using static Metrica.Analytics.Tests.ApiData;

namespace Metrica.Analytics.Tests;

/// <summary>
/// Richiesta di ricalcolo (REQ-007, REQ-021; DEC-015; AC-009): ogni aggiunta, correzione o cancellazione di un valore del profilo (salvo
/// l'altezza) e ogni modifica dei limiti delle zone scrive un lavoro in <c>recompute_jobs</c> nella stessa transazione, con l'intervallo di
/// DEC-015. <c>to_date</c> e' l'ULTIMO giorno incluso (il giorno prima del valore successivo); <c>*</c> nei confronti = nessun limite.
/// L'esecuzione dei lavori non e' di questo task.
/// </summary>
[Collection(InfrastructureCollection.Name)]
[Trait("Category", "Profile")]
public sealed class RecomputeRequestTests(TimescaleFixture db, NatsFixture nats)
{
    private static string Interval(JobRow job) => $"{job.Reason} {job.From?.ToString("yyyy-MM-dd") ?? "*"}..{job.To?.ToString("yyyy-MM-dd") ?? "*"}";

    /// <summary>Lavori comparsi dall'ultima chiamata (non ordinati per istante: nei test l'orologio e' fermo).</summary>
    private async Task<IReadOnlyList<string>> NewJobsAsync(Guid user, HashSet<Guid> known)
    {
        var jobs = await JobsAsync(db, user);
        var fresh = jobs.Where(j => !known.Contains(j.Id)).ToList();
        foreach (var job in fresh)
        {
            known.Add(job.Id);
        }

        Assert.All(fresh, j =>
        {
            Assert.Equal("queued", j.State);
            Assert.Equal(0, j.Processed);
            Assert.Equal(AlgorithmInfo.Version, j.AlgorithmVersion);
        });
        return [.. fresh.Select(Interval).Order(StringComparer.Ordinal)];
    }

    public static TheoryData<string, object, bool> Kinds => new()
    {
        { "hr_max", 190, true },
        { "hr_rest", 50, true },
        { "ftp", 250, true },
        { "run_threshold_pace", 3.8, true },
        { "css", 1.1, true },
        { "weight", 70, true },
        { "height", 175, false },
        { "birth_date", "1990-05-17", true },
        { "sex", "male", true },
    };

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task EveryKindButHeight_RequestsARecompute_OnAddReplaceAndDelete(string kind, object value, bool recomputes)
    {
        var user = Guid.NewGuid();
        var known = new HashSet<Guid>();
        await using var rig = await ApiRig.StartAsync(db, nats);
        var expected = recomputes ? new[] { $"profile:{kind} *..*" } : [];

        var created = await rig.PutValueAsync(user, kind, "2026-03-01", value);
        Assert.Equal(201, created.Code);
        Assert.Equal(expected, await NewJobsAsync(user, known));

        // Correzione (stessa data, valore diverso) e cancellazione: stesso intervallo (e' l'unico valore del tipo).
        object other = value switch { double d => d + 0.1, int i => i + 1, "male" => "female", _ => "1991-05-17" };
        Assert.Equal(200, (await rig.PutValueAsync(user, kind, "2026-03-01", other)).Code);
        Assert.Equal(expected, await NewJobsAsync(user, known));
        Assert.Equal(204, (await rig.DeleteAsync(user, $"/profile/values/{created.Json.GetProperty("id").GetGuid()}")).Code);
        Assert.Equal(expected, await NewJobsAsync(user, known));
    }

    [Fact]
    public async Task Insert_InTheMiddle_CoversFromItsDateToTheDayBeforeTheNextValue()
    {
        var (user, known) = (Guid.NewGuid(), new HashSet<Guid>());
        await using var rig = await ApiRig.StartAsync(db, nats);
        await rig.SeedValueAsync(user, "ftp", "2026-03-01", 200);
        await rig.SeedValueAsync(user, "ftp", "2026-07-01", 220);
        await NewJobsAsync(user, known);

        await rig.PutValueAsync(user, "ftp", "2026-05-01", 210);

        Assert.Equal(["profile:ftp 2026-05-01..2026-06-30"], await NewJobsAsync(user, known));
    }

    [Fact]
    public async Task Insert_AtTheHead_CoversFromTheBeginningToTheDayBeforeTheOldFirstValue()
    {
        var (user, known) = (Guid.NewGuid(), new HashSet<Guid>());
        await using var rig = await ApiRig.StartAsync(db, nats);
        await rig.SeedValueAsync(user, "ftp", "2026-03-01", 200);
        await NewJobsAsync(user, known);

        // Il nuovo primo valore si applica anche all'indietro (DEC-015): tutto quello che il vecchio primo valore copriva prima di marzo.
        await rig.PutValueAsync(user, "ftp", "2026-01-01", 190);

        Assert.Equal(["profile:ftp *..2026-02-28"], await NewJobsAsync(user, known));
    }

    [Fact]
    public async Task Insert_AtTheTail_CoversFromItsDateWithoutAnEnd()
    {
        var (user, known) = (Guid.NewGuid(), new HashSet<Guid>());
        await using var rig = await ApiRig.StartAsync(db, nats);
        await rig.SeedValueAsync(user, "ftp", "2026-03-01", 200);
        await NewJobsAsync(user, known);

        await rig.PutValueAsync(user, "ftp", "2026-07-01", 220);

        Assert.Equal(["profile:ftp 2026-07-01..*"], await NewJobsAsync(user, known));
    }

    [Fact]
    public async Task Replace_CoversTheIntervalTheValueAlreadyHad_InTheMiddleAtTheHeadAndAtTheTail()
    {
        var (user, known) = (Guid.NewGuid(), new HashSet<Guid>());
        await using var rig = await ApiRig.StartAsync(db, nats);
        await rig.SeedValueAsync(user, "ftp", "2026-03-01", 200);
        await rig.SeedValueAsync(user, "ftp", "2026-05-01", 210);
        await rig.SeedValueAsync(user, "ftp", "2026-07-01", 220);
        await NewJobsAsync(user, known);

        await rig.PutValueAsync(user, "ftp", "2026-05-01", 215);
        Assert.Equal(["profile:ftp 2026-05-01..2026-06-30"], await NewJobsAsync(user, known));
        await rig.PutValueAsync(user, "ftp", "2026-03-01", 205);
        Assert.Equal(["profile:ftp *..2026-04-30"], await NewJobsAsync(user, known));
        await rig.PutValueAsync(user, "ftp", "2026-07-01", 225);
        Assert.Equal(["profile:ftp 2026-07-01..*"], await NewJobsAsync(user, known));
    }

    [Fact]
    public async Task Delete_CoversTheIntervalTheValueHad_InTheMiddleAtTheHeadAndAtTheTail()
    {
        var (user, known) = (Guid.NewGuid(), new HashSet<Guid>());
        await using var rig = await ApiRig.StartAsync(db, nats);
        var first = await rig.SeedValueAsync(user, "ftp", "2026-03-01", 200);
        var middle = await rig.SeedValueAsync(user, "ftp", "2026-05-01", 210);
        var last = await rig.SeedValueAsync(user, "ftp", "2026-07-01", 220);
        await NewJobsAsync(user, known);

        await rig.DeleteAsync(user, $"/profile/values/{middle}");
        Assert.Equal(["profile:ftp 2026-05-01..2026-06-30"], await NewJobsAsync(user, known));
        await rig.DeleteAsync(user, $"/profile/values/{last}");
        Assert.Equal(["profile:ftp 2026-07-01..*"], await NewJobsAsync(user, known));
        // Resta solo il primo valore: copre tutto.
        await rig.DeleteAsync(user, $"/profile/values/{first}");
        Assert.Equal(["profile:ftp *..*"], await NewJobsAsync(user, known));
    }

    [Fact]
    public async Task DeletingTheFirstOfSeveralValues_CoversFromTheBeginningToTheDayBeforeTheSecond()
    {
        var (user, known) = (Guid.NewGuid(), new HashSet<Guid>());
        await using var rig = await ApiRig.StartAsync(db, nats);
        var first = await rig.SeedValueAsync(user, "weight", "2026-03-01", 70);
        await rig.SeedValueAsync(user, "weight", "2026-05-01", 71);
        await NewJobsAsync(user, known);

        await rig.DeleteAsync(user, $"/profile/values/{first}");

        Assert.Equal(["profile:weight *..2026-04-30"], await NewJobsAsync(user, known));
    }

    [Fact]
    public async Task MovingAValueToAnotherDate_IsADeleteAndAPut_AndTheTwoJobsCoverTheUnionOfTheIntervals()
    {
        var (user, known) = (Guid.NewGuid(), new HashSet<Guid>());
        await using var rig = await ApiRig.StartAsync(db, nats);
        await rig.SeedValueAsync(user, "ftp", "2026-03-01", 200);
        var moving = await rig.SeedValueAsync(user, "ftp", "2026-05-01", 210);
        await rig.SeedValueAsync(user, "ftp", "2026-09-01", 230);
        await NewJobsAsync(user, known);

        // Spostare dal 1 maggio al 1 giugno: via il vecchio (copriva 01-05..31-08), dentro il nuovo (01-06..31-08).
        await rig.DeleteAsync(user, $"/profile/values/{moving}");
        await rig.PutValueAsync(user, "ftp", "2026-06-01", 210);

        Assert.Equal(["profile:ftp 2026-05-01..2026-08-31", "profile:ftp 2026-06-01..2026-08-31"], await NewJobsAsync(user, known));
    }

    [Fact]
    public async Task AnIdenticalPut_AndARejectedOne_RequestNoRecompute()
    {
        var (user, known) = (Guid.NewGuid(), new HashSet<Guid>());
        await using var rig = await ApiRig.StartAsync(db, nats);
        await rig.SeedValueAsync(user, "ftp", "2026-03-01", 200);
        await NewJobsAsync(user, known);

        await rig.PutValueAsync(user, "ftp", "2026-03-01", 200);
        await rig.PutValueAsync(user, "ftp", "2026-03-01", -5);
        await rig.DeleteAsync(user, $"/profile/values/{Guid.NewGuid()}");

        Assert.Empty(await NewJobsAsync(user, known));
    }

    [Fact]
    public async Task EditsOfOtherUsers_NeverCreateJobsForThisUser()
    {
        var (alice, bob) = (Guid.NewGuid(), Guid.NewGuid());
        await using var rig = await ApiRig.StartAsync(db, nats);

        await rig.SeedValueAsync(alice, "ftp", "2026-03-01", 200);

        Assert.Single(await JobsAsync(db, alice));
        Assert.Empty(await JobsAsync(db, bob));
    }

    [Theory]
    [InlineData("hr", new[] { 130.0, 150.0, 160.0, 170.0 })]
    [InlineData("power", new[] { 100.0, 150.0, 180.0, 210.0, 240.0, 300.0 })]
    [InlineData("run_pace", new[] { 330.0, 290.0, 270.0, 250.0 })]
    [InlineData("swim_pace", new[] { 140.0, 120.0, 110.0, 100.0 })]
    public async Task Ac009_ChangingTheZoneLimitsOfAMetric_RequestsARecomputeOfTheWholeHistoryOfThatMetric(string metric, double[] limits)
    {
        var (user, known) = (Guid.NewGuid(), new HashSet<Guid>());
        await using var rig = await ApiRig.StartAsync(db, nats);

        var put = await rig.SendAsync(user, HttpMethod.Put, $"/zones/{metric}", new { limits });

        Assert.Equal(200, put.Code);
        // L'intervallo e' tutto lo storico; gli sport interessati si ricavano dalla metrica (hr: tutti; power: bici; run_pace: corsa; swim_pace: nuoto).
        Assert.Equal([$"zones:{metric} *..*"], await NewJobsAsync(user, known));
        Assert.Equal(limits, await ZoneOverrideAsync(db, user, metric));

        // La stessa richiesta ripetuta non cambia nulla: nessun altro lavoro. Il ripristino dei predefiniti si': cambia i limiti.
        await rig.SendAsync(user, HttpMethod.Put, $"/zones/{metric}", new { limits });
        Assert.Empty(await NewJobsAsync(user, known));
        Assert.Equal(204, (await rig.DeleteAsync(user, $"/zones/{metric}")).Code);
        Assert.Equal([$"zones:{metric} *..*"], await NewJobsAsync(user, known));
        Assert.Null(await ZoneOverrideAsync(db, user, metric));
        Assert.Equal(204, (await rig.DeleteAsync(user, $"/zones/{metric}")).Code);
        Assert.Empty(await NewJobsAsync(user, known));
    }

    [Fact]
    public async Task LoadSettings_NeverRequestARecompute_BecauseTheCurveIsComputedOnRead()
    {
        var (user, known) = (Guid.NewGuid(), new HashSet<Guid>());
        await using var rig = await ApiRig.StartAsync(db, nats);

        var put = await rig.SendAsync(user, HttpMethod.Put, "/load/settings", new { ctlDays = 50, atlDays = 10 });

        Assert.Equal(200, put.Code);
        Assert.Empty(await NewJobsAsync(user, known));
        Assert.Equal(0, await CountAsync(db, "recompute_jobs", user));
    }
}
