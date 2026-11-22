namespace Metrica.Identity;

/// <summary>
/// Revoca di tutti i token emessi a un utente (DEC-018). Il cambio password la chiama dopo aver aggiornato lo
/// <c>security_stamp</c>: ogni sessione, compresa quella corrente, deve riautenticarsi.
/// </summary>
public interface ITokenRevocation
{
    /// <summary>Revoca tutte le autorizzazioni e i token (refresh compresi) dell'utente.</summary>
    Task RevokeAllAsync(Guid userId, CancellationToken ct);
}

/// <summary>
/// Implementazione di ripiego: non revoca nulla. La revoca vera (OpenIddict) arriva con T06 e sostituisce questa
/// registrazione; finche' il server OAuth non esiste non ci sono token da revocare.
/// </summary>
internal sealed class NoOpTokenRevocation : ITokenRevocation
{
    public Task RevokeAllAsync(Guid userId, CancellationToken ct) => Task.CompletedTask;
}
