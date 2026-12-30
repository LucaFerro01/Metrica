# Architettura

Documentazione delle scelte architetturali. Il [README principale](../README.md) descrive il prodotto; qui si spiega **come è costruito e perché**.

## Indice

| File | Contenuto |
|---|---|
| [00-overview.md](00-overview.md) | Contesto, obiettivi di qualità, vincoli, vista d'insieme |
| [01-services.md](01-services.md) | Servizi, responsabilità, dati posseduti, API |
| [02-communication.md](02-communication.md) | Comunicazione sincrona e asincrona, eventi, affidabilità |
| [03-data.md](03-data.md) | Database, schemi, serie temporali, migrazioni |
| [04-frontend.md](04-frontend.md) | Frontend React, PWA, micro-frontend |
| [05-infrastructure.md](05-infrastructure.md) | Contenitori (Docker/Podman), script di sviluppo (Aspire: ipotesi), CI, osservabilità |
| [06-security.md](06-security.md) | Autenticazione, sessione, CSRF, token, dati personali |
| [07-integrations.md](07-integrations.md) | Strava, Zepp, FIT/GPX, Bryton |
| [08-analytics.md](08-analytics.md) | Modello delle metriche e delle stime: profilo, zone, carico, CTL/ATL/TSB, record, VO2max, FTP, TDEE, ricalcolo (come realizzato in `analytics`) |
| [adr/](adr/) | Registro delle decisioni, una per file |

La guida operativa al server di casa è in [`docs/deploy.md`](../docs/deploy.md).

## Come si usa questa cartella

- Le **decisioni** vivono negli ADR (*Architecture Decision Record*) in `adr/`. Ogni ADR ha stato `Proposta`, `Accettata`, `Superata` o `Scartata`, e non si riscrive: se cambia idea, se ne crea uno nuovo che sostituisce il precedente.
- I file numerati descrivono il **disegno** dell'architettura e, dove esiste, lo **stato dello scheletro del sistema** (import di file GPX/FIT, 2026-11-20); rimandano agli ADR per le motivazioni. Le tabelle di stato sono in [01-services.md](01-services.md) (servizi e progetti) e in [06-security.md](06-security.md) (sicurezza).
- Vocabolario usato nei file numerati:
  - **Implementato** / **Realizzato** / **Provato**: esiste nel codice e c'è almeno un test che lo verifica (se manca la prova, il testo lo dice).
  - **Previsto**: fa parte del disegno ma non è stato realizzato (non c'è codice).
  - **[Ipotesi]**: scelta non ancora verificata né decisa, da confermare con un prototipo o con l'uso.
  - Ciò che è una scelta già presa è scritto al presente.
- Prefissi nei documenti: **DEC-nnn** (decisione tecnica), **REQ-nnn** (requisito), **AC-nnn** (scenario di accettazione) e **Tnn** (task del piano) vengono dai registri di sviluppo in `agents/pflow/features/` (`decisions.md`, `requirements.md`, `plan.md`, `context.md`): quello dello scheletro in `walking-skeleton-import/`, quello dell'autenticazione in `identity/` (DEC-001…DEC-022, REQ-001…031, AC-001…016, T01…T15) quello della sincronizzazione Strava in `strava-sync/` (DEC-001…DEC-019, REQ-001…029, AC-001…020, T01…T17; la copertura requisito per requisito è in `strava-sync/coverage.md`) e quello dell'analisi in `analytics/` (DEC-001…DEC-017, REQ-001…031, AC-001…025, T01…T20; la copertura è in `analytics/coverage.md`). Le numerazioni si ripetono da una feature all'altra: il prefisso da solo non basta, serve dire di quale feature si parla.

## Decisioni prese

| ADR | Decisione | Stato |
|---|---|---|
| [0001](adr/0001-backend-csharp-dotnet.md) | Backend in C# / .NET | Accettata |
| [0002](adr/0002-microservizi.md) | Architettura a microservizi | Accettata |
| [0003](adr/0003-messaggistica-nats.md) | NATS JetStream come bus di eventi | Accettata (2026-11-20, dopo lo scheletro del sistema) |
| [0004](adr/0004-database-postgres-timescale.md) | PostgreSQL con TimescaleDB, uno schema per servizio; EF Core + `COPY` binario | Accettata (2026-11-20, dopo lo scheletro del sistema) |
| [0005](adr/0005-frontend-react.md) | Frontend React + TypeScript + Vite | Accettata |
| [0006](adr/0006-contenitori-docker-podman.md) | Contenitori neutri tra Docker e Podman | Accettata |
| [0007](adr/0007-micro-frontend.md) | Micro-frontend: non adottati all'inizio | Proposta |
| [0008](adr/0008-frontend-responsivo-con-guscio-nativo.md) | Front-end responsivo con due layout, predisposto per un guscio nativo | Accettata |
| [0009](adr/0009-autenticazione-identity-openiddict.md) | Autenticazione con `identity` (ASP.NET Core Identity + OpenIddict) e sessione BFF nel gateway | Accettata (2026-11-30) |
| [0010](adr/0010-sincronizzazione-strava.md) | Sincronizzazione Strava: webhook, recupero storico, stream e segmenti (connettore in `ingestion`, token da `identity` sul canale interno, upsert e purga per fonte in `activities`) | Accettata (2026-12-05) |
| [0011](adr/0011-analisi-e-metriche.md) | Analisi e metriche: eventi di `activities` con outbox, servizio `analytics` con copia compatta dello stream, formule pure e versionate (zone, TSS, CTL/ATL/TSB, record, VO2max, FTP, TDEE), ricalcolo in background | Accettata (2026-12-11) |
| [0012](adr/0012-programmazione-e-matching.md) | Programmazione e matching: servizio `training-plan` (template e allenamenti a step, calendario come snapshot, piani periodizzati con bozza generata, abbinamento automatico e manuale con aderenza, Dashboard, esportazione FIT e ICS), soglie e TSS letti da `analytics` con il token dell'utente, nessun evento pubblicato | Accettata (2026-12-21) |
| [0013](adr/0013-mappe.md) | Mappe nel dettaglio attività: sfondo ospitato in locale (PMTiles di Protomaps, dati OpenStreetMap), MapLibre GL JS a richiesta, file serviti dal gateway solo con sessione, profilo altimetrico con cursore condiviso | Accettata (2026-12-23) |
| [0014](adr/0014-deploy-casalingo.md) | Deploy sul server di casa: `compose.prod.yaml`, accesso solo dalla rete locale con HTTPS di Caddy e CA propria, segreti in file, comando `migrate`, webhook tramite ngrok, immagini da GHCR, dump e ripristino manuali | Accettata (2026-12-28) |

## Decisioni aperte

- **Micro-frontend:** si parte con un'unica app modulare; la scelta va rivalutata quando la UI cresce (ADR 0007). Oggi ci sono tre feature dei dati (`activities`, `analytics` e `training-plan`, più `auth`) e `analytics` e `training-plan` si compongono tra loro e con il dettaglio attività solo tramite prop passate da `app` (curva di forma nella Dashboard, sezione abbinamento nel dettaglio), quindi la scissione è stata messa alla prova solo in parte.
- **Modello multi-utente:** solo atleti singoli all'inizio (`identity` non ha ruoli); chi pianifica può essere un allenatore oppure l'atleta stesso (vedi [04-frontend.md](04-frontend.md)): il ruolo allenatore cambia i confini di `identity` e `training-plan`.
- **Guscio nativo e store:** Capacitor dopo lo scheletro (T21); per l'iPhone servono l'account Apple Developer e una compilazione su macchine macOS nel cloud; da decidere insieme alla pipeline (ADR 0008).

### Chiusa dalla feature `identity` (2026-11-30)

- **Autenticazione:** `identity` interno con ASP.NET Core Identity + OpenIddict, sessione BFF nel gateway, token JWT validati dai servizi, accesso con email e password e con Strava ([ADR 0009](adr/0009-autenticazione-identity-openiddict.md)). Restano aperti ruolo allenatore, verifica dell'email, reset della password, cancellazione dell'account e 2FA (limiti elencati nell'ADR).

### Chiuse dallo scheletro del sistema (2026-11-20)

La chiusura di queste due voci e il passaggio a *Accettata* degli ADR 0003 e 0004 sono previsti dal piano T20 (`plan.md`); nessun altro stato ADR è cambiato.

- **Accesso ai dati:** EF Core per tabelle e migrazioni, `COPY` binario e SQL parametrizzato con Npgsql per gli stream; Dapper non usato ([ADR 0004](adr/0004-database-postgres-timescale.md), DEC-003).
- **Bus di eventi:** NATS JetStream confermato dal prototipo ([ADR 0003](adr/0003-messaggistica-nats.md)); RabbitMQ non serve.

### Chiusa dalla feature `docker` (2026-12-28)

- **Produzione:** server di casa con compose, immagini dei servizi, HTTPS locale, segreti e **migrazioni con un passo dedicato** (`migrate`) ([ADR 0014](adr/0014-deploy-casalingo.md)). Il compose di produzione fissa per digest PostgreSQL/TimescaleDB e NATS.

### Emerse da `docker` (aperte)

Dettagli in [`docs/deploy.md`](../docs/deploy.md#limiti-e-cose-non-verificate):

- **Non provati:** server Linux, CI e pubblicazione su GHCR, CA su browser e telefoni, tunnel ngrok vero, Strava vera, indirizzo reale del client.
- **Backup solo manuale**, dump non cifrato; NATS e chiavi di Data Protection non salvati.
- **Nessuna intestazione di sicurezza né HSTS** in Caddy; **NATS senza autenticazione**; il contenitore ngrok raggiunge la rete di casa (serve un firewall).
- **Versioni di terzi aggiornate a mano**; l'aggiornamento di TimescaleDB su un database esistente non è coperto.

### Emerse dallo scheletro (aperte)

Limiti e scelte rimandate, tutti ancora veri nel codice al 2026-11-20 (fonti: registro di sviluppo in `agents/pflow/features/walking-skeleton-import/context.md` e README dei servizi):

- **Indice per il filtro `externalId`:** il filtro `GET /activities?externalId=` usa solo il prefisso `user_id` dell'indice univoco `(user_id, source, external_id)`; un indice su `(user_id, external_id)` richiede una migrazione approvata. Con più fonti lo stesso `externalId` potrebbe restituire più righe.
- **Ordine tra punti allo stesso istante:** oggi per valori delle colonne e non quello del file (DEC-018); una colonna `seq` richiederebbe una migrazione. Il dettaglio filtra `activity_id` senza vincolo su `time`: da rivedere con molti chunk (salvare numero di punti, colonne presenti e intervallo di tempo nell'attività).
- **Compressione, conservazione e aggregati continui** di TimescaleDB non sono configurati.
- **Obbligatorietà dei campi nei contratti:** un `sport` o numeri obbligatori mancanti in `ActivityImported` diventano `run` e 0 senza segnalazione (serve `[JsonRequired]` o `RespectRequiredConstructorParameters` in `ContractJson`).
- **Gateway:** la rotta verso `ingestion` è `/api/ingestion/{**remainder}` e quindi espone anche `/health/*` (e in `Development` `/openapi/v1.json`) di `ingestion`: restringerla a `/api/ingestion/uploads` è una scelta aperta; `AllowedHosts: "*"` in tutti i servizi (ferma il DNS rebinding se ristretto a `localhost;127.0.0.1`, ancora aperto); **CSRF chiuso** dalla feature `identity`: sessione con cookie `HttpOnly`/`SameSite=Lax` e intestazione obbligatoria `X-Metrica-Csrf: 1` sui metodi non sicuri (l'endpoint di upload dichiara ancora `DisableAntiforgery()` perché legge il corpo a mano; la protezione è quella del gateway e del Bearer che i servizi richiedono; vedi `06-security.md`); metodi HTTP non ristretti; nessuna prova con TLS o HTTP/2; il 413 di un file grande attraverso il gateway non è leggibile dal browser (il web controlla i 32 MiB prima di inviare).
- **Upload:** nessun limite di concorrenza (circa 3 volte la dimensione del file in memoria per richiesta: valutare `Upload:MaxConcurrent` con 503 prima di aprire il servizio a più utenti); nessun tetto di tempo complessivo sulla lettura del corpo; un parser che ignora il token continua in background dopo il 422.
- **Messaggistica:** nessuno strumento di reinvio dalla DLQ, nessuna pulizia dell'inbox, nessun parcheggio automatico nell'outbox dei messaggi che falliscono sempre; la correlazione (`correlationId` nei log del consumatore, contesto di traccia nella busta) non è propagata.
- **Errore durante il `COPY`** (lascia la transazione da annullare, lo fa il consumatore) e **valori NaN/∞** accettati da `StreamWriter` solo nelle colonne di valori (gli scarti di tempo non finiti sono rifiutati da `StreamWriter.TimeTicks`); `ActivityImportedValidation` li rifiuta prima, con invio dell'evento in DLQ.
- **Immagini non fissate** in sviluppo e nei test: `timescale/timescaledb:latest-pg16` e `nats:2` (DEC-013): una nuova versione può cambiare il comportamento dei test (in produzione sono fissate, ADR 0014).
- **Podman** non provato (compose e script di sviluppo, ADR 0006); **migrazioni in produzione**: chiusa dalla feature `docker` (comando `migrate`).

### Emerse da `identity` (aperte)

Limiti e scelte rimandate dell'autenticazione, tutti veri nel codice al 2026-11-30 (dettagli in [ADR 0009](adr/0009-autenticazione-identity-openiddict.md) e nei README di `identity` e `gateway`):

- **Sessioni in memoria nel gateway:** un riavvio disconnette gli utenti; con più istanze serve uno store condiviso.
- **Access token non revocabili fino alla scadenza** (10 minuti predefiniti, massimo configurabile 15, più 30 s di tolleranza).
- **Ruolo allenatore, verifica dell'email, reset della password, cancellazione dell'account (`UserDeleted`) e 2FA** non esistono.
- **Strava:** i token, salvati cifrati, sono ora rinnovati e consegnati al connettore di `ingestion` dal canale interno ([ADR 0010](adr/0010-sincronizzazione-strava.md)); restano aperti: lo scollegamento non chiama la revoca presso Strava, lo scope concesso non è verificato, la risposta del token è assunta dalla documentazione finché non c'è la prova con Strava vera, applicazione limitata al proprietario finché Strava non la approva.
- **Tabelle `oidc_*`** senza potatura; `/connect/token` e `/connect/revocation` senza limite di richieste proprio; `AllowedHosts` ancora `*`; canale interno http solo su loopback (con `identity` su un'altra macchina serve TLS).

### Chiusa dalla feature `strava-sync` (2026-12-05)

- **Connettore Strava:** webhook, recupero storico di 12 mesi, stream e segmenti, aggiornamento e cancellazione in `activities`, revoca per fonte ([ADR 0010](adr/0010-sincronizzazione-strava.md)). Resta da eseguire dall'utente la prova con Strava vera (AC-020, vedi `agents/pflow/features/strava-sync/coverage.md`).

### Chiusa dalla feature `analytics` (2026-12-11)

- **Libreria dei grafici:** Recharts (DEC-013 della feature, [ADR 0011](adr/0011-analisi-e-metriche.md)), usata nella pagina Analisi con componenti caricati in `lazy` e un'alternativa in tabella accessibile per ogni grafico.
- **Metodi di analisi:** formule, fonti e convenzioni di zone, TSS, CTL/ATL/TSB, record, VO2max, FTP e TDEE ([ADR 0011](adr/0011-analisi-e-metriche.md), [08-analytics.md](08-analytics.md)).

### Emerse da `analytics` (aperte)

Limiti e scelte rimandate, veri nel codice al 2026-12-11 (dettagli in [ADR 0011](adr/0011-analisi-e-metriche.md) e nei README di `analytics`, `activities`, `gateway` e `identity`):

- **Cancellazione dell'account:** nessun `UserDeleted`, quindi i dati sulla salute del profilo (peso, altezza, data di nascita, sesso, frequenze) e le metriche restano in `analytics` senza un canale di cancellazione.
- **Nessun fuso orario per atleta:** il giorno è il giorno UTC (carico giornaliero, settimane, mesi).
- **Nessuna retention** dell'`outbox` di `activities` (righe fino a 8 MiB) né dell'`inbox` di `analytics`; ripubblicazione dello storico manuale (`Republish:*`) e con snapshot corrente.
- **Copia dello stream in due servizi**; distanza ricostruita; record che non attraversano pause o dropout; duplicati tra fonti contati due volte.
- **Ricalcolo:** nessun indice su `activity_metrics.algorithm_version` (richiede una migrazione), `best_efforts` senza colonna di versione, lavori di profilo non ristretti per sport, un worker per istanza senza equità tra utenti.
- **Privacy dei log:** il filtro dei log di EF Core è applicato solo in `analytics`; `Database.Transaction` e `Database.Connection` restano a `Warning` e le stesse categorie non sono filtrate in `activities`, `ingestion` e `identity` (da correggere con un intervento separato e con test); `EventConsumer` di `Metrica.Messaging` non registra la causa radice delle eccezioni.
- **Sessioni BFF già aperte:** non hanno lo scope `analytics`, serve un nuovo accesso.
- **Dimensione del chunk del web:** vedi `04-frontend.md` (*Prestazioni*).

### Emerse da `strava-sync` (aperte)

Limiti e scelte rimandate, veri nel codice al 2026-12-05 (dettagli in [ADR 0010](adr/0010-sincronizzazione-strava.md) e nei README di `ingestion`, `activities`, `identity` e `gateway`):

- **Sincronizzazione spenta di default:** `Sync:Enabled=false` (mai acceso da `appsettings` né dagli script di avvio); per usarla serve `Sync__Enabled=true`.
- **Coda in tabella senza reinvio** dei lavori `failed`; nessuna retention di `webhook_events`, dei lavori chiusi e dell'`inbox` di `ingestion`.
- **Limiti di richieste di Strava** per applicazione, valori di ripiego (100/15 minuti, 1000/giorno) da confermare; recupero storico lento per costruzione; conteggio approssimato con più istanze.
- **App Strava non approvata:** un solo atleta e una sola sottoscrizione webhook per applicazione.
- **Cancellazione per fonte** che visita tutti i chunk della hypertable degli stream; `strava_activity_state` non si riallinea se `activities` scarta un evento pubblicato.
- **Access token Strava in chiaro sul canale interno** (emendamento a REQ-012 di `identity`); `UserDeleted` e deduplicazione tra fonti non esistono.
- **Identificativi di atleta e attività** nei percorsi degli span HTTP in uscita; `Microsoft.AspNetCore.Hosting.Diagnostics` a `None` in tutti i servizi; limite di frequenza del webhook per indirizzo (globale dietro un tunnel).

### Chiusa dalla feature `training-plan` (2026-12-21)

- **Programmazione e matching:** servizio `training-plan`, calendario come snapshot, piani periodizzati, abbinamento automatico e manuale con aderenza, Dashboard, esportazione FIT e ICS ([ADR 0012](adr/0012-programmazione-e-matching.md)). Il calendario è costruito in casa, senza libreria di calendario né di trascinamento (DEC-006).

### Chiusa dalla feature `maps` (2026-12-23)

- **Mappe:** MapLibre GL JS con tile PMTiles ospitati in locale e serviti dal gateway ([ADR 0013](adr/0013-mappe.md)).

### Emerse da `maps` (aperte)

Dettagli in [ADR 0013](adr/0013-mappe.md) e in `agents/pflow/features/maps/coverage.md`:

- **Sfondo reale non provato** (nessun estratto scaricato, dimensione non misurata) e **nessun dispositivo touch vero**.
- **Errori di tile, glyphs, sprite, worker e 401 dopo l'intestazione** senza avviso.
- **Quota solo in punti isolati:** il profilo resta senza linea; da decidere.
- **Base della mappa su un'altra origine** non utilizzabile (cookie di sessione, nessun CORS).

### Emerse da `training-plan` (aperte)

Limiti e scelte rimandate, veri nel codice al 2026-12-21 (dettagli in [ADR 0012](adr/0012-programmazione-e-matching.md), nel README di `training-plan` e in `agents/pflow/features/training-plan/coverage.md`):

- **Prova del file FIT su un dispositivo reale non eseguita** (azione dell'utente): il comportamento dei dispositivi sulle ripetizioni annidate, sui limiti di testo (nome 15 byte, note 49 byte) e sul tetto di 250 step per file (limite del servizio) non è verificato; `target_type=open` sugli step di ripetizione è stato aggiunto dopo una revisione.
- **Giorno UTC**, **multisport pianificato ma mai abbinato**, **avvisi di piano come convenzioni**, **nessun ruolo allenatore**, **nessuna cancellazione dell'account** (`UserDeleted` non esiste).
- **Decisioni dell'utente (2026-12-22) su `training-plan`:** orizzonte di 90 giorni dei «prossimi allenamenti» tenuto e documentato (DEC-021); campo `plannedUntilToday` non aggiunto; degradazione per riga di un documento illeggibile rinviata (oggi lista, calendario, Dashboard ed esportazione ICS rispondono 500 `stored-document-invalid`); i file di problemi `MatchApiProblems.cs` e `FitExportProblems.cs` restano separati da `ApiProblems.cs` (ISO-8859).
- **Soglie correnti, non storiche:** carico pianificato e target esportati usano le soglie del momento della lettura o dell'esportazione.
- **Nessuna retention** dei fatti con lapide, delle righe `dissolved` e dell'`inbox` di `training-plan`.
- **Sessioni BFF già aperte:** non hanno lo scope `training-plan`, serve un nuovo accesso.
- **Web:** vista e ancora del calendario non sono nell'URL (servirebbe `validateSearch` nel router di `app`); il fake API dei test non simula il ricalcolo degli abbinamenti automatici dopo il cambio di durata.
