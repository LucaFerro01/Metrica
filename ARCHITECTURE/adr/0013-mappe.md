# ADR 0013 · Mappe: tile locali (PMTiles di Protomaps), MapLibre GL JS, file serviti dal gateway

- **Stato:** Accettata
- **Data:** 2026-12-23

## Contesto

Il dettaglio attività non mostrava il percorso: chiedeva lo stream con `maxPoints=2` e lo ignorava, sebbene `activities` restituisse già latitudine, longitudine e quota allineate e ridotte. [ADR 0005](0005-frontend-react.md) indicava MapLibre senza dire da dove arrivassero i tile. Le zone in cui ci si allena dicono dove si vive e quando si è fuori casa: nessun servizio di terzi deve riceverle. L'installazione è quella di un solo utente sul proprio server.

Le decisioni sono state prese con l'utente durante la pianificazione della feature `maps` e sono registrate come DEC-001…DEC-008 in `agents/pflow/features/maps/decisions.md`. La mappa requisito → codice → test è in `agents/pflow/features/maps/coverage.md`.

## Decisione

1. **Dove:** la mappa compare **solo nel dettaglio attività**, insieme a un **profilo altimetrico** (Recharts) legato da un **cursore condiviso** nei due sensi. Niente miniature, heatmap, altri grafici dello stream, segmenti sulla mappa (DEC-001, DEC-002).
2. **Disegno:** traccia di tinta unica con bordo di contrasto, partenza e arrivo distinti per forma ed etichetta, un segno numerato alla fine di ogni giro, diradato quando si sovrappone (DEC-003, DEC-004). La linea si spezza nei vuoti di registrazione oltre `max(60 s, 5 × passo mediano)`.
3. **Sfondo ospitato in locale:** estratto regionale **PMTiles** di Protomaps (dati OpenStreetMap), con stile, font e icone anch'essi locali; attribuzione sempre visibile (DEC-005).
4. **Libreria:** **MapLibre GL JS** con il protocollo di `pmtiles` e lo stile di `@protomaps/basemaps`, **caricati a richiesta** solo se l'attività ha un percorso (DEC-006).
5. **Chi serve i file:** il **gateway**, `GET|HEAD /api/maps/{**path}`, solo con sessione, con richieste a intervalli, da una cartella configurata (`Gateway:Maps:Directory`) fuori dal repository (DEC-007).
6. **Installazione:** `scripts/maps.ps1` e `scripts/maps.sh` scaricano font, icone (a un commit fissato) ed estratto del riquadro scelto (DEC-008). Il download lo decide ed esegue l'utente.

### Come è realizzato nel web

- `features/activities/detail/route/`: il modello del percorso (`trackModel.ts`) e la geometria dello stile (`mapStyle.ts`) sono funzioni pure; `maplibreEngine.ts` è l'**unico** file che importa le librerie di mappe, dietro l'interfaccia `MapEngine`, che nei test unitari ha un motore finto.
- Il web chiede al più **5000 punti** (`maxPoints=5000`); se il servizio risponde 400 perché `Activities:MaxStreamPoints` è più basso, ripete senza il parametro (1000).
- Partenza, arrivo, giri e cursore sono **`Marker` DOM**, non strati `symbol`: senza sfondo non ci sono glyphs né sprite, e la traccia deve restare completa.
- Lo sfondo si aggiunge solo dopo aver letto l'intestazione del PMTiles: se manca o è illeggibile restano fondo neutro, traccia e avviso; se il percorso esce dal riquadro dichiarato c'è un altro avviso.
- Il punto scelto vive in `RouteSection`; il `range` (`CursorSlider`) lo muove da tastiera e tocco anche senza quota.
- **Privacy:** nessuna coordinata in indirizzi, console o memoria del browser. Gli errori di MapLibre hanno un ascoltatore che **non stampa nulla**, perché gli indirizzi dei tile contengono z/x/y.

## Alternative considerate

- **OpenFreeMap pubblico, MapTiler, Stadia, tile.openstreetmap.org, o un proxy verso un provider:** tutti fanno vedere a un terzo le zone visitate (e, da casa, lo stesso indirizzo IP).
- **Leaflet con protomaps-leaflet:** più leggera e senza WebGL, ma pensata per sfondi non interattivi e con stili più limitati.
- **Un servizio di file a parte (nginx, Caddy, `pmtiles serve`):** un contenitore e una configurazione in più; si può passare a questa via cambiando la sola rotta.
- **File in `public/` del web:** la build copierebbe gigabyte in `dist/`.
- **Colorazione della traccia** per ritmo, frequenza o pendenza; **tutti i grafici** dello stream: rimandati.

## Conseguenze

- **Il gateway non è più solo un proxy:** serve file dal disco. La rotta non registra mai il percorso su disco.
- Serve un passo di installazione (strumento `pmtiles`, estratto, aggiornamento) e spazio su disco. Senza, l'app funziona con la traccia su fondo neutro.
- **Peso:** il chunk del motore supera l'avviso dei 500 kB di Vite (MapLibre); è accettato per quel solo chunk, senza alzare il limite. Si scarica solo aprendo un'attività con GPS.
- **WebGL obbligatorio** per la mappa: senza, compare un messaggio e restano cursore, profilo e tabelle.
- Il dettaglio scarica fino a 5000 punti anche per le attività senza GPS.
- La base della mappa è configurabile in build (`VITE_MAPS_BASE_URL`), ma su **un'altra origine il cookie di sessione non viene inviato** e il gateway non ha CORS: oggi funziona solo sulla stessa origine.

## Limiti e prove non fatte

- **Sfondo reale non provato:** nessun estratto vero è stato scaricato; dimensione su disco, aspetto delle etichette, font e icone con lo stile vero non sono verificati. Gli e2e usano un PMTiles sintetico minimo (un quadrato d'acqua).
- **Nessun dispositivo touch vero:** tocco e scorrimento sono provati con l'emulazione di Chromium. Solo Chromium è provato.
- **Errori dopo l'intestazione** (tile, glyphs, sprite, worker non caricato, sessione scaduta con 401) non mostrano alcun avviso.
- Un'attività con la quota solo in punti isolati mostra un profilo senza linea (scelta di prodotto aperta).
- Gateway vero e web insieme non provati nello stesso test: il gateway ha i suoi test, gli e2e simulano `/api/maps/*`.
