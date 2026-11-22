using Metrica.ServiceDefaults;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;

namespace Metrica.Gateway;

/// <summary>
/// Configurazione OIDC del gateway composta a mano, senza documento di discovery (DEC-006, DEC-019): issuer
/// <c>Auth:Issuer</c>, endpoint di autorizzazione PUBBLICO (<c>Auth:Issuer</c> + <c>/connect/authorize</c>: lo apre il browser),
/// endpoint di token e di revoca INTERNI (<c>Auth:BackchannelAddress</c>: chiamate server-a-server che non passano dal proxy
/// pubblico) e chiavi pubbliche dal <see cref="JwksConfigurationManager"/>.
/// </summary>
public sealed class BffOidcConfigurationManager : IConfigurationManager<OpenIdConnectConfiguration>
{
    private readonly string _issuer;
    private readonly string _authorizationEndpoint;
    private readonly IConfigurationManager<OpenIdConnectConfiguration> _keys;
    private readonly object _gate = new();
    private (OpenIdConnectConfiguration Source, OpenIdConnectConfiguration Composed)? _cache;

    public BffOidcConfigurationManager(AuthOptions auth, IConfigurationManager<OpenIdConnectConfiguration> keys)
    {
        ArgumentNullException.ThrowIfNull(auth);
        ArgumentNullException.ThrowIfNull(keys);

        _issuer = auth.Issuer!;
        _authorizationEndpoint = auth.Issuer!.TrimEnd('/') + "/connect/authorize";
        TokenEndpoint = auth.BackchannelAddress!.TrimEnd('/') + "/connect/token";
        RevocationEndpoint = auth.BackchannelAddress!.TrimEnd('/') + "/connect/revocation";
        _keys = keys;
    }

    /// <summary>Endpoint interno dei token (<c>Auth:BackchannelAddress</c> + <c>/connect/token</c>).</summary>
    public string TokenEndpoint { get; }

    /// <summary>Endpoint interno della revoca (<c>Auth:BackchannelAddress</c> + <c>/connect/revocation</c>).</summary>
    public string RevocationEndpoint { get; }

    public async Task<OpenIdConnectConfiguration> GetConfigurationAsync(CancellationToken cancel)
    {
        var source = await _keys.GetConfigurationAsync(cancel);
        lock (_gate)
        {
            if (_cache is { } cached && ReferenceEquals(cached.Source, source))
            {
                return cached.Composed;
            }

            var composed = new OpenIdConnectConfiguration
            {
                Issuer = _issuer,
                AuthorizationEndpoint = _authorizationEndpoint,
                TokenEndpoint = TokenEndpoint,
            };
            foreach (var key in source.SigningKeys)
            {
                composed.SigningKeys.Add(key);
            }

            foreach (var key in source.JsonWebKeySet?.Keys ?? [])
            {
                composed.JsonWebKeySet ??= new Microsoft.IdentityModel.Tokens.JsonWebKeySet();
                composed.JsonWebKeySet.Keys.Add(key);
            }

            _cache = (source, composed);
            return composed;
        }
    }

    public void RequestRefresh() => _keys.RequestRefresh();
}
