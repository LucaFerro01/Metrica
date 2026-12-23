using System.Net;
using System.Net.Http.Headers;
using System.Text;

namespace Metrica.Gateway.Tests;

/// <summary>
/// File della mappa serviti dal gateway (mappe T01: REQ-014, REQ-015, REQ-017; DEC-005, DEC-007): <c>GET|HEAD /api/maps/{**path}</c>,
/// solo con sessione, solo da dentro la cartella configurata, con richieste a intervalli. Tutti i file sono sintetici, in una
/// cartella temporanea; accanto alla cartella della mappa c'e' un file che non deve mai uscire.
/// </summary>
[Trait("Category", "Maps")]
public sealed class MapFilesTests
{
    private const string Secret = "FUORI-DALLA-CARTELLA";

    private static readonly byte[] Basemap = [.. Enumerable.Range(0, 64).Select(i => (byte)i)];

    /// <summary>Cartella temporanea: <c>maps/</c> con i file della mappa e, fuori da essa, <c>secret.json</c>.</summary>
    private sealed class MapFolder : IDisposable
    {
        public MapFolder()
        {
            Root = Directory.CreateTempSubdirectory("metrica-maps-test-").FullName;
            Maps = Path.Combine(Root, "maps");
            Write("basemap.pmtiles", Basemap);
            Write("fonts/Noto Sans Regular/0-255.pbf", [1, 2, 3]);
            Write("sprites/v4/light.json", "{}"u8.ToArray());
            Write("sprites/v4/dark@2x.png", [137, 80, 78, 71]);
            Write("note.txt", Encoding.UTF8.GetBytes(Secret));
            Write(".hidden.json", Encoding.UTF8.GetBytes(Secret));
            Write(".tmp/x.json", Encoding.UTF8.GetBytes(Secret));
            Directory.CreateDirectory(Path.Combine(Maps, "cartella.json"));
            SecretFile = Path.Combine(Root, "secret.json");
            File.WriteAllText(SecretFile, Secret);
        }

        public string Root { get; }

        public string Maps { get; }

        public string SecretFile { get; }

        public void Dispose() => Directory.Delete(Root, recursive: true);

        private void Write(string relative, byte[] content)
        {
            var path = Path.Combine(Maps, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, content);
        }
    }

    /// <summary>Gateway con sessione aperta e un client che invia il cookie.</summary>
    private sealed class Maps : IAsyncDisposable
    {
        private Maps(BffHarness harness, HttpClient client, string cookie)
        {
            Harness = harness;
            Client = client;
            Cookie = cookie;
        }

        public BffHarness Harness { get; }

        public HttpClient Client { get; }

        public string Cookie { get; }

        public static async Task<Maps> StartAsync(string? directory, string environment = "Development")
        {
            var settings = new Dictionary<string, string?>();
            if (directory is not null)
            {
                settings["Gateway:Maps:Directory"] = directory;
            }

            var harness = await BffHarness.StartAsync(settings, environment);
            using var browser = harness.NewBrowser();
            var login = await browser.LoginAsync();
            Assert.Equal(302, login.Callback.StatusCode);
            var cookie = $"metrica.session={browser.CookieValue("metrica.session")}";
            var client = new HttpClient(new SocketsHttpHandler { UseProxy = false, UseCookies = false })
            {
                BaseAddress = new Uri(harness.Address),
            };
            client.DefaultRequestHeaders.Add("Cookie", cookie);
            return new Maps(harness, client, cookie);
        }

        public Task<string> RawGetAsync(string target) => RawHttp.SendAsync(
            Harness.Address,
            $"GET {target} HTTP/1.1\r\nHost: gateway\r\nCookie: {Cookie}\r\nConnection: close\r\n",
            readUntilClose: true);

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await Harness.DisposeAsync();
        }
    }

    private static async Task AssertEmptyNotFound(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal(string.Empty, await response.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData("GET")]
    [InlineData("HEAD")]
    public async Task WithoutASession_Answers401_WithAnEmptyBody(string method)
    {
        using var folder = new MapFolder();
        await using var maps = await Maps.StartAsync(folder.Maps);
        using var anonymous = new HttpClient(new SocketsHttpHandler { UseProxy = false, UseCookies = false });

        foreach (var path in new[] { "/api/maps/basemap.pmtiles", "/api/maps/assente.json" })
        {
            using var response = await anonymous.SendAsync(new HttpRequestMessage(new HttpMethod(method), maps.Harness.Address + path));

            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            Assert.Null(response.Headers.Location);
            Assert.Equal(string.Empty, await response.Content.ReadAsStringAsync());
        }
    }

    [Theory]
    [InlineData("basemap.pmtiles", "application/octet-stream", "basemap.pmtiles")]
    [InlineData("fonts/Noto%20Sans%20Regular/0-255.pbf", "application/x-protobuf", "fonts/Noto Sans Regular/0-255.pbf")]
    [InlineData("sprites/v4/light.json", "application/json", "sprites/v4/light.json")]
    [InlineData("sprites/v4/dark@2x.png", "image/png", "sprites/v4/dark@2x.png")]
    public async Task ServesTheFile_WithItsContentType_AndCacheHeaders(string url, string contentType, string file)
    {
        using var folder = new MapFolder();
        await using var maps = await Maps.StartAsync(folder.Maps);

        using var response = await maps.Client.GetAsync("/api/maps/" + url);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(contentType, response.Content.Headers.ContentType?.ToString());
        Assert.Equal(await File.ReadAllBytesAsync(Path.Combine(folder.Maps, file)), await response.Content.ReadAsByteArrayAsync());
        Assert.True(response.Headers.CacheControl is { Private: true, Public: false });
        Assert.Equal(TimeSpan.FromHours(1), response.Headers.CacheControl!.MaxAge);
        Assert.NotNull(response.Headers.ETag);
        Assert.NotNull(response.Content.Headers.LastModified);
        Assert.Contains("bytes", response.Headers.AcceptRanges);
    }

    [Fact]
    public async Task ARangeRequest_Answers206_WithExactlyThoseBytes()
    {
        using var folder = new MapFolder();
        await using var maps = await Maps.StartAsync(folder.Maps);
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/maps/basemap.pmtiles");
        request.Headers.Range = new RangeHeaderValue(0, 15);

        using var response = await maps.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.PartialContent, response.StatusCode);
        Assert.Equal("bytes 0-15/64", response.Content.Headers.ContentRange?.ToString());
        Assert.Equal(Basemap[..16], await response.Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public async Task ARangeBeyondTheEnd_Answers416()
    {
        using var folder = new MapFolder();
        await using var maps = await Maps.StartAsync(folder.Maps);
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/maps/basemap.pmtiles");
        request.Headers.Range = new RangeHeaderValue(1000, 2000);

        using var response = await maps.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.RequestedRangeNotSatisfiable, response.StatusCode);
        Assert.Equal("bytes */64", response.Content.Headers.ContentRange?.ToString());
    }

    [Fact]
    public async Task TheSameETag_Answers304()
    {
        using var folder = new MapFolder();
        await using var maps = await Maps.StartAsync(folder.Maps);
        using var first = await maps.Client.GetAsync("/api/maps/basemap.pmtiles");
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/maps/basemap.pmtiles");
        request.Headers.IfNoneMatch.Add(first.Headers.ETag!);

        using var response = await maps.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.NotModified, response.StatusCode);
    }

    [Fact]
    public async Task Head_AnswersTheHeadersWithoutABody()
    {
        using var folder = new MapFolder();
        await using var maps = await Maps.StartAsync(folder.Maps);

        using var response = await maps.Client.SendAsync(new HttpRequestMessage(HttpMethod.Head, "/api/maps/basemap.pmtiles"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(64, response.Content.Headers.ContentLength);
        Assert.NotNull(response.Headers.ETag);
        Assert.Empty(await response.Content.ReadAsByteArrayAsync());
    }

    [Theory]
    [InlineData("")]
    [InlineData("assente.pmtiles")]
    [InlineData("fonts/Assente/0-255.pbf")]
    [InlineData("note.txt")]
    [InlineData("basemap")]
    [InlineData(".hidden.json")]
    [InlineData(".tmp/x.json")]
    [InlineData("cartella.json")]
    [InlineData("fonts")]
    public async Task MissingFilesAndOtherExtensions_AnswerAnEmpty404(string path)
    {
        using var folder = new MapFolder();
        await using var maps = await Maps.StartAsync(folder.Maps);

        using var response = await maps.Client.GetAsync("/api/maps/" + path);

        await AssertEmptyNotFound(response);
        Assert.Null(response.Headers.CacheControl);
    }

    [Fact]
    public async Task TraversalAndAbsolutePaths_NeverLeaveTheFolder()
    {
        using var folder = new MapFolder();
        await using var maps = await Maps.StartAsync(folder.Maps);
        var absolute = folder.SecretFile.Replace('\\', '/');
        string[] targets =
        [
            "/api/maps/../secret.json",
            "/api/maps/%2e%2e/secret.json",
            "/api/maps/%2E%2E/%2E%2E/secret.json",
            "/api/maps/..%2fsecret.json",
            "/api/maps/%2e%2e%2fsecret.json",
            "/api/maps/%252e%252e/secret.json",
            "/api/maps/..\\secret.json",
            "/api/maps/..%5csecret.json",
            "/api/maps/%2e%2e%5csecret.json",
            "/api/maps/fonts%5c..%5c..%5csecret.json",
            "/api/maps/" + Uri.EscapeDataString(folder.SecretFile),
            "/api/maps/" + Uri.EscapeDataString(absolute),
            "/api/maps/" + absolute.Replace(" ", "%20", StringComparison.Ordinal),
            "/api/maps//" + absolute.Replace(" ", "%20", StringComparison.Ordinal),
            "/api/maps/basemap.pmtiles::$DATA",
            "/api/maps/basemap.pmtiles:flusso.json",
            "/api/maps/sprites%5cv4%5clight.json",
            "/api/maps/sprites//v4/light.json",
        ];

        // Controllo positivo: lo stesso canale grezzo serve un file che c'e'.
        Assert.StartsWith("HTTP/1.1 200", await maps.RawGetAsync("/api/maps/sprites/v4/light.json"), StringComparison.Ordinal);

        foreach (var target in targets)
        {
            var response = await maps.RawGetAsync(target);

            Assert.True(RawHttp.StatusLine(response).StartsWith("HTTP/1.1 404", StringComparison.Ordinal), $"{target}: {RawHttp.StatusLine(response)}");
            Assert.DoesNotContain(Secret, response, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task OutsideDevelopment_WithoutAConfiguredFolder_Answers404()
    {
        await using var maps = await Maps.StartAsync(directory: null, environment: "Production");

        using var response = await maps.Client.GetAsync("/api/maps/basemap.pmtiles");

        await AssertEmptyNotFound(response);
    }

    [Fact]
    public async Task AFolderThatDoesNotExist_DoesNotStopTheStartup_AndAnswers404UntilItAppears()
    {
        using var folder = new MapFolder();
        var later = Path.Combine(folder.Root, "dopo");
        await using var maps = await Maps.StartAsync(later);

        using var before = await maps.Client.GetAsync("/api/maps/basemap.pmtiles");
        await AssertEmptyNotFound(before);

        Directory.Move(folder.Maps, later);
        using var after = await maps.Client.GetAsync("/api/maps/basemap.pmtiles");

        Assert.Equal(HttpStatusCode.OK, after.StatusCode);
    }

    [Fact]
    public void WithoutAConfiguredFolder_DevelopmentUsesTheUserDataFolder_OtherEnvironmentsNone()
    {
        var expected = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify),
            "Metrica",
            "maps");

        Assert.Equal(expected, new MapsOptions().EffectiveDirectory(development: true));
        Assert.Null(new MapsOptions().EffectiveDirectory(development: false));
        Assert.Null(new MapsOptions { Directory = string.Empty }.EffectiveDirectory(development: false));
    }

    [Fact]
    public async Task UnsafeMethods_DoNotServeTheFile()
    {
        using var folder = new MapFolder();
        await using var maps = await Maps.StartAsync(folder.Maps);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/maps/basemap.pmtiles");
        request.Headers.Add(TestHeaders.CsrfHeader, "1");

        using var response = await maps.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.MethodNotAllowed, response.StatusCode);
    }

    [Fact]
    public async Task TheFolderOnDisk_NeverAppearsInTheLogs_EvenWhenAFileCannotBeRead()
    {
        using var folder = new MapFolder();
        await using var maps = await Maps.StartAsync(folder.Maps);

        using var served = await maps.Client.GetAsync("/api/maps/basemap.pmtiles");
        using var missing = await maps.Client.GetAsync("/api/maps/assente.json");
        using (new FileStream(Path.Combine(folder.Maps, "sprites", "v4", "light.json"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            using var locked = await maps.Client.GetAsync("/api/maps/sprites/v4/light.json");
            await AssertEmptyNotFound(locked);
        }

        Assert.Equal(HttpStatusCode.OK, served.StatusCode);
        Assert.NotEmpty(maps.Harness.Logs.Entries);
        var name = Path.GetFileName(folder.Root);
        Assert.DoesNotContain(maps.Harness.Logs.Entries, e => e.Contains(name, StringComparison.OrdinalIgnoreCase));
    }
}
