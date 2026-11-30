using System.Net;
using Metrica.TestInfrastructure;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Logging;
using Xunit;

namespace Metrica.ServiceDefaults.Tests;

/// <summary>
/// Collection NON parallela per i test che cambiano lo stato globale di <c>IdentityModelEventSource</c> (statico, di processo):
/// una collection con <c>DisableParallelization</c> gira da sola, quando nessun altro test e' in esecuzione, quindi nessun
/// altro test vede <c>ShowPII</c> o <c>LogCompleteSecurityArtifact</c> accesi (ne' li spegne mentre il test li usa).
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class IdentityModelGlobalStateCollection
{
    public const string Name = "identity-model-global-state";
}

/// <summary>Privacy dei log dell'autenticazione (REQ-026): nessun valore di token nei log, anche al caso peggiore.</summary>
[Collection(IdentityModelGlobalStateCollection.Name)]
[Trait("Category", "Auth")]
public sealed class AuthLogPrivacyTests
{
    private static readonly Guid User = AuthTestApp.UserId;

    // Con `pii` IdentityModel mette il token intero nei messaggi delle sue eccezioni (di norma nascosto): e'
    // il caso peggiore, in cui solo il filtro di categoria impedisce al token di arrivare nei log.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Logs_NeverContainTokenValues_EvenAtTraceLevel(bool pii)
    {
        var showPii = IdentityModelEventSource.ShowPII;
        var logArtifacts = IdentityModelEventSource.LogCompleteSecurityArtifact;
        IdentityModelEventSource.ShowPII = pii;
        IdentityModelEventSource.LogCompleteSecurityArtifact = pii;
        try
        {
            await VerifyLogsNeverContainTokenValues();
        }
        finally
        {
            IdentityModelEventSource.ShowPII = showPii;
            IdentityModelEventSource.LogCompleteSecurityArtifact = logArtifacts;
        }
    }

    private static async Task VerifyLogsNeverContainTokenValues()
    {
        var logs = new InMemoryLoggerProvider();
        using var issuer = new TestTokenIssuer();
        await using var jwks = await TestJwksServer.StartAsync(issuer);
        var configuration = AuthTestApp.AuthConfiguration(issuer, jwks);
        configuration["Logging:LogLevel:Default"] = "Trace";
        configuration["Logging:LogLevel:Microsoft.AspNetCore.Authentication"] = "Trace";
        configuration["Logging:LogLevel:Microsoft.IdentityModel"] = "Trace";
        await using var app = await AuthTestApp.StartAsync("Production", configuration, builder =>
        {
            builder.Logging.AddProvider(logs);
            builder.Logging.SetMinimumLevel(LogLevel.Trace);
        });
        using var client = app.GetTestClient();

        var tokens = new List<string> { issuer.Create(User, AuthTestApp.Audience, name: "zzname-riservato") };
        tokens.AddRange(Enum.GetValues<TokenDefect>().Where(d => d != TokenDefect.None)
            .Select(d => issuer.Create(User, AuthTestApp.Audience, defect: d, name: "zzname-riservato")));
        foreach (var token in tokens)
        {
            await client.SendAsync(AuthTestApp.Get("/me", token));
        }

        await jwks.StopAsync(); // anche il percorso di errore del download delle chiavi
        using var unknownIssuer = new TestTokenIssuer();
        await client.SendAsync(AuthTestApp.Get("/me", unknownIssuer.Create(User, AuthTestApp.Audience)));

        Assert.NotEmpty(logs.Entries);
        var forbidden = tokens
            .SelectMany(token => token.Split('.').Append(token))
            .Where(part => part.Length > 0)
            .Concat([User.ToString(), "zzname-riservato"])
            .Distinct()
            .ToList();
        Assert.All(logs.Entries, entry =>
        {
            foreach (var value in forbidden)
            {
                Assert.DoesNotContain(value, entry.AllText);
            }
        });
    }
}
