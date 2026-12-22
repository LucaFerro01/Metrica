using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Metrica.TestInfrastructure;
using Npgsql;

namespace Metrica.Identity.Tests;

/// <summary>
/// Chiavi, issuer e client del server OIDC (T06; REQ-017, DEC-009, DEC-017): avvio fallito per configurazione mancante o
/// errata (senza mai riportare chiavi o segreti), chiavi di sviluppo generate una volta fuori dal repository e mai
/// rigenerate se corrotte, client <c>metrica-gateway</c> idempotente e con i soli permessi necessari.
/// </summary>
[Collection(InfrastructureCollection.Name)]
[Trait("Category", "Oidc")]
public sealed class OidcConfigurationTests(TimescaleFixture db, NatsFixture nats)
{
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

    /// <summary>Verifica che l'errore di avvio citi <paramref name="text"/>; se no, il messaggio di errore riporta l'eccezione completa (diagnosi in CI).</summary>
    private static void AssertMentions(Exception? error, string text) =>
        Assert.True(
            Messages(error).Any(message => message.Contains(text, StringComparison.Ordinal)),
            $"L'errore di avvio non cita '{text}'. Eccezione ricevuta: {error}");

    private static Dictionary<string, string?> With(params (string Key, string? Value)[] settings) =>
        settings.ToDictionary(s => s.Key, s => s.Value);

    private static AccountClient ClientOf(IdentityHost host) =>
        new(host.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false, AllowAutoRedirect = false }));

    /// <summary>Avvia un host di Production con la configurazione di <paramref name="extra"/> e restituisce l'errore di avvio.</summary>
    private async Task<(Exception? Error, bool Created)> StartProductionAsync(Dictionary<string, string?>? extra, bool withKeys, DevelopmentKeyStore? store = null)
    {
        await using var database = await TemporaryDatabase.CreateAsync(db);
        await using var host = new IdentityHost(
            "Production", database.ServiceConnectionString, nats.Url, extra, keyStore: store, withOidcKeys: withKeys);
        var error = Record.Exception(() => host.Start());
        return (error, error is null);
    }

    // ------------------------------------------------------------------------------------------ Production

    [Fact]
    public async Task Production_WithoutTheSigningKey_FailsTheStartup_AndNeverUsesTheDevelopmentStore()
    {
        var directory = TempDirectory.NewPath();
        try
        {
            var (error, _) = await StartProductionAsync(
                With(("Identity:EncryptionKeyPem", OidcTestValues.FreshPem())), withKeys: false, new DevelopmentKeyStore(directory));

            Assert.NotNull(error);
            AssertMentions(error, "Identity:SigningKeyPem");
            Assert.False(Directory.Exists(directory), "Fuori da Development nessuna chiave di sviluppo.");
        }
        finally
        {
            TempDirectory.Delete(directory);
        }
    }

    [Fact]
    public async Task Production_WithoutTheEncryptionKey_FailsTheStartup()
    {
        var (error, _) = await StartProductionAsync(With(("Identity:SigningKeyPem", OidcTestValues.FreshPem())), withKeys: false);

        Assert.NotNull(error);
        AssertMentions(error, "Identity:EncryptionKeyPem");
    }

    [Fact]
    public async Task Production_WithNoKeysAtAll_FailsTheStartup()
    {
        var (error, _) = await StartProductionAsync(extra: null, withKeys: false);

        Assert.NotNull(error);
        AssertMentions(error, "Identity:SigningKeyPem");
    }

    public static TheoryData<string, string> InvalidKeys()
    {
        using var rsa = RSA.Create(2048);
        using var weak = RSA.Create(1024);
        using var ec = ECDsa.Create();
        return new TheoryData<string, string>
        {
            { "testo qualunque", "questo non e' una chiave PEM" },
            { "PEM troncato", "-----BEGIN PRIVATE KEY-----\nMIIEvQIBADANBgkqhkiG9w0BAQEFAASC\n-----END PRIVATE KEY-----" },
            { "solo la parte pubblica", rsa.ExportSubjectPublicKeyInfoPem() },
            { "RSA da 1024 bit", weak.ExportPkcs8PrivateKeyPem() },
            { "chiave EC", ec.ExportPkcs8PrivateKeyPem() },
        };
    }

    [Theory]
    [MemberData(nameof(InvalidKeys))]
    public async Task Production_WithAnInvalidKey_FailsWithAClearError_NeverRevealingTheKey(string description, string pem)
    {
        _ = description;
        foreach (var option in new[] { "Identity:SigningKeyPem", "Identity:EncryptionKeyPem" })
        {
            var other = option == "Identity:SigningKeyPem" ? "Identity:EncryptionKeyPem" : "Identity:SigningKeyPem";
            var (error, _) = await StartProductionAsync(With((option, pem), (other, OidcTestValues.FreshPem())), withKeys: false);

            Assert.NotNull(error);
            var messages = Messages(error).ToList();
            AssertMentions(error, option);
            foreach (var line in pem.Split('\n').Where(l => l.Length >= 16 && !l.StartsWith("-----", StringComparison.Ordinal)))
            {
                Assert.DoesNotContain(messages, message => message.Contains(line, StringComparison.Ordinal));
            }
        }
    }

    [Fact]
    public async Task Production_WithoutTheIssuer_OrWithAnHttpOne_FailsTheStartup()
    {
        // Senza Auth:Issuer (nessun valore predefinito fuori da Development).
        var (missing, _) = await StartProductionAsync(With((OidcTestValues.IssuerKey, null)), withKeys: true);
        Assert.NotNull(missing);
        Assert.Contains(Messages(missing), message => message.Contains(OidcTestValues.IssuerKey, StringComparison.Ordinal));

        // http solo in Development.
        var (http, _) = await StartProductionAsync(With((OidcTestValues.IssuerKey, "http://identity.example.test/api/identity")), withKeys: true);
        Assert.NotNull(http);
        Assert.Contains(Messages(http), message => message.Contains(OidcTestValues.IssuerKey, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("Identity:Gateway:ClientSecret", null, "Identity:Gateway:ClientSecret")]
    [InlineData("Identity:Gateway:ClientSecret", "corto", "Identity:Gateway:ClientSecret")]
    [InlineData("Identity:Gateway:RedirectUris:0", null, "Identity:Gateway:RedirectUris")]
    [InlineData("Identity:Gateway:RedirectUris:0", "http://app.example.test/signin-oidc", "Identity:Gateway:RedirectUris")]
    [InlineData("Identity:Gateway:RedirectUris:0", "https://app.example.test/signin-oidc#frammento", "Identity:Gateway:RedirectUris")]
    [InlineData("Identity:Gateway:RedirectUris:0", "/percorso/relativo", "Identity:Gateway:RedirectUris")]
    [InlineData("Identity:Gateway:PostLogoutRedirectUris:0", "http://app.example.test/", "Identity:Gateway:PostLogoutRedirectUris")]
    [InlineData("Identity:Gateway:ClientSecret", "0123456789012345678901234567890", "Identity:Gateway:ClientSecret")]   // 31 caratteri
    [InlineData("Identity:Gateway:ClientSecret", "dev_only_gateway_secret_0123456789abcdef", "Identity:Gateway:ClientSecret")]
    [InlineData(OidcTestValues.IssuerKey, "https://identity.example.test//evil", OidcTestValues.IssuerKey)]
    public async Task Production_WithAnIncompleteOrInvalidGatewayClient_FailsTheStartup_NamingTheKeyButNeverTheValue(string key, string? value, string expectedKey)
    {
        var (error, _) = await StartProductionAsync(With((key, value)), withKeys: true);

        Assert.NotNull(error);
        var messages = Messages(error).ToList();
        Assert.Contains(messages, message => message.Contains(expectedKey, StringComparison.Ordinal));
        Assert.DoesNotContain(messages, message => message.Contains(OidcTestValues.ClientSecret, StringComparison.Ordinal));
        if (value is { Length: > 5 })
        {
            Assert.DoesNotContain(messages, message => message.Contains(value, StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task Production_WithEverythingConfigured_Starts_EvenOnAnUnmigratedSchema()
    {
        // Fuori da Development le migrazioni sono un passo a parte: l'host parte e il client si registrera dopo la migrazione.
        var (error, created) = await StartProductionAsync(extra: null, withKeys: true);

        Assert.Null(error);
        Assert.True(created);
    }

    [Theory]
    [InlineData("Tokens:AccessTokenSeconds", "901")]
    [InlineData("Tokens:AccessTokenSeconds", "0")]
    [InlineData("Tokens:RefreshTokenDays", "0")]
    [InlineData("Tokens:ReuseLeewaySeconds", "-1")]
    public async Task InvalidTokenLifetimes_FailTheStartup_AccessTokenNeverAboveFifteenMinutes(string key, string value)
    {
        await using var host = IdentityHost.Development(db, nats, With(($"Identity:{key}", value)));

        var error = Record.Exception(() => host.Start());

        Assert.NotNull(error);
        Assert.Contains(Messages(error), message => message.Contains($"Identity:{key}", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Production_WithTheSameKeyForSigningAndEncryption_FailsTheStartup()
    {
        var pem = OidcTestValues.FreshPem();

        var (error, _) = await StartProductionAsync(
            With(("Identity:SigningKeyPem", pem), ("Identity:EncryptionKeyPem", pem)), withKeys: false);

        Assert.NotNull(error);
        var messages = Messages(error).ToList();
        Assert.Contains(messages, m => m.Contains("Identity:SigningKeyPem", StringComparison.Ordinal) && m.Contains("Identity:EncryptionKeyPem", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Development_AClientSecretUnderSixteenCharacters_FailsTheStartup()
    {
        await using var host = IdentityHost.Development(db, nats, With(("Identity:Gateway:ClientSecret", "123456789012345")));

        var error = Record.Exception(() => host.Start());

        Assert.NotNull(error);
        Assert.Contains(Messages(error), m => m.Contains("Identity:Gateway:ClientSecret", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Health_Ready_IsNotReadyUntilTheGatewayClientIsRegistered()
    {
        // Schema non migrato fuori da Development: l'host parte, il client non c'e', /health/ready risponde 503.
        await using var database = await TemporaryDatabase.CreateAsync(db);
        await using (var unmigrated = new IdentityHost("Production", database.ServiceConnectionString, nats.Url))
        {
            using var client = unmigrated.Start();
            Assert.Equal(System.Net.HttpStatusCode.ServiceUnavailable, (await client.GetAsync("/health/ready")).StatusCode);
            Assert.Equal(System.Net.HttpStatusCode.OK, (await client.GetAsync("/health/live")).StatusCode);
        }

        // Dopo la migrazione e un riavvio il client e' registrato e il servizio e' pronto.
        await using (var migrator = new IdentityHost("Development", database.ServiceConnectionString, nats.Url))
        {
            migrator.Start();
        }

        await using var restarted = new IdentityHost("Production", database.ServiceConnectionString, nats.Url);
        using var ready = restarted.Start();
        Assert.Equal(System.Net.HttpStatusCode.OK, (await ready.GetAsync("/health/ready")).StatusCode);
    }

    [Fact]
    public async Task Production_TheUnmigratedSchema_IsLoggedAsAnError_NotAWarning()
    {
        await using var database = await TemporaryDatabase.CreateAsync(db);
        var logs = new LogCapture();
        await using var host = new IdentityHost("Production", database.ServiceConnectionString, nats.Url, logProvider: logs);

        host.Start();

        Assert.Contains(
            logs.Entries,
            e => e.Level == Microsoft.Extensions.Logging.LogLevel.Error && e.Text.Contains("non migrato", StringComparison.Ordinal));
    }

    // ------------------------------------------------------------------------------------------ trasporto (DEC-022)

    private static async Task<(string Name, Reply Without, Reply With, Reply FromUntrusted)> ProbeAsync(
        AccountClient client, string name, Func<AccountClient, (string Name, string Value)[], Task<Reply>> send) =>
        (name,
            await send(client, []),
            await send(client, [("X-Forwarded-Proto", "https")]),
            // Un mittente NON fidato (non loopback) che dichiara https: l'intestazione si ignora.
            await send(client, [("X-Forwarded-Proto", "https"), (TestRemoteAddressStartupFilter.Header, "192.0.2.77")]));

    [Fact]
    public async Task Production_HttpRequestsFromLoopback_AreRefusedWithoutForwardedProtoHttps_AndAcceptedWithIt()
    {
        await using var database = await TemporaryDatabase.CreateAsync(db);
        await using (var migrator = new IdentityHost("Development", database.ServiceConnectionString, nats.Url))
        {
            migrator.Start();   // schema migrato e client registrato
        }

        await using var host = new IdentityHost(
            "Production",
            database.ServiceConnectionString,
            nats.Url,
            configureServices: services => services.AddTransient<Microsoft.AspNetCore.Hosting.IStartupFilter, TestRemoteAddressStartupFilter>());
        var client = ClientOf(host);
        _ = host.Services;

        // Richiesta valida per arrivare al gestore: un grant non permesso al client da' un errore OAuth, non il rifiuto di trasporto.
        static Task<Reply> Token(AccountClient c, (string Name, string Value)[] headers) =>
            SendFormAsync(c, "/connect/token", headers, new()
            {
                ["grant_type"] = "client_credentials",
                ["client_id"] = OidcTestValues.ClientId,
                ["client_secret"] = OidcTestValues.ClientSecret,
            });
        static Task<Reply> Revocation(AccountClient c, (string Name, string Value)[] headers) =>
            SendFormAsync(c, "/connect/revocation", headers, new()
            {
                ["token"] = "token-sconosciuto",
                ["client_id"] = OidcTestValues.ClientId,
                ["client_secret"] = OidcTestValues.ClientSecret,
            });
        static Task<Reply> Jwks(AccountClient c, (string Name, string Value)[] headers) => c.GetAsync("/.well-known/jwks", headers);

        var probes = new[]
        {
            await ProbeAsync(client, "jwks", Jwks),
            await ProbeAsync(client, "token", Token),
            await ProbeAsync(client, "revocation", Revocation),
        };

        foreach (var (name, without, with, untrusted) in probes)
        {
            // Senza l'intestazione: rifiutata dal controllo di trasporto di OpenIddict, nessuna chiave e nessun token.
            Assert.True(without.Code == 400, $"{name}: attesi 400, ricevuto {without.Code}");
            Assert.Contains("ID2083", without.Body, StringComparison.Ordinal);
            Assert.DoesNotContain("\"keys\"", without.Body, StringComparison.Ordinal);
            Assert.Contains("ID2083", untrusted.Body, StringComparison.Ordinal);

            // Con l'intestazione dal proxy fidato (loopback): la richiesta raggiunge il gestore.
            Assert.DoesNotContain("ID2083", with.Body, StringComparison.Ordinal);
        }

        var jwks = probes.Single(p => p.Name == "jwks");
        Assert.Equal(200, jwks.With.Code);
        Assert.NotEmpty(jwks.With.Json().GetProperty("keys").EnumerateArray());
        Assert.Equal("unauthorized_client", probes.Single(p => p.Name == "token").With.Json().GetProperty("error").GetString());
        Assert.Equal(200, probes.Single(p => p.Name == "revocation").With.Code);
    }

    private static Task<Reply> SendFormAsync(AccountClient client, string path, (string Name, string Value)[] headers, Dictionary<string, string> form) =>
        client.SendAsync(HttpMethod.Post, path, new FormUrlEncodedContent(form), headers);

    [Fact]
    public async Task TheGatewayClientRegistration_RemovesExtraPermissionsAndOldScopesFromAnExistingRow()
    {
        await using var database = await TemporaryDatabase.CreateAsync(db);
        await using (var first = new IdentityHost("Development", database.ServiceConnectionString, nats.Url))
        {
            first.Start();
        }

        // Una riga "sporca" (permessi in piu', scope vecchi, requisito tolto, tipo diverso): l'avvio la riallinea.
        await AccountsDb.ExecuteAsync(
            database.AdminConnectionString,
            "UPDATE identity.oidc_applications SET permissions = '[\"ept:introspection\",\"gt:password\",\"gt:client_credentials\",\"scp:email\",\"scp:old\",\"scp:activities\",\"scp:ingestion\",\"ept:token\"]', "
            + "requirements = '[]', client_type = 'public', consent_type = 'explicit', "
            + "redirect_uris = '[\"https://old.example/cb\"]', post_logout_redirect_uris = '[\"https://old.example/\"]' "
            + "WHERE client_id = 'metrica-gateway'");

        await using (var second = new IdentityHost("Development", database.ServiceConnectionString, nats.Url))
        {
            second.Start();
        }

        var row = await ClientRowAsync(database.AdminConnectionString);
        Assert.Equal("confidential", Column(row, "client_type"));
        Assert.Equal("implicit", Column(row, "consent_type"));
        Assert.Equal(
            [
                "ept:authorization", "ept:end_session", "ept:revocation", "ept:token",
                "gt:authorization_code", "gt:refresh_token", "rst:code",
                "scp:activities", "scp:analytics", "scp:ingestion", "scp:offline_access", "scp:openid", "scp:profile", "scp:training-plan",
            ],
            JsonArray(Column(row, "permissions")));
        Assert.Equal(["ft:pkce"], JsonArray(Column(row, "requirements")));
        Assert.DoesNotContain("old.example", Column(row, "redirect_uris"), StringComparison.Ordinal);
        Assert.DoesNotContain("old.example", Column(row, "post_logout_redirect_uris"), StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------------------------------ Development

    [Fact]
    public async Task Development_WithoutConfiguredKeys_GeneratesThemOnce_ReusesThem_AndStaysOutsideTheRepository()
    {
        var directory = TempDirectory.NewPath();
        var before = RepositoryKeyFiles();
        try
        {
            string firstKid;
            await using (var first = IdentityHost.Development(db, nats, keyStore: new DevelopmentKeyStore(directory), withOidcKeys: false))
            {
                firstKid = await KeyIdsAsync(first);
            }

            var signing = Path.Combine(directory, DevelopmentKeyStore.SigningKeyFileName);
            var encryption = Path.Combine(directory, DevelopmentKeyStore.EncryptionKeyFileName);
            var signingPem = File.ReadAllText(signing);
            var encryptionPem = File.ReadAllText(encryption);
            Assert.Contains("BEGIN PRIVATE KEY", signingPem, StringComparison.Ordinal);
            Assert.Contains("BEGIN PRIVATE KEY", encryptionPem, StringComparison.Ordinal);
            Assert.NotEqual(signingPem, encryptionPem);
            using (var rsa = RSA.Create())
            {
                rsa.ImportFromPem(signingPem);
                Assert.Equal(2048, rsa.KeySize);
            }

            var written = File.GetLastWriteTimeUtc(signing);
            string secondKid;
            await using (var second = IdentityHost.Development(db, nats, keyStore: new DevelopmentKeyStore(directory), withOidcKeys: false))
            {
                secondKid = await KeyIdsAsync(second);
            }

            Assert.Equal(firstKid, secondKid);                                   // stesse chiavi al secondo avvio
            Assert.Equal(signingPem, File.ReadAllText(signing));                 // mai riscritte
            Assert.Equal(encryptionPem, File.ReadAllText(encryption));
            Assert.Equal(written, File.GetLastWriteTimeUtc(signing));
            Assert.False(Path.GetFullPath(directory).StartsWith(Path.GetFullPath(RepositoryRoot.Path), StringComparison.OrdinalIgnoreCase));
            Assert.Equal(before, RepositoryKeyFiles());                          // nessun file di chiave nel repository
        }
        finally
        {
            TempDirectory.Delete(directory);
        }
    }

    [Fact]
    public async Task Development_ACorruptedKeyFile_FailsWithAClearError_AndIsNeverRegeneratedSilently()
    {
        var directory = TempDirectory.NewPath();
        Directory.CreateDirectory(directory);
        var signing = Path.Combine(directory, DevelopmentKeyStore.SigningKeyFileName);
        await File.WriteAllTextAsync(signing, "-----BEGIN PRIVATE KEY-----\ncorrotto\n-----END PRIVATE KEY-----");
        try
        {
            await using var host = IdentityHost.Development(db, nats, keyStore: new DevelopmentKeyStore(directory), withOidcKeys: false);

            var error = Record.Exception(() => host.Start());

            Assert.NotNull(error);
            var messages = Messages(error).ToList();
            Assert.Contains(messages, message => message.Contains(DevelopmentKeyStore.SigningKeyFileName, StringComparison.Ordinal));
            Assert.Contains(messages, message => message.Contains("cancellarlo", StringComparison.Ordinal));
            Assert.DoesNotContain(messages, message => message.Contains("corrotto", StringComparison.Ordinal));
            Assert.Equal("-----BEGIN PRIVATE KEY-----\ncorrotto\n-----END PRIVATE KEY-----", await File.ReadAllTextAsync(signing));   // intatto
        }
        finally
        {
            TempDirectory.Delete(directory);
        }
    }

    [Fact]
    public async Task Development_ConfiguredKeys_TakePrecedence_AndTheStoreIsNotTouched()
    {
        var directory = TempDirectory.NewPath();
        try
        {
            await using var host = IdentityHost.Development(db, nats, keyStore: new DevelopmentKeyStore(directory));   // chiavi in configurazione
            host.Start();

            Assert.False(Directory.Exists(directory));
        }
        finally
        {
            TempDirectory.Delete(directory);
        }
    }

    [Fact]
    public void Development_TheDevelopmentFile_ProvidesTheIssuerAndTheGatewayClient()
    {
        // Il file reale di appsettings.Development.json: issuer pubblico, segreto dev_only_*, URI del gateway.
        var settings = AppSettings.Read("appsettings.Development.json");
        Assert.Equal("http://localhost:5173/api/identity", settings.String("Auth", "Issuer"));
        Assert.Equal("dev_only_gateway_secret", settings.String("Identity", "Gateway", "ClientSecret"));
        Assert.True(settings.TryGet(out var redirects, "Identity", "Gateway", "RedirectUris"));
        Assert.Equal(
            ["http://localhost:5173/api/bff/signin-oidc", "http://localhost:5080/api/bff/signin-oidc"],
            redirects.EnumerateArray().Select(e => e.GetString()!));
    }

    private static async Task<string> KeyIdsAsync(IdentityHost host)
    {
        var client = host.Start();
        var response = await client.GetAsync("/.well-known/jwks");
        response.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return string.Join(',', document.RootElement.GetProperty("keys").EnumerateArray().Select(k => k.GetProperty("kid").GetString()).Order(StringComparer.Ordinal));
    }

    private static List<string> RepositoryKeyFiles() =>
        Directory.EnumerateFiles(RepositoryRoot.Path, "*.pem", SearchOption.TopDirectoryOnly)
            .Concat(Directory.EnumerateFiles(RepositoryRoot.Path, "signing-key*", SearchOption.TopDirectoryOnly))
            .Concat(Directory.EnumerateFiles(RepositoryRoot.Path, "encryption-key*", SearchOption.TopDirectoryOnly))
            .Concat(Directory.EnumerateFiles(ServicePaths.ProjectDirectory, "*.pem", SearchOption.TopDirectoryOnly))
            .Concat(Directory.EnumerateFiles(ServicePaths.ProjectDirectory, "*-key*", SearchOption.TopDirectoryOnly))
            .Order(StringComparer.Ordinal)
            .ToList();

    // ------------------------------------------------------------------------------------------ client del gateway

    private static async Task<List<(string Column, string? Value)>> ClientRowAsync(string adminConnectionString)
    {
        await using var connection = new NpgsqlConnection(adminConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT client_id, client_type, consent_type, permissions, requirements, redirect_uris, post_logout_redirect_uris, client_secret, application_type "
            + "FROM identity.oidc_applications WHERE client_id = 'metrica-gateway'",
            connection);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync(), "Il client metrica-gateway non e' registrato.");
        var row = new List<(string, string?)>();
        for (var i = 0; i < reader.FieldCount; i++)
        {
            row.Add((reader.GetName(i), reader.IsDBNull(i) ? null : reader.GetString(i)));
        }

        Assert.False(await reader.ReadAsync());   // uno solo
        return row;
    }

    private static string? Column(List<(string Column, string? Value)> row, string name) => row.Single(c => c.Column == name).Value;

    private static string[] JsonArray(string? json) =>
        [.. JsonDocument.Parse(json!).RootElement.EnumerateArray().Select(e => e.GetString()!).Order(StringComparer.Ordinal)];

    [Fact]
    public async Task TheGatewayClient_IsRegisteredAtStartup_WithTheMinimumPermissions()
    {
        await using var database = await TemporaryDatabase.CreateAsync(db);
        await using var host = new IdentityHost("Development", database.ServiceConnectionString, nats.Url);
        host.Start();

        var row = await ClientRowAsync(database.AdminConnectionString);

        Assert.Equal("confidential", Column(row, "client_type"));
        Assert.Equal("implicit", Column(row, "consent_type"));   // nessuna schermata di consenso (prima parte)
        Assert.Equal(
            [
                "ept:authorization",
                "ept:end_session",
                "ept:revocation",
                "ept:token",
                "gt:authorization_code",
                "gt:refresh_token",
                "rst:code",
                "scp:activities",
                "scp:analytics",
                "scp:ingestion",
                "scp:offline_access",
                "scp:openid",
                "scp:profile",
                "scp:training-plan",
            ],
            JsonArray(Column(row, "permissions")));
        Assert.Equal(["ft:pkce"], JsonArray(Column(row, "requirements")));
        // Quelli di appsettings.Development.json (gli indici della configurazione in memoria sostituiscono i primi).
        Assert.Equal([OidcTestValues.SecondRedirectUri, OidcTestValues.RedirectUri], JsonArray(Column(row, "redirect_uris")));
        Assert.Equal(["http://localhost:5080/", OidcTestValues.PostLogoutUri], JsonArray(Column(row, "post_logout_redirect_uris")));
        // Il segreto si conserva solo come hash.
        Assert.NotNull(Column(row, "client_secret"));
        Assert.DoesNotContain(OidcTestValues.ClientSecret, string.Join('|', row.Select(c => c.Value)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheGatewayClientRegistration_IsIdempotent_AndAlignsToTheConfiguration()
    {
        await using var database = await TemporaryDatabase.CreateAsync(db);

        // Tre avvii successivi: un solo client; il segreto cambiato in configurazione sostituisce quello vecchio.
        await using (var first = new IdentityHost("Development", database.ServiceConnectionString, nats.Url))
        {
            first.Start();
        }

        await using (var second = new IdentityHost("Development", database.ServiceConnectionString, nats.Url))
        {
            second.Start();
            Assert.Equal(1, await CountClientsAsync(database.AdminConnectionString));
        }

        const string newSecret = "un-nuovo-segreto-di-prova-0123456789";
        await using (var third = new IdentityHost(
                         "Development", database.ServiceConnectionString, nats.Url,
                         With(("Identity:Gateway:ClientSecret", newSecret))))
        {
            var client = ClientOf(third);
            _ = third.Services;
            var account = await RegisterAsync(client);
            var pkce = Pkce.New();
            var code = OidcFlow.LocationParameter(await OidcFlow.AuthorizeAsync(account, pkce), "code")!;

            var oldSecret = await OidcFlow.ExchangeAsync(client.NewSession(), code, pkce.Verifier);
            Assert.Equal(401, oldSecret.Code);   // il segreto di prima non vale piu'

            var pkce2 = Pkce.New();
            var code2 = OidcFlow.LocationParameter(await OidcFlow.AuthorizeAsync(account, pkce2), "code")!;
            var current = await OidcFlow.ExchangeAsync(client.NewSession(), code2, pkce2.Verifier, clientSecret: newSecret);
            Assert.Equal(200, current.Code);
            Assert.Equal(1, await CountClientsAsync(database.AdminConnectionString));
        }
    }

    [Fact]
    public async Task TheGatewayClientRegistration_ReplacesTheRedirectUris_NeverMergesThem()
    {
        await using var database = await TemporaryDatabase.CreateAsync(db);
        await using (var development = new IdentityHost("Development", database.ServiceConnectionString, nats.Url))
        {
            development.Start();   // applica le migrazioni e registra gli URI di sviluppo
        }

        await using var production = new IdentityHost("Production", database.ServiceConnectionString, nats.Url);
        production.Start();

        var row = await ClientRowAsync(database.AdminConnectionString);
        Assert.Equal([OidcTestValues.ProductionRedirectUri], JsonArray(Column(row, "redirect_uris")));
        Assert.Equal([OidcTestValues.ProductionPostLogoutUri], JsonArray(Column(row, "post_logout_redirect_uris")));
    }

    [Fact]
    public async Task TheGatewayClientRegistration_WithManyInstancesStartingTogether_NeverFails_AndLeavesOneClient()
    {
        await using var database = await TemporaryDatabase.CreateAsync(db);
        await using (var migrator = new IdentityHost("Development", database.ServiceConnectionString, nats.Url))
        {
            migrator.Start();
        }

        const int instances = 4;
        var hosts = Enumerable.Range(0, instances)
            .Select(_ => new IdentityHost("Production", database.ServiceConnectionString, nats.Url))
            .ToList();
        try
        {
            using var gate = new Barrier(instances);
            var clients = await Task.WhenAll(hosts.Select(host => Task.Factory.StartNew(
                () =>
                {
                    gate.SignalAndWait();
                    return host.Start();
                },
                TaskCreationOptions.LongRunning)));

            clients.ToList().ForEach(client => client.Dispose());
            Assert.Equal(1, await CountClientsAsync(database.AdminConnectionString));
        }
        finally
        {
            foreach (var host in hosts)
            {
                await host.DisposeAsync();
            }
        }
    }

    private static async Task<long> CountClientsAsync(string adminConnectionString) =>
        (long)(await AccountsDb.ScalarAsync(adminConnectionString, "SELECT count(*) FROM identity.oidc_applications WHERE client_id = 'metrica-gateway'"))!;

    private static async Task<AccountClient> RegisterAsync(AccountClient client)
    {
        var session = client.NewSession();
        var reply = await session.PostAsync("/account/register", new { email = Unique.Email(), password = Unique.Password(), displayName = "Utente" });
        Assert.Equal(201, reply.Code);
        return session;
    }
}
