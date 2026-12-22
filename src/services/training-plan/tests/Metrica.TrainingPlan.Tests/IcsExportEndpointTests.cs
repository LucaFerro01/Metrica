using System.Diagnostics;
using System.Text;
using Metrica.TestInfrastructure;
using Metrica.TrainingPlan.Core.Tests;

namespace Metrica.TrainingPlan.Tests;

/// <summary>
/// <c>GET /calendar/export.ics?from=&amp;to=</c> (REQ-032; AC-021): intestazioni, un evento di giorno intero per voce con UID stabile, testi ostili sanificati
/// (nessuna riga o proprieta' iniettata), totali come quelli del calendario (parziali omessi), intervallo e codici d'errore come <c>GET /calendar</c>,
/// isolamento tra utenti, documento illeggibile, tetto di 5000 voci e privacy. Il file si rilegge con il lettore ICS di prova del Core (struttura, CRLF, 75 ottetti, UTF-8).
/// </summary>
[Collection(InfrastructureCollection.Name)]
[Trait("Area", "IcsExport")]
public sealed class IcsExportEndpointTests(TimescaleFixture db)
{
    private const string Monday = "2026-09-14";
    private const string Wednesday = "2026-09-16";
    private const string Sunday = "2026-09-20";

    private static readonly string[] EventProperties = ["UID", "DTSTAMP", "DTSTART", "DTEND", "SUMMARY", "DESCRIPTION", "TRANSP"];
    private static readonly string[] CalendarProperties = ["VERSION", "PRODID", "CALSCALE", "METHOD"];

    private static string Url(string from, string to) => $"/calendar/export.ics?from={from}&to={to}";

    private static IcsComponent Parse(BinaryReply reply)
    {
        Assert.Equal(200, reply.Code);
        return IcsTestReader.Parse(reply.Body);
    }

    private static void AssertDownloadHeaders(BinaryReply reply)
    {
        Assert.Equal(200, reply.Code);
        Assert.Equal("text/calendar", reply.ContentType);
        Assert.Equal("text/calendar; charset=utf-8", reply.Header("Content-Type"));
        Assert.Equal("attachment; filename=\"metrica-calendario.ics\"", reply.Header("Content-Disposition"));
        Assert.Equal("no-store", reply.Header("Cache-Control"));
        Assert.Equal("nosniff", reply.Header("X-Content-Type-Options"));
        Assert.Null(reply.Header("ETag"));
    }

    /// <summary>Ogni VEVENT ha ESATTAMENTE le proprieta' attese (nessuna iniettata) e il calendario solo le sue quattro.</summary>
    private static void AssertStructure(IcsComponent calendar, int events)
    {
        Assert.Equal("VCALENDAR", calendar.Name);
        Assert.Equal(CalendarProperties, calendar.Properties.Select(p => p.Name));
        Assert.Equal(events, calendar.Children.Count);
        Assert.All(calendar.Children, child =>
        {
            Assert.Equal("VEVENT", child.Name);
            Assert.Empty(child.Children);
            Assert.Equal(EventProperties, child.Properties.Select(p => p.Name));
        });
    }

    private static string Value(IcsComponent vevent, string name) => vevent.Properties.Single(p => p.Name == name).RawValue;

    private static string Text(IcsComponent vevent, string name) => IcsTestReader.Unescape(Value(vevent, name));

    // ---------- AC-021 ----------

    [Fact]
    public async Task Ac021_AWeekWithSeveralWorkouts_OneAllDayEventEach_StableUids_AndSanitisedTexts()
    {
        await using var rig = await TemplateRig.StartAsync(db, SyntheticAnalytics.Full());
        var user = Guid.NewGuid();
        var a = await rig.CreateEntryAsync(user, CalendarSamples.NewEntry(Monday, "Lento", "run", TemplateSamples.MinimalDocument));
        var b = await rig.CreateEntryAsync(user, CalendarSamples.NewEntry(Wednesday, "Ripetute 5x3", "run", TemplateSamples.Ac001Document));
        var hostile = await rig.CreateEntryAsync(user, CalendarSamples.NewEntry(Wednesday, "Soglia;\r\nSUMMARY:Falso, evento\nX-INIETTATA:1", "ride", TemplateSamples.RideDocument));
        var multi = await rig.CreateEntryAsync(user, CalendarSamples.NewEntry(Sunday, "Triathlon", "multisport", TemplateSamples.TriathlonDocument));

        var first = await rig.GetBytesAsync(user, Url(Monday, Sunday));
        var second = await rig.GetBytesAsync(user, Url(Monday, Sunday));

        AssertDownloadHeaders(first);
        var calendar = Parse(first);
        AssertStructure(calendar, 4);

        // Rigenerato: stessi byte e quindi stessi UID; gli UID sono tutti diversi e non contengono l'id della voce.
        Assert.Equal(first.Body, second.Body);
        var uids = calendar.Children.Select(e => Value(e, "UID")).ToList();
        Assert.Equal(4, uids.Distinct().Count());
        Assert.All(uids, uid =>
        {
            Assert.EndsWith("@metrica", uid, StringComparison.Ordinal);
            foreach (var id in new[] { a.Id, b.Id, hostile.Id, multi.Id })
            {
                Assert.DoesNotContain(id.ToString("N"), uid, StringComparison.OrdinalIgnoreCase);
            }
        });

        // Giorno intero: DTSTART;VALUE=DATE e DTEND il giorno dopo; ordine per giorno.
        Assert.Equal(["20260914", "20260916", "20260916", "20260920"], calendar.Children.Select(e => Value(e, "DTSTART")));
        Assert.All(calendar.Children, e => Assert.Equal("VALUE=DATE", e.Properties.Single(p => p.Name == "DTSTART").Params));
        Assert.Equal(["20260915", "20260917", "20260917", "20260921"], calendar.Children.Select(e => Value(e, "DTEND")));

        var byTitle = calendar.Children.ToDictionary(e => Text(e, "SUMMARY"));
        Assert.Equal(4, byTitle.Count);
        Assert.Contains("Lento", byTitle.Keys);
        Assert.Contains("Ripetute 5x3", byTitle.Keys);
        Assert.Contains("Soglia;\nSUMMARY:Falso, evento\nX-INIETTATA:1", byTitle.Keys);   // il testo c'e' tutto, ma come testo di SUMMARY (LF escapato, ';' e ',' escapati)
        Assert.Contains("Triathlon", byTitle.Keys);

        // Descrizione: sport, durata, distanza e carico come il calendario (AC-007: 2700 s, 9150 m, 56,9 TSS per Ac001).
        var description = Text(byTitle["Ripetute 5x3"], "DESCRIPTION").Split('\n');
        Assert.Equal(["Sport: Corsa", "Durata: 0:45", "Distanza: 9.15 km", "Carico pianificato: 57 TSS"], description);
        var multisport = Text(byTitle["Triathlon"], "DESCRIPTION").Split('\n');
        Assert.Equal("Sport: Multisport", multisport[0]);
    }

    [Fact]
    public async Task EveryEventKeepsTheSameUid_WhenOtherEntriesAreAddedOrTitlesAreEdited()
    {
        await using var rig = await TemplateRig.StartAsync(db, SyntheticAnalytics.Full());
        var user = Guid.NewGuid();
        var a = await rig.CreateEntryAsync(user, CalendarSamples.Run(Monday, "Primo"));
        var before = Parse(await rig.GetBytesAsync(user, Url(Monday, Sunday))).Children.Single();

        await rig.CreateEntryAsync(user, CalendarSamples.Run(Wednesday, "Altro"));
        Assert.Equal(200, (await rig.PutEntryAsync(user, a.Id, CalendarSamples.Replace("Primo, rinominato", "run", TemplateSamples.MinimalDocument), a.ETag)).Code);
        var after = Parse(await rig.GetBytesAsync(user, Url(Monday, Sunday))).Children.Single(e => Value(e, "DTSTART") == "20260914");

        Assert.Equal(Value(before, "UID"), Value(after, "UID"));
        Assert.Equal("Primo, rinominato", Text(after, "SUMMARY"));
    }

    // ---------- testi ostili a livello di endpoint ----------

    public static TheoryData<string> HostileTitles() =>
    [
        "x\r\nATTENDEE:mailto:vittima@example.com",
        "x\nEND:VEVENT\nBEGIN:VEVENT\nUID:iniettato",
        "x\rDTSTART:19700101",
        "a;b,c\\d;ALARM=1",
        "x\u2028ORGANIZER:mailto:a@example.com\u2029ATTACH:http://example.com",
        "x\u0085URL:http://example.com\u000bX-A:1\u000cX-B:2",
        "\u202Etxt.ics\u202C \u200Bzero\u200D width \uFEFF bom",
        "emoji \U0001F600\U0001F3C3 e accenti \u00E0\u00E8\u00EC\u00F2\u00F9 \u65E5\u672C\u8A9E",
        "BEGIN:VCALENDAR\r\nEND:VCALENDAR",
        "\r\n\r\n",
        new string('Z', 120),
        string.Concat(Enumerable.Repeat("\u00E0\u65E5\U0001F600;,", 20)),
    ];

    [Theory]
    [MemberData(nameof(HostileTitles))]
    public async Task AHostileTitle_NeverChangesTheStructureOfTheFile(string title)
    {
        await using var rig = await TemplateRig.StartAsync(db, SyntheticAnalytics.Full());
        var user = Guid.NewGuid();
        var created = await rig.PostEntryAsync(user, CalendarSamples.NewEntry(Monday, title, "run", TemplateSamples.MinimalDocument));
        if (created.Code != 201)
        {
            // Il servizio puo' rifiutare un titolo alla creazione (es. solo spazi): allora non c'e' nulla da esportare e il file e' vuoto.
            Assert.Equal(400, created.Code);
        }

        var reply = await rig.GetBytesAsync(user, Url(Monday, Sunday));
        var calendar = Parse(reply);
        var expected = created.Code == 201 ? 1 : 0;
        AssertStructure(calendar, expected);

        // Righe fisiche del file grezzo: nessuna riga iniettata dal titolo (una riga ripiegata comincia con uno spazio e non conta).
        var lines = Encoding.UTF8.GetString(reply.Body).Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(1, lines.Count(l => l == "BEGIN:VCALENDAR"));
        Assert.Equal(1, lines.Count(l => l == "END:VCALENDAR"));
        Assert.Equal(expected, lines.Count(l => l == "BEGIN:VEVENT"));
        Assert.Equal(expected, lines.Count(l => l == "END:VEVENT"));
        Assert.DoesNotContain(lines, l => l.StartsWith("ATTENDEE", StringComparison.Ordinal) || l.StartsWith("ORGANIZER", StringComparison.Ordinal)
            || l.StartsWith("URL", StringComparison.Ordinal) || l.StartsWith("ATTACH", StringComparison.Ordinal) || l.StartsWith("X-", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AHostileTitle_IsKeptAsPlainSummaryText_AfterUnescapingEachLogicalLine()
    {
        await using var rig = await TemplateRig.StartAsync(db, SyntheticAnalytics.Full());
        var user = Guid.NewGuid();
        await rig.CreateEntryAsync(user, CalendarSamples.NewEntry(Monday, "x\r\nATTENDEE:mailto:vittima@example.com\u2028URL:http://example.com", "run", TemplateSamples.MinimalDocument));

        var calendar = Parse(await rig.GetBytesAsync(user, Url(Monday, Monday)));

        AssertStructure(calendar, 1);
        var summary = Text(calendar.Children[0], "SUMMARY");
        Assert.DoesNotContain('\r', summary);
        Assert.DoesNotContain('\u2028', summary);
        Assert.Equal("x\nATTENDEE:mailto:vittima@example.com" + "URL:http://example.com", summary);   // i separatori di riga Unicode sono rimossi; l'LF resta come testo escapato
    }

    // ---------- totali come il calendario ----------

    [Fact]
    public async Task WithoutAnalytics_OnlyCompleteTotalsAreWritten_PartialOnesAreOmitted_NeverACompleteLookingNumber()
    {
        await using var rig = await TemplateRig.StartAsync(db);   // analytics non raggiungibile: soglie e zone vuote
        var user = Guid.NewGuid();
        await rig.CreateEntryAsync(user, CalendarSamples.NewEntry(Monday, "Ripetute", "run", TemplateSamples.Ac001Document));
        await rig.CreateEntryAsync(user, CalendarSamples.NewEntry(Wednesday, "Minimo", "run", TemplateSamples.MinimalDocument));

        var reply = await rig.GetBytesAsync(user, Url(Monday, Sunday));

        var calendar = Parse(reply);
        AssertStructure(calendar, 2);
        var ripetute = Text(calendar.Children[0], "DESCRIPTION").Split('\n');
        Assert.Equal(["Sport: Corsa", "Durata: 0:45"], ripetute);   // distanza e carico dipendono da zone assenti: parziali, omessi
        var minimo = Text(calendar.Children[1], "DESCRIPTION").Split('\n');
        Assert.Equal(["Sport: Corsa", "Durata: 0:10", "Distanza: 1.8 km"], minimo);   // 600 s a 3 m/s: completi anche senza soglie; il carico richiede le soglie
    }

    [Fact]
    public async Task TheTotalsAreTheSameNumbersAsTheCalendarList()
    {
        await using var rig = await TemplateRig.StartAsync(db, SyntheticAnalytics.Full());
        var user = Guid.NewGuid();
        await rig.CreateEntryAsync(user, CalendarSamples.NewEntry(Monday, "Ripetute", "run", TemplateSamples.Ac001Document));
        var list = await rig.CalendarAsync(user, Monday, Monday);
        var planned = list.Json.GetProperty("entries")[0].GetProperty("planned");

        var calendar = Parse(await rig.GetBytesAsync(user, Url(Monday, Monday)));

        var lines = Text(calendar.Children[0], "DESCRIPTION").Split('\n');
        Assert.Contains($"Carico pianificato: {Math.Round(planned.GetProperty("loadTss").GetDouble(), MidpointRounding.AwayFromZero):0} TSS", lines);
        Assert.Contains($"Distanza: {(planned.GetProperty("distanceMeters").GetDouble() / 1000).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)} km", lines);
    }

    // ---------- intervallo e codici (come GET /calendar) ----------

    [Fact]
    public async Task TheRangeRulesAndTheProblemCodes_AreTheOnesOfTheCalendarList()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        string[] queries =
        [
            "",
            "?from=2026-09-01",
            "?to=2026-09-01",
            "?from=2026-09-01&to=",
            "?from=01/09/2026&to=2026-09-02",
            "?from=2026-09-01&to=2026-9-2",
            "?from=2026-09-01&from=2026-09-02&to=2026-09-03",
            "?from=2026-02-30&to=2026-03-01",
            "?from=2026-09-02&to=2026-09-01",
            "?from=2028-01-01&to=2026-01-01",   // invertito E troppo grande: invalid-range
            "?from=2026-01-01&to=2027-01-02",   // 367 giorni
            "?from=2026-01-01&to=2027-01-01",   // 366: ok
            "?from=2024-01-01&to=2024-12-31",   // 366 bisestile: ok
            "?from=2026-09-01&to=2026-09-01",   // un giorno: ok
        ];

        foreach (var query in queries)
        {
            var ics = await rig.SendAsync(user, HttpMethod.Get, "/calendar/export.ics" + query);
            var list = await rig.SendAsync(user, HttpMethod.Get, "/calendar" + query);
            Assert.Equal(list.Code, ics.Code);
            if (list.Code != 200)
            {
                Assert.Equal("application/problem+json", ics.ContentType);
                Assert.Equal(list.ProblemCode, ics.ProblemCode);
                Assert.Equal(list.Stable, ics.Stable);
            }
            else
            {
                Assert.Equal("text/calendar", ics.ContentType);
            }
        }

        var tooLarge = await rig.GetAsync(user, Url("2026-01-01", "2027-01-02"));
        Assert.Equal("range-too-large", tooLarge.ProblemCode);
        Assert.DoesNotContain("2027", tooLarge.Body, StringComparison.Ordinal);
        Assert.Null(tooLarge.Headers.GetValueOrDefault("Content-Disposition"));
    }

    [Fact]
    public async Task ARequestWithoutAValidToken_Is401_AndNeverReturnsAFile()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();

        var anonymous = await rig.GetBytesAsync(null, Url(Monday, Sunday));
        var wrongAudience = await rig.GetBytesAsync(user, Url(Monday, Sunday), audience: "metrica-analytics");

        Assert.Equal(401, anonymous.Code);
        Assert.Equal(401, wrongAudience.Code);
        Assert.Null(anonymous.Header("Content-Disposition"));
    }

    [Fact]
    public async Task AnEmptyRange_IsAValidCalendarWithNoEvents()
    {
        await using var rig = await TemplateRig.StartAsync(db);

        var reply = await rig.GetBytesAsync(Guid.NewGuid(), Url(Monday, Sunday));

        AssertDownloadHeaders(reply);
        AssertStructure(Parse(reply), 0);
    }

    // ---------- isolamento ----------

    [Fact]
    public async Task AnotherUsersEntries_NeverAppearInTheFile()
    {
        await using var rig = await TemplateRig.StartAsync(db, SyntheticAnalytics.Full());
        var owner = Guid.NewGuid();
        var other = Guid.NewGuid();
        await rig.CreateEntryAsync(owner, CalendarSamples.Run(Monday, "TitoloDelProprietarioK3"));
        await rig.CreateEntryAsync(other, CalendarSamples.Run(Monday, "TitoloDellAltro"));

        var mine = await rig.GetBytesAsync(owner, Url(Monday, Sunday));
        var theirs = await rig.GetBytesAsync(other, Url(Monday, Sunday));

        Assert.Equal(["TitoloDelProprietarioK3"], Parse(mine).Children.Select(e => Text(e, "SUMMARY")));
        Assert.Equal(["TitoloDellAltro"], Parse(theirs).Children.Select(e => Text(e, "SUMMARY")));
        Assert.DoesNotContain("TitoloDelProprietarioK3", Encoding.UTF8.GetString(theirs.Body), StringComparison.Ordinal);
    }

    // ---------- documento illeggibile ----------

    [Fact]
    public async Task OneStoredDocumentThatCannotBeRead_Is500StoredDocumentInvalid_ForTheWholeExport_WithNoData()
    {
        await using var rig = await TemplateRig.StartAsync(db, SyntheticAnalytics.Full());
        var user = Guid.NewGuid();
        await rig.CreateEntryAsync(user, CalendarSamples.Run(Monday, "Buona"));
        await CalendarSql.SeedEntryAsync(db, user, DateOnly.Parse(Wednesday), "SegretoK9", "run", """{"schemaVersion":1,"sport":"run","nodes":"rotto-Q7"}""");

        var reply = await rig.GetBytesAsync(user, Url(Monday, Sunday));

        Assert.Equal(500, reply.Code);
        Assert.Equal("application/problem+json", reply.ContentType);
        Assert.Null(reply.Header("Content-Disposition"));
        var body = reply.AsText();
        Assert.Equal("stored-document-invalid", body.ProblemCode);
        Assert.DoesNotContain("SegretoK9", body.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("rotto-Q7", body.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("Buona", body.Body, StringComparison.Ordinal);
        Assert.Equal("stored-document-invalid", (await rig.CalendarAsync(user, Monday, Sunday)).ProblemCode);   // come la lettura del calendario
    }

    // ---------- tetto di 5000 voci e prestazioni ----------

    [Fact]
    public async Task A366DayRangeWith5000Entries_IsExportedInFull_WhileStayingFast()
    {
        await using var rig = await TemplateRig.StartAsync(db, SyntheticAnalytics.Full());
        var user = Guid.NewGuid();
        await CalendarSql.SeedManyAsync(db, user, 5000);   // il tetto del servizio (REQ-042): giorni da 2026-01-01 su 300 giorni
        await rig.GetBytesAsync(user, Url("2026-01-01", "2026-01-02"));   // riscaldamento

        var stopwatch = Stopwatch.StartNew();
        var reply = await rig.GetBytesAsync(user, Url("2026-01-01", "2026-12-31"));
        stopwatch.Stop();

        AssertDownloadHeaders(reply);
        var calendar = Parse(reply);
        AssertStructure(calendar, 5000);
        Assert.Equal(5000, calendar.Children.Select(e => Value(e, "UID")).Distinct().Count());
        Assert.True(reply.Body.Length < 4 * 1024 * 1024, $"file di {reply.Body.Length} byte");
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(10), $"esportazione troppo lenta: {stopwatch.Elapsed}");
    }

    // ---------- privacy ----------

    [Fact]
    public async Task TheExport_NeverWritesThresholdsOrIdentifiers_InTheFileOrTheLogs()
    {
        var logs = new CapturingLogs();
        await using var rig = await TemplateRig.StartAsync(db, SyntheticAnalytics.Full(), logs, traceLogs: true);
        var user = Guid.NewGuid();
        var entry = await rig.CreateEntryAsync(user, CalendarSamples.NewEntry(Monday, "Ripetute", "run", TemplateSamples.Ac001Document));

        var reply = await rig.GetBytesAsync(user, Url(Monday, Sunday));

        var text = Encoding.UTF8.GetString(reply.Body);
        foreach (var forbidden in new[] { user.ToString("D"), user.ToString("N"), entry.Id.ToString("D"), entry.Id.ToString("N"), rig.LastToken! })
        {
            Assert.DoesNotContain(forbidden, text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(forbidden, string.Join('\n', logs.Entries), StringComparison.OrdinalIgnoreCase);
        }

        Assert.DoesNotContain(reply.Headers.Keys, k => k.Equals("X-Metrica-Export-Warnings", StringComparison.OrdinalIgnoreCase));
    }
}
