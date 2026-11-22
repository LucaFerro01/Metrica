using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

namespace Metrica.ServiceDefaults;

/// <summary>
/// Fornisce a JwtBearer l'issuer fisso (<c>Auth:Issuer</c>) e le chiavi pubbliche di <c>identity</c>, lette da
/// <c>&lt;Auth:BackchannelAddress&gt;/.well-known/jwks</c> senza passare dal documento di discovery (DEC-006).
/// <list type="bullet">
/// <item>Cache di 5 minuti.</item>
/// <item>Ricarica quando il chiamante segnala un <c>kid</c> sconosciuto (<see cref="RequestRefresh"/>), ma non piu' di una
/// volta ogni 30 secondi: la richiesta che ha portato il <c>kid</c> nuovo puo' essere rifiutata, le successive riescono, e
/// un flusso di token con <c>kid</c> inventati non diventa un flusso di richieste verso <c>identity</c>.</item>
/// <item>Se il download fallisce (rete, stato HTTP, JSON non valido, nessuna chiave RSA) restano le chiavi in cache; senza
/// chiavi restituisce una configurazione con l'issuer e nessuna chiave: nessun token puo' essere verificato e JwtBearer
/// risponde 401, mai accesso. (Non lancia: JwtBearer chiama il gestore fuori dalla sua gestione degli errori e un'eccezione
/// diventerebbe un 500.)</item>
/// <item>Timeout di 5 secondi, risposta letta con un tetto di 1 MiB, nessun redirect seguito (vedi <see cref="CreateHttpClient"/>).
/// Un documento con una chiave RSA malformata o debole (meno di 2048 bit) e' rifiutato per intero: restano le chiavi precedenti.
/// Cache e intervalli sono misurati con l'orologio monotono (<see cref="TimeProvider.GetTimestamp"/>).</item>
/// <item>L'indirizzo (che puo' contenere credenziali) e le eccezioni di rete non sono mai registrati
/// nei log: solo il tipo di errore.</item>
/// </list>
/// </summary>
public sealed class JwksConfigurationManager : IConfigurationManager<OpenIdConnectConfiguration>, IDisposable
{
    public const string JwksPath = "/.well-known/jwks";

    public static readonly TimeSpan CacheLifetime = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan MinimumReloadInterval = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan DefaultRequestTimeout = TimeSpan.FromSeconds(5);

    /// <summary>Tetto alla dimensione della risposta (1 MiB): un documento di chiavi e' di poche centinaia di byte.</summary>
    public const int MaxResponseBytes = 1024 * 1024;

    private const int MinimumRsaKeyBits = 2048;

    // Senza chiavi in cache ogni richiesta avrebbe bisogno di un download: questo intervallo evita una raffica di
    // tentativi (ciascuno fino a 5 s) contro un servizio che non risponde.
    private static readonly TimeSpan RetryIntervalWithoutKeys = TimeSpan.FromSeconds(1);

    private readonly string _issuer;
    private readonly Uri _jwksAddress;
    private readonly HttpClient _httpClient;
    private readonly bool _disposeHttpClient;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly TimeSpan _requestTimeout;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private Snapshot? _snapshot;
    private long? _lastAttempt; // marca temporale monotona di fine dell'ultimo tentativo, riuscito o no
    private volatile bool _refreshRequested;

    /// <param name="options">Opzioni <c>Auth</c> gia' convalidate.</param>
    /// <param name="httpClient">Client per il download; l'interruzione a <paramref name="requestTimeout"/> e' applicata dal gestore.</param>
    /// <param name="time">Orologio (iniettabile per provare cache e intervalli senza attese).</param>
    /// <param name="logger">Registro: riceve solo il tipo dell'errore, mai indirizzo, risposta o eccezione.</param>
    /// <param name="requestTimeout">Timeout del download, <see cref="DefaultRequestTimeout"/> se assente.</param>
    /// <param name="disposeHttpClient">Se <c>true</c> il client e' rilasciato insieme al gestore.</param>
    public JwksConfigurationManager(
        AuthOptions options,
        HttpClient httpClient,
        TimeProvider time,
        ILogger logger,
        TimeSpan? requestTimeout = null,
        bool disposeHttpClient = false)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(logger);

        // Solo la forma: la politica sul trasporto (https o loopback fuori da Development) e' applicata all'avvio da
        // AuthOptions.Load(configuration, development).
        var errors = options.Validate(development: true);
        if (errors.Count > 0)
        {
            throw new ArgumentException(string.Join(' ', errors), nameof(options));
        }

        _issuer = options.Issuer!;
        _jwksAddress = BuildJwksAddress(options.BackchannelAddress!);
        _httpClient = httpClient;
        _disposeHttpClient = disposeHttpClient;
        _time = time;
        _logger = logger;
        _requestTimeout = requestTimeout ?? DefaultRequestTimeout;
    }

    public async Task<OpenIdConnectConfiguration> GetConfigurationAsync(CancellationToken cancel)
    {
        var snapshot = Volatile.Read(ref _snapshot);
        if (snapshot is not null && !_refreshRequested && _time.GetElapsedTime(snapshot.FetchedAt) < CacheLifetime)
        {
            return snapshot.Configuration;
        }

        if (snapshot is null)
        {
            await _gate.WaitAsync(cancel); // senza chiavi non c'e' altro da fare che attendere il download in corso
        }
        else if (!await _gate.WaitAsync(0, cancel))
        {
            return snapshot.Configuration; // con chiavi in cache chi trova un download in corso usa quelle che ha
        }

        try
        {
            return await ReloadIfNeededAsync(cancel);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Segnala un <c>kid</c> sconosciuto: ricarica alla prossima richiesta, se sono passati almeno 30 s dall'ultimo tentativo.</summary>
    public void RequestRefresh() => _refreshRequested = true;

    public void Dispose()
    {
        _gate.Dispose();
        if (_disposeHttpClient)
        {
            _httpClient.Dispose();
        }
    }

    private async Task<OpenIdConnectConfiguration> ReloadIfNeededAsync(CancellationToken cancel)
    {
        var snapshot = _snapshot;
        var sinceLastAttempt = _lastAttempt is { } last ? _time.GetElapsedTime(last) : TimeSpan.MaxValue;

        if (snapshot is null)
        {
            if (sinceLastAttempt < RetryIntervalWithoutKeys)
            {
                return NoKeys();
            }
        }
        else
        {
            var expired = _time.GetElapsedTime(snapshot.FetchedAt) >= CacheLifetime;
            if (!expired && !_refreshRequested)
            {
                return snapshot.Configuration; // ricaricata nel frattempo da un'altra richiesta
            }

            if (sinceLastAttempt < MinimumReloadInterval)
            {
                return snapshot.Configuration; // troppo presto: la richiesta di ricarica resta in attesa
            }
        }

        // La richiesta di ricarica si azzera PRIMA del download: una arrivata mentre scarica non va persa.
        var refreshWasRequested = _refreshRequested;
        _refreshRequested = false;
        var started = _time.GetTimestamp();
        try
        {
            var configuration = await DownloadAsync(cancel);
            Volatile.Write(ref _snapshot, new Snapshot(configuration, started));
            _lastAttempt = _time.GetTimestamp();
            return configuration;
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            // Il chiamante ha rinunciato: non e' un errore del servizio e non fa scattare l'attesa.
            // Solo se c'era una richiesta la si rimette: una scrittura di `false` potrebbe cancellarne una arrivata nel frattempo.
            if (refreshWasRequested)
            {
                _refreshRequested = true;
            }

            throw;
        }
        catch (Exception ex)
        {
            // Il tempo del tentativo e' quello di DOPO il fallimento: un download appeso fino al timeout non deve lasciare
            // gia' scaduto l'intervallo minimo, altrimenti ogni richiesta in coda ne farebbe uno proprio.
            _lastAttempt = _time.GetTimestamp();
            _logger.LogWarning(
                "Download delle chiavi di firma non riuscito ({ErrorKind}); {Fallback}.",
                DescribeFailure(ex),
                snapshot is null ? "nessuna chiave disponibile, richieste rifiutate" : "restano in uso le chiavi in cache");

            return snapshot?.Configuration ?? NoKeys();
        }
    }

    private async Task<OpenIdConnectConfiguration> DownloadAsync(CancellationToken cancel)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        timeout.CancelAfter(_requestTimeout);

        using var request = new HttpRequestMessage(HttpMethod.Get, _jwksAddress);
        if (_jwksAddress.Scheme == Uri.UriSchemeHttp)
        {
            // DEC-022: identity (OpenIddict) fuori da Development accetta solo richieste viste come https; sul canale interno
            // http (ammesso solo su loopback, DEC-020) lo si dichiara con l'intestazione, di cui identity si fida solo dai
            // proxy fidati. Con https non si aggiunge nulla.
            request.Headers.TryAddWithoutValidation("X-Forwarded-Proto", "https");
        }

        using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        response.EnsureSuccessStatusCode(); // anche un 3xx e' un errore: i redirect non si seguono
        var json = await ReadLimitedAsync(response.Content, timeout.Token);

        var keySet = new JsonWebKeySet(json);
        var configuration = new OpenIdConnectConfiguration { Issuer = _issuer };
        // Le chiavi si costruiscono tutte prima di accettare il documento: una malformata lo fa rifiutare per intero.
        foreach (var key in keySet.Keys.Where(IsRsaSigningKey))
        {
            configuration.SigningKeys.Add(ToRsaSecurityKey(key));
        }

        return configuration.SigningKeys.Count > 0
            ? configuration
            : throw new InvalidOperationException("Il documento non contiene chiavi RSA di firma.");
    }

    /// <summary>
    /// Client HTTP per il download delle chiavi, con la configurazione di produzione: nessun redirect seguito (un redirect
    /// potrebbe portare verso un indirizzo non fidato) e timeout di <see cref="DefaultRequestTimeout"/>. Il tetto di
    /// <see cref="MaxResponseBytes"/> e' applicato dal gestore. <paramref name="handler"/> solo per i test.
    /// </summary>
    public static HttpClient CreateHttpClient(HttpMessageHandler? handler = null) =>
        new(handler ?? new SocketsHttpHandler { AllowAutoRedirect = false, PooledConnectionLifetime = TimeSpan.FromMinutes(2) })
        {
            Timeout = DefaultRequestTimeout,
        };

    private static async Task<string> ReadLimitedAsync(HttpContent content, CancellationToken cancel)
    {
        if (content.Headers.ContentLength > MaxResponseBytes)
        {
            throw new InvalidDataException("Risposta oltre il tetto.");
        }

        await using var stream = await content.ReadAsStreamAsync(cancel);
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await stream.ReadAsync(chunk, cancel)) > 0)
        {
            if (buffer.Length + read > MaxResponseBytes)
            {
                throw new InvalidDataException("Risposta oltre il tetto.");
            }

            buffer.Write(chunk, 0, read);
        }

        return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }

    private static RsaSecurityKey ToRsaSecurityKey(JsonWebKey key)
    {
        if (string.IsNullOrEmpty(key.N) || string.IsNullOrEmpty(key.E))
        {
            throw new InvalidDataException("Chiave RSA senza modulo o esponente.");
        }

        var parameters = new RSAParameters
        {
            Modulus = Base64UrlEncoder.DecodeBytes(key.N),
            Exponent = Base64UrlEncoder.DecodeBytes(key.E),
        };
        // Lunghezza vera in bit (gli zeri iniziali del modulo non contano: la lunghezza in byte li conterebbe).
        if (new System.Numerics.BigInteger(parameters.Modulus, isUnsigned: true, isBigEndian: true).GetBitLength() < MinimumRsaKeyBits)
        {
            throw new InvalidDataException("Chiave RSA troppo debole.");
        }

        using (var probe = RSA.Create())
        {
            probe.ImportParameters(parameters); // lancia se i parametri non sono una chiave RSA valida
        }

        return new RsaSecurityKey(parameters) { KeyId = key.Kid };
    }

    // Solo RS256 e' ammesso (ValidAlgorithms): chiavi di altro tipo o di cifratura non entrano nell'insieme.
    private static bool IsRsaSigningKey(JsonWebKey key) =>
        key.Kty == JsonWebAlgorithmsKeyTypes.RSA && (key.Use is null or "" or JsonWebKeyUseNames.Sig);

    private static string DescribeFailure(Exception exception) => exception switch
    {
        OperationCanceledException => "timeout",
        _ => exception.GetType().Name,
    };

    private OpenIdConnectConfiguration NoKeys() => new() { Issuer = _issuer };

    private static Uri BuildJwksAddress(string backchannelAddress)
    {
        var builder = new UriBuilder(backchannelAddress);
        builder.Path = builder.Path.TrimEnd('/') + JwksPath;
        return builder.Uri;
    }

    private sealed record Snapshot(OpenIdConnectConfiguration Configuration, long FetchedAt);
}
