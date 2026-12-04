# Metrica.TestInfrastructure

Fixture xUnit condivise (Testcontainers) per i test che hanno bisogno di TimescaleDB o NATS (DEC-013).
Richiedono Docker o Podman avviato. Usano i file REALI di `deploy/` (copiati nel container), quindi
ruoli, schemi, permessi e configurazione di NATS sono quelli di sviluppo.

Riferimento dal progetto di test: `<ProjectReference Include="..\..\..\..\tests\Metrica.TestInfrastructure\Metrica.TestInfrastructure.csproj" />`
(percorso relativo adeguato), e `PackageReference` a `xunit`, `Npgsql` / `NATS.Net` secondo necessità (senza `Version`).

## TimescaleFixture

Immagine `docker.io/timescale/timescaledb:latest-pg16`, inizializzata con `deploy/postgres/init/01-schemas.sql`.
Un solo database condiviso: isolare i test con identificativi unici (GUID) e `TRUNCATE`, non con `CREATE DATABASE`
(si perderebbero estensione e grant). `InitializeAsync` attende (polling, 60 s) che l'inizializzazione sia finita.

- `AdminConnectionString`: superutente (setup e verifiche amministrative).
- `ConnectionStringFor(service)`: ruolo `<service>_svc`, password `dev_only_<service>`. Servizi: `identity`,
  `ingestion`, `activities`, `analytics`, `training_plan` (lo schema di training-plan è `training_plan`).
  Il `search_path` del ruolo è `<schema>, public`, quindi `create_hypertable(...)` non va qualificata.

```csharp
public sealed class MyTests(TimescaleFixture db) : IClassFixture<TimescaleFixture>
{
    [Fact]
    public async Task Works()
    {
        await using var connection = new NpgsqlConnection(db.ConnectionStringFor("activities"));
        await connection.OpenAsync();
    }
}
```

## NatsFixture

Immagine `docker.io/library/nats:2` avviata con `deploy/nats/nats-server.conf` (JetStream, `max_payload` 8 MB).
La porta host è scelta una volta sola in `InitializeAsync` e non cambia dopo un riavvio.

- `Url`: `nats://127.0.0.1:<porta>`; `MonitorUrl`: monitoraggio HTTP (`/healthz`, `/varz`).
- `StopAsync()` / `StartAsync()`: fermano e riavviano lo stesso container (stream e dati JetStream restano);
  `StartAsync` attende che il server sia pronto (`/healthz` e connessione client).
- Usare nomi di stream e subject unici per test.

```csharp
public sealed class MyNatsTests(NatsFixture nats) : IClassFixture<NatsFixture>
{
    [Fact]
    public async Task Reconnects()
    {
        await nats.StopAsync();
        await nats.StartAsync();   // stesso nats.Url
    }
}
```

## Condividere un container tra più classi

Per usare lo stesso container in più classi di test dichiarare una collection:

```csharp
[CollectionDefinition("timescale")]
public sealed class TimescaleCollection : ICollectionFixture<TimescaleFixture>;

[Collection("timescale")]
public sealed class MyTests(TimescaleFixture db) { }
```

Le classi della stessa collection non girano in parallelo; un test che ferma NATS deve stare in una collection
che non condivide il container con altri test che lo usano.

## TestTokenIssuer, TestJwksServer, ManualTimeProvider

Per provare la validazione dei token senza `identity` (`Metrica.ServiceDefaults.Tests`, poi gateway e servizi).
Richiedono `Microsoft.AspNetCore.App` (Kestrel per il server JWKS); nessuna chiave reale: ogni `TestTokenIssuer`
genera una chiave RSA effimera, oppure usa una chiave PEM scelta dal test (`new TestTokenIssuer(pem)`,
`PrivateKeyPem` per passarla a un altro componente; stessa chiave, stesso `kid`).

- `TestTokenIssuer.Create(userId, audience, lifetime, defect, name, now, audienceAsArray, omitKeyId)`: token RS256 valido, oppure con un difetto
  (`TokenDefect`: scaduto, `nbf` futuro, senza `exp`, issuer o audience errati, firmato da un'altra chiave (anche con il
  `kid` vero), RS512, `alg: none`, HS256 con segreto ricavato dalla chiave pubblica, payload sostituito, `sub` non UUID,
  duplicato, assente o vuoto, `typ` `JWT` invece di `at+jwt` (`WrongType`), senza `typ` (`MissingType`), altra chiave con il `kid`
  vero (`ForgedKeyId`)). `audienceAsArray` mette `aud` come array con un'altra audience e quella richiesta (token valido);
  `omitKeyId` toglie `kid` dall'intestazione. `JwksJson` e `JwksJsonFor(...)` danno il documento delle chiavi pubbliche.
- `TestTokenIssuer.CreateService(clientId, audience, lifetime, defect, now, subject, audienceAsArray, omitKeyId)` (strava-sync T03):
  token di **servizio** (`client_credentials`) come quelli di OpenIddict: `sub` e `client_id` = `clientId` (con `subject` il `sub`
  è un altro valore, per esempio l'id di un utente), nessun `name`; stessi difetti di `Create` tranne quelli del `sub` utente
  (ignorati). Attenzione: IdentityModel mette in cache i provider di firma per `kid`: due `TestTokenIssuer` con la stessa chiave
  PEM e uno già eliminato fanno trovare al secondo la chiave RSA eliminata; con una chiave PEM fissa usare un solo emittente per processo.
- `TestJwksServer.StartAsync(keys)`: serve `/.well-known/jwks` su una porta fissa (`BaseAddress` = `Auth:BackchannelAddress`);
  `RequestCount`, `UseKeys(...)` (rotazione), `UseRawJson(...)`, `Behavior` (500, JSON non valido, insieme vuoto, nessuna
  risposta, `Redirect` = 302 verso `/redirected` che serve un documento valido, `Oversized` = documento valido seguito da oltre
  1 MiB di spazi), `RedirectedRequestCount`, `StopAsync()`/`RestartAsync()` sulla stessa porta (non raggiungibile).
- `ManualTimeProvider`: `TimeProvider` che avanza solo con `Advance(...)`, da registrare nel contenitore del servizio
  (`Services.AddSingleton<TimeProvider>(...)`) per provare cache e intervalli minimi senza attese.

```csharp
using var issuer = new TestTokenIssuer();
await using var jwks = await TestJwksServer.StartAsync(issuer);
// Auth:Issuer = issuer.Issuer, Auth:BackchannelAddress = jwks.BaseAddress
var token = issuer.Create(userId, "metrica-ingestion");
```

## TestStravaServer (parte API e webhook) e TestIdentityServer (strava-sync T08)

Kestrel in processo su una porta fissa (`StopAsync()`/`RestartAsync()` sulla stessa porta), per i test dei client di `ingestion`.

- `TestStravaServer` (oltre a `/oauth/*`): `ApiBaseUrl` (`<BaseAddress>/api/v3`, valore di `Strava:ApiBaseUrl`); `GET /athlete/activities`
  (`before`, `after`, `page`, `per_page`; dalla piu' recente), `GET /activities/{id}` (con `include_all_efforts=true` ha `segment_efforts`; ha
  sempre `laps`), `GET /activities/{id}/streams` (`keys`, `key_by_type`; 404 se l'attivita' non ha stream). Richiede `Authorization: Bearer`
  con un token accettato (`AcceptAccessToken`/`RevokeAccessToken`; quello dell'atleta iniziale lo e' di default). Dati: `NewActivity(...)`
  (id, nome, segmenti e coordinate unici, cercabili nei log), `SetActivities`/`UpsertActivity`/`RemoveActivity`. Intestazioni di utilizzo
  `X-RateLimit-Limit`/`X-RateLimit-Usage` (`SetRateLimit`, `SetUsage`, `SendRateLimitHeaders`; ogni richiesta incrementa l'utilizzo).
  Errori: `EnqueueApiFault` (una per richiesta) e `ApiFaultAlways` (`Unauthorized`, `Forbidden`, `TooManyRequests`, `ServerError`,
  `AbortConnection`, `InvalidBody`, `Redirect`, `OversizedBody` = 40 MiB). Registro: `ApiRequests` (metodo, percorso, query, `Authorization`
  grezza), `ApiRequestCount`, `ApiRequestsEndingWith(...)`. Webhook verso il servizio sotto prova: `SendWebhookEventAsync(url, evento)` e
  `SendWebhookVerificationAsync(url, verifyToken, challenge)` (statici: l'indirizzo lo decide il test).
- `TestIdentityServer`: `BaseAddress` (= `Identity:InternalAddress`), `ClientSecret` (= `Identity:ClientSecret`; predefinito
  `DefaultClientSecret`). `POST /connect/token` accetta solo `client_credentials` del client `metrica-ingestion` con scope `identity-internal`
  (`TokenBehavior`, `ServiceTokenLifetimeSeconds`, `RequireForwardedProto` come identity fuori da Development, `TokenRequests`/`TokenForms`);
  `/internal/strava/tokens`, `/athletes/{id}`, `/deauthorized` con il contratto di identity (corpi camelCase, errori `urn:metrica:problem:*`),
  solo con i token di servizio emessi e non revocati (`RevokeServiceTokens`, `IssuedServiceTokens`, `AllIssuedServiceTokens`). Esiti:
  `LinkUser(userId, atleta)`, `SetUser(userId, IdentityTokenOutcome)`, `EnqueueUserTokens` (simula un rinnovo), `LinkAthlete`, `EnqueueInternalFault`,
  `InternalRequests`/`InternalRequestCount`/`DeauthorizedAthletes`.
- Privacy: i registri contengono i valori ricevuti (token, segreto, corpi) apposta, perche' i test li cerchino nei log del servizio; i finti non
  scrivono log.
