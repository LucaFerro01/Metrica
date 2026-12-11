# ADR 0009 · Autenticazione con `identity` (ASP.NET Core Identity + OpenIddict) e sessione BFF nel gateway

- **Stato:** Accettata
- **Data:** 2026-11-30

## Contesto

Lo scheletro del sistema ([ADR 0003](0003-messaggistica-nats.md), [ADR 0004](0004-database-postgres-timescale.md)) autenticava ogni richiesta come un utente di sviluppo fisso (`Dev:UserId`): nessun login, nessun token, nessun isolamento reale tra utenti. Serviva un utente vero che si registra e accede dal web, servizi che riconoscono il suo token e nessun token raggiungibile dal JavaScript del browser. L'accesso con email e password e quello con Strava (metodo principale del prodotto) devono produrre lo stesso tipo di sessione.

Le decisioni tecniche sono state prese durante la pianificazione della feature `identity` e sono registrate come DEC-001…DEC-022 in `agents/pflow/features/identity/decisions.md` (DEC-001…DEC-019 confermate dall'utente il 2026-11-21; DEC-020…DEC-022 aggiunte durante l'implementazione). Questo ADR le riassume e dice che cosa è emerso dal codice.

## Decisione

Il servizio `identity` (host su `127.0.0.1:5083`, schema `identity`) è un server OAuth/OIDC costruito con **ASP.NET Core Identity** (utenti e password) e **OpenIddict 7.9** (codice di autorizzazione con PKCE e refresh token). Il **gateway** è il client OIDC riservato `metrica-gateway` (BFF): conserva i token sul server e dà al browser solo un cookie di sessione opaco. `ingestion` e `activities` validano localmente i JWT di `identity`.

### Riepilogo delle decisioni

| DEC | Sintesi |
|---|---|
| 001 | ASP.NET Core Identity + OpenIddict, non Keycloak né JWT fatto in casa |
| 002 | BFF nel gateway: sessione in memoria indicizzata da un id casuale; cookie `HttpOnly`, `SameSite=Lax` |
| 003 | Pagine di accesso, registrazione e profilo nel web React; API JSON di `identity` raggiunte come `/api/identity/*` dal gateway (una sola origine, nessun CORS) |
| 004 | Token Strava cifrati con AES-256-GCM (dati associati = utente e colonna, `key_id` accanto al dato); chiave da configurazione, mai nel database né nel repository |
| 005 | Accesso con Strava con `AddOAuth` del framework (nessun pacchetto di terzi), scope unico `read,activity:read_all`, `state` sì e PKCE no |
| 006 | `Auth:Issuer` = URL pubblico (`<origine>/api/identity`); chiavi lette dall'indirizzo interno `Auth:BackchannelAddress` con un gestore nostro (`JwksConfigurationManager`), senza discovery |
| 007 | Validazione locale con JwtBearer (RS256, issuer e audience esatti, `MapInboundClaims = false`); access token firmati e non cifrati; audience `metrica-ingestion` e `metrica-activities`; utente da `sub` |
| 008 | Identità fissa solo esplicita (`Dev:UserId` in `Development`); autenticazione chiusa per difetto (`Deny` se `Auth` manca fuori da Development) |
| 009 | Chiavi RSA 2048 di firma e di cifratura da PEM in configurazione; in Development file generati una volta fuori dal repository; effimere nei test |
| 010 | Access token 10 minuti, refresh token 14 giorni con rotazione e revoca al riuso, sessione del gateway 14 giorni assoluti, rinnovo 60 s prima della scadenza, password 12–128 caratteri, blocco dopo 5 tentativi per 15 minuti, 10 richieste al minuto per IP |
| 011 | CSRF chiuso con l'intestazione obbligatoria `X-Metrica-Csrf: 1` sui metodi non sicuri verso `/api/*`, più `SameSite=Lax` |
| 012 | Tutto sotto `/api`: `/api/bff/*` (gateway), `/api/identity/*` (senza sessione), `/api/ingestion/*` e `/api/activities/*` (con sessione e token) |
| 013 | Schema `identity`: Identity senza ruoli, tabelle `oidc_*`, `strava_connections`, `outbox`; `user_name` = id utente, email e password facoltative |
| 014 | Eventi `UserRegistered`, `ConnectionLinked`, `ConnectionRevoked` (nessun dato personale oltre `userId`), pubblicati con l'outbox nella stessa transazione |
| 015 | `identity` si fida di `X-Forwarded-For`/`Proto` solo dal gateway (`Identity:TrustedProxies`); rate limit per IP e per endpoint |
| 016 | Test: provider OIDC finto nel gateway, PostgreSQL vero in `identity`, prove complete con i quattro servizi (al tempo) in `tests/Metrica.IntegrationTests` |
| 017 | Origine pubblica da configurazione (`Auth:Issuer`, `Bff:PublicOrigin`), mai dalla richiesta; cookie dei gestori OAuth/OIDC `SameSite=Lax` e `SecurePolicy=SameAsRequest` |
| 018 | Uscita: `POST /api/bff/logout` revoca il refresh token della sola sessione; `POST /account/logout` cancella solo il cookie di `identity`; il cambio password revoca tutti i token dell'utente |
| 019 | Sezioni `Auth` e `Bff` separate da `Gateway:*`; `appsettings.Development.json` anche per il gateway |
| 020 | Canale delle chiavi https o loopback fuori da Development; solo `typ` = `at+jwt`; tetto di 1 MiB, nessun redirect, orologio monotono, rifiuto di chiavi RSA malformate o sotto 2048 bit |
| 021 | Il rinnovo del refresh token non confronta lo `security_stamp` (il cambio password revoca esplicitamente tutto) |
| 022 | Il canale interno http dichiara `X-Forwarded-Proto: https` e `identity` si fida solo dei proxy fidati, per non disattivare il requisito di trasporto sicuro di OpenIddict |

### Come funziona, in breve

1. Il browser (sempre su `http://localhost:5173` in sviluppo) registra o autentica l'utente con `POST /api/identity/account/register|login`; `identity` apre il cookie `metrica.identity`.
2. Con `GET /api/bff/login` il gateway avvia il flusso codice + PKCE verso `GET /api/identity/connect/authorize`; al ritorno (`/api/bff/signin-oidc`) scambia il codice sul canale interno e tiene access e refresh token in memoria. Al browser resta il cookie `metrica.session` (`HttpOnly`, `SameSite=Lax`, solo l'id della sessione).
3. Verso `ingestion` e `activities` il gateway scarta `Authorization`, `Proxy-Authorization` e tutti i cookie del client e aggiunge `Authorization: Bearer <access token della sessione>`, rinnovandolo se in scadenza. Senza sessione risponde 401 a corpo vuoto.
4. I servizi validano il JWT con le chiavi pubbliche di `identity` (`/.well-known/jwks` sull'indirizzo interno) e leggono l'utente solo da `sub`.
5. L'accesso con Strava passa da `identity` (`/api/identity/external/strava/*`): al primo accesso crea un account senza email né password, cifra i token di Strava e pubblica `UserRegistered(strava)` e `ConnectionLinked(strava)`.

## Motivazioni

- Nessun token raggiunge il JavaScript: l'XSS non può rubare un token né un refresh token (REQ-018); è il motivo del BFF contro una SPA con token in memoria.
- Il gateway resta senza database e senza dipendenze da NATS: lo stato di sessione sta in memoria.
- Validazione locale dei JWT: nessuna chiamata a `identity` per richiesta, quindi nessun punto unico di guasto sul percorso di lettura.
- Più codice e più test di sicurezza, ma coerente con l'obiettivo di apprendimento del progetto e con pieno controllo dei dati (utenti nel nostro database, eventi con outbox).
- L'identità fissa non sparisce per non riscrivere i test, ma è solo una scelta esplicita in `Development`: fuori da `Development` è ignorata del tutto.

## Problemi incontrati

Cose che il piano non prevedeva o prevedeva diversamente, emerse in implementazione o dagli scenari con i servizi veri (dettagli in `agents/pflow/features/identity/context.md`):

- **`redirect_uri` e URL pubblici.** Dietro YARP `identity` vede host `127.0.0.1:5083` e senza il prefisso `/api/identity`: costruire gli URL dalla richiesta darebbe un `redirect_uri` che Strava rifiuta. L'indirizzo pubblico si legge da configurazione (`Auth:Issuer`, `Bff:PublicOrigin`, DEC-017). In .NET 10 `BuildRedirectUri` del gestore OAuth non è virtuale: `StravaOAuthHandler` sostituisce l'indirizzo in `BuildChallengeUrl` e nello scambio del codice scritto a mano.
- **Cookie di correlazione di Strava inoltrato dal gateway.** Il gateway inoltra a `identity` solo i cookie ammessi (`metrica.identity`, `metrica.external` e quelli che iniziano per `.AspNetCore.Correlation.Strava.`). Il cookie di correlazione aveva un nome diverso e come `Path` il solo percorso del callback senza il prefisso pubblico: il browser non lo rimandava e ogni ritorno da Strava falliva. Trovato dagli scenari d'integrazione (i test dei singoli servizi erano verdi); corretto con nome esplicito e `Path` = percorso dell'issuer + callback.
- **Cookie `SameSite=None` scartati.** I default dei gestori OAuth/OIDC (`SameSite=None`, `Secure`) sono scartati dal browser su `http://localhost`: tutti i cookie dei gestori sono `Lax` con `SecurePolicy=SameAsRequest`.
- **Trasporto sicuro di OpenIddict fuori da Development.** OpenIddict rifiuta (ID2083) le richieste che non vede come https, e il canale interno tra servizi su loopback è http: DEC-022 (intestazione `X-Forwarded-Proto: https` sul canale interno e proxy fidati) invece di disattivare il requisito.
- **Riuso del refresh token.** Il riuso oltre la tolleranza di 30 s revocava i token ma lasciava l'autorizzazione `valid`: ora un gestore dedicato la revoca con una `UPDATE` atomica. Le chiavi estere di `oidc_tokens` verso le autorizzazioni sono `NO ACTION`, quindi la revoca è un `UPDATE` (non una cancellazione) e un'eventuale potatura dovrà cancellare prima i token.
- **PKCE con `code_challenge_method` anomalo.** Provati e rifiutati assente, `s256`, `S512` e vuoto: solo `S256`, requisito sia del server sia del client.
- **Rinnovo e revoca legati a `RequestAborted` nel gateway.** Se il browser abortiva dopo che `identity` aveva ruotato il refresh token, il token nuovo si perdeva e la sessione moriva: le chiamate che cambiano stato non dipendono dalla richiesta del client (solo dal timeout di 10 s del client HTTP).
- **Validazione dell'`id_token` nel gateway.** Un `sub` non UUID veniva ignorato dal gestore remoto (`context.Fail` non bastava): corretto e coperto da test negativi su audience, issuer, firma, scadenza, `nonce` e `state`.
- **Utenti senza email.** Un account nato da Strava non ha email né password: `RequireUniqueEmail = false` (altrimenti `UserValidator` rifiuta l'email nulla) e unicità garantita da controllo applicativo, indice univoco e blocco consultivo di PostgreSQL; `user_name` è l'id utente, mai l'email.
- **`security_stamp` e `credentials`.** Aggiungere email e password a un account nato da Strava ruota lo stamp: confrontarlo al rinnovo disconnetterebbe la sessione senza motivo di sicurezza (DEC-021).
- **Log.** Il log Debug del gestore OAuth riportava `state` e `Set-Cookie`: usa una categoria filtrata; i filtri di log sono impostati in codice con `PostConfigure<LoggerFilterOptions>` (un `AddFilter` perdeva contro regole per categoria esatta). Un rilevatore di fughe nei log (JWT, email, valori esatti) gira alla fine di ogni scenario d'integrazione.
- **Errori del collegamento con Strava.** Nel ritorno in modalità collegamento gli esiti negativi erano JSON grezzo su una pagina del browser: ora sono redirect a `/profilo?error=<codice da un elenco chiuso>` (deviazione dal piano e dalla tabella degli stati HTTP).
- **Chiavi in Development.** Generate una volta in file fuori dal repository (scrittura atomica, rifiuto di scrivere dentro un repository, file corrotto mai rigenerato in silenzio).

## Conseguenze e limiti

Limiti **noti e non risolti** al momento di questa decisione:

- **Sessioni in memoria nel gateway.** Riavviare il gateway disconnette tutti gli utenti (nuovo accesso, quasi immediato perché `identity` ricorda l'utente con il cookie `metrica.identity`). Con più istanze del gateway servirà uno store condiviso. Oltre `Bff:Session:MaxSessions` (10.000 predefinito) si espellono le sessioni più vecchie; il refresh token di una sessione espulsa, scaduta o sostituita non viene revocato e scade da solo (14 giorni).
- **Token non revocabili fino alla scadenza.** Un access token già emesso resta valido per la sua durata: 10 minuti per impostazione predefinita (`Identity:Tokens:AccessTokenSeconds` 600, massimo configurabile 900) più la tolleranza di 30 s dei servizi (`Auth:ClockSkewSeconds`), anche dopo uscita o cambio password. La revoca vale per il refresh token (il cambio password le revoca tutte).
- **Nessun ruolo allenatore** (solo l'atleta; il modello di condivisione resta una decisione aperta).
- **Nessuna verifica dell'email, nessun reset della password, nessuna cancellazione dell'account (`UserDeleted` non esiste), nessuna 2FA.** Chi perde la password non ha un percorso di recupero.
- **Strava.** Il formato della risposta del token (`athlete`, `scope`, `expires_at`) è assunto dalla documentazione e dal finto Strava dei test, non da una verifica automatica con Strava vera; lo scope salvato può essere quello richiesto e non quello realmente concesso; PKCE non è usato perché non documentato da Strava. Un'applicazione Strava non approvata può, di norma, essere usata solo da un numero limitatissimo di atleti (in pratica il proprietario): l'apertura a più utenti richiede l'approvazione di Strava (informazione dalla documentazione di Strava, non verificabile nel codice). `identity` salva i token di Strava cifrati ma non li rinnova né li usa ancora (nessun connettore); lo scollegamento non chiama la revoca presso Strava.
- **`AllowedHosts` ancora `*`** in tutti e quattro i servizi (al tempo): il DNS rebinding locale non è mitigato (ristretto a `localhost;127.0.0.1` lo ferma, ma non era in ambito).
- Le tabelle `oidc_authorizations` e `oidc_tokens` crescono senza potatura (anche per i codici mai scambiati); `/connect/token` e `/connect/revocation` non hanno un limite di richieste proprio; `GET /connect/logout` senza `id_token_hint` chiude la sessione di `identity` (uscita forzata da un altro sito, impatto basso); con più istanze di `identity` il key ring della Data Protection (`state` di Strava e cookie) va condiviso.
- **Canale interno.** Fuori da `Development` `Auth:BackchannelAddress` deve essere https o di loopback: con `identity` su un'altra macchina serve TLS sul canale interno e va aggiornata la lista dei proxy fidati (`Identity:TrustedProxies`).
- **Rotazione delle chiavi di cifratura dei token Strava:** manuale (si aggiunge una chiave e si cambia `CurrentKeyId`); la ricifratura dei vecchi dati non è prevista.
- **Costo.** Più codice di sicurezza nostro (`JwksConfigurationManager`, `BffOidcConfigurationManager`, `CredentialBoundary`, gestore OAuth di Strava), coperto da test ma da mantenere; ogni client scritto a mano (curl, script) deve inviare `X-Metrica-Csrf: 1` sui metodi non sicuri.

**Aggiornamento del 2026-12-05 ([ADR 0010](0010-sincronizzazione-strava.md)).** Le affermazioni di questo ADR sui token Strava (non rinnovati né usati, nessun connettore) valevano al 2026-11-30. La feature `strava-sync` li rinnova e li consegna in chiaro al solo client di servizio `metrica-ingestion` sul canale interno, con un **emendamento esplicito a REQ-012** di `identity` (nessuna API pubblica li restituisce; unica eccezione `POST /internal/strava/tokens`), aggiunge `client_credentials` per quel solo client, la colonna `status` (`active` \| `reauth_required`) e una rotta pubblica del webhook **fuori da `/api`** (eccezione motivata a DEC-012, con `CsrfMiddleware` invariato). Il resto di questo ADR non cambia.

## Alternative considerate

- **Keycloak (o un altro provider esterno):** meno codice di sicurezza, ma contenitore pesante, utenti fuori dal nostro database e poco apprendimento.
- **Identity con JWT fatto in casa:** non standard; rotazione e revoca da costruire a mano.
- **SPA con token in memoria:** token raggiungibili da XSS, rinnovo silenzioso più complesso.
- **Sessioni in PostgreSQL:** il gateway avrebbe ruolo, schema e migrazione propri; rimandate fino a quando servirà più di un'istanza.
- **Validazione con OpenIddict.Validation e introspezione:** una chiamata di rete per richiesta e `identity` punto unico di guasto; **token cifrati:** chiave di cifratura condivisa tra servizi.
- **ASP.NET Core Data Protection per i token Strava:** meno codice ma key ring e rotazione meno visibili e meno provabili.
- **`AspNet.Security.OAuth.Strava`** (pacchetto della comunità): aggiunge supply chain e nasconde il formato dello scope.
- **Discovery con indirizzi pubblici** (le chiamate interne passerebbero dal dev server di Vite) e **issuer `http://localhost:5083`** (due origini nel browser).
- **Token antiforgery sincronizzato** (più stato e codice nel web) o **solo `SameSite`** (non basta) al posto dell'intestazione `X-Metrica-Csrf`.
