using System.Net;
using System.Text.Json;
using Metrica.Contracts;
using Metrica.TestInfrastructure;

namespace Metrica.Activities.Tests;

/// <summary>
/// Fonte e segmenti nelle API di lettura (T06; REQ-022; AC-012, AC-019): <c>source</c> nella lista e nel dettaglio, elenco
/// <c>segments</c> nel dettaglio ordinato per posizione nell'attivita', filtro <c>source</c> validato (400 come gli altri
/// filtri), isolamento per utente (404 identico a un id inesistente). I dati si inseriscono direttamente nel database.
/// </summary>
[Collection(InfrastructureCollection.Name)]
[Trait("Category", "Api")]
public sealed class ActivitySourceAndSegmentsApiTests(TimescaleFixture db, NatsFixture nats)
{
    private static readonly DateTimeOffset Base = new(2026, 5, 6, 7, 0, 0, TimeSpan.Zero);

    private static SeedActivity With(Guid user, string source, int hours = 0, IReadOnlyList<SegmentEffortData>? segments = null) =>
        SeedActivity.New(user, Sport.Ride, Base.AddHours(hours)) with { Source = source, Segments = segments };

    private static SegmentEffortData Seg(string id, double start, double end, int? pr = null, int? kom = null, string? name = null) =>
        new(id, name ?? $"Segmento {id}", 812.5, end - start, start, end, pr, kom);

    [Fact]
    public async Task List_ExposesTheSource_ForFileAndStravaActivities()
    {
        var user = Guid.NewGuid();
        var file = With(user, "file", hours: 0);
        var strava = With(user, "strava", hours: 1);
        await ApiData.InsertAsync(db, file, strava);
        await using var host = ActivitiesHost.Development(db, nats, userId: user);
        using var client = host.Start();

        var page = await ApiData.ListAsync(client);

        Assert.Equal(["strava", "file"], page.Items.Select(i => i.Source));
        using var json = JsonDocument.Parse(await client.GetStringAsync("/activities"));
        Assert.All(json.RootElement.GetProperty("items").EnumerateArray(), i => Assert.True(i.TryGetProperty("source", out _)));
    }

    [Fact]
    public async Task Detail_ExposesTheSource_AndAnEmptySegmentsListWhenThereAreNone()
    {
        var user = Guid.NewGuid();
        var file = With(user, "file");
        var strava = With(user, "strava", hours: 1);
        await ApiData.InsertAsync(db, file, strava);
        await using var host = ActivitiesHost.Development(db, nats, userId: user);
        using var client = host.Start();

        var fileDetail = await ApiData.DetailAsync(client, file.Id);
        var stravaDetail = await ApiData.DetailAsync(client, strava.Id);

        Assert.Equal("file", fileDetail.Source);
        Assert.Equal("strava", stravaDetail.Source);
        Assert.Empty(fileDetail.Segments);
        Assert.Empty(stravaDetail.Segments);
        using var json = JsonDocument.Parse(await client.GetStringAsync($"/activities/{file.Id}"));
        Assert.Equal(JsonValueKind.Array, json.RootElement.GetProperty("segments").ValueKind);   // mai null o assente
    }

    [Fact]
    public async Task Detail_ReturnsSegmentsWithEveryField_OrderedByPositionInTheActivity()
    {
        var user = Guid.NewGuid();
        var activity = With(user, "strava", segments:
        [
            Seg("c", 600, 700, pr: 2),
            Seg("a", 100, 400, pr: 1, kom: 3, name: "Salita è \"ripida\""),
            Seg("d", 600, 650, kom: 10),    // stesso inizio di "c", fine anteriore: viene prima
            Seg("b", 100, 450),             // stesso inizio di "a", fine posteriore: viene dopo
        ]);
        await ApiData.InsertAsync(db, activity);
        await using var host = ActivitiesHost.Development(db, nats, userId: user);
        using var client = host.Start();

        var detail = await ApiData.DetailAsync(client, activity.Id);

        Assert.Equal(["a", "b", "d", "c"], detail.Segments.Select(s => s.ExternalSegmentId));
        var first = detail.Segments[0];
        Assert.Equal("Salita è \"ripida\"", first.Name);
        Assert.Equal(812.5, first.DistanceMeters);
        Assert.Equal(300, first.ElapsedSeconds);
        Assert.Equal(100, first.StartOffsetSeconds);
        Assert.Equal(400, first.EndOffsetSeconds);
        Assert.Equal(1, first.PrRank);
        Assert.Equal(3, first.KomRank);
        Assert.Null(detail.Segments[1].PrRank);
        Assert.Null(detail.Segments[1].KomRank);

        using var json = JsonDocument.Parse(await client.GetStringAsync($"/activities/{activity.Id}"));
        var raw = json.RootElement.GetProperty("segments")[1];
        Assert.Equal(JsonValueKind.Null, raw.GetProperty("prRank").ValueKind);   // presente e null, non omesso
        Assert.Equal(JsonValueKind.Null, raw.GetProperty("komRank").ValueKind);
        Assert.Equal(
            ["distanceMeters", "elapsedSeconds", "endOffsetSeconds", "externalSegmentId", "komRank", "name", "prRank", "startOffsetSeconds"],
            raw.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));

        var again = await ApiData.DetailAsync(client, activity.Id);   // ordine stabile tra due letture
        Assert.Equal(detail.Segments.Select(s => s.ExternalSegmentId), again.Segments.Select(s => s.ExternalSegmentId));
    }

    [Fact]
    public async Task Detail_ReturnsOnlyTheSegmentsOfThatActivity()
    {
        var user = Guid.NewGuid();
        var one = With(user, "strava", hours: 0, segments: [Seg("one-1", 0, 10), Seg("one-2", 20, 30)]);
        var two = With(user, "strava", hours: 1, segments: [Seg("two-1", 0, 10)]);
        await ApiData.InsertAsync(db, one, two);
        await using var host = ActivitiesHost.Development(db, nats, userId: user);
        using var client = host.Start();

        Assert.Equal(["one-1", "one-2"], (await ApiData.DetailAsync(client, one.Id)).Segments.Select(s => s.ExternalSegmentId));
        Assert.Equal(["two-1"], (await ApiData.DetailAsync(client, two.Id)).Segments.Select(s => s.ExternalSegmentId));
    }

    [Fact]
    public async Task OtherUsersActivity_IsA404IdenticalToAMissingId_AndNeverLeaksItsSegments()
    {
        var (alice, bob) = (Guid.NewGuid(), Guid.NewGuid());
        var secret = With(alice, "strava", segments: [Seg("secret-seg", 0, 10, name: "zqxsegretoalice")]);
        await ApiData.InsertAsync(db, secret);
        await using var bobHost = ActivitiesHost.Development(db, nats, userId: bob);
        using var bobClient = bobHost.Start();

        var other = await ApiData.AssertProblemAsync(await bobClient.GetAsync($"/activities/{secret.Id}"), HttpStatusCode.NotFound);
        var missing = await ApiData.AssertProblemAsync(await bobClient.GetAsync($"/activities/{Guid.NewGuid()}"), HttpStatusCode.NotFound);

        Assert.Equal(missing, other);
        Assert.DoesNotContain("zqxsegretoalice", other);
        Assert.Empty((await ApiData.ListAsync(bobClient)).Items);
        Assert.Empty((await ApiData.ListAsync(bobClient, "?source=strava")).Items);
    }

    [Fact]
    public async Task SourceFilter_ReturnsOnlyThatSource_WithItsTotal_AndCombinesWithOtherFilters()
    {
        var (user, other) = (Guid.NewGuid(), Guid.NewGuid());
        var fileRun = SeedActivity.New(user, Sport.Run, Base) with { Source = "file" };
        var stravaRun = SeedActivity.New(user, Sport.Run, Base.AddHours(1)) with { Source = "strava" };
        var stravaRide = SeedActivity.New(user, Sport.Ride, Base.AddHours(2)) with { Source = "strava" };
        var othersStrava = SeedActivity.New(other, Sport.Run, Base.AddHours(3)) with { Source = "strava" };
        await ApiData.InsertAsync(db, fileRun, stravaRun, stravaRide, othersStrava);
        await using var host = ActivitiesHost.Development(db, nats, userId: user);
        using var client = host.Start();

        var strava = await ApiData.ListAsync(client, "?source=strava");
        Assert.Equal(2, strava.Total);
        Assert.Equal([stravaRide.Id, stravaRun.Id], strava.Items.Select(i => i.Id));

        var file = await ApiData.ListAsync(client, "?source=file");
        Assert.Equal(1, file.Total);
        Assert.Equal(fileRun.Id, Assert.Single(file.Items).Id);

        var combined = await ApiData.ListAsync(client, "?source=strava&sport=run");
        Assert.Equal(stravaRun.Id, Assert.Single(combined.Items).Id);
        Assert.Equal(1, combined.Total);

        var paged = await ApiData.ListAsync(client, "?source=strava&pageSize=1&page=2");
        Assert.Equal(2, paged.Total);
        Assert.Equal(stravaRun.Id, Assert.Single(paged.Items).Id);

        Assert.Equal(3, (await ApiData.ListAsync(client)).Total);   // senza filtro: tutte le fonti
    }

    [Fact]
    public async Task SourceFilter_WithNoMatch_Returns200WithEmptyItems()
    {
        var user = Guid.NewGuid();
        await ApiData.InsertAsync(db, With(user, "file"));
        await using var host = ActivitiesHost.Development(db, nats, userId: user);
        using var client = host.Start();

        var page = await ApiData.ListAsync(client, "?source=strava");

        Assert.Empty(page.Items);
        Assert.Equal(0, page.Total);
    }

    [Theory]
    [InlineData("?source=")]
    [InlineData("?source=Strava")]
    [InlineData("?source=FILE")]
    [InlineData("?source=garmin")]
    [InlineData("?source=strava%20")]
    [InlineData("?source=0")]
    [InlineData("?source=strava&source=file")]
    [InlineData("?source=strava,file")]
    [InlineData("?source=%27%20OR%201%3D1--")]
    public async Task SourceFilter_WithAnInvalidValue_Returns400_WithoutEchoingTheValue(string query)
    {
        var user = Guid.NewGuid();
        await using var host = ActivitiesHost.Development(db, nats, userId: user);
        using var client = host.Start();

        var problem = await ApiData.AssertProblemAsync(await client.GetAsync("/activities" + query), HttpStatusCode.BadRequest);

        Assert.Contains("urn:metrica:problem:invalid-query", problem);
        Assert.Contains("'source'", problem);
        Assert.DoesNotContain("garmin", problem);
        Assert.DoesNotContain("OR 1", problem);
    }

    [Fact]
    public async Task OpenApi_DescribesSourceSegmentsAndTheSourceFilter()
    {
        await MigratedDatabase.EnsureAsync(db);
        await using var host = ActivitiesHost.Development(db, nats, userId: Guid.NewGuid());
        using var client = host.Start();

        using var document = JsonDocument.Parse(await client.GetStringAsync("/openapi/v1.json"));
        var root = document.RootElement;
        var schemas = root.GetProperty("components").GetProperty("schemas");

        foreach (var schema in new[] { "ActivityListItem", "ActivityDetail" })
        {
            var source = schemas.GetProperty(schema).GetProperty("properties").GetProperty("source");
            Assert.Equal(["string"], TypeNames(source));   // mai null: il client generato non deve gestire l'assenza
        }

        var segments = schemas.GetProperty("ActivityDetail").GetProperty("properties").GetProperty("segments");
        Assert.Equal(["array"], TypeNames(segments));
        Assert.Contains("#/components/schemas/ActivitySegment", segments.GetProperty("items").GetRawText());

        var segment = schemas.GetProperty("ActivitySegment");
        var properties = segment.GetProperty("properties");
        string[] all = ["externalSegmentId", "name", "distanceMeters", "elapsedSeconds", "startOffsetSeconds", "endOffsetSeconds", "prRank", "komRank"];
        Assert.Equal(all.Order(StringComparer.Ordinal), properties.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.Equal(all.Order(StringComparer.Ordinal), segment.GetProperty("required").EnumerateArray().Select(r => r.GetString()!).Order(StringComparer.Ordinal));
        foreach (var rank in new[] { "prRank", "komRank" })
        {
            Assert.Contains("null", TypeNames(properties.GetProperty(rank)));
            Assert.Contains("integer", TypeNames(properties.GetProperty(rank)));
        }

        Assert.Equal(["string"], TypeNames(properties.GetProperty("externalSegmentId")));
        Assert.Equal(["number"], TypeNames(properties.GetProperty("startOffsetSeconds")));

        var list = root.GetProperty("paths").GetProperty("/activities").GetProperty("get");
        var parameter = list.GetProperty("parameters").EnumerateArray().Single(p => p.GetProperty("name").GetString() == "source");
        Assert.Equal("query", parameter.GetProperty("in").GetString());
        Assert.True(!parameter.TryGetProperty("required", out var required) || !required.GetBoolean());
        var parameterSchema = parameter.GetProperty("schema");
        Assert.Equal(["string"], TypeNames(parameterSchema));
        Assert.Equal(["file", "strava"], parameterSchema.GetProperty("enum").EnumerateArray().Select(e => e.GetString()!));
    }

    private static List<string> TypeNames(JsonElement schema) =>
        !schema.TryGetProperty("type", out var type)
            ? []
            : type.ValueKind == JsonValueKind.Array
                ? [.. type.EnumerateArray().Select(t => t.GetString()!)]
                : [type.GetString()!];
}
