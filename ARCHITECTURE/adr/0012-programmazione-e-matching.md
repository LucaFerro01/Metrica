# ADR 0012 · Programmazione e matching: servizio `training-plan`, allenamenti a step, calendario, piani e abbinamento

- **Stato:** Accettata
- **Data:** 2026-12-21

## Contesto

Dopo [ADR 0011](0011-analisi-e-metriche.md) il sistema importava, archiviava e analizzava le attività svolte, ma non sapeva nulla di ciò che l'atleta **voleva** fare: `training-plan` esisteva solo come cartella con un README (erano predisposti il ruolo `training_plan_svc`, lo schema `training_plan` e il prefisso `training-plan.>` nello stream `EVENTS`), `identity` non aveva l'audience per il servizio, il gateway nessuna rotta e il web né Dashboard, né libreria di allenamenti, né calendario, né piani. Serviva che l'atleta costruisse allenamenti a step con intensità relative alle proprie zone o soglie, li mettesse in calendario, costruisse piani periodizzati (anche da una bozza generata), vedesse ogni allenamento abbinato all'attività svolta con un indicatore di aderenza, portasse gli allenamenti sull'orologio (FIT workout) e il calendario in altre app (ICS), e leggesse una Dashboard con la settimana, il carico e il piano attivo, ciascun numero con la dichiarazione di dove viene e con quali limiti.

Le decisioni tecniche sono state prese durante la pianificazione della feature `training-plan` e sono registrate come DEC-001…DEC-024 in `agents/pflow/features/training-plan/decisions.md`: DEC-001…DEC-022 confermate dall'utente il 2026-12-14 con il piano, DEC-023 (forma del documento del piano) e DEC-024 (rimozione dell'attività) aggiunte e confermate durante lo sviluppo. Questo ADR le riassume in forma di decisione, dice che cosa è emerso dal codice (registro in `context.md`, T01…T29) e che cosa resta aperto o non provato. I numeri `DEC-nnn`, `REQ-nnn`, `AC-nnn` e `Tnn` si riferiscono a quella feature (vedi la nota sui prefissi in [`ARCHITECTURE/README.md`](../README.md)); la mappa requisito → codice → test è in `agents/pflow/features/training-plan/coverage.md`.

## Decisione

Un nuovo servizio `training-plan` conserva template di allenamento, allenamenti in calendario, piani periodizzati ed esiti del matching; consuma gli eventi sulle attività di `activities` per mantenere gli abbinamenti, **legge soglie, zone e TSS svolto da `analytics`** con il token dell'utente (nessun evento in più, nessuna seconda implementazione del calcolo), calcola il carico pianificato con funzioni pure aggiunte a `Metrica.Analytics.Formulas`, esporta in FIT workout e in ICS, ed espone API HTTP dietro il gateway. Il web aggiunge Dashboard, Libreria, Calendario e Piani e la sezione «Allenamento abbinato» nel dettaglio attività. Il servizio **non pubblica eventi**.

### Riepilogo delle decisioni

| DEC | Sintesi |
|---|---|
| 001 | Soglie, zone, TSS svolto e riepiloghi settimanali si leggono da `analytics` con il **token dell'utente inoltrato** (un solo tentativo, timeout, mai eccezioni: si degrada con un motivo stabile); il consumer degli eventi non chiama `analytics` e il matching usa solo sport, giorno, durata e distanza. `training-plan` ha scope `training-plan` e audience `metrica-training-plan` |
| 002 | Il TSS pianificato di uno step costante si calcola con funzioni pure nuove in `Metrica.Analytics.Formulas` (stessi metodi ed esponenti del TSS da serie temporali), referenziate da `training-plan`; test di parità su serie sintetiche a intensità costante; `AlgorithmInfo.Version` e golden invariati |
| 003 | Metodo primario dello sport (potenza per la bici, ritmo per corsa e nuoto) e, in mancanza, TRIMP di Banister da FC come in `analytics`; metodo dichiarato per step; step non calcolabili con il motivo e totale dichiarato parziale |
| 004 | Una tabella per aggregato; alberi di step e struttura dei piani come documenti JSONB con `schema_version` |
| 005 | Due progetti: `Metrica.TrainingPlan` (host) e `Metrica.TrainingPlan.Core` (logica pura, solo BCL più `Formulas`, purezza verificata da un test) |
| 006 | Calendario in casa (griglia CSS, viste settimana e mese), spostamento e copia con un'azione e un selettore di data; nessuna libreria nuova |
| 007 | Lo sport si chiama `ride` (non `bike`), come nel contratto degli eventi e in `analytics` |
| 008 | `training-plan` **non pubblica eventi** (nessun `WorkoutMatched`, `PlanChanged`, outbox o relay): nessuno li consumerebbe |
| 009 | `127.0.0.1:5085`, schema e ruolo `training_plan`/`training_plan_svc`, rotta `/api/training-plan/{**remainder}` con prefisso tolto, policy `session`, `ActivityTimeout` 100 s |
| 010 | Tre consumer durevoli (`training-plan-activity-stored`, `-updated`, `-deleted`) con inbox, lock per (utente, fonte), ordine per `OccurredAt` al microsecondo e lapidi, come in `analytics`; si conservano solo i fatti utili al matching |
| 011 | `analytics` espone `GET /activities/load?ids=` (da 1 a 100 id) con TSS e metodo di più attività |
| 012 | Concorrenza ottimistica con versione intera, ETag intero tra virgolette e `If-Match` obbligatorio su PUT, DELETE e sulle azioni; 409 per versione superata, 428 se manca, 400 se malformato |
| 013 | Matching automatico: stesso sport e giorno UTC, durata in movimento **o** distanza entro ±30% del pianificato; punteggio = 1 meno lo scarto relativo minore; ordine stabile a parità; valori in un solo punto del `Core` |
| 014 | La bozza del piano è generata da regole deterministiche, solo dai dati della richiesta, con l'elenco delle ipotesi |
| 015 | Il carico svolto si legge fino a oggi (UTC); per il futuro Dashboard e confronto mostrano solo il pianificato |
| 016 | Un multisport si esporta come un file FIT per segmento di sport (confermato dall'SDK: lo step non ha un campo sport) |
| 017 | Una sola migrazione iniziale `InitialTrainingPlanSchema`, approvata dall'utente, mai applicata con `dotnet ef database update` |
| 018 | Feature web `training-plan` con solo `index.ts` pubblico, composta in `app` e caricata in lazy; client generato (`gen:api:training-plan`); otto voci di navigazione |
| 019 | Un piano può avere sport principale `multisport`; è ancorato a date relative alla gara (`goal_date`) o a una data di inizio (`start_date`) |
| 020 | Abbinamento manuale: stesso sport (mai multisport), attività entro ±3 giorni UTC; correzioni con la versione della voce; la coppia sostituita passa a `dissolved` |
| 021 | `GET /dashboard` con la settimana UTC corrente, carichi, aderenza, prossimi cinque allenamenti e piano attivo (regola deterministica); orizzonte di `upcoming` di 90 giorni (confermato dall'utente il 2026-12-22, vedi sotto) |
| 022 | `ChartFigure` e `TableDisclosure` passano in `shared/ui`; `analytics` esporta `FitnessCurveSection`, che `app` inietta nella Dashboard (nessun import tra feature) |
| 023 | Forma del documento del piano: `StartWeek`, `TaperDays`, `TaperReductionPercent`, durate di fase come convenzione, ancoraggio all'ultimo giorno del piano |
| 024 | Alla rimozione dell'attività l'abbinamento è **eliminato**, non sciolto: `dissolved` resta riservato ai rifiuti e alle sostituzioni |

### Come funziona, in breve

1. **Dati.** Schema `training_plan` (ruolo `training_plan_svc`), migrazione `InitialTrainingPlanSchema` (sei tabelle: `workout_templates`, `plans`, `calendar_entries`, `activity_facts`, `matches` e `inbox`; undici indici, tre chiavi esterne). Template, voci e piani hanno colonne normali per ciò che si filtra e un documento JSONB (`document`, con `schema_version`) per l'albero degli step o la struttura del piano; le voci del calendario sono **snapshot** del template (REQ-009). L'isolamento per utente è una convenzione del codice (`ForUser`), provata da test su ogni endpoint, non un filtro globale del modello.
2. **Carico pianificato.** Il `Core` risolve i target di ogni step (relativo con soglia o zona di `analytics` → valori assoluti; assoluto altrimenti; altrimenti «non risolto» con il motivo) e somma durata, distanza e TSS con le funzioni di `Formulas`. Il totale può essere **parziale** (step aperti, soglie mancanti): lo dichiara con i flag `…Partial` e il motivo, non inventa nulla. `analytics` è interrogato **una volta per richiesta** (profilo, zone) e solo se serve.
3. **Matching.** `MatchingService` è l'unico punto che scrive gli abbinamenti: lo chiamano i tre consumer degli eventi, il calendario (creazione, modifica, spostamento, cancellazione), l'applicazione e la cancellazione dei piani e le correzioni manuali. Ogni scrittura è in una transazione con lock per (utente, fonte), poi lock del calendario (ordine in `TrainingPlanLocks.cs`: fonte, calendario, riga del piano, righe di voci, abbinamenti e fatti). La versione della voce cresce una volta per ricalcolo solo se cambia lo stato dell'abbinamento.
4. **Aderenza.** Volume (durata e distanza svolte su pianificate, senza tetto) dai fatti locali; carico (TSS svolto su TSS pianificato) con **una** chiamata a lotti ad `analytics` con il token dell'utente **dopo** il commit. Se manca un pezzo l'aderenza si riduce al volume e dice perché (`thresholds-missing`, `planned-load-unavailable`, `not-computed`, i motivi di `analytics`): mai un 500.
5. **Esportazione.** FIT workout con `Garmin.FIT.Sdk` 21.221.0 (una scrittura per forma di messaggio, riscaldamento statico e lock per aggirare un difetto del profilo condiviso dell'SDK) e ICS scritto a mano (testi sanificati, UID da SHA-256, righe ripiegate a 75 ottetti).
6. **Piani.** Documento macrociclo → mesocicli (1-6 microcicli) → microcicli (settimane di 7 giorni, al più 104), catalogo di fasi, validatore (errori bloccanti) e avvisi (convenzioni, mai bloccanti); `apply` genera le voci in una transazione e la riapplicazione sostituisce solo le voci future, non abbinate e non modificate a mano.

## Decisioni nel dettaglio

### DEC-001, DEC-011 · `analytics` come unica fonte di soglie, zone e TSS svolto

**Decisione.** `training-plan` chiama le API di `analytics` inoltrando il token dell'utente della richiesta in corso (`AnalyticsClient` dietro `IAnalyticsGateway`: nessun redirect né cookie né proxy, un solo tentativo, timeout `Analytics:TimeoutSeconds` per chiamata HTTP, motivi stabili `no-token`, `timeout`, `unauthorized`, `server-error`, `bad-request`, `not-found`, `network`, `invalid-response`; nei log solo codici e conteggi). In `analytics` si aggiunge un solo endpoint di sola lettura, `GET /activities/load?ids=` (1-100 GUID separati da virgola senza spazi; duplicati restituiti una volta; ignoti, altrui o senza carico omessi in modo indistinguibile; stesso TSS e stesso metodo di `/activities/{id}/metrics`).

**Conseguenze.** Se `analytics` non risponde, aderenza e carico degradano al volume con il motivo dichiarato (REQ-004, REQ-028); le sessioni esistenti devono rifare l'accesso per avere lo scope `training-plan`; il token vive al più 15 minuti e il consumer degli eventi non lo ha, quindi nessuna logica che richiede `analytics` può stare nel consumer. Il timeout vale per chiamata: con molti id l'endpoint a lotti è spezzato in blocchi da 100 e ogni blocco può costare fino al timeout. Soglie e zone sono quelle **di oggi** (nessuno storico): il carico pianificato di un allenamento passato cambia se cambiano le soglie. Con `analytics` irraggiungibile ogni richiesta che richiede le soglie costa circa 2 s di connessione su Windows (il timeout è 5 s).

**Alternative scartate.** Eventi pubblicati da `analytics` con una copia in lettura (outbox e migrazione in `analytics`, soglie duplicate, rischi di ordine e divergenza, lavoro molto maggiore); un canale di servizio `client_credentials` come `ingestion` → `identity` (tocca `identity` e `analytics` e gestisce segreti per un bisogno che non esiste); una chiamata per attività o `/summaries` per il TSS (troppo lente o con la granularità sbagliata).

### DEC-002, DEC-003 · Carico pianificato con lo stesso metodo del carico svolto

**Decisione.** `Metrica.Analytics.Formulas` guadagna funzioni pubbliche e pure per il TSS di uno step costante da durata e intensità (potenza, corsa, nuoto) e per il TRIMP di Banister da FC con i coefficienti per sesso; `training-plan` le referenzia (direzione `training-plan → Formulas`, mai il contrario). Per ogni step: metodo primario dello sport se il target lo permette (potenza per la bici, ritmo per corsa e nuoto), altrimenti FC con punto medio dell'intervallo o della zona (FC massima e a riposo dal profilo); la percentuale di soglia su un passo si applica alla velocità di soglia; uno step senza target è «non risolto» (`no-target`) e il carico è parziale; una zona con limite aperto non ha punto medio e non dà carico. Il metodo è dichiarato per step.

**Conseguenze.** `analytics` guadagna funzioni, test di parità con le funzioni da serie (`PlannedLoadTests` in `Metrica.Analytics.Formulas.Tests`) e una riga in `FORMULAS.md`; `AlgorithmInfo.Version` (3) e il golden non cambiano. Il punto medio di un intervallo di FC è una stima più grossolana del dato reale; il totale mescola metodi diversi, dichiarati uno per uno. Il numero di zone viene dal modello reale di `analytics` (FC 5, potenza 7, passo 5).

**Alternative scartate.** Reimplementare la formula in `training-plan` (due implementazioni, contro lo scopo di REQ-007); spostare le formule di carico in una libreria condivisa (refactoring ampio di una libreria con golden); tabella fissa zona di FC → intensità (conversione inventata); solo metodi con fattore di intensità (gli allenamenti a sola FC resterebbero senza carico).

### DEC-004, DEC-005, DEC-017 · Dati e progetti

**Decisione.** Una tabella per aggregato; gli alberi di step e le strutture dei piani sono documenti JSONB versionati (`schema_version`), perché si leggono e si copiano sempre per intero e non si interrogano dentro. La logica che conta sta in `Metrica.TrainingPlan.Core` (solo BCL e `Formulas`, test di purezza `CoreDependencyTests`), l'host in `Metrica.TrainingPlan` (HTTP, EF Core, NATS, client di `analytics`, scrittura FIT). Una sola migrazione `InitialTrainingPlanSchema`, creata dopo l'approvazione esplicita dell'utente e mai applicata con `dotnet ef database update`: si applica all'avvio solo in `Development` (`MigrateUnderLock`) e nei test.

**Conseguenze.** L'integrità interna dei documenti è garantita dal codice di validazione, non dal database; la loro evoluzione richiede codice di lettura per le versioni precedenti o una migrazione dei dati. Un documento illeggibile (campo sconosciuto, versione diversa) è un 500 `stored-document-invalid` (vedi limiti). I test dell'host richiedono Docker (Testcontainers). Un progetto e due suite in più nella soluzione.

**Alternative scartate.** Tabelle normalizzate per step e cicli (molti join e migrazioni più pesanti senza un'interrogazione che le giustifichi); piani normalizzati con allenamenti in JSONB (due stili nello stesso schema); un solo progetto (purezza non verificabile); un terzo progetto per il FIT (poche classi); più migrazioni incrementali (più approvazioni e uno schema che cambia sotto i test).

### DEC-007, DEC-009, DEC-012 · Convenzioni di identità e di API

**Decisione.** Sport `run`, `ride`, `swim` e, per template, voci e piani, `multisport` (DEC-019). Indirizzo `127.0.0.1:5085`, audience `metrica-training-plan` (`ApiAudiences.TrainingPlan`), scope `training-plan` in `identity` (`ScopeResources`) e nel BFF del gateway. Errori `application/problem+json` con `type` `urn:metrica:problem:<codice>`; validazione 400 `validation-failed` con un errore per campo (`field`, `type`) e mai il valore ricevuto. Ogni risorsa modificabile ha una versione intera; le letture restituiscono l'`ETag` (un solo ETag forte tra virgolette, ad esempio `"3"`; `*` non è accettato) e PUT, DELETE e le azioni richiedono `If-Match`. Una risorsa di un altro utente risponde 404 con gli stessi byte di una inesistente.

**Conseguenze.** Gli elenchi fissi di gateway e `identity` e gli script di avvio sono aggiornati; le sessioni aperte prima devono rifare l'accesso. Il web invia `If-Match` dalla versione letta. Un cambio di stato dell'abbinamento incrementa anche la versione della voce, quindi un client con una versione vecchia riceve 409 e ricarica.

**Alternative scartate.** `bike` nell'API con mappatura; `xmin` di PostgreSQL come token (dettaglio interno del motore); nessun controllo di concorrenza.

### DEC-008 · Nessun evento pubblicato

**Decisione.** `training-plan` non pubblica `WorkoutMatched`, `PlanChanged` né altri eventi e non ha outbox né relay. Non esistono nemmeno `ThresholdsChanged` (le soglie si leggono da `analytics`) e `UserDeleted`. README e `ARCHITECTURE/`, che li citavano come previsti, sono corretti.

**Conseguenze.** Se in futuro servono, si aggiungono con `Metrica.Messaging` e un nuovo contratto versionato. Il prefisso `training-plan.>` resta riservato nello stream `EVENTS` ma non ha messaggi.

**Alternative scartate.** Pubblicarli subito (tabelle, relay, contratti e test senza un consumatore).

### DEC-010, DEC-020, DEC-024 · Matching e correzioni

**Decisione.** Tre consumer durevoli `training-plan-activity-stored`, `training-plan-activity-updated` e `training-plan-activity-deleted` (sezioni `Consumers:ActivityStored`, `Consumers:ActivityUpdated`, `Consumers:ActivityRemoved`, `AckWaitSeconds` 120) conservano per ogni attività un **fatto** (id, fonte e id esterno, sport, inizio, giorno UTC, durata in movimento e totale, distanza; lapide al posto della cancellazione) e scartano lo stream. Il matching automatico segue DEC-013: la scelta tra più candidati è un'assegnazione **greedy per punteggio decrescente** con ordine stabile (giorno della voce, id della voce, inizio e id dell'attività), che non massimizza il punteggio totale; un abbinamento è uno-a-uno. Le correzioni dell'atleta: confermare (automatico → manuale), sostituire (`PUT .../match`; stessa sport, mai multisport, attività entro ±3 giorni UTC), sciogliere (`DELETE .../match`, `dissolved` con motivo `athlete-dissolved`). Una coppia sostituita passa a `dissolved` (`manual-replaced`); se l'attività era di un'altra voce, quella perde l'abbinamento (`activity-reassigned`). Spostando o modificando una voce, un abbinamento automatico è rivalutato; uno manuale resta se lo sport è invariato e l'attività sta entro ±3 giorni dal nuovo giorno, altrimenti è sciolto (`entry-moved`, `sport-changed`). Una coppia `dissolved` non è più proposta in automatico. Alla rimozione dell'attività (DEC-024) la riga di `matches`, automatica o manuale, è **eliminata**.

**Conseguenze.** Gli abbinamenti convergono allo stesso stato qualunque sia l'ordine o la duplicazione degli eventi (AC-014, AC-017); dopo la ripubblicazione dello storico di `activities` convergono di nuovo. `dissolved_reason` non contiene mai `activity-removed`; i fatti con lapide e le righe `dissolved` non vengono ripuliti (nessuna retention, come in `analytics`). Gli eventi di un utente sconosciuto sono comunque registrati e si abbinano quando compare una voce.

**Alternative scartate.** Solo lo stesso giorno per la correzione (impedisce il caso più utile); nessun limite di giorni (abbinamenti arbitrari); una versione propria dell'abbinamento (un secondo token per lo stesso aggregato); riga `dissolved` con `activity-removed` (dipende dall'ordine di arrivo degli eventi e blocca la riproposta se l'attività è ripubblicata); conservare l'abbinamento su un fatto con lapide (la voce risulterebbe svolta senza attività).

### DEC-013 · Tolleranze di partenza

**Decisione.** Tolleranza ±30% (`MatchingRules.Tolerance`), finestra manuale ±3 giorni (`MatchingRules.ManualDayWindow`), regola `auto-same-day-tolerance`, tutte in un solo punto del `Core`; la spiegazione dell'abbinamento (`GET .../match`) riporta regola, punteggio, tolleranze, finestra e criterio usato.

**Conseguenze.** Sono valori di partenza **senza fonte** (il PoC `matching.test.ts` non è nel repository): modificabili in un solo posto. Il web legge le stesse regole da `data/matchRules.ts` (unica fonte lato web); `MatchingTests.Rules_AreInOnePlace` (nel `Core`) fissa i due valori.

**Alternative scartate.** Nessuna realistica senza il PoC.

### DEC-014, DEC-019, DEC-023 · Piani periodizzati

**Decisione.** Il documento del piano (JSONB, `schemaVersion` 1): obiettivo facoltativo (nome, data, tipo di gara fino a 60 caratteri), data di inizio facoltativa, mesocicli con una fase del catalogo (base, sviluppo, picco, taper, gara, recupero) e da 1 a 6 microcicli ciascuno, `StartWeek` facoltativo (se presente deve valere 1 più le settimane precedenti: errori `gap` o `overlap`), carico obiettivo per settimana (TSS e/o ore), settimane di scarico, allenamenti per giorno (snapshot dello sport del modello), `TaperDays` (1-21) e `TaperReductionPercent` (30-70) solo sul taper. Al più 104 settimane, 50 piani per utente. Durate di fase consentite (settimane, min-max, default): base 2-6 (4), sviluppo 2-6 (4), picco 1-3 (2), taper 1-3 (2 = 14 giorni), gara 1 (1), recupero 1-2 (1); sono **una convenzione di progetto** dichiarata nel codice (`PhaseDefaults`), non una soglia di sicurezza. Ancoraggio: l'ultimo giorno del piano è il giorno della gara, quindi con `goal_date` la data di inizio è `goal_date − 7 × settimane + 1` (un giorno dopo la lettura letterale di DEC-019, che avrebbe fatto finire il taper il giorno prima); senza date la validazione è strutturale. Gli errori di coerenza (buchi o sovrapposizioni, taper che non termina alla gara, fasi fuori durata) bloccano il salvataggio; gli avvisi (aumento di carico oltre il 10% tra settimane consecutive, più di 4 settimane senza scarico, taper sotto i 7 giorni, gara passata) sono **convenzioni** e non bloccano. La bozza (`POST /plans/draft`) è deterministica, usa **solo** i dati della richiesta (gara, data, sport, ore settimanali, giorni disponibili), non legge `analytics`, non salva e restituisce le ipotesi usate (tredici, sempre presenti); le frazioni di carico per fase sono valori di default del generatore, senza fonte esterna, e i giorni liberi sono solo ipotesi con allenamenti vuoti. Un piano può avere sport principale `multisport`.

**Conseguenze.** I default del taper (50% su 14 giorni) sono dichiarati come convenzione «sulla base di meta-analisi sul tapering», non come regola né come indicazione medica (REQ-016): il codice rimanda alle meta-analisi sul tapering «richiamate dai requisiti» senza citarne una puntuale (`TaperDefaults.Explanation`). La bozza non dà prescrizioni. Gli avvisi non contano un aumento dopo una settimana di scarico rispetto a quella di scarico ma all'ultima settimana normale. L'applicazione richiede una data di inizio.

**Alternative scartate.** Piani a solo sport singolo (esclude il triathlon); data obbligatoria in ogni piano; un modello esterno o stime dal profilo e dallo storico per la bozza (dati sensibili, risultati non verificabili); catalogo chiuso di tipi di gara; durate di fase libere.

### DEC-015, DEC-021 · Dashboard e futuro

**Decisione.** `GET /dashboard` (nessun ETag, `Cache-Control: no-store`, parametri di query ignorati) risponde con la settimana UTC corrente (lunedì-domenica), le voci con stato e aderenza, il carico pianificato (settimana e giorni), il carico svolto **fino a oggi** da `analytics` (una sola chiamata `/summaries`, attività abbinate e non), l'aderenza di volume e di carico, i prossimi 5 allenamenti non svolti da oggi e il **piano attivo**: quello con `start_date` impostata la cui finestra `[start_date, start_date + 7 × settimane)` contiene oggi, a parità la `start_date` più recente. Per i giorni e le settimane future Dashboard e confronto del piano mostrano solo il pianificato, perché `GET /load` e `GET /summaries` di `analytics` rifiutano un `to` nel futuro.

**Conseguenze.** Il rapporto di carico è «svolto fino a oggi su pianificato dell'intera settimana»: a inizio settimana è basso per costruzione e **non** va presentato come percentuale di aderenza (il web lo dice). La settimana corrente mescola giorni svolti e giorni pianificati. Al più 3 chiamate ad `analytics` in parallelo e 3 query SQL a prescindere dal numero di voci. Un piano illeggibile è saltato (un solo piano illeggibile dà `activePlan: null`); una voce illeggibile dà invece 500 (vedi limiti).

**Orizzonte di 90 giorni (confermato).** Il campo `upcoming` guarda al massimo 90 giorni in avanti (`DashboardService.UpcomingHorizonDays`): questo numero **non era in DEC-021** ed è stato introdotto in T29. È documentato qui com'è; l'utente il 2026-12-22 ha deciso di **tenerlo e documentarlo** (DEC-021); non è configurabile.

**Alternative scartate.** Composizione nel web con più chiamate (richieste e logica duplicate); piano «attivo» scelto dall'utente (stato in più non richiesto).

### DEC-016 · Esportazione FIT e ICS

**Decisione.** `GET /templates/{id}/export.fit` e `GET /calendar/entries/{id}/export.fit` producono un FIT workout (`application/octet-stream`) per un allenamento a sport singolo; un multisport si esporta un segmento alla volta con `?segment=` (indice a base zero tra i segmenti di sport, transizioni escluse). I target relativi sono convertiti in valori assoluti con soglie e zone **al momento dell'esportazione**; uno step non risolto è esportato senza target (aperto) e l'intestazione `X-Metrica-Export-Warnings` porta i soli codici `unresolved-target`, `thresholds-missing`, `analytics-unavailable`. Ripetizioni: `duration_type=repeat_until_steps_cmplt`, `duration_value` = indice del primo step del blocco, `target_value` = conteggio, `target_type=open` (aggiunto dopo la revisione di T17, confermato dalla documentazione Garmin), annidamento supportato dal formato; unità: tempo in ms, distanza in cm, velocità in m/s × 1000, FC in bpm + 100, potenza in W + 1000 (il writer aggiunge gli offset, l'SDK no). `GET /calendar/export.ics?from=&to=` (al più 366 giorni) produce un evento di giorno intero per voce con titolo, descrizione (sport, durata, distanza, carico) e UID stabile.

**Conseguenze e limiti.** La **prova su un dispositivo reale non è stata eseguita** (azione dell'utente): il comportamento dei dispositivi sulle ripetizioni annidate, sui limiti di testo (nome del workout 15 byte, note 49 byte: fonte secondaria, una copia di terze parti del profilo ufficiale) e sul tetto di 250 step per file (limite del **servizio**, non del formato) non è verificato. L'`ETag` del FIT copre solo la versione della risorsa mentre il file dipende anche dalle soglie attuali: la risposta è `no-store`. Il web offre un download per ogni segmento sportivo di un multisport. Un file con più di 250 step è rifiutato con 422 `too-many-steps`. I testi dell'utente sono sanificati sia nel FIT (caratteri di controllo, sequenze UTF-8 non spezzate) sia nell'ICS (iniezione di righe e proprietà, ripiegatura a 75 ottetti, nome file fisso `metrica-calendario.ics`).

**Alternative scartate.** Un solo file multisport (supporto dei dispositivi non verificabile senza dispositivo reale); importare FIT workout o esportare in ZWO (fuori ambito).

### DEC-018, DEC-006, DEC-022 · Web

**Decisione.** La feature `src/web/src/features/training-plan` espone solo `index.ts` (`DashboardPage`, `LibraryPage`, `CalendarPage`, `PlansPage`, `ActivityMatchSection`); `app` la carica a richiesta (`trainingPlanLoader.ts`: l'unico import, dinamico, del barrel) in un chunk separato dal bundle iniziale. Rotte `/dashboard`, `/libreria`, `/calendario`, `/piani` e voci di navigazione (otto in totale, con etichette brevi per la barra in basso a 375 px). Il client è generato dall'OpenAPI (`pnpm gen:api:training-plan`, tipi committati in `src/shared/api/training-plan.d.ts`); i tipi dei documenti `WorkoutDocument` e `PlanDocument` (opachi nel generato) sono scritti a mano con una guardia a runtime. `ChartFigure`, `TableDisclosure` e `LoadingStatus` stanno in `shared/ui` (chiavi `common.chart.*`); `analytics` esporta `FitnessCurveSection`, che `app` inietta nella Dashboard (`dashboardLoader.tsx`, `FitnessCurveSectionLazy`) e `ActivityMatchSectionLazy` passa al dettaglio attività come prop `matchSection`: nessun import tra feature. Il calendario è una griglia CSS in casa (settimana e mese, aritmetica UTC in `data/dates.ts`), con azioni «Sposta» e «Copia» con selettore di data; nessuna libreria di calendario né di trascinamento.

**Conseguenze.** Più codice di date e settimane da testare, tutto in UTC (limite dichiarato nell'interfaccia). Il trascinamento si potrà aggiungere senza cambiare dati e API. I limiti sono dichiarati dove servono (giorno UTC, multisport mai abbinato, avvisi come convenzioni, orizzonte di 90 giorni, passato e futuro mescolati nella settimana corrente).

**Alternative scartate.** Una libreria completa di calendario (dipendenza pesante, accessibilità da adattare); libreria di trascinamento (un abbellimento rispetto a «sposta»); duplicare i componenti grafici in `training-plan` o costruire un secondo livello dati verso `analytics` (due copie o accoppiamento tra feature).

## Limiti noti e punti aperti

- **Giorno UTC.** Il giorno di un allenamento e di un'attività è il giorno UTC (un'attività a cavallo della mezzanotte UTC appartiene al giorno dell'inizio); nessun fuso per atleta.
- **Multisport.** Si pianifica e si esporta (un file per segmento), ma non si abbina e non ha aderenza: lo stato è `notMatchable` con il motivo `multisport`.
- **Avvisi.** Aumento oltre il 10%, più di 4 settimane senza scarico, taper corto: convenzioni di allenamento, non soglie di sicurezza validate.
- **Nessun ruolo allenatore** (un solo atleta per piano) e **nessuna cancellazione dell'account**: `UserDeleted` non esiste, quindi template, voci, piani e abbinamenti restano (come in `analytics`).
- **FIT non provato su dispositivo** (vedi DEC-016).
- **Soglie correnti, non storiche.** Il carico pianificato e i target esportati usano le soglie di oggi.
- **Documento illeggibile.** Una voce, un template o un piano il cui documento salvato non si legge fa rispondere 500 `stored-document-invalid` all'intera lettura (elenco del calendario, dashboard, esportazione ICS); l'elenco dei template legge fino a 500 documenti completi. Decisione dell'utente (2026-12-22): **si rinvia**, resta il 500 come limite noto; la degradazione per riga non è realizzata.
- **Orizzonte `upcoming` di 90 giorni** (decisione dell'utente 2026-12-22: **si tiene e si documenta**, vedi DEC-021): i prossimi allenamenti della Dashboard (massimo 5) guardano solo i 90 giorni successivi a oggi. Il campo opzionale `plannedUntilToday` (carico pianificato fino a oggi) **non** è aggiunto, per decisione dell'utente (2026-12-22).
- **Nessuna retention** dei fatti con lapide, delle righe `dissolved` e dell'`inbox`.
- Le gare tra eventi e scritture sono evitate dall'ordine dei lock di `TrainingPlanLocks.cs`; i test di gara (`MatchingRaceTests`, `MatchLifecycleTests`) coprono alcune finestre sovrapposte ma non tutte le combinazioni (vedi `coverage.md`).

Il dettaglio di che cosa è coperto da quale test, e di ciò che non è stato provato, è in `agents/pflow/features/training-plan/coverage.md`.
