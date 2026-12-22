using System.Text.Json;
using Metrica.TestInfrastructure;

namespace Metrica.TrainingPlan.Tests;

/// <summary>
/// Concorrenza ottimistica, trasversale a TUTTE le operazioni del registro che dichiarano <c>If-Match</c> (REQ-040, REQ-041; AC-023): l'intestazione mancante e' 428
/// <c>precondition-required</c>, malformata 400 <c>invalid-if-match</c>, di una versione superata 409 <c>version-conflict</c> (e nulla cambia); due scrittori con lo stesso ETag
/// in parallelo: ne vince esattamente uno. L'elenco delle operazioni con If-Match del registro e' confrontato con il documento OpenAPI.
/// </summary>
[Collection(InfrastructureCollection.Name)]
[Trait("Area", "Concurrency")]
public sealed class ConcurrencyTests(TimescaleFixture db)
{
    private static IEnumerable<ApiOp> Guarded => ApiOps.All.Where(o => o.IfMatch);

    public static IEnumerable<object[]> GuardedOperations => Guarded.Select(o => new object[] { o.Operation });

    [Fact]
    public async Task TheOperationsThatRequireIfMatch_AreExactlyTheOnesTheOpenApiDocumentDeclares()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        using var document = JsonDocument.Parse(await rig.Http.GetStringAsync("/openapi/v1.json"));

        var declared = document.RootElement.GetProperty("paths").EnumerateObject()
            .SelectMany(path => path.Value.EnumerateObject())
            .Where(method => method.Value.TryGetProperty("parameters", out var parameters)
                && parameters.EnumerateArray().Any(p => string.Equals(p.GetProperty("name").GetString(), "If-Match", StringComparison.OrdinalIgnoreCase)))
            .Select(method => method.Value.GetProperty("operationId").GetString()!)
            .Order(StringComparer.Ordinal)
            .ToList();

        Assert.Equal(Guarded.Select(o => o.Operation).Order(StringComparer.Ordinal), declared);
        Assert.Equal(11, declared.Count);
    }

    [Theory]
    [MemberData(nameof(GuardedOperations))]
    public async Task AMissingIfMatch_Is428_AMalformedOne_400_AStaleOne_409_AndNothingChanges(string operation)
    {
        await using var rig = await TemplateRig.StartAsync(db, SyntheticAnalytics.Full());
        var op = ApiOps.ByOperation(operation);
        var world = await World.CreateAsync(db, rig, Guid.NewGuid());
        var before = await world.SnapshotAsync(rig);

        var missing = await op.SendAsync(rig, world.User, world);
        Assert.True(missing.Code == 428, $"{op.Key}: manca If-Match -> {missing.Code} {missing.Body}");
        Assert.Equal("precondition-required", missing.ProblemCode);

        foreach (var malformed in new[] { "abc", "\"abc\"", "\"-1\"", "\"\"", "*", "W/\"1\"", "\"1\", \"2\"", "\"99999999999999999999\"" })
        {
            var reply = await op.SendAsync(rig, world.User, world, malformed);
            Assert.True(reply.Code == 400, $"{op.Key}: If-Match {malformed} -> {reply.Code} {reply.Body}");
            Assert.Equal("invalid-if-match", reply.ProblemCode);
        }

        var stale = await op.SendAsync(rig, world.User, world, "\"999\"");
        Assert.True(stale.Code == 409, $"{op.Key}: versione superata -> {stale.Code} {stale.Body}");
        Assert.Equal("version-conflict", stale.ProblemCode);

        Assert.Equal(before, await world.SnapshotAsync(rig));
    }

    [Theory]
    [MemberData(nameof(GuardedOperations))]
    public async Task TheCorrectIfMatch_Succeeds_AndReusingTheSameETagAfterwardsIs409(string operation)
    {
        await using var rig = await TemplateRig.StartAsync(db, SyntheticAnalytics.Full());
        var op = ApiOps.ByOperation(operation);
        var world = await World.CreateAsync(db, rig, Guid.NewGuid());
        var etag = await world.ETagAsync(rig, op.Subject);

        var first = await op.SendAsync(rig, world.User, world, etag);
        Assert.True(first.Code == op.Success, $"{op.Key}: {first.Code} {first.Body}");

        if (op.OneWinner)
        {
            var second = await op.SendAsync(rig, world.User, world, etag);
            Assert.True(second.Code is 409 or 404, $"{op.Key}: secondo uso dello stesso ETag -> {second.Code} {second.Body}");
            if (second.Code == 409)
            {
                Assert.Equal("version-conflict", second.ProblemCode);
            }
        }
    }

    [Theory]
    [MemberData(nameof(GuardedOperations))]
    public async Task TwoParallelWritersWithTheSameETag_ExactlyOneWins(string operation)
    {
        var op = ApiOps.ByOperation(operation);
        if (!op.OneWinner)
        {
            return;   // la copia di una voce crea sempre una voce nuova: nessun conflitto tra due copie
        }

        await using var rig = await TemplateRig.StartAsync(db, SyntheticAnalytics.Full());
        for (var round = 0; round < 3; round++)
        {
            var world = await World.CreateAsync(db, rig, Guid.NewGuid());
            var etag = await world.ETagAsync(rig, op.Subject);

            var replies = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => Task.Run(() => op.SendAsync(rig, world.User, world, etag))));

            var winners = replies.Count(r => r.Code == op.Success);
            var losers = replies.Where(r => r.Code != op.Success).ToList();
            Assert.True(winners == 1, $"{op.Key} (giro {round}): vincitori {winners}: {string.Join(" | ", replies.Select(r => r.Code + " " + r.Body))}");
            Assert.All(losers, r => Assert.True(r.Code is 409 or 404, $"{op.Key}: perdente {r.Code} {r.Body}"));
            Assert.All(losers.Where(r => r.Code == 409), r => Assert.Equal("version-conflict", r.ProblemCode));
        }
    }

    [Fact]
    public async Task TheCopyOfAnEntry_WithTheSameETag_IsNotARace_BothSucceedAndTheSourceIsUnchanged()
    {
        await using var rig = await TemplateRig.StartAsync(db, SyntheticAnalytics.Full());
        var op = ApiOps.ByOperation("CopyCalendarEntry");
        var world = await World.CreateAsync(db, rig, Guid.NewGuid());
        var etag = await world.ETagAsync(rig, Subject.Entry);

        var replies = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => Task.Run(() => op.SendAsync(rig, world.User, world, etag))));

        Assert.All(replies, r => Assert.True(r.Code == 201, $"{r.Code} {r.Body}"));
        Assert.Equal(etag, await world.ETagAsync(rig, Subject.Entry));
    }
}
