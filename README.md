# Metrica

Piattaforma web (desktop e mobile) che unisce gli allenamenti di **corsa, bici e nuoto** in un unico posto. Affianca le statistiche di Strava e aiuta ad analizzare, programmare e pianificare l'allenamento, sia per l'atleta amatore sia per quello evoluto o élite.

> **Stato:** scheletro del sistema funzionante. Dal web si carica un file **GPX o FIT**; `ingestion` lo traduce nel modello comune e pubblica `ActivityImported` su NATS; `activities` lo salva (attività, giri e stream in TimescaleDB) e lo espone via API; il `gateway` (YARP) instrada le richieste; il web mostra elenco e dettaglio delle attività. L'**accesso è reale**: ci si registra e si accede dal web con email e password o con Strava (`identity`, ASP.NET Core Identity + OpenIddict); il `gateway` tiene la sessione (BFF) e i servizi validano i token ([ADR 0009](ARCHITECTURE/adr/0009-autenticazione-identity-openiddict.md)). La **sincronizzazione Strava** è realizzata ([ADR 0010](ARCHITECTURE/adr/0010-sincronizzazione-strava.md)): dopo il collegamento arrivano le attività degli ultimi 12 mesi (dalla più recente, nel rispetto dei limiti di richieste di Strava) e, via webhook, quelle create, modificate o cancellate, con stream e segmenti; scollegare Strava cancella le attività con fonte Strava; il Profilo mostra lo stato e «Sincronizza ora», lista e dettaglio mostrano la fonte e i segmenti. È **spenta di default** (`Sync__Enabled=true` per accenderla) e **non provata con Strava vera**: il formato reale delle risposte e i limiti reali sono assunti dalla documentazione e dal finto Strava dei test (prova manuale da eseguire: `agents/pflow/features/strava-sync/coverage.md`). Limiti: sessioni in memoria nel gateway, nessun ruolo allenatore, nessuna verifica dell'email né reset della password, coda dei lavori senza reinvio dei lavori falliti, app Strava non approvata utilizzabile da un solo atleta, nessuna deduplicazione tra file e Strava. L'**analisi** è realizzata ([ADR 0011](ARCHITECTURE/adr/0011-analisi-e-metriche.md)): `activities` pubblica gli eventi sulle attività e `analytics` calcola zone, carico (TSS, CTL/ATL/TSB), record, VO2max, FTP e TDEE da un profilo fisiologico con storico; la pagina Analisi del web li mostra con grafici (Recharts) e spiega metodo e limiti di ogni numero. Limiti dichiarati: giorno UTC senza fuso per atleta, nessuna cancellazione dell'account (`UserDeleted` non esiste), duplicati tra fonti contati due volte, ritmo corretto per pendenza e SWOLF non realizzati, stime indicative. Le attività già presenti prima della feature arrivano ad `analytics` con la ripubblicazione dello storico (`Republish__Enabled=true`, vedi la guida). La **programmazione** è realizzata ([ADR 0012](ARCHITECTURE/adr/0012-programmazione-e-matching.md)): il servizio `training-plan` conserva template di allenamento a step (target relativi alle zone o soglie di `analytics`, o assoluti), calendario (copie dei template), piani periodizzati con bozza generata e abbina in automatico (con correzione manuale) gli allenamenti pianificati alle attività svolte con un indicatore di aderenza; esporta in FIT workout e in ICS; il web ha Dashboard, Libreria, Calendario e Piani e l'allenamento abbinato nel dettaglio attività. Limiti dichiarati: giorno UTC, multisport pianificato ed esportato ma mai abbinato, avvisi e default dei piani come convenzioni (non soglie di sicurezza), nessun ruolo allenatore, nessuna cancellazione dell'account, **file FIT non provato su un dispositivo reale**. Il dettaglio di un'attività con GPS mostra la **mappa del percorso** e il profilo altimetrico ([ADR 0013](ARCHITECTURE/adr/0013-mappe.md)), con lo sfondo servito dal proprio server: si installa a parte (`scripts/maps.*`) e **non è ancora stato provato con un estratto vero**. **Non esistono** ancora: Zepp, PWA; il **deploy sul server di casa** (immagini dei servizi e di Caddy con il web, `deploy/compose.prod.yaml`, HTTPS locale, segreti, dump e ripristino: [`docs/deploy.md`](docs/deploy.md), [ADR 0014](ARCHITECTURE/adr/0014-deploy-casalingo.md)) è realizzato ma **non provato su un server Linux**; la CI (`.github/workflows/ci.yml`: build, test, controlli del web, immagini e prove del compose, pubblicazione su GHCR da `master`) **non è ancora stata eseguita** nella parte delle immagini. Il resto del documento descrive il disegno previsto, salvo dove indicato. Come avviarlo: [Avvio](#avvio).
> Il punto di partenza funzionale è il PoC [LucaFerro01/TriMetric](https://github.com/LucaFerro01/TriMetric); lo stack viene invece riprogettato da zero.

---

## Obiettivi

- Raccogliere in un'unica base dati le attività provenienti da più fonti (Strava, Zepp/Amazfit, file FIT/GPX; Bryton passa da Strava).
- Offrire analisi che vanno oltre quelle di Strava: carico, forma fisica, stime fisiologiche, confronto tra pianificato e svolto.
- Permettere di **programmare** gli allenamenti (piani, template, allenamenti a step) e di seguirne l'esecuzione.
- Funzionare bene su desktop e su telefono (PWA installabile).
- Essere un terreno di apprendimento per **C#/.NET** e per un'**architettura a microservizi** reale.

### Non obiettivi (per ora)

- Sostituire Strava come rete sociale (feed, segmenti, kudos).
- Consulenza medica o consigli personalizzati di tipo clinico.
- Supporto multi-squadra o multi-allenatore (resta una possibile evoluzione, vedi [Roadmap](#roadmap)).

---

## Funzionalità

Derivate dal PoC e organizzate per area. La priorità è indicativa.

### 1. Sincronizzazione e import

| Funzione | Note dal PoC | Priorità |
|---|---|---|
| Login e collegamento con **Strava** (OAuth 2.0) | Flusso `/auth/strava` e callback. *Realizzato* in `identity` (accesso, registrazione, collegamento e scollegamento, rinnovo dei token) | MVP |
| Ingestione attività in tempo reale via **webhook Strava** | Webhook, coda e worker asincrono. *Realizzato* in `ingestion` (webhook, coda in tabella, recupero storico di 12 mesi, stream e segmenti, stato nel Profilo); spento di default, non provato con Strava vera | MVP |
| Import manuale di file **FIT** e **GPX** | Parsing lato server | MVP |
| Sincronizzazione **Zepp/Amazfit** | API non ufficiale, può cambiare senza preavviso | Dopo MVP |
| **Bryton** | Arriva indirettamente tramite Strava | MVP (gratis con Strava) |
| Altri produttori (Garmin, Coros, Wahoo, Polar) | Non presenti nel PoC | Idea |

### 2. Attività

- Elenco con filtri per sport, periodo e distanza.
- Dettaglio: mappa del percorso, grafici di passo/velocità, frequenza cardiaca, potenza, cadenza, altimetria, giri (lap).
- Tre sport trattati come cittadini di prima classe, con metriche specifiche:
  - **Corsa:** passo, ritmo, dislivello, cadenza.
  - **Bici:** potenza, velocità, cadenza, dislivello.
  - **Nuoto:** vasche, ritmo per 100 m, SWOLF.

### 3. Analisi e statistiche

Dal PoC:

- **VO2max**: andamento nel tempo.
- **FTP**: stima della soglia di potenza in bici.
- **TDEE**: dispendio energetico giornaliero.
- **Riepiloghi** settimanali e mensili.

Realizzato (vedi [`ARCHITECTURE/08-analytics.md`](ARCHITECTURE/08-analytics.md)); le voci non ancora fatte sono elencate nei limiti dell'[ADR 0011](ARCHITECTURE/adr/0011-analisi-e-metriche.md):

- Carico di allenamento (TSS e varianti per sport) e curva **CTL/ATL/TSB** (condizione, fatica, forma).
- Zone di frequenza cardiaca, potenza e ritmo, configurabili per atleta.
- Record personali e confronto tra periodi.
- Stato di forma e tendenze, con spiegazione di come è calcolato ogni numero.

### 4. Programmazione e pianificazione

Dal PoC (pagina *Scheduling*, tabelle `scheduled_workouts`, step e libreria template):

- **Libreria di template** di allenamenti riutilizzabili.
- **Allenamenti a step** (riscaldamento, ripetute, recupero, defaticamento) con target per ritmo, potenza o frequenza cardiaca.
- **Calendario** di allenamenti pianificati.
- **Matching** automatico tra allenamento pianificato e attività effettivamente svolta, con indicatore di aderenza.

Da aggiungere:

- Piani su più settimane con periodizzazione (base, costruzione, picco, scarico) e obiettivo di gara.
- Esportazione degli allenamenti verso orologi e ciclocomputer (formato FIT workout), se le integrazioni lo permettono.

### 5. Profilo e impostazioni

- Dati dell'atleta (peso, età, FC massima, FTP, soglie) con storico.
- Gestione dei collegamenti ai servizi esterni e delle autorizzazioni.
- Esportazione e cancellazione dei propri dati.

### Pagine previste nel frontend

Dashboard · Attività · Dettaglio attività · Analisi · Calendario e programmazione · Libreria allenamenti · Upload · Profilo · Collegamenti

Oggi esistono **Attività** (elenco, con fonte e filtro per fonte), **Dettaglio attività** (con fonte, segmenti, zone e carico e l'allenamento abbinato), **Upload** (pagina «Carica»), **Analisi**, **Dashboard**, **Libreria allenamenti**, **Calendario**, **Piani** e, per l'accesso, **Profilo** (con lo stato della sincronizzazione Strava); **Collegamenti** come pagina a sé è prevista.

---

## Architettura in breve

Dettagli e motivazioni in [`ARCHITECTURE/`](ARCHITECTURE/README.md). Il diagramma e la tabella dei servizi mostrano il **disegno completo**: oggi sono implementati `gateway` (rotte verso `identity`, `ingestion`, `activities`, `analytics` e `training-plan`, sessione BFF e CSRF, rotta pubblica del webhook di Strava), `identity` (email e password, Strava con rinnovo dei token e canale interno, server OAuth/OIDC), `ingestion` (file GPX/FIT e connettore Strava) `activities` (con aggiornamento, cancellazione, segmenti, pubblicazione degli eventi e ripubblicazione dello storico) e `analytics` (profilo, metriche, ricalcolo, letture) e `training-plan` (template, calendario, piani, matching, esportazioni, Dashboard).

```mermaid
flowchart LR
    Web["Web app React<br/>PWA"] --> GW["gateway<br/>(YARP)"]
    GW --> ID["identity"]
    GW --> ACT["activities"]
    GW --> ANA["analytics"]
    GW --> PLAN["training-plan"]
    GW --> ING["ingestion"]

    Strava[("Strava<br/>OAuth + webhook")] --> ING
    Zepp[("Zepp / Amazfit")] --> ING
    Files[/"File FIT / GPX"/] --> ING

    ING -- "ActivityImported" --> BUS{{"NATS JetStream"}}
    ACT <--> BUS
    ANA <--> BUS
    PLAN <--> BUS

    ID --- DB[("PostgreSQL<br/>+ TimescaleDB<br/>1 schema per servizio")]
    ACT --- DB
    ANA --- DB
    PLAN --- DB
    ING --- DB
```

| Servizio | Responsabilità |
|---|---|
| `gateway` | Punto d'ingresso unico, routing, sessione BFF (token solo sul server), intestazione anti-CSRF (YARP), rotta pubblica del webhook di Strava, blocco dei percorsi interni di `identity`; rate limiting generale previsto. |
| `identity` | Utenti, accesso con email e password e con Strava, server OAuth/OIDC (token), collegamenti OAuth con i servizi esterni (token Strava cifrati, rinnovati e consegnati a `ingestion` sul canale interno). |
| `ingestion` | Connettori Strava (webhook, recupero storico, coda) e Zepp (previsto), parsing FIT/GPX, normalizzazione in un modello comune. |
| `activities` | Archivio delle attività, delle serie temporali (stream) e dei segmenti di ciascuna; aggiornamento, cancellazione e purga per fonte. |
| `analytics` | Calcolo di metriche, carico, zone, stime (VO2max, FTP, TDEE) e riepiloghi. |
| `training-plan` | Template, allenamenti a step, calendario, piani periodizzati e matching pianificato/svolto con aderenza; esportazione FIT workout e ICS; legge soglie e carico da `analytics`, non pubblica eventi. |

### Stack

| Ambito | Scelta | Perché |
|---|---|---|
| Backend | **C# / .NET**, ASP.NET Core minimal API | Obiettivo di apprendimento, ottime prestazioni, ecosistema maturo |
| Gateway | **YARP** | Reverse proxy di Microsoft, si integra in .NET; anche BFF dell'accesso |
| Identità | **ASP.NET Core Identity + OpenIddict** | Utenti e server OAuth/OIDC nel nostro servizio; sessione BFF nel gateway, JWT validati dai servizi. Deciso e realizzato ([ADR 0009](ARCHITECTURE/adr/0009-autenticazione-identity-openiddict.md)) |
| Messaggistica | **NATS JetStream** | Leggero, semplice da gestire in locale, persistenza e riconsegna dei messaggi. Confermato dallo scheletro ([ADR 0003](ARCHITECTURE/adr/0003-messaggistica-nats.md)) |
| Database | **PostgreSQL + TimescaleDB** | Dati relazionali e serie temporali in un solo motore. Confermato ([ADR 0004](ARCHITECTURE/adr/0004-database-postgres-timescale.md)) |
| Accesso ai dati | **EF Core** per tabelle e migrazioni, `COPY` binario (Npgsql) per gli stream | Deciso con lo scheletro, vedi [`03-data.md`](ARCHITECTURE/03-data.md); Dapper non usato |
| Frontend | **React + TypeScript + Vite** (PWA prevista, non presente) | Più componenti disponibili, ottimo supporto degli strumenti di IA |
| UI e grafici | Tailwind CSS con componenti scritti a mano (in uso); Recharts per i grafici e MapLibre GL JS per le mappe (in uso); shadcn/ui previsto | Mappe con sfondo ospitato in locale ([ADR 0013](ARCHITECTURE/adr/0013-mappe.md)) |
| Dati lato client | TanStack Query + TanStack Router | Cache e routing tipizzati |
| Contenitori | **Docker o Podman** (file compose neutri): `deploy/compose.yaml` per lo sviluppo, `deploy/compose.prod.yaml` per l'intero sistema | Nessuna funzione specifica di un solo runtime; provato solo con Docker |
| Sviluppo locale | **Script `scripts/dev.ps1` e `scripts/dev.sh`** (compose per PostgreSQL e NATS, poi servizi e web); .NET Aspire resta un'ipotesi | Un solo comando, nessuna dipendenza da Aspire ([`05-infrastructure.md`](ARCHITECTURE/05-infrastructure.md)) |
| Osservabilità | **OpenTelemetry** (esportazione OTLP solo se configurata) e log JSON con `correlationId` | Log, metriche e tracce distribuite |

I punti ancora aperti (ad esempio micro-frontend sì/no, limiti noti dello scheletro e di `identity`) sono elencati in [`ARCHITECTURE/README.md`](ARCHITECTURE/README.md#decisioni-aperte).

---

## Struttura del repository

```text
.
├── README.md
├── Metrica.slnx           Solution .NET (servizi, progetti condivisi, test)
├── .config/dotnet-tools.json  Strumenti .NET locali (dotnet-ef per le migrazioni)
├── global.json              SDK .NET fissato (11.0.100, target net10.0)
├── Directory.Build.props    Impostazioni comuni di build (warning come errori)
├── Directory.Packages.props Versioni dei pacchetti NuGet, centralizzate
├── ARCHITECTURE/            Scelte architetturali e decisioni (ADR)
│   ├── README.md            Indice e decisioni aperte
│   ├── 00-overview.md … 08-analytics.md
│   └── adr/                 Un file per decisione
├── docs/
│   ├── getting-started.md   Guida iniziale: avvio, prova a mano, test, problemi comuni
│   └── deploy.md            Installare e gestire Metrica sul server di casa
├── scripts/
│   ├── dev.ps1              Avvio locale su Windows (infrastruttura, servizi, web)
│   ├── dev.sh               Avvio locale su Linux, macOS, Git Bash
│   ├── maps.ps1 / .sh       Installazione dello sfondo della mappa
│   └── strava-webhook.ps1 / .sh   Sottoscrizione webhook di Strava (create, list, delete)
├── src/
│   ├── services/            Microservizi C# (un progetto e una cartella di test ciascuno)
│   │   ├── gateway/         Implementato
│   │   ├── ingestion/       Implementato (file GPX/FIT, connettore Strava)
│   │   ├── activities/      Implementato
│   │   ├── identity/        Implementato (email e password, Strava, OAuth/OIDC)
│   │   ├── analytics/       Implementato (profilo, zone, carico, record, stime; libreria di formule)
│   │   └── training-plan/   Implementato (template, calendario, piani, matching, FIT e ICS; libreria di dominio pura)
│   ├── shared/
│   │   ├── contracts/       Eventi e contratti condivisi (solo definizioni)
│   │   ├── ServiceDefaults/ Salute, logging, telemetria, validazione dei token JWT
│   │   └── Messaging/       Client NATS, outbox, inbox, consumatore con DLQ (solo infrastruttura)
│   └── web/                 Frontend React (Vite, TypeScript); PWA prevista
├── tests/
│   ├── Metrica.TestInfrastructure/        Fixture Testcontainers (TimescaleDB, NATS), emissione di token di prova, finto Strava
│   ├── Metrica.TestInfrastructure.Tests/
│   └── Metrica.IntegrationTests/          Test end-to-end: i servizi veri con contenitori reali
├── deploy/
│   ├── compose.yaml         Infrastruttura locale (PostgreSQL/Timescale, NATS), porte solo su 127.0.0.1
│   ├── compose.prod.yaml    Sistema completo per il server di casa (con prod.env.example)
│   ├── docker/, caddy/, ngrok/  Dockerfile, ingresso HTTPS, tunnel del webhook
│   ├── scripts/             Segreti, dump e ripristino
│   ├── tests/               Prove del deploy
│   ├── .env.example         Variabili di esempio (copiare in .env)
│   ├── nats/                Configurazione del server NATS (JetStream, max_payload 8 MiB)
│   └── postgres/            Schemi e utenti per servizio (init/), password di produzione (prod/)
├── agents/                  Registro di sviluppo (contesto, requisiti, decisioni e piano delle feature)
└── .github/workflows/ci.yml, .gitignore, .gitattributes, .editorconfig, nuget.config
```

Regole di base:

- Un servizio **non legge mai** il database di un altro: dialoga solo tramite API o eventi.
- Il codice condiviso tra servizi è solo `src/shared/`: `contracts` contiene soltanto definizioni (eventi, DTO), mai logica; `ServiceDefaults` e `Messaging` contengono solo infrastruttura, senza logica di dominio e senza dipendere da un servizio.
- Ogni servizio ha il proprio `README.md` con responsabilità, dati posseduti, API ed eventi.

---

## Avvio

Un solo comando avvia l'infrastruttura locale (PostgreSQL con TimescaleDB e NATS, da `deploy/compose.yaml`), i servizi `identity`, `ingestion`, `activities`, `analytics`, `training-plan` (porta 5085, migrazione applicata all'avvio solo in `Development`) e `gateway` e il web:

```powershell
# Windows
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\dev.ps1
```

```bash
# Linux, macOS, Git Bash
bash scripts/dev.sh
```

Poi apri **http://localhost:5173** (sempre questo indirizzo), registrati dalla pagina di accesso, carica un file GPX o FIT e guarda l'elenco e il dettaglio delle attività; per la programmazione prova **Libreria**, **Calendario**, **Piani** e **Dashboard** (dopo un aggiornamento esci e accedi di nuovo: serve il nuovo scope `training-plan`). L'accesso con Strava è opzionale e richiede una tua applicazione Strava (vedi la guida); la sincronizzazione delle attività da Strava richiede in più `Sync__Enabled=true`, e per il webhook un tunnel verso il gateway e la sottoscrizione con `scripts/strava-webhook.*` (vedi la guida). Ctrl+C ferma servizi e web; `scripts\dev.ps1 -Stop` (o `bash scripts/dev.sh --stop`) li ferma da un altro terminale; con `-StopInfra` (`--stop-infra`) si fermano anche i contenitori, senza cancellare i dati. Per avviare solo l'infrastruttura (con Docker o Podman):

```bash
docker compose -f deploy/compose.yaml up -d
# oppure
podman compose -f deploy/compose.yaml up -d
```

Gli script sono provati solo su Windows (`dev.ps1` con Windows PowerShell 5.1, `dev.sh` con Git Bash): Linux, macOS, PowerShell 7 e Podman non sono stati provati. Prerequisiti: .NET SDK 11.0.100 (vedi `global.json`) con il runtime ASP.NET Core 10, Node.js 22 o più recente, pnpm 12, Docker o Podman. Opzioni degli script, porte e indirizzi, accesso e Strava, chiavi di sviluppo, test, rigenerazione dei tipi dell'API e problemi comuni: [`docs/getting-started.md`](docs/getting-started.md).

Questo avvio è per lo sviluppo. Per il server di casa (Linux x86-64, immagini da GHCR, HTTPS in rete locale) la guida è [`docs/deploy.md`](docs/deploy.md).

---

## Rischi e punti di attenzione

- **Termini e limiti dell'API Strava:** limiti di richieste e regole sull'uso e sulla conservazione dei dati vanno verificati prima di aprire il servizio ad altri utenti; un'applicazione Strava non approvata è, di norma, utilizzabile solo dal suo proprietario e ammette una sola sottoscrizione webhook; i limiti reali e il formato delle risposte sono da confermare con la prova manuale.
- **API Zepp non ufficiale:** può rompersi o essere bloccata; va isolata dietro un connettore sostituibile.
- **Dati personali e sanitari:** frequenza cardiaca, peso e posizione GPS sono dati sensibili; servono cifratura dei token (fatta per Strava), minimizzazione e cancellazione su richiesta (GDPR; la cancellazione dell'account non esiste ancora).
- **Complessità dei microservizi:** per un solo sviluppatore il costo operativo è alto. È una scelta consapevole di apprendimento; vedi [`adr/0002`](ARCHITECTURE/adr/0002-microservizi.md) per come limitarlo.

---

## Roadmap

1. **Fondamenta:** scheletro dei servizi, gateway, identity, infrastruttura locale, CI. *In gran parte fatto:* scheletro dei servizi, gateway, infrastruttura locale, script di avvio e test di integrazione; `identity` è fatto (registrazione, accesso, token, Strava come accesso e rinnovo dei token); la CI è **unica** (build, test, controlli del web, immagini e prove del compose in GitHub Actions; nessuna pipeline per servizio). Il deploy sul server di casa è fatto ([ADR 0014](ARCHITECTURE/adr/0014-deploy-casalingo.md)); **restano** la prova della CI, di un server Linux e della pubblicazione.
2. **Ingestione:** collegamento Strava, webhook, import FIT/GPX, archivio attività. *Fatta per Strava e file:* import FIT/GPX, archivio attività, collegamento Strava, webhook, recupero storico di 12 mesi, stream e segmenti, aggiornamento e cancellazione ([ADR 0010](ARCHITECTURE/adr/0010-sincronizzazione-strava.md)); **resta** la prova con Strava vera (azione dell'utente), il reinvio dei lavori falliti, la retention degli eventi del webhook e Zepp.
3. **Analisi:** metriche base, zone, riepiloghi, CTL/ATL/TSB. *Fatta* ([ADR 0011](ARCHITECTURE/adr/0011-analisi-e-metriche.md)): zone, TSS, CTL/ATL/TSB, record, riepiloghi, confronto tra periodi, VO2max, FTP, TDEE, profilo con storico e ricalcolo; **restano** ritmo corretto per pendenza, SWOLF, fusi orari per atleta e cancellazione dell'account.
4. **Programmazione:** template, allenamenti a step, calendario, matching. *Fatta* ([ADR 0012](ARCHITECTURE/adr/0012-programmazione-e-matching.md)): template e allenamenti a step, calendario, piani periodizzati con bozza generata, matching automatico e manuale con aderenza, esportazione FIT e ICS; **restano** la prova del FIT su un dispositivo reale (azione dell'utente), il matching dei multisport, il ruolo allenatore e la cancellazione dell'account; questioni aperte in `agents/pflow/features/training-plan/coverage.md`.
5. **Frontend completo:** dashboard, dettaglio attività, pianificazione, PWA offline. *Fatti* dashboard, dettaglio attività con l'allenamento abbinato, libreria, calendario e piani, e la mappa del percorso con profilo altimetrico nel dettaglio ([ADR 0013](ARCHITECTURE/adr/0013-mappe.md); sfondo reale non ancora provato); **restano** la PWA offline e il guscio nativo.
6. **Evoluzioni:** Zepp e altri produttori, modalità allenatore.

---

## Licenza

Da definire.
