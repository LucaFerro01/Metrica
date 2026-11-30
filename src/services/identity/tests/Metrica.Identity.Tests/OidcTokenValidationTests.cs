using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Metrica.Contracts;
using Metrica.ServiceDefaults;
using Metrica.TestInfrastructure;

namespace Metrica.Identity.Tests;

/// <summary>
/// I token emessi da identity sono validabili da un servizio VERO (T02, T03): <c>AddServiceAuthentication</c> con il suo
/// <c>JwksConfigurationManager</c> legge le chiavi dal JWKS dell'host identity (Kestrel su porta effimera) e applica le
/// regole di DEC-007 e DEC-020 (RS256, <c>typ</c> <c>at+jwt</c>, issuer e audience esatti). REQ-014, AC-005.
/// </summary>
[Collection(InfrastructureCollection.Name)]
[Trait("Category", "Oidc")]
public sealed class OidcTokenValidationTests(TimescaleFixture db, NatsFixture nats)
{
    private static async Task<WebApplication> StartServiceAsync(string backchannel, string audience)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Development });
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Auth:Issuer"] = OidcTestValues.Issuer,
            ["Auth:BackchannelAddress"] = backchannel,
        });
        builder.AddServiceAuthentication(audience);

        var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapGet("/me", (ClaimsPrincipal user) => user.GetUserId().ToString()).RequireAuthorization();
        await app.StartAsync();
        return app;
    }

    private static async Task<HttpStatusCode> CallAsync(WebApplication service, string? token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/me");
        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        using var response = await service.GetTestClient().SendAsync(request);
        return response.StatusCode;
    }

    private static string AddressOf(IdentityHost host)
    {
        host.UseKestrel();
        host.StartServer();
        return host.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
    }

    [Fact]
    public async Task TheAccessToken_IsValidatedByARealService_ThatReadsTheKeysFromTheIdentityJwks()
    {
        await using var host = IdentityHost.Development(
            db, nats, new Dictionary<string, string?> { ["Kestrel:Endpoints:Http:Url"] = "http://127.0.0.1:0" });
        var address = AddressOf(host);
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        {
            BaseAddress = new Uri(address),
            Timeout = TimeSpan.FromSeconds(30),
        };
        var browser = new AccountClient(http);
        var register = await browser.PostAsync("/account/register", new { email = Unique.Email(), password = Unique.Password(), displayName = "Utente" });
        Assert.Equal(201, register.Code);
        var userId = register.Json().GetProperty("id").GetGuid();

        var tokens = await OidcFlow.SignInAsync(browser, browser.NewSession());
        var refreshed = OidcFlow.ParseTokens(await OidcFlow.RefreshAsync(browser.NewSession(), tokens.RefreshToken));

        await using var ingestion = await StartServiceAsync(address, ApiAudiences.Ingestion);
        await using var activities = await StartServiceAsync(address, ApiAudiences.Activities);
        await using var other = await StartServiceAsync(address, "metrica-un-altro-servizio");

        // Un token con le due audience vale per entrambi i servizi; l'identita' e' il `sub`.
        Assert.Equal(HttpStatusCode.OK, await CallAsync(ingestion, tokens.AccessToken));
        Assert.Equal(HttpStatusCode.OK, await CallAsync(activities, tokens.AccessToken));
        Assert.Equal(HttpStatusCode.OK, await CallAsync(ingestion, refreshed.AccessToken));
        using (var request = new HttpRequestMessage(HttpMethod.Get, "/me"))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", tokens.AccessToken);
            using var response = await ingestion.GetTestClient().SendAsync(request);
            Assert.Equal(userId.ToString(), await response.Content.ReadAsStringAsync());
        }

        // Audience non prevista, nessun token, token altrui o manomesso: 401.
        Assert.Equal(HttpStatusCode.Unauthorized, await CallAsync(other, tokens.AccessToken));
        Assert.Equal(HttpStatusCode.Unauthorized, await CallAsync(ingestion, null));
        Assert.Equal(HttpStatusCode.Unauthorized, await CallAsync(ingestion, Tamper(tokens.AccessToken)));
        // L'id_token e il refresh token non sono access token (`typ` diverso, DEC-020).
        Assert.Equal(HttpStatusCode.Unauthorized, await CallAsync(ingestion, tokens.IdToken));
        Assert.Equal(HttpStatusCode.Unauthorized, await CallAsync(ingestion, tokens.RefreshToken));
    }

    [Fact]
    public async Task ATokenSignedWithAnotherKey_IsRejected_EvenWithTheRightClaims()
    {
        await using var host = IdentityHost.Development(
            db, nats, new Dictionary<string, string?> { ["Kestrel:Endpoints:Http:Url"] = "http://127.0.0.1:0" });
        var address = AddressOf(host);
        await using var ingestion = await StartServiceAsync(address, ApiAudiences.Ingestion);

        // Token firmato dal finto emittente di T02 con il NOSTRO issuer ma con un'altra chiave: il servizio legge le chiavi
        // dal JWKS di identity e non lo riconosce.
        using var forger = new TestTokenIssuer(issuer: OidcTestValues.Issuer);
        var forged = forger.Create(Guid.NewGuid(), ApiAudiences.Ingestion);

        Assert.Equal(HttpStatusCode.Unauthorized, await CallAsync(ingestion, forged));
    }

    private static string Tamper(string jwt)
    {
        var parts = jwt.Split('.');
        var signature = parts[2].ToCharArray();
        signature[10] = signature[10] == 'A' ? 'B' : 'A';
        return $"{parts[0]}.{parts[1]}.{new string(signature)}";
    }
}
