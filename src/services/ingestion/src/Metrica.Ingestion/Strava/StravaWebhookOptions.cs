namespace Metrica.Ingestion.Strava;

/// <summary>
/// Opzioni del webhook di Strava (<c>Strava:Webhook</c>, T12, DEC-012): segreto nel percorso, token di verifica e id della sottoscrizione.
/// Solo da user-secrets o variabili d'ambiente (REQ-027). Il webhook e' attivo solo se TUTTI e tre i valori sono presenti e validi;
/// altrimenti le rotte rispondono 404 e il resto del servizio funziona come prima.
/// </summary>
public sealed class StravaWebhookOptions
{
    public const string SectionName = "Strava:Webhook";

    /// <summary>Lunghezza minima del segreto del percorso.</summary>
    public const int MinPathSecretLength = 32;

    /// <summary>Prefisso dei valori di sviluppo, vietati fuori da Development.</summary>
    public const string DevelopmentPrefix = "dev_only_";

    /// <summary>Segreto che sta nel percorso (<c>/webhooks/strava/{segreto}</c>): solo caratteri non riservati degli URL.</summary>
    public string? PathSecret { get; set; }

    /// <summary>Token che Strava rimanda nella sfida GET (<c>hub.verify_token</c>).</summary>
    public string? VerifyToken { get; set; }

    /// <summary>Id della sottoscrizione assegnato da Strava (testo: si valida nel validatore senza mai riportare il valore).</summary>
    public string? SubscriptionId { get; set; }

    /// <summary>Almeno un valore presente: il webhook e' «abilitato» e la configurazione deve essere completa fuori da Development.</summary>
    public bool AnyValue =>
        !string.IsNullOrWhiteSpace(PathSecret) || !string.IsNullOrWhiteSpace(VerifyToken) || !string.IsNullOrWhiteSpace(SubscriptionId);

    /// <summary>Id della sottoscrizione come numero, se presente e valido.</summary>
    public long? ParsedSubscriptionId =>
        long.TryParse(SubscriptionId?.Trim(), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var id) && id > 0 ? id : null;

    /// <summary>Webhook attivo: i tre valori ci sono e sono validi (la validazione all'avvio rifiuta i valori malformati).</summary>
    public bool IsActive =>
        !string.IsNullOrWhiteSpace(PathSecret) && !string.IsNullOrWhiteSpace(VerifyToken) && ParsedSubscriptionId is not null;

    /// <summary>
    /// La sfida GET di Strava arriva PRIMA che la sottoscrizione esista (l'id nasce dopo): basta il segreto del percorso con il token di verifica.
    /// Gli eventi (POST) restano accettati solo con <see cref="IsActive"/>.
    /// </summary>
    public bool CanVerify => !string.IsNullOrWhiteSpace(PathSecret) && !string.IsNullOrWhiteSpace(VerifyToken);

    /// <summary>I segreti non finiscono mai in un testo di diagnostica (log, messaggi, <c>ToString</c>).</summary>
    public override string ToString() => nameof(StravaWebhookOptions);
}
