using System.Globalization;
using Metrica.Contracts;
using Metrica.TestInfrastructure;

namespace Metrica.Identity.Tests;

/// <summary>
/// Canale interno di identity (strava-sync T03; REQ-001, REQ-003, REQ-004, REQ-005, REQ-026; AC-007, AC-008; DEC-001, DEC-002,
/// DEC-004, DEC-019): <c>client_credentials</c> per il solo client <c>metrica-ingestion</c>, schema <c>ServiceCaller</c> che
/// respinge utenti, anonimi e token sbagliati, e gli endpoint <c>/internal/strava/*</c>. PostgreSQL vero e finto Strava.
/// </summary>
[Collection(InfrastructureCollection.Name)]
[Trait("Category", "Internal")]
public sealed class InternalEndpointTests(TimescaleFixture db, NatsFixture nats)
{
    // ------------------------------------------------------------------------------------------ autenticazione

    [Theory]
    [InlineData("POST", "/internal/strava/tokens")]
    [InlineData("GET", "/internal/strava/athletes/42")]
    [InlineData("POST", "/internal/strava/deauthorized")]
    public async Task WithoutCredentials_EveryInternalEndpointAnswers401_EvenWithAUserSessionCookie(string method, string path)
    {
        await using var system = await InternalSystem.StartAsync(db, nats);
        var (_, browser, _) = await system.Strava.SignInAsync();
        var body = method == "POST" ? "{\"userId\":\"" + Guid.NewGuid() + "\",\"athleteId\":42}" : null;

        var anonymous = await system.Http.RawAsync(new HttpMethod(method), path, body, "application/json");
        var withCookie = await system.Http.RawAsync(
            new HttpMethod(method), path, body, "application/json", ("Cookie", AccountClient.CookieName + "=" + browser.CookieValue(AccountClient.CookieName)));

        foreach (var reply in new[] { anonymous, withCookie })
        {
            Assert.Equal(401, reply.Code);
            Assert.StartsWith("Bearer", reply.Header("WWW-Authenticate"), StringComparison.Ordinal);
            Assert.Equal("no-store", reply.Header("Cache-Control"));
            Assert.Null(reply.Header("Location"));   // mai un reindirizzamento alla pagina di accesso
            Assert.Empty(reply.SetCookies);
        }
    }

    [Fact]
    public async Task ABearerTokenThatIsNotAJwt_OrAMalformedHeader_IsRejected()
    {
        await using var system = await InternalSystem.StartAsync(db, nats);

        foreach (var header in new[] { "Bearer", "Bearer non-e-un-jwt", "Basic dXNlcjpwYXNz", "bearer " + new string('a', 5000) })
        {
            var reply = await system.Http.PostAsync("/internal/strava/tokens", new { userId = Guid.NewGuid() }, ("Authorization", header));

            Assert.Equal(401, reply.Code);
        }
    }

    [Fact]
    public async Task UserTokens_AreRejected_WhateverTheirAudience()
    {
        await using var system = await InternalSystem.StartAsync(db, nats);
        var session = system.Http;
        var account = await system.Strava.Accounts.RegisterAsync(session);
        var real = await OidcFlowSignInAsync(system, session);   // access token vero del client del gateway (activities, ingestion, analytics e training-plan)
        var userId = account.Id;

        var tokens = new List<(string Name, string Token)>
        {
            ("utente vero emesso da identity", real),
            ("utente, audience metrica-identity", system.Issuer.Create(userId, InternalSystem.InternalAudience)),
            ("utente, audience metrica-ingestion", system.Issuer.Create(userId, ApiAudiences.Ingestion)),
            ("utente, audience metrica-activities", system.Issuer.Create(userId, ApiAudiences.Activities)),
            ("utente, audience metrica-analytics", system.Issuer.Create(userId, ApiAudiences.Analytics)),
            ("utente, audience metrica-training-plan", system.Issuer.Create(userId, ApiAudiences.TrainingPlan)),
            ("client giusto ma sub di un utente", system.Issuer.CreateService(InternalSystem.IngestionClientId, InternalSystem.InternalAudience, subject: userId.ToString())),
            ("client e audience giusti ma senza lo scope interno", system.Issuer.CreateService(InternalSystem.IngestionClientId, InternalSystem.InternalAudience, scope: "openid")),
        };

        foreach (var (name, token) in tokens)
        {
            Assert.True((await system.TokensAsync(userId, token)).Code == 401, $"{name}: atteso 401 su tokens");
            Assert.True((await system.AthleteAsync(42, token)).Code == 401, $"{name}: atteso 401 su athletes");
            Assert.True((await system.DeauthorizedAsync(42, token)).Code == 401, $"{name}: atteso 401 su deauthorized");
        }
    }

    [Theory]
    [InlineData(TokenDefect.Expired)]
    [InlineData(TokenDefect.NotYetValid)]
    [InlineData(TokenDefect.MissingExpiration)]
    [InlineData(TokenDefect.WrongIssuer)]
    [InlineData(TokenDefect.WrongAudience)]
    [InlineData(TokenDefect.SignedByOtherKey)]
    [InlineData(TokenDefect.ForgedKeyId)]
    [InlineData(TokenDefect.WrongAlgorithm)]
    [InlineData(TokenDefect.AlgNone)]
    [InlineData(TokenDefect.HmacWithPublicKey)]
    [InlineData(TokenDefect.TamperedPayload)]
    [InlineData(TokenDefect.WrongType)]
    [InlineData(TokenDefect.MissingType)]
    public async Task AServiceTokenWithADefect_IsRejected_WhileTheSameTokenWithoutTheDefectIsAccepted(TokenDefect defect)
    {
        await using var system = await InternalSystem.StartAsync(db, nats);
        var good = system.Issuer.CreateService(InternalSystem.IngestionClientId, InternalSystem.InternalAudience);
        var bad = system.Issuer.CreateService(InternalSystem.IngestionClientId, InternalSystem.InternalAudience, defect: defect);

        // Controllo di non vacuita': il token senza difetto passa l'autenticazione (atleta sconosciuto = 404, non 401).
        Assert.Equal(404, (await system.AthleteAsync(424242, good)).Code);
        var rejected = await system.AthleteAsync(424242, bad);

        Assert.Equal(401, rejected.Code);
        Assert.DoesNotContain(bad, rejected.Body, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("metrica-gateway", "metrica-identity")]     // il client del gateway
    [InlineData("altro-client", "metrica-identity")]
    [InlineData("metrica-ingestion", "metrica-ingestion")]  // audience di un'altra API
    [InlineData("metrica-ingestion", "metrica-activities")]
    [InlineData("metrica-ingestion", "metrica-altra-audience")]
    public async Task AServiceTokenForAnotherClientOrAudience_IsRejected(string clientId, string audience)
    {
        await using var system = await InternalSystem.StartAsync(db, nats);

        var reply = await system.AthleteAsync(424242, system.Issuer.CreateService(clientId, audience));

        Assert.Equal(401, reply.Code);
    }

    [Fact]
    public async Task ATokenWithoutTheClientIdClaim_IsRejected()
    {
        await using var system = await InternalSystem.StartAsync(db, nats);

        // `sub` non utente ma nessun `client_id`: un token utente con sub alterato non puo' valere per il canale interno.
        var token = system.Issuer.Create(Guid.NewGuid(), InternalSystem.InternalAudience, defect: TokenDefect.NonUuidSubject);

        Assert.Equal(401, (await system.AthleteAsync(424242, token)).Code);
    }

    [Fact]
    public async Task WithoutTheIngestionSecretConfigured_TheClientDoesNotExist_AndTheInternalEndpointsStillAnswer401()
    {
        await using var system = await InternalSystem.StartAsync(db, nats, ingestionClient: false);

        var request = await system.RequestTokenAsync();
        var valid = await system.AthleteAsync(424242, system.Issuer.CreateService(InternalSystem.IngestionClientId, InternalSystem.InternalAudience));
        var anonymous = await system.AthleteAsync(424242, null);

        Assert.Equal(401, request.Code);
        Assert.Equal("invalid_client", request.Json().GetProperty("error").GetString());
        Assert.Equal(0, await ClientRowsAsync(system, InternalSystem.IngestionClientId));
        // Anche un token firmato bene (chi avesse la chiave) non apre nulla senza il client configurato: l'host risponde 401.
        Assert.Equal(401, valid.Code);
        Assert.Equal(401, anonymous.Code);
    }

    // ------------------------------------------------------------------------------------------ client_credentials

    [Fact]
    public async Task TheIngestionClient_GetsAServiceAccessTokenWithTheInternalScopeAndAudience_AndNothingElse()
    {
        await using var system = await InternalSystem.StartAsync(db, nats);

        var reply = await system.RequestTokenAsync();

        Assert.Equal(200, reply.Code);
        var json = reply.Json();
        Assert.Equal("Bearer", json.GetProperty("token_type").GetString(), ignoreCase: true);
        Assert.False(json.TryGetProperty("refresh_token", out _));
        Assert.False(json.TryGetProperty("id_token", out _));
        Assert.InRange(json.GetProperty("expires_in").GetInt32(), 590, 600);   // Identity:Tokens:AccessTokenSeconds predefinito (600), meno il tempo trascorso

        var token = json.GetProperty("access_token").GetString()!;
        var header = Tokens.Header(token);
        var payload = Tokens.Payload(token);
        Assert.Equal("at+jwt", header.GetProperty("typ").GetString());
        Assert.Equal("RS256", header.GetProperty("alg").GetString());
        Assert.Equal(OidcTestValues.Issuer, payload.GetProperty("iss").GetString());
        Assert.Equal(InternalSystem.InternalAudience, Audiences(payload).Single());
        Assert.Equal(InternalSystem.IngestionClientId, payload.GetProperty("client_id").GetString());
        Assert.Equal(InternalSystem.InternalScope, payload.GetProperty("scope").GetString());
        Assert.False(Guid.TryParse(payload.GetProperty("sub").GetString(), out _), "il sub di un client non e' un id utente");
        Assert.False(payload.TryGetProperty("name", out _));
        Assert.False(payload.TryGetProperty("email", out _));
        Assert.DoesNotContain(InternalSystem.IngestionSecret, token, StringComparison.Ordinal);
        Assert.Equal("no-store", reply.Header("Cache-Control"));
    }

    [Fact]
    public async Task TheIngestionClient_CannotAskForOtherScopes_OtherGrants_OrTheAuthorizationEndpoint()
    {
        await using var system = await InternalSystem.StartAsync(db, nats);

        foreach (var scope in new[] { "activities", "ingestion", "analytics", "training-plan", "offline_access", "openid", "identity-internal activities", "inventato" })
        {
            var reply = await system.RequestTokenAsync(scope: scope);

            Assert.Equal(400, reply.Code);
            Assert.Contains(reply.Json().GetProperty("error").GetString(), new[] { "invalid_scope", "invalid_request" });
            Assert.False(reply.Json().TryGetProperty("access_token", out _));
        }

        foreach (var grant in new[] { "authorization_code", "refresh_token" })
        {
            var reply = await system.RequestTokenAsync(grantType: grant);

            Assert.Equal(400, reply.Code);
            Assert.False(reply.Json().TryGetProperty("access_token", out _));
        }

        var password = await system.RequestTokenAsync(grantType: "password");
        Assert.Equal(400, password.Code);
        Assert.False(password.Json().TryGetProperty("access_token", out _));

        // L'endpoint di autorizzazione non e' per questo client: nessun codice, nessun reindirizzamento.
        var authorize = await system.Http.GetAsync(OidcFlow.AuthorizeUrl(Pkce.New(), clientId: InternalSystem.IngestionClientId));
        Assert.Equal(400, authorize.Code);
        Assert.Null(authorize.Header("Location"));
    }

    [Fact]
    public async Task TheIngestionClient_WithAWrongOrMissingSecret_IsRejected()
    {
        await using var system = await InternalSystem.StartAsync(db, nats);

        var wrong = await system.RequestTokenAsync(secret: "il-segreto-sbagliato-0123456789-abc");
        var missing = await system.RequestTokenAsync(secret: null);

        Assert.Equal(401, wrong.Code);
        Assert.Equal("invalid_client", wrong.Json().GetProperty("error").GetString());
        foreach (var reply in new[] { wrong, missing })
        {
            Assert.Contains(reply.Code, new[] { 400, 401 });
            Assert.False(reply.Json().TryGetProperty("access_token", out _));
            Assert.DoesNotContain(InternalSystem.IngestionSecret, reply.Body, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task TheGatewayClient_CannotObtainTheInternalScope_NorUseClientCredentials()
    {
        await using var system = await InternalSystem.StartAsync(db, nats);

        // client_credentials: il grant non e' permesso al client del gateway (con o senza scope).
        foreach (var scope in new[] { InternalSystem.InternalScope, null, "activities" })
        {
            var reply = await system.RequestTokenAsync(OidcTestValues.ClientId, OidcTestValues.ClientSecret, scope);

            Assert.Equal(400, reply.Code);
            Assert.Equal("unauthorized_client", reply.Json().GetProperty("error").GetString());
            Assert.False(reply.Json().TryGetProperty("access_token", out _));
        }

        // Flusso utente: lo scope interno non e' tra i suoi permessi (e non e' mai un'audience dei suoi token).
        var session = system.Http;
        await system.Strava.Accounts.RegisterAsync(session);
        var authorize = await OidcFlow.AuthorizeAsync(session, Pkce.New(), scope: "openid identity-internal");
        Assert.Equal(400, authorize.Code);
        Assert.Contains("error:invalid_request", authorize.Body, StringComparison.Ordinal);   // scope registrato ma non permesso al client
        Assert.DoesNotContain("code=", authorize.Body, StringComparison.Ordinal);

        var token = await OidcFlowSignInAsync(system, session);
        Assert.DoesNotContain(InternalSystem.InternalAudience, Audiences(Tokens.Payload(token)));
        Assert.DoesNotContain(InternalSystem.InternalScope, Tokens.Payload(token).GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheClientRegistration_HasOnlyTheMinimalPermissions_AndKeepsTheSecretHashed()
    {
        await using var system = await InternalSystem.StartAsync(db, nats);

        await using var connection = new Npgsql.NpgsqlConnection(system.AdminConnectionString);
        await connection.OpenAsync();
        await using var command = new Npgsql.NpgsqlCommand(
            "SELECT client_type, consent_type, permissions, requirements, redirect_uris, client_secret FROM identity.oidc_applications WHERE client_id = 'metrica-ingestion'",
            connection);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());

        Assert.Equal("confidential", reader.GetString(0));
        Assert.Equal(
            ["ept:token", "gt:client_credentials", "scp:identity-internal"],
            JsonSerializer(reader.GetString(2)).Order(StringComparer.Ordinal));
        Assert.True(reader.IsDBNull(4) || !reader.GetString(4).Contains("http", StringComparison.Ordinal));
        Assert.DoesNotContain(InternalSystem.IngestionSecret, reader.GetString(5), StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheIngestionClient_IsRemovedAtStartup_WhenItsSecretIsNoLongerConfigured()
    {
        await using var database = await TemporaryDatabase.CreateAsync(db);
        var secrets = new Dictionary<string, string?> { [InternalSystem.SecretKey] = InternalSystem.IngestionSecret };
        await using (var first = new IdentityHost("Development", database.ServiceConnectionString, nats.Url, secrets))
        {
            first.Start();
        }

        Assert.Equal(1, await ClientRowsAsync(database.AdminConnectionString, InternalSystem.IngestionClientId));

        // Il file di Development porta un segreto dev_only_*: per toglierlo lo si svuota esplicitamente.
        await using (var second = new IdentityHost(
                         "Development", database.ServiceConnectionString, nats.Url, new Dictionary<string, string?> { [InternalSystem.SecretKey] = string.Empty }))
        {
            second.Start();
        }

        Assert.Equal(0, await ClientRowsAsync(database.AdminConnectionString, InternalSystem.IngestionClientId));
        Assert.Equal(1, await ClientRowsAsync(database.AdminConnectionString, "metrica-gateway"));
    }

    [Fact]
    public async Task ASecretRotation_ReplacesTheHash_SoTheOldSecretStopsWorking()
    {
        await using var database = await TemporaryDatabase.CreateAsync(db);
        const string rotated = "test-only-ingestion-secret-ROTATED-0123456789";
        await using (var first = new IdentityHost("Development", database.ServiceConnectionString, nats.Url, new Dictionary<string, string?> { [InternalSystem.SecretKey] = InternalSystem.IngestionSecret }))
        {
            first.Start();
        }

        await using var second = new IdentityHost("Development", database.ServiceConnectionString, nats.Url, new Dictionary<string, string?> { [InternalSystem.SecretKey] = rotated });
        var client = new AccountClient(second.Start());

        var old = await OidcFlow.TokenRequestAsync(client, Form(InternalSystem.IngestionSecret));
        var current = await OidcFlow.TokenRequestAsync(client, Form(rotated));

        Assert.Equal(401, old.Code);
        Assert.Equal(200, current.Code);

        static Dictionary<string, string> Form(string secret) => new()
        {
            ["grant_type"] = "client_credentials",
            ["client_id"] = InternalSystem.IngestionClientId,
            ["client_secret"] = secret,
            ["scope"] = InternalSystem.InternalScope,
        };
    }

    [Fact]
    public async Task ClientCredentialsRequests_AreRateLimitedPerClient_AndFailedAttemptsCount()
    {
        await using var system = await InternalSystem.StartAsync(
            db, nats, settings: new Dictionary<string, string?> { ["Identity:RateLimit:TokenPermitPerMinute"] = "2" });

        // Due tentativi con il segreto sbagliato esauriscono il tetto: il terzo, anche con il segreto giusto, e' limitato.
        Assert.Equal(401, (await system.RequestTokenAsync(secret: "il-segreto-sbagliato-0123456789-abc")).Code);
        Assert.Equal(401, (await system.RequestTokenAsync(secret: "il-segreto-sbagliato-0123456789-abc")).Code);
        var limited = await system.RequestTokenAsync();

        Assert.Equal(429, limited.Code);
        Assert.NotNull(limited.Header("Retry-After"));
        Assert.Equal("urn:metrica:problem:rate-limited", limited.ProblemType);
        Assert.False(limited.Body.Contains("access_token", StringComparison.Ordinal));

        // Un altro client ha il proprio contatore: il suo rifiuto e' quello del server OIDC, non un 429.
        var gateway = await system.RequestTokenAsync(OidcTestValues.ClientId, OidcTestValues.ClientSecret, scope: null);
        Assert.Equal(400, gateway.Code);
        Assert.Equal("unauthorized_client", gateway.Json().GetProperty("error").GetString());
    }

    [Fact]
    public async Task TheGatewayFlows_AreNotAffectedByTheClientCredentialsLimit()
    {
        await using var system = await InternalSystem.StartAsync(
            db, nats, settings: new Dictionary<string, string?> { ["Identity:RateLimit:TokenPermitPerMinute"] = "1" });
        var session = system.Http;
        await system.Strava.Accounts.RegisterAsync(session);

        // Piu di un accesso e un rinnovo del gateway nello stesso minuto: nessuno e' limitato dal tetto di client_credentials.
        for (var i = 0; i < 3; i++)
        {
            Assert.NotEmpty(await OidcFlowSignInAsync(system, session));
        }
    }

    // ------------------------------------------------------------------------------------------ POST /internal/strava/tokens

    [Fact]
    public async Task Tokens_ForALinkedUser_ReturnsTheAccessTokenAndTheAthlete_WithoutCallingStrava()
    {
        var athlete = TestStravaServer.NewAthlete();
        await using var system = await InternalSystem.StartAsync(db, nats, athlete);
        var (userId, _, _) = await system.Strava.SignInAsync();
        var token = await system.ServiceTokenAsync();

        var reply = await system.TokensAsync(userId, token);

        Assert.Equal(200, reply.Code);
        Assert.StartsWith("application/json", reply.Header("Content-Type"), StringComparison.Ordinal);
        Assert.Equal("no-store", reply.Header("Cache-Control"));
        Assert.Equal(["accessToken", "athleteId", "expiresAt", "scope"], reply.PropertyNames());
        var json = reply.Json();
        Assert.Equal(athlete.AccessToken, json.GetProperty("accessToken").GetString());
        Assert.Equal(athlete.AthleteId, json.GetProperty("athleteId").GetInt64());
        Assert.Equal("read,activity:read_all", json.GetProperty("scope").GetString());
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(athlete.ExpiresAt), json.GetProperty("expiresAt").GetDateTimeOffset());
        Assert.Equal(0, system.Strava.Strava.RefreshRequestCount);
    }

    [Fact]
    public async Task Tokens_ForAnExpiringToken_RefreshesItAtStrava_AndReturnsTheNewOne()
    {
        var athlete = TestStravaServer.NewAthlete();
        await using var system = await InternalSystem.StartAsync(db, nats, athlete);
        var (userId, _, _) = await system.Strava.SignInAsync();
        await system.SetExpiryAsync(userId, TimeSpan.FromSeconds(30));
        var token = await system.ServiceTokenAsync();

        var reply = await system.TokensAsync(userId, token);

        Assert.Equal(200, reply.Code);
        var grant = Assert.Single(system.Strava.Strava.RefreshGrants);
        Assert.Equal(grant.AccessToken, reply.Json().GetProperty("accessToken").GetString());
        Assert.NotEqual(athlete.AccessToken, grant.AccessToken);
        Assert.Equal(athlete.AthleteId, reply.Json().GetProperty("athleteId").GetInt64());
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(grant.ExpiresAt), reply.Json().GetProperty("expiresAt").GetDateTimeOffset());
        Assert.Equal(1, system.Strava.Strava.RefreshRequestCount);

        // La seconda richiesta usa il token salvato: nessun altro rinnovo.
        var again = await system.TokensAsync(userId, token);
        Assert.Equal(grant.AccessToken, again.Json().GetProperty("accessToken").GetString());
        Assert.Equal(1, system.Strava.Strava.RefreshRequestCount);
    }

    [Fact]
    public async Task Tokens_ForAUserWithoutStrava_OrAnUnknownUser_Answers404NotLinked_Identically()
    {
        await using var system = await InternalSystem.StartAsync(db, nats);
        var account = await system.Strava.Accounts.RegisterAsync();
        var token = await system.ServiceTokenAsync();

        var withoutStrava = await system.TokensAsync(account.Id, token);
        var unknown = await system.TokensAsync(Guid.NewGuid(), token);

        foreach (var reply in new[] { withoutStrava, unknown })
        {
            Assert.Equal(404, reply.Code);
            Assert.Equal(InternalReplies.Problem("not-linked"), reply.ProblemType);
            Assert.Equal("no-store", reply.Header("Cache-Control"));
            Assert.DoesNotContain(account.Id.ToString(), reply.Body, StringComparison.OrdinalIgnoreCase);
        }

        Assert.Equal(withoutStrava.Body, unknown.Body);   // nessuna distinzione tra utente senza Strava e utente inesistente
        Assert.Equal(0, system.Strava.Strava.RefreshRequestCount);
    }

    [Fact]
    public async Task Tokens_AfterADefinitiveRefusalAtStrava_Answers409ReauthRequired_AndDoesNotRetry()
    {
        await using var system = await InternalSystem.StartAsync(db, nats);
        var (userId, _, _) = await system.Strava.SignInAsync();
        await system.SetExpiryAsync(userId, TimeSpan.FromSeconds(10));
        system.Strava.Strava.RefreshBehavior = StravaRefreshBehavior.BadRequest;
        var token = await system.ServiceTokenAsync();

        var first = await system.TokensAsync(userId, token);
        system.Strava.Strava.RefreshBehavior = StravaRefreshBehavior.Normal;
        var second = await system.TokensAsync(userId, token);

        foreach (var reply in new[] { first, second })
        {
            Assert.Equal(409, reply.Code);
            Assert.Equal(InternalReplies.Problem("reauth-required"), reply.ProblemType);
            Assert.False(reply.Json().TryGetProperty("accessToken", out _));
        }

        Assert.Equal(1, system.Strava.Strava.RefreshRequestCount);
        Assert.Equal("reauth_required", (await system.ConnectionAsync(userId)).Status);
    }

    [Theory]
    [InlineData(StravaRefreshBehavior.TooManyRequests)]
    [InlineData(StravaRefreshBehavior.ServerError)]
    [InlineData(StravaRefreshBehavior.AbortConnection)]
    public async Task Tokens_WhenStravaIsTemporarilyUnavailable_Answers503_AndChangesNothing(StravaRefreshBehavior failure)
    {
        await using var system = await InternalSystem.StartAsync(db, nats);
        var (userId, _, _) = await system.Strava.SignInAsync();
        await system.SetExpiryAsync(userId, TimeSpan.FromSeconds(10));
        system.Strava.Strava.RefreshBehavior = failure;
        var token = await system.ServiceTokenAsync();

        var reply = await system.TokensAsync(userId, token);

        Assert.Equal(503, reply.Code);
        Assert.Equal(InternalReplies.Problem("temporarily-unavailable"), reply.ProblemType);
        Assert.Equal("no-store", reply.Header("Cache-Control"));
        Assert.Equal("active", (await system.ConnectionAsync(userId)).Status);

        // Strava torna: la richiesta successiva riesce.
        system.Strava.Strava.RefreshBehavior = StravaRefreshBehavior.Normal;
        Assert.Equal(200, (await system.TokensAsync(userId, token)).Code);
    }

    [Fact]
    public async Task Tokens_WithAnInvalidBody_Answers400_WithoutEchoingTheInput()
    {
        await using var system = await InternalSystem.StartAsync(db, nats);
        var token = await system.ServiceTokenAsync();
        var valid = Guid.NewGuid();
        var cases = new (string? Body, string? ContentType, string Problem)[]
        {
            ("{}", "application/json", "invalid-request"),
            ("{\"userId\":\"00000000-0000-0000-0000-000000000000\"}", "application/json", "invalid-request"),
            ("{\"userId\":null}", "application/json", "invalid-request"),
            ("{\"userId\":\"non-un-guid-SEGRETO\"}", "application/json", "malformed-request"),
            ("{\"userId\":12}", "application/json", "malformed-request"),
            ("{\"userId\":\"" + valid + "\",\"extra\":1}", "application/json", "malformed-request"),
            ("[]", "application/json", "malformed-request"),
            ("non json", "application/json", "malformed-request"),
            ("{\"userId\":\"" + valid + "\"", "application/json", "malformed-request"),
            ("{\"userId\":\"" + valid + "\"}", "text/plain", "malformed-request"),
        };

        foreach (var (body, contentType, problem) in cases)
        {
            var reply = await system.Http.RawAsync(HttpMethod.Post, "/internal/strava/tokens", body, contentType, InternalSystem.Bearer(token));

            Assert.True(reply.Code == 400, $"{body}: atteso 400, ricevuto {reply.Code}");
            Assert.Equal(InternalReplies.Problem(problem), reply.ProblemType);
            Assert.DoesNotContain("SEGRETO", reply.Body, StringComparison.Ordinal);
        }

        var empty = await system.Http.RawAsync(HttpMethod.Post, "/internal/strava/tokens", null, null, InternalSystem.Bearer(token));
        Assert.Equal(400, empty.Code);
    }

    // ------------------------------------------------------------------------------------------ GET /internal/strava/athletes/{id}

    [Fact]
    public async Task Athletes_ResolvesTheUserOfTheAthlete_OrAnswers404WithoutDistinction()
    {
        var athlete = TestStravaServer.NewAthlete();
        await using var system = await InternalSystem.StartAsync(db, nats, athlete);
        var (userId, _, _) = await system.Strava.SignInAsync();
        var token = await system.ServiceTokenAsync();

        var found = await system.AthleteAsync(athlete.AthleteId, token);
        var unknown = await system.AthleteAsync(athlete.AthleteId + 1, token);

        Assert.Equal(200, found.Code);
        Assert.Equal(["userId"], found.PropertyNames());
        Assert.Equal(userId, found.Json().GetProperty("userId").GetGuid());
        Assert.Equal("no-store", found.Header("Cache-Control"));
        Assert.Equal(404, unknown.Code);
        Assert.Equal(InternalReplies.Problem("not-found"), unknown.ProblemType);
        Assert.DoesNotContain(userId.ToString(), unknown.Body, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, system.Strava.Strava.RefreshRequestCount);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-5")]
    [InlineData("abc")]
    [InlineData("12abc")]
    [InlineData("1.5")]
    [InlineData("99999999999999999999999999")]
    [InlineData("%20")]
    public async Task Athletes_WithAnInvalidId_Answers400(string athleteId)
    {
        await using var system = await InternalSystem.StartAsync(db, nats);
        var token = await system.ServiceTokenAsync();

        var reply = await system.AthleteAsync(athleteId, token);

        Assert.Equal(400, reply.Code);
        Assert.Equal(InternalReplies.Problem("invalid-request"), reply.ProblemType);
    }

    [Fact]
    public async Task Athletes_StillResolvesAnAthleteWhoseConnectionNeedsReauthorization()
    {
        var athlete = TestStravaServer.NewAthlete();
        await using var system = await InternalSystem.StartAsync(db, nats, athlete);
        var (userId, _, _) = await system.Strava.SignInAsync();
        var token = await system.ServiceTokenAsync();
        Assert.Equal(204, (await system.DeauthorizedAsync(athlete.AthleteId, token)).Code);

        var reply = await system.AthleteAsync(athlete.AthleteId, token);

        Assert.Equal(200, reply.Code);
        Assert.Equal(userId, reply.Json().GetProperty("userId").GetGuid());
    }

    // ------------------------------------------------------------------------------------------ POST /internal/strava/deauthorized

    [Fact]
    public async Task Deauthorized_MarksTheConnectionReauthRequired_DeletesTheTokens_AndIsIdempotent()
    {
        var athlete = TestStravaServer.NewAthlete();
        await using var system = await InternalSystem.StartAsync(db, nats, athlete);
        var (userId, _, _) = await system.Strava.SignInAsync();
        var token = await system.ServiceTokenAsync();
        var before = await system.ConnectionAsync(userId);
        Assert.Equal("active", before.Status);
        Assert.True(before.AccessBytes > 0 && before.RefreshBytes > 0);
        var linkedBefore = await system.LinkedEventsAsync(userId);

        var first = await system.DeauthorizedAsync(athlete.AthleteId, token);
        var second = await system.DeauthorizedAsync(athlete.AthleteId, token);

        foreach (var reply in new[] { first, second })
        {
            Assert.Equal(204, reply.Code);
            Assert.Equal(string.Empty, reply.Body);
            Assert.Equal("no-store", reply.Header("Cache-Control"));
        }

        var after = await system.ConnectionAsync(userId);
        Assert.Equal(("reauth_required", 0, 0), after);
        Assert.Equal(linkedBefore, await system.LinkedEventsAsync(userId));   // nessun evento nuovo
        Assert.Equal(0, await system.EventsOfTypeAsync(userId, EventNames.ConnectionRevoked));
        Assert.Equal(0, system.Strava.Strava.RefreshRequestCount);
        Assert.Equal(0, await StravaDb.RowsContainingAsync(system.AdminConnectionString, athlete.AccessToken));
        Assert.Equal(0, await StravaDb.RowsContainingAsync(system.AdminConnectionString, athlete.RefreshToken));

        // Le richieste successive dei token sono 409, senza chiamare Strava, anche con una scadenza lontana.
        await system.SetExpiryAsync(userId, TimeSpan.FromHours(5));
        var tokens = await system.TokensAsync(userId, token);
        Assert.Equal(409, tokens.Code);
        Assert.Equal(InternalReplies.Problem("reauth-required"), tokens.ProblemType);
        Assert.Equal(0, system.Strava.Strava.RefreshRequestCount);
    }

    [Fact]
    public async Task Deauthorized_ForAnUnknownAthlete_Answers404NotFound_LikeAthletes()
    {
        await using var system = await InternalSystem.StartAsync(db, nats);
        var token = await system.ServiceTokenAsync();

        var reply = await system.DeauthorizedAsync(Random.Shared.NextInt64(1_000_000_000, 9_000_000_000), token);

        Assert.Equal(404, reply.Code);
        Assert.Equal(InternalReplies.Problem("not-found"), reply.ProblemType);
    }

    [Fact]
    public async Task Deauthorized_WithAnInvalidBody_Answers400()
    {
        await using var system = await InternalSystem.StartAsync(db, nats);
        var token = await system.ServiceTokenAsync();
        foreach (var (body, problem) in new[]
                 {
                     ("{}", "invalid-request"),
                     ("{\"athleteId\":0}", "invalid-request"),
                     ("{\"athleteId\":-3}", "invalid-request"),
                     ("{\"athleteId\":\"abc\"}", "malformed-request"),
                     ("{\"athleteId\":1.5}", "malformed-request"),
                     ("{\"athleteId\":99999999999999999999}", "malformed-request"),
                     ("{\"athleteId\":42,\"userId\":\"" + Guid.NewGuid() + "\"}", "malformed-request"),
                     ("non json", "malformed-request"),
                 })
        {
            var reply = await system.Http.RawAsync(HttpMethod.Post, "/internal/strava/deauthorized", body, "application/json", InternalSystem.Bearer(token));

            Assert.True(reply.Code == 400, $"{body}: atteso 400, ricevuto {reply.Code}");
            Assert.Equal(InternalReplies.Problem(problem), reply.ProblemType);
        }
    }

    [Fact]
    public async Task Relinking_AfterDeauthorized_RestoresActive_AndPublishesConnectionLinkedOnce()
    {
        var athlete = TestStravaServer.NewAthlete();
        await using var system = await InternalSystem.StartAsync(db, nats, athlete);
        var (userId, _, _) = await system.Strava.SignInAsync();
        var token = await system.ServiceTokenAsync();
        Assert.Equal(1, await system.LinkedEventsAsync(userId));
        Assert.Equal(204, (await system.DeauthorizedAsync(athlete.AthleteId, token)).Code);

        var fresh = athlete with { AccessToken = "acc-nuovo-" + Guid.NewGuid().ToString("N"), RefreshToken = "ref-nuovo-" + Guid.NewGuid().ToString("N") };
        system.Strava.Strava.NextAthlete = fresh;
        var flow = await system.Strava.RunAsync(system.Strava.NewBrowser(), "/external/strava/start");

        Assert.Equal(302, flow.Callback?.Code);
        Assert.Equal(2, await system.LinkedEventsAsync(userId));   // quello della prima volta + uno solo del ricollegamento
        var (status, accessBytes, refreshBytes) = await system.ConnectionAsync(userId);
        Assert.Equal("active", status);
        Assert.True(accessBytes > 0 && refreshBytes > 0);
        var reply = await system.TokensAsync(userId, token);
        Assert.Equal(200, reply.Code);
        Assert.Equal(fresh.AccessToken, reply.Json().GetProperty("accessToken").GetString());

        // Un ulteriore accesso a collegamento attivo non pubblica nulla.
        Assert.Equal(302, (await system.Strava.RunAsync(system.Strava.NewBrowser(), "/external/strava/start")).Callback?.Code);
        Assert.Equal(2, await system.LinkedEventsAsync(userId));
    }

    [Fact]
    public async Task Deauthorized_WaitsForARefreshInProgress_AndEndsWithTheTokensDeleted()
    {
        var athlete = TestStravaServer.NewAthlete();
        await using var system = await InternalSystem.StartAsync(db, nats, athlete);
        var (userId, _, _) = await system.Strava.SignInAsync();
        await system.SetExpiryAsync(userId, TimeSpan.FromSeconds(30));
        system.Strava.Strava.RefreshDelay = TimeSpan.FromMilliseconds(800);
        var token = await system.ServiceTokenAsync();

        // Il rinnovo e' in attesa di Strava; la revoca arriva nel frattempo e deve venire DOPO (blocco dei token).
        var refreshing = Task.Run(() => system.TokensAsync(userId, token));
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (system.Strava.Strava.RefreshRequestCount < 1 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }

        Assert.Equal(1, system.Strava.Strava.RefreshRequestCount);
        var deauthorized = await system.DeauthorizedAsync(athlete.AthleteId, token);
        var refreshed = await refreshing;

        Assert.Equal(200, refreshed.Code);
        Assert.Equal(204, deauthorized.Code);
        Assert.Equal(("reauth_required", 0, 0), await system.ConnectionAsync(userId));
        Assert.Equal(1, system.Strava.Strava.RefreshRequestCount);
    }

    // ------------------------------------------------------------------------------------------ rate limit degli endpoint

    [Fact]
    public async Task TheInternalEndpoints_AreRateLimitedPerCaller_AndAnonymousRequestsDoNotConsumeTheLimit()
    {
        await using var system = await InternalSystem.StartAsync(
            db, nats, settings: new Dictionary<string, string?> { ["Identity:RateLimit:InternalPermitPerMinute"] = "3" });
        var token = await system.ServiceTokenAsync();

        for (var i = 0; i < 10; i++)
        {
            Assert.Equal(401, (await system.AthleteAsync(42, null)).Code);
        }

        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(404, (await system.AthleteAsync(42, token)).Code);
        }

        var limited = await system.AthleteAsync(42, token);

        Assert.Equal(429, limited.Code);
        Assert.NotNull(limited.Header("Retry-After"));
        Assert.Equal("urn:metrica:problem:rate-limited", limited.ProblemType);
        Assert.Equal("no-store", limited.Header("Cache-Control"));
    }

    // ------------------------------------------------------------------------------------------ privacy

    [Fact]
    public async Task EveryInternalFlow_LeavesNoTokenSecretOrUserAthleteLinkInTheLogs_NorInErrorResponses()
    {
        var athlete = TestStravaServer.NewAthlete();
        await using var system = await InternalSystem.StartAsync(db, nats, athlete);
        var (userId, _, _) = await system.Strava.SignInAsync();
        var other = await system.Strava.Accounts.RegisterAsync();
        var seen = new List<string> { athlete.AccessToken, athlete.RefreshToken, InternalSystem.IngestionSecret, StravaSystem.ClientSecret };
        var errors = new List<Reply>();

        var tokenReply = await system.RequestTokenAsync();
        var service = OidcFlow.ParseTokens(tokenReply).AccessToken;
        seen.Add(service);
        errors.Add(await system.RequestTokenAsync(secret: "il-segreto-sbagliato-0123456789-abc"));
        errors.Add(await system.RequestTokenAsync(OidcTestValues.ClientId, OidcTestValues.ClientSecret, InternalSystem.InternalScope));

        // Rinnovi (riuscito, errori temporanei e definitivo), risoluzione dell'atleta, revoca, richieste respinte.
        Assert.Equal(200, (await system.TokensAsync(userId, service)).Code);
        await system.SetExpiryAsync(userId, TimeSpan.FromSeconds(10));
        var ok = await system.TokensAsync(userId, service);
        Assert.Equal(200, ok.Code);
        seen.AddRange(system.Strava.Strava.RefreshGrants.SelectMany(g => new[] { g.AccessToken, g.RefreshToken }));
        foreach (var failure in new[] { StravaRefreshBehavior.ServerError, StravaRefreshBehavior.TooManyRequests, StravaRefreshBehavior.InvalidBody })
        {
            await system.SetExpiryAsync(userId, TimeSpan.FromSeconds(10));
            system.Strava.Strava.RefreshBehavior = failure;
            errors.Add(await system.TokensAsync(userId, service));
        }

        system.Strava.Strava.RefreshBehavior = StravaRefreshBehavior.BadRequest;
        errors.Add(await system.TokensAsync(userId, service));
        system.Strava.Strava.RefreshBehavior = StravaRefreshBehavior.Normal;
        errors.Add(await system.TokensAsync(other.Id, service));
        errors.Add(await system.TokensAsync(Guid.NewGuid(), service));
        Assert.Equal(200, (await system.AthleteAsync(athlete.AthleteId, service)).Code);
        errors.Add(await system.AthleteAsync(athlete.AthleteId + 1, service));
        errors.Add(await system.AthleteAsync("abc", service));
        errors.Add(await system.DeauthorizedAsync(athlete.AthleteId + 1, service));
        Assert.Equal(204, (await system.DeauthorizedAsync(athlete.AthleteId, service)).Code);
        errors.Add(await system.TokensAsync(userId, service));
        errors.Add(await system.TokensAsync(userId, null));
        errors.Add(await system.TokensAsync(userId, system.Issuer.CreateService(InternalSystem.IngestionClientId, InternalSystem.InternalAudience, defect: TokenDefect.SignedByOtherKey)));
        var expired = system.Issuer.CreateService(InternalSystem.IngestionClientId, InternalSystem.InternalAudience, defect: TokenDefect.Expired);
        errors.Add(await system.AthleteAsync(athlete.AthleteId + 2, expired));
        seen.Add(expired);
        errors.Add(await system.Http.RawAsync(HttpMethod.Post, "/internal/strava/tokens", "{\"userId\":\"segreto-nel-corpo\"}", "application/json", InternalSystem.Bearer(service)));

        Assert.NotEmpty(system.Logs.Entries);   // la cattura funziona: il controllo non e' vacuo
        var logs = system.Logs.AllText.ToList();
        var athleteText = athlete.AthleteId.ToString(CultureInfo.InvariantCulture);
        foreach (var secret in seen)
        {
            AssertNotLogged(logs, secret, "un segreto o un token");
            foreach (var reply in errors)
            {
                Assert.DoesNotContain(secret, reply.Body, StringComparison.Ordinal);
            }
        }

        // Mai il legame tra utente e atleta (l'id dell'atleta da solo compare nel percorso della richiesta, nello scope dei log del
        // framework: non e' il legame), ne' il corpo delle richieste, ne' le intestazioni di autorizzazione.
        AssertNotLogged(logs, "segreto-nel-corpo", "il corpo di una richiesta");
        AssertNotLogged(logs, "Bearer ", "un'intestazione di autorizzazione", StringComparison.OrdinalIgnoreCase);
        AssertNotLogged(logs, "client_secret", "un parametro del client");
        AssertNotLogged(logs, "refresh_token", "un parametro di rinnovo");
        Assert.DoesNotContain(logs, line => line.Contains(userId.ToString(), StringComparison.OrdinalIgnoreCase) && line.Contains(athleteText, StringComparison.Ordinal));
        Assert.All(errors, reply => Assert.Equal("no-store", reply.Header("Cache-Control")));
    }

    // ------------------------------------------------------------------------------------------ comuni

    /// <summary>Nessuna riga di log contiene <paramref name="needle"/>; se c'e', il messaggio riporta la riga (senza mai stampare il valore).</summary>
    private static void AssertNotLogged(IReadOnlyList<string> logs, string needle, string what, StringComparison comparison = StringComparison.Ordinal)
    {
        var line = logs.FirstOrDefault(l => l.Contains(needle, comparison));
        Assert.True(line is null, $"Un log contiene {what}: " + (line is null ? string.Empty : line[..Math.Min(line.Length, 300)].Replace(needle, "<***>", comparison)));
    }

    private static async Task<string> OidcFlowSignInAsync(InternalSystem system, AccountClient session) =>
        (await OidcFlow.SignInAsync(session, system.Http)).AccessToken;

    private static IEnumerable<string> Audiences(System.Text.Json.JsonElement payload) =>
        payload.GetProperty("aud").ValueKind == System.Text.Json.JsonValueKind.Array
            ? payload.GetProperty("aud").EnumerateArray().Select(e => e.GetString()!)
            : [payload.GetProperty("aud").GetString()!];

    private static IEnumerable<string> JsonSerializer(string json) =>
        System.Text.Json.JsonSerializer.Deserialize<string[]>(json)!;

    private static Task<long> ClientRowsAsync(InternalSystem system, string clientId) => ClientRowsAsync(system.AdminConnectionString, clientId);

    private static async Task<long> ClientRowsAsync(string adminConnectionString, string clientId) =>
        (long)(await AccountsDb.ScalarAsync(adminConnectionString, "SELECT count(*) FROM identity.oidc_applications WHERE client_id = @v", clientId))!;
}
