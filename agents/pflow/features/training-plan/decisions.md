---
schema_version: 1
updated_at: 2026-12-14
---

# Technical Decisions: Programmazione: servizio training-plan, allenamenti a step, calendario, piani periodizzati, matching e dashboard

### DEC-001: `training-plan` legge soglie, zone e TSS svolto da `analytics` con il token dell'utente inoltrato
**Decision:** Quando serve un dato di `analytics` (soglie e zone da `GET /profile` e `GET /zones`, TSS svolto, riepiloghi settimanali), `training-plan` chiama le API di `analytics` inoltrando il token dell'utente della richiesta in corso; si aggiunge in `analytics` un solo endpoint di sola lettura per il TSS di più attività insieme. `training-plan` ha scope e audience propri (`training-plan`, `metrica-training-plan`) e il token di sessione del gateway li porta insieme a quelli esistenti.
**Rationale:** Tutti i casi d'uso che richiedono soglie o TSS (calendario, aderenza, Dashboard, export) avvengono dentro una richiesta dell'utente; il matching, che gira nel consumer degli eventi, usa solo sport, giorno, durata e distanza. Non servono quindi eventi, outbox o migrazioni in `analytics` né un canale di servizio con segreti, e `analytics` resta l'unica fonte dei numeri.
**Alternatives considered:** eventi pubblicati da `analytics` con copia in lettura in `training-plan` (modifica `analytics` con outbox e migrazione, duplica soglie personali, rischi di ordine e divergenza, lavoro molto maggiore); canale di servizio `client_credentials` come ingestion→identity (tocca `identity` e `analytics` e gestisce segreti per un bisogno che oggi non esiste).
**Consequences:** Se `analytics` non risponde, aderenza e carico pianificato degradano al volume con il motivo dichiarato (REQ-004, REQ-028). Le sessioni esistenti dovranno rifare l'accesso per avere il nuovo scope. Il token vive al massimo 15 minuti e il consumer degli eventi non lo ha: nessuna logica che richiede `analytics` può stare nel consumer. Un endpoint batch nuovo in `analytics` entra nel suo contratto OpenAPI.

### DEC-002: Il TSS pianificato si calcola con funzioni pure nuove nella libreria `Metrica.Analytics.Formulas`
**Decision:** Si aggiungono a `Metrica.Analytics.Formulas` funzioni pubbliche e pure che calcolano il TSS di uno step costante da durata e intensità (stesso metodo e stessi esponenti di quelle da serie temporali), e `training-plan` le usa con un riferimento di progetto alla libreria; un test di parità le confronta con le funzioni esistenti su una serie sintetica a intensità costante.
**Rationale:** REQ-007 vuole lo stesso metodo del TSS svolto: con un'unica implementazione i due valori non divergono, e la libreria è pura (solo BCL) e già pensata per essere referenziata; le funzioni esistenti non cambiano risultato.
**Alternatives considered:** reimplementare la formula in `training-plan` (due implementazioni dello stesso metodo, rischio di divergenza, contro lo scopo di REQ-007); spostare le formule di carico in una libreria condivisa (refactoring ampio di una libreria con test e golden, fuori scopo).
**Consequences:** `analytics` guadagna funzioni e test nella libreria e `FORMULAS.md` viene aggiornato; `AlgorithmInfo.Version` e il golden restano invariati finché nessun risultato esistente cambia (da verificare nel task); `training-plan` dipende in compilazione da una libreria di `analytics` e la direzione di riferimento resta `training-plan → Formulas`.

### DEC-003: Il carico pianificato di uno step usa il metodo primario dello sport, con ripiego sulla FC come in analytics
**Decision:** Per ogni step il TSS pianificato si calcola con il metodo primario dello sport (potenza per la bici, ritmo per corsa e nuoto) se il target lo permette; altrimenti, se esiste un target di FC risolvibile (punto medio dell'intervallo o della zona) con FC massima e a riposo, con il TRIMP di Banister normalizzato come in `HeartRateLoad` (nuova funzione pura in `Formulas`, DEC-002; coefficienti per sesso se noto). Il metodo usato è dichiarato per step; se nessun metodo è applicabile, lo step è «non calcolabile» con il motivo e il totale del template è dichiarato parziale.
**Rationale:** È la stessa regola con cui `analytics` calcola il TSS svolto (`Compute`: primario, poi FC), quindi pianificato e svolto restano confrontabili anche per gli allenamenti a FC, molto frequenti per la corsa lenta.
**Alternatives considered:** solo metodi con fattore di intensità (gli allenamenti a sola FC restano senza carico e il confronto perde molti casi); tabella fissa zona di FC → intensità (conversione inventata, incoerente con il metodo di analytics).
**Consequences:** Servono FC massima e a riposo (e il sesso per i coefficienti) nel profilo; il punto medio dell'intervallo di FC è una stima più grossolana del dato reale e va dichiarata; il totale mescola metodi diversi, dichiarati uno per uno.

### DEC-004: Una tabella per aggregato, con alberi di step e struttura dei piani come documenti JSONB versionati
**Decision:** Template, allenamenti in calendario e piani sono tabelle con colonne normali e indicizzate per ciò che si filtra (utente, giorno, sport, stato, piano, versione di concorrenza); l'albero degli step e la struttura macrociclo/mesocicli/microcicli stanno in una colonna JSONB con `schema_version`. Esiti del matching e attività viste dal servizio sono tabelle normali.
**Rationale:** Gli alberi si leggono e si copiano sempre per intero (lo snapshot del calendario è la copia del documento) e non si interrogano dentro gli step; il calendario e il matching filtrano invece per giorno e sport.
**Alternatives considered:** tabelle normalizzate per step, mesocicli e microcicli (molti join per alberi annidati, tabelle parallele per gli snapshot, migrazioni e test più pesanti senza un'interrogazione che le giustifichi); piani normalizzati con allenamenti in JSONB (due stili nello stesso schema per un guadagno piccolo con al più 104 settimane).
**Consequences:** L'integrità interna dei documenti è garantita dal codice di validazione e non dal database; ogni documento porta `schema_version` e la sua evoluzione richiede codice di lettura per le versioni precedenti o una migrazione dei dati.

### DEC-005: Servizio più libreria pura di dominio `Metrica.TrainingPlan.Core`
**Decision:** Il codice sta in due progetti: `Metrica.TrainingPlan` (host: HTTP, EF Core, NATS, client di `analytics`, scrittura FIT con `Garmin.FIT.Sdk`) e `Metrica.TrainingPlan.Core` (logica pura: modello e validazione degli step, risoluzione dei target, calcolo di durata, distanza e carico, punteggio del matching, coerenza e avvisi dei piani, bozza generata, scrittura ICS). Il `Core` dipende solo dalla BCL e da `Metrica.Analytics.Formulas`, e un test di purezza lo verifica; ciascun progetto ha la propria suite di test.
**Rationale:** La logica che conta si prova senza database né rete, con casi e proprietà, come per `Formulas` in `analytics`; è il caso per cui l'architettura prevede più progetti.
**Alternatives considered:** un solo progetto (logica mescolata con EF, HTTP e NATS, purezza non verificabile); un terzo progetto per la scrittura FIT (un progetto in più per poche classi, l'SDK è già usato da `ingestion`).
**Consequences:** Un progetto e una suite in più nella soluzione e nella CI; i tipi del `Core` non conoscono EF e il servizio li mappa sui documenti JSONB (DEC-004); la scrittura FIT non è coperta dal test di purezza del `Core`.

### DEC-006: Calendario costruito in casa, senza librerie nuove, spostamento e copia con un'azione e un selettore di data
**Decision:** Il calendario del web è una griglia CSS con i componenti già in uso, nelle viste settimana e mese; spostare e copiare un allenamento avviene con un'azione sulla voce che apre un selettore di data, senza trascinamento e senza nuove dipendenze.
**Rationale:** Le convenzioni del web chiedono accessibilità, tastiera, uso a 375 px e bundle controllato; l'azione «sposta» serve comunque su telefono e il trascinamento non è nei requisiti.
**Alternatives considered:** libreria completa di calendario come FullCalendar (dipendenza pesante, stile e accessibilità da adattare); griglia in casa più libreria di trascinamento come dnd-kit (una dipendenza in più per un abbellimento rispetto all'azione «sposta»).
**Consequences:** Più codice di date, settimane e mesi da scrivere e testare, tutto in UTC; il trascinamento si può aggiungere in seguito senza cambiare dati e API.

### DEC-007: Nell'API lo sport si chiama `ride`, come nel contratto degli eventi e in `analytics`
**Decision:** I valori di sport di template, allenamenti e piani sono `run`, `ride`, `swim` e, solo per i template e gli allenamenti multisport, `multisport`; nel testo dei requisiti `bike` diventa `ride` (REQ-001, REQ-003).
**Rationale:** `ActivitySnapshot.Sport` e le API di `analytics` usano `ride`; un nome diverso obbligherebbe a una traduzione in ogni confronto del matching e in ogni lettura di soglie.
**Alternatives considered:** `bike` nell'API con mappatura (traduzione in più punti, rischio di errori silenziosi).
**Consequences:** Aggiornamento del solo testo dei requisiti; l'interfaccia mostra «Bici» nelle etichette tradotte.

### DEC-008: `training-plan` non pubblica eventi
**Decision:** Non si creano `WorkoutMatched`, `PlanChanged` né un outbox o relay in `training-plan`; README e `ARCHITECTURE/`, che oggi li citano come previsti, vengono corretti.
**Rationale:** Nessun servizio li consuma; l'outbox aggiungerebbe tabelle, relay, contratti e test senza un utente.
**Alternatives considered:** pubblicarli subito (lavoro e superficie di contratto senza consumatori).
**Consequences:** Se in futuro servono, si aggiungono con `Metrica.Messaging` e un nuovo contratto versionato.

### DEC-009: Identità del servizio
**Decision:** Il servizio ascolta su `127.0.0.1:5085`, usa schema e ruolo `training_plan` già creati dallo script di init, audience `metrica-training-plan` (`ApiAudiences.TrainingPlan`), scope `training-plan` in identity e nel BFF del gateway, e rotta `/api/training-plan/{**remainder}` con `PathRemovePrefix`, policy `session` e `ActivityTimeout` di 100 s.
**Rationale:** Segue il modello di `analytics`; la rotta eredita CSRF e inoltro delle credenziali senza codice.
**Alternatives considered:** nessuna.
**Consequences:** Si aggiornano gli elenchi fissi nei test di gateway e identity, `dev.ps1`, `dev.sh` e `docs/getting-started.md`; le sessioni esistenti devono rifare l'accesso.

### DEC-010: Consumo degli eventi sulle attività con le regole di `analytics`
**Decision:** Tre consumer durevoli (`ActivityStored`, `ActivityUpdated`, `ActivityRemoved`) con inbox, lock per (utente, fonte), ordine per `OccurredAt` troncato al microsecondo e lapidi, come in `analytics`; il servizio conserva solo i fatti utili al matching (id, fonte e id esterno, sport, inizio, durata in movimento e totale, distanza) e scarta lo stream.
**Rationale:** Riusa regole già provate con tutte le permutazioni di ordine; lo stream da 8 MiB non serve.
**Alternatives considered:** nessuna realistica, dato che le regole di ordine sono già un'invariante del sistema.
**Consequences:** Una tabella di attività viste con lapidi; dopo la ripubblicazione dello storico gli abbinamenti convergono.

### DEC-011: Endpoint batch del TSS svolto in `analytics`
**Decision:** `analytics` espone una lettura di sola lettura per un elenco di id di attività (massimo 100) che restituisce TSS e metodo; le attività sconosciute o di altri utenti sono omesse.
**Rationale:** Evita una chiamata per attività nella lettura del calendario e dell'aderenza (DEC-001).
**Alternatives considered:** una chiamata per attività (troppo lenta con REQ-044); `/summaries` (aggregato per settimana, non per attività).
**Consequences:** Una modifica additiva al contratto OpenAPI di `analytics` e alla sua suite di test.

### DEC-012: Concorrenza ottimistica con versione intera ed ETag
**Decision:** Ogni risorsa modificabile ha una colonna di versione intera incrementata a ogni modifica; le letture restituiscono l'ETag e le modifiche richiedono `If-Match`; una versione diversa risponde 409.
**Rationale:** Soddisfa REQ-043 con un meccanismo comprensibile per client e test.
**Alternatives considered:** `xmin` di PostgreSQL (dettaglio interno del motore); nessun controllo (modifiche perse).
**Consequences:** I client del web inviano `If-Match`; il matching manuale e le modifiche del calendario usano lo stesso meccanismo.

### DEC-013: Tolleranze del matching di partenza
**Decision:** Un'attività è candidata a un allenamento a sport singolo dello stesso sport e giorno UTC se durata in movimento o distanza stanno entro ±30% del pianificato; il punteggio è 1 meno lo scarto relativo minore; a parità decide un ordine stabile (orario di inizio, poi id). I valori stanno in un solo punto del `Core` e il piano li dichiara.
**Rationale:** Regole semplici, deterministiche e testabili in assenza del PoC `matching.ts`.
**Alternatives considered:** nessuna realistica senza il PoC.
**Consequences:** Sono valori di partenza, modificabili in un solo posto; se l'utente fornisce il PoC si confrontano i casi.

### DEC-014: La bozza del piano è generata da regole deterministiche
**Decision:** La bozza (REQ-020) è prodotta da regole deterministiche sul catalogo di fasi, solo dai dati della richiesta (gara, data, sport, ore e giorni disponibili); la risposta elenca le ipotesi usate.
**Rationale:** Trasparente, testabile e senza dati dell'atleta oltre a quelli inseriti.
**Alternatives considered:** un modello esterno o stime dal profilo e dallo storico (dati sensibili e risultati non verificabili).
**Consequences:** La bozza è una convenzione dichiarata e non una prescrizione.

### DEC-015: Il futuro nella Dashboard e nei confronti mostra solo il pianificato
**Decision:** Il carico svolto si legge da `analytics` fino a oggi (UTC); per i giorni e le settimane future la Dashboard e il confronto del piano mostrano solo il carico pianificato.
**Rationale:** `GET /load` e `GET /summaries` rifiutano un `to` nel futuro.
**Alternatives considered:** nessuna (vincolo di `analytics`).
**Consequences:** La settimana in corso mescola giorni svolti e giorni pianificati, e l'interfaccia lo dichiara.

### DEC-016: Esportazione FIT di un multisport come un file per segmento
**Decision:** Un allenamento multisport si esporta come un file FIT workout per segmento di sport; il primo task di esportazione verifica con l'SDK se il formato consente di meglio e riporta all'utente un'eventuale deviazione.
**Rationale:** Il FIT workout descrive un solo sport per file nell'uso corrente dei dispositivi (da verificare con l'SDK).
**Alternatives considered:** un solo file multisport (supporto dei dispositivi non verificabile senza dispositivo reale).
**Consequences:** L'interfaccia espone un download per segmento.

### DEC-017: Una sola migrazione iniziale, con approvazione dell'utente
**Decision:** Lo schema `training_plan` nasce con una sola migrazione `InitialTrainingPlanSchema`, creata solo dopo l'approvazione esplicita dell'utente sul suo elenco di operazioni e mai applicata con `dotnet ef database update`; si applica solo all'avvio in Development e nei test.
**Rationale:** Regola di lavoro del progetto e `migrations: approval` in `config.md`.
**Alternatives considered:** più migrazioni incrementali per task (più approvazioni e uno schema che cambia sotto i test).
**Consequences:** Il task dello schema precede i task che lo usano e contiene un punto di approvazione.

### DEC-018: Struttura del web per la nuova feature
**Decision:** Una feature `src/web/src/features/training-plan` con solo `index.ts` pubblico, composta in `app` e caricata in lazy come Analisi; client generato dall'OpenAPI (`gen:api:training-plan`, `training-plan.d.ts` committato); voci di navigazione per Dashboard, Libreria, Calendario e Piani; la sezione abbinamento nel dettaglio attività è iniettata come prop come per le metriche.
**Rationale:** Rispetta le regole ESLint sui confini tra feature e il budget del bundle iniziale.
**Alternatives considered:** nessuna.
**Consequences:** Estensione delle unioni tipizzate di `navItems.ts` e dei file i18n it/en.

### DEC-019: Un piano può avere sport principale `multisport`; il piano è ancorato a date relative alla gara
**Decision:** `plans.sport` ammette `run`, `ride`, `swim` e `multisport` (DEC-007 è esteso ai piani). Obiettivo (nome, data, tipo di gara) sta nel documento del piano; le colonne `goal_name` e `goal_date` ne ripetono nome e data per le liste. La struttura è espressa in settimane relative (microciclo 1…N) e si ancora a date reali in due modi: se c'è `goal_date`, la data di inizio è `goal_date` meno la durata totale; se c'è `start_date` (impostata da `apply`), le date sono quelle a partire da lì. Il controllo «il taper termina il giorno della gara» si fa solo quando almeno una delle due date è nota; senza date la validazione è strutturale (il taper è l'ultima fase prima della fase gara).
**Rationale:** Un piano per una gara di triathlon ha per sua natura più sport; senza ancoraggio il taper e l'avviso di gara passata non sarebbero verificabili.
**Alternatives considered:** piani solo a sport singolo (esclude il triathlon, che è in scope come allenamento multisport); data obbligatoria in ogni piano (impedisce di costruire una struttura prima di conoscere la gara).
**Consequences:** `PlanValidator` riceve le date note come parametro opzionale; l'applicazione al calendario richiede una data di inizio.

### DEC-020: Semantica dell'abbinamento manuale e della correzione
**Decision:** Un abbinamento manuale richiede lo stesso sport (mai multisport) e un'attività entro ±3 giorni UTC dal giorno dell'allenamento; non è limitato al giorno stesso. Le operazioni di correzione usano la versione (`If-Match`) della voce di calendario, che cresce a ogni cambio di stato dell'abbinamento. `PUT .../match` su una voce con un abbinamento lo sostituisce: la coppia precedente passa allo stato `dissolved` (non è riproposta in automatico); se l'attività era già abbinata a un'altra voce, quella voce perde l'abbinamento allo stesso modo. `GET /activities/{activityId}/match` restituisce l'abbinamento corrente e l'elenco dei candidati (voci di calendario dello stesso sport entro ±3 giorni, non multisport). Se una voce è spostata o modificata, un abbinamento automatico è rivalutato; uno manuale resta se lo sport è invariato e l'attività sta ancora entro ±3 giorni dal nuovo giorno, altrimenti è sciolto con il motivo. Questo precisa l'edge case sullo spostamento dei requisiti.
**Rationale:** L'atleta deve poter abbinare l'uscita fatta un giorno prima o dopo; il limite di ±3 giorni evita abbinamenti arbitrari; un solo token di concorrenza per aggregato (la voce) è semplice da usare per client e test.
**Alternatives considered:** solo lo stesso giorno (impedisce la correzione più utile); nessun limite di giorni (abbinamenti senza senso); versione propria dell'abbinamento (un secondo token per lo stesso aggregato).
**Consequences:** Il `Core` ha la transizione `OnEntryChanged`; la voce incrementa la versione anche per i cambi di stato automatici, quindi un client con una versione vecchia riceve 409 e ricarica.

### DEC-021: Endpoint Dashboard e regola del piano attivo
**Decision:** `GET /dashboard` risponde con la settimana UTC corrente (lunedì–domenica), le voci della settimana con stato e aderenza, carico pianificato della settimana, carico svolto fino a oggi (da `analytics`, se disponibile), aderenza di volume e di carico, i prossimi 5 allenamenti non svolti da oggi in poi e il piano attivo. Il piano attivo è quello con `start_date` impostata la cui finestra `[start_date, start_date + 7 × settimane)` contiene oggi; se più piani lo soddisfano, quello con `start_date` più recente; altrimenti assente.
**Rationale:** Dà alla Dashboard un contratto unico e deterministico, senza che il web ricomponga più chiamate.
**Alternatives considered:** composizione nel web con più chiamate (più richieste e logica duplicata); piano «attivo» scelto dall'utente (stato in più non richiesto).
**Consequences:** L'endpoint è un compito del backend (con proprio task e test); il web consuma solo il suo contratto più i dati CTL/ATL/TSB di `analytics`. Orizzonte dei prossimi allenamenti: i `upcoming` (massimo 5) guardano solo i **90 giorni** successivi a oggi (`DashboardService.UpcomingHorizonDays`); scelta confermata dall'utente il 2026-12-22, anche se non scritta nel testo originale della decisione. Non si aggiunge `plannedUntilToday`; documenti illeggibili: 500 `stored-document-invalid` come limite noto (degradazione per riga rinviata).

### DEC-022: Componenti grafici condivisi e curva di carico iniettata da `app`
**Decision:** `ChartFigure` e `TableDisclosure` (oggi in `features/analytics/display`) si spostano in `src/web/src/shared/ui` con i loro test, e `features/analytics` li importa da lì; la feature `analytics` esporta in `index.ts` un componente `FitnessCurveSection` (curva CTL/ATL/TSB per un intervallo dato) che `app` inietta come prop nella pagina Dashboard, come già avviene per `ActivityMetricsSection`; `features/training-plan` non importa nulla da `features/analytics`.
**Rationale:** Le regole ESLint vietano import tra feature e verso i file interni di un'altra feature; i due componenti sono generici (figura accessibile e tabella alternativa) e servono a entrambe, e la composizione in `app` è il modello già in uso.
**Alternatives considered:** duplicare i componenti in `training-plan` (due copie da mantenere allineate); costruire un secondo livello dati verso `analytics` dentro `training-plan` (duplica logica e accoppia le feature).
**Consequences:** Un piccolo refactoring di `analytics` (spostamento di file e test, nuova esportazione) dentro il task delle fondamenta del web.

### DEC-023: Forma del documento del piano periodizzato (campi aggiunti, durate di fase, ancoraggio)
**Decision:** Il documento del piano (JSONB, `schemaVersion` 1) ha, oltre ai campi di DEC-004/019: `Mesocycle.StartWeek` facoltativo (1-based; se presente deve valere 1 più le settimane precedenti, altrimenti errori `gap` o `overlap`), `TaperDays` (1–21, coerente con le settimane del taper) e `TaperReductionPercent` (30–70) solo sul taper, e `PlannedDayWorkout.Sport` come istantanea dello sport del modello. Durate consentite per fase (settimane, min–max, default): base 2–6 (4), sviluppo 2–6 (4), picco 1–3 (2), taper 1–3 (2 = 14 giorni), gara 1 (1), recupero 1–2 (1); sono una convenzione di progetto dichiarata nel codice, non una soglia di sicurezza. Ancoraggio: l'ultimo giorno del piano è il giorno della gara, quindi con `goal_date` la data di inizio è `goal_date − 7 × settimane + 1` (un giorno dopo la lettura letterale di DEC-019, che farebbe finire il taper il giorno prima della gara). Il tipo di gara è testo libero fino a 60 caratteri. Le frazioni di carico per fase sono valori di default del generatore (DEC-014), senza fonte esterna. Gli avvisi non contano un aumento dopo una settimana di scarico rispetto a quella di scarico ma all'ultima settimana normale.
**Rationale:** Servono per rendere verificabili AC-008, AC-009 e AC-010 con settimane intere; i requisiti non fissano durate né un catalogo di gare e non citano una fonte per le fasi.
**Alternatives considered:** inizio uguale a `goal_date` meno la durata alla lettera (il taper non finisce il giorno della gara); catalogo chiuso di tipi di gara (non richiesto, limita l'uso); durate di fase libere (nessun controllo di coerenza).
**Consequences:** Questi campi sono parte dello schema persistito in T15; il generatore di T08 usa `PlanValidator.ResolveStartDate` e le tabelle di `PhaseDefaults`.

### DEC-024: Alla rimozione dell'attività l'abbinamento è eliminato, non sciolto
**Decision:** Quando un'attività è rimossa (evento `ActivityRemoved`), la riga di `matches` che la riguarda, automatica o manuale, è **eliminata**; non diventa `dissolved` con motivo `activity-removed`. Restano le righe già `dissolved` per altri motivi (`athlete-dissolved`, `manual-replaced`, `activity-reassigned`, `entry-moved`, `sport-changed`). La voce di calendario torna «non svolta» e può avere un nuovo candidato automatico. `activity-removed` è quindi solo il codice di cambiamento restituito dal `Core`, mai un `dissolved_reason` persistito; T28 non deve aspettarselo.
**Rationale:** REQ-026 e AC-016 dicono che l'abbinamento «decade» e REQ-025 riserva `dissolved` al rifiuto dell'atleta. Una traccia `dissolved` alla rimozione dipenderebbe dall'ordine di arrivo degli eventi (se la rimozione precede il primo `ActivityStored` non esisterebbe alcuna riga da sciogliere), il che rompe AC-017; e bloccherebbe per sempre la riproposta se l'attività fosse ripubblicata. La semantica coincide con `MatchTransitions.ActivityRemoved` del `Core` (T06).
**Alternatives considered:** riga `dissolved` con `activity-removed` (dipende dall'ordine degli eventi e blocca la riproposta); conservare l'abbinamento su un fatto con lapide (la voce risulterebbe svolta senza attività).
**Consequences:** `matches.dissolved_reason` non contiene `activity-removed`; i fatti con lapide sono esclusi dalla lettura del calendario; i fatti con lapide e le righe `dissolved` non vengono mai ripulite (nessun tetto, come in `analytics`).
