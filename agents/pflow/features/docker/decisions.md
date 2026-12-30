---
schema_version: 1
updated_at: 2026-12-28
---

# Technical Decisions: Docker e deploy sul server di casa

### DEC-001: Accesso solo dalla rete di casa
**Decision:** L'applicazione è raggiungibile solo dalla rete locale. L'unica eccezione è il webhook di Strava (DEC-003).
**Rationale:** Scelta dell'utente: dati di salute e posizione non esposti a Internet, e l'applicazione non è pronta per esserlo (registrazione aperta, nessuna verifica dell'email né reset della password, nessun limite di richieste generale).
**Alternatives considered:** VPN Tailscale (era la raccomandazione: accesso da fuori senza porte aperte); Internet con dominio proprio; Cloudflare Tunnel (decifra il traffico).
**Consequences:** Nessun accesso da fuori casa in questa feature.

### DEC-002: HTTPS con la CA locale di Caddy
**Decision:** Caddy è l'ingresso unico, serve il web e inoltra al gateway, con certificati della propria CA locale. Il nome predefinito è `metrica.home.arpa`, modificabile nella configurazione.
**Rationale:** Nessun dominio da comprare e nessuna dipendenza esterna; HTTPS serve perché fuori da `Development` l'indirizzo pubblico di `identity` è https.
**Alternatives considered:** dominio proprio con Let's Encrypt via DNS-01 (nessun certificato da installare, ma dominio e token DNS); HTTP semplice (richiede di allentare le regole nel codice).
**Consequences:** Il certificato radice va installato su ogni PC e telefono; il nome va risolto dal DNS della rete di casa.

### DEC-003: Webhook di Strava tramite ngrok, solo quel percorso
**Decision:** ngrok gira in un contenitore opzionale e punta a una porta dedicata di Caddy che inoltra soltanto `/webhooks/strava/*` al gateway e risponde 404 a tutto il resto.
**Rationale:** Il piano gratuito dà un dominio che non cambia ai riavvii, quindi la sottoscrizione Strava si crea una volta; non serve un dominio proprio.
**Alternatives considered:** Tailscale Funnel (un componente in più, stabilità del nome e filtro per percorso non verificati); Cloudflare Tunnel (indirizzo fisso solo con un dominio su Cloudflare).
**Consequences:** ngrok decifra il traffico del webhook (identificativi e tipo di evento, non dati di allenamento); account e token sul server; limiti del piano gratuito (1 GB al mese in uscita, verificato sulla documentazione il 2026-12-28).

### DEC-004: Server Linux x86-64 con Docker
**Decision:** Il bersaglio è un PC Linux x86-64 con Docker Compose.
**Rationale:** Scelta dell'utente; Docker è il solo runtime già provato.
**Alternatives considered:** Raspberry Pi o ARM64; Windows o NAS; Podman rootless.
**Consequences:** Immagini solo `amd64`. Il compose non usa funzioni esclusive di Docker (ADR 0006), ma Podman resta non provato.

### DEC-005: Immagini costruite da GitHub Actions e pubblicate su GHCR
**Decision:** A ogni commit di `master` che passa i test, la CI costruisce le immagini e le pubblica su GHCR con un tag legato al commit. Il server le scarica e non compila.
**Rationale:** Il server usa immagini verificate dalla CI e torna indietro cambiando tag.
**Alternatives considered:** `docker compose build` sul server (nessun registro né token, ma compilazione a ogni aggiornamento e codice non verificato).
**Consequences:** Con immagini private il server ha bisogno di un token di lettura; la pipeline si prova davvero solo dopo un push.

### DEC-006: Migrazioni con un passo separato
**Decision:** Ogni servizio con database ha un comando `migrate`; compose lo esegue prima di avviare il servizio, che non parte se fallisce. L'aggiornamento richiede prima un dump (DEC-009).
**Rationale:** Stessa immagine, un solo comando di aggiornamento, errori visibili senza riavvii a ciclo.
**Alternatives considered:** migrazione all'avvio del servizio; script SQL applicati a mano.
**Consequences:** Codice e test in cinque servizi. Si eseguono solo le migrazioni già nel repository: una nuova migrazione richiede l'approvazione esplicita dell'utente.

### DEC-007: Canale interno verso identity in TLS con la CA di Caddy
**Decision:** I servizi raggiungono `identity` in https attraverso un indirizzo di Caddy visibile solo sulla rete di compose, fidandosi della sua CA (per esempio con `SSL_CERT_FILE`).
**Rationale:** La regola «https o loopback» (DEC-020 di `identity`) resta invariata.
**Alternatives considered:** opzione che permette http verso host interni (allenta la regola); spazio di rete condiviso tra contenitori (fragile, nessun isolamento).
**Consequences:** La CA va distribuita ai contenitori; il meccanismo non è ancora provato.

### DEC-008: Segreti in file, montati come secret di compose
**Decision:** Un file per segreto, sul server e fuori dal repository; ogni contenitore monta solo i propri. Uno script genera valori casuali e chiavi senza stamparli. I segreti di Strava e ngrok li inserisce l'utente.
**Rationale:** Valori assenti da `docker inspect`, chiavi PEM senza problemi di formato, minimo privilegio.
**Alternatives considered:** file `.env`; file cifrati con SOPS e age.
**Consequences:** Serve codice per leggere i segreti da file e attenzione ai permessi con utenti non privilegiati.

### DEC-009: Backup solo manuale
**Decision:** Uno script di dump e uno di ripristino, lanciati a mano; il ripristino è provato nei test.
**Rationale:** Scelta dell'utente (la raccomandazione era un dump notturno).
**Alternatives considered:** dump notturno automatico su un secondo disco; copia cifrata fuori casa.
**Consequences:** Senza un dump recente, un guasto del disco fa perdere i dati. Segreti e CA vanno copiati a mano: senza la chiave dei token i token Strava salvati non si leggono più.

### DEC-010: Sfondo della mappa con lo script sul server
**Decision:** L'utente esegue `scripts/maps.sh` sul server; la cartella è montata in sola lettura nel gateway. Lo sfondo non entra nelle immagini.
**Rationale:** Lo script esiste già.
**Alternatives considered:** contenitore dedicato al download; copia dei file dal PC.
**Consequences:** Sul server serve `pmtiles`; il primo download sarà anche la prima prova con un estratto vero.

### DEC-011: Scelte minori della topologia
**Decision:** Nuovo `deploy/compose.prod.yaml`, con il compose di sviluppo invariato. Pubblicate solo le porte 80 e 443 di Caddy. PostgreSQL e NATS solo sulla rete interna, NATS senza autenticazione. Contenitori dei servizi con utente non privilegiato. Versioni fissate per PostgreSQL, NATS, Caddy e ngrok. Volumi persistenti per database, NATS, CA di Caddy e chiavi di Data Protection. ngrok e sincronizzazione Strava spenti finché l'utente non li abilita.
**Rationale:** Proposte dall'agente e confermate dall'utente il 2026-12-28.
**Alternatives considered:** non discusse singolarmente.
**Consequences:** Chi accede alla rete interna di Docker accede a NATS senza credenziali.

### DEC-012: La radice della CA la genera lo script dei segreti
**Decision:** Lo script dei segreti genera la radice della CA, Caddy la usa, e i servizi la trovano con `SSL_CERT_DIR` insieme alle radici di sistema.
**Rationale:** Servizi e dispositivi hanno il certificato prima del primo avvio, e la CA non si perde con il volume di Caddy.
**Alternatives considered:** radice creata da Caddy nel suo volume (ordine di avvio e permessi da risolvere).
**Consequences:** La chiave della CA è un segreto in più da custodire e copiare. Completa DEC-002 e DEC-007.

### DEC-013: Un file per chiave di configurazione
**Decision:** I servizi leggono i segreti da `/run/secrets` con il provider a un file per chiave di ASP.NET, ignorando i file vuoti; cartella dei segreti 0700, file 0644.
**Rationale:** Nessun pacchetto nuovo; i file vuoti permettono i segreti facoltativi; la cartella chiusa protegge i file leggibili dagli utenti non privilegiati dei contenitori.
**Alternatives considered:** variabili `*_FILE` lette a mano; proprietario dei file uguale all'utente del contenitore (richiede `sudo`).
**Consequences:** Il nome del file nel contenitore è la chiave di configurazione, con `__` al posto di `:`.

### DEC-014: Password dei ruoli in produzione con uno script aggiuntivo
**Decision:** Uno script di init aggiuntivo esegue `ALTER ROLE` dopo `01-schemas.sql`, che resta invariato.
**Rationale:** Sviluppo e test di integrazione usano lo stesso script di oggi.
**Alternatives considered:** parametrizzare `01-schemas.sql`.
**Consequences:** Vale solo alla creazione del volume.

### DEC-015: Migrazione e salute come sottocomandi
**Decision:** `migrate` e `healthcheck` sono sottocomandi dell'applicazione.
**Rationale:** Le immagini non hanno bisogno di shell né di curl.
**Alternatives considered:** immagini con shell e curl; contenitore di migrazione separato.
**Consequences:** Codice condiviso in `ServiceDefaults`.

### DEC-016: Proxy attendibili con indirizzi fissi
**Decision:** Caddy e gateway hanno indirizzi fissi nella rete di compose e sono dichiarati proxy attendibili; il gateway chiama `identity` direttamente; il sito interno di Caddy sta sulla porta 8443, non pubblicata.
**Rationale:** Conserva l'indirizzo del client per il limite di richieste e tiene i percorsi interni irraggiungibili dalla rete di casa.
**Alternatives considered:** fidarsi di un'intera rete (modifica a identity); passare da Caddy anche per il gateway (perde l'indirizzo del client); sito interno sulla 443 (raggiungibile scegliendo il nome).
**Consequences:** La sottorete di compose è fissata e può collidere con reti esistenti: va resa modificabile.
