using System.Text.Json;
using Metrica.Analytics.Formulas;
using Metrica.TestInfrastructure;
using static Metrica.Analytics.Tests.ApiData;

namespace Metrica.Analytics.Tests;

/// <summary>
/// Profilo con storico (REQ-006, REQ-007; AC-006; DEC-015): scrittura idempotente per (utente, tipo, data), lettura del valore in
/// vigore a una data e dello storico, cancellazione, colonne e unita' di ogni tipo. Nessun valore del profilo e' reale: solo numeri di prova.
/// </summary>
[Collection(InfrastructureCollection.Name)]
[Trait("Category", "Profile")]
public sealed class ProfileApiTests(TimescaleFixture db, NatsFixture nats)
{
    private static JsonElement Kind(JsonElement profile, string kind) =>
        profile.GetProperty("kinds").EnumerateArray().Single(k => k.GetProperty("kind").GetString() == kind);

    [Fact]
    public async Task EmptyProfile_ListsEveryKind_WithNoValuesAndNoProposals()
    {
        await using var rig = await ApiRig.StartAsync(db, nats);

        var response = await rig.GetAsync(Guid.NewGuid(), "/profile");

        Assert.Equal(200, response.Code);
        var profile = response.Json;
        Assert.Equal("2026-09-15", profile.GetProperty("asOf").GetString());
        Assert.Equal(
            ["hr_max", "hr_rest", "ftp", "run_threshold_pace", "css", "weight", "height", "birth_date", "sex"],
            profile.GetProperty("kinds").EnumerateArray().Select(k => k.GetProperty("kind").GetString()));
        foreach (var kind in profile.GetProperty("kinds").EnumerateArray())
        {
            Assert.Equal(JsonValueKind.Null, kind.GetProperty("inForce").ValueKind);
            Assert.Empty(kind.GetProperty("history").EnumerateArray());
        }

        Assert.Empty(profile.GetProperty("pendingProposals").EnumerateArray());
    }

    [Fact]
    public async Task Ac006_AValueFromJanuaryAndADifferentOneFromJuly_AreReadByDate_AndZonesFollowThem()
    {
        var user = Guid.NewGuid();
        await using var rig = await ApiRig.StartAsync(db, nats);
        await rig.SeedValueAsync(user, "hr_max", "2026-01-01", 190);
        await rig.SeedValueAsync(user, "hr_max", "2026-07-01", 186);
        await rig.SeedValueAsync(user, "hr_rest", "2026-01-01", 50);

        var march = (await rig.GetAsync(user, "/profile?on=2026-03-15")).Json;
        var august = (await rig.GetAsync(user, "/profile?on=2026-08-15")).Json;
        var today = (await rig.GetAsync(user, "/profile")).Json;
        var beforeAll = (await rig.GetAsync(user, "/profile?on=2025-12-01")).Json;

        Assert.Equal(190, Kind(march, "hr_max").GetProperty("inForce").GetProperty("valueNumber").GetDouble());
        Assert.Equal(186, Kind(august, "hr_max").GetProperty("inForce").GetProperty("valueNumber").GetDouble());
        Assert.Equal(186, Kind(today, "hr_max").GetProperty("inForce").GetProperty("valueNumber").GetDouble());
        // Prima del primo valore vale il primo (DEC-015).
        Assert.Equal(190, Kind(beforeAll, "hr_max").GetProperty("inForce").GetProperty("valueNumber").GetDouble());
        Assert.Equal("2025-12-01", beforeAll.GetProperty("asOf").GetString());

        // Lo storico e' completo e in ordine di data, qualunque sia la data di lettura.
        var history = Kind(march, "hr_max").GetProperty("history").EnumerateArray().ToList();
        Assert.Equal(["2026-01-01", "2026-07-01"], history.Select(h => h.GetProperty("validFrom").GetString()));
        Assert.Equal([190d, 186d], history.Select(h => h.GetProperty("valueNumber").GetDouble()));

        // Le zone di marzo usano 190, quelle di agosto 186 (riserva = max - riposo; limiti al 60/70/80/90%).
        Assert.Equal(new[] { 134d, 148d, 162d, 176d }.AsEnumerable(), HrLimits((await rig.GetAsync(user, "/zones?on=2026-03-15")).Json));
        Assert.Equal(new[] { 131.6, 145.2, 158.8, 172.4 }.AsEnumerable(), HrLimits((await rig.GetAsync(user, "/zones?on=2026-08-15")).Json));
    }

    private static double[] HrLimits(JsonElement zones)
    {
        var hr = zones.GetProperty("metrics").EnumerateArray().Single(m => m.GetProperty("metric").GetString() == "hr");
        return [.. hr.GetProperty("zones").EnumerateArray().Where(z => z.GetProperty("upperBound").ValueKind != JsonValueKind.Null)
            .Select(z => Math.Round(z.GetProperty("upperBound").GetDouble(), 6))];
    }

    [Theory]
    [InlineData("hr_max", 190.0, null)]
    [InlineData("hr_rest", 48.0, null)]
    [InlineData("ftp", 255.5, null)]
    [InlineData("run_threshold_pace", 3.8, null)]
    [InlineData("css", 1.1, null)]
    [InlineData("weight", 68.4, null)]
    [InlineData("height", 176.0, null)]
    [InlineData("birth_date", null, "1990-05-17")]
    [InlineData("sex", null, "female")]
    public async Task EveryKind_IsStoredInTheRightColumn_AndReadBackWithItsUnit(string kind, double? number, string? text)
    {
        var user = Guid.NewGuid();
        await using var rig = await ApiRig.StartAsync(db, nats);

        var put = await rig.PutValueAsync(user, kind, "2026-02-01", (object?)number ?? text!);

        Assert.Equal(201, put.Code);
        Assert.Equal("application/json", put.ContentType);
        var row = Assert.Single(await ValuesAsync(db, user, kind));
        Assert.Equal(D("2026-02-01"), row.ValidFrom);
        Assert.Equal(number, row.Number);
        Assert.Equal(text, row.Text);
        Assert.Equal(row.Id, put.Json.GetProperty("id").GetGuid());
        Assert.Equal(kind, put.Json.GetProperty("kind").GetString());
        Assert.Equal("2026-02-01", put.Json.GetProperty("validFrom").GetString());
        var read = Kind((await rig.GetAsync(user, "/profile")).Json, kind);
        Assert.Equal(row.Id, read.GetProperty("inForce").GetProperty("id").GetGuid());
        var expectedUnit = kind switch
        {
            "hr_max" or "hr_rest" => "bpm",
            "ftp" => "W",
            "run_threshold_pace" or "css" => "m/s",
            "weight" => "kg",
            "height" => "cm",
            _ => null,
        };
        Assert.Equal(expectedUnit, read.GetProperty("unit").ValueKind == JsonValueKind.Null ? null : read.GetProperty("unit").GetString());
        Assert.Equal(number is null ? JsonValueKind.Null : JsonValueKind.Number, read.GetProperty("inForce").GetProperty("valueNumber").ValueKind);
        Assert.Equal(text is null ? JsonValueKind.Null : JsonValueKind.String, read.GetProperty("inForce").GetProperty("valueText").ValueKind);
    }

    [Fact]
    public async Task Put_IsIdempotentPerUserKindAndDate_AndReplacesTheValueOnTheSameDate()
    {
        var user = Guid.NewGuid();
        await using var rig = await ApiRig.StartAsync(db, nats);

        var first = await rig.PutValueAsync(user, "weight", "2026-03-01", 70);
        var again = await rig.PutValueAsync(user, "weight", "2026-03-01", 70);
        var replaced = await rig.PutValueAsync(user, "weight", "2026-03-01", 71.5);

        Assert.Equal([201, 200, 200], new[] { first.Code, again.Code, replaced.Code });
        var id = first.Json.GetProperty("id").GetGuid();
        Assert.Equal(id, again.Json.GetProperty("id").GetGuid());
        Assert.Equal(id, replaced.Json.GetProperty("id").GetGuid());
        var row = Assert.Single(await ValuesAsync(db, user));
        Assert.Equal(71.5, row.Number);
        // La stessa richiesta ripetuta non cambia nulla e non chiede un altro ricalcolo; la correzione si': due lavori in tutto.
        Assert.Equal(2, (await JobsAsync(db, user)).Count);
    }

    [Fact]
    public async Task ConcurrentPutsOnTheSameKeyAndDate_LeaveOneRow_AndNeverFail()
    {
        var user = Guid.NewGuid();
        await using var rig = await ApiRig.StartAsync(db, nats);

        var responses = await Task.WhenAll(Enumerable.Range(0, 10).Select(i => rig.PutValueAsync(user, "ftp", "2026-04-01", 200 + i)));

        Assert.All(responses, r => Assert.True(r.Code is 200 or 201, r.Body));
        Assert.Equal(1, responses.Count(r => r.Code == 201));
        Assert.Single(await ValuesAsync(db, user, "ftp"));
    }

    [Fact]
    public async Task Delete_RemovesTheValue_AndASecondDeleteIsNotFound()
    {
        var user = Guid.NewGuid();
        await using var rig = await ApiRig.StartAsync(db, nats);
        var id = await rig.SeedValueAsync(user, "height", "2026-01-01", 180);
        var keep = await rig.SeedValueAsync(user, "height", "2026-06-01", 181);

        var deleted = await rig.DeleteAsync(user, $"/profile/values/{id}");
        var again = await rig.DeleteAsync(user, $"/profile/values/{id}");

        Assert.Equal(204, deleted.Code);
        Assert.Equal(string.Empty, deleted.Body);
        Assert.Equal(404, again.Code);
        Assert.Equal(keep, Assert.Single(await ValuesAsync(db, user, "height")).Id);
    }

    [Fact]
    public async Task OnParameter_MustBeAnIsoDate_AndAnInvalidOneIsAQueryError()
    {
        await using var rig = await ApiRig.StartAsync(db, nats);

        foreach (var path in new[] { "/profile?on=15-03-2026", "/profile?on=2026-02-30", "/profile?on=", "/profile?on=2026-03-01&on=2026-03-02", "/zones?on=abc" })
        {
            var response = await rig.GetAsync(Guid.NewGuid(), path);
            Assert.Equal(400, response.Code);
            Assert.Equal("application/problem+json", response.ContentType);
            Assert.Equal("invalid-query", response.ProblemCode);
            Assert.DoesNotContain("2026-02-30", response.Body, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task ValuesOfAKindDoNotAffectOtherKinds_OrOtherUsers()
    {
        var (alice, bob) = (Guid.NewGuid(), Guid.NewGuid());
        await using var rig = await ApiRig.StartAsync(db, nats);
        await rig.SeedValueAsync(alice, "weight", "2026-01-01", 60);
        await rig.SeedValueAsync(bob, "weight", "2026-01-01", 90);

        var aliceProfile = (await rig.GetAsync(alice, "/profile")).Json;

        Assert.Equal(60, Kind(aliceProfile, "weight").GetProperty("inForce").GetProperty("valueNumber").GetDouble());
        Assert.Equal(JsonValueKind.Null, Kind(aliceProfile, "height").GetProperty("inForce").ValueKind);
        Assert.Single(Kind(aliceProfile, "weight").GetProperty("history").EnumerateArray());
        Assert.Equal(AlgorithmInfo.Version, Assert.Single(await JobsAsync(db, alice)).AlgorithmVersion);
    }
}
