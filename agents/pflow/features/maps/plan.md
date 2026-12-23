---
schema_version: 1
status: ready
tracking_ref: null
updated_at: 2026-12-23
---

# Implementation Plan: Mappe

## Goal
Nel dettaglio di un'attività con GPS: mappa del percorso con sfondo servito dal server dell'utente e profilo altimetrico con cursore condiviso.

## Global constraints
- Test prima del codice (rosso osservato). Dati sintetici e coordinate inventate; nessun dato reale in log, chat o file.
- Nessuna migrazione; `activities` non cambia. Un solo `dotnet` alla volta; IntegrationTests con `Sync__Enabled=false`.
- Testi it/en da codici, parità delle chiavi; 375 e 1280 px; tastiera; nessuna asserzione basata sulla larghezza del testo.
- Nessun import tra feature. Nessuna coordinata in console, storage o indirizzi; i messaggi di errore della libreria di mappe non si stampano (gli URL dei tile contengono z/x/y).
- Nessun download di tile, font o strumenti senza il via libera dell'utente. Commit manuale, senza `Co-Authored-By`, mai push senza conferma.
- Nuove dipendenze npm: `maplibre-gl`, `pmtiles`, `@protomaps/basemaps` (nessun'altra senza chiedere). Le versioni si fissano con `pnpm add`.

## Requirements coverage

| Requirement | Acceptance | Tasks | Verification |
|---|---|---|---|
| REQ-001, REQ-002 | AC-001 | T04, T06 | `pnpm test`, `pnpm test:e2e` |
| REQ-003, REQ-004 | AC-001 | T02, T04 | `pnpm test` |
| REQ-005 | — | T04, T06 | `pnpm test:e2e` |
| REQ-006, REQ-008, REQ-010 | AC-001, AC-002 | T03 | `pnpm test` |
| REQ-007 | AC-002, AC-003 | T03, T04, T06 | `pnpm test`, `pnpm test:e2e` |
| REQ-009 | AC-004 | T03, T04, T06 | `pnpm test`, `pnpm test:e2e` |
| REQ-011, REQ-012 | AC-005 | T04, T06 | `pnpm test`, `pnpm test:e2e` |
| REQ-013 | — | T03 | `pnpm test` (richiesta con `maxPoints=5000`); test esistenti di `activities` sulla riduzione |
| REQ-014 | AC-006 | T01, T04, T06 | `dotnet test` gateway, `pnpm test:e2e` |
| REQ-015 | — | T01, T04 | `dotnet test` gateway, `pnpm test` |
| REQ-016 | — | T04 | `pnpm test`, `pnpm test:e2e` |
| REQ-017 | AC-006 | T01, T04, T06 | test di privacy (gateway e web) |
| REQ-018 | — | T05 | prova a secco degli script; misura reale con approvazione |
| REQ-019, REQ-020 | AC-002 | T03, T04, T06 | `pnpm test`, `pnpm test:e2e` |
| REQ-021 | AC-004 | T04, T06 | `pnpm build` (chunk), `pnpm test:e2e` |
| REQ-022 | — | T03, T04 | `pnpm lint` |

## Technical decisions
DEC-001…DEC-008 in [decisions.md](decisions.md).

## Implementation structure

### Files
- Create: `src/services/gateway/src/Metrica.Gateway/Maps/MapFilesEndpoint.cs`, `Maps/MapsOptions.cs`; `tests/Metrica.Gateway.Tests/MapFilesTests.cs`
- Create: `src/web/src/features/activities/detail/route/` (`trackModel.ts`, `RouteSection.tsx`, `ElevationProfile.tsx`, `ElevationChart.tsx`, `CursorSlider.tsx`, `RouteMap.tsx`, `mapEngine.ts`, `maplibreEngine.ts`, `mapStyle.ts`, test accanto)
- Create: `scripts/maps.ps1`, `scripts/maps.sh`, `src/web/tests/e2e/activity-map.spec.ts`, `ARCHITECTURE/adr/0013-mappe.md`
- Modify: `GatewayOptions.cs`, gateway `Program.cs`; `ActivityDetailPage.tsx`, `activitiesApi.ts`, `locales/{it,en}.json`, `src/test/fakeActivitiesApi.ts`, `src/web/package.json`, `vite.config.ts`, `.gitattributes`, `.gitignore`, i tre file di test citati in T03, `docs/getting-started.md`, `README.md`, `ARCHITECTURE/{README,01-services,04-frontend,05-infrastructure,06-security}.md`, `src/web/README.md`, README del gateway se presente

### Interfaces
- Produced (HTTP): `GET|HEAD /api/maps/{**path}`, politica `session`. File: `basemap.pmtiles`, `fonts/{fontstack}/{range}.pbf`, `sprites/v4/{light|dark}[@2x].{json,png}`.
- Produced (config): `Gateway:Maps:Directory` (stringa). Vuota: in `Development` `<LocalApplicationData>/Metrica/maps`, altrove la rotta risponde 404.
- Produced (web build): `VITE_MAPS_BASE_URL`, predefinito `${VITE_API_BASE_URL ?? '/api'}/maps`.
- Produced (TS, T02):
  - `buildTrack(detail: ActivityDetail): Track | null` — `null` se meno di 2 punti con coordinate valide.
  - `Track { points: TrackPoint[]; segments: [number, number][]; lapEnds: { lap: number; index: number }[]; hasAltitude: boolean }`, `segments` = intervalli di indici inclusivi senza vuoti.
  - `TrackPoint { lat: number; lon: number; distance: number; time: number; altitude: number | null }` (`lon` srotolata oltre ±180).
  - `thinMarkers<T extends { x: number; y: number }>(fixed: T[], candidates: T[], minPx: number): T[]`
  - `nearestIndex(points: { x: number; y: number }[], at: { x: number; y: number }, maxPx: number): number | null`
  - `sampleEvery(points: TrackPoint[], maxRows: number): number[]`
- Produced (TS, T04): `MapEngine { create(container, options: { styleBaseUrl, theme, language: 'it' | 'en', labels: MapLabels, track }): MapHandle }`, `MapLabels { map, zoomIn, zoomOut, fitTrack, start, finish, lap(n), gestureCtrl, gestureCmd, gestureTouch }` (testi già tradotti; al cambio di lingua `RouteMap` distrugge e ricrea la mappa conservando il cursore), `MapHandle { setCursor(index | null); setTheme(theme); fitTrack(); onPick(cb(index)); onBasemapProblem(cb('missing' | 'outside')); destroy() }`; `create` lancia `MapUnavailableError` se WebGL manca.
- Produced (TS, T03): `RouteSection({ activity })`, unico proprietario dello stato `cursor: number | null`, passato a `ElevationProfile` e `RouteMap` come `{ track, cursor, onCursor(index) }`.

## Tasks

### T01: il gateway serve i file della mappa

**Status:** done
**Covers:** REQ-014, REQ-015, REQ-017 (DEC-005, DEC-007)
**Depends on:** none
**Tier:** strong — sicurezza (lettura di file, sessione) e contratto HTTP pubblico

**Action:**
- `MapsOptions { string? Directory }` come `Gateway:Maps`, con validazione: se indicata deve essere un percorso assoluto; una cartella inesistente non blocca l'avvio (la rotta dà 404).
- `MapFilesEndpoint`: `MapMethods("/api/maps/{**path}", GET, HEAD)` con `RequireAuthorization("session")`; risoluzione con `PhysicalFileProvider` (mai concatenazione di stringhe), solo le estensioni `.pmtiles .pbf .json .png`; `Results.File` con `enableRangeProcessing`, `ETag` e `Last-Modified`; `Cache-Control: private, max-age=3600`; 404 a corpo vuoto per tutto il resto. Nessun log del percorso su disco.
- Verificare che il percorso non sia inghiottito da rotte YARP o dai middleware esistenti.

**Test cycle:**
1. `MapFilesTests`: 401 senza sessione; 200 e tipo di contenuto; 206 con `Range: bytes=0-15` e corpo esatto; 416 fuori limite; HEAD; 404 per file assente, cartella non configurata fuori `Development`, estensione non ammessa, attraversamento (`..`, `%2e%2e`, `\`, percorso assoluto, grezzo con `RawHttp`); nome di font con spazi; nessun percorso su disco nei log. `OptionsTests`: chiave sconosciuta e percorso relativo fanno fallire l'avvio.
2. `dotnet test src/services/gateway/tests/Metrica.Gateway.Tests`; atteso: i nuovi test falliscono.
3. Implementare.
4. Stesso comando; atteso: tutto verde. Poi `dotnet build Metrica.slnx -warnaserror`.

**Verification:**
- Run: i due comandi sopra
- Expected: 0 fallimenti, 0 avvisi

**Done when:** la rotta serve intervalli solo con sessione e solo da dentro la cartella.

**Suggested commit:** `feat(gateway): serve i file della mappa da una cartella configurata`

### T02: modello del percorso (funzioni pure)

**Status:** done
**Covers:** REQ-003, REQ-004, REQ-006 (DEC-004)
**Depends on:** none
**Tier:** standard — un modulo, interfacce note

**Action:**
- `route/trackModel.ts` con le funzioni dell'interfaccia. Coordinate fuori intervallo, `null` o non finite = punto scartato.
- Nuovo segmento quando tra due punti validi consecutivi passano più di `max(60 s, 5 × intervallo mediano)`; un punto mancante isolato non spezza.
- `distance`: haversine cumulata sui punti validi (senza sommare i salti tra segmenti), riscalata perché l'ultimo valga `distanceMeters` quando è positivo.
- Fine del giro = inizio del giro successivo, o `startTime + elapsedSeconds` per l'ultimo; indice del punto più vicino nel tempo; istanti non validi o fuori traccia = giro ignorato.
- Tutto difensivo verso campi assenti.

**Test cycle:**
1. `route/trackModel.test.ts`: casi sopra più anello, antimeridiano, un solo punto valido, 5000 punti, nessun giro, quota tutta assente.
2. `pnpm -C src/web test trackModel`; atteso: rosso.
3. Implementare. 4. Verde.

**Verification:**
- Run: `pnpm -C src/web test trackModel && pnpm -C src/web lint && pnpm -C src/web typecheck`
- Expected: verde

**Done when:** le funzioni coprono i casi limite dei requisiti senza dipendere da React o MapLibre.

**Suggested commit:** `feat(web): modello del percorso per mappa e profilo`

### T03: sezione percorso con profilo altimetrico e cursore

**Status:** done
**Covers:** REQ-006, REQ-007, REQ-008, REQ-009, REQ-010, REQ-013, REQ-019, REQ-020, REQ-022, AC-002, AC-004 (DEC-002)
**Depends on:** T02
**Tier:** standard — implementazione con test nel solo web

**Action:**
- `DETAIL_MAX_POINTS = 5000` (predefinito massimo del servizio); se il servizio risponde 400 (`Activities:MaxStreamPoints` abbassato) ripetere una volta senza `maxPoints` (predefinito 1000, sempre ammesso). Aggiornare i test esistenti che si aspettano 2: `detail/ActivityDetailPage.test.tsx` (righe 127-137; il test alle righe 139-160 «non mostra grafici, mappe né dati dello stream» va sostituito con quelli nuovi), `data/activitiesApi.test.ts` (64-70), `tests/e2e/activities.spec.ts` (riga 363).
- `RouteSection` sotto il riepilogo, prima di zone e carico: senza percorso mostra la riga `activities.detail.route.noGps`.
- `ElevationProfile` (solo con quota): `ChartFigure` con `ElevationChart` in `lazy` (Recharts, al più 1000 punti, `ReferenceLine` sul cursore, clic/tocco e movimento aggiornano il cursore), tabella equivalente in `TableDisclosure` con al più 100 righe dichiarate come campione.
- `CursorSlider`: `<input type="range">` con etichetta, bersaglio di 44 px e `aria-valuetext` «distanza, tempo trascorso, quota»; stesso testo visibile. È presente anche senza quota (muove il punto sulla mappa).

**Test cycle:**
1. Test di `RouteSection` e del dettaglio: richiesta con `maxPoints=5000` e ripiego sul 400; senza GPS solo la riga e nessun grafico; senza quota nessun profilo; frecce sul cursore aggiornano il testo; tabella; it/en.
2. `pnpm -C src/web test`; atteso: rosso. 3. Implementare. 4. Verde.

**Verification:**
- Run: `pnpm -C src/web lint && pnpm -C src/web typecheck && pnpm -C src/web test && pnpm -C src/web build && pnpm -C src/web test:e2e`
- Expected: verde; Recharts non entra nel chunk iniziale

**Done when:** profilo e cursore funzionano da tastiera senza la mappa.

**Suggested commit:** `feat(web): profilo altimetrico con cursore nel dettaglio attività`

### T04: mappa MapLibre nel dettaglio

**Status:** done
**Covers:** REQ-001, REQ-002, REQ-003, REQ-005, REQ-007, REQ-011, REQ-012, REQ-014, REQ-015, REQ-016, REQ-017, REQ-019, REQ-021, AC-001, AC-003, AC-005 (DEC-003, DEC-004, DEC-005, DEC-006)
**Depends on:** T01, T03
**Tier:** strong — nuove dipendenze, integrazione non coperta da jsdom, privacy

**Action:**
- Memoizzare etichette, formattatori e serie di `ElevationProfile`, che oggi ridisegna fino a 1000 punti a ogni movimento del cursore.
- Prima di tutto verificare nei pacchetti installati le API di `maplibre-gl`, `pmtiles` e `@protomaps/basemaps` (non a memoria) e che Chromium headless di Playwright crei un contesto WebGL; se no, fermarsi e riferire.
- `maplibreEngine.ts` (unico file che importa le librerie, caricato con `import()` solo se c'è un percorso): protocollo `pmtiles`, stile da `mapStyle.ts` (strati Protomaps chiaro/scuro, lingua dell'app, `glyphs` e `sprite` con URL assoluti della stessa origine), traccia per segmenti in tinta unica (saltando i segmenti di un solo punto, che una `LineString` non ammette) con bordo di contrasto, partenza (cerchio) e arrivo (quadrato), etichette, giri numerati e punto del cursore come `Marker` DOM (mai strati `symbol`: senza sfondo non ci sono `glyphs` né `sprite`); giri numerati diradati con `thinMarkers` a ogni fine zoom (partenza e arrivo sempre visibili), clic → `nearestIndex` entro 24 px.
- Controlli: zoom, «inquadra tutto», `keyboard` attivo, `cooperativeGestures` con testi tradotti, bersagli di 44 px sul telefono, attribuzione «© OpenStreetMap, Protomaps» sempre espansa. Niente rotazione né inclinazione.
- Sfondo: prima di aggiungerlo leggere l'intestazione del PMTiles; assente o illeggibile = solo fondo neutro e avviso `missing`; percorso fuori dai limiti = avviso `outside`. La traccia si disegna comunque.
- Errori: `map.on('error')` gestito senza stampare; WebGL assente o chunk non caricato = messaggio al posto della mappa, profilo e resto intatti (`SectionBoundary` locale alla feature).
- `RouteMap`: contenitore con nome accessibile, riepilogo testuale del percorso (distanza, numero di giri) e rimando alla tabella dei giri.
- `vite.config.ts`: MapLibre nel proprio chunk a richiesta; misurare con `pnpm build` e annotare in `context.md`; l'avviso dei 500 kB per quel chunk resta e si dichiara (non alzare il limite globale).

**Test cycle:**
1. Test di `RouteMap` con un `MapEngine` finto e di `mapStyle` (tutti gli URL sotto la base configurata, nessun dominio terzo; con il predefinito stessa origine): stati `missing`, `outside`, non disponibile; senza file della mappa partenza, arrivo e giri ci sono; cambio di lingua; cursore nei due sensi; tema; `destroy` allo smontaggio; senza GPS il modulo del motore non viene importato; nessuna scrittura in console o storage.
2. `pnpm -C src/web test`; rosso. 3. Implementare. 4. Verde.
5. Prova visiva nel browser integrato su build di produzione con dati sintetici, senza sfondo, a 375 e 1280 px, chiaro e scuro.

**Verification:**
- Run: `pnpm -C src/web lint && pnpm -C src/web typecheck && pnpm -C src/web test && pnpm -C src/web build`
- Expected: verde; MapLibre fuori dai chunk iniziali

**Done when:** AC-001, AC-003 e AC-005 sono osservabili sulla build.

**Suggested commit:** `feat(web): mappa del percorso nel dettaglio attività`

### T05: script di installazione dello sfondo e guida

**Status:** pending
**Covers:** REQ-018 (DEC-008)
**Depends on:** T04 (nomi di font e icone usati dallo stile)
**Tier:** standard — due script e documentazione

**Action:**
- `maps.ps1` (Windows PowerShell 5.1) e `maps.sh`: parametri riquadro `minLon,minLat,maxLon,maxLat`, cartella (predefinita come il gateway in `Development`), zoom massimo (predefinito 14), data della build di Protomaps, `--dry-run` (funziona anche senza `pmtiles`). Su Windows la rinomina sopra `basemap.pmtiles` può fallire mentre il gateway lo sta leggendo: ritentare e poi dare un errore chiaro. Controllano `pmtiles` senza installarlo; `pmtiles extract` su file temporaneo e poi rinomina; font e icone da `protomaps/basemaps-assets` a un commit fissato; non cancellano altro nella cartella. Verificare indirizzi e nomi sulla documentazione ufficiale. Font richiesti dallo stile: `Noto Sans Regular`, `Noto Sans Medium`, `Noto Sans Italic`, `Noto Sans Devanagari Regular v1`; sprite `sprites/v4/{light|dark}` anche `@2x`.
- `.gitattributes`: `scripts/maps.ps1 text eol=crlf`; `*.pmtiles` in `.gitignore`.
- `docs/getting-started.md`: installazione di `pmtiles`, uso, `Gateway__Maps__Directory`, aggiornamento, attribuzione e licenza ODbL, cosa vede Protomaps al download.
- **Azione con approvazione:** download reale di un estratto per misurare la dimensione e provare la mappa con sfondo. Senza approvazione la guida dice «non misurata» e REQ-018 resta un punto aperto.

**Test cycle:**
1. Eseguire entrambi gli script in `--dry-run` e con argomenti errati; attesi: comandi stampati, nessun file e nessuna rete; errore chiaro e uscita diversa da 0.

**Verification:**
- Run: `powershell -NoProfile -ExecutionPolicy Bypass -File scripts\maps.ps1 -DryRun -Bbox "0,0,1,1"` e `bash scripts/maps.sh --dry-run --bbox 0,0,1,1`
- Expected: stessa sequenza di comandi; con `-Bbox "x"` / `--bbox x` errore chiaro e uscita diversa da 0

**Done when:** la guida basta per installare lo sfondo da zero.

**Suggested commit:** `feat(scripts): download dello sfondo cartografico e guida`

### T06: e2e, documenti e chiusura della copertura

**Status:** pending
**Covers:** AC-001…AC-006, REQ-005, REQ-017, REQ-020, REQ-021
**Depends on:** T04, T05
**Tier:** standard — test e documentazione

**Action:**
- `activity-map.spec.ts` sui due progetti: `/api/*` intercettate, dati sintetici; `/api/maps/*` a 404 per default. AC-001…AC-005; AC-006 (nessuna richiesta fuori origine, nessun indirizzo con coordinate, console senza errori con coordinate o indici dei tile); italiano e inglese; tastiera; tocco (anche `tap()` sul profilo) e scorrimento a un dito con `test.use({ hasTouch: true })`; decidere cosa fare del profilo vuoto quando la quota è solo in punti isolati; e2e con un PMTiles sintetico minimo (ramo con sfondo su MapLibre vero); annotare i limiti: errori di tile, glyphs o sprite, worker non caricato e 401 dopo l'intestazione restano senza avviso; verificare che `page.route` intercetti anche le richieste dei web worker di MapLibre; nessuno scorrimento orizzontale; bersagli di 44 px.
- ADR 0013 (tile locali, MapLibre, gateway), aggiornamento dei documenti elencati, `coverage.md` con requisiti, misure dei chunk e punti aperti (sfondo reale, dispositivo touch reale, WebGL assente su browser veri).

**Test cycle:**
1. Scrivere la spec; `pnpm -C src/web test:e2e`; correggere i difetti trovati con un test che li riproduce.

**Verification:**
- Run: `pnpm -C src/web test:e2e`
- Expected: verde su entrambi i progetti, inclusi i test esistenti

**Done when:** ogni REQ e AC ha un esito scritto in `coverage.md`.

**Suggested commit:** `docs(maps): test end-to-end, ADR 0013 e copertura`

## Final verification
`dotnet build Metrica.slnx -warnaserror`; `dotnet test` (un processo alla volta, `Sync__Enabled=false`, Docker Desktop acceso); `pnpm -C src/web lint && pnpm -C src/web typecheck && pnpm -C src/web test && pnpm -C src/web build && pnpm -C src/web test:e2e`; revisione indipendente dell'intera feature. I test NATS instabili noti si segnalano.

## Risks and rollback
- WebGL in Chromium headless o sulla CI non disponibile: verificato all'inizio di T04; gli e2e del profilo non dipendono dalla mappa.
- Dettaglio più pesante (fino a 5000 punti anche senza GPS): accettato; con `Activities:MaxStreamPoints` sotto 5000 il web ripiega su 1000 punti.
- Base della mappa su un'altra origine: il cookie di sessione non viene inviato (limite da documentare).
- Sfondo reale non provabile senza download: resta un'azione dell'utente se non approvata.
- Rollback: nessuna migrazione né cambio di dati; basta annullare i commit.

## Review record
- 2026-12-23, revisione indipendente in sola lettura: 4 problemi bloccanti (segni senza `glyphs`, test esistenti su `maxPoints=2`, cambio di lingua non definito, comando finale errato) e 6 osservazioni; corretti nel piano. Il secondo giro di revisione non è stato eseguito: controllo delle correzioni fatto dall'autore.
