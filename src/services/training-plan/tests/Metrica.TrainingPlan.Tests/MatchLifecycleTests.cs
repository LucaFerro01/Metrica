using System.Globalization;
using Metrica.Contracts;
using Metrica.TestInfrastructure;
using Metrica.TrainingPlan.Core;
using static Metrica.TrainingPlan.Tests.ActivityEvents;

namespace Metrica.TrainingPlan.Tests;

/// <summary>
/// Ciclo di vita degli abbinamenti (REQ-024..REQ-027, REQ-039, REQ-043; AC-015, AC-016, AC-022; DEC-020): attivita' rimossa o aggiornata, voce spostata,
/// modificata o cancellata dalle API del calendario (nella stessa transazione), voce generata da un piano, multisport, coppie sciolte, versione della voce
/// a ogni cambio di stato, isolamento tra utenti e concorrenza.
/// </summary>
[Collection(InfrastructureCollection.Name)]
[Trait("Area", "Matching")]
public sealed class MatchLifecycleTests(TimescaleFixture db)
{
    private static string D(DateOnly day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>Corsa di 1200 s e 3600 m.</summary>
    private const string Run1200 = """{"schemaVersion":1,"sport":"run","nodes":[{"type":"step","kind":"work","duration":{"kind":"time","value":1200},"absolute":{"unit":"m/s","min":3.0,"max":3.0}}]}""";

    private static async Task<Guid> ActivityIdAsync(TimescaleFixture db, Guid user, string externalId) =>
        (await MatchData.FactAsync(db, user, externalId))!.ActivityId;

    // ---------- attivita' rimossa o aggiornata ----------

    [Fact]
    public async Task Ac016_WhenTheActivityIsRemoved_TheAutomaticMatchDecays_AndTheEntryIsPlannedAgain()
    {
        var user = Guid.NewGuid();
        var entry = await EntrySeed.RunAsync(db, user, Day);
        await Apply.StoredAsync(db, user, Snapshot("ext-1"), T0.AddSeconds(1));
        Assert.Equal(["Corsa:ext-1:automatic"], await MatchData.ActiveAsync(db, user));
        Assert.Equal(2, await MatchData.VersionAsync(db, entry));

        await Apply.RemovedAsync(db, user, "ext-1", T0.AddSeconds(2));

        Assert.Empty(await MatchData.MatchesAsync(db, user));   // decaduta senza memoria: riproposta se l'attivita' rinasce
        Assert.Equal(3, await MatchData.VersionAsync(db, entry));
        Assert.NotNull((await MatchData.FactAsync(db, user, "ext-1"))!.DeletedAt);
    }

    [Fact]
    public async Task Ac016_AfterTheRemoval_AnotherCandidateOfTheSameDayBecomesTheAutomaticMatch()
    {
        var user = Guid.NewGuid();
        await EntrySeed.RunAsync(db, user, Day);
        await Apply.StoredAsync(db, user, Snapshot("best", moving: 600, start: T0), T0.AddSeconds(1));
        await Apply.StoredAsync(db, user, Snapshot("second", moving: 660, distance: 0, start: T0.AddHours(3)), T0.AddSeconds(2));
        Assert.Equal(["Corsa:best:automatic"], await MatchData.ActiveAsync(db, user));

        await Apply.RemovedAsync(db, user, "best", T0.AddSeconds(3));

        Assert.Equal(["Corsa:second:automatic"], await MatchData.ActiveAsync(db, user));
    }

    [Fact]
    public async Task Ac016_AManualMatchDecaysToo_WhenItsActivityIsRemoved()
    {
        var user = Guid.NewGuid();
        var entry = await EntrySeed.RunAsync(db, user, Day);
        await Apply.StoredAsync(db, user, Snapshot("far", moving: 3000, distance: 9000, start: T0), T0.AddSeconds(1));   // fuori tolleranza: nessun automatico
        Assert.Empty(await MatchData.ActiveAsync(db, user));
        Assert.Equal(MatchOperationStatus.Done, (await ManualOps.ReplaceAsync(db, user, entry, await ActivityIdAsync(db, user, "far"))).Status);
        Assert.Equal(["Corsa:far:manual"], await MatchData.ActiveAsync(db, user));

        await Apply.RemovedAsync(db, user, "far", T0.AddSeconds(2));

        Assert.Empty(await MatchData.ActiveAsync(db, user));
        Assert.Empty(await MatchData.MatchesAsync(db, user));
    }

    [Fact]
    public async Task Ac015_AManualMatchSurvivesTheUpdateOfItsActivity_AndADissolvedPairIsNeverProposedAgain()
    {
        var user = Guid.NewGuid();
        var entry = await EntrySeed.RunAsync(db, user, Day);
        await Apply.StoredAsync(db, user, Snapshot("auto"), T0.AddSeconds(1));
        await Apply.StoredAsync(db, user, Snapshot("other", moving: 3000, distance: 9000, start: T0.AddHours(3)), T0.AddSeconds(2));
        Assert.Equal(["Corsa:auto:automatic"], await MatchData.ActiveAsync(db, user));

        // L'atleta la cambia con un'altra attivita'.
        Assert.Equal(MatchOperationStatus.Done, (await ManualOps.ReplaceAsync(db, user, entry, await ActivityIdAsync(db, user, "other"))).Status);
        var rows = await MatchData.MatchesAsync(db, user);
        Assert.Equal(["Corsa:other:manual"], await MatchData.ActiveAsync(db, user));
        Assert.Equal(MatchReasons.ManualReplaced, rows.Single(m => m.ExternalId == "auto").Reason);

        // ActivityUpdated dell'attivita' manuale (anche con dati lontani) e della vecchia (che sarebbe perfetta): il manuale resta, lo sciolto non e' riproposto.
        await Apply.UpdatedAsync(db, user, Snapshot("other", moving: 4000, distance: 12000, start: T0.AddHours(3)), T0.AddSeconds(3));
        await Apply.UpdatedAsync(db, user, Snapshot("auto"), T0.AddSeconds(4));
        Assert.Equal(["Corsa:other:manual"], await MatchData.ActiveAsync(db, user));

        // Dopo lo scioglimento un ricalcolo non lo ripropone.
        Assert.True((await ManualOps.DissolveAsync(db, user, entry)).Changed);
        await Apply.UpdatedAsync(db, user, Snapshot("other", moving: 600, start: T0.AddHours(3)), T0.AddSeconds(5));
        await Apply.UpdatedAsync(db, user, Snapshot("auto", moving: 610), T0.AddSeconds(6));
        Assert.Empty(await MatchData.ActiveAsync(db, user));
        Assert.Equal(["athlete-dissolved", "manual-replaced"], (await MatchData.MatchesAsync(db, user)).Select(m => m.Reason!).Order().ToArray());
    }

    // ---------- operazioni manuali (T28 le espone) ----------

    [Fact]
    public async Task ManualReplace_OfADissolvedPair_ReusesItsRow()
    {
        var user = Guid.NewGuid();
        var entry = await EntrySeed.RunAsync(db, user, Day);
        await Apply.StoredAsync(db, user, Snapshot("ext-1"), T0.AddSeconds(1));
        var rowId = (await MatchData.MatchesAsync(db, user)).Single().Id;
        await ManualOps.DissolveAsync(db, user, entry);
        Assert.Equal("dissolved", (await MatchData.MatchesAsync(db, user)).Single().State);

        var result = await ManualOps.ReplaceAsync(db, user, entry, await ActivityIdAsync(db, user, "ext-1"));

        Assert.Equal(new MatchOperationResult(MatchOperationStatus.Done, true), result);
        var row = Assert.Single(await MatchData.MatchesAsync(db, user));
        Assert.Equal((rowId, "manual", null), (row.Id, row.State, row.Reason));
        Assert.Equal(1, await MatchData.CountAsync(db, "matches", user));
    }

    [Fact]
    public async Task ManualReplace_WithAnActivityMatchedElsewhere_DissolvesTheOtherEntryMatch_AndBumpsBothVersions()
    {
        var user = Guid.NewGuid();
        var one = Guid.NewGuid();
        var two = Guid.NewGuid();
        await CalendarSql.SeedEntryAsync(db, user, Day, "Prima", "run", TemplateSamples.MinimalDocument, one);
        await CalendarSql.SeedEntryAsync(db, user, Day.AddDays(1), "Seconda", "run", TemplateSamples.MinimalDocument, two);
        await Apply.StoredAsync(db, user, Snapshot("ext-1"), T0.AddSeconds(1));
        Assert.Equal(["Prima:ext-1:automatic"], await MatchData.ActiveAsync(db, user));
        var versions = (await MatchData.VersionAsync(db, one), await MatchData.VersionAsync(db, two));

        var result = await ManualOps.ReplaceAsync(db, user, two, await ActivityIdAsync(db, user, "ext-1"));   // il giorno dopo: entro +-3 giorni

        Assert.Equal(new MatchOperationResult(MatchOperationStatus.Done, true), result);
        Assert.Equal(["Seconda:ext-1:manual"], await MatchData.ActiveAsync(db, user));
        Assert.Equal(MatchReasons.ActivityReassigned, (await MatchData.MatchesAsync(db, user)).Single(m => m.EntryTitle == "Prima").Reason);
        Assert.Equal((versions.Item1 + 1, versions.Item2 + 1), (await MatchData.VersionAsync(db, one), await MatchData.VersionAsync(db, two)));
    }

    [Theory]
    [InlineData(3, true)]
    [InlineData(4, false)]
    public async Task ManualReplace_AcceptsAnActivityWithinThreeDays_AndRefusesOneBeyond(int daysApart, bool accepted)
    {
        var expected = accepted ? MatchOperationStatus.Done : MatchOperationStatus.NotCandidate;
        var user = Guid.NewGuid();
        var entry = await EntrySeed.RunAsync(db, user, Day);
        await Apply.StoredAsync(db, user, Snapshot("ext-1", start: T0.AddDays(daysApart)), T0.AddSeconds(1));

        var result = await ManualOps.ReplaceAsync(db, user, entry, await ActivityIdAsync(db, user, "ext-1"));

        Assert.Equal(expected, result.Status);
        Assert.Equal(expected == MatchOperationStatus.Done ? 1 : 0, (await MatchData.ActiveAsync(db, user)).Count);
    }

    [Fact]
    public async Task ManualReplace_RefusesAnotherSport_AMultisportEntry_AndUnknownEntriesOrActivities()
    {
        var user = Guid.NewGuid();
        var run = await EntrySeed.RunAsync(db, user, Day);
        var multi = await EntrySeed.MultisportAsync(db, user, Day);
        await Apply.StoredAsync(db, user, Snapshot("ride-1", sport: Sport.Ride), T0.AddSeconds(1));
        await Apply.StoredAsync(db, user, Snapshot("run-1", start: T0.AddHours(1)), T0.AddSeconds(2));

        Assert.Equal(MatchOperationStatus.NotCandidate, (await ManualOps.ReplaceAsync(db, user, run, await ActivityIdAsync(db, user, "ride-1"))).Status);
        Assert.Equal(MatchOperationStatus.NotCandidate, (await ManualOps.ReplaceAsync(db, user, multi, await ActivityIdAsync(db, user, "run-1"))).Status);
        Assert.Equal(MatchOperationStatus.EntryNotFound, (await ManualOps.ReplaceAsync(db, user, Guid.NewGuid(), await ActivityIdAsync(db, user, "run-1"))).Status);
        Assert.Equal(MatchOperationStatus.ActivityNotFound, (await ManualOps.ReplaceAsync(db, user, run, Guid.NewGuid())).Status);
        Assert.DoesNotContain("manual", await MatchData.ActiveAsync(db, user));
    }

    [Fact]
    public async Task Confirm_TurnsTheAutomaticMatchIntoAManualOne_AndAnythingElseIsANoOp()
    {
        var user = Guid.NewGuid();
        var entry = await EntrySeed.RunAsync(db, user, Day);
        await Apply.StoredAsync(db, user, Snapshot("ext-1"), T0.AddSeconds(1));
        var activity = await ActivityIdAsync(db, user, "ext-1");
        var version = await MatchData.VersionAsync(db, entry);

        Assert.Equal(new MatchOperationResult(MatchOperationStatus.Done, true), await ManualOps.ConfirmAsync(db, user, entry, activity));
        Assert.Equal(["Corsa:ext-1:manual"], await MatchData.ActiveAsync(db, user));
        Assert.Equal(version + 1, await MatchData.VersionAsync(db, entry));

        Assert.Equal(new MatchOperationResult(MatchOperationStatus.Done, false), await ManualOps.ConfirmAsync(db, user, entry, activity));   // gia' manuale
        Assert.Equal(version + 1, await MatchData.VersionAsync(db, entry));
    }

    [Fact]
    public async Task Dissolve_OfAnEntryWithoutAMatch_ChangesNothing_AndAnUnknownEntryIsNotFound()
    {
        var user = Guid.NewGuid();
        var entry = await EntrySeed.RunAsync(db, user, Day);

        Assert.Equal(new MatchOperationResult(MatchOperationStatus.Done, false), await ManualOps.DissolveAsync(db, user, entry));
        Assert.Equal(MatchOperationStatus.EntryNotFound, (await ManualOps.DissolveAsync(db, user, Guid.NewGuid())).Status);
        Assert.Equal(1, await MatchData.VersionAsync(db, entry));
    }

    // ---------- versione della voce ----------

    [Fact]
    public async Task TheEntryVersion_GrowsOncePerMatchStateChange_AndNotOtherwise()
    {
        var user = Guid.NewGuid();
        var entry = await EntrySeed.RunAsync(db, user, Day);
        Assert.Equal(1, await MatchData.VersionAsync(db, entry));

        await Apply.StoredAsync(db, user, Snapshot("ext-1", moving: 600), T0.AddSeconds(1));                       // creato
        Assert.Equal(2, await MatchData.VersionAsync(db, entry));
        await Apply.UpdatedAsync(db, user, Snapshot("ext-1", moving: 610), T0.AddSeconds(2));                      // stesso stato
        Assert.Equal(2, await MatchData.VersionAsync(db, entry));
        await Apply.UpdatedAsync(db, user, Snapshot("ext-1", moving: 3000, distance: 9000), T0.AddSeconds(3));    // tolto
        Assert.Equal(3, await MatchData.VersionAsync(db, entry));
        await Apply.UpdatedAsync(db, user, Snapshot("ext-1", moving: 600), T0.AddSeconds(4));                      // di nuovo creato
        Assert.Equal(4, await MatchData.VersionAsync(db, entry));
        await Apply.StoredAsync(db, user, Snapshot("ext-1", moving: 600), T0.AddSeconds(4));                       // duplicato: ignorato
        Assert.Equal(4, await MatchData.VersionAsync(db, entry));
        await Apply.RemovedAsync(db, user, "ext-1", T0.AddSeconds(5));                                             // decaduto
        Assert.Equal(5, await MatchData.VersionAsync(db, entry));
    }

    // ---------- modifiche del calendario: stessa transazione, versione finale ----------

    [Fact]
    public async Task CreatingAnEntry_WhenAMatchingActivityExists_MatchesIt_AndTheResponseCarriesTheFinalVersion()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        await Apply.StoredAsync(db, user, Snapshot("ext-1"), T0.AddSeconds(1));

        var created = await rig.CreateEntryAsync(user, CalendarSamples.Run(D(Day), "Corsa"));

        Assert.Equal("\"2\"", created.ETag);   // creata (1) e abbinata (2) nella stessa transazione
        Assert.Equal(2, created.Json.GetProperty("version").GetInt32());
        Assert.Equal(["Corsa:ext-1:automatic"], await MatchData.ActiveAsync(db, user));
        Assert.Equal(created.ETag, (await rig.GetEntryAsync(user, created.Id)).ETag);
        var calendar = await rig.CalendarAsync(user, D(Day), D(Day));
        Assert.Equal("matched", calendar.Entry(created.Id).GetProperty("state").GetString());
        Assert.Equal(2, calendar.Entry(created.Id).GetProperty("version").GetInt32());
    }

    [Fact]
    public async Task EditingAnEntry_OutOfTheToleranceOfItsActivity_RemovesTheMatch_AndTheResponseCarriesTheFinalVersion()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        await Apply.StoredAsync(db, user, Snapshot("ext-1"), T0.AddSeconds(1));
        var created = await rig.CreateEntryAsync(user, CalendarSamples.Run(D(Day)));
        Assert.Equal("\"2\"", created.ETag);

        // 1200 s e 3600 m: fuori dal +-30% di 600 s e 1800 m. La modifica sale di uno, l'abbinamento tolto di un altro.
        var replaced = await rig.PutEntryAsync(user, created.Id, CalendarSamples.Replace("Lunga", "run", Run1200), created.ETag);

        Assert.Equal(200, replaced.Code);
        Assert.Equal("\"4\"", replaced.ETag);
        Assert.Empty(await MatchData.ActiveAsync(db, user));
        Assert.Equal(4, await MatchData.VersionAsync(db, created.Id));
        Assert.Equal(replaced.ETag, (await rig.GetEntryAsync(user, created.Id)).ETag);
        Assert.Equal(200, (await rig.PutEntryAsync(user, created.Id, CalendarSamples.Replace("Di nuovo", "run", TemplateSamples.MinimalDocument), replaced.ETag)).Code);   // l'ETag finale e' valido
        Assert.Equal(["Di nuovo:ext-1:automatic"], await MatchData.ActiveAsync(db, user));
    }

    [Fact]
    public async Task MovingAnEntry_BeyondThreeDays_DissolvesItsManualMatch_WithTheReason_AndWithinThreeDaysKeepsIt()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var entry = (await rig.CreateEntryAsync(user, CalendarSamples.Run(D(Day), "Corsa")));
        await Apply.StoredAsync(db, user, Snapshot("far", moving: 3000, distance: 9000), T0.AddSeconds(1));   // fuori tolleranza: solo a mano
        Assert.Equal(MatchOperationStatus.Done, (await ManualOps.ReplaceAsync(db, user, entry.Id, await ActivityIdAsync(db, user, "far"))).Status);
        var etag = (await rig.GetEntryAsync(user, entry.Id)).ETag;

        // +3 giorni: l'attivita' e' ancora entro la finestra: il manuale resta.
        var near = await rig.MoveAsync(user, entry.Id, CalendarSamples.DayBody(D(Day.AddDays(3))), etag);
        Assert.Equal(200, near.Code);
        Assert.Equal(["Corsa:far:manual"], await MatchData.ActiveAsync(db, user));
        Assert.Equal(near.ETag, (await rig.GetEntryAsync(user, entry.Id)).ETag);

        // +4 giorni: oltre la finestra: sciolto con il motivo.
        var beyond = await rig.MoveAsync(user, entry.Id, CalendarSamples.DayBody(D(Day.AddDays(4))), near.ETag);
        Assert.Equal(200, beyond.Code);
        Assert.Empty(await MatchData.ActiveAsync(db, user));
        var row = Assert.Single(await MatchData.MatchesAsync(db, user));
        Assert.Equal(("dissolved", MatchReasons.EntryMoved), (row.State, row.Reason));
        Assert.Equal(beyond.ETag, (await rig.GetEntryAsync(user, entry.Id)).ETag);

        // Lo sciolto non e' riproposto nemmeno riportando la voce nel suo giorno.
        var back = await rig.MoveAsync(user, entry.Id, CalendarSamples.DayBody(D(Day)), beyond.ETag);
        Assert.Equal(200, back.Code);
        Assert.Empty(await MatchData.ActiveAsync(db, user));
    }

    [Fact]
    public async Task ChangingTheSportOfAnEntry_DissolvesItsManualMatch_WithSportChanged()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var entry = await rig.CreateEntryAsync(user, CalendarSamples.Run(D(Day), "Corsa"));
        await Apply.StoredAsync(db, user, Snapshot("far", moving: 3000, distance: 9000), T0.AddSeconds(1));
        await ManualOps.ReplaceAsync(db, user, entry.Id, await ActivityIdAsync(db, user, "far"));
        var etag = (await rig.GetEntryAsync(user, entry.Id)).ETag;

        var replaced = await rig.PutEntryAsync(user, entry.Id, CalendarSamples.Replace("Bici", "ride", TemplateSamples.RideDocument), etag);

        Assert.Equal(200, replaced.Code);
        var row = Assert.Single(await MatchData.MatchesAsync(db, user));
        Assert.Equal(("dissolved", MatchReasons.SportChanged), (row.State, row.Reason));
    }

    [Fact]
    public async Task MovingAnEntry_ReevaluatesTheAutomaticMatch_InBothDays()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var first = await rig.CreateEntryAsync(user, CalendarSamples.Run(D(Day), "Prima"));
        var second = await rig.CreateEntryAsync(user, CalendarSamples.Run(D(Day), "Seconda"));
        await Apply.StoredAsync(db, user, Snapshot("ext-1"), T0.AddSeconds(1));
        var matched = (await MatchData.MatchesAsync(db, user)).Single();   // una delle due voci, per id
        var (winner, loser) = matched.EntryTitle == "Prima" ? (first, second) : (second, first);

        // Il vincitore si sposta altrove: l'attivita' e' libera e va all'altra voce dello stesso giorno (giorno vecchio ricalcolato).
        var moved = await rig.MoveAsync(user, winner.Id, CalendarSamples.DayBody(D(Day.AddDays(10))), (await rig.GetEntryAsync(user, winner.Id)).ETag);

        Assert.Equal(200, moved.Code);
        var active = Assert.Single(await MatchData.MatchesAsync(db, user));
        Assert.Equal((loser.Id, "automatic"), (active.EntryId, active.State));
        Assert.Equal("matched", (await rig.CalendarAsync(user, D(Day), D(Day))).Entry(loser.Id).GetProperty("state").GetString());
    }

    [Fact]
    public async Task DeletingAnEntry_FreesItsActivity_ForAnotherEntryOfTheSameDay()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var first = await rig.CreateEntryAsync(user, CalendarSamples.Run(D(Day), "Prima"));
        var second = await rig.CreateEntryAsync(user, CalendarSamples.NewEntry(D(Day), "Seconda", "run", """{"schemaVersion":1,"sport":"run","nodes":[{"type":"step","kind":"work","duration":{"kind":"time","value":700},"absolute":{"unit":"m/s","min":3.0,"max":3.0}}]}"""));
        await Apply.StoredAsync(db, user, Snapshot("ext-1"), T0.AddSeconds(1));
        Assert.Equal(["Prima:ext-1:automatic"], await MatchData.ActiveAsync(db, user));   // 600 s: Prima ha scarto 0, Seconda 14%
        var secondVersion = await MatchData.VersionAsync(db, second.Id);

        var deleted = await rig.DeleteEntryAsync(user, first.Id, (await rig.GetEntryAsync(user, first.Id)).ETag);

        Assert.Equal(204, deleted.Code);
        Assert.Equal(["Seconda:ext-1:automatic"], await MatchData.ActiveAsync(db, user));
        Assert.Equal(secondVersion + 1, await MatchData.VersionAsync(db, second.Id));
    }

    [Fact]
    public async Task ACopyOfAMatchedEntry_StartsUnmatched_ButMatchesAFreeActivityOfItsDay()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var entry = await rig.CreateEntryAsync(user, CalendarSamples.Run(D(Day), "Corsa"));
        await Apply.StoredAsync(db, user, Snapshot("ext-1"), T0.AddSeconds(1));
        await Apply.StoredAsync(db, user, Snapshot("ext-2", start: T0.AddDays(1)), T0.AddSeconds(2));

        var copy = await rig.CopyAsync(user, entry.Id, CalendarSamples.DayBody(D(Day.AddDays(1))), (await rig.GetEntryAsync(user, entry.Id)).ETag);

        Assert.Equal(201, copy.Code);
        Assert.Equal(["Corsa:ext-1:automatic", "Corsa:ext-2:automatic"], await MatchData.ActiveAsync(db, user));
        Assert.Equal("\"2\"", copy.ETag);
    }

    // ---------- piani ----------

    [Fact]
    public async Task APlanApply_GeneratesEntriesThroughTheSameHook_AndMatchesThemWithExistingActivities()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var easy = await rig.RunTemplateAsync(user, "Facile");
        var plan = await rig.CreatePlanAsync(user, PlanSamples.Body("Piano", "run", PlanSamples.Small(easy.ToString(), easy.ToString())));
        // Corsa del lunedi' del primo giorno del piano (2026-09-14), gia' nota prima dell'applicazione.
        var monday = new DateOnly(2026, 9, 14);
        await Apply.StoredAsync(db, user, Snapshot("ext-1", start: new DateTimeOffset(monday.ToDateTime(new TimeOnly(7, 0)), TimeSpan.Zero)), T0.AddSeconds(1));

        var applied = await rig.ApplyAsync(user, plan.Id, D(monday), plan.ETag);

        Assert.Equal(200, applied.Code);
        var entries = await PlanSql.EntriesAsync(db, user);
        Assert.Equal(8, entries.Count);
        var matches = await MatchData.MatchesAsync(db, user);
        var match = Assert.Single(matches);
        Assert.Equal(("automatic", "ext-1"), (match.State, match.ExternalId));
        Assert.Equal(2, await MatchData.VersionAsync(db, match.EntryId));
        Assert.Equal(7, entries.Count(e => e.Version == 1));
        Assert.Equal(monday, (await PlanSql.EntryIdsByDayAsync(db, user)).Where(p => p.Value == match.EntryId).Select(p => DateOnly.Parse(p.Key)).Single());
    }

    [Fact]
    public async Task APlanApply_ThenAnActivityEvent_MatchesAGeneratedEntry()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var easy = await rig.RunTemplateAsync(user, "Facile");
        var plan = await rig.CreatePlanAsync(user, PlanSamples.Body("Piano", "run", PlanSamples.Small(easy.ToString(), easy.ToString())));
        await rig.ApplyOkAsync(user, plan.Id, "2026-09-14", plan.ETag!);

        await Apply.StoredAsync(db, user, Snapshot("ext-1", start: new DateTimeOffset(2026, 9, 17, 6, 0, 0, TimeSpan.Zero)), T0.AddSeconds(1));

        var match = Assert.Single(await MatchData.MatchesAsync(db, user));
        Assert.Equal("automatic", match.State);
        var calendar = await rig.CalendarAsync(user, "2026-09-14", "2026-09-20");
        Assert.Equal("matched", calendar.Entry(match.EntryId).GetProperty("state").GetString());
    }

    // ---------- multisport ----------

    [Fact]
    public async Task AMultisportEntry_IsNeverMatched_AndTheCalendarDeclaresItNotMatchableWithTheReason()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var entry = await EntrySeed.MultisportAsync(db, user, Day);

        foreach (var sport in new[] { Sport.Run, Sport.Ride, Sport.Swim })
        {
            await Apply.StoredAsync(db, user, Snapshot($"a-{sport}", sport: sport, moving: 3600, distance: 20000), T0.AddSeconds(1));
        }

        Assert.Empty(await MatchData.MatchesAsync(db, user));
        var item = (await rig.CalendarAsync(user, D(Day), D(Day))).Entry(entry);
        Assert.Equal("notMatchable", item.GetProperty("state").GetString());
        Assert.Equal("multisport", item.GetProperty("notMatchableReason").GetString());
    }

    // ---------- lettura del calendario ----------

    [Fact]
    public async Task TheCalendarRead_ShowsMatchedAndMissedCorrectly_AfterEachEvent()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var entry = await EntrySeed.RunAsync(db, user, Day);

        async Task<string> StateNow() => (await rig.CalendarAsync(user, D(Day), D(Day))).Entry(entry).GetProperty("state").GetString()!;

        Assert.Equal("missed", await StateNow());   // giorno passato senza abbinamento
        await Apply.StoredAsync(db, user, Snapshot("ext-1"), T0.AddSeconds(1));
        Assert.Equal("matched", await StateNow());
        var item = (await rig.CalendarAsync(user, D(Day), D(Day))).Entry(entry);
        Assert.Equal((await MatchData.FactAsync(db, user, "ext-1"))!.ActivityId, item.GetProperty("match").GetProperty("activityId").GetGuid());
        await Apply.RemovedAsync(db, user, "ext-1", T0.AddSeconds(2));
        Assert.Equal("missed", await StateNow());
    }

    [Fact]
    public async Task AMatchOnATombstonedActivity_IsNeverShownAsMatched()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var entry = await EntrySeed.RunAsync(db, user, Day);
        var (factId, _) = await CalendarSql.SeedFactAsync(db, user, Day);
        await CalendarSql.SeedMatchAsync(db, user, entry, factId, "automatic", 1);
        Assert.Equal("matched", (await rig.CalendarAsync(user, D(Day), D(Day))).Entry(entry).GetProperty("state").GetString());

        await TrainingPlanSql.ExecuteAsync(db, "UPDATE training_plan.activity_facts SET deleted_at = now() WHERE id = @f", ("f", factId));

        Assert.Equal("missed", (await rig.CalendarAsync(user, D(Day), D(Day))).Entry(entry).GetProperty("state").GetString());
    }

    [Fact]
    public async Task AStaleMatchOnATombstonedActivity_IsClearedByTheNextRecalculationOfItsDays()
    {
        var user = Guid.NewGuid();
        var entry = await EntrySeed.RunAsync(db, user, Day);
        var (factId, _) = await CalendarSql.SeedFactAsync(db, user, Day);
        await CalendarSql.SeedMatchAsync(db, user, entry, factId, "automatic", 1);
        await TrainingPlanSql.ExecuteAsync(db, "UPDATE training_plan.activity_facts SET deleted_at = now() WHERE id = @f", ("f", factId));

        await Apply.StoredAsync(db, user, Snapshot("other", moving: 3000, distance: 9000), T0.AddSeconds(1));   // un evento qualunque del giorno ricalcola

        Assert.Equal(0, await MatchData.CountAsync(db, "matches", user));
    }

    // ---------- isolamento ----------

    [Fact]
    public async Task AnActivityOfAnotherUser_IsNeverMatchedToMyEntry_NorCanTheManualApiLinkThem()
    {
        var alice = Guid.NewGuid();
        var bob = Guid.NewGuid();
        var aliceEntry = await EntrySeed.RunAsync(db, alice, Day, "Alice");
        var bobEntry = await EntrySeed.RunAsync(db, bob, Day, "Bob");

        await Apply.StoredAsync(db, bob, Snapshot("bob-run"), T0.AddSeconds(1));
        await Apply.StoredAsync(db, alice, Snapshot("alice-run", moving: 3000, distance: 9000), T0.AddSeconds(2));

        Assert.Equal(["Bob:bob-run:automatic"], await MatchData.ActiveAsync(db, bob));
        Assert.Empty(await MatchData.ActiveAsync(db, alice));
        var bobActivity = await ActivityIdAsync(db, bob, "bob-run");
        Assert.Equal(MatchOperationStatus.ActivityNotFound, (await ManualOps.ReplaceAsync(db, alice, aliceEntry, bobActivity)).Status);
        Assert.Equal(MatchOperationStatus.EntryNotFound, (await ManualOps.ReplaceAsync(db, bob, aliceEntry, bobActivity)).Status);
        Assert.Equal(MatchOperationStatus.EntryNotFound, (await ManualOps.DissolveAsync(db, alice, bobEntry)).Status);
        Assert.Equal(MatchOperationStatus.EntryNotFound, (await ManualOps.ConfirmAsync(db, alice, bobEntry, bobActivity)).Status);

        // Nulla e' cambiato per nessuno dei due.
        Assert.Equal(["Bob:bob-run:automatic"], await MatchData.ActiveAsync(db, bob));
        Assert.Empty(await MatchData.ActiveAsync(db, alice));
        Assert.Equal(1, await MatchData.CountAsync(db, "matches", bob));
        Assert.Equal(0, await MatchData.CountAsync(db, "matches", alice));
    }

    [Fact]
    public async Task EveryMatchLinksAnEntryAndAFactOfTheSameUser()
    {
        var users = new[] { Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() };
        foreach (var user in users)
        {
            await EntrySeed.RunAsync(db, user, Day);
            await Apply.StoredAsync(db, user, Snapshot("shared-key"), T0.AddSeconds(1));
        }

        var mismatched = (long)(await TrainingPlanSql.ScalarAsync(
            db,
            """
            SELECT count(*) FROM training_plan.matches m
            JOIN training_plan.calendar_entries e ON e.id = m.calendar_entry_id
            JOIN training_plan.activity_facts f ON f.id = m.activity_fact_id
            WHERE m.user_id = ANY(@us) AND (e.user_id <> m.user_id OR f.user_id <> m.user_id)
            """,
            ("us", users)))!;
        Assert.Equal(0, mismatched);
        foreach (var user in users)
        {
            Assert.Single(await MatchData.ActiveAsync(db, user));
        }
    }

    // ---------- concorrenza ----------

    [Fact]
    public async Task ManyEventsOfTheSameUserAndSource_RacingTogether_ConvergeToTheSequentialState()
    {
        var user = Guid.NewGuid();
        var sequential = Guid.NewGuid();
        for (var i = 0; i < 6; i++)
        {
            await EntrySeed.RunAsync(db, user, Day.AddDays(i), $"Corsa {i}");
            await EntrySeed.RunAsync(db, sequential, Day.AddDays(i), $"Corsa {i}");
        }

        AppliedEvent[] Events(Guid u) =>
        [
            .. Enumerable.Range(0, 6).Select(i => (AppliedEvent)new AppliedEvent.Stored(Stored(u, Snapshot($"ext-{i}", start: T0.AddDays(i)), T0.AddSeconds(1)))),
            .. Enumerable.Range(0, 6).Select(i => (AppliedEvent)new AppliedEvent.Updated(Updated(u, Snapshot($"ext-{i}", moving: 610, start: T0.AddDays(i)), T0.AddSeconds(2)))),
            new AppliedEvent.Removed(Removed(u, "ext-5", T0.AddSeconds(3))),
        ];

        await Apply.AllAsync(db, Events(sequential));
        var expected = await MatchData.ActiveAsync(db, sequential);
        Assert.Equal(5, expected.Count);

        // Gli stessi eventi, tutti insieme: stessa fonte e stesso utente (blocco di (utente, fonte)) e, tra fonti diverse, il blocco del calendario.
        var racing = Events(user);
        await Task.WhenAll(racing.Select(e => Apply.InTransactionAsync(db, e)));

        Assert.Equal(expected, await MatchData.ActiveAsync(db, user));
        Assert.Equal(await MatchData.ActiveAsync(db, sequential), await MatchData.ActiveAsync(db, user));
    }

    [Fact]
    public async Task EventsOfDifferentSourcesOfTheSameUser_RacingTogether_DoNotDeadlock_AndAllMatch()
    {
        var user = Guid.NewGuid();
        for (var i = 0; i < 8; i++)
        {
            await EntrySeed.RunAsync(db, user, Day.AddDays(i * 7), $"Corsa {i}");
        }

        var events = Enumerable.Range(0, 8).Select(i => (AppliedEvent)new AppliedEvent.Stored(
            Stored(user, Snapshot($"ext-{i}", source: $"src{i % 4}", start: T0.AddDays(i * 7)), T0.AddSeconds(1))));
        await Task.WhenAll(events.Select(e => Apply.InTransactionAsync(db, e))).WaitAsync(TimeSpan.FromSeconds(60));

        Assert.Equal(8, (await MatchData.ActiveAsync(db, user)).Count);
    }

    [Fact]
    public async Task CalendarWrites_RacingWithEvents_LeaveEveryEntryMatchedWithItsActivity()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var days = Enumerable.Range(0, 6).Select(i => Day.AddDays(i * 10)).ToArray();

        var tasks = new List<Task>();
        for (var i = 0; i < days.Length; i++)
        {
            var index = i;
            tasks.Add(rig.CreateEntryAsync(user, CalendarSamples.Run(D(days[index]), $"Corsa {index}")));
            tasks.Add(Apply.StoredAsync(db, user, Snapshot($"ext-{index}", start: new DateTimeOffset(days[index].ToDateTime(new TimeOnly(10, 0)), TimeSpan.Zero)), T0.AddSeconds(1)));
        }

        await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(90));

        var active = await MatchData.ActiveAsync(db, user);
        Assert.Equal(6, active.Count);
        for (var i = 0; i < days.Length; i++)
        {
            Assert.Contains($"Corsa {i}:ext-{i}:automatic", active);
        }

        // Ogni voce ha la versione finale coerente con il suo unico abbinamento: creata (1) + abbinata (2), qualunque sia stato l'ordine.
        var versions = (await TrainingPlanSql.ScalarAsync(db, "SELECT string_agg(version::text, ',' ORDER BY version) FROM training_plan.calendar_entries WHERE user_id = @u", ("u", user)))!.ToString();
        Assert.Equal("2,2,2,2,2,2", versions);
    }

}
