using Metrica.Ingestion.Strava;

namespace Metrica.Ingestion.Jobs;

/// <summary>
/// Opzioni di Strava (sezione <c>Strava</c>), validate all'avvio come <see cref="SyncOptions"/>: chiavi sconosciute rifiutate.
/// Limitatore di richieste (T07) e indirizzo dell'API (T08); i task successivi aggiungono le loro chiavi all'elenco ammesso.
/// </summary>
public sealed class StravaOptions
{
    public const string SectionName = "Strava";

    public const int DefaultPer15Minutes = 100;
    public const int DefaultPerDay = 1_000;
    public const int MaxLimit = 1_000_000;
    public const string DefaultApiBaseUrl = "https://www.strava.com/api/v3";

    /// <summary>Valori di ripiego del limitatore (<c>Strava:RateLimit</c>) finche' Strava non dichiara i suoi nelle intestazioni.</summary>
    public StravaRateLimitOptions RateLimit { get; set; } = new();

    /// <summary>Indirizzo base dell'API di Strava (<c>Strava:ApiBaseUrl</c>): https, oppure http solo su loopback (prove con il finto Strava).</summary>
    public string ApiBaseUrl { get; set; } = DefaultApiBaseUrl;

    /// <summary>Webhook (<c>Strava:Webhook:*</c>, T12): segreto del percorso, token di verifica, id della sottoscrizione. Assente: webhook spento (404).</summary>
    public StravaWebhookOptions Webhook { get; set; } = new();
}

/// <summary>Valori di ripiego dei limiti di richieste (DEC-008: da verificare con l'app reale).</summary>
public sealed class StravaRateLimitOptions
{
    /// <summary>Richieste ogni 15 minuti (<c>Strava:RateLimit:Per15Minutes</c>, da 1 a 1.000.000, predefinito 100).</summary>
    public int Per15Minutes { get; set; } = StravaOptions.DefaultPer15Minutes;

    /// <summary>Richieste al giorno (<c>Strava:RateLimit:PerDay</c>, da 1 a 1.000.000, predefinito 1.000).</summary>
    public int PerDay { get; set; } = StravaOptions.DefaultPerDay;
}
