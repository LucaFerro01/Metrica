using Microsoft.Extensions.Configuration;
using Xunit;

namespace Metrica.ServiceDefaults.Tests;

/// <summary>Opzioni della sezione <c>Auth</c> (REQ-015, DEC-006, DEC-008): lette e convalidate all'avvio.</summary>
[Trait("Category", "Auth")]
public sealed class AuthOptionsTests
{
    private static IConfiguration Configuration(params (string Key, string? Value)[] values) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(values.Select(v => new KeyValuePair<string, string?>(v.Key, v.Value)))
            .Build();

    [Fact]
    public void Load_ValidSection_ReadsValuesAndDefaultClockSkew()
    {
        var options = AuthOptions.Load(Configuration(
            ("Auth:Issuer", "http://localhost:5173/api/identity"),
            ("Auth:BackchannelAddress", "http://127.0.0.1:5083")));

        Assert.NotNull(options);
        Assert.Equal("http://localhost:5173/api/identity", options.Issuer);
        Assert.Equal("http://127.0.0.1:5083", options.BackchannelAddress);
        Assert.Equal(30, options.ClockSkewSeconds);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("1")]
    [InlineData("120")]
    public void Load_ClockSkewInRange_IsAccepted(string value)
    {
        var options = AuthOptions.Load(Configuration(
            ("Auth:Issuer", "https://identity.example/"),
            ("Auth:BackchannelAddress", "https://identity.internal"),
            ("Auth:ClockSkewSeconds", value)));

        Assert.Equal(int.Parse(value), options!.ClockSkewSeconds);
    }

    [Fact]
    public void Load_NoSection_ReturnsNull() =>
        Assert.Null(AuthOptions.Load(Configuration(("Altro:Chiave", "x"))));

    [Fact]
    public void Load_SectionWithOnlyEmptyValues_ReturnsNull() =>
        Assert.Null(AuthOptions.Load(Configuration(("Auth:Issuer", ""), ("Auth:BackchannelAddress", null))));

    public static TheoryData<string, string?, string?, string?, string> InvalidSections => new()
    {
        { "issuer mancante", null, "http://127.0.0.1:5083", null, "Auth:Issuer" },
        { "issuer relativo", "identity/api", "http://127.0.0.1:5083", null, "Auth:Issuer" },
        { "issuer non URI", "non un uri", "http://127.0.0.1:5083", null, "Auth:Issuer" },
        { "backchannel mancante", "http://localhost:5173/api/identity", null, null, "Auth:BackchannelAddress" },
        { "backchannel relativo", "http://localhost:5173/api/identity", "127.0.0.1:5083", null, "Auth:BackchannelAddress" },
        { "backchannel ftp", "http://localhost:5173/api/identity", "ftp://127.0.0.1/jwks", null, "Auth:BackchannelAddress" },
        { "backchannel file", "http://localhost:5173/api/identity", "file:///c:/jwks", null, "Auth:BackchannelAddress" },
        { "skew negativo", "http://localhost:5173/api/identity", "http://127.0.0.1:5083", "-1", "Auth:ClockSkewSeconds" },
        { "skew oltre 120", "http://localhost:5173/api/identity", "http://127.0.0.1:5083", "121", "Auth:ClockSkewSeconds" },
        { "skew non numerico", "http://localhost:5173/api/identity", "http://127.0.0.1:5083", "abc", "Auth:ClockSkewSeconds" },
        { "skew decimale", "http://localhost:5173/api/identity", "http://127.0.0.1:5083", "1.5", "Auth:ClockSkewSeconds" },
    };

    [Theory]
    [MemberData(nameof(InvalidSections))]
    public void Load_InvalidValue_FailsNamingTheKey(
        string caseName, string? issuer, string? backchannel, string? skew, string expectedKey)
    {
        _ = caseName;
        var configuration = Configuration(
            ("Auth:Issuer", issuer), ("Auth:BackchannelAddress", backchannel), ("Auth:ClockSkewSeconds", skew));

        var ex = Assert.Throws<InvalidOperationException>(() => AuthOptions.Load(configuration));

        Assert.Contains(expectedKey, ex.Message);
    }

    [Fact]
    public void Load_UnknownKey_IsRejected()
    {
        var configuration = Configuration(
            ("Auth:Issuer", "http://localhost:5173/api/identity"),
            ("Auth:BackchannelAddress", "http://127.0.0.1:5083"),
            ("Auth:Audience", "metrica-ingestion"));

        var ex = Assert.Throws<InvalidOperationException>(() => AuthOptions.Load(configuration));

        Assert.Contains("Auth", ex.Message);
    }

    [Fact]
    public void Load_UnknownKeyOnly_IsRejectedEvenWithoutOtherValues()
    {
        var configuration = Configuration(("Auth:Issuer2", "x"));

        Assert.Throws<InvalidOperationException>(() => AuthOptions.Load(configuration));
    }

    [Theory]
    [InlineData("https://identity.internal")]
    [InlineData("https://identity.internal:8443/base")]
    [InlineData("http://127.0.0.1:5083")]
    [InlineData("http://localhost:5083")]
    [InlineData("http://LOCALHOST:5083")]
    [InlineData("http://[::1]:5083")]
    public void Load_OutsideDevelopment_AcceptsHttpsAndLoopback(string backchannel)
    {
        var options = AuthOptions.Load(Configuration(
            ("Auth:Issuer", "https://identity.example/"), ("Auth:BackchannelAddress", backchannel)));

        Assert.Equal(backchannel, options!.BackchannelAddress);
    }

    [Theory]
    [InlineData("http://identity.internal:5083")]
    [InlineData("http://10.0.0.5:5083")]
    [InlineData("http://localhost.evil.example:5083")]
    [InlineData("http://127.0.0.1.evil.example:5083")]
    [InlineData("http://user@identity.internal")]
    public void Load_OutsideDevelopment_RejectsPlainHttpToANonLoopbackHost_NamingTheKey(string backchannel)
    {
        var configuration = Configuration(
            ("Auth:Issuer", "https://identity.example/"), ("Auth:BackchannelAddress", backchannel));

        var ex = Assert.Throws<InvalidOperationException>(() => AuthOptions.Load(configuration));
        var exExplicit = Assert.Throws<InvalidOperationException>(() => AuthOptions.Load(configuration, development: false));

        Assert.Contains("Auth:BackchannelAddress", ex.Message);
        Assert.Contains("Auth:BackchannelAddress", exExplicit.Message);
    }

    [Fact]
    public void Load_InDevelopment_AcceptsPlainHttpToAnyHost()
    {
        var options = AuthOptions.Load(
            Configuration(("Auth:Issuer", "http://localhost:5173/api/identity"), ("Auth:BackchannelAddress", "http://identity.internal:5083")),
            development: true);

        Assert.Equal("http://identity.internal:5083", options!.BackchannelAddress);
    }
}
