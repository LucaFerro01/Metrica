using Metrica.TestInfrastructure;

namespace Metrica.Identity.Tests;

/// <summary>
/// Configurazione del client <c>metrica-ingestion</c> (strava-sync T03; REQ-027; DEC-001): assente = il client non esiste e l'avvio
/// riesce; presente = stesse regole del client del gateway (almeno 32 caratteri fuori da Development, mai <c>dev_only_*</c>) e
/// diverso dal segreto del gateway. I valori <c>dev_only_*</c> stanno solo nel file di Development.
/// </summary>
[Collection(InfrastructureCollection.Name)]
[Trait("Category", "Internal")]
public sealed class InternalConfigurationTests(TimescaleFixture db, NatsFixture nats)
{
    private const string Key = InternalSystem.SecretKey;

    private static IEnumerable<string> Messages(Exception? exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            yield return current.Message;
            if (current is AggregateException aggregate)
            {
                foreach (var inner in aggregate.InnerExceptions.SelectMany(Messages))
                {
                    yield return inner;
                }
            }
        }
    }

    private async Task<Exception?> StartProductionAsync(string? secret, bool withKey = true)
    {
        await using var database = await TemporaryDatabase.CreateAsync(db);
        var extra = new Dictionary<string, string?>();
        if (withKey)
        {
            extra[Key] = secret;
        }

        await using var host = new IdentityHost("Production", database.ServiceConnectionString, nats.Url, extra);
        return Record.Exception(() => host.Start());
    }

    [Theory]
    [InlineData("0123456789012345678901234567890")]                                  // 31 caratteri
    [InlineData("corto")]
    [InlineData("dev_only_ingestion_client_secret_0123456789abcdef")]                // valore di sviluppo fuori da Development
    [InlineData("                                       ")]                          // solo spazi
    [InlineData(OidcTestValues.ClientSecret)]                                        // uguale al segreto del gateway
    public async Task Production_WithAWeakOrReusedIngestionSecret_FailsTheStartup_NamingTheKeyButNeverTheValue(string secret)
    {
        var error = await StartProductionAsync(secret);

        Assert.NotNull(error);
        var messages = Messages(error).ToList();
        Assert.Contains(messages, message => message.Contains(Key, StringComparison.Ordinal));
        if (secret.Trim().Length > 5)
        {
            Assert.DoesNotContain(messages, message => message.Contains(secret, StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task Production_WithAStrongIngestionSecret_Starts()
    {
        var error = await StartProductionAsync("prod-ingestion-secret-0123456789-abcdefghij");

        Assert.Null(error);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task Production_WithoutAnIngestionSecret_Starts_BecauseTheClientIsOptional(string? secret)
    {
        var error = await StartProductionAsync(secret);

        Assert.Null(error);
    }

    [Fact]
    public async Task Development_AnIngestionSecretUnderSixteenCharacters_FailsTheStartup()
    {
        await using var host = IdentityHost.Development(db, nats, new Dictionary<string, string?> { [Key] = "123456789012345" });

        var error = Record.Exception(() => host.Start());

        Assert.NotNull(error);
        Assert.Contains(Messages(error), m => m.Contains(Key, StringComparison.Ordinal));
        Assert.DoesNotContain(Messages(error), m => m.Contains("123456789012345", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Development_ADevOnlyIngestionSecret_IsAccepted()
    {
        await using var host = IdentityHost.Development(
            db, nats, new Dictionary<string, string?> { [Key] = "dev_only_ingestion_client_secret" });

        var error = Record.Exception(() => host.Start());

        Assert.Null(error);
    }

    [Theory]
    [InlineData("Identity:RateLimit:InternalPermitPerMinute", "0")]
    [InlineData("Identity:RateLimit:InternalPermitPerMinute", "100001")]
    [InlineData("Identity:RateLimit:TokenPermitPerMinute", "0")]
    [InlineData("Identity:RateLimit:TokenPermitPerMinute", "100001")]
    public async Task AnOutOfRangeInternalRateLimit_FailsTheStartup_NamingTheKey(string key, string value)
    {
        await using var host = IdentityHost.Development(db, nats, new Dictionary<string, string?> { [key] = value });

        var error = Record.Exception(() => host.Start());

        Assert.NotNull(error);
        Assert.Contains(Messages(error), m => m.Contains(key, StringComparison.Ordinal));
    }

    [Fact]
    public void TheDevelopmentFile_ProvidesADevOnlyIngestionSecret_AndTheBaseFileProvidesNone()
    {
        var development = AppSettings.Read("appsettings.Development.json");
        var baseFile = AppSettings.Read("appsettings.json");

        Assert.Equal("dev_only_ingestion_client_secret", development.String("Identity", "Clients", "Ingestion", "ClientSecret"));
        Assert.False(baseFile.TryGet(out _, "Identity", "Clients"));
    }

    [Fact]
    public async Task Health_Ready_IsHealthy_WithAndWithoutTheIngestionClient()
    {
        // In sequenza: senza segreto l'avvio rimuove il client dal database (condiviso) che l'altro host ha appena registrato.
        await using (var with = IdentityHost.Development(db, nats, new Dictionary<string, string?> { [Key] = InternalSystem.IngestionSecret }))
        {
            using var client = with.Start();
            Assert.Equal(System.Net.HttpStatusCode.OK, (await client.GetAsync("/health/ready")).StatusCode);
        }

        await using (var without = IdentityHost.Development(db, nats, new Dictionary<string, string?> { [Key] = string.Empty }))
        {
            using var client = without.Start();
            Assert.Equal(System.Net.HttpStatusCode.OK, (await client.GetAsync("/health/ready")).StatusCode);
        }
    }

    [Fact]
    public async Task Health_Ready_IsNotReady_WhenTheConfiguredIngestionClientIsMissingFromTheDatabase()
    {
        await using var database = await TemporaryDatabase.CreateAsync(db);   // base propria: la riga si cancella davvero
        await using var host = new IdentityHost(
            "Development", database.ServiceConnectionString, nats.Url, new Dictionary<string, string?> { [Key] = InternalSystem.IngestionSecret });
        using var client = host.Start();
        Assert.Equal(System.Net.HttpStatusCode.OK, (await client.GetAsync("/health/ready")).StatusCode);
        await AccountsDb.ExecuteAsync(
            database.AdminConnectionString,
            "DELETE FROM identity.oidc_applications WHERE client_id = 'metrica-ingestion'");

        var reply = await client.GetAsync("/health/ready");

        Assert.Equal(System.Net.HttpStatusCode.ServiceUnavailable, reply.StatusCode);
    }
}
