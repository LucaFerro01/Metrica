using System.Net;
using System.Net.Http.Headers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Metrica.Contracts;
using Metrica.TestInfrastructure;

namespace Metrica.Analytics.Tests;

/// <summary>
/// Avvio dell'host reale, health e confine di sicurezza per audience (REQ-024, DEC-012): senza token o con un token per un'altra
/// audience ogni richiesta e' 401; con l'audience <c>metrica-analytics</c> un percorso senza endpoint e' 404.
/// </summary>
[Collection(InfrastructureCollection.Name)]
[Trait("Category", "Host")]
public sealed class HostBehaviorTests(TimescaleFixture db, NatsFixture nats)
{
    private static HttpRequestMessage Get(string path, string? token)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, path);
        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        return request;
    }

    [Fact]
    public async Task Host_StartsWithTheRealConfiguration_AndTheStartupMigrationWithNoMigrationsDoesNotFail()
    {
        using var issuer = new TestTokenIssuer();
        await using var jwks = await TestJwksServer.StartAsync(issuer);
        await using var host = AnalyticsHost.Development(db, nats, issuer, jwks);
        using var client = host.Start();

        // Il contesto e' vuoto (T06): nessuna migrazione definita; quella dell'avvio e' gia' passata (MigrateUnderLock senza errori)
        // e il database e' raggiungibile.
        await using var scope = host.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<AnalyticsDbContext>();
        Assert.Empty(context.Database.GetMigrations());
        Assert.Empty(await context.Database.GetPendingMigrationsAsync());
        Assert.Equal(AnalyticsDbContext.SchemaName, context.Model.GetDefaultSchema());
        Assert.True(await context.Database.CanConnectAsync());
    }

    [Fact]
    public async Task Health_LiveAndReady_Return200()
    {
        using var issuer = new TestTokenIssuer();
        await using var jwks = await TestJwksServer.StartAsync(issuer);
        await using var host = AnalyticsHost.Development(db, nats, issuer, jwks);
        using var client = host.Start();

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/live")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/ready")).StatusCode);
    }

    [Fact]
    public async Task Health_Ready_Returns503_WithAWrongPassword_AndLiveStays200()
    {
        var wrong = new Npgsql.NpgsqlConnectionStringBuilder(db.ConnectionStringFor("analytics")) { Password = "password_sbagliata" }.ConnectionString;
        await using var host = new AnalyticsHost("Production", wrong, nats.Url);
        using var client = host.Start();

        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.GetAsync("/health/ready")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/live")).StatusCode);
    }

    [Theory]
    [InlineData("/profile")]
    [InlineData("/activities/00000000-0000-0000-0000-000000000001/metrics")]
    [InlineData("/")]
    public async Task WithoutToken_Returns401(string path)
    {
        using var issuer = new TestTokenIssuer();
        await using var jwks = await TestJwksServer.StartAsync(issuer);
        await using var host = AnalyticsHost.Development(db, nats, issuer, jwks);
        using var client = host.Start();

        using var response = await client.SendAsync(Get(path, token: null));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal(string.Empty, await response.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData(ApiAudiences.Activities)]
    [InlineData(ApiAudiences.Ingestion)]
    public async Task TokenForAnotherAudience_Returns401(string audience)
    {
        using var issuer = new TestTokenIssuer();
        await using var jwks = await TestJwksServer.StartAsync(issuer);
        await using var host = AnalyticsHost.Development(db, nats, issuer, jwks);
        using var client = host.Start();
        var token = issuer.Create(Guid.NewGuid(), audience);

        using var response = await client.SendAsync(Get("/profile", token));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task TokenForTheAnalyticsAudience_PassesAuthentication_AndGets404WhereThereIsNoEndpoint()
    {
        using var issuer = new TestTokenIssuer();
        await using var jwks = await TestJwksServer.StartAsync(issuer);
        await using var host = AnalyticsHost.Development(db, nats, issuer, jwks);
        using var client = host.Start();
        var token = issuer.Create(Guid.NewGuid(), ApiAudiences.Analytics);

        using var response = await client.SendAsync(Get("/profile", token));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Production_WithoutAuthConfiguration_Returns401EvenWithAToken()
    {
        using var issuer = new TestTokenIssuer();
        await using var host = new AnalyticsHost("Production", db.ConnectionStringFor("analytics"), nats.Url);
        using var client = host.Start();
        var token = issuer.Create(Guid.NewGuid(), ApiAudiences.Analytics);

        using var response = await client.SendAsync(Get("/profile", token));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }
}
