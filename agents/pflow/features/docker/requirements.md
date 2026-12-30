# Requirements: Docker e deploy sul server di casa

## Goal
Far girare Metrica sul server di casa con immagini dei servizi e un compose, raggiungibile in HTTPS dalla rete locale.

## Current state
- `deploy/compose.yaml` avvia solo PostgreSQL/TimescaleDB e NATS, con password di sviluppo e porte su `127.0.0.1`. Non esistono Dockerfile né immagini dei servizi o del web.
- La CI (`.github/workflows/ci.yml`) compila e prova; non costruisce immagini.
- I servizi ascoltano su loopback per configurazione e gli indirizzi tra loro sono `127.0.0.1`.
- Fuori da `Development`, `Auth:BackchannelAddress` e l'indirizzo interno di `identity` in `ingestion` devono essere https o di loopback; le migrazioni non vengono applicate; `identity` si fida di `X-Forwarded-*` solo da indirizzi configurati (predefinito loopback).
- `deploy/postgres/init/01-schemas.sql` contiene le password di sviluppo dei ruoli.

## Target state
Sul server, con immagini scaricate da GHCR e pochi passi documentati, Metrica si avvia, si aggiorna e si salva; dalla rete di casa si usa in HTTPS, e Strava può consegnare il webhook.

## Actors
- **Atleta:** usa Metrica da PC o telefono in casa.
- **Chi gestisce il server:** installa, aggiorna, salva e ripristina.
- **Strava:** chiama il solo webhook.

## In scope
Immagini dei sei servizi e di Caddy con il web, compose di produzione, HTTPS locale, segreti, migrazioni, dump e ripristino, sfondo della mappa, tunnel ngrok per il webhook, pubblicazione su GHCR, guida di installazione.

## Out of scope
- Podman, ARM, Windows e NAS come server (DEC-004).
- Accesso da fuori casa, salvo il webhook (DEC-001).
- Backup automatici o fuori casa (DEC-009).
- Monitoraggio, raccolta di tracce, scansione delle immagini.
- Nuove funzioni dell'applicazione e la prova con Strava vera.

## Functional and technical requirements

### Immagini e compose
- **REQ-001:** Ognuno di `identity`, `ingestion`, `activities`, `analytics`, `training-plan` e `gateway` ha un'immagine `linux/amd64` costruita in più fasi, che gira con un utente non privilegiato e non contiene sorgenti, SDK, segreti, dati né file della mappa.
- **REQ-002:** Il web è costruito in un'immagine di Caddy che serve i file statici, gestisce le rotte dell'applicazione a pagina singola e inoltra `/api/*` al gateway.
- **REQ-003:** `deploy/compose.prod.yaml` avvia l'intero sistema; `deploy/compose.yaml`, gli script di sviluppo e il comportamento in `Development` restano invariati.
- **REQ-004:** Sono pubblicate solo le porte 80 e 443 di Caddy; servizi, PostgreSQL e NATS non sono raggiungibili dalla rete di casa.
- **REQ-005:** Le immagini di terzi hanno una versione fissata; i nomi sono completi di registro; il compose non usa funzioni esclusive di Docker.
- **REQ-006:** I contenitori ripartono dopo un riavvio del server e l'ordine di avvio rispetta lo stato di salute delle dipendenze.
- **REQ-007:** Database, NATS, CA di Caddy e chiavi di Data Protection sopravvivono alla ricreazione dei contenitori.

### HTTPS, accesso e canale interno
- **REQ-008:** L'applicazione risponde in HTTPS sul nome configurato (predefinito `metrica.home.arpa`) con la CA locale di Caddy; HTTP reindirizza a HTTPS; i cookie di sessione sono `Secure`.
- **REQ-009:** Tutti gli indirizzi pubblici (`Auth:Issuer`, `Bff:PublicOrigin`, `redirect_uri` del gateway e di Strava) derivano dal nome configurato.
- **REQ-010:** I servizi raggiungono `identity` in HTTPS su un indirizzo visibile solo nella rete interna, con la CA locale attendibile; le regole di validazione fuori da `Development` non vengono allentate.
- **REQ-011:** I proxy intermedi sono attendibili solo se dichiarati, e `identity` riceve schema e indirizzo reale del client, così che il limite di richieste resti per indirizzo.
- **REQ-012:** I percorsi interni di `identity` restano irraggiungibili dall'esterno della rete di compose.

### Segreti
- **REQ-013:** Ogni segreto è un file sul server, fuori dal repository e dalle immagini, montato solo nei contenitori che lo usano.
- **REQ-014:** Uno script genera password, chiavi e segreti mancanti senza stamparli e senza sovrascrivere quelli esistenti.
- **REQ-015:** Le password dei ruoli del database vengono dai segreti; il percorso di sviluppo continua a funzionare con i valori attuali.
- **REQ-016:** Un segreto mancante o non valido fa fallire l'avvio con un messaggio che nomina la chiave, mai il valore; nessun segreto compare in log o in `docker inspect`.

### Migrazioni, aggiornamento e dati
- **REQ-017:** Ogni servizio con database ha un comando di migrazione che applica quelle del repository ed esce; il servizio parte solo se il comando riesce, e rieseguirlo è senza effetti.
- **REQ-018:** Uno script salva il database in un file e un altro lo ripristina su un'installazione vuota, compresi i dati di TimescaleDB.
- **REQ-019:** La guida d'aggiornamento prevede il dump prima della migrazione e dice come tornare al tag precedente, e quando serve anche il ripristino.

### Mappa e Strava
- **REQ-020:** La cartella installata con `scripts/maps.sh` è montata in sola lettura nel gateway; senza file l'applicazione funziona.
- **REQ-021:** Il tunnel ngrok è opzionale e spento di default; attraverso di esso risponde solo `/webhooks/strava/*`, tutto il resto è 404.
- **REQ-022:** Credenziali e sincronizzazione Strava sono opzionali: senza, il sistema parte; si abilitano da configurazione.

### Pubblicazione e documentazione
- **REQ-023:** La CI costruisce le immagini nelle pull request e le pubblica su GHCR solo da `master` a test superati, con un tag legato al commit.
- **REQ-024:** La CI avvia il compose di produzione con segreti generati per la prova e verifica salute, accesso e una richiesta autenticata con dati sintetici.
- **REQ-025:** La guida copre installazione, certificato sui dispositivi, nome nella rete di casa, segreti, avvio, aggiornamento, dump e ripristino, mappa e ngrok; README e `ARCHITECTURE/` sono aggiornati con un nuovo ADR.

## Acceptance scenarios

### AC-001: Prima installazione
- **Given** un server Linux con Docker e nessun volume
- **When** si generano i segreti e si avvia il compose
- **Then** le migrazioni si applicano, i contenitori sono in salute e in HTTPS ci si registra, si accede, si carica un file sintetico e si vede l'attività

### AC-002: Esposizione
- **Given** il sistema avviato
- **When** si prova a raggiungere dall'host servizi, PostgreSQL e NATS, o i percorsi interni di `identity`
- **Then** rispondono solo le porte 80 e 443 e i percorsi interni danno 404

### AC-003: Aggiornamento e riavvio
- **Given** un'installazione con dati
- **When** si cambia tag e si riavvia
- **Then** dati, certificato e chiavi restano, le migrazioni non creano errori e una migrazione fallita impedisce l'avvio del servizio

### AC-004: Dump e ripristino
- **Given** un dump di un'installazione con attività
- **When** lo si ripristina su volumi vuoti con gli stessi segreti
- **Then** utenti, attività e stream sono quelli di prima

### AC-005: Tunnel
- **Given** il tunnel abilitato
- **When** si chiamano dalla porta del tunnel `/`, `/api/*` e il webhook
- **Then** solo il webhook arriva al gateway

### AC-006: Nessun segreto nelle immagini e nei log
- **Given** immagini costruite e sistema avviato con segreti di prova
- **When** si ispezionano immagini, `docker inspect` e log
- **Then** nessun valore segreto compare

## Constraints
- Nessuna migrazione nuova senza approvazione esplicita; mai `dotnet ef database update`.
- Nessun segreto né dato personale o di salute in log, file versionati o immagini; dati sintetici nei test.
- Scaricare strumenti o immagini nuove richiede l'ok dell'utente.
- ADR 0006: compose e Dockerfile standard.

## Edge cases
- Caddy non ha ancora creato la CA quando i servizi partono.
- Nome di casa non risolto, o certificato radice non installato sul dispositivo.
- File di segreto non leggibile dall'utente non privilegiato.
- Upload di 32 MiB attraverso Caddy e gateway.
- ngrok senza token o senza connessione: il resto del sistema funziona.

## Assumptions
- Strava accetta un `redirect_uri` su un nome risolto solo in casa (il ritorno avviene nel browser): **non verificato**.
- Senza webhook non è verificato cosa importi «Sincronizza ora».
- L'immagine di TimescaleDB e NATS fissate passano i test di integrazione attuali.
