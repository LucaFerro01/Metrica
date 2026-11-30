using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Metrica.ServiceDefaults;

/// <summary>
/// Parti comuni degli schemi <c>DevelopmentIdentity</c> e <c>Deny</c>, usate da <see cref="ServiceAuthenticationExtensions"/>
/// (<c>AddServiceAuthentication</c>, DEC-008): l'identita' fissa esiste solo in <c>Development</c> e solo se <c>Dev:UserId</c>
/// e' configurato.
/// </summary>
internal static class DevelopmentIdentityExtensions
{
    internal const string DevelopmentScheme = "DevelopmentIdentity";
    internal const string DenyScheme = "Deny";
    internal const string UserIdConfigurationKey = "Dev:UserId";

    /// <summary>Schema <c>DevelopmentIdentity</c> come predefinito: da chiamare solo in Development (anche da <c>AddServiceAuthentication</c>).</summary>
    internal static void AddDevelopmentScheme(IServiceCollection services, Guid userId) =>
        services.AddAuthentication(DevelopmentScheme)
            .AddScheme<DevelopmentIdentityOptions, DevelopmentIdentityHandler>(
                DevelopmentScheme, options => options.UserId = userId);

    /// <summary>Schema <c>Deny</c> come predefinito: nessun principal, sempre 401.</summary>
    internal static void AddDenyScheme(IServiceCollection services) =>
        services.AddAuthentication(DenyScheme)
            .AddScheme<AuthenticationSchemeOptions, DenyAuthenticationHandler>(DenyScheme, _ => { });

    // Solo da configurazione, mai dalla richiesta.
    internal static Guid ReadDevelopmentUserId(IConfiguration configuration) =>
        ClaimsPrincipalExtensions.TryParseUserId(configuration[UserIdConfigurationKey], out var userId)
            ? userId
            : throw new InvalidOperationException(
                $"In Development la configurazione '{UserIdConfigurationKey}' deve contenere un UUID valido e non vuoto (formato con trattini).");
}
