namespace Metrica.Ingestion.Strava;

/// <summary>
/// Opzioni del client di <c>identity</c> (sezione <c>Identity</c>, strava-sync T08, DEC-001): indirizzo INTERNO di <c>identity</c> (mai
/// quello del gateway), client di servizio e suo segreto. Nessuna e' obbligatoria finche' la sincronizzazione e' spenta: vedi
/// <see cref="IdentityClientOptionsValidator"/>. <see cref="ClientSecret"/> sta solo in user-secrets o nell'ambiente (REQ-027), tranne
/// il valore <c>dev_only_*</c> di <c>appsettings.Development.json</c>; non finisce mai in un log, un errore o una traccia.
/// </summary>
public sealed class IdentityClientOptions
{
    public const string SectionName = "Identity";

    /// <summary>Identificativo del client di servizio registrato in <c>identity</c> (DEC-001).</summary>
    public const string DefaultClientId = "metrica-ingestion";

    /// <summary>Scope richiesto con <c>client_credentials</c>: l'unico che <c>identity</c> concede a questo client.</summary>
    public const string InternalScope = "identity-internal";

    /// <summary>Segreto minimo fuori da Development (come il segreto del client in <c>identity</c>).</summary>
    public const int MinSecretLength = 32;

    /// <summary>Prefisso dei segreti di sviluppo: vietato fuori da Development.</summary>
    public const string DevelopmentSecretPrefix = "dev_only_";

    /// <summary>Indirizzo interno di <c>identity</c> (<c>Identity:InternalAddress</c>, URI assoluto): il token si chiede a <c>&lt;indirizzo&gt;/connect/token</c>.</summary>
    public string? InternalAddress { get; set; }

    /// <summary><c>Identity:ClientId</c> (predefinito <c>metrica-ingestion</c>).</summary>
    public string ClientId { get; set; } = DefaultClientId;

    /// <summary><c>Identity:ClientSecret</c>: solo da user-secrets o ambiente.</summary>
    public string? ClientSecret { get; set; }
}
