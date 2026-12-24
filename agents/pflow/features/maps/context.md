---
schema_version: 1
kind: feature
key: maps
title: "Mappe"
branch: "feature/maps"
integration_branch: null
base_commit: null
workspace_mode: primary
status: implementation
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

## Requirements
[requirements.md](requirements.md): 22 requisiti e 6 scenari, approvati dall'utente il 2026-12-23; decisioni DEC-001…006 in [decisions.md](decisions.md).

## Plans
[plan.md](plan.md): T01…T06 in sequenza, rivisto e approvato dall'utente il 2026-12-23. Decisioni DEC-007 e DEC-008.
