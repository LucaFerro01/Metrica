# Requirements: Analisi: servizio analytics, zone, carico, riepiloghi, record, stime fisiologiche e confronto tra periodi

## Goal

L'atleta vede, in una pagina Analisi del web e nel dettaglio di ogni attività, zone, carico di allenamento (TSS e curva CTL/ATL/TSB), riepiloghi settimanali e mensili, record personali, stime di VO2max, FTP e TDEE e il confronto tra due periodi, calcolati dalle sue attività (da file e da Strava) e dal suo profilo fisiologico. Ogni numero è spiegabile: dice da dove viene, con quali dati e con quali limiti.

## Current state

- `analytics` esiste solo come README (nessun progetto .NET, nessuna migrazione, nessun evento in `contracts`); sono già predisposti il ruolo `analytics_svc`, lo schema `analytics` e il prefisso `analytics.>` nello stream `EVENTS`.
- `activities` salva e aggiorna le attività (stream a colonne, giri, segmenti, fonte) ma **non pubblica nessun evento**: `ActivityStored`, `ActivityUpdated`, `ActivityRemoved` di `activities` non esistono. Non ha una tabella outbox.
- `identity` non pubblica `UserDeleted` e non ha audience per `analytics`; il gateway non ha una rotta per `analytics`.
- Il web ha Profilo, elenco e dettaglio attività, caricamento file; non ha pagina Analisi né zone o carico.
- Non esiste un profilo fisiologico (FC, soglie, peso, età, sesso).

## Target state

- `activities` pubblica gli eventi sulle proprie attività (con le informazioni necessarie al calcolo) e permette di ripubblicare quelle già presenti.
- Un servizio `analytics` (schema `analytics`, ruolo `analytics_svc`) consuma quegli eventi, conserva il profilo fisiologico con storico e calcola, con funzioni pure e versionate, le metriche per attività, per atleta e per periodo; ricalcola in background quando cambiano soglie o versione degli algoritmi.
- API di `analytics` dietro al gateway, protette come le altre; pagina Analisi e dettaglio attività nel web.

## Actors

- **Atleta:** inserisce il profilo, conferma o rifiuta le stime, legge le analisi.
- **`activities`:** pubblica gli eventi sulle attività.
- **`analytics`:** conserva il profilo e calcola le metriche.
- **`identity`:** emette i token con l'audience di `analytics`.
- **Gateway:** unico punto pubblico.

## In scope

- Evento di `activities` per attività salvata, aggiornata e cancellata (comprese le cancellazioni dovute alla revoca di una fonte), con outbox, e ripubblicazione delle attività già presenti.
- Servizio `analytics`: consumatori idempotenti, profilo fisiologico con storico, zone, metriche per attività, carico giornaliero e CTL/ATL/TSB, riepiloghi settimanali e mensili, record personali, stime di VO2max, FTP e TDEE, confronto tra due periodi, ricalcolo in background, versione degli algoritmi.
- Stime proposte dal sistema (FTP, FC massima osservata) che l'atleta conferma o rifiuta.
- API, OpenAPI, audience e rotta del gateway.
- Web: pagina Analisi, zone e carico nel dettaglio attività, testi it/en.
- Test con dati di riferimento, integrazione con i servizi veri, documentazione e ADR (metodi e fonti delle formule).

## Out of scope

- Programmazione, template, calendario e abbinamento allenamenti (`training-plan`).
- Cancellazione dell'account (`UserDeleted` non esiste ancora): `analytics` non la gestisce in questa feature.
- Ritmo corretto per pendenza e SWOLF (richiede dati non presenti nel modello).
- Ruolo allenatore e dati di altri atleti; confronto con altri atleti.
- Notifiche, esportazioni, condivisione.
- Fusione di attività duplicate tra fonti: se due fonti hanno la stessa attività, `analytics` la conta due volte (la fonte è visibile).
- Fusi orari per atleta: il «giorno» è il giorno UTC.

## Functional and technical requirements

### Eventi e dati in ingresso

- **REQ-001:** `activities` pubblica un evento per ogni attività nuova, aggiornata o cancellata (`ActivityStored`, `ActivityUpdated`, `ActivityRemoved`), nella stessa transazione della modifica (outbox), con identificativo deterministico così che la ripubblicazione sia idempotente.
- **REQ-002:** L'evento di attività salvata/aggiornata porta, in unità SI e con istanti UTC, tutto ciò che serve al calcolo senza chiamare `activities`: identificativo dell'attività in `activities`, utente, fonte, sport, inizio, durate, distanza, dislivello, sintesi, giri e stream a colonne, nei limiti di dimensione già adottati per gli eventi (stream fino a 100.000 punti).
- **REQ-003:** La cancellazione di un'attività, anche per purga dovuta alla revoca di una fonte, produce gli eventi di cancellazione; dopo la revoca `analytics` non conta più le attività di quella fonte.
- **REQ-004:** Un'operazione di `activities` (interna, non pubblica) ripubblica le attività già salvate prima della feature, idempotente e ripetibile, così `analytics` ottiene lo storico.
- **REQ-005:** `analytics` consuma gli eventi con consumatori durevoli, inbox e DLQ, in modo idempotente e commutativo: eventi duplicati, in ritardo o fuori ordine non cambiano il risultato (vale la versione più recente dell'attività; una cancellazione non viene annullata da un evento più vecchio).

### Profilo fisiologico

- **REQ-006:** L'atleta ha un profilo con storico: ogni valore (FC massima, FC a riposo, FTP, soglia di ritmo in corsa, CSS in nuoto, peso, altezza, data di nascita, sesso) vale da una data; si legge il valore in vigore a una data qualsiasi.
- **REQ-007:** L'atleta inserisce, corregge e cancella i valori del profilo con validazione dei limiti fisiologicamente plausibili e dei formati; ogni modifica che cambia le soglie avvia il ricalcolo del periodo interessato (REQ-021).
- **REQ-008:** Il sistema propone stime per le soglie (almeno FTP dal miglior sforzo e FC massima osservata) con la spiegazione e la confidenza; la stima diventa soglia solo se l'atleta la conferma, e un rifiuto non si ripropone per gli stessi dati.
- **REQ-009:** I dati del profilo (peso, altezza, età, sesso, frequenze) sono dati sulla salute: non compaiono in log, tracce, messaggi di errore né negli eventi che escono da `analytics`.

### Zone e metriche per attività

- **REQ-010:** Per ogni attività con i dati necessari si calcola il tempo nelle zone di frequenza cardiaca, potenza e ritmo, con zone derivate dalle soglie in vigore alla data dell'attività; l'atleta può sostituire i limiti delle zone per ciascuna grandezza.
- **REQ-011:** Per ogni attività si calcola il carico di allenamento (TSS): in bici con potenza da FTP, potenza normalizzata e fattore di intensità; in corsa da ritmo e soglia di ritmo; in nuoto da ritmo e CSS; quando manca la grandezza primaria si usa la frequenza cardiaca (carico da FC) se il profilo ha FC massima e a riposo; il metodo usato è dichiarato nel risultato.
- **REQ-012:** Si calcolano potenza normalizzata e IF (bici con potenza) e ritmo per 100 m (nuoto).
- **REQ-013:** Quando mancano i dati per una metrica (stream assente, soglia mancante, sport non coperto) la metrica si **omette** e il risultato dice quale dato manca; non si stima in silenzio. Dati anomali (salti, valori fuori scala, pause) sono trattati con regole documentate, e l'anomalia è indicata.
- **REQ-014:** I record personali (curve di miglior sforzo) si calcolano per la corsa su 1 km, 5 km, 10 km, mezza e maratona; per la bici sulla potenza media migliore a 5 s, 1, 5, 20 e 60 minuti; per il nuoto su 100 m, 400 m e 1500 m. Ogni record indica l'attività da cui viene e si aggiorna se l'attività cambia o viene cancellata.

### Metriche per atleta e per periodo

- **REQ-015:** Il carico giornaliero è la somma dei TSS delle attività del giorno UTC; CTL, ATL e TSB si ottengono con medie mobili esponenziali (costanti predefinite 42 e 7 giorni, configurabili dall'atleta) per ogni giorno del periodo richiesto, anche senza attività.
- **REQ-016:** I riepiloghi settimanali (lunedì-domenica UTC) e mensili riportano volume, tempo in movimento, dislivello e carico, totali e per sport.
- **REQ-017:** Il confronto tra periodi accetta due intervalli di date scelti dall'atleta e restituisce, per ciascuna grandezza dei riepiloghi (anche per sport), i valori dei due periodi, la differenza assoluta e quella percentuale (assente se il valore di partenza è zero).
- **REQ-018:** La stima di VO2max (andamento nel tempo), la stima di FTP (dal miglior sforzo di durata adeguata con fattore di correzione) e il TDEE giornaliero (metabolismo basale più energia delle attività) usano metodi scelti e documentati in un ADR con le fonti; ogni stima porta metodo, dati usati, confidenza e limiti, ed è indicativa (non è consiglio medico né un test di laboratorio).
- **REQ-019:** Ogni risultato calcolato porta la versione dell'algoritmo con cui è stato prodotto; le formule sono funzioni pure, senza accesso a database, con test su dati di riferimento verificati a mano.

### Ricalcolo

- **REQ-020:** Una nuova attività, un aggiornamento o una cancellazione aggiornano le metriche dell'attività e il carico (e quindi CTL/ATL/TSB) di quel giorno e dei seguenti.
- **REQ-021:** Il cambio di una soglia o delle zone ricalcola lo storico interessato in background, in modo idempotente e interrompibile, senza bloccare le letture; lo stato del ricalcolo è leggibile e, durante il ricalcolo, le risposte indicano che i dati sono in aggiornamento.
- **REQ-022:** Un aumento della versione dell'algoritmo permette di rieseguire il calcolo di tutte le attività con la stessa procedura di ricalcolo.

### API, sicurezza e isolamento

- **REQ-023:** `analytics` espone API HTTP (versioni, OpenAPI incluso) per profilo e stime, zone e metriche di un'attività, carico e CTL/ATL/TSB per intervallo, riepiloghi, record, stime e confronto, tutte limitate ai dati dell'utente del token.
- **REQ-024:** Le API di `analytics` richiedono un token d'accesso con audience `metrica-analytics` (nuova, emessa da `identity`), sono raggiunte attraverso il gateway con la stessa protezione CSRF e sessione delle altre; un token con un'altra audience o di un altro utente non vede né modifica nulla.
- **REQ-025:** Lo schema `analytics` è accessibile solo al ruolo `analytics_svc`, che non legge né scrive gli schemi degli altri servizi (e viceversa); le migrazioni sono quelle dichiarate nel piano e approvate.
- **REQ-026:** I log, le tracce e i messaggi di errore di `analytics` e dei nuovi percorsi di `activities` non contengono dati del profilo, valori di frequenza o potenza, né identificativi che identifichino persone (controllo dello strumento di rilevamento delle perdite esteso).

### Web

- **REQ-027:** La pagina Analisi del web mostra: profilo e soglie (con storico e stime da confermare), curva CTL/ATL/TSB per un intervallo scelto, riepiloghi settimanali e mensili, record personali, stime di VO2max/FTP/TDEE e confronto tra due periodi; ogni numero ha una spiegazione consultabile (metodo, dati usati, limiti) e le stime riportano l'avvertenza di indicatività.
- **REQ-028:** Il dettaglio di un'attività mostra il tempo nelle zone e il carico, oppure dice quali dati mancano; con il ricalcolo in corso lo dice.
- **REQ-029:** La pagina e il dettaglio gestiscono stati di caricamento, vuoto, errore e «dati in aggiornamento», con testi in italiano e inglese tratti da codici (mai testo del server), accessibili da tastiera e senza scorrimento orizzontale a 375 e 1280 px.

### Qualità e documentazione

- **REQ-030:** Test: funzioni pure su dati di riferimento, consumatori e API di `analytics`, `activities` (outbox e ripubblicazione), integrazione con i servizi veri, Vitest e Playwright del web; le suite esistenti restano verdi.
- **REQ-031:** ADR (metodi e fonti di TSS, CTL/ATL/TSB, VO2max, FTP, TDEE, zone e record), aggiornamento di `ARCHITECTURE/` (01, 02, 03, 06, 08), dei README e di `docs/getting-started.md`.

## Acceptance scenarios

### AC-001: Una nuova attività raggiunge `analytics`
- **Given** un utente con profilo (FTP, FC massima e a riposo) e nessuna attività
- **When** si importa una pedalata con potenza e frequenza
- **Then** `activities` pubblica `ActivityStored`, `analytics` calcola zone, TSS, NP e IF di quell'attività e il carico di quel giorno, e l'API le restituisce

### AC-002: Eventi duplicati, in ritardo o fuori ordine
- **Given** un'attività già elaborata
- **When** arriva due volte lo stesso evento, poi un evento di aggiornamento più vecchio, poi uno di cancellazione seguito da uno di salvataggio più vecchio
- **Then** il risultato finale è identico a quello dell'ordine corretto e l'attività cancellata non ricompare

### AC-003: Aggiornamento e cancellazione ricalcolano il carico
- **Given** tre attività in tre giorni consecutivi e la curva CTL/ATL/TSB calcolata
- **When** la seconda viene aggiornata (dati diversi) e poi cancellata
- **Then** le metriche di quel giorno e di quelli seguenti sono quelle attese, uguali a un calcolo da zero con le sole attività rimaste

### AC-004: Revoca di una fonte
- **Given** attività da file e da Strava e il carico calcolato
- **When** si scollega Strava
- **Then** le attività Strava escono dal carico, dai riepiloghi e dai record, e quelle da file restano

### AC-005: Storico delle attività già presenti
- **Given** attività salvate in `activities` prima della feature
- **When** si esegue l'operazione di ripubblicazione (anche due volte)
- **Then** `analytics` le conosce tutte, una sola volta ciascuna, con le metriche calcolate

### AC-006: Profilo con storico
- **Given** una FC massima di 190 valida dal 1° gennaio e di 186 dal 1° luglio
- **When** si leggono le zone di un'attività di marzo e una di agosto
- **Then** quella di marzo usa 190 e quella di agosto 186

### AC-007: Validazione del profilo
- **Given** il profilo
- **When** si inserisce FTP negativa, FC a riposo superiore alla massima, un peso o un'altezza assurdi o una data nel formato errato
- **Then** il valore è rifiutato con un errore per campo (codice, non testo libero) e il profilo non cambia

### AC-008: Stime proposte e confermate
- **Given** un utente con pedalate che contengono un buon sforzo di 20 minuti
- **When** apre il profilo
- **Then** vede una stima di FTP con spiegazione e confidenza, che non cambia la soglia finché non la conferma; se la rifiuta non viene riproposta per gli stessi dati

### AC-009: Zone configurabili
- **Given** un'attività con frequenza cardiaca e zone predefinite dalle soglie
- **When** l'atleta modifica i limiti delle zone di FC
- **Then** il tempo nelle zone di quell'attività e delle altre si ricalcola con i nuovi limiti e il ricalcolo termina

### AC-010: Carico per sport e metodo dichiarato
- **Given** una corsa con ritmo e soglia di ritmo, una pedalata con potenza e un nuoto con CSS
- **When** si leggono le metriche
- **Then** ciascuno ha il TSS atteso (dati di riferimento) e dichiara il metodo (potenza, ritmo); una corsa senza soglia ma con FC massima e a riposo usa il carico da FC e lo dichiara

### AC-011: Dati mancanti omessi con motivo
- **Given** un'attività senza stream, una senza potenza in bici e un utente senza soglie
- **When** si leggono le metriche
- **Then** le metriche impossibili sono assenti con il motivo (`missing-stream`, `missing-threshold`, simili) e nessuna è stimata in silenzio

### AC-012: Dati anomali
- **Given** una pedalata con picchi di potenza impossibili e una corsa con un salto di quota
- **When** si calcolano le metriche
- **Then** le anomalie sono trattate con la regola documentata, i valori non ne sono distorti e l'anomalia è indicata

### AC-013: Record personali
- **Given** più corse, pedalate e nuotate
- **When** si leggono i record
- **Then** ogni distanza o durata riporta il miglior valore e l'attività da cui viene; se quell'attività è aggiornata o cancellata il record si ricalcola

### AC-014: CTL/ATL/TSB
- **Given** un carico giornaliero noto su 60 giorni, con giorni senza attività
- **When** si legge la curva con le costanti predefinite e poi con 28 e 5 giorni
- **Then** i valori coincidono con quelli di riferimento calcolati a mano, per ogni giorno, e cambiando le costanti la curva cambia

### AC-015: Riepiloghi
- **Given** attività di più sport a cavallo di una settimana e di un mese
- **When** si leggono i riepiloghi settimanali e mensili
- **Then** volume, tempo in movimento, dislivello e carico, totali e per sport, sono quelli attesi (lunedì-domenica e mese di calendario UTC)

### AC-016: Confronto tra periodi
- **Given** due intervalli scelti dall'atleta
- **When** chiede il confronto
- **Then** per ogni grandezza ottiene i due valori, la differenza assoluta e quella percentuale (assente quando il primo valore è zero), anche per sport

### AC-017: Stime di VO2max, FTP e TDEE
- **Given** un profilo completo e un mese di attività con dati sufficienti
- **When** si leggono le stime
- **Then** ogni stima ha valore, metodo, dati usati, confidenza e limiti, con l'avvertenza di indicatività; con dati insufficienti la stima è assente e dice perché

### AC-018: Ricalcolo allo spostarsi di una soglia
- **Given** uno storico di 200 attività
- **When** l'atleta cambia l'FTP valida da una data
- **Then** il ricalcolo parte in background, le letture restano rapide e indicano «in aggiornamento», lo stato del ricalcolo è leggibile, e al termine i risultati coincidono con un calcolo da zero; interrompendolo e riavviandolo si ottiene lo stesso risultato

### AC-019: Versione dell'algoritmo
- **Given** risultati calcolati con la versione 1
- **When** si incrementa la versione e si avvia il ricalcolo
- **Then** tutti i risultati portano la versione 2 e nessuno è perso o duplicato

### AC-020: API e isolamento
- **Given** due utenti con dati diversi
- **When** ciascuno chiama le API con il proprio token, e poi con un token di un altro utente, con un'altra audience e senza token
- **Then** ognuno vede solo i propri dati; gli altri casi sono rifiutati con 401/403/404 senza dettagli; una richiesta di modifica senza l'intestazione anti-CSRF dal browser è rifiutata

### AC-021: Ruoli del database e migrazioni
- **Given** i ruoli reali dei servizi
- **When** `analytics_svc` prova a leggere o scrivere gli schemi `identity`, `activities` e `ingestion`, e gli altri ruoli lo schema `analytics`
- **Then** ogni accesso è negato; le migrazioni nuove sono esattamente quelle approvate

### AC-022: Privacy dei log
- **Given** gli scenari di integrazione con profilo (peso, altezza, età, sesso, frequenze) e attività
- **When** si controllano i log e le tracce di `analytics`, `activities` e gateway
- **Then** non compaiono valori del profilo, frequenze o potenze, né identificativi di persone

### AC-023: Pagina Analisi
- **Given** un utente con profilo e attività
- **When** apre la pagina Analisi
- **Then** vede profilo e stime da confermare, curva CTL/ATL/TSB per l'intervallo scelto, riepiloghi, record, stime e confronto tra due periodi, con la spiegazione di ogni numero e l'avvertenza di indicatività

### AC-024: Dettaglio attività
- **Given** un'attività con dati sufficienti e una senza stream
- **When** si aprono i rispettivi dettagli
- **Then** la prima mostra tempo nelle zone e carico; la seconda dice che i dati mancano; con il ricalcolo in corso il dettaglio lo dice

### AC-025: Stati, lingue e responsive
- **Given** la pagina Analisi e il dettaglio
- **When** l'API è lenta, vuota, in errore o in aggiornamento, in italiano e in inglese, a 375 e 1280 px
- **Then** ogni stato ha un testo da codice (non dal server), si usa da tastiera e `scrollWidth <= innerWidth`

## Constraints

- Una migrazione per il servizio `analytics` (schema iniziale) e almeno una per `activities` (outbox): ciascuna con l'elenco delle operazioni dichiarato nel piano, approvata prima di essere applicata, con `Down`.
- Ogni evento nuovo ha contratto versionato in `Metrica.Contracts`, nomi e subject in `EventNames`, identificativi deterministici (`EnvelopeIds`) e rispetta i limiti di dimensione già in uso.
- Le formule sono funzioni pure testate con dati di riferimento; i metodi e le fonti sono scritti nell'ADR e nel codice.
- Nessun segreto o dato del profilo nei log; la configurazione sensibile solo da user-secrets o variabili d'ambiente.
- Unità SI e istanti UTC ovunque; il giorno è il giorno UTC.
- Convenzioni del repository: .NET 10, un solo `dotnet` alla volta nei test, `-warnaserror`, test di integrazione con servizi veri, web con lint, Vitest e Playwright, testi it/en.

## Edge cases

- Attività senza stream o con stream parziale (colonne mancanti, valori nulli).
- Attività molto lunghe (100.000 punti) e giorni con più attività.
- Utente senza alcuna soglia o con soglie inserite dopo le attività (ricalcolo retroattivo).
- Più attività nello stesso istante o duplicate tra fonti (contate due volte, dichiarato).
- Valori a zero o negativi (dislivello, potenza), pause lunghe, ripartenze.
- Intervalli di date invertiti, nel futuro o troppo ampi (limite documentato).
- Divisione per zero nei confronti percentuali.
- Ripubblicazione concorrente a nuovi eventi.
- Cambio di soglia durante un ricalcolo in corso.

## Assumptions

- Le formule tipiche (TSS/IF/NP di potenza, rTSS, sTSS, carico da FC, medie esponenziali 42/7) sono quelle standard della letteratura sportiva; i dettagli esatti e le fonti si fissano nel piano e nell'ADR con i primi test.
- Per la stima di VO2max, FTP e TDEE si sceglie un metodo per ciascuna e lo si documenta; non si confrontano più metodi.
- Il numero massimo di attività per utente è dell'ordine delle migliaia; non si prevedono pre-aggregazioni oltre quelle necessarie ai tempi di risposta.
- `activities` è l'unica fonte di attività per `analytics`; `ingestion` non è consumata direttamente.
- L'audience `metrica-analytics` e il suo client si registrano in `identity` come per `metrica-activities`.
- La cancellazione dell'account non è gestita (manca `UserDeleted`): i dati di `analytics` di un utente restano finché non esiste quell'evento.

## Open questions

Nessuna bloccante.
