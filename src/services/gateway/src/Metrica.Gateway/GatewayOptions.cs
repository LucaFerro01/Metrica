using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Configuration;

namespace Metrica.Gateway;

/// <summary>
/// Opzioni del gateway (sezione <c>Gateway</c>), validate all'avvio: una chiave sconosciuta (un refuso), un valore non numerico
/// o fuori intervallo fanno fallire l'avvio con un messaggio che nomina la chiave, mai ignorati in silenzio.
/// </summary>
public sealed class GatewayOptions
{
    public const string SectionName = "Gateway";

    private const long MiB = 1024 * 1024;

    /// <summary>
    /// Valore predefinito di <see cref="MaxRequestBodyBytes"/>: <c>Upload:MaxBytes</c> di ingestion (32 MiB) piu' 1 MiB di
    /// overhead multipart (intestazioni delle parti e boundary), cosi' un file al limite del servizio passa dal gateway.
    /// </summary>
    public const long DefaultMaxRequestBodyBytes = 32 * MiB + 1 * MiB;

    /// <summary>Massimo accettato per <see cref="MaxRequestBodyBytes"/>: il tetto di <c>Upload:MaxBytes</c> di ingestion (64 MiB) piu' 1 MiB.</summary>
    public const long MaxRequestBodyBytesCeiling = 64 * MiB + 1 * MiB;

    /// <summary>
    /// Dimensione massima del corpo di una richiesta in byte (chiave <c>Gateway:MaxRequestBodyBytes</c>). Vale per tutte le
    /// rotte; oltre il limite il gateway risponde 413 senza che il backend riceva la richiesta intera.
    /// </summary>
    public long MaxRequestBodyBytes { get; set; } = DefaultMaxRequestBodyBytes;

    /// <summary>Limiti della rotta pubblica del webhook di Strava (sezione <c>Gateway:Webhook</c>, DEC-003).</summary>
    public WebhookOptions Webhook { get; set; } = new();

    /// <summary>File della mappa serviti sotto <c>/api/maps</c> (sezione <c>Gateway:Maps</c>, DEC-007).</summary>
    public MapsOptions Maps { get; set; } = new();

    /// <summary>
    /// Indirizzi IP (non reti ne' nomi) dei proxy di cui ci si fida per <c>X-Forwarded-For</c> e <c>X-Forwarded-Proto</c>
    /// (chiave <c>Gateway:TrustedProxies</c>, DEC-016). Assente o vuoto: nessuno.
    /// </summary>
    public string[]? TrustedProxies { get; set; }

    /// <summary>Messaggio di errore della validazione di <see cref="TrustedProxies"/>: nomina la chiave, mai il valore.</summary>
    public static string TrustedProxiesValidationMessage =>
        $"'{SectionName}:{nameof(TrustedProxies)}' deve essere un elenco di soli indirizzi IP (niente reti, porte o nomi).";

    /// <summary>I proxy configurati, come indirizzi.</summary>
    /// <exception cref="FormatException">Una voce non e' un indirizzo IP (il messaggio non riporta il valore).</exception>
    public IReadOnlyList<IPAddress> ResolveTrustedProxies() =>
        [.. (TrustedProxies ?? []).Select(entry =>
            TryParseProxy(entry, out var address) ? address : throw new FormatException(TrustedProxiesValidationMessage))];

    /// <summary>Rifiuta <c>Gateway:TrustedProxies</c> scritta come valore singolo invece che come elenco.</summary>
    public static void RequireTrustedProxiesAsList(IConfiguration configuration)
    {
        if (!string.IsNullOrEmpty(configuration[$"{SectionName}:{nameof(TrustedProxies)}"]))
        {
            throw new InvalidOperationException(TrustedProxiesValidationMessage);
        }
    }

    public bool AreTrustedProxiesValid() => (TrustedProxies ?? []).All(entry => TryParseProxy(entry, out _));

    // IPAddress.TryParse accetta anche "[::1]:443" (scartando la porta) e, per IPv4, forme abbreviate o ottali ("10.1",
    // "010.0.0.1") che indicano un indirizzo diverso da quello che si legge: si rifiutano.
    private static bool TryParseProxy(string entry, [NotNullWhen(true)] out IPAddress? address)
    {
        address = null;
        return !entry.Contains('[', StringComparison.Ordinal)
            && IPAddress.TryParse(entry, out address)
            && (address.AddressFamily != AddressFamily.InterNetwork || address.ToString() == entry);
    }

    public bool IsValid() => MaxRequestBodyBytes is >= 1 and <= MaxRequestBodyBytesCeiling && Webhook is { } webhook && webhook.IsValid()
        && Maps is { } maps && maps.IsValid();

    /// <summary>Messaggio di errore della validazione all'avvio.</summary>
    public static string ValidationMessage =>
        $"'{SectionName}:{nameof(MaxRequestBodyBytes)}' deve essere un intero tra 1 e {MaxRequestBodyBytesCeiling}; {WebhookOptions.ValidationMessage}; {MapsOptions.ValidationMessage}";
}

/// <summary>
/// Limiti propri della rotta pubblica <c>/webhooks/strava/*</c> (sezione <c>Gateway:Webhook</c>): la rotta e' anonima, quindi il corpo
/// e la frequenza sono ridotti rispetto al resto del gateway. Il bind rifiuta le chiavi sconosciute.
/// </summary>
public sealed class WebhookOptions
{
    public const string SectionName = "Webhook";

    /// <summary>Valore predefinito di <see cref="MaxBodyBytes"/>: 64 KiB (un evento di Strava e' un JSON di poche centinaia di byte).</summary>
    public const long DefaultMaxBodyBytes = 64 * 1024;

    /// <summary>Massimo accettato per <see cref="MaxBodyBytes"/>: 1 MiB.</summary>
    public const long MaxBodyBytesCeiling = 1024 * 1024;

    public const int DefaultPermitPerMinute = 300;

    /// <summary>Massimo accettato per <see cref="PermitPerMinute"/>.</summary>
    public const int PermitPerMinuteCeiling = 100_000;

    /// <summary>Dimensione massima del corpo di una richiesta al webhook (chiave <c>Gateway:Webhook:MaxBodyBytes</c>): oltre, 413.</summary>
    public long MaxBodyBytes { get; set; } = DefaultMaxBodyBytes;

    /// <summary>
    /// Richieste al minuto per indirizzo del client (chiave <c>Gateway:Webhook:PermitPerMinute</c>): oltre, 429. LIMITE NOTO: dietro un
    /// tunnel l'indirizzo remoto e' quasi sempre loopback, quindi la partizione e' di fatto globale e un flood puo' togliere
    /// permessi anche a Strava.
    /// </summary>
    public int PermitPerMinute { get; set; } = DefaultPermitPerMinute;

    public bool IsValid() => MaxBodyBytes is >= 1 and <= MaxBodyBytesCeiling && PermitPerMinute is >= 1 and <= PermitPerMinuteCeiling;

    public static string ValidationMessage =>
        $"'{GatewayOptions.SectionName}:{SectionName}:{nameof(MaxBodyBytes)}' deve essere un intero tra 1 e {MaxBodyBytesCeiling} e "
        + $"'{GatewayOptions.SectionName}:{SectionName}:{nameof(PermitPerMinute)}' un intero tra 1 e {PermitPerMinuteCeiling}.";
}
