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
