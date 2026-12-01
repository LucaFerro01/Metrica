using System.Globalization;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Metrica.Contracts;
using Metrica.Messaging;
using Metrica.ServiceDefaults;

namespace Metrica.Identity;

/// <summary>Esito di <see cref="StravaAccounts.LinkAsync"/>.</summary>
internal enum StravaLinkOutcome
{
    /// <summary>Collegamento nuovo: scritti login, token cifrati ed evento <c>ConnectionLinked</c>.</summary>
    Linked,

    /// <summary>Lo stesso atleta era gia' collegato allo stesso utente: solo i token sono stati aggiornati (nessun evento).</summary>
    Refreshed,

    /// <summary>L'atleta e' di un altro utente, o l'utente ha gia' un altro atleta: nulla e' stato modificato.</summary>
    AlreadyLinked,

    /// <summary>L'utente della sessione non esiste piu'.</summary>
    NoUser,
}

/// <summary>Esito di <see cref="StravaAccounts.UnlinkAsync"/>.</summary>
internal enum StravaUnlinkOutcome
{
    Unlinked,

    /// <summary>Non c'era nulla da scollegare (nessun evento).</summary>
    NotLinked,

    /// <summary>L'utente non ha una password: Strava e' il suo solo modo di accedere (nulla e' stato cancellato).</summary>
    LastLogin,

    NoUser,
}

/// <summary>
/// Accesso, collegamento e scollegamento di Strava (T07): utenti, login esterni, token cifrati (<see cref="TokenProtector"/>,
/// contesto <c>strava:&lt;userId&gt;:access|refresh</c>, identificativo della chiave in uso) ed eventi, ogni operazione in UNA
/// transazione con l'outbox (se l'evento non si scrive non cambia nulla: mai righe parziali). I blocchi consultivi
/// (<see cref="AccountLocks"/>) hanno l'ordine di T05: utente, poi atleta (poi, mai insieme a questi, l'email); prima di
/// leggere o bloccare le righe. Nessun log contiene token, identificativi dell'atleta, nomi o email.
/// </summary>
internal sealed class StravaAccounts(
    IdentityDbContext db,
    UserManager<AppUser> users,
    TokenProtector protector,
    IOutbox outbox,
    TimeProvider time)
{
    /// <summary>Provider di <c>user_logins</c> (la chiave e' l'identificativo dell'atleta).</summary>
    internal const string LoginProvider = "Strava";

    /// <summary>
    /// Accesso con Strava: l'atleta e' gia' collegato → quell'utente (token aggiornati, nessun evento); altrimenti si crea un
    /// utente senza email ne' password, con login, token cifrati, <c>UserRegistered(strava)</c> e <c>ConnectionLinked</c>.
    /// Restituisce <c>null</c> se l'utente esiste ma e' bloccato (nessuna modifica).
    /// </summary>
    public async Task<AppUser?> SignInOrRegisterAsync(StravaGrant grant, Guid correlationId, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var key = AthleteKey(grant.AthleteId);

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await AccountLocks.AcquireAsync(db, AccountLocks.ForStravaAthlete(grant.AthleteId), ct);

        var login = await db.UserLogins.AsNoTracking()
            .SingleOrDefaultAsync(l => l.LoginProvider == LoginProvider && l.ProviderKey == key, ct);
        if (login is not null)
        {
            // FindByIdAsync dopo il blocco, su un contesto che non ha ancora tracciato l'utente: letture fresche.
            var existing = await users.FindByIdAsync(login.UserId.ToString("D"));
            if (existing is null || await users.IsLockedOutAsync(existing))
            {
                return null;
            }

            // Dopo l'atleta (ordine fisso): un rinnovo in corso dei token di questo utente finisce prima che li si riscriva.
            await AccountLocks.AcquireAsync(db, AccountLocks.ForStravaTokens(existing.Id), ct);
            await UpsertConnectionAsync(existing.Id, grant, now, correlationId, ct);
            await db.SaveChangesAsync(CancellationToken.None);
            await transaction.CommitAsync(CancellationToken.None);
            return existing;
        }

        var id = Guid.NewGuid();
        var user = new AppUser
        {
            Id = id,
            UserName = id.ToString("D"),   // mai l'email (DEC-013); nessuna email ne' password
            DisplayName = grant.DisplayName,
            CreatedAt = now,
        };
        var created = await users.CreateAsync(user);
        if (!created.Succeeded)
        {
            throw Unexpected(created);
        }

        db.UserLogins.Add(NewLogin(id, key));
        db.StravaConnections.Add(NewConnection(id, grant, now));
        AddEvent(EventNames.UserRegisteredSubject, EventNames.UserRegistered, now, id, correlationId, new UserRegistered(RegistrationMethods.Strava));
        AddEvent(EventNames.ConnectionLinkedSubject, EventNames.ConnectionLinked, now, id, correlationId, new ConnectionLinked(ConnectionProviders.Strava));

        // Senza il token della richiesta: una disconnessione a meta' non deve lasciare l'esito ambiguo.
        await db.SaveChangesAsync(CancellationToken.None);
        await transaction.CommitAsync(CancellationToken.None);
        return user;
    }

    /// <summary>
    /// Collega l'atleta all'utente della sessione. Un atleta di un altro utente, o un utente che ha gia' un altro atleta, e' un
    /// rifiuto (<see cref="StravaLinkOutcome.AlreadyLinked"/>) senza alcuna modifica.
    /// </summary>
    public async Task<StravaLinkOutcome> LinkAsync(Guid userId, StravaGrant grant, Guid correlationId, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var key = AthleteKey(grant.AthleteId);

        await using var transaction = await db.Database.BeginTransactionAsync(ct);

        // Prima l'utente, poi l'atleta (ordine fisso, nessuna attesa circolare con scollegamento e accesso).
        await AccountLocks.AcquireAsync(db, AccountLocks.ForUser(userId), ct);
        await AccountLocks.AcquireAsync(db, AccountLocks.ForStravaAthlete(grant.AthleteId), ct);
        await AccountLocks.AcquireAsync(db, AccountLocks.ForStravaTokens(userId), ct);   // ultimo: aspetta un rinnovo in corso

        if (!await db.Users.AsNoTracking().AnyAsync(u => u.Id == userId, ct))
        {
            return StravaLinkOutcome.NoUser;
        }

        var owner = await db.UserLogins.AsNoTracking()
            .Where(l => l.LoginProvider == LoginProvider && l.ProviderKey == key)
            .Select(l => (Guid?)l.UserId)
            .SingleOrDefaultAsync(ct);
        if (owner is { } other && other != userId)
        {
            return StravaLinkOutcome.AlreadyLinked;
        }

        var connection = await db.StravaConnections.SingleOrDefaultAsync(c => c.UserId == userId, ct);
        if (connection is not null && connection.AthleteId != grant.AthleteId)
        {
            return StravaLinkOutcome.AlreadyLinked;
        }

        if (owner is null)
        {
            db.UserLogins.Add(NewLogin(userId, key));
        }

        var refreshed = connection is not null;
        if (connection is null)
        {
            db.StravaConnections.Add(NewConnection(userId, grant, now));
            AddEvent(EventNames.ConnectionLinkedSubject, EventNames.ConnectionLinked, now, userId, correlationId, new ConnectionLinked(ConnectionProviders.Strava));
        }
        else
        {
            Relink(connection, grant, now, correlationId);
        }

        await db.SaveChangesAsync(CancellationToken.None);
        await transaction.CommitAsync(CancellationToken.None);
        return refreshed ? StravaLinkOutcome.Refreshed : StravaLinkOutcome.Linked;
    }

    /// <summary>
    /// Scollega Strava: solo se l'utente ha una password (REQ-011). Cancella <c>user_logins</c> e <c>strava_connections</c>
    /// (i token) e pubblica <c>ConnectionRevoked</c>; senza collegamento non fa nulla.
    /// </summary>
    public async Task<StravaUnlinkOutcome> UnlinkAsync(Guid userId, Guid correlationId, CancellationToken ct)
    {
        var now = time.GetUtcNow();

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await AccountLocks.AcquireAsync(db, AccountLocks.ForUser(userId), ct);

        var hasPassword = await db.Users.AsNoTracking()
            .Where(u => u.Id == userId)
            .Select(u => (bool?)(u.PasswordHash != null))
            .SingleOrDefaultAsync(ct);
        if (hasPassword is null)
        {
            return StravaUnlinkOutcome.NoUser;
        }

        if (hasPassword is false)
        {
            return StravaUnlinkOutcome.LastLogin;
        }

        var logins = await db.UserLogins.Where(l => l.UserId == userId && l.LoginProvider == LoginProvider).ToListAsync(ct);
        var connection = await db.StravaConnections.SingleOrDefaultAsync(c => c.UserId == userId, ct);
        if (logins.Count == 0 && connection is null)
        {
            return StravaUnlinkOutcome.NotLinked;
        }

        // L'atleta dopo l'utente (stesso ordine di LinkAsync): chi sta accedendo con lo stesso atleta aspetta qui.
        if (connection is not null)
        {
            await AccountLocks.AcquireAsync(db, AccountLocks.ForStravaAthlete(connection.AthleteId), ct);
            await AccountLocks.AcquireAsync(db, AccountLocks.ForStravaTokens(userId), ct);   // un rinnovo in corso finisce prima
        }

        db.UserLogins.RemoveRange(logins);
        if (connection is not null)
        {
            db.StravaConnections.Remove(connection);
        }

        AddEvent(EventNames.ConnectionRevokedSubject, EventNames.ConnectionRevoked, now, userId, correlationId, new ConnectionRevoked(ConnectionProviders.Strava));
        await db.SaveChangesAsync(CancellationToken.None);
        await transaction.CommitAsync(CancellationToken.None);
        return StravaUnlinkOutcome.Unlinked;
    }

    // ------------------------------------------------------------------------------------------ comuni

    /// <summary>Il <c>correlationId</c> della richiesta; se manca e' un errore di cablaggio, non un valore da inventare.</summary>
    public static Guid RequireCorrelationId(HttpContext http) =>
        http.GetCorrelationId() is var id && id != Guid.Empty
            ? id
            : throw new InvalidOperationException("correlationId assente: manca il middleware di ServiceDefaults.");

    /// <summary>Aggiorna i token della connessione dell'utente, o la crea se per qualche ragione mancava (mai solo il login).</summary>
    private async Task UpsertConnectionAsync(Guid userId, StravaGrant grant, DateTimeOffset now, Guid correlationId, CancellationToken ct)
    {
        var connection = await db.StravaConnections.SingleOrDefaultAsync(c => c.UserId == userId, ct);
        if (connection is null)
        {
            // Riga mancante (login senza token, stato anomalo): e' un collegamento NUOVO a tutti gli effetti, quindi l'evento che
            // riavvia la sincronizzazione (come in LinkAsync).
            db.StravaConnections.Add(NewConnection(userId, grant, now));
            AddEvent(EventNames.ConnectionLinkedSubject, EventNames.ConnectionLinked, now, userId, correlationId, new ConnectionLinked(ConnectionProviders.Strava));
        }
        else
        {
            Relink(connection, grant, now, correlationId);
        }
    }

    /// <summary>
    /// Nuovi token su un collegamento esistente: lo riporta <c>active</c> e, se era <c>reauth_required</c>, pubblica
    /// <c>ConnectionLinked</c> nella stessa transazione (DEC-007: serve a riavviare la sincronizzazione; un collegamento che era gia'
    /// attivo non produce un secondo evento). Vale per i DUE percorsi che riscrivono i token: collegamento e accesso con Strava.
    /// </summary>
    private void Relink(StravaConnection connection, StravaGrant grant, DateTimeOffset now, Guid correlationId)
    {
        var wasBroken = connection.Status == StravaConnectionStatus.ReauthRequired;
        ApplyTokens(connection, grant);
        connection.Status = StravaConnectionStatus.Active;
        if (wasBroken)
        {
            AddEvent(EventNames.ConnectionLinkedSubject, EventNames.ConnectionLinked, now, connection.UserId, correlationId, new ConnectionLinked(ConnectionProviders.Strava));
        }
    }

    private StravaConnection NewConnection(Guid userId, StravaGrant grant, DateTimeOffset now)
    {
        var connection = new StravaConnection { UserId = userId, AthleteId = grant.AthleteId, LinkedAt = now };
        ApplyTokens(connection, grant);
        return connection;
    }

    /// <summary>Cifra i due token con la chiave in uso (contesto = utente e colonna) e li scrive con scadenza e scope.</summary>
    private void ApplyTokens(StravaConnection connection, StravaGrant grant)
    {
        connection.AthleteId = grant.AthleteId;
        ApplyTokens(protector, connection, grant.AccessToken, grant.RefreshToken, grant.ExpiresAt, grant.Scope);
    }

    /// <summary>
    /// Cifra i due token con la chiave in uso e li scrive nella riga con la scadenza e, se dato, lo scope (<c>null</c> = invariato).
    /// Usato dall'accesso e dal collegamento e dal rinnovo (<see cref="StravaTokenService"/>): un solo modo di cifrare e salvare.
    /// </summary>
    internal static void ApplyTokens(
        TokenProtector protector, StravaConnection connection, string accessToken, string refreshToken, DateTimeOffset expiresAt, string? scope)
    {
        var (access, accessKeyId) = protector.Protect(accessToken, $"strava:{connection.UserId:D}:access");
        var (refresh, refreshKeyId) = protector.Protect(refreshToken, $"strava:{connection.UserId:D}:refresh");
        if (accessKeyId != refreshKeyId)
        {
            // Un solo key_id per riga: i due valori devono essere cifrati con la stessa chiave.
            throw new InvalidOperationException("La chiave di cifratura dei token e' cambiata durante l'operazione.");
        }

        connection.AccessTokenEnc = access;
        connection.RefreshTokenEnc = refresh;
        connection.KeyId = accessKeyId;
        connection.ExpiresAt = expiresAt;
        if (scope is not null)
        {
            connection.Scope = scope;
        }
    }

    private static IdentityUserLogin<Guid> NewLogin(Guid userId, string key) =>
        new() { LoginProvider = LoginProvider, ProviderKey = key, ProviderDisplayName = LoginProvider, UserId = userId };

    private static string AthleteKey(long athleteId) => athleteId.ToString(CultureInfo.InvariantCulture);

    private void AddEvent<T>(string subject, string type, DateTimeOffset now, Guid userId, Guid correlationId, T data) =>
        outbox.Add(subject, new EventEnvelope<T>(Guid.NewGuid(), type, Version: 1, now, userId, correlationId, data));

    /// <summary>Errore di cablaggio o di dati: solo i CODICI di Identity (le descrizioni possono contenere l'input).</summary>
    private static InvalidOperationException Unexpected(IdentityResult result) =>
        new("Identity ha rifiutato l'operazione: " + string.Join(", ", result.Errors.Select(e => e.Code)));
}
