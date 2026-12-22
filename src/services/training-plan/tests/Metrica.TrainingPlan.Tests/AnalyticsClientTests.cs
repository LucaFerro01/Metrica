using FormulaSex = Metrica.Analytics.Formulas.FormulaSex;
using Metrica.TrainingPlan;
using Metrica.TrainingPlan.Core;
using Microsoft.AspNetCore.Http;

namespace Metrica.TrainingPlan.Tests;

/// <summary>
/// Il client di analytics contro un analytics finto su Kestrel vero: mappatura delle unita', inoltro del solo bearer, degradazione con
/// codici stabili, un solo tentativo. Payload sintetici nella forma dei modelli reali di analytics (camelCase).
/// </summary>
[Trait("Area", "AnalyticsClient")]
public sealed class AnalyticsClientMappingTests
{
    private static string Entry(string kind, string? unit, double? number, string? text = null) =>
        $$"""
        {"kind":"{{kind}}","unit":{{(unit is null ? "null" : $"\"{unit}\"")}},
         "inForce":{"id":"11111111-1111-1111-1111-111111111111","kind":"{{kind}}","validFrom":"2026-01-01","valueNumber":{{(number is null ? "null" : number.Value.ToString(System.Globalization.CultureInfo.InvariantCulture))}},"valueText":{{(text is null ? "null" : $"\"{text}\"")}}},
         "history":[]}
        """;

    private static string Profile(params string[] kinds) =>
        $$"""{"asOf":"2026-06-10","kinds":[{{string.Join(",", kinds)}}],"pendingProposals":[]}""";

    [Fact]
    public async Task Thresholds_AreMappedWithUnitsKeptAsAnalyticsGivesThem()
    {
        var body = Profile(
            Entry("hr_max", "bpm", 190), Entry("hr_rest", "bpm", 50), Entry("ftp", "W", 250),
            Entry("run_threshold_pace", "m/s", 3.5), Entry("css", "m/s", 1.25),
            Entry("weight", "kg", 70), Entry("sex", null, null, "female"), Entry("mood", "x", 1));
        await using var fake = FakeAnalytics.Json(body);
        using var rig = new ClientRig(fake.BaseAddress);

        var result = await rig.Gateway.GetThresholdsAsync(CancellationToken.None);

        Assert.True(result.IsAvailable);
        var t = result.Value!;
        Assert.Equal(250, t.FtpWatts);
        Assert.Equal(3.5, t.RunThresholdSpeedMetersPerSecond);   // m/s: nessuna conversione in ritmo
        Assert.Equal(1.25, t.CssMetersPerSecond);
        Assert.Equal(190, t.HrMax);
        Assert.Equal(50, t.HrRest);
        Assert.Equal(FormulaSex.Female, t.Sex);
        var request = Assert.Single(fake.Requests);
        Assert.Equal("/profile", request.Path);
    }

    [Fact]
    public async Task Thresholds_AbsentInvalidOrUnknownValuesAreNull()
    {
        var body = Profile(
            Entry("ftp", "W", null), Entry("hr_max", "bpm", -5), Entry("css", "m/s", 0),
            Entry("sex", null, null, "unknown"),
            """{"kind":"run_threshold_pace","unit":"m/s","inForce":null,"history":[]}""");
        await using var fake = FakeAnalytics.Json(body);
        using var rig = new ClientRig(fake.BaseAddress);

        var result = await rig.Gateway.GetThresholdsAsync(CancellationToken.None);

        Assert.True(result.IsAvailable);
        Assert.Equal(AthleteThresholds.Empty, result.Value);
    }

    private const string ZonesBody = """
        {"on":"2026-06-10","metrics":[
          {"metric":"hr","unit":"bpm","sports":["run","ride","swim"],"source":"default","method":"hr-karvonen-5","omittedReason":null,
           "zones":[{"number":1,"name":"z1","lowerBound":null,"upperBound":120},{"number":2,"name":"z2","lowerBound":120,"upperBound":140}]},
          {"metric":"power","unit":"W","sports":["ride"],"source":"custom","method":"custom","omittedReason":null,
           "zones":[{"number":1,"name":"z1","lowerBound":null,"upperBound":150},{"number":2,"name":"z2","lowerBound":150,"upperBound":null}]},
          {"metric":"run_pace","unit":"s/km","sports":["run"],"source":"default","method":"run-pace-friel-5","omittedReason":null,
           "zones":[{"number":1,"name":"z1","lowerBound":null,"upperBound":400},{"number":2,"name":"z2","lowerBound":400,"upperBound":340}]},
          {"metric":"swim_pace","unit":"s/100m","sports":["swim"],"source":"default","method":null,"omittedReason":"missing-threshold","zones":null},
          {"metric":"future_metric","unit":"x","sports":[],"source":"default","method":null,"omittedReason":null,"zones":null}
        ]}
        """;

    [Fact]
    public async Task Zones_AreMappedWithUnitsBandsAndOmittedReason()
    {
        await using var fake = FakeAnalytics.Json(ZonesBody);
        using var rig = new ClientRig(fake.BaseAddress);

        var result = await rig.Gateway.GetZonesAsync(CancellationToken.None);

        Assert.True(result.IsAvailable);
        var zones = result.Value!;
        Assert.Equal(4, zones.Sets.Count);   // la metrica sconosciuta e' ignorata

        var hr = zones.Get(ZoneMetric.Hr)!;
        Assert.Equal(TargetUnit.Bpm, hr.Unit);
        Assert.Null(hr.OmittedReason);
        Assert.Equal([new ZoneBand(1, null, 120), new ZoneBand(2, 120, 140)], hr.Bands);

        Assert.Equal(TargetUnit.Watt, zones.Get(ZoneMetric.Power)!.Unit);
        Assert.Equal(new ZoneBand(2, 150, null), zones.Get(ZoneMetric.Power)!.Bands![1]);

        // Ritmo: il limite inferiore e' il numero maggiore (il piu' lento), come in analytics.
        var run = zones.Get(ZoneMetric.RunPace)!;
        Assert.Equal(TargetUnit.SecondsPerKm, run.Unit);
        Assert.Equal(new ZoneBand(2, 400, 340), run.Bands![1]);

        var swim = zones.Get(ZoneMetric.SwimPace)!;
        Assert.Equal(TargetUnit.SecondsPer100m, swim.Unit);
        Assert.Null(swim.Bands);
        Assert.Equal("missing-threshold", swim.OmittedReason);
        Assert.Equal("/zones", Assert.Single(fake.Requests).Path);
    }

    [Fact]
    public async Task Zones_WithUnexpectedUnit_AreOmittedNotMisread()
    {
        await using var fake = FakeAnalytics.Json(
            """{"on":"2026-06-10","metrics":[{"metric":"power","unit":"kW","sports":["ride"],"source":"default","method":"m","omittedReason":null,"zones":[{"number":1,"name":"z","lowerBound":null,"upperBound":1}]}]}""");
        using var rig = new ClientRig(fake.BaseAddress);

        var result = await rig.Gateway.GetZonesAsync(CancellationToken.None);

        var set = result.Value!.Get(ZoneMetric.Power)!;
        Assert.Null(set.Bands);
        Assert.Equal("unexpected-unit", set.OmittedReason);
    }

    [Fact]
    public async Task ActivityLoad_MapsIdsToTssAndMethod_IgnoringUnrequestedIds()
    {
        var id = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");
        var other = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000002");
        await using var fake = FakeAnalytics.Json(
            $$"""[{"activityId":"{{id}}","tss":55.5,"method":"power-np-coggan"},{"activityId":"{{other}}","tss":9,"method":"x"}]""");
        using var rig = new ClientRig(fake.BaseAddress);

        var result = await rig.Gateway.GetActivityLoadAsync([id], CancellationToken.None);

        var load = Assert.Single(result.Value!);
        Assert.Equal(id, load.Key);
        Assert.Equal(new ActivityLoad(55.5, "power-np-coggan"), load.Value);
    }

    [Fact]
    public async Task ActivityLoad_EmptyInput_IsEmptyAndMakesNoCall()
    {
        await using var fake = FakeAnalytics.Status(500);
        using var rig = new ClientRig(fake.BaseAddress);

        var result = await rig.Gateway.GetActivityLoadAsync([], CancellationToken.None);

        Assert.True(result.IsAvailable);
        Assert.Empty(result.Value!);
        Assert.Empty(fake.Requests);
    }

    [Fact]
    public async Task ActivityLoad_150Ids_AreSplitInto100And50_WithoutDuplicates_AndNoSpacesInTheQuery()
    {
        var ids = Enumerable.Range(1, 150).Select(i => new Guid(i, 0, 0, [0, 0, 0, 0, 0, 0, 0, 1])).ToList();
        var requested = ids.Concat(ids.Take(20)).ToList();   // 20 doppioni
        await using var fake = new FakeAnalytics(async context =>
        {
            var query = context.Request.Query["ids"].ToString().Split(',');
            var body = "[" + string.Join(",", query.Select(q => $$"""{"activityId":"{{q}}","tss":10,"method":"hr-banister-trimp-male"}""")) + "]";
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync(body);
        });
        using var rig = new ClientRig(fake.BaseAddress);

        var result = await rig.Gateway.GetActivityLoadAsync(requested, CancellationToken.None);

        Assert.True(result.IsAvailable);
        Assert.Equal(150, result.Value!.Count);
        var seen = fake.Requests;
        Assert.Equal(2, seen.Count);
        Assert.All(seen, r =>
        {
            Assert.Equal("/activities/load", r.Path);
            Assert.StartsWith("?ids=", r.RawQuery);
            Assert.DoesNotContain(' ', r.RawQuery);
            Assert.DoesNotContain("%20", r.RawQuery);
        });
        var counts = seen.Select(r => r.RawQuery["?ids=".Length..].Split(',').Length).OrderDescending().ToList();
        Assert.Equal([100, 50], counts);
        var all = seen.SelectMany(r => r.RawQuery["?ids=".Length..].Split(',')).ToList();
        Assert.Equal(150, all.Distinct().Count());
    }

    [Fact]
    public async Task ActivityLoad_WhenASecondChunkFails_TheWholeResultIsUnavailable()
    {
        var ids = Enumerable.Range(1, 150).Select(i => new Guid(i, 0, 0, [0, 0, 0, 0, 0, 0, 0, 1])).ToList();
        var calls = 0;
        await using var fake = new FakeAnalytics(async context =>
        {
            if (Interlocked.Increment(ref calls) == 2)
            {
                context.Response.StatusCode = 503;
                return;
            }

            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync("[]");
        });
        using var rig = new ClientRig(fake.BaseAddress);

        var result = await rig.Gateway.GetActivityLoadAsync(ids, CancellationToken.None);

        Assert.False(result.IsAvailable);
        Assert.Equal(AnalyticsReasons.ServerError, result.Reason);
    }

    [Fact]
    public async Task WeeklySummaries_AskForWeeklyPeriodAndMapPeriods()
    {
        await using var fake = FakeAnalytics.Json(
            """
            {"period":"week","from":"2026-05-25","to":"2026-06-07","method":"calendar-summaries-utc",
             "periods":[
               {"start":"2026-05-25","end":"2026-05-31","total":{"distanceMeters":42000,"movingSeconds":12600,"elevationGainMeters":300,"tss":210.5,"activityCount":4},"bySport":[]},
               {"start":"2026-06-01","end":"2026-06-07","total":{"distanceMeters":0,"movingSeconds":0,"elevationGainMeters":0,"tss":0,"activityCount":0},"bySport":[]}],
             "total":{"distanceMeters":42000,"movingSeconds":12600,"elevationGainMeters":300,"tss":210.5,"activityCount":4},
             "bySport":[],"algorithmVersion":3,"recomputing":false}
            """);
        using var rig = new ClientRig(fake.BaseAddress);

        var result = await rig.Gateway.GetWeeklySummariesAsync(new DateOnly(2026, 5, 25), new DateOnly(2026, 6, 7), CancellationToken.None);

        Assert.True(result.IsAvailable);
        Assert.Equal(
            [
                new WeeklySummary(new DateOnly(2026, 5, 25), new DateOnly(2026, 5, 31), 210.5, 42000, 12600, 4),
                new WeeklySummary(new DateOnly(2026, 6, 1), new DateOnly(2026, 6, 7), 0, 0, 0, 0),
            ],
            result.Value);
        var request = Assert.Single(fake.Requests);
        Assert.Equal("/summaries", request.Path);
        Assert.Equal("?period=week&from=2026-05-25&to=2026-06-07", request.RawQuery);
    }

    [Fact]
    public async Task WeeklySummaries_ToInTheFuture_IsClampedToTodayUtc()
    {
        await using var fake = FakeAnalytics.Json("""{"period":"week","from":"2026-06-01","to":"2026-06-10","method":"m","periods":[],"total":{"distanceMeters":0,"movingSeconds":0,"elevationGainMeters":0,"tss":0,"activityCount":0},"bySport":[],"algorithmVersion":1,"recomputing":false}""");
        using var rig = new ClientRig(fake.BaseAddress, now: new DateTimeOffset(2026, 6, 10, 23, 59, 0, TimeSpan.Zero));

        var result = await rig.Gateway.GetWeeklySummariesAsync(new DateOnly(2026, 6, 1), new DateOnly(2026, 8, 30), CancellationToken.None);

        Assert.True(result.IsAvailable);
        Assert.Equal("?period=week&from=2026-06-01&to=2026-06-10", Assert.Single(fake.Requests).RawQuery);
    }

    [Fact]
    public async Task WeeklySummaries_FromAfterToday_IsEmptyAndMakesNoCall()
    {
        await using var fake = FakeAnalytics.Status(500);
        using var rig = new ClientRig(fake.BaseAddress);

        var future = await rig.Gateway.GetWeeklySummariesAsync(new DateOnly(2026, 7, 1), new DateOnly(2026, 7, 31), CancellationToken.None);
        var inverted = await rig.Gateway.GetWeeklySummariesAsync(new DateOnly(2026, 6, 5), new DateOnly(2026, 6, 1), CancellationToken.None);

        Assert.True(future.IsAvailable);
        Assert.Empty(future.Value!);
        Assert.True(inverted.IsAvailable);
        Assert.Empty(inverted.Value!);
        Assert.Empty(fake.Requests);
    }

    [Fact]
    public async Task WeeklySummaries_RangeBeyondTheAnalyticsMaximum_IsUnavailableWithoutCall()
    {
        await using var fake = FakeAnalytics.Status(500);
        using var rig = new ClientRig(fake.BaseAddress);

        var result = await rig.Gateway.GetWeeklySummariesAsync(new DateOnly(2020, 1, 1), new DateOnly(2026, 6, 1), CancellationToken.None);

        Assert.False(result.IsAvailable);
        Assert.Equal(AnalyticsReasons.BadRequest, result.Reason);
        Assert.Empty(fake.Requests);
    }
}

/// <summary>Inoltro del token e degradazione: ogni problema diventa <c>Unavailable(codice)</c>, mai un'eccezione, un solo tentativo.</summary>
[Trait("Area", "AnalyticsClient")]
public sealed class AnalyticsClientDegradationTests
{
    [Fact]
    public async Task Bearer_IsForwardedExactly_AndNoOtherCallerHeaderIsForwarded()
    {
        await using var fake = FakeAnalytics.Json("""{"asOf":"2026-06-10","kinds":[],"pendingProposals":[]}""");
        using var rig = new ClientRig(fake.BaseAddress, authorization: "Bearer header.payload.signature");

        await rig.Gateway.GetThresholdsAsync(CancellationToken.None);

        var request = Assert.Single(fake.Requests);
        Assert.Equal("Bearer header.payload.signature", request.Header("Authorization"));
        Assert.Null(request.Header("Cookie"));
        Assert.Null(request.Header("X-User-Id"));
        Assert.Null(request.Header("Forwarded"));
        Assert.Null(request.Header("X-Forwarded-For"));
    }

    [Fact]
    public async Task NoAuthorization_IsUnavailableNoToken_WithoutCalling()
    {
        await using var fake = FakeAnalytics.Status(200);
        using var rig = new ClientRig(fake.BaseAddress, authorization: null);

        var thresholds = await rig.Gateway.GetThresholdsAsync(CancellationToken.None);
        var zones = await rig.Gateway.GetZonesAsync(CancellationToken.None);
        var load = await rig.Gateway.GetActivityLoadAsync([Guid.NewGuid()], CancellationToken.None);
        var summaries = await rig.Gateway.GetWeeklySummariesAsync(new DateOnly(2026, 6, 1), new DateOnly(2026, 6, 7), CancellationToken.None);

        Assert.Equal(AnalyticsReasons.NoToken, thresholds.Reason);
        Assert.Equal(AnalyticsReasons.NoToken, zones.Reason);
        Assert.Equal(AnalyticsReasons.NoToken, load.Reason);
        Assert.Equal(AnalyticsReasons.NoToken, summaries.Reason);
        Assert.Empty(fake.Requests);
    }

    [Fact]
    public async Task NoHttpContext_IsUnavailableNoToken()
    {
        await using var fake = FakeAnalytics.Status(200);
        using var rig = new ClientRig(fake.BaseAddress);
        rig.ClearRequest();

        var result = await rig.Gateway.GetThresholdsAsync(CancellationToken.None);

        Assert.Equal(AnalyticsReasons.NoToken, result.Reason);
        Assert.Empty(fake.Requests);
    }

    [Theory]
    [InlineData(401, AnalyticsReasons.Unauthorized)]
    [InlineData(403, AnalyticsReasons.Unauthorized)]
    [InlineData(404, AnalyticsReasons.NotFound)]
    [InlineData(500, AnalyticsReasons.ServerError)]
    [InlineData(503, AnalyticsReasons.ServerError)]
    [InlineData(400, AnalyticsReasons.BadRequest)]
    [InlineData(302, AnalyticsReasons.InvalidResponse)]
    public async Task ErrorStatuses_MapToStableReasons_WithASingleAttempt(int status, string reason)
    {
        await using var fake = FakeAnalytics.Status(status);
        using var rig = new ClientRig(fake.BaseAddress);

        var result = await rig.Gateway.GetThresholdsAsync(CancellationToken.None);

        Assert.False(result.IsAvailable);
        Assert.Equal(reason, result.Reason);
        Assert.Single(fake.Requests);   // nessun tentativo ripetuto
    }

    [Fact]
    public async Task EveryOperation_DegradesInsteadOfThrowing()
    {
        await using var fake = FakeAnalytics.Status(500);
        using var rig = new ClientRig(fake.BaseAddress);

        Assert.Equal(AnalyticsReasons.ServerError, (await rig.Gateway.GetZonesAsync(CancellationToken.None)).Reason);
        Assert.Equal(AnalyticsReasons.ServerError, (await rig.Gateway.GetActivityLoadAsync([Guid.NewGuid()], CancellationToken.None)).Reason);
        Assert.Equal(AnalyticsReasons.ServerError, (await rig.Gateway.GetWeeklySummariesAsync(new DateOnly(2026, 6, 1), new DateOnly(2026, 6, 7), CancellationToken.None)).Reason);
    }

    [Fact]
    public async Task Timeout_IsUnavailableTimeout_AfterOneAttempt()
    {
        await using var fake = new FakeAnalytics(context => Task.Delay(Timeout.Infinite, context.RequestAborted));
        using var rig = new ClientRig(fake.BaseAddress, timeoutSeconds: 0.2);

        var result = await rig.Gateway.GetThresholdsAsync(CancellationToken.None);

        Assert.Equal(AnalyticsReasons.Timeout, result.Reason);
        Assert.Single(fake.Requests);
    }

    [Fact]
    public async Task ConnectionRefused_IsUnavailableNetwork()
    {
        using var rig = new ClientRig(ClosedPort.Address());

        var result = await rig.Gateway.GetThresholdsAsync(CancellationToken.None);

        Assert.Equal(AnalyticsReasons.Network, result.Reason);
    }

    [Theory]
    [InlineData("not json at all")]
    [InlineData("{\"kinds\": 5}")]
    [InlineData("null")]
    [InlineData("")]
    public async Task MalformedBody_IsUnavailableInvalidResponse(string body)
    {
        await using var fake = FakeAnalytics.Json(body);
        using var rig = new ClientRig(fake.BaseAddress);

        var result = await rig.Gateway.GetThresholdsAsync(CancellationToken.None);

        Assert.Equal(AnalyticsReasons.InvalidResponse, result.Reason);
    }

    [Fact]
    public async Task CallerCancellation_Propagates_AndIsNotReportedAsTimeout()
    {
        await using var fake = new FakeAnalytics(context => Task.Delay(Timeout.Infinite, context.RequestAborted));
        using var rig = new ClientRig(fake.BaseAddress);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => rig.Gateway.GetThresholdsAsync(cts.Token));
    }

    [Fact]
    public async Task BadRequest_LogsOnlyTheProblemTypeCode()
    {
        await using var fake = new FakeAnalytics(async context =>
        {
            context.Response.StatusCode = 400;
            context.Response.ContentType = "application/problem+json";
            await context.Response.WriteAsync("""{"type":"urn:metrica:problem:invalid-query","title":"t","status":400,"detail":"ids=secret-detail"}""");
        });
        using var rig = new ClientRig(fake.BaseAddress);

        var result = await rig.Gateway.GetThresholdsAsync(CancellationToken.None);

        Assert.Equal(AnalyticsReasons.BadRequest, result.Reason);
        Assert.Contains(rig.Logs.Entries, e => e.Contains("invalid-query"));
        Assert.DoesNotContain(rig.Logs.Entries, e => e.Contains("secret-detail"));
    }

    [Fact]
    public async Task BadRequest_WithArbitraryTypeText_LogsNoCode()
    {
        await using var fake = new FakeAnalytics(async context =>
        {
            context.Response.StatusCode = 400;
            context.Response.ContentType = "application/problem+json";
            await context.Response.WriteAsync("""{"type":"leaky value 250 W for user","status":400}""");
        });
        using var rig = new ClientRig(fake.BaseAddress);

        await rig.Gateway.GetThresholdsAsync(CancellationToken.None);

        Assert.DoesNotContain(rig.Logs.Entries, e => e.Contains("leaky"));
    }
}

/// <summary>Privacy: nei log di nessuna categoria compaiono token, valori, identificativi, query.</summary>
[Trait("Area", "AnalyticsClient")]
public sealed class AnalyticsClientPrivacyTests
{
    private const string Token = "Bearer eyJsynthetic.secretpayload.sig";

    [Fact]
    public async Task LogsOfAllCategories_NeverContainTokensValuesIdsOrQueries()
    {
        var ids = Enumerable.Range(1, 3).Select(i => new Guid(i, 0xAB, 0xCD, [1, 2, 3, 4, 5, 6, 7, 8])).ToList();
        var calls = 0;
        await using var fake = new FakeAnalytics(async context =>
        {
            // Una riuscita con valori e tre fallimenti: i valori ricevuti non devono finire nei log.
            var n = Interlocked.Increment(ref calls);
            context.Response.ContentType = "application/json";
            if (n == 1)
            {
                await context.Response.WriteAsync($$"""[{"activityId":"{{ids[0]}}","tss":987.654,"method":"power-np-coggan"}]""");
                return;
            }

            if (n == 2)
            {
                await context.Response.WriteAsync("""{"asOf":"2026-06-10","kinds":[{"kind":"ftp","unit":"W","inForce":{"id":"11111111-1111-1111-1111-111111111111","kind":"ftp","validFrom":"2026-01-01","valueNumber":271.828,"valueText":null},"history":[]}],"pendingProposals":[]}""");
                return;
            }

            context.Response.StatusCode = n == 3 ? 500 : 401;
            await context.Response.WriteAsync("""{"type":"urn:metrica:problem:internal-error","detail":"271.828 987.654"}""");
        });
        using var rig = new ClientRig(fake.BaseAddress, authorization: Token);

        await rig.Gateway.GetActivityLoadAsync(ids, CancellationToken.None);
        await rig.Gateway.GetThresholdsAsync(CancellationToken.None);
        await rig.Gateway.GetZonesAsync(CancellationToken.None);
        await rig.Gateway.GetActivityLoadAsync(ids, CancellationToken.None);
        using var broken = new ClientRig(ClosedPort.Address(), authorization: Token);
        await broken.Gateway.GetActivityLoadAsync(ids, CancellationToken.None);

        var all = rig.Logs.Entries.Concat(broken.Logs.Entries).ToList();
        Assert.NotEmpty(all);   // la degradazione si registra (codici e conteggi)
        foreach (var entry in all)
        {
            Assert.DoesNotContain("secretpayload", entry);
            Assert.DoesNotContain("eyJsynthetic", entry);
            Assert.DoesNotContain("synthetic-cookie", entry);
            Assert.DoesNotContain("271.828", entry);
            Assert.DoesNotContain("987.654", entry);
            Assert.DoesNotContain("ids=", entry);
            foreach (var id in ids)
            {
                Assert.DoesNotContain(id.ToString(), entry, StringComparison.OrdinalIgnoreCase);
            }
        }
    }

    [Fact]
    public async Task HttpClientCategoryLogging_IsRemoved_SoTheQueryWithIdsIsNeverLogged()
    {
        var id = Guid.Parse("cafef00d-0000-0000-0000-000000000001");
        await using var fake = FakeAnalytics.Json("[]");
        using var rig = new ClientRig(fake.BaseAddress);

        await rig.Gateway.GetActivityLoadAsync([id], CancellationToken.None);

        Assert.DoesNotContain(rig.Logs.Entries, e => e.StartsWith("System.Net.Http", StringComparison.Ordinal));
        Assert.DoesNotContain(rig.Logs.Entries, e => e.Contains("cafef00d", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void AppSettings_FilterTheHttpClientCategoryAtWarning_AndSetTheAnalyticsAddress()
    {
        var path = Path.Combine(Metrica.TestInfrastructure.RepositoryRoot.Path, "src", "services", "training-plan", "src", "Metrica.TrainingPlan", "appsettings.json");
        using var document = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));

        var root = document.RootElement;
        Assert.Equal("Warning", root.GetProperty("Logging").GetProperty("LogLevel").GetProperty("System.Net.Http.HttpClient").GetString());
        Assert.Equal("http://127.0.0.1:5084", root.GetProperty("Analytics").GetProperty("InternalAddress").GetString());
    }
}

/// <summary>Proprieta' di sicurezza del trasporto: nessun reindirizzamento, token per richiesta, limiti sul corpo.</summary>
[Trait("Area", "AnalyticsClient")]
public sealed class AnalyticsClientTransportSecurityTests
{
    [Fact]
    public async Task Redirect_IsNotFollowed_AndTheTokenNeverReachesTheOtherHost()
    {
        await using var other = FakeAnalytics.Json("""{"asOf":"2026-06-10","kinds":[],"pendingProposals":[]}""");
        await using var first = new FakeAnalytics(context =>
        {
            context.Response.StatusCode = 302;
            context.Response.Headers.Location = other.BaseAddress + "/profile";
            return Task.CompletedTask;
        });
        using var rig = new ClientRig(first.BaseAddress, authorization: "Bearer redirect-test-token");

        var result = await rig.Gateway.GetThresholdsAsync(CancellationToken.None);

        Assert.Equal(AnalyticsReasons.InvalidResponse, result.Reason);
        Assert.Single(first.Requests);
        Assert.Empty(other.Requests);
    }

    [Fact]
    public async Task EachCall_CarriesExactlyTheTokenOfItsOwnIncomingRequest()
    {
        await using var fake = FakeAnalytics.Json("""{"asOf":"2026-06-10","kinds":[],"pendingProposals":[]}""");
        using var rig = new ClientRig(fake.BaseAddress, authorization: "Bearer first-token");
        var gateway = rig.Gateway;   // la stessa istanza del client per tutte le chiamate

        await gateway.GetThresholdsAsync(CancellationToken.None);
        rig.UseRequest("Bearer second-token");
        await gateway.GetThresholdsAsync(CancellationToken.None);
        rig.UseRequest(null);
        var third = await gateway.GetThresholdsAsync(CancellationToken.None);

        Assert.Equal(AnalyticsReasons.NoToken, third.Reason);
        var seen = fake.Requests;
        Assert.Equal(2, seen.Count);   // la terza chiamata non e' partita
        Assert.Equal("Bearer first-token", seen[0].Header("Authorization"));
        Assert.Equal("Bearer second-token", seen[1].Header("Authorization"));
    }

    [Fact]
    public async Task ResponseBodyOverTheLimit_IsUnavailable_AsNetworkFailure()
    {
        // Oltre 4 MiB: HttpClient rifiuta di bufferizzare (HttpRequestException), che il client classifica come "network".
        await using var fake = new FakeAnalytics(async context =>
        {
            context.Response.ContentType = "application/json";
            var chunk = new string(' ', 64 * 1024);
            for (var i = 0; i < 100; i++)   // 6,4 MiB
            {
                await context.Response.WriteAsync(chunk);
            }
        });
        using var rig = new ClientRig(fake.BaseAddress, timeoutSeconds: 20);

        var result = await rig.Gateway.GetThresholdsAsync(CancellationToken.None);

        Assert.False(result.IsAvailable);
        Assert.Equal(AnalyticsReasons.Network, result.Reason);
    }

    [Fact]
    public async Task BodyTricklingPastTheTimeout_IsUnavailableTimeout()
    {
        await using var fake = new FakeAnalytics(async context =>
        {
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync("""{"asOf":"2026-06-10",""");
            await context.Response.Body.FlushAsync();
            await Task.Delay(Timeout.Infinite, context.RequestAborted);   // il resto non arriva mai
        });
        using var rig = new ClientRig(fake.BaseAddress, timeoutSeconds: 0.3);

        var result = await rig.Gateway.GetThresholdsAsync(CancellationToken.None);

        Assert.Equal(AnalyticsReasons.Timeout, result.Reason);
    }
}
