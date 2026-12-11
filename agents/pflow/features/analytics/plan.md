---
schema_version: 1
status: ready
tracking_ref: null
updated_at: 2026-12-07
---

# Implementation Plan: Analisi: servizio analytics, zone, carico, riepiloghi, record, stime fisiologiche e confronto tra periodi

## Goal

`activities` pubblica gli eventi sulle proprie attività; un nuovo servizio `analytics` (porta 5084, schema `analytics`) conserva profilo e copia compatta degli stream, calcola con una libreria di formule pure zone, carico, CTL/ATL/TSB, riepiloghi, record, stime e confronto tra periodi, li ricalcola in background e li espone dietro il gateway; il web mostra la pagina Analisi e zone e carico nel dettaglio attività.

## Global constraints

- Esecuzione **sequenziale**, un implementatore nuovo per task, verifica del controller in serie (`dotnet build Metrica.slnx -warnaserror`, test del perimetro, `tests/Metrica.IntegrationTests`), revisione indipendente in sola lettura per i task `strong`, registrazione in `context.md` e stato `done` in questo piano. Un solo `dotnet` alla volta.
- **Migrazioni con approvazione esplicita** dell'utente (`migrations: approval`): due, quelle dichiarate in T03 (`AddOutboxAndRepublishState`, `activities`) e in T07 (`InitialAnalyticsSchema`, `analytics`); ogni altra operazione di schema blocca il task. Ciascuna ha `Down`; l'implementatore riporta ogni operazione generata e ogni differenza dall'elenco prima di applicare.
- Nessun commit automatico (`commit_policy: manual`): ogni task termina con un messaggio di commit proposto; nessun push.
- Decisioni vincolanti: `decisions.md` (DEC-001…DEC-017). Requisiti: `requirements.md`.
- Nessun segreto o dato del profilo nei log, nelle tracce o nei messaggi; la configurazione sensibile solo da user-secrets o variabili d'ambiente.
- Unità SI e istanti UTC; il «giorno» è il giorno UTC (lunedì-domenica per le settimane).
- Commenti nei sorgenti senza riferimenti a numeri di task di altre feature.

## Requirements coverage

| Requirement | Acceptance | Tasks | Verification |
|---|---|---|---|
| REQ-001, REQ-002 eventi di `activities` | AC-001, AC-002 | T01, T03 | Contracts.Tests; Activities.Tests `Category=Events` |
| REQ-003 cancellazione e purga | AC-004 | T03 | Activities.Tests `Category=Events`; IntegrationTests `Category=Analytics` (T16) |
| REQ-004 ripubblicazione storico | AC-005 | T04 | Activities.Tests `Category=Republish`; T16 |
| REQ-005 consumo idempotente e commutativo | AC-002 | T07, T12 | Analytics.Tests `Category=Consumers`; T16 |
| REQ-006, REQ-007 profilo con storico e validazione | AC-006, AC-007 | T07, T13 | Analytics.Tests `Category=Profile` |
| REQ-008 stime proposte e conferma | AC-008 | T11, T13 | Formulas.Tests; Analytics.Tests `Category=Profile` |
| REQ-009, REQ-026 salute e log | AC-022 | T13, T16 | IntegrationTests `Category=Privacy` |
| REQ-010 zone | AC-009 | T08, T12, T13 | Formulas.Tests `Category=Zones`; Analytics.Tests |
| REQ-011, REQ-012 TSS, NP, IF, ritmo per 100 m | AC-010 | T08, T12 | Formulas.Tests `Category=Load` |
| REQ-013 dati mancanti e anomalie | AC-011, AC-012 | T08, T09, T12 | Formulas.Tests; Analytics.Tests |
| REQ-014 record | AC-013 | T09, T12 | Formulas.Tests `Category=Records` |
| REQ-015 CTL/ATL/TSB | AC-014 | T10, T15 | Formulas.Tests `Category=Fitness` |
| REQ-016, REQ-017 riepiloghi e confronto | AC-015, AC-016 | T10, T15 | Formulas.Tests; Analytics.Tests `Category=Api` |
| REQ-018 stime VO2max, FTP, TDEE | AC-017 | T11, T15 | Formulas.Tests `Category=Estimates` |
| REQ-019 funzioni pure e versione | AC-019 | T08, T09, T10, T11, T14 | Formulas.Tests; riferimenti del progetto |
| REQ-020 ricalcolo per evento | AC-003 | T12 | Analytics.Tests `Category=Consumers`; T16 |
| REQ-021, REQ-022 ricalcolo in background | AC-009, AC-018, AC-019 | T13, T14 | Analytics.Tests `Category=Recompute`; T16 |
| REQ-023 API | AC-020 | T13, T15 | Analytics.Tests `Category=Api` |
| REQ-024 audience, gateway, CSRF | AC-020 | T05, T06, T16 | Identity.Tests, Gateway.Tests; T16 |
| REQ-025 ruoli e migrazioni | AC-021 | T03, T07, T16 | IntegrationTests `SchemaIsolation` |
| REQ-027 pagina Analisi | AC-023, AC-025 | T17, T18 | Vitest, Playwright |
| REQ-028 dettaglio attività | AC-024, AC-025 | T19 | Vitest, Playwright |
| REQ-029 stati, lingue, responsive | AC-025 | T17, T18, T19 | Vitest, Playwright |
| REQ-030 test e suite verdi | tutti | T01…T20 | `dotnet test Metrica.slnx`; `pnpm -C src/web test` |
| REQ-031 ADR e documentazione | — | T20 | revisione dei documenti, `coverage.md` |

## Technical decisions

Recorded in `decisions.md`. Le decisioni vincolanti sono citate dai task.

## Implementation structure

### Files
- Create: `src/services/analytics/src/Metrica.Analytics/**`, `src/services/analytics/src/Metrica.Analytics.Formulas/**`, `src/services/analytics/tests/Metrica.Analytics.Tests/**`, `src/services/analytics/tests/Metrica.Analytics.Formulas.Tests/**`; `src/shared/contracts/Metrica.Contracts/ActivitySnapshot.cs` e `ActivityEvents.cs`; in `activities` `Events/**` (pubblicazione), `Republish/**`; in `src/web` `src/features/analytics/**`, `src/shared/api/analytics.d.ts`, `src/test/fakeAnalyticsApi.ts`; `ARCHITECTURE/adr/0011-analisi-e-metriche.md`; `agents/pflow/features/analytics/coverage.md`.
- Modify: `Metrica.slnx`, `Directory.Packages.props` (nessun pacchetto .NET nuovo previsto), `src/shared/contracts/**` (`EventNames`, `EnvelopeIds`, `ApiAudiences`), `src/shared/Messaging/**`, `src/services/{activities,ingestion,identity,gateway}/**`, `tests/Metrica.IntegrationTests/**`, `tests/Metrica.TestInfrastructure/**`, `scripts/dev.ps1`, `scripts/dev.sh`, `src/web/package.json` (Recharts), `src/web/src/app/**`, `src/web/src/shared/**`, README e `ARCHITECTURE/**`, `docs/getting-started.md`.

### Interfaces
- Existing: `IOutbox.Add<T>(subject, EventEnvelope<T>)`; `AddEventConsumer<TDbContext,TData,THandler>(ConsumerOptions)`; `EnvelopeIds.Derive`; `StreamColumns`; `ActivityImported`; `ApiAudiences`; `MigrateUnderLock()`.
- Produced:
  - `ActivitySnapshot(Guid ActivityId, string Source, string ExternalId, Sport Sport, DateTimeOffset StartTime, double ElapsedSeconds, double MovingSeconds, double DistanceMeters, double? ElevationGainMeters, ActivitySummary Summary, IReadOnlyList<LapData> Laps, StreamColumns Stream, DateTimeOffset? SourceUpdatedAt)`; eventi `ActivityStored`/`ActivityUpdated` con `Data = ActivitySnapshot`; `ActivityRemoved(Guid ActivityId, string Source, string ExternalId)`; subject `activities.activity.stored|updated|deleted`; `EnvelopeIds.ForActivityStored|ForActivityUpdated|ForActivityRemoved|ForActivityRepublished`; `ApiAudiences.Analytics = "metrica-analytics"`.
  - `OutboxExtensions.AddIfAbsentAsync<TContext>(this IOutbox, TContext, subject, envelope, ct)` e `ConsumerSettings` in `Metrica.Messaging` (T02).
  - API di `analytics` (dietro `/api/analytics`): `GET /profile`; `PUT /profile/values`; `DELETE /profile/values/{id}`; `GET /profile/proposals`; `POST /profile/proposals/{id}/confirm|reject`; `GET /zones`; `PUT /zones/{metric}` (`hr|power|run_pace|swim_pace`); `PUT /load/settings`; `GET /activities/{activityId}/metrics`; `GET /load?from&to`; `GET /summaries?period=week|month&from&to`; `GET /records`; `GET /estimates`; `GET /compare?aFrom&aTo&bFrom&bTo`; `GET /status`. Errori come `ProblemDetails` con `type` URN (`urn:metrica:problem:*`), mai testo libero con dati.
  - Formule pure in `Metrica.Analytics.Formulas`: `Zones`, `LoadFormulas` (NP, IF, TSS per potenza, ritmo, nuoto, FC), `BestEfforts`, `Distance`, `Fitness` (EMA), `Summaries`, `Comparison`, `Estimates` (FTP, VO2max, TDEE); ogni risultato porta `AlgorithmVersion`.

## Tasks

### T01: contracts: eventi di `activities`, ids e audience

**Status:** completed
**Covers:** REQ-001, REQ-002; AC-001, AC-002; DEC-001, DEC-002, DEC-003
**Depends on:** none
**Tier:** strong — contratto pubblico condiviso da tre servizi, ids deterministici e rischio di collisione di deduplica.

**Action:**
- In `Metrica.Contracts`: `ActivitySnapshot` (payload unico di `ActivityStored` e `ActivityUpdated`: il tipo di evento sta in `EventEnvelope.Type`, nessun record C# separato, come `ActivityImported`) e `ActivityRemoved` (record versione 1 con campi opzionali solo per estensioni future), costanti in `EventNames` (`ActivityStored`, `ActivityUpdated`, `ActivityRemoved` più i tre subject `activities.activity.stored|updated|deleted`, già coperti da `activities.>`), `EnvelopeIds.ForActivityStored|ForActivityUpdated|ForActivityRemoved(userId, source, externalId, occurredAt)` e `ForActivityRepublished(userId, source, externalId, occurredAt, round)` con `kind` propri; `ApiAudiences.Analytics`.
- Test dei contratti: serializzazione con `ContractJson`, caso peggiore (100.000 punti, 8 colonne) sotto 8 MiB, ids diversi tra eventi di `ingestion` e di `activities` per la stessa attività (DEC-003), `EventNamesTests` per i nuovi subject, nessun subject sovrapposto alla DLQ.
- Aggiornare il README di `contracts` (tabella eventi).

**Test cycle:**
1. Scrivere i test dei contratti; `dotnet test src/shared/contracts/tests/Metrica.Contracts.Tests`; atteso rosso (tipi mancanti).
2. Implementare; rieseguire; atteso verde.

**Verification:**
- Run: `dotnet build Metrica.slnx -warnaserror; dotnet test src/shared/contracts/tests/Metrica.Contracts.Tests`
- Expected: 0 warning; test verdi (75 esistenti più i nuovi).

**Done when:**
- I tipi sono pubblici e versionati, gli ids non collidono con quelli di `ingestion` e i test dei contratti sono verdi.

**Suggested commit:**
`feat(contracts): aggiunge gli eventi sulle attività, gli id di busta e l'audience di analytics`

### T02: messaging: codice condiviso per outbox idempotente e opzioni dei consumatori

**Status:** completed
**Covers:** REQ-030; DEC-006
**Depends on:** none
**Tier:** strong — refactor che tocca `Metrica.Messaging`, `ingestion` e `activities` con comportamento invariato.

**Action:**
- Spostare `AddIfAbsentAsync` in `Metrica.Messaging` come estensione generica su `DbContext` + `IOutboxDbContext`; aggiornare gli usi di `ingestion` (`ActivityFetchHandler`, `ActivityJobSupport`, `StravaSyncRevoker`).
- Rendere pubblico in `Metrica.Messaging` un unico `ConsumerSettings` (chiavi ammesse `MaxDeliver`, `AckWaitSeconds`, `BackoffMilliseconds:N`, chiavi sconosciute rifiutate; `Create` riceve il valore predefinito di `AckWait` per consumatore, oggi 60 fisso in `DefaultAckWaitSeconds`, con test) e usarlo in `activities` (`ConsumerSettings`) e `ingestion` (`ConnectionConsumerSettings`) al posto delle copie; stessi nomi di sezione e di durevoli.
- Test in `Metrica.Messaging.Tests` per le due API; i test esistenti di `activities` e `ingestion` restano verdi senza modifiche di comportamento.

**Test cycle:**
1. Spostare i test delle copie nella libreria condivisa con la nuova API; atteso rosso (API non presente).
2. Implementare lo spostamento; `dotnet test` dei tre progetti; atteso verde.

**Verification:**
- Run: `dotnet build Metrica.slnx -warnaserror; dotnet test src/shared/Messaging/tests/Metrica.Messaging.Tests; dotnet test src/services/activities/tests/Metrica.Activities.Tests; dotnet test src/services/ingestion/tests/Metrica.Ingestion.Tests`
- Expected: tutto verde, nessun test di comportamento modificato.

**Done when:**
- Non esistono più copie di `ConsumerSettings` e di `AddIfAbsentAsync`, e le suite dei tre progetti sono verdi.

**Suggested commit:**
`refactor(messaging): condivide AddIfAbsentAsync e le opzioni dei consumatori tra i servizi`

### T03: activities: outbox e pubblicazione degli eventi

**Status:** completed
**Covers:** REQ-001, REQ-002, REQ-003, REQ-025; AC-001, AC-004; DEC-001, DEC-002, DEC-003, DEC-004
**Depends on:** T01, T02
**Tier:** strong — migrazione di schema, transazioni e purga, contratto pubblico.

**Action:**
- `ActivitiesDbContext` implementa `IOutboxDbContext` (`ApplyOutbox()`); `Program.cs` aggiunge `AddOutbox<ActivitiesDbContext>()` e `AddOutboxRelay<ActivitiesDbContext>()`.
- Nei gestori: `ActivityImportedHandler` pubblica `ActivityStored` (nuova) o `ActivityUpdated` (aggiornata) con `ActivitySnapshot` letta dai dati appena scritti (stream compreso, nei limiti già in uso), `OccurredAt` = orologio di `activities` (`TimeProvider` iniettabile, letto dopo `LockSourceAsync`, mai l'istante di `ingestion`), id `ForActivityStored|Updated`, tramite `AddIfAbsentAsync`; `ActivityDeletedHandler` e la purga di `ActivitySourceRevokedHandler` leggono `ExternalId` prima di cancellare e pubblicano un `ActivityRemoved` per attività cancellata (DEC-004) con l'orologio di `activities` letto dopo il lock (non `envelope.OccurredAt` di `ingestion`), monotono per `(utente, fonte)` per **tutti** i tipi di evento: `OccurredAt = max(orologio, ultimo OccurredAt pubblicato per (utente, fonte) + 1 µs)`, troncato al microsecondo già alla pubblicazione, con il valore letto e aggiornato nella stessa transazione, sotto il lock `LockSourceAsync`, nella tabella `event_clock` (DEC-002); test a orologio che va indietro e per la ripubblicazione di T04; nulla si pubblica per messaggi ignorati (lapide, versione non più recente, duplicato inbox).
- Aggiornare i test che la migrazione e i nuovi costruttori rompono: `Metrica.Activities.Tests/SchemaTests.cs` (elenco esatto delle tabelle con `outbox`, `republish_state` e `event_clock`; `Constraints_AreOnlyTheNamedKeys...` con `pk_outbox`, `pk_republish_state` e `pk_event_clock`; test degli indici con `ix_outbox_unpublished`; `MigrationsHistory_..._WithTheTwoMigrations`, che usa `Single(...)` e `Count == 2`), `HostBehaviorTests.cs` (le sei asserzioni `CountTablesAsync("activities") == 8` (righe circa 223, 239, 250, 282, 327, 354) diventano 11 con `event_clock`; le due `Assert.Equal(2, CountMigrationsAsync())` (righe circa 328 e 355) diventano 3; il `Down` fino a `Initial` (riga circa 274) resta a 5 tabelle, il `Down` fino a 0 non cambia; il `Single(m => !Initial)` di `SchemaTests.cs` va riscritto perché con tre migrazioni restano due non iniziali), `ActivityImportedHandlerTests.cs` (`Rig`) e `SourceEventsSupport.cs` (`SourceEventsRig`), che costruiscono i gestori con `new(context, new StreamWriter(context))` e `new(context)`: i gestori ricevono `IOutbox`, `TimeProvider` e il lettore, e i test usano un outbox su database di test e un `FakeTimeProvider`, `tests/Metrica.IntegrationTests/Scenarios/SchemaIsolationTests.cs` (`Ac016_…ExactlyTheThreeApproved`: elenco migrazioni di `activities`) e `tests/Metrica.IntegrationTests/Support/Database.cs` (TRUNCATE di `activities.outbox`, `republish_state` e `event_clock`).
- README di `activities`: pubblica gli eventi.

**Test cycle:**
1. Test: un'importazione nuova produce un `ActivityStored` con tutti i campi, una versione più recente un `ActivityUpdated`, un duplicato o un messaggio ignorato nessun evento; la cancellazione e la purga di N attività producono N `ActivityRemoved` nella stessa transazione (rollback incluso), con `OccurredAt` successivo a quello dello `ActivityStored` già pubblicato anche se l'istante di `ingestion` della cancellazione è anteriore (orologio iniettato); ids deterministici e distinti da quelli di `ingestion`; atteso rosso.
2. Implementare; atteso verde, relay che pubblica su NATS.

**Schema changes:**
- Migration `AddOutboxAndRepublishState` (nome storico: crea `outbox`, `republish_state`, `event_clock`; schema `activities`; `EnsureSchema("activities")` se generato):
  - `outbox` secondo `ApplyOutbox()`: `id` uuid NOT NULL PK `pk_outbox`; `subject` text NOT NULL; `type` text NOT NULL; `payload` bytea NOT NULL; `created_at` timestamptz NOT NULL; `published_at` timestamptz NULL; `attempts` integer NOT NULL DEFAULT 0; `last_error` text NULL; indice parziale `ix_outbox_unpublished` su `created_at` WHERE `published_at IS NULL`.
  - `republish_state`: `id` smallint NOT NULL PK `pk_republish_state`; `round` integer NOT NULL; `status` varchar(16) NOT NULL; `last_user_id` uuid NULL; `last_activity_id` uuid NULL; `updated_at` timestamptz NOT NULL (riga unica creata a runtime da T04).
  - `event_clock`: PK `pk_event_clock` `(user_id, source)` (`user_id` uuid NOT NULL, `source` varchar(32) NOT NULL); `last_occurred_at` timestamptz NOT NULL. Garantisce `OccurredAt` strettamente crescente per `(utente, fonte)` anche se l'orologio va indietro, dopo la cancellazione dell'attività e nella ripubblicazione.
  - Nessun DROP, nessun dato, nessuna modifica alle tabelle esistenti. `Down`: elimina le tre tabelle.

**Verification:**
- Run: `dotnet build Metrica.slnx -warnaserror; dotnet test src/services/activities/tests/Metrica.Activities.Tests --filter Category=Events; dotnet test src/services/activities/tests/Metrica.Activities.Tests; dotnet test tests/Metrica.IntegrationTests`
- Expected: verdi, nessun evento perso o duplicato; suite di integrazione verde (comprese `SchemaIsolation`, aggiornata alla nuova migrazione di `activities`).

**Done when:**
- Ogni modifica accettata di un'attività produce l'evento giusto nella stessa transazione, la purga produce un `ActivityRemoved` per attività e le migrazioni sono approvate.

**Suggested commit:**
`feat(activities): pubblica gli eventi sulle attività con outbox`

### T04: activities: ripubblicazione dello storico

**Status:** completed
**Covers:** REQ-004; AC-005; DEC-005
**Depends on:** T03
**Tier:** strong — lavoro in background con cursore persistito, concorrenza e migrazione.

**Action:**
- Servizio in background `RepublishService` acceso da `Republish:Enabled` (spento di default), con `Republish:Round`, `Republish:BatchSize` (predefinito 20, tetto 100) e `Republish:MaxBatchBytes` (predefinito 16 MiB: il lotto termina quando la somma dei payload lo supera) e opzioni validate con chiavi sconosciute rifiutate: legge le attività ordinate per `(user_id, id)` dopo il cursore di `republish_state`, per ciascuna prende `LockSourceAsync(utente, fonte)`, rilegge l'attività sotto lock (se è già stata cancellata la salta e avanza il cursore), costruisce `ActivityStored` con id `ForActivityRepublished(…, round)` e `OccurredAt` = `max(orologio di activities, CreatedAt, SourceUpdatedAt, ultimo di event_clock + 1 µs)` troncato al microsecondo, aggiorna `event_clock`, lo aggiunge all'outbox con `AddIfAbsentAsync` e avanza il cursore, tutto nella stessa transazione; a fine scorrimento imposta lo stato `completed` e si ferma; un `Round` nuovo ricomincia. Le righe con `Source` > 32 caratteri (anteriori al limite introdotto in T03) si saltano e si registrano senza valori; `NextInstantAsync` richiede che `LockSourceAsync` sia già stato preso; aggiornare la frase del README di `activities` su `republish_state`.
- Tabella `republish_state` creata in T03 (nessuna nuova migrazione).
- Test: tutte le attività esistenti vengono pubblicate una sola volta per giro, un secondo giro ne ripubblica di nuovo con ids diversi, il riavvio riprende dal cursore, un'attività cancellata a metà non viene pubblicata, concorrenza con gli eventi normali (nessun evento perso); `Republish:Enabled=false` non avvia nulla.
- README di `activities`: come avviare la ripubblicazione.

**Test cycle:**
1. Scrivere i test con un database vero, compresi: orologio che va indietro (`OccurredAt` comunque strettamente crescente), `SourceUpdatedAt` nel futuro seguito da una cancellazione (l'`ActivityRemoved` ha `OccurredAt` maggiore), ripubblicazione concorrente a una cancellazione sullo stesso `(utente, fonte)` (attività saltata o evento ordinato); atteso rosso.
2. Implementare; atteso verde.

**Schema changes:**
- Nessuna: `republish_state` ed `event_clock` sono create dalla migrazione di T03 (`AddOutboxAndRepublishState`).

**Verification:**
- Run: `dotnet build Metrica.slnx -warnaserror; dotnet test src/services/activities/tests/Metrica.Activities.Tests --filter Category=Republish; dotnet test tests/Metrica.IntegrationTests`
- Expected: verde; nessun cambiamento di schema.

**Done when:**
- Con `Republish:Enabled=true` ogni attività esistente genera un evento per giro, il lavoro è ripetibile, riprende dopo un riavvio e non fa nulla di default.

**Suggested commit:**
`feat(activities): ripubblica lo storico delle attività verso analytics`

### T05: identity e gateway: audience, scope e rotta di `analytics`

**Status:** completed
**Covers:** REQ-024; AC-020; DEC-012
**Depends on:** T01
**Tier:** strong — confine di sicurezza (token, scope, rotte) e molti test esistenti da adeguare.

**Action:**
- `identity`: scope `analytics` → `ApiAudiences.Analytics` in `ScopeResources`, permessi del client `metrica-gateway`, risorse dell'access token; `gateway`: scope richiesti dal BFF includono `analytics`.
- `gateway`: rotta `analytics` (`/api/analytics/{**remainder}`, policy `session`, `PathRemovePrefix "/api/analytics"`) e cluster `analytics` verso `http://127.0.0.1:5084`; il CSRF di `/api/*` resta invariato.
- Aggiornare i test che fissano scope, audience, rotte e cluster: gateway `ConfigurationFileTests`, `ManualOidc.cs`/`BffExtensions` (scope scritti a mano `activities ingestion`), `RoutingTests` (oggi `/api/analytics/x` non instradata), `BffTests`; identity `OidcSupport.AllScopes`, `OidcFlowTests`, `InternalEndpointTests`, `Metrica.Contracts.Tests/IdentityEventsTests` (tre audience) e `Metrica.IntegrationTests/Scenarios/IdentityEventsTests` se fissa le audience; README di identity e gateway (scope e rotte, nota: le sessioni già aperte richiedono un nuovo accesso).
- Verificare che il client `metrica-gateway` già presente in un database di sviluppo riceva il nuovo scope all'avvio (altrimenti dichiararlo e documentare il rimedio).

**Test cycle:**
1. Aggiornare i test in rosso (scope, rotte, cluster); atteso rosso.
2. Implementare; atteso verde.

**Verification:**
- Run: `dotnet build Metrica.slnx -warnaserror; dotnet test src/services/identity/tests/Metrica.Identity.Tests; dotnet test src/services/gateway/tests/Metrica.Gateway.Tests; dotnet test tests/Metrica.IntegrationTests`
- Expected: verde; token con audience `metrica-analytics` emessi, altre audience rifiutate dall'API di `analytics` (provato in T06/T16).

**Done when:**
- Il BFF ottiene token con l'audience di `analytics` e il gateway instrada `/api/analytics/*` con sessione e CSRF; i test esistenti sono aggiornati.

**Suggested commit:**
`feat(identity): aggiunge l'audience di analytics e la rotta del gateway`

### T06: analytics: scheletro del servizio

**Status:** completed
**Covers:** REQ-024, REQ-030; DEC-008, DEC-012
**Depends on:** T01
**Tier:** strong — nuovo host con autenticazione per audience e test del confine di sicurezza.

**Action:**
- Creare `Metrica.Analytics` (SDK Web, riferimenti a Contracts, ServiceDefaults, Messaging), `Metrica.Analytics.Formulas` (libreria senza riferimenti a progetti o pacchetti, solo BCL), `Metrica.Analytics.Tests` e `Metrica.Analytics.Formulas.Tests`; aggiungerli a `Metrica.slnx`.
- `Program.cs` sul modello di `activities`: `AddServiceDefaults`, `AddServiceAuthentication(ApiAudiences.Analytics)`, `AddNatsMessaging`, health `/ready` (database), JSON strict con enum camelCase, `AddOpenApi`, in Development `MigrateUnderLock()` con la chiave `analytics:migrations`, `public partial class Program`; `AnalyticsDbContext` vuoto con schema `analytics`; `AnalyticsDesignTimeFactory`; `appsettings.json` (Kestrel `127.0.0.1:5084`, `Nats:Url`), `appsettings.Development.json` (`Auth:*`, connection string del ruolo `analytics_svc` con password `dev_only_*`), `launchSettings.json`; test che il progetto `Formulas` non ha riferimenti.
- `scripts/dev.ps1` e `dev.sh`: aggiungere `analytics` (ordine identity, ingestion, activities, analytics, gateway), health, porta 5084, `assert_ports_free`, messaggi; `docs/getting-started.md` (cinque servizi); README di `analytics` (riscritto in T20).

**Test cycle:**
1. Test: l'host parte con la configurazione reale, `/health/live` e `/ready`, una richiesta senza token è 401, con audience diversa 401, con quella giusta 404 (nessun endpoint ancora); `Formulas` senza dipendenze; atteso rosso.
2. Implementare; atteso verde.

**Verification:**
- Run: `dotnet build Metrica.slnx -warnaserror; dotnet test src/services/analytics/tests/Metrica.Analytics.Tests; powershell -NoProfile -File scripts/dev.ps1` e `-Stop -StopInfra`
- Expected: cinque servizi `live`, arresto pulito.

**Done when:**
- Il servizio parte, è nello slnx e negli script di sviluppo e rifiuta i token con audience sbagliata.

**Suggested commit:**
`feat(analytics): aggiunge lo scheletro del servizio e gli script di avvio`

### T07: analytics: schema e consumo degli eventi

**Status:** completed
**Covers:** REQ-005, REQ-006, REQ-025; AC-002, AC-021; DEC-002, DEC-007, DEC-010, DEC-016
**Depends on:** T01, T02, T06
**Tier:** strong — migrazione di schema, ordinamento commutativo degli eventi, dati sulla salute.

**Action:**
- `AnalyticsDbContext` con le entità sotto, `ApplyInbox()`, ruoli e schema esistenti; consumatori durevoli `analytics-activity-stored`, `analytics-activity-updated`, `analytics-activity-deleted` (opzioni `Consumers:*` con `ConsumerSettings` condiviso) con validazione degli eventi in stile `EventValidationException` (mai valori nei messaggi) e handler che implementano la regola di DEC-002: applica solo se `OccurredAt` (troncato al microsecondo) è strettamente più recente dell'ultimo applicato per `(user_id, source, external_id)`, la cancellazione vince a parità, lapide con il suo istante, lock di transazione per utente e fonte.
- Gli handler salvano/aggiornano l'attività con la copia dello stream come array `double precision[]` (nessun calcolo in questo task; il calcolo è in T12, sempre nello stesso consumatore); un `ActivityUpdated` per chiave sconosciuta è un inserimento; consumatori con `AckWaitSeconds` predefinito 120 (T02 aggiunge a `ConsumerSettings.Create` il valore predefinito per consumatore, oggi 60 fisso); `activity_metrics.activity_id` e `best_efforts.activity_id` puntano a `activities.id` di analytics e le API espongono `activity_id` del servizio `activities` per i link web; la cancellazione toglie attività, metriche e record e scrive la lapide.
- Aggiornare `SchemaIsolationTests` (migrazioni esatte, ruolo `analytics_svc`) e `Database.cs` (TRUNCATE `analytics.*` con `to_regclass`).

**Test cycle:**
1. Test: duplicati, fuori ordine, cancellazione seguita da salvataggio più vecchio, ordine inverso, aggiornamento con nuovo id di `activities`, stream con colonne mancanti e nulli, 100.000 punti; atteso rosso.
2. Implementare; atteso verde.

**Schema changes:**
- Migration `InitialAnalyticsSchema` (schema `analytics`, `EnsureSchema("analytics")`). Tutte le colonne NOT NULL salvo dove scritto NULL:
  - `activities`: `id` uuid PK `pk_activities`; `user_id` uuid; `source` varchar(32); `external_id` varchar(256); `activity_id` uuid; `sport` text; `start_time` timestamptz; `elapsed_seconds`, `moving_seconds`, `distance_meters` double precision; `elevation_gain_meters`, `avg_heart_rate`, `max_heart_rate`, `avg_power_watts`, `avg_cadence` double precision NULL; `laps` jsonb; `time_offset_seconds` double precision[]; `heart_rate`, `power_watts`, `speed_mps`, `latitude`, `longitude`, `altitude_meters` double precision[] NULL; `source_updated_at` timestamptz NULL; `last_event_at` timestamptz. Indici: univoco `ux_activities_user_source_external` `(user_id, source, external_id)`; `ix_activities_user_start` `(user_id, start_time)`; `ix_activities_user_activity` `(user_id, activity_id)`.
  - `activity_tombstones`: PK `pk_activity_tombstones` `(user_id, source, external_id)`; `deleted_at` timestamptz.
  - `inbox`: struttura di `ApplyInbox()` (PK `(consumer, message_id)`).
  - `profile_values`: `id` uuid PK; `user_id` uuid; `kind` varchar(32); `valid_from` date; `value_number` double precision NULL; `value_text` varchar(16) NULL; `created_at` timestamptz; indice univoco `ux_profile_values_user_kind_from` `(user_id, kind, valid_from)`.
  - `zone_overrides`: PK `(user_id, metric)`; `metric` varchar(16); `boundaries` double precision[]; `updated_at` timestamptz.
  - `load_settings`: `user_id` uuid PK; `ctl_days` integer DEFAULT 42; `atl_days` integer DEFAULT 7.
  - `activity_metrics`: `activity_id` uuid PK, FK `fk_activity_metrics_activity` → `activities.id` ON DELETE CASCADE; `user_id` uuid; `algorithm_version` integer; `computed_at` timestamptz; `day` date; `sport` text; `tss` double precision NULL; `tss_method` varchar(16) NULL; `normalized_power` double precision NULL; `intensity_factor` double precision NULL; `pace_per_100m` double precision NULL; `vo2max_sample` double precision NULL; `vo2max_method` varchar(16) NULL; `energy_kj` double precision NULL; `energy_method` varchar(16) NULL; `zone_seconds` jsonb; `omitted` jsonb; `anomalies` jsonb; indice `ix_activity_metrics_user_day` `(user_id, day)`. Nessuna colonna `needs_recompute`.
  - `best_efforts`: PK `(activity_id, kind, window_key)` (varchar(16) entrambe); FK `fk_best_efforts_activity` → `activities.id` ON DELETE CASCADE; `user_id` uuid; `sport` text; `value` double precision; indice `ix_best_efforts_user_kind_window` `(user_id, kind, window_key)`.
  - `threshold_proposals`: `id` uuid PK; `user_id` uuid; `kind` varchar(32); `value_number` double precision; `basis` jsonb; `basis_hash` varchar(64); `confidence` varchar(16); `status` varchar(12) (`pending|confirmed|rejected|superseded`); `created_at` timestamptz; `decided_at` timestamptz NULL; indice univoco `ux_threshold_proposals_user_kind_basis` `(user_id, kind, basis_hash)`.
  - `recompute_jobs`: `id` uuid PK; `user_id` uuid; `reason` varchar(32); `from_date` date NULL; `to_date` date NULL; `algorithm_version` integer; `state` varchar(16) (`queued|running|completed|failed`); `cursor_start_time` timestamptz NULL; `cursor_activity_id` uuid NULL; `processed_count` integer DEFAULT 0; `created_at`, `updated_at` timestamptz; indice `ix_recompute_jobs_user_state` `(user_id, state)`.
  - Nessun DROP, nessun dato. `Down`: elimina le tabelle. L'implementatore riporta ogni operazione generata e ogni differenza da questo elenco prima di applicare.

**Verification:**
- Run: `dotnet build Metrica.slnx -warnaserror; dotnet test src/services/analytics/tests/Metrica.Analytics.Tests --filter Category=Consumers; dotnet test tests/Metrica.IntegrationTests`
- Expected: verde; migrazioni esattamente quelle approvate.

**Done when:**
- Gli eventi popolano `analytics` in modo idempotente e commutativo e il risultato non dipende dall'ordine di arrivo.

**Suggested commit:**
`feat(analytics): aggiunge lo schema e il consumo idempotente degli eventi sulle attività`

### T08: formule: zone, carico per attività, NP, IF e anomalie

**Status:** completed
**Covers:** REQ-010, REQ-011, REQ-012, REQ-013, REQ-019; AC-009, AC-010, AC-011, AC-012; DEC-008
**Depends on:** T06
**Tier:** standard — funzioni pure con dati di riferimento, un modulo.

**Action:**
- In `Metrica.Analytics.Formulas`: modelli di zone predefiniti da soglie (FC su FC massima e di riserva, potenza su FTP in sette zone, ritmo su soglia di ritmo, nuoto su CSS) e sostituzione dei limiti; tempo nelle zone da una serie con gli scarti reali di tempo; potenza normalizzata (media mobile 30 s, quarta potenza), IF e TSS di potenza; rTSS da ritmo e soglia; sTSS da ritmo e CSS; carico da FC (TRIMP/hrTSS) con FC massima e a riposo; ritmo per 100 m; trattamento documentato delle anomalie (valori fuori scala, salti, pause) con indicazione dell'anomalia; ogni funzione restituisce valore, metodo e, quando omessa, il motivo (`missing-stream`, `missing-threshold`, …) e porta `AlgorithmVersion`.
- Fonti e formule scritte nei commenti e raccolte per l'ADR.
- Test su dati di riferimento verificati a mano (casi noti: ora a FTP = 100 TSS, IF = 1.0; serie costante; picco impossibile; salto di quota).

**Test cycle:**
1. Scrivere i test con i risultati attesi calcolati a mano; `dotnet test src/services/analytics/tests/Metrica.Analytics.Formulas.Tests`; atteso rosso.
2. Implementare; atteso verde.

**Verification:**
- Run: `dotnet build Metrica.slnx -warnaserror; dotnet test src/services/analytics/tests/Metrica.Analytics.Formulas.Tests`
- Expected: verde; il progetto `Formulas` non ha riferimenti a progetti o pacchetti.

**Done when:**
- Zone, TSS dei tre sport e da FC, NP, IF, ritmo per 100 m e anomalie sono provati su dati di riferimento.

**Suggested commit:**
`feat(analytics): aggiunge le formule di zone, carico per attività, potenza normalizzata e anomalie`

### T09: formule: ricostruzione della distanza e record

**Status:** completed
**Covers:** REQ-013, REQ-014, REQ-019; AC-011, AC-013; DEC-008, DEC-009
**Depends on:** T06
**Tier:** standard — funzioni pure su un modulo.

**Action:**
- `Distance`: distanza cumulativa da posizione (haversine), altrimenti per integrazione della velocità, altrimenti omessa con il motivo; `BestEfforts`: potenza media migliore a 5 s, 1, 5, 20 e 60 minuti (bici), miglior tempo su 1 km, 5 km, 10 km, mezza e maratona (corsa) e su 100 m, 400 m, 1500 m (nuoto) con finestra scorrevole sulla serie ricostruita; indica per ogni record il valore e l'indice di finestra; omissione con motivo quando mancano dati o l'attività è più corta della finestra.
- Test su serie sintetiche con risultati noti (tratto piatto, intervalli, serie con buchi, stessi istanti ripetuti).

**Test cycle:**
1. Test con attesi calcolati a mano; atteso rosso.
2. Implementare; atteso verde.

**Verification:**
- Run: `dotnet build Metrica.slnx -warnaserror; dotnet test src/services/analytics/tests/Metrica.Analytics.Formulas.Tests --filter Category=Records`
- Expected: verde.

**Done when:**
- Distanza e record sono provati con casi noti, comprese le omissioni.

**Suggested commit:**
`feat(analytics): aggiunge la distanza ricostruita e le curve di miglior sforzo`

### T10: formule: CTL/ATL/TSB, riepiloghi e confronto

**Status:** completed
**Covers:** REQ-015, REQ-016, REQ-017, REQ-019; AC-014, AC-015, AC-016; DEC-008, DEC-010, DEC-017
**Depends on:** T06
**Tier:** standard — funzioni pure su un modulo.

**Action:**
- `Fitness`: carico giornaliero da risultati per attività (giorno UTC), medie mobili esponenziali dal primo giorno con attività dell'utente (valore 0 il giorno prima, giorni senza attività con carico 0) fino alla fine dell'intervallo, restituendo solo i giorni richiesti: lo stesso giorno dà lo stesso valore per qualsiasi `from` (DEC-017), costanti configurabili (predefinite 42 e 7), TSB = CTL − ATL del giorno precedente come da convenzione dichiarata; `Summaries`: settimane (lunedì-domenica UTC) e mesi di calendario con volume, tempo in movimento, dislivello e carico, totali e per sport; `Comparison`: due intervalli, valori, differenza assoluta e percentuale (assente se il valore di partenza è zero), per sport; limite di ampiezza dell'intervallo documentato e rifiutato oltre.
- Test con carichi noti su 60 giorni (calcolati a mano) e costanti 28/5; test che CTL/ATL di un giorno non dipendono da `from`.

**Test cycle:**
1. Test con attesi calcolati a mano; atteso rosso.
2. Implementare; atteso verde.

**Verification:**
- Run: `dotnet build Metrica.slnx -warnaserror; dotnet test src/services/analytics/tests/Metrica.Analytics.Formulas.Tests --filter "Category=Fitness|Category=Summaries"`
- Expected: verde.

**Done when:**
- CTL/ATL/TSB, riepiloghi e confronto coincidono con i valori di riferimento.

**Suggested commit:**
`feat(analytics): aggiunge CTL/ATL/TSB, riepiloghi e confronto tra periodi`

### T11: formule: stime di FTP, VO2max e TDEE e proposte di soglia

**Status:** completed
**Covers:** REQ-008, REQ-018, REQ-019; AC-008, AC-017; DEC-008, DEC-011, DEC-016
**Depends on:** T06, T09
**Tier:** standard — funzioni pure su un modulo, metodi già decisi.

**Action:**
- `Estimates`: FTP (95% della migliore potenza media su 20 minuti negli ultimi 90 giorni), VO2max in corsa (equazione ACSM del ritmo su tratti costanti con FC ≥ 70% della riserva, scalata per la percentuale di riserva) e in bici (equazione ACSM sul miglior sforzo di 5 minuti con il peso), andamento nel tempo; TDEE giornaliero (Mifflin-St Jeor con altezza, peso, età, sesso, più energia netta delle attività: potenza in bici, ritmo in corsa, altrimenti equazione di Keytel dalla FC); ogni stima restituisce valore, metodo, dati usati, confidenza (`low|medium|high` con regola documentata) e limiti, oppure il motivo dell'assenza; `ThresholdProposals`: proposta di FTP e di FC massima osservata con spiegazione e `basis_hash` stabile per non riproporre un rifiuto sugli stessi dati.
- Campioni per attività (`Vo2maxSample` da stream in corsa e dal miglior sforzo di 5 minuti in bici; `ActivityEnergy` netta) e serie (`Vo2maxTrend` dai campioni, `DailyEnergyExpenditure` = metabolismo basale + energia del giorno, `FtpEstimate` dai record a 20 minuti); `ThresholdProposals` con regola `superseded` e `basis_hash` (DEC-016).
- Fonti nei commenti e per l'ADR; test con casi noti.

**Test cycle:**
1. Test con attesi calcolati a mano; atteso rosso.
2. Implementare; atteso verde.

**Verification:**
- Run: `dotnet build Metrica.slnx -warnaserror; dotnet test src/services/analytics/tests/Metrica.Analytics.Formulas.Tests --filter Category=Estimates`
- Expected: verde.

**Done when:**
- Le tre stime e le proposte di soglia sono provate con casi noti e dichiarano metodo, dati, confidenza e limiti.

**Suggested commit:**
`feat(analytics): aggiunge le stime di FTP, VO2max e TDEE e le proposte di soglia`

### T12: analytics: calcolo delle metriche per attività

**Status:** completed
**Covers:** REQ-005, REQ-010, REQ-011, REQ-013, REQ-014, REQ-020; AC-001, AC-003, AC-010, AC-011, AC-013; DEC-007, DEC-010, DEC-015, DEC-016
**Depends on:** T07, T08, T09, T11
**Tier:** strong — orchestra formule, profilo storico, transazioni e idempotenza.

**Action:**
- `ActivityMetricsCalculator`: per un'attività legge i valori del profilo in vigore alla data (con storico), le zone (predefinite o sostituite), chiama le formule e scrive `activity_metrics` e `best_efforts` con `algorithm_version`, motivi di omissione e anomalie, in una transazione; sostituisce completamente i risultati precedenti dell'attività.
- Dopo il consumo di un evento (T07) l'handler richiama il calcolatore nella stessa transazione sempre, senza flag di rinvio; salva i campioni per le stime (DEC-016) e genera le proposte con upsert; valore di profilo in vigore secondo DEC-015; test con l'attività più grande nell'`AckWait`; una cancellazione rimuove metriche e record; carico di quel giorno e dei seguenti si ricava in lettura (DEC-010).
- `AlgorithmVersion` da `IAlgorithmVersionProvider` (predefinito costante, sostituibile nei test) con test che fallisce se una formula cambia senza incrementarla (hash dei risultati su dati di riferimento).
- Test: AC-001 (bici con potenza e FC), AC-003 a livello di servizio, omissioni, anomalie, aggiornamento che cambia lo stream.

**Test cycle:**
1. Test con database vero e dati di riferimento; atteso rosso.
2. Implementare; atteso verde.

**Verification:**
- Run: `dotnet build Metrica.slnx -warnaserror; dotnet test src/services/analytics/tests/Metrica.Analytics.Tests --filter "Category=Consumers|Category=Metrics"; dotnet test tests/Metrica.IntegrationTests`
- Expected: verde.

**Done when:**
- Ogni attività consumata ha metriche e record coerenti con le formule e ricalcolati a ogni aggiornamento e cancellazione.

**Suggested commit:**
`feat(analytics): calcola e conserva le metriche per ogni attività`

### T13: analytics: API del profilo, delle proposte e delle zone

**Status:** completed
**Covers:** REQ-006, REQ-007, REQ-008, REQ-009, REQ-010, REQ-021, REQ-023; AC-006, AC-007, AC-008, AC-009, AC-020; DEC-011, DEC-012, DEC-015, DEC-016
**Depends on:** T07, T11, T12
**Tier:** strong — API pubblica, validazione, dati sulla salute, effetto di ricalcolo.

**Action:**
- Endpoint `GET /profile`, `PUT /profile/values` (kind, `valid_from`, valore; kinds: `hr_max`, `hr_rest`, `ftp`, `run_threshold_pace`, `css`, `weight`, `height`, `birth_date`, `sex`), `DELETE /profile/values/{id}`, `GET /profile/proposals`, `POST /profile/proposals/{id}/confirm|reject`, `GET /zones`, `PUT /zones/{metric}`, `PUT /load/settings`; validazione dei limiti fisiologici e dei formati con errori per campo come codici `type` (nessun testo libero, nessun valore nei messaggi); tutto limitato all'utente del token (id mai preso dalla richiesta); ogni aggiunta, modifica o cancellazione di un valore di profilo di qualsiasi `kind` salvo `height` (usati dai calcoli: `hr_max`, `hr_rest`, `ftp`, `run_threshold_pace`, `css`, `weight`, `birth_date`, `sex`) crea un lavoro in `recompute_jobs` con l'intervallo di DEC-015 (esecuzione in T14); `PUT /zones/{metric}` crea un lavoro su tutto lo storico dell'utente degli sport che usano quella metrica; `PUT /load/settings` non crea lavori (la curva si calcola in lettura); colonna e unità di ogni `kind`: numeri in `value_number` (FC in bpm, `ftp` in W, `run_threshold_pace` in m/s, `css` in m/s, `weight` in kg, `height` in cm), `birth_date` come data ISO e `sex` (`male|female`) in `value_text`; metriche delle zone `hr|power|run_pace|swim_pace` (`hr` tutti gli sport, `power` bici, `run_pace` corsa, `swim_pace` nuoto), `GET /zones?on=<data>`; conferma di una proposta crea il valore di profilo (`valid_from` = oggi UTC) nella stessa transazione e un rifiuto marca `basis_hash`.
- Log senza valori del profilo; OpenAPI documentato.
- Test: AC-006 (storico), AC-007 (validazione), AC-008, AC-009 (richiesta del ricalcolo per ogni kind che lo richiede), AC-020 (isolamento, audience, CSRF dal browser è del gateway), nessun dato nei log.

**Test cycle:**
1. Test API con host vero e database; atteso rosso.
2. Implementare; atteso verde.

**Verification:**
- Run: `dotnet build Metrica.slnx -warnaserror; dotnet test src/services/analytics/tests/Metrica.Analytics.Tests --filter "Category=Profile|Category=Api"`
- Expected: verde.

**Done when:**
- Profilo, proposte e zone si leggono e modificano con validazione, isolamento per utente e richiesta di ricalcolo.

**Suggested commit:**
`feat(analytics): espone le API del profilo fisiologico, delle proposte di soglia e delle zone`

### T14: analytics: ricalcolo in background e versione dell'algoritmo

**Status:** completed
**Covers:** REQ-019, REQ-021, REQ-022; AC-009, AC-018, AC-019; DEC-007, DEC-010
**Depends on:** T12, T13
**Tier:** strong — lavoro in background, concorrenza, idempotenza, interruzione.

**Action:**
- Servizio in background che esegue `recompute_jobs` per utente e intervallo, a lotti (`Recompute:BatchSize`, predefinito 25) con cursore `(start_time, activity_id)` persistito, lease con `FOR UPDATE SKIP LOCKED`, idempotente e interrompibile (arresto ordinato rimette il lavoro in coda senza perdere avanzamento); un nuovo lavoro dello stesso utente che si sovrappone assorbe o rimpiazza il precedente senza doppioni; all'avvio, se la versione dell'algoritmo è cambiata, crea un lavoro per ogni utente con risultati di versione precedente (REQ-022); opzioni validate con chiavi sconosciute rifiutate, `Recompute:Enabled` predefinito acceso.
- `GET /status`: `{ state: idle|recomputing, openJobs, algorithmVersion }` per l'utente, senza dati personali; le letture (T15) indicano `recomputing`.
- Test: AC-018 (200 attività, cambio di FTP, letture rapide durante il ricalcolo, interruzione e ripresa, risultato uguale al calcolo da zero), AC-019 (incremento di versione), cambio di soglia durante un ricalcolo.

**Test cycle:**
1. Test con database vero e tempi controllati; atteso rosso.
2. Implementare; atteso verde.

**Verification:**
- Run: `dotnet build Metrica.slnx -warnaserror; dotnet test src/services/analytics/tests/Metrica.Analytics.Tests --filter Category=Recompute`
- Expected: verde.

**Done when:**
- Il ricalcolo si avvia da solo, è ripetibile e interrompibile e al termine i risultati coincidono con un calcolo da zero.

**Suggested commit:**
`feat(analytics): ricalcola le metriche in background e alla variazione della versione`

### T15: analytics: API di lettura di metriche, carico, riepiloghi, record, stime e confronto

**Status:** completed
**Covers:** REQ-015, REQ-016, REQ-017, REQ-018, REQ-023; AC-014, AC-015, AC-016, AC-017, AC-020; DEC-010, DEC-011, DEC-017
**Depends on:** T10, T11, T14
**Tier:** strong — API pubblica, query per utente e intervallo, contratto OpenAPI.

**Action:**
- Endpoint `GET /activities/{activityId}/metrics` (chiave `(user_id, activity_id)` con l'indice di T07; 404 se sconosciuta o di altro utente), `GET /load?from&to`, `GET /summaries?period&from&to`, `GET /records`, `GET /estimates`, `GET /compare?aFrom&aTo&bFrom&bTo`; calcolo in lettura con le funzioni pure di T10/T11 a partire da `activity_metrics`, `best_efforts`, profilo e impostazioni di carico dell'utente; intervalli invertiti, nel futuro o oltre il limite documentato rifiutati con `type`; le risposte includono `recomputing` e le versioni; spiegazione per ogni numero (metodo, dati usati, limiti) come codici e parametri, mai testo libero con dati.
- OpenAPI di `analytics` completo; test su dati di riferimento per ogni endpoint, isolamento per utente e audience, nessun dato personale nei log.

**Test cycle:**
1. Test API con host vero e dati noti; atteso rosso.
2. Implementare; atteso verde.

**Verification:**
- Run: `dotnet build Metrica.slnx -warnaserror; dotnet test src/services/analytics/tests/Metrica.Analytics.Tests`
- Expected: verde (suite intera di `analytics`).

**Done when:**
- Tutte le letture previste sono disponibili, corrette sui dati di riferimento e isolate per utente.

**Suggested commit:**
`feat(analytics): espone le API di lettura di carico, riepiloghi, record, stime e confronto`

### T16: integrazione: `analytics` con i servizi veri, privacy e ruoli

**Status:** completed
**Covers:** REQ-003, REQ-004, REQ-005, REQ-009, REQ-020, REQ-021, REQ-024, REQ-025, REQ-026; AC-001, AC-002, AC-003, AC-004, AC-005, AC-018, AC-020, AC-021, AC-022
**Depends on:** T03, T04, T05, T14, T15
**Tier:** strong — cinque servizi veri, NATS, ricalcolo, privacy.

**Action:**
- `EndToEndSystem`: `SystemOptions.Analytics` (alias di progetto `AnalyticsApp`, `AnalyticsService`, cluster `analytics` nel gateway, durevoli di `analytics`, attesa del relay di `activities`), `LogLeakLedger` con `analytics`, `NatsProbe` (nuovi subject e durevoli), `Database.cs` (TRUNCATE di `activities.outbox` e `analytics.*`), sonde di privacy con peso, altezza, età, sesso, frequenze e potenze.
- Scenari `Category=Analytics`: file e Strava che raggiungono `analytics` attraverso `ingestion` → `activities` → `analytics` (AC-001), duplicati e ordine (AC-002), aggiornamento e cancellazione con carico atteso (AC-003), revoca di Strava (AC-004), ripubblicazione dello storico (AC-005), ricalcolo dopo cambio di FTP via gateway con sessione e CSRF (AC-018, AC-020), token di altro utente e altra audience (AC-020); `SchemaIsolation` esteso ad `analytics_svc` e migrazioni esatte (AC-021); privacy di log e tracce (AC-022).
- Suite esistenti verdi.

**Test cycle:**
1. Scrivere gli scenari; `dotnet test tests/Metrica.IntegrationTests --filter Category=Analytics`; atteso rosso.
2. Sistemare il cablaggio (un difetto di servizio si corregge nel task che lo ha introdotto o si dichiara se minimo).
3. Rilanciare l'intera suite di integrazione.

**Verification:**
- Run: `dotnet test tests/Metrica.IntegrationTests`
- Expected: verde (89 esistenti più i nuovi), nessuna perdita nei log.

**Done when:**
- Gli AC lato servizi sono provati con i cinque servizi veri.

**Suggested commit:**
`test(integration): prova analytics con i servizi veri, la privacy dei log e i ruoli`

### T17: web: fondamenta di analytics e profilo

**Status:** completed
**Covers:** REQ-027, REQ-029; AC-023, AC-025; DEC-012, DEC-013
**Depends on:** T15
**Tier:** standard — interfaccia su API già definite, con test e traduzioni.

**Action:**
- `pnpm -C src/web gen:api` (script nuovo `gen:api:analytics`, aggiunto anche all'aggregato `gen:api`, verso `http://127.0.0.1:5084/openapi/v1.json`, `src/shared/api/analytics.d.ts`), `createAnalyticsClient` e `ANALYTICS_BASE_URL` (`<base>/analytics`) con middleware CSRF e 401; dipendenza Recharts (`pnpm add recharts`, lockfile aggiornato); `fakeAnalyticsApi.ts`; voce di navigazione `/analisi` (tipi unione e chiavi `nav.*`), rotta e pagina `AnalisiPage` con layout, stati di caricamento, vuoto, errore, `recomputing`; sezione Profilo (valori con storico, aggiunta/correzione/cancellazione con errori per campo, proposte da confermare con spiegazione, zone e costanti di carico); testi it/en dai codici `type`, mai dal server; test di parità delle chiavi.
- Vitest per profilo, errori, accessibilità di base, nessun dato in `localStorage` o URL; Playwright con API intercettate a 375 e 1280 px.

**Test cycle:**
1. Scrivere i test; `pnpm -C src/web test`; atteso rosso.
2. Implementare.
3. `pnpm -C src/web lint; test; build; test:e2e`; atteso verde.

**Verification:**
- Run: `pnpm -C src/web lint; pnpm -C src/web test; pnpm -C src/web build; pnpm -C src/web test:e2e`
- Expected: verde, nessuno scorrimento orizzontale.

**Done when:**
- La pagina Analisi esiste con il profilo gestibile e gli stati richiesti.

**Suggested commit:**
`feat(web): aggiunge la pagina Analisi con il profilo fisiologico`

### T18: web: curva di forma, riepiloghi, record, stime e confronto

**Status:** completed
**Covers:** REQ-027, REQ-029; AC-023, AC-025; DEC-013
**Depends on:** T17
**Tier:** standard — interfaccia e grafici su API già definite.

**Action:**
- Sulla pagina Analisi: curva CTL/ATL/TSB per un intervallo scelto (Recharts, con alternativa testuale/tabella accessibile e legenda), riepiloghi settimanali e mensili, record personali con collegamento all'attività, stime di VO2max/FTP/TDEE con confidenza e avvertenza di indicatività, confronto tra due periodi con differenze assolute e percentuali (assenti se zero); ogni numero ha una spiegazione consultabile (metodo, dati usati, limiti) costruita dai codici e dai parametri dell'API; stati di caricamento, vuoto, errore e «in aggiornamento»; testi it/en; 375 e 1280 px senza scorrimento orizzontale.
- Vitest (dati noti, stati, accessibilità, nessun segreto) e Playwright con API intercettate.

**Test cycle:**
1. Scrivere i test; atteso rosso.
2. Implementare.
3. `pnpm -C src/web lint; test; build; test:e2e`; atteso verde.

**Verification:**
- Run: `pnpm -C src/web lint; pnpm -C src/web test; pnpm -C src/web build; pnpm -C src/web test:e2e`
- Expected: verde.

**Done when:**
- La pagina mostra forma, riepiloghi, record, stime e confronto con spiegazioni e stati.

**Suggested commit:**
`feat(web): mostra curva di forma, riepiloghi, record, stime e confronto tra periodi`

### T19: web: zone e carico nel dettaglio attività

**Status:** completed
**Covers:** REQ-028, REQ-029; AC-024, AC-025; DEC-013
**Depends on:** T17
**Tier:** standard — composizione tra feature su API già definite.

**Action:**
- `ActivityDetailPage` accetta una sezione opzionale; la composizione in `app` (router) passa il componente `ActivityMetricsSection` della feature `analytics` (nessun import tra feature, regola di lint invariata) che chiama `GET /activities/{id}/metrics`: tempo nelle zone, TSS con metodo, NP/IF, oppure i dati mancanti con il motivo da codice; «in aggiornamento» durante il ricalcolo; errori e 404 gestiti senza bloccare il resto del dettaglio; testi it/en.
- Vitest e Playwright (con e senza stream, con ricalcolo in corso) a 375 e 1280 px.

**Test cycle:**
1. Scrivere i test; atteso rosso.
2. Implementare.
3. `pnpm -C src/web lint; test; build; test:e2e`; atteso verde.

**Verification:**
- Run: `pnpm -C src/web lint; pnpm -C src/web test; pnpm -C src/web build; pnpm -C src/web test:e2e`
- Expected: verde.

**Done when:**
- Il dettaglio mostra zone e carico o il motivo dell'assenza.

**Suggested commit:**
`feat(web): mostra zone e carico nel dettaglio dell'attività`

### T20: verifica finale, ADR e documentazione

**Status:** completed
**Covers:** REQ-030, REQ-031; DEC-014
**Depends on:** T16, T18, T19
**Tier:** standard — verifica complessiva e allineamento documentale.

**Action:**
- `ARCHITECTURE/adr/0011-analisi-e-metriche.md` (Accettata: DEC-001…DEC-017, formule e fonti, limiti: nessun fuso per atleta, nessuna cancellazione dell'account, nessuna retention di outbox e inbox, copia dello stream in due servizi, distanza ricostruita, duplicati tra fonti contati due volte), `ARCHITECTURE/` 01, 02, 03, 04, 05, 06, 08, README (indice, tabella ADR, voce grafici chiusa), README di analytics, activities, identity, gateway, contracts, Messaging, `docs/getting-started.md` (cinque servizi, nuovo accesso per lo scope, ripubblicazione dello storico, `Republish:*`), `README.md` radice (stato e roadmap).
- `pnpm -C src/web gen:api` con i servizi avviati da `scripts/dev.ps1` e confronto dei tipi; `coverage.md` (REQ/AC → verifica eseguita); verifica completa (vedi *Final verification*).

**Verification:**
- Run: vedi *Final verification*.
- Expected: tutto verde.

**Done when:**
- La documentazione descrive ciò che esiste e ogni `REQ-*` e `AC-*` ha una verifica eseguita.

**Suggested commit:**
`docs(architecture): documenta analytics e le metriche di allenamento`

## Final verification

1. `dotnet build Metrica.slnx -warnaserror`
2. `dotnet test Metrica.slnx` (compresi `Metrica.Analytics.Tests`, `Metrica.Analytics.Formulas.Tests`, `Metrica.Activities.Tests`, `Metrica.Identity.Tests`, `Metrica.Gateway.Tests`, `Metrica.Ingestion.Tests`, `Metrica.Messaging.Tests`, `Metrica.IntegrationTests`).
3. `pnpm -C src/web install --frozen-lockfile; pnpm -C src/web lint; pnpm -C src/web test; pnpm -C src/web test:e2e; pnpm -C src/web build`
4. Con i servizi avviati da `scripts/dev.ps1`: `pnpm -C src/web gen:api` e confronto dei tipi con quelli committati (attenzione ai fine riga).
5. Copertura: ogni `REQ-*` e `AC-*` ha un esito verificato (`coverage.md`); CI di GitHub Actions verde.

## Risks and rollback

- **Peso degli eventi:** un `ActivityStored` con stream completo arriva a ~8 MiB per riga outbox e la ripubblicazione ne moltiplica il numero; senza retention dell'outbox le righe pubblicate restano. Mitigazione: lotti piccoli e configurabili, un messaggio che fallisce sempre blocca quelli dopo (limite noto di Messaging, dichiarato).
- **Formule e metodi:** i risultati dipendono da metodi pubblicati (ACSM, Mifflin-St Jeor, Keytel, Coggan): vanno verificati con dati di riferimento a mano; il rischio è un numero plausibile ma sbagliato. Mitigazione: test con attesi calcolati a mano, ADR con le fonti, versione dell'algoritmo e ricalcolo.
- **Dati sulla salute:** peso, altezza, età, sesso e frequenze non hanno un canale di cancellazione (`UserDeleted` assente): residuo dichiarato.
- **Sessioni già aperte:** non hanno lo scope `analytics`; serve un nuovo accesso (nota in documentazione).
- **Volume dei dati:** lo stream è copiato in `analytics` (circa il doppio); gli array compressi da TOAST contengono il costo; da rivalutare con molti dati.
- **Ricalcolo e carico:** un cambio di soglia ricalcola migliaia di attività; il lavoro è a lotti e interrompibile; la lettura della curva su molti anni è limitata da un tetto di intervallo.
- **Tre feature precedenti toccate:** `Metrica.Messaging`, `ingestion`, `activities`, `identity`, `gateway` cambiano con test esistenti da aggiornare: ogni task li elenca e li verifica con le suite complete.
- **Migrazioni:** due, ciascuna con approvazione e `Down`; rollback con `dotnet ef migrations remove` solo su richiesta e prima di applicazioni in ambienti condivisi.
- **Portata:** 20 task, 11 `strong` con revisione indipendente; si può rallentare fermandosi dopo T05 (activities e identity pronti), dopo T12 (calcolo per attività), dopo T16 (backend provato) per rivalutare.
- **Rollback generale:** il lavoro è su `feature/analytics`; tornare a `master` annulla tutto senza effetti sull'infrastruttura.

## Review record

- **Revisione indipendente (2026-12-07):** quattro giri con un revisore a sola lettura. Esito finale **Approved**, nessun bloccante residuo.
  - Giro 1: 9 bloccanti (copia dello stream senza quota, input delle stime, vigenza del profilo, orologio di `ActivityRemoved`, indice `(user_id, activity_id)`, test rotti da T03/T05, tier di T06, `gen:api`, elenco migrazioni) corretti; nuove DEC-015 e DEC-016.
  - Giro 2: 6 bloccanti (collisione di nome con `ActivityDeleted` di `ingestion` → `ActivityRemoved`; test rotti di T03; regola di avvio CTL/ATL → DEC-017; ricalcoli per kind di profilo e zone; nomi metriche di zona; DEC-015/016/017 vincolanti) corretti.
  - Giro 3: 3 bloccanti (sorgente della monotonia → tabella `event_clock`; righe esatte dei test di T03; default `AckWait` per consumatore in T02) corretti.
  - Giro 4: 1 bloccante (ripubblicazione senza `event_clock` né lock) corretto.
  - Note da portare nell'ADR (T20): ripubblicazione che sovrascrive con lo snapshot corrente (innocuo); attività con `Source` > 32 caratteri accettate da `activities` finirebbero in DLQ in `analytics`; `MaxBatchBytes` ≥ attività massima; nessuna retention dell'outbox. Da recepire nei task: formule e soglie di T08/T11 da fissare nel codice con fonti; lock tra ricalcolo (T14) e consumatore per utente/fonte; riga `ActivityDeleted (di activities)` in `src/shared/contracts/README.md` → `ActivityRemoved` (T01).
  - Da T06 per T20 e T13/T07: aggiornare i riferimenti a «quattro servizi» in `ARCHITECTURE/05-infrastructure.md`, `ARCHITECTURE/01-services.md` e `README.md`, e la menzione di `Dev:UserId` per `analytics` in `docs/getting-started.md` e negli script di sviluppo; T13: il fallback autenticato dà 404 (non 405) per un metodo HTTP sbagliato su un percorso esistente; T07: controllare il log di avvio su un database nuovo (l'evento Error di EF sulla history table è atteso).
  - Da T07 per T13 e T16: validare `ctl_days`/`atl_days` con minimo 1 (EF sostituirebbe 0 col default); estendere `SchemaIsolationTests.Ac016` alla cronologia di `analytics` quando T16 avvia il servizio; la cadenza dello stream non è salvata (solo `avg_cadence`), come da DEC-007.
  - Da T08 per T12/T13/T20: il servizio passa a `LoadFormulas` il sesso del profilo se presente (altrimenti coefficienti Banister maschili, metodo senza suffisso) e converte in m/s i ritmi dell'utente per le zone di ritmo; convenzioni documentate in `FORMULAS.md` da portare nell'ADR: zone di nuoto con percentuali di Friel sul CSS, hrTSS con riferimento 1 h all'85% della riserva = 100 (il profilo non ha la FC di soglia), sport `other` con ripiego sulla FC, `ElevationFormulas.Gain` senza livellamento (il rumore GPS sovrastima il dislivello), salti di posizione GPS rimandati a T09.
  - Da T09 per T12/T20: chiavi dei record `power` (`5s`,`1min`,`5min`,`20min`,`60min`), `time` (`1km`,`5km`,`10km`,`half`,`marathon`,`100m`,`400m`,`1500m`); i record non attraversano pause, valori mancanti o salti GPS (un dropout di potenza, anche isolato, interrompe la finestra: record da 20 min sotto-rilevato con dropout, da dichiarare nell'ADR); `AlgorithmInfo.Version` resta 1.
  - Da T10 per T15/T20: EMA con fattore 1/N (definizione TrainingPeaks), TSB = CTL−ATL del giorno precedente (0 fino al primo giorno con attività), costanti 1–365, intervallo massimo 1830 giorni (5 anni) rifiutato con `range-too-large` (anche per ciascun intervallo del confronto), periodi vuoti inclusi con zeri, dislivello assente = 0, percentuale del confronto assente se la base A è zero; T15 mappa i motivi `range-too-large`, `invalid-range`, `invalid-constant`, `invalid-input` su codici di errore `type` dell'API.
  - Da T11 per T12/T15/T20: l'estrazione dei record a 20 min da `BestEfforts`, dei massimi di FC per attività, dell'età in anni e del sesso/peso dal profilo è del chiamante (T12); le unità sono miste di proposito (`BasalMetabolicRateKcal` in kcal/die, energia e TDEE in kJ); efficienza 24% applicata all'energia netta (convenzione dichiarata nei limiti `efficiency-assumed`); `basis_hash` = SHA-256 sullo sforzo migliore (un nuovo sforzo più debole non rimette in gioco un rifiuto); `DecideProposal` non gestisce una proposta pending diventata superflua perché la soglia ora coincide (da gestire in T12/T13); VO2max in corsa senza termine di pendenza; la FC massima non ha finestra temporale interna.
  - Da T12 per T13/T14/T20: ordine dei lock = lock di fonte `(utente, fonte)`, poi lock per utente sulle proposte (`analytics:proposals:<user>`); T14 lo rispetta e chiama `ActivityMetricsCalculator.CalculateAsync` dentro una transazione già aperta con il lock di fonte preso; `ObservedHeartRatesAsync` costa O(N²) in aggregato su ripubblicazione massiva/ricalcolo (salvare il massimo di FC per attività se serve); `MethodCodes` accorcia i metodi a 16 caratteri con ripiego a hash non reversibile per i metodi non mappati; golden hash `004eabaf…56644` per `AlgorithmInfo.Version` 1 (aggiornare insieme a ogni cambio di formula); un difetto di T09 (record di potenza quadratici con potenza in rampa) è stato corretto in T12 con fusione lineare (403 s → ~1 s su 100.000 punti), valori invariati; il test parallelo delle proposte è probabilistico (6 ripetizioni) e il test sul lock usa un'attesa temporale, non `pg_locks`.
  - Da T13 per T14/T15/T16/T17/T20: **T14 deve chiudere la corsa tra calcolatore e profilo**: `ActivityMetricsCalculator.CalculateAsync` legge profilo e zone prima del lock per utente, quindi un PUT di profilo concorrente può lasciare metriche calcolate col profilo vecchio senza che un lavoro le rivisiti (soluzione: a fine lavoro rielaborare le attività con `computed_at` precedente a `job.created_at`, oppure prendere `UserLocks.AcquireAsync` all'inizio del calcolo accettando di serializzare le fonti dello stesso utente); i lavori di ricalcolo sono scritti con `state='queued'`, `reason` = `profile:<kind>` o `zones:<metrica>` (lo sport per le zone si ricava dalla `reason`: `hr` tutti, `power` bici, `run_pace` corsa, `swim_pace` nuoto), `from_date`/`to_date` giorni UTC inclusi con null = illimitato, nessuna fusione dei lavori; **API aggiunte oltre il piano**: `GET /load/settings`, `DELETE /zones/{metric}` (ripristina i predefiniti), `GET /profile?on=`, risposta di `GET /zones` con `omittedReason`; errori `type` = `urn:metrica:problem:<codice>`; tetto di 100 proposte nell'elenco; T15/T17 aggiornano `gen:api`/client dal documento OpenAPI di `analytics`; T16: aggiungere un gestore globale delle eccezioni con risposta fissa e verificare i log (privacy), valutare un tetto di valori per tipo di profilo (~1000) e il costo O(n²) di `IsHeartRateConsistent`; un metodo HTTP sbagliato o un id non GUID danno 404 (fallback), non 405.
  - Da T14 per T15/T16/T20: `IRecomputeStatus` (`GetAsync`, `IsRecomputingAsync`) è il servizio che T15 usa per indicare `recomputing` nelle letture; `GET /status` esiste; i `CalculateAsync` ora prendono il lock per utente all'inizio (chiude la corsa col profilo di T13; i calcoli di fonti diverse dello stesso utente si serializzano); lease senza colonna (`running` + `updated_at` come gettone), `LeaseSeconds` min 30 predefinito 120, `MaintenanceSeconds` 3600, `RetentionDays` 30 (cancella `completed` e i `failed` di versione); limiti dichiarati per l'ADR/README: nessun indice su `activity_metrics.algorithm_version` (seq scan oraria, un indice richiede migrazione), `best_efforts` senza colonna versione, job di profilo non ristretti per sport, un worker per istanza fa un job alla volta (nessuna equità tra utenti), contatore dei guasti per istanza, controllo finale `computed_at < created_at` sensibile agli orologi; **T16 (privacy)**: EF Core registra da sé «Failed executing DbCommand» con il testo dell'eccezione del database anche a livello Error: in produzione filtrare la categoria `Microsoft.EntityFrameworkCore.Database.Command` (o verificare che i messaggi Postgres non contengano dati) e coprirlo con il rilevatore di perdite; gli host di prova hanno `Recompute:Enabled=false` (il worker si accende via `extraSettings`); T16 deve avviare il worker nel sistema end-to-end.
  - Da T15 per T16/T17/T18/T20: sei letture in `analytics` (`GET /activities/{id}/metrics`, `/load`, `/summaries`, `/records`, `/estimates`, `/compare`), JSON camelCase, unità nei nomi (`distanceMeters`, `movingSeconds`, `*Kj`, `Watts`), `recomputing` e `algorithmVersion` in ogni risposta, metodi decodificati, `to` nel futuro (secondo UTC) → 400 `invalid-range` (i client in altri fusi inviano «oggi UTC»), limite 1830 giorni → `range-too-large` (1830 accettati), parametri malformati → `invalid-query`, dati salvati corrotti (`invalid-constant`/`invalid-input`) → 500 con `LogWarning` del solo codice; `/records` sempre 13 voci (valore/attività/giorno o `omittedReason`), `/estimates` default ultimi 30 giorni e FTP a 90 giorni riferita a `to`, VO2max con lead-in di 27 giorni, TDEE con `omittedDays`; la prima e l'ultima settimana/mese dei riepiloghi possono sporgere dall'intervallo ma contano solo le attività dell'intervallo; un'attività senza riga di metriche dà lo stesso 404 di una sconosciuta; `/estimates` a 1830 giorni ~640 ms (il percorso più lento), `/load` e `/summaries` < 100 ms su 3000 attività; **la revisione ha corretto un difetto di T11**: i limiti del TDEE e del trend VO2max ora seguono i metodi presenti (`keytel-wide-error`, `efficiency-assumed`, `no-grade`, ecc.), il golden hash di `AlgorithmGoldenTests` è ora `45bd8d25…180b` (prima `004eabaf…6644`: solo limiti, valori numerici invariati, `AlgorithmInfo.Version` resta 1 perché non rilasciata) e i nomi dei metodi nel golden sono quelli davvero prodotti; limite non propagato: `beyond-acsm-power-range` per campione non compare nel trend; T16: gestore globale delle eccezioni (un NaN salvato in `best_efforts`/`energy_kj` farebbe fallire la serializzazione) e porta casuale del banco di prova occasionalmente in uso (flake `address already in use`).
  - Da T16 per T20 e per il close: **ADR 0011 / README**: (a) il filtro dei log di EF in `analytics` (`Microsoft.EntityFrameworkCore.Update` e `Query` a `None`, `Database.Command` a `Warning`) è difesa in profondità: Npgsql di default non mette i valori nei messaggi; residuo dichiarato: `Database.Transaction` e `Database.Connection` a Warning in analytics e le stesse categorie EF non filtrate in `activities`, `ingestion`, `identity` (stessa correzione in un intervento separato, con test); (b) `EventConsumer` in `Metrica.Messaging` logga solo il tipo dell'eccezione, senza la causa radice; (c) tetto di 1000 valori per `(utente, kind)` con 409 `profile-value-limit`; (d) gestore globale `UnhandledErrorMiddleware` (500 fisso `urn:metrica:problem:internal-error`, `BadHttpRequestException` lasciata al suo 4xx); (e) i test di integrazione non usano più le porte 5080-5084 (porte effimere/preallocate), `Outbox:PollIntervalMs=100` per `activities` in tutto il rig, `Recompute` BatchSize 5/Poll 1 s solo nel rig; (f) nessun canale `UserDeleted` (DEC-014): dichiararlo; (g) l'audit NuGet (NU1902 su `Microsoft.AspNetCore.Identity.EntityFrameworkCore` 10.0.15 e NU1903 su `Microsoft.Bcl.Cryptography` 10.0.2) rompe `-warnaserror` in tutta la soluzione dal 2026-12-10: decisione dell'utente, non è di questa feature; il nome del test `Ac016_...` è cambiato (`plan.md`/`strava-sync/coverage.md` citano ancora il vecchio nome).
  - Da T17 per T18/T19/T20: punti di estensione della pagina Analisi: una riga in `analysisSections` (`src/web/src/features/analytics/page/sections.ts`), avvolgere la sezione in `AnalysisSection`, chiamare `useReportRecomputing(source, flag)` quando una risposta porta `recomputing` (`RecomputingProvider` interroga `/status` ogni 4 s solo durante il ricalcolo e invalida le query al termine), chiavi di query da `analyticsKeys`; Recharts è installato ma non ancora usato; pace e CSS sono inseriti e salvati in m/s con aiuto di conversione min/km e min/100 m; i nomi server delle zone non si mostrano (traduzione per metrica e numero zona); un 401 su una scrittura porta al login (comportamento standard dell'app); il client non verifica `hr_rest < hr_max` (errore del server da codice); **T20**: lo schema OpenAPI di `ProposalEntry.explanation` è emesso come `Record<string, never>` dal generatore (ridefinito a mano in `analyticsApi.ts` e nel fake): correggere lo schema lato .NET (oggetto con proprietà aggiuntive) e rigenerare; nuovi componenti condivisi `SelectField` e prop `invalid` di `TextField`; helper di test `storedKeys` in `src/test/storedText.ts`.
  - Da T18 per T19/T20: componente riusabile `Explanation` (`src/web/src/features/analytics/display/Explanation.tsx`, testi da `explainCodes.ts`) con metodo, fonti, dati usati, limiti e versione dall'API via codici; `RequestError` con `scope` per i codici di intervallo; `ChartFigure`/`TableDisclosure`/`ScrollRegion` (la regione di scorrimento è `relative` altrimenti le celle sr-only allargano la pagina), grafici Recharts caricati in lazy (chunk separati) ma il chunk indice supera i 500 kB (avviso di Vite, da valutare in T20: non verificato se preesisteva); `vite.config.ts` con `testTimeout` 20 s globale; i test del web non devono dipendere dalla data odierna (il fake di T17 usava una data fissa e si è rotto al cambio di giorno: ora usa l'oggi UTC); le chiavi i18n `analytics.*` e i colori `--chart-1/2/3` sono in `index.css`; `ProposalEntry.explanation` resta con la forma di T17 (da correggere in T20 lato .NET e rigenerare i tipi).
  - Da T19 per T20: `ActivityDetailPage` accetta `metricsSection?: ComponentType<{ activityId: string }>` e `app/router.tsx` passa `ActivityMetricsSection` (nessun import tra feature); nuova costante `ANALYSIS_ROUTE` in `src/shared/lib/routes.ts` (il `path: 'analisi'` del router resta una stringa letterale per i tipi delle rotte); la sezione del dettaglio chiama anche `GET /status` all'apertura (richiesta in più per riconoscere la fine del ricalcolo); tutti i 12 `OmissionReasons` hanno un testo, i metodi non riconosciuti mostrano un testo generico (i nomi dei metodi `-male`/`-female` dipendono da `MethodCodes.Decode`); avviso Vite sul chunk indice (649 kB) ancora presente.
  - Revisione finale (2026-12-11): nessun bloccante; corretti VO2max in bici (massimo), costo di `Vo2maxTrend`, limiti di `Summaries.Compute`, profilo per tratti nelle stime, pin `Microsoft.IdentityModel.*` 8.23.0 su tutti i servizi, reset dell'errore lazy, scenari Playwright lento/vuoto; il golden hash passa a `833838b6…` con `AlgorithmInfo.Version` ancora 1 (le stime sono calcolate in lettura, nessun ricalcolo necessario); il metodo conserva il nome `vo2max-trend-sma-28d` anche se in bici è un massimo (da rivedere); residui elencati in `coverage.md`.
