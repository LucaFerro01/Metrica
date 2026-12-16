using Metrica.Contracts;
using Metrica.TestInfrastructure;
using static Metrica.TrainingPlan.Tests.ActivityEvents;
using static Metrica.TrainingPlan.Tests.MatchApi;

namespace Metrica.TrainingPlan.Tests;

/// <summary>
/// Correzione manuale degli abbinamenti (REQ-025, REQ-039, REQ-043; AC-015, AC-022, AC-027 lato servizio; DEC-012, DEC-020):
/// <c>PUT</c> e <c>DELETE /calendar/entries/{id}/match</c> con <c>If-Match</c>, sostituzione con coppie sciolte, altra voce che perde l'attivita',
/// finestra di +-3 giorni, sport, multisport, corpi non validi, isolamento tra utenti e gara tra due richieste.
/// </summary>
[Collection(InfrastructureCollection.Name)]
[Trait("Area", "MatchApi")]
public sealed class ManualMatchTests(TimescaleFixture db)
{
    private static readonly DateOnly Day = ActivityEvents.Day;

    // ---------- creazione, conferma, sostituzione ----------

    [Fact]
    public async Task Put_OnAnUnmatchedEntry_CreatesAManualMatch_AndTheETagIsTheFinalVersionAFollowingGetReturns()
    {
        await using var analytics = MatchAnalytics.Full();
        await using var rig = await TemplateRig.StartAsync(db, analytics);
        var user = Guid.NewGuid();
        var entry = await EntrySeed.RunAsync(db, user, Day);
        var activity = await FarActivityAsync(db, user, "far");

        var put = await rig.PutMatchAsync(user, entry, Body(activity), Etag(1));

        Assert.Equal(200, put.Code);
        Assert.Equal("application/json", put.ContentType);
        Assert.Equal(Etag(2), put.ETag);
        Assert.Equal("manual", put.Json.Str("state"));
        Assert.Equal(activity, put.Json.GetProperty("activityId").GetGuid());
        Assert.Equal(2, put.Json.GetProperty("version").GetInt32());
        var get = await rig.GetMatchAsync(user, entry);
        Assert.Equal(put.ETag, get.ETag);
        Assert.Equal(put.Body, get.Body);
        Assert.Equal(["Corsa:far:manual"], await MatchData.ActiveAsync(db, user));
        Assert.Equal(2, await MatchData.VersionAsync(db, entry));
    }

    [Fact]
    public async Task Put_OnTheActivityAutomaticallyMatchedToThisEntry_ConfirmsIt_KeepingTheRow_AndBumpsTheVersionOnce()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var entry = await EntrySeed.RunAsync(db, user, Day);
        var activity = await PerfectActivityAsync(db, user, "auto");
        var row = Assert.Single(await MatchData.MatchesAsync(db, user));
        Assert.Equal(("automatic", 2), (row.State, await MatchData.VersionAsync(db, entry)));

        var put = await rig.PutMatchAsync(user, entry, Body(activity), Etag(2));

        Assert.Equal(200, put.Code);
        Assert.Equal(Etag(3), put.ETag);
        Assert.Equal("manual", put.Json.Str("state"));
        var after = Assert.Single(await MatchData.MatchesAsync(db, user));
        Assert.Equal((row.Id, "manual", null), (after.Id, after.State, after.Reason));
        Assert.Equal(3, await MatchData.VersionAsync(db, entry));
    }

    [Fact]
    public async Task Put_OnTheCurrentManualPair_IsIdempotent_NoWriteAndTheSameETag()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var entry = await EntrySeed.RunAsync(db, user, Day);
        var activity = await FarActivityAsync(db, user, "far");
        Assert.Equal(200, (await rig.PutMatchAsync(user, entry, Body(activity), Etag(1))).Code);

        var again = await rig.PutMatchAsync(user, entry, Body(activity), Etag(2));

        Assert.Equal(200, again.Code);
        Assert.Equal(Etag(2), again.ETag);
        Assert.Equal(1, await MatchData.CountAsync(db, "matches", user));
        Assert.Equal(2, await MatchData.VersionAsync(db, entry));
    }

    [Fact]
    public async Task Ac015_ReplacingAnAutomaticMatch_DissolvesTheOldPair_TheManualOneSurvivesActivityUpdated_AndDissolvedPairsAreNeverProposedAgain()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var entry = await EntrySeed.RunAsync(db, user, Day);
        await PerfectActivityAsync(db, user, "auto");
        var other = await FarActivityAsync(db, user, "other", moving: 3000, distance: 9000);
        Assert.Equal(["Corsa:auto:automatic"], await MatchData.ActiveAsync(db, user));

        var replaced = await rig.PutMatchAsync(user, entry, Body(other), Etag(2));
        Assert.Equal(200, replaced.Code);
        Assert.Equal(Etag(3), replaced.ETag);

        // L'aggiornamento dell'attivita' manuale (anche con dati lontani) e della vecchia (che sarebbe perfetta) non cambia l'esito.
        await Apply.UpdatedAsync(db, user, Snapshot("other", other, moving: 4000, distance: 12000, start: T0), T0.AddSeconds(3));
        await Apply.UpdatedAsync(db, user, Snapshot("auto"), T0.AddSeconds(4));
        Assert.Equal(["Corsa:other:manual"], await MatchData.ActiveAsync(db, user));
        var afterUpdates = await rig.GetMatchAsync(user, entry);
        Assert.Equal("manual", afterUpdates.Json.Str("state"));
        Assert.Equal(Etag(3), afterUpdates.ETag);   // nessun cambio di stato: la versione non sale

        // Sciolto dall'atleta: un ricalcolo non lo ripropone. (Il rig ha un orologio fermo: si avanza perche' lo scioglimento piu' recente sia riconoscibile.)
        rig.Clock.Advance(TimeSpan.FromSeconds(1));
        var dissolved = await rig.DeleteMatchAsync(user, entry, afterUpdates.ETag);
        Assert.Equal(200, dissolved.Code);
        Assert.Equal("dissolved", dissolved.Json.Str("state"));
        Assert.Equal("athlete-dissolved", dissolved.Json.Str("dissolvedReason"));
        await Apply.UpdatedAsync(db, user, Snapshot("auto", moving: 605), T0.AddSeconds(5));
        await Apply.UpdatedAsync(db, user, Snapshot("other", other, moving: 600, start: T0), T0.AddSeconds(6));
        Assert.Empty(await MatchData.ActiveAsync(db, user));
        Assert.Equal(["athlete-dissolved", "manual-replaced"], (await MatchData.MatchesAsync(db, user)).Select(m => m.Reason!).Order().ToArray());
    }

    [Fact]
    public async Task AReplacementChain_LeavesOneDissolvedRowPerReplacedPair_AndTheLastOneIsManual()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var entry = await EntrySeed.RunAsync(db, user, Day);
        var a = await FarActivityAsync(db, user, "a");
        var b = await FarActivityAsync(db, user, "b");
        var c = await FarActivityAsync(db, user, "c");

        var first = await rig.PutMatchAsync(user, entry, Body(a), Etag(1));
        var second = await rig.PutMatchAsync(user, entry, Body(b), first.ETag);
        var third = await rig.PutMatchAsync(user, entry, Body(c), second.ETag);

        Assert.Equal(Etag(2), first.ETag);
        Assert.Equal(Etag(3), second.ETag);
        Assert.Equal(Etag(4), third.ETag);
        var rows = await MatchData.MatchesAsync(db, user);
        Assert.Equal(["a:dissolved:manual-replaced", "b:dissolved:manual-replaced", "c:manual:-"], rows.Select(r => $"{r.ExternalId}:{r.State}:{r.Reason ?? "-"}"));
        Assert.Equal(c, third.Json.GetProperty("activityId").GetGuid());
    }

    [Fact]
    public async Task Put_OfAnActivityMatchedToAnotherEntry_MovesIt_TheOtherEntryLosesItAndItsVersionGoesUpOnce_Ac027()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var previous = await EntrySeed.RunAsync(db, user, Day, "Precedente");
        var target = await EntrySeed.RunAsync(db, user, Day.AddDays(1), "Nuova");
        var activity = await PerfectActivityAsync(db, user, "ext");
        Assert.Equal(["Precedente:ext:automatic"], await MatchData.ActiveAsync(db, user));

        var put = await rig.PutMatchAsync(user, target, Body(activity), Etag(1));

        Assert.Equal(200, put.Code);
        Assert.Equal("manual", put.Json.Str("state"));
        Assert.Equal(["Nuova:ext:manual"], await MatchData.ActiveAsync(db, user));
        var lost = await rig.GetMatchAsync(user, previous);
        Assert.Equal("dissolved", lost.Json.Str("state"));
        Assert.Equal("activity-reassigned", lost.Json.Str("dissolvedReason"));
        Assert.Equal(Etag(3), lost.ETag);   // 1 -> 2 abbinamento automatico, 2 -> 3 perso: una sola volta
        Assert.Equal(3, await MatchData.VersionAsync(db, previous));

        // Il dettaglio dell'attivita' mostra la nuova voce con stato manuale; la precedente risulta non svolta nel calendario.
        var detail = await rig.GetActivityMatchAsync(user, activity);
        Assert.Equal(target, detail.Json.GetProperty("match").GetProperty("entryId").GetGuid());
        Assert.Equal("manual", detail.Json.GetProperty("match").Str("state"));
        var calendar = await rig.CalendarAsync(user, D(Day), D(Day.AddDays(1)));
        Assert.Equal("missed", calendar.Entry(previous).Str("state"));
        Assert.Equal("matched", calendar.Entry(target).Str("state"));
    }

    [Fact]
    public async Task Put_ReconfirmingADissolvedPair_ReusesItsRow()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var entry = await EntrySeed.RunAsync(db, user, Day);
        var activity = await PerfectActivityAsync(db, user, "ext");
        var rowId = Assert.Single(await MatchData.MatchesAsync(db, user)).Id;
        var dissolved = await rig.DeleteMatchAsync(user, entry, Etag(2));
        Assert.Equal(Etag(3), dissolved.ETag);

        var put = await rig.PutMatchAsync(user, entry, Body(activity), dissolved.ETag);

        Assert.Equal(200, put.Code);
        var row = Assert.Single(await MatchData.MatchesAsync(db, user));
        Assert.Equal((rowId, "manual", null), (row.Id, row.State, row.Reason));
        Assert.Equal(Etag(4), put.ETag);
    }

    // ---------- finestra, sport, multisport ----------

    [Theory]
    [InlineData(3, 200)]
    [InlineData(-3, 200)]
    [InlineData(0, 200)]
    [InlineData(4, 422)]
    [InlineData(-4, 422)]
    public async Task Put_TheActivityMustBeWithinPlusOrMinus3UtcDaysOfTheEntry(int offset, int expected)
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var entry = await EntrySeed.RunAsync(db, user, Day);
        var activity = await FarActivityAsync(db, user, "ext", dayOffset: offset);

        var put = await rig.PutMatchAsync(user, entry, Body(activity), Etag(1));

        Assert.Equal(expected, put.Code);
        if (expected == 422)
        {
            Assert.Equal("activity-not-candidate", put.ProblemCode);
            Assert.Equal("outside-window", put.Json.Str("reason"));
            Assert.Empty(await MatchData.MatchesAsync(db, user));
            Assert.Equal(1, await MatchData.VersionAsync(db, entry));
        }
    }

    [Theory]
    [InlineData(Sport.Ride)]
    [InlineData(Sport.Swim)]
    [InlineData(Sport.Other)]
    public async Task Put_AnActivityOfAnotherSport_IsRejected_AndNothingChanges(Sport sport)
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var entry = await EntrySeed.RunAsync(db, user, Day);
        var activity = await FarActivityAsync(db, user, "ext", sport: sport);

        var put = await rig.PutMatchAsync(user, entry, Body(activity), Etag(1));

        Assert.Equal(422, put.Code);
        Assert.Equal("application/problem+json", put.ContentType);
        Assert.Equal("activity-not-candidate", put.ProblemCode);
        Assert.Equal("sport-mismatch", put.Json.Str("reason"));
        Assert.Empty(await MatchData.MatchesAsync(db, user));
    }

    [Fact]
    public async Task Put_OnAMultisportEntry_IsRejected_WithTheMultisportReason()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var entry = await EntrySeed.MultisportAsync(db, user, Day);
        var activity = await FarActivityAsync(db, user, "ext");

        var put = await rig.PutMatchAsync(user, entry, Body(activity), Etag(1));

        Assert.Equal(422, put.Code);
        Assert.Equal("activity-not-candidate", put.ProblemCode);
        Assert.Equal("multisport", put.Json.Str("reason"));
        Assert.Empty(await MatchData.MatchesAsync(db, user));
    }

    // ---------- If-Match e versione ----------

    [Fact]
    public async Task IfMatch_Missing_Is428_Malformed_Is400_Stale_Is409_AndNothingChanges()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var entry = await EntrySeed.RunAsync(db, user, Day);
        var activity = await FarActivityAsync(db, user, "ext");

        var missing = await rig.PutMatchAsync(user, entry, Body(activity), null);
        Assert.Equal((428, "precondition-required"), (missing.Code, missing.ProblemCode));

        foreach (var bad in new[] { "*", "1", "W/\"1\"", "\"01\"", "\"1\", \"2\"", "\"abc\"", "\"-1\"", "\"\"" })
        {
            var reply = await rig.PutMatchAsync(user, entry, Body(activity), bad);
            Assert.Equal((400, "invalid-if-match"), (reply.Code, reply.ProblemCode));
        }

        var stale = await rig.PutMatchAsync(user, entry, Body(activity), Etag(7));
        Assert.Equal((409, "version-conflict"), (stale.Code, stale.ProblemCode));

        var staleDelete = await rig.DeleteMatchAsync(user, entry, Etag(7));
        Assert.Equal((409, "version-conflict"), (staleDelete.Code, staleDelete.ProblemCode));

        Assert.Empty(await MatchData.MatchesAsync(db, user));
        Assert.Equal(1, await MatchData.VersionAsync(db, entry));
    }

    [Fact]
    public async Task TheOrderOfTheChecks_IsIfMatch_ThenBody_ThenExistence_ThenVersion()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var entry = await EntrySeed.RunAsync(db, user, Day);
        var unknown = Guid.NewGuid();

        Assert.Equal(428, (await rig.PutMatchAsync(user, unknown, "{}", null)).Code);          // If-Match prima di tutto
        Assert.Equal(400, (await rig.PutMatchAsync(user, unknown, "{}", Etag(1))).Code);       // poi il corpo
        Assert.Equal(404, (await rig.PutMatchAsync(user, unknown, Body(Guid.NewGuid()), Etag(1))).Code);   // poi l'esistenza
        var stale = await rig.PutMatchAsync(user, entry, Body(Guid.NewGuid()), Etag(9));
        Assert.Equal((409, "version-conflict"), (stale.Code, stale.ProblemCode));   // poi la versione (prima dell'attivita')
        Assert.Equal(428, (await rig.DeleteMatchAsync(user, unknown, null)).Code);
    }

    [Fact]
    public async Task Delete_Dissolves_ReturnsTheNewStateAndETag_AndASecondDeleteIsAConflict_NoActiveMatch()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var entry = await EntrySeed.RunAsync(db, user, Day);
        var activity = await FarActivityAsync(db, user, "ext");
        var put = await rig.PutMatchAsync(user, entry, Body(activity), Etag(1));

        var delete = await rig.DeleteMatchAsync(user, entry, put.ETag);

        Assert.Equal(200, delete.Code);
        Assert.Equal(Etag(3), delete.ETag);
        Assert.Equal("dissolved", delete.Json.Str("state"));
        Assert.Equal("athlete-dissolved", delete.Json.Str("dissolvedReason"));
        Assert.Equal(activity, delete.Json.GetProperty("activityId").GetGuid());
        var get = await rig.GetMatchAsync(user, entry);
        Assert.Equal((delete.ETag, delete.Body), (get.ETag, get.Body));

        var second = await rig.DeleteMatchAsync(user, entry, delete.ETag);
        Assert.Equal((409, "no-active-match"), (second.Code, second.ProblemCode));
        var onNone = await rig.DeleteMatchAsync(user, await EntrySeed.RunAsync(db, user, Day.AddDays(10)), Etag(1));
        Assert.Equal((409, "no-active-match"), (onNone.Code, onNone.ProblemCode));
        Assert.Equal(3, await MatchData.VersionAsync(db, entry));
    }

    [Fact]
    public async Task EachStateChange_BumpsTheEntryVersionExactlyOnce()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var entry = await EntrySeed.RunAsync(db, user, Day);
        var a = await FarActivityAsync(db, user, "a");
        var b = await FarActivityAsync(db, user, "b");
        var versions = new List<int> { await MatchData.VersionAsync(db, entry) };

        var put = await rig.PutMatchAsync(user, entry, Body(a), Etag(versions[^1]));
        versions.Add(await MatchData.VersionAsync(db, entry));
        put = await rig.PutMatchAsync(user, entry, Body(b), put.ETag);
        versions.Add(await MatchData.VersionAsync(db, entry));
        var delete = await rig.DeleteMatchAsync(user, entry, put.ETag);
        versions.Add(await MatchData.VersionAsync(db, entry));
        await rig.PutMatchAsync(user, entry, Body(b), delete.ETag);
        versions.Add(await MatchData.VersionAsync(db, entry));

        Assert.Equal([1, 2, 3, 4, 5], versions);
    }

    // ---------- corpi non validi ----------

    private const string SomeGuid = "11111111-2222-4333-8444-555555555555";

    [Theory]
    [InlineData("{}", "activityId=required")]
    [InlineData("""{"activityId":null}""", "activityId=required")]
    [InlineData("""{"activityId":5}""", "activityId=invalid-type")]
    [InlineData("""{"activityId":["x"]}""", "activityId=invalid-type")]
    [InlineData("""{"activityId":"not-a-guid"}""", "activityId=invalid-format")]
    [InlineData("""{"activityId":""}""", "activityId=invalid-format")]
    [InlineData("""{"activityId":"11111111222243338444555555555555"}""", "activityId=invalid-format")]
    [InlineData("""{"activityId":"{11111111-2222-4333-8444-555555555555}"}""", "activityId=invalid-format")]
    [InlineData("""{"activityId":" 11111111-2222-4333-8444-555555555555"}""", "activityId=invalid-format")]
    [InlineData("""{"activityId":"11111111-2222-4333-8444-555555555555\u0000"}""", "activityId=invalid-format")]
    [InlineData("""{"activityId":"11111111-2222-4333-8444-555555555555","extra":1}""", "body=unknown-field")]
    [InlineData("""{"activityId":"11111111-2222-4333-8444-555555555555","entryId":"11111111-2222-4333-8444-555555555555"}""", "body=unknown-field")]
    [InlineData("""{"ActivityId":"11111111-2222-4333-8444-555555555555"}""", "activityId=required")]
    public async Task Put_WithAnInvalidBody_Is400_WithTheFieldError(string body, string expectedError)
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var entry = await EntrySeed.RunAsync(db, user, Day);

        var reply = await rig.PutMatchAsync(user, entry, body, Etag(1));

        Assert.Equal(400, reply.Code);
        Assert.Equal("application/problem+json", reply.ContentType);
        Assert.Equal("validation-failed", reply.ProblemCode);
        Assert.Contains(expectedError, reply.FieldErrors);
        Assert.DoesNotContain(SomeGuid, reply.Body, StringComparison.Ordinal);   // il valore ricevuto non e' mai riportato
    }

    [Theory]
    [InlineData("")]
    [InlineData("[]")]
    [InlineData("\"x\"")]
    [InlineData("null")]
    [InlineData("{")]
    [InlineData("""{"activityId":"11111111-2222-4333-8444-555555555555"} trailing""")]
    public async Task Put_WithANonObjectOrUnreadableBody_Is400_InvalidBody(string body)
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var entry = await EntrySeed.RunAsync(db, user, Day);

        var reply = await rig.PutMatchAsync(user, entry, body, Etag(1));

        Assert.Equal((400, "invalid-body"), (reply.Code, reply.ProblemCode));
    }

    [Fact]
    public async Task Put_WithAnOversizedBody_Is400_AndALoneSurrogateIsNeverA500()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var entry = await EntrySeed.RunAsync(db, user, Day);

        var huge = $$"""{"activityId":"{{SomeGuid}}","pad":"{{new string('x', ApiBody.MaxBytes)}}"}""";
        var oversized = await rig.PutMatchAsync(user, entry, huge, Etag(1));
        Assert.Equal((400, "invalid-body"), (oversized.Code, oversized.ProblemCode));

        var surrogate = await rig.PutMatchAsync(user, entry, """{"activityId":"\ud800"}""", Etag(1));
        Assert.Equal((400, "validation-failed"), (surrogate.Code, surrogate.ProblemCode));
        Assert.StartsWith("activityId=", Assert.Single(surrogate.FieldErrors), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Put_WithADuplicateKey_IsNeverA500()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var entry = await EntrySeed.RunAsync(db, user, Day);
        var activity = await FarActivityAsync(db, user, "ext");

        var reply = await rig.PutMatchAsync(user, entry, $$"""{"activityId":"{{Guid.NewGuid()}}","activityId":"{{activity}}"}""", Etag(1));

        Assert.True(reply.Code is 200 or 404 or 400, $"{reply.Code} {reply.Body}");   // vale un solo valore, mai un errore del server
    }

    [Fact]
    public async Task Put_UppercaseGuid_IsAccepted_AndTheResponseUsesTheCanonicalLowercaseForm()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var entry = await EntrySeed.RunAsync(db, user, Day);
        var activity = await FarActivityAsync(db, user, "ext");

        var reply = await rig.PutMatchAsync(user, entry, $$"""{"activityId":"{{activity.ToString().ToUpperInvariant()}}"}""", Etag(1));

        Assert.Equal(200, reply.Code);
        Assert.Equal(activity.ToString(), reply.Json.GetProperty("activityId").GetString());
    }

    // ---------- 404 identici, isolamento ----------

    [Fact]
    public async Task UnknownAndForeignEntriesAndActivities_AreIndistinguishable_404_AndTheOwnerSeesNothingChange()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var owner = Guid.NewGuid();
        var other = Guid.NewGuid();
        var ownerEntry = await EntrySeed.RunAsync(db, owner, Day, "Del proprietario");
        var ownerActivity = await FarActivityAsync(db, owner, "owner-ext");
        var otherEntry = await EntrySeed.RunAsync(db, other, Day, "Dell'altro");
        var otherActivity = await FarActivityAsync(db, other, "other-ext");
        var unknown = Guid.NewGuid();
        await rig.PutMatchAsync(owner, ownerEntry, Body(ownerActivity), Etag(1));
        var before = await MatchData.StateAsync(db, owner);

        // Voce estranea e voce inesistente: stessa risposta (a parte il traceId), per ogni operazione.
        var foreignGet = await rig.GetMatchAsync(other, ownerEntry);
        var unknownGet = await rig.GetMatchAsync(other, unknown);
        Assert.Equal((404, "entry-not-found"), (foreignGet.Code, foreignGet.ProblemCode));
        Assert.Equal(unknownGet.Stable, foreignGet.Stable);
        var foreignPut = await rig.PutMatchAsync(other, ownerEntry, Body(otherActivity), Etag(1));
        var unknownPut = await rig.PutMatchAsync(other, unknown, Body(otherActivity), Etag(1));
        Assert.Equal(404, foreignPut.Code);
        Assert.Equal(unknownPut.Stable, foreignPut.Stable);
        var foreignDelete = await rig.DeleteMatchAsync(other, ownerEntry, Etag(2));
        var unknownDelete = await rig.DeleteMatchAsync(other, unknown, Etag(2));
        Assert.Equal(404, foreignDelete.Code);
        Assert.Equal(unknownDelete.Stable, foreignDelete.Stable);

        // Attivita' estranea e inesistente su una voce propria: stessa risposta.
        var foreignActivity = await rig.PutMatchAsync(other, otherEntry, Body(ownerActivity), Etag(1));
        var unknownActivity = await rig.PutMatchAsync(other, otherEntry, Body(unknown), Etag(1));
        Assert.Equal((404, "activity-not-found"), (foreignActivity.Code, foreignActivity.ProblemCode));
        Assert.Equal(unknownActivity.Stable, foreignActivity.Stable);
        var foreignDetail = await rig.GetActivityMatchAsync(other, ownerActivity);
        var unknownDetail = await rig.GetActivityMatchAsync(other, unknown);
        Assert.Equal((404, "activity-not-found"), (foreignDetail.Code, foreignDetail.ProblemCode));
        Assert.Equal(unknownDetail.Stable, foreignDetail.Stable);

        Assert.Equal(before, await MatchData.StateAsync(db, owner));
        Assert.Empty(await MatchData.MatchesAsync(db, other));
        Assert.Equal(1, await MatchData.VersionAsync(db, otherEntry));
    }

    [Fact]
    public async Task Put_OnATombstonedActivity_Is404_LikeAnUnknownOne()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var entry = await EntrySeed.RunAsync(db, user, Day);
        var activity = await FarActivityAsync(db, user, "gone");
        await Apply.RemovedAsync(db, user, "gone", T0.AddSeconds(5));

        var put = await rig.PutMatchAsync(user, entry, Body(activity), Etag(1));

        Assert.Equal((404, "activity-not-found"), (put.Code, put.ProblemCode));
        Assert.Empty(await MatchData.ActiveAsync(db, user));
    }

    [Fact]
    public async Task WithoutAValidTokenForTheAudience_EveryOperationIs401()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var id = Guid.NewGuid();

        foreach (var reply in new[]
        {
            await rig.GetMatchAsync(null, id),
            await rig.GetActivityMatchAsync(null, id),
            await rig.SendAsync(null, HttpMethod.Put, $"/calendar/entries/{id}/match", Body(id), headers: [("If-Match", Etag(1))]),
            await rig.SendAsync(null, HttpMethod.Delete, $"/calendar/entries/{id}/match", headers: [("If-Match", Etag(1))]),
            await rig.SendAsync(Guid.NewGuid(), HttpMethod.Get, $"/calendar/entries/{id}/match", audience: Metrica.Contracts.ApiAudiences.Analytics),
        })
        {
            Assert.Equal(401, reply.Code);
            Assert.Equal(string.Empty, reply.Body);
        }
    }

    // ---------- concorrenza ----------

    [Fact]
    public async Task ConcurrentPutsOnTheSameEntryAndVersion_ExactlyOneWins_TheOtherIsAConflict()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();

        for (var round = 0; round < 4; round++)
        {
            var entry = await EntrySeed.RunAsync(db, user, Day.AddDays(round * 20), $"Gara {round}");
            var a = await FarActivityAsync(db, user, $"a{round}", dayOffset: round * 20);
            var b = await FarActivityAsync(db, user, $"b{round}", dayOffset: round * 20);

            var replies = await Task.WhenAll(
                rig.PutMatchAsync(user, entry, Body(a), Etag(1)),
                rig.PutMatchAsync(user, entry, Body(b), Etag(1)));

            Assert.Equal([200, 409], replies.Select(r => r.Code).Order());
            var loser = replies.Single(r => r.Code == 409);
            Assert.Equal("version-conflict", loser.ProblemCode);
            var winner = replies.Single(r => r.Code == 200);
            Assert.Equal(Etag(2), winner.ETag);
            var active = (await MatchData.MatchesAsync(db, user)).Where(m => m.EntryId == entry && m.State == "manual").ToList();
            Assert.Single(active);
            Assert.Equal(winner.Json.GetProperty("activityId").GetGuid(), (await MatchData.FactsAsync(db, user)).Single(f => f.Id == active[0].FactId).ActivityId);
            Assert.Equal(2, await MatchData.VersionAsync(db, entry));
        }
    }

    [Fact]
    public async Task ConcurrentPutAndDelete_WithTheSameVersion_ExactlyOneWins()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var entry = await EntrySeed.RunAsync(db, user, Day);
        var activity = await FarActivityAsync(db, user, "ext");
        var other = await FarActivityAsync(db, user, "other");
        var put = await rig.PutMatchAsync(user, entry, Body(activity), Etag(1));

        var replies = await Task.WhenAll(
            rig.PutMatchAsync(user, entry, Body(other), put.ETag),
            rig.DeleteMatchAsync(user, entry, put.ETag));

        Assert.Equal([200, 409], replies.Select(r => r.Code).Order());
        Assert.Equal(3, await MatchData.VersionAsync(db, entry));
    }

    [Fact]
    public async Task APutRacingWithTheEventConsumer_EitherWinsCleanly_NeverALostUpdateOrAServerError()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();

        for (var round = 0; round < 5; round++)
        {
            var offset = round * 20;
            var entry = await EntrySeed.RunAsync(db, user, Day.AddDays(offset), $"Gara {round}");
            var far = await FarActivityAsync(db, user, $"far{round}", dayOffset: offset);
            var perfect = Guid.NewGuid();

            var put = rig.PutMatchAsync(user, entry, Body(far), Etag(1));
            var consumed = Apply.StoredAsync(db, user, Snapshot($"perfect{round}", perfect, start: T0.AddDays(offset)), T0.AddSeconds(30));
            await Task.WhenAll(put, consumed);

            var reply = await put;
            var active = (await MatchData.ActiveAsync(db, user)).Where(a => a.StartsWith($"Gara {round}:", StringComparison.Ordinal)).ToList();
            if (reply.Code == 200)
            {
                // Ha vinto la correzione: il consumatore trova la voce occupata da un manuale e non la tocca.
                Assert.Equal([$"Gara {round}:far{round}:manual"], active);
                Assert.Equal(2, await MatchData.VersionAsync(db, entry));
            }
            else
            {
                // Ha vinto il consumatore (abbinamento automatico, versione 2): la versione letta e' superata.
                Assert.Equal((409, "version-conflict"), (reply.Code, reply.ProblemCode));
                Assert.Equal([$"Gara {round}:perfect{round}:automatic"], active);
                Assert.Equal(2, await MatchData.VersionAsync(db, entry));
            }
        }
    }

    [Fact]
    public async Task APutAfterAnActivityEventChangedTheEntryVersion_IsAConflict_UntilTheClientReloads()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var entry = await EntrySeed.RunAsync(db, user, Day);
        var far = await FarActivityAsync(db, user, "far");
        var read = await rig.GetMatchAsync(user, entry);
        Assert.Equal(Etag(1), read.ETag);

        await PerfectActivityAsync(db, user, "auto");   // il consumatore abbina in automatico: la versione sale a 2

        var stale = await rig.PutMatchAsync(user, entry, Body(far), read.ETag);
        Assert.Equal((409, "version-conflict"), (stale.Code, stale.ProblemCode));
        var reloaded = await rig.GetMatchAsync(user, entry);
        Assert.Equal(200, (await rig.PutMatchAsync(user, entry, Body(far), reloaded.ETag)).Code);
    }

    // ---------- isolamento dei candidati ----------

    [Fact]
    public async Task TwoUsersWithTheSameDayAndSport_NeverSeeOrMatchEachOthersEntriesAndActivities()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var alice = Guid.NewGuid();
        var bob = Guid.NewGuid();
        var aliceEntry = await EntrySeed.RunAsync(db, alice, Day, "Alice");
        var bobEntry = await EntrySeed.RunAsync(db, bob, Day, "Bob");
        var aliceActivity = await FarActivityAsync(db, alice, "same-ext");
        var bobActivity = await FarActivityAsync(db, bob, "same-ext");

        var aliceCandidates = await rig.GetActivityMatchAsync(alice, aliceActivity);
        var bobCandidates = await rig.GetActivityMatchAsync(bob, bobActivity);

        Assert.Equal([aliceEntry], aliceCandidates.Json.GetProperty("candidates").EnumerateArray().Select(c => c.GetProperty("entryId").GetGuid()));
        Assert.Equal([bobEntry], bobCandidates.Json.GetProperty("candidates").EnumerateArray().Select(c => c.GetProperty("entryId").GetGuid()));
        Assert.DoesNotContain("Bob", aliceCandidates.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("Alice", bobCandidates.Body, StringComparison.Ordinal);

        // Alice non puo' abbinare la propria voce all'attivita' di Bob (e viceversa): 404 come un'attivita' inesistente.
        var cross = await rig.PutMatchAsync(alice, aliceEntry, Body(bobActivity), Etag(1));
        Assert.Equal((404, "activity-not-found"), (cross.Code, cross.ProblemCode));
        Assert.Empty(await MatchData.MatchesAsync(db, alice));
        Assert.Empty(await MatchData.MatchesAsync(db, bob));
    }

    [Fact]
    public async Task ACorpusOfSurrogateAndNulStrings_IsEncodedWithoutErrors()
    {
        // Rete di sicurezza: nessun valore strano nel corpo raggiunge il database (nessun 500, nessuna riga).
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var entry = await EntrySeed.RunAsync(db, user, Day);

        foreach (var value in new[] { "\\u0000", "\\ud83d", "\\udc00x", "\\ud83d\\ude00", new string('9', 36) })
        {
            var reply = await rig.PutMatchAsync(user, entry, $$"""{"activityId":"{{value}}"}""", Etag(1));
            Assert.Equal(400, reply.Code);
        }

        Assert.Equal(0, await MatchData.CountAsync(db, "matches", user));
    }
}
