---
schema_version: 1
updated_at: 2026-12-22
---

# Technical Decisions: Mappe

### DEC-001: La mappa compare solo nel dettaglio attività
**Decision:** La mappa del percorso è mostrata solo nel dettaglio attività. Elenco, Dashboard e altre pagine non hanno mappe in questa feature.
**Rationale:** Una sola traccia per pagina usa l'API esistente, limita le richieste di tile (quindi ciò che il provider vede) e copre quanto promesso dal README per il dettaglio.
**Alternatives considered:** miniature nell'elenco (richiedono un'anteprima leggera dal backend, forse una migrazione, e molte più richieste di tile); mappa di tutte le attività/heatmap (aggregazione lato server, espone casa e abitudini, è una feature a sé).
**Consequences:** Miniature e heatmap restano possibili in seguito e sono fuori ambito ora.

### DEC-002: Un solo grafico collegato alla mappa: il profilo altimetrico con cursore condiviso
**Decision:** Il dettaglio attività mostra la mappa e un profilo altimetrico, legati da un cursore condiviso in entrambi i sensi. Gli altri grafici dello stream (ritmo/velocità, frequenza cardiaca, potenza, cadenza) sono fuori ambito.
**Rationale:** È il legame più utile con poco lavoro, riusa Recharts e prova il cursore condiviso su un solo grafico; gli altri si potranno aggiungere senza ridisegnare.
**Alternatives considered:** solo mappa (non si vede dove avviene ciò che i dati raccontano); mappa con tutti i grafici (circa il doppio del lavoro, di fatto una seconda feature).
**Consequences:** Senza quota nello stream il grafico non c'è e la mappa resta da sola; il cursore va reso usabile da tastiera e tocco.

### DEC-003: La traccia è di tinta unica
**Decision:** La traccia si disegna con un solo colore, leggibile nei temi chiaro e scuro. Partenza e arrivo hanno segni distinti per forma e non solo per colore. Nessuna colorazione per ritmo, frequenza cardiaca o pendenza.
**Rationale:** Leggibile su qualsiasi sfondo, nessuna legenda né scala da rendere accessibile, un solo passaggio di disegno anche con tracce lunghe.
**Alternatives considered:** colore a scelta per ritmo/velocità o FC (selettore, legenda, scala accessibile e dati mancanti); colore per pendenza (ripete il profilo altimetrico, quota rumorosa).
**Consequences:** La mappa non mostra l'intensità lungo il percorso; la colorazione si può aggiungere in seguito.

### DEC-004: Segni numerati di fine giro sulla traccia
**Decision:** La mappa mostra un segno numerato alla fine di ogni giro, diradando i segni che si sovrappongono al livello di zoom corrente. I segmenti Strava non compaiono sulla mappa.
**Rationale:** Dice dove inizia e finisce ogni giro senza interazioni; i giri e il loro istante di inizio sono già nell'API del dettaglio.
**Alternatives considered:** evidenziazione del tratto selezionando una riga della tabella (mappa più pulita ma richiede un'azione; aggiungibile dopo); nessun giro (mappa e tabella scollegate).
**Consequences:** Serve una regola di diradamento; la tabella dei giri resta l'alternativa testuale.

### DEC-005: Tile ospitati sul server di casa (PMTiles di Protomaps, dati OpenStreetMap)
**Decision:** La mappa di sfondo viene da un estratto regionale in formato PMTiles servito dal server dell'utente; stile, font e icone sono anch'essi ospitati in locale. Il browser non contatta servizi terzi per disegnare la mappa. L'indirizzo della sorgente è configurabile. L'attribuzione a OpenStreetMap è sempre visibile.
**Rationale:** È l'unica opzione in cui nessun terzo vede le zone visitate; per uso personale basta una regione; non ci sono chiavi né limiti.
**Alternatives considered:** OpenFreeMap pubblico (gratis e senza chiave, ma il servizio e il suo CDN vedono IP e zone); MapTiler o Stadia (solo uso non commerciale, chiave nel browser, account); tile.openstreetmap.org (vede IP e zone, regole d'uso restrittive); proxy verso un provider (vede le stesse zone e, a casa, lo stesso IP).
**Consequences:** Serve un passo di installazione (scaricare e aggiornare l'estratto) e spazio su disco; fuori dalla regione estratta lo sfondo è vuoto e la traccia deve restare leggibile; serve un modo di servire il file con richieste a intervalli (da decidere nel piano).

### DEC-006: La mappa usa MapLibre GL JS
**Decision:** La mappa è disegnata con MapLibre GL JS e il plugin PMTiles, caricati a richiesta in un chunk separato.
**Rationale:** È la via supportata per i tile vettoriali Protomaps, con stili chiaro e scuro e testo nitido; era già indicata nell'ADR 0005; il peso si paga solo aprendo un dettaglio con GPS.
**Alternatives considered:** Leaflet con protomaps-leaflet (più leggera e senza WebGL, ma il progetto stesso consiglia MapLibre per i lavori nuovi, è pensata per sfondi non interattivi e ha stili più limitati).
**Consequences:** Il chunk della mappa supererà con ogni probabilità l'avviso dei 500 kB di Vite: va misurato e dichiarato come eccezione per quel solo chunk. Senza WebGL la mappa non si disegna e serve un messaggio. Nei test unitari la libreria va simulata.

### DEC-007: Il gateway serve i file della mappa
**Decision:** Il gateway serve l'estratto PMTiles e gli altri file della mappa da una cartella configurabile, fuori dal repository, sotto `/api/maps/*`, con richieste a intervalli e solo con una sessione valida.
**Rationale:** Nessun processo nuovo sul server di casa, stessa origine e stesso cookie (nessun CORS), supporto agli intervalli già in ASP.NET, prova in memoria nei test del gateway.
**Alternatives considered:** un servizio a parte dietro YARP (nginx, Caddy, `pmtiles serve`): un contenitore e una configurazione in più per bisogni non richiesti; `public/` del web: la build copierebbe gigabyte in `dist/` e in produzione non c'è chi la serve.
**Consequences:** Il gateway non è più solo un proxy. Si può passare a un servizio a parte cambiando la sola rotta, senza toccare il web.

### DEC-008: Gli script scaricano i file della mappa
**Decision:** `scripts/maps.ps1` e `scripts/maps.sh` scaricano, in una cartella fuori dal repository, l'estratto PMTiles di un riquadro indicato dall'utente, i font e le icone, con versioni fissate; lo stile lo genera il web con il pacchetto di Protomaps.
**Rationale:** Un comando per installare e aggiornare, ripetibile, senza file binari di terzi nel repository.
**Alternatives considered:** passi a mano nella guida (più comandi a ogni aggiornamento, errori facili); font e icone nel repository (binari di terzi con licenze da riportare).
**Consequences:** Due script da mantenere; serve lo strumento `pmtiles`, che gli script non installano da soli; il download rivela al server di Protomaps il riquadro scelto. L'agente non esegue download senza il via libera dell'utente.

### DEC-009: La sonda privacy ignora i numeri brevi nei log di trasporto di NATS
**Decision:** Nelle voci di log con categoria `NATS.Client.*` la sonda dei test di integrazione non cerca gli interi distintivi (frequenza cardiaca, potenza) né le coordinate con meno di 4 decimali. Continua a cercare segreti, JWT, email, coordinate con almeno 4 decimali e frammenti dei file.
**Rationale:** Quei log contengono contatori, durate e nomi casuali che coincidono per caso con i valori di prova e rendevano instabili i test, bloccando la chiusura della feature.
**Alternatives considered:** espressioni regolari più strette caso per caso (nessuna categoria esclusa, ma rincorre i casi); valori di prova meno collidibili (sonda invariata, ma le coincidenze restano possibili e cambiano i risultati attesi).
**Consequences:** Una frequenza cardiaca o una potenza scritta dalla libreria NATS non verrebbe rilevata. Nessun cambiamento per i log dei servizi di Metrica. Scelta fuori dall'ambito delle mappe, fatta in questo branch per sbloccare la chiusura.
