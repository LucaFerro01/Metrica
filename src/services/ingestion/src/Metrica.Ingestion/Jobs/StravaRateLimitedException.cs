namespace Metrica.Ingestion.Jobs;

/// <summary>
/// Segnala al worker che i limiti di richieste di Strava sono esauriti (o che Strava ha risposto 429): il lavoro torna in coda
/// non prima di <see cref="ResetAt"/> SENZA consumare un tentativo. Il messaggio e' fisso: niente URL, intestazioni o corpi.
/// </summary>
public sealed class StravaRateLimitedException(DateTimeOffset resetAt)
    : Exception("Limite di richieste di Strava raggiunto: il lavoro riparte al reset.")
{
    /// <summary>Istante UTC a partire dal quale si puo' riprovare.</summary>
    public DateTimeOffset ResetAt { get; } = resetAt;
}
