using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Options;
using Metrica.Ingestion.Jobs;

namespace Metrica.Ingestion.Strava;

/// <summary>
/// Webhook pubblico di Strava (T12; REQ-006..008, REQ-026, REQ-027; DEC-003, DEC-012): <c>GET /webhooks/strava/{segreto}</c> (sfida di verifica) e
/// <c>POST /webhooks/strava/{segreto}</c> (evento). Il gateway inoltra il percorso INTATTO (senza sessione, credenziali scartate, nessun CSRF, con i suoi limiti).
/// </summary>
/// <remarks>
/// <para><b>Difese.</b> Il webhook e' attivo solo con <c>Strava:Webhook</c> completo (<see cref="StravaWebhookOptions.IsActive"/>): altrimenti ogni richiesta e'
/// un 404. Il segreto del percorso e il token di verifica si confrontano a tempo costante (hash SHA-256 di entrambi, poi
/// <see cref="CryptographicOperations.FixedTimeEquals"/>: nessuna scorciatoia sulla lunghezza) e tutti i controlli si eseguono sempre; ogni rifiuto di
/// GET e di segreto e' lo STESSO 404 vuoto, senza distinguere i motivi. Il corpo del POST non e' fidato: limite di dimensione (<see cref="MaxBodyBytes"/>, letto
/// a blocchi e imposto anche a Kestrel), JSON con profondita' limitata, campi attesi con tipo e intervallo, <c>subscription_id</c> uguale a quello configurato.
/// Un corpo non valido o di un'altra sottoscrizione e' un 400 senza effetti; dal corpo si tengono solo gli identificativi (e il solo fatto
/// <c>authorized=false</c>), mai i titoli o gli altri campi di <c>updates</c>.</para>
/// <para><b>Niente log.</b> Nessuna riga riporta percorso, query o corpo: il segreto sta nel percorso (Hosting.Diagnostics e' a None e <c>TelemetryRedaction</c> maschera
/// gli span in <c>ServiceDefaults</c>). Le rotte sono escluse dal documento OpenAPI.</para>
/// <para><b>Risposta.</b> <c>200</c> subito: il gestore usa solo il database (<see cref="WebhookIntake"/>), nessuna chiamata a <c>identity</c> o a Strava.</para>
/// </remarks>
internal static class StravaWebhookEndpoints
{
    public const string Route = "/webhooks/strava/{secret}";

    /// <summary>Un evento di Strava e' di poche centinaia di byte; il gateway ha 64 KiB, qui il limite e' piu' stretto.</summary>
    public const int MaxBodyBytes = 16 * 1024;

    private const int MaxChallengeLength = 256;

    private const int MaxJsonDepth = 8;

    private const long MaxEventTime = 32_503_680_000;   // anno 3000: oltre non e' un istante plausibile

    public static IEndpointRouteBuilder MapStravaWebhookEndpoints(this IEndpointRouteBuilder routes)
    {
        routes.MapGet(Route, Verify).AllowAnonymous().ExcludeFromDescription();
        routes.MapPost(Route, ReceiveAsync).AllowAnonymous().DisableAntiforgery().ExcludeFromDescription();
        return routes;
    }

    private static IResult Verify(string secret, HttpRequest request, IOptions<StravaOptions> options)
    {
        var webhook = options.Value.Webhook;
        if (!webhook.CanVerify)
        {
            return Results.NotFound();
        }

        var query = request.Query;
        var token = query["hub.verify_token"];
        var mode = query["hub.mode"];
        var challenge = query["hub.challenge"];

        // Tutti i controlli si eseguono sempre (operatore & senza corto circuito): nessuna differenza di tempo fra i motivi di rifiuto.
        var accepted = Matches(secret, webhook.PathSecret!);
        accepted &= Matches(token.Count == 1 ? token[0] : null, webhook.VerifyToken!);
        accepted &= mode.Count == 1 && string.Equals(mode[0], "subscribe", StringComparison.Ordinal);
        accepted &= challenge.Count == 1 && challenge[0] is { Length: > 0 and <= MaxChallengeLength };

        return accepted
            ? Results.Json(new Dictionary<string, string> { ["hub.challenge"] = challenge[0]! })
            : Results.NotFound();
    }

    private static async Task<IResult> ReceiveAsync(
        string secret, HttpContext http, WebhookIntake intake, IOptions<StravaOptions> options, CancellationToken cancellationToken)
    {
        var webhook = options.Value.Webhook;
        if (!webhook.IsActive || !Matches(secret, webhook.PathSecret!))
        {
            return Results.NotFound();
        }

        var request = http.Request;
        if (request.ContentLength > MaxBodyBytes)
        {
            http.Response.Headers.Connection = "close";   // il corpo non si legge: non si tiene aperta la connessione
            return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
        }

        if (http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
        {
            limit.MaxRequestBodySize = MaxBodyBytes;
        }

        byte[]? body;
        try
        {
            body = await ReadBoundedAsync(request.Body, cancellationToken);
        }
        catch (BadHttpRequestException)
        {
            body = null;   // Kestrel ha interrotto la lettura oltre il limite
        }

        if (body is null)
        {
            http.Response.Headers.Connection = "close";
            return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
        }

        if (!TryParse(body, out var notification, out var subscriptionId) || subscriptionId != webhook.ParsedSubscriptionId)
        {
            return Results.StatusCode(StatusCodes.Status400BadRequest);
        }

        await intake.AcceptAsync(notification, cancellationToken);   // nuovo o duplicato: sempre 200 (Strava ritenterebbe un errore)
        return Results.Ok();
    }

    /// <summary>Legge al massimo <see cref="MaxBodyBytes"/> byte; <c>null</c> se il corpo e' piu' grande.</summary>
    private static async Task<byte[]?> ReadBoundedAsync(Stream stream, CancellationToken cancellationToken)
    {
        var rented = ArrayPool<byte>.Shared.Rent(MaxBodyBytes + 1);
        try
        {
            var total = 0;
            while (true)
            {
                var read = await stream.ReadAsync(rented.AsMemory(total, MaxBodyBytes + 1 - total), cancellationToken);
                if (read == 0)
                {
                    return rented.AsSpan(0, total).ToArray();
                }

                total += read;
                if (total > MaxBodyBytes)
                {
                    return null;
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    /// <summary>Forma attesa: oggetto con <c>object_type</c>, <c>object_id</c>, <c>aspect_type</c>, <c>owner_id</c>, <c>subscription_id</c>, <c>event_time</c>; <c>updates</c> opzionale.</summary>
    private static bool TryParse(byte[] body, out WebhookNotification notification, out long subscriptionId)
    {
        notification = null!;
        subscriptionId = 0;
        try
        {
            using var document = JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = MaxJsonDepth });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !ReadText(root, "object_type", out var objectType, "activity", "athlete")
                || !ReadText(root, "aspect_type", out var aspectType, "create", "update", "delete")
                || !ReadId(root, "object_id", out var objectId)
                || !ReadId(root, "owner_id", out var ownerId)
                || !ReadId(root, "subscription_id", out subscriptionId)
                || !ReadId(root, "event_time", out var eventTime) || eventTime > MaxEventTime)
            {
                return false;
            }

            var deauthorized = false;
            if (root.TryGetProperty("updates", out var updates))
            {
                if (updates.ValueKind is not (JsonValueKind.Object or JsonValueKind.Null))
                {
                    return false;
                }

                deauthorized = objectType == "athlete" && aspectType == "update" && updates.ValueKind == JsonValueKind.Object
                    && updates.TryGetProperty("authorized", out var authorized)
                    && (authorized.ValueKind == JsonValueKind.False
                        || (authorized.ValueKind == JsonValueKind.String && string.Equals(authorized.GetString(), "false", StringComparison.OrdinalIgnoreCase)));
            }

            // Per `athlete` l'oggetto e' l'atleta stesso: un evento con id diversi non e' di Strava (riduce la superficie). Si valuta dopo il segreto: non e' un oracolo.
            if (objectType == "athlete" && objectId != ownerId)
            {
                return false;
            }

            notification = new WebhookNotification(objectType, objectId, aspectType, ownerId, eventTime, deauthorized);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool ReadText(JsonElement root, string name, out string value, params string[] allowed)
    {
        value = string.Empty;
        if (!root.TryGetProperty(name, out var element) || element.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        var text = element.GetString();
        if (text is null || !allowed.Contains(text, StringComparer.Ordinal))
        {
            return false;
        }

        value = text;
        return true;
    }

    private static bool ReadId(JsonElement root, string name, out long value)
    {
        value = 0;
        return root.TryGetProperty(name, out var element)
            && element.ValueKind == JsonValueKind.Number
            && element.TryGetInt64(out value)
            && value > 0;
    }

    /// <summary>Confronto a tempo costante: hash dei due valori (lunghezza fissa), poi <see cref="CryptographicOperations.FixedTimeEquals"/>.</summary>
    private static bool Matches(string? supplied, string expected)
    {
        Span<byte> a = stackalloc byte[SHA256.HashSizeInBytes];
        Span<byte> b = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(Encoding.UTF8.GetBytes(supplied ?? string.Empty), a);
        SHA256.HashData(Encoding.UTF8.GetBytes(expected), b);
        return CryptographicOperations.FixedTimeEquals(a, b) & supplied is not null;
    }
}
