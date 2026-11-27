using System.Net;
using Metrica.IntegrationTests.Support;
using Metrica.TestInfrastructure;

namespace Metrica.IntegrationTests.Scenarios;

/// <summary>
/// Avvio dei quattro servizi reali: porte effimere (il gateway una preallocata, mai quelle di sviluppo), configurazione reale di
/// ciascuno, gateway collegato agli indirizzi reali degli altri tre.
/// </summary>
[Collection(E2eCollection.Name)]
public sealed class HostingTests(TimescaleFixture db, NatsFixture nats)
{
    private static readonly int[] ForbiddenPorts = [5080, 5081, 5082, 5083, 5173, 5432, 4222];

    [Fact]
    public async Task FourRealServices_ListenOnDistinctPorts_AndTheGatewayReachesTheOthers()
    {
        await using var system = await EndToEndSystem.StartAsync(db, nats);

        var addresses = new[] { system.Identity.Address, system.Ingestion.Address, system.Activities.Address, system.Gateway.Address };
        var ports = addresses.Select(a => new Uri(a).Port).ToArray();
        Assert.Equal(4, ports.Distinct().Count());
        Assert.All(addresses, a => Assert.StartsWith("http://127.0.0.1:", a));
        Assert.All(ports, port =>
        {
            Assert.InRange(port, 1, 65535);
            Assert.DoesNotContain(port, ForbiddenPorts);
        });

        // Il NATS e il database sono quelli delle fixture, non lo stack di sviluppo.
        Assert.DoesNotContain(ForbiddenPorts, p => nats.Url.EndsWith($":{p}", StringComparison.Ordinal));
        Assert.DoesNotContain(ForbiddenPorts, p => new Npgsql.NpgsqlConnectionStringBuilder(db.ConnectionStringFor("ingestion")).Port == p);

        // Issuer e origine pubblica portano la porta del gateway (DEC-006): e' l'unica che il browser conosce.
        Assert.Equal($"http://localhost:{new Uri(system.Gateway.Address).Port}/api/identity", system.Issuer);

        // Attraverso il gateway si raggiungono davvero i tre servizi (e non altro): salute dei backend e rotta sconosciuta.
        Expect.Status(HttpStatusCode.OK, await system.Session.GetAsync("/api/ingestion/health/ready"));
        Expect.Status(HttpStatusCode.OK, await system.Session.GetAsync("/api/identity/health/ready"));
        Expect.Status(HttpStatusCode.OK, await system.Session.GetAsync("/api/activities"));
        Expect.Status(HttpStatusCode.NotFound, await system.Session.GetAsync("/api/altro"));

        // Lo scenario ha un utente reale con la sessione aperta: l'elenco (vuoto) e' il suo.
        Assert.NotEqual(Guid.Empty, system.UserId);
        Assert.Equal(0, (await system.Api.ListPageAsync()).Total);
    }

    /// <summary>
    /// Il cablaggio dei token e' quello vero: con l'access token da 5 secondi e senza tolleranza, la sessione continua a funzionare
    /// dopo la scadenza perche' il gateway rinnova (identity riceve un secondo scambio sul token endpoint), e i token creati dal test
    /// con la chiave di firma di identity sono validi direttamente su activities, mentre senza token (o con l'audience dell'altro
    /// servizio) il servizio risponde 401.
    /// </summary>
    [Fact]
    public async Task SessionSurvivesTheShortAccessToken_AndTestTokensAreValidDirectlyOnTheServices()
    {
        await using var system = await EndToEndSystem.StartAsync(db, nats);
        var tokenCalls = () => system.Identity.Requests.All.Count(r => r.Method == "POST" && r.PathAndQuery.StartsWith("/connect/token", StringComparison.Ordinal));
        Assert.Equal(1, tokenCalls());   // lo scambio del codice dell'accesso

        await Task.Delay(TimeSpan.FromSeconds(6));   // oltre la durata dell'access token
        Expect.Status(HttpStatusCode.OK, await system.Api.ListAsync());
        Assert.Equal(2, tokenCalls());   // il rinnovo con il refresh token

        Expect.Status(HttpStatusCode.OK, await system.ActivitiesClient.GetAsync("/activities", system.TokenHeader(system.UserId, Metrica.Contracts.ApiAudiences.Activities)));
        Expect.Status(HttpStatusCode.Unauthorized, await system.ActivitiesClient.GetAsync("/activities"));
        Expect.Status(HttpStatusCode.Unauthorized, await system.ActivitiesClient.GetAsync("/activities", system.TokenHeader(system.UserId, Metrica.Contracts.ApiAudiences.Ingestion)));
    }

    [Fact]
    public void ServiceConfiguration_LoadsTheRealAppSettingsOfEachService()
    {
        var ingestion = ServiceConfiguration.Load("ingestion", "Metrica.Ingestion");
        var activities = ServiceConfiguration.Load("activities", "Metrica.Activities");
        var gateway = ServiceConfiguration.Load("gateway", "Metrica.Gateway");

        // Valori che stanno nei file reali (non nei test): se i file cambiano, questo test lo dice.
        Assert.Equal("http://127.0.0.1:5081", ingestion["Kestrel:Endpoints:Http:Url"]);
        Assert.Equal("33554432", ingestion["Upload:MaxBytes"]);
        Assert.StartsWith("Host=127.0.0.1;Port=5432;Database=metrica;Username=ingestion_svc", ingestion["ConnectionStrings:Ingestion"]);
        Assert.Equal("http://127.0.0.1:5082", activities["Kestrel:Endpoints:Http:Url"]);
        Assert.StartsWith("Host=127.0.0.1;Port=5432;Database=metrica;Username=activities_svc", activities["ConnectionStrings:Activities"]);
        Assert.Equal("34603008", gateway["Gateway:MaxRequestBodyBytes"]);
        Assert.Equal("/api/ingestion/{**remainder}", gateway["ReverseProxy:Routes:ingestion:Match:Path"]);
        Assert.Equal("/api", gateway["ReverseProxy:Routes:activities:Transforms:0:PathRemovePrefix"]);
        Assert.DoesNotContain("Upload:MaxBytes", gateway.Keys);   // niente configurazione di un servizio nell'altro
        Assert.DoesNotContain("ReverseProxy:Routes:ingestion:ClusterId", ingestion.Keys);
    }

    /// <summary>
    /// I file reali dei servizi sono coerenti tra loro: se uno cambia (issuer dei token, indirizzo delle chiavi, porta, indirizzo
    /// del bus) e gli altri no, lo stack di sviluppo non funziona. I test non usano questi valori (li sovrascrivono): li si controlla qui.
    /// </summary>
    [Fact]
    public void RealAppSettings_AreAlignedAcrossServices()
    {
        var ingestion = ServiceConfiguration.Load("ingestion", "Metrica.Ingestion");
        var activities = ServiceConfiguration.Load("activities", "Metrica.Activities");
        var gateway = ServiceConfiguration.Load("gateway", "Metrica.Gateway");
        var identity = ServiceConfiguration.Load("identity", "Metrica.Identity");

        // Nessuna identita' fissa nei file (DEC-008): Dev:UserId si imposta esplicitamente (UseSetting nei test, ambiente negli script).
        Assert.DoesNotContain(ingestion.Keys, key => key.StartsWith("Dev:", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(activities.Keys, key => key.StartsWith("Dev:", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(gateway.Keys, key => key.StartsWith("Dev:", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(identity.Keys, key => key.StartsWith("Dev:", StringComparison.OrdinalIgnoreCase));

        // Stessa validazione dei token: stesso issuer (URL pubblico di identity) e stesso indirizzo interno delle chiavi, validi,
        // in ingestion, activities e gateway; identity usa lo stesso issuer.
        foreach (var key in new[] { "Auth:Issuer", "Auth:BackchannelAddress" })
        {
            Assert.Equal(ingestion[key], activities[key]);
            Assert.Equal(ingestion[key], gateway[key]);
            Assert.True(Uri.TryCreate(ingestion[key], UriKind.Absolute, out _), $"{key} non e' un URI assoluto");
        }

        Assert.Equal(ingestion["Auth:Issuer"], identity["Auth:Issuer"]);

        // L'indirizzo interno delle chiavi e' quello su cui identity ascolta, e l'issuer e' l'origine pubblica del gateway con /api/identity.
        Assert.Equal(identity["Kestrel:Endpoints:Http:Url"].TrimEnd('/'), ingestion["Auth:BackchannelAddress"].TrimEnd('/'));
        Assert.Equal(gateway["Bff:PublicOrigin"].TrimEnd('/') + "/api/identity", ingestion["Auth:Issuer"]);

        // Il client del gateway e i redirect registrati da identity sono quelli che il gateway usa (DEC-017).
        Assert.Equal("metrica-gateway", gateway["Bff:ClientId"]);
        Assert.Equal(gateway["Bff:ClientSecret"], identity["Identity:Gateway:ClientSecret"]);
        Assert.Contains(
            gateway["Bff:PublicOrigin"].TrimEnd('/') + "/api/bff/signin-oidc",
            identity.Where(p => p.Key.StartsWith("Identity:Gateway:RedirectUris:", StringComparison.Ordinal)).Select(p => p.Value));

        // Stesso bus.
        Assert.Equal(ingestion["Nats:Url"], activities["Nats:Url"]);
        Assert.Equal(ingestion["Nats:Url"], identity["Nats:Url"]);

        // Il gateway punta, con la sola destinazione "primary" di ogni cluster, all'indirizzo su cui ogni servizio ascolta.
        ServiceConfiguration.AssertSinglePrimaryDestination(gateway, "identity");
        ServiceConfiguration.AssertSinglePrimaryDestination(gateway, "ingestion");
        ServiceConfiguration.AssertSinglePrimaryDestination(gateway, "activities");
        Assert.Equal(
            identity["Kestrel:Endpoints:Http:Url"].TrimEnd('/'),
            gateway["ReverseProxy:Clusters:identity:Destinations:primary:Address"].TrimEnd('/'));
        Assert.Equal(
            ingestion["Kestrel:Endpoints:Http:Url"].TrimEnd('/'),
            gateway["ReverseProxy:Clusters:ingestion:Destinations:primary:Address"].TrimEnd('/'));
        Assert.Equal(
            activities["Kestrel:Endpoints:Http:Url"].TrimEnd('/'),
            gateway["ReverseProxy:Clusters:activities:Destinations:primary:Address"].TrimEnd('/'));
    }
}
