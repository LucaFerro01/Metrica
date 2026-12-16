using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Metrica.Contracts;
using Metrica.TestInfrastructure;

namespace Metrica.TrainingPlan.Tests;

/// <summary>
/// <c>GET /templates/{id}/export.fit</c> e <c>GET /calendar/entries/{id}/export.fit?segment=</c> (REQ-030, REQ-031; AC-019, AC-020; DEC-016):
/// risposta binaria riletta con il decoder dell'SDK, intestazioni, un file per segmento di sport, avvisi (solo codici), degradazione senza analytics,
/// isolamento tra utenti e privacy. Analytics finto dietro il client di produzione vero (token inoltrato, DEC-001).
/// </summary>
[Collection(InfrastructureCollection.Name)]
[Trait("Area", "FitExport")]
public sealed partial class FitExportEndpointTests(TimescaleFixture db)
{
    private const string RidePowerDocument = """
        {"schemaVersion":1,"sport":"ride","nodes":[
          {"type":"step","kind":"warmup","duration":{"kind":"time","value":600},"relative":{"metric":"power","zone":2}},
          {"type":"repeat","repetitions":3,"children":[
            {"type":"step","kind":"work","duration":{"kind":"time","value":300},"relative":{"metric":"power","percentMin":95,"percentMax":95}},
            {"type":"step","kind":"recovery","duration":{"kind":"time","value":120},"absolute":{"unit":"watt","min":120,"max":140}}]}]}
        """;

    private const string RideAbsoluteDocument = """
        {"schemaVersion":1,"sport":"ride","nodes":[
          {"type":"step","kind":"work","duration":{"kind":"time","value":600},"absolute":{"unit":"watt","min":200,"max":210}}]}
        """;

    private const string Warnings = "X-Metrica-Export-Warnings";

    [GeneratedRegex("""^attachment; filename="[A-Za-z0-9._-]{5,80}"; filename\*=UTF-8''[A-Za-z0-9%._-]+$""")]
    private static partial Regex DispositionShape();

    private static async Task<Guid> CreateTemplateAsync(TemplateRig rig, Guid user, string name, string sport, string document) =>
        (await rig.CreateAsync(user, TemplateSamples.Body(name, sport, document))).Id;

    private static async Task<Guid> CreateEntryAsync(TemplateRig rig, Guid user, string title, string sport, string document) =>
        (await rig.CreateEntryAsync(user, CalendarSamples.NewEntry(CalendarSamples.D(CalendarSamples.Today), title, sport, document))).Id;

    private static string TemplateUrl(Guid id, string query = "") => $"/templates/{id}/export.fit{query}";

    private static string EntryUrl(Guid id, string query = "") => $"/calendar/entries/{id}/export.fit{query}";

    private static void AssertDownload(BinaryReply reply, string expectedAsciiName)
    {
        Assert.Equal(200, reply.Code);
        Assert.Equal("application/octet-stream", reply.ContentType);
        var disposition = reply.Header("Content-Disposition")!;
        Assert.Matches(DispositionShape(), disposition);
        Assert.Contains($"filename=\"{expectedAsciiName}\"", disposition, StringComparison.Ordinal);
        Assert.Contains("no-store", reply.Header("Cache-Control")!, StringComparison.Ordinal);
        Assert.Equal("nosniff", reply.Header("X-Content-Type-Options"));
    }

    private static void AssertProblem(BinaryReply reply, int status, string code)
    {
        Assert.Equal(status, reply.Code);
        Assert.Equal("application/problem+json", reply.ContentType);
        Assert.Null(reply.Header("Content-Disposition"));
        Assert.Equal(code, reply.AsText().ProblemCode);
    }

    // ---------- AC-019 ----------

    [Fact]
    public async Task Ac019_ARideTemplateWithRelativeTargets_ExportsAValidWorkoutWithAbsoluteWatts_UsingTheCallersToken()
    {
        await using var rig = await TemplateRig.StartAsync(db, SyntheticAnalytics.Full());
        var user = Guid.NewGuid();
        var id = await CreateTemplateAsync(rig, user, "Soglia 3x5", "ride", RidePowerDocument);

        var reply = await rig.GetBytesAsync(user, TemplateUrl(id));

        AssertDownload(reply, "Soglia-3x5.fit");
        Assert.Equal("\"1\"", reply.Header("ETag"));
        Assert.Null(reply.Header(Warnings));
        var fit = FitDecoder.Decode(reply.Body);   // intestazione, CRC e messaggi riletti dal decoder dell'SDK
        Assert.Equal(2, fit.Sport);
        Assert.Equal("Soglia 3x5", fit.WorkoutName);
        Assert.Equal(4, fit.Steps.Count);
        Assert.Equal((4, 1150u, 1200u), (fit.Steps[0].TargetType!.Value, fit.Steps[0].CustomLow!.Value, fit.Steps[0].CustomHigh!.Value));   // zona 2: 150-200 W
        Assert.Equal((4, 1238u, 1238u), (fit.Steps[1].TargetType!.Value, fit.Steps[1].CustomLow!.Value, fit.Steps[1].CustomHigh!.Value));   // 95% di 250 W
        Assert.Equal((4, 1120u, 1140u), (fit.Steps[2].TargetType!.Value, fit.Steps[2].CustomLow!.Value, fit.Steps[2].CustomHigh!.Value));   // assoluto 120-140 W
        Assert.Equal((6, 1u, 3u), (fit.Steps[3].DurationType!.Value, fit.Steps[3].DurationValue!.Value, fit.Steps[3].TargetValue!.Value));   // ripetizione x3 dal passo 1
        Assert.Equal(2, fit.Steps[3].TargetType);   // target open sul passo di ripetizione

        // soglie e zone lette con il token dell'utente (DEC-001)
        Assert.Equal(["/profile", "/zones"], rig.Analytics!.Requests.Select(r => r.Path).Order(StringComparer.Ordinal));
        Assert.All(rig.Analytics.Requests, r => Assert.Equal("Bearer " + rig.LastToken, r.Header("Authorization")));
    }

    [Fact]
    public async Task Ac019_AnUnresolvedStep_IsExportedWithoutTarget_AndSignalledWithCodesOnly()
    {
        await using var rig = await TemplateRig.StartAsync(db, SyntheticAnalytics.NoThresholds());
        var user = Guid.NewGuid();
        var id = await CreateTemplateAsync(rig, user, "Senza soglie", "ride", RidePowerDocument);

        var reply = await rig.GetBytesAsync(user, TemplateUrl(id));

        AssertDownload(reply, "Senza-soglie.fit");
        Assert.Equal("thresholds-missing,unresolved-target", reply.Header(Warnings));
        var fit = FitDecoder.Decode(reply.Body);
        Assert.Equal(2, fit.Steps[0].TargetType);   // open
        Assert.Null(fit.Steps[0].CustomLow);
        Assert.Equal(2, fit.Steps[1].TargetType);
        Assert.Equal(4, fit.Steps[2].TargetType);   // lo step con target assoluto non dipende dalle soglie
        Assert.Equal(1120u, fit.Steps[2].CustomLow);
    }

    [Fact]
    public async Task WhenAnalyticsIsDown_TheExportIs200_WithOpenTargetsAndTheWarnings_NeverA500()
    {
        await using var rig = await TemplateRig.StartAsync(db);   // nessun analytics: porta chiusa
        var user = Guid.NewGuid();
        var relative = await CreateTemplateAsync(rig, user, "Offline", "ride", RidePowerDocument);
        var absolute = await CreateTemplateAsync(rig, user, "Assoluto", "ride", RideAbsoluteDocument);

        var down = await rig.GetBytesAsync(user, TemplateUrl(relative));
        var complete = await rig.GetBytesAsync(user, TemplateUrl(absolute));

        AssertDownload(down, "Offline.fit");
        Assert.Equal("analytics-unavailable,thresholds-missing,unresolved-target", down.Header(Warnings));
        Assert.Equal(2, FitDecoder.Decode(down.Body).Steps[0].TargetType);
        // nessuno step non risolto: il file e' completo anche senza analytics e non c'e' nulla da segnalare
        AssertDownload(complete, "Assoluto.fit");
        Assert.Null(complete.Header(Warnings));
        Assert.Equal((4, 1200u, 1210u), (FitDecoder.Decode(complete.Body).Steps[0].TargetType!.Value, FitDecoder.Decode(complete.Body).Steps[0].CustomLow!.Value, FitDecoder.Decode(complete.Body).Steps[0].CustomHigh!.Value));
    }

    [Fact]
    public async Task AWorkoutWithoutRelativeTargets_DoesNotCallAnalytics_AndOneWithRelativeTargetsDoes()
    {
        await using var rig = await TemplateRig.StartAsync(db, SyntheticAnalytics.Full());
        var user = Guid.NewGuid();
        var absolute = await CreateTemplateAsync(rig, user, "Assoluto", "ride", RideAbsoluteDocument);
        var relative = await CreateTemplateAsync(rig, user, "Relativo", "ride", RidePowerDocument);

        Assert.Equal(200, (await rig.GetBytesAsync(user, TemplateUrl(absolute))).Code);
        Assert.Empty(rig.Analytics!.Requests);
        Assert.Equal(200, (await rig.GetBytesAsync(user, TemplateUrl(relative))).Code);
        Assert.Equal(2, rig.Analytics.Requests.Count);
    }

    [Fact]
    public async Task RunAndSwimTemplates_ExportTheirSportWithSpeedTargets()
    {
        await using var rig = await TemplateRig.StartAsync(db, SyntheticAnalytics.Full());
        var user = Guid.NewGuid();
        var run = await CreateTemplateAsync(rig, user, "Ripetute", "run", TemplateSamples.Ac001Document);
        var swim = await CreateTemplateAsync(rig, user, "Vasche", "swim", TemplateSamples.SwimDocument);

        var runFit = FitDecoder.Decode((await rig.GetBytesAsync(user, TemplateUrl(run))).Body);
        var swimFit = FitDecoder.Decode((await rig.GetBytesAsync(user, TemplateUrl(swim))).Body);

        Assert.Equal(1, runFit.Sport);
        Assert.Equal(5, runFit.Steps.Count);                       // riscaldamento, lavoro, recupero, ripetizione, defaticamento
        Assert.Equal((0, 4000u, 5000u), (runFit.Steps[1].TargetType!.Value, runFit.Steps[1].CustomLow!.Value, runFit.Steps[1].CustomHigh!.Value));   // zona 4: 250-200 s/km
        Assert.Equal(5, swimFit.Sport);
        // riscaldamento 400 m (zona 2: 120-110 s/100 m = 0,833-0,909 m/s), 8 x (100 m + 20 s), ripetizione
        Assert.Equal((1, 40_000u, 0, 833u, 909u), (swimFit.Steps[0].DurationType!.Value, swimFit.Steps[0].DurationValue!.Value, swimFit.Steps[0].TargetType!.Value, swimFit.Steps[0].CustomLow!.Value, swimFit.Steps[0].CustomHigh!.Value));
        Assert.Equal((1, 10_000u), (swimFit.Steps[1].DurationType!.Value, swimFit.Steps[1].DurationValue!.Value));
        Assert.Equal((0, 20_000u), (swimFit.Steps[2].DurationType!.Value, swimFit.Steps[2].DurationValue!.Value));
        Assert.Equal((6, 1u, 8u), (swimFit.Steps[3].DurationType!.Value, swimFit.Steps[3].DurationValue!.Value, swimFit.Steps[3].TargetValue!.Value));
        Assert.Equal(2, swimFit.Steps[3].TargetType);
        Assert.Equal(2, runFit.Steps[3].TargetType);   // anche la ripetizione del template di corsa
    }

    // ---------- AC-020 ----------

    [Fact]
    public async Task Ac020_AMultisportTemplate_ExportsOneFilePerSportSegment()
    {
        await using var rig = await TemplateRig.StartAsync(db, SyntheticAnalytics.Full());
        var user = Guid.NewGuid();
        var id = await CreateTemplateAsync(rig, user, "Triathlon", "multisport", TemplateSamples.TriathlonDocument);

        var swim = await rig.GetBytesAsync(user, TemplateUrl(id, "?segment=0"));
        var ride = await rig.GetBytesAsync(user, TemplateUrl(id, "?segment=1"));
        var run = await rig.GetBytesAsync(user, TemplateUrl(id, "?segment=2"));

        AssertDownload(swim, "Triathlon-1-swim.fit");
        AssertDownload(ride, "Triathlon-2-ride.fit");
        AssertDownload(run, "Triathlon-3-run.fit");
        var (s, r, u) = (FitDecoder.Decode(swim.Body), FitDecoder.Decode(ride.Body), FitDecoder.Decode(run.Body));
        Assert.Equal([5, 2, 1], [s.Sport, r.Sport, u.Sport]);
        Assert.All(new[] { s, r, u }, f => Assert.Single(f.Steps));   // le transizioni non sono passi: un solo passo per segmento
        Assert.Equal((1, 75_000u, 0, 1000u), (s.Steps[0].DurationType!.Value, s.Steps[0].DurationValue!.Value, s.Steps[0].TargetType!.Value, s.Steps[0].CustomLow!.Value));   // 750 m a 100 s/100 m
        Assert.Equal((0, 3_600_000u, 4, 1200u), (r.Steps[0].DurationType!.Value, r.Steps[0].DurationValue!.Value, r.Steps[0].TargetType!.Value, r.Steps[0].CustomLow!.Value));
        Assert.Equal((1, 500_000u, 0, 3333u), (u.Steps[0].DurationType!.Value, u.Steps[0].DurationValue!.Value, u.Steps[0].TargetType!.Value, u.Steps[0].CustomLow!.Value));
    }

    [Theory]
    [InlineData("", "segment-required")]
    [InlineData("?segment=3", "invalid-segment")]
    [InlineData("?segment=-1", "invalid-segment")]
    [InlineData("?segment=abc", "invalid-segment")]
    [InlineData("?segment=1.0", "invalid-segment")]
    [InlineData("?segment=01", "invalid-segment")]
    [InlineData("?segment=", "invalid-segment")]
    [InlineData("?segment=99999999999999999999", "invalid-segment")]
    [InlineData("?segment=0&segment=1", "invalid-segment")]
    public async Task AMultisportExport_NeedsAValidSegment_ForTemplatesAndEntries(string query, string code)
    {
        await using var rig = await TemplateRig.StartAsync(db, SyntheticAnalytics.Full());
        var user = Guid.NewGuid();
        var template = await CreateTemplateAsync(rig, user, "Triathlon", "multisport", TemplateSamples.TriathlonDocument);
        var entry = await CreateEntryAsync(rig, user, "Gara", "multisport", TemplateSamples.TriathlonDocument);

        AssertProblem(await rig.GetBytesAsync(user, TemplateUrl(template, query)), 400, code);
        AssertProblem(await rig.GetBytesAsync(user, EntryUrl(entry, query)), 400, code);
        Assert.Empty(rig.Analytics!.Requests);   // gli errori di richiesta non chiamano analytics
    }

    [Theory]
    [InlineData("?segment=0")]
    [InlineData("?segment=abc")]
    [InlineData("?segment=")]
    public async Task ASegment_OnASingleSportWorkout_IsRejected(string query)
    {
        await using var rig = await TemplateRig.StartAsync(db, SyntheticAnalytics.Full());
        var user = Guid.NewGuid();
        var template = await CreateTemplateAsync(rig, user, "Corsa", "run", TemplateSamples.MinimalDocument);
        var entry = await CreateEntryAsync(rig, user, "Corsa", "run", TemplateSamples.MinimalDocument);

        AssertProblem(await rig.GetBytesAsync(user, TemplateUrl(template, query)), 400, "segment-not-applicable");
        AssertProblem(await rig.GetBytesAsync(user, EntryUrl(entry, query)), 400, "segment-not-applicable");
    }

    // ---------- voci di calendario ----------

    [Fact]
    public async Task ACalendarEntry_ExportsItsOwnSnapshot_NotTheCurrentTemplate_AndNamesTheFileAfterTheEntry()
    {
        await using var rig = await TemplateRig.StartAsync(db, SyntheticAnalytics.Full());
        var user = Guid.NewGuid();
        var template = await rig.CreateAsync(user, TemplateSamples.Ac001("Modello"));
        var created = await rig.CreateEntryAsync(user, CalendarSamples.FromTemplate(CalendarSamples.D(CalendarSamples.Today), template.Id, "Il mio titolo"));
        var entryId = created.Id;

        // il template cambia dopo lo snapshot (REQ-019): la voce no
        var replaced = await rig.PutAsync(user, template.Id, TemplateSamples.Body("Modello", "run", TemplateSamples.MinimalDocument), template.ETag);
        Assert.Equal(200, replaced.Code);

        var entryFile = await rig.GetBytesAsync(user, EntryUrl(entryId));
        var templateFile = await rig.GetBytesAsync(user, TemplateUrl(template.Id));

        AssertDownload(entryFile, "Il-mio-titolo.fit");
        Assert.Equal("\"1\"", entryFile.Header("ETag"));
        Assert.Equal("Il mio titolo", FitDecoder.Decode(entryFile.Body).WorkoutName);
        Assert.Equal(5, FitDecoder.Decode(entryFile.Body).Steps.Count);       // Ac001: 4 passi e la ripetizione
        Assert.Single(FitDecoder.Decode(templateFile.Body).Steps);            // il template ora ha un solo passo
    }

    [Fact]
    public async Task AMultisportCalendarEntry_ExportsOneFilePerSegment()
    {
        await using var rig = await TemplateRig.StartAsync(db, SyntheticAnalytics.Full());
        var user = Guid.NewGuid();
        var entry = await CreateEntryAsync(rig, user, "Gara", "multisport", TemplateSamples.TriathlonDocument);

        var sports = new List<int?>();
        foreach (var segment in new[] { 0, 1, 2 })
        {
            var reply = await rig.GetBytesAsync(user, EntryUrl(entry, $"?segment={segment}"));
            Assert.Equal(200, reply.Code);
            sports.Add(FitDecoder.Decode(reply.Body).Sport);
        }

        Assert.Equal([5, 2, 1], sports);
    }

    // ---------- isolamento e identita' ----------

    [Fact]
    public async Task AForeignOrUnknownResource_IsTheSame404_EvenWithABadSegment_AndTheUserNeverComesFromTheQuery()
    {
        await using var rig = await TemplateRig.StartAsync(db, SyntheticAnalytics.Full());
        var owner = Guid.NewGuid();
        var stranger = Guid.NewGuid();
        var template = await CreateTemplateAsync(rig, owner, "Mio", "ride", RidePowerDocument);
        var entry = await CreateEntryAsync(rig, owner, "Mia", "run", TemplateSamples.Ac001Document);

        foreach (var (foreign, unknown, code) in new[]
        {
            (TemplateUrl(template), TemplateUrl(Guid.NewGuid()), "template-not-found"),
            (TemplateUrl(template, "?segment=abc"), TemplateUrl(Guid.NewGuid(), "?segment=abc"), "template-not-found"),
            (TemplateUrl(template, $"?userId={owner}"), TemplateUrl(Guid.NewGuid(), $"?userId={owner}"), "template-not-found"),
            (EntryUrl(entry), EntryUrl(Guid.NewGuid()), "entry-not-found"),
            (EntryUrl(entry, "?segment=0"), EntryUrl(Guid.NewGuid(), "?segment=0"), "entry-not-found"),
            (EntryUrl(entry, $"?userId={owner}"), EntryUrl(Guid.NewGuid(), $"?userId={owner}"), "entry-not-found"),
        })
        {
            var a = await rig.GetBytesAsync(stranger, foreign);
            var b = await rig.GetBytesAsync(stranger, unknown);
            AssertProblem(a, 404, code);
            AssertProblem(b, 404, code);
            Assert.Equal(b.AsText().Stable, a.AsText().Stable);
        }

        // il proprietario la scarica
        Assert.Equal(200, (await rig.GetBytesAsync(owner, TemplateUrl(template))).Code);
        Assert.Equal(200, (await rig.GetBytesAsync(owner, EntryUrl(entry))).Code);
        // e analytics non e' stato interpellato per le richieste respinte: solo le due letture del proprietario (profilo e zone)
        Assert.Equal(4, rig.Analytics!.Requests.Count);
    }

    [Fact]
    public async Task WithoutAValidToken_TheExportIs401_NotLeakingAnything()
    {
        await using var rig = await TemplateRig.StartAsync(db, SyntheticAnalytics.Full());
        var user = Guid.NewGuid();
        var template = await CreateTemplateAsync(rig, user, "Mio", "ride", RideAbsoluteDocument);

        Assert.Equal(401, (await rig.GetBytesAsync(null, TemplateUrl(template))).Code);
        Assert.Equal(401, (await rig.GetBytesAsync(null, EntryUrl(Guid.NewGuid()))).Code);
        Assert.Equal(401, (await rig.GetBytesAsync(user, TemplateUrl(template), ApiAudiences.Analytics)).Code);
    }

    // ---------- errori di dato ----------

    [Fact]
    public async Task AStoredDocumentThatCannotBeRead_Is500WithAFixedCode_AndTooManyStepsIs422()
    {
        await using var rig = await TemplateRig.StartAsync(db, SyntheticAnalytics.Full());
        var user = Guid.NewGuid();
        var broken = Guid.NewGuid();
        var big = Guid.NewGuid();
        await CalendarSql.SeedEntryAsync(db, user, CalendarSamples.Today, id: broken, document: """{"schemaVersion":1,"sport":"run","bogus":true}""");
        var steps = string.Join(",", Enumerable.Repeat("""{"type":"step","kind":"work","duration":{"kind":"time","value":10}}""", FitWorkoutWriter.MaxSteps + 1));
        await CalendarSql.SeedEntryAsync(db, user, CalendarSamples.Today, id: big, document: $$"""{"schemaVersion":1,"sport":"run","nodes":[{{steps}}]}""");

        AssertProblem(await rig.GetBytesAsync(user, EntryUrl(broken)), 500, "stored-document-invalid");
        var tooMany = await rig.GetBytesAsync(user, EntryUrl(big));
        AssertProblem(tooMany, 422, "too-many-steps");
        Assert.DoesNotContain(user.ToString(), tooMany.AsText().Body, StringComparison.OrdinalIgnoreCase);
    }

    // ---------- nomi ostili, privacy, determinismo ----------

    [Fact]
    public async Task AHostileTemplateName_NeverReachesAHeaderRaw_NorBreaksTheFile()
    {
        await using var rig = await TemplateRig.StartAsync(db, SyntheticAnalytics.Full());
        var user = Guid.NewGuid();
        var hostile = "../../a\"b\r\nX-Injected: y\r\n\r\nBODY ‮日本";
        var id = await CreateTemplateAsync(rig, user, hostile, "ride", RideAbsoluteDocument);

        var reply = await rig.GetBytesAsync(user, TemplateUrl(id));

        Assert.Equal(200, reply.Code);
        Assert.DoesNotContain("X-Injected", reply.Headers.Keys);
        var disposition = reply.Header("Content-Disposition")!;
        Assert.Matches(DispositionShape(), disposition);
        Assert.DoesNotContain("..", disposition, StringComparison.Ordinal);
        Assert.All(reply.Headers.Values, v => Assert.DoesNotContain(v, c => c is '\r' or '\n'));
        var name = FitDecoder.Decode(reply.Body).WorkoutName!;
        Assert.DoesNotContain(name, char.IsControl);
        Assert.True(Encoding.UTF8.GetByteCount(name) <= FitWorkoutWriter.MaxNameBytes);
    }

    [Fact]
    public async Task PrivacyOfTheExport_NoThresholdsOrIdentifiersInLogsOrHeaders_OnlyCodesInTheWarnings()
    {
        const string secretFtp = "273.7";
        var profile = $$"""{"asOf":"2026-06-10","kinds":[{"kind":"ftp","unit":"W","inForce":{"id":"11111111-1111-1111-1111-111111111111","kind":"ftp","validFrom":"2026-01-01","valueNumber":{{secretFtp}},"valueText":null},"history":[]}],"pendingProposals":[]}""";
        var logs = new CapturingLogs();
        await using var rig = await TemplateRig.StartAsync(db, SyntheticAnalytics.WithData(profile, SyntheticAnalytics.EmptyZones), logs, traceLogs: true);
        var user = Guid.NewGuid();
        var id = await CreateTemplateAsync(rig, user, "TitoloSegretoXyz", "ride", RidePowerDocument);

        var reply = await rig.GetBytesAsync(user, TemplateUrl(id));

        Assert.Equal(200, reply.Code);
        Assert.Equal(1260u, FitDecoder.Decode(reply.Body).Steps[1].CustomLow);   // 95% di 273,7 W = 260 W: la soglia e' usata nel file...
        // ...ma non compare mai fuori dal file
        Assert.Matches(@"^[a-z]+(-[a-z]+)*(,[a-z]+(-[a-z]+)*)*$", reply.Header(Warnings)!);
        foreach (var (name, value) in reply.Headers)
        {
            Assert.DoesNotContain(secretFtp, value, StringComparison.Ordinal);
            Assert.DoesNotContain(user.ToString(), value, StringComparison.OrdinalIgnoreCase);
            if (name != "Content-Disposition")
            {
                Assert.DoesNotContain("TitoloSegretoXyz", value, StringComparison.Ordinal);
            }
        }

        var all = string.Join("\n", logs.Entries);
        Assert.DoesNotContain(secretFtp, all, StringComparison.Ordinal);
        Assert.DoesNotContain("TitoloSegretoXyz", all, StringComparison.Ordinal);
        Assert.DoesNotContain(user.ToString(), all, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(user.ToString("N"), all, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(rig.LastToken!, all, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheSameExport_IsDeterministic_AndOnlyTheCreationTimeFollowsTheClock()
    {
        await using var rig = await TemplateRig.StartAsync(db, SyntheticAnalytics.Full());
        var user = Guid.NewGuid();
        var id = await CreateTemplateAsync(rig, user, "Fisso", "ride", RidePowerDocument);

        var first = await rig.GetBytesAsync(user, TemplateUrl(id));
        var second = await rig.GetBytesAsync(user, TemplateUrl(id));
        rig.Clock.Advance(TimeSpan.FromHours(5));
        var later = await rig.GetBytesAsync(user, TemplateUrl(id));

        Assert.Equal(first.Body, second.Body);
        Assert.NotEqual(first.Body, later.Body);
        Assert.Equal<System.DateTime?>(TemplateRig.DefaultNow.UtcDateTime, FitDecoder.Decode(first.Body).TimeCreated);
        Assert.Equal<System.DateTime?>(TemplateRig.DefaultNow.UtcDateTime.AddHours(5), FitDecoder.Decode(later.Body).TimeCreated);
    }
}
