using System.Text.Json;
using Metrica.TestInfrastructure;
using static Metrica.Analytics.Tests.ApiData;

namespace Metrica.Analytics.Tests;

/// <summary>
/// Validazione del profilo (REQ-007; AC-007): ogni rifiuto e' un 400 con un errore per campo come codice <c>type</c> stabile; il profilo
/// non cambia, nessun lavoro di ricalcolo nasce e il valore ricevuto non compare mai nella risposta.
/// </summary>
[Collection(InfrastructureCollection.Name)]
[Trait("Category", "Profile")]
public sealed class ProfileValidationTests(TimescaleFixture db, NatsFixture nats)
{
    public static TheoryData<string, string, string, string> RejectedValues => new()
    {
        // kind, validFrom, valore JSON, errore atteso (campo=codice)
        { "ftp", "2026-01-01", "-250", "value=out-of-range" },
        { "ftp", "2026-01-01", "0", "value=out-of-range" },
        { "ftp", "2026-01-01", "19.9", "value=out-of-range" },
        { "ftp", "2026-01-01", "2500.1", "value=out-of-range" },
        { "hr_max", "2026-01-01", "99", "value=out-of-range" },
        { "hr_max", "2026-01-01", "251", "value=out-of-range" },
        { "hr_rest", "2026-01-01", "24", "value=out-of-range" },
        { "hr_rest", "2026-01-01", "121", "value=out-of-range" },
        { "weight", "2026-01-01", "19", "value=out-of-range" },
        { "weight", "2026-01-01", "401", "value=out-of-range" },
        { "weight", "2026-01-01", "-70", "value=out-of-range" },
        { "height", "2026-01-01", "79", "value=out-of-range" },
        { "height", "2026-01-01", "261", "value=out-of-range" },
        { "height", "2026-01-01", "1.8", "value=out-of-range" },
        { "run_threshold_pace", "2026-01-01", "0.5", "value=out-of-range" },
        { "run_threshold_pace", "2026-01-01", "9", "value=out-of-range" },
        { "css", "2026-01-01", "0.1", "value=out-of-range" },
        { "css", "2026-01-01", "3.1", "value=out-of-range" },
        { "birth_date", "2026-01-01", "\"1990-13-45\"", "value=invalid-format" },
        { "birth_date", "2026-01-01", "\"17/05/1990\"", "value=invalid-format" },
        { "birth_date", "2026-01-01", "\"1990-5-7\"", "value=invalid-format" },
        { "birth_date", "2026-01-01", "\"1990-05-17T00:00:00Z\"", "value=invalid-format" },
        { "birth_date", "2026-01-01", "\"2026-09-16\"", "value=out-of-range" },
        { "birth_date", "2026-01-01", "\"1800-01-01\"", "value=out-of-range" },
        { "sex", "2026-01-01", "\"other\"", "value=unknown-value" },
        { "sex", "2026-01-01", "\"Male\"", "value=unknown-value" },
        { "sex", "2026-01-01", "\"\"", "value=unknown-value" },
        { "sex", "2026-01-01", "1", "value=invalid-type" },
        { "weight", "2026-01-01", "\"70\"", "value=invalid-type" },
        { "weight", "2026-01-01", "true", "value=invalid-type" },
        { "weight", "2026-01-01", "[70]", "value=invalid-type" },
        { "weight", "2026-01-01", "null", "value=required" },
        { "weight", "2026-01-01", "1e999", "value=not-finite" },
        { "weight", "2026-01-01", "-1e999", "value=not-finite" },
        { "weight", "26-01-01", "70", "validFrom=invalid-format" },
        { "weight", "2026-02-30", "70", "validFrom=invalid-format" },
        { "weight", "2026-1-1", "70", "validFrom=invalid-format" },
        { "weight", "2026-01-01T00:00:00Z", "70", "validFrom=invalid-format" },
        { "weight", "2028-01-01", "70", "validFrom=out-of-range" },
        { "weight", "1969-12-31", "70", "validFrom=out-of-range" },
        { "vo2max", "2026-01-01", "50", "kind=unknown-kind" },
        { "Weight", "2026-01-01", "70", "kind=unknown-kind" },
        { "", "2026-01-01", "70", "kind=unknown-kind" },
    };

    [Theory]
    [MemberData(nameof(RejectedValues))]
    public async Task Ac007_InvalidValue_IsRejectedWithAFieldCode_AndTheProfileDoesNotChange(string kind, string validFrom, string valueJson, string expected)
    {
        var user = Guid.NewGuid();
        await using var rig = await ApiRig.StartAsync(db, nats);
        await rig.SeedValueAsync(user, "weight", "2025-06-01", 72);
        var jobsBefore = (await JobsAsync(db, user)).Count;
        var body = $$"""{"kind":{{JsonSerializer.Serialize(kind)}},"validFrom":{{JsonSerializer.Serialize(validFrom)}},"value":{{valueJson}}}""";

        var response = await rig.SendAsync(user, HttpMethod.Put, "/profile/values", raw: body);

        Assert.Equal(400, response.Code);
        Assert.Equal("application/problem+json", response.ContentType);
        Assert.Equal("validation-failed", response.ProblemCode);
        Assert.Contains(expected, response.FieldErrors);
        // Nessun testo libero e nessun valore ricevuto nella risposta (ne' titolo, ne' dettaglio).
        var problem = response.Json;
        Assert.Equal(400, problem.GetProperty("status").GetInt32());
        foreach (var fragment in new[] { validFrom, valueJson.Trim('"') }.Where(f => f.Length >= 4 && f != "true" && f != "null"))
        {
            Assert.DoesNotContain(fragment, response.Body, StringComparison.Ordinal);
        }

        var stored = Assert.Single(await ValuesAsync(db, user));
        Assert.Equal(72, stored.Number);
        Assert.Equal(jobsBefore, (await JobsAsync(db, user)).Count);
    }

    [Theory]
    [InlineData("")]
    [InlineData("non json")]
    [InlineData("{\"kind\":")]
    [InlineData("[]")]
    [InlineData("\"weight\"")]
    [InlineData("42")]
    [InlineData("null")]
    public async Task Ac007_ABodyThatIsNotAJsonObject_IsRejected_WithoutEchoingIt(string raw)
    {
        var user = Guid.NewGuid();
        await using var rig = await ApiRig.StartAsync(db, nats);

        var response = await rig.SendAsync(user, HttpMethod.Put, "/profile/values", raw: raw);

        Assert.Equal(400, response.Code);
        Assert.Equal("application/problem+json", response.ContentType);
        Assert.Equal("invalid-body", response.ProblemCode);
        if (raw.Length >= 4)
        {
            Assert.DoesNotContain(raw, response.Body, StringComparison.Ordinal);
        }

        Assert.Empty(await ValuesAsync(db, user));
    }

    [Fact]
    public async Task Ac007_ABodyThatIsTooLarge_IsRejected()
    {
        var user = Guid.NewGuid();
        await using var rig = await ApiRig.StartAsync(db, nats);

        var response = await rig.SendAsync(user, HttpMethod.Put, "/profile/values", raw: "{\"kind\":\"weight\",\"validFrom\":\"2026-01-01\",\"value\":70,\"x\":\"" + new string('a', 20_000) + "\"}");

        Assert.Equal(400, response.Code);
        Assert.Equal("invalid-body", response.ProblemCode);
        Assert.Empty(await ValuesAsync(db, user));
    }

    [Fact]
    public async Task Ac007_MissingFields_AreReportedOnePerField()
    {
        var user = Guid.NewGuid();
        await using var rig = await ApiRig.StartAsync(db, nats);

        var response = await rig.SendAsync(user, HttpMethod.Put, "/profile/values", raw: "{}");

        Assert.Equal(400, response.Code);
        Assert.Equal(["kind=required", "validFrom=required", "value=required"], response.FieldErrors.Order(StringComparer.Ordinal));
        Assert.Empty(await ValuesAsync(db, user));
    }

    [Fact]
    public async Task Ac007_UnknownProperties_AreRejected_SoATypoNeverSilentlyDropsData()
    {
        var user = Guid.NewGuid();
        var other = Guid.NewGuid();
        await using var rig = await ApiRig.StartAsync(db, nats);

        var snake = await rig.SendAsync(user, HttpMethod.Put, "/profile/values", raw: """{"kind":"weight","valid_from":"2026-01-01","value":70}""");
        var withUser = await rig.SendAsync(user, HttpMethod.Put, "/profile/values", raw: $$"""{"kind":"weight","validFrom":"2026-01-01","value":70,"userId":"{{other}}"}""");

        foreach (var response in new[] { snake, withUser })
        {
            Assert.Equal(400, response.Code);
            Assert.Contains("body=unknown-field", response.FieldErrors);
            Assert.DoesNotContain("valid_from", response.Body, StringComparison.Ordinal);
            Assert.DoesNotContain(other.ToString(), response.Body, StringComparison.Ordinal);
        }

        Assert.Empty(await ValuesAsync(db, user));
        Assert.Empty(await ValuesAsync(db, other));
    }

    [Fact]
    public async Task Ac007_RestingHeartRateAtOrAboveTheMaximum_IsRejected_InEitherOrder()
    {
        var user = Guid.NewGuid();
        await using var rig = await ApiRig.StartAsync(db, nats);
        await rig.SeedValueAsync(user, "hr_max", "2026-01-01", 190);

        var above = await rig.PutValueAsync(user, "hr_rest", "2026-01-01", 120);
        Assert.Equal(201, above.Code);   // 120 < 190: valido, e' il limite massimo dell'intervallo
        await rig.SeedValueAsync(user, "hr_max", "2026-01-01", 121);   // sostituzione ancora valida (121 > 120)
        var equal = await rig.PutValueAsync(user, "hr_max", "2026-01-01", 120);
        var below = await rig.PutValueAsync(user, "hr_max", "2026-01-01", 100);

        Assert.Equal(400, equal.Code);
        Assert.Contains("value=hr-rest-not-below-hr-max", equal.FieldErrors);
        Assert.Equal(400, below.Code);
        Assert.Contains("value=hr-rest-not-below-hr-max", below.FieldErrors);
        Assert.Equal(121, Assert.Single(await ValuesAsync(db, user, "hr_max")).Number);
        Assert.Equal(120, Assert.Single(await ValuesAsync(db, user, "hr_rest")).Number);
    }

    [Fact]
    public async Task Ac007_ARestingRateAboveTheMaximumInForceOnPartOfItsValidity_IsRejected_AndNothingChanges()
    {
        var user = Guid.NewGuid();
        await using var rig = await ApiRig.StartAsync(db, nats);
        await rig.SeedValueAsync(user, "hr_max", "2026-01-01", 180);
        await rig.SeedValueAsync(user, "hr_max", "2026-07-01", 110);

        // 115 e' sotto 180 in gennaio ma sopra 110 da luglio (e il primo valore vale anche all'indietro): rifiutato per intero.
        var wholeRange = await rig.PutValueAsync(user, "hr_rest", "2026-01-01", 115);
        Assert.Empty(await ValuesAsync(db, user, "hr_rest"));
        await rig.SeedValueAsync(user, "hr_rest", "2026-01-01", 100);
        var jobsBefore = (await JobsAsync(db, user)).Count;

        // Un secondo valore valido a marzo (111 < 180) diventa incoerente da luglio (massimo 110).
        var laterRest = await rig.PutValueAsync(user, "hr_rest", "2026-03-01", 111);
        // Abbassare il massimo di luglio a 100 lascia il riposo (100) non sotto il massimo.
        var lowerMaximum = await rig.PutValueAsync(user, "hr_max", "2026-07-01", 100);

        foreach (var response in new[] { wholeRange, laterRest, lowerMaximum })
        {
            Assert.Equal(400, response.Code);
            Assert.Contains("value=hr-rest-not-below-hr-max", response.FieldErrors);
        }

        Assert.Equal(100, Assert.Single(await ValuesAsync(db, user, "hr_rest")).Number);
        Assert.Equal([180d, 110d], (await ValuesAsync(db, user, "hr_max")).Select(v => v.Number!.Value));
        Assert.Equal(jobsBefore, (await JobsAsync(db, user)).Count);
    }

    [Fact]
    public async Task Ac007_DeletingAMaximumThatWouldLeaveRestAboveIt_IsAConflict_AndTheValueStays()
    {
        var user = Guid.NewGuid();
        await using var rig = await ApiRig.StartAsync(db, nats);
        await rig.SeedValueAsync(user, "hr_max", "2026-01-01", 110);
        var high = await rig.SeedValueAsync(user, "hr_max", "2026-07-01", 190);
        await rig.SeedValueAsync(user, "hr_rest", "2026-01-01", 50);
        await rig.SeedValueAsync(user, "hr_rest", "2026-07-01", 115);
        var jobsBefore = (await JobsAsync(db, user)).Count;

        // Senza il massimo di luglio varrebbe 110 con un riposo di 115.
        var response = await rig.DeleteAsync(user, $"/profile/values/{high}");

        Assert.Equal(409, response.Code);
        Assert.Equal("application/problem+json", response.ContentType);
        Assert.Equal("hr-rest-not-below-hr-max", response.ProblemCode);
        Assert.Equal(2, (await ValuesAsync(db, user, "hr_max")).Count);
        Assert.Equal(jobsBefore, (await JobsAsync(db, user)).Count);
    }
}
