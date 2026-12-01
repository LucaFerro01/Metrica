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

- 2026-12-01 — **Migrazione `AddStravaConnectionStatus` approvata dall'utente in chat** (una colonna `status` text NOT NULL default 'active' su `identity.strava_connections`; Down = DropColumn). Generata esattamente con queste due operazioni, nessuna in più; applicata solo da Testcontainers e avvio Development.
- 2026-12-01 — T02 completato (implementatore separato, tier `strong`; revisione indipendente: spec e qualità **Approved**, nessun bloccante; rifiniture applicate). `identity`: `StravaTokenService` (rinnovo con margine configurabile, transazione unica con blocco consultivo dei token come ultimo blocco, un solo rinnovo con chiamate concorrenti, entrambi i token salvati cifrati; 400/401 → `reauth_required`, tutto il resto temporaneo; `HttpClient` proprio, tetto 1 MiB, nessun redirect, `PooledConnectionLifetime` 5 min), `StravaConnection.Status`, `Relink()` che riporta `active` e pubblica `ConnectionLinked` solo da `reauth_required` per entrambi i percorsi (`LinkAsync` e accesso), `/account/me` con `stravaStatus` (`stravaLinked` mantenuto), `TestStravaServer` con rinnovo (rotazione, contatore, modalità di errore). Verifica del controller: build 0/0, `Metrica.Identity.Tests` 547/547 (517 + 30 nuovi), `TestInfrastructure.Tests` 36/36, `IntegrationTests` 63/63. **Deviazioni:** `IdentityDbContext.MigrateUnderLock` (advisory lock di sessione durante `Migrate()` in Development: con due migrazioni il test di avvio concorrente falliva con `42701`; lo stesso accorgimento servirà in T05 e T07); il test-first non è stato un vero rosso (mutazione sul lock come prova); 403/404/3xx di Strava trattati come temporanei. **Residui:** (1) in `UpsertConnectionAsync`, se esiste il login ma manca la riga di connessione, la riga viene ricreata senza `ConnectionLinked` (preesistente, quasi irraggiungibile: valutare in T03 o a parte); (2) `web/src/shared/api/identity.d.ts` e `fakeIdentityApi.ts` non conoscono `stravaStatus` (campo aggiuntivo, da rigenerare in T16); (3) rischi noti nel README di identity: refresh token perso se il DB fallisce dopo la risposta di Strava, 401 per segreto errato che marca in massa `reauth_required`, connessione DB aperta fino a 10 s durante il rinnovo; (4) il timeout di 10 s del client e le mutazioni sui lock di `SignIn`/`Unlink` non sono coperti da test dedicati. **Commit:** `feat(identity): rinnova i token Strava e registra lo stato del collegamento`.

## Requirements
- `requirements.md` — 29 REQ e 20 AC; ambito: endpoint interno token in `identity`, connettore Strava in `ingestion` (webhook, backfill 12 mesi, coda, limiti, stato), aggiornamento/cancellazione e segmenti in `activities`, rotta pubblica del webhook, stato e segmenti nel web; fuori ambito: dedup cross-fonte, classifiche, scrittura su Strava, altre fonti, `UserDeleted`. `baseline.md`: stato del sistema.

## Plans
- `plan.md` — pronto: 17 task (T01–T17) sequenziali, 13 `strong` con revisione indipendente per task; decisioni in `decisions.md` (DEC-001…DEC-019). Tre migrazioni (identity T02, activities T05, ingestion T07), ognuna con approvazione dell'utente. Azioni umane: approvare le migrazioni; tunnel e sottoscrizione per la prova con Strava vera (T17).
