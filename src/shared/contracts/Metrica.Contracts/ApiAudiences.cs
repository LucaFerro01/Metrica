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
}
