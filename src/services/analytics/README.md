# analytics

Calcolo di metriche, carico, zone, stime fisiologiche e riepiloghi.

- **Responsabilità:** profilo fisiologico con storico; metriche per attività (zone, TSS, record); CTL/ATL/TSB; VO2max, FTP e TDEE stimati; riepiloghi settimanali e mensili; ricalcolo in background quando cambiano le soglie.
- **Dati posseduti:** schema `analytics`.
- **Pubblica:** `MetricsUpdated`, `ThresholdsChanged`.
- **Consuma:** `ActivityStored`, `ActivityUpdated`, `ActivityRemoved` (nessun `UserDeleted`, vedi DEC-014).
- **Origine nel PoC:** `metrics.service.ts`, `metrics.routes.ts`, pagina `Analytics.tsx`.
- **Principio:** le formule sono funzioni pure, testate con dati di riferimento.
- **Stato:** host `Metrica.Analytics` con autenticazione per audience (`AddServiceAuthentication(ApiAudiences.Analytics)`: token firmati da `identity` con audience `metrica-analytics`), `/health/live` e `/health/ready` (database), OpenAPI in `Development`, schema `analytics` (migrazione `InitialAnalyticsSchema`), consumo idempotente degli eventi di `activities`, calcolo e conservazione delle metriche per attività, proposte di soglia e la libreria `Metrica.Analytics.Formulas`. Un token con un'altra audience o senza token ottiene 401 su ogni percorso; un percorso o un metodo che non esistono ottengono 404 (non 405) con l'audience giusta. L'esecuzione dei lavori di ricalcolo, le API di lettura di metriche, carico, riepiloghi, record, stime e confronto e `GET /status` non ci sono ancora.
- **API del profilo e delle zone** (percorsi senza prefisso: il gateway toglie `/api/analytics`; JSON in camelCase; nessuna versione nel percorso, come negli altri servizi; l'utente viene solo dal token):
  - `GET /profile?on=<data>`: per ogni tipo il valore in vigore alla data (oggi UTC se assente) e lo storico, più le proposte di soglia in attesa.
  - `PUT /profile/values` (`{kind, validFrom, value}`): crea o sostituisce il valore di un tipo a una data, idempotente per `(utente, tipo, validFrom)` (201 se nuovo, 200 se sostituito o identico). Tipi e unità: `hr_max`, `hr_rest` (bpm), `ftp` (W), `run_threshold_pace`, `css` (m/s), `weight` (kg), `height` (cm) come numeri; `birth_date` (`yyyy-MM-dd`) e `sex` (`male|female`) come stringhe. Intervalli plausibili in `ProfileLimits`; la FC a riposo deve restare sotto la FC massima in vigore a ogni data. `DELETE /profile/values/{id}`.
  - `GET /profile/proposals`, `POST /profile/proposals/{id}/confirm` (crea il valore con `validFrom` = oggi UTC e segna la proposta `confirmed`), `POST /profile/proposals/{id}/reject` (non si riporpone per gli stessi dati); una proposta non più `pending` risponde 409.
  - `GET /zones?on=<data>`, `PUT /zones/{metric}` (`{limits}`, `metric` = `hr|power|run_pace|swim_pace`; i ritmi in secondi per km o per 100 m, decrescenti), `DELETE /zones/{metric}` (ripristina i predefiniti).
  - `GET /load/settings`, `PUT /load/settings` (`{ctlDays, atlDays}`, interi 1-365).
  - Errori: `ProblemDetails` con `type` `urn:metrica:problem:*`; i dati non validi sono 400 `validation-failed` con `errors[]` (`field`, `type`), mai il valore ricevuto. Nessun valore del profilo nei log né nelle risposte di errore.
- **Ricalcolo:** ogni aggiunta, correzione o cancellazione di un valore del profilo (salvo `height`) e ogni modifica o ripristino dei limiti di una zona scrivono un lavoro `queued` in `recompute_jobs` nella stessa transazione; `PUT /load/settings` no. Per il profilo `reason` = `profile:<tipo>` e `from_date`/`to_date` sono il primo e l'ultimo giorno (inclusi) che il valore copre (DEC-015: da sempre se è il primo del tipo, fino al giorno prima del valore successivo, senza fine se è l'ultimo); per le zone `reason` = `zones:<metrica>` e l'intervallo è tutto lo storico (gli sport si ricavano dalla metrica). Spostare la data di un valore = cancellarlo e scriverlo di nuovo: due lavori, uno per intervallo.
- **Host:** `dotnet run --project src/services/analytics/src/Metrica.Analytics` (il profilo di avvio imposta `ASPNETCORE_ENVIRONMENT=Development`); Kestrel solo su `http://127.0.0.1:5084`, raggiungibile dal web attraverso il gateway (`/api/analytics`).

Vedi [`08-analytics.md`](../../../ARCHITECTURE/08-analytics.md).
