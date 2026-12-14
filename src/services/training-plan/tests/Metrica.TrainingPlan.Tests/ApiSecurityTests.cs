using System.Net;
using System.Net.Http.Headers;
using Metrica.Contracts;
using Metrica.TestInfrastructure;

namespace Metrica.TrainingPlan.Tests;

/// <summary>
/// Confine di sicurezza dell'API (DEC-009): senza token valido per l'audience <c>metrica-training-plan</c> ogni percorso e' 401 senza
/// corpo (e non rivela quali esistano); con un token valido un percorso sconosciuto e' 404. Il database dei contenitori di prova serve solo all'avvio dell'host (migrazioni in Development).
/// </summary>
[Collection(InfrastructureCollection.Name)]
[Trait("Area", "Security")]
public sealed class ApiSecurityTests(TimescaleFixture db)
{
    private sealed class Rig : IAsyncDisposable
    {
        private readonly TestTokenIssuer _issuer = new();
        private TestJwksServer? _jwks;
        private TrainingPlanHost? _host;

        public HttpClient Http { get; private set; } = null!;

        public static async Task<Rig> StartAsync(TimescaleFixture db)
        {
            var rig = new Rig();
            rig._jwks = await TestJwksServer.StartAsync(rig._issuer);
            rig._host = TrainingPlanHost.Development(db, rig._issuer, rig._jwks);
            rig.Http = rig._host.Start();
            return rig;
        }

        public async Task<HttpResponseMessage> GetAsync(string path, string? audience)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, path);
            if (audience is not null)
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _issuer.Create(Guid.NewGuid(), audience));
            }

            return await Http.SendAsync(request);
        }

        public async ValueTask DisposeAsync()
        {
            Http?.Dispose();
            if (_host is not null)
            {
                await _host.DisposeAsync();
            }

            if (_jwks is not null)
            {
                await _jwks.DisposeAsync();
            }

            _issuer.Dispose();
        }
    }

    [Fact]
    public async Task WithoutToken_AnyPath_Is401_WithNoBody()
    {
        await using var rig = await Rig.StartAsync(db);

        foreach (var path in new[] { "/plans", "/unknown/path", "/" })
        {
            using var response = await rig.GetAsync(path, audience: null);

            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            Assert.Equal(string.Empty, await response.Content.ReadAsStringAsync());
        }
    }

    [Theory]
    [InlineData(ApiAudiences.Analytics)]
    [InlineData(ApiAudiences.Activities)]
    [InlineData(ApiAudiences.Ingestion)]
    [InlineData(ApiAudiences.Identity)]
    public async Task WithAnotherAudience_Is401_WithNoBody(string audience)
    {
        await using var rig = await Rig.StartAsync(db);

        using var response = await rig.GetAsync("/plans", audience);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal(string.Empty, await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task WithAValidToken_AnUnknownPath_Is404()
    {
        await using var rig = await Rig.StartAsync(db);

        using var response = await rig.GetAsync("/unknown/path", ApiAudiences.TrainingPlan);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task HealthLive_NeedsNoToken()
    {
        await using var rig = await Rig.StartAsync(db);

        using var response = await rig.GetAsync("/health/live", audience: null);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }
}
