---
schema_version: 1
updated_at: 2026-12-07
---

# Technical Decisions: Analisi: servizio analytics, zone, carico, riepiloghi, record, stime fisiologiche e confronto tra periodi

### DEC-001: `activities` pubblica gli eventi e `analytics` consuma solo quelli
**Decision:** `ActivityDeleted(Source, ExternalId)` esiste già in `Metrica.Contracts` ed è l'evento di `ingestion`: l'evento nuovo di `activities` si chiama `ActivityRemoved` (subject `activities.activity.deleted`, costanti `EventNames.ActivityRemoved` e `ActivityRemovedSubject`, `Type` della busta `ActivityRemoved`). `activities` pubblica `ActivityStored`, `ActivityUpdated` e `ActivityRemoved` tramite outbox nella stessa transazione della modifica; `analytics` non ascolta gli eventi di `ingestion` e non chiama `activities`.
**Rationale:** `activities` ha già deduplica, versioni, lapidi e purga per fonte: `analytics` vede solo attività accettate e non duplica quella logica.
**Alternatives considered:** consumare gli eventi di `ingestion` (rifà dedup, versioni e revoca, rischio di divergenza); eventi leggeri più lettura via API (accoppia i servizi a runtime e aggiunge un canale interno).
**Consequences:** `activities` guadagna outbox, relay e una migrazione; i contratti nuovi sono versionati in `Metrica.Contracts`.

### DEC-002: Un solo payload per salvataggio e aggiornamento, subject e ordine per istante dell'evento
**Decision:** `ActivityStored` e `ActivityUpdated` portano lo stesso payload `ActivitySnapshot` (id di `activities`, fonte, id esterno, sport, inizio, durate, distanza, dislivello, sintesi, giri, stream a colonne, versione della fonte); `ActivityRemoved` porta id, fonte e id esterno. Subject `activities.activity.stored|updated|deleted`. `analytics` ordina gli eventi per `OccurredAt` della busta (orologio di `activities`, serializzato per utente e fonte dal lock esistente e reso strettamente crescente per `(utente, fonte)` da una tabella `event_clock` in `activities`: `max(orologio, ultimo + 1 µs)`, per tutti i tipi di evento e la ripubblicazione): applica un evento solo se è strettamente più recente dell'ultimo applicato per la chiave `(user_id, source, external_id)`, a parità vince la cancellazione.
**Rationale:** il payload identico semplifica il consumatore; l'istante dell'evento è totalmente ordinato per chiave, valido anche per i file che non hanno versione di fonte.
**Alternatives considered:** ordinare per `SourceUpdatedAt` (assente nei file); sequence number per attività (richiede stato in più in `activities`).
**Consequences:** `analytics` conserva per chiave l'ultimo `OccurredAt` e le lapidi con il loro istante; la chiave stabile è `(user_id, source, external_id)`, l'id di `activities` serve solo ai collegamenti e si aggiorna se cambia.

### DEC-003: Identificativi di busta distinti per gli eventi di `activities`
**Decision:** `EnvelopeIds` ha tipi nuovi `ForActivityStored`, `ForActivityUpdated`, `ForActivityRemoved` e `ForActivityRepublished` (con un numero di giro), che non riusano mai i `kind` degli eventi di `ingestion`.
**Rationale:** lo stream `EVENTS` deduplica per `Nats-Msg-Id` con finestra di un'ora su tutti i subject: ids uguali a quelli di `ingestion` farebbero scartare gli eventi in silenzio.
**Alternatives considered:** riusare `ForActivity`/`ForDeletion` (collisione).
**Consequences:** test dei contratti con ids diversi tra eventi di `ingestion` e di `activities` per la stessa attività.

### DEC-004: Cancellazione per purga produce un `ActivityRemoved` per attività
**Decision:** nei punti di cancellazione di `activities` (`ActivityDeletedHandler`, purga di `ActivitySourceRevokedHandler`) si legge anche `ExternalId` prima di cancellare e si aggiunge un `ActivityRemoved` per ogni attività cancellata, nella stessa transazione.
**Rationale:** `analytics` deve smettere di contare le attività di una fonte revocata senza logica di fonte propria.
**Alternatives considered:** un evento unico «fonte revocata» consumato da `analytics` con la sua purga (duplica la regola `source_updated_at <= revoked_at`).
**Consequences:** una purga grande produce molte righe outbox piccole nella stessa transazione.

### DEC-005: Ripubblicazione dello storico con un lavoro in `activities`
**Decision:** un servizio in background di `activities`, acceso da `Republish:Enabled`, scorre le attività a lotti per `(user_id, id)` con un cursore persistito in `republish_state` e pubblica per ciascuna un `ActivityStored` con id `ForActivityRepublished(…, round)`, `OccurredAt` = `max(orologio di activities, CreatedAt, SourceUpdatedAt, ultimo di event_clock + 1 µs)` sotto il lock per `(utente, fonte)`, saltando le attività nel frattempo cancellate; si ferma da solo a fine scorrimento; un nuovo `Republish:Round` ricomincia.
**Rationale:** non aggiunge un canale HTTP interno, è ripetibile (nuovo giro), idempotente e interrompibile.
**Alternatives considered:** endpoint interno con token di servizio (nuovo canale e superficie); comando una tantum fuori dal servizio (nessun cursore, difficile da testare).
**Consequences:** una tabella di stato in `activities`; l'evento con stream può pesare fino a 8 MiB per riga outbox, quindi il lotto è piccolo e configurabile; resta il limite noto di nessuna retention dell'outbox.

### DEC-006: Codice condiviso spostato in `Metrica.Messaging`
**Decision:** `AddIfAbsentAsync` diventa un'estensione generica di `IOutbox` su `DbContext` + `IOutboxDbContext` in `Metrica.Messaging`, e le opzioni dei consumatori (`ConsumerSettings`) diventano un tipo pubblico condiviso usato da `activities`, `ingestion` e `analytics`.
**Rationale:** un terzo servizio creerebbe la terza copia di codice già duplicato.
**Alternatives considered:** copiare di nuovo (debito); lasciare `ingestion` com'è e usare solo il nuovo tipo in `activities` e `analytics` (due versioni).
**Consequences:** refactor con comportamento invariato in `ingestion` e `activities`, verificato dai test esistenti.

### DEC-007: `analytics` conserva una copia compatta dello stream
**Decision:** `analytics` salva per attività una riga con le colonne dello stream come array PostgreSQL `double precision[]` (tempo, FC, potenza, velocità, latitudine, longitudine, quota) più i dati di sintesi e i giri; le metriche si ricalcolano in locale da quei dati.
**Rationale:** zone, carico e record dipendono da soglie e versione degli algoritmi: il ricalcolo (REQ-021/022) non deve rileggere `activities`.
**Alternatives considered:** solo istogrammi e statistiche (una formula nuova richiede la ripubblicazione); rilettura via API (accoppiamento e lentezza).
**Consequences:** i dati dello stream esistono in due servizi; nessuna ipertabella, array compressi da TOAST; la distanza cumulativa si ricostruisce nel calcolo (DEC-009).

### DEC-008: Formule in una libreria pura separata
**Decision:** le formule vivono nel progetto `Metrica.Analytics.Formulas` (solo BCL, nessun riferimento a EF, ASP.NET, NATS o Contracts) con test su dati di riferimento verificati a mano; il servizio `Metrica.Analytics` le compone.
**Rationale:** la purezza (REQ-019) è garantita dai riferimenti del progetto e non da una convenzione.
**Alternatives considered:** cartella interna al servizio (purezza non verificabile dal compilatore).
**Consequences:** un progetto e un progetto di test in più in `Metrica.slnx`; il servizio mappa i propri tipi sugli input delle funzioni.

### DEC-009: Distanza ricostruita nel calcolo, record solo con i dati necessari
**Decision:** per i record su distanza e per il ritmo, la distanza cumulativa si ricostruisce con haversine dalla posizione, altrimenti integrando la velocità, altrimenti la metrica è omessa con il motivo; per i giri e la distanza totale si usano i valori dell'attività.
**Rationale:** lo stream non ha la distanza cumulativa e modificarlo coinvolge `ingestion` e i contratti esistenti.
**Alternatives considered:** aggiungere la colonna di distanza ai contratti (modifica fuori scope a tre servizi).
**Consequences:** i record di corsa e nuoto dipendono da posizione o velocità; documentato nell'ADR.

### DEC-010: Modello di calcolo, versioni e ricalcolo
**Decision:** per attività si salvano i risultati (tempo nelle zone, carico, NP, IF, ritmo per 100 m, record, motivo delle omissioni) con `algorithm_version`; carico giornaliero, CTL/ATL/TSB, riepiloghi e confronto si calcolano in lettura con funzioni pure da quei risultati; un lavoro in background su tabella (`recompute_jobs`) ricalcola per utente e intervallo, a lotti con cursore, idempotente e interrompibile, avviato da un cambio di soglie o di zone, dallo stato di versione dell'algoritmo (non da altro); il calcolo di un evento di attività è sempre eseguito subito nel consumatore, senza flag di rinvio; le costanti di carico (CTL/ATL) non richiedono ricalcolo perché la curva si calcola in lettura; le letture indicano «in aggiornamento» finché esistono lavori aperti dell'utente.
**Rationale:** niente tabelle materializzate da tenere coerenti; i dati per giorno sono pochi e le aggregazioni sono SQL su indici per utente e data.
**Alternatives considered:** tabella `daily_load` e curve materializzate (coerenza da mantenere a ogni evento e a ogni ricalcolo).
**Consequences:** la lettura della curva su molti anni costa di più; un limite di intervallo (REQ edge case) lo contiene; se serve si materializza in una feature successiva.

### DEC-011: Metodi di stima
**Decision:** FTP = 95% della migliore potenza media su 20 minuti negli ultimi 90 giorni; VO2max in corsa dall'equazione ACSM del ritmo su tratti costanti scalata per la percentuale della FC di riserva, in bici dall'equazione ACSM sul miglior sforzo di 5 minuti con il peso; TDEE = metabolismo basale di Mifflin-St Jeor (altezza, peso, età, sesso) più l'energia netta delle attività (potenza in bici, ritmo in corsa, altrimenti equazione di Keytel dalla FC). Il profilo comprende l'altezza. Ogni stima porta metodo, dati usati, confidenza e limiti; le fonti si scrivono nell'ADR.
**Rationale:** metodi pubblicati e spiegabili, per sport; il rapporto FC massima/FC a riposo darebbe un VO2max troppo grossolano.
**Alternatives considered:** metodi solo da FC (semplici, ma VO2max impreciso e senza ritmo né potenza).
**Consequences:** più formule da testare con casi noti; le stime sono indicative e il web lo dice.

### DEC-012: Hosting, porta, audience e rotta
**Decision:** `analytics` ascolta su `127.0.0.1:5084`; nuova audience `metrica-analytics` e scope `analytics` in `identity`; rotta gateway `/api/analytics/{**remainder}` con policy `session` e `PathRemovePrefix "/api/analytics"` e cluster `analytics`; le API del servizio sono servite senza prefisso (`/profile`, `/activities/{id}/metrics`, `/load`, …). Le sessioni BFF già aperte non hanno il nuovo scope: serve un nuovo accesso.
**Rationale:** stessa forma dei servizi esistenti; il prefisso rimosso (come `ingestion`) tiene pulito l'OpenAPI.
**Alternatives considered:** montare sotto `/api` come `activities` (percorsi del servizio con prefisso comune, più rischio di collisioni).
**Consequences:** si aggiornano i test di gateway e identity che fissano scope, rotte e cluster; il README dice di rifare l'accesso.

### DEC-013: Web: libreria di grafici e composizione nel dettaglio
**Decision:** si adotta Recharts per le viste a grafico; la feature `analytics` del web espone componenti che la composizione in `app` passa come prop al dettaglio attività (nessun import tra feature).
**Rationale:** Recharts copre linee, barre e aree con tooltip e legenda e si testa in jsdom; la regola di lint vieta gli import tra feature.
**Alternatives considered:** visx (più codice nostro); SVG a mano (assi, tooltip e accessibilità da costruire).
**Consequences:** una dipendenza nuova (~100 kB gzip); `ActivityDetailPage` accetta una sezione opzionale; la scelta chiude la voce aperta in `ARCHITECTURE/README.md`.

### DEC-014: `UserDeleted` e pulizia delle righe pubblicate fuori scope
**Decision:** `analytics` non gestisce `UserDeleted` (non esiste) e nessuna retention dell'outbox o dell'inbox viene aggiunta; i due limiti sono dichiarati nell'ADR e nei README.
**Rationale:** richiedono un evento di `identity` e una politica comune ai servizi, non decisi qui.
**Alternatives considered:** pulizia solo in `analytics` (incoerente con gli altri servizi).
**Consequences:** i dati sulla salute del profilo non hanno un canale di cancellazione finché non esiste `UserDeleted`; è un residuo dichiarato.

### DEC-015: Vigenza dei valori del profilo
**Decision:** il valore di un tipo (`hr_max`, `ftp`, …) in vigore a una data D è l'ultimo con `valid_from <= D`; prima del primo valore di quel tipo vale il primo valore (si applica anche all'indietro); un tipo senza alcun valore dà `missing-threshold`. Il ricalcolo creato da una modifica copre da `valid_from` del valore modificato (da sempre se è il primo del tipo) fino al `valid_from` del valore successivo escluso (o senza fine); una cancellazione copre l'intervallo che quel valore copriva.
**Rationale:** un profilo appena compilato rende subito utili le attività già presenti; le modifiche successive restano datate.
**Alternatives considered:** nessuna applicazione retroattiva (con uno storico esistente quasi tutte le metriche resterebbero omesse finché l'utente non sceglie una data lontana).
**Consequences:** il web propone come data predefinita oggi e spiega il comportamento; un test copre prima del primo valore, tra due valori e dopo l'ultimo.

### DEC-016: Input delle stime salvati per attività e proposte generate dopo il calcolo
**Decision:** per attività si salvano anche i campioni per le stime (`vo2max_sample` con metodo, `energy_kj` netta con metodo) calcolati con le funzioni pure; il VO2max nel tempo è la serie di questi campioni, il TDEE di un giorno è il metabolismo basale in vigore più la somma di `energy_kj` del giorno, la FTP stimata viene dai record di potenza a 20 minuti. Le proposte di soglia (FTP, FC massima osservata) si generano dopo il calcolo di ogni attività e si salvano con upsert per `(user_id, kind, basis_hash)`: un rifiuto resta rifiutato, dati nuovi producono una proposta nuova e le proposte in attesa dello stesso tipo diventano `superseded`.
**Rationale:** il VO2max da stream non si può calcolare in lettura senza rileggere gli array; i campioni per attività rendono la lettura leggera e il ricalcolo coerente.
**Alternatives considered:** calcolare le stime in lettura dagli array dello stream (costo alto a ogni richiesta).
**Consequences:** `activity_metrics` ha colonne per i campioni; T12 dipende da T11; lo stato delle proposte è `pending|confirmed|rejected|superseded`.

### DEC-017: Regola di avvio della curva CTL/ATL
**Decision:** CTL e ATL si calcolano con media mobile esponenziale a partire dal primo giorno con almeno un'attività dell'utente (valore iniziale 0 il giorno prima) fino a `to`, e si restituisce solo `[from, to]`: la stessa data dà quindi lo stesso valore per qualsiasi `from`. I giorni senza attività contano con TSS 0. Se `from` precede il primo giorno, i giorni precedenti valgono 0.
**Rationale:** risultato deterministico e indipendente dall'intervallo richiesto; costo accettabile perché si somma una riga per giorno da `activity_metrics`.
**Alternatives considered:** partire da 0 a `from` (valori diversi per intervalli diversi della stessa data).
**Consequences:** DEC-010 vale per il costo (somma per giorno da indice `(user_id, day)`); il test di T10 verifica l'indipendenza da `from`.
