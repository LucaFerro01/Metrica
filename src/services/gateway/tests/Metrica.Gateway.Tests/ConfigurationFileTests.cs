using System.Text.Json;

namespace Metrica.Gateway.Tests;

/// <summary>Lettore dei file <c>appsettings*.json</c> reali del servizio.</summary>
internal sealed class AppSettings(JsonElement root)
{
    public JsonElement Root { get; } = root;

    public static AppSettings Read(string fileName)
    {
        var path = Path.Combine(ServicePaths.ProjectDirectory, fileName);
        using var document = JsonDocument.Parse(
            File.ReadAllText(path),
            new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        return new AppSettings(document.RootElement.Clone());
    }

    public bool TryGet(out JsonElement element, params string[] path)
    {
        element = Root;
        foreach (var segment in path)
        {
            if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(segment, out element))
            {
                return false;
            }
        }

        return true;
    }

    public string String(params string[] path) =>
        TryGet(out var element, path) && element.ValueKind == JsonValueKind.String
            ? element.GetString()!
            : throw new InvalidOperationException($"Chiave stringa assente: {string.Join(':', path)}");

    /// <summary>Tutti i valori stringa sotto un elemento, a qualunque profondita'.</summary>
    public static IEnumerable<string> Strings(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.String => [element.GetString()!],
        JsonValueKind.Object => element.EnumerateObject().SelectMany(p => Strings(p.Value)),
        JsonValueKind.Array => element.EnumerateArray().SelectMany(Strings),
        _ => [],
    };
}

/// <summary>
/// Controlli sui file di configurazione del servizio: solo loopback (DEC-009), rotte e cluster come da piano, nessun segreto
/// e nessuna regola di log che riattivi il log della query string (REQ-034). Non avviano nulla.
/// </summary>
public sealed class ConfigurationFileTests
{
    [Fact]
    public void AppSettings_BindKestrelToLocalhostOnPort5080_Only()
    {
        var settings = AppSettings.Read("appsettings.json");

        Assert.True(settings.TryGet(out var endpoints, "Kestrel", "Endpoints"));
        var endpoint = Assert.Single(endpoints.EnumerateObject());
        Assert.Equal("http://localhost:5080", settings.String("Kestrel", "Endpoints", endpoint.Name, "Url"));
    }

    [Fact]
    public void NoAppSettingsFile_ListensOnAWildcardOrOnAnotherPort()
    {
        var files = ServicePaths.AppSettingsFiles();
        Assert.NotEmpty(files);

        foreach (var file in files)
        {
            var settings = AppSettings.Read(Path.GetFileName(file));
            Assert.False(settings.TryGet(out _, "Urls"), $"{Path.GetFileName(file)}: la chiave 'Urls' e' vietata, vale Kestrel:Endpoints.");

            if (!settings.TryGet(out var kestrel, "Kestrel"))
            {
                continue;
            }

            foreach (var value in AppSettings.Strings(kestrel))
            {
                Assert.DoesNotContain("0.0.0.0", value);
                Assert.DoesNotContain("*", value);
                Assert.DoesNotContain("+", value);
                Assert.DoesNotContain("[::]", value);
                Assert.Equal("http://localhost:5080", value);
            }
        }
    }

    [Fact]
    public void LaunchSettings_DefineNoUrlAndNoWildcardBinding_AndRunInDevelopment()
    {
        var path = Path.Combine(ServicePaths.ProjectDirectory, "Properties", "launchSettings.json");
        Assert.True(File.Exists(path), "launchSettings.json atteso (come gli altri servizi).");

        // L'indirizzo viene solo da Kestrel:Endpoints: un applicationUrl (ASPNETCORE_URLS) potrebbe aprire altre interfacce.
        var text = File.ReadAllText(path);
        Assert.DoesNotContain("applicationUrl", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("ASPNETCORE_URLS", text, StringComparison.OrdinalIgnoreCase);
        foreach (var forbidden in new[] { "http://+:", "https://+:", "[::]", "0.0.0.0", "*" })
        {
            Assert.DoesNotContain(forbidden, text, StringComparison.OrdinalIgnoreCase);
        }

        using var document = JsonDocument.Parse(text);
        var profile = Assert.Single(document.RootElement.GetProperty("profiles").EnumerateObject());
        Assert.Equal("Project", profile.Value.GetProperty("commandName").GetString());
        Assert.False(profile.Value.GetProperty("launchBrowser").GetBoolean());
        Assert.Equal("Development", profile.Value.GetProperty("environmentVariables").GetProperty("ASPNETCORE_ENVIRONMENT").GetString());
    }

    [Fact]
    public void Clusters_PointToTheFiveServicesOnLoopback()
    {
        var settings = AppSettings.Read("appsettings.json");

        Assert.True(settings.TryGet(out var clusters, "ReverseProxy", "Clusters"));
        Assert.Equal(["activities", "analytics", "identity", "ingestion", "training-plan"], clusters.EnumerateObject().Select(c => c.Name).Order(StringComparer.Ordinal));
        Assert.Equal("http://127.0.0.1:5081", settings.String("ReverseProxy", "Clusters", "ingestion", "Destinations", "primary", "Address"));
        Assert.Equal("http://127.0.0.1:5082", settings.String("ReverseProxy", "Clusters", "activities", "Destinations", "primary", "Address"));
        Assert.Equal("http://127.0.0.1:5083", settings.String("ReverseProxy", "Clusters", "identity", "Destinations", "primary", "Address"));
        Assert.Equal("http://127.0.0.1:5084", settings.String("ReverseProxy", "Clusters", "analytics", "Destinations", "primary", "Address"));
        Assert.Equal("http://127.0.0.1:5085", settings.String("ReverseProxy", "Clusters", "training-plan", "Destinations", "primary", "Address"));
        foreach (var cluster in clusters.EnumerateObject())
        {
            Assert.Single(cluster.Value.GetProperty("Destinations").EnumerateObject());
        }
    }

    [Fact]
    public void Routes_AreExactlyTheSixDeclaredOnes_WithTheirPolicies_WithoutHostRestrictionsOrTotalTimeout()
    {
        var settings = AppSettings.Read("appsettings.json");

        Assert.True(settings.TryGet(out var routes, "ReverseProxy", "Routes"));
        Assert.Equal(
            ["activities", "analytics", "identity", "ingestion", "strava-webhook", "training-plan"], routes.EnumerateObject().Select(r => r.Name).Order(StringComparer.Ordinal));
        Assert.Equal("ingestion", settings.String("ReverseProxy", "Routes", "ingestion", "ClusterId"));
        Assert.Equal("/api/ingestion/{**remainder}", settings.String("ReverseProxy", "Routes", "ingestion", "Match", "Path"));
        Assert.Equal("activities", settings.String("ReverseProxy", "Routes", "activities", "ClusterId"));
        Assert.Equal("/api/activities/{**remainder}", settings.String("ReverseProxy", "Routes", "activities", "Match", "Path"));
        Assert.Equal("analytics", settings.String("ReverseProxy", "Routes", "analytics", "ClusterId"));
        Assert.Equal("/api/analytics/{**remainder}", settings.String("ReverseProxy", "Routes", "analytics", "Match", "Path"));
        Assert.True(settings.TryGet(out var analyticsTransforms, "ReverseProxy", "Routes", "analytics", "Transforms"));
        Assert.Contains(analyticsTransforms.EnumerateArray(), t => t.TryGetProperty("PathRemovePrefix", out var prefix) && prefix.GetString() == "/api/analytics");
        Assert.Equal("training-plan", settings.String("ReverseProxy", "Routes", "training-plan", "ClusterId"));
        Assert.Equal("/api/training-plan/{**remainder}", settings.String("ReverseProxy", "Routes", "training-plan", "Match", "Path"));
        Assert.True(settings.TryGet(out var trainingPlanTransforms, "ReverseProxy", "Routes", "training-plan", "Transforms"));
        Assert.Contains(trainingPlanTransforms.EnumerateArray(), t => t.TryGetProperty("PathRemovePrefix", out var prefix) && prefix.GetString() == "/api/training-plan");
        Assert.Equal("identity", settings.String("ReverseProxy", "Routes", "identity", "ClusterId"));
        Assert.Equal("/api/identity/{**remainder}", settings.String("ReverseProxy", "Routes", "identity", "Match", "Path"));

        // Webhook di Strava (DEC-003): rotta pubblica verso ingestion, con lo stesso percorso (nessun prefisso tolto).
        Assert.Equal("ingestion", settings.String("ReverseProxy", "Routes", "strava-webhook", "ClusterId"));
        Assert.Equal("/webhooks/strava/{**remainder}", settings.String("ReverseProxy", "Routes", "strava-webhook", "Match", "Path"));
        Assert.Equal("anonymous", settings.String("ReverseProxy", "Routes", "strava-webhook", "AuthorizationPolicy"));
        Assert.False(
            settings.TryGet(out var webhookTransforms, "ReverseProxy", "Routes", "strava-webhook", "Transforms")
            && webhookTransforms.EnumerateArray().Any(t => t.TryGetProperty("PathRemovePrefix", out _) || t.TryGetProperty("PathPrefix", out _)),
            "strava-webhook: il percorso arriva a ingestion intatto.");

        // Politiche (DEC-012): le rotte dei servizi richiedono la sessione, identity e' raggiungibile senza.
        Assert.Equal("session", settings.String("ReverseProxy", "Routes", "ingestion", "AuthorizationPolicy"));
        Assert.Equal("session", settings.String("ReverseProxy", "Routes", "activities", "AuthorizationPolicy"));
        Assert.Equal("session", settings.String("ReverseProxy", "Routes", "analytics", "AuthorizationPolicy"));
        Assert.Equal("session", settings.String("ReverseProxy", "Routes", "training-plan", "AuthorizationPolicy"));
        Assert.Equal("anonymous", settings.String("ReverseProxy", "Routes", "identity", "AuthorizationPolicy"));
        Assert.True(settings.TryGet(out var transforms, "ReverseProxy", "Routes", "identity", "Transforms"));
        Assert.Contains(transforms.EnumerateArray(), t => t.TryGetProperty("PathRemovePrefix", out var prefix) && prefix.GetString() == "/api/identity");

        foreach (var route in routes.EnumerateObject())
        {
            Assert.False(route.Value.TryGetProperty("Match", out var match) && match.TryGetProperty("Hosts", out _));
            Assert.False(route.Value.TryGetProperty("Timeout", out _), $"{route.Name}: nessun timeout totale sulla rotta (upload lenti ma legittimi).");
        }
    }

    [Fact]
    public void IdentityRoute_SetsTheForwardedForHeaderItself_InsteadOfAppendingTheClientOne()
    {
        // DEC-015: identity si fida di X-Forwarded-For solo perche' lo imposta il gateway (Set, mai Append).
        var settings = AppSettings.Read("appsettings.json");

        Assert.True(settings.TryGet(out var transforms, "ReverseProxy", "Routes", "identity", "Transforms"));
        var forwarded = Assert.Single(transforms.EnumerateArray(), t => t.TryGetProperty("X-Forwarded", out _));
        Assert.Equal("Set", forwarded.GetProperty("X-Forwarded").GetString());
        Assert.Equal("Set", forwarded.GetProperty("For").GetString());
        Assert.Equal("Set", forwarded.GetProperty("Proto").GetString());
        Assert.Equal("Set", forwarded.GetProperty("Host").GetString());
    }

    [Fact]
    public void ActivityTimeout_IsTheIdleTimeoutOf100Seconds_NotATotalTimeout()
    {
        var settings = AppSettings.Read("appsettings.json");

        foreach (var cluster in new[] { "ingestion", "activities", "identity", "analytics", "training-plan" })
        {
            Assert.Equal("00:01:40", settings.String("ReverseProxy", "Clusters", cluster, "HttpRequest", "ActivityTimeout"));
        }
    }

    [Fact]
    public void DevelopmentSettings_DeclareTheAuthAndBffSectionsWithTheDevelopmentValues()
    {
        var settings = AppSettings.Read("appsettings.Development.json");

        Assert.Equal("http://localhost:5173/api/identity", settings.String("Auth", "Issuer"));
        Assert.Equal("http://127.0.0.1:5083", settings.String("Auth", "BackchannelAddress"));
        Assert.Equal("http://localhost:5173", settings.String("Bff", "PublicOrigin"));
        Assert.Equal("metrica-gateway", settings.String("Bff", "ClientId"));
        Assert.Equal("dev_only_gateway_secret", settings.String("Bff", "ClientSecret"));
        Assert.True(settings.TryGet(out var session, "Bff", "Session"));
        Assert.Equal(14, session.GetProperty("AbsoluteDays").GetInt32());
        Assert.Equal(60, session.GetProperty("RefreshLeadSeconds").GetInt32());
        Assert.Equal(10_000, session.GetProperty("MaxSessions").GetInt32());
    }

    [Fact]
    public void BaseSettings_CarryNoAuthOrBffValues_SoOutsideDevelopmentTheyMustBeProvided()
    {
        var settings = AppSettings.Read("appsettings.json");

        Assert.False(settings.TryGet(out _, "Auth"), "appsettings.json: Auth e' solo di sviluppo o dell'ambiente.");
        Assert.False(settings.TryGet(out _, "Bff"), "appsettings.json: Bff e' solo di sviluppo o dell'ambiente.");
    }

    [Fact]
    public void EverySecretLikeValueInTheFiles_IsADevOnlyValue()
    {
        foreach (var file in ServicePaths.AppSettingsFiles())
        {
            var name = Path.GetFileName(file);
            var settings = AppSettings.Read(name);
            foreach (var (key, value) in Flatten(settings.Root, string.Empty))
            {
                if (key.Contains("Secret", StringComparison.OrdinalIgnoreCase)
                    || key.Contains("Password", StringComparison.OrdinalIgnoreCase)
                    || key.Contains("Token", StringComparison.OrdinalIgnoreCase)
                    || key.Contains("Key", StringComparison.OrdinalIgnoreCase))
                {
                    Assert.True(value.StartsWith("dev_only_", StringComparison.Ordinal), $"{name}: {key} deve essere un valore dev_only_*.");
                }
            }
        }
    }

    [Fact]
    public void NoGatewayConfigurationFile_ContainsASecretOtherThanADevOnlyValue()
    {
        // REQ-026 / vincoli globali: nessun segreto nel repository. Oltre ai nomi di chiave (test sopra) si guardano i VALORI:
        // niente token JWT, chiavi PEM, intestazioni Authorization/Bearer, e nessuna stringa lunga e opaca (aspetto di un
        // segreto) che non inizi con dev_only_. Vale per ogni file di configurazione e per le impostazioni di avvio.
        var files = ServicePaths.AppSettingsFiles()
            .Append(Path.Combine(ServicePaths.ProjectDirectory, "Properties", "launchSettings.json"))
            .ToList();
        var opaque = new System.Text.RegularExpressions.Regex("^[A-Za-z0-9+/=_-]{24,}$");

        foreach (var file in files)
        {
            var name = Path.GetFileName(file);
            var text = File.ReadAllText(file);
            Assert.DoesNotContain("-----BEGIN", text, StringComparison.Ordinal);
            Assert.DoesNotContain("eyJ", text, StringComparison.Ordinal);
            Assert.DoesNotContain("Bearer ", text, StringComparison.OrdinalIgnoreCase);

            using var document = JsonDocument.Parse(text, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            foreach (var (key, value) in Flatten(document.RootElement, string.Empty))
            {
                if (opaque.IsMatch(value))
                {
                    Assert.True(value.StartsWith("dev_only_", StringComparison.Ordinal), $"{name}: {key} sembra un segreto e non e' un valore dev_only_*.");
                }
            }
        }
    }

    private static IEnumerable<(string Key, string Value)> Flatten(JsonElement element, string prefix) => element.ValueKind switch
    {
        JsonValueKind.Object => element.EnumerateObject().SelectMany(p => Flatten(p.Value, prefix.Length == 0 ? p.Name : prefix + ":" + p.Name)),
        JsonValueKind.String => [(prefix, element.GetString()!)],
        _ => [],
    };

    [Fact]
    public void NoConnectionStrings_NoSecrets_NoDevelopmentIdentity()
    {
        foreach (var file in ServicePaths.AppSettingsFiles())
        {
            var name = Path.GetFileName(file);
            var settings = AppSettings.Read(name);

            Assert.False(settings.TryGet(out _, "ConnectionStrings"), $"{name}: il gateway non ha database.");
            Assert.False(settings.TryGet(out _, "Dev"), $"{name}: il gateway non ha un'identita' di sviluppo.");
            Assert.False(settings.TryGet(out _, "Nats"), $"{name}: il gateway non usa NATS.");
        }
    }

    [Fact]
    public void AppSettings_HaveNoProviderSpecificLogLevelRules_AndNoLowerHostingOrProxyLevel()
    {
        // REQ-034: AddServiceDefaults filtra Microsoft.AspNetCore.Hosting.Diagnostics a Warning (log di path e query string) e il
        // gateway fa lo stesso per Yarp.ReverseProxy (che a Information logga l'URL di destinazione con la query).
        // Una regola Logging:<provider>:LogLevel (es. Console) vincerebbe sul filtro e lo riattiverebbe.
        foreach (var file in ServicePaths.AppSettingsFiles())
        {
            var name = Path.GetFileName(file);
            var settings = AppSettings.Read(name);
            if (!settings.TryGet(out var logging, "Logging"))
            {
                continue;
            }

            foreach (var provider in logging.EnumerateObject().Where(p => p.Name != "LogLevel"))
            {
                Assert.False(
                    provider.Value.ValueKind == JsonValueKind.Object && provider.Value.TryGetProperty("LogLevel", out _),
                    $"{name}: Logging:{provider.Name}:LogLevel e' vietato (REQ-034).");
            }

            if (logging.TryGetProperty("LogLevel", out var levels))
            {
                foreach (var rule in levels.EnumerateObject().Where(r =>
                    r.Name.StartsWith("Microsoft.AspNetCore.Hosting.Diagnostics", StringComparison.Ordinal)
                    || r.Name.StartsWith("Yarp", StringComparison.Ordinal)))
                {
                    Assert.True(
                        Enum.TryParse<Microsoft.Extensions.Logging.LogLevel>(rule.Value.GetString(), out var parsed)
                        && parsed >= Microsoft.Extensions.Logging.LogLevel.Warning,
                        $"{name}: {rule.Name} deve restare almeno Warning (REQ-034).");
                }
            }
        }
    }

    [Fact]
    public void ProductionSources_NeverEnableSensitiveLoggingOfData_AndDoNotWriteToTheConsoleDirectly()
    {
        // Composta a runtime: il file del test non contiene la stringa vietata (REQ-034).
        var forbidden = "EnableSensitive" + "DataLogging";
        var sources = ServicePaths.ProductionSources().ToList();

        Assert.NotEmpty(sources);
        Assert.DoesNotContain(sources, p => File.ReadAllText(p).Contains(forbidden, StringComparison.Ordinal));
        Assert.DoesNotContain(sources, p => File.ReadAllText(p).Contains("Console.", StringComparison.Ordinal));
    }
}
