using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Trace;
using Xunit;

namespace Metrica.ServiceDefaults.Tests;

/// <summary>
/// Mascheramento degli span del webhook di Strava (strava-sync T04, REQ-026, DEC-012): il segreto sta nel percorso, quindi
/// <c>url.path</c> e <c>url.query</c> degli span ASP.NET Core dei percorsi <c>/webhooks/strava/*</c> non devono portarlo; gli altri
/// percorsi restano com'erano.
/// </summary>
[Trait("Category", "Webhook")]
public sealed class TelemetryRedactionTests
{
    private const string Secret = "WH-SECRET-0123456789abcdef0123456789abcdef";

    private sealed class SpanCapture : BaseProcessor<Activity>
    {
        public ConcurrentQueue<Activity> Spans { get; } = new();

        public override void OnEnd(Activity data) => Spans.Enqueue(data);
    }

    private static string Dump(Activity span)
    {
        var text = new StringBuilder(span.DisplayName);
        foreach (var tag in span.TagObjects)
        {
            text.Append(' ').Append(tag.Key).Append('=').Append(tag.Value);
        }

        return text.ToString();
    }

    private static async Task<(WebApplication App, SpanCapture Capture)> StartAsync()
    {
        var capture = new SpanCapture();
        var app = await TestApp.StartAsync(
            "Production",
            configure: builder =>
            {
                builder.Services.ConfigureOpenTelemetryTracerProvider(tracing => tracing.AddProcessor(capture));
            },
            map: web =>
            {
                web.MapGet("/webhooks/strava/{secret}", (string secret) => "ok");
                web.MapPost("/webhooks/strava/{secret}", (string secret) => "ok");
                web.MapGet("/percorso-visibile", () => "ok");
            });
        return (app, capture);
    }

    [Fact]
    public async Task WebhookSpans_DoNotCarryThePathSecretNorTheQuery()
    {
        var (app, capture) = await StartAsync();
        await using var _ = app;
        using var client = app.GetTestClient();

        (await client.GetAsync($"/webhooks/strava/{Secret}?hub.verify_token=TOKEN-ABC&hub.challenge=1")).EnsureSuccessStatusCode();
        (await client.PostAsync($"/webhooks/strava/{Secret}", new StringContent("{}"))).EnsureSuccessStatusCode();
        (await client.GetAsync($"/WEBHOOKS/Strava/{Secret}?x=TOKEN-ABC")).EnsureSuccessStatusCode();

        // Gli ActivitySource sono di processo: gli span di altri test in parallelo arrivano anche qui, si guardano solo i nostri.
        // Lo span si chiude dopo la risposta: si attende che siano tutti arrivati.
        List<Activity> spans = [];
        for (var attempt = 0; attempt < 100 && spans.Count < 3; attempt++)
        {
            spans = capture.Spans.Where(s => (s.GetTagItem("url.path") as string)?.StartsWith("/webhooks/strava", StringComparison.OrdinalIgnoreCase) == true).ToList();
            if (spans.Count < 3)
            {
                await Task.Delay(50);
            }
        }

        var dumps = spans.Select(Dump).ToList();
        Assert.Equal(3, spans.Count);
        Assert.DoesNotContain(dumps, d => d.Contains(Secret, StringComparison.Ordinal));
        Assert.DoesNotContain(dumps, d => d.Contains("TOKEN-ABC", StringComparison.Ordinal));
        Assert.All(spans, s => Assert.Equal("/webhooks/strava/*", s.GetTagItem("url.path")));
        Assert.All(spans, s => Assert.Null(s.GetTagItem("url.query")));
    }

    [Fact]
    public async Task OtherPaths_KeepTheirPathInSpans()
    {
        var (app, capture) = await StartAsync();
        await using var _ = app;
        using var client = app.GetTestClient();

        (await client.GetAsync("/percorso-visibile?visibile=1")).EnsureSuccessStatusCode();

        Activity? span = null;
        for (var attempt = 0; attempt < 100 && span is null; attempt++)
        {
            span = capture.Spans.FirstOrDefault(s => s.GetTagItem("url.path") as string == "/percorso-visibile");
            if (span is null)
            {
                await Task.Delay(50);
            }
        }

        Assert.NotNull(span);
        Assert.NotNull(span.GetTagItem("url.query")); // la query resta (OpenTelemetry ne oscura gia' i valori)
    }

    [Fact]
    public async Task LogsEmittedDuringARequest_NeverCarryThePathSecret_EvenWithEverythingAtTrace()
    {
        // Lo scope di hosting porta RequestPath in ogni riga emessa durante la richiesta, e a Debug il routing registra il percorso.
        var logs = new InMemoryLoggerProvider();
        var configuration = new Dictionary<string, string?> { ["Logging:LogLevel:Default"] = "Trace" };
        await using var app = await TestApp.StartAsync(
            "Production",
            configuration,
            b =>
            {
                b.Logging.AddProvider(logs);
                b.Logging.SetMinimumLevel(Microsoft.Extensions.Logging.LogLevel.Trace);
            },
            web => web.MapGet("/webhooks/strava/{secret}", (string secret, Microsoft.Extensions.Logging.ILoggerFactory loggers) =>
            {
                loggers.CreateLogger("Test").LogInformation("richiesta elaborata");
                return "ok";
            }));
        using var client = app.GetTestClient();

        (await client.GetAsync($"/webhooks/strava/{Secret}?hub.verify_token=TOKEN-ABC")).EnsureSuccessStatusCode();
        await client.GetAsync($"/webhooks/strava/{Secret}/non-esiste");

        Assert.Contains(logs.Entries, e => e.AllText.Contains("richiesta elaborata", StringComparison.Ordinal));
        Assert.DoesNotContain(logs.Entries, e => e.AllText.Contains(Secret, StringComparison.Ordinal));
        Assert.DoesNotContain(logs.Entries, e => e.AllText.Contains("TOKEN-ABC", StringComparison.Ordinal));
    }
}
