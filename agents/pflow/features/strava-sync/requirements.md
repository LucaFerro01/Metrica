# Requirements: Sincronizzazione Strava: webhook, recupero storico, stream e segmenti

## Goal

Un utente con Strava collegato vede nel modello comune di `activities` le attività dell'ultimo anno e quelle nuove (create, modificate, cancellate su Strava), con stream e segmenti, senza caricare file. I token Strava restano custoditi da `identity`.

## Current state

Vedi `baseline.md`. In sintesi: `identity` conserva i token Strava cifrati ma non li rinnova né li restituisce; `ingestion` non ha connettore, coda di lavoro né stato di sincronizzazione; `activities` sa solo inserire (nessun aggiornamento né cancellazione) e non conosce i segmenti; il gateway non ha una rotta pubblica per il webhook e blocca i POST senza intestazione anti-CSRF; il web mostra solo «collegato / non collegato».

## Target state

Dopo il collegamento le attività degli ultimi 12 mesi arrivano da sole, dalla più recente, nel rispetto dei limiti dell'API di Strava; le novità arrivano per webhook; le modifiche e le cancellazioni su Strava si riflettono; scollegare Strava (o revocarlo dall'app Strava) ferma la sincronizzazione e cancella i dati importati da Strava. Il profilo mostra lo stato della sincronizzazione; il dettaglio di un'attività mostra i segmenti e la fonte.

## Actors

- **Atleta:** utente con Strava collegato.
- **Strava:** fornisce API OAuth, webhook, attività, stream e segmenti.
- **`identity`:** custodisce e rinnova i token, mappa atleta e utente.
- **`ingestion`:** connettore Strava (webhook, coda, backfill, traduzione nel modello comune).
- **`activities`:** archivio delle attività.
- **Gateway:** unico punto pubblico.

## In scope

- Endpoint interno di `identity` per ottenere un token Strava valido, con rinnovo sicuro dei token.
- Connettore Strava in `ingestion`: webhook, recupero storico di 12 mesi, riepilogo, stream e segmenti, rispetto dei limiti dell'API, stato di sincronizzazione, risincronizzazione manuale.
- Eventi `create`, `update`, `delete` delle attività e `deauthorize` dell'atleta.
- Aggiornamento e cancellazione di attività in `activities`; segmenti (sforzi dell'atleta) con API di lettura; la fonte esposta nell'API.
- Web: stato della sincronizzazione nel Profilo, «Sincronizza ora», segmenti e fonte nel dettaglio, fonte nella lista.
- Rotta pubblica del webhook nel gateway; script e guida per la sottoscrizione Strava e il tunnel in sviluppo.
- Test con un finto Strava esteso, integrazione con i servizi veri, documentazione e ADR.

## Out of scope

- Deduplicazione tra fonti (file e Strava): possono comparire doppioni; la fonte è visibile per riconoscerli.
- Classifiche dei segmenti e qualunque dato di altri atleti.
- Scrittura su Strava (caricare attività, modificare, kudos), Zepp, Bryton, altre fonti.
- Analisi, zone, programmazione, ruolo allenatore, cancellazione dell'account (`UserDeleted`), zone di privacy.
- Approvazione dell'app presso Strava e apertura a più utenti.
- Rimozione dei limiti già dichiarati dello scheletro (upload senza limite di concorrenza, `AllowedHosts`, ecc.).

## Functional and technical requirements

### Token e identità

- **REQ-001:** `identity` espone un endpoint **interno** che, per un utente con Strava collegato, restituisce un access token Strava valido, l'id atleta e lo scope; se l'access token scade entro un margine configurabile lo rinnova presso Strava prima di rispondere; risponde con un errore definito se l'utente non ha Strava collegato o se il collegamento richiede una nuova autorizzazione.
- **REQ-002:** Il rinnovo salva atomicamente entrambi i token (Strava ruota il refresh token a ogni rinnovo) ed è serializzato per utente: due richieste concorrenti producono un solo rinnovo presso Strava. Se Strava rifiuta definitivamente il rinnovo, il collegamento passa allo stato «da ricollegare» e la sincronizzazione dell'utente si ferma.
- **REQ-003:** L'endpoint di REQ-001 non è raggiungibile dal browser né attraverso il gateway (nemmeno con la rotta `/api/identity/*`) ed è accessibile solo a chiamanti di servizio autenticati e autorizzati a quello scopo; un token utente o l'assenza di credenziali sono rifiutati.
- **REQ-004:** REQ-012 di `identity` («i token Strava non sono mai restituiti da alcuna API») è emendato in modo esplicito: l'unica eccezione è l'endpoint interno di REQ-001; i token non compaiono mai nei log, negli eventi, nelle risposte pubbliche né nei messaggi di errore.
- **REQ-005:** `ingestion` risolve l'id atleta di un evento Strava nell'utente corrispondente senza leggere lo schema di `identity`, anche per gli utenti collegati prima di questa feature e dopo un ricollegamento ad altro atleta.

### Webhook

- **REQ-006:** Il gateway espone una rotta pubblica per il webhook di Strava: la verifica della sottoscrizione (risposta alla sfida con il token di verifica) e la ricezione degli eventi. Non richiede sessione né intestazione anti-CSRF e non indebolisce la regola CSRF delle rotte `/api/*`.
- **REQ-007:** Il webhook risponde con successo entro 2 secondi senza eseguire il lavoro in linea: l'evento è accodato in modo durevole. Un evento ricevuto due volte produce un solo effetto.
- **REQ-008:** Il corpo dei POST non è fidato: si accettano solo eventi di forma valida, dell'id di sottoscrizione atteso e di un atleta collegato; gli altri sono scartati senza effetti. Dal corpo si usano solo gli identificativi; i dati si scaricano dall'API con il token dell'utente. Sono previste difese contro l'abuso (percorso non indovinabile, limite del corpo ridotto su quella rotta, limite di frequenza).
- **REQ-009:** Un evento `create` o `update` di un'attività importa o aggiorna l'attività; un evento `delete` la cancella; un evento di revoca dell'autorizzazione dell'atleta segue REQ-020.
- **REQ-010:** Uno script documentato permette di creare, vedere ed eliminare la sottoscrizione webhook di Strava per l'ambiente; l'indirizzo pubblico è configurabile (tunnel in sviluppo); id di sottoscrizione, token di verifica e segreti stanno solo in user-secrets o variabili d'ambiente.

### Recupero storico e sincronizzazione

- **REQ-011:** Al collegamento di Strava parte automaticamente il recupero delle attività degli ultimi 12 mesi, dalla più recente; il lavoro è durevole (riprende dopo un riavvio senza perdere né duplicare) e idempotente.
- **REQ-012:** La sincronizzazione rispetta i limiti di richieste dell'API di Strava (finestra di 15 minuti e giornaliera, valori configurabili): all'esaurimento o a una risposta 429 sospende il lavoro fino al reset senza perderlo; gli eventi del webhook hanno priorità sul recupero storico.
- **REQ-013:** Per ogni utente `ingestion` mantiene uno stato di sincronizzazione leggibile dall'utente stesso: non avviata, in corso (con avanzamento), completata, in pausa per i limiti, in errore (collegamento da rifare o permesso `activity:read_all` mancante), con la data dell'ultimo aggiornamento.
- **REQ-014:** L'utente può chiedere una risincronizzazione manuale degli ultimi 12 mesi dal Profilo; non crea doppioni e non parte se una sincronizzazione è già in corso.

### Dati importati

- **REQ-015:** Per ogni attività si importano il riepilogo e lo stream (tempo, posizione, quota, frequenza cardiaca, potenza, cadenza, velocità) tradotti nel modello comune con `source` = `strava` e `externalId` = id dell'attività Strava. Lo sport è mappato sui valori del modello comune (`run`, `ride`, `swim`, altro → `other`). Un'attività senza stream (per esempio inserita a mano) è importata con il solo riepilogo; oltre il tetto di punti dei file lo stream è ridotto con una regola deterministica e documentata; nessuna attività viene persa per questo.
- **REQ-016:** L'identificativo del messaggio che porta un'attività è deterministico (stessa attività e stesso stato → stesso identificativo), così che un nuovo invio dopo oltre un'ora non produca doppioni né eventi distinti.
- **REQ-017:** Per ogni attività si importano i segmenti percorsi dall'atleta (sforzi): id e nome del segmento, distanza, tempo dello sforzo, intervallo nell'attività, piazzamenti PR e posizione KOM **dello sforzo dell'atleta**. Non si scaricano né si conservano classifiche o dati di altri atleti.
- **REQ-018:** Il contratto `ActivityImported` evolve in modo compatibile: i messaggi esistenti (file FIT/GPX, versione 1) continuano a funzionare e un consumatore non aggiornato non va in errore; la scelta (campi opzionali, nuova versione con coesistenza o nuovo evento) è registrata in una decisione.
- **REQ-019:** `activities` aggiorna un'attività esistente (stessa chiave utente, fonte, id esterno) sostituendo in modo atomico riepilogo, giri, stream e segmenti; un messaggio più vecchio dello stato già memorizzato non lo fa regredire.
- **REQ-020:** Alla revoca (scollegamento dal Profilo, `ConnectionRevoked`, o revoca dell'autorizzazione notificata dal webhook) la sincronizzazione dell'utente si ferma, i lavori in coda sono annullati e le attività con fonte Strava dell'utente sono cancellate con stream, giri e segmenti; le attività con altra fonte restano. La cancellazione è idempotente.
- **REQ-021:** Una cancellazione ricevuta prima della creazione dell'attività (eventi fuori ordine) non lascia l'attività importata in seguito; la cancellazione di un'attività inesistente non è un errore.
- **REQ-022:** L'API di `activities` espone la fonte di ogni attività (lista e dettaglio) e i segmenti nel dettaglio; l'OpenAPI e i tipi del web sono rigenerati.

### Web

- **REQ-023:** Il Profilo, sezione Strava, mostra lo stato di REQ-013 (avanzamento, completata, in pausa, errore, ultimo aggiornamento), il pulsante «Sincronizza ora» (REQ-014) e l'avviso con il rimedio quando serve ricollegare Strava o il permesso `activity:read_all` manca; testi in italiano e inglese, usabile a 375 px e a 1280 px, nessun testo del server mostrato (solo codici).
- **REQ-024:** Il dettaglio di un'attività mostra i segmenti (nome, distanza, tempo, PR e KOM) e la fonte; la lista mostra la fonte.

### Trasversali

- **REQ-025:** Isolamento dei servizi: `ingestion` non legge lo schema di `identity` né di `activities` (nessun GRANT incrociato); gli scambi sono eventi o chiamate HTTP interne. Ogni migrazione (stato e coda in `ingestion`, aggiornamenti e segmenti in `activities`, eventuali colonne in `identity`) richiede l'approvazione dell'utente prima di essere scritta e applicata.
- **REQ-026:** Privacy dei log: mai token Strava, token di verifica, segreto del percorso del webhook, coordinate, frequenza cardiaca, nomi di attività o di file, valori di query; i client HTTP verso Strava e verso `identity` non registrano URL o intestazioni di autorizzazione; il rilevatore di perdite dei test copre i nuovi valori.
- **REQ-027:** Nessun segreto nel repository: ogni valore nuovo (token di verifica, segreto del percorso, credenziali del chiamante di servizio) sta in user-secrets o variabili d'ambiente.
- **REQ-028:** Il finto Strava dei test copre lista delle attività, dettaglio con segmenti, stream, rinnovo del token, risposta 429 e invio di eventi webhook; esistono test di integrazione con i servizi veri; le suite esistenti restano verdi e la CI è verde.
- **REQ-029:** Documentazione: ADR 0010 (sincronizzazione Strava), aggiornamento di `ARCHITECTURE/01…07`, `docs/getting-started.md` (tunnel, sottoscrizione, segreti), README dei servizi; l'esito della prova con Strava vera è annotato.

## Acceptance scenarios

### AC-001: Recupero storico al collegamento
- **Given** un utente che collega un finto Strava con 30 attività, 5 delle quali più vecchie di 12 mesi
- **When** il collegamento riesce
- **Then** compaiono le 25 attività degli ultimi 12 mesi, dalla più recente, con fonte `strava`, stream e segmenti; nessuna delle 5 vecchie; lo stato diventa «completata».

### AC-002: Nuova attività da webhook
- **Given** un utente con Strava collegato e la sottoscrizione attiva
- **When** Strava invia un evento `create` per una nuova attività
- **Then** il webhook risponde con successo entro 2 secondi e l'attività compare nella lista dell'utente con stream e segmenti.

### AC-003: Aggiornamento
- **Given** un'attività già importata
- **When** arriva un evento `update` (nome, sport, distanza e stream cambiati)
- **Then** l'attività è aggiornata senza doppioni e gli stream precedenti sono sostituiti; un messaggio più vecchio arrivato dopo non fa tornare indietro lo stato.

### AC-004: Cancellazione
- **Given** un'attività importata
- **When** arriva un evento `delete`, anche due volte, o prima che l'attività sia stata importata
- **Then** l'attività non è nell'archivio (con giri, stream e segmenti) e non ricompare; nessun errore.

### AC-005: Verifica della sottoscrizione
- **Given** il gateway raggiungibile senza sessione né intestazione anti-CSRF
- **When** Strava invia la richiesta di verifica con il token di verifica corretto
- **Then** la risposta contiene la sfida; con un token errato la richiesta è rifiutata; i POST degli eventi non sono bloccati dal controllo CSRF, mentre i POST su `/api/*` senza intestazione lo restano.

### AC-006: Difese del webhook
- **Given** il webhook pubblico
- **When** arrivano un evento con id di sottoscrizione errato, uno di un atleta non collegato, uno malformato, uno su un percorso senza il segreto, un corpo oltre il limite, o lo stesso evento due volte
- **Then** nessuno scrive attività né crea lavori (salvo un solo lavoro per l'evento duplicato valido) e ogni risposta è definita e priva di dettagli interni.

### AC-007: Rinnovo del token
- **Given** un utente il cui access token Strava è scaduto
- **When** due richieste concorrenti chiedono il token all'endpoint interno
- **Then** presso Strava avviene un solo rinnovo, i nuovi token sono salvati cifrati e le due risposte hanno un token valido; se Strava rifiuta il rinnovo, il collegamento passa a «da ricollegare» e la sincronizzazione si ferma.

### AC-008: Confine dell'endpoint interno
- **Given** l'endpoint interno dei token
- **When** lo si chiama dal browser attraverso il gateway, con un token utente, senza credenziali, o con un chiamante di servizio non autorizzato
- **Then** è irraggiungibile o rifiutato in ogni caso e nessun token compare nei log.

### AC-009: Limiti di richieste
- **Given** un finto Strava che risponde 429 dopo un certo numero di richieste durante il recupero storico
- **When** il limite è raggiunto
- **Then** il lavoro si sospende e riprende dopo il reset senza perdere né duplicare attività; un evento webhook ricevuto durante la pausa è elaborato con priorità.

### AC-010: Ripresa dopo il riavvio
- **Given** un recupero storico a metà
- **When** `ingestion` viene riavviato
- **Then** il lavoro riprende dal punto raggiunto e le attività non sono duplicate.

### AC-011: Revoca
- **Given** un utente con attività da Strava e da file
- **When** scollega Strava dal Profilo, oppure Strava notifica la revoca dell'autorizzazione
- **Then** le attività con fonte Strava (con stream, giri e segmenti) sono cancellate, quelle da file restano, i lavori in coda sono annullati e nulla viene più importato.

### AC-012: Segmenti
- **Given** un'attività importata con segmenti
- **When** l'utente apre il dettaglio
- **Then** vede i propri sforzi con nome, distanza, tempo e piazzamenti PR/KOM; nessuna classifica né dato di altri atleti è stato scaricato o conservato.

### AC-013: Stato e risincronizzazione
- **Given** un utente nel Profilo
- **When** la sincronizzazione è in corso, in pausa, in errore o completata, e preme «Sincronizza ora»
- **Then** vede lo stato corrispondente con il rimedio; la risincronizzazione non crea doppioni e non parte se già in corso.

### AC-014: Compatibilità del contratto
- **Given** i file FIT/GPX e i messaggi esistenti
- **When** vengono importati dopo la feature, insieme a messaggi di Strava
- **Then** funzionano come prima e nessun consumatore va in errore.

### AC-015: Privacy dei log
- **Given** tutti gli scenari di sincronizzazione eseguiti
- **When** si controllano i log dei servizi
- **Then** non contengono token Strava, token di verifica, segreto del percorso, coordinate, frequenze, nomi o email.

### AC-016: Isolamento
- **Given** i ruoli di database dei servizi
- **When** `ingestion` prova a leggere `identity` o `activities`
- **Then** l'accesso è negato; le migrazioni della feature sono solo quelle approvate.

### AC-017: Sviluppo locale
- **Given** la guida e lo script della sottoscrizione, e un tunnel verso il gateway
- **When** uno sviluppatore crea la sottoscrizione e compie un'attività di prova su Strava
- **Then** l'evento arriva, l'attività compare; la sottoscrizione si vede e si elimina con lo script.

### AC-018: Casi anomali di importazione
- **Given** attività Strava senza stream, di sport non previsto, con stream oltre il tetto di punti o con segmenti assenti
- **When** vengono importate
- **Then** nessun errore: riepilogo senza stream, sport `other`, stream ridotto con la regola documentata, nessun segmento.

### AC-019: Doppioni tra fonti
- **Given** lo stesso allenamento caricato da file e arrivato da Strava
- **When** l'utente apre la lista
- **Then** vede le due attività, ciascuna con la sua fonte; nessuna deduplicazione automatica.

### AC-020: Prova con Strava vera
- **Given** un'app Strava con segreti locali, un tunnel e la sottoscrizione attiva
- **When** l'utente collega Strava, e crea, modifica e cancella un'attività
- **Then** il recupero storico, il webhook, lo stato e i segmenti si comportano come da requisiti; il formato reale delle risposte e i valori dei limiti sono annotati.

## Constraints

- Scope Strava già concesso: `read` e `activity:read_all`; non si chiedono altri permessi.
- Il webhook di Strava richiede risposta entro 2 secondi e una sola sottoscrizione per applicazione (le prove in ambienti diversi non possono condividerla).
- L'origine pubblica del web resta `http://localhost:5173` (DEC-017 dell'ADR 0009); il tunnel punta al gateway (porta 5080), non a Vite.
- Tutte le rotte pubbliche esistenti restano sotto `/api` con CSRF; la rotta del webhook è l'unica eccezione motivata.
- `identity` non è esposto al di fuori del gateway; `ingestion` e `activities` validano i token utente come oggi.
- Migrazioni solo con approvazione esplicita (`migrations: approval`).
- Commit conventional in italiano, un commit per task, nessun push senza richiesta esplicita.

## Edge cases

- Rate limit di Strava raggiunto a metà del recupero o durante un rinnovo del token.
- Token revocato dall'app Strava mentre un lavoro è in corso; permesso `activity:read_all` tolto dall'utente (attività private non leggibili).
- Evento `update` o `delete` che arriva prima della `create`; stesso evento ripetuto; eventi per atleti ricollegati a un altro utente.
- Attività molto lunga o con stream sopra il tetto di 100.000 punti o i limiti di dimensione dell'evento.
- Attività inserita a mano, senza GPS; sport sconosciuto; segmenti rimossi o rinominati su Strava.
- Riavvio di `ingestion`, di `identity` o del gateway durante il recupero storico.
- Più utenti collegati insieme: la pausa per i limiti è condivisa (i limiti di Strava sono per applicazione).
- Utente che scollega e ricollega durante il recupero storico.

## Assumptions

- Limiti di Strava (circa 100 richieste ogni 15 minuti e 1000 al giorno per applicazione) e campi dei segmenti (`segment_efforts`, `pr_rank`, `kom_rank`) sono assunti dalla documentazione e vanno confermati con l'app vera (AC-020).
- Una app Strava non approvata è utilizzabile in pratica solo dal proprietario: la prova reale è con un solo atleta.
- Strava non firma i POST del webhook: la difesa è nel percorso, nei controlli e nel non fidarsi del corpo.
- Gli stream che Strava restituisce rispettano già le zone di privacy dell'atleta; si importa ciò che l'API restituisce.
- Il tipo di dato dello stream di Strava (`latlng`, `altitude`, `heartrate`, `watts`, `cadence`, `velocity_smooth`) copre le colonne del contratto.

## Open questions

Non bloccanti per i requisiti; da decidere in pianificazione e registrare in `decisions.md`:

- Meccanismo di autenticazione servizio-a-servizio verso `identity` (client OpenIddict `client_credentials` oppure altro) e come gestire il controllo di `sub` negli schemi esistenti.
- Percorso e forma della rotta pubblica del webhook (fuori da `/api` oppure eccezione nel middleware CSRF) e dove si inoltra.
- Come `ingestion` conosce l'atleta di ogni utente (evento `ConnectionLinked` esteso con `athleteId` oppure endpoint interno) e come si riallineano gli utenti già collegati.
- Evoluzione del contratto per segmenti, aggiornamenti e cancellazioni (REQ-018) e regola di riduzione degli stream oltre il tetto.
- Progettazione della coda di lavoro, dello stato di sincronizzazione e del limitatore di richieste in `ingestion`.
