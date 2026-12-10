using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

namespace Metrica.Analytics;

/// <summary>
/// API del profilo fisiologico e delle proposte di soglia (REQ-006, REQ-007, REQ-008, REQ-023; dietro al gateway <c>/api/analytics</c>, percorsi
/// senza prefisso):
/// <list type="bullet">
/// <item><c>GET /profile?on=</c> (<c>GetProfile</c>), <c>PUT /profile/values</c> (<c>PutProfileValue</c>), <c>DELETE /profile/values/{id}</c> (<c>DeleteProfileValue</c>);</item>
/// <item><c>GET /profile/proposals</c> (<c>ListProposals</c>), <c>POST /profile/proposals/{id}/confirm</c> (<c>ConfirmProposal</c>), <c>POST /profile/proposals/{id}/reject</c> (<c>RejectProposal</c>).</item>
/// </list>
/// </summary>
/// <remarks>
/// <para><b>Identita'.</b> Ogni endpoint richiede l'autenticazione (audience <c>metrica-analytics</c>) e l'utente viene SOLO dal token. Un id di un
/// altro utente da' lo stesso 404 di un id inesistente. Nessun versionamento nel percorso (come gli altri servizi): la versione e' quella del
/// documento OpenAPI.</para>
/// <para><b>Errori.</b> <c>ProblemDetails</c> con <c>type</c> <c>urn:metrica:problem:*</c> stabile e <c>detail</c> fisso. Un corpo non valido e'
/// <c>invalid-body</c>; dati non validi sono <c>validation-failed</c> con un errore per campo (<c>errors[].field</c>, <c>errors[].type</c>). Mai
/// il valore ricevuto, ne' un valore del profilo, in un messaggio o in un log (REQ-009, REQ-026).</para>
/// </remarks>
public static class ProfileEndpoints
{
    public const string GetProfileOperation = "GetProfile";
    public const string PutValueOperation = "PutProfileValue";
    public const string DeleteValueOperation = "DeleteProfileValue";
    public const string ListProposalsOperation = "ListProposals";
    public const string ConfirmProposalOperation = "ConfirmProposal";
    public const string RejectProposalOperation = "RejectProposal";

    private const string Json = "application/json";

    public static IEndpointRouteBuilder MapProfileEndpoints(this IEndpointRouteBuilder routes)
    {
        routes.MapGet("/profile", GetProfileAsync)
            .RequireAuthorization()
            .WithName(GetProfileOperation)
            .WithTags("Profile")
            .WithSummary("Profilo fisiologico: valori in vigore, storico e proposte in attesa.")
            .WithDescription(
                "Per ogni tipo restituisce il valore in vigore alla data 'on' (oggi UTC se assente: l'ultimo con validFrom non successivo; prima del primo valore vale il primo) "
                + "e lo storico completo. Include le proposte di soglia in attesa di conferma.")
            .Produces<ProfileResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status401Unauthorized);

        routes.MapPut("/profile/values", PutValueAsync)
            .RequireAuthorization()
            .WithName(PutValueOperation)
            .WithTags("Profile")
            .WithSummary("Crea o sostituisce il valore di un tipo del profilo a una data.")
            .WithDescription(
                "Idempotente per (tipo, validFrom): la stessa richiesta ripetuta non cambia nulla. Ogni modifica, salvo l'altezza, richiede il ricalcolo dello storico interessato. "
                + "Valori numerici: hr_max e hr_rest in bpm, ftp in W, run_threshold_pace e css in m/s, weight in kg, height in cm; birth_date come data ISO e sex come male|female in stringa. "
                + "400: corpo non valido (invalid-body) o campi non validi con un errore per campo (validation-failed). "
                + "409: l'utente ha gia' 1000 valori di quel tipo e la data e' nuova (profile-value-limit).")
            .Accepts<ProfileValueRequest>(Json)
            .Produces<ProfileValueEntry>(StatusCodes.Status201Created)
            .Produces<ProfileValueEntry>(StatusCodes.Status200OK)
            .Produces<ValidationProblem>(StatusCodes.Status400BadRequest, "application/problem+json")
            .Produces(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status409Conflict);

        routes.MapDelete("/profile/values/{id:guid}", DeleteValueAsync)
            .RequireAuthorization()
            .WithName(DeleteValueOperation)
            .WithTags("Profile")
            .WithSummary("Cancella un valore del profilo.")
            .WithDescription(
                "La cancellazione richiede il ricalcolo dell'intervallo che il valore copriva (salvo l'altezza). 404 se il valore non esiste o non e' dell'utente; "
                + "409 se la cancellazione lascerebbe la FC a riposo non inferiore alla FC massima in vigore.")
            .Produces(StatusCodes.Status204NoContent)
            .Produces(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        routes.MapGet("/profile/proposals", ListProposalsAsync)
            .RequireAuthorization()
            .WithName(ListProposalsOperation)
            .WithTags("Profile")
            .WithSummary("Proposte di soglia dell'utente, con spiegazione e confidenza.")
            .WithDescription("Le proposte di ogni stato (pending, confirmed, rejected, superseded), dalla piu' recente, fino a 100. La spiegazione contiene solo codici e numeri.")
            .Produces<ProposalList>(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status401Unauthorized);

        routes.MapPost("/profile/proposals/{id:guid}/confirm", ConfirmAsync)
            .RequireAuthorization()
            .WithName(ConfirmProposalOperation)
            .WithTags("Profile")
            .WithSummary("Conferma una proposta: la soglia diventa un valore del profilo da oggi.")
            .WithDescription(
                "Crea (o sostituisce, se esiste gia' un valore a quella data) il valore del profilo con validFrom = oggi UTC e il valore proposto, richiede il ricalcolo e segna la proposta confermata, in un'unica operazione. "
                + "404 se la proposta non esiste o non e' dell'utente; 409 se non e' piu' in attesa (proposal-not-pending) o se il valore non e' applicabile (proposal-value-invalid).")
            .Produces<ProposalConfirmation>(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        routes.MapPost("/profile/proposals/{id:guid}/reject", RejectAsync)
            .RequireAuthorization()
            .WithName(RejectProposalOperation)
            .WithTags("Profile")
            .WithSummary("Rifiuta una proposta: non verra' riproposta per gli stessi dati.")
            .WithDescription("404 se la proposta non esiste o non e' dell'utente; 409 se non e' piu' in attesa.")
            .Produces<ProposalEntry>(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        return routes;
    }

    private static async Task<IResult> GetProfileAsync(
        ClaimsPrincipal user,
        [FromQuery(Name = "on")] string? onText,   // dichiarato per il documento OpenAPI; si legge da request per distinguere assente, vuoto e ripetuto
        HttpRequest request,
        [FromServices] ProfileService service,
        CancellationToken ct)
    {
        if (!ApiUser.TryGetUserId(user, out var userId))
        {
            return Results.Unauthorized();
        }

        if (!ApiUser.TryParseOn(request, service.Today, out var on))
        {
            return ApiProblems.InvalidQuery("on");
        }

        return TypedResults.Ok(await service.GetAsync(userId, on, ct));
    }

    private static async Task<IResult> PutValueAsync(
        ClaimsPrincipal user, HttpRequest request, [FromServices] ProfileService service, CancellationToken ct)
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
        errors.RejectUnknownProperties(body, "kind", "validFrom", "value");
        var today = service.Today;
        var kind = ParseKind(FieldErrors.Property(body, "kind"), errors);
        var validFromOk = ProfileLimits.TryParseValidFrom(FieldErrors.Property(body, "validFrom"), today, errors, out var validFrom);
        double? number = null;
        string? text = null;
        var valueElement = FieldErrors.Property(body, "value");
        var valueOk = kind is not null
            ? ProfileLimits.TryParseValue(kind, valueElement, today, errors, out number, out text)
            : RequireValuePresent(valueElement, errors);
        if (errors.Any || kind is null || !validFromOk || !valueOk)
        {
            return ApiProblems.Validation(errors.Items);
        }

        var (status, entry) = await service.PutValueAsync(userId, kind, validFrom, number, text, ct);
        return status switch
        {
            PutStatus.Created => Results.Json(entry, statusCode: StatusCodes.Status201Created),
            PutStatus.Inconsistent => ApiProblems.Validation([ApiProblems.Field("value", ApiErrorCodes.RestNotBelowMax)]),
            PutStatus.LimitReached => ApiProblems.ProfileValueLimit(),
            _ => TypedResults.Ok(entry),
        };
    }

    private static async Task<IResult> DeleteValueAsync(
        Guid id, ClaimsPrincipal user, [FromServices] ProfileService service, CancellationToken ct)
    {
        if (!ApiUser.TryGetUserId(user, out var userId))
        {
            return Results.Unauthorized();
        }

        return await service.DeleteValueAsync(userId, id, ct) switch
        {
            DeleteStatus.Deleted => Results.NoContent(),
            DeleteStatus.Inconsistent => ApiProblems.RestNotBelowMax(),
            _ => ApiProblems.ValueNotFound(),
        };
    }

    private static async Task<IResult> ListProposalsAsync(
        ClaimsPrincipal user, [FromServices] ProfileService service, CancellationToken ct)
    {
        if (!ApiUser.TryGetUserId(user, out var userId))
        {
            return Results.Unauthorized();
        }

        return TypedResults.Ok(await service.ListProposalsAsync(userId, ct));
    }

    private static async Task<IResult> ConfirmAsync(
        Guid id, ClaimsPrincipal user, [FromServices] ProfileService service, CancellationToken ct)
    {
        if (!ApiUser.TryGetUserId(user, out var userId))
        {
            return Results.Unauthorized();
        }

        var (status, result) = await service.ConfirmAsync(userId, id, ct);
        return status switch
        {
            ConfirmStatus.Confirmed => TypedResults.Ok(result),
            ConfirmStatus.NotPending => ApiProblems.ProposalNotPending(),
            ConfirmStatus.ValueInvalid => ApiProblems.ProposalValueInvalid(),
            ConfirmStatus.LimitReached => ApiProblems.ProfileValueLimit(),
            _ => ApiProblems.ProposalNotFound(),
        };
    }

    private static async Task<IResult> RejectAsync(
        Guid id, ClaimsPrincipal user, [FromServices] ProfileService service, CancellationToken ct)
    {
        if (!ApiUser.TryGetUserId(user, out var userId))
        {
            return Results.Unauthorized();
        }

        var (status, entry) = await service.RejectAsync(userId, id, ct);
        return status switch
        {
            RejectStatus.Rejected => TypedResults.Ok(entry),
            RejectStatus.NotPending => ApiProblems.ProposalNotPending(),
            _ => ApiProblems.ProposalNotFound(),
        };
    }

    /// <summary>Tipo del valore: stringa tra quelli noti; altrimenti un errore sul campo <c>kind</c> e <c>null</c>.</summary>
    private static string? ParseKind(JsonElement? element, FieldErrors errors)
    {
        if (element is not { } value || value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            errors.Add("kind", ApiErrorCodes.Required);
            return null;
        }

        if (value.ValueKind != JsonValueKind.String)
        {
            errors.Add("kind", ApiErrorCodes.InvalidType);
            return null;
        }

        var kind = value.GetString()!;
        if (!ProfileLimits.KindOrder.Contains(kind, StringComparer.Ordinal))
        {
            errors.Add("kind", ApiErrorCodes.UnknownKind);
            return null;
        }

        return kind;
    }

    /// <summary>Con un tipo non valido il valore non si puo' giudicare, ma la sua assenza si segnala comunque.</summary>
    private static bool RequireValuePresent(JsonElement? element, FieldErrors errors)
    {
        if (element is not { } value || value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            errors.Add("value", ApiErrorCodes.Required);
        }

        return false;
    }
}
