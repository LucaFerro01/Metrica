---
schema_version: 1
kind: coverage
feature: maps
updated_at: 2026-12-23
---

# Copertura: mappe

Esito di ogni `REQ-*` e `AC-*` di `requirements.md`. **Come leggere gli esiti:**

- **coperto**: realizzato e verificato dai test indicati. Gli e2e usano la build di produzione su Chromium headless con `/api/*` simulate (`page.route`): nessun gateway, nessun servizio reale.
- **parziale**: realizzato, ma con una parte non provata o un limite dichiarato in *Non provato e punti aperti*.
- **non provato**: non verificato nel modo richiesto.

Percorsi abbreviati: **route** = `src/web/src/features/activities/detail/route`; **e2e** = `src/web/tests/e2e/activity-map.spec.ts`; **gateway** = `src/services/gateway/src/Metrica.Gateway`; **test gateway** = `src/services/gateway/tests/Metrica.Gateway.Tests` (T01; non rieseguiti in T06).

## Requisiti

| REQ | Implementazione | Prova | Esito |
|---|---|---|---|
| REQ-001 mappa con traccia inquadrata | route `RouteMap.tsx`, `maplibreEngine.ts`, `trackModel.ts` | e2e «AC-001, AC-005» (pixel della traccia sul canvas, segni dentro il riquadro); `maplibreEngine.test.ts` | coperto |
| REQ-002 partenza e arrivo distinti | `maplibreEngine.ts` (cerchio e quadrato con etichetta) | `maplibreEngine.test.ts` («forme diverse ed etichette visibili»); e2e AC-001 | coperto (la sovrapposizione in un anello non è guardata in un browser) |
| REQ-003 fine dei giri, diradata | `trackModel.ts` (`lapEnds`, `thinMarkers`) | `trackModel.test.ts`, `maplibreEngine.test.ts`; e2e AC-001 (il terzo giro sull'arrivo è nascosto) | coperto |
| REQ-004 vuoti senza linea inventata | `trackModel.ts` (`segments`), `mapStyle.ts` | `trackModel.test.ts` («segmenti»), `mapStyle.test.ts` | coperto |
| REQ-005 zoom, spostamento, inquadra, tastiera, 44 px, scorrimento | `maplibreEngine.ts`, `routeMap.css` | e2e «la mappa da tastiera», «bersagli di 44 px» (telefono e dispositivo con tocco), «un dito che scorre» | parziale: tocco solo emulato |
| REQ-006 profilo con la distanza in ascissa | `ElevationProfile.tsx`, `ElevationChart.tsx` | `ElevationProfile.test.tsx`, `RouteSection.test.tsx`; e2e AC-001 | coperto |
| REQ-007 cursore condiviso (mouse, tocco, tastiera) | `RouteSection.tsx`, `CursorSlider.tsx` | `RouteMap.test.tsx`; e2e AC-002, AC-003 (clic e tocco), «tocco sul profilo»; `activities.spec.ts` («percorso sintetico», puntatore) | parziale: tocco solo emulato |
| REQ-008 punto descritto in testo | `CursorSlider.tsx` | `RouteSection.test.tsx`; e2e AC-002, italiano e inglese | coperto |
| REQ-009 senza coordinate: riga, niente caricamenti | `RouteSection.tsx`, `import()` in `RouteMap.tsx` | `RouteSection.test.tsx`, `RouteMap.test.tsx`; e2e AC-004 | coperto |
| REQ-010 senza quota: mappa senza profilo | `RouteSection.tsx` | `RouteSection.test.tsx`; e2e «senza quota» | parziale: quota solo in punti isolati, vedi *Punti aperti* |
| REQ-011 sfondo assente o fuori zona | `maplibreEngine.ts` | `maplibreEngine.test.ts`, `RouteMap.test.tsx`; e2e AC-005, «fuori dalla zona coperta» | parziale: gli errori dopo l'intestazione non hanno avviso |
| REQ-012 senza WebGL o senza chunk | `RouteMap.tsx`, `ChunkBoundary.tsx` | `RouteMap.test.tsx`, `ElevationProfile.chunk.test.tsx`; e2e «senza WebGL» (contesto negato con uno script), «chunk non scaricato» | parziale: non provato in un browser davvero senza WebGL; se è il worker della mappa a non caricarsi non compare alcun messaggio |
| REQ-013 al più 5000 punti | `data/activitiesApi.ts` | `activitiesApi.test.ts` (5000 e ripiego sul 400), `trackModel.test.ts` (5000 punti), `ElevationProfile.test.tsx` (grafico 1000, tabella 100) | parziale: la fluidità con 100.000 punti registrati non è misurata |
| REQ-014 nessun terzo | `mapStyle.ts`, gateway `Maps/MapFilesEndpoint.cs` | `mapStyle.test.ts`; e2e `expectPrivate` (AC-006, anche con sfondo sintetico) | parziale: con lo stile vero e un estratto vero non provato |
| REQ-015 sorgente configurabile | `shared/api/config.ts` (`VITE_MAPS_BASE_URL`), `Gateway:Maps:Directory` | `OptionsTests`, `MapFilesTests`; `config.test.ts` (`VITE_MAPS_BASE_URL`), `mapStyle.test.ts` | parziale: su un'altra origine non funziona (cookie, nessun CORS); una build con un'altra base non è provata |
| REQ-016 attribuzione sempre visibile | `maplibreEngine.ts` (`compact: false`) | e2e AC-001 e «lo sfondo si disegna» | coperto |
| REQ-017 nessuna coordinata fuori | route (errori mai stampati), gateway | e2e `expectPrivate` (indirizzi, console di pagina e worker, `localStorage`, `sessionStorage`, tile illeggibile); `RouteSection.test.tsx` («privacy»), `RouteMap.test.tsx`, `maplibreEngine.test.ts`; `MapFilesTests` (nessun percorso su disco nei log) | coperto |
| REQ-018 estratto fuori dal repository, guida con dimensione | `scripts/maps.ps1`, `scripts/maps.sh`, `docs/getting-started.md`, `.gitignore` | prove a secco e con archivio sintetico (T05, a mano) | **parziale: nessun download vero, dimensione non misurata** |
| REQ-019 nome accessibile e alternative testuali | `RouteMap.tsx`, `ElevationProfile.tsx`, tabella dei giri | `RouteMap.test.tsx`; e2e AC-001 (descrizione, tabella campione, giri) | parziale: nessuna prova con uno screen reader |
| REQ-020 it/en, 375 e 1280 px, chiaro e scuro | `locales/{it,en}.json`, `mapStyle.ts`, `routeMap.css` | `i18n.test.ts` (parità); e2e in italiano e inglese, scorrimento orizzontale, sfondo sintetico chiaro e scuro, cambio di tema | coperto (la leggibilità è guardata a mano in T04 senza sfondo; il contrasto non è misurato) |
| REQ-021 caricamento a richiesta, pesi registrati | `RouteMap.tsx`, `ElevationProfile.tsx` | `pnpm build`; e2e AC-004 (nessun chunk senza GPS) | coperto |
| REQ-022 regole di architettura | tutto in `features/activities` | `pnpm lint`, `lint-rules.test.ts` | coperto |

## Scenari di accettazione

| AC | Prova (e2e, sui due progetti) | Esito |
|---|---|---|
| AC-001 percorso con quota e giri | «AC-001, AC-005: traccia intera, partenza, arrivo, giri, profilo...» | coperto |
| AC-002 cursore da tastiera | «AC-002: le frecce sul cursore...» | coperto |
| AC-003 dalla mappa al profilo | «AC-003: un clic sulla traccia...», «AC-003: un tocco sulla traccia...» | parziale: tocco solo emulato |
| AC-004 senza GPS | «AC-004: senza GPS solo la riga...» (con riscontro positivo in AC-001) | coperto |
| AC-005 senza sfondo | «AC-001, AC-005...», `mapReady` di tutti i test senza sfondo | coperto |
| AC-006 nessun terzo | «AC-006: spostando e ingrandendo...», sfondo sintetico chiaro e scuro | parziale: senza estratto e stile reali |

`page.route` intercetta anche le richieste dei web worker: provato con una `fetch` eseguita dentro il worker di MapLibre (e2e «i web worker di MapLibre passano da `page.route`»).

## Misure dei chunk (`pnpm build`, 2026-12-23)

A richiesta: `maplibreEngine-*.js` 1.070,47 kB (283,49 gzip), `maplibre-gl-worker-*.js` 506,48 kB, `maplibreEngine-*.css` 71,63 kB (10,39), `ElevationChart-*.js` 1,39 kB più i chunk di Recharts. Iniziali: `index-*.js` 260,73 kB (74,53), `vendor-*.js` 399,55 kB (126,80). Coincidono con quelle di T04 in [context.md](context.md). L'avviso dei 500 kB per il motore è accettato; il limite non è alzato.

## Non provato e punti aperti

- **Sfondo reale:** nessun estratto scaricato; dimensione non misurata (REQ-018); stile, font, icone ed etichette veri mai visti. Azione dell'utente.
- **Dispositivo touch vero:** tocco, trascinamento e scorrimento a un dito provati solo con l'emulazione di Chromium (eventi CDP). Il pizzico a due dita non è provato.
- **WebGL assente in un browser vero:** simulato negando il contesto.
- **Errori di tile, glyphs, sprite e 401 dopo l'intestazione:** nessun avviso per l'utente (la traccia resta).
- **Worker della mappa non caricato:** la linea della traccia è elaborata nel worker, quindi non compare e non c'è messaggio; restano i segni di partenza, arrivo, giri e cursore. Dedotto dal codice, non provato.
- **Profilo con quota solo in punti isolati:** il profilo compare (c'è almeno una quota) ma la linea può non vedersi, perché il grafico non disegna i punti e non unisce i vuoti. Scelta di prodotto non presa: nasconderlo, mostrare i punti o unire i vuoti.
- **Gateway vero insieme al web:** mai nello stesso test (intervalli, `ETag`, cookie sul file PMTiles).
- **Server di sviluppo (`pnpm dev`):** lo spec della mappa eseguito una volta a mano contro Vite in sviluppo: 39 passati, 1 saltato, 2 falliti (il test «chunk non scaricato» blocca il file compilato per nome, che in sviluppo non esiste).
- **Test di integrazione .NET (risolto, DEC-009):** la sonda privacy trovava per caso i valori sintetici nei log di trasporto del client NATS e ha dato tre giri completi a 105/106. Dopo la correzione un giro completo: 113/113; un giro verde non esclude altre coincidenze in log diversi. La sonda ora non cerca, nelle categorie `NATS.Client.*`, gli interi distintivi e le coordinate con meno di 4 decimali.
- **Solo Chromium** (nessun Firefox né Safari).
- **Script su Linux e macOS** non provati.
- **Test unitari sotto carico:** con il parallelismo predefinito falliscono a volte test estranei alle mappe (timeout in `analytics` in T04; in T06 un'asserzione sul timer di revoca in `training-plan/library/LibraryPage.test.tsx`); con `--maxWorkers=4` 1728/1728.
- **Base della mappa su un'altra origine:** non utilizzabile (cookie di sessione, nessun CORS).
