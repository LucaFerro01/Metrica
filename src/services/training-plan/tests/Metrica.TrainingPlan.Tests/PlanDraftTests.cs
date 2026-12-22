using System.Text.Json;
using Metrica.TestInfrastructure;
using Metrica.TrainingPlan.Core;

namespace Metrica.TrainingPlan.Tests;

/// <summary>
/// Bozza di un piano (REQ-020; AC-011): anteprima deterministica e non salvata, con l'elenco delle ipotesi, solo dai dati della richiesta (nessuna chiamata ad
/// analytics), e conferma con una modifica dell'atleta. Richieste non valide con gli errori del Core per campo.
/// </summary>
[Collection(InfrastructureCollection.Name)]
[Trait("Area", "Plans")]
public sealed class PlanDraftTests(TimescaleFixture db)
{
    private static string Request(
        string raceDate = "2027-05-02", string sport = "run", string weeklyHours = "6", string days = "[\"monday\",\"wednesday\",\"saturday\"]", string? extra = null) =>
        $$"""{"raceDate":"{{raceDate}}","sport":"{{sport}}","weeklyHours":{{weeklyHours}},"availableDays":{{days}}{{(extra is null ? "" : "," + extra)}}}""";

    [Fact]
    public async Task ADraft_ReturnsThePlan_TheAssumptionsAndTheWarnings_AndIsDeterministic()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var body = Request(extra: "\"raceName\":\"  Gara sintetica  \",\"raceType\":\"mezza\"");

        var first = await rig.DraftAsync(user, body);
        var second = await rig.DraftAsync(user, body);

        Assert.Equal(200, first.Code);
        Assert.Equal("application/json", first.ContentType);
        Assert.Equal(first.Body, second.Body);   // stessa richiesta, stessa bozza, byte per byte
        var plan = first.Json.GetProperty("plan");
        Assert.Equal("run", plan.GetProperty("sport").GetString());
        Assert.Equal("Gara sintetica", plan.GetProperty("goal").GetProperty("name").GetString());
        Assert.Equal("2027-05-02", plan.GetProperty("goal").GetProperty("date").GetString());
        var mesocycles = plan.GetProperty("mesocycles").EnumerateArray().ToList();
        Assert.Equal(12, mesocycles.Sum(m => m.GetProperty("microcycles").GetArrayLength()));   // senza data di inizio: 12 settimane
        Assert.Equal("taper", mesocycles[^2].GetProperty("phase").GetString());
        Assert.Equal("race", mesocycles[^1].GetProperty("phase").GetString());
        Assert.False(plan.TryGetProperty("startDate", out _));   // la data di inizio non e' stata indicata: il piano e' ancorato alla gara

        // Le ipotesi: id stabili e testo, tutte quelle di convenzione del Core.
        var assumptions = first.Json.GetProperty("assumptions").EnumerateArray().ToList();
        Assert.Equal(DraftAssumptionIds.Always.Order(StringComparer.Ordinal), assumptions.Select(a => a.GetProperty("id").GetString()!).Order(StringComparer.Ordinal));
        Assert.All(assumptions, a => Assert.False(string.IsNullOrWhiteSpace(a.GetProperty("text").GetString())));
        Assert.Contains(assumptions, a => a.GetProperty("text").GetString()!.Contains("convenzione", StringComparison.Ordinal));
        Assert.Equal(JsonValueKind.Array, first.Json.GetProperty("warnings").ValueKind);

        // La bozza e' un documento valido per il salvataggio.
        var saved = await rig.PostPlanAsync(user, $$"""{"name":"Bozza","sport":"run","document":{{plan.GetRawText()}}}""");
        Assert.Equal(201, saved.Code);
    }

    [Fact]
    public async Task ADraft_StoresNothing_AndNeverCallsAnalytics()
    {
        await using var analytics = SyntheticAnalytics.Full();
        await using var rig = await TemplateRig.StartAsync(db, analytics);
        var user = Guid.NewGuid();

        var reply = await rig.DraftAsync(user, Request());
        var invalid = await rig.DraftAsync(user, Request(weeklyHours: "0"));

        Assert.Equal(200, reply.Code);
        Assert.Equal(400, invalid.Code);
        Assert.Empty(analytics.Requests);   // REQ-020: solo i dati della richiesta
        Assert.Equal(0L, await PlanSql.CountPlansAsync(db, user));
        Assert.Equal(0L, await CalendarSql.CountEntriesAsync(db, user));
        Assert.Equal(0L, (long)(await TrainingPlanSql.ScalarAsync(db, "SELECT count(*) FROM training_plan.workout_templates WHERE user_id = @u", ("u", user)))!);
        Assert.Empty((await rig.ListPlansAsync(user)).Json.GetProperty("items").EnumerateArray());
    }

    [Fact]
    public async Task AfterTheAthleteConfirmsAndEditsTheDraft_TheSavedPlanContainsTheEdit()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();
        var draft = await rig.DraftAsync(user, Request());
        var node = System.Text.Json.Nodes.JsonNode.Parse(draft.Json.GetProperty("plan").GetRawText())!;
        node["mesocycles"]![0]!["microcycles"]![0]!["targetHours"] = 3.5;      // la modifica dell'atleta
        node["mesocycles"]![0]!["name"] = "Fase iniziale";

        var saved = await rig.CreatePlanAsync(user, $$"""{"name":"Dalla bozza","sport":"run","document":{{node.ToJsonString()}}}""");

        var first = (await rig.GetPlanAsync(user, saved.Id)).Doc().GetProperty("mesocycles")[0];
        Assert.Equal(3.5, first.GetProperty("microcycles")[0].GetProperty("targetHours").GetDouble());
        Assert.Equal("Fase iniziale", first.GetProperty("name").GetString());
    }

    [Fact]
    public async Task AvailableDays_AcceptEnglishNamesOrNumbers_WithZeroAsSunday_AndAreEquivalent()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();

        var names = await rig.DraftAsync(user, Request(days: "[\"Monday\",\"WEDNESDAY\",\"saturday\"]"));
        var numbers = await rig.DraftAsync(user, Request(days: "[1,3,6]"));
        var duplicates = await rig.DraftAsync(user, Request(days: "[6,1,1,\"monday\",3]"));
        var sunday = await rig.DraftAsync(user, Request(days: "[0]"));
        var monday = await rig.DraftAsync(user, Request(days: "[1]"));

        Assert.Equal(200, names.Code);
        Assert.Equal(names.Body, numbers.Body);
        Assert.Equal(names.Body, duplicates.Body);
        string DaysText(ApiReply reply) => reply.Json.GetProperty("assumptions").EnumerateArray()
            .Single(a => a.GetProperty("id").GetString() == "available-days").GetProperty("text").GetString()!;
        Assert.Contains("domenica", DaysText(sunday), StringComparison.Ordinal);
        Assert.DoesNotContain("lunedi", DaysText(sunday), StringComparison.Ordinal);
        Assert.Contains("lunedi", DaysText(monday), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AGivenStartDate_IsInTheDocument_AndAnImpossibleOneIsAdjustedWithAnAssumption()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();

        var exact = await rig.DraftAsync(user, Request(raceDate: "2027-01-24", extra: "\"startDate\":\"2026-10-05\""));
        var tooShort = await rig.DraftAsync(user, Request(raceDate: "2027-01-24", extra: "\"startDate\":\"2027-01-20\""));

        Assert.Equal(200, exact.Code);
        Assert.Equal("2026-10-05", exact.Json.GetProperty("plan").GetProperty("startDate").GetString());
        Assert.Equal(16, exact.Json.GetProperty("plan").GetProperty("mesocycles").EnumerateArray().Sum(m => m.GetProperty("microcycles").GetArrayLength()));
        Assert.DoesNotContain(exact.Json.GetProperty("assumptions").EnumerateArray(), a => a.GetProperty("id").GetString() == "start-date-adjusted");
        Assert.Equal(200, tooShort.Code);
        Assert.Contains(tooShort.Json.GetProperty("assumptions").EnumerateArray(), a => a.GetProperty("id").GetString() == "start-date-adjusted");
    }

    [Fact]
    public async Task ARaceInThePast_IsStillADraft_WithAWarningFromTheServiceClock()
    {
        await using var rig = await TemplateRig.StartAsync(db);

        var reply = await rig.DraftAsync(Guid.NewGuid(), Request(raceDate: "2026-01-10"));

        Assert.Equal(200, reply.Code);
        var warning = Assert.Single(reply.Json.GetProperty("warnings").EnumerateArray(), w => w.GetProperty("code").GetString() == "goal-date-past");
        Assert.Equal("goal.date", warning.GetProperty("location").GetString());
    }

    [Fact]
    public async Task InvalidRequests_AreRejectedWith400_AndTheExactFieldErrors()
    {
        await using var rig = await TemplateRig.StartAsync(db);
        var user = Guid.NewGuid();

        var cases = new (string Body, string[] Errors)[]
        {
            ("{}", ["raceDate=required", "sport=required", "weeklyHours=required", "availableDays=required"]),
            (Request(weeklyHours: "0"), ["weeklyHours=out-of-range"]),
            (Request(weeklyHours: "101"), ["weeklyHours=out-of-range"]),
            (Request(weeklyHours: "\"6\""), ["weeklyHours=invalid-type"]),
            (Request(weeklyHours: "1e999"), ["weeklyHours=out-of-range"]),
            (Request(days: "[]"), ["availableDays=required"]),
            (Request(days: "[7]"), ["availableDays[0]=out-of-range"]),
            (Request(days: "[1.5]"), ["availableDays[0]=out-of-range"]),
            (Request(days: "[\"funday\"]"), ["availableDays[0]=unknown-value"]),
            (Request(days: "[\"3\"]"), ["availableDays[0]=unknown-value"]),
            (Request(days: "[true]"), ["availableDays[0]=invalid-type"]),
            (Request(days: "\"monday\""), ["availableDays=invalid-type"]),
            (Request(days: "[1,1,1,1,1,1,1,1,1,1,1,1,1,1,1]"), ["availableDays=out-of-range"]),
            (Request(raceDate: "02/05/2027"), ["raceDate=invalid-format"]),
            (Request(raceDate: "2027-02-30"), ["raceDate=invalid-format"]),
            (Request(raceDate: "2101-01-01"), ["raceDate=out-of-range"]),
            (Request(raceDate: "1999-12-31"), ["raceDate=out-of-range"]),
            (Request(sport: "bike"), ["sport=unknown-value"]),
            (Request(extra: "\"startDate\":\"nope\""), ["startDate=invalid-format"]),
            (Request(extra: "\"startDate\":\"1990-01-01\""), ["startDate=out-of-range"]),
            (Request(extra: "\"raceName\":\"" + new string('x', 121) + "\""), ["raceName=out-of-range"]),
            (Request(extra: "\"raceType\":\"" + new string('x', 61) + "\""), ["raceType=out-of-range"]),
            (Request(extra: "\"raceName\":5"), ["raceName=invalid-type"]),
            (Request(extra: "\"surprise\":1"), ["body=unknown-field"]),
            (Request(raceDate: "2000-03-01"), ["raceDate=out-of-range"]),   // il piano comincerebbe prima del 2000
        };

        foreach (var (body, errors) in cases)
        {
            var reply = await rig.DraftAsync(user, body);
            Assert.True(reply.Code == 400, $"{body}: {reply.Code} {reply.Body}");
            Assert.Equal("application/problem+json", reply.ContentType);
            Assert.Equal("validation-failed", reply.ProblemCode);
            Assert.Equal(errors, reply.FieldErrors);
        }
    }

    [Fact]
    public async Task ADraft_NeverEchoesTheRequestValues_InAnError()
    {
        await using var rig = await TemplateRig.StartAsync(db);

        var reply = await rig.DraftAsync(Guid.NewGuid(), Request(extra: "\"raceName\":\"" + new string('Z', 121) + "\"", weeklyHours: "777"));

        Assert.Equal(400, reply.Code);
        Assert.DoesNotContain("ZZZZ", reply.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("777", reply.Body, StringComparison.Ordinal);
    }
}
