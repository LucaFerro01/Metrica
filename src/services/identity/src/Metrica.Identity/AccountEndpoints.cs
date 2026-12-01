using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Metrica.Contracts;
using Metrica.Messaging;
using Metrica.ServiceDefaults;

namespace Metrica.Identity;

/// <summary>Categoria di log degli endpoint degli account (<c>Metrica.Identity.Accounts</c>).</summary>
internal sealed class Accounts;

/// <summary>
/// Endpoint minimali sotto <c>/account</c> (T05): registrazione, accesso, uscita, profilo, cambio password e credenziali.
/// Regole comuni: nessuna risposta contiene password, hash, <c>security_stamp</c> o token; gli errori sono
/// <see cref="AccountProblems"/> con testi fissi; l'unico testo che dipende dall'input e' il nome dell'operazione.
/// </summary>
internal static class AccountEndpoints
{
    /// <summary>Tetto del corpo delle richieste: la password e' al massimo 128 caratteri, il resto e' piu' piccolo.</summary>
    private const long MaxBodyBytes = 16 * 1024;

    public static IEndpointRouteBuilder MapAccountEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        var group = app.MapGroup("/account")
            .WithTags("Account")
            .WithMetadata(new RequestSizeLimitAttribute(MaxBodyBytes));

        group.MapPost("/register", RegisterAsync)
            .WithName("RegisterAccount")
            .RequireRateLimiting(AccountServiceCollectionExtensions.RegisterRateLimitPolicy)
            .Produces<AccountResponse>(StatusCodes.Status201Created)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status429TooManyRequests);

        group.MapPost("/login", LoginAsync)
            .WithName("LoginAccount")
            .RequireRateLimiting(AccountServiceCollectionExtensions.LoginRateLimitPolicy)
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status429TooManyRequests);

        // Solo il cookie (DEC-018): nessuna revoca. Anche senza sessione risponde 204.
        group.MapPost("/logout", (Delegate)LogoutAsync)
            .WithName("LogoutAccount")
            .Produces(StatusCodes.Status204NoContent);

        group.MapGet("/me", MeAsync)
            .WithName("GetCurrentAccount")
            .RequireAuthorization()
            .Produces<AccountResponse>()
            .ProducesProblem(StatusCodes.Status401Unauthorized);

        group.MapPut("/profile", UpdateProfileAsync)
            .WithName("UpdateProfile")
            .RequireAuthorization()
            .Produces<AccountResponse>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status401Unauthorized);

        group.MapPost("/password", ChangePasswordAsync)
            .RequireRateLimiting(AccountServiceCollectionExtensions.PasswordRateLimitPolicy)
            .WithName("ChangePassword")
            .RequireAuthorization()
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status429TooManyRequests);

        group.MapPost("/credentials", AddCredentialsAsync)
            .RequireRateLimiting(AccountServiceCollectionExtensions.PasswordRateLimitPolicy)
            .WithName("AddCredentials")
            .RequireAuthorization()
            .Produces<AccountResponse>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status429TooManyRequests);

        return app;
    }

    // ------------------------------------------------------------------------------------------ registrazione

    private static async Task<IResult> RegisterAsync(
        [FromBody] RegisterRequest? request,
        HttpContext http,
        UserManager<AppUser> users,
        SignInManager<AppUser> signIn,
        IdentityDbContext db,
        IOutbox outbox,
        TimeProvider time,
        ILogger<Accounts> logger,
        CancellationToken ct)
    {
        if (request is null)
        {
            return AccountProblems.Malformed();
        }

        if (!AccountInput.TryNormalizeEmail(request.Email, out var email))
        {
            return AccountProblems.InvalidEmail();
        }

        if (!AccountInput.TryNormalizeDisplayName(request.DisplayName, out var displayName))
        {
            return AccountProblems.InvalidDisplayName();
        }

        // Lunghezza PRIMA di ogni hash.
        if (!PasswordPolicy.IsValid(request.Password))
        {
            return AccountProblems.WeakPassword();
        }

        var now = time.GetUtcNow();
        var id = Guid.NewGuid();
        var user = new AppUser
        {
            Id = id,
            UserName = id.ToString("D"),   // mai l'email (DEC-013)
            Email = email,
            DisplayName = displayName,
            CreatedAt = now,
        };

        try
        {
            // Utente ed evento nella STESSA transazione (REQ-024); il blocco serializza le registrazioni della stessa email.
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            await AccountLocks.AcquireAsync(db, AccountLocks.ForEmail(email), ct);

            if (await users.FindByEmailAsync(email) is not null)
            {
                return AccountProblems.EmailInUse();
            }

            var created = await users.CreateAsync(user, request.Password!);
            if (!created.Succeeded)
            {
                return created.Errors.Any(PasswordPolicy.IsWeakPasswordError)
                    ? AccountProblems.WeakPassword()
                    : throw Unexpected(created);
            }

            outbox.Add(
                EventNames.UserRegisteredSubject,
                new EventEnvelope<UserRegistered>(
                    Guid.NewGuid(),
                    EventNames.UserRegistered,
                    Version: 1,
                    now,
                    id,
                    RequireCorrelationId(http),
                    new UserRegistered(RegistrationMethods.Password)));

            // Senza il token della richiesta: una disconnessione a meta' non deve lasciare l'esito ambiguo.
            await db.SaveChangesAsync(CancellationToken.None);
            await transaction.CommitAsync(CancellationToken.None);
        }
        catch (DbUpdateException exception) when (IsEmailCollision(exception))
        {
            // Rete di sicurezza: il blocco impedisce la collisione; se un'altra via scrivesse la stessa email, la perdente
            // risponde come per un duplicato (la transazione e' annullata per intero, evento compreso).
            return AccountProblems.EmailInUse();
        }

        await signIn.SignInAsync(user, isPersistent: true);
        logger.LogInformation("Account registrato ({UserId}).", id);
        return Results.Json(new AccountResponse(id, displayName, email, HasPassword: true, StravaLinked: false, StravaStatus: StravaConnectionStatus.None), statusCode: StatusCodes.Status201Created);
    }

    // ------------------------------------------------------------------------------------------ accesso e uscita

    private static async Task<IResult> LoginAsync(
        [FromBody] LoginRequest? request,
        UserManager<AppUser> users,
        SignInManager<AppUser> signIn,
        IPasswordHasher<AppUser> hasher,
        LoginTimingEqualizer equalizer,
        IdentityDbContext db,
        CancellationToken ct)
    {
        if (request is null)
        {
            return AccountProblems.Malformed();
        }

        // Input che non puo' essere una password valida o un'email: stessa risposta di qualunque altro errore, senza hash
        // (un hash su input di lunghezza arbitraria sarebbe un vettore di esaurimento) e senza contare il tentativo.
        var password = request.Password;
        if (string.IsNullOrEmpty(password) || password.Length > PasswordPolicy.MaxLength
            || !AccountInput.TryNormalizeEmail(request.Email, out var email))
        {
            return AccountProblems.InvalidCredentials();
        }

        AppUser? user;
        var succeeded = false;
        await using (var transaction = await db.Database.BeginTransactionAsync(ct))
        {
            user = await users.FindByEmailAsync(email);

            // Blocco per utente (o per email, se sconosciuta: stesso numero di passi). Tutto il resto avviene dopo averlo
            // preso: i contatori dei tentativi falliti si leggono e si scrivono uno alla volta.
            await AccountLocks.AcquireAsync(db, user is null ? AccountLocks.ForEmail(email) : AccountLocks.ForUser(user.Id), ct);
            if (user is not null)
            {
                user = await ReloadAsync(db, user, ct);
            }

            if (user?.PasswordHash is null || await users.IsLockedOutAsync(user))
            {
                // Email sconosciuta, account senza password o bloccato: il costo di una verifica si spende comunque.
                equalizer.SpendVerification(hasher, password);
            }
            else
            {
                // lockoutOnFailure: conta il tentativo e, alla soglia, blocca. Il blocco si controlla prima della password.
                var result = await signIn.CheckPasswordSignInAsync(user, password, lockoutOnFailure: true);
                succeeded = result.Succeeded;
            }

            await transaction.CommitAsync(CancellationToken.None);
        }

        if (!succeeded)
        {
            // Stessa risposta per email sconosciuta, password errata, account senza password e account bloccato.
            return AccountProblems.InvalidCredentials();
        }

        await signIn.SignInAsync(user!, isPersistent: true);
        return Results.NoContent();
    }

    private static async Task<IResult> LogoutAsync(HttpContext http)
    {
        // Solo il cookie di identity (DEC-018): lo SignInManager.SignOutAsync toccherebbe anche schemi non registrati.
        await http.SignOutAsync(IdentityConstants.ApplicationScheme);
        return Results.NoContent();
    }

    // ------------------------------------------------------------------------------------------ profilo

    private static async Task<IResult> MeAsync(
        ClaimsPrincipal principal,
        HttpContext http,
        UserManager<AppUser> users,
        IdentityDbContext db,
        CancellationToken ct)
    {
        var user = await users.GetUserAsync(principal);
        return user is null ? await RejectSessionAsync(http) : Results.Ok(await ToResponseAsync(users, db, user, ct));
    }

    private static async Task<IResult> UpdateProfileAsync(
        [FromBody] UpdateProfileRequest? request,
        ClaimsPrincipal principal,
        HttpContext http,
        UserManager<AppUser> users,
        IdentityDbContext db,
        CancellationToken ct)
    {
        if (request is null)
        {
            return AccountProblems.Malformed();
        }

        var user = await users.GetUserAsync(principal);
        if (user is null)
        {
            return await RejectSessionAsync(http);
        }

        if (!AccountInput.TryNormalizeDisplayName(request.DisplayName, out var displayName))
        {
            return AccountProblems.InvalidDisplayName();
        }

        // Aggiornamento atomico della sola colonna: nessun conflitto con i contatori dei tentativi e nessuna modifica dello
        // security_stamp (cambiare nome non chiude le sessioni).
        await db.Users.Where(u => u.Id == user.Id).ExecuteUpdateAsync(s => s.SetProperty(u => u.DisplayName, displayName), ct);
        return Results.Ok((await ToResponseAsync(users, db, user, ct)) with { DisplayName = displayName });
    }

    // ------------------------------------------------------------------------------------------ password

    private static async Task<IResult> ChangePasswordAsync(
        [FromBody] ChangePasswordRequest? request,
        ClaimsPrincipal principal,
        HttpContext http,
        UserManager<AppUser> users,
        IdentityDbContext db,
        ITokenRevocation revocation,
        CancellationToken ct)
    {
        if (request is null)
        {
            return AccountProblems.Malformed();
        }

        var user = await users.GetUserAsync(principal);
        if (user is null)
        {
            return await RejectSessionAsync(http);
        }

        // Regole della nuova password prima di tutto (e di ogni hash).
        if (!PasswordPolicy.IsValid(request.NewPassword))
        {
            return AccountProblems.WeakPassword();
        }

        // Una password attuale vuota o oltre il massimo non puo' essere giusta: nessun hash, tentativo non contato.
        var current = request.CurrentPassword;
        if (string.IsNullOrEmpty(current) || current.Length > PasswordPolicy.MaxLength)
        {
            return AccountProblems.CurrentPasswordWrong();
        }

        await using (var transaction = await db.Database.BeginTransactionAsync(ct))
        {
            await AccountLocks.AcquireAsync(db, AccountLocks.ForUser(user.Id), ct);
            var fresh = await ReloadAsync(db, user, ct);
            if (fresh?.PasswordHash is null || await users.IsLockedOutAsync(fresh))
            {
                // Account senza password (si usa `credentials`) o bloccato: stessa risposta della password errata.
                await transaction.CommitAsync(CancellationToken.None);
                return AccountProblems.CurrentPasswordWrong();
            }

            user = fresh;

            // Verifica della password attuale, regole della nuova, hash, security_stamp aggiornato, tutto in UserManager.
            var changed = await users.ChangePasswordAsync(user, current, request.NewPassword!);
            if (!changed.Succeeded)
            {
                if (changed.Errors.Any(e => e.Code == nameof(IdentityErrorDescriber.PasswordMismatch)))
                {
                    // Un tentativo errato sulla password attuale conta per il blocco come uno di accesso.
                    await users.AccessFailedAsync(user);
                    await transaction.CommitAsync(CancellationToken.None);
                    return AccountProblems.CurrentPasswordWrong();
                }

                return changed.Errors.Any(PasswordPolicy.IsWeakPasswordError) ? AccountProblems.WeakPassword() : throw Unexpected(changed);
            }

            await users.ResetAccessFailedCountAsync(user);
            await transaction.CommitAsync(CancellationToken.None);
        }

        // Dopo aver cambiato la password si revocano TUTTI i token dell'utente (REQ-006, DEC-018) e si chiude la sessione
        // corrente (il suo cookie non varrebbe comunque piu': lo security_stamp e' cambiato). Senza il token della richiesta:
        // la password e' gia' cambiata, la revoca deve completarsi.
        await revocation.RevokeAllAsync(user.Id, CancellationToken.None);
        await http.SignOutAsync(IdentityConstants.ApplicationScheme);
        return Results.NoContent();
    }

    private static async Task<IResult> AddCredentialsAsync(
        [FromBody] AddCredentialsRequest? request,
        ClaimsPrincipal principal,
        HttpContext http,
        UserManager<AppUser> users,
        SignInManager<AppUser> signIn,
        IdentityDbContext db,
        CancellationToken ct)
    {
        if (request is null)
        {
            return AccountProblems.Malformed();
        }

        var user = await users.GetUserAsync(principal);
        if (user is null)
        {
            return await RejectSessionAsync(http);
        }

        if (user.PasswordHash is not null)
        {
            return AccountProblems.AlreadyHasPassword();
        }

        if (!AccountInput.TryNormalizeEmail(request.Email, out var email))
        {
            return AccountProblems.InvalidEmail();
        }

        if (!PasswordPolicy.IsValid(request.Password))
        {
            return AccountProblems.WeakPassword();
        }

        try
        {
            await using var transaction = await db.Database.BeginTransactionAsync(ct);

            // Prima l'utente, poi l'email (ordine fisso, nessuna attesa circolare).
            await AccountLocks.AcquireAsync(db, AccountLocks.ForUser(user.Id), ct);
            await AccountLocks.AcquireAsync(db, AccountLocks.ForEmail(email), ct);
            var fresh = await ReloadAsync(db, user, ct);
            if (fresh is null)
            {
                return await RejectSessionAsync(http);
            }

            user = fresh;
            if (user.PasswordHash is not null)
            {
                return AccountProblems.AlreadyHasPassword();
            }

            if (await users.FindByEmailAsync(email) is { } owner && owner.Id != user.Id)
            {
                return AccountProblems.EmailInUse();
            }

            // Email e password si scrivono con una sola SaveChanges (AddPassword salva l'utente con l'email gia' impostata).
            user.Email = email;
            user.EmailConfirmed = false;
            var added = await users.AddPasswordAsync(user, request.Password!);
            if (!added.Succeeded)
            {
                return added.Errors.Any(PasswordPolicy.IsWeakPasswordError) ? AccountProblems.WeakPassword() : throw Unexpected(added);
            }

            await transaction.CommitAsync(CancellationToken.None);
        }
        catch (DbUpdateException exception) when (IsEmailCollision(exception))
        {
            return AccountProblems.EmailInUse();
        }

        // Il nuovo security_stamp ha reso vecchio il cookie corrente: se ne emette uno nuovo, l'utente resta dentro.
        await signIn.SignInAsync(user, isPersistent: true);
        return Results.Ok(await ToResponseAsync(users, db, user, ct));
    }

    // ------------------------------------------------------------------------------------------ comuni

    private static async Task<AccountResponse> ToResponseAsync(UserManager<AppUser> users, IdentityDbContext db, AppUser user, CancellationToken ct)
    {
        var stravaStatus = await db.StravaConnections.AsNoTracking()
            .Where(c => c.UserId == user.Id)
            .Select(c => c.Status)
            .SingleOrDefaultAsync(ct) ?? StravaConnectionStatus.None;
        return new AccountResponse(
            user.Id,
            user.DisplayName,
            user.Email,
            await users.HasPasswordAsync(user),
            stravaStatus != StravaConnectionStatus.None,
            stravaStatus);
    }

    /// <summary>
    /// Ricarica l'utente dal database dopo aver preso il blocco (i valori letti prima potrebbero essere superati). Restituisce
    /// <c>null</c> se nel frattempo e' stato cancellato.
    /// </summary>
    private static async Task<AppUser?> ReloadAsync(IdentityDbContext db, AppUser user, CancellationToken ct)
    {
        var entry = db.Entry(user);
        await entry.ReloadAsync(ct);
        return entry.State == EntityState.Detached ? null : user;
    }

    /// <summary>Cookie valido ma utente cancellato: la sessione non vale piu'.</summary>
    private static async Task<IResult> RejectSessionAsync(HttpContext http)
    {
        await http.SignOutAsync(IdentityConstants.ApplicationScheme);
        return AccountProblems.Unauthenticated();
    }

    private static bool IsEmailCollision(DbUpdateException exception) =>
        exception.InnerException is PostgresException
        {
            SqlState: PostgresErrorCodes.UniqueViolation,
            ConstraintName: IdentityDbContext.UsersNormalizedEmailIndexName,
        };

    /// <summary>Errore di cablaggio o di dati: solo i CODICI di Identity (le descrizioni possono contenere l'input).</summary>
    private static InvalidOperationException Unexpected(IdentityResult result) =>
        new("Identity ha rifiutato l'operazione: " + string.Join(", ", result.Errors.Select(e => e.Code)));

    /// <summary>Il <c>correlationId</c> della richiesta; se manca e' un errore di cablaggio, non un valore da inventare.</summary>
    private static Guid RequireCorrelationId(HttpContext http) =>
        http.GetCorrelationId() is var id && id != Guid.Empty
            ? id
            : throw new InvalidOperationException("correlationId assente: manca il middleware di ServiceDefaults.");
}
