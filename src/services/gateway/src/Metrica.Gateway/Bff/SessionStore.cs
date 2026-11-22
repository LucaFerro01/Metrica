using System.Globalization;
using System.Security.Claims;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.WebUtilities;

namespace Metrica.Gateway;

/// <summary>Token di una sessione: restano sul server, mai in una risposta, in un cookie o in un log.</summary>
internal sealed record SessionTokens(string AccessToken, string? RefreshToken, DateTimeOffset ExpiresAt)
{
    /// <summary>Mai i token: un record stampa le proprieta', e un token in un log o in un messaggio d'errore sarebbe una fuga.</summary>
    public override string ToString() => $"SessionTokens {{ ExpiresAt = {ExpiresAt:O} }}";
}

/// <summary>Una sessione: biglietto (identita'), token (sostituiti per intero a ogni rinnovo) e il semaforo del rinnovo.</summary>
internal sealed class SessionEntry(AuthenticationTicket ticket, SessionTokens tokens, DateTimeOffset createdAt)
{
    private SessionTokens _tokens = tokens;

    public AuthenticationTicket Ticket { get; } = ticket;

    public DateTimeOffset CreatedAt { get; } = createdAt;

    /// <summary>Immutabile e sostituito atomicamente: chi legge non vede mai uno stato a meta'.</summary>
    public SessionTokens Tokens
    {
        get => Volatile.Read(ref _tokens);
        set => Volatile.Write(ref _tokens, value);
    }

    /// <summary>Una sola richiesta di rinnovo alla volta per sessione; sparisce con la sessione.</summary>
    public SemaphoreSlim RefreshGate { get; } = new(1, 1);

    /// <summary>Fino a quando non ritentare il rinnovo dopo un insuccesso per indisponibilita' (si legge e scrive col semaforo preso).</summary>
    public DateTimeOffset RefreshRetryNotBefore { get; set; } = DateTimeOffset.MinValue;
}

/// <summary>Identificativo di sessione: 256 bit casuali in base64url (43 caratteri). E' il valore del cookie.</summary>
internal static class SessionKey
{
    public const int Length = 43;

    public static string Create() => WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));

    public static bool TryParse(string? value, out string key)
    {
        key = string.Empty;
        if (value is not { Length: Length })
        {
            return false;
        }

        foreach (var c in value)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
            {
                return false;
            }
        }

        key = value;
        return true;
    }
}

/// <summary>
/// Archivio delle sessioni IN MEMORIA (DEC-002). Scadenza assoluta, limite di sessioni (oltre si espellono le piu' vecchie) e
/// rimozione all'uscita. Le sessioni sono in ordine di creazione, che e' anche l'ordine di scadenza.
/// </summary>
internal sealed class SessionStore(BffOptions options, TimeProvider time) : ITicketStore
{
    private readonly object _gate = new();
    private readonly Dictionary<string, LinkedListNode<(string Key, SessionEntry Entry)>> _byKey = new(StringComparer.Ordinal);
    private readonly LinkedList<(string Key, SessionEntry Entry)> _byAge = new();
    private readonly TimeSpan _lifetime = TimeSpan.FromDays(options.Session.AbsoluteDays);

    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _byKey.Count;
            }
        }
    }

    public Task<string> StoreAsync(AuthenticationTicket ticket)
    {
        var tokens = ExtractTokens(ticket);
        var entry = new SessionEntry(ticket, tokens, time.GetUtcNow());
        var key = SessionKey.Create();
        lock (_gate)
        {
            PurgeExpired();
            while (_byKey.Count >= options.Session.MaxSessions && _byAge.First is { } oldest)
            {
                _byAge.RemoveFirst();
                _byKey.Remove(oldest.Value.Key);
            }

            _byKey[key] = _byAge.AddLast((key, entry));
        }

        return Task.FromResult(key);
    }

    /// <summary>Nessun rinnovo scorrevole: la scadenza e' assoluta, quindi non c'e' nulla da aggiornare.</summary>
    public Task RenewAsync(string key, AuthenticationTicket ticket) => Task.CompletedTask;

    public Task<AuthenticationTicket?> RetrieveAsync(string key)
    {
        var entry = Find(key);
        return Task.FromResult(entry is null
            ? null
            : new AuthenticationTicket(entry.Ticket.Principal, entry.Ticket.Properties.Clone(), entry.Ticket.AuthenticationScheme));
    }

    public Task RemoveAsync(string key)
    {
        Remove(key);
        return Task.CompletedTask;
    }

    /// <summary>La sessione se esiste e non e' scaduta in modo assoluto (altrimenti la rimuove).</summary>
    public SessionEntry? Find(string key)
    {
        lock (_gate)
        {
            if (!_byKey.TryGetValue(key, out var node))
            {
                return null;
            }

            if (IsExpired(node.Value.Entry))
            {
                _byAge.Remove(node);
                _byKey.Remove(key);
                return null;
            }

            return node.Value.Entry;
        }
    }

    public bool Remove(string key)
    {
        lock (_gate)
        {
            if (!_byKey.Remove(key, out var node))
            {
                return false;
            }

            _byAge.Remove(node);
            return true;
        }
    }

    private bool IsExpired(SessionEntry entry) => entry.CreatedAt + _lifetime <= time.GetUtcNow();

    private void PurgeExpired()
    {
        while (_byAge.First is { } first && IsExpired(first.Value.Entry))
        {
            _byAge.RemoveFirst();
            _byKey.Remove(first.Value.Key);
        }
    }

    // I token salvati dal gestore OIDC (SaveTokens) passano dalle proprieta' del biglietto: qui si spostano in SessionTokens e si
    // tolgono dal biglietto, cosi' esiste un'unica copia, sostituibile atomicamente.
    private SessionTokens ExtractTokens(AuthenticationTicket ticket)
    {
        var properties = ticket.Properties;
        var access = properties.GetTokenValue("access_token");
        var refresh = properties.GetTokenValue("refresh_token");
        var expiresText = properties.GetTokenValue("expires_at");
        properties.StoreTokens([]);

        if (string.IsNullOrEmpty(access))
        {
            throw new InvalidOperationException("Il provider non ha restituito un access token.");
        }

        var expiresAt = DateTimeOffset.TryParse(expiresText, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed)
            ? parsed
            : time.GetUtcNow(); // senza scadenza nota si tratta come scaduto: il primo uso rinnova
        return new SessionTokens(access, string.IsNullOrEmpty(refresh) ? null : refresh, expiresAt);
    }
}

/// <summary>
/// Formato del valore del cookie: l'identificativo di sessione e nient'altro (nessun biglietto, nessun token, nessuna cifratura:
/// 256 bit casuali non si indovinano). Il gestore dei cookie lo usa al posto di <c>TicketDataFormat</c>.
/// </summary>
internal sealed class SessionIdDataFormat : ISecureDataFormat<AuthenticationTicket>
{
    /// <summary>Tipo del claim con cui il gestore dei cookie porta la chiave dell'archivio (valore interno di ASP.NET Core).</summary>
    private const string SessionIdClaimType = "Microsoft.AspNetCore.Authentication.Cookies-SessionId";

    public string Protect(AuthenticationTicket data) => Protect(data, purpose: null);

    public string Protect(AuthenticationTicket data, string? purpose) =>
        data.Principal.FindFirst(SessionIdClaimType)?.Value
        ?? throw new InvalidOperationException("Identificativo di sessione mancante.");

    public AuthenticationTicket? Unprotect(string? protectedText) => Unprotect(protectedText, purpose: null);

    public AuthenticationTicket? Unprotect(string? protectedText, string? purpose)
    {
        if (!SessionKey.TryParse(protectedText, out var key))
        {
            return null;
        }

        var identity = new ClaimsIdentity("session");
        identity.AddClaim(new Claim(SessionIdClaimType, key));
        return new AuthenticationTicket(new ClaimsPrincipal(identity), new AuthenticationProperties(), CookieAuthenticationDefaults.AuthenticationScheme);
    }
}
