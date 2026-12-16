using System.Globalization;
using System.Text.Json;
using Metrica.Contracts;
using Metrica.TestInfrastructure;
using Microsoft.AspNetCore.Http;
using static Metrica.TrainingPlan.Tests.ActivityEvents;

namespace Metrica.TrainingPlan.Tests;

/// <summary>Analytics finto per l'aderenza: soglie e zone sintetiche piu' <c>GET /activities/load</c> con il TSS svolto delle attivita' note (le altre sono omesse).</summary>
internal static class MatchAnalytics
{
    public static FakeAnalytics With(string profile, string zones, IReadOnlyDictionary<Guid, double>? tss = null, Func<HttpContext, Task>? loadHandler = null) =>
        new(async context =>
        {
            switch (context.Request.Path.Value)
            {
                case "/profile":
                    await Json(context, profile);
                    return;
                case "/zones":
                    await Json(context, zones);
                    return;
                case "/activities/load":
                    if (loadHandler is not null)
                    {
                        await loadHandler(context);
                        return;
                    }

                    var ids = context.Request.Query["ids"].ToString().Split(',', StringSplitOptions.RemoveEmptyEntries);
                    var entries = ids
                        .Where(id => tss is not null && tss.TryGetValue(Guid.Parse(id), out _))
                        .Select(id => $$"""{"activityId":"{{id}}","tss":{{tss![Guid.Parse(id)].ToString("R", CultureInfo.InvariantCulture)}},"method":"hr-banister-trimp-male"}""");
                    await Json(context, "[" + string.Join(",", entries) + "]");
                    return;
                default:
                    context.Response.StatusCode = 404;
                    return;
            }
        });

    public static FakeAnalytics Full(IReadOnlyDictionary<Guid, double>? tss = null, Func<HttpContext, Task>? loadHandler = null) =>
        With(SyntheticAnalytics.FullProfile, SyntheticAnalytics.FullZones, tss, loadHandler);

    public static FakeAnalytics NoThresholds(IReadOnlyDictionary<Guid, double>? tss = null) =>
        With(SyntheticAnalytics.Profile(), SyntheticAnalytics.EmptyZones, tss);

    private static async Task Json(HttpContext context, string body)
    {
        context.Response.ContentType = "application/json";
        await context.Response.WriteAsync(body);
    }

    /// <summary>Le richieste di carico ricevute (una per chiamata al batch).</summary>
    public static IReadOnlyList<SeenRequest> LoadCalls(this FakeAnalytics analytics) => [.. analytics.Requests.Where(r => r.Path == "/activities/load")];
}

/// <summary>Chiamate delle API di abbinamento sul rig dei template.</summary>
internal static class MatchApi
{
    public static string Body(Guid activityId) => $$"""{"activityId":"{{activityId}}"}""";

    public static string D(DateOnly day) => CalendarSamples.D(day);

    public static string Etag(int version) => "\"" + version.ToString(CultureInfo.InvariantCulture) + "\"";

    public static Task<ApiReply> GetMatchAsync(this TemplateRig rig, Guid? user, Guid entryId) => rig.GetAsync(user, $"/calendar/entries/{entryId}/match");

    public static Task<ApiReply> PutMatchAsync(this TemplateRig rig, Guid user, Guid entryId, string body, string? ifMatch) =>
        rig.SendAsync(user, HttpMethod.Put, $"/calendar/entries/{entryId}/match", body, headers: IfMatch(ifMatch));

    public static Task<ApiReply> DeleteMatchAsync(this TemplateRig rig, Guid user, Guid entryId, string? ifMatch) =>
        rig.SendAsync(user, HttpMethod.Delete, $"/calendar/entries/{entryId}/match", headers: IfMatch(ifMatch));

    public static Task<ApiReply> GetActivityMatchAsync(this TemplateRig rig, Guid? user, Guid activityId) => rig.GetAsync(user, $"/activities/{activityId}/match");

    private static IReadOnlyList<(string Name, string Value)>? IfMatch(string? ifMatch) => ifMatch is null ? null : [("If-Match", ifMatch)];

    /// <summary>Un'attivita' di corsa fuori tolleranza (3000 s, 9000 m contro i 600 s e 1800 m della voce minima): nessun abbinamento automatico. Restituisce l'id dell'attivita'.</summary>
    public static async Task<Guid> FarActivityAsync(
        TimescaleFixture db, Guid user, string externalId, int dayOffset = 0, Sport sport = Sport.Run, double moving = 3000, double distance = 9000)
    {
        var activityId = Guid.NewGuid();
        await Apply.StoredAsync(db, user, Snapshot(externalId, activityId, sport, T0.AddDays(dayOffset), moving, distance), T0.AddSeconds(1));
        return activityId;
    }

    /// <summary>Un'attivita' di corsa perfetta per la voce minima (600 s, 1800 m): abbinamento automatico se la voce e' dello stesso giorno.</summary>
    public static async Task<Guid> PerfectActivityAsync(TimescaleFixture db, Guid user, string externalId)
    {
        var activityId = Guid.NewGuid();
        await Apply.StoredAsync(db, user, Snapshot(externalId, activityId), T0.AddSeconds(1));
        return activityId;
    }

    public static JsonElement Explanation(this ApiReply reply) => reply.Json.GetProperty("explanation");

    public static string? Str(this JsonElement element, string name) => element.GetProperty(name).GetString();
}
