using System.Text.Json;
using Metrica.TestInfrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Metrica.TrainingPlan.Tests;

/// <summary>
/// Il registro delle operazioni contro la realta' (REQ-039, REQ-042, REQ-043, REQ-041): gli endpoint davvero mappati (<c>EndpointDataSource</c>) e le operazioni del documento
/// OpenAPI devono coincidere ESATTAMENTE con <see cref="ApiOps.All"/>, su cui lavorano isolamento, limiti, concorrenza e privacy. Un endpoint nuovo senza una riga nel registro
/// fa fallire questo test finche' non si decide come si verifica; ogni endpoint dell'API richiede l'autenticazione.
/// </summary>
[Collection(InfrastructureCollection.Name)]
[Trait("Area", "Isolation")]
public sealed class EndpointRegistryTests(TimescaleFixture db)
{
    private static bool IsInfrastructure(RouteEndpoint endpoint)
    {
        var text = endpoint.RoutePattern.RawText ?? string.Empty;
        return text.StartsWith("/health", StringComparison.Ordinal) || text.StartsWith("/openapi", StringComparison.Ordinal) || text.Contains("{*", StringComparison.Ordinal);
    }

    private static IEnumerable<(string Method, RouteEndpoint Endpoint)> ApiEndpoints(IServiceProvider services) =>
        services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .Where(e => !IsInfrastructure(e))
            .SelectMany(e => (e.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods ?? []).Select(m => (m, e)));

    [Fact]
    public async Task EveryMappedEndpoint_IsInTheCrossCuttingRegistry_AndEveryRegisteredOperationIsMapped()
    {
        await using var rig = await TemplateRig.StartAsync(db);

        var mapped = ApiEndpoints(rig.Services).Select(x => $"{x.Method} {x.Endpoint.RoutePattern.RawText}").Order(StringComparer.Ordinal).ToList();
        var registered = ApiOps.All.Select(o => o.Key).Order(StringComparer.Ordinal).ToList();

        Assert.Equal(registered, mapped);
        Assert.Equal(registered.Count, registered.Distinct().Count());
        Assert.Equal(28, registered.Count);
    }

    [Fact]
    public async Task EveryEndpointRequiresAuthentication_AndItsNameMatchesTheRegistry()
    {
        await using var rig = await TemplateRig.StartAsync(db);

        foreach (var (method, endpoint) in ApiEndpoints(rig.Services))
        {
            var key = $"{method} {endpoint.RoutePattern.RawText}";
            Assert.True(endpoint.Metadata.GetMetadata<IAuthorizeData>() is not null, $"{key}: manca RequireAuthorization()");
            var op = ApiOps.All.Single(o => o.Key == key);
            Assert.Equal(op.Operation, endpoint.Metadata.GetMetadata<IEndpointNameMetadata>()?.EndpointName);
        }
    }

    [Fact]
    public async Task TheOpenApiDocument_DescribesExactlyTheRegisteredOperations()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        using var document = JsonDocument.Parse(await rig.Http.GetStringAsync("/openapi/v1.json"));

        var operations = document.RootElement.GetProperty("paths").EnumerateObject()
            .SelectMany(path => path.Value.EnumerateObject().Select(method => (Id: method.Value.GetProperty("operationId").GetString()!, Method: method.Name.ToUpperInvariant())))
            .ToList();

        Assert.Equal(ApiOps.All.Count, operations.Count);
        Assert.Equal(ApiOps.All.Select(o => o.Operation).Order(StringComparer.Ordinal), operations.Select(o => o.Id).Order(StringComparer.Ordinal));
        foreach (var op in ApiOps.All)
        {
            Assert.Contains((op.Operation, op.Method), operations);
        }
    }

    [Fact]
    public void TheRegistryIsInternallyConsistent_EveryWriteWithAnIdentifiedResourceDeclaresItsIfMatch_AndEveryResourceOperationNamesASubject()
    {
        foreach (var op in ApiOps.All)
        {
            Assert.Equal(op.Kind == OpKind.Resource, op.Subject != Subject.None);
            if (op.Method is "PUT" or "DELETE" && op.Subject is Subject.Template or Subject.Entry or Subject.Plan)
            {
                Assert.True(op.IfMatch, $"{op.Key}: una modifica di una risorsa richiede If-Match");
            }

            if (op.Method == "POST" && op.Kind == OpKind.Resource)
            {
                Assert.True(op.IfMatch, $"{op.Key}: un'azione su una risorsa richiede If-Match");
            }

            if (op.Method == "GET" || op.Method == "POST" && op.Kind is OpKind.Create or OpKind.Stateless)
            {
                Assert.False(op.IfMatch, op.Key);
            }
        }
    }
}

/// <summary>
/// Isolamento tra utenti, trasversale a TUTTE le operazioni del registro (REQ-039; AC-022): per ogni operazione su una risorsa, un secondo utente riceve SEMPRE lo stesso 404 di
/// una risorsa inesistente (mai 403, mai 200 con dati, stessi byte tranne il <c>traceId</c>) e nulla cambia; per gli elenchi e le letture aggregate (template, calendario, piani, ICS,
/// Dashboard) nessun dato dell'altro compare. La bozza di un piano e' senza stato (nessun dato dell'utente) e non ha risorse altrui da indicare.
/// </summary>
[Collection(InfrastructureCollection.Name)]
[Trait("Area", "Isolation")]
public sealed class IsolationTests(TimescaleFixture db)
{
    private static async Task<(long Templates, long Entries, long Plans, long Matches, long Facts)> CountsAsync(TimescaleFixture db, Guid user) =>
        (
            await MatchData.CountAsync(db, "workout_templates", user),
            await MatchData.CountAsync(db, "calendar_entries", user),
            await MatchData.CountAsync(db, "plans", user),
            await MatchData.CountAsync(db, "matches", user),
            await MatchData.CountAsync(db, "activity_facts", user));

    [Fact]
    public async Task ForEveryResourceOperation_AnotherUsersResource_Is404_IdenticalToAnUnknownOne_AndNothingChanges()
    {
        await using var rig = await TemplateRig.StartAsync(db, SyntheticAnalytics.Full());
        var owner = await World.CreateAsync(db, rig, Guid.NewGuid());
        var intruder = await World.CreateAsync(db, rig, Guid.NewGuid());
        var before = await owner.SnapshotAsync(rig);
        var countsBefore = await CountsAsync(db, owner.User);
        var versions = new Dictionary<Subject, string>
        {
            [Subject.Template] = await owner.ETagAsync(rig, Subject.Template),
            [Subject.Entry] = await owner.ETagAsync(rig, Subject.Entry),
            [Subject.Plan] = await owner.ETagAsync(rig, Subject.Plan),
        };
        Assert.Equal(200, (await rig.GetActivityMatchAsync(owner.User, owner.ActivityId)).Code);   // le risorse del proprietario esistono davvero

        var exercised = new List<string>();
        foreach (var op in ApiOps.All.Where(o => o.Kind == OpKind.Resource))
        {
            var ifMatch = versions.TryGetValue(op.Subject, out var etag) ? etag : null;   // l'ETag VERO: se l'isolamento fallisse, l'operazione riuscirebbe

            var foreign = await op.SendAsync(rig, intruder.User, owner, ifMatch);
            var unknown = await op.SendAsync(rig, intruder.User, owner, ifMatch, subjectId: Guid.NewGuid());

            Assert.True(foreign.Code == 404, $"{op.Key}: risorsa altrui {foreign.Code} {foreign.Body}");
            Assert.True(unknown.Code == 404, $"{op.Key}: risorsa inesistente {unknown.Code} {unknown.Body}");
            Assert.Equal(unknown.ContentType, foreign.ContentType);
            Assert.True(unknown.Stable == foreign.Stable, $"{op.Key}: il 404 distingue la risorsa altrui da una inesistente");
            Assert.Equal(
                unknown.Headers.Keys.Where(k => !k.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)).Order(StringComparer.OrdinalIgnoreCase),
                foreign.Headers.Keys.Where(k => !k.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)).Order(StringComparer.OrdinalIgnoreCase));
            Assert.DoesNotContain(owner.Marker, foreign.Body, StringComparison.Ordinal);
            Assert.DoesNotContain(owner.User.ToString("N"), foreign.Body, StringComparison.OrdinalIgnoreCase);
            exercised.Add(op.Operation);
        }

        Assert.Equal(ApiOps.All.Where(o => o.Kind == OpKind.Resource).Select(o => o.Operation), exercised);
        Assert.Equal(before, await owner.SnapshotAsync(rig));
        Assert.Equal(countsBefore, await CountsAsync(db, owner.User));
    }

    [Fact]
    public async Task ReferencesInABodyToAnotherUsersResources_AreAlso404_IdenticalToUnknownOnes()
    {
        await using var rig = await TemplateRig.StartAsync(db, SyntheticAnalytics.Full());
        var owner = await World.CreateAsync(db, rig, Guid.NewGuid());
        var intruder = await World.CreateAsync(db, rig, Guid.NewGuid());
        var entryEtag = await intruder.ETagAsync(rig, Subject.Entry);

        // Un template altrui come origine di una voce.
        var fromForeign = await rig.PostEntryAsync(intruder.User, CalendarSamples.FromTemplate("2026-03-05", owner.TemplateId));
        var fromUnknown = await rig.PostEntryAsync(intruder.User, CalendarSamples.FromTemplate("2026-03-05", Guid.NewGuid()));
        Assert.Equal(404, fromForeign.Code);
        Assert.Equal(fromUnknown.Stable, fromForeign.Stable);

        // Un'attivita' altrui come abbinamento manuale di una voce propria.
        var matchForeign = await rig.PutMatchAsync(intruder.User, intruder.EntryId, MatchApi.Body(owner.ActivityId), entryEtag);
        var matchUnknown = await rig.PutMatchAsync(intruder.User, intruder.EntryId, MatchApi.Body(Guid.NewGuid()), entryEtag);
        Assert.Equal(404, matchForeign.Code);
        Assert.Equal(matchUnknown.Stable, matchForeign.Stable);
        Assert.Equal("activity-not-found", matchForeign.ProblemCode);

        // Il piano dell'intruso non puo' usare i template del proprietario: stesso esito di un template inesistente.
        var planForeign = await rig.PostPlanAsync(intruder.User, PlanSamples.Body("Rubato", "run", PlanSamples.Small(owner.TemplateId.ToString("D"), owner.TemplateId.ToString("D"))));
        var planUnknown = await rig.PostPlanAsync(intruder.User, PlanSamples.Body("Rubato", "run", PlanSamples.Small(Guid.NewGuid().ToString("D"), Guid.NewGuid().ToString("D"))));
        if (planForeign.Code == 201)
        {
            // Il piano si salva con riferimenti non verificati: l'applicazione li risolve solo tra i template dell'utente e non usa mai quelli altrui.
            var applied = await rig.ApplyAsync(intruder.User, planForeign.Id, "2026-10-05", planForeign.ETag);
            var appliedUnknown = await rig.ApplyAsync(intruder.User, planUnknown.Id, "2026-10-05", planUnknown.ETag);
            Assert.Equal(appliedUnknown.Code, applied.Code);
            Assert.Equal(appliedUnknown.ProblemCode, applied.ProblemCode);
            Assert.DoesNotContain(owner.Marker, applied.Body, StringComparison.Ordinal);
            var entries = await rig.CalendarAsync(intruder.User, "2026-10-01", "2026-12-31");
            Assert.DoesNotContain(owner.Marker, entries.Body, StringComparison.Ordinal);
        }
        else
        {
            Assert.Equal(planUnknown.Code, planForeign.Code);
        }
    }

    [Fact]
    public async Task ForEveryListOrAggregateOperation_AnotherUsersData_NeverAppears()
    {
        await using var rig = await TemplateRig.StartAsync(db, SyntheticAnalytics.Full());
        var owner = await World.CreateAsync(db, rig, Guid.NewGuid());
        var intruder = await World.CreateAsync(db, rig, Guid.NewGuid());

        var exercised = new List<string>();
        foreach (var op in ApiOps.All.Where(o => o.Kind is OpKind.List or OpKind.Aggregate))
        {
            var mine = await op.SendAsync(rig, owner.User, owner);
            var theirs = await op.SendAsync(rig, intruder.User, owner);   // i dati sono dell'altro: stessa richiesta, altro token

            Assert.True(mine.Code == 200, $"{op.Key}: proprietario {mine.Code}");
            Assert.True(theirs.Code == 200, $"{op.Key}: altro utente {theirs.Code}");
            Assert.Contains(owner.Marker, mine.Body, StringComparison.Ordinal);   // sanita': i dati del proprietario ci sono davvero (in lista, ICS o Dashboard)
            Assert.DoesNotContain(owner.Marker, theirs.Body, StringComparison.Ordinal);
            Assert.DoesNotContain(owner.EntryId.ToString("D"), theirs.Body, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(owner.TemplateId.ToString("D"), theirs.Body, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(owner.PlanId.ToString("D"), theirs.Body, StringComparison.OrdinalIgnoreCase);
            Assert.Contains(intruder.Marker, theirs.Body, StringComparison.Ordinal);
            exercised.Add(op.Operation);
        }

        Assert.Equal(ApiOps.All.Where(o => o.Kind is OpKind.List or OpKind.Aggregate).Select(o => o.Operation), exercised);
    }

    [Fact]
    public async Task ForEveryCreateOperation_TheNewResourceBelongsOnlyToTheCaller()
    {
        await using var rig = await TemplateRig.StartAsync(db, SyntheticAnalytics.Full());
        var owner = await World.CreateAsync(db, rig, Guid.NewGuid());
        var other = await World.CreateAsync(db, rig, Guid.NewGuid());
        var before = await owner.SnapshotAsync(rig);

        foreach (var op in ApiOps.All.Where(o => o.Kind == OpKind.Create))
        {
            var created = await op.SendAsync(rig, other.User, other);
            Assert.True(created.Code == op.Success, $"{op.Key}: {created.Code} {created.Body}");
            var location = created.Location!;
            var foreign = await rig.GetAsync(owner.User, location);
            Assert.True(foreign.Code == 404, $"{op.Key}: la risorsa creata da un altro e' visibile ({foreign.Code})");
            Assert.NotEqual(404, (await rig.GetAsync(other.User, location)).Code);
        }

        Assert.Equal(before, await owner.SnapshotAsync(rig));
    }

    [Fact]
    public async Task TheStatelessDraft_NeverReadsOrWritesAnyUserData_AndIsTheOnlyUnscopedOperation()
    {
        await using var rig = await TemplateRig.StartAsync(db, SyntheticAnalytics.Full());
        var owner = await World.CreateAsync(db, rig, Guid.NewGuid());
        var other = Guid.NewGuid();
        var draft = ApiOps.ByOperation("DraftPlan");
        var countsBefore = await CountsAsync(db, other);

        var reply = await draft.SendAsync(rig, other, owner);

        Assert.Equal(200, reply.Code);
        Assert.DoesNotContain(owner.Marker, reply.Body, StringComparison.Ordinal);
        Assert.Equal(countsBefore, await CountsAsync(db, other));
        Assert.Equal([draft.Operation], ApiOps.All.Where(o => o.Kind == OpKind.Stateless).Select(o => o.Operation));
    }
}
