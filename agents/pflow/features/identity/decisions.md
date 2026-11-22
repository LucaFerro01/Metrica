---
schema_version: 1
updated_at: 2026-11-21
---

# Technical Decisions: Identity: registrazione, login e token al posto dell'identità di sviluppo fissa

### DEC-001: ASP.NET Core Identity + OpenIddict
**Decision:** Costruire `identity` con ASP.NET Core Identity (utenti e password) e OpenIddict come server OAuth/OIDC (codice di autorizzazione con PKCE e refresh token).
**Rationale:** Standard, pieno controllo e coerente con l'obiettivo di apprendimento del progetto; si integra con outbox ed eventi. Scelta dell'utente.
**Alternatives considered:** Keycloak nel compose (meno codice di sicurezza ma contenitore pesante, utenti fuori dal nostro database, poco apprendimento); Identity con JWT fatto in casa (non standard, rotazione e revoche da costruire a mano).
**Consequences:** Più codice e più test di sicurezza da curare; dipendenza da OpenIddict 7.x (7.9.0, verificata su NuGet il 2026-11-21).

### DEC-002: BFF nel gateway con sessione in memoria
**Decision:** Il gateway è il client OIDC riservato (`metrica-gateway`), conserva access e refresh token in una cache in memoria indicizzata da un identificativo di sessione casuale e dà al browser solo un cookie `HttpOnly`/`SameSite=Lax` con quell'identificativo.
**Rationale:** Nessun token raggiunge il JavaScript (REQ-018) e il gateway resta senza database. Scelta dell'utente.
**Alternatives considered:** SPA con token in memoria (token raggiungibili da XSS, rinnovo silenzioso più complesso); sessioni in PostgreSQL (il gateway avrebbe ruolo, schema e migrazione propri).
**Consequences:** Riavviare il gateway perde le sessioni (nuovo accesso, quasi immediato perché `identity` ricorda l'utente); con più istanze del gateway servirà uno store condiviso, fuori da questa feature. La cache va limitata (scadenza assoluta uguale alla durata del refresh token, rimozione all'uscita).

### DEC-003: Pagine nel web React con API JSON di identity dietro il gateway
**Decision:** Registrazione, accesso e profilo sono pagine React che parlano con endpoint JSON di `identity` raggiunti come `/api/identity/*` attraverso il gateway; l'accesso crea un cookie di sessione di `identity` (`SameSite=Lax`, `HttpOnly`) usato poi dall'endpoint di autorizzazione.
**Rationale:** Aspetto, lingua e tema uguali al resto del web; una sola origine pubblica (nessun CORS). Scelta dell'utente.
**Alternatives considered:** Pagine servite da `identity` (meno superficie d'attacco ma aspetto separato).
**Consequences:** I form, gli errori e la limitazione dei tentativi sono nostri e vanno testati; il CSRF sul login è coperto da DEC-011.

### DEC-004: Cifratura dei token Strava con AES-256-GCM e chiave da configurazione
**Decision:** I token Strava si cifrano con AES-256-GCM (nonce casuale da 12 byte per cifratura, dati associati = identificativo utente e della colonna) con una chiave a 32 byte letta da configurazione (`Identity:TokenEncryption:Keys:<keyId>` in base64, `Identity:TokenEncryption:CurrentKeyId`); l'identificativo della chiave si salva accanto al dato per permettere la rotazione.
**Rationale:** Semplice da testare, nessuno stato nascosto, soddisfa REQ-012 (chiave né nel database né nel repository). Scelta dell'utente.
**Alternatives considered:** ASP.NET Core Data Protection (meno codice, ma key ring, rotazione e condivisione meno visibili e meno provabili).
**Consequences:** La custodia della chiave è dell'ambiente (segreti, variabili); in Development una chiave viene generata una volta in un file fuori dal repository (`%LOCALAPPDATA%\Metrica\identity-dev\token-key`, `~/.local/share/Metrica/identity-dev/` altrove, non in `appsettings`); in test chiavi effimere. Rotazione manuale: aggiungere una chiave e cambiare `CurrentKeyId`; la ricifratura dei vecchi dati non è prevista ora.

### DEC-005: Accesso con Strava con il gestore OAuth del framework, senza pacchetti di terzi
**Decision:** L'accesso con Strava usa `AddOAuth` di ASP.NET Core (endpoint `https://www.strava.com/oauth/authorize` e `https://www.strava.com/oauth/token`, scope come unica voce `read,activity:read_all`, `SaveTokens` disattivato) e legge l'atleta dall'oggetto `athlete` della risposta del token; endpoint e client configurabili (`Strava:*`) per poterli sostituire con un provider finto nei test.
**Rationale:** Evita una dipendenza di terzi per un gestore di poche decine di righe; il token di Strava restituisce già `athlete` e non serve una chiamata in più; la cifratura passa dal nostro servizio (DEC-004).
**Alternatives considered:** `AspNet.Security.OAuth.Strava` (community, 10.1.0): comodo ma aggiunge supply chain e nasconde il formato dello scope.
**Consequences:** Scope e `state` vanno verificati con i nostri test; il formato della risposta di Strava è assunto da documentazione [da verificare con l'app vera nel task finale]. Il client è riservato e usa `state`; PKCE è disattivato (`UsePkce = false`) perché non è documentato da Strava: se la prova con l'app vera mostra che lo accetta, si riattiva (si aggiornerà questa decisione).

### DEC-006: Indirizzo pubblico e indirizzo interno di identity
**Decision:** L'issuer è un valore di configurazione `Auth:Issuer` uguale all'URL pubblico `<origine pubblica>/api/identity` (in Development `http://localhost:5173/api/identity`); gateway e servizi non usano il documento di discovery: leggono le chiavi pubbliche dall'indirizzo interno `Auth:BackchannelAddress` (in Development `http://127.0.0.1:5083`, endpoint `/.well-known/jwks`) con un gestore di configurazione nostro (`JwksConfigurationManager`), e il gateway usa gli endpoint token e revoca interni e quello di autorizzazione pubblico.
**Rationale:** Il browser vede l'origine del web; le chiamate server-a-server non devono passare dal proxy di Vite né dall'esterno; l'issuer nei token non dipende dall'host con cui si arriva.
**Alternatives considered:** Discovery con indirizzi pubblici (le chiamate interne passerebbero dal dev server di Vite); issuer = `http://localhost:5083` (due origini nel browser, cookie condivisi per accidente, comportamento diverso dalla produzione).
**Consequences:** Un piccolo gestore di chiavi da scrivere e testare (ricarica alla comparsa di un `kid` sconosciuto con limite di frequenza); il documento di discovery di OpenIddict resta informativo e non è usato dai nostri componenti.

### DEC-007: Validazione locale dei JWT firmati nei servizi
**Decision:** `ingestion` e `activities` validano con `Microsoft.AspNetCore.Authentication.JwtBearer` (`MapInboundClaims = false`, `ValidAlgorithms = RS256`, issuer e audience da configurazione, tolleranza di 30 s), su access token firmati e non cifrati (`DisableAccessTokenEncryption` in OpenIddict); audience `metrica-ingestion` e `metrica-activities`; l'utente resta `GetUserId()` da `sub`.
**Rationale:** Validazione standard senza una chiamata a `identity` per richiesta e senza condividere chiavi di cifratura.
**Alternatives considered:** OpenIddict.Validation con introspezione (una chiamata di rete per richiesta, `identity` punto unico di guasto); token cifrati (chiave di cifratura condivisa tra servizi).
**Consequences:** Un token revocato resta valido fino alla scadenza (massimo 15 minuti, accettato); la revoca vale per il refresh token. Il contenuto del token è leggibile dal chiamante: niente dati personali oltre `sub` e `name`.

### DEC-008: Identità fissa solo esplicita; autenticazione chiusa per difetto
**Decision:** Un nuovo `AddServiceAuthentication(audience)` di `ServiceDefaults` sostituisce `AddDevelopmentIdentity`: in Development, se `Dev:UserId` è configurato, vale l'identità fissa; altrimenti JWT Bearer. Fuori da Development l'identità fissa non esiste: se `Auth:Issuer` e `Auth:BackchannelAddress` sono validi vale JWT Bearer, altrimenti lo schema `Deny` (sempre 401). In Development senza `Dev:UserId` e senza `Auth:*` l'avvio fallisce con un messaggio chiaro.
**Rationale:** Mantiene intatta la garanzia sull'identità fissa (REQ-016), non rende mai aperto un servizio per una configurazione mancante e lascia ai test il modo di oggi (`UseSetting("Dev:UserId")`).
**Alternatives considered:** Identità fissa di default in Development (il percorso reale si proverebbe solo accendendolo); rimuoverla del tutto (riscrittura di tutti i test esistenti).
**Consequences:** Gli `appsettings.Development.json` di ingestion e activities perdono `Dev:UserId` e ricevono la sezione `Auth`; i test e `scripts/dev.ps1` che usavano l'utente fisso lo impostano esplicitamente dove serve.

### DEC-009: Chiavi di OpenIddict
**Decision:** `identity` firma con una chiave RSA da 2048 bit: in Production da configurazione (`Identity:SigningKeyPem`, PEM privato), in Development da un file generato una volta fuori dal repository (stessa cartella di DEC-004), nei test una chiave effimera; nessuna chiave in `appsettings` né nel repository. Gli access token non sono cifrati (DEC-007); i token di riferimento e i codici usano le chiavi di cifratura di OpenIddict derivate dalla stessa sorgente (`Identity:EncryptionKeyPem` o file di sviluppo).
**Rationale:** Funziona su Windows e Linux (la CI) senza certificati nello store utente.
**Alternatives considered:** `AddDevelopmentSigningCertificate` (usa lo store dei certificati: fragile su Linux/CI); certificato PFX da configurare anche in sviluppo (più passaggi manuali).
**Consequences:** Al primo avvio in Development i file vengono creati; cancellarli invalida i token emessi e i dati cifrati con quella chiave di sviluppo (accettato per dati di prova).

### DEC-010: Durate e soglie
**Decision:** Access token 10 minuti; refresh token 14 giorni con rotazione a ogni uso e revoca dell'autorizzazione al riuso di un token già ruotato (comportamento di OpenIddict con tolleranza di riuso di 30 s per le richieste ripetute); cookie di sessione del gateway con scadenza assoluta uguale ai 14 giorni e rinnovo del token 60 secondi prima della scadenza; cookie di `identity` 14 giorni scorrevoli; password 12–128 caratteri; blocco dopo 5 tentativi falliti per 15 minuti; limitazione per IP 10 richieste al minuto su registrazione e accesso.
**Rationale:** Rispettano i requisiti (≤ 15 minuti, 12 caratteri, 5 tentativi, 15 minuti, 10 al minuto) e sono esposti come opzioni.
**Alternatives considered:** Access token a 15 minuti (meno rinnovi, finestra di revoca più lunga).
**Consequences:** I valori stanno in sezioni di configurazione validate all'avvio (`Identity:*`, `Bff:Session:*`) e si cambiano senza codice.

### DEC-011: Protezione CSRF con intestazione obbligatoria e SameSite
**Decision:** Il gateway rifiuta con 403 le richieste POST, PUT, PATCH e DELETE verso `/api/*` che non portano l'intestazione `X-Metrica-Csrf: 1`; i cookie di sessione sono `SameSite=Lax` e `HttpOnly`; il web aggiunge l'intestazione a ogni chiamata (openapi-fetch e `XMLHttpRequest`).
**Rationale:** Un'intestazione personalizzata non si può impostare da un form di un altro sito e scatena un preflight CORS che il gateway non approva (nessun CORS); `SameSite` è il secondo strato.
**Alternatives considered:** Token antiforgery sincronizzato (più stato e più codice nel web); solo `SameSite` (non basta per i browser e per le richieste same-site).
**Consequences:** Ogni client scritto a mano (script, curl) deve inviare l'intestazione sui metodi non sicuri; i test e `real-stack.spec.ts` si adeguano.

### DEC-012: Layout delle rotte pubbliche
**Decision:** Tutto passa dal prefisso `/api` del gateway: `/api/bff/{login,signin-oidc,logout,session}` sono endpoint del gateway; `/api/identity/{**}` va a `identity` senza sessione (con prefisso rimosso) e senza token; `/api/ingestion/{**}` e `/api/activities/{**}` richiedono la sessione, ricevono `Authorization: Bearer` dalla sessione e perdono `Authorization` e cookie del client. Il proxy di Vite resta quello di `/api`.
**Rationale:** Una sola origine e un solo prefisso; nessun cambio al proxy di sviluppo né al guscio nativo futuro (`VITE_API_BASE_URL`).
**Alternatives considered:** Prefissi `/connect` e `/auth` alla radice (altri proxy da configurare e collisioni con le rotte del web).
**Consequences:** `identity` espone nella sua radice `/account/*`, `/external/*`, `/connect/*`, `/.well-known/*`; il suo issuer pubblico contiene `/api/identity`.

### DEC-013: Modello dati di `identity`
**Decision:** Schema `identity`: `IdentityUserContext<AppUser, Guid>` (senza ruoli) con tabelle `users`, `user_claims`, `user_logins`, `user_tokens`; `AppUser` aggiunge `display_name` e `created_at`; tabelle OpenIddict `oidc_applications`, `oidc_authorizations`, `oidc_scopes`, `oidc_tokens` (chiave `Guid`); `strava_connections` (`user_id` chiave ed estera con cascata, `athlete_id` univoco, `access_token_enc`, `refresh_token_enc`, `key_id`, `expires_at`, `scope`, `linked_at`); `outbox`; convenzione `snake_case`.
**Rationale:** Niente ruoli (fuori ambito); il collegamento Strava vive in `user_logins` (provider `Strava`, chiave = id atleta) e i token cifrati in una tabella nostra, così la cifratura non passa dal modello generico dei token di Identity.
**Alternatives considered:** `user_tokens` di Identity per i token Strava (colonne in chiaro, nessun identificativo di chiave).
**Consequences:** Un account nato da Strava ha `email` e `password_hash` nulli (indice univoco su email normalizzata che accetta più valori nulli); `athlete_id` univoco impedisce il collegamento doppio. `user_name` di ogni utente è il suo id in formato "D" (mai l'email); `RequireUniqueEmail = false` in Identity (altrimenti lo `UserValidator` rifiuta l'email nulla) e l'unicità dell'email si garantisce con il controllo applicativo e con l'indice univoco; le tabelle hanno `ToTable` espliciti (`users`, `oidc_*`) perché la convenzione `snake_case` darebbe nomi diversi (`open_iddict_*`).

### DEC-014: Eventi di identity
**Decision:** In `Metrica.Contracts`: `UserRegistered(Method)` con `Method` = `password` o `strava`, `ConnectionLinked(Provider)`, `ConnectionRevoked(Provider)`, busta comune con `UserId`, subject `identity.user.registered`, `identity.connection.linked`, `identity.connection.revoked`, versione 1; pubblicati con l'outbox nella stessa transazione della modifica.
**Rationale:** Come `ActivityImported`; nessun dato personale oltre l'identificativo.
**Alternatives considered:** Includere nome o email (non servono ai consumatori attesi e sono dati personali).
**Consequences:** Nessun consumatore ora; i contratti sono fissati dai test.

### DEC-015: Indirizzo IP del client e limitazione dei tentativi
**Decision:** Il gateway inoltra l'indirizzo del client in `X-Forwarded-For` (comportamento predefinito di YARP); `identity` usa `UseForwardedHeaders` (`XForwardedFor` e `XForwardedProto`) fidandosi **solo** del gateway (`KnownProxies` = `127.0.0.1` e `::1`, configurabile, `KnownNetworks` svuotato) e applica `AddRateLimiter` a finestra fissa per IP **e per endpoint** (limiti separati per registrazione e accesso, valore da `Identity:RateLimit:PermitPerMinute`, 429 con `Retry-After`).
**Rationale:** Senza questo tutti gli utenti condividerebbero l'IP del gateway; fidarsi di qualsiasi mittente permetterebbe di aggirare il limite.
**Alternatives considered:** Limite solo per account (il blocco di REQ-004 c'è già, ma non frena la creazione massiva di account).
**Consequences:** La lista dei proxy fidati va aggiornata quando il gateway non sarà più sulla stessa macchina.

### DEC-016: Strategia di test
**Decision:** I test del gateway usano un provider OIDC finto in processo (Kestrel su porta effimera con authorize/token/revoke/jwks) senza Docker; i test di `identity` usano PostgreSQL vero (Testcontainers, `TimescaleFixture`) e un finto Strava in processo; le prove complete (browser simulato con cookie e redirect manuali) stanno in `tests/Metrica.IntegrationTests` con i quattro servizi veri; i token di prova si firmano con un `TestTokenIssuer` condiviso in `Metrica.TestInfrastructure`.
**Rationale:** Come per i servizi esistenti: unità veloci senza Docker dove possibile, integrazione vera dove serve.
**Alternatives considered:** Solo test end-to-end (lenti e poco diagnostici); mock del gestore OIDC (non proverebbe i cookie e i redirect veri).
**Consequences:** Il finto provider e il finto Strava sono codice di test da mantenere; l'accesso con Strava vero resta una prova manuale (azione umana).

### DEC-017: Origine pubblica configurata, cookie e modalità di risposta dei gestori OAuth/OIDC
**Decision:** L'URL pubblico si legge da configurazione e non dalla richiesta: `Auth:Issuer` (URL pubblico di `identity`, es. `http://localhost:5173/api/identity`: è l'unica fonte, non esiste un secondo valore da tenere allineato) fissa il `redirect_uri` di Strava (`<Auth:Issuer>/external/strava/callback`, con un gestore OAuth derivato che sovrascrive `BuildRedirectUri`) e ogni `Location` assoluto di `identity`; `Bff:PublicOrigin` (es. `http://localhost:5173`) fissa il `redirect_uri` OIDC del gateway (`<PublicOrigin>/api/bff/signin-oidc`). I cookie di correlazione e di nonce dei gestori OAuth e OIDC hanno `SameSite=Lax` e `SecurePolicy=SameAsRequest`; il gateway usa `ResponseMode=query`.
**Rationale:** Dietro YARP `identity` vede host `127.0.0.1:5083` e senza il prefisso `/api/identity`: costruire gli URL dalla richiesta darebbe un `redirect_uri` che Strava rifiuta e cookie di correlazione su un host diverso; i default `SameSite=None` sono scartati dal browser su `http://localhost`.
**Alternatives considered:** `UseForwardedHeaders` con host e prefisso inoltrati (ogni hop dovrebbe essere configurato e fidato, più fragile); YARP con `RequestHeaderOriginalHost` (cambia l'host per tutti i backend).
**Consequences:** Due valori di configurazione in più per ambiente; i test verificano il `redirect_uri` inviato al finto Strava e al finto provider OIDC; nei test di integrazione l'origine pubblica è quella del gateway su porta preallocata.

### DEC-018: Semantica dell'uscita e del cambio password
**Decision:** `POST /account/logout` di `identity` cancella solo il cookie di `identity` (nessuna revoca); `POST /api/bff/logout` revoca il refresh token della sola sessione del gateway e la rimuove; il web chiama prima quella del gateway e poi quella di `identity`, e se la seconda fallisce mostra un avviso senza bloccare l'uscita. Il cambio password aggiorna lo `security_stamp` e revoca **tutti** i token dell'utente (`ITokenRevocation.RevokeAllAsync(userId)`, interfaccia definita con implementazione vuota nella prima parte e reale con OpenIddict); subito dopo il web esegue l'uscita e riporta all'accesso con un messaggio.
**Rationale:** Distingue l'uscita di una sessione (REQ-005: le altre sessioni restano valide) dal cambio password (REQ-006: tutte revocate, compresa la corrente per coerenza); se la seconda uscita fallisce resta il cookie `metrica.identity` (14 giorni scorrevoli): una nuova richiesta a `GET /api/bff/login` aprirebbe in silenzio una nuova sessione per lo stesso utente. Il comportamento è accettato (il web non chiama `login` da solo senza passare dalla pagina Accedi) e dichiarato; l'avviso al web invita a chiudere il browser su un computer condiviso.
**Alternatives considered:** Revocare tutto all'uscita (chiuderebbe anche le altre sessioni, contro REQ-005); lasciare viva la sessione corrente dopo il cambio password (rinnovo possibile fino a 10 minuti di accesso con credenziali superate).
**Consequences:** Il web ha una sequenza di due chiamate con gestione dell'errore; un token di accesso già emesso resta valido al massimo 10 minuti anche dopo cambio password o uscita (DEC-007).

### DEC-019: Sezioni di configurazione e file di sviluppo del gateway
**Decision:** Il gateway tiene `Gateway:*` com'è (opzioni a chiavi rigide) e aggiunge sezioni separate: `Auth` (come negli altri servizi: `Issuer`, `BackchannelAddress`) e `Bff` (`PublicOrigin`, `ClientId`, `ClientSecret`, `Session:*`); riceve un `appsettings.Development.json` con i valori di sviluppo (secret `dev_only_gateway_secret`); `identity` usa sezioni `Identity:*` lette da una sola classe di opzioni con sotto-oggetti. I test di configurazione e `RealAppSettings_AreAlignedAcrossServices` si estendono ai nuovi valori. Il gestore di configurazione OIDC del gateway è un wrapper (`BffOidcConfigurationManager`) che compone gli endpoint (autorizzazione pubblico, token e revoca interni) con le chiavi del `JwksConfigurationManager` di `ServiceDefaults`.
**Rationale:** Evita che le nuove chiavi facciano fallire `GatewayOptions` (`ErrorOnUnknownConfiguration`) e mantiene i segreti di sviluppo nella stessa forma delle altre password `dev_only_*`.
**Alternatives considered:** Estendere `GatewayOptions` (mescola limiti del corpo e autenticazione, e rompe `OptionsTests`).
**Consequences:** Un file di configurazione in più per il gateway; l'integrazione dei test (`ServiceConfiguration.Load`) lo legge già.

### DEC-020: Canale interno delle chiavi, tipo del token e ritentativi del gestore delle chiavi
**Decision:** Fuori da Development `Auth:BackchannelAddress` deve essere `https` oppure un indirizzo di loopback (`127.0.0.1`, `::1`, `localhost`): in ogni altro caso l'avvio fallisce con un messaggio che nomina la chiave; in Development è ammesso anche `http` non di loopback solo se esplicito. Gli access token si accettano solo con intestazione `typ` = `at+jwt` (`ValidTypes`), che OpenIddict emette per gli access token. Il gestore delle chiavi legge la risposta con un tetto esplicito di 1 MiB, non segue i redirect, misura gli intervalli con un orologio monotono (`GetTimestamp`), registra il tempo del tentativo dopo il fallimento e non perde una richiesta di ricarica arrivata durante il download; rifiuta un insieme di chiavi se una chiave RSA è malformata o ha meno di 2048 bit, in coerenza con DEC-009 (resta valido quello precedente).
**Rationale:** Chi altera il canale delle chiavi può firmare token propri: serve un trasporto fidato; `typ` impedisce che un altro JWT dello stesso issuer con `aud` coincidente valga come access token; i ritentativi non devono amplificare un guasto di `identity`.
**Alternatives considered:** Accettare `http` ovunque (rete interna): bypass totale se il canale è alterato; imporre `https` anche in loopback: richiederebbe certificati locali per ogni servizio senza beneficio sulla stessa macchina.
**Consequences:** In produzione, con `identity` su un'altra macchina, serve TLS sul canale interno; `identity` (T06) deve emettere gli access token con `typ` `at+jwt` (comportamento predefinito di OpenIddict, verificato da un test).

### DEC-021: Il rinnovo del refresh token non dipende dallo security stamp
**Decision:** L'endpoint token rifiuta il rinnovo solo per utente inesistente, bloccato o per autorizzazione/token revocati; non confronta lo `security_stamp`. Il cambio password revoca esplicitamente tutti i token dell'utente (`ITokenRevocation.RevokeAllAsync`); `POST /account/credentials` ruota lo stamp della sessione di `identity` ma non revoca i token OAuth. `NoOpTokenRevocation` viene sostituita (`Replace`) dall'implementazione reale e un test lo verifica.
**Rationale:** `credentials` (un account nato da Strava che aggiunge email e password) ruota lo stamp: confrontarlo al rinnovo ucciderebbe la sessione del gateway entro 10 minuti senza motivo di sicurezza; per il cambio password basta la revoca esplicita, che T05 già chiama.
**Alternatives considered:** Confrontare lo stamp al rinnovo (disconnette l'utente dopo `credentials`); non ruotare lo stamp in `credentials` (diverge dal comportamento di Identity per `AddPassword`).
**Consequences:** Se `RevokeAllAsync` fallisce dopo il cambio password la password è cambiata ma i token restano validi fino alla scadenza (il cookie di `identity` è già invalidato dallo stamp); il fallimento restituisce 500 e il web deve rifare il cambio.

### DEC-022: Il canale interno http è dichiarato sicuro con `X-Forwarded-Proto: https`
**Decision:** Fuori da Development OpenIddict richiede che la richiesta sia vista come https: i client del canale interno verso `identity` (`JwksConfigurationManager` dei servizi, il gateway per token e revoca) inviano sempre `X-Forwarded-Proto: https` quando `Auth:BackchannelAddress` è `http` (ammesso solo su loopback fuori da Development, DEC-020), e `identity` si fida di quell'intestazione solo dai proxy fidati (`Identity:TrustedProxies`, predefinito loopback). Un test in Production prova richieste http da loopback a `/.well-known/jwks`, `/connect/token` e `/connect/revocation` con e senza l'intestazione (senza → rifiutate, con → accettate).
**Rationale:** Evita di disattivare il requisito di trasporto sicuro di OpenIddict e di introdurre eccezioni per «richieste da loopback», che un proxy locale potrebbe far apparire legittime; il canale è comunque ristretto a loopback o https.
**Alternatives considered:** Disattivare `DisableTransportSecurityRequirement` in produzione (nessuna protezione se `identity` fosse raggiungibile da fuori); trattare come sicure le richieste da loopback (un reverse proxy locale inoltrerebbe richieste esterne come loopback).
**Consequences:** `JwksConfigurationManager` (T02) e il gateway (T08) aggiungono l'intestazione quando l'indirizzo è http; se `identity` passa a https la funzione resta innocua.
