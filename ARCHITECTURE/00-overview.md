# 00 · Panoramica

## Contesto

Un atleta pratica corsa, bici e nuoto e registra gli allenamenti su dispositivi e servizi diversi. Strava li raccoglie ma offre analisi e programmazione limitate. L'applicazione:

1. raccoglie le attività da più fonti in un modello comune;
2. calcola metriche di carico, forma e stime fisiologiche;
3. permette di pianificare gli allenamenti e di confrontarli con quanto svolto.

Utenti: atleti amatori ed evoluti/élite. All'inizio un solo sviluppatore, che è anche il primo utente.

## Obiettivi di qualità

In ordine di importanza:

1. **Correttezza dei dati:** un'attività non si perde né si duplica, anche con webhook ripetuti o fuori ordine.
2. **Apprendimento:** l'architettura deve esercitare pratiche reali di sistemi distribuiti (eventi, idempotenza, osservabilità).
3. **Reattività:** interfaccia veloce su mobile, grafici fluidi anche con attività lunghe.
4. **Manutenibilità da una sola persona:** confini chiari, poca magia, strumenti di sviluppo locale semplici.
5. **Privacy:** dati sanitari e di posizione protetti e cancellabili.
6. **Portabilità:** nessuna dipendenza da un cloud o da un solo runtime di contenitori.

## Vincoli

- Backend in **C#**.
- Architettura a **microservizi**.
- Contenitori con **Docker o Podman**.
- Frontend web utilizzabile su desktop e telefono.
- Strava è la fonte principale; le sue API hanno limiti di richieste e regole d'uso (da verificare, vedi [07-integrations.md](07-integrations.md)).

## Vista d'insieme

Il disegno è quello **completo**. Oggi sono realizzati il percorso dell'import di file GPX/FIT e la sincronizzazione con Strava ([ADR 0010](adr/0010-sincronizzazione-strava.md): webhook, recupero storico di 12 mesi, stream e segmenti; spenta di default): web (senza PWA) → `gateway` → `ingestion` → NATS → `activities` → NATS → `analytics` → PostgreSQL/TimescaleDB, con accesso reale: registrazione e login con email e password o con Strava in `identity` ([ADR 0009](adr/0009-autenticazione-identity-openiddict.md)), sessione BFF nel gateway e token JWT validati da `ingestion`, `activities` e `analytics`. Da `activities` in poi il flusso è realizzato con l'analisi ([ADR 0011](adr/0011-analisi-e-metriche.md)): `activities` pubblica `ActivityStored`, `ActivityUpdated` e `ActivityRemoved`; `analytics` calcola zone, carico, record e stime e le espone alla pagina Analisi. La **programmazione** è realizzata ([ADR 0012](adr/0012-programmazione-e-matching.md)): `training-plan` conserva template, allenamenti a step, calendario e piani, abbina gli allenamenti pianificati alle attività svolte con gli stessi eventi, legge soglie e carico da `analytics` e alimenta Dashboard, Libreria, Calendario e Piani del web. Zepp non esiste ancora (stato per servizio in [01-services.md](01-services.md)).

```mermaid
flowchart TB
    subgraph Client
        Web["Web app React (PWA)"]
    end
    subgraph Edge
        GW["gateway (YARP)"]
    end
    subgraph Servizi
        ID["identity"]
        ING["ingestion"]
        ACT["activities"]
        ANA["analytics"]
        PLAN["training-plan"]
    end
    subgraph Infrastruttura
        BUS{{"NATS JetStream"}}
        PG[("PostgreSQL + TimescaleDB")]
    end
    subgraph Esterni
        S["Strava"]
        Z["Zepp / Amazfit"]
    end

    Web --> GW
    GW --> ID & ACT & ANA & PLAN & ING
    S -- webhook --> GW
    ING --> S & Z
    ING -- eventi --> BUS
    BUS -- eventi --> ACT & ANA & PLAN
    PLAN -- "API: soglie e TSS (token utente)" --> ANA
    ID & ING & ACT & ANA & PLAN --- PG
```

## Flusso principale: nuova attività da Strava

```mermaid
sequenceDiagram
    participant S as Strava
    participant GW as gateway
    participant ING as ingestion
    participant BUS as NATS
    participant ACT as activities
    participant ANA as analytics
    participant PLAN as training-plan

    S->>GW: webhook (activity create)
    GW->>ING: inoltra
    ING-->>S: 200 OK subito
    ING->>ING: accoda il lavoro (idempotente)
    ING->>S: scarica attività e stream
    ING->>BUS: ActivityImported
    BUS->>ACT: salva attività e serie temporali
    ACT->>BUS: ActivityStored
    BUS->>ANA: ricalcola metriche e carico
    BUS->>PLAN: cerca allenamento pianificato corrispondente
```

Il webhook risponde subito; il resto è asincrono. Strava richiede una risposta rapida e riprova in caso di errore, quindi l'elaborazione deve essere idempotente.

Questo flusso è **realizzato fino ad `analytics` e `training-plan`** ([ADR 0010](adr/0010-sincronizzazione-strava.md), [ADR 0011](adr/0011-analisi-e-metriche.md) e [ADR 0012](adr/0012-programmazione-e-matching.md)): il webhook arriva al gateway da un tunnel (in sviluppo) e risponde 200 subito; `ingestion` salva l'evento e il lavoro nella stessa transazione, poi risolve l'atleta con `identity`, scarica dettaglio, stream e segmenti con il token dell'utente (chiesto a `identity`), pubblica `ActivityImported` dall'outbox e `activities` lo salva o lo aggiorna in modo idempotente e, nella stessa transazione, scrive nell'outbox `ActivityStored` (o `ActivityUpdated`); il relay lo pubblica e `analytics` lo consuma in modo idempotente e commutativo, calcola le metriche dell'attività nella stessa transazione e il carico dei giorni seguenti in lettura. Lo stesso tratto da `ingestion` in poi vale per un file GPX/FIT (`POST /uploads` risponde 202). `training-plan` consuma lo stesso `ActivityStored` (o `ActivityUpdated`, `ActivityRemoved`) in modo idempotente e commutativo, conserva solo i fatti utili al matching (sport, giorno UTC, durata, distanza) e aggiorna nella stessa transazione l'abbinamento con l'allenamento pianificato; per soglie e carico svolto non ascolta eventi ma chiama le API di `analytics` con il token dell'utente della richiesta. La sincronizzazione resta spenta finché non si imposta `Sync__Enabled=true`. Le attività salvate prima della feature `analytics` arrivano ad `analytics` con la ripubblicazione dello storico (`Republish:Enabled`, spenta di default).

## Principi guida

1. **Ogni servizio possiede i propri dati.** Nessun accesso diretto al database di un altro servizio.
2. **Eventi per i fatti, API per le domande.** Cosa è successo si pubblica; per leggere dati altrui si usa un'API o una copia locale mantenuta via eventi.
3. **Idempotenza ovunque.** Ogni consumatore tollera lo stesso messaggio più volte.
4. **Il modello comune è nostro.** I formati di Strava, Zepp o FIT vengono tradotti al confine (`ingestion`) e non penetrano negli altri servizi.
5. **Semplice prima, scalabile poi.** Si parte da un'istanza per servizio; la scalabilità orizzontale è una conseguenza, non un obiettivo iniziale.
6. **Ogni decisione ha un ADR.** Se non è scritta, non è decisa.
