# Requirements: Mappe

## Goal
Mostrare nel dettaglio attività il percorso registrato su una mappa, legato a un profilo altimetrico, senza che nessun servizio di terzi riceva le zone visitate.

## Current state
- Il web non ha mappe né librerie di mappe; il dettaglio attività chiede lo stream con `maxPoints=2` e non lo mostra, e non ha grafici dello stream.
- `GET /activities/{id}?maxPoints=N` di `activities` restituisce già colonne allineate (scarto di tempo, latitudine, longitudine, quota e altre), ridotte a passo costante (predefinito 1000, massimo configurato 5000) e i giri con istante di inizio, durata e distanza.

## Target state
Un'attività con GPS mostra mappa e profilo altimetrico nel dettaglio, con lo sfondo servito dal server dell'utente.

## Actors
- **Atleta autenticato:** guarda le proprie attività, da telefono o desktop.
- **Chi installa il server:** scarica e aggiorna l'estratto cartografico.

## In scope
Mappa nel dettaglio attività, profilo altimetrico con cursore condiviso, segni di giro, sfondo ospitato in locale, istruzioni di installazione.

## Out of scope
- PWA e offline, guscio nativo.
- Mappe in elenco, Dashboard o altre pagine; heatmap (DEC-001).
- Altri grafici dello stream (DEC-002); colorazione della traccia (DEC-003).
- Segmenti Strava sulla mappa (DEC-004).
- Modifica o creazione di percorsi, ricerca di luoghi, navigazione, rilievo del terreno.
- Zone di riservatezza attorno a partenza e arrivo.

## Functional and technical requirements

### Mappa
- **REQ-001:** Il dettaglio di un'attività con almeno due punti con latitudine e longitudine mostra una mappa con la traccia in tinta unica, inquadrata per intero all'apertura.
- **REQ-002:** Partenza e arrivo hanno segni distinti per forma e etichetta, non solo per colore, riconoscibili anche se coincidono.
- **REQ-003:** La fine di ogni giro ha un segno numerato, collocato all'istante di fine del giro; i segni che si sovrapporrebbero al livello di zoom corrente vengono diradati.
- **REQ-004:** I tratti senza coordinate non sono collegati da una linea inventata oltre una soglia di vuoto da fissare nel piano; un punto isolato senza coordinate non interrompe la traccia in modo visibile.
- **REQ-005:** La mappa permette zoom, spostamento e «inquadra tutto», con controlli usabili da tastiera e bersagli di almeno 44 px sul telefono. Sul telefono lo scorrimento della pagina con un dito non resta intrappolato nella mappa.

### Profilo altimetrico e cursore
- **REQ-006:** Se l'attività ha la quota, sotto la mappa compare il profilo altimetrico con la distanza in ascissa.
- **REQ-007:** Il cursore è condiviso nei due sensi: un punto scelto sul profilo è segnato sulla mappa, e un punto scelto sulla traccia è segnato sul profilo. Funziona con mouse, tocco e tastiera.
- **REQ-008:** Il punto scelto è descritto in testo (distanza, tempo trascorso, quota).

### Stati e limiti
- **REQ-009:** Senza coordinate (nuoto in vasca, rulli, file senza GPS) non compaiono mappa né profilo e non si caricano libreria e sfondo; una riga dice che l'attività non ha un percorso GPS.
- **REQ-010:** Senza quota la mappa compare senza profilo.
- **REQ-011:** Se lo sfondo non è installato, non risponde o non copre la zona, la traccia e i segni restano visibili su fondo neutro, con un avviso quando il problema è rilevabile.
- **REQ-012:** Se WebGL manca o la mappa non si carica, compare un messaggio; il profilo altimetrico, se c'è, e il resto del dettaglio restano usabili.
- **REQ-013:** Una traccia di 100.000 punti registrati resta fluida: il web riceve al più 5000 punti dal servizio.

### Sfondo e privacy
- **REQ-014:** Lo sfondo, lo stile, i font e le icone vengono solo dal server dell'utente; il browser non fa richieste a domini terzi per la mappa.
- **REQ-015:** La sorgente dello sfondo è configurabile senza modificare il codice.
- **REQ-016:** L'attribuzione a OpenStreetMap (e Protomaps) è sempre visibile.
- **REQ-017:** Nessuna coordinata compare in log, indirizzi delle richieste, `localStorage`, `sessionStorage` o console.
- **REQ-018:** Il repository non contiene l'estratto cartografico; `docs/getting-started.md` spiega come scaricarlo per una regione scelta, quanto occupa (misurato) e come aggiornarlo.

### Accessibilità, lingue, prestazioni
- **REQ-019:** La mappa ha un nome accessibile e un'alternativa testuale: riepilogo del percorso e tabella dei giri; il profilo ha la sua tabella equivalente.
- **REQ-020:** Testi in italiano e inglese con parità delle chiavi; nessuno scorrimento orizzontale a 375 e 1280 px; leggibile nei temi chiaro e scuro.
- **REQ-021:** Libreria della mappa e grafico si caricano a richiesta, in chunk separati dall'avvio; il loro peso è misurato e registrato.
- **REQ-022:** La feature rispetta le regole di architettura del web: nessun import tra feature, composizione in `app`.

## Acceptance scenarios

### AC-001: percorso con quota e giri
- **Given** un'attività sintetica con GPS, quota e tre giri
- **When** apro il dettaglio
- **Then** vedo la traccia intera, partenza, arrivo, i segni di giro e il profilo altimetrico

### AC-002: cursore condiviso da tastiera
- **Given** il dettaglio di AC-001
- **When** sposto il cursore sul profilo con le frecce
- **Then** il punto si muove sulla mappa e il testo riporta distanza, tempo e quota

### AC-003: dalla mappa al profilo
- **Given** il dettaglio di AC-001
- **When** tocco un punto della traccia
- **Then** il profilo segna lo stesso punto

### AC-004: senza GPS
- **Given** un'attività senza coordinate
- **When** apro il dettaglio
- **Then** vedo la riga «nessun percorso GPS» e non parte nessuna richiesta di libreria o sfondo

### AC-005: senza sfondo
- **Given** nessun file cartografico installato
- **When** apro un'attività con GPS
- **Then** vedo la traccia su fondo neutro, un avviso e il resto del dettaglio

### AC-006: nessun terzo
- **Given** un'attività con GPS
- **When** apro il dettaglio e sposto la mappa
- **Then** tutte le richieste vanno all'origine dell'app e nessun indirizzo contiene coordinate

## Constraints
- MapLibre GL JS e PMTiles di Protomaps (DEC-005, DEC-006).
- Nessuna migrazione di database prevista; ogni eventuale migrazione richiede l'approvazione esplicita dell'utente.
- Test con dati sintetici e coordinate inventate.

## Edge cases
- Partenza e arrivo coincidenti (anello); un solo punto valido (trattato come senza percorso).
- Attività senza giri, con un solo giro o con molti giri automatici.
- Tracce con vuoti di GPS o che attraversano l'antimeridiano.
- Percorsi fuori dalla regione estratta.

## Assumptions
- La distanza sull'ascissa si calcola dalla traccia e si riscala sulla distanza totale dell'attività, perché lo stream non ha la distanza.
- La riduzione a passo costante del servizio basta: nessuna semplificazione nuova nel backend.
- Lo sfondo segue il tema dell'app (chiaro o scuro).
