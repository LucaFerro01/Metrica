using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Metrica.Contracts;
using Metrica.TestInfrastructure;

namespace Metrica.Identity.Tests;

/// <summary>
/// Flusso codice di autorizzazione + PKCE del server OIDC di identity (T06; REQ-014, AC-005): redirect all'accesso, rilascio del
/// codice, scambio, contenuto dei token e rifiuti (senza PKCE, URI non registrato, segreto errato, codice riusato).
/// PostgreSQL vero, HttpClient con cookie e redirect gestiti a mano.
/// </summary>
[Collection(InfrastructureCollection.Name)]
[Trait("Category", "Oidc")]
public sealed class OidcFlowTests(TimescaleFixture db, NatsFixture nats)
{
    private static AccountsHarness Start(TimescaleFixture db, NatsFixture nats, Dictionary<string, string?>? settings = null) =>
        AccountsHarness.Start(db, nats, settings, realTokenRevocation: true);

    // ------------------------------------------------------------------------------------------ redirect all'accesso

    [Fact]
    public async Task Authorize_WithoutSession_RedirectsToTheLoginPage_WithAPathOnlyReturnUrl()
    {
        await using var system = Start(db, nats);
        var url = OidcFlow.AuthorizeUrl(Pkce.New());

        var reply = await system.Client.GetAsync(url);

        Assert.Equal(302, reply.Code);
        var location = reply.Header("Location")!;
        Assert.StartsWith("/accedi?returnUrl=", location, StringComparison.Ordinal);
        Assert.DoesNotContain("://", location.Split('?')[0], StringComparison.Ordinal);   // mai un URL assoluto
        var returnUrl = OidcFlow.LocationParameter(reply, "returnUrl")!;
        Assert.StartsWith("/api/identity/connect/authorize?client_id=metrica-gateway", returnUrl, StringComparison.Ordinal);
        // La query originale, tale e quale, dopo il percorso (parte path dell'issuer + /connect/authorize).
        Assert.Equal("/api/identity" + url, returnUrl);
        Assert.Null(reply.Header("Set-Cookie"));
    }

    [Fact]
    public async Task Authorize_TheReturnUrl_NeverDependsOnTheHostOrForwardedHeaders()
    {
        await using var system = Start(db, nats);

        var reply = await system.Client.GetAsync(
            OidcFlow.AuthorizeUrl(Pkce.New()),
            ("X-Forwarded-Host", "evil.example"),
            ("X-Forwarded-Prefix", "/evil"),
            ("Origin", "https://evil.example"));

        var location = reply.Header("Location")!;
        Assert.StartsWith("/accedi?returnUrl=%2Fapi%2Fidentity%2Fconnect%2Fauthorize%3F", location, StringComparison.Ordinal);
        Assert.DoesNotContain("evil", location, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Authorize_WithPromptLogin_AsksForTheLoginAgain_WithoutLoopingOnThePrompt()
    {
        await using var system = Start(db, nats);
        await system.RegisterAsync();   // il cookie c'e'

        var reply = await system.Client.GetAsync(
            OidcFlow.AuthorizeUrl(Pkce.New(), extra: [new("prompt", "login")]));

        Assert.Equal(302, reply.Code);
        Assert.StartsWith("/accedi?returnUrl=", reply.Header("Location"), StringComparison.Ordinal);
        Assert.DoesNotContain("prompt", OidcFlow.LocationParameter(reply, "returnUrl")!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Authorize_WithPromptNone_AndNoSession_ReturnsLoginRequiredToTheClient()
    {
        await using var system = Start(db, nats);

        var reply = await system.Client.GetAsync(OidcFlow.AuthorizeUrl(Pkce.New(), extra: [new("prompt", "none")]));

        Assert.Equal(302, reply.Code);
        Assert.StartsWith(OidcTestValues.RedirectUri, reply.Header("Location"), StringComparison.Ordinal);
        Assert.Equal("login_required", OidcFlow.LocationParameter(reply, "error"));
        Assert.Equal("stato-di-prova", OidcFlow.LocationParameter(reply, "state"));
        Assert.Null(OidcFlow.LocationParameter(reply, "code"));
    }

    // ------------------------------------------------------------------------------------------ flusso completo

    [Fact]
    public async Task CodeFlow_WithPkce_IssuesTheCode_ReturnsTheState_AndExchangesItForTokens()
    {
        await using var system = Start(db, nats);
        var account = await system.RegisterAsync();
        var pkce = Pkce.New();

        var authorize = await OidcFlow.AuthorizeAsync(system.Client, pkce, state: "stato-12345");

        Assert.Equal(302, authorize.Code);
        Assert.StartsWith(OidcTestValues.RedirectUri + "?", authorize.Header("Location"), StringComparison.Ordinal);
        Assert.Equal("stato-12345", OidcFlow.LocationParameter(authorize, "state"));
        var code = OidcFlow.LocationParameter(authorize, "code");
        Assert.False(string.IsNullOrEmpty(code));

        var exchange = await OidcFlow.ExchangeAsync(system.Client.NewSession(), code!, pkce.Verifier);
        var tokens = OidcFlow.ParseTokens(exchange);

        Assert.Equal("Bearer", exchange.Json().GetProperty("token_type").GetString());
        Assert.InRange(exchange.Json().GetProperty("expires_in").GetInt32(), 599, 600);
        Assert.Equal("no-store", exchange.Header("Cache-Control"));
        Assert.False(string.IsNullOrEmpty(tokens.RefreshToken));
        Assert.Equal(account.Id.ToString("D"), tokens.AccessPayload.GetProperty("sub").GetString());
    }

    [Fact]
    public async Task AccessToken_IsASignedRs256Jwt_WithAtJwtType_TheTwoAudiencesAndNoEmail_AndIsNotEncrypted()
    {
        await using var system = Start(db, nats);
        var account = await system.RegisterAsync();

        var tokens = await OidcFlow.SignInAsync(system.Client, system.Client.NewSession());

        Assert.Equal(3, tokens.AccessToken.Split('.').Length);   // JWS: tre parti; un JWE ne avrebbe cinque (DEC-007)
        var header = tokens.AccessHeader;
        Assert.Equal("RS256", header.GetProperty("alg").GetString());
        Assert.Equal("at+jwt", header.GetProperty("typ").GetString());   // i servizi lo richiedono (DEC-020)
        Assert.False(string.IsNullOrEmpty(header.GetProperty("kid").GetString()));
        Assert.False(header.TryGetProperty("enc", out _));

        var payload = tokens.AccessPayload;
        Assert.Equal(OidcTestValues.Issuer, payload.GetProperty("iss").GetString());
        var id = Guid.ParseExact(payload.GetProperty("sub").GetString()!, "D");
        Assert.Equal(account.Id, id);
        Assert.Equal(account.DisplayName, payload.GetProperty("name").GetString());
        Assert.Equal(
            new[] { ApiAudiences.Activities, ApiAudiences.Ingestion, ApiAudiences.Analytics, ApiAudiences.TrainingPlan }.Order(StringComparer.Ordinal),
            Audiences(payload).Order(StringComparer.Ordinal));
        var lifetime = payload.GetProperty("exp").GetInt64() - payload.GetProperty("iat").GetInt64();
        Assert.InRange(lifetime, 1, 15 * 60);   // REQ-014
        Assert.False(payload.TryGetProperty("email", out _));
        Assert.DoesNotContain(account.Email, tokens.AccessPayload.GetRawText(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task IdToken_HasSubAndName_NoEmail_AndTheNonce()
    {
        await using var system = Start(db, nats);
        var account = await system.RegisterAsync();

        var tokens = await OidcFlow.SignInAsync(system.Client, system.Client.NewSession());

        var payload = tokens.IdPayload;
        Assert.Equal(account.Id.ToString("D"), payload.GetProperty("sub").GetString());
        Assert.Equal(account.DisplayName, payload.GetProperty("name").GetString());
        Assert.Equal("nonce-di-prova", payload.GetProperty("nonce").GetString());
        Assert.Equal(OidcTestValues.ClientId, Audiences(payload).Single());
        Assert.False(payload.TryGetProperty("email", out _));
        Assert.DoesNotContain(account.Email, payload.GetRawText(), StringComparison.OrdinalIgnoreCase);
        Assert.Equal("RS256", Tokens.Header(tokens.IdToken).GetProperty("alg").GetString());
    }

    [Fact]
    public async Task AccessTokenLifetime_ComesFromConfiguration()
    {
        await using var system = Start(db, nats, new() { ["Identity:Tokens:AccessTokenSeconds"] = "30" });
        await system.RegisterAsync();

        var pkce = Pkce.New();
        var authorize = await OidcFlow.AuthorizeAsync(system.Client, pkce);
        var exchange = await OidcFlow.ExchangeAsync(system.Client.NewSession(), OidcFlow.LocationParameter(authorize, "code")!, pkce.Verifier);

        Assert.InRange(exchange.Json().GetProperty("expires_in").GetInt32(), 29, 30);
        var tokens = OidcFlow.ParseTokens(exchange);
        Assert.InRange(tokens.AccessPayload.GetProperty("exp").GetInt64() - tokens.AccessPayload.GetProperty("iat").GetInt64(), 29, 30);
    }

    [Fact]
    public async Task OnlyTheGrantedScopes_BecomeAudiences()
    {
        await using var system = Start(db, nats);
        await system.RegisterAsync();
        var pkce = Pkce.New();

        var authorize = await OidcFlow.AuthorizeAsync(system.Client, pkce, scope: "openid ingestion");
        var tokens = OidcFlow.ParseTokens(await OidcFlow.ExchangeAsync(system.Client.NewSession(), OidcFlow.LocationParameter(authorize, "code")!, pkce.Verifier));

        Assert.Equal([ApiAudiences.Ingestion], Audiences(tokens.AccessPayload));
    }

    [Fact]
    public async Task TheAnalyticsScope_BecomesOnlyTheAnalyticsAudience()
    {
        await using var system = Start(db, nats);
        await system.RegisterAsync();
        var pkce = Pkce.New();

        var authorize = await OidcFlow.AuthorizeAsync(system.Client, pkce, scope: "openid analytics");
        var tokens = OidcFlow.ParseTokens(await OidcFlow.ExchangeAsync(system.Client.NewSession(), OidcFlow.LocationParameter(authorize, "code")!, pkce.Verifier));

        Assert.Equal([ApiAudiences.Analytics], Audiences(tokens.AccessPayload));
    }

    [Fact]
    public async Task TheTrainingPlanScope_BecomesOnlyTheTrainingPlanAudience()
    {
        await using var system = Start(db, nats);
        await system.RegisterAsync();
        var pkce = Pkce.New();

        var authorize = await OidcFlow.AuthorizeAsync(system.Client, pkce, scope: "openid training-plan");
        var tokens = OidcFlow.ParseTokens(await OidcFlow.ExchangeAsync(system.Client.NewSession(), OidcFlow.LocationParameter(authorize, "code")!, pkce.Verifier));

        Assert.Equal([ApiAudiences.TrainingPlan], Audiences(tokens.AccessPayload));
    }

    // ------------------------------------------------------------------------------------------ rifiuti

    [Fact]
    public async Task Authorize_WithoutPkce_IsRejected_AndNoCodeIsIssued()
    {
        await using var system = Start(db, nats);
        await system.RegisterAsync();

        var reply = await OidcFlow.AuthorizeAsync(system.Client, pkce: null);

        AssertAuthorizeRejected(reply, "invalid_request");
        Assert.Contains("code_challenge", reply.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Authorize_WithThePlainChallengeMethod_IsRejected()
    {
        await using var system = Start(db, nats);
        await system.RegisterAsync();
        var pkce = Pkce.New();

        var reply = await system.Client.GetAsync(OidcFlow.AuthorizeUrl(pkce, codeChallengeMethod: "plain"));

        AssertAuthorizeRejected(reply, "invalid_request");
    }

    [Theory]
    [InlineData(null)]        // code_challenge senza code_challenge_method: mai "plain" implicito
    [InlineData("")]
    [InlineData("s256")]      // maiuscole obbligatorie
    [InlineData("S512")]
    [InlineData("plain")]
    public async Task Authorize_WithAMissingOrUnknownChallengeMethod_IsRejected_WithoutCodeOrLocation(string? method)
    {
        await using var system = Start(db, nats);
        await system.RegisterAsync();

        var reply = await system.Client.GetAsync(OidcFlow.AuthorizeUrl(Pkce.New(), codeChallengeMethod: method));

        AssertAuthorizeRejected(reply, "invalid_request");
        Assert.DoesNotContain("code=", reply.Header("Location") ?? string.Empty, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Authorize_PkceIsEnforcedByTheServer_EvenForAClientWithoutThePkceRequirement()
    {
        await using var system = Start(db, nats);
        await system.RegisterAsync();
        var clientId = "test-no-pkce-" + Guid.NewGuid().ToString("N");
        using (var scope = system.Host.Services.CreateScope())
        {
            var applications = scope.ServiceProvider.GetRequiredService<OpenIddict.Abstractions.IOpenIddictApplicationManager>();
            var descriptor = new OpenIddict.Abstractions.OpenIddictApplicationDescriptor
            {
                ClientId = clientId,
                ClientSecret = OidcTestValues.ClientSecret,
                ClientType = OpenIddict.Abstractions.OpenIddictConstants.ClientTypes.Confidential,
                ConsentType = OpenIddict.Abstractions.OpenIddictConstants.ConsentTypes.Implicit,
            };
            descriptor.RedirectUris.Add(new Uri(OidcTestValues.RedirectUri));
            foreach (var permission in new[]
                     {
                         OpenIddict.Abstractions.OpenIddictConstants.Permissions.Endpoints.Authorization,
                         OpenIddict.Abstractions.OpenIddictConstants.Permissions.Endpoints.Token,
                         OpenIddict.Abstractions.OpenIddictConstants.Permissions.GrantTypes.AuthorizationCode,
                         OpenIddict.Abstractions.OpenIddictConstants.Permissions.ResponseTypes.Code,
                     })
            {
                descriptor.Permissions.Add(permission);
            }

            // Nessun requisito PKCE sul client (descriptor.Requirements vuoto): l'obbligo e' del solo server.
            await applications.CreateAsync(descriptor);
        }

        var withoutPkce = await system.Client.GetAsync(OidcFlow.AuthorizeUrl(null, clientId: clientId, scope: "openid"));
        var plain = await system.Client.GetAsync(OidcFlow.AuthorizeUrl(Pkce.New(), clientId: clientId, scope: "openid", codeChallengeMethod: "plain"));
        var valid = await system.Client.GetAsync(OidcFlow.AuthorizeUrl(Pkce.New(), clientId: clientId, scope: "openid"));

        AssertAuthorizeRejected(withoutPkce, "invalid_request");
        AssertAuthorizeRejected(plain, "invalid_request");
        Assert.Equal(302, valid.Code);   // con S256 il client funziona: il rifiuto sopra e' davvero del server
        Assert.NotNull(OidcFlow.LocationParameter(valid, "code"));
    }

    [Theory]
    [InlineData("https://evil.example/callback")]
    [InlineData("http://localhost:5173/api/bff/signin-oidc/extra")]
    [InlineData("http://localhost:5173/api/bff/signin-oidc?x=1")]
    [InlineData("http://localhost:5174/api/bff/signin-oidc")]
    [InlineData("HTTP://LOCALHOST:5173/API/BFF/SIGNIN-OIDC")]
    public async Task Authorize_WithARedirectUriThatIsNotRegistered_IsRejected_WithoutRedirectingAnywhere(string redirectUri)
    {
        await using var system = Start(db, nats);
        await system.RegisterAsync();

        var reply = await OidcFlow.AuthorizeAsync(system.Client, Pkce.New(), redirectUri: redirectUri);

        AssertAuthorizeRejected(reply, "invalid_request");
        Assert.Contains("redirect_uri", reply.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Authorize_WithAnUnknownClient_IsRejected()
    {
        await using var system = Start(db, nats);
        await system.RegisterAsync();

        var reply = await system.Client.GetAsync(OidcFlow.AuthorizeUrl(Pkce.New(), clientId: "unknown-client"));

        AssertAuthorizeRejected(reply, "invalid_request");
    }

    [Fact]
    public async Task Authorize_WithAnUnknownOrUnauthorizedScope_IsRejected()
    {
        await using var system = Start(db, nats);
        await system.RegisterAsync();

        foreach (var scope in new[] { "openid email", "openid admin", "openid profile activities strava" })
        {
            var reply = await OidcFlow.AuthorizeAsync(system.Client, Pkce.New(), scope: scope);

            AssertAuthorizeRejected(reply, "invalid_scope");
        }
    }

    [Fact]
    public async Task Authorize_WithAResponseTypeOtherThanCode_IsRejected()
    {
        await using var system = Start(db, nats);
        await system.RegisterAsync();
        var pkce = Pkce.New();
        var url = OidcFlow.AuthorizeUrl(pkce).Replace("response_type=code", "response_type=token", StringComparison.Ordinal);

        var reply = await system.Client.GetAsync(url);

        Assert.DoesNotContain("access_token", reply.Header("Location") ?? string.Empty, StringComparison.Ordinal);
        Assert.DoesNotContain("access_token", reply.Body, StringComparison.Ordinal);
        Assert.NotEqual(200, reply.Code);
    }

    [Fact]
    public async Task TokenEndpoint_WithAWrongVerifier_OrAnotherRedirectUri_RejectsTheCode()
    {
        await using var system = Start(db, nats);
        await system.RegisterAsync();
        var anonymous = system.Client.NewSession();

        var pkce = Pkce.New();
        var code = OidcFlow.LocationParameter(await OidcFlow.AuthorizeAsync(system.Client, pkce), "code")!;
        var wrongVerifier = await OidcFlow.ExchangeAsync(anonymous, code, Pkce.New().Verifier);
        Assert.Equal(400, wrongVerifier.Code);
        Assert.Equal("invalid_grant", wrongVerifier.Json().GetProperty("error").GetString());
        Assert.False(wrongVerifier.Json().TryGetProperty("access_token", out _));

        var pkce2 = Pkce.New();
        var code2 = OidcFlow.LocationParameter(await OidcFlow.AuthorizeAsync(system.Client, pkce2), "code")!;
        var otherRedirect = await OidcFlow.ExchangeAsync(anonymous, code2, pkce2.Verifier, redirectUri: OidcTestValues.SecondRedirectUri);
        Assert.Equal(400, otherRedirect.Code);
        Assert.Equal("invalid_grant", otherRedirect.Json().GetProperty("error").GetString());
    }

    [Fact]
    public async Task TokenEndpoint_WithAWrongOrMissingClientSecret_IsRejected_AndTheCodeIsNotConsumedInAWayThatLeaksTokens()
    {
        await using var system = Start(db, nats);
        await system.RegisterAsync();
        var anonymous = system.Client.NewSession();
        var pkce = Pkce.New();
        var code = OidcFlow.LocationParameter(await OidcFlow.AuthorizeAsync(system.Client, pkce), "code")!;

        var wrong = await OidcFlow.ExchangeAsync(anonymous, code, pkce.Verifier, clientSecret: "il-segreto-sbagliato-0123456789");
        var missing = await OidcFlow.TokenRequestAsync(anonymous, new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["redirect_uri"] = OidcTestValues.RedirectUri,
            ["client_id"] = OidcTestValues.ClientId,
            ["code_verifier"] = pkce.Verifier,
        });

        Assert.Equal(401, wrong.Code);
        Assert.Equal("invalid_client", wrong.Json().GetProperty("error").GetString());
        Assert.Equal(401, missing.Code);
        Assert.False(wrong.Json().TryGetProperty("access_token", out _));
        Assert.False(missing.Json().TryGetProperty("access_token", out _));
        Assert.DoesNotContain(OidcTestValues.ClientSecret, wrong.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TokenEndpoint_AnAuthorizationCodeCannotBeUsedTwice_AndTheSecondUseRevokesWhatTheFirstIssued()
    {
        await using var system = Start(db, nats);
        var account = await system.RegisterAsync();
        var anonymous = system.Client.NewSession();
        var pkce = Pkce.New();
        var code = OidcFlow.LocationParameter(await OidcFlow.AuthorizeAsync(system.Client, pkce), "code")!;
        var first = OidcFlow.ParseTokens(await OidcFlow.ExchangeAsync(anonymous, code, pkce.Verifier));

        var second = await OidcFlow.ExchangeAsync(anonymous, code, pkce.Verifier);

        Assert.Equal(400, second.Code);
        Assert.Equal("invalid_grant", second.Json().GetProperty("error").GetString());
        Assert.Equal(400, (await OidcFlow.RefreshAsync(anonymous, first.RefreshToken)).Code);   // la catena e' revocata
        Assert.All(await OidcDb.TokenStatusesAsync(system.AdminConnectionString, account.Id, "refresh_token"), status => Assert.Equal("revoked", status));
    }

    [Fact]
    public async Task TokenEndpoint_OtherGrantTypes_AreNotSupported()
    {
        await using var system = Start(db, nats);

        foreach (var grant in new[] { "password", "implicit", "urn:ietf:params:oauth:grant-type:device_code" })
        {
            var reply = await OidcFlow.TokenRequestAsync(system.Client.NewSession(), new Dictionary<string, string>
            {
                ["grant_type"] = grant,
                ["client_id"] = OidcTestValues.ClientId,
                ["client_secret"] = OidcTestValues.ClientSecret,
                ["username"] = "a@example.test",
                ["password"] = "x",
            });

            Assert.Equal(400, reply.Code);
            Assert.Contains(reply.Json().GetProperty("error").GetString(), new[] { "unsupported_grant_type", "invalid_request" });
            Assert.False(reply.Json().TryGetProperty("access_token", out _));
        }
    }

    [Fact]
    public async Task TokenEndpoint_ClientCredentials_IsEnabledOnTheServer_ButNotAllowedForTheGatewayClient()
    {
        await using var system = Start(db, nats);

        var reply = await OidcFlow.TokenRequestAsync(system.Client.NewSession(), new Dictionary<string, string>
        {
            ["grant_type"] = "client_credentials",
            ["client_id"] = OidcTestValues.ClientId,
            ["client_secret"] = OidcTestValues.ClientSecret,
        });

        Assert.Equal(400, reply.Code);
        Assert.Equal("unauthorized_client", reply.Json().GetProperty("error").GetString());
        Assert.False(reply.Json().TryGetProperty("access_token", out _));
    }

    // ------------------------------------------------------------------------------------------ discovery e chiavi

    [Fact]
    public async Task Discovery_PublishesTheConfiguredIssuer_TheCodeRefreshAndClientCredentialsFlows_AndS256()
    {
        await using var system = Start(db, nats);

        var reply = await system.Client.GetAsync("/.well-known/openid-configuration");

        Assert.Equal(200, reply.Code);
        var document = reply.Json();
        Assert.Equal(OidcTestValues.Issuer, document.GetProperty("issuer").GetString());
        Assert.Equal(
            ["authorization_code", "client_credentials", "refresh_token"],
            Strings(document, "grant_types_supported").Order(StringComparer.Ordinal));
        Assert.Equal(["code"], Strings(document, "response_types_supported"));
        Assert.Equal(["S256"], Strings(document, "code_challenge_methods_supported"));
        Assert.Equal(["RS256"], Strings(document, "id_token_signing_alg_values_supported"));
        // Indirizzi PUBBLICI (issuer con il suo percorso), non quelli visti dietro il gateway.
        Assert.Equal(OidcTestValues.Issuer + "/.well-known/jwks", document.GetProperty("jwks_uri").GetString());
        Assert.Equal(OidcTestValues.Issuer + "/connect/authorize", document.GetProperty("authorization_endpoint").GetString());
        Assert.Equal(OidcTestValues.Issuer + "/connect/token", document.GetProperty("token_endpoint").GetString());
        Assert.Equal(OidcTestValues.Issuer + "/connect/revocation", document.GetProperty("revocation_endpoint").GetString());
        Assert.Equal(OidcTestValues.Issuer + "/connect/logout", document.GetProperty("end_session_endpoint").GetString());
    }

    [Fact]
    public async Task Jwks_PublishesOnlyThePublicKeys_AndTheSigningKeyIdMatchesTheTokenHeader()
    {
        await using var system = Start(db, nats);
        await system.RegisterAsync();
        var tokens = await OidcFlow.SignInAsync(system.Client, system.Client.NewSession());

        var reply = await system.Client.GetAsync("/.well-known/jwks");

        Assert.Equal(200, reply.Code);
        var keys = reply.Json().GetProperty("keys").EnumerateArray().ToList();
        Assert.NotEmpty(keys);
        foreach (var key in keys)
        {
            Assert.Equal("RSA", key.GetProperty("kty").GetString());
            foreach (var secret in new[] { "d", "p", "q", "dp", "dq", "qi" })
            {
                Assert.False(key.TryGetProperty(secret, out _), $"JWKS: parametro privato '{secret}' pubblicato.");
            }
        }

        var kid = tokens.AccessHeader.GetProperty("kid").GetString();
        var signing = keys.Single(k => k.GetProperty("kid").GetString() == kid);
        Assert.Equal("RS256", signing.GetProperty("alg").GetString());
        Assert.Equal("sig", signing.GetProperty("use").GetString());
        Assert.True(Base64UrlTextEncoder.Decode(signing.GetProperty("n").GetString()!).Length * 8 >= 2048);
    }

    // ------------------------------------------------------------------------------------------ OpenIddict non alterato dai middleware degli account

    [Fact]
    public async Task ConnectAndWellKnownResponses_AreNotRewrittenByTheAccountProblemHandling()
    {
        await using var system = Start(db, nats);
        var anonymous = system.Client.NewSession();

        // Corpo JSON al posto del form: lo rifiuta OpenIddict con il suo formato (RFC 6749), non `malformed-request`.
        var token = await anonymous.RawAsync(HttpMethod.Post, "/connect/token", "{\"grant_type\":\"refresh_token\"}", "application/json");
        var authorize = await anonymous.RawAsync(HttpMethod.Post, "/connect/authorize", "{\"x\":1}", "application/json");
        var revoke = await anonymous.RawAsync(HttpMethod.Post, "/connect/revocation", "not a form", "text/plain");

        foreach (var reply in new[] { token, authorize, revoke })
        {
            Assert.Equal(400, reply.Code);
            Assert.DoesNotContain("malformed-request", reply.Body, StringComparison.Ordinal);
            Assert.Contains("invalid_request", reply.Body, StringComparison.Ordinal);   // JSON per il token, testo semplice per authorize
            Assert.DoesNotContain("problem+json", reply.Header("Content-Type") ?? string.Empty, StringComparison.Ordinal);
        }

        // Redirect di OpenIddict (codice verso l'URI registrato) e documenti noti: intatti.
        await system.RegisterAsync();
        var redirect = await OidcFlow.AuthorizeAsync(system.Client, Pkce.New());
        Assert.Equal(302, redirect.Code);
        Assert.StartsWith(OidcTestValues.RedirectUri + "?", redirect.Header("Location"), StringComparison.Ordinal);
        Assert.NotNull(OidcFlow.LocationParameter(redirect, "code"));
        Assert.Equal("application/json", (await system.Client.GetAsync("/.well-known/openid-configuration")).Header("Content-Type")?.Split(';')[0]);
        Assert.Equal("application/json", (await system.Client.GetAsync("/.well-known/jwks")).Header("Content-Type")?.Split(';')[0]);

        // Gli endpoint degli account mantengono invece i loro ProblemDetails.
        var account = await anonymous.RawAsync(HttpMethod.Post, "/account/register", "{non json", "application/json");
        Assert.Equal("urn:metrica:problem:malformed-request", account.ProblemType);
    }

    [Fact]
    public async Task BadHttpRequests_UnderConnect_AreLeftToKestrel_WhileUnderAccountTheyAreMalformedRequest()
    {
        await using var host = IdentityHost.Development(
            db, nats, configureServices: services => services.AddTransient<Microsoft.AspNetCore.Hosting.IStartupFilter, BadRequestStartupFilter>());
        var client = new AccountClient(host.Start());

        // Sotto /account: 400 malformed-request (eccezione e stati 413/415 senza corpo).
        var account = await client.GetAsync("/account/__test/bad");
        Assert.Equal(400, account.Code);
        Assert.Equal("urn:metrica:problem:malformed-request", account.ProblemType);
        Assert.Equal("urn:metrica:problem:malformed-request", (await client.GetAsync("/account/__test/413")).ProblemType);

        // Sotto /connect: nessuna riscrittura in ProblemDetails (l'eccezione resta a chi sta piu' in alto: Kestrel in esecuzione
        // vera, la pagina di errore di sviluppo nei test).
        var status = await client.GetAsync("/connect/__test/413");
        Assert.Equal(413, status.Code);
        Assert.Equal(string.Empty, status.Body);
        var connect = await client.GetAsync("/connect/__test/bad");
        Assert.DoesNotContain("malformed-request", connect.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("internal-error", connect.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheRealTokenRevocation_ReplacesTheNoOpOne()
    {
        await using var system = Start(db, nats);

        using var scope = system.Host.Services.CreateScope();
        var revocation = scope.ServiceProvider.GetRequiredService<ITokenRevocation>();

        Assert.Equal("OpenIddictTokenRevocation", revocation.GetType().Name);
        Assert.Single(scope.ServiceProvider.GetServices<ITokenRevocation>());
    }

    // ------------------------------------------------------------------------------------------ uscita

    [Fact]
    public async Task Logout_ClearsTheIdentitySession_AndRedirectsOnlyToARegisteredUri()
    {
        await using var system = Start(db, nats);
        await system.RegisterAsync();
        var tokens = await OidcFlow.SignInAsync(system.Client, system.Client.NewSession());

        var evil = await system.Client.NewSession().GetAsync(LogoutUrl(tokens.IdToken, "https://evil.example/"));
        Assert.Null(evil.Header("Location"));

        var reply = await system.Client.GetAsync(LogoutUrl(tokens.IdToken, OidcTestValues.PostLogoutUri));

        Assert.Equal(302, reply.Code);
        Assert.StartsWith(OidcTestValues.PostLogoutUri, reply.Header("Location"), StringComparison.Ordinal);
        Assert.Equal("abc", OidcFlow.LocationParameter(reply, "state"));
        Assert.Contains(reply.SetCookies, c => c.StartsWith("metrica.identity=;", StringComparison.Ordinal));
        Assert.Equal(401, (await system.Client.GetAsync("/account/me")).Code);
    }

    /// <summary>
    /// OpenIddict risponde a una richiesta di autorizzazione errata con un 400 locale (testo semplice con <c>error:</c>), mai
    /// con un redirect verso un indirizzo preso dalla richiesta: nessun codice, nessuna Location.
    /// </summary>
    private static void AssertAuthorizeRejected(Reply reply, string error)
    {
        Assert.Equal(400, reply.Code);
        Assert.Null(reply.Header("Location"));
        Assert.Contains("error:" + error, reply.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("code=", reply.Body, StringComparison.Ordinal);
    }

    private static string LogoutUrl(string idToken, string postLogoutRedirectUri) =>
        QueryHelpers.AddQueryString(
            "/connect/logout",
            new Dictionary<string, string?>
            {
                ["id_token_hint"] = idToken,
                ["post_logout_redirect_uri"] = postLogoutRedirectUri,
                ["state"] = "abc",
            });

    private static List<string> Audiences(JsonElement payload) =>
        payload.GetProperty("aud").ValueKind == JsonValueKind.Array
            ? [.. payload.GetProperty("aud").EnumerateArray().Select(a => a.GetString()!)]
            : [payload.GetProperty("aud").GetString()!];

    private static List<string> Strings(JsonElement document, string property) =>
        [.. document.GetProperty(property).EnumerateArray().Select(a => a.GetString()!)];
}
