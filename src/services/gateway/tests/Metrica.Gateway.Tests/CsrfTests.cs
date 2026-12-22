using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;

namespace Metrica.Gateway.Tests;

/// <summary>
/// Protezione CSRF (T09: REQ-021; AC-007; DEC-011): POST, PUT, PATCH e DELETE verso <c>/api/*</c> (anche <c>/api/bff/logout</c> e
/// <c>/api/identity/*</c>) senza <c>X-Metrica-Csrf: 1</c> danno 403 <c>csrf-required</c> PRIMA di ogni altra elaborazione, anche con
/// un cookie di sessione valido; GET, HEAD e OPTIONS no. Nessun CORS.
/// </summary>
[Trait("Category", "Csrf")]
public sealed class CsrfTests
{
    private const string Id = "3f2a9c1e-7b64-4d0a-8e55-0a1b2c3d4e5f";

    public static TheoryData<string, string> UnsafeRequests()
    {
        var data = new TheoryData<string, string>();
        foreach (var method in new[] { "POST", "PUT", "PATCH", "DELETE" })
        {
            foreach (var path in new[]
            {
                "/api/ingestion/uploads",
                "/api/activities",
                "/api/activities/" + Id,
                "/api/analytics/profile",
                "/api/training-plan/plans",
                "/api/identity/account/login",
                "/api/identity/connect/token",
                "/api/bff/logout",
                "/api/bff/session",
                "/api/nothing-here",
                "/API/Activities",
                "/api/IDENTITY/account/login",
                "/api",
            })
            {
                data.Add(method, path);
            }
        }

        return data;
    }

    private static HttpRequestMessage Request(string method, string path, string? cookie, string? csrf, HttpContent? content = null)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), path) { Content = content ?? new StringContent("{}") };
        if (cookie is not null)
        {
            request.Headers.TryAddWithoutValidation("Cookie", cookie);
        }

        if (csrf is not null)
        {
            request.Headers.TryAddWithoutValidation(Scenario.CsrfHeader, csrf);
        }

        return request;
    }

    [Theory]
    [MemberData(nameof(UnsafeRequests))]
    public async Task UnsafeMethodWithoutTheHeader_Returns403CsrfRequired_EvenWithAValidSession_AndNothingElseHappens(string method, string path)
    {
        await using var scenario = await Scenario.StartAsync();
        var cookie = await scenario.SignInAsync();

        using var response = await scenario.Raw.SendAsync(Request(method, path, cookie, csrf: null));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("urn:metrica:problem:csrf-required", problem.RootElement.GetProperty("type").GetString());
        Assert.Equal(403, problem.RootElement.GetProperty("status").GetInt32());
        scenario.AssertNoBackendReached();
        Assert.Empty(scenario.Provider.RevocationRequests); // il logout non e' stato eseguito
        Assert.DoesNotContain(response.Headers, h => h.Key.Equals("Set-Cookie", StringComparison.OrdinalIgnoreCase)); // il cookie di sessione resta com'e'

        // La sessione e' intatta: il rifiuto e' avvenuto prima di qualunque effetto.
        using var session = await scenario.Raw.SendAsync(Request("GET", "/api/bff/session", cookie, csrf: null));
        Assert.Equal(HttpStatusCode.OK, session.StatusCode);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("true")]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("1,1")]
    [InlineData("11")]
    [InlineData("yes")]
    public async Task AnyValueOtherThanOne_IsRejected(string value)
    {
        await using var scenario = await Scenario.StartAsync();
        var cookie = await scenario.SignInAsync();

        using var response = await scenario.Raw.SendAsync(Request("POST", "/api/ingestion/uploads", cookie, csrf: value));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        scenario.AssertNoBackendReached();
    }

    [Fact]
    public async Task TheCheckComesBeforeAuthentication_SoWithoutSessionAndWithoutHeaderTheAnswerIs403Not401()
    {
        await using var scenario = await Scenario.StartAsync();

        using var response = await scenario.Raw.SendAsync(Request("POST", "/api/activities", cookie: null, csrf: null));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        scenario.AssertNoBackendReached();
    }

    [Fact]
    public async Task TheCheckComesBeforeTheBodyLimit_AndTheBodyIsNotRead()
    {
        await using var scenario = await Scenario.StartAsync();

        var response = await RawHttp.SendAsync(
            scenario.Host.Address,
            $"POST /api/ingestion/uploads HTTP/1.1\r\nHost: gateway\r\nCookie: {await scenario.SignInAsync()}\r\nContent-Length: 99999999\r\n");

        Assert.StartsWith("HTTP/1.1 403", RawHttp.StatusLine(response), StringComparison.Ordinal);
        scenario.AssertNoBackendReached();
    }

    [Theory]
    [InlineData("GET")]
    [InlineData("HEAD")]
    [InlineData("OPTIONS")]
    public async Task SafeMethods_DoNotNeedTheHeader(string method)
    {
        await using var scenario = await Scenario.StartAsync();
        var cookie = await scenario.SignInAsync();
        using var request = new HttpRequestMessage(new HttpMethod(method), "/api/activities");
        request.Headers.TryAddWithoutValidation("Cookie", cookie);

        using var response = await scenario.Raw.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(method, scenario.AssertReachedOnly(scenario.Activities).Method);
    }

    [Theory]
    [InlineData("POST", "/api/ingestion/uploads", true)]
    [InlineData("POST", "/api/activities", false)]
    [InlineData("PUT", "/api/activities/" + Id, false)]
    [InlineData("PATCH", "/api/activities/" + Id, false)]
    [InlineData("DELETE", "/api/activities/" + Id, false)]
    public async Task WithTheHeader_TheRequestPasses(string method, string path, bool toIngestion)
    {
        await using var scenario = await Scenario.StartAsync();
        var cookie = await scenario.SignInAsync();

        using var response = await scenario.Raw.SendAsync(Request(method, path, cookie, csrf: "1"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var received = scenario.AssertReachedOnly(toIngestion ? scenario.Ingestion : scenario.Activities);
        // L'intestazione anti-CSRF e' del gateway: non e' un'informazione per i servizi, ma nemmeno un'identita'.
        Assert.Equal(method, received.Method);
    }

    [Theory]
    [InlineData("PUT", "/api/analytics/profile")]
    [InlineData("POST", "/api/analytics/profile/estimates/confirm")]
    [InlineData("DELETE", "/api/analytics/profile/entries/" + Id)]
    public async Task AnalyticsWithTheHeader_TheRequestPasses_AndReachesOnlyAnalytics(string method, string path)
    {
        await using var scenario = await Scenario.StartAsync();
        var cookie = await scenario.SignInAsync();

        using var response = await scenario.Raw.SendAsync(Request(method, path, cookie, csrf: "1"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(method, scenario.AssertReachedOnly(scenario.Analytics).Method);
    }

    [Theory]
    [InlineData("POST", "/api/training-plan/plans")]
    [InlineData("PUT", "/api/training-plan/plans/" + Id)]
    [InlineData("DELETE", "/api/training-plan/plans/" + Id)]
    public async Task TrainingPlanWithTheHeader_TheRequestPasses_AndReachesOnlyTrainingPlan(string method, string path)
    {
        await using var scenario = await Scenario.StartAsync();
        var cookie = await scenario.SignInAsync();

        using var response = await scenario.Raw.SendAsync(Request(method, path, cookie, csrf: "1"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(method, scenario.AssertReachedOnly(scenario.TrainingPlan).Method);
    }

    [Fact]
    public async Task ALargeMultipartUpload_WithTheHeader_PassesIntact_AndWithoutItNothingReachesIngestion()
    {
        await using var scenario = await Scenario.StartAsync();
        var cookie = await scenario.SignInAsync();
        var file = new byte[20 * 1024 * 1024];
        RandomNumberGenerator.Fill(file);
        using var withHeader = Multipart(file);

        // Il ramo rifiutato usa un corpo piccolo: con 20 MiB il 403 non legge il corpo e Kestrel chiude la connessione (gara col client).
        using var rejected = await scenario.Raw.SendAsync(Request("POST", "/api/ingestion/uploads", cookie, csrf: null, new StringContent("x")));
        scenario.AssertNoBackendReached();
        using var accepted = await scenario.Raw.SendAsync(Request("POST", "/api/ingestion/uploads", cookie, csrf: "1", withHeader));

        Assert.Equal(HttpStatusCode.Forbidden, rejected.StatusCode);
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        var received = scenario.AssertReachedOnly(scenario.Ingestion);
        Assert.True(received.BodyCompleted);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(await withHeader.ReadAsByteArrayAsync())), received.BodySha256);
    }

    [Fact]
    public async Task OverTheExistingBodyLimit_WithTheHeader_Is413_AsBefore()
    {
        await using var scenario = await Scenario.StartAsync();

        var response = await RawHttp.SendAsync(
            scenario.Host.Address,
            $"POST /api/ingestion/uploads HTTP/1.1\r\nHost: gateway\r\n{await scenario.RawAuthHeadersAsync()}Content-Length: 34603009\r\n");

        Assert.StartsWith("HTTP/1.1 413", RawHttp.StatusLine(response), StringComparison.Ordinal);
        scenario.AssertNoBackendReached();
    }

    [Fact]
    public async Task Identity_WithTheHeader_IsReachableWithoutASession()
    {
        await using var scenario = await Scenario.StartAsync();

        using var response = await scenario.Raw.SendAsync(Request("POST", "/api/identity/account/login", cookie: null, csrf: "1"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("/account/login", scenario.AssertReachedOnly(scenario.Identity).RawTarget);
    }

    [Fact]
    public async Task Logout_WithTheHeader_Works_AndWithoutItDoesNotRevokeAnything()
    {
        await using var scenario = await Scenario.StartAsync();
        var cookie = await scenario.SignInAsync();

        using var rejected = await scenario.Raw.SendAsync(Request("POST", "/api/bff/logout", cookie, csrf: null));
        Assert.Empty(scenario.Provider.RevocationRequests);
        using var accepted = await scenario.Raw.SendAsync(Request("POST", "/api/bff/logout", cookie, csrf: "1"));

        Assert.Equal(HttpStatusCode.Forbidden, rejected.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, accepted.StatusCode);
        Assert.Single(scenario.Provider.RevocationRequests);
    }

    [Theory]
    [InlineData("/uploads")]
    [InlineData("/activities")]
    [InlineData("/something")]
    [InlineData("/apix/activities")]
    public async Task PathsOutsideApi_AreNotSubjectToTheCheck(string path)
    {
        await using var scenario = await Scenario.StartAsync();

        using var response = await scenario.Raw.SendAsync(Request("POST", path, cookie: null, csrf: null));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode); // 404 del gateway, non 403
    }

    [Fact]
    public async Task ThereIsNoCors_AndAPreflightGetsNoApproval()
    {
        await using var scenario = await Scenario.StartAsync();
        var cookie = await scenario.SignInAsync();
        using var request = new HttpRequestMessage(HttpMethod.Options, "/api/activities");
        request.Headers.TryAddWithoutValidation("Cookie", cookie);
        request.Headers.TryAddWithoutValidation("Origin", "https://evil.example");
        request.Headers.TryAddWithoutValidation("Access-Control-Request-Method", "POST");
        request.Headers.TryAddWithoutValidation("Access-Control-Request-Headers", "x-metrica-csrf");

        using var response = await scenario.Raw.SendAsync(request);

        Assert.DoesNotContain(response.Headers, h => h.Key.StartsWith("Access-Control-", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData("POST /%61pi/activities HTTP/1.1")]
    [InlineData("POST /%61%70%69/identity/account/login HTTP/1.1")]
    [InlineData("POST /api/%61ctivities HTTP/1.1")]
    [InlineData("POST /api/../api/activities HTTP/1.1")]
    [InlineData("POST /x/../api/activities HTTP/1.1")]
    [InlineData("POST /api/./activities HTTP/1.1")]
    [InlineData("POST //api/activities HTTP/1.1")]
    [InlineData("POST /api//activities HTTP/1.1")]
    [InlineData("POST /api//identity/account/login HTTP/1.1")]
    [InlineData("POST /api/identity/../activities HTTP/1.1")]
    [InlineData("POST /api%2Factivities HTTP/1.1")]
    [InlineData("PROPFIND /api/activities HTTP/1.1")]
    [InlineData("TRACE /api/activities HTTP/1.1")]
    [InlineData("PROPFIND /api/identity/account/login HTTP/1.1")]
    [InlineData("post /api/activities HTTP/1.1")]
    [InlineData("Post /api/ingestion/uploads HTTP/1.1")]
    [InlineData("MKCOL /api/activities HTTP/1.1")]
    public async Task PrefixAndMethodEvasions_NeverReachABackendWithoutTheHeader(string requestLine)
    {
        await using var scenario = await Scenario.StartAsync();
        var cookie = await scenario.SignInAsync();

        var response = await RawHttp.SendAsync(
            scenario.Host.Address,
            $"{requestLine}\r\nHost: gateway\r\nCookie: {cookie}\r\nContent-Length: 0\r\nConnection: close\r\n");

        // Il percorso normalizzato da Kestrel e' /api/...: 403 del controllo; se non e' una rotta (//api, /api//x): 404/400. Mai 2xx.
        var status = int.Parse(RawHttp.StatusLine(response).Split(' ')[1], System.Globalization.CultureInfo.InvariantCulture);
        Assert.Contains(status, new[] { 400, 403, 404, 405 });
        scenario.AssertNoBackendReached();
    }

    [Theory]
    [InlineData("/%61pi/activities")]
    [InlineData("/api/%61ctivities")]
    public async Task EncodedPrefix_WithTheHeader_StillReachesTheBackend(string target)
    {
        await using var scenario = await Scenario.StartAsync();

        var response = await RawHttp.SendAsync(
            scenario.Host.Address,
            $"POST {target} HTTP/1.1\r\nHost: gateway\r\n{await scenario.RawAuthHeadersAsync()}Content-Length: 0\r\nConnection: close\r\n");

        Assert.StartsWith("HTTP/1.1 200", RawHttp.StatusLine(response), StringComparison.Ordinal);
        Assert.Equal("/activities", scenario.AssertReachedOnly(scenario.Activities).RawTarget);
    }

    [Fact]
    public async Task ChunkedBodyWithAuthorizationAndCookieTrailers_NeverDeliversThemToIngestion()
    {
        await using var scenario = await Scenario.StartAsync();
        var session = await scenario.SignInAsync();

        var response = await RawHttp.SendAsync(
            scenario.Host.Address,
            $"POST /api/ingestion/uploads HTTP/1.1\r\nHost: gateway\r\nCookie: {session}\r\n{Scenario.CsrfHeader}: 1\r\nAuthorization: Bearer ostile-header\r\n" +
            "Transfer-Encoding: chunked\r\nTrailer: Authorization, Cookie\r\nConnection: close\r\n",
            async stream =>
            {
                await RawHttp.WriteChunkAsync(stream, "dati"u8.ToArray());
                await stream.WriteAsync(System.Text.Encoding.ASCII.GetBytes("0\r\nAuthorization: Bearer ostile-trailer\r\nCookie: trailer=1\r\n\r\n"));
            });

        Assert.StartsWith("HTTP/1.1 200", RawHttp.StatusLine(response), StringComparison.Ordinal);
        var received = scenario.AssertReachedOnly(scenario.Ingestion);
        Assert.Equal("Bearer " + scenario.Provider.LastAccessToken, received.Header("Authorization"));
        Assert.False(received.HasHeader("Cookie"));
        Assert.DoesNotContain(received.Trailers, t => t.Key.Equals("Authorization", StringComparison.OrdinalIgnoreCase) || t.Key.Equals("Cookie", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain("ostile", string.Join(' ', received.Headers.Concat(received.Trailers).Select(h => h.Value)), StringComparison.Ordinal);
    }

    private static MultipartFormDataContent Multipart(byte[] file)
    {
        var content = new MultipartFormDataContent("----csrf-" + Guid.NewGuid().ToString("N"));
        var part = new ByteArrayContent(file);
        part.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        content.Add(part, "file", "attivita.fit");
        return content;
    }
}
