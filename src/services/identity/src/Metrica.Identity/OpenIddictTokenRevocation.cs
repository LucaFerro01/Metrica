using Microsoft.EntityFrameworkCore;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace Metrica.Identity;

/// <summary>
/// <see cref="ITokenRevocation"/> reale (T06, DEC-018, DEC-021): revoca TUTTE le autorizzazioni e i token (codici, refresh e
/// access token registrati) dell'utente, cosi' nessuna sessione puo' piu' rinnovarsi. Si REVOCA, non si cancella: le chiavi
/// estere (<c>oidc_tokens.authorization_id</c>, NO ACTION) non entrano in gioco e restano le tracce per il riuso dei token.
/// Due istruzioni nella stessa transazione, autorizzazioni prima dei token. Il <c>concurrency_token</c> delle righe
/// cambia: un rinnovo gia' in corso che stava per aggiornare un token revocato fallisce invece di sovrascrivere lo stato.
/// Gli access token gia' emessi restano validi fino alla scadenza (DEC-007).
/// </summary>
internal sealed class OpenIddictTokenRevocation(IdentityDbContext db) : ITokenRevocation
{
    public async Task RevokeAllAsync(Guid userId, CancellationToken ct)
    {
        var subject = userId.ToString("D");

        await using var transaction = await db.Database.BeginTransactionAsync(ct);

        await db.Database.ExecuteSqlRawAsync(
            "UPDATE identity.oidc_authorizations SET status = {0}, concurrency_token = gen_random_uuid()::text "
            + "WHERE subject = {1} AND (status IS NULL OR status <> {0})",
            [Statuses.Revoked, subject],
            ct);

        // Per soggetto e, per sicurezza, per autorizzazione dell'utente (un token senza soggetto non puo' sfuggire).
        await db.Database.ExecuteSqlRawAsync(
            "UPDATE identity.oidc_tokens SET status = {0}, concurrency_token = gen_random_uuid()::text "
            + "WHERE (subject = {1} OR authorization_id IN (SELECT id FROM identity.oidc_authorizations WHERE subject = {1})) "
            + "AND (status IS NULL OR status <> {0})",
            [Statuses.Revoked, subject],
            ct);

        await transaction.CommitAsync(ct);
    }
}
