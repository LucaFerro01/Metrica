using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using NATS.Client.Core;
using NATS.Client.JetStream;
using Metrica.IntegrationTests.Files;
using Metrica.IntegrationTests.Hosting;
using Metrica.Messaging;
using Metrica.TestInfrastructure;

namespace Metrica.IntegrationTests.Support;

/// <summary>Variazioni di configurazione di uno scenario.</summary>
internal sealed record SystemOptions
{
    /// <summary>Impostazioni aggiuntive di activities (ad esempio <c>Consumers:ActivityImported:MaxDeliver</c>).</summary>
    public IReadOnlyDictionary<string, string> Activities { get; init; } = new Dictionary<string, string>();

    /// <summary>Impostazioni aggiuntive di ingestion.</summary>
    public IReadOnlyDictionary<string, string> Ingestion { get; init; } = new Dictionary<string, string>();

    /// <summary>Impostazioni aggiuntive di identity (ad esempio <c>Identity:Lockout:Minutes</c>, <c>Identity:RateLimit:PermitPerMinute</c>).</summary>
    public IReadOnlyDictionary<string, string> Identity { get; init; } = new Dictionary<string, string>();

    /// <summary>Impostazioni aggiuntive del gateway (ad esempio <c>Bff:Session:RefreshLeadSeconds</c>).</summary>
    public IReadOnlyDictionary<string, string> Gateway { get; init; } = new Dictionary<string, string>();

    /// <summary>
    /// Se vero (predefinito) lo scenario parte con un utente reale registrato e con la sessione aperta
    /// (<see cref="EndToEndSystem.Session"/>, <see cref="EndToEndSystem.UserId"/>); se falso la sessione esiste ma e' anonima.
    /// </summary>
    public bool SignInDefaultUser { get; init; } = true;

    /// <summary>
    /// Se vero identity e' configurato con un finto Strava in processo (<see cref="EndToEndSystem.Strava"/>: indirizzi
    /// <c>Strava:AuthorizationEndpoint</c>/<c>TokenEndpoint</c> del finto, client id e secret di prova). Se falso l'accesso con Strava
    /// non e' disponibile, come in uno sviluppo senza segreti (REQ-013).
    /// </summary>
    public bool Strava { get; init; }

    /// <summary>
    /// Se vero (strava-sync T14) il sistema e' configurato per la sincronizzazione Strava con i servizi veri: finto Strava
    /// (implica <see cref="Strava"/>), client di servizio <c>metrica-ingestion</c> di identity con un segreto di prova e ingestion che lo
    /// usa (<c>Identity:*</c>), <c>Strava:ApiBaseUrl</c> verso il finto, <c>Strava:Webhook:{PathSecret,VerifyToken,SubscriptionId}</c> di
    /// prova (valori casuali, registrati tra quelli che i log non devono contenere), <c>Sync:Enabled=true</c> con tempi brevi. La rotta
    /// pubblica del webhook e' quella reale del gateway (<c>/webhooks/strava/{segreto}</c>, <see cref="EndToEndSystem.Webhook"/>).
    /// </summary>
    public bool StravaSync { get; init; }

    /// <summary>
    /// Se vero il sistema comprende anche il servizio VERO <c>analytics</c> (quinto servizio, ruolo <c>analytics_svc</c>) e il cluster
    /// <c>analytics</c> del gateway punta ad esso; se falso il cluster punta a 127.0.0.1:1 (dove non ascolta nessuno: il gateway di prova non
    /// instrada mai verso la porta di sviluppo 5084) e gli scenari che non lo riguardano restano come prima. Il ricalcolo in background e' ACCESO
    /// con parametri veloci (vedi <see cref="AnalyticsSettings"/>).
    /// </summary>
    public bool Analytics { get; init; }

    /// <summary>
    /// Con <see cref="Analytics"/>: analytics NON parte con il sistema ma su richiesta (<see cref="EndToEndSystem.StartAnalyticsAsync"/>), sulla porta
    /// gia' scelta e scritta nel cluster del gateway: serve a provare la ripubblicazione dello storico (le attivita' esistono PRIMA di analytics).
    /// </summary>
    public bool AnalyticsDeferred { get; init; }

    /// <summary>Impostazioni aggiuntive di analytics (ad esempio <c>Recompute:BatchSize</c>, <c>Consumers:ActivityStored:MaxDeliver</c>).</summary>
    public IReadOnlyDictionary<string, string> AnalyticsSettings { get; init; } = new Dictionary<string, string>();

    /// <summary>
    /// Se vero il sistema comprende anche il servizio VERO <c>training-plan</c> (ruolo <c>training_plan_svc</c>, schema <c>training_plan</c>, tre consumatori
    /// durevoli) e il cluster <c>training-plan</c> del gateway punta ad esso; se falso il cluster punta a 127.0.0.1:1 (il gateway di prova non instrada
    /// mai verso la porta di sviluppo 5085). Il servizio chiama analytics (<c>Analytics:InternalAddress</c>) per soglie, zone e carico: con
    /// <see cref="Analytics"/> e' quello vero, senza e' un indirizzo dove non ascolta nessuno (le letture degradano).
    /// </summary>
    public bool TrainingPlan { get; init; }

    /// <summary>Impostazioni aggiuntive di training-plan (ad esempio <c>Analytics:TimeoutSeconds</c>).</summary>
    public IReadOnlyDictionary<string, string> TrainingPlanSettings { get; init; } = new Dictionary<string, string>();
}

/// <summary>
/// Lo scenario di un test: contenitori reali (TimescaleDB, NATS della fixture) e i servizi reali in processo su Kestrel: QUATTRO di
/// norma (identity, ingestion, activities con porta effimera; il gateway su una porta preallocata, perche' l'issuer dei token e l'origine
/// pubblica la contengono), CINQUE con <see cref="SystemOptions.Analytics"/> (analytics, porta effimera) e SEI aggiungendo <see cref="SystemOptions.TrainingPlan"/> (training-plan, porta effimera). Il gateway ha le destinazioni YARP
/// sovrascritte con gli indirizzi reali degli altri.
/// </summary>
/// <remarks>
/// <para><b>Isolamento.</b> La collection xUnit non e' parallela e ogni scenario parte da uno stato noto: NATS riavviato se
/// fermo, consumatore durevole cancellato, <c>EVENTS</c> e <c>DLQ</c> svuotati, tabelle di ingestion e activities con
/// <c>TRUNCATE</c> (come superutente, prima di avviare gli host). Lo schema <c>identity</c> NON si azzera: l'utente dello scenario
/// (<see cref="UserId"/>, registrato davvero con email casuale unica) e' nuovo a ogni scenario e i file hanno contenuto proprio
/// (seme = GUID), quindi nemmeno lo stato residuo di un test fallito puo' influenzare gli altri. Alla fine gli host si fermano
/// per primi, poi NATS viene ripristinato e svuotato.</para>
/// <para><b>Configurazione.</b> Ogni servizio riceve i propri appsettings REALI (vedi <see cref="ServiceConfiguration"/>), le
/// stringhe di connessione del RUOLO vero (<c>identity_svc</c>, <c>ingestion_svc</c>, <c>activities_svc</c>), l'URL del NATS
/// della fixture e <c>Kestrel:Endpoints:Http:Url = http://127.0.0.1:0</c> (il gateway la porta preallocata): mai le porte
/// 5080-5083 ne' lo stack di compose. NESSUN <c>Dev:UserId</c>: con <c>Dev:UserId</c> lo schema JWT dei due servizi non
/// esisterebbe. Il test sceglie la chiave di firma (<see cref="Tokens"/>) e la passa a identity
/// (<c>Identity:SigningKeyPem</c>): i token creati dal test sono validi per ingestion e activities, che leggono il JWKS di
/// identity. Con <c>Identity:Tokens:AccessTokenSeconds = 5</c>, <c>Auth:ClockSkewSeconds = 0</c> e
/// <c>Bff:Session:RefreshLeadSeconds = 1</c> il rinnovo dei token avviene davvero durante gli scenari. Issuer e
/// <c>Bff:PublicOrigin</c> hanno la porta del gateway (<c>http://localhost:porta</c>: DEC-006, origine pubblica distinta
/// dall'indirizzo interno).</para>
/// </remarks>
internal sealed class EndToEndSystem : IAsyncDisposable
{
    /// <summary>Client id del finto Strava (valore di sola prova).</summary>
    public const string StravaClientId = "dev_only_strava_client";

    /// <summary>Client secret del finto Strava (valore di sola prova): non deve comparire in nessun log.</summary>
    public const string StravaClientSecret = "dev_only_strava_secret";

    private readonly List<PrivacyProbes> _probes = [];
    private readonly List<BrowserSession> _browsers = [];
    private readonly List<StravaAthleteScript> _athletes = [];
    private readonly NatsConnection _connection;
    private readonly Dictionary<string, string> _ingestionSettings;
    private readonly Dictionary<string, string> _activitiesSettings;
    private readonly Dictionary<string, string>? _analyticsSettings;
    private readonly int _analyticsPort;
    private readonly int _gatewayPort;
    private readonly string _scenario;

    private EndToEndSystem(
        TimescaleFixture db, NatsFixture nats, LogSink logs, NatsConnection connection, TestTokenIssuer tokens, int gatewayPort,
        IdentityService identity, IngestionService ingestion, ActivitiesService activities, GatewayService gateway,
        TestStravaServer? strava, PrivacyProbes secrets, string scenario,
        Dictionary<string, string> ingestionSettings, StravaWebhookSettings? webhook, string ingestionClientSecret,
        Dictionary<string, string> activitiesSettings, AnalyticsService? analytics, Dictionary<string, string>? analyticsSettings, int analyticsPort,
        TrainingPlanService? trainingPlan)
    {
        TrainingPlan = trainingPlan;
        _ingestionSettings = ingestionSettings;
        _activitiesSettings = activitiesSettings;
        _analyticsSettings = analyticsSettings;
        _analyticsPort = analyticsPort;
        Analytics = analytics;
        Webhook = webhook;
        IngestionClientSecret = ingestionClientSecret;
        Strava = strava;
        Secrets = secrets;
        _scenario = scenario;
        DbFixture = db;
        Nats = nats;
        Logs = logs;
        _connection = connection;
        Tokens = tokens;
        _gatewayPort = gatewayPort;
        Identity = identity;
        Ingestion = ingestion;
        Activities = activities;
        Gateway = gateway;
        Db = new Database(db);
        NatsProbe = new NatsProbe(new NatsJSContext(connection));
        IngestionClient = new ServiceClient(ingestion.Address);
        ActivitiesClient = new ServiceClient(activities.Address);
        Session = NewBrowser();
        Api = new GatewayApi(Session);
    }

    public TimescaleFixture DbFixture { get; }

    public NatsFixture Nats { get; }

    /// <summary>Utente reale dello scenario (registrato con email casuale): e' quello di <see cref="Session"/> (vuoto se <see cref="SystemOptions.SignInDefaultUser"/> e' falso).</summary>
    public Guid UserId => Session.UserId;

    /// <summary>
    /// Emittente dei token di prova: la sua chiave e' quella di firma di identity, quindi i suoi token sono validi per ingestion
    /// e activities (audience <c>ApiAudiences.*</c>).
    /// </summary>
    public TestTokenIssuer Tokens { get; }

    /// <summary>Origine pubblica (<c>Bff:PublicOrigin</c>): <c>http://localhost:porta-del-gateway</c>.</summary>
    public string PublicOrigin => $"http://localhost:{_gatewayPort}";

    /// <summary>Issuer dei token (<c>Auth:Issuer</c>): <c>&lt;origine pubblica&gt;/api/identity</c>.</summary>
    public string Issuer => Tokens.Issuer;

    public LogSink Logs { get; }

    public IdentityService Identity { get; }

    public IngestionService Ingestion { get; private set; }

    /// <summary>
    /// Valori del webhook di Strava configurati in ingestion con <see cref="SystemOptions.StravaSync"/> (<c>null</c> altrimenti): il
    /// webhook si raggiunge dal GATEWAY, <c>/webhooks/strava/{PathSecret}</c>.
    /// </summary>
    public StravaWebhookSettings? Webhook { get; }

    /// <summary>Segreto del client di servizio <c>metrica-ingestion</c> (identity e ingestion lo condividono): vuoto senza <see cref="SystemOptions.StravaSync"/>.</summary>
    public string IngestionClientSecret { get; }

    public ActivitiesService Activities { get; private set; }

    /// <summary>Il servizio analytics (<see cref="SystemOptions.Analytics"/>); <c>null</c> se lo scenario non lo ha chiesto o non e' ancora partito (<see cref="SystemOptions.AnalyticsDeferred"/>).</summary>
    public AnalyticsService? Analytics { get; private set; }

    /// <summary>Il servizio training-plan (<see cref="SystemOptions.TrainingPlan"/>); <c>null</c> se lo scenario non lo ha chiesto.</summary>
    public TrainingPlanService? TrainingPlan { get; }

    public GatewayService Gateway { get; }

    /// <summary>Il finto Strava collegato a identity (<see cref="SystemOptions.Strava"/>); <c>null</c> se lo scenario non lo ha chiesto.</summary>
    public TestStravaServer? Strava { get; }

    /// <summary>
    /// Registro dei valori sensibili generati o letti dal test (password anche dei tentativi falliti, token, codici, <c>state</c>,
    /// secret): <see cref="AssertLogsContainNoPersonalData"/> e il controllo finale di <see cref="LogLeakLedger"/> li cercano in
    /// TUTTI i log dei servizi dello scenario. Lo alimentano da sole le classi di supporto (<see cref="BrowserSession"/>, <see cref="ManualOidc"/>,
    /// <see cref="NewStravaAthlete"/>); un test che crea un valore sensibile in altro modo lo registra qui.
    /// </summary>
    public PrivacyProbes Secrets { get; }

    public Database Db { get; }

    public NatsProbe NatsProbe { get; }

    /// <summary>Chiamate di upload e lettura attraverso il gateway con la sessione dello scenario.</summary>
    public GatewayApi Api { get; }

    /// <summary>Il browser dello scenario (utente reale con sessione aperta, salvo <see cref="SystemOptions.SignInDefaultUser"/> falso).</summary>
    public BrowserSession Session { get; }

    /// <summary>Client diretto di ingestion (senza gateway): serve un <c>Authorization: Bearer</c>, vedi <see cref="TokenHeader"/>.</summary>
    public ServiceClient IngestionClient { get; }

    /// <summary>Client diretto di activities (senza gateway): serve un <c>Authorization: Bearer</c>, vedi <see cref="TokenHeader"/>.</summary>
    public ServiceClient ActivitiesClient { get; }

    /// <summary>Un nuovo browser (cookie propri, nessun accesso) con email e password casuali: per scenari con piu' utenti o sessioni.</summary>
    public BrowserSession NewBrowser(string? email = null, string? password = null, string? displayName = null)
    {
        var browser = new BrowserSession(Gateway.Address, PublicOrigin, email, password, displayName, Secrets, Strava?.BaseAddress);
        _browsers.Add(browser);
        return browser;
    }

    /// <summary>
    /// Un atleta del finto Strava con identificativo e token unici, i cui token sono registrati tra i valori sensibili; per farlo
    /// accedere il test lo assegna a <c>Strava.NextAthlete</c>.
    /// </summary>
    public StravaAthleteScript NewStravaAthlete(string? firstName = "Mario", string? lastName = "Rossi", string? scope = "read,activity:read_all") =>
        RegisterAthlete(TestStravaServer.NewAthlete(firstName, lastName, scope));

    /// <summary>Lo stesso atleta con token nuovi (un secondo accesso dello stesso atleta dopo una rotazione dei token).</summary>
    public StravaAthleteScript RenewedTokens(StravaAthleteScript athlete) =>
        RegisterAthlete(athlete with
        {
            AccessToken = "acc-" + Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N"),
            RefreshToken = "ref-" + Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N"),
        });

    private StravaAthleteScript RegisterAthlete(StravaAthleteScript athlete)
    {
        _athletes.Add(athlete);
        Secrets.AddSecret("access token di Strava", athlete.AccessToken);
        Secrets.AddSecret("refresh token di Strava", athlete.RefreshToken);
        return athlete;
    }

    /// <summary>Un nuovo utente reale con la sessione aperta (registrazione e accesso del gateway).</summary>
    public async Task<BrowserSession> NewSignedInBrowserAsync() => await NewBrowser().RegisterAndSignInAsync();

    /// <summary>Intestazione <c>Authorization: Bearer</c> con un access token di prova firmato con la chiave vera di identity.</summary>
    public (string Name, string Value) TokenHeader(Guid userId, string audience, TimeSpan? lifetime = null) =>
        ("Authorization", "Bearer " + Tokens.Create(userId, audience, lifetime));

    public static async Task<EndToEndSystem> StartAsync(
        TimescaleFixture db, NatsFixture nats, SystemOptions? options = null, [CallerMemberName] string scenario = "")
    {
        options ??= new SystemOptions();
        var logs = new LogSink();
        var secrets = new PrivacyProbes();
        TestStravaServer? strava = null;
        StravaWebhookSettings? webhook = null;
        var ingestionClientSecret = string.Empty;

        // La porta del gateway si sceglie PRIMA di tutto: issuer e origine pubblica la contengono e identity registra i
        // redirect URI con essa.
        var gatewayPort = FreePortAllocator.Allocate(1)[0];
        var publicOrigin = $"http://localhost:{gatewayPort}";
        var issuer = publicOrigin + "/api/identity";
        var tokens = new TestTokenIssuer(issuer: issuer);

        NatsConnection? connection = null;
        IdentityService? identity = null;
        IngestionService? ingestion = null;
        ActivitiesService? activities = null;
        AnalyticsService? analytics = null;
        TrainingPlanService? trainingPlan = null;
        Dictionary<string, string>? analyticsSettings = null;
        var analyticsPort = 0;
        GatewayService? gateway = null;
        EndToEndSystem? system = null;
        try
        {
            // 1. Stato noto di NATS e del database PRIMA di avviare gli host.
            await nats.EnsureRunningAsync();
            connection = new NatsConnection(new NatsOpts { Url = nats.Url, MaxReconnectRetry = -1 });
            var js = new NatsJSContext(connection);
            // Gli stream possono mancare (primo scenario, oppure un test ha fermato NATS): li crea lo stesso componente dei servizi.
            await new NatsStreamsInitializer(js, NullLogger<NatsStreamsInitializer>.Instance).EnsureStreamsAsync(CancellationToken.None);
            await new NatsProbe(js).ResetAsync();
            await new Database(db).ResetAsync();
            if (options.Strava || options.StravaSync)
            {
                strava = await TestStravaServer.StartAsync();
                secrets.AddSecret("client secret di Strava", StravaClientSecret);
            }

            if (options.StravaSync)
            {
                // Valori casuali e di sola prova (percorso: solo caratteri ammessi, almeno 32): non devono comparire in nessun log.
                webhook = new StravaWebhookSettings(
                    PathSecret: "wh-" + Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N"),
                    VerifyToken: "vt-" + Guid.NewGuid().ToString("N"),
                    SubscriptionId: Random.Shared.NextInt64(100_000, 9_000_000));
                ingestionClientSecret = "dev_only_it_" + Guid.NewGuid().ToString("N");
                secrets.AddSecret("segreto del webhook di Strava (percorso)", webhook.PathSecret);
                secrets.AddSecret("token di verifica del webhook di Strava", webhook.VerifyToken);
                secrets.AddSecret("segreto del client di servizio di ingestion", ingestionClientSecret);
            }

            // 2. I servizi (quattro di base), uno alla volta (l'avvio concorrente di piu' WebApplicationFactory nello stesso processo non e'
            //    provato): identity per primo (gli altri leggono le sue chiavi), il gateway per ultimo.
            var identitySettings = ServiceConfiguration.Load("identity", "Metrica.Identity");
            RemoveKeysUnder(identitySettings, "Identity:Gateway:RedirectUris");
            RemoveKeysUnder(identitySettings, "Identity:Gateway:PostLogoutRedirectUris");
            Apply(identitySettings, new Dictionary<string, string>
            {
                ["Kestrel:Endpoints:Http:Url"] = "http://127.0.0.1:0",
                ["ConnectionStrings:Identity"] = PooledConnectionString(db.ConnectionStringFor("identity")),
                ["Nats:Url"] = nats.Url,
                ["Outbox:PollIntervalMs"] = "100",
                ["Auth:Issuer"] = issuer,
                // Chiavi scelte dal test (nessun archivio di sviluppo sul disco): firma = quella di `Tokens`; cifratura di codici
                // e refresh token e cifratura dei token di terzi a parte, tutte effimere.
                ["Identity:SigningKeyPem"] = tokens.PrivateKeyPem,
                ["Identity:EncryptionKeyPem"] = NewRsaPem(),
                ["Identity:TokenEncryption:CurrentKeyId"] = "test",
                ["Identity:TokenEncryption:Keys:test"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
                // I redirect registrati dal seed del client del gateway portano la porta di questo scenario.
                ["Identity:Gateway:RedirectUris:0"] = publicOrigin + "/api/bff/signin-oidc",
                ["Identity:Gateway:PostLogoutRedirectUris:0"] = publicOrigin + "/",
                ["Identity:Tokens:AccessTokenSeconds"] = "5",
                // Limite alto: gli scenari registrano e accedono di continuo dallo stesso indirizzo (il limite basso e' un test dedicato).
                ["Identity:RateLimit:PermitPerMinute"] = "10000",
            });
            if (strava is not null)
            {
                Apply(identitySettings, new Dictionary<string, string>
                {
                    ["Strava:ClientId"] = StravaClientId,
                    ["Strava:ClientSecret"] = StravaClientSecret,
                    ["Strava:AuthorizationEndpoint"] = strava.AuthorizeEndpoint,
                    ["Strava:TokenEndpoint"] = strava.TokenEndpoint,
                });
            }

            if (options.StravaSync)
            {
                // Il client di servizio `metrica-ingestion` esiste solo con un segreto configurato (DEC-001): quello di prova.
                identitySettings["Identity:Clients:Ingestion:ClientSecret"] = ingestionClientSecret;
            }

            // Segreti propri dello scenario (chiavi di firma e di cifratura, secret del client del gateway): non devono comparire nei log.
            secrets.AddSecret("secret del client del gateway", identitySettings["Identity:Gateway:ClientSecret"]);
            secrets.AddSecret("chiave di cifratura dei token di terzi", identitySettings["Identity:TokenEncryption:Keys:test"]);
            foreach (var pem in new[] { identitySettings["Identity:SigningKeyPem"], identitySettings["Identity:EncryptionKeyPem"] })
            {
                foreach (var line in pem.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Where(l => !l.StartsWith("-----", StringComparison.Ordinal)))
                {
                    secrets.AddSecret("riga di una chiave privata", line);
                }
            }

            Apply(identitySettings, options.Identity);
            identity = new IdentityService(identitySettings, logs.ProviderFor("identity"));
            identity.Launch();

            var ingestionSettings = ServiceConfiguration.Load("ingestion", "Metrica.Ingestion");
            Apply(ingestionSettings, new Dictionary<string, string>
            {
                ["Kestrel:Endpoints:Http:Url"] = "http://127.0.0.1:0",
                ["ConnectionStrings:Ingestion"] = PooledConnectionString(db.ConnectionStringFor("ingestion")),
                ["Nats:Url"] = nats.Url,
                // Il relay legge l'outbox spesso: i test non aspettano i 500 ms predefiniti a ogni evento.
                ["Outbox:PollIntervalMs"] = "100",
                ["Auth:Issuer"] = issuer,
                ["Auth:BackchannelAddress"] = identity.Address,
                ["Auth:ClockSkewSeconds"] = "0",
            });
            if (options.StravaSync)
            {
                Apply(ingestionSettings, new Dictionary<string, string>
                {
                    ["Identity:InternalAddress"] = identity.Address,
                    ["Identity:ClientId"] = "metrica-ingestion",
                    ["Identity:ClientSecret"] = ingestionClientSecret,
                    ["Strava:ApiBaseUrl"] = strava!.ApiBaseUrl,
                    ["Strava:Webhook:PathSecret"] = webhook!.PathSecret,
                    ["Strava:Webhook:VerifyToken"] = webhook.VerifyToken,
                    ["Strava:Webhook:SubscriptionId"] = webhook.SubscriptionId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["Sync:Enabled"] = "true",
                    // Tempi brevi: il worker guarda la coda spesso e un lavoro fallito riparte in pochi secondi; il lease breve
                    // fa riprendere in fretta un lavoro rimasto a meta' (il rinnovo avviene ogni terzo del lease).
                    ["Sync:PollIntervalMs"] = "50",
                    ["Sync:BackoffBaseSeconds"] = "1",
                    ["Sync:BackoffMaxSeconds"] = "2",
                    ["Sync:LeaseSeconds"] = "6",
                });
            }

            Apply(ingestionSettings, options.Ingestion);
            ingestion = new IngestionService(ingestionSettings, logs.ProviderFor("ingestion"));
            ingestion.Launch();

            var activitiesSettings = ServiceConfiguration.Load("activities", "Metrica.Activities");
            Apply(activitiesSettings, new Dictionary<string, string>
            {
                ["Kestrel:Endpoints:Http:Url"] = "http://127.0.0.1:0",
                ["ConnectionStrings:Activities"] = PooledConnectionString(db.ConnectionStringFor("activities")),
                ["Nats:Url"] = nats.Url,
                // Il relay dell'outbox degli eventi sulle attivita' legge spesso: i test non aspettano i 500 ms predefiniti a ogni evento.
                ["Outbox:PollIntervalMs"] = "100",
                ["Auth:Issuer"] = issuer,
                ["Auth:BackchannelAddress"] = identity.Address,
                ["Auth:ClockSkewSeconds"] = "0",
            });
            Apply(activitiesSettings, options.Activities);
            activities = new ActivitiesService(activitiesSettings, logs.ProviderFor("activities"));
            activities.Launch();

            if (options.Analytics)
            {
                // analytics: appsettings REALI del servizio, ruolo vero (analytics_svc), il NATS e l'identity della fixture. Il ricalcolo in
                // background e' ACCESO (nessun host di prova lo spegne qui) con lotti piccoli e controlli ravvicinati: un cambio di soglia si
                // vede concludere in pochi secondi, e con poche attivita' i lotti sono piu' d'uno.
                analyticsSettings = ServiceConfiguration.Load("analytics", "Metrica.Analytics");
                Apply(analyticsSettings, new Dictionary<string, string>
                {
                    ["ConnectionStrings:Analytics"] = PooledConnectionString(db.ConnectionStringFor("analytics")),
                    ["Nats:Url"] = nats.Url,
                    ["Auth:Issuer"] = issuer,
                    ["Auth:BackchannelAddress"] = identity.Address,
                    ["Auth:ClockSkewSeconds"] = "0",
                    ["Recompute:Enabled"] = "true",
                    ["Recompute:BatchSize"] = "5",
                    ["Recompute:PollSeconds"] = "1",
                });
                if (options.AnalyticsDeferred)
                {
                    // La porta si sceglie ora: il cluster del gateway la contiene e il servizio partira' piu' tardi su di essa.
                    analyticsPort = FreePortAllocator.Allocate(1)[0];
                    analyticsSettings["Kestrel:Endpoints:Http:Url"] = $"http://127.0.0.1:{analyticsPort}";
                }
                else
                {
                    analyticsSettings["Kestrel:Endpoints:Http:Url"] = "http://127.0.0.1:0";
                }

                Apply(analyticsSettings, options.AnalyticsSettings);
                if (!options.AnalyticsDeferred)
                {
                    analytics = new AnalyticsService(analyticsSettings, logs.ProviderFor("analytics"));
                    analytics.Launch();
                }
            }

            if (options.TrainingPlan)
            {
                // training-plan: appsettings REALI del servizio, ruolo vero (training_plan_svc), il NATS e l'identity della fixture; analytics e' il
                // servizio vero se lo scenario lo ha chiesto, altrimenti un indirizzo dove non ascolta nessuno (nessuna chiamata verso la porta 5084).
                var trainingPlanSettings = ServiceConfiguration.Load("training-plan", "Metrica.TrainingPlan");
                Apply(trainingPlanSettings, new Dictionary<string, string>
                {
                    ["Kestrel:Endpoints:Http:Url"] = "http://127.0.0.1:0",
                    ["ConnectionStrings:TrainingPlan"] = PooledConnectionString(db.ConnectionStringFor("training_plan")),
                    ["Nats:Url"] = nats.Url,
                    ["Auth:Issuer"] = issuer,
                    ["Auth:BackchannelAddress"] = identity.Address,
                    ["Auth:ClockSkewSeconds"] = "0",
                    ["Analytics:InternalAddress"] = analytics?.Address ?? "http://127.0.0.1:1",
                });
                Apply(trainingPlanSettings, options.TrainingPlanSettings);
                trainingPlan = new TrainingPlanService(trainingPlanSettings, logs.ProviderFor("training-plan"));
                trainingPlan.Launch();
            }

            var gatewaySettings = ServiceConfiguration.Load("gateway", "Metrica.Gateway");
            // L'override sostituisce la destinazione "primary" del file reale: se non esistesse (o ce ne fossero altre) ne verrebbe
            // aggiunta una seconda e il gateway bilancerebbe anche verso l'indirizzo di sviluppo.
            ServiceConfiguration.AssertSinglePrimaryDestination(gatewaySettings, "identity");
            ServiceConfiguration.AssertSinglePrimaryDestination(gatewaySettings, "ingestion");
            ServiceConfiguration.AssertSinglePrimaryDestination(gatewaySettings, "activities");
            ServiceConfiguration.AssertSinglePrimaryDestination(gatewaySettings, "analytics");
            ServiceConfiguration.AssertSinglePrimaryDestination(gatewaySettings, "training-plan");
            Apply(gatewaySettings, new Dictionary<string, string>
            {
                ["Kestrel:Endpoints:Http:Url"] = $"http://127.0.0.1:{gatewayPort}",
                ["ReverseProxy:Clusters:identity:Destinations:primary:Address"] = identity.Address,
                ["ReverseProxy:Clusters:ingestion:Destinations:primary:Address"] = ingestion.Address,
                ["ReverseProxy:Clusters:activities:Destinations:primary:Address"] = activities.Address,
                // analytics: il servizio vero se lo scenario lo ha chiesto (anche se parte piu' tardi, sulla porta gia' scelta); altrimenti un
                // indirizzo locale dove non ascolta nessuno, cosi' il gateway di prova non instrada mai verso la porta di sviluppo 5084.
                ["ReverseProxy:Clusters:analytics:Destinations:primary:Address"] =
                    analytics?.Address ?? (analyticsPort != 0 ? $"http://127.0.0.1:{analyticsPort}" : "http://127.0.0.1:1"),
                // training-plan: il servizio vero se lo scenario lo ha chiesto, altrimenti un indirizzo locale dove non ascolta nessuno.
                ["ReverseProxy:Clusters:training-plan:Destinations:primary:Address"] = trainingPlan?.Address ?? "http://127.0.0.1:1",
                ["Auth:Issuer"] = issuer,
                ["Auth:BackchannelAddress"] = identity.Address,
                ["Auth:ClockSkewSeconds"] = "0",
                ["Bff:PublicOrigin"] = publicOrigin,
                ["Bff:Session:RefreshLeadSeconds"] = "1",
            });
            Apply(gatewaySettings, options.Gateway);
            gateway = new GatewayService(gatewaySettings, logs.ProviderFor("gateway"));
            gateway.Launch();

            system = new EndToEndSystem(
                db, nats, logs, connection, tokens, gatewayPort, identity, ingestion, activities, gateway, strava, secrets, scenario,
                ingestionSettings, webhook, ingestionClientSecret, activitiesSettings, analytics, analyticsSettings, analyticsPort, trainingPlan);
            await system.WaitUntilReadyAsync();
            if (options.StravaSync)
            {
                await system.WaitUntilStravaSyncReadyAsync();
            }

            if (options.SignInDefaultUser)
            {
                await system.Session.RegisterAndSignInAsync();
            }

            return system;
        }
        catch
        {
            // Un avvio fallito non lascia nulla in vita: se il sistema e' stato costruito basta il suo DisposeAsync (client, host,
            // NATS, connessione), altrimenti si rilasciano gli host e la connessione gia' creati.
            try
            {
                if (system is not null)
                {
                    await system.DisposeAsync();
                }
                else
                {
                    await DisposeAllAsync(
                        [
                            () => gateway?.DisposeAsync() ?? ValueTask.CompletedTask,
                            () => trainingPlan?.DisposeAsync() ?? ValueTask.CompletedTask,
                            () => analytics?.DisposeAsync() ?? ValueTask.CompletedTask,
                            () => activities?.DisposeAsync() ?? ValueTask.CompletedTask,
                            () => ingestion?.DisposeAsync() ?? ValueTask.CompletedTask,
                            () => identity?.DisposeAsync() ?? ValueTask.CompletedTask,
                            () => strava?.DisposeAsync() ?? ValueTask.CompletedTask,
                            () => connection?.DisposeAsync() ?? ValueTask.CompletedTask,
                            () => { tokens.Dispose(); FreePortAllocator.Release(analyticsPort == 0 ? [gatewayPort] : [gatewayPort, analyticsPort]); return ValueTask.CompletedTask; },
                        ]);
                }
            }
            catch (Exception)
            {
                // L'errore dell'avvio e' quello che conta: la pulizia e' a massimo sforzo.
            }

            throw;
        }
    }

    /// <summary>
    /// Pool di connessioni ATTIVO, come in sviluppo reale (la fixture lo disattiva per le connessioni di verifica dei test, che
    /// restano cosi). Pool piccolo: un host usa poche connessioni (EF, relay, consumatore, COPY) e a fine scenario
    /// <see cref="DisposeAsync"/> svuota i pool (<c>ClearAllPools</c>), cosi nessuna connessione idle sopravvive al reset.
    /// </summary>
    private static string PooledConnectionString(string connectionString) =>
        new NpgsqlConnectionStringBuilder(connectionString) { Pooling = true, MaxPoolSize = 20 }.ConnectionString;

    /// <summary>
    /// Gli host devono essere gia' connessi a NATS (alcuni scenari fermano il server): stream creati dai due servizi, consumatore
    /// durevole presente, relay dell'outbox in funzione, e le rotte di salute dei servizi rispondono (identity e' pronta
    /// quando il client del gateway e' nel database).
    /// </summary>
    private async Task WaitUntilReadyAsync()
    {
        foreach (var service in new IServiceProvider[] { Ingestion.Services, Activities.Services })
        {
            await service.GetRequiredService<INatsStreamsReadiness>().WhenReadyAsync(new CancellationTokenSource(Eventually.Normal).Token);
        }

        await Eventually.ValueAsync(
            () => NatsProbe.DurableAsync(),
            durable => durable is not null,
            Eventually.Normal,
            "il consumatore durevole activities-activity-imported esiste");

        // Il relay ha completato almeno un ciclo di lettura dell'outbox: e' connesso al database e al bus.
        var relay = Ingestion.Services.GetRequiredService<OutboxRelayStats>();
        await Eventually.AssertAsync(
            () => Task.FromResult(relay.Cycles > 0),
            Eventually.Normal,
            "il relay dell'outbox di ingestion ha completato un ciclo");

        // Anche il relay dell'outbox di activities (gli eventi sulle attivita' per analytics) e' in funzione.
        var activitiesRelay = Activities.Services.GetRequiredService<OutboxRelayStats>();
        await Eventually.AssertAsync(
            () => Task.FromResult(activitiesRelay.Cycles > 0),
            Eventually.Normal,
            "il relay dell'outbox di activities ha completato un ciclo");

        if (Analytics is not null)
        {
            await WaitUntilAnalyticsReadyAsync();
        }

        if (TrainingPlan is not null)
        {
            await WaitUntilTrainingPlanReadyAsync();
        }

        foreach (var address in new[] { Identity.Address, Ingestion.Address, Activities.Address, Gateway.Address })
        {
            await WaitUntilHealthyAsync(address);
        }
    }

    private static async Task WaitUntilHealthyAsync(string address)
    {
        using var client = new ServiceClient(address);
        var ready = await Eventually.ValueAsync(
            () => client.GetAsync("/health/ready"),
            r => r.Status == System.Net.HttpStatusCode.OK,
            Eventually.Normal,
            $"{address}/health/ready risponde 200");
        Assert.Equal(System.Net.HttpStatusCode.OK, ready.Status);
    }

    /// <summary>analytics e' connesso a NATS (stream pronti), i suoi tre consumatori durevoli esistono e risponde pronto.</summary>
    private async Task WaitUntilAnalyticsReadyAsync()
    {
        await Analytics!.Services.GetRequiredService<INatsStreamsReadiness>().WhenReadyAsync(new CancellationTokenSource(Eventually.Normal).Token);
        foreach (var durable in NatsProbe.AnalyticsDurables)
        {
            await Eventually.AssertAsync(
                () => NatsProbe.ConsumerExistsAsync(durable),
                Eventually.Normal,
                $"il consumatore durevole {durable} di analytics esiste");
        }

        await WaitUntilHealthyAsync(Analytics.Address);
    }

    /// <summary>training-plan e' connesso a NATS (stream pronti), i suoi tre consumatori durevoli esistono e risponde pronto (le migrazioni sono applicate).</summary>
    private async Task WaitUntilTrainingPlanReadyAsync()
    {
        await TrainingPlan!.Services.GetRequiredService<INatsStreamsReadiness>().WhenReadyAsync(new CancellationTokenSource(Eventually.Normal).Token);
        foreach (var durable in NatsProbe.TrainingPlanDurables)
        {
            await Eventually.AssertAsync(
                () => NatsProbe.ConsumerExistsAsync(durable),
                Eventually.Normal,
                $"il consumatore durevole {durable} di training-plan esiste");
        }

        await WaitUntilHealthyAsync(TrainingPlan.Address);
    }

    /// <summary>
    /// Avvia analytics (con <see cref="SystemOptions.AnalyticsDeferred"/>) sulla porta gia' scritta nel cluster del gateway, con la
    /// configurazione di <see cref="SystemOptions.AnalyticsSettings"/>.
    /// </summary>
    public async Task StartAnalyticsAsync()
    {
        Assert.NotNull(_analyticsSettings);
        Assert.Null(Analytics);
        var service = new AnalyticsService(_analyticsSettings!, Logs.ProviderFor("analytics"));
        service.Launch();
        Analytics = service;
        await WaitUntilAnalyticsReadyAsync();
    }

    /// <summary>
    /// Riavvia activities (arresto ordinato e nuovo avvio) sullo STESSO indirizzo, con la configurazione di partenza piu' <paramref name="overrides"/>
    /// (ad esempio <c>Republish:Enabled</c> e <c>Republish:Round</c>): gli stessi database e lo stesso NATS, il gateway continua a raggiungerlo.
    /// </summary>
    public async Task RestartActivitiesAsync(IReadOnlyDictionary<string, string>? overrides = null)
    {
        var address = Activities.Address;
        await Activities.DisposeAsync();
        var settings = new Dictionary<string, string>(_activitiesSettings, StringComparer.OrdinalIgnoreCase)
        {
            ["Kestrel:Endpoints:Http:Url"] = address,
        };
        Apply(settings, overrides ?? new Dictionary<string, string>());
        var next = new ActivitiesService(settings, Logs.ProviderFor("activities"));
        next.Launch();
        Activities = next;
        await next.Services.GetRequiredService<INatsStreamsReadiness>().WhenReadyAsync(new CancellationTokenSource(Eventually.Normal).Token);
        var relay = next.Services.GetRequiredService<OutboxRelayStats>();
        await Eventually.AssertAsync(
            () => Task.FromResult(relay.Cycles > 0), Eventually.Normal, "il relay dell'outbox di activities riavviato ha completato un ciclo");
        await WaitUntilHealthyAsync(next.Address);
    }

    /// <summary>
    /// Con la sincronizzazione accesa i consumatori durevoli di ingestion (<c>ConnectionLinked</c>, <c>ConnectionRevoked</c>) nascono
    /// all'avvio dell'host: finche' non esistono un collegamento appena fatto non avrebbe a chi arrivare.
    /// </summary>
    private async Task WaitUntilStravaSyncReadyAsync()
    {
        foreach (var durable in NatsProbe.IngestionDurables)
        {
            await Eventually.AssertAsync(
                () => NatsProbe.ConsumerExistsAsync(durable),
                Eventually.Normal,
                $"il consumatore durevole {durable} di ingestion esiste");
        }
    }

    /// <summary>
    /// Riavvia ingestion (arresto ordinato e nuovo avvio) sullo STESSO indirizzo, con la stessa configurazione, gli stessi database e lo
    /// stesso NATS: il gateway continua a raggiungerlo. Serve a provare la ripresa dei lavori durevoli (AC-010).
    /// </summary>
    public async Task RestartIngestionAsync()
    {
        var address = Ingestion.Address;
        await Ingestion.DisposeAsync();
        var settings = new Dictionary<string, string>(_ingestionSettings, StringComparer.OrdinalIgnoreCase)
        {
            ["Kestrel:Endpoints:Http:Url"] = address,
        };
        var next = new IngestionService(settings, Logs.ProviderFor("ingestion"));
        next.Launch();
        Ingestion = next;
        await next.Services.GetRequiredService<INatsStreamsReadiness>().WhenReadyAsync(new CancellationTokenSource(Eventually.Normal).Token);
        var relay = next.Services.GetRequiredService<OutboxRelayStats>();
        await Eventually.AssertAsync(
            () => Task.FromResult(relay.Cycles > 0), Eventually.Normal, "il relay dell'outbox di ingestion riavviato ha completato un ciclo");
        using var client = new ServiceClient(next.Address);
        await Eventually.ValueAsync(
            () => client.GetAsync("/health/ready"),
            r => r.Status == System.Net.HttpStatusCode.OK,
            Eventually.Normal,
            "ingestion riavviato risponde 200 su /health/ready");
    }

    // ---- Operazioni ricorrenti ----------------------------------------------------------------------------------------------

    /// <summary>Contatori del consumatore di activities (da quando l'host e' partito).</summary>
    public EventConsumerCounters ConsumerCounters =>
        Activities.Services.GetRequiredService<EventConsumerStats>().For(NatsProbe.ActivitiesDurable);

    public OutboxRelayStats RelayStats => Ingestion.Services.GetRequiredService<OutboxRelayStats>();

    /// <summary>Relay dell'outbox di activities (gli eventi <c>ActivityStored</c>, <c>ActivityUpdated</c>, <c>ActivityRemoved</c>).</summary>
    public OutboxRelayStats ActivitiesRelayStats => Activities.Services.GetRequiredService<OutboxRelayStats>();

    /// <summary>Carica un file dal gateway e ne registra i dati sensibili per il controllo finale dei log.</summary>
    public Task<ApiResponse> UploadAsync(GeneratedFile file)
    {
        _probes.Add(file.Probes);
        return Api.UploadAsync(file);
    }

    public int PrivacyProbeCount => _probes.Sum(p => p.Count);

    /// <summary>Registra cio che i log non devono contenere (file o eventi costruiti dal test).</summary>
    public void Protect(PrivacyProbes probes) => _probes.Add(probes);

    /// <summary>I servizi che hanno scritto log in questo scenario (quattro, piu' analytics e training-plan se partiti).</summary>
    public IReadOnlyList<string> RunningServices =>
        [.. LogLeakLedger.FourServices, .. (Analytics is null ? [] : new[] { "analytics" }), .. (TrainingPlan is null ? [] : new[] { "training-plan" })];

    /// <summary>
    /// REQ-034: nessun log dei servizi dello scenario (messaggi, valori di stato, scope, eccezioni) contiene i dati dei file e degli eventi
    /// usati nello scenario, ne' email e password degli utenti. Verifica anche che i log non siano vuoti (altrimenti il controllo
    /// passerebbe a vuoto).
    /// </summary>
    public void AssertLogsContainNoPersonalData()
    {
        var all = BuildLeakProbes();
        var entries = Logs.Entries;
        Assert.True(entries.Count > 0, "Nessun log catturato: il controllo sulla privacy passerebbe a vuoto.");
        Assert.True(all.Count > 0, "Nessun dato da cercare nei log registrato dallo scenario.");
        var findings = all.Find(entries);
        Assert.True(findings.Count == 0, $"Dati personali nei log ({findings.Count}):\n{string.Join('\n', findings.Distinct().Take(20))}");
    }

    /// <summary>
    /// Tutto cio' che i log non devono contenere, ricostruito ora: i dati dei file e degli eventi (<see cref="Protect"/>), i
    /// valori sensibili registrati (<see cref="Secrets"/>), email e password degli utenti dello scenario, quanto il finto Strava ha
    /// emesso o ricevuto (codici, <c>state</c>, secret, token degli atleti) e, di qualunque valore, i pattern di un JWT e di un
    /// indirizzo email.
    /// </summary>
    internal PrivacyProbes BuildLeakProbes()
    {
        var all = new PrivacyProbes().AddJwtPattern().AddEmailPattern().AddStravaPatterns().AddWebhookBody();
        foreach (var probes in _probes)
        {
            all.Merge(probes);
        }

        all.Merge(Secrets);

        // Email e password degli utenti dello scenario non compaiono mai nei log (identity compreso).
        foreach (var browser in _browsers)
        {
            all.AddSecret("email di un utente dello scenario", browser.Email, ignoreCase: true);
            all.AddSecret("password di un utente dello scenario", browser.Password);
        }

        if (Strava is { } strava)
        {
            foreach (var code in strava.IssuedCodes)
            {
                all.AddSecret("codice di autorizzazione di Strava", code);
            }

            foreach (var request in strava.AuthorizeRequests)
            {
                all.AddSecret("state dell'accesso con Strava", request.GetValueOrDefault("state"));
            }

            foreach (var request in strava.TokenRequests)
            {
                all.AddSecret("client secret di Strava", request.Form.GetValueOrDefault("client_secret"));
                all.AddSecret("codice di autorizzazione di Strava", request.Form.GetValueOrDefault("code"));
            }

            foreach (var athlete in _athletes.Append(strava.NextAthlete))
            {
                all.AddSecret("access token di Strava", athlete.AccessToken);
                all.AddSecret("refresh token di Strava", athlete.RefreshToken);
            }

            // I token emessi dai rinnovi (rotazione del refresh token): anch'essi non devono comparire nei log.
            foreach (var grant in strava.RefreshGrants)
            {
                all.AddSecret("access token di Strava rinnovato", grant.AccessToken);
                all.AddSecret("refresh token di Strava ruotato", grant.RefreshToken);
            }
        }

        return all;
    }

    /// <summary>Nessuna voce di livello Error o superiore nei log dei servizi dello scenario dopo <paramref name="mark"/> (vedi <see cref="LogSink.Count"/>).</summary>
    public void AssertNoErrorsSince(int mark)
    {
        var errors = Logs.Since(mark).Where(e => e.Level >= Microsoft.Extensions.Logging.LogLevel.Error).ToList();
        Assert.True(
            errors.Count == 0,
            "Errori nei log (" + errors.Count + "):" + Environment.NewLine
            + string.Join(Environment.NewLine, errors.Take(10).Select(e => $"[{e.Service}] {e.Category}: {e.Text}")));
    }

    public async ValueTask DisposeAsync() =>
        await DisposeAllAsync(
            [
                () => { foreach (var browser in _browsers) { browser.Dispose(); } return ValueTask.CompletedTask; },
                () => { IngestionClient.Dispose(); return ValueTask.CompletedTask; },
                () => { ActivitiesClient.Dispose(); return ValueTask.CompletedTask; },
                // Prima gli host (nessun consumatore vivo alla pulizia), ognuno comunque: un errore non ferma gli altri...
                () => Gateway.DisposeAsync(),
                () => TrainingPlan?.DisposeAsync() ?? ValueTask.CompletedTask,
                () => Analytics?.DisposeAsync() ?? ValueTask.CompletedTask,
                () => Activities.DisposeAsync(),
                () => Ingestion.DisposeAsync(),
                () => Identity.DisposeAsync(),
                // ...poi il controllo finale dei log (compresi quelli dell'arresto) per il registro di AC-014...
                () => { LogLeakLedger.Scan(_scenario, this); return ValueTask.CompletedTask; },
                () => Strava?.DisposeAsync() ?? ValueTask.CompletedTask,
                // ...poi i pool (niente connessioni idle durante il reset), NATS e il suo stato, e in ogni caso la connessione.
                () => { NpgsqlConnection.ClearAllPools(); return ValueTask.CompletedTask; },
                async () =>
                {
                    await Nats.EnsureRunningAsync();
                    await NatsProbe.ResetAsync();
                },
                () => _connection.DisposeAsync(),
                () => { Tokens.Dispose(); FreePortAllocator.Release(_analyticsPort == 0 ? [_gatewayPort] : [_gatewayPort, _analyticsPort]); return ValueTask.CompletedTask; },
            ]);

    /// <summary>
    /// Esegue TUTTE le azioni anche se qualcuna fallisce; poi rilancia la prima eccezione (se sono piu' d'una, tutte in
    /// <see cref="AggregateException"/>).
    /// </summary>
    private static async Task DisposeAllAsync(IReadOnlyList<Func<ValueTask>> steps)
    {
        var errors = new List<Exception>();
        foreach (var step in steps)
        {
            try
            {
                await step();
            }
            catch (Exception ex)
            {
                errors.Add(ex);
            }
        }

        if (errors.Count == 1)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(errors[0]).Throw();
        }
        else if (errors.Count > 1)
        {
            throw new AggregateException("Errori durante la pulizia dello scenario.", errors);
        }
    }

    private static string NewRsaPem()
    {
        using var rsa = RSA.Create(2048);
        return rsa.ExportPkcs8PrivateKeyPem();
    }

    /// <summary>Toglie <paramref name="prefix"/> e le chiavi sotto di esso (gli elementi di un array del file reale, che gli override sostituiscono per intero).</summary>
    private static void RemoveKeysUnder(Dictionary<string, string> settings, string prefix)
    {
        foreach (var key in settings.Keys
                     .Where(k => k.Equals(prefix, StringComparison.OrdinalIgnoreCase) || k.StartsWith(prefix + ":", StringComparison.OrdinalIgnoreCase))
                     .ToList())
        {
            settings.Remove(key);
        }
    }

    private static void Apply(Dictionary<string, string> settings, IReadOnlyDictionary<string, string> overrides)
    {
        foreach (var (key, value) in overrides)
        {
            settings[key] = value;
        }
    }
}
