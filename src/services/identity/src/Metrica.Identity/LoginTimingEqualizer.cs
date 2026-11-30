using Microsoft.AspNetCore.Identity;

namespace Metrica.Identity;

/// <summary>
/// Livella i tempi dell'accesso: per un'email sconosciuta, un account senza password o un account bloccato si esegue comunque
/// UNA verifica di un hash fittizio con lo stesso hasher (stesso algoritmo e stesso numero di iterazioni di quelli veri),
/// cosi' la durata della risposta non rivela se l'account esiste (REQ-004). L'hash fittizio si calcola una volta, all'avvio
/// (<see cref="LoginTimingWarmup"/>), per non far costare di piu' la prima richiesta.
/// </summary>
internal sealed class LoginTimingEqualizer
{
    private static readonly AppUser DummyUser = new() { UserName = "dummy" };
    private string? _dummyHash;

    /// <summary>Calcola l'hash fittizio (idempotente).</summary>
    public void Prepare(IPasswordHasher<AppUser> hasher) => _ = DummyHash(hasher);

    /// <summary>Spende il costo di una verifica; il risultato e' ignorato.</summary>
    public void SpendVerification(IPasswordHasher<AppUser> hasher, string password) =>
        hasher.VerifyHashedPassword(DummyUser, DummyHash(hasher), password);

    private string DummyHash(IPasswordHasher<AppUser> hasher) =>
        _dummyHash ??= hasher.HashPassword(DummyUser, Guid.NewGuid().ToString("N"));
}

/// <summary>Prepara l'hash fittizio all'avvio del host.</summary>
internal sealed class LoginTimingWarmup(IServiceScopeFactory scopes, LoginTimingEqualizer equalizer) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        using var scope = scopes.CreateScope();
        equalizer.Prepare(scope.ServiceProvider.GetRequiredService<IPasswordHasher<AppUser>>());
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
