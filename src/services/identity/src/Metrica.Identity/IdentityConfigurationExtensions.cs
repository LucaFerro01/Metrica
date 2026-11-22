using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Options;

namespace Metrica.Identity;

/// <summary>Registrazione delle opzioni <c>Identity</c>, della cifratura dei token e della fiducia negli indirizzi inoltrati.</summary>
public static class IdentityConfigurationExtensions
{
    /// <summary>
    /// Opzioni <c>Identity</c> (chiavi sconosciute rifiutate, valori validati all'avvio), mazzo di chiavi e
    /// <see cref="TokenProtector"/>. Tutto si legge alla prima risoluzione e non alla registrazione, cosi' un override
    /// aggiunto dopo (<c>WebApplicationFactory</c>) e' rispettato; i controlli girano comunque all'avvio.
    /// </summary>
    public static IServiceCollection AddIdentityConfiguration(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddOptions<IdentityServiceOptions>()
            .Configure<IConfiguration>((options, configuration) => IdentityServiceOptions.Bind(configuration, options))
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<IdentityServiceOptions>, IdentityServiceOptionsValidator>();

        // L'archivio delle chiavi di sviluppo e' usato SOLO in Development, anche se registrato altrove (test).
        services.AddSingleton(sp => TokenEncryptionKeyRing.Create(
            sp.GetRequiredService<IOptions<IdentityServiceOptions>>().Value.TokenEncryption,
            sp.GetRequiredService<IHostEnvironment>().IsDevelopment() ? sp.GetService<DevelopmentKeyStore>() : null));
        services.AddSingleton<TokenProtector>();

        // Il mazzo di chiavi si costruisce all'avvio (non alla prima cifratura): configurazione errata = avvio fallito.
        services.AddHostedService<TokenKeyRingStartupCheck>();

        services.AddOptions<ForwardedHeadersOptions>()
            .Configure<IOptions<IdentityServiceOptions>>((forwarded, identity) =>
            {
                // DEC-015: ci si fida SOLO del gateway. Si assegna l'intero insieme (compresi i valori che l'ambiente
                // potrebbe aver impostato, ASPNETCORE_FORWARDEDHEADERS_ENABLED) e si svuotano le reti, altrimenti i valori
                // predefiniti (loopback) renderebbero fidato qualunque chiamante locale. Il Host non si inoltra.
                forwarded.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
                forwarded.KnownProxies.Clear();
                foreach (var proxy in identity.Value.ResolveTrustedProxies())
                {
                    forwarded.KnownProxies.Add(proxy);
                }

                forwarded.KnownIPNetworks.Clear();
            });

        return services;
    }

    /// <summary>Convalida all'avvio le opzioni; gli errori nominano la chiave, mai il valore.</summary>
    private sealed class IdentityServiceOptionsValidator : IValidateOptions<IdentityServiceOptions>
    {
        public ValidateOptionsResult Validate(string? name, IdentityServiceOptions options)
        {
            var errors = options.Validate();
            return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
        }
    }

    /// <summary>Risolve il mazzo di chiavi all'avvio del host: un errore qui impedisce l'avvio.</summary>
    private sealed class TokenKeyRingStartupCheck(TokenEncryptionKeyRing keyRing) : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken)
        {
            _ = keyRing.CurrentKeyId;
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
