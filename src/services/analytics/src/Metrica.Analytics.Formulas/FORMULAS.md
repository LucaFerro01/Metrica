# Formule di analytics: fonti, soglie e scelte (per l'ADR)

Libreria `Metrica.Analytics.Formulas`: funzioni pure, solo BCL (DEC-008). Versione dell'algoritmo: `AlgorithmInfo.Version = 1`; va incrementata a ogni modifica che può cambiare un risultato (formule, soglie delle anomalie, tabelle di zone). Ogni risultato (`MetricResult<T>`) porta valore, metodo, motivo di omissione, anomalie e `AlgorithmVersion`.

## Regole comuni sulle serie

- Il campione *i* vale fino al campione *i+1* (tenuta a ordine zero); l'ultimo non ha durata. Nessun campionamento a 1 Hz assunto: si usano gli scarti reali di tempo.
- **Pausa**: scarto > 30 s (`MaxGapSeconds`, pari alla finestra della NP). L'intervallo è escluso da zone, NP e carico; anomalia `pause` (conteggio, primo/ultimo istante, secondi).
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
| Fermo (non in movimento) | corsa < 0,5 m/s, nuoto < 0,2 m/s | escluso dal ritmo e dal carico, senza anomalia |
| Quota | −500…9000 m | dal Mar Morto all'Everest |
| Salto di quota | \|Δquota\| > 10 m/s × max(Δt, 1 s) | velocità verticale non plausibile (baro/GPS): la differenza non conta, la quota successiva è il nuovo riferimento; anomalia `altitude-jump` |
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

## Dati di riferimento dei test (calcolati a mano)

- 1 h a FTP: NP = FTP, IF = 1, TSS = 100.
- 60 s con 30 s a 100 W e 30 s a 300 W: NP = 223,0695 W.
- Corsa a 3,0 m/s su soglia di 300 s/km: IF 0,9, rTSS 81. Nuoto a 0,9 m/s con CSS di 100 s/100 m per 30 min: sTSS 36,45.
- 1 h a 148 bpm con max 190 e riposo 50: hrTSS 61,745.
