using System.Net;
using System.Text.Json;
using Metrica.IntegrationTests.Files;
using Metrica.IntegrationTests.Support;
using Metrica.TestInfrastructure;

namespace Metrica.IntegrationTests.Scenarios;

/// <summary>
/// training-plan T19, con i sei servizi veri (identity, ingestion, activities, analytics, training-plan, gateway con sessione BFF e CSRF), NATS e
/// TimescaleDB: REQ-022 (consumo degli eventi di activities, matching persistito), REQ-040 (API dietro il gateway con sessione, CSRF e audience
/// dedicata) e REQ-046 (schema e ruolo propri). AC-013 (matching automatico con aderenza), AC-015 (correzione manuale e scioglimento) e AC-022
/// (isolamento tra utenti), piu' esportazione FIT e ICS e Dashboard. Solo dati sintetici.
/// </summary>
[Collection(E2eCollection.Name)]
[Trait("Category", TrainingPlanSupport.Category)]
public sealed class TrainingPlanFlowTests(TimescaleFixture db, NatsFixture nats)
{
    private const int Points = 1201;   // 1200 s a 1 Hz, come la durata pianificata del template
    private const double Ftp = 250;

    [Fact]
    public async Task Ac013_AFitFile_ReachesTrainingPlanThroughActivitiesAndNats_IsMatchedAutomatically_WithAdherence_AndTheCorrectionAndExportsWork()
    {
        await using var system = await EndToEndSystem.StartAsync(db, nats, TrainingPlanSupport.Options);
        var marker = Guid.NewGuid().ToString("N");
        var templateName = "template-riservato-" + marker;
        var description = "descrizione-riservata-" + marker;
        var title = "uscita-riservata-" + marker;
        system.Secrets.AddSecret("nome del template di prova", templateName);
        system.Secrets.AddSecret("descrizione del template di prova", description);
        system.Secrets.AddSecret("titolo dell'allenamento di prova", title);

        // Soglie in analytics (FTP): il TSS svolto e quello pianificato dipendono da esse.
        await system.PutProfileValueAsync("ftp", AnalyticsSupport.Iso(AnalyticsSupport.DayOf(AnalyticsSupport.DayAt(90))), Ftp);

        // Template e allenamento in calendario per oggi (UTC), attraverso il gateway.
        var template = await system.CreateTemplateAsync(templateName, description, "ride", TrainingPlanSupport.RideDocument);
        var templateId = template.Document.GetProperty("id").GetGuid();
        var day = AnalyticsSupport.DayAt(0, 0);   // un solo istante: giorno della voce e dell'attivita' non possono divergere a mezzanotte
        var today = AnalyticsSupport.DayOf(day);
        var created = await system.CreateEntryFromTemplateAsync(today, templateId, title);
        var entryId = created.Document.GetProperty("id").GetGuid();
        Assert.Equal(0, created.Document.GetProperty("document").GetProperty("nodes")[0].GetProperty("duration").GetProperty("value").GetDouble() - 1200);
        var beforeMatch = await system.EntryMatchAsync(entryId);
        Assert.Equal("none", beforeMatch.Document.GetProperty("state").GetString());

        // Il file di una pedalata dello stesso giorno: ingestion -> activities -> NATS -> analytics e training-plan.
        var start = day.UtcDateTime;
        var file = new FitRide { Seed = Guid.NewGuid(), Records = Points, ConstantPower = 250, ConstantHeartRate = 140, StartAt = start }.Build();
        Expect.Status(HttpStatusCode.Accepted, await system.UploadAsync(file));
        var item = await system.Api.WaitForActivityAsync(file.Sha256);
        var metrics = await system.WaitForMetricsAsync(item.Id);
        var expectedTss = AnalyticsSupport.ExpectedConstantPowerTss(Points - 1, 250, Ftp);
        Assert.Equal(expectedTss, metrics.GetProperty("load").GetProperty("tss").GetDouble(), 0.5);

        // AC-013: abbinamento automatico dell'allenamento e aderenza con volume e carico.
        var matched = await system.WaitForEntryMatchStateAsync(entryId, "automatic");
        var match = matched.Document;
        Assert.Equal(item.Id, match.GetProperty("activityId").GetGuid());
        Assert.Equal("auto-same-day-tolerance", match.GetProperty("explanation").GetProperty("rule").GetString());
        var adherence = match.GetProperty("adherence");
        Assert.Equal(1.0, adherence.GetProperty("volume").GetProperty("durationRatio").GetDouble(), 0.01);
        var load = adherence.GetProperty("load");
        Assert.Equal(JsonValueKind.Object, load.ValueKind);
        Assert.Equal(expectedTss, load.GetProperty("performedTss").GetDouble(), 0.5);
        var plannedTss = load.GetProperty("plannedTss").GetDouble();
        Assert.Equal(AnalyticsSupport.ExpectedConstantPowerTss(1200, 250, Ftp), plannedTss, 0.5);
        Assert.Equal(expectedTss / plannedTss, load.GetProperty("ratio").GetDouble(), 0.01);

        // L'attivita' conosce l'abbinamento e le voci candidate; il calendario lo riporta con lo stato.
        var activityMatch = await system.TrainingPlanGetAsync($"/activities/{item.Id}/match");
        Assert.Equal(HttpStatusCode.OK, activityMatch.Status);
        Assert.Equal(entryId, activityMatch.Document.GetProperty("match").GetProperty("entryId").GetGuid());
        var calendar = await system.TrainingPlanGetAsync($"/calendar?from={TrainingPlanSupport.Iso(today.AddDays(-7))}&to={TrainingPlanSupport.Iso(today.AddDays(7))}");
        Assert.Equal(HttpStatusCode.OK, calendar.Status);
        var calendarEntry = calendar.Document.GetProperty("entries").EnumerateArray().Single(e => e.GetProperty("id").GetGuid() == entryId);
        Assert.Equal("automatic", calendarEntry.GetProperty("matchState").GetString());
        Assert.Equal("matched", calendarEntry.GetProperty("state").GetString());
        Assert.True(calendar.Document.GetProperty("analytics").GetProperty("available").GetBoolean());

        // Dashboard: oggi, voce abbinata, carico svolto da analytics e aderenza.
        var dashboard = await system.TrainingPlanGetAsync("/dashboard");
        Assert.Equal(HttpStatusCode.OK, dashboard.Status);
        Assert.Equal(TrainingPlanSupport.Iso(today), dashboard.Document.GetProperty("today").GetString());
        Assert.True(dashboard.Document.GetProperty("analytics").GetProperty("available").GetBoolean());
        Assert.Contains(dashboard.Document.GetProperty("entries").EnumerateArray(), e => e.GetProperty("id").GetGuid() == entryId);
        Assert.Equal(1, dashboard.Document.GetProperty("adherence").GetProperty("matchedEntryCount").GetInt32());
        var performed = dashboard.Document.GetProperty("performedLoad");
        Assert.Equal(JsonValueKind.Object, performed.ValueKind);
        Assert.Equal(expectedTss, performed.GetProperty("tss").GetDouble(), 0.5);
        Assert.Equal(1, performed.GetProperty("activityCount").GetInt32());

        // Esportazione FIT del template e dell'allenamento: file riletti con il decoder dell'SDK.
        var templateFit = await system.TrainingPlanGetAsync($"/templates/{templateId}/export.fit");
        Assert.Equal(HttpStatusCode.OK, templateFit.Status);
        var templateWorkout = TrainingPlanSupport.DecodeWorkout(templateFit.RawBody);
        Assert.Equal((1, 1), (templateWorkout.WorkoutCount, templateWorkout.StepCount));
        var entryFit = await system.TrainingPlanGetAsync($"/calendar/entries/{entryId}/export.fit");
        Assert.Equal(HttpStatusCode.OK, entryFit.Status);
        Assert.Equal(1, TrainingPlanSupport.DecodeWorkout(entryFit.RawBody).StepCount);

        // Esportazione ICS del calendario.
        var ics = await system.TrainingPlanGetAsync($"/calendar/export.ics?from={TrainingPlanSupport.Iso(today.AddDays(-7))}&to={TrainingPlanSupport.Iso(today.AddDays(7))}");
        Assert.Equal(HttpStatusCode.OK, ics.Status);
        Assert.Equal("text/calendar", ics.MediaType);
        Assert.StartsWith("BEGIN:VCALENDAR", ics.Body, StringComparison.Ordinal);
        Assert.Contains("BEGIN:VEVENT", ics.Body, StringComparison.Ordinal);
        Assert.Contains(title, ics.Body.Replace("\r\n ", string.Empty, StringComparison.Ordinal), StringComparison.Ordinal);   // righe ripiegate a 75 ottetti: si ricompongono

        // AC-015: correzione manuale con un'altra attivita' del giorno prima (entro 3 giorni), poi scioglimento.
        var other = new FitRide { Seed = Guid.NewGuid(), Records = Points, ConstantPower = 180, ConstantHeartRate = 133, StartAt = AnalyticsSupport.DayAt(1, 0).UtcDateTime }.Build();
        Expect.Status(HttpStatusCode.Accepted, await system.UploadAsync(other));
        var otherItem = await system.Api.WaitForActivityAsync(other.Sha256);
        await system.WaitForTrainingPlanPipelineAsync();
        var current = await system.EntryMatchAsync(entryId);
        Assert.Equal("automatic", current.Document.GetProperty("state").GetString());   // la seconda attivita' e' di un altro giorno: nessun cambio automatico

        var replaced = await system.TrainingPlanSendAsync(HttpMethod.Put, $"/calendar/entries/{entryId}/match", new { activityId = otherItem.Id }, ifMatch: current.ETagOf());
        Assert.True(replaced.Status == HttpStatusCode.OK, $"PUT match: {(int)replaced.Status} {Expect.Safe(replaced.Body)}");
        Assert.Equal("manual", replaced.Document.GetProperty("state").GetString());
        Assert.Equal(otherItem.Id, replaced.Document.GetProperty("activityId").GetGuid());

        var dissolved = await system.TrainingPlanSendAsync(HttpMethod.Delete, $"/calendar/entries/{entryId}/match", ifMatch: replaced.ETagOf());
        Assert.True(dissolved.Status == HttpStatusCode.OK, $"DELETE match: {(int)dissolved.Status} {Expect.Safe(dissolved.Body)}");
        Assert.Equal("dissolved", dissolved.Document.GetProperty("state").GetString());
        Assert.Equal("athlete-dissolved", dissolved.Document.GetProperty("dissolvedReason").GetString());

        // Il database di training-plan e' nello schema e con il ruolo propri: i fatti delle due attivita' sono arrivati dal bus.
        Assert.Equal(2, await system.Db.ScalarAsync<long>("SELECT count(*) FROM training_plan.activity_facts WHERE user_id = @u", ("u", system.UserId)));

        Assert.Equal(0, await system.NatsProbe.DlqTotalAsync());
        system.AssertLogsContainNoPersonalData();
    }

    private static string NormalizeIds(string body) =>
        System.Text.RegularExpressions.Regex.Replace(body, "[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}", "ID");

    [Fact]
    public async Task Ac022_AnotherUser_SeesNothingOfTheTemplatesEntriesMatchesAndFiles_AndAnonymousOrNoCsrfRequestsAreRejected()
    {
        await using var system = await EndToEndSystem.StartAsync(db, nats, TrainingPlanSupport.Options);
        var marker = Guid.NewGuid().ToString("N");
        var title = "uscita-riservata-" + marker;
        system.Secrets.AddSecret("titolo dell'allenamento di prova", title);
        var template = await system.CreateTemplateAsync("template-riservato-" + marker, "descrizione-riservata-" + marker, "ride", TrainingPlanSupport.RideDocument);
        var templateId = template.Document.GetProperty("id").GetGuid();
        var day = AnalyticsSupport.DayAt(0, 0);
        var today = AnalyticsSupport.DayOf(day);
        var entryId = (await system.CreateEntryFromTemplateAsync(today, templateId, title)).Document.GetProperty("id").GetGuid();
        var file = new FitRide { Seed = Guid.NewGuid(), Records = Points, ConstantPower = 250, ConstantHeartRate = 140, StartAt = day.UtcDateTime }.Build();
        Expect.Status(HttpStatusCode.Accepted, await system.UploadAsync(file));
        var item = await system.Api.WaitForActivityAsync(file.Sha256);
        await system.WaitForEntryMatchStateAsync(entryId, "automatic");

        // Un altro utente (sessione propria): 404 identico a quello di una risorsa inesistente, calendario ed esportazioni vuoti.
        using var other = await system.NewSignedInBrowserAsync();
        foreach (var path in new[]
                 {
                     $"/templates/{templateId}", $"/templates/{templateId}/export.fit", $"/calendar/entries/{entryId}",
                     $"/calendar/entries/{entryId}/match", $"/calendar/entries/{entryId}/export.fit", $"/activities/{item.Id}/match",
                 })
        {
            var foreign = await system.TrainingPlanGetAsync(path, other);
            var missing = await system.TrainingPlanGetAsync(path.Replace(templateId.ToString(), Guid.NewGuid().ToString()).Replace(entryId.ToString(), Guid.NewGuid().ToString()).Replace(item.Id.ToString(), Guid.NewGuid().ToString()), other);
            Assert.Equal(HttpStatusCode.NotFound, foreign.Status);
            Assert.Equal(HttpStatusCode.NotFound, missing.Status);
            Assert.Equal(missing.MediaType, foreign.MediaType);
            Assert.Equal(NormalizeIds(missing.StableBody()), NormalizeIds(foreign.StableBody()));   // stesso corpo (traceId e identificativi esclusi)
            Assert.DoesNotContain(title, foreign.Body, StringComparison.Ordinal);
            Assert.DoesNotContain(entryId.ToString(), foreign.Body, StringComparison.Ordinal);
        }

        var range = $"from={TrainingPlanSupport.Iso(today.AddDays(-7))}&to={TrainingPlanSupport.Iso(today.AddDays(7))}";
        var calendar = await system.TrainingPlanGetAsync($"/calendar?{range}", other);
        Assert.Equal(HttpStatusCode.OK, calendar.Status);
        Assert.Empty(calendar.Document.GetProperty("entries").EnumerateArray());
        var ics = await system.TrainingPlanGetAsync($"/calendar/export.ics?{range}", other);
        Assert.Equal(HttpStatusCode.OK, ics.Status);
        Assert.DoesNotContain("BEGIN:VEVENT", ics.Body, StringComparison.Ordinal);
        Assert.Empty((await system.TrainingPlanGetAsync("/templates", other)).Document.GetProperty("items").EnumerateArray());
        Assert.Equal(0, (await system.TrainingPlanGetAsync("/dashboard", other)).Document.GetProperty("entries").GetArrayLength());

        // Il proprietario continua a vedere tutto.
        Assert.Equal(HttpStatusCode.OK, (await system.TrainingPlanGetAsync($"/calendar/entries/{entryId}")).Status);

        // REQ-040: senza sessione 401; con la sessione ma senza intestazione anti-CSRF una scrittura e' rifiutata e non cambia nulla.
        using var anonymous = system.NewBrowser();
        Assert.Equal(HttpStatusCode.Unauthorized, (await system.TrainingPlanGetAsync("/templates", anonymous)).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await system.TrainingPlanGetAsync($"/calendar/entries/{entryId}", anonymous)).Status);
        var noCsrf = await system.TrainingPlanSendAsync(HttpMethod.Post, "/calendar/entries", new { day = TrainingPlanSupport.Iso(today), templateId }, csrf: false);
        Assert.Equal(HttpStatusCode.Forbidden, noCsrf.Status);
        Assert.Single((await system.TrainingPlanGetAsync($"/calendar?{range}")).Document.GetProperty("entries").EnumerateArray());

        // Direttamente sul servizio: nessun token, e il token di un'altra audience, danno 401.
        using var direct = new ServiceClient(system.TrainingPlan!.Address);
        Assert.Equal(HttpStatusCode.Unauthorized, (await direct.GetAsync("/templates")).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await direct.GetAsync("/templates", system.TokenHeader(system.UserId, Metrica.Contracts.ApiAudiences.Analytics))).Status);

        system.AssertLogsContainNoPersonalData();
    }
}
