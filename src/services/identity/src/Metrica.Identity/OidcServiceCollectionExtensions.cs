using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using OpenIddict.EntityFrameworkCore.Models;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using Npgsql;
using OpenIddict.Abstractions;
using OpenIddict.Server;
using OpenIddict.Server.AspNetCore;
using Metrica.Contracts;
using Metrica.ServiceDefaults;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace Metrica.Identity;

/// <summary>
/// Server OAuth/OIDC di <c>identity</c> (T06, DEC-001, DEC-006, DEC-007, DEC-009, DEC-010, DEC-012, DEC-017, DEC-021):
/// codice di autorizzazione con PKCE obbligatorio e refresh token con rotazione, access token JWT firmati RS256 e NON
/// cifrati, chiavi e issuer da configurazione, client riservato <c>metrica-gateway</c> registrato all'avvio.
/// Tutto cio' che dipende dalla configurazione si legge alla prima risoluzione delle opzioni (non alla registrazione),
/// come per il resto del servizio, e si verifica comunque all'avvio (<see cref="OidcStartupCheck"/>).
/// </summary>
internal static class OidcServiceCollectionExtensions
{
    /// <summary>Scope e risorse (audience dell'access token) esposti ai client di prima parte.</summary>
    internal static readonly IReadOnlyDictionary<string, string> ScopeResources = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["activities"] = ApiAudiences.Activities,
        ["ingestion"] = ApiAudiences.Ingestion,
    };

    internal static IServiceCollection AddOidcServer(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddSingleton(sp => OidcSettings.Create(
            sp.GetRequiredService<IOptions<IdentityServiceOptions>>().Value,
            sp.GetRequiredService<IConfiguration>(),
            sp.GetRequiredService<IHostEnvironment>().IsDevelopment()));

        // L'archivio di sviluppo vale SOLO in Development, anche se registrato altrove (test): come per la cifratura dei token.
        services.AddSingleton(sp => OidcKeys.Create(
            sp.GetRequiredService<IOptions<IdentityServiceOptions>>().Value,
            sp.GetRequiredService<IHostEnvironment>().IsDevelopment() ? sp.GetService<DevelopmentKeyStore>() : null));

        services.AddOpenIddict()
            .AddCore(core => core
                .UseEntityFrameworkCore()
                .UseDbContext<IdentityDbContext>()
                .ReplaceDefaultEntities<Guid>())
            .AddServer(server =>
            {
                server.SetAuthorizationEndpointUris("/connect/authorize")
                    .SetTokenEndpointUris("/connect/token")
                    .SetRevocationEndpointUris("/connect/revocation")
                    .SetEndSessionEndpointUris("/connect/logout")
                    .SetConfigurationEndpointUris("/.well-known/openid-configuration")
                    .SetJsonWebKeySetEndpointUris("/.well-known/jwks");

                // Solo codice con PKCE e rinnovo. PKCE obbligatorio per ogni client; la rotazione dei refresh token e'
                // quella predefinita (a ogni uso se ne emette uno nuovo, il riuso di uno gia' ruotato fuori dalla
                // tolleranza revoca l'autorizzazione), con scadenza ASSOLUTA: i token ruotati non allungano la vita
                // della sessione oltre i giorni di Identity:Tokens:RefreshTokenDays (DEC-010).
                server.AllowAuthorizationCodeFlow()
                    .AllowRefreshTokenFlow()
                    .RequireProofKeyForCodeExchange()
                    .DisableSlidingRefreshTokenExpiration();

                server.RegisterScopes([Scopes.OpenId, Scopes.Profile, Scopes.OfflineAccess, .. ScopeResources.Keys]);

                // Il documento di discovery pubblica gli indirizzi PUBBLICI (issuer + percorso), non quelli visti dietro il gateway.
                server.AddEventHandler<OpenIddictServerEvents.HandleConfigurationRequestContext>(handler => handler
                    .UseSingletonHandler<PublicEndpointsHandler>()
                    .SetOrder(OpenIddictServerHandlers.Discovery.AttachEndpoints.Descriptor.Order + 1)
                    .SetType(OpenIddictServerHandlerType.Custom));

                // Riuso di un refresh token ruotato fuori tolleranza: oltre ai token della catena si revoca l'AUTORIZZAZIONE (DEC-010).
                server.AddEventHandler<OpenIddictServerEvents.ValidateTokenContext>(handler => handler
                    .UseScopedHandler<RevokeAuthorizationOnRefreshReuse>()
                    .SetOrder(OpenIddictServerHandlers.Protection.ValidateTokenEntry.Descriptor.Order - 1)
                    .SetType(OpenIddictServerHandlerType.Custom));

                // DEC-007: gli access token sono JWT firmati e leggibili dai servizi; codici e refresh restano cifrati.
                server.DisableAccessTokenEncryption();

                server.UseAspNetCore()
                    .EnableAuthorizationEndpointPassthrough()
                    .EnableTokenEndpointPassthrough()
                    .EnableEndSessionEndpointPassthrough();
            });

        // Issuer, durate, tolleranza di riuso, chiavi e trasporto: dalla configurazione, alla prima risoluzione.
        services.AddSingleton<IConfigureOptions<OpenIddictServerOptions>, OpenIddictServerConfiguration>();
        services.AddSingleton<IConfigureOptions<OpenIddictServerAspNetCoreOptions>, OpenIddictTransportConfiguration>();

        // La revoca vera (cambio password, DEC-018) sostituisce quella vuota di ripiego di AddAccounts.
        services.Replace(ServiceDescriptor.Scoped<ITokenRevocation, OpenIddictTokenRevocation>());

        // Prima la verifica della configurazione (chiavi, issuer, opzioni di OpenIddict: avvio fallito se errate), poi il client.
        services.AddHostedService<OidcStartupCheck>();
        services.AddHostedService<GatewayClientRegistration>();

        // Il servizio e' pronto solo se il client del gateway e' registrato (altrimenti nessun accesso potrebbe riuscire).
        services.AddHealthChecks().AddCheck<GatewayClientHealthCheck>("gateway-client", tags: [ServiceDefaultsExtensions.ReadyTag]);
        return services;
    }

    /// <summary>
    /// Controllo di <c>/health/ready</c>: il client <c>metrica-gateway</c> e' registrato. Senza, l'accesso non puo' riuscire
    /// (schema non migrato o registrazione mancata): il servizio non e' pronto. Nessun dettaglio nell'esito.
    /// </summary>
    private sealed class GatewayClientHealthCheck(IdentityDbContext db) : IHealthCheck
    {
        public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
        {
            try
            {
                var registered = await db.Set<OpenIddictEntityFrameworkCoreApplication<Guid>>()
                    .AnyAsync(application => application.ClientId == OidcSettings.GatewayClientId, cancellationToken);
                return registered ? HealthCheckResult.Healthy() : HealthCheckResult.Unhealthy("client del gateway non registrato");
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                return HealthCheckResult.Unhealthy("client del gateway non verificabile");
            }
        }
    }

    /// <summary>
    /// Quando un refresh token GIA' RUOTATO viene presentato oltre la tolleranza di riuso, OpenIddict revoca i token della
    /// catena e rifiuta la richiesta ma lascia l'autorizzazione <c>valid</c>: qui si revoca anche quella (una sola UPDATE,
    /// atomica, con il <c>concurrency_token</c> cambiato), cosi' un rinnovo in volo che inserisse un token figlio dopo la
    /// revoca ne produrrebbe uno inutilizzabile (la validazione controlla lo stato dell'autorizzazione). Gira PRIMA della
    /// validazione della riga del token e usa la stessa regola di OpenIddict (stato <c>redeemed</c> e tolleranza scaduta).
    /// </summary>
    private sealed class RevokeAuthorizationOnRefreshReuse(
        IOpenIddictTokenManager tokens,
        IdentityDbContext db,
        IOptionsMonitor<OpenIddictServerOptions> options,
        TimeProvider time) : IOpenIddictServerHandler<OpenIddictServerEvents.ValidateTokenContext>
    {
        public async ValueTask HandleAsync(OpenIddictServerEvents.ValidateTokenContext context)
        {
            ArgumentNullException.ThrowIfNull(context);

            if (string.IsNullOrEmpty(context.TokenId))
            {
                return;
            }

            var token = await tokens.FindByIdAsync(context.TokenId);
            if (token is null
                || !await tokens.HasStatusAsync(token, Statuses.Redeemed)
                || await tokens.GetTypeAsync(token) is not { } type
                || !type.EndsWith(TokenTypeHints.RefreshToken, StringComparison.Ordinal))
            {
                return;   // solo i refresh token gia' ruotati
            }

            if (await tokens.GetRedemptionDateAsync(token) is { } redeemedAt
                && time.GetUtcNow() < redeemedAt + options.CurrentValue.RefreshTokenReuseLeeway)
            {
                return;   // dentro la tolleranza: richiesta ripetuta legittima
            }

            if (await tokens.GetAuthorizationIdAsync(token) is { } authorizationId && Guid.TryParse(authorizationId, out var id))
            {
                await db.Database.ExecuteSqlRawAsync(
                    "UPDATE identity.oidc_authorizations SET status = {0}, concurrency_token = gen_random_uuid()::text "
                    + "WHERE id = {1} AND (status IS NULL OR status <> {0})",
                    [Statuses.Revoked, id]);
            }
        }
    }

    /// <summary>
    /// Gli endpoint del documento di discovery come URL pubblici: <c>Auth:Issuer</c> (con il suo percorso, per esempio
    /// <c>/api/identity</c>) + il percorso dell'endpoint. Senza, OpenIddict li comporrebbe con la sola origine dell'issuer e
    /// i percorsi serviti da identity (senza il prefisso del gateway) sarebbero sbagliati per chiunque usi la discovery.
    /// </summary>
    private sealed class PublicEndpointsHandler(OidcSettings settings) : IOpenIddictServerHandler<OpenIddictServerEvents.HandleConfigurationRequestContext>
    {
        public ValueTask HandleAsync(OpenIddictServerEvents.HandleConfigurationRequestContext context)
        {
            ArgumentNullException.ThrowIfNull(context);

            var root = settings.Issuer.GetLeftPart(UriPartial.Authority) + settings.IssuerPath;
            context.AuthorizationEndpoint = new Uri(root + "/connect/authorize");
            context.TokenEndpoint = new Uri(root + "/connect/token");
            context.RevocationEndpoint = new Uri(root + "/connect/revocation");
            context.EndSessionEndpoint = new Uri(root + "/connect/logout");
            context.JsonWebKeySetEndpoint = new Uri(root + "/.well-known/jwks");
            return default;
        }
    }

    /// <summary>Issuer, durate, tolleranza di riuso e chiavi di OpenIddict (tutti da configurazione).</summary>
    private sealed class OpenIddictServerConfiguration(OidcSettings settings, OidcKeys keys) : IConfigureOptions<OpenIddictServerOptions>
    {
        public void Configure(OpenIddictServerOptions options)
        {
            options.Issuer = settings.Issuer;
            options.AccessTokenLifetime = settings.AccessTokenLifetime;
            options.RefreshTokenLifetime = settings.RefreshTokenLifetime;
            options.RefreshTokenReuseLeeway = settings.ReuseLeeway;

            // Solo S256: il metodo "plain" (la sfida e' il verificatore) annulla il senso di PKCE e OpenIddict lo ammette di default.
            options.CodeChallengeMethods.Clear();
            options.CodeChallengeMethods.Add(CodeChallengeMethods.Sha256);

            options.SigningCredentials.Add(new SigningCredentials(keys.Signing, SecurityAlgorithms.RsaSha256));
            options.EncryptionCredentials.Add(new EncryptingCredentials(
                keys.Encryption, SecurityAlgorithms.RsaOAEP, SecurityAlgorithms.Aes256CbcHmacSha512));
        }
    }

    /// <summary>HTTP ammesso SOLO in Development (altrove OpenIddict rifiuta le richieste non https).</summary>
    private sealed class OpenIddictTransportConfiguration(IHostEnvironment environment) : IConfigureOptions<OpenIddictServerAspNetCoreOptions>
    {
        public void Configure(OpenIddictServerAspNetCoreOptions options) =>
            options.DisableTransportSecurityRequirement = environment.IsDevelopment();
    }

    /// <summary>Risolve all'avvio impostazioni, chiavi e opzioni di OpenIddict: una configurazione errata impedisce l'avvio.</summary>
    private sealed class OidcStartupCheck(IOptions<OpenIddictServerOptions> options) : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken)
        {
            _ = options.Value;
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    /// <summary>
    /// Registra (o aggiorna) all'avvio il client riservato <c>metrica-gateway</c>: solo codice e refresh, endpoint di
    /// autorizzazione, token, revoca e uscita, solo gli scope previsti, PKCE obbligatorio, nessun consenso (prima parte).
    /// Idempotente: se esiste si allinea alla configurazione (segreto e URI compresi). Il segreto si salva solo come hash.
    /// </summary>
    private sealed class GatewayClientRegistration(IServiceProvider services, OidcSettings settings, ILogger<GatewayClientRegistration> logger)
        : IHostedService
    {
        public async Task StartAsync(CancellationToken cancellationToken)
        {
            try
            {
                await RegisterAsync(cancellationToken);
            }
            catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.UndefinedTable)
            {
                // Schema non ancora migrato (fuori da Development le migrazioni sono un passo a parte): nulla da
                // registrare ne' da servire. Il client si registra al prossimo avvio dopo la migrazione.
                logger.LogError(
                    "Schema di identity non migrato: il client '{ClientId}' non e' stato registrato e il servizio non e' pronto (/health/ready) finche' non si migra e si riavvia.",
                    OidcSettings.GatewayClientId);
            }
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        private async Task RegisterAsync(CancellationToken cancellationToken)
        {
            await using var scope = services.CreateAsyncScope();
            var applications = scope.ServiceProvider.GetRequiredService<IOpenIddictApplicationManager>();
            var descriptor = CreateDescriptor(settings);

            // Due istanze che partono insieme (o due avvii ravvicinati) non si pestano i piedi: la registrazione e' una sola
            // transazione con un blocco consultivo (come gli account), cosi' la creazione non arriva mai a violare l'indice
            // univoco di client_id e l'aggiornamento non e' in concorrenza con un altro aggiornamento. Gli archivi di
            // OpenIddict usano lo stesso contesto della transazione.
            var db = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            await AccountLocks.AcquireAsync(db, "identity:oidc-client:" + OidcSettings.GatewayClientId, cancellationToken);

            if (await applications.FindByClientIdAsync(OidcSettings.GatewayClientId, cancellationToken) is { } existing)
            {
                await applications.UpdateAsync(existing, descriptor, cancellationToken);
            }
            else
            {
                await applications.CreateAsync(descriptor, cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
        }

        /// <summary>Il client con i soli permessi necessari (visibile ai test).</summary>
        internal static OpenIddictApplicationDescriptor CreateDescriptor(OidcSettings settings)
        {
            var descriptor = new OpenIddictApplicationDescriptor
            {
                ClientId = OidcSettings.GatewayClientId,
                ClientSecret = settings.GatewayClientSecret,
                ClientType = ClientTypes.Confidential,
                ConsentType = ConsentTypes.Implicit,
                DisplayName = "Metrica gateway",
            };

            foreach (var uri in settings.RedirectUris)
            {
                descriptor.RedirectUris.Add(uri);
            }

            foreach (var uri in settings.PostLogoutRedirectUris)
            {
                descriptor.PostLogoutRedirectUris.Add(uri);
            }

            string[] permissions =
            [
                Permissions.Endpoints.Authorization,
                Permissions.Endpoints.Token,
                Permissions.Endpoints.Revocation,
                Permissions.Endpoints.EndSession,
                Permissions.GrantTypes.AuthorizationCode,
                Permissions.GrantTypes.RefreshToken,
                Permissions.ResponseTypes.Code,
                Permissions.Prefixes.Scope + Scopes.OpenId,
                Permissions.Scopes.Profile,
                Permissions.Prefixes.Scope + Scopes.OfflineAccess,
                .. ScopeResources.Keys.Select(scope => Permissions.Prefixes.Scope + scope),
            ];
            foreach (var permission in permissions)
            {
                descriptor.Permissions.Add(permission);
            }

            descriptor.Requirements.Add(Requirements.Features.ProofKeyForCodeExchange);
            return descriptor;
        }
    }
}
