using Metrica.Analytics.Formulas;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Metrica.TestInfrastructure;
using static Metrica.Analytics.Tests.ReadJson;

namespace Metrica.Analytics.Tests;

/// <summary>
/// Le letture (REQ-015..REQ-018, REQ-021, REQ-023; AC-020): parametri di data e di periodo validati con codici <c>type</c> stabili e
/// detail fissi (mai il valore ricevuto), limite di 1830 giorni, nessuna data futura, stato «in aggiornamento» dai lavori aperti
/// dell'utente e isolamento tra utenti.
/// </summary>
[Collection(InfrastructureCollection.Name)]
[Trait("Category", "Api")]
public sealed class ReadValidationTests(TimescaleFixture db, NatsFixture nats)
{
    // "Oggi" dell'host di prova: 15 settembre 2026.
    private static readonly DateOnly Today = new(2026, 9, 15);

    private static string Qs(DateOnly from, DateOnly to) => $"from={Day(from)}&to={Day(to)}";

    private static string Compare(string a, string b) => $"/compare?aFrom={a.Split("..")[0]}&aTo={a.Split("..")[1]}&bFrom={b.Split("..")[0]}&bTo={b.Split("..")[1]}";

    public static TheoryData<string> RangeEndpoints => new()
    {
        { "/load?{0}" },
        { "/summaries?period=week&{0}" },
        { "/summaries?period=month&{0}" },
        { "/estimates?{0}" },
    };

    // ------------------------------------------------------------------ parametri mancanti o malformati

    [Theory]
    [InlineData("/load")]
    [InlineData("/load?from=2026-08-01")]
    [InlineData("/load?to=2026-08-10")]
    [InlineData("/summaries?from=2026-08-01&to=2026-08-10")]
    [InlineData("/summaries?period=week&from=2026-08-01")]
    [InlineData("/summaries?period=week&to=2026-08-10")]
    [InlineData("/compare")]
    [InlineData("/compare?aFrom=2026-08-01&aTo=2026-08-10&bFrom=2026-08-11")]
    [InlineData("/compare?aTo=2026-08-10&bFrom=2026-08-11&bTo=2026-08-20")]
    public async Task MissingParameters_Are400InvalidQuery_NamingTheParameterOnly(string path)
    {
        await using var rig = await ApiRig.StartAsync(db, nats);

        var response = await rig.GetAsync(Guid.NewGuid(), path);

        Assert.Equal(400, response.Code);
        Assert.Equal("application/problem+json", response.ContentType);
        Assert.Equal("invalid-query", response.ProblemCode);
    }

    [Theory]
    [InlineData("/load?from=2026-13-01&to=2026-08-10")]
    [InlineData("/load?from=2026-08-01&to=zqxsentinel")]
    [InlineData("/load?from=2026-8-1&to=2026-08-10")]
    [InlineData("/load?from=2026-08-01T00:00:00Z&to=2026-08-10")]
    [InlineData("/load?from=&to=2026-08-10")]
    [InlineData("/load?from=2026-08-01&from=2026-08-02&to=2026-08-10")]
    [InlineData("/load?from=2026-08-01&to=2026-08-10&sport=zqxsport")]
    [InlineData("/load?from=2026-08-01&to=2026-08-10&sport=")]
    [InlineData("/load?from=2026-08-01&to=2026-08-10&sport=Run")]
    [InlineData("/summaries?period=day&from=2026-08-01&to=2026-08-10")]
    [InlineData("/summaries?period=Week&from=2026-08-01&to=2026-08-10")]
    [InlineData("/summaries?period=&from=2026-08-01&to=2026-08-10")]
    [InlineData("/summaries?period=week&period=month&from=2026-08-01&to=2026-08-10")]
    [InlineData("/summaries?period=week&from=31-08-2026&to=2026-09-10")]
    [InlineData("/estimates?from=2026-02-30")]
    [InlineData("/estimates?to=zqxsentinel")]
    [InlineData("/estimates?from=2026-08-01&from=2026-08-02")]
    [InlineData("/compare?aFrom=2026-08-01&aTo=2026-08-10&bFrom=2026-08-11&bTo=zqxsentinel")]
    [InlineData("/compare?aFrom=nope&aTo=2026-08-10&bFrom=2026-08-11&bTo=2026-08-20")]
    public async Task MalformedParameters_Are400InvalidQuery_WithAFixedDetailThatNeverEchoesTheValue(string path)
    {
        await using var rig = await ApiRig.StartAsync(db, nats);

        var response = await rig.GetAsync(Guid.NewGuid(), path);

        Assert.Equal(400, response.Code);
        Assert.Equal("application/problem+json", response.ContentType);
        Assert.Equal("invalid-query", response.ProblemCode);
        Assert.DoesNotContain("zqxsentinel", response.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("zqxsport", response.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("2026-13-01", response.Body, StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ intervalli

    [Theory]
    [MemberData(nameof(RangeEndpoints))]
    public async Task AnInvertedInterval_Is400InvalidRange(string template)
    {
        await using var rig = await ApiRig.StartAsync(db, nats);

        var response = await rig.GetAsync(Guid.NewGuid(), string.Format(template, Qs(new DateOnly(2026, 8, 10), new DateOnly(2026, 8, 1))));

        Assert.Equal(400, response.Code);
        Assert.Equal("application/problem+json", response.ContentType);
        Assert.Equal("invalid-range", response.ProblemCode);
        Assert.DoesNotContain("2026-08-10", response.Body, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(RangeEndpoints))]
    public async Task AnIntervalEndingInTheFuture_Is400InvalidRange_ButTodayIsAccepted(string template)
    {
        await using var rig = await ApiRig.StartAsync(db, nats);

        var future = await rig.GetAsync(Guid.NewGuid(), string.Format(template, Qs(Today, Today.AddDays(1))));
        var allFuture = await rig.GetAsync(Guid.NewGuid(), string.Format(template, Qs(Today.AddDays(1), Today.AddDays(5))));
        var today = await rig.GetAsync(Guid.NewGuid(), string.Format(template, Qs(Today.AddDays(-3), Today)));

        Assert.Equal(400, future.Code);
        Assert.Equal("invalid-range", future.ProblemCode);
        Assert.Equal(400, allFuture.Code);
        Assert.Equal("invalid-range", allFuture.ProblemCode);
        Assert.Equal(200, today.Code);
    }

    [Theory]
    [MemberData(nameof(RangeEndpoints))]
    public async Task AnIntervalOverTheLimit_Is400RangeTooLarge_WhileExactlyTheLimitIsAccepted(string template)
    {
        await using var rig = await ApiRig.StartAsync(db, nats);
        var max = Fitness.MaxRangeDays;   // 1830 giorni, estremi inclusi

        var tooLarge = await rig.GetAsync(Guid.NewGuid(), string.Format(template, Qs(Today.AddDays(-max), Today)));
        var exact = await rig.GetAsync(Guid.NewGuid(), string.Format(template, Qs(Today.AddDays(-(max - 1)), Today)));

        Assert.Equal(400, tooLarge.Code);
        Assert.Equal("application/problem+json", tooLarge.ContentType);
        Assert.Equal("range-too-large", tooLarge.ProblemCode);
        Assert.Equal(200, exact.Code);
    }

    [Fact]
    public async Task Compare_ValidatesEachIntervalIndependently_AndSaysWhichOne()
    {
        await using var rig = await ApiRig.StartAsync(db, nats);
        var max = Fitness.MaxRangeDays;

        var inverted = await rig.GetAsync(Guid.NewGuid(), Compare("2026-08-01..2026-08-10", "2026-08-20..2026-08-11"));
        var future = await rig.GetAsync(Guid.NewGuid(), Compare("2026-08-01..2026-08-10", $"2026-09-01..{Day(Today.AddDays(1))}"));
        var tooLarge = await rig.GetAsync(Guid.NewGuid(), Compare($"{Day(Today.AddDays(-max))}..{Day(Today)}", "2026-08-01..2026-08-10"));
        var ok = await rig.GetAsync(Guid.NewGuid(), Compare($"{Day(Today.AddDays(-(max - 1)))}..{Day(Today)}", $"{Day(Today.AddDays(-(max - 1)))}..{Day(Today)}"));

        Assert.Equal(("invalid-range", 400), (inverted.ProblemCode, inverted.Code));
        Assert.Contains("intervallo B", inverted.Json.GetProperty("detail").GetString(), StringComparison.Ordinal);
        Assert.Equal(("invalid-range", 400), (future.ProblemCode, future.Code));
        Assert.Contains("intervallo B", future.Json.GetProperty("detail").GetString(), StringComparison.Ordinal);
        Assert.Equal(("range-too-large", 400), (tooLarge.ProblemCode, tooLarge.Code));
        Assert.Contains("intervallo A", tooLarge.Json.GetProperty("detail").GetString(), StringComparison.Ordinal);
        Assert.Equal(200, ok.Code);
    }

    [Fact]
    public async Task OptionalEstimateParameters_DefaultToTheLastThirtyDays_AndAnInvertedPairIsRejected()
    {
        await using var rig = await ApiRig.StartAsync(db, nats);

        var onlyFrom = await rig.GetAsync(Guid.NewGuid(), "/estimates?from=2026-09-01");
        var invertedFromOnly = await rig.GetAsync(Guid.NewGuid(), "/estimates?from=2026-09-16");
        var invertedToOnly = await rig.GetAsync(Guid.NewGuid(), "/estimates?to=2020-01-01&from=2026-01-01");

        Assert.Equal(("2026-09-01", "2026-09-15"), (onlyFrom.Json.Str("from"), onlyFrom.Json.Str("to")));
        Assert.Equal("invalid-range", invertedFromOnly.ProblemCode);
        Assert.Equal("invalid-range", invertedToOnly.ProblemCode);
    }

    [Fact]
    public async Task TheClockDecidesWhatIsTheFuture()
    {
        await using var rig = await ApiRig.StartAsync(db, nats, new DateTimeOffset(2026, 9, 15, 23, 59, 0, TimeSpan.Zero));
        var user = Guid.NewGuid();

        Assert.Equal(200, (await rig.GetAsync(user, "/load?from=2026-09-10&to=2026-09-15")).Code);
        Assert.Equal(400, (await rig.GetAsync(user, "/load?from=2026-09-10&to=2026-09-16")).Code);
        rig.Clock.Advance(TimeSpan.FromMinutes(2));   // 16 settembre UTC
        Assert.Equal(200, (await rig.GetAsync(user, "/load?from=2026-09-10&to=2026-09-16")).Code);
    }

    // ------------------------------------------------------------------ in aggiornamento

    [Theory]
    [InlineData("queued", true)]
    [InlineData("running", true)]
    [InlineData("completed", false)]
    [InlineData("failed", false)]
    public async Task Recomputing_IsTrueOnlyWithAnOpenJobOfTheUser_OnEveryRead(string state, bool expected)
    {
        var (user, other) = (Guid.NewGuid(), Guid.NewGuid());
        var activity = await ReadSeed.ActivityAsync(db, user, "2026-08-01T08:00:00Z", "ride", 50);
        await RecomputeData.InsertJobAsync(db, user, "profile:ftp", null, null, state);
        await RecomputeData.InsertJobAsync(db, other, "profile:ftp", null, null, "running");   // il lavoro di un altro utente non conta
        await using var rig = await ApiRig.StartAsync(db, nats);

        foreach (var path in new[]
        {
            "/load?from=2026-08-01&to=2026-08-05",
            "/summaries?period=week&from=2026-08-01&to=2026-08-05",
            "/records",
            "/estimates",
            "/compare?aFrom=2026-08-01&aTo=2026-08-02&bFrom=2026-08-03&bTo=2026-08-04",
            $"/activities/{activity}/metrics",
        })
        {
            var response = await rig.GetAsync(user, path);
            Assert.Equal(200, response.Code);
            Assert.Equal(expected, response.Json.Prop("recomputing").GetBoolean());
        }

        Assert.False((await rig.GetAsync(Guid.NewGuid(), "/records")).Json.Prop("recomputing").GetBoolean());
    }

    [Fact]
    public async Task Recomputing_FollowsTheJobsAsTheyChange_AndTheVersionIsTheCurrentOne()
    {
        var user = Guid.NewGuid();
        await using var rig = await ApiRig.StartAsync(db, nats, configureServices: services =>
        {
            services.RemoveAll<IAlgorithmVersionProvider>();
            services.AddSingleton<IAlgorithmVersionProvider>(new FixedVersion(7));
        });
        Assert.False((await rig.GetAsync(user, "/records")).Json.Prop("recomputing").GetBoolean());

        var job = await RecomputeData.InsertJobAsync(db, user, "profile:ftp", null, null);
        var during = (await rig.GetAsync(user, "/records")).Json;
        await AnalyticsData.ExecuteAsync(db, "UPDATE analytics.recompute_jobs SET state = 'completed' WHERE id = @i", ("i", job));
        var after = (await rig.GetAsync(user, "/records")).Json;

        Assert.True(during.Prop("recomputing").GetBoolean());
        Assert.False(after.Prop("recomputing").GetBoolean());
        Assert.Equal(7, after.Prop("algorithmVersion").GetInt32());
    }

    private sealed class FixedVersion(int version) : IAlgorithmVersionProvider
    {
        public int Version => version;
    }

    // ------------------------------------------------------------------ isolamento (AC-020)

    [Fact]
    public async Task Ac020_TwoUsersWithDifferentData_EachReadsOnlyTheirOwn_OnEveryList()
    {
        var (alice, bob) = (Guid.NewGuid(), Guid.NewGuid());
        await ReadSeed.ActivityAsync(db, alice, "2026-08-03T08:00:00Z", "ride", 70, 30000, 3600, 300);
        await ReadSeed.ActivityAsync(db, bob, "2026-08-03T09:00:00Z", "run", 40, 10000, 3000, 100);
        await ReadSeed.ActivityAsync(db, bob, "2026-08-04T09:00:00Z", "run", 45, 12000, 3400, 120);
        await using var rig = await ApiRig.StartAsync(db, nats);

        var aliceLoad = (await rig.GetAsync(alice, "/load?from=2026-08-03&to=2026-08-04")).Json.Items("days");
        var bobLoad = (await rig.GetAsync(bob, "/load?from=2026-08-03&to=2026-08-04")).Json.Items("days");
        var aliceSummary = (await rig.GetAsync(alice, "/summaries?period=week&from=2026-08-03&to=2026-08-09")).Json.Prop("total");
        var bobSummary = (await rig.GetAsync(bob, "/summaries?period=week&from=2026-08-03&to=2026-08-09")).Json.Prop("total");
        var compare = (await rig.GetAsync(alice, "/compare?aFrom=2026-08-03&aTo=2026-08-03&bFrom=2026-08-04&bTo=2026-08-04")).Json.Prop("total");

        Assert.Equal([70d, 0d], aliceLoad.Select(d => d.Num("load")));
        Assert.Equal([40d, 45d], bobLoad.Select(d => d.Num("load")));
        Assert.Equal((30000d, 1), (aliceSummary.Num("distanceMeters"), aliceSummary.Prop("activityCount").GetInt32()));
        Assert.Equal((22000d, 2), (bobSummary.Num("distanceMeters"), bobSummary.Prop("activityCount").GetInt32()));
        Assert.Equal((30000d, 0d), (compare.Prop("distance").Num("a"), compare.Prop("distance").Num("b")));
    }
}
