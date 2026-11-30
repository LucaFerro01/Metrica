# Requirements: Identity: registrazione, login e token al posto dell'identità di sviluppo fissa

## Goal

Un utente reale si registra e accede dal web (con email e password o con Strava), il gateway tiene la sessione al posto del browser, i servizi riconoscono l'utente dal token e ogni utente vede solo i propri dati. L'utente fisso `Dev:UserId` resta solo come scorciatoia esplicita per lo sviluppo e i test.

## Current state

Verificato nel repository:

- Non esiste il servizio `identity`: solo il README, lo schema `identity` e il ruolo `identity_svc` creati dallo script di inizializzazione del database, e il prefisso `identity.>` riservato nello stream `EVENTS`.
- `Metrica.ServiceDefaults` registra l'autenticazione dei servizi con `AddDevelopmentIdentity`: in `Development` ogni richiesta è l'utente fisso `Dev:UserId` (oggi scritto in `appsettings.Development.json` di ingestion e activities); altrove lo schema è `Deny` e ogni richiesta protetta riceve 401. `GetUserId` legge solo il claim `sub` in formato UUID.
- Il gateway (YARP) toglie dalle richieste le intestazioni di identità (`X-User*` e simili) e il parametro `userId`, **non aggiunge identità** e lascia passare `Authorization` invariata. Non ha cookie, sessione né protezione CSRF.
- `POST /uploads` ha `DisableAntiforgery()` esplicito: oggi un form di un altro sito verso `localhost:5080` è possibile (ARCHITECTURE/06-security.md).
- Il web (React, Vite) non ha accesso, né pagine di login, né gestione del 401; le chiamate vanno a `/api/*`, instradate al gateway.
- Strava non è integrato in nessuna forma.

## Target state

- Servizio `identity` con ASP.NET Core Identity (utenti e password) e OpenIddict (server OAuth/OIDC), schema `identity`.
- Il gateway è il client OIDC (backend for frontend): esegue il login con codice di autorizzazione e PKCE, conserva i token sul server e dà al browser solo un cookie di sessione `HttpOnly`.
- Per ogni chiamata `/api/*` il gateway aggiunge `Authorization: Bearer` dalla sessione; `ingestion` e `activities` validano il token da sé (firma, issuer, audience, scadenza) e leggono l'utente solo da `sub`.
- Pagine React di registrazione, accesso, profilo e uscita; accesso anche con Strava, con i token Strava conservati cifrati.
- Il rilievo CSRF aperto del gateway è chiuso.

## Actors

- Utente (atleta) che usa il web.
- Gateway, `identity`, `ingestion`, `activities` (servizi).
- Strava (provider OAuth 2 esterno).
- Sviluppatore (avvio locale, test, configurazione dei segreti).

## In scope

- Servizio `identity` (progetto, schema, migrazione, health, avvio locale).
- Registrazione, accesso, uscita, cambio password, profilo base con email e password aggiungibili a un account nato da Strava.
- Accesso con Strava; collegamento e scollegamento di Strava dal profilo; conservazione cifrata dei token Strava.
- Emissione e rotazione dei token (OpenIddict) e validazione nei servizi esistenti.
- Sessione BFF nel gateway, rinnovo dei token, protezione CSRF.
- Pagine e protezione delle rotte nel web.
- Eventi `UserRegistered`, `ConnectionLinked`, `ConnectionRevoked` pubblicati con outbox.
- Limitazione dei tentativi, blocco temporaneo e privacy dei log.
- Script di avvio, guida, documentazione dell'architettura, test automatici e CI.

## Out of scope

- Ruolo allenatore e permessi tra utenti (decisione aperta, feature a parte).
- Verifica dell'email, reset della password via email e cancellazione dell'account (quindi niente invio di email e niente `UserDeleted`).
- Autenticazione a due fattori ed elenco o revoca manuale delle sessioni.
- Guscio nativo Capacitor (T21).
- Sincronizzazione delle attività da Strava (usa i token conservati, ma è una feature a parte) e integrazione Zepp.
- Servizi nei contenitori, TLS e pubblicazione.
- Migrazione dei dati dell'utente fisso di sviluppo verso un utente reale.

## Functional and technical requirements

### Servizio e account

- **REQ-001:** Esiste il servizio `identity` come progetto .NET (`Metrica.Identity`, `net10.0`) con ASP.NET Core Identity e OpenIddict; usa solo lo schema `identity` con il ruolo `identity_svc` già esistenti; in Development ascolta solo su `127.0.0.1:5083`; espone `/health/live` e `/health/ready` come gli altri servizi.
- **REQ-002:** La registrazione richiede email, password e nome visualizzato (1–60 caratteri dopo il taglio degli spazi); l'email è unica senza distinguere le maiuscole e viene salvata normalizzata; un'email già usata dà un errore esplicito.
- **REQ-003:** La password deve avere da 12 a 128 caratteri, senza regole di composizione; è conservata solo come hash lento con sale (algoritmo standard di ASP.NET Core Identity) e mai restituita né registrata.
- **REQ-004:** L'accesso con email e password risponde con lo stesso errore, nel testo e nello stato, per email sconosciuta e password errata; dopo 5 tentativi falliti consecutivi l'account è bloccato per 15 minuti (anche con la password giusta) e la risposta resta generica.
- **REQ-005:** L'uscita termina la sessione del gateway, la sessione di `identity` e revoca il refresh token della sessione; dopo l'uscita `/api/*` risponde 401.
- **REQ-006:** Il cambio password richiede la password attuale, applica REQ-003 e revoca tutti i refresh token dell'utente, comprese le altre sessioni.
- **REQ-007:** Il profilo mostra e permette di cambiare il nome visualizzato; espone id, nome, email (assente per gli account nati da Strava), se esiste una password e se Strava è collegato.
- **REQ-008:** Un account nato da Strava può aggiungere email e password dal profilo, con le regole di REQ-002 e REQ-003.

### Strava

- **REQ-009:** L'accesso con Strava usa OAuth 2 con codice di autorizzazione, parametro `state` verificato e gli scope `read,activity:read_all`; al primo accesso crea un utente senza email né password, identificato dall'id atleta Strava, con nome visualizzato preso da Strava; agli accessi successivi riconosce lo stesso utente.
- **REQ-010:** Un utente con sessione può collegare Strava al proprio account dal profilo; un id atleta già collegato a un altro utente è rifiutato senza modificare nulla (il callback riporta al profilo con `?error=strava-already-linked`; correzione del 2026-11-30: il testo originale diceva «409», vedi T13b in `context.md`).
- **REQ-011:** Un utente può scollegare Strava solo se ha un altro modo per accedere (password impostata); lo scollegamento cancella i token Strava conservati. Altrimenti è rifiutato con un errore chiaro.
- **REQ-012:** I token Strava (access, refresh, scadenza, scope) sono conservati cifrati a riposo con una chiave che non sta né nel database né nel repository; non sono mai restituiti da nessuna API, mai inviati al browser, mai registrati nei log e non sono leggibili dagli altri servizi (schema e ruoli già isolati).
- **REQ-013:** Client id e client secret di Strava vengono solo dalla configurazione o dai segreti dello sviluppatore; se mancano l'accesso con Strava risulta non disponibile (il pulsante non compare) e tutto il resto funziona.

### Token e servizi

- **REQ-014:** `identity` emette access token JWT firmati con validità massima di 15 minuti, con `sub` uguale all'id utente (UUID) e audience per ciascuna API; i refresh token sono ruotati a ogni uso e il riuso di un refresh token già ruotato revoca tutti i token della stessa sessione.
- **REQ-015:** `ingestion` e `activities` validano da sé ogni access token (firma con le chiavi pubbliche di `identity`, issuer, audience, scadenza) e ricavano l'utente solo da `sub`; token assente, scaduto, con firma o audience errate, o con algoritmo `none` → 401. Non si fidano di intestazioni o parametri che dichiarano un'identità.
- **REQ-016:** In Development l'identità fissa è attiva solo se `Dev:UserId` è configurato esplicitamente: la configurazione di sviluppo di ingestion e activities non lo imposta più, i test lo impostano come oggi. Fuori da Development l'identità fissa non esiste (garanzia attuale invariata, con i suoi test).
- **REQ-017:** Le chiavi di firma e di cifratura di OpenIddict non sono nel repository: in Development sono create e conservate localmente fuori dal repository, altrove vengono dalla configurazione.

### Gateway (BFF)

- **REQ-018:** Il gateway esegue il login OIDC come client riservato (codice e PKCE), conserva access e refresh token solo sul server e dà al browser soltanto un cookie di sessione `HttpOnly` e `SameSite`, con `Secure` quando si serve su HTTPS; nessun token raggiunge il JavaScript, un URL o lo storage del browser.
- **REQ-019:** Il gateway espone gli endpoint per avviare il login, completare il ritorno, uscire e leggere la sessione corrente (200 con id e nome visualizzato, oppure 401).
- **REQ-020:** Ogni richiesta `/api/*` richiede una sessione valida: il gateway aggiunge `Authorization: Bearer` con il token della sessione, lo rinnova con il refresh token prima o alla scadenza (una sola richiesta di rinnovo per sessione alla volta) e risponde 401 se la sessione non c'è o non è rinnovabile. L'intestazione `Authorization` e i cookie inviati dal client verso i servizi vengono scartati; restano scartate le intestazioni e il parametro `userId` già previsti.
- **REQ-021:** Le richieste con metodo non sicuro (POST, PUT, PATCH, DELETE) verso `/api/*` e verso gli endpoint di `identity` esposti dal gateway richiedono un'intestazione personalizzata obbligatoria; senza, 403 anche con cookie valido. Il web la invia su ogni chiamata, compreso l'upload.

### Web

- **REQ-022:** Il web ha le pagine Accedi (con il pulsante «Accedi con Strava» solo se disponibile), Registrati e Profilo (nome, cambio password, aggiunta di email e password, collegamento e scollegamento di Strava) e il comando Esci; testi in italiano, tema chiaro e scuro, usabili a 375 px e a 1280 px, con etichette e messaggi di errore associati ai campi come il resto del web.
- **REQ-023:** Tutte le pagine esistenti richiedono la sessione: chi non l'ha viene portato alla pagina di accesso e, dopo l'accesso, torna alla pagina richiesta; un 401 su una chiamata `/api/*` riporta all'accesso senza mostrare dati dell'utente precedente.

### Eventi, sicurezza e privacy

- **REQ-024:** `identity` pubblica con outbox e `Nats-Msg-Id` `UserRegistered` (id utente, istante, metodo `password` o `strava`), `ConnectionLinked` e `ConnectionRevoked` (id utente, provider) sui subject `identity.user.registered`, `identity.connection.linked`, `identity.connection.revoked`, definiti in `Metrica.Contracts`; i payload non contengono email, nome, password né token. Nessun consumatore in questa feature.
- **REQ-025:** Gli endpoint di registrazione e accesso hanno una limitazione per indirizzo IP (al massimo 10 richieste al minuto, 429 oltre) in aggiunta al blocco di REQ-004.
- **REQ-026:** Nei log dei quattro servizi (gateway, identity, ingestion e activities) non compaiono mai password, token (nostri e Strava), codici di autorizzazione, `state`, secret né indirizzi email.
- **REQ-027:** Gli errori degli endpoint di `identity` sono `ProblemDetails` con `type` `urn:metrica:problem:<codice>`; nessun messaggio rivela se un'email esiste durante l'accesso.
- **REQ-028:** Le nuove tabelle di `identity` sono create da una migrazione EF che tocca solo lo schema `identity` (approvazione esplicita come da policy del progetto); nessuna modifica agli schemi di `ingestion` e `activities`.

### Esecuzione, test e documentazione

- **REQ-029:** `scripts/dev.ps1` e `scripts/dev.sh` avviano e fermano anche `identity` (porta 5083) e controllano la porta occupata e la salute come per gli altri servizi; `docs/getting-started.md` descrive come registrare l'app Strava (dominio di callback `localhost`), dove mettere client id e secret e come fare il primo accesso.
- **REQ-030:** Le suite esistenti restano verdi; i test di integrazione usano token veri di `identity` e coprono l'isolamento tra due utenti reali attraverso gateway, ingestion e activities; l'accesso con Strava è provato con un provider OAuth finto in test e a mano con Strava vera.
- **REQ-031:** La documentazione descrive ciò che esiste: ADR sull'approccio (ASP.NET Core Identity + OpenIddict, BFF), `ARCHITECTURE/01-services`, `02-communication`, `03-data`, `04-frontend`, `06-security`, README di `identity` e del gateway, README radice; la CI di GitHub Actions resta verde.

## Acceptance scenarios

### AC-001: Registrazione e primo accesso
- **Given** un visitatore senza account
- **When** compila Registrati con email, nome e una password di 12 caratteri
- **Then** vede il proprio elenco attività vuoto con il nome nel menu, l'account esiste in `identity` e l'hash della password non è la password.

### AC-002: Accesso errato e blocco
- **Given** un account esistente
- **When** si accede con email sconosciuta e con password errata
- **Then** le due risposte sono identiche; dopo 5 tentativi falliti anche la password giusta è rifiutata per 15 minuti con la stessa risposta generica.

### AC-003: Sessione protetta nel browser
- **Given** un browser senza sessione
- **When** apre qualsiasi pagina del web o chiama `GET /api/activities`
- **Then** viene portato alla pagina di accesso (l'API risponde 401); dopo l'accesso il cookie è `HttpOnly`, `document.cookie`, `localStorage` e `sessionStorage` non contengono token, e si torna alla pagina richiesta.

### AC-004: Isolamento tra due utenti reali
- **Given** due utenti registrati A e B
- **When** A carica un file GPX attraverso il gateway
- **Then** A lo vede in elenco e nel dettaglio, B no (elenco vuoto, dettaglio 404), e un `userId` o un'intestazione di identità ostili non cambiano nulla.

### AC-005: Rinnovo e riuso del refresh token
- **Given** una sessione con access token scaduto
- **When** il web chiama `/api/activities`
- **Then** il gateway rinnova il token e la chiamata riesce; se un refresh token già ruotato viene riusato, la sessione è revocata e le chiamate successive danno 401.

### AC-006: I servizi rifiutano i token non validi
- **Given** `ingestion` e `activities` raggiunti direttamente
- **When** si invia un token scaduto, con firma errata, con audience errata, con algoritmo `none`, oppure nessun token
- **Then** la risposta è 401 in tutti i casi, anche con `X-User-Id` o `userId` presenti.

### AC-007: Protezione CSRF
- **Given** una sessione valida
- **When** si invia `POST /api/ingestion/uploads` con il cookie ma senza l'intestazione obbligatoria
- **Then** la risposta è 403 e nulla viene salvato; con l'intestazione l'upload riesce (202).

### AC-008: Accesso con Strava
- **Given** un provider OAuth finto al posto di Strava (a mano: Strava vera)
- **When** un nuovo atleta accede con Strava
- **Then** nasce un utente senza email né password con il nome preso da Strava; un secondo accesso dello stesso atleta dà lo stesso utente; nel database i token Strava non compaiono in chiaro; se l'atleta nega il consenso o `state` non coincide, nessun utente né sessione viene creato.

### AC-009: Collegare e scollegare Strava
- **Given** un utente con password e un altro utente che ha già collegato un certo atleta Strava
- **When** il primo prova a collegare quell'atleta
- **Then** il collegamento è rifiutato senza modifiche (redirect a `/profilo?error=strava-already-linked`; testo originale: 409, corretto il 2026-11-30 con T13b); collegandone uno libero riesce (e viene pubblicato `ConnectionLinked`); scollegandolo con la password impostata riesce e cancella i token, mentre un account nato da Strava senza password non può scollegarlo.

### AC-010: Cambio password
- **Given** un utente con due sessioni aperte
- **When** cambia la password dalla prima
- **Then** la seconda sessione non è più rinnovabile, il nuovo accesso funziona con la nuova password e non con la vecchia; una password sotto 12 caratteri o con quella attuale errata è rifiutata.

### AC-011: Uscita
- **Given** un utente con sessione
- **When** esce
- **Then** il cookie di sessione è eliminato, `/api/*` risponde 401 e il refresh token non è più utilizzabile.

### AC-012: Identità di sviluppo
- **Given** un servizio avviato in Development
- **When** `Dev:UserId` non è configurato / è configurato / il servizio gira fuori da Development
- **Then** le richieste senza token sono rifiutate (401) / sono l'utente fisso come oggi / l'identità fissa non esiste e restano valide le garanzie attuali.

### AC-013: Eventi senza dati personali
- **Given** NATS attivo
- **When** un utente si registra e collega Strava
- **Then** sullo stream `EVENTS` compaiono esattamente un `UserRegistered` e un `ConnectionLinked` con solo i campi previsti; con NATS fermo i messaggi restano nell'outbox e partono al ritorno.

### AC-014: Privacy dei log
- **Given** il rilevatore di segreti usato nei test
- **When** si eseguono tutti i precedenti scenari
- **Then** nei log dei servizi non compaiono password, token, codici, `state`, secret né indirizzi email.

### AC-015: Avvio da zero
- **Given** un clone pulito e il segreto Strava non configurato
- **When** si segue `docs/getting-started.md` con `scripts/dev.ps1`
- **Then** partono infrastruttura, i quattro servizi e il web; si può registrarsi e accedere con email; l'accesso con Strava non compare; con i segreti configurati compare e funziona.

### AC-016: Suite e CI
- **Given** il ramo della feature
- **When** si eseguono build, test .NET, test web e la CI di GitHub
- **Then** tutto è verde, comprese le suite già esistenti.

## Constraints

- ASP.NET Core Identity + OpenIddict per `identity` (scelta confermata); BFF nel gateway; pagine nel web React: scelte confermate dall'utente.
- Il servizio rispetta le regole del progetto: un servizio per progetto, `Metrica.ServiceDefaults`, `Metrica.Messaging` per l'outbox, `Metrica.Contracts` per gli eventi, `net10.0` con SDK 11, avvisi come errori.
- Le migrazioni richiedono approvazione esplicita (policy `migrations: approval`); nessuna migrazione applicata a mano.
- Nessun segreto nel repository (chiavi OpenIddict, chiave di cifratura dei token, client secret di Strava).
- Interfaccia e documentazione in italiano; il web resta usabile su telefono e desktop.
- Il gateway e il web in sviluppo restano sulla stessa origine (proxy di Vite), senza CORS.
- Azioni umane previste: registrare l'app Strava e fornire client id e secret; approvare la migrazione di `identity`.

## Edge cases

- Strava rifiuta o annulla il consenso, restituisce 429 o è irraggiungibile durante l'accesso: nessuna sessione, errore comprensibile, ritenta possibile.
- Lo stesso atleta Strava prova ad accedere mentre ha già un account collegato a email: stesso utente, nessun duplicato.
- Registrazione concorrente con la stessa email: una sola riesce (indice univoco), l'altra riceve l'errore previsto.
- Email con maiuscole o spazi: normalizzata prima del confronto; password molto lunga (oltre 128): rifiutata prima dell'hash.
- Più richieste contemporanee con token scaduto sulla stessa sessione: un solo rinnovo.
- Sessione scaduta durante un upload già in corso: l'upload in corso non viene interrotto dal gateway, quello successivo riceve 401.
- Orologi non allineati tra servizi: tolleranza di scadenza breve e dichiarata.
- Un accesso con Strava per un atleta il cui nome contiene caratteri non validi o è vuoto: nome visualizzato di ripiego.

## Assumptions

- Le registrazioni sono aperte a chiunque (nessun invito).
- I valori numerici sopra (15 minuti, 12 caratteri, 5 tentativi, 15 minuti di blocco, 10 richieste al minuto) sono un punto di partenza e si possono cambiare nel piano con motivazione.
- [Da verificare con la documentazione di Strava] Un'app Strava non ancora approvata può avere un numero molto limitato di atleti collegati: per ora basta la prova con il proprietario dell'app; l'apertura a più utenti richiede l'approvazione di Strava, fuori da questa feature.
- Strava accetta `localhost` come dominio di callback per le app in sviluppo [da verificare].
- Lo sviluppo gira su `http://localhost` senza TLS: il flag `Secure` del cookie vale solo servendo su HTTPS.
- I dati dell'utente fisso di sviluppo (attività già importate) non vengono migrati: chi vuole riprovare ricarica i file.

## Open questions

- Nessuna domanda bloccante. Restano da decidere nel piano: la durata della sessione del gateway, il meccanismo di cifratura e custodia della chiave (ad esempio Data Protection o chiave simmetrica da segreti), la gestione delle chiavi di OpenIddict e la forma esatta dell'intestazione anti-CSRF.
