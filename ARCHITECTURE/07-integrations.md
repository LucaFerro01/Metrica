# 07 · Integrazioni

Tutte le integrazioni vivono in `ingestion` dietro un'interfaccia comune: il resto del sistema vede solo il **modello comune di attività**.

## Modello comune (idea)

```text
ActivityImported
├── source: strava | zepp | file
├── externalId            (per la deduplicazione: fonte + id)
├── sourceUpdatedAt       (opzionale: versione nella fonte; per Strava l'istante di recupero)
├── sport: run | ride | swim | other
├── startTime (UTC), elapsedTime, movingTime
├── distance, elevationGain
├── summary: velocità media, FC media/max, potenza media/normalizzata, calorie…
├── laps[]
├── segments[]            (opzionale: sforzi dell'atleta sui segmenti; solo Strava)
└── streams: time, position, altitude, heartRate, power, cadence, speed, …
```

Dettagli per sport (es. vasche e SWOLF per il nuoto) in campi opzionali per sport.

## Strava

Realizzata in `ingestion` ([ADR 0010](adr/0010-sincronizzazione-strava.md), feature `strava-sync`); **spenta di default** (`Sync:Enabled=false`, vedi [`docs/getting-started.md`](../docs/getting-started.md)). Il formato reale delle risposte e i limiti reali sono assunti dalla documentazione e dal finto Strava dei test fino alla prova con Strava vera (AC-020, azione dell'utente: `agents/pflow/features/strava-sync/coverage.md`).

- **Autenticazione:** OAuth 2.0, *realizzato in `identity`* come accesso e collegamento dell'account ([ADR 0009](adr/0009-autenticazione-identity-openiddict.md)): codice di autorizzazione con `state` (senza PKCE, non documentato da Strava), scope `read,activity:read_all`, token cifrati a riposo. `identity` **rinnova** l'access token prima della scadenza (Strava ruota il refresh token a ogni rinnovo: entrambi si salvano in una transazione, un solo rinnovo per utente) e lo consegna a `ingestion` sul canale interno (emendamento a REQ-012, [06-security.md](06-security.md)). Un rifiuto definitivo del rinnovo porta il collegamento a `reauth_required` e la sincronizzazione a `error`. Un'applicazione Strava nuova, di norma, può essere usata solo dal suo proprietario finché Strava non ne amplia la capacità.
- **Ingestione in tempo reale:** sottoscrizione ai **webhook** di Strava (attività create, modificate, cancellate e revoca dell'autorizzazione dell'atleta, `athlete update` con `authorized=false`). Una sola sottoscrizione per applicazione, creata con `scripts/strava-webhook.ps1` o `.sh`. Strava non firma i `POST`: la difesa è nel percorso segreto, nel `subscription_id`, nella deduplica e nel non fidarsi del corpo.
- **Flusso del webhook:** risposta 200 immediata dopo aver salvato l'evento e il lavoro nella stessa transazione, poi in background: risoluzione dell'atleta con `identity`, scarico del dettaglio (`GET /activities/{id}?include_all_efforts=true`, per i segmenti) e degli stream (`GET /activities/{id}/streams?keys=time,latlng,altitude,heartrate,watts,cadence,velocity_smooth&key_by_type=true`) con il token dell'utente, traduzione nel modello comune, evento `ActivityImported`. `delete` pubblica `ActivityDeleted`; la revoca pubblica `ActivitySourceRevoked`.
- **Recupero storico:** al collegamento (evento `ConnectionLinked`) e su richiesta («Sincronizza ora», `POST /api/ingestion/strava/sync`) si importano le attività degli ultimi 12 mesi, dalla più recente, a pagine (`GET /athlete/activities?before=<fine finestra fissa>&page=N&per_page=100`): ogni voce in finestra accoda un lavoro `activity_fetch`. Lo stato (`not_started`, `running`, `completed`, `error`, `revoked`; «in pausa» calcolato in lettura) si legge con `GET /api/ingestion/strava/sync` e compare nel Profilo. Il comportamento reale di `before` e `page` presso Strava è da confermare (AC-020).
- **Traduzione:** `source` = `strava`, `externalId` = id dell'attività; sport da `sport_type` (ripiego su `type`): `Run`, `TrailRun`, `VirtualRun` → `run`; `Ride`, `MountainBikeRide`, `GravelRide`, `EBikeRide`, `EMountainBikeRide`, `VirtualRide`, `Handcycle`, `Velomobile` → `ride`; `Swim` → `swim`; il resto (anche valori nuovi) → `other`. Arrotondamenti come per i file. Un'attività senza stream (inserita a mano, 404 o vuoto) è importata con il solo riepilogo.
- **Riduzione oltre il tetto (DEC-010):** oltre 100.000 punti si tengono i punti di indice `floor(k * (n - 1) / 99.999)` per `k = 0..99.999` (passo uniforme, primo e ultimo sempre inclusi, colonne allineate); il riepilogo resta quello calcolato da Strava. Nessuna attività è rifiutata per questo (per i file il tetto è invece un rifiuto).
- **Segmenti:** solo gli sforzi dell'atleta (`segment_efforts`: id e nome del segmento, distanza, tempo, intervallo nell'attività, `pr_rank`, `kom_rank`), al massimo 1000; nessuna classifica né dato di altri atleti si scarica o si conserva. Id (64 caratteri) e nome (200) sono troncati al limite del contratto.
- **Limiti di richieste:** il limitatore condiviso (per applicazione) legge `X-RateLimit-Limit` e `X-RateLimit-Usage` da ogni risposta; senza intestazioni valgono i valori di ripiego `Strava:RateLimit:Per15Minutes` (100) e `PerDay` (1000), **da verificare con l'app vera**. Raggiunto il limite o su 429 il lavoro si rimette in coda al prossimo reset senza consumare un tentativo; i lavori del webhook passano davanti al recupero storico. Il recupero di 12 mesi è lento per costruzione (circa 2-3 richieste per attività).
- **Doppioni:** nessuna deduplicazione tra fonti (lo stesso allenamento da file e da Strava compare due volte, ciascuno con la sua fonte visibile nella lista e nel dettaglio): fuori ambito.
- **Termini d'uso:** le regole di Strava sull'uso e la conservazione dei dati (e sulla loro visualizzazione ad altri utenti) vanno lette **prima** di aprire il servizio a terzi. Per l'uso personale il rischio è basso; per un prodotto pubblico è da chiarire.
- **Tracciamento in sviluppo:** serve un indirizzo pubblico https (tunnel verso il gateway, porta 5080): vedi [05-infrastructure.md](05-infrastructure.md) e la guida. Sul server di casa il tunnel è il profilo `ngrok` del compose di produzione, verso Caddy (porta 8081): vedi [`docs/deploy.md`](../docs/deploy.md#9-strava-e-ngrok).

## Bryton

Nessuna integrazione diretta: l'app Bryton si collega a Strava e le attività arrivano dal flusso Strava. Se in futuro serve un accesso diretto, sarà un nuovo connettore.

## Zepp / Amazfit

- Nel PoC usa un'API **non ufficiale** (Mifit), con token manuale.
- Rischi: può cambiare o essere bloccata senza preavviso; richiede un token ottenuto fuori dal flusso ufficiale.
- Decisione: connettore **isolato e opzionale**, dopo l'MVP. Se l'API cambia, si disattiva senza toccare il resto. In alternativa, importare i file esportati (FIT/GPX).

## File FIT e GPX

- Caricamento manuale dal frontend. **Realizzato nello scheletro** (pagina «Carica» e `POST /uploads` di `ingestion`).
- **FIT:** formato binario dei dispositivi, con dati completi (FC, potenza, cadenza, vasche). Libreria scelta: SDK FIT di Garmin per .NET (`Garmin.FIT.Sdk` 21.221.0, DEC-002), confinata in `FitParser` dietro `IActivityFileParser`, quindi sostituibile; la sua licenza va riletta prima di distribuire il prodotto. Provato con file FIT deterministici generati con il codificatore dello stesso SDK (`Samples/ride.fit` ne è l'output), **non** con file reali di dispositivi; lo sport nuoto è riconosciuto ma le vasche non sono estratte.
- **GPX:** XML con tracce e punti; meno ricco, parsing semplice (`XmlReader` indurito, senza DTD). Come per il FIT, **non** provato con file reali di dispositivi (le estensioni dei produttori sono provate solo con file sintetici dei test, compresa quella Garmin).
- Precauzioni: limite di dimensione (32 MiB), tempo massimo di parsing, tetto di 100.000 punti, nessuna fiducia nel contenuto (vedi [06-security.md](06-security.md)). Realizzate.
- Deduplicazione: **realizzata** per contenuto (stesso utente e stesso SHA-256 del file = duplicato, anche con un altro nome). Quella rispetto alle attività arrivate da Strava (stesso orario di inizio, durata e distanza compatibili) è **prevista** e non realizzata: Strava è integrato, ma file e Strava possono produrre doppioni, riconoscibili dalla fonte.

## Altre fonti (idee)

Garmin Connect, Coros, Wahoo, Polar, Suunto: ognuna ha API con requisiti di accesso propri. Ogni nuova fonte è un connettore in `ingestion`, senza impatto sugli altri servizi.

## Aggiungere una fonte

1. Nuovo connettore in `ingestion` che implementa l'interfaccia comune.
2. Traduzione nel modello comune e test con file/risposte di esempio.
3. Nessuna modifica a `activities`, `analytics`, `training-plan`: è lo scopo del modello comune.
