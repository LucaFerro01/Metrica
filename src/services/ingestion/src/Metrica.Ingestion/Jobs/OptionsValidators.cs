using Microsoft.Extensions.Options;
using Metrica.Ingestion.Strava;

namespace Metrica.Ingestion.Jobs;

/// <summary>
/// Controllo delle chiavi di una sezione di configurazione: ogni chiave (a qualunque profondita') deve essere nell'elenco ammesso,
/// altrimenti l'avvio fallisce con un messaggio che nomina la chiave (mai il valore: le sezioni future potrebbero ospitare segreti).
/// </summary>
internal static class ConfigurationKeyCheck
{
    public static IEnumerable<string> Unknown(IConfigurationSection section, string[] allowedRelativePaths)
    {
        var allowed = new HashSet<string>(allowedRelativePaths, StringComparer.OrdinalIgnoreCase);
        return Walk(section, section.Path.Length + 1, allowed);
    }

    private static IEnumerable<string> Walk(IConfigurationSection node, int rootLength, HashSet<string> allowed)
    {
        foreach (var child in node.GetChildren())
        {
            if (!allowed.Contains(child.Path[rootLength..]))
            {
                yield return child.Path;
                continue;
            }

            foreach (var nested in Walk(child, rootLength, allowed))
            {
                yield return nested;
            }
        }
    }
}

/// <summary>
/// Validazione di <c>Sync:*</c>: chiavi sconosciute e valori fuori intervallo (REQ-012).
/// Chi aggiunge una chiave <c>Sync:*</c> deve aggiungerla a <c>AllowedKeys</c> e aggiornare il test <c>UnknownKeys_AreRejectedAtStartup</c>.
/// </summary>
internal sealed class SyncOptionsValidator(IConfiguration configuration) : IValidateOptions<SyncOptions>
{
    private static readonly string[] AllowedKeys =
        ["Enabled", "HistoryMonths", "PageSize", "MaxAttempts", "BackoffBaseSeconds", "BackoffMaxSeconds", "LeaseSeconds", "PollIntervalMs"];

    public ValidateOptionsResult Validate(string? name, SyncOptions options)
    {
        var errors = ConfigurationKeyCheck.Unknown(configuration.GetSection(SyncOptions.SectionName), AllowedKeys)
            .Select(key => $"Chiave di configurazione sconosciuta '{key}': ammesse {string.Join(", ", AllowedKeys)}.")
            .ToList();

        Range(errors, nameof(options.HistoryMonths), options.HistoryMonths, 1, SyncOptions.MaxHistoryMonths);
        Range(errors, nameof(options.PageSize), options.PageSize, 1, SyncOptions.MaxPageSize);
        Range(errors, nameof(options.MaxAttempts), options.MaxAttempts, 1, SyncOptions.MaxMaxAttempts);
        Range(errors, nameof(options.BackoffBaseSeconds), options.BackoffBaseSeconds, 1, SyncOptions.MaxBackoffSeconds);
        Range(errors, nameof(options.BackoffMaxSeconds), options.BackoffMaxSeconds, Math.Max(1, options.BackoffBaseSeconds), SyncOptions.MaxBackoffSeconds);
        Range(errors, nameof(options.LeaseSeconds), options.LeaseSeconds, SyncOptions.MinLeaseSeconds, SyncOptions.MaxLeaseSeconds);
        Range(errors, nameof(options.PollIntervalMs), options.PollIntervalMs, 10, SyncOptions.MaxPollIntervalMs);

        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }

    private static void Range(List<string> errors, string key, int value, int min, int max)
    {
        if (value < min || value > max)
        {
            errors.Add($"'{SyncOptions.SectionName}:{key}' deve essere un intero tra {min} e {max}.");
        }
    }
}

/// <summary>
/// Validazione di <c>Consumers:*</c> (T11, REQ-012): ammesse solo le sezioni <c>ConnectionLinked</c> e <c>ConnectionRevoked</c> con le chiavi
/// <c>MaxDeliver</c>, <c>AckWaitSeconds</c> e l'elenco <c>BackoffMilliseconds:0..9</c>; ogni altra chiave nomina se stessa nell'errore (mai il valore).
/// I valori fuori intervallo li rifiuta la stessa lettura che costruisce le opzioni dei consumatori. Vale anche con <c>Sync:Enabled=false</c>.
/// Chi aggiunge un consumatore aggiunge qui la sua sezione e aggiorna il test <c>UnknownKeys_AreRejectedAtStartup</c>.
/// </summary>
internal sealed class ConsumersOptionsValidator(IConfiguration configuration) : IValidateOptions<ConsumersOptions>
{
    private static readonly string[] AllowedKeys = BuildAllowedKeys();

    public ValidateOptionsResult Validate(string? name, ConsumersOptions options)
    {
        var errors = ConfigurationKeyCheck.Unknown(configuration.GetSection(ConnectionConsumerSettings.SectionRoot), AllowedKeys)
            .Select(key => $"Chiave di configurazione sconosciuta '{key}': ammesse le sezioni {string.Join(", ", ConnectionConsumerSettings.SectionNames)}, "
                + $"ciascuna con {ConnectionConsumerSettings.MaxDeliverKey}, {ConnectionConsumerSettings.AckWaitKey}, {ConnectionConsumerSettings.BackoffKey}:N.")
            .ToList();

        if (errors.Count == 0)
        {
            foreach (var create in new Func<IConfiguration, object>[] { ConnectionLinkedConsumer.CreateOptions, ConnectionRevokedConsumer.CreateOptions })
            {
                try
                {
                    create(configuration);
                }
                catch (InvalidOperationException ex)
                {
                    errors.Add(ex.Message);
                }
            }
        }

        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }

    private static string[] BuildAllowedKeys()
    {
        var keys = new List<string>();
        foreach (var section in ConnectionConsumerSettings.SectionNames)
        {
            keys.Add(section);
            keys.Add($"{section}:{ConnectionConsumerSettings.MaxDeliverKey}");
            keys.Add($"{section}:{ConnectionConsumerSettings.AckWaitKey}");
            keys.Add($"{section}:{ConnectionConsumerSettings.BackoffKey}");

            // Un indice in piu' dei passi ammessi: l'eccedenza la segnala la lettura delle opzioni con un messaggio proprio.
            for (var i = 0; i <= ConnectionConsumerSettings.MaxBackoffSteps; i++)
            {
                keys.Add($"{section}:{ConnectionConsumerSettings.BackoffKey}:{i}");
            }
        }

        return [.. keys];
    }
}

/// <summary>
/// Validazione di <c>Strava:*</c>: chiavi sconosciute e valori fuori intervallo (REQ-012). Chi aggiunge una chiave <c>Strava:*</c> la aggiunge a
/// <c>AllowedKeys</c> e aggiorna il test <c>UnknownKeys_AreRejectedAtStartup</c>. T08 ha aggiunto <c>ApiBaseUrl</c>: https, oppure http solo su loopback
/// (il finto Strava dei test), senza credenziali, query o frammento.
/// </summary>
/// <remarks>
/// <para><b>Webhook (T12, REQ-027, DEC-012).</b> <c>Strava:Webhook:{PathSecret, VerifyToken, SubscriptionId}</c>. Senza nessun valore il webhook e' spento e
/// l'avvio riesce in ogni ambiente. Con almeno un valore: <c>PathSecret</c> (se presente) di almeno 32 caratteri e solo caratteri non riservati degli URL
/// (<c>A-Z a-z 0-9 - _ . ~</c>), <c>SubscriptionId</c> (se presente) intero positivo; fuori da Development la configurazione deve essere COMPLETA e
/// <c>PathSecret</c> e <c>VerifyToken</c> non possono essere valori <c>dev_only_*</c>. In Development una configurazione parziale lascia il webhook spento.
/// I messaggi nominano la chiave, MAI il valore.</para>
/// </remarks>
internal sealed class StravaOptionsValidator(IConfiguration configuration, IHostEnvironment? environment = null) : IValidateOptions<StravaOptions>
{
    private static readonly string[] AllowedKeys =
    [
        "ApiBaseUrl", "RateLimit", "RateLimit:Per15Minutes", "RateLimit:PerDay",
        "Webhook", "Webhook:PathSecret", "Webhook:VerifyToken", "Webhook:SubscriptionId",
    ];

    private static readonly string[] SectionKeys = ["RateLimit", "Webhook"];

    public ValidateOptionsResult Validate(string? name, StravaOptions options)
    {
        var errors = ConfigurationKeyCheck.Unknown(configuration.GetSection(StravaOptions.SectionName), AllowedKeys)
            .Select(key => $"Chiave di configurazione sconosciuta '{key}': ammesse {string.Join(", ", AllowedKeys.Where(k => !SectionKeys.Contains(k)))}.")
            .ToList();

        if (!Uri.TryCreate(options.ApiBaseUrl?.Trim(), UriKind.Absolute, out var api)
            || !(api.Scheme == Uri.UriSchemeHttps || (api.Scheme == Uri.UriSchemeHttp && api.IsLoopback))
            || api.UserInfo.Length > 0
            || api.Query.Length > 0
            || api.Fragment.Length > 0)
        {
            errors.Add($"'{StravaOptions.SectionName}:{nameof(options.ApiBaseUrl)}' deve essere un URI assoluto https (http solo su loopback), senza credenziali, query o frammento.");
        }

        Range(errors, "RateLimit:Per15Minutes", options.RateLimit.Per15Minutes);
        Range(errors, "RateLimit:PerDay", options.RateLimit.PerDay);
        Webhook(errors, options.Webhook, environment?.IsDevelopment() ?? false);

        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }

    private static void Webhook(List<string> errors, StravaWebhookOptions webhook, bool development)
    {
        if (!webhook.AnyValue)
        {
            return;
        }

        var secretKey = $"{StravaWebhookOptions.SectionName}:{nameof(webhook.PathSecret)}";
        var tokenKey = $"{StravaWebhookOptions.SectionName}:{nameof(webhook.VerifyToken)}";
        var subscriptionKey = $"{StravaWebhookOptions.SectionName}:{nameof(webhook.SubscriptionId)}";

        if (!string.IsNullOrWhiteSpace(webhook.PathSecret))
        {
            var secret = webhook.PathSecret;
            if (secret.Length < StravaWebhookOptions.MinPathSecretLength)
            {
                errors.Add($"'{secretKey}' deve avere almeno {StravaWebhookOptions.MinPathSecretLength} caratteri.");
            }
            else if (!secret.All(IsUnreserved))
            {
                errors.Add($"'{secretKey}' puo' contenere solo lettere, cifre e i caratteri - _ . ~ (finisce in un percorso).");
            }

            if (!development && secret.StartsWith(StravaWebhookOptions.DevelopmentPrefix, StringComparison.OrdinalIgnoreCase))
            {
                errors.Add($"'{secretKey}' fuori da Development non puo' essere un valore dev_only_*.");
            }
        }

        if (!string.IsNullOrWhiteSpace(webhook.VerifyToken)
            && !development
            && webhook.VerifyToken.TrimStart().StartsWith(StravaWebhookOptions.DevelopmentPrefix, StringComparison.OrdinalIgnoreCase))
        {
            errors.Add($"'{tokenKey}' fuori da Development non puo' essere un valore dev_only_*.");
        }

        if (!string.IsNullOrWhiteSpace(webhook.SubscriptionId) && webhook.ParsedSubscriptionId is null)
        {
            errors.Add($"'{subscriptionKey}' deve essere un intero positivo (l'id assegnato da Strava alla sottoscrizione).");
        }

        if (!development)
        {
            foreach (var (key, value) in new[] { (secretKey, webhook.PathSecret), (tokenKey, webhook.VerifyToken), (subscriptionKey, webhook.SubscriptionId) })
            {
                if (string.IsNullOrWhiteSpace(value))
                {
                    errors.Add($"'{key}' manca: il webhook e' abilitato e fuori da Development la configurazione deve essere completa (solo da user-secrets o variabili d'ambiente).");
                }
            }
        }
    }

    private static bool IsUnreserved(char c) => c is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9') or '-' or '_' or '.' or '~';

    private static void Range(List<string> errors, string key, int value)
    {
        if (value is < 1 or > StravaOptions.MaxLimit)
        {
            errors.Add($"'{StravaOptions.SectionName}:{key}' deve essere un intero tra 1 e {StravaOptions.MaxLimit}.");
        }
    }
}
