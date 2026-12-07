using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;

namespace Metrica.Identity;

/// <summary>
/// Opzioni dell'accesso con Strava (sezione <c>Strava</c>, DEC-005, REQ-013). <c>ClientId</c> e <c>ClientSecret</c> vengono
/// solo dalla configurazione o dai segreti dello sviluppatore (<c>dotnet user-secrets</c>): se uno dei due manca la funzione
/// e' semplicemente non disponibile (<see cref="IsConfigured"/> falso) e NON e' un errore. Gli indirizzi di Strava hanno i
/// valori ufficiali come predefiniti e si sostituiscono solo per i test. Lo scope e' fisso (<see cref="RequestedScope"/>) e non
/// e' una chiave di configurazione: una chiave sconosciuta (anche <c>Strava:Scope</c>) e' rifiutata. I valori non validi fanno
/// fallire l'avvio con un messaggio che nomina la chiave: mai il valore, mai il secret.
/// </summary>
public sealed class StravaOptions
{
    public const string SectionName = "Strava";

    public const string DefaultAuthorizationEndpoint = "https://www.strava.com/oauth/authorize";

    public const string DefaultTokenEndpoint = "https://www.strava.com/oauth/token";

    /// <summary>Lo scope chiesto a Strava, come UNICA voce (Strava vuole i valori separati da virgola): non configurabile.</summary>
    public const string RequestedScope = "read,activity:read_all";

    /// <summary>Margine di rinnovo predefinito: un access token che scade entro 5 minuti si rinnova prima di consegnarlo.</summary>
    public const int DefaultTokenRefreshMarginSeconds = 300;

    /// <summary>Estremi ammessi per <see cref="TokenRefreshMarginSeconds"/> (0 = rinnovo solo a token scaduto; al massimo un'ora).</summary>
    public const int MinTokenRefreshMarginSeconds = 0;

    public const int MaxTokenRefreshMarginSeconds = 3600;

    /// <summary>Lunghezza massima di <c>ClientId</c> e <c>ClientSecret</c> (quelli veri sono molto piu' corti).</summary>
    public const int MaxCredentialLength = 256;

    /// <summary>Identificativo dell'applicazione registrata su Strava.</summary>
    public string? ClientId { get; set; }

    /// <summary>Segreto dell'applicazione: viaggia solo nel corpo della richiesta al token endpoint.</summary>
    public string? ClientSecret { get; set; }

    /// <summary>Indirizzo a cui si manda l'utente per il consenso.</summary>
    public string AuthorizationEndpoint { get; set; } = DefaultAuthorizationEndpoint;

    /// <summary>Indirizzo dello scambio del codice con i token.</summary>
    public string TokenEndpoint { get; set; } = DefaultTokenEndpoint;

    /// <summary>
    /// Se l'access token scade entro questi secondi, <see cref="StravaTokenService"/> lo rinnova prima di consegnarlo (REQ-002).
    /// </summary>
    public int TokenRefreshMarginSeconds { get; set; } = DefaultTokenRefreshMarginSeconds;

    /// <summary>L'accesso con Strava e' disponibile solo con <c>ClientId</c> e <c>ClientSecret</c> entrambi presenti.</summary>
    public bool IsConfigured => !string.IsNullOrWhiteSpace(ClientId) && !string.IsNullOrWhiteSpace(ClientSecret);

    /// <summary>Associa la sezione <c>Strava</c>, rifiutando le chiavi sconosciute; un indirizzo vuoto vale quello predefinito.</summary>
    public static void Bind(IConfiguration configuration, StravaOptions options)
    {
        try
        {
            configuration.GetSection(SectionName).Bind(options, binder => binder.ErrorOnUnknownConfiguration = true);
        }
        catch (InvalidOperationException ex)
        {
            throw new InvalidOperationException($"La configurazione '{SectionName}' non e' valida: {ex.Message}", ex);
        }

        if (string.IsNullOrWhiteSpace(options.AuthorizationEndpoint))
        {
            options.AuthorizationEndpoint = DefaultAuthorizationEndpoint;
        }

        if (string.IsNullOrWhiteSpace(options.TokenEndpoint))
        {
            options.TokenEndpoint = DefaultTokenEndpoint;
        }
    }

    /// <summary>
    /// Errori di validazione (vuoto se valide). Gli indirizzi devono essere URI assoluti https (http solo in Development, per
    /// il finto Strava dei test), senza credenziali ne' frammento; le credenziali, se presenti, di lunghezza ragionevole e
    /// senza caratteri di controllo. I messaggi nominano la chiave, mai il valore.
    /// </summary>
    public IReadOnlyList<string> Validate(bool development)
    {
        var errors = new List<string>();
        CheckEndpoint(errors, nameof(AuthorizationEndpoint), AuthorizationEndpoint, development);
        CheckEndpoint(errors, nameof(TokenEndpoint), TokenEndpoint, development);
        CheckCredential(errors, nameof(ClientId), ClientId);
        CheckCredential(errors, nameof(ClientSecret), ClientSecret);
        if (TokenRefreshMarginSeconds is < MinTokenRefreshMarginSeconds or > MaxTokenRefreshMarginSeconds)
        {
            errors.Add($"'{SectionName}:{nameof(TokenRefreshMarginSeconds)}' deve essere tra {MinTokenRefreshMarginSeconds} e {MaxTokenRefreshMarginSeconds}.");
        }

        return errors;
    }

    private static void CheckEndpoint(List<string> errors, string name, string value, bool development)
    {
        var valid = Uri.TryCreate(value, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttps || (development && uri.Scheme == Uri.UriSchemeHttp))
            && uri.Host.Length > 0
            && uri.UserInfo.Length == 0
            && uri.Fragment.Length == 0;
        if (!valid)
        {
            errors.Add($"'{SectionName}:{name}' deve essere un URI assoluto https"
                + (development ? " (o http)" : string.Empty) + ", senza credenziali ne' frammento.");
        }
    }

    private static void CheckCredential(List<string> errors, string name, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value) && (value.Length > MaxCredentialLength || value.Any(char.IsControl)))
        {
            errors.Add($"'{SectionName}:{name}' deve avere al massimo {MaxCredentialLength} caratteri e nessun carattere di controllo.");
        }
    }
}

/// <summary>Convalida all'avvio le <see cref="StravaOptions"/> (http ammesso solo in Development).</summary>
internal sealed class StravaOptionsValidator(IHostEnvironment environment) : IValidateOptions<StravaOptions>
{
    public ValidateOptionsResult Validate(string? name, StravaOptions options)
    {
        var errors = options.Validate(environment.IsDevelopment());
        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }
}
