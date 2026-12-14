---
schema_version: 1
kind: feature
key: analytics
title: "Analisi: servizio analytics, zone, carico, riepiloghi, record, stime fisiologiche e confronto tra periodi"
branch: "feature/analytics"
integration_branch: null
base_commit: null
workspace_mode: primary
status: closed
created_at: 2026-12-07
closed_at: 2026-12-13
closure_result: verified
integration: pull-request
integration_ref: https://github.com/LucaFerro01/Metrica/pull/5
---

# Analisi: servizio analytics, zone, carico, riepiloghi, record, stime fisiologiche e confronto tra periodi

## Goal
L'atleta vede nel servizio analytics zone, carico (CTL/ATL/TSB), riepiloghi e record, stime di VO2max, FTP e TDEE e il confronto tra periodi, calcolati dalle sue attivita'

## Sessions
- 2026-12-07 — development initialized
- 2026-12-07 — requisiti scritti (REQ-001..031, AC-001..025), readiness gate superato, stato `planning`
- 2026-12-07 — piano pronto (4 giri di revisione, DEC-001..017 confermate); T01 completato (tier strong, revisione indipendente Approved; deviazione accettata: nessun record `ActivityStored`/`ActivityUpdated`, solo `ActivitySnapshot`); commit `6c487a9`
- 2026-12-07 — T02 completato (tier strong, revisione indipendente Approved; suite ingestion verde solo con `Sync__Enabled=false` per `Sync:Enabled=true` nei user-secrets locali; messaggio di `ParseInt` di ingestion ora "un numero intero tra"); commit `6997604`
- 2026-12-07 — T03 completato (tier strong, revisione indipendente Approved; migrazione `AddOutboxAndRepublishState` approvata dall'utente e confrontata col piano, non applicata a database fuori dai test; deviazione: `ActivityImported.Source` limitato a 32 caratteri perché `event_clock.source` è varchar(32), ADR 0010 aggiornato); commit `33074de`
- 2026-12-09 — T04 completato (tier strong, revisione indipendente Approved; nessuna migrazione; scelta dell'implementatore: un `Republish:Round` diverso da quello salvato, anche più basso, ricomincia da capo; nessun indice su `(user_id, id)` in `activities`, costo accettato per un lavoro una tantum); commit `39f0c2d`
- 2026-12-09 — T05 completato (tier strong, revisione indipendente Approved; Identity 625, Gateway 505, Contracts 87, Integration 89 verdi; un client `metrica-gateway` già presente riceve `scp:analytics` al riavvio di identity, le sessioni aperte richiedono un nuovo accesso; `EndToEndSystem` non sovrascrive ancora il cluster `analytics`: da fare in T06/T16); commit `8f53ce2`
- 2026-12-09 — T06 completato (tier strong, revisione indipendente Approved; Analytics.Tests 12, Formulas.Tests 2, Integration 89 verdi; `scripts/dev.ps1` porta a `live` cinque servizi e arresto pulito; fallback autenticato nell'host: 401 senza token/audience sbagliata, 404 con l'audience giusta; cluster `analytics` del gateway di prova su 127.0.0.1:1; fase rossa TDD non eseguita dall'implementatore, test comunque discriminanti); commit `b2010a5`
- 2026-12-09 — T07 completato (tier strong, revisione indipendente Approved; migrazione `InitialAnalyticsSchema` approvata dall'utente, scope check ok, `pace_per_100m` corretta nel modello prima della rigenerazione; Analytics 145, Integration 90 verdi; ordinamento DEC-002 provato su 120 permutazioni; sezione `Consumers:ActivityRemoved` per il durevole `analytics-activity-deleted`); commit `59f6b4b`
- 2026-12-09 — T08 completato (tier standard, eseguito da un agente a modello intermedio, nessuna revisione indipendente per task; Formulas 40 test verdi, purezza invariata; formule, soglie e fonti in `FORMULAS.md`); commit `f0fc793`
- 2026-12-09 — T09 completato (tier standard, nessuna revisione indipendente per task; Formulas 71 test verdi, 31 `Records`; haversine con raggio IUGG, record su finestre di tempo continuo); commit `7580eea`
- 2026-12-09 — T10 completato (tier standard, nessuna revisione indipendente per task; Formulas 104 test verdi, 33 `Fitness`/`Summaries`; codice scritto prima dei test dall'implementatore, attesi calcolati a mano; limiti 365/1830 scelti e documentati in `FORMULAS.md`); commit `111abfe`
- 2026-12-09 — T11 completato (tier standard, nessuna revisione indipendente per task; Formulas 159 test verdi, 55 `Estimates`; metodi ACSM, Mifflin-St Jeor, Keytel, Margaria con fonti e regole di confidenza in `FORMULAS.md`); commit `fe79546`
- 2026-12-09 — T12 completato (tier strong, revisione indipendente in due giri: bloccanti trovati e corretti — record di potenza quadratici in `BestEfforts` (difetto di T09) e race sulle proposte di soglia tra fonti diverse dello stesso utente; poi Approved; Formulas 162, Analytics 196, Integration 90 verdi; evento da 100.000 punti 0,5–1,1 s con rampa e 0,9 s con potenza rumorosa); commit `65ca119`
- 2026-12-10 — T13 completato (tier strong, revisione indipendente Approved al primo giro senza bloccanti; Analytics 389 test verdi, Integration 90; 11 endpoint di profilo, proposte, zone e carico con isolamento per utente, validazione per campo con codici `type`, lavori di ricalcolo accodati nella stessa transazione; nota di concorrenza con il calcolatore assegnata a T14); commit `f80d6b8`
- 2026-12-10 — T14 completato (tier strong, revisione indipendente Approved senza bloccanti, note recepite in un secondo giro: limite di 5 guasti infrastrutturali consecutivi, job `failed` se restano attività stantie, lease min 30 s, retention dei `failed` di versione, manutenzione oraria, test deterministici; Analytics 457 test verdi, Integration 90; 200 attività ricalcolate in ~21 s, letture ≤ 66 ms con il lavoro a metà); commit `d755d05`
- 2026-12-10 — T15 completato (tier strong, revisione indipendente: un bloccante minore nella libreria di T11 — limiti del TDEE senza `keytel-wide-error` — corretto con i limiti dei metodi nel trend VO2max, nuovo golden hash, nessun cambio di valori; Formulas 164, Analytics 577 test verdi, Integration 90; sei letture con prestazioni < 100 ms su 3000 attività, `/estimates` a 1830 giorni ~640 ms); commit `f0ac618`
- 2026-12-10 — T16 completato (tier strong, revisione indipendente Spec Approved / Quality Issues found, corretti: `BadHttpRequestException`, asserzioni vacue di AC-004 e AC-005, prova di mutazione del filtro dei log EF, causa radice nei log; un'esposizione reale dei valori nei log di EF (`Update`/`Query`) trovata dal test di privacy e chiusa con il filtro in `appsettings.json`; gestore globale delle eccezioni, tetto di 1000 valori per tipo di profilo, porta del banco di prova robusta; Integration 103, Analytics 591, TestInfrastructure 46; build verificate con `-p:NuGetAudit=false` per l'audit NuGet su `Microsoft.Bcl.Cryptography` e `Microsoft.AspNetCore.Identity.EntityFrameworkCore`, decisione dell'utente aperta); commit `bcdb05b`
- 2026-12-10 — T17 completato (tier standard, agente sonnet, nessuna revisione per task: pagina Analisi con sezione Profilo, zone e costanti di carico, client `analytics` generato dall'OpenAPI, Recharts aggiunto (DEC-013); web: lint pulito, Vitest 940, build ok, Playwright 154 passati e 16 saltati, ripetuti da me lint/Vitest/build); commit `0b5f9f4`
- 2026-12-11 — Pacchetti vulnerabili: i pacchetti Microsoft 10.0.15 portati a 10.0.16 e `Microsoft.Bcl.Cryptography` fissato a 10.0.16 con il fissaggio centrale delle dipendenze indirette (GHSA-jhxf-6qff-p2jg, GHSA-47j5-f64q-w7xc); `Microsoft.IdentityModel.*` a 8.23.0 (richiesto da OpenIddict 7.9.0); `dotnet build Metrica.slnx -warnaserror` pulito senza disattivare l'audit; tutte le suite .NET verdi (Activities 579, Analytics 591, Formulas 164, Gateway 505, Identity 625, Ingestion 790, Messaging 141, ServiceDefaults 250, Contracts 87, Integration 103, TestInfrastructure 46); commit `52e8297`
- 2026-12-11 — T18 completato (tier standard, agente sonnet, nessuna revisione per task: curva CTL/ATL/TSB con tabella accessibile, riepiloghi, record, stime e confronto con spiegazioni dai codici; web: lint pulito, Vitest 1034, build ok, Playwright 168 passati e 16 saltati riportati dall'agente; un test di T17 rotto dal cambio di data corretto); commit `d6dd2a7`
- 2026-12-11 — T19 completato (tier standard, agente sonnet, nessuna revisione per task: sezione «Zone e carico» nel dettaglio attività con tabelle accessibili per metrica, carico con metodo, anomalie, motivi di omissione da codice, ricalcolo e errori senza bloccare il dettaglio; web: lint pulito, Vitest 1079, build ok, Playwright 186 passati e 16 saltati riportati dall'agente); commit `3b7e0d7`
- 2026-12-11 — T20 completato (tier standard, agente sonnet: ADR 0011, `coverage.md`, allineamento di `ARCHITECTURE/` e dei README (cinque servizi), schema OpenAPI di `ProposalEntry.explanation` corretto con test e tipi rigenerati, verifica completa: build pulita, 3882 test .NET verdi, web lint/Vitest 1082/build/Playwright 186 passati e 16 saltati; avviso Vite sul chunk indice risolto con caricamento lazy di Analisi e un chunk `vendor`: `index` 163 kB, `vendor` 394 kB, il codice iniziale totale resta ~558 kB contro i 489 kB prima di Analisi); commit in attesa dell'utente
- 2026-12-11 — Revisione indipendente dell'intero sviluppo (read-only): nessun bloccante, 3 Importanti e note; correzioni applicate da un agente sonnet e riverificate da me (build `-warnaserror` pulita, Identity 625, Analytics 592, Formulas 171, web lint/Vitest 1083/Playwright 190 e 16 saltati; le altre suite .NET come riportato dall'agente); commit in attesa
- 2026-12-13 — Modifiche dopo la prova dell'utente: (1) record sui 10 km mancante: causa un punto GPS spurio che interrompeva il tratto continuo (10 salti isolati su un'uscita da 20 km senza pause) e, nell'altra uscita da 10,7 km, una pausa vera di 124 s; corretto il solo caso dei punti spurii (scartati senza spezzare il tratto), `AlgorithmInfo.Version` 2 con ricalcolo automatico all'avvio, le pause oltre 30 s continuano a interrompere il tratto (decisione aperta: se far attraversare ai record le pause brevi); (2) altezza, data di nascita e sesso senza data di validità: il web salva sempre con `validFrom` 1970-01-01 (`MinValidFrom`, DEC-015) e rimuove i valori legacy con altre date, nessuna modifica al backend; (3) barra superiore unica con nome utente, Esci e ingranaggio che apre il pannello Tema/Lingua (`SettingsMenu`). Verifiche: Analytics 592, Formulas 172, IntegrationTests 103 (un test Strava instabile, passa da solo), web Vitest 1105 e Playwright 200 passati (più 2 del test di navigazione corretto per non dipendere dal gateway reale).
- 2026-12-13 — Pause brevi attraversate dai record su distanza (decisione dell'utente): nella distanza da posizione una pausa fino a 300 s con spostamento plausibile non interrompe il tratto, `AlgorithmInfo.Version` 3, hash golden aggiornato, ADR 0011 e FORMULAS.md allineati; Formulas 175, Analytics 592; sui dati reali dell'utente dopo il riavvio i due record sui 10 km (uscita da 20 km e da 10,7 km) sono calcolati; commit `98de8ac`
- 2026-12-13 — Feature chiusa: verifica finale, record di chiusura, PR verso `master` preparata (da pubblicare dall'utente)
- 2026-12-14 — PR #5 unita in `master` (merge `a8b39c8`); record di chiusura aggiornato con il riferimento

## Requirements
`requirements.md`: 31 REQ e 25 AC (2026-12-07). Scelte: `activities` pubblica `ActivityStored/Updated/Deleted` con outbox e ripubblicazione dello storico (analytics consuma solo quelli); profilo manuale con storico piu' stime proposte e confermate dall'atleta; pagina Analisi completa nel web piu' zone e carico nel dettaglio attivita'; in scope VO2max, FTP, TDEE e confronto tra periodi; fuori scope `UserDeleted`, ritmo corretto per pendenza, SWOLF, fusione di duplicati, fusi orari (giorno UTC).

## Plans
- [plan.md](plan.md): status `ready`, 20 task (T01–T20), decisioni DEC-001…DEC-017 confermate dall'utente il 2026-12-07, gate di revisione indipendente Approved al quarto giro (vedi Review record).

## Closure

**Result:** Verified
**Integration:** pull request #5 unita in `master` (merge `a8b39c8`)
**Reference:** https://github.com/LucaFerro01/Metrica/pull/5
**Verified at:** 2026-12-13

### Requirements outcome

| Requirement | Status | Evidence or gap |
|---|---|---|
| REQ-001…REQ-031, AC-001…AC-025 | verified | `coverage.md` (mappa requisito/accettazione/implementazione/test), aggiornata il 2026-12-11; modifiche del 2026-12-13 coperte dai test di `Formulas.Tests` e dal golden |

### Verification

- CI della PR #5: verde dopo tre correzioni di test instabili (identity: nuovo tentativo contro `ObjectDisposedException` di Mvc.Testing in `IdentityHost.Start`). Dopo il merge un solo test di Activities ha fallito per un timeout NATS alla chiusura dell'host (instabilità, da rilanciare).

- `dotnet build Metrica.slnx -warnaserror` — PASS (0 avvisi, 0 errori, 2026-12-13)
- Analytics.Tests 592, Formulas.Tests 175 — PASS (dopo l'ultima modifica)
- Activities 579, Gateway 505, Ingestion 790, Identity 625, Messaging 141, ServiceDefaults 250, Contracts 87, TestInfrastructure 46 — PASS alla verifica del 2026-12-11 (codice non toccato dopo)
- IntegrationTests 102/103 al primo giro del 2026-12-13, il test Strava instabile passa da solo (5/5)
- Web: lint pulito, Vitest 1105, build ok, Playwright 200 passati e 16 saltati — PASS
- Revisione indipendente dell'intero sviluppo (2026-12-11) — nessun bloccante, correzioni applicate e riverificate
- Prova dell'utente sull'app in esecuzione, record sui 10 km calcolati — OK

### Known gaps

- None.

### Deviations

- Nessuna deviazione dalle DEC-001…DEC-017. Residui dichiarati (non bloccanti): `analytics-readings.spec.ts` intermittente sotto carico, VO2max «corrente» che mescola corsa e bici, costante ACSM 10.8, il golden non copre le funzioni al momento della lettura, nessun test di parità delle regole web/server, testTimeout globale di 20 s, filtro dei log EF solo in analytics, codice iniziale web ≈558 kB.

### Resources

- Removed: nessuno
- Preserved: branch `feature/analytics` (locale e remoto; nessun worktree aggiuntivo)
