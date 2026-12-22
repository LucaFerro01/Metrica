using System.Text.Json;
using Metrica.TestInfrastructure;

namespace Metrica.TrainingPlan.Tests;

/// <summary>
/// Applicazione di un piano al calendario (REQ-012, REQ-019, REQ-039, REQ-042, REQ-043; AC-012, AC-022, AC-023): prima applicazione, riapplicazione
/// (solo le voci future, non abbinate e non modificate a mano), data di inizio e versione del piano, template dell'utente, tutto o niente, limite di 5000 voci e
/// concorrenza. "Oggi" del rig e' il 2026-09-15 (martedi').
/// </summary>
[Collection(InfrastructureCollection.Name)]
[Trait("Area", "Plans")]
public sealed class PlanApplyTests(TimescaleFixture db)
{
    private const string Monday = "2026-09-14";   // il giorno prima di oggi

    private sealed record Setup(TemplateRig Rig, Guid User, Guid Easy, Guid Intervals, ApiReply Plan);

    /// <summary>Un utente con due template (corsa facile e ripetute) e un piano di 4 settimane (base 2, sviluppo 2) con i due allenamenti ai giorni 0 e 3 di ogni settimana.</summary>
    private async Task<Setup> StartAsync(TemplateRig rig, Func<Guid, Guid, string>? document = null)
    {
        var user = Guid.NewGuid();
        var easy = (await rig.CreateAsync(user, TemplateSamples.Body("Facile", "run", TemplateSamples.MinimalDocument))).Id;
        var intervals = (await rig.CreateAsync(user, TemplateSamples.Body("Ripetute", "run", TemplateSamples.Ac001Document))).Id;
        var plan = await rig.CreatePlanAsync(user, PlanSamples.Body("Piano", "run", document?.Invoke(easy, intervals) ?? PlanSamples.Small(easy.ToString(), intervals.ToString())));
        return new Setup(rig, user, easy, intervals, plan);
    }

    private static readonly string[] FirstDays = ["2026-09-14", "2026-09-17", "2026-09-21", "2026-09-24", "2026-09-28", "2026-10-01", "2026-10-05", "2026-10-08"];

    // ---------- prima applicazione (AC-012) ----------

    [Fact]
    public async Task FirstApply_GeneratesTheEntries_WithPlanPhaseAndSnapshot_AndSetsStartDateAndVersion()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var s = await StartAsync(rig);

        var reply = await rig.ApplyAsync(s.User, s.Plan.Id, Monday, s.Plan.ETag);

        Assert.Equal(200, reply.Code);
        Assert.Equal("\"2\"", reply.ETag);
        var json = reply.Json;
        Assert.Equal((0, 0, 8, 0), (json.GetProperty("replaced").GetInt32(), json.GetProperty("preserved").GetInt32(), json.GetProperty("added").GetInt32(), json.GetProperty("unchanged").GetInt32()));
        Assert.Empty(json.GetProperty("preservedEntries").EnumerateArray());
        Assert.Equal(Monday, json.GetProperty("startDate").GetString());
        Assert.Equal(2, json.GetProperty("version").GetInt32());

        // Le voci: piano, fase, snapshot del template, non modificate a mano. La prima applicazione genera anche i giorni passati.
        var entries = await PlanSql.EntriesAsync(db, s.User);
        Assert.Equal(FirstDays, entries.Select(e => e.Day));
        Assert.All(entries, e =>
        {
            Assert.Equal(s.Plan.Id, e.PlanId);
            Assert.Equal(1, e.Version);
            Assert.False(e.Edited);
        });
        Assert.Equal(["base", "base", "base", "base", "build", "build", "build", "build"], entries.Select(e => e.Phase));
        Assert.Equal(["Facile", "Ripetute", "Facile", "Ripetute", "Facile", "Ripetute", "Facile", "Ripetute"], entries.Select(e => e.Title));

        var calendar = await rig.CalendarAsync(s.User, Monday, "2026-10-11");
        var ids = await PlanSql.EntryIdsByDayAsync(db, s.User);
        var first = calendar.Entry(ids["2026-09-14"]);
        Assert.Equal(s.Plan.Id, first.GetProperty("planId").GetGuid());
        Assert.Equal("base", first.GetProperty("phase").GetString());
        var detail = await rig.GetEntryAsync(s.User, ids["2026-09-17"]);
        Assert.Equal(TemplateSamples.Normalize(JsonDocument.Parse(TemplateSamples.Ac001Document).RootElement), TemplateSamples.Normalize(detail.Json.GetProperty("document")));

        // Colonna e documento della data di inizio, e versione: la risposta e la lettura concordano.
        Assert.Equal(Monday, await PlanSql.TextAsync(db, s.Plan.Id, "start_date"));
        Assert.Equal(Monday, await PlanSql.TextAsync(db, s.Plan.Id, "document->>'startDate'"));
        Assert.Equal("2", await PlanSql.TextAsync(db, s.Plan.Id, "version"));
        var read = await rig.GetPlanAsync(s.User, s.Plan.Id);
        Assert.Equal("\"2\"", read.ETag);
        Assert.Equal(Monday, read.Json.GetProperty("startDate").GetString());
        Assert.Equal(Monday, read.Doc().GetProperty("startDate").GetString());
        Assert.Equal(2, read.Json.GetProperty("version").GetInt32());
        Assert.Equal(json.GetProperty("startDate").GetString(), read.Json.GetProperty("startDate").GetString());
        Assert.Equal(json.GetProperty("version").GetInt32(), read.Json.GetProperty("version").GetInt32());
    }

    [Fact]
    public async Task Apply_ToAPlanWithoutWorkouts_SetsTheStartDate_AndGeneratesNothing_ButStillBumpsTheVersion()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var created = await rig.CreatePlanAsync(user, PlanSamples.Body("Senza allenamenti", "run", PlanSamples.Valid16(goalDate: "2027-01-24")));

        var reply = await rig.ApplyAsync(user, created.Id, "2026-10-05", created.ETag);

        Assert.Equal(200, reply.Code);
        Assert.Equal((0, 0, 0, 0), (reply.Json.GetProperty("replaced").GetInt32(), reply.Json.GetProperty("preserved").GetInt32(), reply.Json.GetProperty("added").GetInt32(), reply.Json.GetProperty("unchanged").GetInt32()));
        Assert.Equal(0L, await CalendarSql.CountEntriesAsync(db, user));
        Assert.Equal("2026-10-05", await PlanSql.TextAsync(db, created.Id, "start_date"));
        Assert.Equal("2026-10-05", await PlanSql.TextAsync(db, created.Id, "document->>'startDate'"));
        Assert.Equal("2", await PlanSql.TextAsync(db, created.Id, "version"));
    }

    // ---------- riapplicazione (AC-012) ----------

    [Fact]
    public async Task ReapplyingWithTheSameDate_IsIdempotent_TheFutureEntriesAreUnchanged_AndOnlyTheVersionMoves()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var s = await StartAsync(rig);
        await rig.ApplyOkAsync(s.User, s.Plan.Id, Monday, s.Plan.ETag!);
        var before = await PlanSql.EntryIdsByDayAsync(db, s.User);

        var reply = await rig.ApplyAsync(s.User, s.Plan.Id, Monday, "\"2\"");

        Assert.Equal(200, reply.Code);
        var json = reply.Json;
        Assert.Equal((0, 1, 0, 7), (json.GetProperty("replaced").GetInt32(), json.GetProperty("preserved").GetInt32(), json.GetProperty("added").GetInt32(), json.GetProperty("unchanged").GetInt32()));
        var preserved = Assert.Single(json.GetProperty("preservedEntries").EnumerateArray());
        Assert.Equal(before["2026-09-14"], preserved.GetProperty("entryId").GetGuid());
        Assert.Equal("past", preserved.GetProperty("reason").GetString());
        Assert.Equal(3, json.GetProperty("version").GetInt32());
        Assert.Equal(before, await PlanSql.EntryIdsByDayAsync(db, s.User));   // nessuna voce toccata
        Assert.Equal("3", await PlanSql.TextAsync(db, s.Plan.Id, "version"));
    }

    [Fact]
    public async Task ReapplyingWithAnotherStartDate_ReplacesOnlyFutureUnmatchedUneditedEntries_AndPreservesThePastTheMatchedAndTheEdited()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var s = await StartAsync(rig);
        await rig.ApplyOkAsync(s.User, s.Plan.Id, Monday, s.Plan.ETag!);
        var before = await PlanSql.EntryIdsByDayAsync(db, s.User);

        // Una voce abbinata (abbinamento in vigore) e una modificata a mano (sostituzione con lo stesso documento). L'abbinamento e' MANUALE: gli automatici
        // sono ricalcolati dal matching nella stessa transazione (T16) e un fatto seminato a caso non e' compatibile con la voce.
        var (fact, _) = await CalendarSql.SeedFactAsync(db, s.User, DateOnly.Parse("2026-09-21"));
        await CalendarSql.SeedMatchAsync(db, s.User, before["2026-09-21"], fact, "manual", null);
        var edit = await rig.PutEntryAsync(s.User, before["2026-09-24"], CalendarSamples.Replace("Ripetute", "run", TemplateSamples.Ac001Document), "\"1\"");
        Assert.Equal(200, edit.Code);

        var reply = await rig.ApplyAsync(s.User, s.Plan.Id, "2026-09-21", "\"2\"");

        Assert.Equal(200, reply.Code);
        var json = reply.Json;
        // Sostituite: 09-17 (futura, ora fuori dal piano) e 09-28, 10-01 (cambia la fase). Preservate: 09-14 (passata), 09-21 (abbinata), 09-24 (modificata).
        // Invariate: 10-05 e 10-08. Aggiunte: 09-28 e 10-01 con la fase giusta, 10-12 e 10-15.
        Assert.Equal((3, 3, 4, 2), (json.GetProperty("replaced").GetInt32(), json.GetProperty("preserved").GetInt32(), json.GetProperty("added").GetInt32(), json.GetProperty("unchanged").GetInt32()));
        var reasons = json.GetProperty("preservedEntries").EnumerateArray().ToDictionary(p => p.GetProperty("entryId").GetGuid(), p => p.GetProperty("reason").GetString());
        Assert.Equal(3, reasons.Count);
        Assert.Equal("past", reasons[before["2026-09-14"]]);
        Assert.Equal("matched", reasons[before["2026-09-21"]]);
        Assert.Equal("modified", reasons[before["2026-09-24"]]);
        Assert.Equal("2026-09-21", json.GetProperty("startDate").GetString());
        Assert.Equal(3, json.GetProperty("version").GetInt32());

        var after = await PlanSql.EntryIdsByDayAsync(db, s.User);
        Assert.Equal(["2026-09-14", "2026-09-21", "2026-09-24", "2026-09-28", "2026-10-01", "2026-10-05", "2026-10-08", "2026-10-12", "2026-10-15"], after.Keys.Order(StringComparer.Ordinal));
        foreach (var kept in new[] { "2026-09-14", "2026-09-21", "2026-09-24", "2026-10-05", "2026-10-08" })
        {
            Assert.Equal(before[kept], after[kept]);   // le stesse voci, non toccate
        }

        Assert.DoesNotContain(before["2026-09-17"], after.Values);
        Assert.NotEqual(before["2026-09-28"], after["2026-09-28"]);
        var entries = (await PlanSql.EntriesAsync(db, s.User)).ToDictionary(e => e.Day);
        Assert.Equal("base", entries["2026-09-28"].Phase);        // rigenerate con la fase del nuovo calendario
        Assert.Equal("build", entries["2026-10-12"].Phase);
        Assert.True(entries["2026-09-24"].Edited);
        Assert.Equal(2, entries["2026-09-24"].Version);
        Assert.Equal(1L, await CalendarSql.CountMatchesAsync(db, before["2026-09-21"]));   // l'abbinamento resta
        Assert.Equal("2026-09-21", await PlanSql.TextAsync(db, s.Plan.Id, "start_date"));
        Assert.Equal("2026-09-21", await PlanSql.TextAsync(db, s.Plan.Id, "document->>'startDate'"));
        Assert.Equal("3", await PlanSql.TextAsync(db, s.Plan.Id, "version"));
        Assert.Equal("2026-09-21", (await rig.GetPlanAsync(s.User, s.Plan.Id)).Json.GetProperty("startDate").GetString());
    }

    [Fact]
    public async Task ReapplyingWithACompatibleFact_KeepsTheAutomaticMatch_AndPreservesTheMatchedEntry()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var s = await StartAsync(rig);
        await rig.ApplyOkAsync(s.User, s.Plan.Id, Monday, s.Plan.ETag!);
        var before = await PlanSql.EntryIdsByDayAsync(db, s.User);
        var start = new DateTimeOffset(2026, 9, 21, 7, 0, 0, TimeSpan.Zero);
        await Apply.StoredAsync(db, s.User, ActivityEvents.Snapshot("compatible", start: start), start.AddHours(2));   // 600 s e 1800 m: perfetta per "Facile"
        Assert.Equal(["Facile:compatible:automatic"], await MatchData.ActiveAsync(db, s.User));

        var reply = await rig.ApplyAsync(s.User, s.Plan.Id, "2026-09-21", "\"2\"");

        Assert.Equal(200, reply.Code);
        var reasons = reply.Json.GetProperty("preservedEntries").EnumerateArray().ToDictionary(p => p.GetProperty("entryId").GetGuid(), p => p.GetProperty("reason").GetString());
        Assert.Equal("matched", reasons[before["2026-09-21"]]);
        Assert.Equal(["Facile:compatible:automatic"], await MatchData.ActiveAsync(db, s.User));   // l'abbinamento automatico sopravvive alla riapplicazione
        Assert.Equal(before["2026-09-21"], (await PlanSql.EntryIdsByDayAsync(db, s.User))["2026-09-21"]);
    }

    [Fact]
    public async Task ReapplyingAfterTheTemplateChanged_RefreshesTheFutureSnapshots_ButNotThePastOnes()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var s = await StartAsync(rig);
        await rig.ApplyOkAsync(s.User, s.Plan.Id, Monday, s.Plan.ETag!);
        var before = await PlanSql.EntryIdsByDayAsync(db, s.User);
        var template = await rig.GetAsync(s.User, $"/templates/{s.Easy}");
        var put = await rig.PutAsync(s.User, s.Easy, TemplateSamples.Body("Facile", "run", TemplateSamples.Ac001Document), template.ETag);
        Assert.Equal(200, put.Code);

        var reply = await rig.ApplyAsync(s.User, s.Plan.Id, Monday, "\"2\"");

        Assert.Equal(200, reply.Code);
        // Le 4 voci "Facile" future (09-21, 09-28, 10-05 + nessuna altra: 09-14 e' passata) cambiano contenuto: sostituite e rigenerate.
        Assert.Equal((3, 1, 3, 4), (reply.Json.GetProperty("replaced").GetInt32(), reply.Json.GetProperty("preserved").GetInt32(), reply.Json.GetProperty("added").GetInt32(), reply.Json.GetProperty("unchanged").GetInt32()));
        var after = await PlanSql.EntryIdsByDayAsync(db, s.User);
        Assert.Equal(before["2026-09-14"], after["2026-09-14"]);
        Assert.Equal(before["2026-09-17"], after["2026-09-17"]);
        Assert.NotEqual(before["2026-09-21"], after["2026-09-21"]);
        Assert.Equal(8, after.Count);
    }

    // ---------- template: risoluzione e isolamento ----------

    [Fact]
    public async Task AnUnknownTemplate_RejectsTheWholeApply_WithOneErrorPerWorkout_AndNothingIsWritten()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var known = (await rig.CreateAsync(user, TemplateSamples.Body("Facile", "run", TemplateSamples.MinimalDocument))).Id;
        var created = await rig.CreatePlanAsync(user, PlanSamples.Body("Piano", "run", PlanSamples.Small(Guid.NewGuid().ToString(), known.ToString())));

        var reply = await rig.ApplyAsync(user, created.Id, Monday, created.ETag);

        Assert.Equal(400, reply.Code);
        Assert.Equal("validation-failed", reply.ProblemCode);
        Assert.Equal(
            [
                "document.mesocycles[0].microcycles[0].workouts[0].templateId=template-not-found",
                "document.mesocycles[0].microcycles[1].workouts[0].templateId=template-not-found",
                "document.mesocycles[1].microcycles[0].workouts[0].templateId=template-not-found",
                "document.mesocycles[1].microcycles[1].workouts[0].templateId=template-not-found",
            ],
            reply.FieldErrors);
        Assert.Equal(0L, await CalendarSql.CountEntriesAsync(db, user));   // neanche gli allenamenti con un template valido
        Assert.Equal("1", await PlanSql.TextAsync(db, created.Id, "version"));
        Assert.Null(await PlanSql.TextAsync(db, created.Id, "start_date"));
        Assert.Null(await PlanSql.TextAsync(db, created.Id, "document->>'startDate'"));
    }

    [Fact]
    public async Task AnotherUsersTemplateId_IsRejectedExactlyLikeAnUnknownOne_AndNothingLeaksOrIsWritten()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var owner = Guid.NewGuid();
        var user = Guid.NewGuid();
        var foreign = (await rig.CreateAsync(owner, TemplateSamples.Body("Riservato-Altrui", "run", TemplateSamples.MinimalDocument))).Id;
        var mine = (await rig.CreateAsync(user, TemplateSamples.Body("Mio", "run", TemplateSamples.MinimalDocument))).Id;
        var withForeign = await rig.CreatePlanAsync(user, PlanSamples.Body("Piano uno", "run", PlanSamples.Small(foreign.ToString(), mine.ToString())));
        var withUnknown = await rig.CreatePlanAsync(user, PlanSamples.Body("Piano due", "run", PlanSamples.Small(Guid.NewGuid().ToString(), mine.ToString())));
        var withGarbage = await rig.CreatePlanAsync(user, PlanSamples.Body("Piano tre", "run", PlanSamples.Small("non-un-guid", mine.ToString())));

        var a = await rig.ApplyAsync(user, withForeign.Id, Monday, withForeign.ETag);
        var b = await rig.ApplyAsync(user, withUnknown.Id, Monday, withUnknown.ETag);
        var c = await rig.ApplyAsync(user, withGarbage.Id, Monday, withGarbage.ETag);

        foreach (var reply in new[] { a, b, c })
        {
            Assert.Equal(400, reply.Code);
            Assert.Equal(4, reply.FieldErrors.Count);
            Assert.All(reply.FieldErrors, e => Assert.EndsWith("workouts[0].templateId=template-not-found", e, StringComparison.Ordinal));
            Assert.DoesNotContain("Riservato-Altrui", reply.Body, StringComparison.Ordinal);
            Assert.DoesNotContain(foreign.ToString(), reply.Body, StringComparison.Ordinal);
        }

        Assert.Equal(a.Stable, b.Stable);
        Assert.Equal(a.Stable, c.Stable);
        Assert.Equal(0L, await CalendarSql.CountEntriesAsync(db, user));
        Assert.Equal(0L, await CalendarSql.CountEntriesAsync(db, owner));
    }

    [Fact]
    public async Task ATemplateOfAnotherSport_IsRejected_WhenThePlanHasASingleSport_ButAcceptedByAMultisportPlan()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var run = (await rig.CreateAsync(user, TemplateSamples.Body("Corsa", "run", TemplateSamples.MinimalDocument))).Id;
        var swim = (await rig.CreateAsync(user, TemplateSamples.Body("Nuoto", "swim", TemplateSamples.SwimDocument))).Id;
        var single = await rig.CreatePlanAsync(user, PlanSamples.Body("Solo corsa", "run", PlanSamples.Small(run.ToString(), swim.ToString())));
        var multi = await rig.CreatePlanAsync(user, PlanSamples.Body("Triathlon", "multisport", PlanSamples.Small(run.ToString(), swim.ToString(), sport: "multisport")));

        var rejected = await rig.ApplyAsync(user, single.Id, Monday, single.ETag);
        var accepted = await rig.ApplyAsync(user, multi.Id, Monday, multi.ETag);

        Assert.Equal(400, rejected.Code);
        Assert.All(rejected.FieldErrors, e => Assert.EndsWith("workouts[1].templateId=sport-mismatch", e, StringComparison.Ordinal));
        Assert.Equal(4, rejected.FieldErrors.Count);
        Assert.Equal(200, accepted.Code);
        Assert.Equal(8, accepted.Json.GetProperty("added").GetInt32());
        var entries = await PlanSql.EntriesAsync(db, user);
        Assert.Equal(8, entries.Count);
        Assert.All(entries, e => Assert.Equal(multi.Id, e.PlanId));
    }


    // ---------- titolo = nome del SUO template; cambio di solo nome (REQ-019) ----------

    private static async Task<(Guid User, Guid Easy, Guid Jog, ApiReply Plan)> SameContentAsync(TemplateRig rig)
    {
        var user = Guid.NewGuid();
        var easy = (await rig.CreateAsync(user, TemplateSamples.Body("Easy run", "run", TemplateSamples.MinimalDocument))).Id;
        var jog = (await rig.CreateAsync(user, TemplateSamples.Body("Recovery jog", "run", TemplateSamples.MinimalDocument))).Id;   // stessi step, altro nome
        var plan = await rig.CreatePlanAsync(user, PlanSamples.Body("Piano", "run", PlanSamples.Small(easy.ToString(), jog.ToString())));
        return (user, easy, jog, plan);
    }

    private static void AssertTitlesByDay(IEnumerable<(string Day, string Title)> entries, DateOnly start)
    {
        foreach (var (day, title) in entries)
        {
            var offset = (DateOnly.Parse(day).DayNumber - start.DayNumber) % 7;
            Assert.Equal(offset == 0 ? "Easy run" : "Recovery jog", title);   // giorno 0 = primo template, giorno 3 = secondo
        }
    }

    [Fact]
    public async Task TwoTemplatesWithTheSameStepsAndDifferentNames_EachEntryGetsTheTitleOfItsOwnTemplate_OnFirstApplyAndOnReapply()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var (user, _, _, plan) = await SameContentAsync(rig);

        var first = await rig.ApplyAsync(user, plan.Id, "2026-09-21", plan.ETag);
        Assert.Equal(8, first.Json.GetProperty("added").GetInt32());
        var entries = await PlanSql.EntriesAsync(db, user);
        Assert.Equal(4, entries.Count(e => e.Title == "Easy run"));
        Assert.Equal(4, entries.Count(e => e.Title == "Recovery jog"));
        AssertTitlesByDay(entries.Select(e => (e.Day, e.Title)), DateOnly.Parse("2026-09-21"));

        var same = await rig.ApplyAsync(user, plan.Id, "2026-09-21", "\"2\"");
        Assert.Equal((0, 0, 0, 8), (same.Json.GetProperty("replaced").GetInt32(), same.Json.GetProperty("preserved").GetInt32(), same.Json.GetProperty("added").GetInt32(), same.Json.GetProperty("unchanged").GetInt32()));

        var shifted = await rig.ApplyAsync(user, plan.Id, "2026-09-28", "\"3\"");
        Assert.Equal(200, shifted.Code);
        // Spostato di una settimana: 4 voci invariate (stessa fase e giorno), 4 sostituite (fuori dal piano o con un'altra fase) e 4 aggiunte.
        Assert.Equal((4, 0, 4, 4), (shifted.Json.GetProperty("replaced").GetInt32(), shifted.Json.GetProperty("preserved").GetInt32(), shifted.Json.GetProperty("added").GetInt32(), shifted.Json.GetProperty("unchanged").GetInt32()));
        entries = await PlanSql.EntriesAsync(db, user);
        Assert.Equal(8, entries.Count);
        AssertTitlesByDay(entries.Select(e => (e.Day, e.Title)), DateOnly.Parse("2026-09-28"));
    }

    [Fact]
    public async Task ARenameOnlyTemplateChange_ReplacesTheFutureUneditedEntries_WithTheNewTitle_AndPreservesTheEditedOne()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var (user, easy, _, plan) = await SameContentAsync(rig);
        await rig.ApplyOkAsync(user, plan.Id, "2026-09-21", plan.ETag!);   // tutte future: 09-21 (Easy), 09-24 (Jog), 09-28, 10-01, 10-05, 10-08, 10-12, 10-15
        var ids = await PlanSql.EntryIdsByDayAsync(db, user);
        var edit = await rig.PutEntryAsync(user, ids["2026-09-28"], CalendarSamples.Replace("Easy run (a mano)", "run", TemplateSamples.MinimalDocument), "\"1\"");
        Assert.Equal(200, edit.Code);
        var template = await rig.GetAsync(user, $"/templates/{easy}");
        var renamed = await rig.PutAsync(user, easy, TemplateSamples.Body("Corsa facile", "run", TemplateSamples.MinimalDocument), template.ETag);
        Assert.Equal(200, renamed.Code);

        var reply = await rig.ApplyAsync(user, plan.Id, "2026-09-21", "\"2\"");

        Assert.Equal(200, reply.Code);
        // Easy: 09-21, 10-05, 10-12 sostituite (3); 09-28 modificata a mano: preservata e occupa il suo slot (nessun duplicato). Jog: 4 invariate.
        Assert.Equal((3, 1, 3, 4), (reply.Json.GetProperty("replaced").GetInt32(), reply.Json.GetProperty("preserved").GetInt32(), reply.Json.GetProperty("added").GetInt32(), reply.Json.GetProperty("unchanged").GetInt32()));
        var preserved = Assert.Single(reply.Json.GetProperty("preservedEntries").EnumerateArray());
        Assert.Equal((ids["2026-09-28"], "modified"), (preserved.GetProperty("entryId").GetGuid(), preserved.GetProperty("reason").GetString()));
        var entries = (await PlanSql.EntriesAsync(db, user)).ToDictionary(e => e.Day);
        Assert.Equal(8, entries.Count);
        Assert.Equal("Easy run (a mano)", entries["2026-09-28"].Title);
        Assert.Equal(ids["2026-09-28"], await PlanSql.EntryIdAsync(db, user, "2026-09-28"));
        foreach (var day in new[] { "2026-09-21", "2026-10-05", "2026-10-12" })
        {
            Assert.Equal("Corsa facile", entries[day].Title);
        }

        foreach (var day in new[] { "2026-09-24", "2026-10-01", "2026-10-08", "2026-10-15" })
        {
            Assert.Equal("Recovery jog", entries[day].Title);
            Assert.Equal(ids[day], await PlanSql.EntryIdAsync(db, user, day));   // le voci non toccate
        }

        // Una nuova riapplicazione non trova altro da cambiare.
        var again = await rig.ApplyAsync(user, plan.Id, "2026-09-21", "\"3\"");
        Assert.Equal((0, 1, 0, 7), (again.Json.GetProperty("replaced").GetInt32(), again.Json.GetProperty("preserved").GetInt32(), again.Json.GetProperty("added").GetInt32(), again.Json.GetProperty("unchanged").GetInt32()));
    }

    [Fact]
    public async Task AHandEditedEntryWithDifferentContent_KeepsItsSlot_AndTheReapplyDoesNotAddADuplicateOnTheSameDay()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var (user, _, _, plan) = await SameContentAsync(rig);
        await rig.ApplyOkAsync(user, plan.Id, "2026-09-21", plan.ETag!);
        var ids = await PlanSql.EntryIdsByDayAsync(db, user);
        Assert.Equal(200, (await rig.PutEntryAsync(user, ids["2026-09-24"], CalendarSamples.Replace("Tutta un'altra cosa", "run", TemplateSamples.Ac001Document), "\"1\"")).Code);

        var reply = await rig.ApplyAsync(user, plan.Id, "2026-09-21", "\"2\"");

        Assert.Equal((0, 1, 0, 7), (reply.Json.GetProperty("replaced").GetInt32(), reply.Json.GetProperty("preserved").GetInt32(), reply.Json.GetProperty("added").GetInt32(), reply.Json.GetProperty("unchanged").GetInt32()));
        var entries = await PlanSql.EntriesAsync(db, user);
        Assert.Equal(8, entries.Count);
        Assert.Single(entries, e => e.Day == "2026-09-24");
    }

    /// <summary>
    /// Due voci conservate sullo STESSO giorno (T29 / rinforzo di T18): una modificata a mano e una abbinata (abbinamento manuale), entrambe del piano e dello slot del 24 settembre.
    /// La riapplicazione le conserva tutte e due (motivi <c>modified</c> e <c>matched</c>), non ne aggiunge una terza per quello slot e non tocca le altre voci.
    /// </summary>
    [Fact]
    public async Task TwoPreservedEntriesOnTheSameDay_AreBothKept_WithTheirReasons_AndNoThirdOneIsAdded()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var (user, _, _, plan) = await SameContentAsync(rig);
        await rig.ApplyOkAsync(user, plan.Id, "2026-09-21", plan.ETag!);
        var ids = await PlanSql.EntryIdsByDayAsync(db, user);
        Assert.Equal(200, (await rig.PutEntryAsync(user, ids["2026-09-24"], CalendarSamples.Replace("Modificata a mano", "run", TemplateSamples.Ac001Document), "\"1\"")).Code);
        var twin = Guid.NewGuid();
        await CalendarSql.SeedEntryAsync(db, user, DateOnly.Parse("2026-09-24"), "Gemella abbinata", "run", TemplateSamples.MinimalDocument, twin, plan.Id, "base");
        var (fact, _) = await CalendarSql.SeedFactAsync(db, user, DateOnly.Parse("2026-09-24"));
        await CalendarSql.SeedMatchAsync(db, user, twin, fact, "manual", null);

        var reply = await rig.ApplyAsync(user, plan.Id, "2026-09-21", "\"2\"");

        Assert.Equal(200, reply.Code);
        var json = reply.Json;
        Assert.Equal((0, 2, 0, 7), (json.GetProperty("replaced").GetInt32(), json.GetProperty("preserved").GetInt32(), json.GetProperty("added").GetInt32(), json.GetProperty("unchanged").GetInt32()));
        var reasons = json.GetProperty("preservedEntries").EnumerateArray().ToDictionary(p => p.GetProperty("entryId").GetGuid(), p => p.GetProperty("reason").GetString());
        Assert.Equal("modified", reasons[ids["2026-09-24"]]);
        Assert.Equal("matched", reasons[twin]);
        var entries = await PlanSql.EntriesAsync(db, user);
        Assert.Equal(9, entries.Count);   // le 8 del piano piu' la gemella
        Assert.Equal(2, entries.Count(e => e.Day == "2026-09-24"));
        Assert.Equal(1L, await CalendarSql.CountMatchesAsync(db, twin));
    }

    // ---------- input, precondizioni e coerenza ----------

    [Fact]
    public async Task TheStartDate_MustBeAValidDay_InTheCalendar_AndTheWholePlanMustFit()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var s = await StartAsync(rig);

        var cases = new (string Body, string[] Errors)[]
        {
            ("{}", ["startDate=required"]),
            ("""{"startDate":null}""", ["startDate=required"]),
            ("""{"startDate":5}""", ["startDate=invalid-type"]),
            ("""{"startDate":"14/09/2026"}""", ["startDate=invalid-format"]),
            ("""{"startDate":"2026-02-30"}""", ["startDate=invalid-format"]),
            ("""{"startDate":"1999-12-31"}""", ["startDate=out-of-range"]),
            ("""{"startDate":"2101-01-01"}""", ["startDate=out-of-range"]),
            ("""{"startDate":"2026-09-14","other":1}""", ["body=unknown-field"]),
            ("""{"startDate":"2100-12-25"}""", ["document.startDate=out-of-range"]),   // 4 settimane da li' finiscono nel 2101
        };

        foreach (var (body, errors) in cases)
        {
            var reply = await rig.ApplyRawAsync(s.User, s.Plan.Id, body, s.Plan.ETag);
            Assert.True(reply.Code == 400, $"{body}: {reply.Code} {reply.Body}");
            Assert.Equal("validation-failed", reply.ProblemCode);
            Assert.Equal(errors, reply.FieldErrors);
        }

        Assert.Equal(0L, await CalendarSql.CountEntriesAsync(db, s.User));
        Assert.Equal("1", await PlanSql.TextAsync(db, s.Plan.Id, "version"));
        Assert.Equal(200, (await rig.ApplyAsync(s.User, s.Plan.Id, "2100-12-04", s.Plan.ETag)).Code);   // l'ultimo giorno e' il 2100-12-31
    }

    [Fact]
    public async Task AStartDateThatBreaksThePlansCoherence_IsRejected_BeforeWritingAnything()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var created = await rig.CreatePlanAsync(user, PlanSamples.Body("Con gara", "run", PlanSamples.Valid16("2026-10-05")));   // il taper finisce il 2027-01-24, giorno della gara

        var moved = await rig.ApplyAsync(user, created.Id, "2026-10-12", created.ETag);
        var same = await rig.ApplyAsync(user, created.Id, "2026-10-05", created.ETag);

        Assert.Equal(400, moved.Code);
        Assert.Equal(["document.goal.date=taper-not-at-race"], moved.FieldErrors);
        Assert.Equal(200, same.Code);
        Assert.Equal("2026-10-05", await PlanSql.TextAsync(db, created.Id, "start_date"));
        Assert.Equal("2", await PlanSql.TextAsync(db, created.Id, "version"));
    }

    [Fact]
    public async Task Apply_RequiresIfMatch_AStaleOneIs409_AndTheCheckOrderIsIfMatchBodyExistenceVersion()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var s = await StartAsync(rig);

        Assert.Equal("precondition-required", (await rig.ApplyAsync(s.User, s.Plan.Id, Monday, null)).ProblemCode);
        foreach (var malformed in new[] { "*", "W/\"1\"", "1", "\"01\"", "\"x\"" })
        {
            Assert.Equal("invalid-if-match", (await rig.ApplyAsync(s.User, s.Plan.Id, Monday, malformed)).ProblemCode);
        }

        Assert.Equal("invalid-body", (await rig.ApplyRawAsync(s.User, s.Plan.Id, "[]", "\"9\"")).ProblemCode);
        Assert.Equal("validation-failed", (await rig.ApplyRawAsync(s.User, s.Plan.Id, "{}", "\"9\"")).ProblemCode);   // il corpo prima della versione
        Assert.Equal("plan-not-found", (await rig.ApplyAsync(s.User, Guid.NewGuid(), Monday, "\"9\"")).ProblemCode);   // l'esistenza prima della versione
        Assert.Equal("version-conflict", (await rig.ApplyAsync(s.User, s.Plan.Id, Monday, "\"9\"")).ProblemCode);

        Assert.Equal(200, (await rig.ApplyAsync(s.User, s.Plan.Id, Monday, s.Plan.ETag)).Code);
        var stale = await rig.ApplyAsync(s.User, s.Plan.Id, Monday, s.Plan.ETag);
        Assert.Equal(409, stale.Code);
        Assert.Equal("version-conflict", stale.ProblemCode);
        Assert.Equal(8L, await CalendarSql.CountEntriesAsync(db, s.User));   // la seconda richiesta non ha scritto nulla
        Assert.Equal("2", await PlanSql.TextAsync(db, s.Plan.Id, "version"));
    }

    [Fact]
    public async Task APlanReplacedAfterTheRead_MakesTheApplyStale_AndAnApplyMakesAPutStale()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var s = await StartAsync(rig);
        var put = await rig.PutPlanAsync(s.User, s.Plan.Id, PlanSamples.Body("Rinominato", "run", PlanSamples.Small(s.Easy.ToString(), s.Intervals.ToString())), s.Plan.ETag);
        Assert.Equal(200, put.Code);

        Assert.Equal(409, (await rig.ApplyAsync(s.User, s.Plan.Id, Monday, s.Plan.ETag)).Code);
        Assert.Equal(200, (await rig.ApplyAsync(s.User, s.Plan.Id, Monday, put.ETag)).Code);
        Assert.Equal(409, (await rig.PutPlanAsync(s.User, s.Plan.Id, PlanSamples.Body("Ancora", "run", PlanSamples.Small(s.Easy.ToString(), s.Intervals.ToString())), put.ETag)).Code);
        Assert.Equal(409, (await rig.DeletePlanAsync(s.User, s.Plan.Id, put.ETag)).Code);
    }

    // ---------- limite di 5000 voci, tutto o niente (REQ-042, AC-023) ----------

    [Fact]
    public async Task AtTheEntryLimit_TheApplyIsAllOrNothing_409LimitExceeded_AndTheExactFitSucceeds()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var s = await StartAsync(rig);
        await CalendarSql.SeedManyAsync(db, s.User, 4993);   // 4993 + 8 = 5001

        var over = await rig.ApplyAsync(s.User, s.Plan.Id, Monday, s.Plan.ETag);

        Assert.Equal(409, over.Code);
        Assert.Equal("application/problem+json", over.ContentType);
        Assert.Equal("limit-exceeded", over.ProblemCode);
        Assert.Equal(4993L, await CalendarSql.CountEntriesAsync(db, s.User));   // nessuna voce del piano
        Assert.Equal("1", await PlanSql.TextAsync(db, s.Plan.Id, "version"));
        Assert.Null(await PlanSql.TextAsync(db, s.Plan.Id, "start_date"));
        Assert.Null(await PlanSql.TextAsync(db, s.Plan.Id, "document->>'startDate'"));

        await TrainingPlanSql.ExecuteAsync(
            db, "DELETE FROM training_plan.calendar_entries WHERE id IN (SELECT id FROM training_plan.calendar_entries WHERE user_id = @u LIMIT 1)", ("u", s.User));   // 4992 + 8 = 5000
        var exact = await rig.ApplyAsync(s.User, s.Plan.Id, Monday, s.Plan.ETag);

        Assert.Equal(200, exact.Code);
        Assert.Equal(5000L, await CalendarSql.CountEntriesAsync(db, s.User));
    }

    // ---------- concorrenza (REQ-043) ----------

    [Fact]
    public async Task ConcurrentApplies_WithTheSameETag_ExactlyOneSucceeds_AndTheEntriesAreNotDuplicated()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var s = await StartAsync(rig);

        var results = await Task.WhenAll(
            Enumerable.Range(0, 4).Select(_ => rig.ApplyAsync(s.User, s.Plan.Id, Monday, s.Plan.ETag)));

        Assert.Single(results, r => r.Code == 200);
        Assert.Equal(3, results.Count(r => r.Code == 409 && r.ProblemCode == "version-conflict"));
        Assert.Equal(8L, await CalendarSql.CountEntriesAsync(db, s.User));
        Assert.Equal("2", await PlanSql.TextAsync(db, s.Plan.Id, "version"));
    }

    [Fact]
    public async Task ConcurrentApplyAndDelete_WithTheSameETag_ExactlyOneWins_AndNoEntryPointsToAMissingPlan()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        for (var round = 0; round < 3; round++)
        {
            var s = await StartAsync(rig);

            var results = await Task.WhenAll(rig.ApplyAsync(s.User, s.Plan.Id, Monday, s.Plan.ETag), rig.DeletePlanAsync(s.User, s.Plan.Id, s.Plan.ETag));

            Assert.Equal(1, results.Count(r => r.Code is 200 or 204));
            Assert.Equal(1, results.Count(r => r.Code is 404 or 409));
            var stillThere = (await rig.GetPlanAsync(s.User, s.Plan.Id)).Code == 200;
            var entries = await PlanSql.EntriesAsync(db, s.User);
            Assert.All(entries, e => Assert.True(!stillThere ? e.PlanId is null : e.PlanId == s.Plan.Id));
        }
    }

    // ---------- cancellare un piano lascia le voci (REQ-012) ----------

    [Fact]
    public async Task DeletingThePlan_LeavesTheGeneratedEntries_WithoutPlanOrPhase_AndTheyStayEditable()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var s = await StartAsync(rig);
        await rig.ApplyOkAsync(s.User, s.Plan.Id, Monday, s.Plan.ETag!);
        var before = await PlanSql.EntryIdsByDayAsync(db, s.User);

        var deleted = await rig.DeletePlanAsync(s.User, s.Plan.Id, "\"2\"");

        Assert.Equal(204, deleted.Code);
        Assert.Equal(before, await PlanSql.EntryIdsByDayAsync(db, s.User));
        Assert.All(await PlanSql.EntriesAsync(db, s.User), e => Assert.Null(e.PlanId));
        var calendar = await rig.CalendarAsync(s.User, Monday, "2026-10-11");
        Assert.Equal(8, calendar.Json.GetProperty("entries").GetArrayLength());
        Assert.All(calendar.Json.GetProperty("entries").EnumerateArray(), e =>
        {
            Assert.Equal(JsonValueKind.Null, e.GetProperty("planId").ValueKind);
            Assert.Equal(JsonValueKind.Null, e.GetProperty("phase").ValueKind);   // la fase resta in colonna ma la lettura la nasconde
        });
        var detail = await rig.GetEntryAsync(s.User, before["2026-09-17"]);
        Assert.Equal(JsonValueKind.Null, detail.Json.GetProperty("phase").ValueKind);
        Assert.Equal(200, (await rig.MoveAsync(s.User, before["2026-09-17"], CalendarSamples.DayBody("2026-09-18"), detail.ETag)).Code);
        Assert.Equal(404, (await rig.GetPlanAsync(s.User, s.Plan.Id)).Code);
    }

    [Fact]
    public async Task ApplyingOnePlan_NeverTouchesTheEntriesOfAnotherPlan_OfTheSameUser_OrOfAnotherUser()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var s = await StartAsync(rig);
        var other = await rig.CreatePlanAsync(s.User, PlanSamples.Body("Altro piano", "run", PlanSamples.Small(s.Easy.ToString(), s.Intervals.ToString())));
        await rig.ApplyOkAsync(s.User, other.Id, "2026-09-21", other.ETag!);
        var manual = await rig.CreateEntryAsync(s.User, CalendarSamples.Run("2026-09-30", "A mano"));
        var stranger = Guid.NewGuid();
        await CalendarSql.SeedEntryAsync(db, stranger, DateOnly.Parse("2026-09-30"), "Estraneo");
        var otherBefore = await PlanSql.EntryIdsByDayAsync(db, s.User);

        var reply = await rig.ApplyAsync(s.User, s.Plan.Id, Monday, s.Plan.ETag);

        Assert.Equal(200, reply.Code);
        Assert.Equal(0, reply.Json.GetProperty("replaced").GetInt32());
        Assert.Equal(0, reply.Json.GetProperty("preserved").GetInt32());   // le voci di altri piani o manuali non si elencano
        var entries = await PlanSql.EntriesAsync(db, s.User);
        Assert.Equal(8, entries.Count(e => e.PlanId == other.Id));
        Assert.Equal(8, entries.Count(e => e.PlanId == s.Plan.Id));
        Assert.Contains(entries, e => e.Title == "A mano" && e.PlanId is null);
        Assert.Equal(manual.Id, otherBefore["2026-09-30"]);
        Assert.Equal(1L, await CalendarSql.CountEntriesAsync(db, stranger));
    }
}
