using System.Net;
using Microsoft.Extensions.Configuration;

namespace Metrica.ServiceDefaults;

/// <summary>
/// Opzioni di validazione dei token (sezione <c>Auth</c>, DEC-006), lette e convalidate all'avvio da
/// <see cref="Load"/>: una chiave sconosciuta (un refuso), un valore non valido o fuori intervallo fanno fallire l'avvio con
/// un messaggio che nomina la chiave, mai ignorati in silenzio.
/// </summary>
public sealed class AuthOptions
{
    public const string SectionName = "Auth";

    public const int DefaultClockSkewSeconds = 30;
    public const int MaxClockSkewSeconds = 120;

    /// <summary>Issuer atteso nei token (<c>Auth:Issuer</c>): URL pubblico di <c>identity</c>, URI assoluto.</summary>
    public string? Issuer { get; set; }

    /// <summary>
    /// Indirizzo interno da cui leggere le chiavi pubbliche (<c>Auth:BackchannelAddress</c>, URI assoluto); le chiavi sono in
    /// <c>&lt;indirizzo&gt;/.well-known/jwks</c>. Fuori da Development (DEC-020) deve essere https oppure di loopback
    /// (127.0.0.1, ::1, localhost); in Development e' ammesso anche http. Puo' contenere credenziali: mai nei log.
    /// </summary>
    public string? BackchannelAddress { get; set; }

    /// <summary>Tolleranza sull'orologio per scadenza e inizio di validita' (<c>Auth:ClockSkewSeconds</c>, 0-120, predefinito 30).</summary>
    public int ClockSkewSeconds { get; set; } = DefaultClockSkewSeconds;

    /// <summary>
    /// Legge la sezione <c>Auth</c>. Restituisce <c>null</c> se la sezione non c'e' (o ha solo valori vuoti); se c'e' deve
    /// essere valida e completa, altrimenti lancia <see cref="InvalidOperationException"/> con la chiave in errore.
    /// <paramref name="development"/> allenta solo la politica sul trasporto di <see cref="BackchannelAddress"/> (DEC-020).
    /// </summary>
    public static AuthOptions? Load(IConfiguration configuration, bool development = false)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        var section = configuration.GetSection(SectionName);
        if (section.GetChildren().All(child => string.IsNullOrEmpty(child.Value) && !child.GetChildren().Any()))
        {
            return null;
        }

        AuthOptions options;
        try
        {
            options = section.Get<AuthOptions>(binder => binder.ErrorOnUnknownConfiguration = true) ?? new AuthOptions();
        }
        catch (InvalidOperationException ex)
        {
            // Il messaggio del binder nomina la chiave sconosciuta o non convertibile, non il valore.
            throw new InvalidOperationException($"La configurazione '{SectionName}' non e valida: {ex.Message}", ex);
        }

        var errors = options.Validate(development);
        return errors.Count == 0
            ? options
            : throw new InvalidOperationException($"La configurazione '{SectionName}' non e valida: {string.Join(' ', errors)}");
    }

    /// <summary>Elenco degli errori di validazione (vuoto se le opzioni sono valide); i messaggi nominano la chiave, mai il valore.</summary>
    public IReadOnlyList<string> Validate(bool development = false)
    {
        var errors = new List<string>();

        if (!Uri.TryCreate(Issuer, UriKind.Absolute, out _))
        {
            errors.Add($"'{SectionName}:{nameof(Issuer)}' deve essere un URI assoluto.");
        }

        if (!Uri.TryCreate(BackchannelAddress, UriKind.Absolute, out var backchannel)
            || (backchannel.Scheme != Uri.UriSchemeHttp && backchannel.Scheme != Uri.UriSchemeHttps))
        {
            errors.Add($"'{SectionName}:{nameof(BackchannelAddress)}' deve essere un URI assoluto http o https.");
        }
        else if (!development && backchannel.Scheme == Uri.UriSchemeHttp && !IsLoopback(backchannel))
        {
            // DEC-020: chi altera il canale delle chiavi puo' firmare token propri; http vale solo sulla stessa macchina.
            errors.Add(
                $"'{SectionName}:{nameof(BackchannelAddress)}' deve essere https oppure un indirizzo di loopback " +
                "(127.0.0.1, ::1, localhost) fuori da Development.");
        }

        if (ClockSkewSeconds is < 0 or > MaxClockSkewSeconds)
        {
            errors.Add($"'{SectionName}:{nameof(ClockSkewSeconds)}' deve essere un intero tra 0 e {MaxClockSkewSeconds}.");
        }

        return errors;
    }

    private static bool IsLoopback(Uri uri) =>
        string.Equals(uri.DnsSafeHost, "localhost", StringComparison.OrdinalIgnoreCase)
        || (IPAddress.TryParse(uri.DnsSafeHost, out var address) && IPAddress.IsLoopback(address));
}
