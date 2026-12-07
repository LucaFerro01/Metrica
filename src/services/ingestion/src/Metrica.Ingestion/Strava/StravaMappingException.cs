namespace Metrica.Ingestion.Strava;

/// <summary>
/// L'attivita' di Strava non si puo' tradurre nel modello comune (manca un dato indispensabile, per esempio la data di inizio).
/// Il messaggio e' fisso: mai valori, nomi o coordinate dell'attivita' (REQ-026). Per il worker e' un tentativo fallito.
/// </summary>
public sealed class StravaMappingException(string reason)
    : Exception("Attivita' di Strava non traducibile: " + reason + ".")
{
    public string Reason { get; } = reason;
}
