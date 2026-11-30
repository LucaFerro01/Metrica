namespace Metrica.Gateway;

/// <summary>Fornisce ai trasformatori delle rotte l'access token della sessione del client (mai al client stesso).</summary>
public interface ISessionTokenProvider
{
    /// <summary>
    /// L'access token valido della sessione indicata dal cookie della richiesta, rinnovato se sta per scadere; <c>null</c> se
    /// la sessione non c'e', e' scaduta o identity ha rifiutato il rinnovo (in tal caso la sessione e' rimossa).
    /// </summary>
    Task<string?> GetAccessTokenAsync(HttpContext context, CancellationToken cancellationToken);
}

/// <summary>
/// Restituisce l'access token della sessione e lo rinnova con il refresh token quando scade entro
/// <c>Bff:Session:RefreshLeadSeconds</c>, con UNA SOLA richiesta di rinnovo per sessione alla volta: con la rotazione dei
/// refresh token un secondo scambio dello stesso token verrebbe letto da identity come riuso e revocherebbe la sessione.
/// </summary>
internal sealed class SessionTokenProvider(
    SessionStore sessions,
    OidcBackchannel backchannel,
    BffOptions options,
    TimeProvider time) : ISessionTokenProvider
{
    public async Task<string?> GetAccessTokenAsync(HttpContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (!SessionKey.TryParse(context.Request.Cookies[BffExtensions.SessionCookieName], out var key)
            || sessions.Find(key) is not { } entry)
        {
            return null;
        }

        var lead = TimeSpan.FromSeconds(options.Session.RefreshLeadSeconds);
        if (!NeedsRefresh(entry.Tokens, lead))
        {
            return entry.Tokens.AccessToken;
        }

        await entry.RefreshGate.WaitAsync(cancellationToken);
        try
        {
            // Chi ha atteso trova la sessione gia' rinnovata (o rimossa) da chi lo precedeva.
            if (!ReferenceEquals(sessions.Find(key), entry))
            {
                return null;
            }

            var current = entry.Tokens;
            if (!NeedsRefresh(current, lead))
            {
                return current.AccessToken;
            }

            if (current.RefreshToken is null)
            {
                sessions.Remove(key);
                return null;
            }

            if (time.GetUtcNow() < entry.RefreshRetryNotBefore)
            {
                return Fallback(current); // identity non rispondeva da poco: non si fanno attendere le richieste in serie
            }

            // CancellationToken.None: il rinnovo cambia stato su identity (ruota il refresh token) e il risultato va salvato anche se
            // il client abortisce la richiesta; il tetto e' il timeout del client HTTP. Solo l'attesa sul semaforo dipende dal client.
            var result = await backchannel.RefreshAsync(current.RefreshToken, time.GetUtcNow());
            switch (result.Outcome)
            {
                case RefreshOutcome.Succeeded:
                    entry.Tokens = result.Tokens!;
                    return result.Tokens!.AccessToken;

                case RefreshOutcome.Rejected:
                    sessions.Remove(key);
                    return null;

                default:
                    // identity non risponde: la sessione resta (il rinnovo si ritenta dopo una breve pausa), ma un token scaduto non si inoltra.
                    entry.RefreshRetryNotBefore = time.GetUtcNow().AddSeconds(options.Session.RefreshRetrySeconds);
                    return Fallback(current);
            }
        }
        finally
        {
            entry.RefreshGate.Release();
        }
    }

    private string? Fallback(SessionTokens current) => current.ExpiresAt > time.GetUtcNow() ? current.AccessToken : null;

    private bool NeedsRefresh(SessionTokens tokens, TimeSpan lead) => tokens.ExpiresAt - time.GetUtcNow() <= lead;
}
