using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Metrica.Analytics.Formulas;

namespace Metrica.Analytics;

/// <summary>
/// API delle zone e delle costanti di carico (REQ-010, REQ-021, REQ-023; dietro al gateway <c>/api/analytics</c>):
/// <c>GET /zones?on=</c> (<c>GetZones</c>), <c>PUT /zones/{metric}</c> (<c>PutZones</c>), <c>DELETE /zones/{metric}</c> (<c>DeleteZones</c>, ripristina i
/// predefiniti), <c>GET /load/settings</c> (<c>GetLoadSettings</c>) e <c>PUT /load/settings</c> (<c>PutLoadSettings</c>). Identita' ed errori come in
/// <see cref="ProfileEndpoints"/>.
/// </summary>
public static class ZoneEndpoints
{
    public const string GetZonesOperation = "GetZones";
    public const string PutZonesOperation = "PutZones";
    public const string DeleteZonesOperation = "DeleteZones";
    public const string GetLoadSettingsOperation = "GetLoadSettings";
    public const string PutLoadSettingsOperation = "PutLoadSettings";

    private const string Json = "application/json";

    public static IEndpointRouteBuilder MapZoneEndpoints(this IEndpointRouteBuilder routes)
    {
        routes.MapGet("/zones", GetZonesAsync)
            .RequireAuthorization()
            .WithName(GetZonesOperation)
            .WithTags("Zones")
            .WithSummary("Zone di FC, potenza e ritmo alla data richiesta.")
            .WithDescription(
                "Per ciascuna metrica (hr, power, run_pace, swim_pace) le zone predefinite dalle soglie in vigore alla data 'on' (oggi UTC se assente) oppure i limiti sostituiti dall'atleta, "
                + "che valgono a ogni data. Senza la soglia necessaria le zone mancano e omittedReason ne da' il motivo. I ritmi sono in secondi per km (corsa) o per 100 m (nuoto).")
            .Produces<ZonesResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status401Unauthorized);

        routes.MapPut("/zones/{metric}", PutZonesAsync)
            .RequireAuthorization()
            .WithName(PutZonesOperation)
            .WithTags("Zones")
            .WithSummary("Sostituisce i limiti delle zone di una metrica.")
            .WithDescription(
                "Uno in meno del numero di zone (hr: 4, power: 6, run_pace e swim_pace: 4), finiti, in un intervallo plausibile e strettamente crescenti; per il ritmo (secondi per distanza) strettamente decrescenti. "
                + "Richiede il ricalcolo di tutto lo storico degli sport che usano la metrica (hr: tutti, power: bici, run_pace: corsa, swim_pace: nuoto). La stessa richiesta ripetuta non cambia nulla. "
                + "400: corpo non valido (invalid-body) o campi non validi (validation-failed).")
            .Accepts<ZoneLimitsRequest>(Json)
            .Produces<ZoneSet>(StatusCodes.Status200OK)
            .Produces<ValidationProblem>(StatusCodes.Status400BadRequest, "application/problem+json")
            .Produces(StatusCodes.Status401Unauthorized);

        routes.MapDelete("/zones/{metric}", DeleteZonesAsync)
            .RequireAuthorization()
            .WithName(DeleteZonesOperation)
            .WithTags("Zones")
            .WithSummary("Ripristina le zone predefinite di una metrica.")
            .WithDescription("Toglie i limiti sostituiti e richiede il ricalcolo dello storico degli sport che usano la metrica; se non c'erano limiti sostituiti non cambia nulla.")
            .Produces(StatusCodes.Status204NoContent)
            .Produces<ValidationProblem>(StatusCodes.Status400BadRequest, "application/problem+json")
            .Produces(StatusCodes.Status401Unauthorized);

        routes.MapGet("/load/settings", GetLoadSettingsAsync)
            .RequireAuthorization()
            .WithName(GetLoadSettingsOperation)
            .WithTags("Load")
            .WithSummary("Costanti di carico CTL e ATL dell'utente.")
            .WithDescription("I valori predefiniti (42 e 7 giorni) se l'utente non li ha mai impostati.")
            .Produces<LoadSettingsResponse>(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status401Unauthorized);

        routes.MapPut("/load/settings", PutLoadSettingsAsync)
            .RequireAuthorization()
            .WithName(PutLoadSettingsOperation)
            .WithTags("Load")
            .WithSummary("Imposta le costanti di carico CTL e ATL.")
            .WithDescription(
                "Due interi da 1 a 365. Non richiede alcun ricalcolo: la curva si calcola in lettura. "
                + "400: corpo non valido (invalid-body) o campi non validi (validation-failed).")
            .Accepts<LoadSettingsRequest>(Json)
            .Produces<LoadSettingsResponse>(StatusCodes.Status200OK)
            .Produces<ValidationProblem>(StatusCodes.Status400BadRequest, "application/problem+json")
            .Produces(StatusCodes.Status401Unauthorized);

        return routes;
    }

    private static async Task<IResult> GetZonesAsync(
        ClaimsPrincipal user,
        [FromQuery(Name = "on")] string? onText,   // dichiarato per il documento OpenAPI; si legge da request per distinguere assente, vuoto e ripetuto
        HttpRequest request,
        [FromServices] ProfileService profile,
        [FromServices] ZoneSettingsService service,
        CancellationToken ct)
    {
        if (!ApiUser.TryGetUserId(user, out var userId))
        {
            return Results.Unauthorized();
        }

        if (!ApiUser.TryParseOn(request, profile.Today, out var on))
        {
            return ApiProblems.InvalidQuery("on");
        }

        return TypedResults.Ok(await service.GetZonesAsync(userId, on, ct));
    }

    private static async Task<IResult> PutZonesAsync(
        string metric, ClaimsPrincipal user, HttpRequest request, [FromServices] ProfileService profile, [FromServices] ZoneSettingsService service, CancellationToken ct)
    {
        if (!ApiUser.TryGetUserId(user, out var userId))
        {
            return Results.Unauthorized();
        }

        if (await ApiBody.ReadObjectAsync(request, ct) is not { } body)
        {
            return ApiProblems.InvalidBody();
        }

        var errors = new FieldErrors();
        errors.RejectUnknownProperties(body, "limits");
        var info = ZoneMetricCatalog.Find(metric);
        if (info is null)
        {
            errors.Add("metric", ApiErrorCodes.UnknownMetric);
        }

        double[] limits = [];
        var limitsOk = info is not null && ZoneMetricCatalog.TryParseLimits(info, FieldErrors.Property(body, "limits"), errors, out limits);
        if (errors.Any || info is null || !limitsOk)
        {
            return ApiProblems.Validation(errors.Items);
        }

        return TypedResults.Ok(await service.PutAsync(userId, info, limits, profile.Today, ct));
    }

    private static async Task<IResult> DeleteZonesAsync(
        string metric, ClaimsPrincipal user, [FromServices] ZoneSettingsService service, CancellationToken ct)
    {
        if (!ApiUser.TryGetUserId(user, out var userId))
        {
            return Results.Unauthorized();
        }

        if (ZoneMetricCatalog.Find(metric) is not { } info)
        {
            return ApiProblems.Validation([ApiProblems.Field("metric", ApiErrorCodes.UnknownMetric)]);
        }

        await service.ResetAsync(userId, info, ct);
        return Results.NoContent();
    }

    private static async Task<IResult> GetLoadSettingsAsync(
        ClaimsPrincipal user, [FromServices] ZoneSettingsService service, CancellationToken ct)
    {
        if (!ApiUser.TryGetUserId(user, out var userId))
        {
            return Results.Unauthorized();
        }

        return TypedResults.Ok(await service.GetLoadSettingsAsync(userId, ct));
    }

    private static async Task<IResult> PutLoadSettingsAsync(
        ClaimsPrincipal user, HttpRequest request, [FromServices] ZoneSettingsService service, CancellationToken ct)
    {
        if (!ApiUser.TryGetUserId(user, out var userId))
        {
            return Results.Unauthorized();
        }

        if (await ApiBody.ReadObjectAsync(request, ct) is not { } body)
        {
            return ApiProblems.InvalidBody();
        }

        var errors = new FieldErrors();
        errors.RejectUnknownProperties(body, "ctlDays", "atlDays");
        var ctlOk = TryParseDays(FieldErrors.Property(body, "ctlDays"), "ctlDays", errors, out var ctl);
        var atlOk = TryParseDays(FieldErrors.Property(body, "atlDays"), "atlDays", errors, out var atl);
        if (errors.Any || !ctlOk || !atlOk)
        {
            return ApiProblems.Validation(errors.Items);
        }

        return TypedResults.Ok(await service.PutLoadSettingsAsync(userId, ctl, atl, ct));
    }

    /// <summary>Intero da 1 a <see cref="Fitness.MaxConstantDays"/>: 0 e' rifiutato (EF lo sostituirebbe col predefinito della colonna).</summary>
    private static bool TryParseDays(JsonElement? element, string field, FieldErrors errors, out int days)
    {
        days = 0;
        if (element is not { } value || value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            errors.Add(field, ApiErrorCodes.Required);
            return false;
        }

        if (value.ValueKind != JsonValueKind.Number)
        {
            errors.Add(field, ApiErrorCodes.InvalidType);
            return false;
        }

        if (!value.TryGetDouble(out var number) || !double.IsFinite(number))
        {
            errors.Add(field, ApiErrorCodes.NotFinite);
            return false;
        }

        if (number != Math.Floor(number))
        {
            errors.Add(field, ApiErrorCodes.InvalidType);
            return false;
        }

        if (number < 1 || number > Fitness.MaxConstantDays)
        {
            errors.Add(field, ApiErrorCodes.OutOfRange);
            return false;
        }

        days = (int)number;
        return true;
    }
}
