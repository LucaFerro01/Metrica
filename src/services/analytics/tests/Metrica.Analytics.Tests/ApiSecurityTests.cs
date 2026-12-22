using System.Text.Json;
using Metrica.Contracts;
using Metrica.TestInfrastructure;
using static Metrica.Analytics.Tests.ApiData;
using static Metrica.Analytics.Tests.SnapshotEvents;

namespace Metrica.Analytics.Tests;

/// <summary>
/// API e isolamento (REQ-009, REQ-023, REQ-024, REQ-026; AC-020): ogni utente vede e modifica solo i propri dati, un id altrui e' un 404
/// identico a un id inesistente, l'utente viene solo dal token, un'altra audience o nessun token e' 401, un metodo sbagliato e' 404, e
/// nessuna risposta o log contiene valori del profilo.
/// </summary>
[Collection(InfrastructureCollection.Name)]
[Trait("Category", "Api")]
public sealed class ApiSecurityTests(TimescaleFixture db, NatsFixture nats)
{
    private static readonly DateTimeOffset ApiNow = new(2026, 3, 16, 12, 0, 0, TimeSpan.Zero);

    private static JsonElement Kind(JsonElement profile, string kind) =>
        profile.GetProperty("kinds").EnumerateArray().Single(k => k.GetProperty("kind").GetString() == kind);

    public static TheoryData<string, string> AllEndpoints => new()
    {
        { "GET", "/profile" },
        { "PUT", "/profile/values" },
        { "DELETE", "/profile/values/00000000-0000-0000-0000-000000000001" },
        { "GET", "/profile/proposals" },
        { "POST", "/profile/proposals/00000000-0000-0000-0000-000000000001/confirm" },
        { "POST", "/profile/proposals/00000000-0000-0000-0000-000000000001/reject" },
        { "GET", "/zones" },
        { "PUT", "/zones/hr" },
        { "DELETE", "/zones/hr" },
        { "GET", "/load/settings" },
        { "PUT", "/load/settings" },
        { "GET", "/status" },
        { "GET", "/activities/00000000-0000-0000-0000-000000000001/metrics" },
        { "GET", "/activities/load?ids=00000000-0000-0000-0000-000000000001" },
        { "GET", "/load?from=2026-08-01&to=2026-08-10" },
        { "GET", "/summaries?period=week&from=2026-08-01&to=2026-08-10" },
        { "GET", "/records" },
        { "GET", "/estimates" },
        { "GET", "/compare?aFrom=2026-08-01&aTo=2026-08-10&bFrom=2026-08-11&bTo=2026-08-20" },
    };

    [Theory]
    [MemberData(nameof(AllEndpoints))]
    public async Task WithoutToken_OrWithAnotherAudience_EveryEndpointIs401_WithNoDetails(string method, string path)
    {
        await using var rig = await ApiRig.StartAsync(db, nats);
        var body = method is "PUT" or "POST" ? """{"kind":"weight","validFrom":"2026-01-01","value":70}""" : null;

        var anonymous = await rig.SendAsync(null, new HttpMethod(method), path, raw: body);
        var wrong = new List<ApiResponse>();
        foreach (var audience in new[] { ApiAudiences.Activities, ApiAudiences.Ingestion, ApiAudiences.Identity })
        {
            wrong.Add(await rig.SendAsync(Guid.NewGuid(), new HttpMethod(method), path, raw: body, audience: audience));
        }

        foreach (var response in wrong.Append(anonymous))
        {
            Assert.Equal(401, response.Code);
            Assert.Equal(string.Empty, response.Body);
        }
    }

    [Fact]
    public async Task Ac020_TwoUsersWithDifferentData_EachSeesOnlyTheirOwn()
    {
        var (alice, bob) = (Guid.NewGuid(), Guid.NewGuid());
        await using var rig = await ApiRig.StartAsync(db, nats, ApiNow);
        var aliceWeight = await rig.SeedValueAsync(alice, "weight", "2026-01-01", 61.5);
        var bobWeight = await rig.SeedValueAsync(bob, "weight", "2026-01-01", 88.5);
        await rig.SeedValueAsync(bob, "ftp", "2026-01-01", 310);
        await rig.SendAsync(bob, HttpMethod.Put, "/zones/hr", new { limits = new[] { 120, 140, 160, 175 } });
        await rig.SendAsync(bob, HttpMethod.Put, "/load/settings", new { ctlDays = 60, atlDays = 9 });

        var aliceProfile = await rig.GetAsync(alice, "/profile");
        var bobProfile = await rig.GetAsync(bob, "/profile");

        Assert.Equal(aliceWeight, Kind(aliceProfile.Json, "weight").GetProperty("inForce").GetProperty("id").GetGuid());
        Assert.Equal(61.5, Kind(aliceProfile.Json, "weight").GetProperty("inForce").GetProperty("valueNumber").GetDouble());
        Assert.Equal(JsonValueKind.Null, Kind(aliceProfile.Json, "ftp").GetProperty("inForce").ValueKind);
        Assert.Equal(bobWeight, Kind(bobProfile.Json, "weight").GetProperty("inForce").GetProperty("id").GetGuid());
        Assert.Equal(310, Kind(bobProfile.Json, "ftp").GetProperty("inForce").GetProperty("valueNumber").GetDouble());
        Assert.DoesNotContain("88.5", aliceProfile.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("61.5", bobProfile.Body, StringComparison.Ordinal);
        var aliceZones = (await rig.GetAsync(alice, "/zones")).Json;
        Assert.Equal("default", aliceZones.GetProperty("metrics").EnumerateArray().First().GetProperty("source").GetString());
        Assert.Equal(42, (await rig.GetAsync(alice, "/load/settings")).Json.GetProperty("ctlDays").GetInt32());
        Assert.Empty((await rig.GetAsync(alice, "/profile/proposals")).Json.GetProperty("items").EnumerateArray());
    }

    [Fact]
    public async Task Ac020_AnotherUsersIds_Give404IdenticalToAnUnknownId_AndChangeNothing()
    {
        var (alice, bob) = (Guid.NewGuid(), Guid.NewGuid());
        await using var rig = await ApiRig.StartAsync(db, nats, ApiNow);
        var bobValue = await rig.SeedValueAsync(bob, "weight", "2026-01-01", 88.5);
        var bobProposal = await InsertProposalAsync(db, bob, "ftp", 301);
        var jobsBefore = (await JobsAsync(db, bob)).Count;

        foreach (var action in new (HttpMethod Method, string Foreign, string Unknown, string Code)[]
        {
            (HttpMethod.Delete, $"/profile/values/{bobValue}", $"/profile/values/{Guid.NewGuid()}", "profile-value-not-found"),
            (HttpMethod.Post, $"/profile/proposals/{bobProposal}/confirm", $"/profile/proposals/{Guid.NewGuid()}/confirm", "proposal-not-found"),
            (HttpMethod.Post, $"/profile/proposals/{bobProposal}/reject", $"/profile/proposals/{Guid.NewGuid()}/reject", "proposal-not-found"),
        })
        {
            var foreign = await rig.SendAsync(alice, action.Method, action.Foreign);
            var unknown = await rig.SendAsync(alice, action.Method, action.Unknown);

            Assert.Equal(404, foreign.Code);
            Assert.Equal("application/problem+json", foreign.ContentType);
            Assert.Equal(unknown.Stable, foreign.Stable);
            Assert.Equal(action.Code, foreign.ProblemCode);
            Assert.Equal(unknown.HeaderNames, foreign.HeaderNames);
            Assert.DoesNotContain(bobValue.ToString(), foreign.Body, StringComparison.Ordinal);
            Assert.DoesNotContain(bobProposal.ToString(), foreign.Body, StringComparison.Ordinal);
        }

        Assert.Single(await ValuesAsync(db, bob, "weight"));
        Assert.Equal("pending", await ProposalStatusAsync(db, bobProposal));
        Assert.Equal(jobsBefore, (await JobsAsync(db, bob)).Count);
        Assert.Empty(await ValuesAsync(db, alice));
        Assert.Empty(await JobsAsync(db, alice));
    }

    [Fact]
    public async Task TheUserComesOnlyFromTheToken_NeverFromQueryHeaderOrBody()
    {
        var (alice, bob) = (Guid.NewGuid(), Guid.NewGuid());
        await using var rig = await ApiRig.StartAsync(db, nats, ApiNow);
        await rig.SeedValueAsync(bob, "weight", "2026-01-01", 88.5);

        var aliceProfile = await rig.SendAsync(
            alice, HttpMethod.Get, $"/profile?userId={bob}&user_id={bob}&sub={bob}", headers: [("X-User-Id", bob.ToString()), ("X-Forwarded-User", bob.ToString())]);
        var written = await rig.SendAsync(alice, HttpMethod.Put, $"/profile/values?userId={bob}", new { kind = "weight", validFrom = "2026-01-01", value = 50 });

        Assert.Equal(JsonValueKind.Null, Kind(aliceProfile.Json, "weight").GetProperty("inForce").ValueKind);
        Assert.Equal(201, written.Code);
        Assert.Equal(88.5, Assert.Single(await ValuesAsync(db, bob, "weight")).Number);
        Assert.Equal(50, Assert.Single(await ValuesAsync(db, alice, "weight")).Number);
    }

    [Theory]
    [InlineData("POST", "/profile")]
    [InlineData("PUT", "/profile")]
    [InlineData("DELETE", "/profile")]
    [InlineData("GET", "/profile/values")]
    [InlineData("DELETE", "/profile/values")]
    [InlineData("GET", "/profile/values/00000000-0000-0000-0000-000000000001")]
    [InlineData("PUT", "/profile/proposals")]
    [InlineData("GET", "/profile/proposals/00000000-0000-0000-0000-000000000001/confirm")]
    [InlineData("POST", "/zones")]
    [InlineData("POST", "/zones/hr")]
    [InlineData("GET", "/zones/hr")]
    [InlineData("POST", "/load/settings")]
    [InlineData("DELETE", "/load/settings")]
    [InlineData("POST", "/status")]
    [InlineData("DELETE", "/status")]
    [InlineData("GET", "/profile/values/not-a-guid")]
    [InlineData("DELETE", "/profile/values/not-a-guid")]
    [InlineData("PATCH", "/profile/values")]
    [InlineData("POST", "/load")]
    [InlineData("PUT", "/load")]
    [InlineData("DELETE", "/load")]
    [InlineData("POST", "/summaries")]
    [InlineData("PUT", "/summaries")]
    [InlineData("POST", "/records")]
    [InlineData("DELETE", "/records")]
    [InlineData("POST", "/estimates")]
    [InlineData("PUT", "/estimates")]
    [InlineData("POST", "/compare")]
    [InlineData("DELETE", "/compare")]
    [InlineData("POST", "/activities/00000000-0000-0000-0000-000000000001/metrics")]
    [InlineData("DELETE", "/activities/00000000-0000-0000-0000-000000000001/metrics")]
    [InlineData("GET", "/activities/00000000-0000-0000-0000-000000000001")]
    [InlineData("GET", "/activities/not-a-guid/metrics")]
    [InlineData("GET", "/activities")]
    public async Task AWrongMethodOrAnIdThatIsNotAGuid_Is404WithAToken_AndNeverReachesAHandler(string method, string path)
    {
        var user = Guid.NewGuid();
        await using var rig = await ApiRig.StartAsync(db, nats);

        var withToken = await rig.SendAsync(user, new HttpMethod(method), path);
        var anonymous = await rig.SendAsync(null, new HttpMethod(method), path);

        Assert.Equal(404, withToken.Code);
        Assert.Equal(401, anonymous.Code);
        Assert.Equal(0, await CountAsync(db, "profile_values", user));
    }

    [Fact]
    public async Task ErrorBodies_NeverCarryProfileValuesOrIdentifiers()
    {
        var user = Guid.NewGuid();
        await using var rig = await ApiRig.StartAsync(db, nats, ApiNow);
        var id = Guid.NewGuid();

        var responses = new List<ApiResponse>
        {
            await rig.SendAsync(user, HttpMethod.Put, "/profile/values", new { kind = "weight", validFrom = "2026-01-01", value = 7777.1234 }),
            await rig.SendAsync(user, HttpMethod.Put, "/profile/values", new { kind = "sex", validFrom = "2026-01-01", value = "zqxsex" }),
            await rig.DeleteAsync(user, $"/profile/values/{id}"),
            await rig.PostAsync(user, $"/profile/proposals/{id}/confirm"),
            await rig.SendAsync(user, HttpMethod.Put, "/zones/hr", new { limits = new[] { 9991.5, 2, 3, 4 } }),
            await rig.SendAsync(user, HttpMethod.Put, "/load/settings", new { ctlDays = 98765, atlDays = 7 }),
            await rig.GetAsync(user, "/profile?on=2026-99-99"),
        };

        foreach (var response in responses)
        {
            Assert.InRange(response.Code, 400, 404);
            Assert.Equal("application/problem+json", response.ContentType);
            foreach (var secret in new[] { "7777", "zqxsex", id.ToString(), user.ToString(), "9991", "98765", "2026-99-99" })
            {
                Assert.DoesNotContain(secret, response.Body, StringComparison.Ordinal);
            }
        }
    }

    [Fact]
    public async Task NoLog_ContainsProfileValues_ProposalData_OrUserIds_AcrossAFullRound()
    {
        var logs = new CapturingLoggerProvider();
        var user = Guid.NewGuid();
        var effort = Streams.Activity(
            $"ext-{Guid.NewGuid():N}", Sport.Ride, Streams.Build(1201, power: _ => 313.3131), new DateTimeOffset(2026, 3, 1, 8, 0, 0, TimeSpan.Zero), moving: 1200);
        await Apply.InTransactionAsync(db, new AppliedEvent.Stored(Stored(user, effort, T0.AddSeconds(1))));
        var proposal = Assert.Single(await MetricsData.ProposalsAsync(db, user, "ftp")).Id;
        await using var rig = await ApiRig.StartAsync(db, nats, ApiNow, logs, traceLogs: true);
        string[] secrets = ["77.31337", "181.23456", "1983-04-27", "197.4242", "43.5151", "287.6543", "1.3737", "3.9191", "313.3131", "131.1313", "5454.5454", "zqxsentinelbody", "zqxbadsex", "1999-99-99"];

        var good = new[]
        {
            await rig.PutValueAsync(user, "weight", "2026-01-01", 77.31337),
            await rig.PutValueAsync(user, "height", "2026-01-01", 181.23456),
            await rig.PutValueAsync(user, "birth_date", "2026-01-01", "1983-04-27"),
            await rig.PutValueAsync(user, "sex", "2026-01-01", "female"),
            await rig.PutValueAsync(user, "hr_max", "2026-01-01", 197.4242),
            await rig.PutValueAsync(user, "hr_rest", "2026-01-01", 43.5151),
            await rig.PutValueAsync(user, "css", "2026-01-01", 1.3737),
            await rig.PutValueAsync(user, "run_threshold_pace", "2026-01-01", 3.9191),
            await rig.PutValueAsync(user, "ftp", "2026-01-01", 287.6543),
            await rig.SendAsync(user, HttpMethod.Put, "/zones/hr", new { limits = new[] { 131.1313, 151.1313, 161.1313, 171.1313 } }),
            await rig.SendAsync(user, HttpMethod.Put, "/load/settings", new { ctlDays = 50, atlDays = 10 }),
        };
        var reads = new[]
        {
            await rig.GetAsync(user, "/profile"),
            await rig.GetAsync(user, "/profile?on=2026-02-01"),
            await rig.GetAsync(user, "/zones"),
            await rig.GetAsync(user, "/profile/proposals"),
            await rig.GetAsync(user, "/load/settings"),
        };
        var bad = new[]
        {
            await rig.PutValueAsync(user, "weight", "2026-02-01", 5454.5454),
            await rig.PutValueAsync(user, "sex", "2026-02-01", "zqxbadsex"),
            await rig.PutValueAsync(user, "birth_date", "2026-02-01", "1999-99-99"),
            await rig.SendAsync(user, HttpMethod.Put, "/profile/values", raw: "zqxsentinelbody"),
            await rig.PostAsync(user, $"/profile/proposals/{Guid.NewGuid()}/confirm"),
        };
        var confirmed = await rig.PostAsync(user, $"/profile/proposals/{proposal}/confirm");
        var deleted = await rig.DeleteAsync(user, $"/profile/values/{good[0].Json.GetProperty("id").GetGuid()}");
        await rig.DeleteAsync(user, "/zones/hr");

        // Controlli di sanita': i valori ci sono nelle risposte, quindi la loro assenza dai log non e' casuale; la cattura e' a Trace con EF.
        Assert.All(good.Take(9), r => Assert.True(r.Code is 200 or 201, r.Body));
        Assert.Equal(200, confirmed.Code);
        Assert.Equal(204, deleted.Code);
        Assert.Contains("77.31337", reads[0].Body, StringComparison.Ordinal);
        Assert.Contains("1983-04-27", reads[0].Body, StringComparison.Ordinal);
        var best20 = reads[3].Json.GetProperty("items")[0].GetProperty("explanation").GetProperty("best20min").GetDouble();
        Assert.Contains(best20.ToString(System.Globalization.CultureInfo.InvariantCulture), reads[3].Body, StringComparison.Ordinal);
        Assert.Contains("131.1313", reads[2].Body, StringComparison.Ordinal);
        Assert.All(bad, r => Assert.True(r.Code is 400 or 404, r.Body));
        var messages = logs.Messages.ToArray();
        Assert.Contains(messages, m => m.Contains("DbCommand", StringComparison.Ordinal));

        var all = string.Join('\n', messages);
        foreach (var secret in secrets.Append(best20.ToString(System.Globalization.CultureInfo.InvariantCulture)).Append(user.ToString()).Append(user.ToString("N")).Append("female"))
        {
            Assert.DoesNotContain(secret, all, StringComparison.Ordinal);
        }

        foreach (var response in bad)
        {
            foreach (var secret in secrets)
            {
                Assert.DoesNotContain(secret, response.Body, StringComparison.Ordinal);
            }
        }
    }
}
