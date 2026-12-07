using System.Text.Json;
using Metrica.TestInfrastructure;

namespace Metrica.Identity.Tests;

/// <summary>
/// Canale interno di <c>identity</c> verso <c>ingestion</c> (strava-sync T03): host reale con il client <c>metrica-ingestion</c>
/// configurato, finto Strava, emittente di token di prova con la stessa chiave di firma dell'host (per i token con difetti) e
/// scorciatoie per le richieste. I token «veri» si chiedono a <c>/connect/token</c> con <c>client_credentials</c>.
/// </summary>
internal sealed class InternalSystem : IAsyncDisposable
{
    public const string IngestionClientId = "metrica-ingestion";

    public const string IngestionSecret = "test-only-ingestion-secret-0123456789";

    public const string InternalScope = "identity-internal";

    public const string InternalAudience = "metrica-identity";

    public const string SecretKey = "Identity:Clients:Ingestion:ClientSecret";

    /// <summary>
    /// Un solo emittente per processo, mai eliminato: la fabbrica dei provider di firma di IdentityModel mette in cache i provider per
    /// <c>kid</c> e la stessa chiave PEM darebbe, a un emittente nuovo, il provider (con la chiave RSA gia' eliminata) del precedente.
    /// </summary>
    private static readonly Lazy<TestTokenIssuer> SharedIssuer = new(() => new TestTokenIssuer(OidcTestValues.SigningPemValue, OidcTestValues.Issuer));

    private InternalSystem(StravaSystem strava)
    {
        Strava = strava;
    }

    public StravaSystem Strava { get; }

    /// <summary>Firma con la stessa chiave dell'host: i suoi token hanno l'issuer e la firma giusti, salvo il difetto richiesto.</summary>
    public TestTokenIssuer Issuer => SharedIssuer.Value;

    public AccountClient Http => Strava.Accounts.Client.NewSession();

    public string AdminConnectionString => Strava.AdminConnectionString;

    public LogCapture Logs => Strava.Logs;

    public static async Task<InternalSystem> StartAsync(
        TimescaleFixture db,
        NatsFixture nats,
        StravaAthleteScript? athlete = null,
        IReadOnlyDictionary<string, string?>? settings = null,
        bool ingestionClient = true)
    {
        // Il file appsettings.Development.json porta gia' un segreto dev_only_*: «senza client» vuol dire svuotarlo esplicitamente.
        var merged = new Dictionary<string, string?> { [SecretKey] = ingestionClient ? IngestionSecret : string.Empty };

        foreach (var (key, value) in settings ?? new Dictionary<string, string?>())
        {
            merged[key] = value;
        }

        var strava = await StravaSystem.StartAsync(db, nats, athlete: athlete, settings: merged);
        return new InternalSystem(strava);
    }

    /// <summary>Richiesta a <c>/connect/token</c> (per default <c>client_credentials</c> del client di ingestion con lo scope interno).</summary>
    public Task<Reply> RequestTokenAsync(
        string clientId = IngestionClientId,
        string? secret = IngestionSecret,
        string? scope = InternalScope,
        string grantType = "client_credentials",
        AccountClient? client = null)
    {
        var form = new Dictionary<string, string> { ["grant_type"] = grantType, ["client_id"] = clientId };
        if (secret is not null)
        {
            form["client_secret"] = secret;
        }

        if (scope is not null)
        {
            form["scope"] = scope;
        }

        return OidcFlow.TokenRequestAsync(client ?? Http, form);
    }

    /// <summary>Un access token di servizio vero, emesso dal server.</summary>
    public async Task<string> ServiceTokenAsync() => OidcFlow.ParseTokens(await RequestTokenAsync()).AccessToken;

    public static (string, string) Bearer(string? token) => ("Authorization", "Bearer " + token);

    private static (string, string)[] Auth(string? token) => token is null ? [] : [Bearer(token)];

    public Task<Reply> TokensAsync(object? body, string? token, AccountClient? client = null) =>
        (client ?? Http).PostAsync("/internal/strava/tokens", body, Auth(token));

    public Task<Reply> TokensAsync(Guid userId, string? token, AccountClient? client = null) => TokensAsync(new { userId }, token, client);

    public Task<Reply> AthleteAsync(string athleteId, string? token, AccountClient? client = null) =>
        (client ?? Http).GetAsync("/internal/strava/athletes/" + athleteId, Auth(token));

    public Task<Reply> AthleteAsync(long athleteId, string? token) =>
        AthleteAsync(athleteId.ToString(System.Globalization.CultureInfo.InvariantCulture), token);

    public Task<Reply> DeauthorizedAsync(object? body, string? token, AccountClient? client = null) =>
        (client ?? Http).PostAsync("/internal/strava/deauthorized", body, Auth(token));

    public Task<Reply> DeauthorizedAsync(long athleteId, string? token) => DeauthorizedAsync(new { athleteId }, token);

    /// <summary>Stato, lunghezza dei due token cifrati e scadenza della riga di collegamento dell'utente.</summary>
    public async Task<(string Status, int AccessBytes, int RefreshBytes)> ConnectionAsync(Guid userId)
    {
        await using var connection = new Npgsql.NpgsqlConnection(AdminConnectionString);
        await connection.OpenAsync();
        await using var command = new Npgsql.NpgsqlCommand(
            "SELECT status, length(access_token_enc), length(refresh_token_enc) FROM identity.strava_connections WHERE user_id = @v",
            connection);
        command.Parameters.AddWithValue("v", userId);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync(), "la riga di collegamento non esiste");
        return (reader.GetString(0), reader.GetInt32(1), reader.GetInt32(2));
    }

    /// <summary>Sposta la scadenza dell'access token a <paramref name="fromNow"/> da adesso.</summary>
    public Task SetExpiryAsync(Guid userId, TimeSpan fromNow) =>
        AccountsDb.ExecuteAsync(
            AdminConnectionString,
            "UPDATE identity.strava_connections SET expires_at = @at WHERE user_id = @id",
            ("at", DateTimeOffset.UtcNow.Add(fromNow)),
            ("id", userId));

    public async Task<int> LinkedEventsAsync(Guid userId) =>
        (await AccountsDb.OutboxOfUserAsync(AdminConnectionString, userId)).Count(e => e.Type == Metrica.Contracts.EventNames.ConnectionLinked);

    public async Task<int> EventsOfTypeAsync(Guid userId, string type) =>
        (await AccountsDb.OutboxOfUserAsync(AdminConnectionString, userId)).Count(e => e.Type == type);

    public async ValueTask DisposeAsync()
    {
        await Strava.DisposeAsync();
    }
}

/// <summary>Letture del corpo di una risposta degli endpoint interni.</summary>
internal static class InternalReplies
{
    public static IReadOnlyList<string> PropertyNames(this Reply reply) =>
        [.. reply.Json().EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal)];

    public static string Problem(string code) => "urn:metrica:problem:" + code;

    public static JsonElement Payload(string jwt) => Tokens.Payload(jwt);
}
