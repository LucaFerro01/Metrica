# Guida iniziale

Come avviare Metrica sul proprio computer, provarlo a mano, eseguire i test e risolvere i problemi più comuni. Il comando di avvio è uno solo per sistema operativo: gli script `scripts/dev.ps1` (Windows) e `scripts/dev.sh` (Linux, macOS, Git Bash) hanno le stesse opzioni e gli stessi messaggi.

> **Stato:** scheletro del sistema con accesso e sincronizzazione Strava. Funzionano registrazione e accesso (email e password; Strava se configurato, vedi *Accesso e Strava*), il caricamento di file GPX/FIT, l'elenco e il dettaglio delle attività di ciascun utente (con la fonte e, per Strava, i segmenti) e, **solo se la accendi** (`Sync__Enabled=true`, vedi *Webhook di Strava*), la sincronizzazione delle attività da Strava: storico di 12 mesi, webhook, stato nel Profilo. Con i servizi `activities` e `analytics` c'è anche la pagina **Analisi** (profilo fisiologico, zone, carico, forma, record, stime; vedi *Provare l'analisi*). Con `training-plan` ci sono anche la **Programmazione** (Libreria, Calendario, Piani e Dashboard; vedi *Provare la programmazione*). Manca ancora Zepp: vedi [`README.md`](../README.md) e [`ARCHITECTURE/`](../ARCHITECTURE/README.md).

Questa guida riguarda lo **sviluppo sul proprio computer**. Per installare Metrica sul server di casa: [deploy.md](deploy.md).

## Prerequisiti

| Strumento | Versione | Note |
|---|---|---|
| .NET SDK | **11.0.100** o più recente della stessa serie (vedi [`global.json`](../global.json)) | I progetti hanno come target `net10.0`: serve anche il runtime **ASP.NET Core 10** (`dotnet --list-runtimes` deve mostrare `Microsoft.AspNetCore.App 10.x`). |
| Node.js | **22** o più recente | `node --version` |
| pnpm | **12** (`packageManager` di [`src/web/package.json`](../src/web/package.json)) | Si installa con `npm install -g pnpm@12` oppure si attiva con `corepack enable` (poi riaprire il terminale). `pnpm --version` deve mostrare 12.x. |
| Docker o Podman | con `compose` | Docker Desktop (Windows, macOS) o Docker Engine (Linux); in alternativa Podman con `podman compose`. Il runtime deve essere **avviato**. |
| `curl` | qualsiasi | Solo per `dev.sh` (controllo dello stato dei servizi) e per le prove a mano. Su Windows PowerShell usare `curl.exe` (vedi *Problemi comuni*). |

Gli script controllano i prerequisiti prima di avviare qualcosa e, se manca qualcosa, dicono come rimediare.

## Avvio

Dalla radice del repository (gli script funzionano anche da un'altra cartella di lavoro):

```powershell
# Windows (Windows PowerShell 5.1; provato solo con questa versione)
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\dev.ps1
```

```bash
# Linux, macOS, Git Bash
bash scripts/dev.sh
```

`-ExecutionPolicy Bypass` vale solo per quel processo: non cambia le impostazioni del computer.

Lo script, in ordine:

1. controlla i prerequisiti e che le porte da usare siano libere (in caso contrario dice quale processo le occupa);
2. avvia l'infrastruttura con `docker compose -f deploy/compose.yaml up -d` (PostgreSQL con TimescaleDB e NATS; con `podman compose` se Docker manca o non risponde) e attende che siano pronti;
3. compila **una volta sola e in sequenza** `identity`, `ingestion`, `activities`, `analytics`, `training-plan` e `gateway` (sei `dotnet run` paralleli si pesterebbero i file di compilazione condivisi);
4. avvia i sei servizi uno alla volta con `dotnet run --no-build`, in ambiente `Development`, e attende `/health/live` di ciascuno (identity, ingestion, activities, analytics, training-plan, gateway): `identity` per primo (applica da sola la sua migrazione) e il `gateway` per ultimo, perché ha bisogno di `identity` in salute (chiavi e server OIDC);
5. avvia il web (`pnpm -C src/web dev`; se manca `src/web/node_modules` esegue prima `pnpm -C src/web install --frozen-lockfile`) e attende `http://localhost:5173`;
6. stampa gli indirizzi utili e resta in primo piano.

La **prima volta** servono alcuni minuti (immagini dei contenitori, ripristino dei pacchetti NuGet e npm, compilazione); i riavvii successivi richiedono circa 20 secondi con le immagini e le dipendenze già presenti (tempo misurato su una macchina di sviluppo; varia con il carico). I log di ogni processo sono in `.dev-logs/` (un file per servizio: `identity.log`, `ingestion.log`, `activities.log`, `analytics.log`, `training-plan.log`, `gateway.log`, `web.log`; cartella ignorata da git); l'elenco dei processi avviati è in `.dev-logs/pids`.

### Fermare

- **Ctrl+C** nella finestra dello script: ferma i servizi e il web (l'albero di processi completo). L'infrastruttura resta attiva, così il riavvio è rapido.
- Da un altro terminale: `scripts\dev.ps1 -Stop` (o `bash scripts/dev.sh --stop`): fa lo stesso e lo script in primo piano termina.
- Per fermare **anche** i contenitori: `scripts\dev.ps1 -StopInfra` (o `--stop-infra`). Esegue `compose down` **senza `-v`**: i volumi `metrica_*` e quindi i dati di sviluppo restano.
- Ferma ciò che hai avviato con lo stesso script (`dev.ps1` o `dev.sh`): ciascuno riconosce solo i propri processi e, se trova quelli dell'altro, lo dice senza toccarli.
- Se `-Stop` viene dato mentre lo script gira in una shell interattiva (non lanciato con `powershell -File`), non chiude quella shell: stampa «premi Ctrl+C nella finestra dello script».

Se i processi di un avvio precedente sono ancora attivi, lo script lo dice e non ne avvia di nuovi.

### Opzioni

| Windows (`dev.ps1`) | Linux, macOS, Git Bash (`dev.sh`) | Effetto |
|---|---|---|
| `-NoInfra` | `--no-infra` | Non avvia l'infrastruttura (PostgreSQL e NATS già attivi; lo script verifica che rispondano). |
| `-NoWeb` | `--no-web` | Non avvia il web. |
| `-Stop` | `--stop` | Ferma servizi e web avviati dallo script. |
| `-StopInfra` | `--stop-infra` | Come sopra, poi `compose down` (senza `-v`). |
| `-Runtime docker\|podman` | `--runtime docker\|podman` | Sceglie il runtime dei contenitori. Predefinito: il primo che funziona tra `docker` e `podman`; si può fissare anche con la variabile `METRICA_CONTAINER_RUNTIME`. |
| `-Help` | `--help` | Mostra l'aiuto. |

Non esiste un'opzione per esporre il web sulla rete, di proposito (vedi *Accesso e Strava*).

### Avvio a mano (senza script)

Equivalente a quello che fanno gli script, utile per capire o per eseguire un solo pezzo. Dalla radice del repository:

```bash
docker compose -f deploy/compose.yaml up -d      # con Podman: podman compose -f deploy/compose.yaml up -d
dotnet build src/services/identity/src/Metrica.Identity/Metrica.Identity.csproj
dotnet build src/services/ingestion/src/Metrica.Ingestion/Metrica.Ingestion.csproj
dotnet build src/services/activities/src/Metrica.Activities/Metrica.Activities.csproj
dotnet build src/services/analytics/src/Metrica.Analytics/Metrica.Analytics.csproj
dotnet build src/services/training-plan/src/Metrica.TrainingPlan/Metrica.TrainingPlan.csproj
dotnet build src/services/gateway/src/Metrica.Gateway/Metrica.Gateway.csproj
# un terminale per servizio, in questo ordine (identity prima del gateway), ambiente Development:
dotnet run --no-build --project src/services/identity/src/Metrica.Identity
dotnet run --no-build --project src/services/ingestion/src/Metrica.Ingestion
dotnet run --no-build --project src/services/activities/src/Metrica.Activities
dotnet run --no-build --project src/services/analytics/src/Metrica.Analytics
dotnet run --no-build --project src/services/training-plan/src/Metrica.TrainingPlan
dotnet run --no-build --project src/services/gateway/src/Metrica.Gateway
pnpm -C src/web dev
```

I profili `Properties/launchSettings.json` impostano già `ASPNETCORE_ENVIRONMENT=Development`. Gli script invece avviano con `--no-launch-profile` e impostano da soli `ASPNETCORE_ENVIRONMENT=Development`: se anche tu usi `--no-launch-profile`, impostala a mano (senza `ASPNETCORE_ENVIRONMENT=Development` il servizio parte in `Production`: niente migrazioni automatiche, niente chiavi e configurazione di sviluppo, e `identity` rifiuta l'avvio perché mancano le chiavi). Compilare prima, una volta e in sequenza, e poi avviare con `--no-build` evita le collisioni sui file `obj` condivisi quando si lanciano più servizi insieme.

## Provare a mano (AC-001)

1. Avvia tutto con lo script e apri **http://localhost:5173**: senza sessione il web porta alla pagina di accesso. La prima volta **registrati** (vedi *Primo accesso*).
2. Vai alla pagina **Carica** e scegli un file `.gpx` o `.fit`. Campioni pronti in [`src/services/ingestion/tests/Metrica.Ingestion.Tests/Samples/`](../src/services/ingestion/tests/Metrica.Ingestion.Tests/Samples/): `run.gpx` (corsa) e `ride.fit` (bici con frequenza cardiaca e potenza). Gli altri due sono casi limite dei test: `gpx-no-elevation.gpx` (senza quota, accettato) e `gpx-no-time.gpx` (senza istanti: rifiutato come non valido).
3. Dopo pochi secondi l'attività compare nell'**elenco** (riga «in elaborazione» prima, poi quella vera); aprila per vedere il **dettaglio** (distanza, durata, dislivello, frequenza cardiaca, potenza, giri).
4. Caricando di nuovo lo stesso contenuto (anche con un altro nome) il sistema risponde «duplicato» e non crea una seconda attività: i campioni risultano duplicati se sono già stati caricati nel database di sviluppo (vedi *Ripulire i dati di prova*).

Da riga di comando il gateway richiede una **sessione** (cookie) e, sui metodi non sicuri, l'intestazione `X-Metrica-Csrf: 1`; senza sessione `/api/activities` e `/api/ingestion/...` rispondono 401. Per provare l'API a mano senza browser vedi *Lavorare senza login*; per vedere la sessione:

```bash
curl.exe -i http://localhost:5173/api/bff/session     # 401 senza sessione (PowerShell: curl.exe, non curl)
curl.exe http://localhost:5173/api/identity/external/providers    # {"strava":false} finché mancano i segreti di Strava
```

## Porte e indirizzi (DEC-009)

| Componente | Indirizzo | Ascolta su |
|---|---|---|
| Web (Vite) | http://localhost:5173 | `localhost`. Inoltra `/api` al gateway (nessun CORS). |
| Gateway (YARP, con BFF) | http://localhost:5080 | `localhost`. `/api/bff/{login,signin-oidc,logout,session}` (sessione), `/api/identity/{...}` → identity (senza sessione), `/api/ingestion/{...}` → ingestion, `/api/activities/{...}` → activities, `/api/analytics/{...}` → analytics e `/api/training-plan/{...}` → training-plan (con sessione); `/webhooks/strava/{segreto}` → ingestion (pubblica, senza sessione né CSRF: è la rotta a cui deve puntare il tunnel per il webhook di Strava). |
| `identity` | http://127.0.0.1:5083 | solo `127.0.0.1`. Utenti, accesso, token, Strava; il browser lo vede come `/api/identity` sull'origine del web. |
| `ingestion` | http://127.0.0.1:5081 | solo `127.0.0.1` |
| `activities` | http://127.0.0.1:5082 | solo `127.0.0.1` |
| `analytics` | http://127.0.0.1:5084 | solo `127.0.0.1`. API di profilo, zone, metriche e letture (dietro il gateway: `/api/analytics`); consuma gli eventi di `activities`. 401 senza token o con un'altra audience, 404 per un percorso che non esiste. |
| `training-plan` | http://127.0.0.1:5085 | solo `127.0.0.1`. Piani di allenamento (dietro il gateway: `/api/training-plan`); il gateway chiede lo scope `training-plan` (audience `metrica-training-plan`). 401 senza token o con un'altra audience. |
| PostgreSQL | `127.0.0.1:5432` (database `metrica`, uno schema e un ruolo per servizio) | solo `127.0.0.1` (compose) |
| NATS | `nats://127.0.0.1:4222`, monitoraggio http://127.0.0.1:8222 (`/healthz`) | solo `127.0.0.1` (compose) |

Ogni servizio espone `/health/live` e `/health/ready`. In `Development` `identity`, `ingestion`, `activities`, `analytics` e `training-plan` pubblicano anche il documento OpenAPI (`/openapi/v1.json`).

**Nuovo accesso per `training-plan`.** Il gateway chiede ora anche lo scope `training-plan`: una sessione aperta prima dell'aggiornamento non lo ha. Esci e accedi di nuovo (o riavvia tutto con lo script), altrimenti le chiamate a `/api/training-plan` rispondono 401.

**Origine pubblica.** Il browser deve usare sempre **http://localhost:5173** (DEC-017): è l'origine configurata in `Auth:Issuer` (`http://localhost:5173/api/identity`) e in `Bff:PublicOrigin` dei file `appsettings.Development.json`, quella dei `redirect_uri` di Strava e del gateway e quella a cui appartengono i cookie di sessione. Con `http://127.0.0.1:5173` o con la porta 5080 direttamente l'accesso non funziona (vedi *Problemi comuni*).

Tutto ascolta solo sull'indirizzo locale: i servizi .NET e il web per scelta degli script e della configurazione, PostgreSQL e NATS perché `deploy/compose.yaml` li pubblica solo su `127.0.0.1` (DEC-009). Nulla è raggiungibile dalla rete. Le password `dev_only_*` sono valori di sviluppo e NATS non ha autenticazione.

## Accesso e Strava

I servizi non hanno più un utente fisso: `ingestion` e `activities` accettano solo i token firmati da `identity`, che il gateway tiene al posto del browser (sessione con cookie `HttpOnly`). Ogni utente vede solo i propri dati. Fuori da `Development` ogni richiesta protetta senza token riceve 401. I servizi leggono l'utente solo dal token, mai da corpo, query o intestazioni della richiesta.

**Il dev server non va mai esposto sulla rete** (`pnpm dev --host`, `vite --host`, `0.0.0.0`): gli script non lo fanno e i `redirect_uri` e i cookie valgono solo per `http://localhost:5173`.

### Primo accesso

1. Apri **http://localhost:5173**: senza sessione compare la pagina **Accedi**.
2. Scegli **Registrati**, inserisci nome visualizzato, email e password (da 12 a 128 caratteri, nessuna regola di composizione) e conferma: l'account è creato e si entra subito. Nessuna email viene inviata e nessuna viene verificata.
3. D'ora in poi **Accedi** con le stesse credenziali; **Esci** chiude la sessione. Dal **Profilo** si cambiano nome e password (il cambio password chiude tutte le sessioni) e si collega o scollega Strava.

Dopo 5 tentativi di accesso falliti l'account si blocca per 15 minuti; registrazione e accesso sono limitati a 10 richieste al minuto per indirizzo.

### Accesso con Strava (opzionale)

Senza segreti la voce Strava **non compare** nella pagina Accedi (`/api/identity/external/providers` risponde `{"strava":false}`): è il comportamento atteso e non genera errori. Per attivarla serve un'applicazione Strava tua:

1. Su https://www.strava.com/settings/api crea l'applicazione (qualunque nome e sito). Come **Authorization Callback Domain** scrivi `localhost` (solo il dominio, senza porta né percorso).
2. Il servizio usa come `redirect_uri` `http://localhost:5173/api/identity/external/strava/callback` (`<Auth:Issuer>/external/strava/callback`): non va configurato su Strava oltre al dominio, ma è l'indirizzo che deve essere raggiungibile dal tuo browser (quindi apri sempre il web da `http://localhost:5173`). Gli scope richiesti sono `read,activity:read_all`.
3. Imposta **Client ID** e **Client Secret** dell'applicazione come segreti utente di `Metrica.Identity` (restano fuori dal repository, nel profilo del tuo utente; **nessun valore va scritto in file del repository**):

   ```bash
   dotnet user-secrets set "Strava:ClientId" "<client id>" --project src/services/identity/src/Metrica.Identity
   dotnet user-secrets set "Strava:ClientSecret" "<client secret>" --project src/services/identity/src/Metrica.Identity
   ```

   (per vederli: `dotnet user-secrets list --project ...`; per toglierli: `dotnet user-secrets clear --project ...`).
4. Riavvia `identity` (basta rilanciare lo script: i segreti si leggono all'avvio). Ora `providers` risponde `{"strava":true}` e la pagina Accedi mostra **Continua con Strava**.

Un'applicazione Strava nuova, di norma, può essere usata solo dal suo proprietario finché Strava non ne amplia la capacità: per provare basta il tuo account. Una sola chiave configurata (solo l'ID o solo il secret) vale come nessuna: Strava resta assente e l'avvio registra quale chiave manca, mai il valore. Un account nato da Strava non ha email né password: per scollegare Strava prima si aggiungono le credenziali dal Profilo.

### Webhook di Strava (sincronizzazione automatica)

La sincronizzazione riceve da Strava gli eventi (attività create, modificate, cancellate; revoca dell'autorizzazione) con un **webhook pubblico**. Per provarlo sul tuo computer servono un tunnel, tre segreti di `ingestion` e la sottoscrizione, che si crea con gli script. Senza questi passi tutto il resto funziona come prima: il webhook risponde 404 a ogni richiesta.

**1. Tunnel verso il gateway (porta 5080, non Vite).** Strava chiama l'indirizzo pubblico con `GET` e `POST` su `/webhooks/strava/<segreto>`. Quella rotta esiste solo nel **gateway** (`http://localhost:5080`), che la inoltra a `ingestion`: il tunnel deve puntare lì, **non** al dev server Vite (5173) e non direttamente a `ingestion` (5081). Il tunnel deve essere **https** (Strava non accetta altro). Qualunque strumento va bene (ad esempio `cloudflared tunnel --url http://localhost:5080` o `ngrok http 5080`): annota l'indirizzo pubblico che stampa, senza barra finale. Il tunnel espone **solo** quella rotta pubblica del gateway; le altre rotte restano protette da sessione e CSRF, ma chiudi il tunnel quando non serve. Con un tunnel il limite di frequenza del gateway (per indirizzo) vale di fatto per tutti.

**2. Segreti nuovi.** Nessun valore va scritto in file del repository. `appsettings.Development.json` di `ingestion` **non** contiene `Strava:Webhook`: servono segreti utente (o variabili d'ambiente `Strava__Webhook__...`) di `Metrica.Ingestion`:

| Chiave | Contenuto |
|---|---|
| `Strava:Webhook:PathSecret` | Segreto che finisce nel percorso della callback: almeno 32 caratteri, solo `A-Z a-z 0-9 - _ . ~`. |
| `Strava:Webhook:VerifyToken` | Token che Strava rimanda nella sfida `hub.verify_token` (una stringa a piacere). |
| `Strava:Webhook:SubscriptionId` | Intero positivo assegnato da Strava alla creazione (vedi sotto). |

```powershell
# genera un valore casuale adatto (PowerShell); in bash: openssl rand -hex 24
$v = -join ((48..57) + (97..122) | Get-Random -Count 40 | ForEach-Object { [char]$_ })
dotnet user-secrets set "Strava:Webhook:PathSecret" $v --project src/services/ingestion/src/Metrica.Ingestion
$v = -join ((48..57) + (97..122) | Get-Random -Count 40 | ForEach-Object { [char]$_ })
dotnet user-secrets set "Strava:Webhook:VerifyToken" $v --project src/services/ingestion/src/Metrica.Ingestion
```

Il webhook è spento (404 a ogni richiesta) senza `PathSecret` e `VerifyToken`; con questi due risponde alla **sfida GET** di Strava (che arriva prima che la sottoscrizione e il suo id esistano), mentre i `POST` degli eventi sono accettati solo con **tutti e tre i valori**. Il token di verifica e il segreto del percorso non vanno mai incollati in chat, ticket o log. Le credenziali dell'applicazione Strava (`Strava:ClientId` e `Strava:ClientSecret`, già impostate per l'accesso con Strava) servono anche agli script: li cercano nei segreti di `identity`.

**Chiamata di servizio verso identity (`Identity:Client*`).** `ingestion` chiede i token di Strava a `identity` come client di servizio `metrica-ingestion`. In `Development` basta la configurazione già presente in `appsettings.Development.json` (`Identity:InternalAddress`, `Identity:ClientId`, `Identity:ClientSecret` con valore `dev_only_*`, uguale a quello registrato da `identity`): non serve fare nulla. Se vuoi un segreto tuo (o fuori da `Development`), imposta lo **stesso valore** nei segreti di entrambi i servizi (`Identity:ClientSecret` in `ingestion`; il segreto del client `metrica-ingestion` in `identity`) o nelle variabili d'ambiente corrispondenti.

**3. Creare la sottoscrizione con gli script.** Strava, prima di creare la sottoscrizione, chiama la callback con una `GET` di verifica: `ingestion` risponde con `PathSecret` e `VerifyToken` (l'id non esiste ancora). Procedura:

1. Imposta `Strava:Webhook:PathSecret` e `Strava:Webhook:VerifyToken` e avvia `ingestion` (senza `SubscriptionId`).
2. Con lo stack avviato e il tunnel attivo, crea la sottoscrizione:

   ```powershell
   powershell -NoProfile -ExecutionPolicy Bypass -File scripts\strava-webhook.ps1 create -PublicUrl https://<indirizzo-del-tunnel>
   ```

   ```bash
   bash scripts/strava-webhook.sh create --public-url https://<indirizzo-del-tunnel>
   ```

3. Lo script stampa l'**id** assegnato: impostalo come `Strava:Webhook:SubscriptionId` e riavvia `ingestion`. Finché l'id non c'è, `ingestion` risponde 404 agli eventi (ma alla sfida GET risponde); con un id sbagliato risponde 400 (l'id viene confrontato con quello del corpo).

Altri comandi (stesse opzioni nei due script):

| Windows (`strava-webhook.ps1`) | Linux, macOS, Git Bash (`strava-webhook.sh`) | Effetto |
|---|---|---|
| `list` | `list` | Mostra la sottoscrizione esistente (il segreto nel percorso della callback è mascherato). |
| `delete [-Id <id>]` | `delete [--id <id>]` | Elimina la sottoscrizione (senza id, l'unica esistente). |
| `-ApiBaseUrl <url>` | `--api-base-url <url>` | Indirizzo dell'API di Strava (predefinito `https://www.strava.com/api/v3`; o `STRAVA_API_BASE_URL`): serve per provare gli script contro un finto. |
| `-PublicUrl <url>` | `--public-url <url>` | Indirizzo pubblico del tunnel (o `METRICA_WEBHOOK_PUBLIC_URL`). |

Gli script leggono i valori dall'ambiente (`Strava__ClientId`, `Strava__ClientSecret`, `Strava__Webhook__VerifyToken`, `Strava__Webhook__PathSecret`, `Strava__Webhook__SubscriptionId`) e, se mancano, dai segreti utente di `Metrica.Ingestion` e `Metrica.Identity` (leggono direttamente il file `secrets.json` del profilo, senza avviare `dotnet`). Non stampano mai un segreto: nei messaggi `client_secret`, token di verifica e segreto del percorso compaiono come `***`. Se manca un valore dicono quale. Non esiste un parametro per passare i segreti da riga di comando, di proposito (finirebbero nella cronologia della shell).

**Limite: una sola sottoscrizione per applicazione Strava.** Una seconda `create` fallisce finché non elimini la prima (`delete`); se cambi indirizzo del tunnel (di norma a ogni avvio dei tunnel gratuiti) devi quindi **eliminare e ricreare** la sottoscrizione e aggiornare l'id. Se la sottoscrizione rimane attiva dopo la chiusura del tunnel, Strava continua a provare a consegnare gli eventi e poi la disattiva: elimina sempre la sottoscrizione a fine prova.

**Prova.** Con la sottoscrizione attiva e l'account collegato a Strava (Profilo), registra o modifica un'attività su Strava: l'evento arriva dal tunnel al gateway e a `ingestion`, e l'attività compare nell'elenco (con fonte «Strava» e i segmenti nel dettaglio). Al collegamento parte anche il recupero delle attività degli ultimi 12 mesi, il cui avanzamento si vede nel Profilo (sezione Strava) con «Sincronizza ora» per ripeterlo; con i limiti di richieste di Strava può durare molte finestre da 15 minuti. `list` mostra la sottoscrizione; `delete` la elimina. I passi completi della prova con Strava vera e che cosa annotare sono in [`agents/pflow/features/strava-sync/coverage.md`](../agents/pflow/features/strava-sync/coverage.md) (AC-020). La sincronizzazione (coda dei lavori, importazione, recupero storico, consumo degli eventi di collegamento) è **spenta di default** e nessun file `appsettings` né script di avvio la accende: per provarla imposta `Sync:Enabled` a `true` (`dotnet user-secrets set "Sync:Enabled" true --project src/services/ingestion/src/Metrica.Ingestion`, oppure la variabile `Sync__Enabled=true` prima di lanciare lo script di avvio) e riavvia `ingestion`. Senza, il webhook accetta e registra gli eventi ma nessuno li elabora. Per tornare al comportamento normale togli il segreto (`dotnet user-secrets remove "Sync:Enabled" ...`).

### Chiavi di sviluppo

In `Development` `identity` genera **una sola volta** le chiavi che servono a firmare i token e a cifrare i token di Strava e le salva **fuori dal repository**, nella cartella dei dati locali dell'utente:

| Sistema | Cartella |
|---|---|
| Windows | `%LOCALAPPDATA%\Metrica\identity-dev` |
| Linux, macOS, Git Bash | `~/.local/share/Metrica/identity-dev` |

File: `token-key` (AES-256 per i token di Strava), `signing-key.pem` (RSA di firma dei token) e `encryption-key.pem` (RSA di cifratura di codici e refresh token). Servono a far sopravvivere ai riavvii token, sessioni e dati cifrati; non sono nel repository né in `appsettings` e **non vanno mai copiati nel repository** (`*.pem` e `*.key` sono ignorati da git). Un file esistente ma illeggibile non viene rigenerato in silenzio: l'avvio di `identity` fallisce e dice di cancellarlo.

**Azzerarle:** ferma tutto (`scripts\dev.ps1 -Stop`), cancella i file (o l'intera cartella `identity-dev`) e riavvia: al primo avvio si creano chiavi nuove. Conseguenze:

- i token emessi con le vecchie chiavi non valgono più: le sessioni aperte nel gateway smettono di funzionare e bisogna **accedere di nuovo**;
- i token di Strava già salvati (cifrati nel database) diventano illeggibili: collega Strava un'altra volta;
- utenti e password nel database **restano validi**; i dati di sviluppo non vengono toccati.

### Lavorare senza login (`Dev:UserId`)

Per provare a mano un servizio senza passare dall'accesso si può attivare l'identità fissa, **solo come scelta esplicita e solo in `Development`**: gli script e gli `appsettings` non la impostano. Imposta la variabile d'ambiente prima di avviare lo script (il valore deve essere un UUID):

```powershell
$env:Dev__UserId = '00000000-0000-4000-8000-000000000001'   # PowerShell; poi scripts\dev.ps1 come al solito
```

```bash
Dev__UserId=00000000-0000-4000-8000-000000000001 bash scripts/dev.sh    # bash
```

Con `Dev:UserId` impostato `ingestion`, `activities` e `analytics` autenticano **ogni** richiesta come quell'utente, senza token: vale quindi se chiami i servizi direttamente (`curl http://127.0.0.1:5082/activities`, `curl -F "file=@percorso/del/file.gpx" http://127.0.0.1:5081/uploads`). Il **gateway e il web continuano a chiedere la sessione**: dal web serve comunque l'accesso. Ricordati di togliere la variabile (`Remove-Item Env:Dev__UserId`, o riapri il terminale): resta attiva nella sessione e, chiunque raggiunga quelle porte dalla tua macchina, agisce come quell'utente. Fuori da `Development` `Dev:UserId` viene ignorato del tutto e la richiesta senza token riceve 401.

## Provare l'analisi

1. **Nuovo accesso.** Il gateway chiede ora anche lo scope `analytics`: una sessione aperta prima dell'aggiornamento non lo ha. Esci e accedi di nuovo (o riavvia tutto con lo script), altrimenti la pagina Analisi risponde 401.
2. Apri **Analisi** e inserisci il profilo (FC massima e a riposo, FTP, soglia di ritmo, CSS, peso, altezza, data di nascita, sesso). Senza i valori necessari le metriche sono omesse e il motivo è scritto (per esempio `missing-threshold`). Ogni modifica di un valore (salvo l'altezza) avvia un **ricalcolo** in background dello storico (`Recompute:*`, acceso di default); finché dura, la pagina mostra che i numeri stanno cambiando.
3. Le attività caricate da ora in poi arrivano da sole ad `analytics`. Per quelle **già presenti** prima della feature serve la **ripubblicazione dello storico** da parte di `activities`, spenta di default: avvia il servizio con `Republish__Enabled=true` (il giro è `Republish__Round`, intero da 1; per ripetere la ripubblicazione dopo averla fatta aumentalo; `Republish__BatchSize` e `Republish__MaxBatchBytes` regolano il lotto, quest'ultimo deve essere almeno quanto la più grande attività), poi togli la variabile e riavvia.

```powershell
$env:Republish__Enabled = 'true'; $env:Republish__Round = '1'; scripts\dev.ps1     # PowerShell
Remove-Item Env:Republish__Enabled; Remove-Item Env:Republish__Round               # poi, dopo il giro
```

```bash
Republish__Enabled=true Republish__Round=1 bash scripts/dev.sh    # bash
```

Il lavoro e i limiti sono descritti nel [README di `activities`](../src/services/activities/README.md) e in [ADR 0011](../ARCHITECTURE/adr/0011-analisi-e-metriche.md).

## Provare la programmazione

1. **Nuovo accesso.** Il gateway chiede ora anche lo scope `training-plan`: una sessione aperta prima dell'aggiornamento non lo ha. Esci e accedi di nuovo (o riavvia tutto con lo script), altrimenti le pagine rispondono 401. Il servizio `training-plan` (porta **5085**, solo `127.0.0.1`) si avvia con lo script insieme agli altri e applica da solo la sua migrazione `InitialTrainingPlanSchema` **solo in `Development`**; il suo log è `.dev-logs/training-plan.log`.
2. **Profilo.** Per avere carico e target risolti inserisci in **Analisi** le soglie (FC massima e a riposo, FTP, soglia di ritmo, CSS): senza, durata e distanza si calcolano comunque, ma il carico (TSS) è «parziale» o assente e il motivo è scritto.
3. **Libreria** (`/libreria`): crea un template (per esempio riscaldamento, un blocco di ripetizioni, defaticamento), guarda l'anteprima e i totali, esporta in **FIT** (uno per segmento sportivo se è multisport) e premi «Pianifica» su una data.
4. **Calendario** (`/calendario`): vedi la voce nella settimana o nel mese, spostala, copiala, modifica titolo e step, esporta l'**ICS** di un intervallo (al più 366 giorni).
5. **Piani** (`/piani`): crea una bozza con gara, data, sport, ore e giorni disponibili (con le ipotesi mostrate), modificala, salvala, applicala a una data di inizio e leggi il confronto settimanale pianificato/svolto.
6. **Abbinamento:** carica (pagina Carica o Strava) un'attività dello stesso sport e giorno UTC con durata o distanza entro ±30% del pianificato: dopo pochi secondi la voce risulta abbinata. Nel **dettaglio attività** la sezione «Allenamento abbinato» mostra stato, spiegazione e aderenza e permette di confermare, cambiare (stesso sport, entro ±3 giorni) o sciogliere.
7. **Dashboard** (`/dashboard`): settimana corrente con aderenza, prossimi allenamenti, carico, curva CTL/ATL/TSB e piano attivo.

Configurazione (tutta in `appsettings.json` di `training-plan`, nessun segreto): `Analytics:InternalAddress` (`http://127.0.0.1:5084`) e `Analytics:TimeoutSeconds` (5), `Plans:SummariesDeadlineSeconds` (20, al più 300), `Consumers:ActivityStored|ActivityUpdated|ActivityRemoved:AckWaitSeconds` (120). Vedi il [README del servizio](../src/services/training-plan/README.md) e [ADR 0012](../ARCHITECTURE/adr/0012-programmazione-e-matching.md).

Cose da sapere:

- Le attività già presenti prima della feature si abbinano solo dopo la **ripubblicazione dello storico** di `activities` (vedi *Provare l'analisi*).
- Il **file FIT non è stato provato su un dispositivo reale**: caricalo sul tuo dispositivo e verifica; i multisport si esportano un segmento alla volta.
- I giorni sono giorni **UTC**; i multisport si pianificano ma non si abbinano; avvisi e default dei piani sono convenzioni, non soglie di sicurezza.
- Con `analytics` spento le pagine restano utilizzabili ma il carico manca (ogni richiesta che serve le soglie può costare circa 2 s su Windows prima del timeout di 5 s).

## Sfondo della mappa

Il dettaglio di un'attività con GPS mostra il percorso su una mappa. Lo sfondo (strade, nomi, acqua, uso del suolo) non è nel repository e non arriva da servizi esterni mentre usi l'app: lo scarichi tu una volta, in una cartella fuori dal repository che il gateway serve sotto `/api/maps/*`, solo con sessione (vedi il [README del gateway](../src/services/gateway/README.md)). Senza sfondo la mappa funziona lo stesso: traccia, partenza, arrivo e giri su fondo neutro, con un avviso.

> **Scegli un'area ampia, non un riquadro stretto attorno a casa.** Chi distribuisce i dati può risalire all'area scaricata (vedi *Cosa vedono i terzi*): prendi una regione intera, che comprenda anche i posti in cui ti alleni di rado.

### 1. Installare `pmtiles`

Serve il programma `pmtiles` (un solo eseguibile, senza dipendenze). Gli script **non lo installano**: scarica l'archivio per il tuo sistema dalle [release di `protomaps/go-pmtiles`](https://github.com/protomaps/go-pmtiles/releases), metti l'eseguibile in una cartella del `PATH`, riapri il terminale e controlla con `pmtiles version`. Istruzioni ufficiali: <https://docs.protomaps.com/pmtiles/cli>. Servono anche `curl` e `tar` (già presenti in Windows 10 e successivi).

### 2. Scaricare lo sfondo

Il riquadro è `minLon,minLat,maxLon,maxLat` in gradi decimali (longitudine e latitudine dell'angolo sud-ovest, poi dell'angolo nord-est); un riquadro a cavallo dell'antimeridiano non è accettato. `<riquadro>` qui sotto va sostituito con il tuo.

```powershell
# Windows: prima guarda cosa farebbe (niente rete, nessun file, pmtiles non serve), poi esegui
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\maps.ps1 -Bbox "<riquadro>" -DryRun
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\maps.ps1 -Bbox "<riquadro>"
```

```bash
# Linux, macOS, Git Bash
bash scripts/maps.sh --bbox <riquadro> --dry-run
bash scripts/maps.sh --bbox <riquadro>
```

| Windows (`maps.ps1`) | `maps.sh` | Effetto |
|---|---|---|
| `-Bbox "<riquadro>"` | `--bbox <riquadro>` | Area da estrarre (obbligatorio). |
| `-Directory <cartella>` | `--directory <cartella>` | Destinazione. Predefinita: quella del gateway in `Development` (sotto). |
| `-MaxZoom <0-15>` | `--max-zoom <0-15>` | Zoom massimo, predefinito 14. Ogni livello in più raddoppia circa la dimensione. |
| `-BuildDate <AAAAMMGG>` | `--build-date <AAAAMMGG>` | Build giornaliera di Protomaps, predefinita quella di ieri (UTC). Le date disponibili sono su <https://maps.protomaps.com/builds>: Protomaps conserva quelle dell'ultima settimana (più l'ultima di ogni versione). |
| `-DryRun` | `--dry-run` | Stampa i comandi senza eseguirli. |
| `-Help` | `--help` | Aiuto. |

Lo script scarica i font e le icone da [`protomaps/basemaps-assets`](https://github.com/protomaps/basemaps-assets) (a un commit fissato), poi estrae il riquadro con `pmtiles extract` in un file temporaneo e lo rinomina in `basemap.pmtiles`. Nella cartella sovrascrive solo i file che installa e non cancella altro.

Cartella predefinita:

| Sistema | Cartella |
|---|---|
| Windows (anche da Git Bash) | `%LOCALAPPDATA%\Metrica\maps` |
| Linux | `~/.local/share/Metrica/maps` (o `$XDG_DATA_HOME/Metrica/maps`) |
| macOS | `~/Library/Application Support/Metrica/maps` |

In `Development` il gateway legge già da lì: ricarica la pagina dell'attività e lo sfondo compare. Con un'altra cartella, o fuori da `Development` (dove senza configurazione non si serve nulla), imposta `Gateway__Maps__Directory` con il percorso **assoluto** prima di avviare il gateway:

```powershell
$env:Gateway__Maps__Directory = 'D:\dati\metrica-maps'; scripts\dev.ps1     # PowerShell
```

```bash
Gateway__Maps__Directory=/srv/metrica/maps bash scripts/dev.sh              # bash
```

### Spazio su disco

**Non misurato:** nessun estratto vero è stato ancora scaricato con questi script. La dimensione dipende da area e zoom massimo (l'intero pianeta, zoom 0-15, è circa 120 GB secondo Protomaps). Durante un aggiornamento servono insieme il file vecchio e quello nuovo.

### Aggiornare

Rilancia lo stesso comando: senza data prende la build di ieri. Non serve riavviare il gateway; il browser può tenere i file vecchi fino a un'ora. Se cambi riquadro, il nuovo estratto **sostituisce** il precedente.

Su Windows la sostituzione di `basemap.pmtiles` fallisce se il gateway lo sta leggendo proprio in quel momento: lo script ritenta e poi si ferma con un errore, lasciando l'estratto completo nel file `.basemap-<numero>.partial.pmtiles`. Chiudi le mappe aperte (o ferma il gateway) e rinominalo in `basemap.pmtiles`, così non lo scarichi di nuovo. Se non lo usi, cancellalo tu.

### Attribuzione e licenza

I dati della mappa sono di [OpenStreetMap](https://www.openstreetmap.org/copyright) (© OpenStreetMap contributors), licenza **ODbL**; le build di Protomaps sono un «Produced Work» ODbL (<https://docs.protomaps.com/basemaps/downloads>). La mappa mostra sempre «© OpenStreetMap, Protomaps»: non toglierla. Se ridistribuisci l'estratto o immagini della mappa vale la stessa licenza. I font Noto Sans sono sotto SIL Open Font License (`fonts/OFL.txt`, copiato insieme ai font); le icone derivano da [tangrams/icons](https://github.com/tangrams/icons), licenza MIT.

### Cosa vedono i terzi

Solo durante il download:

- **Protomaps** (`build.protomaps.com`) vede il tuo indirizzo IP e quali porzioni del file richiedi: da queste si ricava l'area del riquadro.
- **GitHub** vede il tuo indirizzo IP e il download di font e icone, uguale per tutti: nessuna informazione sull'area.

Quando usi l'app il browser chiede i file della mappa solo al tuo server: nessun terzo vede le zone visitate.

### Profilo altimetrico molto dettagliato

Il dettaglio chiede al massimo 5000 punti dello stream. Se hai abbassato `Activities:MaxStreamPoints` di `activities` sotto 5000, il web ripiega su 1000 punti: traccia e profilo sono meno dettagliati.

## Test

Dalla radice del repository.

```bash
dotnet build Metrica.slnx -warnaserror      # compilazione di tutta la solution, warning come errori
dotnet test Metrica.slnx                    # tutti i test .NET: richiede Docker o Podman avviato (Testcontainers)
```

`dotnet test Metrica.slnx` usa contenitori veri (TimescaleDB e NATS) tramite Testcontainers e porte effimere: non serve avviare lo stack con gli script e **non conviene farlo insieme**. Tempo indicativo: circa 4 minuti (misurato; i progetti di test girano in parallelo). I progetti senza contenitori si possono eseguire da soli, ad esempio `dotnet test src/services/gateway/tests/Metrica.Gateway.Tests`.

Web (`src/web`, [dettagli nel suo README](../src/web/README.md)):

```bash
pnpm -C src/web install --frozen-lockfile   # una tantum, o dopo un cambio di dipendenze
pnpm -C src/web lint
pnpm -C src/web typecheck
pnpm -C src/web test                        # Vitest + Testing Library
pnpm -C src/web build
```

### Test end-to-end (Playwright)

```bash
pnpm -C src/web exec playwright install chromium   # una tantum: scarica il browser (centinaia di MB)
pnpm -C src/web test:e2e
```

I test e2e compilano e servono la **build di produzione** (`pnpm build && pnpm preview --port 5173 --strictPort`) sulla porta 5173 e intercettano `/api/*`: non servono servizi né infrastruttura. Girano a 375 px e a 1280 px, con un tentativo in più (`retries: 1`). **Se hai un `pnpm dev` acceso su 5173 spegnilo prima**: il test riuserebbe quel server, che compila a freddo i moduli lazy e fa scadere asserzioni corrette.

**Prova sullo stack reale** (`real-stack.spec.ts`, solo desktop): con lo stack avviato dagli script, esegui

```powershell
$env:E2E_REAL = '1'; pnpm -C src/web exec playwright test real-stack      # PowerShell
Remove-Item Env:E2E_REAL                                                    # poi togli la variabile, o resta attiva nella sessione
```

```bash
E2E_REAL=1 pnpm -C src/web exec playwright test real-stack                # bash
```

Attenzione: **ogni esecuzione aggiunge tre attività al database di sviluppo** (vedi *Ripulire i dati di prova*).

## Rigenerare i tipi dell'API

I tipi TypeScript del web sono generati dai documenti OpenAPI dei servizi e sono committati. Dopo aver cambiato le API, con `ingestion`, `activities`, `analytics`, `identity` e `training-plan` avviati in `Development` (basta lo script, che li avvia tutti con il gateway):

```bash
pnpm -C src/web gen:api
```

poi rivedi il diff di `src/web/src/shared/api/*.d.ts` (con le sincronizzazioni Strava aggiunte i tipi di `identity`, `ingestion` e `activities` contengono `stravaStatus`, lo stato della sincronizzazione, `source` e `segments`; i file generati devono tornare uguali a quelli committati, salvo i fine riga).

## Database e migrazioni

- Le migrazioni si **applicano da sole all'avvio**, ma solo in `Development`. Alla prima migrazione di un database nuovo nel log compare un messaggio di livello `Error` di EF Core sulla lettura di `__EFMigrationsHistory` (la tabella non esiste ancora): è atteso e innocuo.
- Per crearne una nuova (esempio per `activities`; per `ingestion` cambia il percorso): `dotnet tool restore` (una tantum) e poi
  `dotnet ef migrations add <Nome> --project src/services/activities/src/Metrica.Activities --output-dir Migrations`.
  Le regole (compatibilità all'indietro, rilettura operazione per operazione) sono nel [README di `ingestion`](../src/services/ingestion/README.md).
- Lo script [`deploy/postgres/init/01-schemas.sql`](../deploy/postgres/init/01-schemas.sql) (ruoli e schemi) gira **solo alla prima creazione del volume**. Se viene modificato servono `docker compose -f deploy/compose.yaml down -v` e un nuovo avvio: **`-v` cancella i volumi e quindi tutti i dati di sviluppo** (utenti, attività, stato di NATS). Gli script non lo eseguono mai.

## Comportamenti noti

- **React `StrictMode`:** nel dev server raddoppia la prima richiesta di ogni query (smonta e rimonta i componenti). In produzione non succede.
- **File molto grandi:** il limite è 32 MiB. Oltre il limite il gateway chiude la connessione senza leggere il corpo e il browser **non riesce a leggere** il `413`; per questo il web controlla la dimensione **prima** di inviare e mostra un messaggio chiaro. Chiamando `ingestion` direttamente (porta 5081) il `413` si legge normalmente.
- **Aggiornamento dell'elenco:** la riga «in elaborazione» e l'aggiornamento automatico valgono per i file caricati nella sessione corrente del browser; dopo un ricaricamento della pagina, o per un caricamento fatto altrove, ricarica l'elenco a mano.
- **Porte dei contenitori:** gli script usano porte fisse (5432, 4222, 8222). Non cambiarle in `deploy/.env` se usi gli script: i servizi hanno gli indirizzi nei loro `appsettings` e i controlli di avvio guardano quelle porte.
- **Più runtime, dati separati:** se Docker è installato ma fermo e Podman funziona, gli script passano a Podman. Podman ha volumi propri: i dati di sviluppo creati con Docker sembrano spariti (ci sono ancora, nei volumi di Docker). Per scegliere: `-Runtime docker|podman` o `METRICA_CONTAINER_RUNTIME`.
- **Git Bash:** `dev.sh` non può verificare che un PID registrato non sia stato riusato da un altro processo (lo fa su Linux, macOS e in `dev.ps1`). Con un checkout su Windows `dev.sh` deve restare con fine riga LF: lo garantisce `.gitattributes` (non rimuoverlo e non convertirlo in CRLF).
- **Il gateway non ha CORS:** il web lo raggiunge solo attraverso il proxy di Vite (`/api`).
- **Sessioni in memoria:** il gateway tiene le sessioni in memoria. Riavviarlo (o riavviare tutto con lo script) le perde: il web torna alla pagina di accesso e si accede di nuovo (se il cookie di `identity` è ancora valido l'accesso è immediato, altrimenti si reinserisce la password). Utenti e attività restano nel database.
- **Client HTTP a mano:** sulle chiamate `POST`, `PUT`, `PATCH` e `DELETE` verso `/api/*` il gateway richiede l'intestazione `X-Metrica-Csrf: 1` (403 altrimenti); il web la aggiunge da solo.

## Problemi comuni

| Sintomo | Causa e rimedio |
|---|---|
| `Porte già occupate: porta 5173: node (PID …)` | Un altro processo usa la porta. Se è un avvio precedente dello script: `scripts\dev.ps1 -Stop`. Altrimenti chiudi il processo (Windows: `Get-NetTCPConnection -LocalPort 5173 -State Listen`; Linux/macOS: `ss -ltnp` o `lsof -iTCP:5173 -sTCP:LISTEN`). Le porte dell'infrastruttura (4222, 5432, 8222) occupate da compose già avviato: usa `-NoInfra` / `--no-infra`. |
| `Docker è installato ma non risponde` | Docker Desktop è spento o non ha finito di avviarsi: avvialo, attendi l'icona «pronto» e riprova. Con Podman: `podman machine start`. |
| `Nessun runtime di contenitori trovato` | Installa Docker Desktop o Podman (con `compose`). |
| `pnpm non trovato` | `npm install -g pnpm@12` oppure `corepack enable`; riapri il terminale. Se pnpm è appena stato installato e non si trova, riapri anche l'editor/terminale che lancia lo script (il `PATH` si legge all'avvio). |
| `Serve Node 22 o più recente` | Aggiorna Node da https://nodejs.org (o con il tuo gestore di versioni). |
| `.NET SDK non compatibile con global.json` / manca il runtime 10 | Installa l'SDK indicato in `global.json` e il runtime ASP.NET Core 10 (https://dotnet.microsoft.com/download). |
| PowerShell: `curl` non si comporta come atteso | In Windows PowerShell 5.1 `curl` è un alias di `Invoke-WebRequest`: usa `curl.exe`. |
| `scripts\dev.ps1` si chiude subito o dice che `running scripts is disabled` | Avvialo come nella sezione *Avvio* (`powershell -NoProfile -ExecutionPolicy Bypass -File scripts\dev.ps1`). |
| Percorsi che non si trovano (`src/web`, `deploy/compose.yaml`) | I comandi di questa guida sono scritti per la **radice del repository** (la cartella che contiene `Metrica.slnx`); gli script invece funzionano da qualunque cartella. |
| Un servizio non risponde entro il tempo massimo | Guarda `.dev-logs/<servizio>.log`. Cause tipiche: PostgreSQL non raggiungibile, porta occupata, errore di compilazione (mostrato dallo script). |
| Il caricamento resta «in elaborazione» | `activities` non riceve gli eventi: controlla `.dev-logs/activities.log` e che NATS risponda su http://127.0.0.1:8222/healthz. |
| Il caricamento di un campione risponde «duplicato» | Quel contenuto è già nel database di sviluppo **per lo stesso utente**: vedi *Ripulire i dati di prova*. Un altro utente può caricare lo stesso file. |
| L'accesso con Strava non compare nella pagina Accedi | Mancano `Strava:ClientId` e/o `Strava:ClientSecret` (vedi *Accesso con Strava*): senza, la funzione è assente di proposito. Controlla `http://localhost:5173/api/identity/external/providers` e ricordati di riavviare dopo aver impostato i segreti. |
| Strava risponde «redirect_uri invalid» o torna alla pagina Accedi con un errore | Il dominio di callback dell'applicazione Strava deve essere `localhost` e il web va aperto da `http://localhost:5173`. |
| Si accede ma la sessione non si apre, o si torna sempre alla pagina Accedi | Usa **http://localhost:5173**, non `http://127.0.0.1:5173` né `http://localhost:5080`: i cookie sono legati a `localhost` e l'origine pubblica configurata è `http://localhost:5173` (`Auth:Issuer`, `Bff:PublicOrigin`); `127.0.0.1` è un'altra origine per il browser e i cookie di una non valgono per l'altra. Cancella anche i cookie di `localhost` se prima avevi un'altra applicazione sulla stessa porta. |
| Dopo un riavvio devo accedere di nuovo | Atteso: le sessioni del gateway sono in memoria (vedi *Comportamenti noti*). |
| Dopo aver azzerato le chiavi i token non valgono più | Atteso (vedi *Chiavi di sviluppo*): accedi di nuovo e ricollega Strava. |
| `identity` non parte e il log parla di una chiave illeggibile | Un file in `identity-dev` è corrotto: cancellalo (con le conseguenze descritte in *Chiavi di sviluppo*) e riavvia. |
| `VITE_API_BASE_URL` diverso da `/api` e dopo l'accesso si torna alla pagina iniziale | Il web accetta il `returnUrl` del flusso di accesso solo se è esattamente `/api/identity/connect/authorize` (la base `/api`): con un'altra base (`src/web/.env.local`) lo scarta e dopo l'accesso si riparte dalla pagina di accesso del gateway (comportamento sicuro, non un errore). Per lo sviluppo lascia il valore predefinito `/api`. Residuo noto di T13. |
| `strava-webhook` dice che mancano dei valori | Imposta le chiavi indicate (vedi *Webhook di Strava*): lo script non stampa mai i valori e nomina solo la chiave mancante. |
| `create` risponde HTTP 403 con `Application` / `Status` / `Inactive` | L'app Strava risulta inattiva: l'accesso alle API puo' essere riservato agli abbonati (un account gratuito non basta). Controlla lo stato su strava.com/settings/api; non e' un errore di configurazione di Metrica. Un 401/403 diverso indica `Strava:ClientId`/`Strava:ClientSecret` errati. |
| `create` risponde HTTP 400 | Cause tipiche: esiste già una sottoscrizione per l'app (`list`, poi `delete`); il tunnel non punta al gateway (5080) o non è https; `ingestion` non è avviato con `PathSecret` e `VerifyToken` e quindi risponde 404 alla verifica di Strava. |
| Strava è collegato ma nessuna attività arriva e lo stato nel Profilo non cambia | La sincronizzazione è spenta di default: imposta `Sync__Enabled=true` (o il segreto `Sync:Enabled`) e riavvia `ingestion` (vedi *Webhook di Strava*). Con `Sync:Enabled=false` «Sincronizza ora» risponde 202 ma lo stato resta «in corso». |
| Il gateway non parte o risponde 5xx sulle rotte `/api/bff` | Controlla che `identity` sia in salute (`http://127.0.0.1:5083/health/live`) e `.dev-logs/gateway.log` e `.dev-logs/identity.log`: il gateway legge da `identity` le chiavi pubbliche e usa i suoi endpoint dei token. Lo script avvia `identity` prima del gateway; se avvii a mano rispetta l'ordine. |

## Ripulire i dati di prova

I dati di sviluppo stanno nei volumi `metrica_postgres-data` e `metrica_nats-data`. Non c'è (per ora) un comando per cancellare solo le attività: per ripartire da zero, **perdendo tutti i dati di sviluppo (anche gli utenti registrati)**:

```bash
scripts/dev.sh --stop-infra                       # o scripts\dev.ps1 -StopInfra
docker compose -f deploy/compose.yaml down -v     # cancella i volumi (con Podman: podman compose ...)
```

e poi riavvia con lo script (le migrazioni ricreano le tabelle: dovrai registrarti di nuovo). Le chiavi di sviluppo (cartella `identity-dev`) non stanno nei volumi e restano. `down -v` fa parte di *questa* procedura, mai degli script di avvio.

## Struttura del repository in breve

```text
.
├── README.md                Panoramica e avvio
├── docs/getting-started.md  Questa guida
├── scripts/                 dev.ps1 e dev.sh (avvio locale), strava-webhook.ps1 e .sh (sottoscrizione webhook di Strava), maps.ps1 e .sh (sfondo della mappa)
├── ARCHITECTURE/            Architettura e decisioni (ADR)
├── deploy/                  compose.yaml (PostgreSQL/TimescaleDB, NATS), init del database, configurazione NATS
├── src/
│   ├── services/            identity, ingestion, activities, analytics, training-plan, gateway (con test)
│   ├── shared/              contracts, ServiceDefaults, Messaging
│   └── web/                 Front-end React (vedi il suo README)
└── tests/                   Infrastruttura di test condivisa e test di integrazione end-to-end
```

Ogni servizio ha un proprio `README.md` (responsabilità, API, dati posseduti, limiti noti): [`identity`](../src/services/identity/README.md), [`ingestion`](../src/services/ingestion/README.md), [`activities`](../src/services/activities/README.md), [`analytics`](../src/services/analytics/README.md), [`training-plan`](../src/services/training-plan/README.md), [`gateway`](../src/services/gateway/README.md). Le decisioni architetturali sono in [`ARCHITECTURE/`](../ARCHITECTURE/README.md).
