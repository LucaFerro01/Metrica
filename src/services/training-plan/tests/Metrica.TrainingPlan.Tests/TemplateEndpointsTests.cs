using System.Text.Json;
using Metrica.Contracts;
using Metrica.TestInfrastructure;
using Microsoft.EntityFrameworkCore;

namespace Metrica.TrainingPlan.Tests;

/// <summary>
/// API dei template (REQ-001, REQ-039, REQ-042, REQ-043; AC-001, AC-005, AC-022, AC-023): creazione, lettura, sostituzione e cancellazione con
/// ETag e <c>If-Match</c>, isolamento per utente (una risorsa altrui risponde come una inesistente), concorrenza ottimistica e limite di 500
/// template per utente. Host reale, database reale, token firmati di prova.
/// </summary>
[Collection(InfrastructureCollection.Name)]
[Trait("Area", "Templates")]
public sealed class TemplateEndpointsTests(TimescaleFixture db)
{
    private static readonly Guid Alice = Guid.Parse("a11ce000-0000-4000-8000-000000000001");

    // ---------- creazione e lettura (AC-001, AC-005) ----------

    [Fact]
    public async Task Create_Returns201_WithLocation_StrongETag_AndTheFullResource()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();

        var reply = await rig.PostAsync(user, TemplateSamples.Ac001());

        Assert.Equal(201, reply.Code);
        Assert.Equal("application/json", reply.ContentType);
        var json = reply.Json;
        var id = json.GetProperty("id").GetGuid();
        Assert.Equal($"/templates/{id}", reply.Location);
        Assert.Equal("\"1\"", reply.ETag);
        Assert.Equal("Ripetute 5x3", json.GetProperty("name").GetString());
        Assert.Equal("run", json.GetProperty("sport").GetString());
        Assert.Equal("sintetico", json.GetProperty("description").GetString());
        Assert.Equal(1, json.GetProperty("schemaVersion").GetInt32());
        Assert.Equal(1, json.GetProperty("version").GetInt32());
        Assert.Equal(TemplateRig.DefaultNow, json.GetProperty("createdAt").GetDateTimeOffset());
        Assert.Equal(TemplateRig.DefaultNow, json.GetProperty("updatedAt").GetDateTimeOffset());
        var document = json.GetProperty("document");
        Assert.Equal("run", document.GetProperty("sport").GetString());
        var nodes = document.GetProperty("nodes");
        Assert.Equal(3, nodes.GetArrayLength());
        Assert.Equal(5, nodes[1].GetProperty("repetitions").GetInt32());
        Assert.False(json.TryGetProperty("userId", out _), "l'utente non compare nella risposta");
    }

    [Theory]
    [InlineData("run", TemplateSamples.Ac001Document)]
    [InlineData("ride", TemplateSamples.RideDocument)]
    [InlineData("swim", TemplateSamples.SwimDocument)]
    [InlineData("multisport", TemplateSamples.TriathlonDocument)]
    public async Task Create_ThenGet_ReturnsTheSameStructure_ForEverySport(string sport, string document)
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();

        var created = await rig.CreateAsync(user, TemplateSamples.Body("Sintetico " + sport, sport, document));
        var read = await rig.GetAsync(user, $"/templates/{created.Id}");

        Assert.Equal(200, read.Code);
        Assert.Equal(sport, read.Json.GetProperty("sport").GetString());
        Assert.Equal(created.ETag, read.ETag);
        // La struttura letta e' quella inviata (il documento passa dal Core, che la riscrive in modo canonico).
        Assert.Equal(
            TemplateSamples.Normalize(JsonDocument.Parse(document).RootElement),
            TemplateSamples.Normalize(created.Json.GetProperty("document")));
        Assert.Equal(created.Json.GetProperty("document").GetRawText(), read.Json.GetProperty("document").GetRawText());
    }

    [Fact]
    public async Task Create_Multisport_AcceptsTheTriathlon_AndSumsTheSegments()
    {
        await using var rig = await TemplateRig.StartAsync(db, SyntheticAnalytics.Full());
        var user = Guid.NewGuid();

        var created = await rig.CreateAsync(user, TemplateSamples.Body("Triathlon", "multisport", TemplateSamples.TriathlonDocument));
        var read = await rig.GetAsync(user, $"/templates/{created.Id}");

        var totals = read.Json.GetProperty("resolved").GetProperty("totals");
        // nuoto 750 m a 100 s/100m = 750 s; T1 120 s; bici 3600 s; T2 90 s; corsa 5000 m a 300 s/km = 1500 s.
        Assert.Equal(750 + 120 + 3600 + 90 + 1500, totals.GetProperty("durationSeconds").GetDouble(), 9);
        Assert.False(totals.GetProperty("durationPartial").GetBoolean());
        var segments = read.Json.GetProperty("resolved").GetProperty("segments");
        Assert.Equal(5, segments.GetArrayLength());
        Assert.Equal(120, segments[1].GetProperty("transitionSeconds").GetDouble());
        Assert.Equal(JsonValueKind.Null, segments[1].GetProperty("sport").ValueKind);
        Assert.Equal("ride", segments[2].GetProperty("sport").GetString());
    }

    [Fact]
    public async Task Create_ThenGet_TheSameName_TwiceIsAllowed_EachWithItsOwnId()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();

        var first = await rig.CreateAsync(user, TemplateSamples.Ac001("Doppione"));
        var second = await rig.CreateAsync(user, TemplateSamples.Ac001("Doppione"));

        Assert.NotEqual(first.Id, second.Id);
    }

    [Fact]
    public async Task Create_TrimsTheName_AndStoresADescriptionOnlyIfNotBlank()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();

        var reply = await rig.CreateAsync(user, TemplateSamples.Body("  Con spazi  ", "run", TemplateSamples.MinimalDocument, "   "));

        Assert.Equal("Con spazi", reply.Json.GetProperty("name").GetString());
        Assert.Equal(JsonValueKind.Null, reply.Json.GetProperty("description").ValueKind);
    }

    [Fact]
    public async Task Get_UnknownId_Is404Problem()
    {
        await using var rig = await TemplateRig.StartAsync(db);

        var reply = await rig.GetAsync(Guid.NewGuid(), $"/templates/{Guid.NewGuid()}");

        Assert.Equal(404, reply.Code);
        Assert.Equal("application/problem+json", reply.ContentType);
        Assert.Equal("template-not-found", reply.ProblemCode);
    }

    // ---------- elenco ----------

    [Fact]
    public async Task List_ReturnsSummaries_OrderedByUpdatedAtDescThenId_WithoutTheDocument()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var first = await rig.CreateAsync(user, TemplateSamples.Ac001("Primo"));
        rig.Clock.Advance(TimeSpan.FromMinutes(1));
        var second = await rig.CreateAsync(user, TemplateSamples.Body("Secondo", "ride", TemplateSamples.RideDocument));
        rig.Clock.Advance(TimeSpan.FromMinutes(1));
        var put = await rig.PutAsync(user, first.Id, TemplateSamples.Ac001("Primo rivisto"), first.ETag);
        Assert.Equal(200, put.Code);

        var list = await rig.GetAsync(user, "/templates");

        Assert.Equal(200, list.Code);
        var items = list.Json.GetProperty("items");
        Assert.Equal([first.Id, second.Id], items.EnumerateArray().Select(i => i.GetProperty("id").GetGuid()));
        var summary = items[0];
        Assert.Equal("Primo rivisto", summary.GetProperty("name").GetString());
        Assert.Equal("run", summary.GetProperty("sport").GetString());
        Assert.Equal(2, summary.GetProperty("version").GetInt32());
        Assert.Equal(1, summary.GetProperty("schemaVersion").GetInt32());
        Assert.False(summary.TryGetProperty("document", out _));
        Assert.Equal(500, list.Json.GetProperty("limit").GetInt32());
    }

    [Fact]
    public async Task List_FilterBySport_ReturnsOnlyThatSport_AndAnInvalidSportIs400InvalidQuery()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        await rig.CreateAsync(user, TemplateSamples.Ac001("Corsa"));
        await rig.CreateAsync(user, TemplateSamples.Body("Bici", "ride", TemplateSamples.RideDocument));
        await rig.CreateAsync(user, TemplateSamples.Body("Nuoto", "swim", TemplateSamples.SwimDocument));
        await rig.CreateAsync(user, TemplateSamples.Body("Tri", "multisport", TemplateSamples.TriathlonDocument));

        foreach (var (sport, name) in new[] { ("run", "Corsa"), ("ride", "Bici"), ("swim", "Nuoto"), ("multisport", "Tri") })
        {
            var reply = await rig.GetAsync(user, $"/templates?sport={sport}");
            var item = Assert.Single(reply.Json.GetProperty("items").EnumerateArray());
            Assert.Equal(name, item.GetProperty("name").GetString());
        }

        Assert.Equal(4, (await rig.GetAsync(user, "/templates")).Json.GetProperty("items").GetArrayLength());
        foreach (var bad in new[] { "/templates?sport=bike", "/templates?sport=", "/templates?sport=RUN", "/templates?sport=run&sport=ride" })
        {
            var reply = await rig.GetAsync(user, bad);
            Assert.Equal(400, reply.Code);
            Assert.Equal("invalid-query", reply.ProblemCode);
        }
    }

    [Fact]
    public async Task List_ShowsLightweightDurationAndDistance_WithoutCallingAnalytics()
    {
        await using var analytics = SyntheticAnalytics.Full();
        await using var rig = await TemplateRig.StartAsync(db, analytics);
        var user = Guid.NewGuid();
        await rig.CreateAsync(user, TemplateSamples.Ac001());

        var list = await rig.GetAsync(user, "/templates");

        var summary = list.Json.GetProperty("items")[0];
        // Soglie vuote: solo gli step a tempo e a distanza noti. 600 + 5 * (180 + 120) + 600 = 2700 s, ma la zona 4 non si risolve: durata comunque nota.
        Assert.Equal(2700, summary.GetProperty("durationSeconds").GetDouble(), 9);
        Assert.False(summary.GetProperty("durationPartial").GetBoolean());
        Assert.True(summary.GetProperty("distancePartial").GetBoolean());   // lo step di zona senza zone non ha velocita' di target
        Assert.Empty(analytics.Requests);
    }

    // ---------- isolamento tra utenti (REQ-039, AC-022) ----------

    [Fact]
    public async Task TwoUsers_ListsShowOnlyOwnTemplates()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var alice = Guid.NewGuid();
        var bob = Guid.NewGuid();
        var aliceTemplate = await rig.CreateAsync(alice, TemplateSamples.Ac001("Di Alice"));
        var bobTemplate = await rig.CreateAsync(bob, TemplateSamples.Ac001("Di Bob"));

        var aliceList = await rig.GetAsync(alice, "/templates");
        var bobList = await rig.GetAsync(bob, "/templates");

        Assert.Equal([aliceTemplate.Id], aliceList.Json.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetGuid()));
        Assert.Equal([bobTemplate.Id], bobList.Json.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetGuid()));
        Assert.DoesNotContain("Di Bob", aliceList.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnotherUsersTemplate_IsA404_WithTheSameBytesAsAnUnknownId_ForGetPutAndDelete_AndNothingChanges()
    {
        await using var rig = await TemplateRig.StartAsync(db, SyntheticAnalytics.Full());
        var owner = Guid.NewGuid();
        var intruder = Guid.NewGuid();
        var created = await rig.CreateAsync(owner, TemplateSamples.Ac001("Riservato"));
        var unknown = Guid.NewGuid();
        var etag = created.ETag!;

        var otherGet = await rig.GetAsync(intruder, $"/templates/{created.Id}");
        var unknownGet = await rig.GetAsync(intruder, $"/templates/{unknown}");
        var otherPut = await rig.PutAsync(intruder, created.Id, TemplateSamples.Ac001("Rubato"), etag);
        var unknownPut = await rig.PutAsync(intruder, unknown, TemplateSamples.Ac001("Rubato"), etag);
        var otherDelete = await rig.DeleteAsync(intruder, created.Id, etag);
        var unknownDelete = await rig.DeleteAsync(intruder, unknown, etag);

        foreach (var (other, missing) in new[] { (otherGet, unknownGet), (otherPut, unknownPut), (otherDelete, unknownDelete) })
        {
            Assert.Equal(404, other.Code);
            Assert.Equal(404, missing.Code);
            Assert.Equal(missing.Stable, other.Stable);   // stessi byte, tolto il solo traceId della richiesta
            Assert.Equal(missing.ContentType, other.ContentType);
            Assert.DoesNotContain("Riservato", other.Body, StringComparison.Ordinal);
        }

        // Nulla e' cambiato per il proprietario.
        var ownerRead = await rig.GetAsync(owner, $"/templates/{created.Id}");
        Assert.Equal(200, ownerRead.Code);
        Assert.Equal("Riservato", ownerRead.Json.GetProperty("name").GetString());
        Assert.Equal(etag, ownerRead.ETag);
    }

    [Fact]
    public async Task TheUserComesOnlyFromTheToken_NotFromQueryHeadersOrBody()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var owner = Guid.NewGuid();
        var intruder = Guid.NewGuid();
        var created = await rig.CreateAsync(owner, TemplateSamples.Ac001("Mio"));

        // Query e intestazioni che nominano il proprietario non danno accesso.
        var viaQuery = await rig.GetAsync(intruder, $"/templates?userId={owner}&user={owner}&sub={owner}");
        var viaHeader = await rig.SendAsync(intruder, HttpMethod.Get, "/templates", headers: [("X-User-Id", owner.ToString()), ("X-Metrica-User", owner.ToString())]);
        Assert.Empty(viaQuery.Json.GetProperty("items").EnumerateArray());
        Assert.Empty(viaHeader.Json.GetProperty("items").EnumerateArray());

        // Un campo utente nel corpo e' rifiutato.
        var withUser = await rig.PostAsync(intruder, $$"""{"name":"x","sport":"run","userId":"{{owner}}","document":{{TemplateSamples.MinimalDocument}}}""");
        Assert.Equal(400, withUser.Code);
        Assert.Equal(["body=unknown-field"], withUser.FieldErrors);
        Assert.Equal(200, (await rig.GetAsync(owner, $"/templates/{created.Id}")).Code);
    }

    // ---------- sostituzione, ETag, concorrenza (REQ-043, AC-023) ----------

    [Fact]
    public async Task Put_ReplacesEverything_BumpsTheVersion_ChangesTheETag_AndSetsUpdatedAtFromTheClock()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var created = await rig.CreateAsync(user, TemplateSamples.Ac001("Prima"));
        rig.Clock.Advance(TimeSpan.FromHours(2));

        var put = await rig.PutAsync(user, created.Id, TemplateSamples.Body("Dopo", "ride", TemplateSamples.RideDocument, "nuova"), created.ETag);

        Assert.Equal(200, put.Code);
        Assert.Equal("\"2\"", put.ETag);
        Assert.NotEqual(created.ETag, put.ETag);
        var json = put.Json;
        Assert.Equal(created.Id, json.GetProperty("id").GetGuid());
        Assert.Equal("Dopo", json.GetProperty("name").GetString());
        Assert.Equal("ride", json.GetProperty("sport").GetString());   // sostituzione completa: anche lo sport cambia
        Assert.Equal("nuova", json.GetProperty("description").GetString());
        Assert.Equal(2, json.GetProperty("version").GetInt32());
        Assert.Equal(TemplateRig.DefaultNow, json.GetProperty("createdAt").GetDateTimeOffset());
        Assert.Equal(TemplateRig.DefaultNow.AddHours(2), json.GetProperty("updatedAt").GetDateTimeOffset());

        var read = await rig.GetAsync(user, $"/templates/{created.Id}");
        Assert.Equal("\"2\"", read.ETag);
        Assert.Equal("ride", read.Json.GetProperty("document").GetProperty("sport").GetString());
    }

    [Fact]
    public async Task Put_WithTheSameContent_StillBumpsTheVersion()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var created = await rig.CreateAsync(user, TemplateSamples.Ac001("Uguale"));

        var put = await rig.PutAsync(user, created.Id, TemplateSamples.Ac001("Uguale"), created.ETag);   // l'orologio non e' avanzato

        Assert.Equal(200, put.Code);
        Assert.Equal("\"2\"", put.ETag);
    }

    [Fact]
    public async Task Put_WithAStaleIfMatch_Is409VersionConflict_AndTheStoredTemplateIsUntouched()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var created = await rig.CreateAsync(user, TemplateSamples.Ac001("Originale"));
        var winner = await rig.PutAsync(user, created.Id, TemplateSamples.Ac001("Vincitore"), created.ETag);
        Assert.Equal(200, winner.Code);

        var stale = await rig.PutAsync(user, created.Id, TemplateSamples.Ac001("Perdente"), created.ETag);   // parte dalla versione 1

        Assert.Equal(409, stale.Code);
        Assert.Equal("application/problem+json", stale.ContentType);
        Assert.Equal("version-conflict", stale.ProblemCode);
        Assert.DoesNotContain("Perdente", stale.Body, StringComparison.Ordinal);
        var read = await rig.GetAsync(user, $"/templates/{created.Id}");
        Assert.Equal("Vincitore", read.Json.GetProperty("name").GetString());
        Assert.Equal("\"2\"", read.ETag);
    }

    [Fact]
    public async Task Put_AndDelete_WithoutIfMatch_Are428PreconditionRequired_AndChangeNothing()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var created = await rig.CreateAsync(user, TemplateSamples.Ac001("Intatto"));

        var put = await rig.PutAsync(user, created.Id, TemplateSamples.Ac001("Cambiato"), ifMatch: null);
        var delete = await rig.DeleteAsync(user, created.Id, ifMatch: null);

        Assert.Equal(428, put.Code);
        Assert.Equal("precondition-required", put.ProblemCode);
        Assert.Equal(428, delete.Code);
        Assert.Equal("precondition-required", delete.ProblemCode);
        var read = await rig.GetAsync(user, $"/templates/{created.Id}");
        Assert.Equal("Intatto", read.Json.GetProperty("name").GetString());
        Assert.Equal("\"1\"", read.ETag);
    }

    [Theory]
    [InlineData("*")]
    [InlineData("1")]
    [InlineData("W/\"1\"")]
    [InlineData("\"abc\"")]
    [InlineData("\"0\"")]
    [InlineData("\"-1\"")]
    [InlineData("\"01\"")]
    [InlineData("\"1\", \"2\"")]
    [InlineData("\"99999999999\"")]
    [InlineData("\"\"")]
    public async Task Put_AndDelete_WithAMalformedIfMatch_Are400InvalidIfMatch(string ifMatch)
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var created = await rig.CreateAsync(user, TemplateSamples.Ac001("Intatto"));

        var put = await rig.PutAsync(user, created.Id, TemplateSamples.Ac001("Cambiato"), ifMatch);
        var delete = await rig.DeleteAsync(user, created.Id, ifMatch);

        Assert.Equal(400, put.Code);
        Assert.Equal("invalid-if-match", put.ProblemCode);
        Assert.Equal(400, delete.Code);
        Assert.Equal("invalid-if-match", delete.ProblemCode);
        Assert.Equal("\"1\"", (await rig.GetAsync(user, $"/templates/{created.Id}")).ETag);
    }

    [Fact]
    public async Task Put_ValidationIsCheckedBeforeTheVersion_AndInvalidDataNeverChangesTheTemplate()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var created = await rig.CreateAsync(user, TemplateSamples.Ac001("Valido"));

        var bad = await rig.PutAsync(user, created.Id, TemplateSamples.Body("", "run", TemplateSamples.MinimalDocument), created.ETag);

        Assert.Equal(400, bad.Code);
        Assert.Equal(["name=required"], bad.FieldErrors);
        Assert.Equal("\"1\"", (await rig.GetAsync(user, $"/templates/{created.Id}")).ETag);
    }

    [Fact]
    public async Task ConcurrentPuts_WithTheSameETag_ExactlyOneSucceeds_TheOtherIs409()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();

        for (var round = 0; round < 6; round++)
        {
            var created = await rig.CreateAsync(user, TemplateSamples.Ac001($"Gara {round}"));

            var results = await Task.WhenAll(
                rig.PutAsync(user, created.Id, TemplateSamples.Ac001($"A {round}"), created.ETag),
                rig.PutAsync(user, created.Id, TemplateSamples.Ac001($"B {round}"), created.ETag));

            Assert.Equal([200, 409], results.Select(r => r.Code).Order());
            var conflict = results.Single(r => r.Code == 409);
            Assert.Equal("version-conflict", conflict.ProblemCode);
            var read = await rig.GetAsync(user, $"/templates/{created.Id}");
            Assert.Equal("\"2\"", read.ETag);
            Assert.Equal(results.Single(r => r.Code == 200).Json.GetProperty("name").GetString(), read.Json.GetProperty("name").GetString());
        }
    }

    [Fact]
    public async Task ConcurrentDeleteAndPut_WithTheSameETag_ExactlyOneSucceeds()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();

        for (var round = 0; round < 4; round++)
        {
            var created = await rig.CreateAsync(user, TemplateSamples.Ac001($"Corsa {round}"));

            var put = rig.PutAsync(user, created.Id, TemplateSamples.Ac001($"Nuovo {round}"), created.ETag);
            var delete = rig.DeleteAsync(user, created.Id, created.ETag);
            var results = await Task.WhenAll(put, delete);

            Assert.Single(results, r => r.Code is 200 or 204);
            Assert.Single(results, r => r.Code is 404 or 409);
        }
    }

    // ---------- cancellazione ----------

    [Fact]
    public async Task Delete_Returns204_ThenGetIs404_AndAStaleIfMatchIs409()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var created = await rig.CreateAsync(user, TemplateSamples.Ac001("Da cancellare"));
        var bumped = await rig.PutAsync(user, created.Id, TemplateSamples.Ac001("Da cancellare 2"), created.ETag);

        var stale = await rig.DeleteAsync(user, created.Id, created.ETag);
        Assert.Equal(409, stale.Code);
        Assert.Equal("version-conflict", stale.ProblemCode);
        Assert.Equal(200, (await rig.GetAsync(user, $"/templates/{created.Id}")).Code);

        var deleted = await rig.DeleteAsync(user, created.Id, bumped.ETag);

        Assert.Equal(204, deleted.Code);
        Assert.Equal(string.Empty, deleted.Body);
        Assert.Equal(404, (await rig.GetAsync(user, $"/templates/{created.Id}")).Code);
        Assert.Equal(404, (await rig.DeleteAsync(user, created.Id, bumped.ETag)).Code);
        Assert.Empty((await rig.GetAsync(user, "/templates")).Json.GetProperty("items").EnumerateArray());
    }

    [Fact]
    public async Task Delete_DoesNotTouchCalendarEntries_BecauseTheyAreSnapshots()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var created = await rig.CreateAsync(user, TemplateSamples.Ac001("Snapshot"));
        var entryId = Guid.NewGuid();
        await TrainingPlanSql.InsertEntryAsync(db, entryId, user);

        var deleted = await rig.DeleteAsync(user, created.Id, created.ETag);

        Assert.Equal(204, deleted.Code);
        Assert.Equal(1L, await TrainingPlanSql.ScalarAsync(db, "SELECT count(*) FROM training_plan.calendar_entries WHERE id = @id", ("id", entryId)));
    }

    // ---------- limite di 500 template (REQ-042, AC-023) ----------

    private async Task SeedTemplatesAsync(Guid user, int count)
    {
        await MigratedDatabase.EnsureAsync(db);
        await using var context = MigratedDatabase.NewContext(db);
        for (var i = 0; i < count; i++)
        {
            var template = TrainingPlanSql.Template(user, $"Seed {i}");
            template.Document = TemplateSamples.MinimalDocument;
            context.WorkoutTemplates.Add(template);
        }

        await context.SaveChangesAsync();
    }

    [Fact]
    public async Task AtTheLimitOf500_ThePostIsRejectedWith409LimitExceeded_AfterADeleteItWorks_AndOtherUsersAreNotAffected()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        await SeedTemplatesAsync(user, 499);

        var last = await rig.PostAsync(user, TemplateSamples.Ac001("Il 500"));
        Assert.Equal(201, last.Code);

        var over = await rig.PostAsync(user, TemplateSamples.Ac001("Il 501"));
        Assert.Equal(409, over.Code);
        Assert.Equal("application/problem+json", over.ContentType);
        Assert.Equal("limit-exceeded", over.ProblemCode);
        Assert.DoesNotContain("501", over.Body, StringComparison.Ordinal);
        Assert.Equal(500L, await TrainingPlanSql.ScalarAsync(db, "SELECT count(*) FROM training_plan.workout_templates WHERE user_id = @u", ("u", user)));

        // Altri utenti non risentono del limite; e una modifica o un elenco restano possibili a 500.
        Assert.Equal(201, (await rig.PostAsync(Guid.NewGuid(), TemplateSamples.Ac001("Altro utente"))).Code);
        Assert.Equal(200, (await rig.PutAsync(user, last.Id, TemplateSamples.Ac001("Il 500 bis"), last.ETag)).Code);
        Assert.Equal(500, (await rig.GetAsync(user, "/templates")).Json.GetProperty("items").GetArrayLength());

        var deleted = await rig.DeleteAsync(user, last.Id, "\"2\"");
        Assert.Equal(204, deleted.Code);
        Assert.Equal(201, (await rig.PostAsync(user, TemplateSamples.Ac001("Di nuovo"))).Code);
        Assert.Equal(409, (await rig.PostAsync(user, TemplateSamples.Ac001("Ancora troppi"))).Code);
    }

    [Fact]
    public async Task ConcurrentPosts_AtThe499th_ExactlyOneGetsTheLastSlot()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        await SeedTemplatesAsync(user, 499);

        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(i => rig.PostAsync(user, TemplateSamples.Ac001($"Corsa {i}"))));

        Assert.Single(results, r => r.Code == 201);
        Assert.Equal(3, results.Count(r => r.Code == 409));
        Assert.Equal(500L, await TrainingPlanSql.ScalarAsync(db, "SELECT count(*) FROM training_plan.workout_templates WHERE user_id = @u", ("u", user)));
    }

    // ---------- sicurezza ----------

    private static IEnumerable<(HttpMethod Method, string Path, string? Body)> AllOperations()
    {
        var id = Guid.NewGuid();
        yield return (HttpMethod.Get, "/templates", null);
        yield return (HttpMethod.Post, "/templates", TemplateSamples.Ac001());
        yield return (HttpMethod.Get, $"/templates/{id}", null);
        yield return (HttpMethod.Put, $"/templates/{id}", TemplateSamples.Ac001());
        yield return (HttpMethod.Delete, $"/templates/{id}", null);
    }

    [Fact]
    public async Task EveryOperation_WithoutToken_OrWithAnotherAudience_Is401WithNoBody()
    {
        await using var rig = await TemplateRig.StartAsync(db);

        foreach (var (method, path, body) in AllOperations())
        {
            var anonymous = await rig.SendAsync(null, method, path, body);
            Assert.Equal(401, anonymous.Code);
            Assert.Equal(string.Empty, anonymous.Body);

            foreach (var audience in new[] { ApiAudiences.Analytics, ApiAudiences.Activities, ApiAudiences.Identity })
            {
                var wrong = await rig.SendAsync(Guid.NewGuid(), method, path, body, audience: audience);
                Assert.Equal(401, wrong.Code);
                Assert.Equal(string.Empty, wrong.Body);
            }
        }
    }

    [Fact]
    public async Task ANonGuidIdIsA404_AndAWrongMethodOnTheCollectionIsA404_NotA405()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();

        Assert.Equal(404, (await rig.GetAsync(user, "/templates/not-a-guid")).Code);
        Assert.Equal(404, (await rig.SendAsync(user, HttpMethod.Delete, "/templates")).Code);
    }

    [Fact]
    public async Task Alice_IsJustAnotherUser_TheSyntheticIdIsNeverSpecial()
    {
        await using var rig = await TemplateRig.StartAsync(db);

        var reply = await rig.PostAsync(Alice, TemplateSamples.Ac001("Alice"));

        Assert.Equal(201, reply.Code);
        await using var context = MigratedDatabase.NewContext(db);
        Assert.Equal(Alice, (await context.WorkoutTemplates.SingleAsync(t => t.Id == reply.Id)).UserId);
    }
}
