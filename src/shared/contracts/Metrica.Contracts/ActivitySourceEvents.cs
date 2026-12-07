namespace Metrica.Contracts;

/// <summary>
/// Evento "ActivityDeleted" (versione 1): l'attivita' e' stata cancellata nella sorgente.
/// L'istante di cancellazione e' <c>EventEnvelope.OccurredAt</c>.
/// </summary>
/// <param name="Source">Origine dell'attivita' (ad esempio "strava").</param>
/// <param name="ExternalId">Identificatore dell'attivita' nella sorgente.</param>
public sealed record ActivityDeleted(string Source, string ExternalId);

/// <summary>
/// Evento "ActivitySourceRevoked" (versione 1): l'utente ha revocato la fonte; le sue attivita' di
/// quella fonte vanno rimosse. L'istante di revoca e' <c>EventEnvelope.OccurredAt</c>.
/// </summary>
/// <param name="Source">Origine revocata (ad esempio "strava").</param>
public sealed record ActivitySourceRevoked(string Source);
