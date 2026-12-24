---
schema_version: 1
kind: feature
key: maps
title: "Mappe"
branch: "feature/maps"
integration_branch: null
base_commit: null
workspace_mode: primary
status: closed
closed_at: 2026-12-24T12:00:00Z
closure_result: known-gaps
integration: pull-request
integration_ref: null
created_at: 2026-12-22
---

# Mappe

## Goal
Mappa del percorso nel web (frontend completo, esclusa la PWA offline)

## Sessions
- 2026-12-22 — development initialized
- 2026-12-23 — T01 completato (tier strong, revisione indipendente Approved al primo giro; corrette tre osservazioni minori: cartelle con il punto, test sulla cartella predefinita per Linux, nota sui collegamenti; Gateway.Tests 554 verdi, build `-warnaserror` pulita)
- 2026-12-23 — T02 completato (tier standard, revisione indipendente Approved al primo giro; rinforzati due test vacui e aggiunto quello sulle colonne corte; 40 test verdi, lint e typecheck puliti)
- 2026-12-23 — T03 completato (tier standard, revisione indipendente Approved al primo giro; corretti il nuovo e2e potenzialmente instabile e la partenza non selezionabile dal cursore; nel primo giro e2e un test instabile non identificato, poi 271 passati senza)
- 2026-12-23 — T04 completato (tier strong, revisione indipendente Approved al primo giro; corretti il clic oltre l'antimeridiano e un avviso in console sul cambio di stile; maplibre-gl 6.23.1, pmtiles 4.5.0, @protomaps/basemaps 5.7.2; chunk a richiesta: motore 1.070 kB (283 gzip), worker 506 kB, CSS 72 kB; iniziali: index 261 kB, vendor 400 kB; avviso dei 500 kB accettato per il motore, limite non alzato; sfondo reale non provato; unitari 1728/1728 con `--maxWorkers=4`, mentre con il parallelismo predefinito due giri sotto carico hanno avuto ciascuno un timeout in un test diverso di `analytics`, passato da solo)
- 2026-12-23 — T05 completato (tier standard; la revisione ha trovato un blocco, i symlink del font Devanagari che il `tar` di Windows non estrae, corretto e approvato al secondo giro; solo prove a secco e con archivio sintetico: nessun download reale, dimensione dell'estratto non misurata, REQ-018 aperto su questo punto)
- 2026-12-23 — T06 completato e revisione finale dell'intera feature senza blocchi (osservazioni su coverage e su un e2e corrette). Web: lint, typecheck, build, 1728 unitari con `--maxWorkers=4`, e2e. .NET: build senza avvisi, tutti i test passati tranne 1 di integrazione su 106 (`Ac005_RepublishingTheHistory`, falso positivo della sonda privacy sui log NATS, vedi coverage.md). Sfondo reale non provato.
- 2026-12-23 — Chiusura fermata da test di integrazione instabili (sonda privacy sui log NATS); corretta la sonda (DEC-009), 3 test visti fallire e poi verdi, revisione indipendente approvata, integrazione 113/113.
- 2026-12-24 — Feature chiusa con lacune note accettate dall'utente; integrazione: pull request verso `master`.

## Requirements
[requirements.md](requirements.md): 22 requisiti e 6 scenari, approvati dall'utente il 2026-12-23; decisioni DEC-001…006 in [decisions.md](decisions.md).

## Plans
[plan.md](plan.md): T01…T06 in sequenza, rivisto e approvato dall'utente il 2026-12-23. Decisioni DEC-007 e DEC-008.

## Closure

**Result:** Closed with known gaps
**Integration:** pull request verso `master` dal branch `feature/maps`; l'URL della PR si registra dopo la creazione
**Reference:** HEAD di `feature/maps` al momento della chiusura (commit di chiusura incluso); PR da registrare
**Verified at:** 2026-12-24

### Requirements outcome

Mappa completa (implementazione, test, stato per voce) in [coverage.md](coverage.md).

| Requirement | Status | Evidence or gap |
|---|---|---|
| REQ-001…004, 006, 008, 009, 016, 017, 020…022; AC-001, 002, 004, 005 | verified | unitari ed e2e citati in `coverage.md` |
| REQ-005, 007; AC-003 | partial | tocco solo emulato in Chromium |
| REQ-010 | partial | quota solo in punti isolati: il profilo può apparire senza linea |
| REQ-011, 012 | partial | errori di tile, glyph, sprite, worker e 401 senza avviso; WebGL assente solo simulato |
| REQ-013 | partial | fluidità con 100.000 punti registrati non misurata |
| REQ-014, 015; AC-006 | partial | estratto e stile veri non provati; base su un'altra origine non utilizzabile |
| REQ-018 | partial | nessun download vero, dimensione non misurata |
| REQ-019 | partial | nessuna prova con uno screen reader |

### Verification

- `dotnet build Metrica.slnx -warnaserror` — PASS (0 avvisi, 0 errori)
- `dotnet test Metrica.slnx` (`Sync__Enabled=false`) — tutti i progetti PASS tranne IntegrationTests (105/106); dopo DEC-009, `IntegrationTests` 113/113 e `LogLeakDetector` 29/29 (dopo le ultime asserzioni aggiunte è stato rieseguito solo il rilevatore)
- `pnpm -C src/web lint`, `typecheck`, `build` — PASS; unitari 1728/1728 con `--maxWorkers=4`
- `pnpm -C src/web test:e2e` (build di produzione) — PASS (312 passati, 20 saltati)
- Revisione indipendente finale dell'intera feature e della correzione alla sonda — nessun blocco

### Known gaps

Accettate dall'utente il 2026-12-24.

- **REQ-018, REQ-014, AC-006:** sfondo vero mai scaricato né visto. Impatto: nomi dei file, font o dimensione potrebbero non corrispondere all'atteso. Accettabile: senza sfondo la mappa funziona. Seguito: prova dell'utente con `scripts/maps.ps1`.
- **REQ-005, 007, AC-003:** nessun dispositivo touch vero. Seguito: prova sul telefono.
- **REQ-011, 012:** alcuni errori dello sfondo o del worker non avvisano. Seguito: avviso dedicato se capita nell'uso.
- **REQ-010:** quota solo in punti isolati. Seguito: scelta di prodotto.
- **REQ-013, 015, 019:** fluidità, base alternativa e screen reader non provati.
- **CI:** i test unitari web con il parallelismo predefinito hanno fallito in modo intermittente in locale, in test estranei alle mappe.

### Deviations

- DEC-009: correzione alla sonda privacy dei test di integrazione, fuori dall'ambito delle mappe, per sbloccare la chiusura.

### Resources

- Removed: worktree temporaneo di `master` nello scratchpad.
- Preserved: branch `feature/maps`.
