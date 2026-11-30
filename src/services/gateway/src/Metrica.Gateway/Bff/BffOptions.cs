using Microsoft.Extensions.Configuration;

namespace Metrica.Gateway;

/// <summary>
/// Opzioni del BFF (sezione <c>Bff</c>, DEC-019), lette e convalidate all'avvio da <see cref="Load"/>: una chiave sconosciuta,
/// un valore non valido o la sezione mancante fanno fallire l'avvio con un messaggio che nomina la chiave, MAI il valore
/// (il client secret non compare mai in un messaggio o in un log).
/// </summary>
public sealed class BffOptions
{
    public const string SectionName = "Bff";

    public const int MaxAbsoluteDays = 365;
    public const int MaxRefreshLeadSeconds = 3600;
    public const int MaxSessionsCeiling = 1_000_000;
    public const int MaxRefreshRetrySeconds = 300;

    /// <summary>Origine pubblica del web (<c>Bff:PublicOrigin</c>, es. <c>http://localhost:5173</c>): fissa il <c>redirect_uri</c> (DEC-017).</summary>
    public string? PublicOrigin { get; set; }

    /// <summary>Client id registrato su identity (<c>Bff:ClientId</c>).</summary>
    public string? ClientId { get; set; }

    /// <summary>Secret del client riservato (<c>Bff:ClientSecret</c>). Mai nei log.</summary>
    public string? ClientSecret { get; set; }

    public SessionOptions Session { get; set; } = new();

    public sealed class SessionOptions
    {
        /// <summary>Scadenza assoluta della sessione in giorni (<c>Bff:Session:AbsoluteDays</c>, 1-365).</summary>
        public int AbsoluteDays { get; set; } = 14;

        /// <summary>Anticipo del rinnovo rispetto alla scadenza dell'access token (<c>Bff:Session:RefreshLeadSeconds</c>, 0-3600).</summary>
        public int RefreshLeadSeconds { get; set; } = 60;

        /// <summary>Numero massimo di sessioni in memoria (<c>Bff:Session:MaxSessions</c>); oltre si espellono le piu' vecchie.</summary>
        public int MaxSessions { get; set; } = 10_000;

        /// <summary>
        /// Dopo un rinnovo non riuscito per indisponibilita' di identity (rete, 5xx, 429...) non si ritenta per questi secondi
        /// (<c>Bff:Session:RefreshRetrySeconds</c>, 0-300, predefinito 5): N richieste non attendono N tentativi in serie.
        /// </summary>
        public int RefreshRetrySeconds { get; set; } = 5;
    }

    /// <summary>Percorso del ritorno dal provider (DEC-017: l'URI completo e' <see cref="PublicOrigin"/> + questo).</summary>
    public const string CallbackPath = "/api/bff/signin-oidc";

    /// <summary>URI di ritorno registrato su identity; mai ricavato dalla richiesta.</summary>
    public string RedirectUri => PublicOrigin!.TrimEnd('/') + CallbackPath;

    /// <summary>Legge e convalida la sezione; lancia <see cref="InvalidOperationException"/> con la chiave in errore.</summary>
    public static BffOptions Load(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        var section = configuration.GetSection(SectionName);
        if (!section.GetChildren().Any())
        {
            throw new InvalidOperationException($"La configurazione '{SectionName}' e obbligatoria (PublicOrigin, ClientId, ClientSecret, Session).");
        }

        BffOptions options;
        try
        {
            options = section.Get<BffOptions>(binder => binder.ErrorOnUnknownConfiguration = true) ?? new BffOptions();
        }
        catch (InvalidOperationException ex)
        {
            // Il messaggio del binder nomina la chiave sconosciuta o non convertibile, non il valore.
            throw new InvalidOperationException($"La configurazione '{SectionName}' non e valida: {ex.Message}", ex);
        }

        var errors = options.Validate();
        return errors.Count == 0
            ? options
            : throw new InvalidOperationException($"La configurazione '{SectionName}' non e valida: {string.Join(' ', errors)}");
    }

    /// <summary>Errori di validazione (vuoto se valide); nominano la chiave, mai il valore.</summary>
    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();

        if (!Uri.TryCreate(PublicOrigin, UriKind.Absolute, out var origin)
            || (origin.Scheme != Uri.UriSchemeHttp && origin.Scheme != Uri.UriSchemeHttps)
            || origin.AbsolutePath != "/"
            || !string.IsNullOrEmpty(origin.Query)
            || !string.IsNullOrEmpty(origin.Fragment)
            || !string.IsNullOrEmpty(origin.UserInfo))
        {
            errors.Add($"'{SectionName}:{nameof(PublicOrigin)}' deve essere un'origine http o https (schema e host, senza percorso).");
        }

        if (string.IsNullOrWhiteSpace(ClientId))
        {
            errors.Add($"'{SectionName}:{nameof(ClientId)}' e obbligatorio.");
        }

        if (string.IsNullOrEmpty(ClientSecret))
        {
            errors.Add($"'{SectionName}:{nameof(ClientSecret)}' e obbligatorio.");
        }

        if (Session.AbsoluteDays is < 1 or > MaxAbsoluteDays)
        {
            errors.Add($"'{SectionName}:Session:{nameof(SessionOptions.AbsoluteDays)}' deve essere un intero tra 1 e {MaxAbsoluteDays}.");
        }

        if (Session.RefreshLeadSeconds is < 0 or > MaxRefreshLeadSeconds)
        {
            errors.Add($"'{SectionName}:Session:{nameof(SessionOptions.RefreshLeadSeconds)}' deve essere un intero tra 0 e {MaxRefreshLeadSeconds}.");
        }

        if (Session.MaxSessions is < 1 or > MaxSessionsCeiling)
        {
            errors.Add($"'{SectionName}:Session:{nameof(SessionOptions.MaxSessions)}' deve essere un intero tra 1 e {MaxSessionsCeiling}.");
        }

        if (Session.RefreshRetrySeconds is < 0 or > MaxRefreshRetrySeconds)
        {
            errors.Add($"'{SectionName}:Session:{nameof(SessionOptions.RefreshRetrySeconds)}' deve essere un intero tra 0 e {MaxRefreshRetrySeconds}.");
        }

        return errors;
    }
}
