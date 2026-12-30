using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Options;
using Yarp.ReverseProxy.Transforms;
using Yarp.ReverseProxy.Transforms.Builder;

namespace Metrica.Gateway;

/// <summary>
/// CONFINE DI SICUREZZA (REQ-011): <c>X-Forwarded-For</c> e <c>X-Forwarded-Proto</c> contano solo se arrivano da un indirizzo di
/// <c>Gateway:TrustedProxies</c>. Con l'elenco vuoto non se ne accetta nessuna e il middleware non si aggiunge. Con l'elenco pieno
/// l'indirizzo e lo schema del client sostituiscono quelli della connessione per tutto il gateway: limite del webhook, cookie del
/// BFF e <c>X-Forwarded-*</c> inoltrate da YARP.
/// </summary>
internal static class TrustedProxies
{
    public static IServiceCollection AddTrustedProxies(this IServiceCollection services)
    {
        // Si assegna l'intero insieme, sempre: ASPNETCORE_FORWARDEDHEADERS_ENABLED aggiunge il middleware da solo e svuota gli
        // elenchi (ci si fiderebbe di chiunque). Con l'elenco vuoto quel middleware non deve fare nulla.
        services.AddOptions<ForwardedHeadersOptions>()
            .Configure<IOptions<GatewayOptions>>((forwarded, gateway) =>
            {
                var proxies = gateway.Value.ResolveTrustedProxies();
                forwarded.ForwardedHeaders = proxies.Count == 0
                    ? ForwardedHeaders.None
                    : ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
                forwarded.ForwardLimit = 1; // solo il salto scritto dal proxy: cio' che il client ha messo prima non conta
                forwarded.KnownIPNetworks.Clear();
                forwarded.KnownProxies.Clear();
                foreach (var proxy in proxies)
                {
                    forwarded.KnownProxies.Add(proxy);
                }
            });

        return services;
    }

    /// <summary>Va chiamato prima di ogni altro middleware: tutti devono vedere l'indirizzo e lo schema corretti.</summary>
    public static WebApplication UseTrustedProxies(this WebApplication app)
    {
        // Con ASPNETCORE_FORWARDEDHEADERS_ENABLED il middleware c'e' gia' (con le nostre opzioni): aggiungerne un secondo
        // farebbe contare due salti invece di uno.
        var addedByAspNet = string.Equals(app.Configuration["ForwardedHeaders_Enabled"], "true", StringComparison.OrdinalIgnoreCase);
        if (!addedByAspNet && app.Services.GetRequiredService<IOptions<GatewayOptions>>().Value.TrustedProxies is { Length: > 0 })
        {
            app.UseForwardedHeaders();
        }

        return app;
    }

    /// <summary>
    /// Trasformazione per TUTTE le rotte: <c>X-Original-For</c> e <c>X-Original-Proto</c> (scritte dal middleware con
    /// l'indirizzo del proxy, o dal client) non arrivano ai servizi.
    /// </summary>
    public static void AddTransforms(TransformBuilderContext context) =>
        context.AddRequestTransform(request =>
        {
            request.ProxyRequest.Headers.Remove(ForwardedHeadersDefaults.XOriginalForHeaderName);
            request.ProxyRequest.Headers.Remove(ForwardedHeadersDefaults.XOriginalProtoHeaderName);
            return ValueTask.CompletedTask;
        });
}
