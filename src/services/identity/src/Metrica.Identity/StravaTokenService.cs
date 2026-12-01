using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Metrica.Identity;

/// <summary>
/// Esito di <see cref="StravaTokenService.GetValidAccessTokenAsync"/>: un tipo chiuso, cosi' chi lo usa (gli endpoint interni, T03)
/// gestisce ogni caso. Nessun caso porta testo di Strava, indirizzi o errori.
/// </summary>
internal abstract record StravaTokenResult
{
    private StravaTokenResult()
    {
    }

    /// <summary>L'access token e' valido (e vale ancora oltre il margine di rinnovo). Il token e' IN CHIARO: mai in un log.</summary>
    public sealed record Success(string AccessToken, long AthleteId, string Scope, DateTimeOffset ExpiresAt) : StravaTokenResult
    {
        public override string ToString() => nameof(Success);
    }

    /// <summary>L'utente non ha un collegamento Strava.</summary>
    public sealed record NotLinked : StravaTokenResult;

    /// <summary>Strava ha rifiutato in modo definitivo il rinnovo (o lo aveva gia' fatto): l'utente deve ricollegare.</summary>
    public sealed record ReauthRequired : StravaTokenResult;

    /// <summary>Strava (429, 5xx, rete, tempo scaduto, corpo anomalo) o la configurazione non permettono il rinnovo ora: si riprova, lo stato non cambia.</summary>
    public sealed record TemporarilyUnavailable : StravaTokenResult;
}

/// <summary>Esito di una chiamata di rinnovo a Strava.</summary>
internal enum StravaRefreshStatus
{
    Succeeded,

    /// <summary>400 o 401: il refresh token non vale piu' (revocato, gia' ruotato, app disautorizzata).</summary>
    Rejected,

    /// <summary>Ogni altro caso: 429, 5xx, altri 4xx e 3xx, rete, tempo scaduto, risposta troppo grande o anomala.</summary>
    Unavailable,
}

/// <summary>Risposta di <see cref="StravaRefreshClient"/>: i token solo se <see cref="StravaRefreshStatus.Succeeded"/>.</summary>
internal sealed record StravaRefreshReply(StravaRefreshStatus Status, StravaRefreshedTokens? Tokens = null)
{
    public override string ToString() => nameof(StravaRefreshReply) + ":" + Status;
}

/// <summary>
/// Chiamata di rinnovo a Strava (<c>grant_type=refresh_token</c> sul <c>TokenEndpoint</c>). <c>HttpClient</c> proprio, creato qui e non
/// dalla fabbrica (la fabbrica registrerebbe l'indirizzo di ogni richiesta): tempo massimo di 10 secondi, nessun redirect, nessun
/// cookie e tetto di 1 MiB sulla risposta (come il gestore delle chiavi, DEC-020 di identity). Nessun corpo, indirizzo o token in
/// un log o in un'eccezione: il chiamante vede solo lo <see cref="StravaRefreshStatus"/>.
/// </summary>
internal sealed class StravaRefreshClient : IDisposable
{
    /// <summary>Tetto della risposta di Strava: oltre, la richiesta fallisce (e' un caso <see cref="StravaRefreshStatus.Unavailable"/>).</summary>
    public const int MaxResponseBytes = 1024 * 1024;

    public static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(10);

    private readonly HttpClient _http = new(
        new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, ConnectTimeout = TimeSpan.FromSeconds(5), PooledConnectionLifetime = TimeSpan.FromMinutes(5) },
        disposeHandler: true)
    {
        Timeout = RequestTimeout,
        MaxResponseContentBufferSize = MaxResponseBytes,
    };

    /// <summary>
    /// Chiede un nuovo access token. L'annullamento del chiamante si propaga; il tempo scaduto no (e' <c>Unavailable</c>).
    /// Il segreto dell'applicazione e il refresh token viaggiano solo nel corpo del POST.
    /// </summary>
    public async Task<StravaRefreshReply> RefreshAsync(StravaOptions options, string refreshToken, DateTimeOffset now, CancellationToken ct)
    {
        var form = new Dictionary<string, string>
        {
            ["client_id"] = options.ClientId!.Trim(),
            ["client_secret"] = options.ClientSecret!.Trim(),
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = refreshToken,
        };
        using var request = new HttpRequestMessage(HttpMethod.Post, options.TokenEndpoint) { Content = new FormUrlEncodedContent(form) };
        request.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("application/json"));

        try
        {
            using var response = await _http.SendAsync(request, ct);
            var status = (int)response.StatusCode;
            if (status is StatusCodes.Status400BadRequest or StatusCodes.Status401Unauthorized)
            {
                return new StravaRefreshReply(StravaRefreshStatus.Rejected);
            }

            if (!response.IsSuccessStatusCode)
            {
                return new StravaRefreshReply(StravaRefreshStatus.Unavailable);
            }

            var body = await response.Content.ReadAsStringAsync(ct);
            using var document = JsonDocument.Parse(body);
            return new StravaRefreshReply(StravaRefreshStatus.Succeeded, StravaGrantReader.ReadRefresh(document.RootElement, now));
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or JsonException or StravaUnavailableException
                                              or TaskCanceledException or InvalidOperationException
                                          && !ct.IsCancellationRequested)
        {
            // Irraggiungibile, connessione interrotta, tempo scaduto, risposta oltre il tetto o che non e' il JSON atteso.
            return new StravaRefreshReply(StravaRefreshStatus.Unavailable);
        }
    }

    public void Dispose() => _http.Dispose();
}

/// <summary>
/// Custodia e rinnovo dei token Strava di un utente (REQ-001, REQ-002, DEC-002, DEC-007). <see cref="GetValidAccessTokenAsync"/>
/// restituisce un access token che non scade entro <c>Strava:TokenRefreshMarginSeconds</c>: se serve lo rinnova presso Strava e
/// salva IN UNA TRANSAZIONE entrambi i token cifrati (Strava ruota il refresh token: perdere il nuovo vorrebbe dire perdere il
/// collegamento), la scadenza e, se restituito, lo scope. Il rinnovo di un utente e' serializzato con un blocco consultivo
/// (<see cref="AccountLocks.ForStravaTokens"/>): chi arriva dopo rilegge la riga aggiornata e NON chiama Strava. Un rifiuto
/// definitivo (400/401) imposta <see cref="StravaConnectionStatus.ReauthRequired"/> e chiude la strada ad altri tentativi fino al
/// ricollegamento; ogni altro fallimento e' temporaneo e non cambia nulla. Nessun log contiene token, risposte o indirizzi.
/// </summary>
internal sealed class StravaTokenService(
    IdentityDbContext db,
    TokenProtector protector,
    StravaRefreshClient client,
    IOptions<StravaOptions> options,
    TimeProvider time,
    ILogger<StravaTokenService> logger)
{
    private static readonly StravaTokenResult NotLinked = new StravaTokenResult.NotLinked();
    private static readonly StravaTokenResult ReauthRequired = new StravaTokenResult.ReauthRequired();
    private static readonly StravaTokenResult TemporarilyUnavailable = new StravaTokenResult.TemporarilyUnavailable();

    public async Task<StravaTokenResult> GetValidAccessTokenAsync(Guid userId, CancellationToken ct)
    {
        // Via rapida, senza blocco ne' transazione: il caso normale (token ancora valido) non costa nulla in piu'.
        var first = await db.StravaConnections.AsNoTracking().SingleOrDefaultAsync(c => c.UserId == userId, ct);
        if (Evaluate(first) is { } ready)
        {
            return ready;
        }

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await AccountLocks.AcquireAsync(db, AccountLocks.ForStravaTokens(userId), ct);

        // Dopo il blocco la riga si rilegge: un rinnovo concorrente potrebbe averla gia' aggiornata (o il collegamento cambiato).
        var connection = await db.StravaConnections.SingleOrDefaultAsync(c => c.UserId == userId, ct);
        if (Evaluate(connection) is { } already)
        {
            return already;
        }

        var settings = options.Value;
        if (!settings.IsConfigured)
        {
            logger.LogWarning("Rinnovo dei token Strava impossibile: l'applicazione Strava non e' configurata.");
            return TemporarilyUnavailable;
        }

        string refreshToken;
        try
        {
            refreshToken = protector.Unprotect(connection!.RefreshTokenEnc, connection.KeyId, $"strava:{userId:D}:refresh");
        }
        catch (TokenProtectionException)
        {
            logger.LogError("Il refresh token Strava di un utente non si decifra.");
            return TemporarilyUnavailable;
        }

        var reply = await client.RefreshAsync(settings, refreshToken, time.GetUtcNow(), ct);

        // Da qui in poi niente token della richiesta: Strava ha gia' ruotato il refresh token, e non salvare l'esito lascerebbe
        // l'utente con un token morto.
        switch (reply.Status)
        {
            case StravaRefreshStatus.Succeeded:
                var tokens = reply.Tokens!;
                StravaAccounts.ApplyTokens(protector, connection, tokens.AccessToken, tokens.RefreshToken, tokens.ExpiresAt, tokens.Scope);
                await db.SaveChangesAsync(CancellationToken.None);
                await transaction.CommitAsync(CancellationToken.None);
                return new StravaTokenResult.Success(tokens.AccessToken, connection.AthleteId, connection.Scope, connection.ExpiresAt);

            case StravaRefreshStatus.Rejected:
                connection.Status = StravaConnectionStatus.ReauthRequired;
                await db.SaveChangesAsync(CancellationToken.None);
                await transaction.CommitAsync(CancellationToken.None);
                logger.LogWarning("Strava ha rifiutato il rinnovo dei token: il collegamento va rifatto ({UserId}).", userId);
                return ReauthRequired;

            default:
                logger.LogWarning("Strava non e' disponibile per il rinnovo dei token.");
                return TemporarilyUnavailable;
        }
    }

    /// <summary>
    /// Revoca notificata da Strava (DEC-019): la connessione dell'atleta diventa <see cref="StravaConnectionStatus.ReauthRequired"/> e i
    /// suoi token cifrati si CANCELLANO (colonne vuote: non servono piu' e un'autorizzazione revocata non deve lasciarne). Idempotente.
    /// Restituisce <c>false</c> se nessun utente ha collegato l'atleta. Il blocco dei token e' l'ULTIMO (qui l'unico): un rinnovo in corso
    /// finisce prima e questa operazione vince; un ricollegamento che arriva dopo ripristina tutto e pubblica <c>ConnectionLinked</c>.
    /// Non pubblica eventi (la revoca la conosce gia' chi chiama) e non registra nulla: nessun id utente o atleta in un log.
    /// </summary>
    public async Task<bool> DeauthorizeAsync(long athleteId, CancellationToken ct)
    {
        // L'utente si ricava prima (per sapere quale blocco prendere) e si ricontrolla dopo il blocco: se nel frattempo l'atleta e'
        // passato a un altro utente (scollegamento e nuovo collegamento) si riparte con il blocco giusto.
        for (var attempt = 0; attempt < 3; attempt++)
        {
            db.ChangeTracker.Clear();
            var userId = await db.StravaConnections.AsNoTracking()
                .Where(c => c.AthleteId == athleteId)
                .Select(c => (Guid?)c.UserId)
                .SingleOrDefaultAsync(ct);
            if (userId is null)
            {
                return false;
            }

            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            await AccountLocks.AcquireAsync(db, AccountLocks.ForStravaTokens(userId.Value), ct);

            var connection = await db.StravaConnections.SingleOrDefaultAsync(c => c.AthleteId == athleteId, ct);
            if (connection is null)
            {
                return false;
            }

            if (connection.UserId != userId)
            {
                continue;
            }

            connection.Status = StravaConnectionStatus.ReauthRequired;
            connection.AccessTokenEnc = [];
            connection.RefreshTokenEnc = [];
            await db.SaveChangesAsync(CancellationToken.None);
            await transaction.CommitAsync(CancellationToken.None);
            return true;
        }

        throw new InvalidOperationException("Il collegamento dell'atleta cambia in continuazione: revoca non applicata.");
    }

    /// <summary>
    /// Il risultato che non richiede un rinnovo (nessun collegamento, da ricollegare, token ancora valido oltre il margine), oppure
    /// <c>null</c> se bisogna rinnovare.
    /// </summary>
    private StravaTokenResult? Evaluate(StravaConnection? connection)
    {
        if (connection is null)
        {
            return NotLinked;
        }

        if (connection.Status == StravaConnectionStatus.ReauthRequired)
        {
            return ReauthRequired;
        }

        var margin = TimeSpan.FromSeconds(options.Value.TokenRefreshMarginSeconds);
        if (connection.ExpiresAt <= time.GetUtcNow() + margin)
        {
            return null;
        }

        try
        {
            var access = protector.Unprotect(connection.AccessTokenEnc, connection.KeyId, $"strava:{connection.UserId:D}:access");
            return new StravaTokenResult.Success(access, connection.AthleteId, connection.Scope, connection.ExpiresAt);
        }
        catch (TokenProtectionException)
        {
            logger.LogError("L'access token Strava di un utente non si decifra.");
            return TemporarilyUnavailable;
        }
    }
}
