# Requirements: Programmazione: servizio training-plan, allenamenti a step, calendario, piani periodizzati, matching e dashboard

## Goal

L'atleta pianifica i propri allenamenti di corsa, bici, nuoto e multisport: costruisce una libreria di allenamenti a step con intensità relative alle sue zone o soglie (o assolute), li mette in calendario, costruisce piani periodizzati (macrocicli, mesocicli e microcicli) anche a partire da una bozza generata dal servizio, vede ogni allenamento abbinato all'attività svolta con un indicatore di aderenza (volume e carico) e porta gli allenamenti sull'orologio o sul ciclocomputer (FIT workout) e il calendario in altre app (ICS). Una Dashboard riassume la settimana pianificata, l'aderenza e il carico. Ogni numero e ogni regola di pianificazione dichiara da dove viene e con quali limiti.

## Current state

- `training-plan` esiste solo come cartella con il README: nessun progetto .NET, nessuna migrazione, nessun evento in `Metrica.Contracts`. Sono già predisposti lo schema `training_plan` e il suo ruolo nello script di init del database, e il prefisso `training-plan.>` nello stream `EVENTS`.
- `activities` pubblica `ActivityStored`, `ActivityUpdated` e `ActivityRemoved` con outbox e può ripubblicare lo storico (ADR 0011). Un'attività ha un solo sport.
- `analytics` calcola zone, soglie (FTP e altre), TSS per attività e la curva CTL/ATL/TSB e le espone via API; non pubblica eventi (`MetricsUpdated` e `ThresholdsChanged` non esistono). Il suo giorno è il giorno UTC.
- `identity` non ha ruoli né l'evento `UserDeleted`. Il gateway non ha una rotta per `training-plan`.
- Il web ha Profilo, elenco e dettaglio attività, pagina Analisi e caricamento file; non ha Dashboard, calendario, libreria allenamenti né piani.
- Non esiste nel repository la scrittura di file FIT workout né di ICS.

## Target state

- Un servizio `training-plan` (schema `training_plan`) conserva template, allenamenti in calendario, piani periodizzati ed esiti del matching, ed espone le API dietro al gateway, protette come quelle degli altri servizi.
- Gli abbinamenti tra allenamenti a sport singolo e attività si mantengono aggiornati dagli eventi di `activities`, con correzione manuale dell'atleta.
- Zone e soglie dell'atleta e TSS svolto arrivano da `analytics`, che resta l'unica fonte del calcolo; `training-plan` non li ricalcola con una seconda implementazione.
- Il web ha Dashboard, Libreria allenamenti con editor degli step, Calendario, Piani e l'esito del matching nel dettaglio attività.

## Actors

- **Atleta:** costruisce template e piani, pianifica, corregge gli abbinamenti, esporta.
- **`activities`:** pubblica gli eventi sulle attività svolte.
- **`analytics`:** fonte di zone, soglie, TSS svolto e carico.
- **`training-plan`:** conserva la programmazione e calcola carico pianificato, abbinamenti e aderenza.
- **Gateway:** instrada, gestisce la sessione BFF e il CSRF.

## In scope

- Template di allenamento a sport singolo (corsa, bici, nuoto) e multisport, con step, ripetizioni annidate e target di intensità relativi e assoluti.
- Calendario: pianificare, spostare, copiare, modificare, cancellare, più allenamenti nello stesso giorno.
- Piani periodizzati: macrociclo, mesocicli, microcicli; catalogo di fasi; carico obiettivo per settimana; taper; avvisi di coerenza; bozza generata dal servizio, modificabile.
- Matching automatico con correzione manuale (confermare, cambiare, sciogliere) per gli allenamenti a sport singolo; aderenza per volume e carico.
- Carico pianificato (TSS) calcolato dagli step con le soglie dell'atleta, e confronto con il carico svolto.
- Esportazione in FIT workout (un allenamento) e in ICS (calendario).
- Web: Dashboard, Libreria allenamenti, Calendario, Piani, esito del matching nel dettaglio attività.
- ADR, aggiornamento di `ARCHITECTURE/` e dei README, `coverage.md`.

## Out of scope

- PWA offline, guscio nativo (Capacitor), notifiche, mappe.
- Ruolo allenatore, condivisione di piani e template tra utenti, libreria condivisa.
- Importazione di file esterni (FIT workout, ZWO e altri) ed esportazione in ZWO.
- Cancellazione dell'account e `UserDeleted` (limite noto, come in `analytics`).
- Fusi orari per atleta: il giorno è il giorno UTC.
- Matching degli allenamenti multisport: si pianificano ed esportano, non si abbinano e non hanno aderenza.
- Conformità step per step (tempo passato in zona per ogni step) e allineamento degli step sul tracciato.
- Sport diversi da corsa, bici e nuoto (forza, mobilità e altri).
- Aggiornamento retroattivo dal template al calendario e azione «aggiorna dal template».
- Adattamento automatico di un piano in base ai risultati svolti (piano adattivo).
- Sincronizzazione con Zepp o altri produttori; invio diretto dell'allenamento al dispositivo (solo il file).
- Prova con dispositivi reali del file FIT workout (resta un'azione dell'utente, da dichiarare).
- Ritmo corretto per pendenza e SWOLF.

## Functional and technical requirements

### Template e step
- **REQ-001:** L'atleta può creare, leggere, modificare e cancellare i propri template di allenamento. Un template ha nome, sport (`run`, `ride`, `swim` o `multisport`), descrizione facoltativa e una struttura di step.
- **REQ-002:** Uno step ha un tipo (riscaldamento, lavoro, recupero, defaticamento, altro) e una durata a tempo, a distanza o aperta (fine decisa dall'atleta). Più step possono essere raggruppati in un blocco ripetuto da 2 a 99 volte; i blocchi si annidano fino a 2 livelli.
- **REQ-003:** Uno step può avere un target di intensità **relativo** (una zona dell'atleta per FC, potenza o passo; oppure una percentuale di una soglia, un intervallo o un valore) e/o **assoluto** (intervallo minimo–massimo di FC, potenza, passo o velocità, con unità esplicita).
- **REQ-004:** Se uno step ha target relativo e la soglia o la zona dell'atleta esiste, il target usato è il relativo risolto in valori assoluti; se non esiste e c'è un target assoluto, si usa questo; se non c'è nessuno dei due, lo step è «non risolto» e la risposta lo dichiara con il motivo.
- **REQ-005:** Per il nuoto gli step sono a tempo o a distanza (metri) con target di passo per 100 m, relativo alla soglia di nuoto dell'atleta se esiste, assoluto altrimenti.
- **REQ-006:** Un template multisport è una sequenza ordinata di segmenti, ciascuno con il proprio sport (`run`, `ride` o `swim`) e i propri step, con segmenti di transizione a durata fissa; un segmento non può essere a sua volta multisport.
- **REQ-007:** Ogni template espone durata, distanza e carico pianificato (TSS) calcolati dagli step con le soglie dell'atleta. Il metodo di calcolo del TSS pianificato è lo stesso di `analytics` per l'attività svolta, in modo che i due valori siano confrontabili, e la risposta lo dichiara. Se un valore non è calcolabile (step aperti, soglie mancanti) la risposta lo indica con il motivo e non lo inventa.
- **REQ-008:** Le richieste non valide sono rifiutate con errori per campo e codici `type` leggibili dal client (stile degli errori di `analytics`): nome vuoto o troppo lungo, intervallo con minimo maggiore del massimo, unità incompatibile con lo sport, ripetizioni fuori limite, annidamento oltre il limite, step senza durata.

### Calendario
- **REQ-009:** L'atleta può pianificare un allenamento su un giorno (UTC), partendo da un template o da zero. L'allenamento in calendario è una **copia (snapshot)** del template: modificare o cancellare il template non cambia gli allenamenti già in calendario.
- **REQ-010:** L'atleta può modificare, spostare a un altro giorno, copiare e cancellare un allenamento in calendario; in un giorno possono esserci più allenamenti.
- **REQ-011:** Il calendario si legge per intervallo di date (massimo 366 giorni): per ogni voce restituisce l'allenamento, lo stato (pianificato, abbinato, non svolto se il giorno è passato e non c'è abbinamento), l'esito del matching e l'aderenza, e per ogni giorno e settimana il carico pianificato.
- **REQ-012:** Un allenamento in calendario porta, se generato da un piano, il riferimento al piano e alla fase.

### Piani periodizzati
- **REQ-013:** L'atleta può creare, leggere, modificare e cancellare piani periodizzati. Un piano ha nome, sport principale, obiettivo facoltativo (nome, data e tipo di gara) e una struttura gerarchica **macrociclo → mesocicli → microcicli**: il microciclo è una settimana di 7 giorni, il mesociclo ha da 1 a 6 microcicli, il piano al massimo 104 settimane.
- **REQ-014:** Ogni mesociclo ha una fase scelta da un catalogo: base, sviluppo, picco, taper (scarico pre-gara), gara, recupero. Ogni fase ha una durata e un carico di default, modificabili dall'atleta.
- **REQ-015:** Ogni microciclo ha un carico obiettivo (TSS settimanale e/o ore) e può essere marcato come settimana di scarico; l'atleta può modificare la progressione del carico.
- **REQ-016:** Il taper ha come default una riduzione del volume del 50% su 14 giorni, con intensità e frequenza invariate; durata (massimo 21 giorni) e riduzione (tra 30% e 70%) sono modificabili. I default sono dichiarati come convenzione sulla base di meta-analisi sul tapering, non come regola.
- **REQ-017:** Il servizio valida la coerenza del piano: mesocicli contigui senza sovrapposizioni né buchi, taper che termina il giorno della gara, fasi con durata consentita. Gli errori di coerenza bloccano il salvataggio.
- **REQ-018:** Il servizio emette **avvisi non bloccanti** per: aumento del carico tra settimane consecutive oltre il 10%, più di 4 settimane consecutive senza una di scarico, taper più corto di 7 giorni. Ogni avviso dichiara che è una convenzione di allenamento e non una soglia di sicurezza validata.
- **REQ-019:** L'atleta può inserire allenamenti (snapshot di template) nei giorni di un microciclo. Applicare un piano a una data di inizio genera le voci di calendario corrispondenti, con il riferimento al piano e alla fase. Riapplicare il piano è un'azione esplicita che sostituisce solo le voci future, non abbinate e non modificate a mano.
- **REQ-020:** Una **bozza generata** parte da obiettivo (gara, data, sport), ore disponibili per settimana e giorni di allenamento, e produce un piano con la stessa struttura del catalogo. La bozza è un'anteprima non salvata fino alla conferma dell'atleta, è modificabile e porta l'elenco delle ipotesi e dei valori usati. Non usa dati che l'atleta non ha inserito per la bozza e non dà indicazioni mediche.
- **REQ-021:** Per ogni settimana del piano si confronta il carico pianificato (TSS) con il TSS svolto letto da `analytics`, e si mostra l'aderenza settimanale.

### Matching e aderenza
- **REQ-022:** Il servizio consuma `ActivityStored`, `ActivityUpdated` e `ActivityRemoved` in modo idempotente e commutativo (ordine per `OccurredAt` della busta, come in `analytics`) e aggiorna gli abbinamenti nella stessa transazione dell'applicazione dell'evento.
- **REQ-023:** Un'attività è candidata a un allenamento a sport singolo se ha lo stesso sport, lo stesso giorno UTC e una durata o una distanza compatibili entro una tolleranza documentata. Tra più candidati il servizio sceglie in modo deterministico quello con il punteggio migliore; a parità, per ordine stabile.
- **REQ-024:** Un'attività è abbinata al più a un allenamento e un allenamento ad al più un'attività.
- **REQ-025:** Un abbinamento ha uno stato: **automatico**, **manuale** (scelto o confermato dall'atleta) o **sciolto** (rifiutato dall'atleta). L'atleta può confermare un abbinamento automatico, sostituirlo con un'altra attività dello stesso sport entro ±3 giorni UTC dal giorno dell'allenamento e sciogliere un abbinamento. Un abbinamento manuale o sciolto non è modificato dai ricalcoli automatici.
- **REQ-026:** Se l'attività abbinata è rimossa, l'abbinamento decade (anche se manuale) e l'allenamento torna «non svolto» salvo un nuovo candidato per un abbinamento automatico. Se l'attività è aggiornata, un abbinamento automatico è rivalutato e uno manuale è mantenuto; l'aderenza si ricalcola.
- **REQ-027:** Gli allenamenti multisport non sono abbinati: lo stato e l'esito dichiarano «non abbinabile» con il motivo.
- **REQ-028:** L'aderenza di un abbinamento riporta volume (durata svolta/pianificata e distanza svolta/pianificata, in percentuale) e carico (TSS svolto, letto da `analytics`, su TSS pianificato). Se il TSS pianificato o svolto non è disponibile (soglie mancanti o attività non ancora calcolata) l'aderenza si riduce al volume e dichiara il motivo.
- **REQ-029:** Il tracciato dell'abbinamento è consultabile dall'atleta (quale regola ha dato quell'esito, con punteggio e tolleranze) e il dettaglio attività mostra l'allenamento abbinato con la possibilità di correggerlo.

### Esportazione
- **REQ-030:** L'atleta esporta un allenamento a sport singolo (template o voce di calendario) in **FIT workout**: step, ripetizioni e durate; i target relativi sono convertiti in valori assoluti con le soglie al momento dell'esportazione. Gli step non risolti sono esportati senza target e la risposta (o l'interfaccia) lo segnala.
- **REQ-031:** Un allenamento multisport si esporta come un file FIT workout per segmento di sport.
- **REQ-032:** L'atleta esporta il calendario di un intervallo (massimo 366 giorni) in **ICS**: un evento di giorno intero per allenamento, con titolo, descrizione (sport, durata, distanza, carico pianificato) e UID stabile. I testi sono sanificati contro l'iniezione di righe e di proprietà ICS.

### Interfaccia web
- **REQ-033:** **Libreria allenamenti:** elenco dei template con filtro per sport, editor degli step (aggiunta, ordine, ripetizioni, target relativo e assoluto) con anteprima del profilo di intensità, esportazione e pianificazione su una data.
- **REQ-034:** **Calendario:** vista a settimana e a mese, spostamento e copia degli allenamenti, stato e aderenza di ogni voce, carico pianificato per giorno e settimana, esportazione ICS.
- **REQ-035:** **Piani:** elenco, editor della struttura macrociclo/mesociclo/microciclo con anteprima del carico, avvisi di coerenza, creazione e conferma della bozza generata, applicazione al calendario e confronto tra carico pianificato e svolto.
- **REQ-036:** **Dashboard:** settimana corrente pianificata con aderenza, prossimi allenamenti, carico svolto della settimana e curva CTL/ATL/TSB letta da `analytics`, stato dell'eventuale piano attivo.
- **REQ-037:** **Dettaglio attività:** mostra l'allenamento abbinato, lo stato e l'aderenza, e permette di confermare, cambiare o sciogliere l'abbinamento.
- **REQ-038:** Le pagine hanno tabelle accessibili alternative ai grafici, uso da tastiera, stati di caricamento, vuoto ed errore, testi in italiano e inglese, layout utilizzabile su telefono e desktop; i limiti (giorno UTC, multisport senza matching, avvisi come convenzioni) sono dichiarati dove servono.

### Sicurezza, dati e qualità
- **REQ-039:** Ogni risorsa appartiene a un utente ed è accessibile solo a lui. Una risorsa di un altro utente risponde come una inesistente (404).
- **REQ-040:** Le API richiedono l'autenticazione JWT come quelle degli altri servizi, hanno una rotta nel gateway con sessione BFF e CSRF, e un'audience dedicata.
- **REQ-041:** Nessun dato personale o di salute (soglie, FC, potenza, peso, id utente) compare in log, messaggi di errore o file di repository; un test di privacy lo verifica (come in `analytics`, compreso il filtro dei log di EF).
- **REQ-042:** Sono imposti limiti: 500 template per utente, 200 step totali per template, 50 piani per utente, 104 settimane per piano, 5000 voci di calendario per utente; superati, la richiesta è rifiutata con errore chiaro.
- **REQ-043:** Le modifiche concorrenti alla stessa risorsa sono rilevate con una versione (concorrenza ottimistica) e rifiutate con un conflitto 409.
- **REQ-044:** La lettura del calendario di un mese con 100 voci risponde in meno di 300 ms su dati sintetici in locale; la lettura di un piano di 52 settimane in meno di 300 ms.
- **REQ-045:** I test usano solo dati sintetici.
- **REQ-046:** Il servizio ha schema `training_plan` e ruolo dedicato, con le migrazioni approvate dall'utente (mai applicate con `dotnet ef database update`).
- **REQ-047:** La documentazione è aggiornata: ADR per la programmazione, `ARCHITECTURE/` (servizi, comunicazione, dati, frontend), `README.md` (stato e roadmap) e `coverage.md` con la mappa requisito/accettazione/implementazione/test.

## Acceptance scenarios

### AC-001: Template a step con ripetizioni
- **Given** un atleta autenticato
- **When** crea un template di corsa con riscaldamento di 10 minuti, un blocco di 5 ripetizioni (3 minuti di lavoro in zona 4, 2 minuti di recupero) e defaticamento di 10 minuti
- **Then** il template è salvato e la lettura restituisce la stessa struttura, con durata totale 45 minuti e il carico pianificato calcolato con le soglie dell'atleta

### AC-002: Precedenza del relativo sull'assoluto
- **Given** uno step con target «95% della soglia» e un intervallo assoluto, e un atleta con soglia nota
- **When** si legge lo step risolto
- **Then** il valore usato è quello relativo risolto e la risposta dichiara che deriva dalla soglia

### AC-003: Soglia mancante
- **Given** uno step con solo target relativo e un atleta senza la soglia corrispondente
- **When** si legge il template
- **Then** lo step è «non risolto» con il motivo, e durata e distanza sono calcolati mentre il carico pianificato è dichiarato non calcolabile

### AC-004: Template non valido
- **Given** un template con ripetizioni a 100, minimo maggiore del massimo o annidamento a 3 livelli
- **When** si invia la richiesta
- **Then** è rifiutata con errori per campo e codici `type`

### AC-005: Multisport
- **Given** un template triathlon con nuoto, transizione, bici, transizione e corsa
- **When** lo si salva e lo si pianifica
- **Then** ha durata e carico pianificato come somma dei segmenti e, se abbinato, risponde «non abbinabile» con il motivo

### AC-006: Il calendario è uno snapshot
- **Given** un allenamento pianificato da un template
- **When** il template è modificato o cancellato
- **Then** l'allenamento in calendario resta invariato

### AC-007: Calendario per intervallo
- **Given** tre allenamenti in tre giorni, di cui uno nello stesso giorno di un altro
- **When** si legge il calendario della settimana
- **Then** le voci sono tutte presenti con stato, carico pianificato per giorno e totale settimanale, e un intervallo oltre 366 giorni è rifiutato

### AC-008: Piano periodizzato valido
- **Given** una gara tra 16 settimane
- **When** l'atleta costruisce un piano con base, sviluppo, picco e taper di 14 giorni che termina il giorno della gara
- **Then** il piano è salvato e restituisce la gerarchia macrociclo, mesocicli e microcicli con il carico per settimana

### AC-009: Piano incoerente
- **Given** un piano con un buco di una settimana tra due mesocicli o un taper che non termina alla gara
- **When** si salva
- **Then** è rifiutato con l'errore di coerenza

### AC-010: Avvisi di carico
- **Given** un piano con un aumento del 25% tra due settimane e 6 settimane consecutive senza scarico
- **When** si salva
- **Then** il piano è salvato e la risposta contiene gli avvisi, ciascuno dichiarato come convenzione e non come soglia di sicurezza

### AC-011: Bozza generata
- **Given** gara, data, sport, ore settimanali e giorni disponibili
- **When** si chiede la bozza
- **Then** la risposta è un'anteprima non salvata con la struttura completa e l'elenco delle ipotesi, e dopo la conferma e una modifica dell'atleta il piano salvato contiene la modifica

### AC-012: Applicazione di un piano al calendario
- **Given** un piano con allenamenti nei microcicli
- **When** lo si applica a una data di inizio
- **Then** le voci di calendario sono generate con riferimento a piano e fase, e riapplicandolo sono sostituite solo le voci future non abbinate e non modificate a mano

### AC-013: Matching automatico
- **Given** un allenamento di corsa pianificato per un giorno
- **When** arriva `ActivityStored` di una corsa dello stesso giorno con durata compatibile
- **Then** l'allenamento è abbinato in modo automatico e l'aderenza riporta volume e carico

### AC-014: Due candidati
- **Given** un allenamento e due corse nello stesso giorno, una compatibile e una molto più breve
- **When** gli eventi arrivano in ordine qualunque
- **Then** l'esito è sempre lo stesso e il candidato compatibile è abbinato

### AC-015: Correzione manuale non sovrascritta
- **Given** un abbinamento automatico
- **When** l'atleta lo cambia con un'altra attività e poi arriva un `ActivityUpdated`
- **Then** l'abbinamento manuale è mantenuto, e dopo che l'atleta lo scioglie un ricalcolo non lo ripropone

### AC-016: Cancellazione dell'attività
- **Given** un abbinamento, automatico o manuale
- **When** arriva `ActivityRemoved` dell'attività
- **Then** l'abbinamento decade e l'allenamento torna non svolto (o abbinato a un altro candidato se automatico)

### AC-017: Eventi duplicati e fuori ordine
- **Given** gli stessi eventi consegnati due volte e in ordine invertito
- **When** il servizio li applica
- **Then** lo stato finale degli abbinamenti è identico a quello con l'ordine corretto

### AC-018: Aderenza senza soglie
- **Given** un abbinamento per un atleta senza soglie
- **When** si legge l'aderenza
- **Then** riporta solo il volume e il motivo per cui il carico non è disponibile

### AC-019: Esportazione FIT
- **Given** un template di bici con target relativi a FTP e un atleta con FTP nota
- **When** lo si esporta
- **Then** il file è un FIT workout valido (intestazione e CRC corretti) con step e ripetizioni, e i target sono in watt assoluti; per uno step non risolto il file non ha target e l'interfaccia lo segnala

### AC-020: Esportazione multisport
- **Given** un template multisport
- **When** lo si esporta
- **Then** si ottiene un file per segmento di sport

### AC-021: Esportazione ICS
- **Given** una settimana con più allenamenti, uno con titolo contenente un ritorno a capo e un `;`
- **When** si esporta l'ICS
- **Then** il file contiene un evento di giorno intero per allenamento con UID stabile e testi sanificati, e rigenerandolo gli UID non cambiano

### AC-022: Isolamento tra utenti
- **Given** due utenti con template, piani e voci di calendario
- **When** un utente richiede, modifica o cancella una risorsa dell'altro
- **Then** la risposta è 404 e nulla cambia

### AC-023: Concorrenza e limiti
- **Given** due modifiche concorrenti dello stesso template, e un utente al limite di 500 template
- **When** la seconda modifica parte dalla versione vecchia, e l'utente ne crea un altro
- **Then** la prima risponde 409 e la seconda è rifiutata con errore chiaro

### AC-024: Privacy
- **Given** richieste che creano, leggono ed esportano allenamenti con soglie sintetiche
- **When** si esaminano log e messaggi di errore
- **Then** non compaiono soglie, valori fisiologici né identificatori dell'utente

### AC-025: Interfaccia libreria e calendario
- **Given** un atleta nel web
- **When** crea un template con l'editor, lo pianifica, lo sposta di giorno e lo esporta
- **Then** il calendario mostra l'allenamento nella nuova data con il carico pianificato, il file FIT e quello ICS si scaricano, e tutto è fruibile da tastiera

### AC-026: Interfaccia piani e Dashboard
- **Given** un atleta con un piano applicato e alcune attività abbinate
- **When** apre Piani e Dashboard
- **Then** vede il confronto settimanale tra carico pianificato e svolto, la settimana corrente con aderenza e la curva CTL/ATL/TSB di `analytics`

### AC-027: Interfaccia nel dettaglio attività
- **Given** un'attività abbinata a un allenamento
- **When** l'atleta apre il dettaglio e sposta l'abbinamento su un altro allenamento dello stesso sport
- **Then** il dettaglio mostra il nuovo allenamento con stato manuale, e l'allenamento precedente risulta non svolto

### AC-028: Prestazioni
- **Given** dati sintetici con 100 voci di calendario in un mese e un piano di 52 settimane
- **When** si leggono calendario e piano in locale
- **Then** ciascuna lettura risponde in meno di 300 ms

## Constraints

- Flusso PFlow: `commit_policy` manuale, nessun push senza conferma esplicita, nessun `Co-Authored-By` nei commit; migrazioni solo con approvazione esplicita e mai con `dotnet ef database update`.
- Un solo `dotnet` alla volta; i test di IntegrationTests con `Sync__Enabled=false`; con il servizio analytics locale acceso la build usa `--artifacts-path` dentro il repository; Docker Desktop acceso per Testcontainers.
- Nessun segreto né dato personale o di salute in log, chat o file; test con dati sintetici.
- Riuso e non duplicazione: zone, soglie e TSS svolto vengono da `analytics`, e gli eventi sulle attività da `activities`. Il modo di leggere le soglie (evento, API o altro) è una decisione del piano.
- Un'attività ha un solo sport; il giorno è il giorno UTC; Metrica resta a un solo atleta per piano (nessun ruolo allenatore).
- I numeri di riferimento sulla periodizzazione (tapering, progressione) sono convenzioni dichiarate con fonte, non regole mediche.
- Test instabili noti in CI (non bloccanti): chiavi di sviluppo di identity, porta occupata nei test d'integrazione, timeout NATS alla chiusura di un test di Activities.

## Edge cases

- Attività svolta a cavallo della mezzanotte UTC: appartiene al giorno UTC dell'inizio; il limite è dichiarato nell'interfaccia.
- Due allenamenti dello stesso sport nello stesso giorno e due attività: abbinamento deterministico e correggibile.
- Evento di un'attività che arriva prima della creazione dell'allenamento: l'abbinamento si calcola alla creazione o allo spostamento dell'allenamento.
- Allenamento spostato a un altro giorno dopo l'abbinamento automatico: l'abbinamento automatico è rivalutato; quello manuale è mantenuto se lo sport è invariato e l'attività sta entro ±3 giorni UTC dal nuovo giorno, altrimenti è sciolto con il motivo (DEC-020).
- Piano con gara già passata o inizio nel passato: ammesso, con avviso.
- Soglie dell'atleta che cambiano dopo la pianificazione: carico pianificato e target esportati usano le soglie correnti alla lettura o all'esportazione.
- Template con step «aperti» (fine decisa dall'atleta): durata e carico non calcolabili.
- Cancellazione di un template usato da un piano: gli allenamenti già in calendario o nel piano sono snapshot e restano.
- Ripubblicazione dello storico da `activities`: gli abbinamenti convergono allo stesso stato.

## Assumptions

- `analytics` espone, o può esporre senza modificare il suo modello di calcolo, zone, soglie e TSS svolto per utente; il piano verifica e decide come.
- I numeri nei default (taper 50% su 14 giorni, avviso del 10%, scarico dopo 4 settimane, limiti di quantità e prestazioni) sono scelte di partenza, modificabili in piano e verificate con l'utente.
- Il formato FIT workout può rappresentare step, ripetizioni e target relativi o assoluti per i tre sport; il piano ne verifica la specifica prima di fissare il tracciato.
- Il caso del PoC `matching.test.ts` serve da riferimento per i test del matching se è disponibile; altrimenti i casi sono scritti dai requisiti.

## Open questions

- Nessuna aperta oltre alle assunzioni sopra, da confermare in revisione: comportamento di «riapplica piano» (REQ-019), un file FIT per segmento multisport (REQ-031), default numerici (REQ-016, REQ-018, REQ-042).
