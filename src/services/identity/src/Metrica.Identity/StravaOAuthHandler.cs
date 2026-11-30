using System.Net.Http.Headers;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.OAuth;
using Microsoft.Extensions.Options;

namespace Metrica.Identity;

/// <summary>
/// Strava non e' utilizzabile in questo momento: risponde 429 o 5xx, e' irraggiungibile o ha risposto con un corpo che non
/// e' quello atteso. Messaggio fisso: nessun corpo, indirizzo, codice o token (il gestore del framework lo registrerebbe).
/// </summary>
internal sealed class StravaUnavailableException() : Exception("Strava non e' disponibile.");

/// <summary>Strava ha rifiutato lo scambio del codice (4xx diverso da 429): codice non valido o gia' usato.</summary>
internal sealed class StravaRejectedException() : Exception("Strava ha rifiutato lo scambio del codice.");

/// <summary>
/// Gestore OAuth di Strava (DEC-005, DEC-017): il gestore del framework con tre differenze.
/// <list type="bullet">
/// <item><see cref="PublicRedirectUri"/> costruisce il <c>redirect_uri</c> da <c>Auth:Issuer</c> e non dall'indirizzo della
/// richiesta: dietro il gateway identity vede un altro host e senza il prefisso pubblico, e Strava rifiuterebbe l'indirizzo;</item>
/// <item>lo scambio del codice e' scritto qui: nessun corpo di risposta di Strava finisce in un'eccezione o in un log, e il
/// fallimento e' classificato (429, 5xx, rete, corpo anomalo = <see cref="StravaUnavailableException"/>);</item>
/// <item>senza <c>ClientId</c> e <c>ClientSecret</c> non gestisce il ritorno (<c>/external/strava/callback</c> risponde 404).</item>
/// </list>
/// </summary>
public sealed class StravaOAuthHandler(IOptionsMonitor<OAuthOptions> options, ILoggerFactory logger, UrlEncoder encoder)
    : OAuthHandler<OAuthOptions>(options, new FrameworkCategoryLoggerFactory(logger), encoder)
{
    /// <inheritdoc />
    public override Task<bool> ShouldHandleRequestAsync() =>
        Context.RequestServices.GetRequiredService<IOptions<StravaOptions>>().Value.IsConfigured
            ? base.ShouldHandleRequestAsync()
            : Task.FromResult(false);

    /// <summary>
    /// <c>&lt;Auth:Issuer&gt;&lt;CallbackPath&gt;</c>: mai l'host, lo schema o il prefisso della richiesta. Il
    /// <c>BuildRedirectUri</c> del framework non e' virtuale: l'indirizzo del framework e' sostituito nei DUE punti in cui
    /// lo si usa, la costruzione dell'indirizzo di consenso (<see cref="BuildChallengeUrl"/>) e lo scambio del codice
    /// (<see cref="ExchangeCodeAsync"/>), che Strava confronta con quello del consenso.
    /// </summary>
    private string PublicRedirectUri =>
        Context.RequestServices.GetRequiredService<OidcSettings>().Issuer.AbsoluteUri.TrimEnd('/') + Options.CallbackPath.Value;

    /// <inheritdoc />
    protected override string BuildChallengeUrl(AuthenticationProperties properties, string redirectUri) =>
        base.BuildChallengeUrl(properties, PublicRedirectUri);

    /// <inheritdoc />
    protected override async Task<OAuthTokenResponse> ExchangeCodeAsync(OAuthCodeExchangeContext context)
    {
        // Se lo scambio fallisce le proprieta' dello state non arrivano al gestore del fallimento: la modalita' (accesso o
        // collegamento) si ricorda qui, cosi' l'errore riporta l'utente alla pagina giusta.
        if (StravaOAuthEvents.IsLinkMode(context.Properties))
        {
            Context.Items[StravaOAuthEvents.ModeItemKey] = StravaOAuthEvents.LinkMode;
        }

        // Il segreto va nel corpo del POST, come fa il gestore del framework. Senza PKCE (DEC-005).
        var form = new Dictionary<string, string>
        {
            ["client_id"] = Options.ClientId,
            ["redirect_uri"] = PublicRedirectUri,
            ["client_secret"] = Options.ClientSecret,
            ["code"] = context.Code,
            ["grant_type"] = "authorization_code",
        };
        using var request = new HttpRequestMessage(HttpMethod.Post, Options.TokenEndpoint) { Content = new FormUrlEncodedContent(form) };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        try
        {
            using var response = await Backchannel.SendAsync(request, Context.RequestAborted);
            var status = (int)response.StatusCode;
            if (status == StatusCodes.Status429TooManyRequests || status >= 500)
            {
                return OAuthTokenResponse.Failed(new StravaUnavailableException());
            }

            if (!response.IsSuccessStatusCode)
            {
                return OAuthTokenResponse.Failed(new StravaRejectedException());
            }

            var body = await response.Content.ReadAsStringAsync(Context.RequestAborted);
            return OAuthTokenResponse.Success(System.Text.Json.JsonDocument.Parse(body));
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or System.Text.Json.JsonException
                                              or TaskCanceledException or InvalidOperationException
                                          && !Context.RequestAborted.IsCancellationRequested)
        {
            // Irraggiungibile, connessione interrotta, tempo scaduto o corpo che non e' JSON: provider non disponibile.
            return OAuthTokenResponse.Failed(new StravaUnavailableException());
        }
    }

    /// <summary>
    /// Il gestore del framework registra le sue righe con la categoria del TIPO del gestore. Il suo
    /// <c>HandleChallenge</c> (livello Debug) riporta l'indirizzo di consenso intero, con <c>state</c>, e le intestazioni
    /// <c>Set-Cookie</c> (cookie di correlazione). Con la categoria di questo tipo (<c>Metrica.Identity...</c>) non varrebbe il
    /// livello minimo Warning che <c>ServiceDefaults</c> impone a <c>Microsoft.AspNetCore.Authentication</c> (privacy dei log):
    /// si usa quindi una categoria di quello spazio di nomi.
    /// </summary>
    private sealed class FrameworkCategoryLoggerFactory(ILoggerFactory inner) : ILoggerFactory
    {
        private const string Category = "Microsoft.AspNetCore.Authentication.OAuth.StravaOAuthHandler";

        public ILogger CreateLogger(string categoryName) => inner.CreateLogger(Category);

        public void AddProvider(ILoggerProvider provider) => inner.AddProvider(provider);

        public void Dispose()
        {
            // La fabbrica e' del host: non si chiude qui.
        }
    }
}
