# 08 · Analisi e metriche

Descrive **che cosa** si calcola e con quali ipotesi, per com'è realizzato (feature `analytics`, 2026-12-11). Le decisioni, le formule con le loro fonti e i limiti sono nell'[ADR 0011](adr/0011-analisi-e-metriche.md); le soglie esatte, le convenzioni e i dati di riferimento dei test sono in [`FORMULAS.md`](../src/services/analytics/src/Metrica.Analytics.Formulas/FORMULAS.md), accanto al codice; le API e le opzioni sono nel [README di `analytics`](../src/services/analytics/README.md). L'obiettivo è che ogni numero mostrato sia **spiegabile** all'utente (da dove viene, con quali dati, con quali limiti): ogni risposta dell'API riporta metodo, dati usati e limiti come codici, e il web li traduce.

> Le stime sono indicative e non sostituiscono test di laboratorio né consigli medici. L'interfaccia lo dice (avvertenza di indicatività) e mostra la confidenza (`low|medium|high`) dove c'è.

## Profilo fisiologico dell'atleta

Dati con **storico** (ogni valore vale da una data; `profile_values`), inseriti, corretti e cancellati dall'atleta con validazione dei limiti plausibili e dei formati (errori per campo come codici, mai testo libero):

| Tipo | Unità | Usato da |
|---|---|---|
| `hr_max`, `hr_rest` | bpm | zone di FC, carico da FC, VO2max in corsa |
| `ftp` | W | zone di potenza, TSS in bici, IF |
| `run_threshold_pace` | m/s (si inserisce anche come min/km) | zone di ritmo, rTSS |
| `css` | m/s (si inserisce anche come min/100 m) | zone del nuoto, sTSS |
| `weight` | kg | VO2max in bici, energia in corsa e da FC, TDEE |
| `height` | cm | metabolismo basale (non avvia ricalcoli) |
| `birth_date`, `sex` (`male|female`) | data ISO, testo | energia da FC (Keytel), carico da FC, metabolismo basale |

Il valore in vigore a una data D è l'ultimo con `valid_from ≤ D`; prima del primo valore di quel tipo vale il primo (si applica anche all'indietro, così un profilo appena compilato rende subito utili le attività già presenti); un tipo senza valori dà la metrica omessa con `missing-threshold`. Fonte: inserimento manuale, oppure una **proposta** del sistema (FTP dal miglior sforzo di 20 minuti, FC massima osservata) che diventa soglia solo se l'atleta la conferma; un rifiuto non si ripropone per gli stessi dati. I dati del profilo sono **dati sulla salute**: non compaiono in log, tracce, messaggi di errore né eventi, e non hanno ancora un canale di cancellazione (manca `UserDeleted`, vedi ADR 0011).

## Metriche per attività

Calcolate da funzioni pure alla ricezione di ogni evento e conservate con la versione dell'algoritmo (`activity_metrics`, `best_efforts`).

| Metrica | Sport | Note |
|---|---|---|
| Tempo nelle zone (FC, potenza, ritmo) | FC: tutti; potenza: bici; ritmo: corsa e nuoto | Zone da soglie in vigore alla data dell'attività (Karvonen, Coggan, Friel); l'atleta può sostituire i limiti per grandezza |
| Carico (TSS) | Bici da potenza e FTP; corsa da ritmo e soglia; nuoto da ritmo e CSS | Se manca la grandezza primaria (o lo sport è `other`) si ripiega sul carico da FC (TRIMP di Banister, hrTSS) con FC massima e a riposo; il metodo usato è dichiarato |
| Potenza normalizzata, IF | Bici con potenza | Coggan: media mobile a 30 s, quarta potenza |
| Ritmo per 100 m | Nuoto | Durata in movimento / distanza × 100 |
| Record personali (miglior sforzo) | Corsa 1 km, 5 km, 10 km, mezza, maratona; bici 5 s, 1, 5, 20, 60 min; nuoto 100, 400, 1500 m | Finestra scorrevole su tempo continuo e valido; distanza ricostruita da posizione o velocità |
| Campioni per le stime | Corsa e bici (VO2max); bici, corsa e tutti con FC (energia netta) | Servono alle stime dell'atleta (sotto) |

**Non realizzati:** ritmo corretto per pendenza (manca la pendenza nello stream; il TSS di corsa non la corregge e il VO2max in corsa non ha il termine di pendenza) e SWOLF (mancano i dati delle vasche). Quando mancano i dati per calcolare una metrica, si **omette** e il risultato dice quale dato manca (`missing-stream`, `missing-threshold`, `unsupported-sport`, `missing-distance`, `insufficient-data`, …): nessuna stima silenziosa. I dati anomali (pause oltre 30 s, valori fuori scala, istanti che tornano indietro, salti di quota e di posizione) si trattano con regole documentate e l'anomalia è indicata nel risultato (solo tipo, conteggio e istanti, mai i valori).

## Metriche per atleta e per periodo

Si calcolano **in lettura** con funzioni pure da `activity_metrics` (una riga per attività, giorno UTC), senza tabelle materializzate:

- **Carico giornaliero, CTL / ATL / TSB:** somma dei TSS del giorno UTC; carico cronico (forma a lungo termine), acuto (fatica recente) e bilancio (freschezza) con medie mobili esponenziali a fattore 1/N (costanti predefinite 42 e 7 giorni, configurabili da 1 a 365). Partono dal primo giorno con attività dell'utente: lo stesso giorno ha lo stesso valore per qualsiasi intervallo richiesto. Intervallo massimo 1830 giorni.
- **Riepiloghi** settimanali (lunedì-domenica UTC) e mensili: distanza, tempo in movimento, dislivello, carico e numero di attività, totali e per sport, periodi vuoti inclusi con zeri.
- **Confronto tra due periodi:** per ogni grandezza (anche per sport) i due valori, la differenza assoluta e quella percentuale (assente se la base è zero).
- **VO2max:** andamento come media mobile a 28 giorni dei campioni per attività, per metodo (corsa: equazione ACSM del ritmo scalata per la percentuale della riserva di FC; bici: ACSM sul miglior sforzo di 5 minuti).
- **FTP stimata:** 95% della migliore potenza media su 20 minuti negli ultimi 90 giorni.
- **TDEE:** metabolismo basale di Mifflin-St Jeor più l'energia netta delle attività del giorno (potenza in bici con efficienza 24%, ritmo in corsa con 1 kcal/kg/km, altrimenti Keytel dalla FC); omesso con un profilo incompleto.

Il «giorno» è sempre il **giorno UTC** (nessun fuso per atleta: limite dichiarato).

## Quando si ricalcola

```mermaid
flowchart LR
    A["ActivityStored<br/>ActivityUpdated<br/>ActivityRemoved"] --> B["metriche dell'attività<br/>(stessa transazione del consumatore)"]
    B --> C["carico, CTL / ATL / TSB,<br/>riepiloghi: in lettura"]
    P["modifica del profilo<br/>o delle zone"] --> J["lavoro in recompute_jobs"]
    V["nuova versione<br/>dell'algoritmo"] --> J
    J --> R["ricalcolo a lotti in background"]
    R --> B
```

- Una nuova attività, un aggiornamento o una cancellazione aggiornano subito le sue metriche e i suoi record (una cancellazione li toglie); il carico di quel giorno e dei seguenti, e quindi CTL/ATL/TSB, è calcolato alla lettura da quei risultati.
- Un cambio di valore del profilo (salvo l'altezza) o dei limiti di una zona scrive un lavoro in coda nella stessa transazione; `RecomputeWorker` ricalcola lo storico interessato a lotti (`Recompute:BatchSize`, predefinito 25), con cursore persistito, idempotente e interrompibile. Durante il ricalcolo le risposte portano `recomputing` e il web lo dice. Cambiare le costanti di carico non ricalcola nulla (la curva è in lettura).
- Un aumento di `AlgorithmInfo.Version` crea all'avvio (e ogni ora) un lavoro per ogni utente con risultati di una versione precedente: lo stesso meccanismo.
- Le attività salvate prima della feature arrivano ad `analytics` con la ripubblicazione dello storico di `activities` (`Republish:Enabled=true`, vedi [`docs/getting-started.md`](../docs/getting-started.md)).

## Uso da parte di `training-plan`

`training-plan` ([ADR 0012](adr/0012-programmazione-e-matching.md)) non ricalcola nulla: legge soglie e zone da `GET /profile` e `GET /zones`, il TSS svolto di più attività da `GET /activities/load?ids=` (da 1 a 100 id; TSS e metodo identici a `/activities/{id}/metrics`) e i riepiloghi settimanali da `GET /summaries`, con il token dell'utente. Il TSS **pianificato** di uno step costante si calcola con funzioni pure aggiunte a `Metrica.Analytics.Formulas` (stessi metodi ed esponenti del TSS da serie temporali, test di parità in `PlannedLoadTests`; `AlgorithmInfo.Version` e il golden non cambiano), così pianificato e svolto sono confrontabili; il carico di un allenamento a sola FC usa il TRIMP di Banister come in `HeartRateLoad`. Soglie e zone sono quelle **di oggi**, non quelle di una data passata. Le letture di `analytics` rifiutano un `to` nel futuro: per i giorni futuri `training-plan` mostra solo il pianificato.

## Principi

1. **Funzioni pure** per le formule: ingressi → uscite, senza accesso a database. Sono nel progetto `Metrica.Analytics.Formulas`, senza alcun riferimento a progetti o pacchetti (lo verifica il compilatore e un test).
2. **Test con dati di riferimento:** casi calcolati a mano (un'ora all'FTP vale 100 TSS e IF 1; CTL/ATL con impulsi noti; Mifflin-St Jeor, ACSM, Keytel su valori noti), più un test che fallisce se una formula cambia senza incrementare la versione dell'algoritmo.
3. **Trasparenza:** ogni metrica espone metodo, dati usati e limiti (codici tradotti dal web).
4. **Fonti e riferimenti** delle formule scritti nel codice, in `FORMULAS.md` e nell'ADR 0011.

## Non coperto

Ritmo corretto per pendenza, SWOLF, fusione di attività duplicate tra fonti (contate due volte), fusi orari per atleta, confronto con altri atleti, esportazioni, notifiche, cancellazione dell'account; `MetricsUpdated` e `ThresholdsChanged` non esistono (`analytics` non pubblica eventi). Vedi i limiti in [ADR 0011](adr/0011-analisi-e-metriche.md).
