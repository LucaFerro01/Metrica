# 06 · Sicurezza e privacy

## Stato

Dal 2026-11-30 esistono il servizio `identity`, la sessione BFF nel gateway e la validazione dei token nei servizi ([ADR 0009](adr/0009-autenticazione-identity-openiddict.md)). Ciò che c'è, verificato dal codice e dai test, e ciò che invece è **previsto** o **[Ipotesi]** nelle sezioni sotto (vocabolario in [README](README.md#come-si-usa-questa-cartella)):

| Aspetto | Stato reale |
|---|---|
| Identità | `ingestion` e `activities` validano il JWT Bearer firmato da `identity` (`AddServiceAuthentication`: RS256, issuer e audience esatti, `typ` `at+jwt`, tolleranza 30 s; DEC-007, DEC-020). Fuori da `Development` senza sezione `Auth` lo schema è `Deny` (sempre **401**), mai accesso per una configurazione mancante; una sezione `Auth` non valida fa fallire l'avvio in ogni ambiente. L'identità fissa `Dev:UserId` esiste **solo** se è impostata a mano in `Development` (gli script e gli `appsettings` non la impostano) e fuori da `Development` è ignorata (DEC-008, REQ-016). `IsDevelopment()` non distingue le maiuscole: `ASPNETCORE_ENVIRONMENT` non va mai impostata a `Development` in produzione |
| `userId` | I servizi lo leggono **solo dal principal** (`GetUserId`, rigido: UUID formato `D` non vuoto, un solo claim `sub`), mai da corpo, query o intestazioni; un campo `userId` nel form, nella query o in un'intestazione è ignorato (DEC-006) |
| Confine d'identità del gateway | Il gateway toglie l'identità dichiarata dal client (REQ-021): intestazioni `X-User*`, `X-Auth*`, `X-Identity*`, `X-Claim*`, `X-Principal*`, `X-Authenticated*` e alcune `X-Forwarded-*`/`Remote-User`, più il parametro di query `userId` (anche ripetuto o con il nome codificato) su tutte le rotte; l'elenco non è esaustivo, ma i backend non leggono quelle intestazioni. Verso `ingestion` e `activities` scarta anche `Authorization`, `Proxy-Authorization` e tutti i cookie del client (`CredentialBoundary`) e aggiunge il Bearer della sessione; verso `identity` lascia passare solo i cookie `metrica.identity`, `metrica.external` e `.AspNetCore.Correlation.Strava.*` |
| Sessione e cookie | Il browser ha solo il cookie `metrica.session` del gateway (`HttpOnly`, `SameSite=Lax`, `Secure` se la richiesta è https o `Bff:PublicOrigin` è https; valore = id casuale da 256 bit, scadenza assoluta 14 giorni). Access e refresh token stanno in memoria nel gateway, mai nel browser (REQ-018). `identity` ha il proprio cookie `metrica.identity` (`HttpOnly`, `SameSite=Lax`, 14 giorni scorrevoli, verifica dello `security_stamp` a ogni richiesta). Senza sessione le rotte dei servizi rispondono 401 a corpo vuoto |
| CSRF | **Chiuso** (DEC-011): ogni metodo diverso da GET, HEAD e OPTIONS verso `/api/*` senza `X-Metrica-Csrf: 1` riceve 403 (`urn:metrica:problem:csrf-required`) prima di autenticazione, limite del corpo e proxy; nessun CORS, quindi un form di un altro sito non può impostare l'intestazione. `SameSite=Lax` è il secondo strato. I `GET /external/*` di `identity` non hanno protezione propria: reggono `SameSite=Lax` e lo `state` legato al cookie di correlazione |
| Accesso e password | Password da 12 a 128 caratteri (hasher predefinito di ASP.NET Core Identity), blocco dopo 5 tentativi falliti per 15 minuti, limite di 10 richieste al minuto per indirizzo e per endpoint su registrazione, accesso e cambio password, risposta identica per email sconosciuta, password errata e account bloccato. PKCE `S256` obbligatorio, refresh token con rotazione e revoca dell'autorizzazione al riuso; il cambio password revoca tutti i token dell'utente |
| Token Strava | `access_token` e `refresh_token` cifrati a riposo con AES-256-GCM (`TokenProtector`, chiave da configurazione e mai nel database né nel repository; in Development in un file fuori dal repository); in chiaro solo in memoria durante la richiesta, mai in cookie, risposte, eventi o log (REQ-012). Provato anche cercando i valori in tutto lo schema, in chiaro e in esadecimale |
| Isolamento tra utenti | Ogni query di `ingestion` e `activities` è filtrata per `userId`; un'attività altrui risponde 404 come un id inesistente (AC-007, test in ogni servizio e negli scenari di integrazione) |
| Isolamento tra servizi | Un ruolo di database per servizio, con permessi solo sul proprio schema (AC-008, errore `42501` in entrambe le direzioni, anche sui chunk della hypertable); nessun ruolo ha `CREATE` su `public` |
| Limiti di dimensione e parsing | Limite del corpo del gateway (32 MiB più 1 MiB) e di `ingestion` (`Upload:MaxBytes`, 32 MiB); `XmlReader` indurito per il GPX (nessun DTD né resolver, profondità massima 32); tetti su punti (100.000), giri e sessioni; valori fuori scala trattati come assenti; tempo massimo di parsing (422 allo scadere); corpo multipart letto in streaming con tre tetti; nessuna esecuzione dei file. Il parsing avviene nello stesso processo, non è isolato |
| Privacy dei log | Nei log niente coordinate, frequenza cardiaca, contenuto o nome dei file, valori di query e intestazioni (REQ-034): provato con provider di log a livello `Trace` (`LogPrivacyTests`, `AuthLogPrivacyTests`) e, con i quattro servizi veri, dal rilevatore di fughe che a fine di ogni scenario d'integrazione cerca nei log JWT, email, password e token Strava (anche in altre forme). Nei log di autenticazione non compaiono token, codici, `state`, segreti né l'id di sessione (le categorie `OpenIddict`, `Microsoft.AspNetCore.Authentication` e `Microsoft.IdentityModel` restano almeno a `Warning`). `Microsoft.AspNetCore.Hosting.Diagnostics` è a `Warning`, `Yarp.ReverseProxy` a `Warning`, le query EF a `Warning`, nessun `EnableSensitiveDataLogging` (una guardia di repository lo vieta) |
| Esposizione di rete | Solo `127.0.0.1`/`localhost`: servizi, gateway e web per configurazione, PostgreSQL e NATS per `deploy/compose.yaml` (DEC-009). Il dev server non va esposto con `--host`: i `redirect_uri` e i cookie valgono solo per `http://localhost:5173` |
| Segreti | Nessun segreto nel repository; password e secret `dev_only_*` di sola sviluppo (anche `dev_only_gateway_secret`), NATS senza autenticazione. Fuori da `Development` sono obbligatori e vengono da segreti o variabili d'ambiente: le chiavi RSA di firma e di cifratura (`Identity:SigningKeyPem`, `Identity:EncryptionKeyPem`), la chiave dei token Strava (`Identity:TokenEncryption`), il secret del client del gateway (almeno 32 caratteri, mai `dev_only_*`). Il Client ID e il secret di Strava stanno in `dotnet user-secrets` o in variabili d'ambiente. In Development le chiavi si generano una volta in file fuori dal repository (`%LOCALAPPDATA%\Metrica\identity-dev`) |

**Limiti noti** (non risolti; quelli di `identity` e della sessione in [ADR 0009](adr/0009-autenticazione-identity-openiddict.md)):

- `AllowedHosts` è `*` in tutti e quattro i servizi e il gateway non restringe l'`Host`: **DNS rebinding** locale possibile (mitigazione: `AllowedHosts` ristretto a `localhost;127.0.0.1`, che non ferma il CSRF, già chiuso dall'intestazione `X-Metrica-Csrf`).
- **Sessioni in memoria:** riavviare il gateway disconnette gli utenti; oltre `Bff:Session:MaxSessions` (10.000) si espellono le più vecchie e il refresh token di una sessione espulsa, scaduta o sostituita non viene revocato (scade dopo 14 giorni).
- **Access token non revocabili:** un token emesso vale fino alla scadenza (10 minuti predefiniti, massimo configurabile 15, più 30 s di tolleranza), anche dopo uscita o cambio password.
- Nessun ruolo allenatore, nessuna verifica dell'email, nessun reset della password, nessuna cancellazione dell'account (`UserDeleted` non esiste), nessuna 2FA.
- `oidc_authorizations` e `oidc_tokens` crescono senza potatura; `/connect/token` e `/connect/revocation` non hanno un limite di richieste proprio; `GET /connect/logout` senza `id_token_hint` chiude la sessione di `identity` (uscita forzata da un altro sito, impatto basso).
- Con più istanze di `identity` il key ring della Data Protection (`state` e cookie di correlazione di Strava) va condiviso. Con `identity` su un'altra macchina serve TLS sul canale interno (oggi http solo su loopback, DEC-020, DEC-022) e va aggiornata la lista `Identity:TrustedProxies`.
- **Strava:** `identity` non rinnova né usa ancora i token Strava e lo scollegamento non chiama la revoca presso Strava; lo scope salvato è quello dichiarato da Strava nella risposta del token (verificato con Strava vera il 2026-11-30: `activity:read_all read`, separato da spazi), ma non è provato il caso di un permesso tolto dall'utente; una applicazione Strava non approvata è, di norma, utilizzabile solo dal proprietario.
- La rotta del gateway verso `ingestion` è `/api/ingestion/{**remainder}` e quindi espone anche le `/health/*` di `ingestion` (e, in `Development`, il suo `/openapi/v1.json`), senza dati sensibili; i metodi HTTP non sono ristretti; nessuna prova con TLS o HTTP/2; il percorso con l'id dell'attività compare nello scope dei log `Information`; nessun limite di concorrenza sugli upload (circa 3 volte la dimensione del file in memoria per richiesta). Le tracce OpenTelemetry registrano `url.query` secondo le note di T03 (non riverificato qui): nessun endpoint attuale mette dati personali nella query. Il 413 di un file grande attraverso il gateway non è leggibile dal browser. Dettagli nei README di [`gateway`](../src/services/gateway/README.md), [`identity`](../src/services/identity/README.md) e [`ingestion`](../src/services/ingestion/README.md).

## Autenticazione

Realizzata con `identity` (ASP.NET Core Identity + OpenIddict) e sessione BFF nel gateway, secondo [ADR 0009](adr/0009-autenticazione-identity-openiddict.md):

- **Accesso** con email e password o con **Strava** (account creato al primo accesso, senza email né password); registrazione, accesso, uscita, cambio password e profilo base. Pagine nel web (`/accedi`, `/registrati`, `/profilo`) che parlano con `/api/identity/*`.
- **`identity` emette** access token JWT RS256 (10 minuti, non cifrati, `typ` `at+jwt`, audience `metrica-ingestion` e `metrica-activities`, claim `sub` e `name`, mai l'email) e refresh token da 14 giorni **ruotati a ogni uso**: il riuso di un token già ruotato (oltre 30 s di tolleranza) revoca la catena e l'autorizzazione. Codice di autorizzazione con **PKCE `S256` obbligatorio**.
- **Il gateway è il client OIDC** `metrica-gateway` (riservato): tiene access e refresh token in memoria, rinnova l'access token 60 s prima della scadenza (una sola richiesta di rinnovo per sessione) e li invia ai servizi come Bearer. Nessun token raggiunge il browser: né `localStorage` né `document.cookie`.
- **I servizi validano il token** localmente con le chiavi pubbliche di `identity`, lette dall'indirizzo interno `Auth:BackchannelAddress` (https o loopback fuori da Development) con un gestore di chiavi nostro (ricarica se compare un `kid` sconosciuto, tetto di 1 MiB, rifiuto di chiavi RSA sotto 2048 bit). Un token senza `typ` `at+jwt`, con audience o issuer diversi o con `sub` non UUID dà 401.
- **Chiavi:** firma e cifratura da PEM in configurazione fuori da Development (obbligatorie); in Development file generati una volta fuori dal repository.
- **Uscita:** `POST /api/bff/logout` revoca il refresh token della sessione e la rimuove; `POST /api/identity/account/logout` cancella solo il cookie di `identity` (le altre sessioni restano valide); il web esegue prima l'uno e poi l'altro. Il **cambio password** revoca tutti i token dell'utente e chiude la sessione corrente.

Non realizzati: ruolo allenatore, verifica dell'email, reset della password, cancellazione dell'account, 2FA (vedi *Limiti noti*).

## Autorizzazione

- Ogni dato appartiene a un `userId`; ogni query filtra per l'utente autenticato. È una regola da testare **per ogni endpoint** (un utente non deve mai leggere dati altrui): realizzata e provata per gli endpoint di `ingestion` e `activities` esistenti (vedi *Stato*); l'utente viene sempre dal `sub` del token validato.
- Ruoli: nessuno (il modello di `identity` non ha ruoli, tutti gli utenti sono atleti). Un ruolo `coach` (che vede i dati di più atleti con consenso) è una possibile evoluzione che richiede un modello di condivisione esplicito.

## Token dei servizi esterni

- I token OAuth di Strava sono **cifrati a riposo** con AES-256-GCM (`TokenProtector`, tabella `identity.strava_connections`, contesto = utente e tipo di token, `key_id` accanto al dato per la rotazione manuale) con una chiave fuori dal database e dal repository. *Realizzato e provato.* In chiaro vivono solo in memoria durante la richiesta di accesso; nessun endpoint, evento o log li riporta. L'accesso da parte di un connettore di `ingestion` è **previsto**; quelli di Zepp non esistono.
- Scadenza e rinnovo: `identity` salva `expires_at` ma **non rinnova né usa ancora** i token (nessun connettore). Lo scollegamento dal profilo (richiede una password sull'account) cancella i token locali e pubblica `ConnectionRevoked`, senza chiamare la revoca presso Strava; la revoca da parte di Strava e lo stop della sincronizzazione sono **previsti**.
- Ambiti: `read,activity:read_all`, unica voce non configurabile. Strava può concedere un insieme diverso: il servizio salva lo scope dichiarato da Strava nella risposta del token (provato con Strava vera, ma non il caso di un permesso tolto dall'utente).

## Webhook

- Verifica del token di sottoscrizione richiesto da Strava.
- Il corpo del webhook **non è considerato affidabile**: contiene solo identificativi; i dati si scaricano dall'API con il token dell'utente.
- Deduplicazione e limite di richieste per evitare abusi.

## Dati personali (GDPR)

I dati di allenamento (frequenza cardiaca, peso, posizione) possono essere dati relativi alla salute e vanno trattati con cautela.

- **Minimizzazione:** si conserva ciò che serve alle funzioni.
- **Cancellazione:** `UserDeleted` fa cancellare i dati da tutti i servizi, compresi file grezzi e copie locali.
- **Portabilità:** esportazione dei dati dell'utente in formato aperto (JSON e file FIT/GPX originali).
- **Posizione:** possibilità di nascondere l'inizio e la fine dei percorsi (zone private), come fa Strava.
- **Registri:** nei log niente token, nessuna coordinata, nessun dato sanitario. *Realizzato e provato per i servizi attuali* (REQ-034, vedi *Stato*); i file grezzi non sono conservati (si salvano solo nome e dimensione del file nel registro dei caricamenti).
- **Backup:** soggetti alla stessa politica di conservazione.

## Sicurezza della catena di build

- Dipendenze controllate (audit di NuGet e pnpm), aggiornamenti regolari.
- Immagini minime, utente non privilegiato, nessun segreto nelle immagini.
- Scansione delle immagini nella pipeline **[Ipotesi]**.

## Minacce principali da tenere presenti

| Minaccia | Mitigazione |
|---|---|
| Un utente legge dati di un altro | Filtro per `userId` ovunque, test dedicati (realizzato per `ingestion` e `activities`) |
| Furto dei token Strava | Cifratura a riposo con chiave fuori dal database (realizzato), ambiti minimi, scollegamento che cancella i token locali; revoca presso Strava prevista |
| Webhook falsi | Token di verifica, nessuna fiducia nel corpo |
| Furto di sessione o di token | Nessun token nel browser (BFF), cookie `HttpOnly` e `SameSite=Lax`, id di sessione da 256 bit, access token da 10 minuti, rotazione del refresh con revoca al riuso (realizzato); limiti: sessioni in memoria, access token non revocabili fino alla scadenza |
| CSRF | Intestazione `X-Metrica-Csrf: 1` obbligatoria sui metodi non sicuri, nessun CORS, `SameSite=Lax` (realizzato, provato) |
| Forzatura delle credenziali | Blocco dopo 5 tentativi per 15 minuti, limite per indirizzo e per endpoint, risposta identica per email sconosciuta e password errata, hash fittizio per livellare i tempi (realizzato); rischio residuo sui tempi dichiarato nel README di `identity` |
| Token falsi o di un altro servizio | Solo RS256, `typ` `at+jwt`, issuer e audience esatti, chiavi da canale interno https o loopback (realizzato) |
| File FIT/GPX malevoli | Limiti di dimensione, parsing con tempo massimo, nessuna esecuzione (realizzati); parsing isolato in un altro processo **[Ipotesi]** (oggi nello stesso processo) |
| Fuga di dati nei log | Log strutturati con campi vietati (realizzato: nessun dato personale nei log, provato con log a livello `Trace`) |

Le mitigazioni sul **webhook** (token di verifica, nessuna fiducia nel corpo) sono **previste**: il webhook non esiste ancora. Restano **[Ipotesi]** anche CORS e rate limiting del gateway (oggi il gateway non limita le richieste: il limite di `identity` vale per registrazione, accesso e cambio password), la cancellazione e l'esportazione dei dati (`UserDeleted`), le zone private e la scansione delle immagini.
