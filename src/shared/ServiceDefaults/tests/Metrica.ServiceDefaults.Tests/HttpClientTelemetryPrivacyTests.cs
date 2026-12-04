using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry;
using OpenTelemetry.Trace;
using Metrica.TestInfrastructure;
using Xunit;

namespace Metrica.ServiceDefaults.Tests;

/// <summary>
/// Strumentazione HTTP del CLIENT di <c>AddServiceDefaults</c> (strava-sync T08, REQ-026, DEC-011): una chiamata in uscita con query e
/// <c>Authorization</c> (come quelle di <c>ingestion</c> verso Strava e <c>identity</c>, fatte con <c>HttpClient</c> a mano) non deve lasciare
/// negli span ne' i VALORI della query ne' le intestazioni ne' i token.
/// </summary>
[Trait("Category", "Sync")]
public sealed class HttpClientTelemetryPrivacyTests
{
    private const string QueryValue = "QUERY-SEGRETA-9876543210";
    private const string Token = "TOKEN-DI-ACCESSO-ABCDEF0123456789";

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

        foreach (var ev in span.Events)
        {
            text.Append(" event:").Append(ev.Name);
            foreach (var tag in ev.Tags)
            {
                text.Append(' ').Append(tag.Key).Append('=').Append(tag.Value);
            }
        }

        return text.ToString();
    }

    [Fact]
    public async Task OutgoingCalls_DoNotLeaveQueryValuesTokensOrHeadersInTheSpans()
    {
        var capture = new SpanCapture();
        await using var app = await TestApp.StartAsync(
            "Production",
            configure: builder => builder.Services.ConfigureOpenTelemetryTracerProvider(tracing => tracing.AddProcessor(capture)));
        await using var strava = await TestStravaServer.StartAsync();
        strava.AcceptAccessToken(Token);
        var port = new Uri(strava.BaseAddress).Port;

        // Come i client di ingestion: HttpClient a mano, query con valori, Authorization Bearer.
        using var http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false });
        using var request = new HttpRequestMessage(
            HttpMethod.Get, $"{strava.ApiBaseUrl}/athlete/activities?before=1700000000&page=2&per_page=100&extra={QueryValue}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        using var response = await http.SendAsync(request);
        response.EnsureSuccessStatusCode();

        List<Activity> spans = [];
        for (var attempt = 0; attempt < 100 && spans.Count == 0; attempt++)
        {
            spans = capture.Spans.Where(s => s.Kind == ActivityKind.Client && Equals(s.GetTagItem("server.port"), port)).ToList();
            if (spans.Count == 0)
            {
                await Task.Delay(50);
            }
        }

        Assert.NotEmpty(spans);
        var dumps = spans.Select(Dump).ToList();
        Assert.DoesNotContain(dumps, d => d.Contains(QueryValue, StringComparison.Ordinal));
        Assert.DoesNotContain(dumps, d => d.Contains(Token, StringComparison.Ordinal));
        Assert.DoesNotContain(dumps, d => d.Contains("Bearer", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(dumps, d => d.Contains("before=1700000000", StringComparison.Ordinal));
        Assert.All(spans, s => Assert.EndsWith("/api/v3/athlete/activities?*", (string)s.GetTagItem("url.full")!, StringComparison.Ordinal));   // la query e' tolta del tutto dalla strumentazione (nessun filtro nostro serve)
        Assert.All(spans, s => Assert.DoesNotContain(s.TagObjects, t => t.Key.Contains("header", StringComparison.OrdinalIgnoreCase)));
        Assert.All(spans, s => Assert.DoesNotContain(s.TagObjects, t => t.Key.Contains("authorization", StringComparison.OrdinalIgnoreCase)));
    }
}
