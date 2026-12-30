---
schema_version: 1
status: ready
tracking_ref: null
updated_at: 2026-12-28
---

# Implementation Plan: Docker e deploy sul server di casa

## Goal
Sul server di casa Metrica si installa, si aggiorna e si salva con immagini da GHCR, raggiungibile in HTTPS dalla rete locale, con il solo webhook di Strava esposto tramite ngrok.

## Global constraints
- Test prima del codice (rosso osservato). Dati e segreti sintetici; nessun valore segreto in log, chat, file versionati o immagini.
- Nessuna migrazione nuova, nessuna modifica di schema; mai `dotnet ef database update`.
- Un solo `dotnet` alla volta; IntegrationTests con `Sync__Enabled=false`. Non fermare processi non avviati dall'agente.
- Prima di scaricare immagini, pacchetti o strumenti nuovi si chiede all'utente (elenco con versioni in T04, T05, T08).
- `deploy/compose.yaml`, `01-schemas.sql`, `nats-server.conf`, script `dev.*` e comportamento in `Development` invariati (REQ-003).
- Compose e Dockerfile standard (ADR 0006); nomi di immagine completi; versioni fissate.
- Commit solo dopo «Sì, committa», senza `Co-Authored-By`; mai push senza conferma.

## Scelte tecniche (approvate il 2026-12-28, DEC-012…016)
1. La radice della CA la genera lo script dei segreti e Caddy la usa (`pki`/`tls`), invece di quella creata da Caddy nel suo volume: i servizi e i dispositivi hanno il certificato prima del primo avvio. La fiducia nei contenitori usa `SSL_CERT_DIR` con le radici di sistema più la nostra (le chiamate https a Strava devono continuare a funzionare).
2. I segreti si leggono con la configurazione «un file per chiave» di ASP.NET (`/run/secrets`, `__` = `:`), ignorando i file vuoti (segreti facoltativi). Cartella 0700, file 0644.
3. Password dei ruoli in produzione: uno script di init aggiuntivo fa `ALTER ROLE` dopo `01-schemas.sql`, che resta invariato.
4. Migrazione e controllo di salute sono sottocomandi dell'applicazione (`migrate`, `healthcheck`): le immagini non hanno bisogno di shell né di curl.
5. Indirizzi fissi nella rete di compose per Caddy e gateway, dichiarati come proxy attendibili. Il gateway chiama `identity:5083` direttamente (passando da Caddy si perderebbe l'indirizzo del client). Il sito interno di Caddy per `identity` sta sulla porta 8443, non pubblicata (sulla 443 un client di casa potrebbe raggiungere i percorsi interni scegliendo il nome).

## Requirements coverage

| Requirement | Acceptance | Tasks | Verification |
|---|---|---|---|
| REQ-001 | AC-006 | T04 | `deploy/tests/images.sh` |
| REQ-002, REQ-008 | AC-001 | T05, T07 | `deploy/tests/caddy.sh`, `smoke.sh` |
| REQ-003…007 | AC-001, AC-002, AC-003 | T07 | `deploy/tests/smoke.sh` |
| REQ-009, REQ-010 | AC-001 | T05, T07 | `smoke.sh` |
| REQ-011 | — | T03, T07 | test del gateway; `smoke.sh` |
| REQ-012 | AC-002 | T05, T07 | `caddy.sh`, `smoke.sh` |
| REQ-013, REQ-016 | AC-006 | T01, T06, T07 | test di ServiceDefaults; `smoke.sh` |
| REQ-014, REQ-015 | AC-001 | T06 | `deploy/tests/secrets.sh` |
| REQ-017 | AC-001, AC-003 | T02, T07 | test dei servizi; `smoke.sh` |
| REQ-018 | AC-004 | T09 | `deploy/tests/backup.sh` |
| REQ-019, REQ-025 | — | T11 | revisione della guida seguendo i comandi |
| REQ-020 | AC-001 | T07 | `smoke.sh` con cartella vuota e con un file sintetico |
| REQ-021 | AC-005 | T05, T08 | `caddy.sh`; avvio senza profilo |
| REQ-022 | AC-001 | T01, T06, T07 | `smoke.sh` senza segreti Strava |
| REQ-023, REQ-024 | — | T10 | esecuzione della CI sulla PR |

## Technical decisions
DEC-001…DEC-016 in [decisions.md](decisions.md).

## Implementation structure

### Files
- Create: `src/shared/ServiceDefaults/Metrica.ServiceDefaults/{SecretFiles,ServiceCommands}.cs`; `deploy/docker/service.Dockerfile`, `deploy/docker/web.Dockerfile`, `.dockerignore`; `deploy/caddy/Caddyfile`; `deploy/compose.prod.yaml`, `deploy/prod.env.example`; `deploy/postgres/prod/02-role-passwords.sh`; `deploy/scripts/{init-secrets,backup,restore}.sh`; `deploy/ngrok/ngrok.yml.example`; `deploy/tests/{images,caddy,secrets,smoke,backup}.sh`; `docs/deploy.md`; `ARCHITECTURE/adr/0014-deploy-casalingo.md`
- Modify: `Program.cs` dei sei servizi; `GatewayOptions.cs`; `.github/workflows/ci.yml`; `.gitignore`; `README.md`, `ARCHITECTURE/{README,05-infrastructure,06-security}.md`, ADR 0006 (esito)

### Interfaces
- `builder.Configuration.AddSecretFiles()` (chiamata da `AddServiceDefaults`): cartella `METRICA_SECRETS_DIR`, predefinita `/run/secrets`; assente = nessun effetto.
- `ServiceCommands.TryRunAsync(string[] args, WebApplication app, Action<IServiceProvider>? migrate) : Task<int?>` — `null` = avvio normale; `migrate` e `healthcheck` terminano con 0 o 1.
- Configurazione nuova: `Gateway:TrustedProxies` (indirizzi IP; vuota = nessuna intestazione inoltrata accettata, comportamento di oggi).
- Ambiente del compose: `METRICA_HOST` (predefinito `metrica.home.arpa`), `METRICA_IMAGE_TAG`, `METRICA_SECRETS_PATH`, `METRICA_MAPS_PATH`, `METRICA_REGISTRY` (predefinito `ghcr.io/lucaferro01`).
- Immagini: `<registry>/metrica-{identity,ingestion,activities,analytics,training-plan,gateway,web}`.
- Caddy: `:80` reindirizza, `:443` pubblico, `:8443` canale interno verso identity, `:8081` solo webhook. Pubblicate 80 e 443.

### Segreti: file, chiave e contenitori

Nella cartella dei segreti; `target` è il nome del file in `/run/secrets`. Un segreto si monta solo dove indicato: le sezioni di configurazione rifiutano le chiavi sconosciute.

| File | Chiave (`target`) | Contenitori | Origine |
|---|---|---|---|
| `db_admin_password` | `POSTGRES_PASSWORD_FILE` | postgres | generato |
| `db_role_<servizio>` (5) | letto da `02-role-passwords.sh` | postgres | generato |
| `cs_<servizio>` (5) | `ConnectionStrings__{Identity,Ingestion,Activities,Analytics,TrainingPlan}` | il servizio e il suo `*-migrate` | generato, coerente con `db_role_*` |
| `signing_key.pem` | `Identity__SigningKeyPem` | identity | generato |
| `encryption_key.pem` | `Identity__EncryptionKeyPem` | identity | generato |
| `token_key` | `Identity__TokenEncryption__Keys__k1` (`CurrentKeyId=k1` in ambiente) | identity | generato |
| `gateway_client_secret` | `Identity__Gateway__ClientSecret` / `Bff__ClientSecret` | identity / gateway | generato |
| `ingestion_client_secret` | `Identity__Clients__Ingestion__ClientSecret` / `Identity__ClientSecret` | identity / ingestion | generato |
| `strava_client_id`, `strava_client_secret` | `Strava__ClientId`, `Strava__ClientSecret` | solo identity | utente (vuoto) |
| `strava_webhook_path`, `strava_webhook_verify` | `Strava__Webhook__PathSecret`, `Strava__Webhook__VerifyToken` | solo ingestion | generato (≥ 32) |
| `ngrok.yml` | configurazione di ngrok | ngrok | utente (vuoto) |
| `ca_root.pem`, `ca_root.key` | radice di Caddy | caddy (entrambi) | generato |
| `ca_root.pem`, `<hash>.0` | fiducia (`SSL_CERT_DIR`) | ingestion, activities, analytics, training-plan, gateway (solo certificato) | generato |

## Tasks

Sequenziali: ognuno si rivede e si approva prima del successivo.

### T01: segreti da file e comandi di servizio
**Status:** done
**Covers:** REQ-013, REQ-016, REQ-022 (DEC-008)
**Depends on:** none
**Tier:** strong — segreti e codice condiviso da sei servizi
**Action:** `AddSecretFiles` (provider `KeyPerFile` del framework, nessun pacchetto nuovo; file vuoti ignorati; la sorgente prevale sugli appsettings) e `ServiceCommands` con `healthcheck` (GET `/health/ready` sulla porta Kestrel configurata, `0.0.0.0` tradotto in `127.0.0.1`) e `migrate` (delegato; in errore si registra solo il tipo). Un controllo `RequireConfiguration(chiave)` che fallisce nominando la chiave, mai il valore (REQ-016). Il `IgnoreCondition` dei file vuoti legge la lunghezza del file.
**Test cycle:** test in `ServiceDefaults.Tests` (chiave da file, `__`, file vuoto, cartella assente, nessun valore nei log, uscite dei comandi); rosso, implementare, `dotnet test` del progetto e `dotnet build Metrica.slnx -warnaserror`.
**Suggested commit:** `feat(shared): segreti da file e comandi di servizio`

### T02: comando `migrate` nei cinque servizi con database
**Status:** done
**Covers:** REQ-017, AC-003 (DEC-006)
**Depends on:** T01
**Tier:** strong — migrazioni di dati (solo quelle esistenti)
**Action:** in ogni `Program.cs` chiamare `ServiceCommands` dopo la costruzione dell'app e prima di `Run`; `migrate` usa `MigrateUnderLock()`; `healthcheck` anche nel gateway. In `ingestion`, `activities`, `analytics` e `training-plan` la stringa di connessione oggi si legge solo alla prima risoluzione del contesto: fuori da `Development`, e in `migrate`, si controlla subito `ConnectionStrings:<Nome>` (REQ-016). Nessuna nuova migrazione.
**Test cycle:** per servizio, test di processo: database vuoto → uscita 0 e schema presente; secondo giro → 0; database irraggiungibile → diverso da 0; il processo non apre porte e non avvia consumatori; stringa di connessione assente → avvio e `migrate` falliscono nominando la chiave.
**Done when:** suite dei cinque servizi verdi, una alla volta.
**Suggested commit:** `feat(services): comando migrate per la produzione`

### T03: il gateway si fida del proxy dichiarato
**Status:** done
**Covers:** REQ-011
**Depends on:** none
**Tier:** strong — confine di sicurezza
**Action:** `Gateway:TrustedProxies` validata (soli IP); `UseForwardedHeaders` (For, Proto) per primo nella pipeline solo se non vuota, reti e proxy predefiniti svuotati; `CredentialBoundary` e `IdentityBoundary` invariati.
**Test cycle:** `Gateway.Tests`: proxy fidato → identity riceve indirizzo e `https` del client; proxy non fidato o lista vuota → intestazioni ignorate; catena falsificata dal client non accettata; valore non valido → avvio fallito.
**Suggested commit:** `feat(gateway): proxy attendibili configurabili`

### T04: immagini dei sei servizi
**Status:** done
**Covers:** REQ-001, REQ-005, AC-006 (DEC-004)
**Depends on:** T01, T02
**Tier:** standard — Dockerfile con verifica automatica
**Action:** un solo `service.Dockerfile` parametrico (`ARG PROJECT`), SDK 11 → runtime ASP.NET 10 `chiseled-extra`, `USER` non root, cartella di Data Protection creata con il proprietario giusto, `ENTRYPOINT` sul dll; `.dockerignore` che esclude `bin`, `obj`, `node_modules`, `.git`, `.env*`, chiavi, `agents`, mappe. **Approvazione richiesta** per scaricare le immagini base e **Docker Desktop avviato dall'utente**.
**Test cycle:** `images.sh`: costruisce; utente non root; nessun `.cs`, `appsettings.Development.json`, `.pem`, `.env`; il processo parte e fallisce nominando la chiave mancante. Rosso prima del Dockerfile. Decidere nel test se `appsettings.Development.json` va escluso dal publish (deve).
**Suggested commit:** `feat(deploy): immagini dei servizi`

### T05: Caddy con il web
**Status:** done
**Covers:** REQ-002, REQ-008, REQ-009, REQ-010, REQ-012, REQ-021 (DEC-002, DEC-007)
**Depends on:** none
**Tier:** strong — TLS ed esposizione
**Action:** `web.Dockerfile` (pnpm `--frozen-lockfile`, build, Caddy con versione fissata, utente non root che ascolta su porte alte o con la sola capacità necessaria); `Caddyfile` con le quattro porte (se si usano porte alte nel contenitore, mai 8443 per il sito pubblico e con `http_port`/`https_port` impostati), CA dai file della matrice, fallback SPA, `/api/*` al gateway, `:8443` verso identity, `:8081` solo `/webhooks/strava/*` (Caddy sovrascrive `X-Forwarded-For` e `-Proto`, senza `trusted_proxies`; dietro ngrok il limite del webhook resta globale salvo fidarsi di ngrok su quel sito: decidere; 404 il resto, senza log del percorso, che contiene il segreto). Upload fino a 33 MiB. Approvazione per immagini e pacchetti.
**Test cycle:** `caddy.sh` con un backend finto: reindirizzamento, certificato firmato dalla CA di prova, SPA, inoltro, 404 sulla 8081, sito interno non raggiungibile dalla 443, log senza percorso del webhook, anche con il gateway spento (i log di errore del proxy riportano l'URI).
**Suggested commit:** `feat(deploy): Caddy con HTTPS locale e web`

### T06: generazione dei segreti e password dei ruoli
**Status:** done
**Da T05:** `ca_root.pem`/`ca_root.key` PEM non cifrata, 0644; `basicConstraints=critical,CA:TRUE,pathlen:1`, `keyUsage=critical,keyCertSign,cRLSign`, `subjectKeyIdentifier=hash`; valutare `nameConstraints` sui due nomi; segreto del percorso webhook solo `A-Za-z0-9._~-`, non inizia con punto.
**Covers:** REQ-013, REQ-014, REQ-015, REQ-016, REQ-022 (DEC-008)
**Depends on:** none
**Tier:** strong — segreti e permessi del database
**Action:** `init-secrets.sh` (`openssl`): password, stringhe di connessione coerenti, chiavi RSA ≥ 2048, chiave dei token Strava, segreti dei client e del webhook (≥ 32, mai `dev_only_`), i file della matrice dei segreti, CA capace di firmare l'intermedio con copia in nome hash, file vuoti per le credenziali Strava e ngrok; crea anche la cartella della mappa (altrimenti Docker la creerebbe di root); non sovrascrive e non stampa valori; scrive senza a capo finale (in Linux un CRLF lascerebbe `\r` nel valore) e con permessi 0644, anche per i file che compila l'utente. `02-role-passwords.sh` legge i file ed esegue `ALTER ROLE` senza mettere la password sulla riga di comando né nei log, e si ferma al primo errore (l'init non si ripete: la guida dice come recuperare).
**Test cycle:** `secrets.sh`: rieseguibile senza cambiare file, permessi, lunghezze, nessun valore in uscita; con un contenitore PostgreSQL di prova i ruoli accettano la password generata e rifiutano `dev_only_*`.
**Suggested commit:** `feat(deploy): generazione dei segreti`

### T07: compose di produzione e prova completa
**Status:** done
**Da T06:** servizio `postgres` con `POSTGRES_USER`/`POSTGRES_DB=metrica` e `POSTGRES_PASSWORD_FILE` su `db_admin_password`; `01-schemas.sql` e `02-role-passwords.sh` montati come singoli file; `ca_root.pem` ed `e95042ad.0` in `/etc/metrica-ca/` con `SSL_CERT_DIR=/etc/metrica-ca:/etc/ssl/certs`; `METRICA_HOST` e percorsi di segreti e mappe uguali per script e compose.
**Da T05:** upstream su IP fissi (`METRICA_GATEWAY_UPSTREAM`, `METRICA_IDENTITY_UPSTREAM`): un nome non risolto finirebbe al DNS di casa; lo stesso per gli altri nomi tra servizi. Caddy: UID 1654, volume `/data`, alias `identity.metrica.internal`, verificare le porte 80/443 con `cap_drop`. `smoke.sh` controlla che i log di gateway e ingestion non riportino il percorso del webhook.
**Covers:** REQ-003…012, REQ-016, REQ-020, REQ-022, AC-001, AC-002, AC-003, AC-006 (DEC-006, DEC-011)
**Depends on:** T01, T02, T03, T04, T05, T06
**Tier:** strong — integrazione di tutti i pezzi
**Action:** `compose.prod.yaml`: postgres e nats con versione fissata (scelta e approvata qui, con TimescaleDB pg16), un servizio `*-migrate` per ciascun database (`service_completed_successfully`), salute con `["CMD","dotnet","/app/service.dll","healthcheck"]` (UID 1654, `HOME=/home/app`, volume di Data Protection su `/home/app/.aspnet/DataProtection-Keys` per identity e gateway) (PostgreSQL con `pg_isready -h 127.0.0.1`, per non scambiare il server temporaneo dell'init per quello vero; NATS con la variante `alpine`, da verificare; `timeout` e `interval` tengano conto che `healthcheck` costruisce l'intera applicazione; a `*-migrate` basta `ConnectionStrings__<Nome>`, e se riceve `Auth__*` o `Consumers__*` devono essere validi), `restart: unless-stopped`, secret solo dove servono, rete con indirizzi fissi, secret secondo la matrice, override di Kestrel, cluster YARP, `Nats__Url` in tutti i servizi che lo usano, `Analytics__InternalAddress` in training-plan, `Identity__InternalAddress` in ingestion, `Identity__TrustedProxies` (gateway e Caddy), `Gateway__TrustedProxies__0` (Caddy), mai `ASPNETCORE_FORWARDEDHEADERS_ENABLED`, `Sync__Enabled` e `Strava__Webhook__SubscriptionId` da `prod.env`, `Auth__*`, `Bff__*`, `Identity__*`, `Gateway__Maps__Directory` (sola lettura), volumi. Nessun `ASPNETCORE_ENVIRONMENT=Development`.
**Test cycle:** `smoke.sh` (scritto prima): genera segreti in una cartella temporanea, avvia un progetto compose con nome proprio, attende la salute, registra un utente sintetico, accede, carica un GPX sintetico, legge l'attività, fa una richiesta a `training-plan` che chiama `analytics` (il confronto di un piano), ripete l'avvio con credenziali Strava sintetiche compilate e sincronizzazione spenta, verifica le radici pubbliche oltre alla nostra, controlla porte esposte, percorsi interni, limite di richieste per indirizzo, `docker inspect` e log senza valori segreti, riavvio con dati conservati, migrazione fallita che blocca il servizio; poi rimuove solo il proprio progetto e i suoi volumi. Verificare anche il `redirect_uri` di Strava derivato dal nome pubblico.
**Suggested commit:** `feat(deploy): compose di produzione`

### T08: tunnel ngrok opzionale
**Status:** done
**Da T07:** Caddy ascolta 8443/8081 anche sulla rete `edge` (non pubblicate): la rete di ngrok va separata.
**Da T05:** ngrok su una rete condivisa solo con Caddy (`http://caddy:8081`), ispettore (4040) spento.
**Covers:** REQ-021, AC-005 (DEC-003)
**Depends on:** T07
**Tier:** standard — una voce di compose con profilo
**Action:** servizio `ngrok` nel profilo `ngrok`, versione fissata, configurazione con token da secret, verso `caddy:8081`; dominio da `prod.env`. Approvazione per l'immagine. La prova con il token vero è un'azione dell'utente.
**Test cycle:** in `smoke.sh`: senza profilo non parte; `compose config` col profilo mostra la sola destinazione 8081.
**Suggested commit:** `feat(deploy): tunnel ngrok per il webhook`

### T09: dump e ripristino
**Status:** done
**Da T08:** il backup deve includere `ngrok.yml`.
**Da T07:** volumi `metrica-prod_{postgres-data,nats-data,caddy-data,identity-keys,gateway-keys}`; valutare `identity-keys` nel backup.
**Da T06:** il backup dei segreti deve includere `token_key` e `ca_root.key`; il ripristino usa gli stessi segreti.
**Covers:** REQ-018, AC-004 (DEC-009)
**Depends on:** T07
**Tier:** strong — dati
**Action:** `backup.sh` (`pg_dump -Fc` nel contenitore, file 0600, mai sovrascritto) e `restore.sh` (ferma i servizi, richiede conferma esplicita, ricrea il database con l'estensione `timescaledb` alla stessa versione, `timescaledb_pre_restore`, `pg_restore`, `timescaledb_post_restore`, riavvia). NATS non si salva: si documenta.
**Test cycle:** `backup.sh` di prova: carica dati sintetici, dump, volumi nuovi con gli stessi segreti, ripristino, stessi utenti, attività, stream e isolamento tra ruoli.
**Suggested commit:** `feat(deploy): dump e ripristino`

### T10: CI e pubblicazione su GHCR
**Status:** done
**Da T09:** `bash deploy/tests/backup.sh` dopo `compose pull postgres nats`, riusando le immagini (`BACKUP_SKIP_BUILD=1`), timeout ≥ 30 minuti.
**Da T07:** `smoke.sh` mai girato su Linux; in CI serve `compose pull postgres nats` prima (usa `--pull never`).
**Da T06:** `secrets.sh` intero non è mai girato su Linux: eseguirlo in CI.
**Covers:** REQ-023, REQ-024 (DEC-005)
**Depends on:** T07, T09
**Tier:** strong — permessi di pubblicazione
**Action:** (gli script si lanciano con `bash`) job di build delle sette immagini `linux/amd64` e prova (`images.sh`, `caddy.sh`, `secrets.sh`, `smoke.sh`, `backup.sh`); pubblicazione solo su push a `master` dopo tutti i job, `permissions: packages: write` solo in quel job, tag `sha-<commit>` e `latest`; l'annullamento dei giri concorrenti (`cancel-in-progress`) non deve valere per la pubblicazione da `master` (DEC-005); azioni fissate come nel file esistente.
**Verification:** sintassi controllata in locale; esito reale solo dopo il push (conferma dell'utente).
**Suggested commit:** `ci: immagini e prova del compose`

### T11: guida e architettura
**Status:** done
**Da T10:** pacchetti GHCR privati di norma: `docker login ghcr.io` con PAT `read:packages` (o renderli pubblici, non reversibile); sul server preferire il tag `sha-<commit>`; la PR va verso `master`.
**Da T09:** copiare fuori dal server `.dump`, `.dump.versione` e la cartella dei segreti (dump non cifrato); dump prima di aggiornare; ritorno a un tag = `METRICA_IMAGE_TAG` + `restore.sh`; installazione nuova = segreti poi `restore.sh`; `metrica_prima_*` si elimina a mano, serve spazio doppio; dopo un `kill -9` eliminare `metrica_ripristino`; messaggi NATS possono riferirsi a dati successivi al dump.
**Da T08:** `ngrok.yml` (token, dominio, upstream `http://caddy:8081`) da `deploy/ngrok/ngrok.yml.example`; accensione con `--profile ngrok`, spegnimento `rm -sf ngrok`; limite noto: da `ngrok-egress` si raggiungono LAN e servizi del server (valutare firewall); ngrok vede percorso segreto e verify token, non attivare la cattura completa nella dashboard; `umask 077` rende illeggibili `run.sh` e `agent.yml`; solo un avvio reale conferma connessione, merge dei due file, porta 4040 spenta, log.
**Da T07:** Docker Engine ≥ 26, meglio ≥ 28; percorsi assoluti in `prod.env`; con `sudo` `${HOME}` diventa `/root`; `umask 077` rende illeggibili SQL, conf di NATS e mappe; `XDG_DATA_HOME` seguito solo da `maps.sh`; dopo aver compilato `strava_client_*` `up -d --force-recreate identity`; `init-secrets.sh` prima del compose; `METRICA_SUBNET_PREFIX`; IP reale del client da confermare sul server.
**Da T06:** init fallito o interrotto → ricreare il volume del database; cambio di `METRICA_HOST` → CA nuova da reinstallare; file compilati a mano senza a capo né CR; `.lock` residuo da rimuovere a mano; `db_admin_password` e `token_key` persi non si recuperano.
**Da T05:** cambiando la radice va probabilmente svuotato `/data/caddy/pki` (da provare).
**Covers:** REQ-019, REQ-025
**Depends on:** T08, T09, T10
**Tier:** standard — documentazione su comandi verificati
**Action:** `docs/deploy.md` (requisiti del server, accesso a GHCR, `pmtiles`, segreti, certificato su PC e telefono, nome nel DNS di casa, come scrivere i file di segreti a mano (senza a capo, 0644), come passare i segreti a `strava-webhook.sh`, avvio, aggiornamento con dump prima, ritorno al tag precedente, ripristino, copia di segreti e CA, mappa, ngrok e Strava); ADR 0014; aggiornamento di README, `ARCHITECTURE/` e ADR 0006.
**Verification:** ogni comando della guida confrontato con gli script; collegamenti validi.
**Suggested commit:** `docs(deploy): guida al server di casa e ADR 0014`

## Review record
- 2026-12-28 — revisione indipendente in sola lettura: tre problemi bloccanti (stringa di connessione non controllata all'avvio, matrice dei segreti mancante, variabili d'ambiente incomplete), corretti nel piano insieme alle osservazioni; secondo giro non eseguito.

## Final verification
`dotnet build Metrica.slnx -warnaserror`, `dotnet test`, controlli del web, tutti gli script di `deploy/tests/`, copertura requisito per requisito in `coverage.md`, revisione indipendente dell'intera feature.

## Risks and rollback
- TLS interno e `SSL_CERT_DIR` non provati: si verificano in T05 e T07; se non funzionano, si torna a chiedere (DEC-007).
- Permessi dei secret e delle porte con utente non root: verificati in T04, T05, T07.
- Le versioni fissate di TimescaleDB e NATS si provano solo con `smoke.sh` e `backup.sh`; i test di integrazione restano su `latest-pg16` e `nats:2`.
- Docker Desktop su Windows non è il server Linux: indirizzo reale del client, permessi e riavvio si confermano sul server.
- La pubblicazione su GHCR si prova solo dopo il merge su `master`.
- Rollback: la feature aggiunge file e sottocomandi; lo sviluppo locale resta quello di oggi.
