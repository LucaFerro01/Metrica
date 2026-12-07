using Microsoft.Extensions.Options;
using Metrica.Ingestion.Jobs;

namespace Metrica.Ingestion.Strava;

/// <summary>
/// Validazione di <c>Identity:*</c> (T08, REQ-027, DEC-001, DEC-022). Le chiavi sconosciute sono sempre rifiutate. Il resto e' PIGRO, perche' gli
/// host esistenti (con la sincronizzazione spenta, o accesa solo nei test in Development) non devono richiedere configurazione nuova:
/// <list type="bullet">
/// <item>se qualche valore <c>Identity:*</c> e' presente, la sezione deve essere completa e valida (in ogni ambiente);</item>
/// <item>fuori da Development, con <c>Sync:Enabled=true</c>, <c>Identity:InternalAddress</c> e <c>Identity:ClientSecret</c> sono obbligatori anche se la sezione manca;</item>
/// <item>in Development con la sincronizzazione accesa e nessun valore, l'avvio riesce e il client lancia <c>IdentityFailure.NotConfigured</c> al primo uso.</item>
/// </list>
/// Regole quando la sezione e' richiesta: indirizzo assoluto senza credenziali, query o frammento, https oppure (DEC-022) http solo su
/// loopback fuori da Development; segreto presente e, fuori da Development, di almeno <see cref="IdentityClientOptions.MinSecretLength"/>
/// caratteri e non <c>dev_only_*</c>. I messaggi nominano la chiave, MAI il valore.
/// </summary>
internal sealed class IdentityClientOptionsValidator(IConfiguration configuration, IHostEnvironment environment) : IValidateOptions<IdentityClientOptions>
{
    private static readonly string[] AllowedKeys = ["InternalAddress", "ClientId", "ClientSecret"];

    public ValidateOptionsResult Validate(string? name, IdentityClientOptions options)
    {
        var section = configuration.GetSection(IdentityClientOptions.SectionName);
        var errors = ConfigurationKeyCheck.Unknown(section, AllowedKeys)
            .Select(key => $"Chiave di configurazione sconosciuta '{key}': ammesse {string.Join(", ", AllowedKeys)}.")
            .ToList();

        var development = environment.IsDevelopment();
        var configured = HasValue(section);
        var syncOn = bool.TryParse(configuration[$"{SyncOptions.SectionName}:{nameof(SyncOptions.Enabled)}"], out var on) && on;
        if (configured || (syncOn && !development))
        {
            Address(errors, options.InternalAddress, development);
            Secret(errors, options.ClientSecret, development);
            if (string.IsNullOrWhiteSpace(options.ClientId))
            {
                errors.Add($"'{Key(nameof(options.ClientId))}' non puo' essere vuoto.");
            }
        }

        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }

    private static string Key(string name) => $"{IdentityClientOptions.SectionName}:{name}";

    private static bool HasValue(IConfigurationSection section) =>
        section.GetChildren().Any(child => !string.IsNullOrWhiteSpace(child.Value) || HasValue(child));

    private static void Address(List<string> errors, string? value, bool development)
    {
        var key = Key(nameof(IdentityClientOptions.InternalAddress));
        if (!Uri.TryCreate(value?.Trim(), UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
        {
            errors.Add($"'{key}' deve essere un URI assoluto http o https (l'indirizzo interno di identity, non quello del gateway).");
        }
        else if (uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0)
        {
            errors.Add($"'{key}' non puo' contenere credenziali, query o frammento.");
        }
        else if (!development && uri.Scheme == Uri.UriSchemeHttp && !uri.IsLoopback)
        {
            // DEC-022: http vale solo sulla stessa macchina (127.0.0.1, ::1, localhost), con X-Forwarded-Proto: https inviato dal client.
            errors.Add($"'{key}' fuori da Development deve essere https oppure http su loopback.");
        }
    }

    private static void Secret(List<string> errors, string? value, bool development)
    {
        var key = Key(nameof(IdentityClientOptions.ClientSecret));
        if (string.IsNullOrWhiteSpace(value))
        {
            errors.Add($"'{key}' manca (solo da user-secrets o variabili d'ambiente).");
        }
        else if (!development
                 && (value.Trim().Length < IdentityClientOptions.MinSecretLength
                     || value.TrimStart().StartsWith(IdentityClientOptions.DevelopmentSecretPrefix, StringComparison.OrdinalIgnoreCase)))
        {
            errors.Add($"'{key}' fuori da Development deve avere almeno {IdentityClientOptions.MinSecretLength} caratteri e non essere un valore dev_only_*.");
        }
    }
}
