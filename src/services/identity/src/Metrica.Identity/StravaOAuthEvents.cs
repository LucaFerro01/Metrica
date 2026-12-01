using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.OAuth;
using Microsoft.AspNetCore.Identity;

namespace Metrica.Identity;

/// <summary>Categoria di log dell'accesso con Strava (<c>Metrica.Identity.Strava</c>).</summary>
internal sealed class Strava;

/// <summary>
/// Cio' che Strava ha restituito allo scambio del codice: l'atleta e i token IN CHIARO. Vive solo per la durata della
/// richiesta (<see cref="HttpContext.Items"/>), non e' mai serializzato e non ha <c>ToString</c> utile: i token non devono
/// finire per sbaglio in un log o in un messaggio.
/// </summary>
internal sealed class StravaGrant(long athleteId, string displayName, string accessToken, string refreshToken, DateTimeOffset expiresAt, string scope)
{
    public long AthleteId { get; } = athleteId;

    public string DisplayName { get; } = displayName;

    public string AccessToken { get; } = accessToken;

    public string RefreshToken { get; } = refreshToken;

    public DateTimeOffset ExpiresAt { get; } = expiresAt;

    public string Scope { get; } = scope;

    public override string ToString() => nameof(StravaGrant);
}

/// <summary>I token di un rinnovo, IN CHIARO e solo in memoria: nessun <c>ToString</c> utile, mai in un log o in un messaggio.</summary>
internal sealed class StravaRefreshedTokens(string accessToken, string refreshToken, DateTimeOffset expiresAt, string? scope)
{
    public string AccessToken { get; } = accessToken;

    public string RefreshToken { get; } = refreshToken;

    public DateTimeOffset ExpiresAt { get; } = expiresAt;

    /// <summary>Lo scope, se Strava lo ha restituito (e valido); <c>null</c> se manca.</summary>
    public string? Scope { get; } = scope;

    public override string ToString() => nameof(StravaRefreshedTokens);
}

/// <summary>Come si legge la risposta del token endpoint di Strava (<c>athlete</c> e token) senza fidarsi del suo formato.</summary>
internal static class StravaGrantReader
{
    public const string FallbackDisplayName = "Atleta Strava";

    /// <summary>Lunghezza massima accettata per un token (quelli veri sono di 40 caratteri).</summary>
    public const int MaxTokenLength = 2048;

    private const int MaxScopeLength = 200;

    /// <summary>
    /// Legge la risposta; se manca l'atleta o un token, o un valore non ha il tipo atteso, e' una risposta anomala
    /// (<see cref="StravaUnavailableException"/>): mai una riga parziale. Il nome e' <c>firstname lastname</c>, di ripiego
    /// <see cref="FallbackDisplayName"/>; lo scope e' quello restituito, di ripiego quello chiesto.
    /// </summary>
    public static StravaGrant Read(JsonElement root, DateTimeOffset now)
    {
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("athlete", out var athlete) || athlete.ValueKind != JsonValueKind.Object
            || !athlete.TryGetProperty("id", out var idElement) || idElement.ValueKind != JsonValueKind.Number
            || !idElement.TryGetInt64(out var athleteId) || athleteId <= 0)
        {
            throw new StravaUnavailableException();
        }

        var access = ReadToken(root, "access_token");
        var refresh = ReadToken(root, "refresh_token");

        var expiresAt = ReadExpiry(root, now);

        return new StravaGrant(
            athleteId,
            BuildDisplayName(ReadString(athlete, "firstname"), ReadString(athlete, "lastname")),
            access,
            refresh,
            expiresAt,
            ReadScope(root));
    }

    /// <summary>
    /// Legge la risposta di un RINNOVO (<c>grant_type=refresh_token</c>): stesse regole dello scambio del codice per token e scadenza, ma
    /// senza l'atleta (Strava non lo restituisce) e con lo scope solo se presente e valido (<c>null</c> = invariato). Un token o una
    /// scadenza mancanti o del tipo sbagliato sono una risposta anomala (<see cref="StravaUnavailableException"/>).
    /// </summary>
    public static StravaRefreshedTokens ReadRefresh(JsonElement root, DateTimeOffset now)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new StravaUnavailableException();
        }

        return new StravaRefreshedTokens(ReadToken(root, "access_token"), ReadToken(root, "refresh_token"), ReadExpiry(root, now), TryReadScope(root));
    }

    private static DateTimeOffset ReadExpiry(JsonElement root, DateTimeOffset now)
    {
        if (TryReadLong(root, "expires_at", out var epoch) && epoch is > 0 and < 253_402_300_799)
        {
            return DateTimeOffset.FromUnixTimeSeconds(epoch);
        }

        if (TryReadLong(root, "expires_in", out var seconds) && seconds is > 0 and < 10 * 365 * 24 * 3600)
        {
            return now.AddSeconds(seconds);
        }

        throw new StravaUnavailableException();
    }

    /// <summary>
    /// <c>firstname lastname</c> senza caratteri di controllo, tagliato a 60 caratteri (senza spezzare una coppia surrogata e
    /// senza spazio finale); <see cref="FallbackDisplayName"/> se entrambi mancano o sono vuoti.
    /// </summary>
    internal static string BuildDisplayName(string? firstName, string? lastName)
    {
        var name = string.Join(' ', new[] { firstName, lastName }.Select(Clean).Where(part => part.Length > 0));
        if (name.Length == 0)
        {
            return FallbackDisplayName;
        }

        if (name.Length > AppUser.DisplayNameMaxLength)
        {
            name = name[..AppUser.DisplayNameMaxLength];
            if (char.IsHighSurrogate(name[^1]))
            {
                name = name[..^1];
            }

            name = name.TrimEnd();
        }

        return name;
    }

    private static string Clean(string? value) =>
        value is null ? string.Empty : new string([.. value.Where(c => !char.IsControl(c))]).Trim();

    private static string ReadToken(JsonElement root, string name)
    {
        var value = ReadString(root, name);
        return value is { Length: > 0 and <= MaxTokenLength } ? value : throw new StravaUnavailableException();
    }

    private static string ReadScope(JsonElement root) => TryReadScope(root) ?? StravaOptions.RequestedScope;

    private static string? TryReadScope(JsonElement root) =>
        ReadString(root, "scope") is { Length: > 0 and <= MaxScopeLength } scope && !scope.Any(char.IsControl)
            ? scope
            : null;

    private static string? ReadString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String ? property.GetString() : null;

    private static bool TryReadLong(JsonElement element, string name, out long value)
    {
        value = 0;
        return element.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.Number && property.TryGetInt64(out value);
    }
}

/// <summary>
/// Eventi del gestore OAuth di Strava. Il ritorno si completa nella STESSA richiesta: <see cref="CreatingTicket"/> legge
/// atleta e token (in chiaro, solo in memoria), <see cref="TicketReceived"/> li salva cifrati, apre la sessione di identity e
/// reindirizza; <see cref="RemoteFailure"/> trasforma ogni rifiuto in un reindirizzamento a una pagina LOCALE. I token non
/// passano mai da un cookie (il cookie esterno <c>metrica.external</c> resta configurato come schema di accesso del gestore ma
/// non riceve nulla) ne' dal browser.
/// </summary>
internal sealed class StravaOAuthEvents(ILogger<Strava> logger) : OAuthEvents
{
    internal const string ModeKey = "metrica.strava.mode";
    internal const string UserKey = "metrica.strava.user";
    internal const string LoginMode = "login";
    internal const string LinkMode = "link";
    internal const string DeniedPath = "/accedi?error=strava-denied";
    internal const string UnavailablePath = "/accedi?error=strava-unavailable";

    // Errori del COLLEGAMENTO (modalita' link): l'utente e' nella sua sessione, torna al Profilo. Percorsi locali fissi,
    // costruiti solo da costanti (mai da input, da testo di Strava o dal returnUrl): lista chiusa di quattro codici.
    internal const string ProfileAlreadyLinkedPath = "/profilo?error=strava-already-linked";
    internal const string ProfileSessionPath = "/profilo?error=strava-session";
    internal const string ProfileDeniedPath = "/profilo?error=strava-denied";
    internal const string ProfileUnavailablePath = "/profilo?error=strava-unavailable";

    /// <summary>Chiave in <see cref="HttpContext.Items"/> con cui il gestore ricorda la modalita' quando lo scambio fallisce (le proprieta' dello <c>state</c> non arrivano a <see cref="RemoteFailure"/>).</summary>
    internal const string ModeItemKey = "metrica.strava.mode";

    private const string GrantItemKey = "metrica.strava.grant";

    public override Task CreatingTicket(OAuthCreatingTicketContext context)
    {
        var now = context.HttpContext.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow();
        context.HttpContext.Items[GrantItemKey] = StravaGrantReader.Read((context.TokenResponse.Response ?? throw new StravaUnavailableException()).RootElement, now);
        return base.CreatingTicket(context);
    }

    public override async Task TicketReceived(TicketReceivedContext context)
    {
        // Sempre: il ritorno e' completato qui, il framework non deve scrivere nulla nel cookie esterno.
        context.HandleResponse();

        var http = context.HttpContext;
        var grant = http.Items[GrantItemKey] as StravaGrant
            ?? throw new InvalidOperationException("Manca la risposta di Strava del ritorno.");
        http.Items.Remove(GrantItemKey);

        var link = IsLinkMode(context.Properties);
        // Il returnUrl e' nello state protetto (non falsificabile), ma lo si ricontrolla: mai un redirect aperto.
        var returnUrl = ReturnUrls.IsValid(context.ReturnUri) ? context.ReturnUri! : ReturnUrls.Root;
        var accounts = http.RequestServices.GetRequiredService<StravaAccounts>();
        var correlationId = StravaAccounts.RequireCorrelationId(http);

        if (link)
        {
            var userId = await SessionUserIdAsync(http);
            var startedBy = context.Properties!.Items.TryGetValue(UserKey, out var started) ? started : null;
            if (userId is null || !string.Equals(startedBy, userId.Value.ToString("D"), StringComparison.Ordinal))
            {
                // Nessuna sessione, o una sessione diversa da quella che ha avviato il collegamento (utente cambiato nel mezzo).

                http.Response.Redirect(ProfileSessionPath);
                return;
            }

            switch (await accounts.LinkAsync(userId.Value, grant, correlationId, http.RequestAborted))
            {
                case StravaLinkOutcome.AlreadyLinked:
                    http.Response.Redirect(ProfileAlreadyLinkedPath);
                    return;
                case StravaLinkOutcome.NoUser:
                    await http.SignOutAsync(IdentityConstants.ApplicationScheme);
                    http.Response.Redirect(ProfileSessionPath);
                    return;
            }

            logger.LogInformation("Strava collegato ({UserId}).", userId);
            http.Response.Redirect(returnUrl);
            return;
        }

        var signedIn = await accounts.SignInOrRegisterAsync(grant, correlationId, http.RequestAborted);
        if (signedIn is null)
        {
            // Account bloccato: nessuna sessione e nessuna modifica.
            http.Response.Redirect(DeniedPath);
            return;
        }

        await http.RequestServices.GetRequiredService<SignInManager<AppUser>>().SignInAsync(signedIn, isPersistent: true);
        http.Response.Redirect(returnUrl);
    }

    public override Task RemoteFailure(RemoteFailureContext context)
    {
        // Solo il tipo dell'errore nel log: il messaggio del framework puo' contenere parametri della richiesta di ritorno.
        var unavailable = context.Failure is StravaUnavailableException;
        if (unavailable)
        {
            logger.LogWarning("Strava non disponibile durante l'accesso ({ExceptionType}).", context.Failure!.GetType().Name);
        }
        else
        {
            logger.LogInformation("Accesso con Strava non completato ({ExceptionType}).", context.Failure?.GetType().Name);
        }

        var link = IsLinkMode(context.Properties)
            || (context.HttpContext.Items.TryGetValue(ModeItemKey, out var remembered) && remembered as string == LinkMode);
        context.Response.Redirect(link
            ? (unavailable ? ProfileUnavailablePath : ProfileDeniedPath)
            : (unavailable ? UnavailablePath : DeniedPath));
        context.HandleResponse();
        return Task.CompletedTask;
    }

    internal static bool IsLinkMode(AuthenticationProperties? properties) =>
        properties is not null && properties.Items.TryGetValue(ModeKey, out var mode) && mode == LinkMode;

    /// <summary>L'utente della sessione di identity (cookie <c>metrica.identity</c>, security stamp verificato), oppure <c>null</c>.</summary>
    private static async Task<Guid?> SessionUserIdAsync(HttpContext http)
    {
        var result = await http.AuthenticateAsync(IdentityConstants.ApplicationScheme);
        if (result is not { Succeeded: true, Principal: { } principal })
        {
            return null;
        }

        var users = http.RequestServices.GetRequiredService<UserManager<AppUser>>();
        return Guid.TryParse(users.GetUserId(principal), CultureInfo.InvariantCulture, out var id) ? id : null;
    }
}
