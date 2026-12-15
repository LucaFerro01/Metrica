---
schema_version: 1
kind: feature
key: training-plan
title: "Programmazione (training-plan)"
branch: "feature/training-plan"
integration_branch: null
base_commit: null
workspace_mode: primary
status: implementation
created_at: 2026-12-14
---

# Programmazione (training-plan)

## Goal
Modelli di allenamento, allenamenti a step, calendario e matching tra allenamento pianificato e attività svolta, riusando gli eventi di activities e le zone/soglie di analytics

## Sessions
- 2026-12-14 — development initialized
- 2026-12-14 — piano confermato dall'utente (29 task, DEC-001…022); stato `implementation`
- 2026-12-14 — T01 completato (tier strong, revisione indipendente Approved al primo giro; Formulas.Tests 214 verdi, golden e purezza invariati; una nota minore sul test dei limiti di FC corretta); commit `781c538` (documenti della feature in `a6897e0`)
- 2026-12-14 — T02 completato (tier strong, revisione indipendente Approved al primo giro; build `-warnaserror` pulita, TrainingPlan.Tests 10, Core.Tests 2, Contracts.Tests 88 verdi; pacchetti EF rinviati a T10; un host avviato dall'agente per la prova dal vivo fermato da me); commit `487d6ec`
- 2026-12-14 — T03 completato (tier strong, revisione indipendente Approved al primo giro; Identity 626, Gateway 521 verdi, build `-warnaserror` pulita; `OidcRefreshTests` aggiornato perché conta le audience; README di gateway e identity, `EndToEndSystem.cs` e `ARCHITECTURE/` ancora da allineare in T19 e T26); commit `3f5d5c0`
- 2026-12-14 — T04 completato (tier standard, agente intermedio, nessuna revisione per task; Core.Tests 125 verdi, build `-warnaserror` pulita; numero di zone preso dal modello reale di analytics: FC 5, potenza 7, passo 5; metrica incompatibile con lo sport segnalata con `incompatible-unit`); commit `4650c9c`
- 2026-12-14 — T05 completato (tier standard, agente intermedio, nessuna revisione per task; Core.Tests 205 verdi, build `-warnaserror` pulita; percentuale di soglia sui passi applicata alla velocità di soglia; step senza target non risolti (`no-target`) quindi carico parziale; zone con limite aperto senza punto medio per il carico; implementazione scritta prima dei test, senza fase rossa); commit `5043869`
- 2026-12-14 — T06 completato (tier standard, agente intermedio; Core.Tests 249 verdi, build `-warnaserror` pulita; assegnazione greedy per punteggio decrescente con tie-break stabile, non massimizza il punteggio totale; i record `Dissolved` sopravvivono alla rimozione dell'attività; `Reevaluate` aggiunto oltre il piano; `ManualReplace` lancia se la coppia non è candidata, l'host controlla prima); commit `8357a78`
- 2026-12-14 — T07 completato (tier standard, agente intermedio; Core.Tests 375 verdi, build `-warnaserror` pulita; implementazione e test scritti insieme, senza fase rossa; scelte di interpretazione registrate come DEC-023, confermata dall'utente); commit `28fbd70`
- 2026-12-14 — T08 completato (tier standard, agente intermedio; Core.Tests 428 verdi, build `-warnaserror` pulita; fase rossa reale; bozza deterministica con 13 ipotesi sempre presenti e giorni liberi solo come ipotesi, allenamenti vuoti; `Reapply` considera la voce di oggi sostituibile; aderenza = svolto/pianificato senza tetto, separata per ore e TSS; settimana corrente parziale); commit `bbaa300`
- 2026-12-14 — T09 completato (tier strong, revisione indipendente Approved senza punti bloccanti; Core.Tests 494 verdi, build `-warnaserror` pulita; ICS: testi sanificati e ripiegati a 75 ottetti, UID da SHA-256, DTSTAMP dai dati; corretto il caso TSS `-0.0` indicato dal revisore; limite note 2000 caratteri scelto senza REQ; ZWJ rimosso quindi emoji composte separate); commit `de46044`
- 2026-12-14 — T10 completato (tier strong). Migrazione `InitialTrainingPlanSchema` creata dopo l'approvazione esplicita dell'utente, con `dotnet ef migrations add`, mai applicata con `database update`. Controllo di ambito: ogni operazione di `Up` corrisponde all'elenco `Schema changes` del piano (6 tabelle, 4 CHECK di sport/stato più quelli per tabella, 3 FK, 11 indici di cui 3 unici e 2 parziali, nessun passo sui dati), nessuna operazione non pianificata né mancante; `Down` elimina le sei tabelle. Test: host 59 verdi (schema, versione, isolamento, modello), Core 494; revisione indipendente Approved senza punti bloccanti. Note: l'isolamento per utente è solo per convenzione (`ForUser`), gli handler dei task successivi devono usarlo sempre; i test dell'host ora richiedono Docker; commit `0a975e3`
- 2026-12-14 — T11 completato (tier strong, revisione indipendente Approved senza punti bloccanti; Analytics.Tests 627 verdi in 8m35s rieseguiti dal controller sul codice finale, build `-warnaserror` pulita). `GET /activities/load?ids=` in analytics: 1–100 GUID senza spazi (36 caratteri esatti), duplicati restituiti una volta nell'ordine di prima comparsa, ignoti/altrui/senza carico omessi in modo indistinguibile, TSS e metodo identici all'endpoint `/activities/{id}/metrics` (metodo decodificato, es. `hr-banister-trimp-male`). Per T12: unire gli id con `,` senza spazi. Suggerimento non bloccante: controllo di lunghezza prima dello split; commit `75e5a0c`
- 2026-12-14 — T12 completato (tier strong, revisione indipendente Approved senza punti bloccanti; tre lacune di test chiuse su richiesta del revisore con prova di mutazione: redirect, token per richiesta, limiti del corpo). Host.Tests 98 e Core.Tests 494 verdi, build `-warnaserror` pulita. `AnalyticsClient` con `IAnalyticsGateway`: token inoltrato solo per richiesta, nessun redirect/cookie/proxy, un tentativo, timeout 5 s per chiamata HTTP, motivi stabili (`no-token`, `timeout`, `unauthorized`, `server-error`, `bad-request`, `not-found`, `network`, `invalid-response`), log solo con codici e conteggi. Note per T13/T28: il timeout vale per chiamata (con molti id chunk × 5 s: limitare gli id), `recomputing` di analytics ignorato, soglie e zone sono quelle di oggi (nessuno storico), carico mancante non distingue «ignota» da «non calcolata»; Docker Desktop avviato dall'agente e lasciato acceso; commit in attesa dell'utente
- 2026-12-14 — requisiti raccolti con 13 domande (web completo senza PWA, intensità relativa e assoluta, matching automatico con correzione manuale, piani periodizzati con bozza generata, aderenza volume+carico, export FIT e ICS, multisport pianificato ma non abbinato, giorno UTC, calendario come snapshot, UserDeleted fuori scope); requisiti confermati dall'utente

## Requirements
`requirements.md`: bozza con 47 REQ e 28 AC (2026-12-14), confermati dall'utente il 2026-12-14. Scelte: backend `training-plan` più Dashboard, Libreria, Calendario e Piani nel web (PWA offline fuori scope); step con target relativi (zone/soglie di analytics) e assoluti; matching automatico con correzione manuale; piani periodizzati (macro/meso/microcicli, taper, avvisi) con bozza generata modificabile; aderenza su volume e carico; export FIT workout e ICS; multisport pianificato ma non abbinato; giorno UTC; calendario come snapshot dei template.

## Plans
- [plan.md](plan.md): status `ready`, 29 task (T01–T29), decisioni DEC-001…DEC-022 in `decisions.md` (DEC-001…022 confermate dall'utente il 2026-12-14), gate di revisione indipendente Approved al terzo giro; `baseline.md` con la ricognizione del codice. Confermato dall'utente il 2026-12-14; nome della migrazione `InitialTrainingPlanSchema` da confermare con l'approvazione di T10.
