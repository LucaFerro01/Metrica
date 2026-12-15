namespace Metrica.TrainingPlan;

/// <summary>TSS svolto di un'attivita' e metodo con cui <c>analytics</c> l'ha calcolato.</summary>
internal sealed record ActivityLoad(double Tss, string Method);

/// <summary>
/// Un periodo settimanale (lunedi'-domenica UTC) di <c>GET /summaries</c>: <see cref="Start"/> e <see cref="End"/> sono i confini di calendario
/// (possono uscire dall'intervallo chiesto) e i totali riguardano solo le attivita' dell'intervallo chiesto.
/// </summary>
internal sealed record WeeklySummary(DateOnly Start, DateOnly End, double Tss, double DistanceMeters, double MovingSeconds, int ActivityCount);

/// <summary>
/// Le letture da <c>analytics</c> con il token dell'utente della richiesta in corso (DEC-001). Nessun metodo lancia per problemi di HTTP,
/// rete o JSON: restituiscono <see cref="AnalyticsResult{T}.Unavailable"/> con un codice stabile. Solo l'annullamento del chiamante propaga.
/// Interfaccia piccola, sostituibile nei test degli handler.
/// </summary>
internal interface IAnalyticsGateway
{
    /// <summary>Soglie in vigore (<c>GET /profile</c>), nelle unita' del <c>Core</c>.</summary>
    Task<AnalyticsResult<Metrica.TrainingPlan.Core.AthleteThresholds>> GetThresholdsAsync(CancellationToken ct);

    /// <summary>Zone dell'atleta (<c>GET /zones</c>).</summary>
    Task<AnalyticsResult<Metrica.TrainingPlan.Core.AthleteZones>> GetZonesAsync(CancellationToken ct);

    /// <summary>TSS svolto delle attivita' (<c>GET /activities/load</c>, a blocchi di 100): le attivita' sconosciute o non ancora calcolate mancano dal risultato. Elenco vuoto = nessuna chiamata.</summary>
    Task<AnalyticsResult<IReadOnlyDictionary<Guid, ActivityLoad>>> GetActivityLoadAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct);

    /// <summary>
    /// Riepiloghi settimanali (<c>GET /summaries?period=week</c>). <paramref name="to"/> oltre oggi (UTC) e' ridotto a oggi (analytics rifiuta il futuro,
    /// DEC-015); se <paramref name="from"/> e' dopo <paramref name="to"/> il risultato e' vuoto, senza chiamata. Oltre 1830 giorni: <c>bad-request</c> senza chiamata.
    /// </summary>
    Task<AnalyticsResult<IReadOnlyList<WeeklySummary>>> GetWeeklySummariesAsync(DateOnly from, DateOnly to, CancellationToken ct);
}
