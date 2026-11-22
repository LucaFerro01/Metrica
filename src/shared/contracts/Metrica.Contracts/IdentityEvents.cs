namespace Metrica.Contracts;

/// <summary>
/// Evento "UserRegistered" (versione 1, <c>EventEnvelope.Version = 1</c>), pubblicato da identity.
/// L'utente e' quello della busta (<c>EventEnvelope.UserId</c>); nessun dato personale nel payload.
/// </summary>
/// <param name="Method">Metodo di registrazione, uno di <see cref="RegistrationMethods"/>.</param>
public sealed record UserRegistered(string Method);

/// <summary>
/// Evento "ConnectionLinked" (versione 1), pubblicato da identity quando un utente collega un provider esterno.
/// </summary>
/// <param name="Provider">Provider collegato, uno di <see cref="ConnectionProviders"/>.</param>
public sealed record ConnectionLinked(string Provider);

/// <summary>
/// Evento "ConnectionRevoked" (versione 1), pubblicato da identity quando un utente scollega un provider esterno.
/// </summary>
/// <param name="Provider">Provider scollegato, uno di <see cref="ConnectionProviders"/>.</param>
public sealed record ConnectionRevoked(string Provider);

/// <summary>
/// Valori ammessi di <see cref="UserRegistered.Method"/>.
/// </summary>
public static class RegistrationMethods
{
    /// <summary>Registrazione con email e password.</summary>
    public const string Password = "password";

    /// <summary>Registrazione con l'accesso tramite Strava.</summary>
    public const string Strava = "strava";
}

/// <summary>
/// Valori ammessi di <see cref="ConnectionLinked.Provider"/> e <see cref="ConnectionRevoked.Provider"/>.
/// </summary>
public static class ConnectionProviders
{
    /// <summary>Strava.</summary>
    public const string Strava = "strava";
}
