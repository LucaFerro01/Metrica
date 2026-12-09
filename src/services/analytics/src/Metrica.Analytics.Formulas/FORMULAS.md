# Formule di analytics: fonti, soglie e scelte (per l'ADR)

Libreria `Metrica.Analytics.Formulas`: funzioni pure, solo BCL (DEC-008). Versione dell'algoritmo: `AlgorithmInfo.Version = 1`; va incrementata a ogni modifica che può cambiare un risultato (formule, soglie delle anomalie, tabelle di zone). Ogni risultato (`MetricResult<T>`) porta valore, metodo, motivo di omissione, anomalie e `AlgorithmVersion`.

## Regole comuni sulle serie

- Il campione *i* vale fino al campione *i+1* (tenuta a ordine zero); l'ultimo non ha durata. Nessun campionamento a 1 Hz assunto: si usano gli scarti reali di tempo.
- **Pausa**: scarto > 30 s (`MaxGapSeconds`, pari alla finestra della NP). L'intervallo è escluso da zone, NP, carico, distanza e record; anomalia `pause` (conteggio, primo/ultimo istante, secondi).
- Istanti che tornano indietro: intervallo scartato, anomalia `time-not-monotonic`. Scarto 0: nessuna durata.
- Valore nullo: campione mancante, escluso senza anomalia. Colonna assente o tutta nulla: `missing-stream`.
- Valore fuori scala: intervallo scartato (non limitato), anomalia `out-of-range`. Nel risultato solo tipo, conteggio e istanti, mai i valori.
- Omissioni (REQ-013, nessuna stima silenziosa): `missing-stream`, `missing-threshold`, `invalid-threshold`, `unsupported-sport`, `missing-distance`, `insufficient-data`, `invalid-limits`, `invalid-input`.

## Soglie delle anomalie (`AnomalyRules`)

| Grandezza | Intervallo valido | Motivazione |
|---|---|---|
| FC | 30–240 bpm | sotto 30 è un'interruzione del sensore (spesso 0); sopra 240 è un artefatto |
| Potenza | 0–2500 W | negativa = errore; oltre 2500 W supera gli sprint dei professionisti (~2000 W) |
| Velocità corsa | 0–12,5 m/s | oltre il picco di Bolt (12,4 m/s) |
| Velocità nuoto | 0–3,0 m/s | oltre il ritmo medio del record dei 50 m sl (~2,4 m/s) con la spinta |
| Velocità bici e altri sport | 0–30 m/s | 108 km/h: oltre le discese più veloci su strada (~28 m/s); serve ai salti di posizione |
| Fermo (non in movimento) | corsa < 0,5 m/s, nuoto < 0,2 m/s | escluso dal ritmo e dal carico, senza anomalia |
| Quota | −500…9000 m | dal Mar Morto all'Everest |
| Salto di quota | \|Δquota\| > 10 m/s × max(Δt, 1 s) | velocità verticale non plausibile (baro/GPS): la differenza non conta, la quota successiva è il nuovo riferimento; anomalia `altitude-jump` |
| Salto di posizione | velocità implicita (haversine/Δt) > massimo dello sport, o coordinata NaN / fuori da ±90° e ±180° | spostamento GPS non fisico; l'intervallo è scartato, anomalia `position-jump` |
| FC sopra la FC massima del profilo | — | nel carico x è limitato a 1; anomalia `heart-rate-above-max` |

Dislivello: nessuna soglia di rumore né livellamento (il rumore del GPS lo sovrastima).

## Zone (REQ-010)

Limite inferiore incluso, superiore escluso; il valore sul limite sta nella zona superiore; la Z1 parte da 0 e l'ultima è aperta. Limiti = `soglia × pct / 100` con percentuali intere (nessun errore di arrotondamento sui bordi). Sostituzione dei limiti: N−1 limiti finiti, positivi, strettamente crescenti, nell'unità del modello; metodo `custom`.

- **FC**: Karvonen (Karvonen, Kentala, Mustala, 1957), 5 zone sulla riserva (FC max − FC a riposo), limiti 60/70/80/90% (`hr-karvonen-5`).
- **Potenza**: Coggan (Allen e Coggan, *Training and Racing with a Power Meter*), 7 zone sull'FTP, limiti 55/75/90/105/120/150% (`power-coggan-7`).
- **Ritmo corsa**: 5 zone sul ritmo di soglia, limiti 129/114/106/99% del ritmo di soglia, adattamento a 5 zone delle zone di ritmo di Friel (*The Triathlete's Training Bible*) (`run-pace-friel-5`).
- **Nuoto**: stesse percentuali sul ritmo CSS (Wakayoshi et al., 1992). Non esiste una tabella unica pubblicata: scelta del progetto (`swim-pace-css-5`).
- I limiti delle zone di ritmo sono **velocità in m/s** (soglia di ritmo → velocità = 1000/ritmo s/km, 100/ritmo s/100 m).
- Tempo nelle zone: somma delle durate degli intervalli validi per zona.

## Carico (REQ-011, REQ-012)

La durata del TSS è la durata attiva (pause, fermi e valori scartati esclusi).

- **Potenza (bici)**, `power-np-coggan`: media mobile a 30 s sulla linea del tempo attiva (le pause sono tolte, come fa WKO), calcolata in modo esatto sul segnale a tratti costanti con finestre a passo di 1 s a partire dal secondo 30; NP = radice quarta della media della quarta potenza; IF = NP/FTP; TSS = durata_s × NP × IF / (FTP × 3600) × 100. Con meno di 30 s attivi: `insufficient-data`.
- **Corsa**, `pace-run-rtss`: rTSS = durata_h × IF² × 100, IF = velocità media in movimento / velocità di soglia (da s/km). **Senza correzione per la pendenza**: non c'è il ritmo normalizzato di grado (NGP) perché manca la pendenza; sottostima i percorsi in salita e sovrastima le discese (Coggan/TrainingPeaks per la formula).
- **Nuoto**, `pace-swim-stss`: sTSS = durata_h × IF³ × 100, IF = velocità media in movimento / velocità CSS (da s/100 m); cubico perché la resistenza idrodinamica cresce col cubo della velocità (Coggan/TrainingPeaks; CSS: Wakayoshi et al., 1992; ritmo CSS come in Swim Smooth).
- **FC**, `hr-banister-trimp` (`-male`, `-female`): TRIMP di Banister (1991) = Σ minuti × x × a × e^(b·x), x = (FC − riposo)/(max − riposo) in [0, 1]; a = 0,64, b = 1,92 (uomini), a = 0,86, b = 1,67 (donne). hrTSS = TRIMP / TRIMP di un'ora a x = 0,85 × 100: convenzione del progetto (la FC di soglia non è nel profilo). Sesso non indicato: coefficienti degli uomini, metodo `hr-banister-trimp` senza suffisso.
- **Scelta del metodo** (`LoadFormulas.Compute`): bici da potenza+FTP, corsa da ritmo+soglia, nuoto da ritmo+CSS; se omesso (o sport `other`) si ripiega sulla FC con FC massima e a riposo e il motivo del metodo primario è in `PrimaryOmittedReason`; senza nemmeno la FC il risultato è omesso con il motivo del metodo primario.
- **Ritmo per 100 m** (`swim-pace-per-100m`): durata in movimento / distanza × 100; solo nuoto.

## Distanza ricostruita (`Distance`, DEC-009)

Lo stream non ha la distanza cumulativa: si ricostruisce per campione (0 al primo, mai decrescente), con i tratti continui (`SegmentIds`).

- **`haversine`** dalla posizione: distanza sulla sfera di raggio medio terrestre **6.371.008,8 m** (IUGG, R1); 1° di latitudine = 111.195,08 m; errore della sfera sull'ellissoide sotto lo 0,5%. Un campione senza posizione è saltato e si misura dal precedente valido.
- **`speed-integration`** se la posizione manca (o non ha alcun intervallo utilizzabile): Σ velocità × scarto reale di tempo, tenuta a ordine zero; un intervallo senza velocità interrompe il tratto, senza anomalia; velocità fuori da 0…massimo dello sport (`out-of-range`) scartata.
- Altrimenti omessa: `missing-distance` (né posizione né velocità), `missing-stream` (senza tempi), `invalid-input` (lunghezze diverse), `insufficient-data` (tutto scartato).
- Pause (> 30 s), istanti all'indietro, scarto 0: come nelle regole comuni (lo scarto 0 non dà distanza né interruzione).
- **Salti di posizione**: se la velocità implicita supera il massimo dello sport (corsa 12,5, nuoto 3,0, bici e altri 30 m/s) l'intervallo è scartato e il punto successivo diventa il riferimento; coordinate NaN o fuori intervallo: il campione è saltato. Anomalia `position-jump` con conteggio e istanti, mai le coordinate.

## Record di miglior sforzo (`BestEfforts`, REQ-014)

Chiavi stabili per `best_efforts` (PK `activity_id, kind, window_key`, varchar(16)):

| Sport | `kind` | `window_key` | Valore |
|---|---|---|---|
| Bici | `power` | `5s`, `1min`, `5min`, `20min`, `60min` | watt medi |
| Corsa | `time` | `1km`, `5km`, `10km`, `half` (21097,5 m), `marathon` (42195 m) | secondi |
| Nuoto | `time` | `100m`, `400m`, `1500m` | secondi |

- Ogni record riporta valore e indici (`StartIndex`: ultimo campione non successivo all'inizio; `EndIndex`: primo non precedente alla fine), metodo (`best-power-sliding-window`, `best-time-sliding-window`), anomalie e `AlgorithmVersion`. Altri sport: nessun record.
- **Regola delle pause**: una finestra è fatta di tempo continuo e valido. Non attraversa pause (> 30 s), istanti all'indietro, valori mancanti o fuori scala, salti di posizione: il tempo di pausa non è mai tempo di sforzo e un record non si compone di tratti separati (scelta del progetto, più severa della linea del tempo attiva usata per la NP). Un dropout del sensore di potenza interrompe quindi la finestra (non si assume zero).
- **Potenza**: media pesata sul tempo su finestre di durata esatta, con gli scarti reali (nessun 1 Hz). Il segnale è costante a tratti: la media in funzione dell'inizio è lineare a tratti, quindi il massimo è esatto provando gli inizi sui confini dei campioni e (confine − durata). Parità: primo istante.
- **Tempo su distanza**: per ogni campione di partenza, la fine è il primo campione in cui la distanza cumulativa raggiunge quella del record, con interpolazione lineare nell'ultimo intervallo; gli inizi sono i campioni (errore sotto lo scarto di campionamento). Usa la distanza di `Distance`; se omessa, tutti i record su distanza sono omessi con il suo motivo (`missing-distance`, …).
- Omissioni: `missing-stream` (senza potenza), `missing-distance`, `insufficient-data` (nessun tratto continuo abbastanza lungo: attività più corta della finestra o spezzata dalle pause).

## Carico di forma: CTL, ATL, TSB (`Fitness`, REQ-015, DEC-017)

- **Carico giornaliero** = somma dei TSS delle attività del giorno UTC (il TSS per attività è già calcolato; la conversione dal fuso al giorno UTC è del chiamante). Giorni senza attività: carico 0.
- **Media mobile esponenziale** (metodo `ctl-atl-ema-1-over-n`): `ctl_t = ctl_{t-1} + (load_t − ctl_{t-1}) / N_ctl`, `atl_t = atl_{t-1} + (load_t − atl_{t-1}) / N_atl`, con N_ctl = 42 e N_atl = 7 predefiniti. Si usa il fattore **`1/N`** e non `1 − exp(−1/N)`: è la definizione di TrainingPeaks/WKO (Coggan) con cui nascono CTL e ATL, quindi i valori sono confrontabili con quelli noti all'atleta e riproducibili a mano; il fattore esatto differisce di poco (N = 42: 0,02381 contro 0,02353). Con carico costante L: `ctl_t = L·(1 − (1 − 1/N)^(t+1))`; con un impulso L al giorno 0: `ctl_t = L/N·(1 − 1/N)^t`.
- **TSB** del giorno t = `ctl_{t-1} − atl_{t-1}` (convenzione del piano: la freschezza con cui si affronta il giorno, non quella di fine giornata). Primo giorno con attività: TSB = 0 (valori del giorno prima = 0).
- **Avvio (DEC-017)**: le medie partono dal primo giorno con almeno un'attività dell'utente (valore 0 il giorno prima) e arrivano a `to`; si restituiscono solo i giorni di `[from, to]`: la stessa data ha lo stesso valore per qualsiasi `from`. I giorni di `[from, to]` precedenti al primo hanno carico, CTL, ATL e TSB uguali a 0. Le attività dopo `to` sono ignorate.
- **Limiti**: costanti intere da 1 a 365 (`MaxConstantDays`), altrimenti `invalid-constant`. Ampiezza di `[from, to]` (estremi inclusi) al massimo **1830 giorni** (5 anni, anni bisestili compresi, `MaxRangeDays`): oltre, risultato omesso con `range-too-large` (costo contenuto, DEC-010); intervallo invertito: `invalid-range`; TSS negativo o non finito: `invalid-input`. Nessuna eccezione per input dell'utente: l'errore è un `MetricResult` omesso con il motivo.

## Riepiloghi e confronto (`Summaries`, `Comparison`, REQ-016, REQ-017)

- **Periodi**: settimane lunedì-domenica UTC o mesi di calendario UTC; sono tutti i periodi che intersecano `[from, to]`, con estremi di calendario (il primo e l'ultimo possono sporgere, ma contano solo le attività dell'intervallo). Periodi **vuoti inclusi con zeri** e senza sport (grafici continui).
- **Grandezze**: distanza (m), tempo in movimento (s), dislivello (m), TSS e numero di attività, totali per periodo e per sport (solo sport con attività, in ordine `Run, Ride, Swim, Other`) e totali dell'intero intervallo.
- **Dislivello assente = 0**, senza alcuna stima (come il dislivello negativo, che conta 0); distanza, tempo o TSS negativi o non finiti: `invalid-input`. Duplicati tra fonti contati due volte (dichiarato).
- **Limite di ampiezza**: 1830 giorni come per la curva, per ciascun intervallo (nel confronto per entrambi); `range-too-large`, `invalid-range`.
- **Confronto**: per ogni grandezza, totale e per sport, valore di A (base) e di B, differenza assoluta `B − A` e percentuale `(B − A) / A · 100`, `null` se A = 0. Gli sport presenti in un solo periodo compaiono con 0 nell'altro. Gli intervalli possono sovrapporsi.

## Dati di riferimento dei test (calcolati a mano)

- 1 h a FTP: NP = FTP, IF = 1, TSS = 100.
- 60 s con 30 s a 100 W e 30 s a 300 W: NP = 223,0695 W.
- Corsa a 3,0 m/s su soglia di 300 s/km: IF 0,9, rTSS 81. Nuoto a 0,9 m/s con CSS di 100 s/100 m per 30 min: sTSS 36,45.
- 1 h a 148 bpm con max 190 e riposo 50: hrTSS 61,745.
- Potenza costante 200 W per 3600 s: ogni finestra (5 s…60 min) vale 200 W. 100 W con un blocco di 60 s a 300 W: 1 min = 300 W, 5 min = (60·300 + 240·100)/300 = 140 W.
- Corsa a 4 m/s: 1 km in 250 s, 5 km in 1250 s. 1° di latitudine = 111.195,08 m; 1° di longitudine a 60° = 55.597,54 m.
- CTL/ATL: impulso di 420 TSS al giorno 0: CTL 10, ATL 60, poi ×41/42 e ×6/7 al giorno; 100 TSS al giorno 0 e 200 al giorno 3: CTL 2,380952 / 6,976806 e ATL 14,285714 / 37,567680 (con 28 e 5: 3,571429 / 10,345136 e 20 / 50,24).
- Riepiloghi: settimana 30 dic 2024 - 5 gen 2025 a cavallo d'anno; febbraio 2024 (bisestile) finisce il 29.
