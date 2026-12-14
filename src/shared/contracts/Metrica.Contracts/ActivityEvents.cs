namespace Metrica.Contracts;

/// <summary>
/// Evento "ActivityRemoved" (versione 1, <c>EventEnvelope.Version = 1</c>), pubblicato da activities quando
/// cancella un'attivita' (anche per la purga di una fonte revocata). Non e' <see cref="ActivityDeleted"/>,
/// che e' l'evento di ingestion sulla cancellazione nella sorgente.
/// </summary>
/// <param name="ActivityId">Identificatore dell'attivita' cancellata in activities.</param>
/// <param name="Source">Origine dell'attivita'.</param>
/// <param name="ExternalId">Identificatore dell'attivita' nella sorgente.</param>
public sealed record ActivityRemoved(
    Guid ActivityId,
    string Source,
    string ExternalId);
