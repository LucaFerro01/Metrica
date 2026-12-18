using System.Globalization;
using System.Net;
using System.Text.Json;
using Dynastream.Fit;
using Metrica.TestInfrastructure;

namespace Metrica.IntegrationTests.Support;

/// <summary>Un file FIT di workout riletto con il decoder dell'SDK Garmin (intestazione, CRC e messaggi).</summary>
internal sealed record DecodedWorkout(string? Name, int WorkoutCount, int StepCount);

/// <summary>
/// Operazioni ricorrenti degli scenari <c>Category=TrainingPlan</c> (training-plan T19): le chiamate dell'API di training-plan attraverso il
/// GATEWAY (<c>/api/training-plan/...</c>) con la sessione BFF e l'intestazione anti-CSRF, e la rilettura dei file esportati. Dati solo sintetici.
/// </summary>
internal static class TrainingPlanSupport
{
    public const string Category = "TrainingPlan";

    /// <summary>Opzioni di sistema: i sei servizi (analytics e training-plan veri, ricalcolo di analytics acceso).</summary>
    public static readonly SystemOptions Options = new() { Analytics = true, TrainingPlan = true };

    /// <summary>1200 s di pedalata a 240-260 W: un solo step, durata e potenza note (la FIT di prova pedala a 250 W per 1200 s).</summary>
    public const string RideDocument =
        """{"schemaVersion":1,"sport":"ride","nodes":[{"type":"step","kind":"work","duration":{"kind":"time","value":1200},"absolute":{"unit":"watt","min":240,"max":260}}]}""";

    public static string Iso(DateOnly day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    // ---- API di training-plan attraverso il gateway ----------------------------------------------------------------------------------

    public static Task<ApiResponse> TrainingPlanGetAsync(this EndToEndSystem system, string path, BrowserSession? browser = null) =>
        (browser ?? system.Session).GetAsync("/api/training-plan" + path);

    /// <summary>Richiesta con corpo JSON (se non nullo), l'intestazione anti-CSRF se <paramref name="csrf"/> e, se non nullo, <c>If-Match</c>.</summary>
    public static Task<ApiResponse> TrainingPlanSendAsync(
        this EndToEndSystem system, HttpMethod method, string path, object? body = null, bool csrf = true, string? ifMatch = null, BrowserSession? browser = null) =>
        (browser ?? system.Session).SendAsync(
            method, "/api/training-plan" + path, body, csrf, ifMatch is null ? [] : [("If-Match", ifMatch)]);

    /// <summary>L'<c>ETag</c> (tra virgolette, come va rimandato in <c>If-Match</c>) di una risposta.</summary>
    public static string ETagOf(this ApiResponse response)
    {
        var etag = response.HeaderValues("ETag").SingleOrDefault();
        Assert.False(string.IsNullOrEmpty(etag), $"la risposta {(int)response.Status} non ha l'intestazione ETag");
        return etag!;
    }

    /// <summary>Crea un template (201) e ne restituisce la risposta; il test fallisce con un altro stato.</summary>
    public static async Task<ApiResponse> CreateTemplateAsync(this EndToEndSystem system, string name, string description, string sport, string document, BrowserSession? browser = null)
    {
        var response = await system.TrainingPlanSendAsync(
            HttpMethod.Post, "/templates", new { name, sport, description, document = JsonDocument.Parse(document).RootElement }, browser: browser);
        Assert.True(response.Status == HttpStatusCode.Created, $"POST /api/training-plan/templates: {(int)response.Status} {Expect.Safe(response.Body)}");
        return response;
    }

    /// <summary>Pianifica un allenamento da un template (201).</summary>
    public static async Task<ApiResponse> CreateEntryFromTemplateAsync(this EndToEndSystem system, DateOnly day, Guid templateId, string title, BrowserSession? browser = null)
    {
        var response = await system.TrainingPlanSendAsync(HttpMethod.Post, "/calendar/entries", new { day = Iso(day), templateId, title }, browser: browser);
        Assert.True(response.Status == HttpStatusCode.Created, $"POST /api/training-plan/calendar/entries: {(int)response.Status} {Expect.Safe(response.Body)}");
        return response;
    }

    /// <summary>Abbinamento della voce (<c>GET /calendar/entries/{id}/match</c>), 200.</summary>
    public static async Task<ApiResponse> EntryMatchAsync(this EndToEndSystem system, Guid entryId, BrowserSession? browser = null)
    {
        var response = await system.TrainingPlanGetAsync($"/calendar/entries/{entryId}/match", browser);
        Assert.True(response.Status == HttpStatusCode.OK, $"GET match: {(int)response.Status} {Expect.Safe(response.Body)}");
        return response;
    }

    /// <summary>Attende (di norma pochi secondi: outbox, NATS, consumatore) che l'abbinamento della voce abbia lo stato indicato.</summary>
    public static Task<ApiResponse> WaitForEntryMatchStateAsync(this EndToEndSystem system, Guid entryId, string state) =>
        Eventually.ValueAsync(
            () => system.EntryMatchAsync(entryId),
            r => r.Document.GetProperty("state").GetString() == state,
            Eventually.Long,
            $"la voce {entryId.ToString()[..8]} ha l'abbinamento '{state}'",
            r => Expect.Safe(r.Body));

    /// <summary>Attende che il relay di activities abbia pubblicato tutto e che i consumatori di analytics e di training-plan abbiano finito.</summary>
    public static Task WaitForTrainingPlanPipelineAsync(this EndToEndSystem system) =>
        Eventually.AssertAsync(
            async () => await system.Db.ActivitiesOutboxUnpublishedAsync() == 0
                && await system.NatsProbe.AnalyticsDrainedAsync()
                && await system.NatsProbe.TrainingPlanDrainedAsync(),
            Eventually.Long,
            "l'outbox di activities e' pubblicata e i consumatori di analytics e di training-plan hanno finito");

    // ---- File esportati -------------------------------------------------------------------------------------------------------------

    /// <summary>Rilegge un file FIT di workout con il decoder dell'SDK: un file malformato (intestazione, CRC, messaggi) fa fallire il test.</summary>
    public static DecodedWorkout DecodeWorkout(byte[] content)
    {
        Assert.NotEmpty(content);
        var decode = new Decode();
        Assert.True(decode.IsFIT(new MemoryStream(content)), "il file non ha un'intestazione FIT valida");
        Assert.True(decode.CheckIntegrity(new MemoryStream(content)), "il CRC del file FIT non e' corretto");
        string? name = null;
        var workouts = 0;
        var steps = 0;
        decode.MesgEvent += (_, e) =>
        {
            if (e.mesg.Num == MesgNum.Workout)
            {
                workouts++;
                var workout = new WorkoutMesg(e.mesg);
                name = workout.HasField(WorkoutMesg.FieldDefNum.WktName) ? System.Text.Encoding.UTF8.GetString(workout.GetWktName()).TrimEnd('\0') : null;
            }
            else if (e.mesg.Num == MesgNum.WorkoutStep)
            {
                steps++;
            }
        };

        Assert.True(decode.Read(new MemoryStream(content)), "il decoder non ha letto il file FIT fino in fondo");
        return new DecodedWorkout(name, workouts, steps);
    }
}
