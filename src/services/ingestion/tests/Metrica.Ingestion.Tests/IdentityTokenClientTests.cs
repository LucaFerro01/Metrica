using Metrica.Ingestion.Strava;
using Metrica.TestInfrastructure;

namespace Metrica.Ingestion.Tests;

/// <summary>
/// Client degli endpoint interni di <c>identity</c> (T08, REQ-005, DEC-001, DEC-002, DEC-011) contro il finto <c>identity</c>: token di servizio
/// (<c>client_credentials</c>) in cache e rinnovato, parametri e intestazioni, 401 con un solo nuovo token, errori mappati senza propagare corpi.
/// </summary>
[Trait("Category", "Sync")]
public sealed class IdentityTokenClientTests : IAsyncLifetime
{
    private TestIdentityServer _identity = null!;
    private IdentityRig _rig = null!;

    public async Task InitializeAsync()
    {
        _identity = await TestIdentityServer.StartAsync();
        _rig = IdentityRig.Create(IdentityRig.SettingsFor(_identity));
    }

    public async Task DisposeAsync()
    {
        await _rig.DisposeAsync();
        await _identity.DisposeAsync();
    }

    private (Guid UserId, StravaAthleteScript Athlete) LinkedUser()
    {
        var athlete = TestStravaServer.NewAthlete();
        var userId = Guid.NewGuid();
        _identity.LinkUser(userId, athlete);
        return (userId, athlete);
    }

    [Fact]
    public async Task ServiceToken_IsRequestedWithClientCredentials_ForTheIngestionClientAndInternalScope()
    {
        var (userId, _) = LinkedUser();

        await _rig.Client.GetStravaTokenAsync(userId);

        var form = Assert.Single(_identity.TokenForms);
        Assert.Equal("client_credentials", form["grant_type"]);
        Assert.Equal("metrica-ingestion", form["client_id"]);
        Assert.Equal(_identity.ClientSecret, form["client_secret"]);
        Assert.Equal("identity-internal", form["scope"]);
        Assert.Equal("/connect/token", Assert.Single(_identity.TokenRequests).Path);
    }

    [Fact]
    public async Task ServiceToken_IsCached_AcrossCalls_AndAcrossConcurrentCalls()
    {
        var (userId, _) = LinkedUser();

        await _rig.Client.GetStravaTokenAsync(userId);
        await _rig.Client.GetStravaTokenAsync(userId);
        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => _rig.Client.GetStravaTokenAsync(userId)));

        Assert.Equal(1, _identity.TokenRequestCount);
        Assert.Equal(10, _identity.InternalRequestCount);
        Assert.All(_identity.InternalRequests, r => Assert.Equal("Bearer " + _identity.IssuedServiceTokens.Single(), r.Authorization));
    }

    [Fact]
    public async Task ServiceToken_IsRenewedJustBeforeItExpires_NotBefore()
    {
        var (userId, _) = LinkedUser();
        _identity.ServiceTokenLifetimeSeconds = 3600;

        await _rig.Client.GetStravaTokenAsync(userId);
        _rig.Clock.Advance(TimeSpan.FromSeconds(3500));   // mancano 100 s: ancora in cache
        await _rig.Client.GetStravaTokenAsync(userId);
        Assert.Equal(1, _identity.TokenRequestCount);

        _rig.Clock.Advance(TimeSpan.FromSeconds(41));   // mancano 59 s: poco prima della scadenza, si rinnova
        await _rig.Client.GetStravaTokenAsync(userId);
        Assert.Equal(2, _identity.TokenRequestCount);
        Assert.Equal(2, _identity.IssuedServiceTokens.Distinct().Count());
    }

    [Fact]
    public async Task ShortLivedServiceToken_IsNotKeptBeyondItsLife()
    {
        var (userId, _) = LinkedUser();
        _identity.ServiceTokenLifetimeSeconds = 20;   // meno del margine: si rinnova a ogni chiamata dopo la meta' della vita

        await _rig.Client.GetStravaTokenAsync(userId);
        _rig.Clock.Advance(TimeSpan.FromSeconds(11));
        await _rig.Client.GetStravaTokenAsync(userId);

        Assert.Equal(2, _identity.TokenRequestCount);
    }

    [Fact]
    public async Task GetStravaToken_SendsTheUserId_AndReturnsTheFieldsOfTheInternalEndpoint()
    {
        var (userId, athlete) = LinkedUser();

        var result = await _rig.Client.GetStravaTokenAsync(userId);

        var success = Assert.IsType<IdentityTokenResult.Success>(result);
        Assert.Equal(athlete.AccessToken, success.AccessToken);
        Assert.Equal(athlete.AthleteId, success.AthleteId);
        Assert.Equal(athlete.Scope, success.Scope);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(athlete.ExpiresAt), success.ExpiresAt);
        var request = Assert.Single(_identity.InternalRequests);
        Assert.Equal(("POST", "/internal/strava/tokens"), (request.Method, request.Path));
        Assert.Equal(userId, System.Text.Json.JsonDocument.Parse(request.Body).RootElement.GetProperty("userId").GetGuid());
    }

    [Fact]
    public async Task HttpAddress_SendsXForwardedProtoHttps_OnTokenAndInternalCalls()
    {
        var (userId, _) = LinkedUser();

        await _rig.Client.GetStravaTokenAsync(userId);

        Assert.Equal("https", Assert.Single(_identity.TokenRequests).ForwardedProto);
        Assert.Equal("https", Assert.Single(_identity.InternalRequests).ForwardedProto);
    }

    [Fact]
    public async Task ARequireForwardedProtoIdentity_IsReachable()
    {
        _identity.RequireForwardedProto = true;
        var (userId, _) = LinkedUser();

        Assert.IsType<IdentityTokenResult.Success>(await _rig.Client.GetStravaTokenAsync(userId));
    }

    [Fact]
    public async Task NotLinkedAndReauthRequired_AreResultsNotExceptions()
    {
        var notLinked = Guid.NewGuid();
        var reauth = Guid.NewGuid();
        _identity.SetUser(reauth, IdentityTokenOutcome.ReauthRequired);

        Assert.IsType<IdentityTokenResult.NotLinked>(await _rig.Client.GetStravaTokenAsync(notLinked));
        Assert.IsType<IdentityTokenResult.ReauthRequired>(await _rig.Client.GetStravaTokenAsync(reauth));
    }

    [Fact]
    public async Task TemporaryUnavailable_IsAnUnavailableFailure()
    {
        var userId = Guid.NewGuid();
        _identity.SetUser(userId, IdentityTokenOutcome.Unavailable);

        var error = await Assert.ThrowsAsync<IdentityClientException>(() => _rig.Client.GetStravaTokenAsync(userId));

        Assert.Equal(IdentityFailure.Unavailable, error.Failure);
    }

    [Fact]
    public async Task ARejectedServiceToken_IsReplacedOnce_ThenTheCallSucceeds()
    {
        var (userId, athlete) = LinkedUser();
        await _rig.Client.GetStravaTokenAsync(userId);
        _identity.RevokeServiceTokens();   // identity non riconosce piu' il token in cache

        var result = await _rig.Client.GetStravaTokenAsync(userId);

        Assert.Equal(athlete.AccessToken, Assert.IsType<IdentityTokenResult.Success>(result).AccessToken);
        Assert.Equal(2, _identity.TokenRequestCount);
        Assert.Equal(3, _identity.InternalRequestCount);   // 1 ok, 1 rifiutata, 1 ritentata
    }

    [Fact]
    public async Task APersistent401_RetriesWithANewTokenOnlyOnce_ThenFailsUnauthorized()
    {
        var (userId, _) = LinkedUser();
        _identity.EnqueueInternalFault(IdentityInternalFault.Unauthorized);
        _identity.EnqueueInternalFault(IdentityInternalFault.Unauthorized);

        var error = await Assert.ThrowsAsync<IdentityClientException>(() => _rig.Client.GetStravaTokenAsync(userId));

        Assert.Equal(IdentityFailure.Unauthorized, error.Failure);
        Assert.Equal(2, _identity.InternalRequestCount);
        Assert.Equal(2, _identity.TokenRequestCount);
    }

    [Fact]
    public async Task TheTokenEndpointRefusingTheClient_IsUnauthorized_AndNothingIsCached()
    {
        var (userId, _) = LinkedUser();
        _identity.TokenBehavior = IdentityTokenBehavior.InvalidClient;

        var error = await Assert.ThrowsAsync<IdentityClientException>(() => _rig.Client.GetStravaTokenAsync(userId));
        Assert.Equal(IdentityFailure.Unauthorized, error.Failure);
        Assert.Equal(0, _identity.InternalRequestCount);

        _identity.TokenBehavior = IdentityTokenBehavior.Normal;
        Assert.IsType<IdentityTokenResult.Success>(await _rig.Client.GetStravaTokenAsync(userId));
    }

    [Theory]
    [InlineData(IdentityTokenBehavior.ServerError)]
    [InlineData(IdentityTokenBehavior.AbortConnection)]
    [InlineData(IdentityTokenBehavior.InvalidBody)]
    public async Task ATokenEndpointInDifficulty_IsUnavailable(IdentityTokenBehavior behavior)
    {
        var (userId, _) = LinkedUser();
        _identity.TokenBehavior = behavior;

        var error = await Assert.ThrowsAsync<IdentityClientException>(() => _rig.Client.GetStravaTokenAsync(userId));

        Assert.Equal(IdentityFailure.Unavailable, error.Failure);
        Assert.Equal(0, _identity.InternalRequestCount);
    }

    [Theory]
    [InlineData(IdentityInternalFault.ServerError)]
    [InlineData(IdentityInternalFault.TooManyRequests)]
    [InlineData(IdentityInternalFault.Unavailable)]
    [InlineData(IdentityInternalFault.AbortConnection)]
    [InlineData(IdentityInternalFault.InvalidBody)]
    public async Task InternalEndpointFailures_AreUnavailable_AndAreNotRetriedInline(IdentityInternalFault fault)
    {
        var (userId, _) = LinkedUser();
        _identity.EnqueueInternalFault(fault);

        var error = await Assert.ThrowsAsync<IdentityClientException>(() => _rig.Client.GetStravaTokenAsync(userId));

        Assert.Equal(IdentityFailure.Unavailable, error.Failure);
        Assert.Equal(1, _identity.InternalRequestCount);   // il riprovare e' del worker (backoff), non del client
    }

    [Theory]
    [InlineData(IdentityInternalFault.PlainNotFound)]
    [InlineData(IdentityInternalFault.OtherNotFound)]
    public async Task A404ThatIsNotIdentitysProblem_IsRejected_ForEveryEndpoint(IdentityInternalFault fault)
    {
        // Un 404 di un gateway o di un percorso sbagliato non e' «non collegato» ne' «atleta sconosciuto».
        var (userId, athlete) = LinkedUser();
        Func<Task>[] calls =
        [
            () => _rig.Client.GetStravaTokenAsync(userId),
            () => _rig.Client.FindUserByAthleteAsync(athlete.AthleteId),
            () => _rig.Client.MarkDeauthorizedAsync(athlete.AthleteId),
        ];

        foreach (var call in calls)
        {
            _identity.EnqueueInternalFault(fault);
            var error = await Assert.ThrowsAsync<IdentityClientException>(call);
            Assert.Equal(IdentityFailure.Rejected, error.Failure);
        }
    }

    [Fact]
    public async Task ARedirect_IsRejected_AndNotFollowed()
    {
        var (userId, _) = LinkedUser();
        _identity.EnqueueInternalFault(IdentityInternalFault.Redirect);

        var error = await Assert.ThrowsAsync<IdentityClientException>(() => _rig.Client.GetStravaTokenAsync(userId));

        Assert.Equal(IdentityFailure.Rejected, error.Failure);
        Assert.Equal(1, _identity.InternalRequestCount);
    }

    [Fact]
    public async Task FindUserByAthlete_ReturnsTheUser_OrNullWhenNobodyLinkedTheAthlete()
    {
        var (userId, athlete) = LinkedUser();

        Assert.Equal(userId, await _rig.Client.FindUserByAthleteAsync(athlete.AthleteId));
        Assert.Null(await _rig.Client.FindUserByAthleteAsync(athlete.AthleteId + 1));

        var request = _identity.InternalRequests.First();
        Assert.Equal(("GET", "/internal/strava/athletes/" + athlete.AthleteId), (request.Method, request.Path));
    }

    [Fact]
    public async Task MarkDeauthorized_IsTrueWhenLinked_FalseOtherwise()
    {
        var (_, athlete) = LinkedUser();

        Assert.True(await _rig.Client.MarkDeauthorizedAsync(athlete.AthleteId));
        Assert.False(await _rig.Client.MarkDeauthorizedAsync(athlete.AthleteId + 1));

        Assert.Equal([athlete.AthleteId], _identity.DeauthorizedAthletes);
        var request = _identity.InternalRequests.First();
        Assert.Equal(("POST", "/internal/strava/deauthorized"), (request.Method, request.Path));
        Assert.Equal(athlete.AthleteId, System.Text.Json.JsonDocument.Parse(request.Body).RootElement.GetProperty("athleteId").GetInt64());
    }

    [Fact]
    public async Task WithoutConfiguration_NoRequestIsMade_AndTheFailureIsNotConfigured()
    {
        await using var rig = IdentityRig.Create();

        var error = await Assert.ThrowsAsync<IdentityClientException>(() => rig.Client.GetStravaTokenAsync(Guid.NewGuid()));

        Assert.Equal(IdentityFailure.NotConfigured, error.Failure);
        Assert.Equal(0, _identity.TokenRequestCount);
    }

    [Fact]
    public async Task ACancelledCall_IsCancelled_NotAFailure()
    {
        var (userId, _) = LinkedUser();
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _rig.Client.GetStravaTokenAsync(userId, cts.Token));
    }

    [Fact]
    public async Task AnUnreachableIdentity_IsUnavailable()
    {
        var (userId, _) = LinkedUser();
        await _identity.StopAsync();

        var error = await Assert.ThrowsAsync<IdentityClientException>(() => _rig.Client.GetStravaTokenAsync(userId));

        Assert.Equal(IdentityFailure.Unavailable, error.Failure);
    }

    [Fact]
    public async Task Logs_AtTraceLevel_NeverCarryTokensSecretsAddressesBodiesOrIdentifiers()
    {
        var (userId, athlete) = LinkedUser();
        var unknown = Guid.NewGuid();
        var reauth = Guid.NewGuid();
        _identity.SetUser(reauth, IdentityTokenOutcome.ReauthRequired);
        var errors = new List<Exception>();

        async Task Run(Func<Task> action)
        {
            try
            {
                await action();
            }
            catch (Exception exception) when (exception is IdentityClientException)
            {
                errors.Add(exception);
            }
        }

        await Run(() => _rig.Client.GetStravaTokenAsync(userId));
        await Run(() => _rig.Client.GetStravaTokenAsync(unknown));
        await Run(() => _rig.Client.GetStravaTokenAsync(reauth));
        await Run(() => _rig.Client.FindUserByAthleteAsync(athlete.AthleteId));
        await Run(() => _rig.Client.MarkDeauthorizedAsync(athlete.AthleteId));
        _identity.RevokeServiceTokens();
        await Run(() => _rig.Client.GetStravaTokenAsync(userId));
        _identity.EnqueueInternalFault(IdentityInternalFault.ServerError);
        await Run(() => _rig.Client.GetStravaTokenAsync(userId));
        _identity.EnqueueInternalFault(IdentityInternalFault.Redirect);
        await Run(() => _rig.Client.GetStravaTokenAsync(userId));
        _identity.TokenBehavior = IdentityTokenBehavior.InvalidClient;
        _identity.RevokeServiceTokens();
        await Run(() => _rig.Client.GetStravaTokenAsync(userId));

        Assert.NotEmpty(_rig.Logs.Entries);   // il test non e' vacuo: i log del client esistono (e sono a livello Trace)
        var secrets = new List<string>
        {
            athlete.AccessToken, athlete.RefreshToken, _identity.ClientSecret, athlete.AthleteId.ToString(), userId.ToString(), unknown.ToString(),
            reauth.ToString(), _identity.BaseAddress,
        };
        secrets.AddRange(_identity.AllIssuedServiceTokens);
        LeakCheck.AssertNoSecrets(_rig.Logs.AllText.Concat(errors.Select(e => e.ToString())), secrets, "identity");
        LeakCheck.AssertNoRequestDetails(_rig.Logs, errors, "identity");
        Assert.All(errors, e => Assert.Null(e.InnerException));
    }
}
