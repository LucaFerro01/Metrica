# ADR 0011 · Analisi e metriche: servizio `analytics`, eventi di `activities`, formule e ricalcolo

- **Stato:** Accettata
- **Data:** 2026-12-11

## Contesto

Dopo [ADR 0010](0010-sincronizzazione-strava.md) il sistema sapeva importare e archiviare attività da file e da Strava, ma non ne ricavava nulla: `analytics` esisteva solo come cartella con un README (erano predisposti il ruolo `analytics_svc`, lo schema `analytics` e il prefisso `analytics.>` nello stream `EVENTS`), `activities` non pubblicava eventi e non aveva una tabella `outbox`, non esisteva un profilo fisiologico, `identity` non aveva l'audience per `analytics`, il gateway nessuna rotta e il web nessuna pagina di analisi. Serviva che l'atleta vedesse, in una pagina Analisi e nel dettaglio di ogni attività, zone, carico (TSS, curva CTL/ATL/TSB), riepiloghi settimanali e mensili, record personali, stime di VO2max, FTP e TDEE e il confronto tra due periodi, ciascun numero con la spiegazione di dove viene, con quali dati e con quali limiti.

Le decisioni tecniche sono state prese durante la pianificazione della feature `analytics` e sono registrate come DEC-001…DEC-017 in `agents/pflow/features/analytics/decisions.md` (confermate dall'utente il 2026-12-07 e riviste da un revisore indipendente in quattro giri). Questo ADR le riassume in forma di decisione, riporta i metodi e le fonti delle formule (`src/services/analytics/src/Metrica.Analytics.Formulas/FORMULAS.md`) e dice che cosa è emerso dal codice (registro in `context.md`, T01…T19) e che cosa resta aperto. I numeri `DEC-nnn`, `REQ-nnn`, `AC-nnn` e `Tnn` si riferiscono a quella feature (vedi la nota sui prefissi in [`ARCHITECTURE/README.md`](../README.md)).

## Decisione

`activities` pubblica gli eventi sulle proprie attività con un outbox transazionale; un nuovo servizio `analytics` li consuma in modo idempotente e commutativo, conserva una copia compatta delle attività e il profilo fisiologico dell'atleta, calcola le metriche con una libreria di funzioni pure e versionate (`Metrica.Analytics.Formulas`), ricalcola in background quando cambiano soglie, zone o versione dell'algoritmo, e le espone con API HTTP dietro il gateway. Il web mostra la pagina Analisi e, nel dettaglio di un'attività, zone e carico.

### Riepilogo delle decisioni

| DEC | Sintesi |
|---|---|
| 001 | `activities` pubblica `ActivityStored`, `ActivityUpdated` e `ActivityRemoved` (non `ActivityDeleted`, già usato da `ingestion`; subject `activities.activity.deleted`) tramite outbox nella stessa transazione della modifica; `analytics` non ascolta `ingestion` e non chiama `activities` |
| 002 | `ActivityStored` e `ActivityUpdated` hanno lo stesso payload `ActivitySnapshot` (il tipo sta in `EventEnvelope.Type`); `analytics` ordina per `OccurredAt`, che è l'orologio di `activities` reso strettamente crescente per `(utente, fonte)` dalla tabella `event_clock` (`max(orologio, ultimo + 1 µs)`); applica un evento solo se è strettamente più recente dell'ultimo applicato per `(user_id, source, external_id)`, a parità vince la cancellazione |
| 003 | `EnvelopeIds` ha `kind` propri (`ForActivityStored`, `ForActivityUpdated`, `ForActivityRemoved`, `ForActivityRepublished` con numero di giro): mai gli stessi id di `ingestion`, perché lo stream `EVENTS` deduplica per `Nats-Msg-Id` su tutti i subject |
| 004 | La cancellazione, anche per purga di una fonte revocata, produce un `ActivityRemoved` per ogni attività cancellata, nella stessa transazione |
| 005 | Ripubblicazione dello storico con un lavoro in background di `activities` (`Republish:*`, spento di default) che scorre `(user_id, id)` a lotti con cursore persistito in `republish_state`, sotto il lock `(utente, fonte)`, e si ferma da solo; un nuovo `Republish:Round` ricomincia |
| 006 | `AddIfAbsentAsync` e `ConsumerSettings` sono spostati in `Metrica.Messaging` e usati da `activities`, `ingestion` e `analytics` |
| 007 | `analytics` conserva per attività una riga con le colonne dello stream come array `double precision[]` e ricalcola in locale |
| 008 | Le formule stanno in `Metrica.Analytics.Formulas`: solo BCL, nessun riferimento a progetti o pacchetti; purezza garantita dal compilatore e provata da un test |
| 009 | La distanza cumulativa si ricostruisce nel calcolo (haversine, altrimenti integrazione della velocità, altrimenti omessa con il motivo) |
| 010 | Per attività si salvano i risultati con `algorithm_version`; carico giornaliero, CTL/ATL/TSB, riepiloghi e confronto si calcolano in lettura; un lavoro in tabella (`recompute_jobs`) ricalcola per utente e intervallo, a lotti, idempotente e interrompibile; il calcolo di un evento è sempre immediato nel consumatore |
| 011 | Metodi di stima: FTP = 95% del miglior 20 minuti negli ultimi 90 giorni; VO2max con l'equazione ACSM (corsa dal ritmo scalato per la riserva di FC; bici dal miglior sforzo di 5 minuti); TDEE = Mifflin-St Jeor più energia netta delle attività (potenza, ritmo, altrimenti Keytel) |
| 012 | `analytics` su `127.0.0.1:5084`, audience `metrica-analytics`, scope `analytics`, rotta del gateway `/api/analytics/{**remainder}` con prefisso tolto e cluster `analytics`; le sessioni BFF aperte prima richiedono un nuovo accesso |
| 013 | Web: Recharts per i grafici, componenti della feature `analytics` passati per prop al dettaglio attività dalla composizione in `app` (nessun import tra feature); chiude la voce aperta sui grafici |
| 014 | `UserDeleted` non esiste e nessuna retention di outbox o inbox viene aggiunta: i dati sulla salute del profilo non hanno un canale di cancellazione (limite dichiarato sotto) |
| 015 | Vigenza dei valori del profilo: vale l'ultimo con `valid_from ≤ D`; prima del primo vale il primo (anche all'indietro); il ricalcolo copre l'intervallo che il valore copre |
| 016 | Per attività si salvano anche i campioni per le stime (`vo2max_sample`, `energy_kj`); le proposte di soglia (FTP, FC massima) si generano dopo ogni calcolo con upsert per `(utente, tipo, basis_hash)` e stati `pending|confirmed|rejected|superseded` |
| 017 | CTL e ATL partono dal primo giorno con almeno un'attività dell'utente (valore iniziale 0) e si restituisce solo `[from, to]`: la stessa data ha lo stesso valore per qualsiasi `from` |

### Come funziona, in breve

1. **Pubblicazione.** Ogni modifica accettata di un'attività in `activities` (`ActivityImportedHandler`, `ActivityDeletedHandler`, purga di `ActivitySourceRevokedHandler`) scrive nell'outbox, nella stessa transazione e sotto il lock `(utente, fonte)`, un `ActivityStored`, `ActivityUpdated` o `ActivityRemoved` con id deterministico (`AddIfAbsentAsync`) e `OccurredAt` letto da `event_clock`. Un messaggio ignorato (lapide, versione non più recente, duplicato) non produce nulla. Il relay (`OutboxRelay`) pubblica su `EVENTS`.
2. **Consumo.** `analytics` ha tre consumatori durevoli (`analytics-activity-stored`, `analytics-activity-updated`, `analytics-activity-deleted`, `AckWait` predefinito 120 s). Il gestore valida l'evento (mai valori nei messaggi), prende il lock di fonte, applica la regola di DEC-002, aggiorna la copia dell'attività (o scrive la lapide) e, **nella stessa transazione**, chiama `ActivityMetricsCalculator`, che scrive `activity_metrics` e `best_efforts`, i campioni per le stime e le proposte di soglia.
3. **Profilo e ricalcolo.** Ogni aggiunta, correzione o cancellazione di un valore del profilo (salvo `height`) e ogni modifica dei limiti di una zona scrivono un lavoro `queued` in `recompute_jobs` nella stessa transazione. `RecomputeWorker` li esegue a lotti, un'attività per transazione, con cursore `(start_time, activity_id)`, lease senza colonne nuove (`running` e `updated_at`) e `FOR UPDATE SKIP LOCKED`; all'avvio e ogni ora crea un lavoro `algorithm-version` per gli utenti con risultati di versione inferiore. Le letture indicano `recomputing` finché l'utente ha lavori aperti (`GET /status`).
4. **Lettura.** Le API calcolano in lettura carico giornaliero, CTL/ATL/TSB, riepiloghi, confronto e stime con le funzioni pure, a partire da `activity_metrics`, `best_efforts`, profilo e costanti di carico dell'utente. Ogni risposta porta `recomputing` e `algorithmVersion`; ogni numero ha metodo, dati usati e limiti come codici, mai testo libero con dati.
5. **Ordine dei lock.** Prima il lock di fonte `(utente, fonte)`, poi un solo lock per utente (chiave `analytics:proposals:<utente>`, che serializza proposte di soglia, valori del profilo, zone e costanti di carico): consumatori, ricalcolo e API lo rispettano, quindi nessuno stallo (le API non prendono mai il lock di fonte); il calcolo prende il lock per utente prima di leggere profilo e zone, così una modifica concorrente del profilo o precede il calcolo o attende, e il suo lavoro rivede l'attività.

La **ripubblicazione dello storico** si accende con `Republish:Enabled=true` in `activities` (vedi il README del servizio e [`docs/getting-started.md`](../../docs/getting-started.md)); un'attività già presente prima della feature arriva ad `analytics` solo così.

## Formule, fonti e convenzioni

Le formule sono in `Metrica.Analytics.Formulas`, **funzioni pure** (REQ-019): solo la libreria di base, nessun accesso a database, rete, EF, ASP.NET, NATS o `Contracts`. Ogni risultato è un `MetricResult` con valore, metodo, motivo di omissione, anomalie e `AlgorithmVersion` (oggi 3; va incrementata a ogni modifica che può cambiare un risultato, e un test con hash dei risultati su dati di riferimento fallisce se una formula cambia senza incrementarla). Il documento di lavoro con soglie, esempi e dati di riferimento è `FORMULAS.md` accanto al codice; qui si riportano i metodi, le fonti e le scelte. Niente è stimato in silenzio: quando manca un dato la metrica è **omessa** con il motivo (`missing-stream`, `missing-threshold`, `invalid-threshold`, `unsupported-sport`, `missing-distance`, `insufficient-data`, `invalid-limits`, `invalid-input`, `unchanged-threshold`, per gli intervalli `range-too-large`, `invalid-range`, `invalid-constant`).

### Regole sulle serie e anomalie

- Il campione *i* vale fino al campione *i+1* (tenuta a ordine zero); si usano gli scarti reali di tempo, mai un campionamento a 1 Hz assunto.
- **Pausa:** scarto > 30 s: l'intervallo è escluso da zone, NP, carico, distanza e record; anomalia `pause`. Istanti all'indietro: intervallo scartato, `time-not-monotonic`. Valore nullo: campione mancante, senza anomalia. Valore fuori scala: intervallo scartato (non limitato), anomalia `out-of-range` con tipo, conteggio e istanti, mai i valori.
- Intervalli validi: FC 30-240 bpm, potenza 0-2500 W, velocità 0-12,5 m/s in corsa, 0-3,0 in nuoto, 0-30 m/s in bici e altri sport, quota −500…9000 m. Salto di quota (> 10 m/s di variazione): la differenza non conta (`altitude-jump`); salto di posizione (velocità implicita oltre il massimo dello sport): intervallo scartato (`position-jump`). FC sopra la FC massima del profilo: nel carico è limitata (`heart-rate-above-max`). Le soglie e le loro motivazioni sono in `FORMULAS.md`.
- **Dislivello:** nessun livellamento né soglia di rumore (`ElevationFormulas.Gain`): il rumore del GPS lo sovrastima.

### Zone (REQ-010)

Limite inferiore incluso, superiore escluso, ultima zona aperta; i limiti sono `soglia × pct / 100` con percentuali intere. L'atleta può sostituire i limiti per grandezza (N−1 limiti finiti, positivi, strettamente crescenti; metodo `custom`).

- **FC:** metodo di Karvonen (Karvonen, Kentala e Mustala, 1957): 5 zone sulla riserva (FC massima − FC a riposo), limiti 60/70/80/90%.
- **Potenza:** Coggan (Allen e Coggan, *Training and Racing with a Power Meter*): 7 zone sull'FTP, limiti 55/75/90/105/120/150%.
- **Ritmo in corsa:** 5 zone sul ritmo di soglia, 129/114/106/99% del ritmo di soglia, adattamento a 5 zone delle zone di Friel (*The Triathlete's Training Bible*).
- **Nuoto:** stesse percentuali di Friel sul ritmo CSS (*critical swim speed*, Wakayoshi et al., 1992). Non esiste una tabella unica pubblicata per il nuoto: è una **scelta del progetto**, dichiarata.
- I limiti delle zone di ritmo sono velocità in m/s internamente; l'API li espone in secondi per km o per 100 m.

### Carico per attività (REQ-011, REQ-012)

La durata del TSS è la durata attiva (pause, fermi e valori scartati esclusi).

- **Bici con potenza** (`power-np-coggan`): potenza normalizzata (media mobile a 30 s, radice quarta della media della quarta potenza), IF = NP/FTP, TSS = durata × NP × IF / (FTP × 3600) × 100 (Coggan). Un'ora all'FTP vale 100.
- **Corsa** (`pace-run-rtss`): rTSS = durata_h × IF² × 100, IF = velocità media in movimento / velocità di soglia. **Senza correzione per la pendenza** (manca il ritmo normalizzato di grado): sottostima i percorsi in salita e sovrastima le discese.
- **Nuoto** (`pace-swim-stss`): sTSS = durata_h × IF³ × 100, IF = velocità / velocità CSS; il cubo perché la resistenza idrodinamica cresce col cubo della velocità (Coggan/TrainingPeaks). Ritmo per 100 m = durata in movimento / distanza × 100.
- **Da frequenza cardiaca** (`hr-banister-trimp`, `-male`, `-female`): TRIMP di Banister (1991) = Σ minuti × x × a × e^(b·x), con x = (FC − riposo)/(max − riposo) in [0, 1], a = 0,64 e b = 1,92 per gli uomini, a = 0,86 e b = 1,67 per le donne (senza sesso nel profilo: coefficienti degli uomini, metodo senza suffisso). **hrTSS** = TRIMP / TRIMP di un'ora a x = 0,85 × 100: è una **convenzione del progetto**, perché il profilo non ha la FC di soglia. Si usa quando manca la grandezza primaria (o per sport `other`); il metodo usato è sempre dichiarato.

### Distanza ricostruita e record (REQ-014, DEC-009)

Lo stream non ha la distanza cumulativa, quindi si ricostruisce nel calcolo: **haversine** dalla posizione (raggio medio terrestre 6.371.008,8 m, IUGG; errore della sfera sull'ellissoide sotto lo 0,5%), altrimenti **integrazione della velocità** con gli scarti reali di tempo, altrimenti omessa (`missing-distance`).

- **Record:** bici, potenza media migliore a 5 s, 1, 5, 20 e 60 minuti; corsa, miglior tempo su 1 km, 5 km, 10 km, mezza e maratona; nuoto, su 100 m, 400 m e 1500 m. Finestra scorrevole con scarti reali: per la potenza il massimo è esatto (segnale costante a tratti), per le distanze l'ultimo intervallo è interpolato.
- **Una finestra è fatta di tempo continuo e valido**: non attraversa pause, istanti all'indietro, valori mancanti o fuori scala, salti di posizione. È una scelta del progetto, più severa della linea del tempo attiva usata per la NP: un dropout del sensore di potenza, anche isolato, interrompe la finestra (non si assume zero) e il record da 20 minuti è sottorilevato.
- Le chiavi stabili sono `power` con `5s|1min|5min|20min|60min` e `time` con `1km|5km|10km|half|marathon|100m|400m|1500m`; `GET /records` riporta sempre 13 voci, con valore, attività e giorno oppure il motivo dell'omissione.

### Carico di forma: CTL, ATL, TSB (REQ-015, DEC-017)

- Carico giornaliero = somma dei TSS delle attività del giorno UTC; giorni senza attività: 0.
- Media mobile esponenziale con **fattore 1/N** (`ctl_t = ctl_{t-1} + (load_t − ctl_{t-1}) / N`), costanti predefinite 42 e 7, configurabili da 1 a 365. È la definizione di TrainingPeaks/WKO (Coggan) con cui nascono CTL e ATL: i valori sono confrontabili con quelli che l'atleta conosce e riproducibili a mano. Il fattore esatto `1 − exp(−1/N)` differisce di poco (N = 42: 0,02381 contro 0,02353).
- **TSB** del giorno = `ctl − atl` del **giorno precedente** (la freschezza con cui si affronta il giorno); 0 fino al primo giorno con attività.
- Le medie partono dal primo giorno con attività dell'utente e si restituisce solo `[from, to]` (DEC-017). Intervallo massimo di **1830 giorni** (5 anni), oltre il quale `range-too-large`; vale per la curva, per i riepiloghi e, per ciascuno dei due intervalli, per il confronto.

### Riepiloghi e confronto (REQ-016, REQ-017)

Settimane lunedì-domenica UTC e mesi di calendario UTC; periodi vuoti inclusi con zeri; distanza, tempo in movimento, dislivello (assente = 0), TSS e numero di attività, totali e per sport. La prima e l'ultima settimana o mese possono sporgere dall'intervallo ma contano solo le attività dell'intervallo. Confronto: valore di A (base) e di B, differenza assoluta `B − A` e percentuale `(B − A)/A · 100`, assente se A è zero.

### Stime indicative (REQ-008, REQ-018, DEC-011, DEC-016)

Ogni stima porta valore, metodo, dati usati, **confidenza** (`low|medium|high`, con regola documentata) e limiti come codici; tutte hanno il limite `indicative`: non sono un consiglio medico né un test di laboratorio, e il web lo dice.

- **FTP** (`ftp-95pct-20min`): 95% della migliore potenza media su 20 minuti nei 90 giorni fino alla data di riferimento (Allen e Coggan). Confidenza alta con almeno 3 sforzi vicini al migliore (≥ 90%) e il migliore entro 45 giorni; limiti `20min-may-not-be-maximal` e `no-lab-test`.
- **VO2max in corsa** (`vo2max-acsm-run-hrr`): blocchi continui di 300 s a ritmo costante (medie al minuto entro il ±5%), con velocità ≥ 134 m/min e FC media ≥ 70% della riserva. VO2 = 0,2·v + 3,5 (ACSM, *Guidelines for Exercise Testing and Prescription*; v in m/min), poi VO2max = (VO2 − 3,5)/%HRR + 3,5 (la percentuale della riserva di FC corrisponde a quella della riserva di VO2: Swain e Leutholtz, 1997). Il campione è la mediana dei blocchi. **Il termine di pendenza dell'equazione (0,9·v·pendenza) è assente perché lo stream non ha la pendenza**: limite `no-grade`, sottostima in salita.
- **VO2max in bici** (`vo2max-acsm-cycling-5min`): VO2 = 10,8·W/kg + 7 sul miglior sforzo di 5 minuti (ACSM), assunto massimale (`maximal-effort-assumed`); sopra 200 W è un'estrapolazione (`beyond-acsm-power-range`); confidenza sempre media.
- **VO2max nel tempo** (`vo2max-trend-sma-28d`, codice invariato): finestra di 28 giorni dei campioni **dello stesso metodo** (corsa e bici non si mescolano). **Convenzione:** in corsa è la media (i campioni sono già filtrati su uno sforzo ad almeno il 70% della riserva di FC); in bici è il **massimo**, perché ogni uscita con potenza e peso dà un campione «assunto massimale» e la media mescolerebbe uscite facili e dure sottostimando; il VO2max è un massimo. In bici la confidenza non supera la media (stima per difetto); le letture usano un lead-in di 27 giorni prima di `from`, così lo stesso giorno ha lo stesso valore per qualsiasi intervallo.
- **Energia netta per attività** (kJ, sopra il metabolismo a riposo): bici con potenza `lavoro meccanico / 0,24`: l'**efficienza del 24% si applica all'energia netta** (convenzione per cui 1 kJ meccanico vale circa 1 kcal; limite `efficiency-assumed`); corsa con distanza e peso, 1 kcal/kg/km (Margaria et al., 1963), senza correzione per il dislivello (`run-cost-flat`); altrimenti Keytel et al. (2005) dalla FC, per sesso, meno il riposo (`keytel-wide-error`). La confidenza scende con la copertura dei dati.
- **Metabolismo basale** (`bmr-mifflin-st-jeor`): 10·peso + 6,25·altezza − 5·età + 5 (uomini) o − 161 (donne), in kcal/die (Mifflin et al., 1990). **TDEE** (`tdee-mifflin-plus-activities`) = metabolismo basale in vigore quel giorno + energia netta delle attività del giorno; con un profilo incompleto (altezza, peso, età, sesso) è omesso con `missing-threshold`, mai con valori predefiniti. Le unità sono miste di proposito: BMR in kcal/die, energia e TDEE in kJ.
- **Proposte di soglia:** FTP dalla stima e FC massima osservata (massimo valido per attività; servono almeno 3 attività, e contro i picchi isolati si propone il massimo solo se la seconda attività è entro 3 bpm, altrimenti la seconda). `basis_hash` = SHA-256 di `v1|tipo|valore|attività|giorno|valore sorgente` sullo sforzo migliore: un nuovo sforzo più debole non rimette in gioco un rifiuto; non si propone ciò che coincide con la soglia in vigore (FTP ± 2 W, FC ± 1 bpm).

## Motivazioni

- **`activities` pubblica, `analytics` consuma solo quello (DEC-001).** `activities` ha già deduplica, versioni, lapidi e purga per fonte: consumare gli eventi di `ingestion` avrebbe rifatto tutta quella logica in un terzo servizio, con rischio di divergenza. Il costo è un outbox, un relay e una migrazione in `activities`.
- **L'ordine è l'istante dell'evento, non la versione della fonte (DEC-002).** I file non hanno `SourceUpdatedAt`; `OccurredAt` di `activities`, letto sotto il lock e reso strettamente crescente da `event_clock`, è totalmente ordinato per `(utente, fonte)` ed è valido per ogni tipo di evento e per la ripubblicazione. `analytics` si limita a confrontare l'istante con l'ultimo applicato e a tenere lapidi con il loro istante.
- **Id di busta propri (DEC-003).** La finestra di deduplicazione di 1 ora di `EVENTS` vale su tutti i subject: con gli stessi id di `ingestion` gli eventi di `activities` sarebbero stati scartati in silenzio.
- **Copia locale dello stream (DEC-007).** Zone, carico e record dipendono da soglie e versione degli algoritmi: il ricalcolo non deve rileggere `activities`. Si paga il doppio dello spazio, contenuto dalla compressione TOAST degli array.
- **Libreria pura separata (DEC-008).** La purezza è verificata dal compilatore (nessun riferimento) e non è una convenzione; i test usano dati calcolati a mano.
- **Risultati per attività, curve in lettura (DEC-010).** Niente tabelle materializzate da tenere coerenti a ogni evento e a ogni ricalcolo: i dati per giorno sono pochi (una riga per giorno dall'indice `(user_id, day)`) e CTL/ATL si ricavano con una somma. Il costo è la lettura di intervalli lunghi, contenuta dal tetto di 1830 giorni.
- **Il calcolo di un evento è sempre immediato (DEC-010).** Nessun flag di rinvio: il consumatore ha `AckWait` di 120 s e un'attività da 100.000 punti si calcola in circa un secondo. Un unico percorso di calcolo è anche quello del ricalcolo.
- **Vigenza all'indietro (DEC-015).** Un profilo appena compilato rende subito utili le attività già presenti; le modifiche successive restano datate.
- **Proposte, non sostituzioni (DEC-016).** L'atleta conferma o rifiuta; un rifiuto non si ripropone per gli stessi dati.
- **Recharts (DEC-013).** Copre linee, barre e aree con tooltip e legenda e si prova in jsdom; ogni grafico ha l'alternativa in tabella accessibile e i grafici si caricano in lazy.

## Problemi incontrati

Cose che il piano non prevedeva o prevedeva diversamente, emerse in implementazione, dalle revisioni indipendenti o dagli scenari con i servizi veri (dettagli in `agents/pflow/features/analytics/context.md` e nelle note di `plan.md`):

- **Collisione di nome (piano, giro 2).** `ActivityDeleted` esiste già come evento di `ingestion`: quello di `activities` è `ActivityRemoved`, con lo stesso subject `activities.activity.deleted`.
- **Monotonia dell'istante (piano, giri 3 e 4).** L'orologio di sistema può andare indietro, e un `SourceUpdatedAt` nel futuro seguito da una cancellazione avrebbe prodotto un `ActivityRemoved` più vecchio dello `ActivityStored`: la tabella `event_clock` e la regola `max(orologio, ultimo + 1 µs)` vengono da qui, e la ripubblicazione prende lo stesso lock.
- **Limite di 32 caratteri sulla fonte.** `event_clock.source` è `varchar(32)`: `ActivityImported.Source` è ora limitato a 32 caratteri (ADR 0010 aggiornato) e un'attività con una fonte più lunga, già accettata prima, finirebbe in DLQ in `analytics` (la ripubblicazione le salta e ne registra il numero).
- **Record di potenza quadratici (T09, corretto in T12).** La prima versione dei record di potenza era quadratica con la potenza in rampa (403 s su 100.000 punti): fusione lineare dei tratti, circa 1 s, valori invariati.
- **Corsa tra proposte di soglia (T12).** Due fonti dello stesso utente potevano generare proposte in parallelo: lock per utente sulle proposte, con ordine dei lock fisso (fonte, poi utente).
- **Corsa tra calcolatore e profilo (T13, chiusa in T14).** Il calcolatore leggeva il profilo prima del lock per utente, quindi un `PUT` concorrente poteva lasciare metriche col profilo vecchio senza che un lavoro le rivisitasse: ora il lock per utente è preso all'inizio del calcolo (i calcoli di fonti diverse dello stesso utente si serializzano).
- **Limiti dei metodi non propagati (T15).** I limiti del TDEE e del trend VO2max non seguivano i metodi realmente presenti: corretti, con un nuovo hash di riferimento (`AlgorithmGoldenTests`), nessun valore numerico cambiato e `AlgorithmInfo.Version` ancora 1 perché non rilasciata.
- **VO2max in bici: massimo e non media (revisione indipendente).** Il trend in bici usava la media dei campioni «assunti massimali» della finestra e sottostimava con uscite facili; ora è il massimo della finestra (corsa invariata), con calcolo lineare (finestra mobile) al posto del confronto per ogni punto. Cambia l'hash dei dati di riferimento (`AlgorithmGoldenTests` contiene un trend con punti in bici) ma **non** `AlgorithmInfo.Version`, che resta 1: i campioni per attività salvati in `activity_metrics` non cambiano, il trend è calcolato in lettura (nessun ricalcolo da lanciare) e la feature non è ancora rilasciata; un incremento avvierebbe un ricalcolo inutile di tutti gli utenti.
- **Punti GPS spurii e record su distanza (versione 2).** Su un'uscita di 20 km senza pause un solo salto del GPS (velocità implicita oltre il massimo dello sport) interrompeva il tratto continuo, e con 5 salti isolati nessun tratto raggiungeva i 10 km: il record mancava. Ora il punto spurio è scartato senza interrompere il tratto (il riferimento resta l'ultimo punto buono; se il segnale non rientra entro 30 s scatta la pausa come prima). I record cambiano, quindi `AlgorithmInfo.Version` sale a 2: il servizio ricalcola le attività esistenti con il lavoro di ricalcolo all'avvio. Le pause vere (oltre 30 s senza campioni) continuavano a interrompere il tratto.
- **Pause brevi attraversate dai record su distanza (versione 3).** Un'uscita di 10,7 km con una pausa di 124 s non aveva il record sui 10 km. Ora, nella distanza ricostruita dalla posizione, una pausa fino a 300 s con spostamento plausibile (velocità implicita entro il massimo dello sport) non interrompe il tratto: il record comprende il tempo della sosta (tempo trascorso, non di movimento) e la distanza è lo spostamento in linea retta, quindi una sosta in cui l'atleta si muove senza segnale (tunnel) sottostima il percorso. Pause più lunghe o con salto di posizione interrompono ancora il tratto; la pausa resta segnalata come anomalia. Scelta confermata dall'utente il 2026-12-13. `AlgorithmInfo.Version` sale a 3.
- **Valori nei log di EF Core (T16).** Il test di privacy ha trovato che EF Core registra da solo i valori dei comandi (`Microsoft.EntityFrameworkCore.Update` e `Query`, e il testo dell'eccezione in `Database.Command`): in `analytics` le prime due categorie sono a `None` e `Database.Command` a `Warning` in `appsettings.json`, e un test lo prova per mutazione del filtro.
- **Eccezioni e risposte.** Un `NaN` salvato in `best_efforts` o `energy_kj` farebbe fallire la serializzazione: gestore globale `UnhandledErrorMiddleware` con risposta fissa `500 urn:metrica:problem:internal-error`, lasciando alla sua risposta una `BadHttpRequestException`. Un metodo HTTP sbagliato o un id non GUID danno 404 (fallback autenticato), non 405.
- **Sessioni già aperte.** Hanno un access token senza l'audience `metrica-analytics` e il refresh non può ampliare lo scope: serve un nuovo accesso; un client `metrica-gateway` già presente in un database di sviluppo riceve lo scope `analytics` al riavvio di `identity`.
- **Il web e lo schema OpenAPI (T17, corretto in T20).** Il generatore emetteva `explanation` di una proposta come `Record<string, never>` e il web lo ridefiniva a mano: ora lo schema .NET lo dichiara oggetto con valori numero o testo e i tipi generati si usano direttamente.
- **Porte e flake dei test.** I test di integrazione non usano più le porte di sviluppo 5080-5084 (porte effimere o preallocate); una porta casuale occasionalmente in uso causava un flake `address already in use`.

## Conseguenze e limiti

Limiti **noti e non risolti** al momento di questa decisione:

- **Nessun fuso orario per atleta.** Il «giorno» è sempre il giorno UTC (carico giornaliero, settimane lunedì-domenica, mesi): un allenamento a tarda sera in un fuso a est di UTC ricade nel giorno dopo. I client in quei fusi, nelle prime ore del giorno locale, devono chiedere `to` = oggi UTC: un `to` nel futuro è 400 `invalid-range`.
- **Nessuna cancellazione dell'account (DEC-014).** `UserDeleted` non esiste in `identity`, quindi `analytics` non lo consuma: **peso, altezza, data di nascita, sesso e frequenze del profilo, e tutte le metriche, restano indefinitamente**. È il residuo più serio di questa feature: i dati sulla salute non hanno un canale di cancellazione finché non esiste l'evento e una politica comune ai servizi.
- **Nessuna retention di outbox e inbox.** Le righe pubblicate dell'outbox di `activities` e quelle dell'inbox di `analytics` crescono senza pulizia (come negli altri servizi). Un evento con stream pesa fino a 8 MiB per riga e la ripubblicazione ne moltiplica il numero; un messaggio che fallisce sempre blocca quelli dopo nell'outbox (limite noto di `Metrica.Messaging`, nessun parcheggio automatico).
- **Copia dello stream in due servizi.** I dati dello stream esistono in `activities` e in `analytics` (circa il doppio); nessuna ipertabella in `analytics`. Da rivalutare con molti dati. La cadenza dello stream non è salvata (solo `avg_cadence`).
- **Distanza ricostruita, non misurata.** I record di corsa e nuoto dipendono da posizione o velocità; l'errore della sfera e gli arrotondamenti dello stream si sommano all'imprecisione del GPS.
- **Duplicati tra fonti contati due volte.** Lo stesso allenamento importato da file e da Strava compare due volte in carico, riepiloghi e record (la fonte è visibile); la fusione è fuori ambito.
- **Record che non attraversano pause lunghe o dropout.** (Pause fino a 300 s con posizione plausibile sono attraversate dai record su distanza dalla versione 3.) (Un singolo punto GPS spurio non interrompe più il tratto dalla versione 2 dell'algoritmo: prima 10 salti isolati su un'uscita di 20 km impedivano il record sui 10 km.) Un'attività con interruzioni dei sensori può avere record sottorilevati (vedi sopra).
- **Ricalcolo: limiti dichiarati.** Nessun indice su `activity_metrics.algorithm_version` (la manutenzione oraria fa una scansione sequenziale; un indice richiede una migrazione); `best_efforts` non ha una colonna di versione; i lavori di profilo non sono ristretti per sport (un cambio di FTP ricalcola anche la corsa); un solo worker per istanza esegue un lavoro alla volta, senza equità tra utenti (un utente con migliaia di attività ritarda gli altri); il contatore dei guasti infrastrutturali è per istanza; il controllo finale `computed_at < created_at` dipende dagli orologi; riavviare a mano un lavoro `failed` richiede un intervento sulla tabella (vedi README di `analytics`). `ObservedHeartRatesAsync` costa O(N²) in aggregato su una ripubblicazione massiva o un ricalcolo (salvare il massimo di FC per attività, se serve); il controllo `IsHeartRateConsistent` è quadratico ma limitato dal tetto di 1000 valori per tipo.
- **Privacy dei log: difesa in profondità, non garanzia.** Il filtro dei log di EF in `analytics` è una difesa in profondità (Npgsql di norma non mette i valori nei messaggi); **residuo:** `Database.Transaction` e `Database.Connection` a `Warning` in `analytics` e le stesse categorie EF **non filtrate** in `activities`, `ingestion` e `identity` (stessa correzione in un intervento separato, con test). `EventConsumer` in `Metrica.Messaging` registra solo il tipo dell'eccezione, **senza la causa radice**: i fallimenti di un consumatore sono più difficili da diagnosticare.
- **Tetto di 1000 valori per `(utente, tipo)` di profilo** (409 `profile-value-limit`; un valore alla stessa data si può ancora correggere).
- **La ripubblicazione sovrascrive con lo snapshot corrente.** Un evento ripubblicato porta lo stato di adesso, non quello originale: innocuo, ma un'attività modificata nel frattempo arriva già aggiornata. `Republish:MaxBatchBytes` deve essere almeno quanto l'attività più grande (circa 8 MiB), altrimenti ogni lotto contiene una sola attività. Non c'è un indice su `(user_id, id)` in `activities`: ogni lotto ordina la tabella (accettato per un lavoro una tantum).
- **Fonti oltre 32 caratteri.** Un'attività con `Source` oltre 32 caratteri, accettata da `activities` prima del limite, non è pubblicabile né ripubblicabile e in `analytics` finirebbe in DLQ.
- **404 al posto di 405.** Un metodo HTTP sbagliato su un percorso esistente, o un id non GUID, dà 404 dal fallback autenticato.
- **Lead-in e intervalli.** Il trend VO2max usa 27 giorni prima di `from` (quindi richiede più dati dell'intervallo mostrato); `/estimates` a 1830 giorni è il percorso più lento (circa 640 ms su dati di prova); l'intervallo massimo è 1830 giorni e un `to` nel futuro è rifiutato.
- **Stime indicative, con limiti propri.** Il VO2max in corsa non ha il termine di pendenza; l'efficienza del 24% e la convenzione hrTSS all'85% della riserva sono scelte del progetto; Keytel ha un errore ampio; la FC massima proposta non ha una finestra temporale interna; il limite `beyond-acsm-power-range` per campione non compare nel trend; una proposta `pending` diventata superflua perché la soglia ora coincide non è gestita automaticamente.
- **`analytics` non pubblica eventi.** `MetricsUpdated` e `ThresholdsChanged`, previsti dal disegno iniziale, non esistono: nessun altro servizio dipende ancora dalle metriche (la pianificazione, `training-plan`, dovrà introdurli o leggere le soglie in un altro modo).
- **Costo.** Un servizio, una libreria e due progetti di test in più; due migrazioni (`AddOutboxAndRepublishState` in `activities` e `InitialAnalyticsSchema` in `analytics`, ciascuna con `Down` e approvata dall'utente prima di essere scritta, e un test che le fissa); `Metrica.Messaging`, `ingestion`, `activities`, `identity` e `gateway` toccati con le loro suite aggiornate.

## Alternative considerate

- **Consumare gli eventi di `ingestion`** (rifà deduplica, versioni e revoca): rischio di divergenza tra due archivi. **Eventi leggeri più lettura via API:** accoppia i servizi a runtime e aggiunge un canale interno.
- **Ordinare per `SourceUpdatedAt`** (assente nei file) **o con un numero di sequenza per attività** (stato in più in `activities`).
- **Riusare `ForActivity`/`ForDeletion` per gli id** (collisione con `ingestion` nella finestra di deduplicazione).
- **Un evento unico «fonte revocata» consumato da `analytics`:** duplica la regola `source_updated_at ≤ revoked_at`.
- **Endpoint interno con token di servizio per la ripubblicazione**, o **comando una tantum fuori dal servizio:** nuovo canale e superficie, oppure nessun cursore e difficile da testare.
- **Solo istogrammi e statistiche al posto dello stream** (una formula nuova richiede la ripubblicazione) o **rilettura da `activities` via API** (accoppiamento e lentezza).
- **Formule in una cartella del servizio:** la purezza non sarebbe verificabile dal compilatore.
- **Aggiungere la distanza cumulativa ai contratti:** modifica a tre servizi fuori ambito.
- **Tabella `daily_load` e curve materializzate:** coerenza da mantenere a ogni evento e a ogni ricalcolo.
- **Metodi di stima solo da FC** (semplici, ma VO2max impreciso e senza ritmo né potenza).
- **Montare `analytics` sotto `/api` come `activities`:** percorsi con prefisso comune e più rischio di collisioni.
- **visx o SVG a mano** al posto di Recharts: più codice nostro per assi, tooltip e accessibilità.
- **Pulizia di outbox e inbox solo in `analytics`:** incoerente con gli altri servizi.
- **Partire da 0 a `from` per CTL/ATL:** valori diversi per intervalli diversi della stessa data.
- **Nessuna applicazione retroattiva dei valori del profilo:** con uno storico esistente quasi tutte le metriche resterebbero omesse.
