# 05 · Infrastruttura

## Contenitori: Docker o Podman

Obiettivo: lo stesso progetto parte con **Docker** o con **Podman**, senza modifiche ([ADR 0006](adr/0006-contenitori-docker-podman.md)).

Regole per restare neutri:

- Immagini in formato **OCI**, costruite da `Dockerfile` standard (Podman li legge).
- Orchestrazione locale con un unico **`compose.yaml`** in formato Compose standard, avviabile con `docker compose` o `podman compose`.
- Nessun uso di funzioni esclusive di un solo runtime (socket di Docker montato nei contenitori, `docker.sock`, estensioni specifiche).
- Nomi di immagine completi (con registro), perché Podman non assume Docker Hub per i nomi brevi.
- Volumi con attenzione ai permessi: Podman *rootless* mappa gli utenti in modo diverso; si usa l'opzione di etichetta `:Z` dove serve su Linux con SELinux.
- Nei Dockerfile, utente non privilegiato.

## Sviluppo locale

**Realizzato (DEC-009):** solo l'infrastruttura nei contenitori. Database e bus partono da `deploy/compose.yaml` (PostgreSQL con TimescaleDB e NATS); i servizi .NET e il frontend si eseguono dal terminale. Un solo comando per sistema operativo avvia tutto e lo ferma:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\dev.ps1     # Windows
```

```bash
bash scripts/dev.sh                                                     # Linux, macOS, Git Bash
```

Gli script `scripts/dev.ps1` e `scripts/dev.sh` (stesse opzioni e stessi messaggi, guida in [`docs/getting-started.md`](../docs/getting-started.md)): controllano i prerequisiti (SDK da `global.json` con il runtime ASP.NET Core 10, Node 22, pnpm 12, Docker o Podman) e le porte; avviano l'infrastruttura con `compose up -d`; compilano `identity`, `ingestion`, `activities`, `analytics` e `gateway` in sequenza e li avviano uno alla volta (cinque servizi) con `dotnet run --no-build` in `Development`, con `identity` per prima e il gateway per ultimo (il gateway richiede `identity` raggiungibile; cinque compilazioni parallele si pesterebbero i file condivisi); avviano il web con `pnpm dev`; scrivono i log in `.dev-logs/` (ignorata da git) e registrano i processi avviati in `.dev-logs/pids`. Ctrl+C o `-Stop`/`--stop` fermano servizi e web; `-StopInfra`/`--stop-infra` fa anche `compose down` **senza** `-v`. Gli script non cancellano mai i volumi. **Provati solo su Windows**: `dev.ps1` con Windows PowerShell 5.1 e `dev.sh` con Git Bash; Linux, macOS, PowerShell 7, Podman e `shellcheck` non sono stati provati.

**Alternative non adottate:**

1. **Tutto nei contenitori** per lo sviluppo: non adottato. L'insieme nei contenitori è quello di produzione (`deploy/compose.prod.yaml`, vedi [Produzione](#produzione)).
2. **.NET Aspire** **[Ipotesi]** come orchestratore di sviluppo: un progetto *AppHost* descrive servizi, database e bus, li avvia insieme, fornisce una dashboard con log, tracce e metriche e collega automaticamente le stringhe di connessione. **Non adottato nello scheletro** (con SDK 11 e target `net10.0` avrebbe aggiunto attrito a uno scheletro già ampio, DEC-009); resta un'ipotesi da valutare.

### Porte, indirizzi, accesso e chiavi di sviluppo

Tutto è raggiungibile solo dal computer locale: PostgreSQL e NATS sono pubblicati da compose solo su `127.0.0.1` (DEC-009; prima erano su tutte le interfacce), i servizi .NET ascoltano solo su `127.0.0.1` (Kestrel da `appsettings.json`, non da `ASPNETCORE_URLS`), il gateway e il web su `localhost`.

| Componente | Indirizzo | Ascolta su |
|---|---|---|
| Web (Vite) | `http://localhost:5173` (porta fissa; inoltra `/api` al gateway, nessun CORS) | `localhost` |
| `gateway` | `http://localhost:5080` | `localhost` |
| `identity` | `http://127.0.0.1:5083` (il browser lo vede come `/api/identity` sull'origine del web) | solo `127.0.0.1` |
| `ingestion` | `http://127.0.0.1:5081` | solo `127.0.0.1` |
| `activities` | `http://127.0.0.1:5082` | solo `127.0.0.1` |
| `analytics` | `http://127.0.0.1:5084` (raggiunto dal gateway come `/api/analytics`) | solo `127.0.0.1` |
| `training-plan` | `http://127.0.0.1:5085` (raggiunto dal gateway come `/api/training-plan`; `ActivityTimeout` 100 s) | solo `127.0.0.1` |
| PostgreSQL | `127.0.0.1:5432` (database `metrica`) | solo `127.0.0.1` (compose) |
| NATS | `nats://127.0.0.1:4222`, monitoraggio `http://127.0.0.1:8222` | solo `127.0.0.1` (compose) |

Le porte dei contenitori si possono cambiare con `deploy/.env` (si parte da `deploy/.env.example`), ma gli script e gli `appsettings` dei servizi usano quelle fisse: non cambiarle se si usano gli script.

**Origine pubblica e accesso** (DEC-017): il browser va usato sempre su `http://localhost:5173`, l'origine configurata in `Auth:Issuer` (`http://localhost:5173/api/identity`) e in `Bff:PublicOrigin` degli `appsettings.Development.json`; è quella dei `redirect_uri` di Strava e del gateway e dei cookie. Con `http://127.0.0.1:5173` o con la porta 5080 direttamente l'accesso non funziona. Il dev server non va mai esposto con `--host`.

**Registrazione e accesso** sono quelli veri anche in sviluppo: ci si registra dalla pagina `/registrati`. L'identità fissa `Dev:UserId` non è più il meccanismo normale: gli script e gli `appsettings` non la impostano; si può attivare a mano **solo in `Development`** (ad esempio con `Dev__UserId`) per chiamare direttamente `ingestion`, `activities` e `analytics` (quest'ultimo a `http://127.0.0.1:5084`), mentre il gateway continua a chiedere la sessione. Fuori da `Development` è ignorata e ogni richiesta protetta senza token riceve 401 ([`docs/getting-started.md`](../docs/getting-started.md)).

**Chiavi e segreti di sviluppo:** `identity` genera una sola volta la chiave dei token Strava (`token-key`) e le chiavi RSA di firma e di cifratura (`signing-key.pem`, `encryption-key.pem`) in `%LOCALAPPDATA%\Metrica\identity-dev` (`~/.local/share/Metrica/identity-dev` altrove), **fuori dal repository**. Cancellarle invalida i token emessi e i token Strava cifrati; utenti e password restano. Il secret del client del gateway è `dev_only_gateway_secret`. Il Client ID e il secret di Strava non sono in repository: si impostano con `dotnet user-secrets` su `Metrica.Identity` e senza di essi la voce Strava non compare (`/api/identity/external/providers` risponde `{"strava":false}`). Per la sincronizzazione Strava, in `Development` il client di servizio `metrica-ingestion` ha già un segreto `dev_only_ingestion_client_secret` (uguale in `identity` e in `ingestion`); i valori `Strava:Webhook:*` non hanno un valore di sviluppo e vanno impostati come segreti utente; la sincronizzazione è **spenta** finché non si imposta `Sync__Enabled=true` (vedi *Tunnel per il webhook di Strava*). Le password del database (`dev_only_*`) sono valori di sviluppo e NATS non ha autenticazione.

**Dopo una modifica a `deploy/postgres/init/01-schemas.sql`** (ruoli, schemi, permessi) serve `docker compose -f deploy/compose.yaml down -v` e un nuovo avvio: lo script gira solo alla prima creazione del volume e `-v` **cancella i dati di sviluppo** (attività, stato di NATS). Non lo fa mai uno script di avvio.

**`.gitattributes`:** fissa il fine riga dei file che CRLF romperebbe: `*.sh` e i file `deploy/**/*.sql` e `deploy/**/*.conf` in LF (montati nei contenitori Linux o eseguiti da Git Bash), `scripts/dev.ps1` e `scripts/maps.ps1` in CRLF. Con `core.autocrlf=true` (impostazione di Git per Windows) un checkout trasformerebbe `dev.sh` in CRLF e Git Bash fallirebbe; non rimuoverlo.

### Sfondo della mappa

Lo sfondo non è nel repository e non è un contenitore ([ADR 0013](adr/0013-mappe.md)): sono file (estratto `basemap.pmtiles`, `fonts/`, `sprites/`) in una cartella che il **gateway** serve sotto `/api/maps`. Li installa e aggiorna l'utente con `scripts/maps.ps1` o `scripts/maps.sh` (serve `pmtiles`, non installato dagli script; guida in [`docs/getting-started.md`](../docs/getting-started.md)). La cartella predefinita in `Development` sta nei dati locali dell'utente; altrove si imposta `Gateway__Maps__Directory` (percorso assoluto). Gli script sono provati solo a secco e con un archivio sintetico, su Windows: nessun download vero; Linux e macOS non provati.

## Contenitori

| Contenitore | Immagine | Stato |
|---|---|---|
| `postgres` | `docker.io/timescale/timescaledb:latest-pg16` (tag non fissato a una versione precisa) | **Esiste** (`deploy/compose.yaml`). Volume persistente `postgres-data`, script di creazione schemi e ruoli per servizio montato in `docker-entrypoint-initdb.d`, controllo di salute con `pg_isready` |
| `nats` | `docker.io/library/nats:2` (tag major, non fissato) | **Esiste**. JetStream con `max_payload` di 8 MiB da `deploy/nats/nats-server.conf`, volume persistente `nats-data`, nessun controllo di salute in compose (gli script usano `/healthz` del monitoraggio) |
| `gateway`, `identity`, `ingestion`, `activities`, `analytics`, `training-plan` | `ghcr.io/lucaferro01/metrica-<servizio>` | **Esiste** (`deploy/docker/service.Dockerfile`): build in più fasi, immagine finale senza shell, utente non privilegiato |
| `web` (servizio `caddy`) | `ghcr.io/lucaferro01/metrica-web` | **Esiste** (`deploy/docker/web.Dockerfile`): Caddy con il web compilato, HTTPS e inoltro al gateway |
| `*-migrate`, `nats-init`, `ngrok` | immagine del servizio, di NATS, di ngrok | Solo in produzione: migrazioni, proprietario del volume di NATS, tunnel opzionale |

Le righe `postgres` e `nats` descrivono lo sviluppo; in produzione le due immagini sono fissate per digest.

Provato solo con Docker: Podman e gli script con Podman non sono stati provati (ADR 0006).

## Configurazione e segreti

- Configurazione tramite **variabili d'ambiente** e file `.env` locali **non versionati**; nel repository solo `.env.example` (`deploy/.env.example` per compose, `src/web/.env.example` per `VITE_API_BASE_URL`).
- Le stringhe di connessione di sviluppo dei servizi stanno in `appsettings.Development.json` (credenziali `dev_only_*`) e **non** negli altri ambienti, dove vanno fornite dalla configurazione.
- Segreti (secret di Strava, chiavi di cifratura) mai nel codice né nelle immagini. In sviluppo `dotnet user-secrets` e file fuori dal repository; fuori da `Development` sono obbligatori e da variabili d'ambiente o segreti del runtime: `Identity:SigningKeyPem`, `Identity:EncryptionKeyPem`, `Identity:TokenEncryption` (`CurrentKeyId` e `Keys:<id>`), `Identity:Gateway:ClientSecret` (almeno 32 caratteri, mai `dev_only_*`) e `Bff:ClientSecret`, `Strava:ClientId`/`Strava:ClientSecret`. Con la sincronizzazione Strava: `Identity:Clients:Ingestion:ClientSecret` in `identity` e `Identity:ClientSecret` in `ingestion` (stesso valore, almeno 32 caratteri, mai `dev_only_*`, diverso dal segreto del gateway), `Identity:InternalAddress` (https o loopback) e `Strava:Webhook:PathSecret` (almeno 32 caratteri, solo `A-Z a-z 0-9 - _ . ~`), `Strava:Webhook:VerifyToken` e `Strava:Webhook:SubscriptionId` in `ingestion`; opzioni non segrete: `Sync:*`, `Strava:RateLimit:*`, `Strava:ApiBaseUrl`, `Gateway:Webhook:{MaxBodyBytes,PermitPerMinute}`. Le sezioni con chiavi sconosciute o valori non validi fanno fallire l'avvio con un messaggio che nomina la chiave, mai il valore. In produzione sono file montati come secret di compose e letti da `/run/secrets` (`AddSecretFiles`), generati da `deploy/scripts/init-secrets.sh` ([ADR 0014](adr/0014-deploy-casalingo.md)).
- **Opzioni non segrete dell'analisi** ([ADR 0011](adr/0011-analisi-e-metriche.md)): in `activities`, `Republish:{Enabled,Round,BatchSize,MaxBatchBytes}` (ripubblicazione dello storico, spenta di default) e `Outbox:*`; in `analytics`, `Recompute:{Enabled,BatchSize,PollSeconds,LeaseSeconds,RetentionDays,MaintenanceSeconds}` (ricalcolo in background, acceso di default) e `Consumers:{ActivityStored,ActivityUpdated,ActivityRemoved}:{MaxDeliver,AckWaitSeconds,BackoffMilliseconds:N}`. Le sezioni con chiavi sconosciute o valori non validi fanno fallire l'avvio con un messaggio che nomina la chiave, mai il valore. `analytics` non ha segreti propri: la stringa di connessione di sviluppo (`analytics_svc`, password `dev_only_*`) sta in `appsettings.Development.json` e fuori da `Development` va fornita dalla configurazione.
- **Opzioni non segrete della programmazione** ([ADR 0012](adr/0012-programmazione-e-matching.md)): in `training-plan`, `Consumers:{ActivityStored,ActivityUpdated,ActivityRemoved}:AckWaitSeconds` (120), `Plans:SummariesDeadlineSeconds` (20, scadenza complessiva delle chiamate `/summaries` del confronto di un piano; valori da 0 escluso a 300 inclusi) e `Analytics:{InternalAddress,TimeoutSeconds}` (`http://127.0.0.1:5084`, 5 s per chiamata HTTP; indirizzo HTTP o HTTPS assoluto, secondi maggiori di 0). Le sezioni con chiavi sconosciute o valori non validi fanno fallire l'avvio con un messaggio che nomina la chiave, mai il valore. `training-plan` non ha segreti propri: la stringa di connessione di sviluppo (`training_plan_svc`, password `dev_only_*`) sta in `appsettings.Development.json` e fuori da `Development` va fornita dalla configurazione; le migrazioni si applicano da sole solo in `Development`.
- **Configurazione dell'autenticazione** (stessi valori in tutti i servizi, test di allineamento): `Auth:Issuer` (URL pubblico di `identity`, https fuori da Development) e `Auth:BackchannelAddress` (indirizzo interno: https o loopback fuori da Development) in `ingestion`, `activities`, `analytics`, `training-plan` e gateway; `Bff:*` nel gateway; `Identity:*` e `Strava:*` in `identity`. Una sezione non valida fa fallire l'avvio con un messaggio che nomina la chiave, mai il valore. Le migrazioni di `identity` fuori da Development sono un passo a parte: finché lo schema non è migrato l'avvio prosegue con un errore e `/health/ready` risponde 503.
- **Tunnel per il webhook di Strava** ([`docs/getting-started.md`](../docs/getting-started.md), [ADR 0010](adr/0010-sincronizzazione-strava.md)). Strava chiama un indirizzo **https** pubblico con `GET` (sfida) e `POST` (eventi) su `/webhooks/strava/<segreto>`: in sviluppo serve un tunnel (per esempio `cloudflared tunnel --url http://localhost:5080` o `ngrok http 5080`) che punti **al gateway sulla porta 5080**, non al dev server Vite (5173) né a `ingestion` (5081). Il gateway scarta credenziali e cookie, non richiede sessione né CSRF su quella sola rotta e limita corpo (64 KiB) e frequenza; il resto del gateway resta protetto, ma il tunnel va chiuso quando non serve. Dietro un tunnel il limite di frequenza per indirizzo è di fatto globale. La sottoscrizione si crea, si vede e si elimina con `scripts/strava-webhook.ps1` o `scripts/strava-webhook.sh` (`create`, `list`, `delete`; i segreti vengono dall'ambiente o dagli user-secrets e non si stampano mai); Strava ammette **una sola sottoscrizione per applicazione**, quindi a ogni nuovo indirizzo del tunnel si elimina e si ricrea. L'origine pubblica del web resta `http://localhost:5173` (DEC-017 di ADR 0009): il tunnel non cambia i `redirect_uri` dell'accesso. Gli script e `dev.ps1`/`dev.sh` **non** accendono la sincronizzazione: serve `Sync__Enabled=true` nell'ambiente prima di avviare. Gli script sono provati solo contro un finto Strava (la prova con Strava vera è un'azione dell'utente, vedi `agents/pflow/features/strava-sync/coverage.md`).

## Osservabilità

- **OpenTelemetry** in ogni servizio implementato (da `ServiceDefaults`): tracce solo di ASP.NET Core e HttpClient, metriche di ASP.NET Core, HttpClient e runtime; **nessuna strumentazione di EF Core né di NATS**; l'esportazione OTLP si attiva solo se è configurato un endpoint (`OTEL_EXPORTER_OTLP_ENDPOINT` o `Otlp:Endpoint`), altrimenti nessuna esportazione. Nessun collettore è avviato da compose. Log strutturati JSON sulla console con il `correlationId` (header `X-Correlation-Id` o generato) come scopo di log; nei log niente coordinate, frequenza cardiaca, contenuto o nomi dei file (REQ-034).
- Le tracce seguono una richiesta dal gateway agli eventi che ne derivano (il contesto di traccia viaggia nella busta degli eventi) **[Ipotesi]**: nella busta c'è il `correlationId`, non un contesto di traccia, e il consumatore non lo riprende ancora nei log.
- In sviluppo: dashboard di Aspire (non adottato), oppure un collettore OTel con Grafana/Tempo/Loki/Prometheus in un profilo compose opzionale **[Ipotesi]**.
- Endpoint di **salute** (`/health/live`, `/health/ready`) su ogni servizio: `live` non controlla nulla, `ready` controlla il database (non NATS, REQ-013; il gateway non ha controlli; `identity` controlla anche che il client `metrica-gateway` sia registrato). Li usano gli script per attendere l'avvio; il compose di sviluppo ha solo il controllo di `postgres`, quello di produzione controlla tutti i servizi (i servizi .NET con il sottocomando `healthcheck`).

## Integrazione continua

**Stato attuale:** `.github/workflows/ci.yml` (GitHub Actions, a ogni push su `master` e a ogni pull request verso `master`) ha quattro job: build e test .NET; lint, test, build ed e2e del web; costruzione delle sette immagini `linux/amd64` e prove di `deploy/tests/` (`images.sh`, `caddy.sh`, `secrets.sh`, `smoke.sh`, `backup.sh`); pubblicazione su GHCR delle immagini provate, solo da un push su `master` con tutti i job riusciti, con tag `sha-<commit>` e `latest`. **Non** rigenera i tipi OpenAPI (`pnpm gen:api`) e non esegue `real-stack.spec.ts`. **La parte delle immagini e la pubblicazione non sono mai state eseguite.** I test di integrazione si eseguono anche in locale con `dotnet test Metrica.slnx` (richiede Docker o Podman avviato; vedi [`docs/getting-started.md`](../docs/getting-started.md)).

**[Ipotesi]** (evoluzione): una pipeline per servizio, avviata solo quando cambiano i suoi file.

## Produzione

**Realizzato** ([ADR 0014](adr/0014-deploy-casalingo.md), guida in [`docs/deploy.md`](../docs/deploy.md)): un server Linux x86-64 di casa con `deploy/compose.prod.yaml`. Caddy pubblica solo 80 e 443; le reti interne hanno indirizzi fissi; database e bus non sono raggiungibili dalla rete di casa. **Provato solo su Docker Desktop per Windows**, mai su un server Linux. Kubernetes e Podman con `systemd`/Quadlet restano possibili evoluzioni, non realizzate.
