# gateway

Punto d'ingresso unico verso i servizi (YARP). **Non contiene logica di business né database.**

- **Responsabilità:** routing `/api/<servizio>/...`, confine di sicurezza sull'identità del client, limite del corpo delle richieste e **BFF**: client OIDC riservato di `identity` con sessione in memoria (vedi «Sessione BFF»). Le rotte dei servizi richiedono la sessione e ricevono solo il token del gateway, ogni metodo non sicuro verso `/api/*` richiede l'intestazione anti-CSRF (vedi «Rotte protette e CSRF»). Espone anche la rotta **pubblica** del webhook di Strava verso `ingestion` e **blocca** i percorsi interni di `identity` (vedi «Webhook di Strava» e «Blocco dei percorsi interni»).
- **Dati posseduti:** nessuno.
- **Eventi:** nessuno (nessuna dipendenza da NATS né da `Metrica.Messaging`).
- **Dipendenze:** solo `Yarp.ReverseProxy`, `Microsoft.AspNetCore.Authentication.OpenIdConnect` (client OIDC del BFF, T08) e `Metrica.ServiceDefaults` (correlationId, `/health/live`, telemetria, log JSON).
- **Stato:** walking skeleton implementato (T14) e, con la feature `identity`, BFF, rotte protette dalla sessione e CSRF (T08, T09); decisione in [ADR 0009](../../../ARCHITECTURE/adr/0009-autenticazione-identity-openiddict.md). Con la feature `strava-sync` (T04): rotta pubblica del webhook di Strava e blocco dei percorsi interni di `identity`, decisioni DEC-003 e DEC-016 di [ADR 0010](../../../ARCHITECTURE/adr/0010-sincronizzazione-strava.md). In sviluppo il tunnel per il webhook punta a questo gateway (porta 5080), non a Vite (`docs/getting-started.md`). Con la feature `analytics` ([ADR 0011](../../../ARCHITECTURE/adr/0011-analisi-e-metriche.md), DEC-012): rotta `/api/analytics/{**remainder}` (policy `session`, prefisso tolto) e cluster `analytics` verso `127.0.0.1:5084`, scope `analytics` richiesto dal BFF; le sessioni già aperte richiedono un nuovo accesso. Con la feature `training-plan` ([ADR 0012](../../../ARCHITECTURE/adr/0012-programmazione-e-matching.md), DEC-009): rotta `/api/training-plan/{**remainder}` (policy `session`, prefisso tolto, `ActivityTimeout` 100 s) e cluster `training-plan` verso `127.0.0.1:5085`, scope `training-plan` richiesto dal BFF; anche qui le sessioni già aperte richiedono un nuovo accesso.

Vedi [`ARCHITECTURE/01-services.md`](../../../ARCHITECTURE/01-services.md).

## Rotte

Percorsi relativi; la query string arriva intatta (salvo `userId`, vedi sotto). Ogni percorso che non corrisponde a una rotta
risponde 404 dal gateway, senza contattare alcun backend (nessuna rotta generica `/api/{servizio}`). I metodi non sono ristretti:
un metodo inconsueto (TRACE, PROPFIND…) su un percorso valido arriva al backend, che lo rifiuta; `CONNECT` dà 502.

| Richiesta al gateway | Cluster | Il backend riceve |
|---|---|---|
| `/api/identity/{**remainder}` | `identity` (`http://127.0.0.1:5083`) | `/{**remainder}` (prefisso `/api/identity` tolto; senza sessione) |
| `/api/ingestion/{**remainder}` | `ingestion` (`http://127.0.0.1:5081`) | `/{**remainder}` (es. `POST /api/ingestion/uploads` → `POST /uploads`) |
| `/api/activities` e `/api/activities/{**remainder}` | `activities` (`http://127.0.0.1:5082`) | `/activities/{**remainder}` (es. `/api/activities` → `/activities`, `/api/activities/{id}` → `/activities/{id}`) |
| `/api/analytics/{**remainder}` | `analytics` (`http://127.0.0.1:5084`) | `/{**remainder}` (prefisso `/api/analytics` tolto, come per ingestion; es. `GET /api/analytics/profile` → `GET /profile`) |
| `/api/training-plan/{**remainder}` | `training-plan` (`http://127.0.0.1:5085`) | `/{**remainder}` (prefisso `/api/training-plan` tolto; es. `GET /api/training-plan/calendar` → `GET /calendar`); policy `session`, `ActivityTimeout` 100 s |
| `/webhooks/strava/{**remainder}` (pubblica, fuori da `/api`) | `ingestion` | lo stesso percorso e la stessa query, **senza** togliere alcun prefisso (vedi «Webhook di Strava») |

- Un'unica rotta per servizio: `/api/activities/{**remainder}` accetta anche `/api/activities` senza resto. Il prefisso si toglie con
  `PathRemovePrefix` (per activities solo `/api`, così `/activities` resta nel percorso).
- `/api/activitiesXYZ`, `/api/ingestionXYZ`, `/api/analyticsXYZ` e `/api/training-planXYZ` **non** corrispondono (il confine è il segmento): 404 dal gateway.
- **Barra finale** (conservata, mai raddoppiata): `/api/activities/` → il backend riceve `/activities/`; `/api/activities/{id}/` →
  `/activities/{id}/`; `/api/ingestion/uploads/` → `/uploads/`. ASP.NET Core ignora la barra finale nelle rotte (verificato con un
  test su una minimal API vera), quindi `GET /activities/` risponde come `GET /activities`.
- `/api/ingestion` e `/api/ingestion/` (senza resto) inoltrano `/` a ingestion (404 del servizio). Con `/{**remainder}` il gateway
  inoltra qualunque percorso di ingestion, quindi anche le sue `/health/*` e, in Development, `/openapi/v1.json` sono raggiungibili da
  `/api/ingestion/...`: nessun dato sensibile, ma va ricordato se si restringe la superficie.
- Metodi inoltrati con lo stesso metodo (GET, POST, PUT, PATCH, DELETE, HEAD verificati).
- Risposte dei backend inoltrate com'è (stato, corpo `ProblemDetails`, intestazioni di contenuto). Backend irraggiungibile → 502 con
  corpo vuoto (nessun nome di host né stack); backend fermo oltre l'`ActivityTimeout` → 504.

## Confine di sicurezza sull'identità (REQ-021)

I backend ricavano l'utente solo dal proprio principal; il gateway non aggiunge mai identità e toglie quella dichiarata dal client:

- **Intestazioni rimosse** (confronto senza distinzione di maiuscole, per tutte le rotte, anche quelle aggiunte dal file di
  configurazione, anche se una trasformazione di configurazione prova a impostarle): quelle che iniziano per `X-User`, `X-Auth`,
  `X-Identity`, `X-Claim`, `X-Principal`, `X-Authenticated`, più `X-Forwarded-User`, `X-Remote-User`, `X-Claims` e, in più rispetto al
  minimo del piano, `X-Forwarded-Email`, `X-Forwarded-Preferred-Username`, `X-Forwarded-Groups`, `Remote-User`. Una `X-Authority` o una
  `X-Username` qualunque sono quindi rimosse (la regola è sul prefisso).
- **Parametro di query `userId`** rimosso (senza distinzione di maiuscole, anche ripetuto o con il nome codificato, es. `user%49d`);
  gli altri parametri restano come il client li ha inviati (nessuna ricodifica di `%20`, `+`, ripetizioni), tranne le sequenze `%`
  non valide (es. `%ZZ`), che YARP/ASP.NET ricodificano come `%25ZZ`. `?userId=x` da solo → nessuna query.
- **Non è un elenco esaustivo:** i nomi con underscore (`X_User_Id`) e altre intestazioni di identità di proxy specifici (`X-Original-User`,
  `X-MS-CLIENT-PRINCIPAL-ID`, …) passano. È una rete di sicurezza: i backend ricavano l'utente solo dal proprio principal e non leggono
  nessuna di queste intestazioni (REQ-021).
- **Passano:** `Content-*`, `X-Forwarded-For/Proto/Host` (impostate da YARP, sovrascrivono quelle del client; per `identity` la trasformazione `X-Forwarded` è dichiarata esplicitamente in modalità `Set`, DEC-015). `Authorization` e i cookie del client **non** passano (vedi «Rotte protette e CSRF»).
- **`X-Correlation-Id`:** il correlationId valido del client, o quello generato da ServiceDefaults, viene impostato anche sulla richiesta
  verso il backend (stesso valore della risposta al client); un valore non valido del client non arriva ai backend.
- **Log:** nessun valore di intestazione, query, corpo o nome di file; `Yarp.ReverseProxy` è filtrato a Warning in codice (a Information
  registrerebbe l'URL di destinazione con la query).

## File della mappa (mappe T01, DEC-007)

`GET|HEAD /api/maps/{**path}` è servita dal gateway stesso, non da un backend: richiede la sessione (401 a corpo vuoto) e accetta richieste a
intervalli (`Range`), con `ETag`, `Last-Modified` e `Cache-Control: private, max-age=3600`.

- **Cartella:** `Gateway:Maps:Directory`, percorso assoluto (uno relativo fa fallire l'avvio). Se manca, in Development è
  `<LocalApplicationData>/Metrica/maps`; negli altri ambienti la rotta risponde 404. Una cartella che non esiste non ferma l'avvio.
- **Contenuto atteso:** `basemap.pmtiles`, `fonts/{fontstack}/{range}.pbf`, `sprites/v4/{light|dark}[@2x].{json,png}`.
- **Solo** le estensioni `.pmtiles`, `.pbf`, `.json`, `.png` e solo dentro la cartella; file nascosti e nomi che iniziano con `.` (anche di cartella), `..`, `\`, `:` e tutto il resto → 404
  a corpo vuoto. Il percorso su disco non compare nei log. I collegamenti simbolici
  messi nella cartella vengono seguiti, anche se puntano fuori: la cartella va controllata da chi la gestisce.
- **Test:** `--filter Category=Maps`.

## Limite del corpo (REQ-020, T10)

`Gateway:MaxRequestBodyBytes` = **34.603.008 byte** (`Upload:MaxBytes` di ingestion, 32 MiB, più 1 MiB di overhead multipart); valido tra 1 e
68.157.440 (64 MiB + 1 MiB); validato all'avvio, chiavi sconosciute nella sezione `Gateway` rifiutate. Il limite vale per tutte le rotte:

- `Content-Length` oltre il limite → 413 `ProblemDetails` **prima** di contattare il backend (connessione chiusa, corpo non letto).
- Senza `Content-Length` (chunked) → il limite globale di Kestrel interrompe la lettura e risponde 413; il backend ha ricevuto al più il
  corpo fino al limite e la richiesta non si completa. **Kestrel conta anche il framing del chunked** (circa 9 byte ogni 64 KiB): un corpo
  chunked di esattamente 34.603.008 byte di dati viene rifiutato. Con `Content-Length` il limite è esatto.
- **Il 413 dei corpi grandi non è leggibile dal client.** Il gateway (come ingestion) risponde senza leggere il corpo e Kestrel
  chiude la connessione: un `HttpClient` o un `fetch` che sta ancora inviando decine di MiB vede un errore di rete
  («connection aborted» / `TypeError: Failed to fetch`), non lo stato 413 (provato: upload di 40 MiB, 12 tentativi su 12). Il 413 si legge
  con `Expect: 100-continue` o quando il corpo supera il limite di pochi byte. Il client web deve quindi controllare la dimensione
  PRIMA di inviare (limite 32 MiB, T17) e trattare un errore di rete su un upload grande come «file troppo grande o connessione interrotta».
- Il corpo sotto il limite attraversa il gateway **in streaming**, senza bufferizzazione, e arriva ai backend identico byte per byte.

## Webhook di Strava (strava-sync T04, DEC-003)

Rotta `strava-webhook`: `/webhooks/strava/{**remainder}` → cluster `ingestion`, politica `anonymous`, percorso e query inoltrati intatti
(`GET` di verifica della sottoscrizione, `POST` degli eventi). Sta **fuori da `/api`** apposta: Strava non può inviare `X-Metrica-Csrf`, e
`CsrfMiddleware` (che riguarda solo `/api/*`) resta **invariato**; un `POST` su `/api/*` senza intestazione continua a dare 403.

- **Nessuna credenziale:** modalità «pubblica» di `CredentialBoundary` (DEC-016): `Authorization`, `Proxy-Authorization` e tutti i cookie del
  client sono scartati, non si aggiunge alcun Bearer e la sessione non è richiesta (nessun 401). Il segreto, il token di verifica e
  l'`subscription_id` li controlla `ingestion`.
- **Limiti propri** (`WebhookMiddleware`, applicati prima di YARP, quindi il backend non è contattato oltre il limite):
  - `Gateway:Webhook:MaxBodyBytes` (predefinito **65536**, tra 1 e 1 MiB): `Content-Length` oltre il limite → 413 con `Connection: close`; per i corpi
    chunked il limite è imposto anche a Kestrel (`IHttpMaxRequestBodySizeFeature`).
  - `Gateway:Webhook:PermitPerMinute` (predefinito **300**, tra 1 e 100000): richieste al minuto **per indirizzo remoto** (finestra fissa di un
    minuto), oltre 429 con `Retry-After`.
  - Sono una sottosezione di `GatewayOptions`: validate all'avvio, chiavi sconosciute rifiutate.
- **Limite noto del partizionamento per indirizzo:** dietro un tunnel (ngrok, cloudflared…) l'indirizzo remoto visto dal gateway è quasi sempre
  loopback, quindi la partizione è di fatto **una sola, globale**: un flood sul webhook può esaurire i permessi e far rispondere 429 anche a
  Strava (che ritenta). `X-Forwarded-For` conta solo se arriva da un proxy di `Gateway:TrustedProxies` (vedi «Proxy attendibili»). Il segreto nel percorso e il limite di
  corpo restano le difese principali; il tetto di frequenza è una rete di sicurezza.
- **Privacy (REQ-026, DEC-012):** il segreto sta nel percorso, quindi il gateway non registra mai percorso né query della rotta (`Yarp.ReverseProxy`
  resta a Warning, i middleware non scrivono log) e `ServiceDefaults` maschera `url.path` (e toglie `url.query`) degli span ASP.NET Core dei percorsi
  `/webhooks/strava/*`, e `url.full` degli span del client HTTP verso di essi.
- **Test:** `dotnet test src/services/gateway/tests/Metrica.Gateway.Tests --filter Category=Webhook`.

## Blocco dei percorsi interni (strava-sync T04, DEC-016)

La rotta `identity` è anonima e inoltra qualunque percorso: senza blocco gli endpoint di servizio e il client `client_credentials` sarebbero
raggiungibili da Internet. `InternalPathBlockMiddleware` (dopo `CsrfMiddleware`, prima di YARP) risponde **404 a corpo vuoto** e **senza
contattare identity** per i percorsi che, dopo la rimozione del prefisso `/api/identity`, cadono sotto `/internal/` o sono `/connect/token`,
`/connect/revocation` o `/connect/introspect`.

- **Normalizzazione:** il confronto è sul percorso normalizzato: percent-encoding decodificato (anche doppio, es. `%2569nternal`), `\` come `/`,
  barre duplicate e segmenti `.` eliminati, `..` risolti, senza distinzione di maiuscole, con o senza barra finale. Un POST senza `X-Metrica-Csrf`
  dà ancora 403 (il CSRF viene prima).
- **Restano raggiungibili** i flussi di accesso: `/api/identity/connect/authorize`, `external/*`, `account/*`, `health/*`, `connect/userinfo`…
  (blocco per elenco, non allowlist: DEC-016). Vale solo per `/api/identity`: le altre rotte non sono toccate.
- **Il token si ottiene solo dall'indirizzo interno di identity.** Il back-channel del gateway (scambio del codice, rinnovo, revoca) non passa dal
  gateway; i test di integrazione che prima chiamavano `POST /api/identity/connect/token` (`ManualOidc`) usano l'indirizzo interno.
- Il limite di frequenza di `client_credentials` in `identity` resta come seconda difesa.

## Proxy attendibili

`Gateway:TrustedProxies` (elenco, predefinito vuoto) contiene i soli indirizzi IP dei proxy da cui si accettano `X-Forwarded-For` e
`X-Forwarded-Proto` (REQ-011); reti, porte e nomi fanno fallire l'avvio. Conta solo l'ultimo salto. L'indirizzo e lo schema del client
valgono per tutto il gateway: limite del webhook, cookie del BFF e intestazioni inoltrate a `identity`, che a sua volta deve avere il
gateway in `Identity:TrustedProxies`. Gli IPv4 vanno scritti per esteso, gli IPv6 senza parentesi quadre. `X-Original-For` e
`X-Original-Proto` non si inoltrano ai servizi. Con l'elenco vuoto le intestazioni non si accettano, anche con
`ASPNETCORE_FORWARDEDHEADERS_ENABLED`, con una sola eccezione: il cookie del BFF tiene conto di `X-Forwarded-Proto: https` da un
chiamante di loopback, soltanto per l'attributo `Secure`.

## Timeout

- `ActivityTimeout` di YARP esplicito nei cluster: 100 s (`00:01:40`, il valore predefinito di YARP). È un timeout di **inattività**: si
  riazzera a ogni operazione sul corpo o sulla risposta. Un upload lento ma che avanza non viene tagliato, per quanto duri in totale; uno
  fermo per oltre 100 s sì. Nessun `Timeout` totale sulla rotta.
- Resta il minimo di velocità di Kestrel sul corpo (240 byte/s dopo 5 s di tolleranza) contro i client che inviano a goccia.

## Configurazione

`appsettings.json`: Kestrel **solo** su `http://localhost:5080` (DEC-009: il gateway ascolta su `localhost`, i servizi su `127.0.0.1`;
mai `0.0.0.0`), `Gateway:MaxRequestBodyBytes` (e, facoltativa, `Gateway:Webhook:{MaxBodyBytes, PermitPerMinute}`) e la sezione `ReverseProxy` (rotte e cluster, indirizzi `127.0.0.1:5081`, `127.0.0.1:5082`, `127.0.0.1:5083`, `127.0.0.1:5084` e `127.0.0.1:5085`).
`AllowedHosts` è `*` (limite noto: nessuna restrizione dell'`Host`; ristretto a `localhost;127.0.0.1` fermerebbe il DNS rebinding, non il CSRF). Il CSRF è chiuso dall'intestazione obbligatoria `X-Metrica-Csrf: 1` sui metodi non sicuri (T09, DEC-011) e dalla sessione (un form cross-site non può né impostare l'intestazione né ottenere un token). `appsettings.Development.json` (T08) contiene solo `Auth` e `Bff` con i valori di sviluppo (secret `dev_only_gateway_secret`); nessuna identità di sviluppo fissa (l'identità la dà la sessione). Il dev server di Vite
inoltra `/api` al gateway. Per ridefinire un indirizzo: `ReverseProxy:Clusters:<ingestion|activities|analytics|identity|training-plan>:Destinations:primary:Address`.

## Salute

`/health/live` risponde 200 senza chiamare i backend. `/health/ready` (di ServiceDefaults) non ha controlli registrati e risponde 200 finché
il processo è vivo: il gateway non ha database e non sonda i backend, la cui salute è nei rispettivi `/health/ready`.

## Test

`dotnet test src/services/gateway/tests/Metrica.Gateway.Tests`: server di prova veri su loopback con porta effimera al posto dei servizi
(nessun contenitore, nessun servizio reale; le porte 5080-5082 non si usano).

## Rotte protette e CSRF (T09)

- **Politiche:** `ingestion` e `activities` hanno `AuthorizationPolicy: session` (cookie `metrica.session` valido, definita in `BffExtensions`):
  senza sessione 401 a **corpo vuoto**, mai un redirect. `identity` ha `anonymous`. Una rotta aggiunta per configurazione senza politica è
  comunque chiusa: ogni rotta diversa da `identity` ottiene il token dalla sessione e, se non c'è, risponde 401 senza contattare il servizio.
- **Verso `ingestion` e `activities`** (`CredentialBoundary`): `Authorization`, `Proxy-Authorization` e **tutti** i cookie del client
  (compreso `metrica.session`) sono scartati; si aggiunge `Authorization: Bearer <access token della sessione>`, rinnovato se in scadenza.
  Il token è letto all'inizio della richiesta: un upload già avviato termina anche se la sessione scade subito dopo, il successivo riceve 401.
- **Verso `identity`:** `Authorization` scartata, nessun token aggiunto; dei cookie passano solo `metrica.identity`, `metrica.external` e
  `.AspNetCore.Correlation.Strava.*` (confronto esatto, maiuscole comprese). Mai `metrica.session` né i cookie di correlazione e di nonce
  del client OIDC del gateway (`.AspNetCore.Correlation.oidc.*`, `.AspNetCore.OpenIdConnect.Nonce.*`). `X-Forwarded-For` lo imposta il gateway.
- **CSRF (DEC-011):** `CsrfMiddleware` è il primo middleware: ogni metodo diverso da GET, HEAD e OPTIONS verso `/api/*` (anche `/api/bff/logout` e
  `/api/identity/*`) senza `X-Metrica-Csrf: 1` (un solo valore, esattamente `1`) dà 403 ProblemDetails `urn:metrica:problem:csrf-required`, prima di
  limite del corpo, autenticazione e proxy (il corpo non è letto, il backend non è contattato, anche con cookie valido). Nessun CORS: un preflight
  non è approvato. Ogni client scritto a mano (curl, script) deve inviare l'intestazione sui metodi non sicuri.

## Sessione BFF (T08)

Il gateway è il client OIDC riservato `metrica-gateway` di `identity` (DEC-002): codice + PKCE, token **solo sul server**, al browser un
cookie opaco. Le rotte `/api/ingestion`, `/api/activities`, `/api/analytics` e `/api/training-plan` richiedono la sessione (vedi sotto); il CSRF di `/api/*` vale anche per `/api/analytics` e `/api/training-plan`.

- **Endpoint** (tutti sotto `/api/bff`): `GET /login?next=` (avvia l'accesso; `next` solo percorso locale: inizia con `/`, non con `//` né
  `/\`, nessun carattere di controllo, altrimenti 400 `urn:metrica:problem:invalid-next` senza contattare il provider; predefinito `/`),
  `GET /signin-oidc` (ritorno del provider, gestito dal middleware; poi redirect a `next`; un errore del provider porta a `/` senza
  sessione), `POST /logout` (revoca il refresh token della sessione su `identity` con chiamata back-channel, un errore è tollerato e
  registrato senza dati; rimuove la sessione e il cookie; 204), `GET /session` (200 `{ userId, displayName }` dai claim `sub` e `name`,
  oppure 401 a corpo vuoto).
- **Cookie `metrica.session`:** `HttpOnly`, `SameSite=Lax`, `Secure` se la richiesta è https, se `X-Forwarded-Proto: https` arriva da un
  chiamante di loopback (proxy di sviluppo o terminatore TLS locale) o se `Bff:PublicOrigin` è https. Il valore è l'identificativo di
  sessione: 256 bit casuali in base64url (43 caratteri), nient'altro. Scadenza assoluta `Bff:Session:AbsoluteDays` (non scorrevole).
  Non si usa il middleware delle intestazioni inoltrate perché riscriverebbe lo schema anche verso i servizi (confine di sicurezza).
- **Archivio delle sessioni:** in memoria (`ITicketStore`); oltre `Bff:Session:MaxSessions` si espellono le più vecchie; riavviare il
  gateway perde le sessioni (nuovo accesso). Access e refresh token stanno in un oggetto immutabile per sessione, sostituito per intero a
  ogni rinnovo; nel biglietto restano solo `sub` e `name`.
- **Limiti noti dell'archivio:** `MaxSessions` espelle le sessioni **più vecchie**: un utente con un account può ripetere `GET /login` per espellere le sessioni altrui (accettato, limite alto e login che richiede credenziali). Il refresh token di una sessione espulsa, scaduta in modo assoluto o sostituita da un nuovo login (cookie `metrica.session` preesistente: la vecchia sessione si rimuove, l'id è nuovo) **non viene revocato**: scade da solo (14 giorni).
- **Cookie e `Bff:PublicOrigin` http:** fuori da Development con `Bff:PublicOrigin` http il cookie di sessione **non è `Secure`** (salvo richieste https o `X-Forwarded-Proto: https` da loopback); all'avvio il gateway registra un Warning (senza valori). `X-Forwarded-Proto` da un chiamante non di loopback è ignorato.
- **Cookie di correlazione e di nonce** del client OIDC: `SameSite=Lax`, `Secure` come sopra (DEC-017).
- **Configurazione OIDC senza discovery** (`BffOidcConfigurationManager`, DEC-006/DEC-019): issuer `Auth:Issuer`; endpoint di autorizzazione
  pubblico `Auth:Issuer` + `/connect/authorize`; token e revoca interni `Auth:BackchannelAddress` + `/connect/token` e `/connect/revocation`;
  chiavi dal `JwksConfigurationManager`. `redirect_uri` = `Bff:PublicOrigin` + `/api/bff/signin-oidc`, mai ricavato da `Host`.
  Scope: `openid profile offline_access activities ingestion analytics training-plan`. Le sessioni aperte prima dell'aggiunta di `analytics` o di `training-plan` hanno un access token senza l'audience `metrica-analytics` o `metrica-training-plan` (e il refresh non può ampliare lo scope): serve un **nuovo accesso**.
- **Canale interno** (DEC-022): se `Auth:BackchannelAddress` è `http` (solo loopback fuori da Development) le chiamate interne di token e
  revoca portano `X-Forwarded-Proto: https`.
- **Rinnovo** (`ISessionTokenProvider`/`SessionTokenProvider`): l'access token si rinnova col refresh token quando scade entro
  `Bff:Session:RefreshLeadSeconds`, con **una sola richiesta di rinnovo per sessione** (semaforo per sessione, ripulito con la sessione): con
  la rotazione un secondo scambio dello stesso refresh token sarebbe letto come riuso e revocherebbe l'autorizzazione. Se `identity` rifiuta
  (4xx) la sessione è rimossa e il risultato è `null`; se è irraggiungibile la sessione resta e si inoltra il token solo se non è scaduto.
- **Rinnovo e revoca non dipendono dal client:** le chiamate a `identity` che cambiano stato (rinnovo con rotazione, revoca) non usano `RequestAborted` (tetto: timeout di 10 s del client HTTP): se il client abortisce a metà, il refresh token ruotato viene comunque salvato e, al logout, la sessione viene comunque rimossa. Solo l'attesa sul semaforo dipende dalla richiesta (al logout al massimo 15 s). Solo 400/401 di identity (`invalid_grant`, `invalid_client`) rimuovono la sessione; 408, 429, altri 4xx, 5xx e timeout lasciano la sessione e dopo un insuccesso non si ritenta per `Bff:Session:RefreshRetrySeconds` (predefinito 5, 0-300), così N richieste non attendono N tentativi in serie. Il canale interno non usa il proxy di sistema né segue redirect.
- **Configurazione** (`Auth` e `Bff`, obbligatorie e valide: avvio fallito con un messaggio che nomina la chiave, mai il valore; il secret non
  è mai registrato): `Bff:{PublicOrigin, ClientId, ClientSecret, Session:{AbsoluteDays, RefreshLeadSeconds, MaxSessions, RefreshRetrySeconds}}`. Fuori da
  Development `Auth:BackchannelAddress` deve essere https o di loopback (DEC-020). `Gateway:*` è invariata.
- **Log:** mai token, codici, `state`, secret né identificativo di sessione (i log di autenticazione sono tenuti a Warning da ServiceDefaults).
- **Test:** `--filter Category=Bff` con un provider OIDC finto in processo (`FakeOidcProvider`), senza Docker.
