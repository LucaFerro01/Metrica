using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Metrica.Ingestion.Jobs;
using Metrica.Ingestion.Strava;

namespace Metrica.Ingestion.Tests;

/// <summary>
/// Opzioni <c>Identity:*</c> e <c>Strava:ApiBaseUrl</c> (T08, REQ-027, DEC-001, DEC-022): validazione pigra (nulla e' obbligatorio con la
/// sincronizzazione spenta), regola del trasporto e del segreto fuori da Development, mai il valore del segreto negli errori.
/// </summary>
[Trait("Category", "Sync")]
public sealed class ClientOptionsTests
{
    private const string StrongSecret = "Q7fK2mXv9LpR4tYw8NcB1zHs6JdG3aEu0VoPiTrM";

    private static IdentityClientOptions Resolve(string environment, params (string Key, string Value)[] settings)
    {
        using var rig = IdentityRig.Create(settings.ToDictionary(s => s.Key, s => (string?)s.Value), environment);
        return rig.Services.GetRequiredService<IOptions<IdentityClientOptions>>().Value;
    }

    private static string Failure(string environment, params (string Key, string Value)[] settings)
    {
        var error = Assert.Throws<OptionsValidationException>(() => Resolve(environment, settings));
        return string.Join(" | ", error.Failures);
    }

    [Theory]
    [InlineData("https://identity.internal:5083")]
    [InlineData("http://127.0.0.1:5083")]
    [InlineData("http://localhost:5083")]
    [InlineData("http://[::1]:5083")]
    public void Production_AcceptsHttpsAndLoopbackHttp_WithAStrongSecret(string address)
    {
        var options = Resolve("Production", ("Identity:InternalAddress", address), ("Identity:ClientSecret", StrongSecret));

        Assert.Equal(address, options.InternalAddress);
        Assert.Equal("metrica-ingestion", options.ClientId);
    }

    [Theory]
    [InlineData("http://identity.internal:5083")]
    [InlineData("http://10.0.0.5:5083")]
    [InlineData("ftp://127.0.0.1")]
    [InlineData("identity")]
    [InlineData("https://utente:segreto@identity.internal")]
    [InlineData("https://identity.internal/?x=1")]
    [InlineData("https://identity.internal/#x")]
    public void Production_RejectsAnUnsafeOrMalformedAddress_NamingTheKey(string address)
    {
        var message = Failure("Production", ("Identity:InternalAddress", address), ("Identity:ClientSecret", StrongSecret));

        Assert.Contains("Identity:InternalAddress", message);
        Assert.DoesNotContain(StrongSecret, message);
        Assert.DoesNotContain("segreto@", message);
    }

    [Theory]
    [InlineData("dev_only_ingestion_client_secret")]
    [InlineData("dev_only_Q7fK2mXv9LpR4tYw8NcB1zHs6JdG3aEu0VoPiTrM")]
    [InlineData("troppo-corto")]
    [InlineData("Q7fK2mXv9LpR4tYw8NcB1zHs6JdG3aE")]   // 31 caratteri
    [InlineData("")]
    public void Production_RejectsAWeakOrMissingSecret_WithoutEchoingIt(string secret)
    {
        var message = Failure("Production", ("Identity:InternalAddress", "https://identity.internal"), ("Identity:ClientSecret", secret));

        Assert.Contains("Identity:ClientSecret", message);
        if (secret.Length > 0)
        {
            Assert.DoesNotContain(secret, message);
        }
    }

    [Fact]
    public void Production_AcceptsASecretOfExactlyTheMinimumLength()
    {
        var secret = StrongSecret[..IdentityClientOptions.MinSecretLength];

        Assert.Equal(secret, Resolve("Production", ("Identity:InternalAddress", "https://identity.internal"), ("Identity:ClientSecret", secret)).ClientSecret);
    }

    [Fact]
    public void Production_WithTheSyncOnAndNoIdentity_IsRejected_NamingBothKeys()
    {
        var message = Failure("Production", ("Sync:Enabled", "true"));

        Assert.Contains("Identity:InternalAddress", message);
        Assert.Contains("Identity:ClientSecret", message);
    }

    [Fact]
    public void Production_WithTheSyncOffAndNoIdentity_NeedsNothing()
    {
        var options = Resolve("Production");

        Assert.Null(options.InternalAddress);
        Assert.Null(options.ClientSecret);
    }

    [Fact]
    public void Development_WithTheSyncOnAndNoIdentity_StartsAnyway_AndTheClientFailsOnFirstUse()
    {
        // Gli host esistenti (anche con Sync:Enabled=true) non cambiano comportamento: nessuna configurazione obbligatoria in Development.
        var options = Resolve("Development", ("Sync:Enabled", "true"));

        Assert.Null(options.InternalAddress);
    }

    [Fact]
    public void Development_AcceptsTheDevOnlySecretAndHttp()
    {
        var options = Resolve("Development", ("Identity:InternalAddress", "http://identity.dev:5083"), ("Identity:ClientSecret", "dev_only_ingestion_client_secret"));

        Assert.Equal("dev_only_ingestion_client_secret", options.ClientSecret);
    }

    [Theory]
    [InlineData("Identity:InternalAddress")]
    [InlineData("Identity:ClientSecret")]
    public void Development_OnceIdentityIsConfigured_BothAddressAndSecretAreNeeded(string only)
    {
        var message = Failure("Development", (only, only.EndsWith("Address", StringComparison.Ordinal) ? "http://127.0.0.1:5083" : "dev_only_x"));

        Assert.Contains(only == "Identity:ClientSecret" ? "Identity:InternalAddress" : "Identity:ClientSecret", message);
    }

    [Theory]
    [InlineData("Development")]
    [InlineData("Production")]
    public void UnknownIdentityKeys_AreRejected_NamingTheKey(string environment)
    {
        var message = Failure(environment, ("Identity:Typo", "1"));

        Assert.Contains("Identity:Typo", message);
    }

    [Fact]
    public void ABlankClientId_IsRejected()
    {
        var message = Failure(
            "Development", ("Identity:InternalAddress", "http://127.0.0.1:5083"), ("Identity:ClientSecret", "dev_only_x"), ("Identity:ClientId", "  "));

        Assert.Contains("Identity:ClientId", message);
    }

    private static StravaOptions ResolveStrava(params (string Key, string Value)[] settings)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings.ToDictionary(s => s.Key, s => (string?)s.Value)).Build();
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddSyncJobs();
        using var provider = services.BuildServiceProvider();
        return provider.GetRequiredService<IOptions<StravaOptions>>().Value;
    }

    [Fact]
    public void StravaApiBaseUrl_DefaultsToTheRealApi()
    {
        Assert.Equal("https://www.strava.com/api/v3", ResolveStrava().ApiBaseUrl);
    }

    [Theory]
    [InlineData("https://api.strava.example/api/v3")]
    [InlineData("http://127.0.0.1:20001/api/v3")]
    [InlineData("http://localhost:20001/api/v3")]
    public void StravaApiBaseUrl_AcceptsHttpsAndLoopbackHttp(string url)
    {
        Assert.Equal(url, ResolveStrava(("Strava:ApiBaseUrl", url)).ApiBaseUrl);
    }

    [Theory]
    [InlineData("http://www.strava.com/api/v3")]
    [InlineData("ftp://www.strava.com/api/v3")]
    [InlineData("/api/v3")]
    [InlineData("https://utente:segreto@www.strava.com/api/v3")]
    [InlineData("https://www.strava.com/api/v3?x=1")]
    [InlineData("https://www.strava.com/api/v3#x")]
    [InlineData("")]
    public void StravaApiBaseUrl_RejectsUnsafeValues_NamingTheKey(string url)
    {
        var error = Assert.Throws<OptionsValidationException>(() => ResolveStrava(("Strava:ApiBaseUrl", url)));

        var message = string.Join(" | ", error.Failures);
        Assert.Contains("Strava:ApiBaseUrl", message);
        Assert.DoesNotContain("segreto@", message);
    }
}
