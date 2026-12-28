using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Metrica.TestInfrastructure;

/// <summary>Finto servizio che risponde a <c>/health/ready</c> con lo stato richiesto, su una porta effimera di loopback.</summary>
public sealed class HealthStub : IAsyncDisposable
{
    private readonly WebApplication _app;

    private HealthStub(WebApplication app, string url)
    {
        _app = app;
        Url = url;
    }

    public string Url { get; }

    public static async Task<HealthStub> StartAsync(int status)
    {
        var builder = WebApplication.CreateSlimBuilder();
        // Come in TestJwksServer: l'appsettings.json di un servizio copiato accanto ai test ha `Kestrel:Endpoints`, che
        // vincerebbe su UseUrls e metterebbe lo stub sulla porta di quel servizio.
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["urls"] = "http://127.0.0.1:0" });
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var app = builder.Build();
        app.MapGet("/health/ready", () => Results.StatusCode(status));
        await app.StartAsync();
        var url = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        return new HealthStub(app, url);
    }

    public ValueTask DisposeAsync() => _app.DisposeAsync();
}
