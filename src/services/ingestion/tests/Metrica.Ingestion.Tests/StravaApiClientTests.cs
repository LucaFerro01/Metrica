using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Metrica.Ingestion.Jobs;
using Metrica.Ingestion.Strava;
using Metrica.TestInfrastructure;

namespace Metrica.Ingestion.Tests;

/// <summary>Finti Strava e identity, utente collegato e client di Strava su un database vero (serve il limitatore): il banco dei test di T08.</summary>
internal sealed class StravaRig : IAsyncDisposable
{
    private readonly AsyncServiceScope _scope;

    private StravaRig(TestStravaServer strava, TestIdentityServer identity, SyncHarness harness, LogCapture logs, Guid userId, StravaAthleteScript athlete)
    {
        Strava = strava;
        Identity = identity;
        Harness = harness;
        Logs = logs;
        UserId = userId;
        Athlete = athlete;
        _scope = harness.NewScope();
    }

    public TestStravaServer Strava { get; }

    public TestIdentityServer Identity { get; }

    public SyncHarness Harness { get; }

    public LogCapture Logs { get; }

    public Guid UserId { get; }

    /// <summary>L'atleta dell'utente collegato: il suo access token e' quello che il finto identity consegna e il finto Strava accetta.</summary>
    public StravaAthleteScript Athlete { get; }

    public IStravaApiClient Client => _scope.ServiceProvider.GetRequiredService<IStravaApiClient>();

    public StravaRateLimiter Limiter => _scope.ServiceProvider.GetRequiredService<StravaRateLimiter>();

    public static async Task<StravaRig> CreateAsync(TimescaleFixture db)
    {
        var strava = await TestStravaServer.StartAsync();
        var identity = await TestIdentityServer.StartAsync();
        var userId = Guid.NewGuid();
        var athlete = strava.NextAthlete;
        identity.LinkUser(userId, athlete);

        var settings = new Dictionary<string, string?>(IdentityRig.SettingsFor(identity))
        {
            ["Strava:ApiBaseUrl"] = strava.ApiBaseUrl,
            ["Strava:RateLimit:Per15Minutes"] = "100",
            ["Strava:RateLimit:PerDay"] = "1000",
        };
        var logs = new LogCapture();
        var harness = await SyncHarness.CreateAsync(
            db,
            settings,
            services =>
            {
                services.AddSingleton<IHostEnvironment>(new TestHostEnvironment("Development"));
                services.AddStravaClients();
            },
            logs);
        return new StravaRig(strava, identity, harness, logs, userId, athlete);
    }

    public async Task<StravaRateUsage> UsageAsync()
    {
        await using var scope = Harness.NewScope();
        return await scope.ServiceProvider.GetRequiredService<IngestionDbContext>().StravaRateUsages.AsNoTracking().SingleAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _scope.DisposeAsync();
        await Harness.DisposeAsync();
        await Strava.DisposeAsync();
        await Identity.DisposeAsync();
    }
}

/// <summary>
/// Client dell'API di Strava (T08, REQ-026, REQ-028, DEC-011, DEC-013) contro i finti: parametri esatti, token per chiamata, 401 con un solo
/// nuovo token, 404 degli stream, 429 e limite raggiunto (limitatore alimentato dalle intestazioni), errori mappati senza corpi o URL.
/// </summary>
[Collection(InfrastructureCollection.Name)]
[Trait("Category", "Sync")]
public sealed class StravaApiClientTests(TimescaleFixture db)
{
    private static readonly DateTimeOffset Before = new(2026, 3, 10, 10, 0, 0, TimeSpan.Zero);

    private static StravaActivityScript Activity(int daysAgo, bool withStreams = true, int segments = 2) =>
        TestStravaServer.NewActivity(Before.AddDays(-daysAgo), points: 6, segments: segments, withStreams: withStreams);

    [Fact]
    public async Task ListActivities_SendsBeforePageAndPerPage_AndReturnsTheSummariesMostRecentFirst()
    {
        await using var rig = await StravaRig.CreateAsync(db);
        var activities = Enumerable.Range(1, 5).Select(d => Activity(d)).ToList();
        rig.Strava.SetActivities(activities);

        var first = await rig.Client.ListActivitiesAsync(rig.UserId, Before, page: 1, perPage: 2);
        var second = await rig.Client.ListActivitiesAsync(rig.UserId, Before, page: 2, perPage: 2);
        var third = await rig.Client.ListActivitiesAsync(rig.UserId, Before, page: 3, perPage: 2);
        var fourth = await rig.Client.ListActivitiesAsync(rig.UserId, Before, page: 4, perPage: 2);

        Assert.Equal(activities.OrderByDescending(a => a.StartDate).Select(a => a.Id), first.Concat(second).Concat(third).Select(a => a.Id));
        Assert.Equal(activities.OrderByDescending(a => a.StartDate).First().StartDate, first[0].StartDate);
        Assert.Empty(fourth);
        var request = rig.Strava.ApiRequestsEndingWith("/athlete/activities").First();
        Assert.Equal("GET", request.Method);
        Assert.Equal(Before.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture), request.Query["before"]);
        Assert.Equal("1", request.Query["page"]);
        Assert.Equal("2", request.Query["per_page"]);
        Assert.Equal("Bearer " + rig.Athlete.AccessToken, request.Authorization);
    }

    [Fact]
    public async Task ListActivities_KeepsBeforeFixed_AndOnlyReturnsOlderActivities()
    {
        await using var rig = await StravaRig.CreateAsync(db);
        var older = Activity(1);
        var newer = TestStravaServer.NewActivity(Before.AddHours(1));
        rig.Strava.SetActivities([older, newer]);

        var list = await rig.Client.ListActivitiesAsync(rig.UserId, Before, 1, 100);

        Assert.Equal([older.Id], list.Select(a => a.Id));
    }

    [Fact]
    public async Task GetActivity_AsksForAllEfforts_AndReturnsTheDocumentWithSegmentsAndLaps()
    {
        await using var rig = await StravaRig.CreateAsync(db);
        var activity = Activity(1, segments: 3);
        rig.Strava.SetActivities([activity]);

        using var document = await rig.Client.GetActivityAsync(rig.UserId, activity.Id);

        Assert.NotNull(document);
        Assert.Equal(activity.Id, document.RootElement.GetProperty("id").GetInt64());
        Assert.Equal(3, document.RootElement.GetProperty("segment_efforts").GetArrayLength());
        Assert.Equal(1, document.RootElement.GetProperty("laps").GetArrayLength());
        var request = rig.Strava.ApiRequests.Last(r => r.Path.EndsWith("/activities/" + activity.Id, StringComparison.Ordinal));
        Assert.Equal("true", request.Query["include_all_efforts"]);
    }

    [Fact]
    public async Task GetStreams_AsksForTheSevenKeysKeyedByType()
    {
        await using var rig = await StravaRig.CreateAsync(db);
        var activity = Activity(1);
        rig.Strava.SetActivities([activity]);

        using var document = await rig.Client.GetStreamsAsync(rig.UserId, activity.Id);

        Assert.NotNull(document);
        var request = Assert.Single(rig.Strava.ApiRequestsEndingWith("/streams"));
        Assert.Equal("time,latlng,altitude,heartrate,watts,cadence,velocity_smooth", request.Query["keys"]);
        Assert.Equal("true", request.Query["key_by_type"]);
        foreach (var key in new[] { "time", "latlng", "altitude", "heartrate", "watts", "cadence", "velocity_smooth" })
        {
            Assert.Equal(6, document.RootElement.GetProperty(key).GetProperty("data").GetArrayLength());
        }
    }

    [Fact]
    public async Task ADetailAndAStreamsThatDoNotExist_AreNull_NotErrors()
    {
        await using var rig = await StravaRig.CreateAsync(db);
        var withoutStreams = Activity(1, withStreams: false);
        var gone = Activity(2);
        rig.Strava.SetActivities([withoutStreams]);

        Assert.Null(await rig.Client.GetStreamsAsync(rig.UserId, withoutStreams.Id));   // senza stream: l'attivita' si importa col solo riepilogo
        Assert.Null(await rig.Client.GetActivityAsync(rig.UserId, gone.Id));   // cancellata su Strava
        Assert.Null(await rig.Client.GetStreamsAsync(rig.UserId, gone.Id));
        using var detail = await rig.Client.GetActivityAsync(rig.UserId, withoutStreams.Id);
        Assert.NotNull(detail);
    }

    [Fact]
    public async Task EveryCall_AsksIdentityForTheToken_AndDoesNotKeepIt()
    {
        await using var rig = await StravaRig.CreateAsync(db);
        var activity = Activity(1);
        rig.Strava.SetActivities([activity]);

        await rig.Client.ListActivitiesAsync(rig.UserId, Before, 1, 10);
        using var detail = await rig.Client.GetActivityAsync(rig.UserId, activity.Id);
        using var streams = await rig.Client.GetStreamsAsync(rig.UserId, activity.Id);

        Assert.Equal(3, rig.Identity.InternalRequestCount);
        Assert.Equal(1, rig.Identity.TokenRequestCount);   // il token di SERVIZIO e' in cache, quello Strava no
    }

    [Fact]
    public async Task A401_AsksIdentityForANewToken_OnlyOnce_AndRetries()
    {
        await using var rig = await StravaRig.CreateAsync(db);
        var activity = Activity(1);
        rig.Strava.SetActivities([activity]);
        var renewed = TestStravaServer.NewAthlete();
        rig.Strava.AcceptAccessToken(renewed.AccessToken);
        rig.Strava.RevokeAccessToken(rig.Athlete.AccessToken);   // il token consegnato per primo e' gia' morto per Strava
        rig.Identity.EnqueueUserTokens(rig.UserId, rig.Athlete, renewed);

        using var detail = await rig.Client.GetActivityAsync(rig.UserId, activity.Id);

        Assert.NotNull(detail);
        var requests = rig.Strava.ApiRequests;
        Assert.Equal(["Bearer " + rig.Athlete.AccessToken, "Bearer " + renewed.AccessToken], requests.Select(r => r.Authorization));
        Assert.Equal(2, rig.Identity.InternalRequestCount);
    }

    [Fact]
    public async Task A401_WithTheSameTokenAgain_FailsUnauthorizedWithoutAnotherStravaRequest()
    {
        await using var rig = await StravaRig.CreateAsync(db);
        var activity = Activity(1);
        rig.Strava.SetActivities([activity]);
        rig.Strava.RevokeAccessToken(rig.Athlete.AccessToken);

        var error = await Assert.ThrowsAsync<StravaApiException>(() => rig.Client.GetActivityAsync(rig.UserId, activity.Id));

        Assert.Equal((StravaApiError.Unauthorized, 401), (error.Error, error.StatusCode));
        Assert.Equal(1, rig.Strava.ApiRequestCount);   // identity ha restituito lo stesso token: riprovare sarebbe inutile
        Assert.Equal(2, rig.Identity.InternalRequestCount);
    }

    [Fact]
    public async Task A401_EvenWithANewToken_IsFinal_AfterExactlyOneRetry()
    {
        await using var rig = await StravaRig.CreateAsync(db);
        var activity = Activity(1);
        rig.Strava.SetActivities([activity]);
        var other = TestStravaServer.NewAthlete();
        rig.Identity.EnqueueUserTokens(rig.UserId, other, TestStravaServer.NewAthlete(), TestStravaServer.NewAthlete());
        rig.Strava.ApiFaultAlways = StravaApiFault.Unauthorized;

        var error = await Assert.ThrowsAsync<StravaApiException>(() => rig.Client.GetActivityAsync(rig.UserId, activity.Id));

        Assert.Equal(StravaApiError.Unauthorized, error.Error);
        Assert.Equal(2, rig.Strava.ApiRequestCount);
    }

    [Fact]
    public async Task A429_DuringTheRetryAfterA401_IsARateLimit()
    {
        await using var rig = await StravaRig.CreateAsync(db);
        var activity = Activity(1);
        rig.Strava.SetActivities([activity]);
        rig.Identity.EnqueueUserTokens(rig.UserId, rig.Athlete, TestStravaServer.NewAthlete());
        rig.Strava.EnqueueApiFault(StravaApiFault.Unauthorized);
        rig.Strava.EnqueueApiFault(StravaApiFault.TooManyRequests);

        var limited = await Assert.ThrowsAsync<StravaRateLimitedException>(() => rig.Client.GetActivityAsync(rig.UserId, activity.Id));

        Assert.Equal(new DateTimeOffset(2026, 3, 10, 10, 15, 0, TimeSpan.Zero), limited.ResetAt);
        Assert.Equal(2, rig.Strava.ApiRequestCount);
    }

    [Fact]
    public async Task ReachingTheLimit_WithTheA401_StopsBeforeTheRetry()
    {
        await using var rig = await StravaRig.CreateAsync(db);
        var activity = Activity(1);
        rig.Strava.SetActivities([activity]);
        rig.Identity.EnqueueUserTokens(rig.UserId, rig.Athlete, TestStravaServer.NewAthlete());
        rig.Strava.SetRateLimit(100, 1000);
        rig.Strava.SetUsage(99, 10);   // la risposta 401 dichiara 100 su 100
        rig.Strava.EnqueueApiFault(StravaApiFault.Unauthorized);

        await Assert.ThrowsAsync<StravaRateLimitedException>(() => rig.Client.GetActivityAsync(rig.UserId, activity.Id));

        Assert.Equal(1, rig.Strava.ApiRequestCount);   // il nuovo tentativo non parte: il limitatore e' esaurito
    }

    [Fact]
    public async Task A403_IsForbidden()
    {
        await using var rig = await StravaRig.CreateAsync(db);
        rig.Strava.EnqueueApiFault(StravaApiFault.Forbidden);

        var error = await Assert.ThrowsAsync<StravaApiException>(() => rig.Client.ListActivitiesAsync(rig.UserId, Before, 1, 10));

        Assert.Equal((StravaApiError.Forbidden, 403), (error.Error, error.StatusCode));
    }

    [Fact]
    public async Task A429_PausesUntilTheNextQuarterHour_AndLaterCallsFailWithoutAnyRequest()
    {
        await using var rig = await StravaRig.CreateAsync(db);   // orologio: 10:07:30 UTC
        rig.Strava.EnqueueApiFault(StravaApiFault.TooManyRequests);

        var limited = await Assert.ThrowsAsync<StravaRateLimitedException>(() => rig.Client.ListActivitiesAsync(rig.UserId, Before, 1, 10));

        Assert.Equal(new DateTimeOffset(2026, 3, 10, 10, 15, 0, TimeSpan.Zero), limited.ResetAt);
        Assert.Equal(1, rig.Strava.ApiRequestCount);
        var identityCalls = rig.Identity.InternalRequestCount;

        var again = await Assert.ThrowsAsync<StravaRateLimitedException>(() => rig.Client.ListActivitiesAsync(rig.UserId, Before, 1, 10));

        Assert.Equal(limited.ResetAt, again.ResetAt);
        Assert.Equal(1, rig.Strava.ApiRequestCount);   // nessuna richiesta a Strava durante la pausa
        Assert.Equal(identityCalls, rig.Identity.InternalRequestCount);   // e nemmeno a identity: il limitatore si controlla per primo

        rig.Harness.Clock.Advance(TimeSpan.FromMinutes(8));   // 10:15:30: la pausa e' finita
        Assert.Empty(await rig.Client.ListActivitiesAsync(rig.UserId, Before, 1, 10));
        Assert.DoesNotContain("Rate Limit", limited.Message);
    }

    [Fact]
    public async Task ReachingTheLimitDeclaredByStrava_KeepsTheDataButPausesTheNextCall()
    {
        await using var rig = await StravaRig.CreateAsync(db);
        var activity = Activity(1);
        rig.Strava.SetActivities([activity]);
        rig.Strava.SetRateLimit(100, 1000);
        rig.Strava.SetUsage(98, 10);   // la prossima risposta dichiara 99 su 100: ancora libero
        using var first = await rig.Client.GetActivityAsync(rig.UserId, activity.Id);
        Assert.NotNull(first);

        using var second = await rig.Client.GetStreamsAsync(rig.UserId, activity.Id);   // dichiara 100 su 100: i dati si tengono
        Assert.NotNull(second);

        var limited = await Assert.ThrowsAsync<StravaRateLimitedException>(() => rig.Client.GetActivityAsync(rig.UserId, activity.Id));
        Assert.Equal(new DateTimeOffset(2026, 3, 10, 10, 15, 0, TimeSpan.Zero), limited.ResetAt);
        Assert.Equal(2, rig.Strava.ApiRequestCount);
    }

    [Fact]
    public async Task TheLimiter_IsFedFromTheUsageHeaders_OrCountsOneWithoutThem()
    {
        await using var rig = await StravaRig.CreateAsync(db);
        rig.Strava.SetRateLimit(300, 3000);
        rig.Strava.SetUsage(41, 700);

        await rig.Client.ListActivitiesAsync(rig.UserId, Before, 1, 10);

        var row = await rig.UsageAsync();
        Assert.Equal((300, 3000, 42, 701), (row.Limit15Minutes, row.LimitDay, row.Usage15Minutes, row.UsageDay));

        rig.Strava.SendRateLimitHeaders = false;
        await rig.Client.ListActivitiesAsync(rig.UserId, Before, 1, 10);

        row = await rig.UsageAsync();
        Assert.Equal((43, 702), (row.Usage15Minutes, row.UsageDay));
    }

    [Theory]
    [InlineData(StravaApiFault.ServerError, StravaApiError.Unavailable)]
    [InlineData(StravaApiFault.AbortConnection, StravaApiError.Unavailable)]
    [InlineData(StravaApiFault.InvalidBody, StravaApiError.Malformed)]
    [InlineData(StravaApiFault.Redirect, StravaApiError.Rejected)]
    [InlineData(StravaApiFault.OversizedBody, StravaApiError.TooLarge)]
    [InlineData(StravaApiFault.OversizedChunkedBody, StravaApiError.TooLarge)]   // nessun Content-Length: il tetto vale sul flusso
    [InlineData(StravaApiFault.GzipBomb, StravaApiError.TooLarge)]   // piccolo in rete, enorme decompresso: il tetto vale sul decompresso
    public async Task OtherFailures_AreMappedToAKind_WithoutBodiesOrUrls(StravaApiFault fault, StravaApiError expected)
    {
        await using var rig = await StravaRig.CreateAsync(db);
        rig.Strava.EnqueueApiFault(fault);

        var error = await Assert.ThrowsAsync<StravaApiException>(() => rig.Client.ListActivitiesAsync(rig.UserId, Before, 1, 10));

        Assert.Equal(expected, error.Error);
        Assert.Equal(1, rig.Strava.ApiRequestCount);   // nessun riprovare in linea e nessun redirect seguito
        Assert.DoesNotContain("http", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Null(error.InnerException);
    }

    [Fact]
    public async Task AnUnreachableStrava_IsUnavailable()
    {
        await using var rig = await StravaRig.CreateAsync(db);
        await rig.Strava.StopAsync();

        var error = await Assert.ThrowsAsync<StravaApiException>(() => rig.Client.ListActivitiesAsync(rig.UserId, Before, 1, 10));

        Assert.Equal(StravaApiError.Unavailable, error.Error);
        Assert.Null(error.StatusCode);
    }

    [Fact]
    public async Task IdentityAnswers_NotLinkedAndReauthRequired_AreSurfacedWithoutCallingStrava()
    {
        await using var rig = await StravaRig.CreateAsync(db);
        var reauth = Guid.NewGuid();
        rig.Identity.SetUser(reauth, IdentityTokenOutcome.ReauthRequired);

        var notLinked = await Assert.ThrowsAsync<StravaApiException>(() => rig.Client.ListActivitiesAsync(Guid.NewGuid(), Before, 1, 10));
        var needsAuth = await Assert.ThrowsAsync<StravaApiException>(() => rig.Client.ListActivitiesAsync(reauth, Before, 1, 10));

        Assert.Equal(StravaApiError.NotLinked, notLinked.Error);
        Assert.Equal(StravaApiError.ReauthRequired, needsAuth.Error);
        Assert.Equal(0, rig.Strava.ApiRequestCount);
    }

    [Fact]
    public async Task AnIdentityFailure_PropagatesAsAnIdentityException()
    {
        await using var rig = await StravaRig.CreateAsync(db);
        rig.Identity.EnqueueInternalFault(IdentityInternalFault.ServerError);

        var error = await Assert.ThrowsAsync<IdentityClientException>(() => rig.Client.ListActivitiesAsync(rig.UserId, Before, 1, 10));

        Assert.Equal(IdentityFailure.Unavailable, error.Failure);
        Assert.Equal(0, rig.Strava.ApiRequestCount);
    }

    [Fact]
    public async Task ACancelledCall_IsCancelled()
    {
        await using var rig = await StravaRig.CreateAsync(db);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => rig.Client.ListActivitiesAsync(rig.UserId, Before, 1, 10, cts.Token));
        Assert.Equal(0, rig.Strava.ApiRequestCount);
    }

    [Fact]
    public async Task Logs_AtTraceLevel_NeverCarryTokensUrlsQueriesHeadersBodiesOrActivityData()
    {
        await using var rig = await StravaRig.CreateAsync(db);
        var activity = Activity(1, segments: 2);
        var gone = Activity(2);
        rig.Strava.SetActivities([activity]);
        var errors = new List<Exception>();

        async Task Run(Func<Task> action)
        {
            try
            {
                await action();
            }
            catch (Exception exception) when (exception is StravaApiException or StravaRateLimitedException or IdentityClientException)
            {
                errors.Add(exception);
            }
        }

        await Run(() => rig.Client.ListActivitiesAsync(rig.UserId, Before, 1, 10));
        await Run(() => rig.Client.GetActivityAsync(rig.UserId, activity.Id));
        await Run(() => rig.Client.GetStreamsAsync(rig.UserId, activity.Id));
        await Run(() => rig.Client.GetActivityAsync(rig.UserId, gone.Id));   // 404
        foreach (var fault in new[] { StravaApiFault.Unauthorized, StravaApiFault.Forbidden, StravaApiFault.ServerError, StravaApiFault.InvalidBody, StravaApiFault.Redirect, StravaApiFault.AbortConnection })
        {
            rig.Strava.EnqueueApiFault(fault);
            await Run(() => rig.Client.GetActivityAsync(rig.UserId, activity.Id));
        }

        rig.Strava.EnqueueApiFault(StravaApiFault.TooManyRequests);
        await Run(() => rig.Client.GetActivityAsync(rig.UserId, activity.Id));
        await Run(() => rig.Client.GetActivityAsync(rig.UserId, activity.Id));   // in pausa
        rig.Identity.EnqueueInternalFault(IdentityInternalFault.ServerError);
        rig.Harness.Clock.Advance(TimeSpan.FromMinutes(20));
        await Run(() => rig.Client.GetActivityAsync(rig.UserId, activity.Id));

        Assert.NotEmpty(rig.Logs.Entries);
        Assert.Contains(rig.Logs.Entries, e => e.Category.Contains("StravaApiClient", StringComparison.Ordinal));
        var secrets = new List<string>
        {
            rig.Athlete.AccessToken, rig.Athlete.RefreshToken, rig.Athlete.AthleteId.ToString(), rig.UserId.ToString(), rig.Identity.ClientSecret,
            rig.Strava.BaseAddress, rig.Identity.BaseAddress, activity.Id.ToString(), activity.Name, gone.Id.ToString(),
        };
        secrets.AddRange(rig.Identity.AllIssuedServiceTokens);
        secrets.AddRange(activity.Segments.SelectMany(s => new[] { s.Name, s.SegmentName }));
        secrets.AddRange(activity.Streams!.LatLng.SelectMany(p => p.Select(c => c.ToString("0.0000", CultureInfo.InvariantCulture))));
        LeakCheck.AssertNoSecrets(rig.Logs.AllText.Concat(errors.Select(e => e.ToString())), secrets, "strava");
        LeakCheck.AssertNoRequestDetails(rig.Logs, errors, "strava");
        Assert.All(errors, e => Assert.Null(e.InnerException));
    }
}
