using System.Text;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Metrica.ServiceDefaults.Tests;

/// <summary>REQ-034: nei log non compaiono query string, corpo o intestazioni delle richieste.</summary>
public sealed class LogPrivacyTests
{
    // Marcatori non esadecimali: non possono comparire per caso in GUID, TraceId, SpanId o RequestId.
    private const string LatMarker = "zzlat-riservato";
    private const string HrMarker = "zzhr-riservato";
    private const string BodyMarker = "zzbody-riservato";
    private const string HeaderMarker = "zzheader-riservato";
    private const string Secret = $"lat={LatMarker}&hr={HrMarker}";

    [Fact]
    public async Task RequestLogs_DoNotContainQueryStringValues()
    {
        var logs = new InMemoryLoggerProvider();
        await using var app = await TestApp.StartAsync("Production", configure: b => b.Logging.AddProvider(logs));
        using var client = app.GetTestClient();

        await client.GetAsync($"/log?{Secret}");

        Assert.NotEmpty(logs.Entries);
        Assert.All(logs.Entries, e =>
        {
            Assert.DoesNotContain(LatMarker, e.AllText);
            Assert.DoesNotContain(HrMarker, e.AllText);
        });
    }

    [Fact]
    public async Task Control_WithoutTheWarningFilter_FrameworkLogsDoLeakTheQueryString()
    {
        // Verifica che il test sopra sia significativo: abbassando il livello, il framework logga la query string.
        var logs = new InMemoryLoggerProvider();
        await using var app = await TestApp.StartAsync("Production", configure: b =>
        {
            b.Logging.AddProvider(logs);
            b.Logging.AddFilter("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.Information);
        });
        using var client = app.GetTestClient();

        await client.GetAsync($"/log?{Secret}");

        Assert.Contains(logs.Entries, e => e.AllText.Contains(LatMarker));
    }

    [Fact]
    public async Task RequestLogs_DoNotContainHeadersOrBody()
    {
        var logs = new InMemoryLoggerProvider();
        await using var app = await TestApp.StartAsync("Production", configure: b => b.Logging.AddProvider(logs));
        using var client = app.GetTestClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/log")
        {
            Content = new StringContent($"{{\"hr\":\"{BodyMarker}\"}}", Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("X-Secret-Header", HeaderMarker);

        await client.SendAsync(request);

        Assert.NotEmpty(logs.Entries);
        Assert.All(logs.Entries, e =>
        {
            Assert.DoesNotContain(HeaderMarker, e.AllText);
            Assert.DoesNotContain(BodyMarker, e.AllText);
        });
    }

    [Theory]
    [InlineData("OpenIddict")]
    [InlineData("OpenIddict.Server.OpenIddictServerDispatcher")]
    [InlineData("Microsoft.AspNetCore.Authentication")]
    [InlineData("Microsoft.AspNetCore.Authentication.JwtBearer.JwtBearerHandler")]
    [InlineData("Microsoft.AspNetCore.Authentication.OpenIdConnect.OpenIdConnectHandler")]
    [InlineData("Microsoft.IdentityModel")]
    [InlineData("Microsoft.IdentityModel.LoggingExtensions.IdentityLoggerAdapter")]
    public async Task AuthenticationCategories_AreFilteredToWarning_EvenWhenConfiguredAtTrace(string category)
    {
        // REQ-026: a Information e Debug questi componenti registrano richieste con `state`, `code` e frammenti di token.
        var logs = new InMemoryLoggerProvider();
        var configuration = new Dictionary<string, string?>
        {
            ["Logging:LogLevel:Default"] = "Trace",
            [$"Logging:LogLevel:{category}"] = "Trace",
        };
        await using var app = await TestApp.StartAsync("Production", configuration, b =>
        {
            b.Logging.AddProvider(logs);
            b.Logging.SetMinimumLevel(LogLevel.Trace);
        });
        var logger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger(category);
        var control = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Metrica.AltraCategoria");

        foreach (var level in new[] { LogLevel.Trace, LogLevel.Debug, LogLevel.Information, LogLevel.Warning, LogLevel.Error })
        {
            logger.Log(level, "zzstate-riservato {Level}", level);
            control.Log(level, "controllo {Level}", level);
        }

        var recorded = logs.Entries.Where(e => e.Category == category).Select(e => e.Level).ToList();
        Assert.Equal([LogLevel.Warning, LogLevel.Error], recorded);
        Assert.Contains(LogLevel.Trace, logs.Entries.Where(e => e.Category == "Metrica.AltraCategoria").Select(e => e.Level));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AuthenticationCategories_AreFilteredToWarning_EvenWithRulesOfTheSpecificProvider(bool exactCategory)
    {
        // Le regole di uno specifico provider (per esempio `Logging:Console:LogLevel`) prevalgono su quelle generiche.
        const string category = "Microsoft.AspNetCore.Authentication.JwtBearer.JwtBearerHandler";
        var logs = new InMemoryLoggerProvider();
        await using var app = await TestApp.StartAsync("Production", configure: b =>
        {
            b.Logging.AddProvider(logs);
            b.Logging.SetMinimumLevel(LogLevel.Trace);
            b.Logging.AddFilter<InMemoryLoggerProvider>(exactCategory ? category : null, LogLevel.Trace);
        });
        var factory = app.Services.GetRequiredService<ILoggerFactory>();
        var logger = factory.CreateLogger(category);
        var control = factory.CreateLogger("Metrica.AltraCategoria");

        foreach (var level in new[] { LogLevel.Trace, LogLevel.Debug, LogLevel.Information, LogLevel.Warning })
        {
            logger.Log(level, "zzstate-riservato {Level}", level);
            control.Log(level, "controllo {Level}", level);
        }

        Assert.Equal([LogLevel.Warning], logs.Entries.Where(e => e.Category == category).Select(e => e.Level));
        Assert.Contains(LogLevel.Trace, logs.Entries.Where(e => e.Category == "Metrica.AltraCategoria").Select(e => e.Level));
    }
}
