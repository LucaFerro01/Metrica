namespace Metrica.Identity;

// Risposte JSON degli endpoint /external/* (camelCase). Il nome del tipo e' il nome dello schema OpenAPI da cui il web genera
// il client (T12): non cambiarlo senza aggiornare il web.

/// <summary>Risposta di <c>GET /external/providers</c>: quali accessi esterni sono disponibili (REQ-013).</summary>
public sealed record ExternalProvidersResponse(bool Strava);
