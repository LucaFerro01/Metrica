namespace Metrica.Contracts;

/// <summary>
/// Audience dei token di accesso emessi da identity: ogni API accetta solo quella propria.
/// </summary>
public static class ApiAudiences
{
    /// <summary>Audience dell'API di ingestion.</summary>
    public const string Ingestion = "metrica-ingestion";

    /// <summary>Audience dell'API di activities.</summary>
    public const string Activities = "metrica-activities";

    /// <summary>Audience dell'API di analytics.</summary>
    public const string Analytics = "metrica-analytics";

    /// <summary>Audience dell'API di training-plan.</summary>
    public const string TrainingPlan = "metrica-training-plan";

    /// <summary>
    /// Audience degli endpoint INTERNI di identity (<c>/internal/*</c>): solo il token di servizio di <c>ingestion</c>
    /// (<c>client_credentials</c>, scope <c>identity-internal</c>) la porta; nessun token utente.
    /// </summary>
    public const string Identity = "metrica-identity";
}
