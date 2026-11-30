---
schema_version: 1
kind: feature
key: strava-sync
title: "Sincronizzazione Strava: webhook, recupero storico, stream e segmenti"
branch: "feature/strava-sync"
integration_branch: null
base_commit: null
workspace_mode: primary
status: implementation
created_at: 2026-11-30
---

# Sincronizzazione Strava: webhook, recupero storico, stream e segmenti

## Goal
Un utente con Strava collegato vede nel modello comune di activities le sue attività dell'ultimo anno e quelle nuove, con stream e segmenti

## Sessions
- 2026-11-30 — development initialized (branch `feature/strava-sync` da `master` 9c1d492)
- 2026-11-30 — requisiti redatti dopo sette scelte dell'utente: ricezione con webhook più recupero storico; dettaglio = riepilogo, stream e segmenti (solo i propri sforzi, nessuna classifica); token gestiti da `identity` con endpoint interno (emenda REQ-012 di identity); storico 12 mesi; alla revoca si cancellano le attività con fonte Strava; deduplicazione cross-fonte fuori ambito (fonte visibile). `baseline.md` (stato verificato sul codice) e `requirements.md` (REQ-001…029, AC-001…020). Domande aperte non bloccanti da decidere in pianificazione: autenticazione servizio-a-servizio, rotta pubblica del webhook rispetto al CSRF, mappa atleta→utente, evoluzione del contratto, coda e limitatore in `ingestion`. Gate di prontezza superato, status → planning; in attesa della conferma dell'utente sul documento prima di pianificare.

- 2026-11-30 — pianificazione: dialogo tecnico con sei decisioni dell'utente (client_credentials per ingestion→identity, webhook fuori da `/api`, atleta→utente chiesto a identity, contratto con campi opzionali in v1 più eventi di cancellazione, coda dei lavori nel DB, stato «da ricollegare» in identity) e DEC-008…DEC-019 proposte dal controller; tre passate del revisore indipendente (11, 4 e 2 bloccanti, tutti corretti; la terza non è stata rieseguita dopo le ultime correzioni dichiarative). **L'utente ha confermato le decisioni e il piano il 2026-11-30**: piano `ready`, status → implementation. Istruzione: un task alla volta, commit del controller con `git commit` senza `Co-Authored-By`, nessun push senza richiesta, migrazioni solo con approvazione.

- 2026-11-30 — T01 completato (implementatore separato, tier `strong`; revisione indipendente: spec e qualità **Approved**, nessun bloccante; rifiniture applicate). `ActivityImported` con i campi opzionali `SourceUpdatedAt` e `Segments` (v1 invariata), `SegmentEffortData` (limiti: id 64, nome 200, 1000 segmenti), eventi `ActivityDeleted` e `ActivitySourceRevoked` con i subject `ingestion.activity.deleted` e `ingestion.activity-source.revoked`, `EnvelopeIds` (`ForActivity`, `ForDeletion`, `ForRevocation`: SHA-256 → GUID versione 8) e `ActivityContentHash` (SHA-256 binario con ordine fisso, sport per nome, NaN canonico, esclude Source/ExternalId/SourceUpdatedAt). Verifica del controller: build `-warnaserror` 0/0 su tutta la soluzione, `Metrica.Contracts.Tests` 75/75. Scelte: parametri opzionali in coda al record (costruttori esistenti invariati, `ContractJson` scrive i null e i consumatori ignorano i campi sconosciuti); segmenti `null` = lista vuota nell'hash. La validazione dei nuovi campi in `activities` resta a T05. **Commit:** `feat(contracts): aggiunge segmenti, cancellazione e id deterministico degli eventi di attività`.

## Requirements
- `requirements.md` — 29 REQ e 20 AC; ambito: endpoint interno token in `identity`, connettore Strava in `ingestion` (webhook, backfill 12 mesi, coda, limiti, stato), aggiornamento/cancellazione e segmenti in `activities`, rotta pubblica del webhook, stato e segmenti nel web; fuori ambito: dedup cross-fonte, classifiche, scrittura su Strava, altre fonti, `UserDeleted`. `baseline.md`: stato del sistema.

## Plans
- `plan.md` — pronto: 17 task (T01–T17) sequenziali, 13 `strong` con revisione indipendente per task; decisioni in `decisions.md` (DEC-001…DEC-019). Tre migrazioni (identity T02, activities T05, ingestion T07), ognuna con approvazione dell'utente. Azioni umane: approvare le migrazioni; tunnel e sottoscrizione per la prova con Strava vera (T17).
