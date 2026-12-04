using Microsoft.Extensions.Options;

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
/// Validazione di <c>Strava:*</c>: chiavi sconosciute e valori fuori intervallo (REQ-012). T12 aggiunge qui le sue chiavi
/// <c>Strava:*</c> (webhook) a <c>AllowedKeys</c> e aggiorna il test <c>UnknownKeys_AreRejectedAtStartup</c>: senza, l'host
/// rifiuta all'avvio la configurazione che le usa. T08 ha aggiunto <c>ApiBaseUrl</c>: https, oppure http solo su loopback (il finto Strava
/// dei test), senza credenziali, query o frammento.
/// </summary>
internal sealed class StravaOptionsValidator(IConfiguration configuration) : IValidateOptions<StravaOptions>
{
    private static readonly string[] AllowedKeys = ["ApiBaseUrl", "RateLimit", "RateLimit:Per15Minutes", "RateLimit:PerDay"];

    public ValidateOptionsResult Validate(string? name, StravaOptions options)
    {
        var errors = ConfigurationKeyCheck.Unknown(configuration.GetSection(StravaOptions.SectionName), AllowedKeys)
            .Select(key => $"Chiave di configurazione sconosciuta '{key}': ammesse {string.Join(", ", AllowedKeys.Where(k => k != "RateLimit"))}.")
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

        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }

    private static void Range(List<string> errors, string key, int value)
    {
        if (value is < 1 or > StravaOptions.MaxLimit)
        {
            errors.Add($"'{StravaOptions.SectionName}:{key}' deve essere un intero tra 1 e {StravaOptions.MaxLimit}.");
        }
    }
}
