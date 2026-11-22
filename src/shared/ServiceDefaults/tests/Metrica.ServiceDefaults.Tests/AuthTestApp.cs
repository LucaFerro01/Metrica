using System.Net.Http.Headers;
using System.Security.Claims;
using Metrica.TestInfrastructure;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace Metrica.ServiceDefaults.Tests;

/// <summary>App minima di prova con <c>AddServiceAuthentication</c> (TestServer) e un endpoint protetto.</summary>
internal static class AuthTestApp
{
    public const string Audience = "metrica-test-api";

    public static readonly Guid UserId = Guid.Parse("11111111-2222-4333-8444-555555555555");

    /// <summary>Configurazione <c>Auth</c> che punta all'emittente e al server JWKS di prova.</summary>
    public static Dictionary<string, string?> AuthConfiguration(
        TestTokenIssuer issuer, TestJwksServer jwks, int? clockSkewSeconds = null)
    {
        var configuration = new Dictionary<string, string?>
        {
            ["Auth:Issuer"] = issuer.Issuer,
            ["Auth:BackchannelAddress"] = jwks.BaseAddress,
        };
        if (clockSkewSeconds is not null)
        {
            configuration["Auth:ClockSkewSeconds"] = clockSkewSeconds.Value.ToString();
        }

        return configuration;
    }

    public static Dictionary<string, string?> Merge(
        IDictionary<string, string?> first, IDictionary<string, string?> second)
    {
        var merged = new Dictionary<string, string?>(first);
        foreach (var (key, value) in second)
        {
            merged[key] = value;
        }

        return merged;
    }

    /// <summary>Costruisce il builder con ServiceDefaults e <c>AddServiceAuthentication</c> senza avviare l'app.</summary>
    public static WebApplicationBuilder CreateBuilder(
        string environment, IDictionary<string, string?>? configuration = null, string audience = Audience)
    {
        var builder = TestApp.CreateBuilder(environment, configuration);
        builder.AddServiceDefaults();
        builder.AddServiceAuthentication(audience);
        return builder;
    }

    public static async Task<WebApplication> StartAsync(
        string environment,
        IDictionary<string, string?>? configuration = null,
        Action<WebApplicationBuilder>? configure = null,
        string audience = Audience)
    {
        var builder = CreateBuilder(environment, configuration, audience);
        configure?.Invoke(builder);

        var app = builder.Build();
        app.MapServiceDefaults();
        app.MapGet("/me", (ClaimsPrincipal user) => user.GetUserId().ToString())
            .RequireAuthorization();
        app.MapGet("/claims", (ClaimsPrincipal user) => string.Join(',', user.Claims.Select(c => c.Type)))
            .RequireAuthorization();
        app.MapGet("/open", () => "open");
        await app.StartAsync();
        return app;
    }

    /// <summary>GET con intestazione <c>Authorization: Bearer</c> (nessuna intestazione se <paramref name="token"/> e' nullo).</summary>
    public static HttpRequestMessage Get(string path, string? token = null, string scheme = "Bearer")
    {
        var request = new HttpRequestMessage(HttpMethod.Get, path);
        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue(scheme, token);
        }

        return request;
    }
}
