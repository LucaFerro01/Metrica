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

## Requirements
[requirements.md](requirements.md): 22 requisiti e 6 scenari, approvati dall'utente il 2026-12-23; decisioni DEC-001…006 in [decisions.md](decisions.md).

## Plans
[plan.md](plan.md): T01…T06 in sequenza, rivisto e approvato dall'utente il 2026-12-23. Decisioni DEC-007 e DEC-008.
