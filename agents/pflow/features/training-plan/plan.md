---
schema_version: 1
status: ready
tracking_ref: null
updated_at: 2026-12-14
---

# Implementation Plan: Programmazione: servizio training-plan, allenamenti a step, calendario, piani periodizzati, matching e dashboard

## Goal

Realizzare il servizio `training-plan` (host `Metrica.TrainingPlan` più libreria pura `Metrica.TrainingPlan.Core`), le modifiche additive a `analytics`, `identity` e `gateway` che servono, e le pagine Dashboard, Libreria, Calendario e Piani del web, in modo che tutti i `REQ-001…047` e gli `AC-001…028` di `requirements.md` siano verificati. Le decisioni `DEC-001…022` in `decisions.md` sono vincolanti.

## Global constraints

- `commit_policy: manual`: si propone il commit di ogni task, non lo si fa; nessun push senza conferma; nessun `Co-Authored-By` nei commit di questo progetto (le regole dell'utente prevalgono sull'attribuzione predefinita).
- `migrations: approval`: la migrazione `InitialTrainingPlanSchema` (T10) si crea solo dopo il sì esplicito dell'utente sull'elenco delle operazioni; mai `dotnet ef database update`.
- Un solo `dotnet` alla volta. I test di `Metrica.IntegrationTests` si lanciano con `Sync__Enabled=false`. Con il servizio `analytics` locale acceso si compila con `--artifacts-path` dentro il repository (per esempio `--artifacts-path .artifacts-tp`, da aggiungere a `.gitignore` se manca).
- Ogni classe di test dell'host porta `[Trait("Area", "<nome>")]` (Templates, Calendar, Plans, Consumers, Matching, MatchApi, Dashboard, FitExport, IcsExport, Privacy, Performance, Isolation, Limits, Concurrency, AnalyticsClient) e le verifiche filtrano con `--filter "Area=<nome>"`; i test di `analytics` usano `Category=Api`.
- Docker Desktop acceso per Testcontainers. Si fermano solo i processi avviati dall'agente.
- Nessun segreto o dato personale o di salute in log, chat o file; test con dati sintetici.
- Test instabili noti in CI (non bloccanti, da guardare solo se ricompaiono): `DevelopmentKeyStoreTests` di identity, porta occupata nei test d'integrazione, timeout NATS alla chiusura di un test di Activities.
- Build di verifica: `dotnet build Metrica.slnx -warnaserror` (avvisi come errori).
- Nome della migrazione: la convenzione del repository è `Initial<Servizio>Schema` senza numero di user story (come `InitialAnalyticsSchema`); la regola PFlow `<timestamp>_US<numero>_<Descrizione>` non trova un numero in questa feature: il nome proposto è `InitialTrainingPlanSchema`, da confermare insieme all'approvazione.

## Requirements coverage

| Requirement | Acceptance | Tasks | Verification |
|---|---|---|---|
| REQ-001, REQ-002 | AC-001, AC-004 | T04, T10, T13 | Core.Tests `StepModel*`; Tests `Area=Templates` |
| REQ-003, REQ-004 | AC-002, AC-003 | T05, T12, T13 | Core.Tests `TargetResolution*`; Tests `Area=Templates`, `Area=AnalyticsClient` |
| REQ-005 | AC-001 | T04, T05 | Core.Tests `SwimSteps*` |
| REQ-006 | AC-005 | T04, T05, T13, T14 | Core.Tests `MultisportTemplate*`; Tests `Area=Templates`, `Area=Calendar` |
| REQ-007 | AC-001, AC-005 | T01, T05, T13 | Formulas.Tests `PlannedLoad*`; Core.Tests `PlannedTotals*` |
| REQ-008 | AC-004 | T04, T13 | Core.Tests `StepValidation*`; Tests `Area=Templates` |
| REQ-009, REQ-010 | AC-005, AC-006 | T14 | Tests `Area=Calendar` |
| REQ-011 | AC-007, AC-028 | T14, T16, T28, T18 | Tests `Area=Calendar`, `Area=MatchApi`, `Area=Performance` |
| REQ-012 | AC-012 | T14, T15 | Tests `Area=Calendar`, `Area=Plans` |
| REQ-013, REQ-014, REQ-015 | AC-008 | T07, T15 | Core.Tests `PlanStructure*`; Tests `Area=Plans` |
| REQ-016 | AC-008 | T07 | Core.Tests `TaperDefaults*` |
| REQ-017 | AC-009 | T07, T15 | Core.Tests `PlanCoherence*`; Tests `Area=Plans` |
| REQ-018 | AC-010 | T07, T15 | Core.Tests `PlanWarnings*`; Tests `Area=Plans` |
| REQ-019 | AC-012 | T08, T15 | Core.Tests `PlanExpansion*`; Tests `Area=Plans` |
| REQ-020 | AC-011 | T08, T15 | Core.Tests `DraftGenerator*`; Tests `Area=Plans` |
| REQ-021 | AC-026 | T08, T15, T23, T29 | Core.Tests `WeeklyComparison*`; Tests `Area=Plans`, `Area=Dashboard`; web `PlansPage.test.tsx` |
| REQ-022 | AC-013, AC-017 | T16 | Tests `Area=Consumers` (`ActivityEventOrderingTests`, `ActivityConsumersTests`) |
| REQ-023, REQ-024 | AC-013, AC-014 | T06, T16 | Core.Tests `MatchScoring*`; Tests `Area=Matching` |
| REQ-025 | AC-015 | T06, T16, T28 | Core.Tests `MatchStates*`; Tests `Area=MatchApi` |
| REQ-026 | AC-016 | T06, T16 | Tests `Area=Matching` (`MatchLifecycleTests`) |
| REQ-027 | AC-005 | T06, T16 | Core.Tests `MultisportNotMatchable*`; Tests `Area=Matching` |
| REQ-028 | AC-018 | T11, T12, T28 | Analytics.Tests `ActivityLoadBatchTests`; Tests `Area=MatchApi` (`AdherenceTests`) |
| REQ-029 | AC-027 | T28, T24 | Tests `Area=MatchApi` (`MatchExplanationTests`); web `ActivityMatch.test.tsx` |
| REQ-030, REQ-031 | AC-019, AC-020 | T17 | Tests `Area=FitExport` |
| REQ-032 | AC-021 | T09, T18 | Core.Tests `IcsWriter*`; Tests `Area=IcsExport` |
| REQ-033 | AC-025 | T21 | web `LibraryPage.test.tsx`, `library.spec.ts` |
| REQ-034 | AC-025 | T22 | web `CalendarPage.test.tsx`, `calendar.spec.ts` |
| REQ-035 | AC-026 | T23 | web `PlansPage.test.tsx`, `plans.spec.ts` |
| REQ-036 | AC-026 | T29, T24 | Tests `Area=Dashboard`; web `DashboardPage.test.tsx`, `dashboard.spec.ts` |
| REQ-037 | AC-027 | T24 | web `ActivityMatch.test.tsx` |
| REQ-038 | AC-025, AC-026, AC-027 | T20–T25 | web lint, Vitest (ruoli e nomi accessibili con Testing Library), Playwright (tastiera, 375 e 1280 px); nessuno strumento automatico di accessibilità è presente nel repository (verifica manuale dichiarata in `coverage.md`) |
| REQ-039 | AC-022 | T10, T13, T14, T15, T16, T18, T28, T29 | Tests `Area=Isolation` (T18, trasversale) più i casi per risorsa |
| REQ-040 | AC-022 | T02, T03 | Tests `ApiSecurityTests`; Gateway.Tests, Identity.Tests |
| REQ-041 | AC-024 | T02, T18 | Tests `ConfigurationFileTests`, `Area=Privacy` |
| REQ-042 | AC-023 | T10, T13, T14, T15, T18 | Tests `Area=Limits` |
| REQ-043 | AC-023 | T10, T13, T14, T15, T16, T18, T28 | Tests `Area=Concurrency` |
| REQ-044 | AC-028 | T18 | Tests `Area=Performance` |
| REQ-045 | tutti | tutti | revisione di T27: nessun dato reale nei test |
| REQ-046 | — | T02, T10 | `SchemaTests`; approvazione di T10 |
| REQ-047 | — | T26 | revisione di `coverage.md` e dei documenti |

## Technical decisions

Registrate in `decisions.md` (`DEC-001…022`). Citate dai task che ne dipendono.

## Implementation structure

### Files
- Create: `src/services/training-plan/src/Metrica.TrainingPlan/` (host, Sdk.Web), `src/services/training-plan/src/Metrica.TrainingPlan.Core/` (libreria), `src/services/training-plan/tests/Metrica.TrainingPlan.Tests/`, `src/services/training-plan/tests/Metrica.TrainingPlan.Core.Tests/`.
- Modify: `Metrica.slnx`, `Directory.Packages.props` (nessun pacchetto nuovo previsto), `src/shared/contracts/Metrica.Contracts/ApiAudiences.cs`, identity (`OidcServiceCollectionExtensions.cs` e test), gateway (`appsettings.json`, `Bff/BffExtensions.cs` e test), `src/services/analytics/src/Metrica.Analytics.Formulas/` (funzioni e `FORMULAS.md`), `src/services/analytics/src/Metrica.Analytics/ReadEndpoints.cs` (batch), `scripts/dev.ps1`, `scripts/dev.sh`, `docs/getting-started.md`, `tests/Metrica.IntegrationTests/`, `src/web/` (feature `training-plan`, client, i18n, navigazione, router), `ARCHITECTURE/`, `README.md`, `src/services/training-plan/README.md`.

### Interfaces
- Existing: `ApiAudiences.Analytics`, `AddServiceAuthentication(audience)`, `AddEventConsumer<TDbContext,TData,THandler>`, `ActivitySnapshot`, `ActivityRemoved`, `GET /profile`, `GET /zones`, `GET /summaries?period=week`, `GET /load`, `Metrica.Analytics.Formulas.Zones.*`, `LoadFormulas.HeartRateLoad`.
- Produced (nomi vincolanti, relativi al servizio dietro `/api/training-plan`):
  - Template: `GET /templates?sport=`, `POST /templates`, `GET|PUT|DELETE /templates/{id}`.
  - Calendario: `GET /calendar?from=&to=`, `POST /calendar/entries`, `GET|PUT|DELETE /calendar/entries/{id}`, `POST /calendar/entries/{id}/move`, `POST /calendar/entries/{id}/copy`.
  - Piani: `GET|POST /plans`, `GET|PUT|DELETE /plans/{id}`, `POST /plans/draft`, `POST /plans/{id}/apply`, `GET /plans/{id}/comparison`.
  - Matching: `GET /calendar/entries/{id}/match`, `PUT /calendar/entries/{id}/match` (corpo `{activityId}`, stato manuale, sostituzione con coppia precedente `dissolved`), `DELETE /calendar/entries/{id}/match` (stato sciolto), `GET /activities/{activityId}/match` (abbinamento corrente e candidati); concorrenza con la `version` della voce di calendario (DEC-020).
  - Dashboard: `GET /dashboard` (contratto di DEC-021).
  - Export: `GET /templates/{id}/export.fit`, `GET /calendar/entries/{id}/export.fit?segment=`, `GET /calendar/export.ics?from=&to=`.
  - Modifiche: `If-Match` con la versione; risposta 409 (`urn:metrica:problem:version-conflict`).
  - Intestazione di esportazione `X-Metrica-Export-Warnings` (codici degli step non risolti, senza valori).
  - `analytics`: `GET /activities/load?ids=<guid>,...` (massimo 100) → `[{activityId, tss, method}]`.
  - `Formulas`: `LoadFormulas.PlannedPowerLoad`, `PlannedPaceLoad`, `PlannedHeartRateLoad` (firme definite in T01).
  - Errori: `application/problem+json`, `type = urn:metrica:problem:<codice>`, validazione 400 `validation-failed` con `errors[] = (field, type)`.

## Tasks

### T01: Funzioni pure di carico pianificato in `Metrica.Analytics.Formulas`

**Status:** completed
**Covers:** REQ-007, AC-001 (parte)
**Depends on:** none
**Tier:** strong — nuova API pubblica di una libreria usata da un altro servizio, protetta da test di purezza e golden (DEC-002, DEC-003)

**Action:**
- In `LoadFormulas.cs` (o file affiancato) aggiungere funzioni pure: `PlannedPowerLoad(durationSeconds, intensityFactor)`, `PlannedPaceLoad(sport, durationSeconds, intensityFactor)` (corsa esponente 2, nuoto esponente 3, stessi metodi `pace-run-rtss` e `pace-swim-stss`), `PlannedHeartRateLoad(durationSeconds, heartRate, maxHeartRate, restingHeartRate, sex)` (stessi coefficienti e normalizzazione di `HeartRateLoad`, metodo `hr-banister-trimp[-male|-female]`). Ritornano `MetricResult<LoadValue>` con gli stessi codici di omissione (`missing-threshold`, `invalid-threshold`).
- Riusare gli stessi helper interni e costanti delle funzioni da serie, senza duplicare i coefficienti.
- Aggiornare `FORMULAS.md` con metodo, fonti e limiti.
- Non cambiare nessun risultato esistente: `AlgorithmInfo.Version` e il golden restano invariati. Se il golden cambia, fermarsi e riportarlo.

**Test cycle:**
1. Aggiungere test: parità con `PowerLoad`, `RunLoad`, `SwimLoad` e `HeartRateLoad` su una serie sintetica a intensità costante (tolleranza 1e-9), omissioni, valori non finiti, durate zero o negative, sesso per FC.
2. Eseguire `dotnet test src/services/analytics/tests/Metrica.Analytics.Formulas.Tests/Metrica.Analytics.Formulas.Tests.csproj`; atteso: fallimento di compilazione o test per funzioni mancanti.
3. Implementare.
4. Rieseguire; atteso: tutti verdi, compresi `FormulasPurityTests` e (con il secondo comando) `AlgorithmGoldenTests` invariati.

**Verification:**
- Run: `dotnet test src/services/analytics/tests/Metrica.Analytics.Formulas.Tests/Metrica.Analytics.Formulas.Tests.csproj`, poi `dotnet test src/services/analytics/tests/Metrica.Analytics.Tests/Metrica.Analytics.Tests.csproj --filter "FullyQualifiedName~AlgorithmGolden"`
- Expected: 0 falliti in entrambi; il progetto `Metrica.Analytics.Formulas` non ha riferimenti nuovi e il golden (che vive in `Metrica.Analytics.Tests`) è invariato.

**Done when:**
- Le tre funzioni sono pubbliche, documentate e in parità con le funzioni da serie; golden e purezza invariati.

**Suggested commit:**
`feat(analytics): funzioni pure del carico pianificato nella libreria Formulas`

### T02: Scheletro dei progetti `training-plan`, autenticazione, health e configurazione

**Status:** completed
**Covers:** REQ-040 (parte), REQ-041 (parte), REQ-046 (parte), DEC-005, DEC-009
**Depends on:** T01
**Tier:** strong — tocca il contratto condiviso `ApiAudiences` e il cablaggio di autenticazione di un nuovo servizio

**Action:**
- Creare i quattro progetti (host Sdk.Web, `Core` classlib, due test) con la stessa struttura di `analytics`, nella soluzione `Metrica.slnx`; il `Core` referenzia solo `Metrica.Analytics.Formulas`. Riferimenti dell'host: `Metrica.Contracts`, `Metrica.ServiceDefaults`, `Metrica.Messaging`, `Metrica.Analytics.Formulas` (tramite il `Core`); pacchetti come in `Metrica.Analytics.csproj` (Npgsql EF Core, EFCore.NamingConventions, `Microsoft.AspNetCore.OpenApi`, `Microsoft.EntityFrameworkCore.Design` con `PrivateAssets=all`, `InternalsVisibleTo` per il test); il progetto di test dell'host referenzia `tests/Metrica.TestInfrastructure` e definisce `InfrastructureCollection` (`TimescaleFixture` e `NatsFixture`) e un `TrainingPlanHost : WebApplicationFactory<Program>` come `AnalyticsHost` (impostazioni lette in registrazione con `UseSetting`).
- Host: `Program.cs` come `analytics` (service defaults, `AddServiceAuthentication(ApiAudiences.TrainingPlan)`, health `database` quando arriva il DbContext in T10, JSON strict con enum camelCase, OpenAPI in Development, `UnhandledErrorMiddleware`, fallback autenticato, `public partial class Program`); `appsettings.json` con Kestrel `127.0.0.1:5085`, `Nats:Url`, filtro dei log EF (`Command` Warning, `Update` e `Query` None); `appsettings.Development.json` come in `analytics` (nessun valore segreto nuovo).
- `Metrica.Contracts`: aggiungere `ApiAudiences.TrainingPlan = "metrica-training-plan"` con test dei contratti.
- Test: `ConfigurationFileTests` (nessun segreto fuori da Development, filtro log EF), test di purezza del `Core` (riferimenti consentiti: `Metrica.Analytics.Formulas`, BCL), `ApiSecurityTests` (401 senza token, 404 per percorsi sconosciuti).

**Test cycle:**
1. Scrivere i test `ConfigurationFileTests`, `CoreDependencyTests`, `ApiSecurityTests` e il test del contratto.
2. `dotnet test src/services/training-plan/tests/Metrica.TrainingPlan.Tests/Metrica.TrainingPlan.Tests.csproj`; atteso: non compila o fallisce.
3. Implementare lo scheletro.
4. Rieseguire; atteso verde. Poi `dotnet build Metrica.slnx -warnaserror`.

**Verification:**
- Run: `dotnet build Metrica.slnx -warnaserror` poi i due progetti di test di `training-plan` e `src/shared/contracts/tests/Metrica.Contracts.Tests/Metrica.Contracts.Tests.csproj`
- Expected: 0 avvisi, 0 errori, test verdi.

**Done when:**
- Il servizio parte sulla porta 5085 in Development con `/health/live` verde e risponde 401 senza token.

**Suggested commit:**
`feat(training-plan): scheletro del servizio, audience e configurazione`

### T03: Scope `training-plan` in identity, rotta e cluster nel gateway, script di avvio

**Status:** completed
**Covers:** REQ-040, DEC-009
**Depends on:** T02
**Tier:** strong — confine di sicurezza (audience, scope e inoltro del token) e modifica a due servizi esistenti con test a elenchi fissi

**Action:**
- Identity: aggiungere `["training-plan"] = ApiAudiences.TrainingPlan` in `ScopeResources` di `OidcServiceCollectionExtensions.cs`; aggiornare i test a elenchi fissi (`OidcFlowTests`, `InternalEndpointTests` e quelli che elencano scope e audience).
- Gateway: scope `training-plan` in `BffExtensions.cs`; route `training-plan` (`/api/training-plan/{**remainder}`, `PathRemovePrefix`, policy `session`) e cluster `training-plan` su `http://127.0.0.1:5085` con `ActivityTimeout` 00:01:40 in `appsettings.json`; aggiornare `ConfigurationFileTests`, `BffTests`, `Scenario`/`GatewayHost` (quinto backend finto), `RoutingTests`, `CsrfTests`.
- `scripts/dev.ps1`, `scripts/dev.sh`: servizio, porta 5085, elenchi e messaggi; `docs/getting-started.md`: porta, scope e nota sul nuovo accesso.

**Test cycle:**
1. Aggiornare le attese dei test (scope, audience, cluster, route, porta) e aggiungere righe per `training-plan` in `RoutingTests` e `CsrfTests`.
2. `dotnet test src/services/gateway/tests/Metrica.Gateway.Tests/Metrica.Gateway.Tests.csproj` e `dotnet test src/services/identity/tests/Metrica.Identity.Tests/Metrica.Identity.Tests.csproj`; atteso: falliscono.
3. Implementare.
4. Rieseguire; atteso verde. Verificare con `Select-String -Path scripts/dev.ps1,scripts/dev.sh,docs/getting-started.md -Pattern 'training-plan','5085'`.

**Verification:**
- Run: i due comandi di test sopra
- Expected: Gateway.Tests e Identity.Tests verdi; il token di sessione di test porta l'audience `metrica-training-plan`; il `Select-String` trova `training-plan` e `5085` in tutti e tre i file.

**Done when:**
- Una richiesta autenticata a `/api/training-plan/...` raggiunge il backend finto con il bearer della sessione e un POST senza CSRF risponde 403.

**Suggested commit:**
`feat(gateway): rotta, scope e audience di training-plan`

### T04: Core: modello degli step, multisport e validazione

**Status:** completed
**Covers:** REQ-001, REQ-002, REQ-005, REQ-006, REQ-008, AC-004
**Depends on:** T02
**Tier:** standard — logica pura con regole definite nei requisiti

**Action:**
- In `Metrica.TrainingPlan.Core`: tipi immutabili `WorkoutSport` (`Run`, `Ride`, `Swim`, `Multisport`), `StepKind` (riscaldamento, lavoro, recupero, defaticamento, altro), `StepDuration` (tempo, distanza, aperta), `StepTarget` (relativo: zona o percentuale di soglia con intervallo; assoluto: minimo–massimo con unità `watt`, `bpm`, `s/km`, `s/100m`, `m/s`), `WorkoutNode` (step o blocco ripetuto 2–99, annidamento massimo 2), `WorkoutDocument` (per sport singolo: radice di nodi; per multisport: segmenti con sport e nodi, più transizioni a durata fissa), con `SchemaVersion`.
- Validatore: `WorkoutValidator.Validate(document)` restituisce errori `(field, type)` con codici stabili (`required`, `invalid-type`, `out-of-range`, `incompatible-unit`, `nesting-too-deep`, `too-many-steps`, `min-greater-than-max`); limiti: nome 1–120 caratteri, 200 step per template (REQ-042), ripetizioni 2–99, nuoto con metri e passo per 100 m.
- Serializzazione JSON del documento con `schema_version` (DEC-004), con test di andata e ritorno.

**Test cycle:**
1. Test: struttura valida corsa, bici, nuoto, multisport; ognuno dei codici di errore; andata e ritorno JSON; segmento multisport dentro un multisport rifiutato; unità incompatibile con lo sport.
2. `dotnet test src/services/training-plan/tests/Metrica.TrainingPlan.Core.Tests/Metrica.TrainingPlan.Core.Tests.csproj`; atteso: fallisce.
3. Implementare.
4. Rieseguire; atteso verde.

**Verification:**
- Run: comando sopra
- Expected: 0 falliti; `CoreDependencyTests` ancora verde.

**Done when:**
- AC-004 è riprodotto dai test del `Core` e il documento si serializza in modo stabile.

**Suggested commit:**
`feat(training-plan): modello e validazione degli step`

### T05: Core: risoluzione dei target e totali pianificati

**Status:** completed
**Covers:** REQ-003, REQ-004, REQ-005, REQ-006, REQ-007, AC-001, AC-002, AC-003, AC-005
**Depends on:** T01, T04
**Tier:** standard — logica pura con interfacce note (zone e soglie come dati in ingresso)

**Action:**
- `AthleteThresholds` (FTP, soglia di corsa in m/s, CSS in m/s, FC massima e a riposo, sesso opzionale) e `AthleteZones` (fasce per metrica e unità di `GET /zones`) come tipi di ingresso del `Core`: il `Core` non chiama nulla.
- `StepResolver.Resolve(document, thresholds, zones)` produce, per ogni step, target assoluto risolto, origine (relativo o assoluto, DEC-001/precedenza al relativo), stato `Resolved|Unresolved(reason)`; conversione tra m/s e s/km o s/100 m documentata; passo: il limite più lento è il valore numericamente maggiore.
- `PlannedTotals.Compute(resolved)`: durata, distanza, carico per step con il metodo di DEC-003 (potenza → ritmo → FC), metodo dichiarato per step, totale `Partial` se qualche step non è calcolabile; multisport = somma dei segmenti, transizioni solo come durata.
- Step aperti: durata e carico non calcolabili con motivo.

**Test cycle:**
1. Test: precedenza del relativo (AC-002), soglia mancante (AC-003), ripiego sulla FC, unità, step aperti, multisport come somma (AC-005), AC-001 (45 minuti e carico calcolato con soglie sintetiche).
2. `dotnet test` del progetto `Core.Tests`; atteso: fallisce.
3. Implementare.
4. Rieseguire; atteso verde.

**Verification:**
- Run: `dotnet test src/services/training-plan/tests/Metrica.TrainingPlan.Core.Tests/Metrica.TrainingPlan.Core.Tests.csproj`
- Expected: verde.

**Done when:**
- I totali di un template dipendono solo dai dati di ingresso e dichiarano metodo e parzialità.

**Suggested commit:**
`feat(training-plan): risoluzione dei target e totali pianificati`

### T06: Core: matching, punteggio e stati dell'abbinamento

**Status:** completed
**Covers:** REQ-023, REQ-024, REQ-025, REQ-026, REQ-027, AC-013, AC-014, AC-015, AC-016, AC-017 (parte logica)
**Depends on:** T04
**Tier:** standard — logica pura con regole di DEC-013

**Action:**
- `MatchingRules` (tolleranza ±30% su durata in movimento o distanza, punteggio 1 meno lo scarto relativo minore, ordine stabile per orario di inizio e poi id) in un solo punto.
- Tipi `PlannedWorkoutFacts` (id, giorno, sport, durata e distanza pianificate **calcolate senza soglie** dai soli step a tempo o a distanza, multisport sì/no; se non è calcolabile né l'una né l'altra, l'allenamento non è abbinabile in automatico ma resta abbinabile a mano), `ActivityFacts` (id, giorno, sport, durata, distanza) e `MatchState` (`Automatic`, `Manual`, `Dissolved`).
- `Matcher.Solve(workouts, activities, existingMatches)`: ricalcola gli abbinamenti automatici tra candidati senza toccare quelli manuali né quelli sciolti, produce un abbinamento uno-a-uno deterministico indipendente dall'ordine di ingresso; i multisport restituiscono `NotMatchable(reason)`.
- Funzioni di transizione: conferma, sostituzione (la coppia precedente passa a `Dissolved`, DEC-020), scioglimento, rimozione dell'attività, aggiornamento dell'attività (il manuale sopravvive), `OnEntryChanged` (voce spostata o modificata: l'automatico è rivalutato; il manuale resta se lo sport è invariato e l'attività è entro ±3 giorni UTC dal nuovo giorno, altrimenti è sciolto con motivo, DEC-020).
- Candidati manuali: stesso sport, mai multisport, attività entro ±3 giorni UTC dal giorno dell'allenamento (DEC-020).
- Spiegazione: `MatchExplanation` con regola, punteggio e tolleranze usate (REQ-029).

**Test cycle:**
1. Test: AC-013, AC-014 con tutte le permutazioni di ingresso, `OnEntryChanged` con voce spostata oltre ±3 giorni o con sport cambiato, sostituzione manuale con attività già abbinata altrove, manuale non sovrascritto, sciolto non riproposto, rimozione dell'attività, due allenamenti e due attività, multisport non abbinabile, determinismo con parità.
2. `dotnet test` di `Core.Tests`; atteso: fallisce.
3. Implementare.
4. Rieseguire; atteso verde.

**Verification:**
- Run: `dotnet test src/services/training-plan/tests/Metrica.TrainingPlan.Core.Tests/Metrica.TrainingPlan.Core.Tests.csproj`
- Expected: verde, comprese le proprietà sulle permutazioni.

**Done when:**
- L'esito non dipende dall'ordine di arrivo e le regole sono in un solo punto.

**Suggested commit:**
`feat(training-plan): matching e stati dell'abbinamento`

### T07: Core: struttura del piano periodizzato, coerenza, taper e avvisi

**Status:** completed
**Covers:** REQ-013, REQ-014, REQ-015, REQ-016, REQ-017, REQ-018, AC-008, AC-009, AC-010
**Depends on:** T04
**Tier:** standard — logica pura con regole e default dichiarati

**Action:**
- `PlanDocument` (macrociclo con obiettivo facoltativo con nome, data e tipo di gara, mesocicli da 1 a 6 microcicli, microciclo di 7 giorni con carico obiettivo TSS e/o ore, flag di scarico, allenamenti per giorno), catalogo `PhaseKind` (base, sviluppo, picco, taper, gara, recupero) con durate e carichi di default.
- `PlanValidator.Validate(plan, knownDates)`: mesocicli contigui senza buchi né sovrapposizioni, durata massima 104 settimane, fasi con durate consentite; errori per campo come in T04. Ancoraggio (DEC-019): la struttura è in settimane relative; con `goal_date` la data di inizio è `goal_date` meno la durata, con `start_date` le date partono da lì; il taper che termina il giorno della gara si controlla solo se almeno una data è nota, altrimenti il taper deve essere l'ultima fase prima della fase gara. L'obiettivo (nome, data, tipo di gara) è nel documento. Sport del piano: `run`, `ride`, `swim` o `multisport`.
- `TaperDefaults` (riduzione 50%, 14 giorni, massimo 21 giorni, riduzione consentita 30%–70%, intensità e frequenza invariate) con fonte dichiarata nel testo di spiegazione.
- `PlanWarnings`: aumento oltre il 10% settimana su settimana, oltre 4 settimane consecutive senza scarico, taper sotto i 7 giorni; ogni avviso ha codice e testo «convenzione, non soglia di sicurezza».

**Test cycle:**
1. Test: AC-008, AC-009, AC-010, limiti di durata, taper fuori range, gara già passata come avviso.
2. `dotnet test` di `Core.Tests`; atteso: fallisce.
3. Implementare.
4. Rieseguire; atteso verde.

**Verification:**
- Run: `dotnet test src/services/training-plan/tests/Metrica.TrainingPlan.Core.Tests/Metrica.TrainingPlan.Core.Tests.csproj`
- Expected: verde.

**Done when:**
- Piani validi e non validi sono distinti con errori e avvisi testati.

**Suggested commit:**
`feat(training-plan): struttura, coerenza e avvisi dei piani`

### T08: Core: bozza generata, espansione sul calendario e confronto settimanale

**Status:** completed
**Covers:** REQ-019, REQ-020, REQ-021, AC-011, AC-012 (parte logica)
**Depends on:** T05, T07
**Tier:** standard — logica pura con regole deterministiche di DEC-014

**Action:**
- `DraftGenerator.Generate(request)` (gara, data, sport, ore settimanali, giorni disponibili; nessun altro dato) produce un `PlanDocument` con fasi base, sviluppo, picco e taper, scarico ogni 4 settimane e progressione del carico entro gli avvisi di T07; elenca le ipotesi usate (`Assumptions`); stessa richiesta, stesso risultato.
- `PlanExpansion.Expand(plan, startDate)` genera le voci di calendario (snapshot) con riferimento a piano e fase; `PlanExpansion.Reapply(...)` sostituisce solo le voci future non abbinate e non modificate a mano (le altre restano) e riporta quante ne ha sostituite e preservate.
- `WeeklyComparison.Compute(plan, plannedByWeek, performedByWeek)` per settimana: carico pianificato, svolto, scostamento e aderenza; settimane future solo pianificate (DEC-015).

**Test cycle:**
1. Test: determinismo e ipotesi della bozza, modifica dopo la conferma, espansione e riapplicazione con voci abbinate o modificate, confronto con settimane future.
2. `dotnet test` di `Core.Tests`; atteso: fallisce.
3. Implementare.
4. Rieseguire; atteso verde.

**Verification:**
- Run: `dotnet test src/services/training-plan/tests/Metrica.TrainingPlan.Core.Tests/Metrica.TrainingPlan.Core.Tests.csproj`
- Expected: verde.

**Done when:**
- La bozza è deterministica e dichiara le ipotesi; la riapplicazione non tocca voci abbinate o modificate.

**Suggested commit:**
`feat(training-plan): bozza del piano, espansione sul calendario e confronto`

### T09: Core: scrittura ICS con sanificazione

**Status:** completed
**Covers:** REQ-032 (parte), AC-021 (parte)
**Depends on:** T04
**Tier:** strong — formato esterno con rischio di iniezione di righe e proprietà dai testi dell'utente

**Action:**
- `IcsWriter.Write(events, productId)`: `VCALENDAR` versione 2.0, un `VEVENT` di giorno intero per allenamento (`DTSTART;VALUE=DATE`, UID stabile derivato dall'id dell'allenamento, `SUMMARY`, `DESCRIPTION` con sport, durata, distanza, carico), righe CRLF, ripiegamento a 75 ottetti, escape di `\`, `;`, `,` e ritorni a capo, rimozione dei caratteri di controllo; nessun testo dell'utente può creare righe o proprietà nuove.
- Rigenerazione con gli stessi ingressi: byte identici (UID e `DTSTAMP` derivati dai dati, non dall'orologio).

**Test cycle:**
1. Test: testo con CR/LF, `;`, `,`, virgolette e caratteri Unicode; lunghezza oltre 75 ottetti; UID stabili; analisi del file prodotto con un lettore minimo di prova che conta le proprietà (non deve trovare proprietà iniettate).
2. `dotnet test` di `Core.Tests`; atteso: fallisce.
3. Implementare.
4. Rieseguire; atteso verde.

**Verification:**
- Run: `dotnet test src/services/training-plan/tests/Metrica.TrainingPlan.Core.Tests/Metrica.TrainingPlan.Core.Tests.csproj`
- Expected: verde.

**Done when:**
- Un titolo ostile non cambia la struttura del file e due scritture producono byte identici.

**Suggested commit:**
`feat(training-plan): scrittura ICS sanificata`

### T10: Schema `training_plan`, DbContext e migrazione iniziale (approvazione)

**Status:** completed
**Covers:** REQ-039, REQ-042, REQ-043, REQ-046, DEC-004, DEC-010, DEC-012, DEC-017
**Depends on:** T04, T07
**Tier:** strong — migrazione di database, concorrenza e isolamento per utente

**Action:**
- Aggiungere al progetto host i pacchetti `Npgsql.EntityFrameworkCore.PostgreSQL`, `EFCore.NamingConventions` e `Microsoft.EntityFrameworkCore.Design` (`PrivateAssets=all`), rinviati da T02 perché senza DbContext sarebbero inutilizzati; health check `database` e `ConnectionStrings:TrainingPlan` in `appsettings.Development.json`.
- `TrainingPlanDbContext` (schema `training_plan`, convenzione snake_case, tabella di storia delle migrazioni nello schema, `IInboxDbContext` con `ApplyInbox()`), entità `WorkoutTemplate`, `CalendarEntry`, `Plan`, `ActivityFact`, `Match` con documenti JSONB (`jsonb` colonna `document`, `schema_version`), colonna `version` intera configurata come token di concorrenza di EF e incrementata nell'override di `SaveChanges` del DbContext per le entità modificate (non nei singoli handler); `TrainingPlanDesignTimeFactory` senza segreti; `MigrateUnderLock` in Development.
- **Punto di approvazione:** prima di creare la migrazione mostrare all'utente l'elenco di `Schema changes` e il comando `dotnet ef migrations add InitialTrainingPlanSchema --project src/services/training-plan/src/Metrica.TrainingPlan/Metrica.TrainingPlan.csproj --output-dir Migrations`; crearla solo dopo il sì; poi eseguire il controllo di ambito del riferimento (ogni operazione corrisponde a una pianificata).
- Test di schema: tabelle, colonne, indici e vincoli presenti nel database del test applicando la migrazione; isolamento tra utenti a livello di query; `version` incrementata.

**Test cycle:**
1. Test `SchemaTests` (tabelle, indici unici, vincoli `CHECK`, FK) e `VersionTests`.
2. `dotnet test src/services/training-plan/tests/Metrica.TrainingPlan.Tests/Metrica.TrainingPlan.Tests.csproj`; atteso: fallisce.
3. Implementare il modello e, dopo l'approvazione, la migrazione.
4. Rieseguire; atteso verde.

**Schema changes:**
- Migration `InitialTrainingPlanSchema` (schema `training_plan`):
  - Tabella `workout_templates`: `id` uuid PK; `user_id` uuid not null; `name` varchar(120) not null; `sport` text not null con CHECK in (`run`,`ride`,`swim`,`multisport`); `description` text null; `document` jsonb not null; `schema_version` int not null; `version` int not null; `created_at`, `updated_at` timestamptz not null; indice `(user_id, sport)`; indice `(user_id, updated_at)`.
  - Tabella `plans`: `id` uuid PK; `user_id` uuid not null; `name` varchar(120) not null; `sport` text not null con CHECK in (`run`,`ride`,`swim`,`multisport`); `goal_name` varchar(120) null; `goal_date` date null; `start_date` date null; `document` jsonb not null; `schema_version` int not null; `version` int not null; `created_at`, `updated_at` timestamptz not null; indice `(user_id)`.
  - Tabella `calendar_entries`: `id` uuid PK; `user_id` uuid not null; `day` date not null; `sport` text not null con CHECK come sopra; `title` varchar(120) not null; `document` jsonb not null; `schema_version` int not null; `plan_id` uuid null FK → `plans(id)` ON DELETE SET NULL; `phase` text null; `edited_by_user` boolean not null default false; `version` int not null; `created_at`, `updated_at` timestamptz not null; indici `(user_id, day)` e `(plan_id)`.
  - Tabella `activity_facts`: `id` uuid PK; `user_id` uuid not null; `source` text not null; `external_id` text not null; `activity_id` uuid not null; `sport` text not null con CHECK in (`run`,`ride`,`swim`,`other`); `start_time` timestamptz not null; `day` date not null; `moving_seconds` double precision null; `elapsed_seconds` double precision null; `distance_meters` double precision null; `last_event_at` timestamptz not null; `deleted_at` timestamptz null (lapide); indice unico `(user_id, source, external_id)`; indice `(user_id, day, sport)`; indice `(activity_id)`.
  - Tabella `matches`: `id` uuid PK; `user_id` uuid not null; `calendar_entry_id` uuid not null FK → `calendar_entries(id)` ON DELETE CASCADE; `activity_fact_id` uuid not null FK → `activity_facts(id)` ON DELETE CASCADE; `state` text not null con CHECK in (`automatic`,`manual`,`dissolved`); `dissolved_reason` text null (codice stabile del `Core`: `athlete-dissolved`, `manual-replaced`, `activity-reassigned`, `entry-moved`, `sport-changed`; `activity-removed` è solo un codice di cambiamento del `Core` e non si persiste, DEC-024; nessun vincolo CHECK); `score` double precision null; `created_at`, `updated_at` timestamptz not null; indice unico parziale `(calendar_entry_id)` WHERE `state` in (`automatic`,`manual`); indice unico parziale `(activity_fact_id)` WHERE `state` in (`automatic`,`manual`); indice unico `(calendar_entry_id, activity_fact_id)`.
  - Tabella `inbox`: `message_id` uuid, `consumer` text, `processed_at` timestamptz; PK `(consumer, message_id)`.
  - Nessun passo sui dati.

**Verification:**
- Run: `dotnet test src/services/training-plan/tests/Metrica.TrainingPlan.Tests/Metrica.TrainingPlan.Tests.csproj`
- Expected: verde; le operazioni della migrazione corrispondono all'elenco sopra senza operazioni non pianificate né mancanti.

**Done when:**
- Il database di test viene creato dalla migrazione e rispetta le regole sopra; il controllo di ambito è registrato in `context.md`.

**Suggested commit:**
`feat(training-plan): schema, DbContext e migrazione iniziale`

### T11: `analytics`: lettura batch del TSS svolto per attività

**Status:** completed
**Covers:** REQ-028 (abilitante), DEC-011
**Depends on:** none
**Tier:** strong — modifica additiva al contratto pubblico di un servizio esistente, con controllo di proprietà

**Action:**
- In `ReadEndpoints.cs` aggiungere `GET /activities/load?ids=` (da 1 a 100 GUID separati da virgola) che restituisce `[{activityId, tss, method}]` per le attività dell'utente del token che hanno un risultato di carico; quelle sconosciute, di altri utenti o senza risultato sono omesse; più di 100 id o id malformati danno 400 `invalid-query`.
- La rotta `/activities/load` (2 segmenti) non confligge con `/activities/{activityId:guid}/metrics` (3 segmenti); documentazione OpenAPI con gli stessi codici di errore; `AnalyticsApiDocument` aggiornato.

**Test cycle:**
1. Test (classe `ActivityLoadBatchTests`, con `[Trait("Category","Api")]`): due utenti con attività, id di altri omessi, tetto di 100, id malformati, attività senza carico, OpenAPI.
2. `dotnet test src/services/analytics/tests/Metrica.Analytics.Tests/Metrica.Analytics.Tests.csproj --filter "Category=Api"`; atteso: fallisce.
3. Implementare.
4. Rieseguire l'intera suite di `Analytics.Tests`; atteso: verde.

**Verification:**
- Run: `dotnet test src/services/analytics/tests/Metrica.Analytics.Tests/Metrica.Analytics.Tests.csproj`
- Expected: verde, `ApiOpenApiTests` compresi.

**Done when:**
- Il batch non rivela attività di altri utenti e non cambia gli endpoint esistenti.

**Suggested commit:**
`feat(analytics): lettura batch del carico per attività`

### T12: Host: client di `analytics` con inoltro del token e fornitore di soglie

**Status:** completed
**Covers:** REQ-004, REQ-007, REQ-028, DEC-001
**Depends on:** T02, T05, T11
**Tier:** strong — chiamata tra servizi con inoltro del token dell'utente, degradazione e privacy

**Action:**
- `AnalyticsClient` (HttpClient tipizzato, indirizzo `Analytics:InternalAddress`) con `GetThresholdsAsync`, `GetZonesAsync`, `GetActivityLoadAsync(ids)`, `GetWeeklySummariesAsync(from,to)`: inoltra il `Authorization` della richiesta in corso (nessun token salvato né loggato), timeout breve, un solo tentativo; mappa le risposte nei tipi `AthleteThresholds`/`AthleteZones` del `Core`.
- `AnalyticsAvailability`: se `analytics` non risponde o risponde 401/5xx, restituisce `Unavailable(reason)` e i chiamanti degradano (carico non calcolabile, aderenza solo di volume) senza errore 5xx.
- Nessun valore di soglia o dato di salute nei log (solo conteggi e codici).

**Test cycle:**
1. Test con un `analytics` finto (host di test): mappatura corretta delle unità, inoltro del bearer, timeout, 401/5xx → `Unavailable`, nessun segreto né soglia nei log.
2. `dotnet test` di `Metrica.TrainingPlan.Tests` filtrando `Area=AnalyticsClient`; atteso: fallisce.
3. Implementare.
4. Rieseguire; atteso verde.

**Verification:**
- Run: `dotnet test src/services/training-plan/tests/Metrica.TrainingPlan.Tests/Metrica.TrainingPlan.Tests.csproj --filter "Area=AnalyticsClient"`
- Expected: verde.

**Done when:**
- Con analytics spento le letture rispondono 200 con carico dichiarato non disponibile.

**Suggested commit:**
`feat(training-plan): client di analytics con inoltro del token`

### T13: Host: API dei template

**Status:** completed
**Covers:** REQ-001…REQ-008, REQ-039, REQ-042, REQ-043, AC-001, AC-002, AC-003, AC-004, AC-005 (parte), AC-022 (parte), AC-023 (parte)
**Depends on:** T05, T10, T12
**Tier:** strong — contratto API pubblico con isolamento per utente, concorrenza e limiti

**Action:**
- Endpoint `GET /templates?sport=`, `POST /templates`, `GET|PUT|DELETE /templates/{id}` con `RequireAuthorization()`; utente solo dal `sub`; risorse altrui → 404; `PUT` e `DELETE` con `If-Match`; ETag nelle risposte; errori `application/problem+json` con `urn:metrica:problem:*` e `errors[] = (field, type)`.
- La lettura risolve i target con `GetThresholdsAsync`/`GetZonesAsync` (T12) e restituisce, per template e per step, target risolti, origine, motivo di non risoluzione, durata, distanza, carico e metodo, con `partial` quando serve; se analytics è indisponibile, solo durata e distanza con il motivo.
- Limite di 500 template per utente (REQ-042); OpenAPI con `TrainingPlanApiDocument`.

**Test cycle:**
1. Test (classi `TemplateEndpointsTests`, `TemplateReadTests`, `TemplateValidationTests` con `[Trait("Area","Templates")]`): AC-001…AC-005, AC-022, AC-023 per i template, ETag e 409, limite dei template, OpenAPI.
2. `dotnet test` di `Metrica.TrainingPlan.Tests` filtrando `Area=Templates`; atteso: fallisce.
3. Implementare.
4. Rieseguire; atteso verde.

**Verification:**
- Run: `dotnet test src/services/training-plan/tests/Metrica.TrainingPlan.Tests/Metrica.TrainingPlan.Tests.csproj --filter "Area=Templates"`
- Expected: verde.

**Done when:**
- I template si gestiscono con tutte le regole dei requisiti e nessun utente vede quelli di un altro.

**Suggested commit:**
`feat(training-plan): API dei template di allenamento`

### T14: Host: API del calendario

**Status:** completed
**Covers:** REQ-009…REQ-012, REQ-039, REQ-042, REQ-043, AC-005 (pianificazione del multisport), AC-006, AC-007
**Depends on:** T13
**Tier:** strong — contratto API pubblico con concorrenza e limiti

**Action:**
- Endpoint `GET /calendar?from=&to=` (massimo 366 giorni, `invalid-range`/`range-too-large` come `analytics`), `POST /calendar/entries` (da `templateId` con copia del documento o da documento nuovo), `GET|PUT|DELETE /calendar/entries/{id}`, `POST /calendar/entries/{id}/move` (corpo `{day}`), `POST /calendar/entries/{id}/copy` (corpo `{day}`); ogni modifica manuale pone `edited_by_user`.
- Lo snapshot è una copia: modificare o cancellare il template non tocca la voce (AC-006).
- La lettura restituisce per voce lo stato (`planned`, `matched`, `missed` per giorni passati senza abbinamento, `notMatchable` per multisport), carico pianificato per giorno e settimana (con soglie via T12, con ripiego dichiarato); l'esito del matching si legge dalla tabella `matches` (T16 la popola e T28 aggiunge l'aderenza; qui resta vuota). Le modifiche di una voce (creazione, spostamento, modifica, cancellazione) passano da un punto unico `CalendarService` che T16 estenderà con il ricalcolo del matching nella stessa transazione.
- Limite di 5000 voci per utente.

**Test cycle:**
1. Test (classi `CalendarEndpointsTests`, `CalendarReadTests`, `CalendarPlanLinkTests` con `[Trait("Area","Calendar")]`): AC-005 (pianificazione multisport), AC-006, AC-007 (più allenamenti nello stesso giorno, intervallo oltre 366 giorni), spostamento e copia, `If-Match`, limite delle voci.
2. `dotnet test` di `Metrica.TrainingPlan.Tests` filtrando `Area=Calendar`; atteso: fallisce.
3. Implementare.
4. Rieseguire; atteso verde.

**Verification:**
- Run: `dotnet test src/services/training-plan/tests/Metrica.TrainingPlan.Tests/Metrica.TrainingPlan.Tests.csproj --filter "Area=Calendar"`
- Expected: verde.

**Done when:**
- Il calendario si legge e si modifica con snapshot, limiti e concorrenza.

**Suggested commit:**
`feat(training-plan): API del calendario`

### T15: Host: API dei piani periodizzati

**Status:** completed
**Covers:** REQ-012, REQ-013…REQ-021, REQ-039, REQ-042, REQ-043, AC-008…AC-012
**Depends on:** T08, T14
**Tier:** strong — contratto API pubblico con generazione, applicazione al calendario e confronto con dati di analytics

**Action:**
- Endpoint `GET|POST /plans`, `GET|PUT|DELETE /plans/{id}` (validazione con `PlanValidator`, avvisi nella risposta, errori per campo), `POST /plans/draft` (anteprima non salvata con ipotesi, REQ-020), `POST /plans/{id}/apply` (corpo `{startDate}`; **imposta `plans.start_date` e incrementa la `version` del piano**; genera o riapplica le voci con `PlanExpansion` tramite `CalendarService`, riporta sostituite e preservate; riapplicando con un'altra data di inizio si aggiorna `start_date` e si rigenerano solo le voci future non abbinate e non modificate a mano, il passato non si tocca), `GET /plans/{id}/comparison` (carico pianificato per settimana dal piano e dalle voci, svolto da `GetWeeklySummariesAsync` fino a oggi, DEC-015).
- Limite di 50 piani per utente e 104 settimane; cancellare un piano lascia le voci generate (FK `SET NULL`).

**Test cycle:**
1. Test (classi `PlanEndpointsTests`, `PlanDraftTests`, `PlanApplyTests`, `PlanComparisonTests` con `[Trait("Area","Plans")]`): AC-008…AC-012, `apply` che imposta `start_date` e `version` (e che il piano attivo di T29 ne derivi), riapplicazione con data diversa, limiti, concorrenza, confronto con settimane passate e future, analytics non disponibile.
2. `dotnet test` di `Metrica.TrainingPlan.Tests` filtrando `Area=Plans`; atteso: fallisce.
3. Implementare.
4. Rieseguire; atteso verde.

**Verification:**
- Run: `dotnet test src/services/training-plan/tests/Metrica.TrainingPlan.Tests/Metrica.TrainingPlan.Tests.csproj --filter "Area=Plans"`
- Expected: verde.

**Done when:**
- Si crea, si valida, si genera la bozza, si applica e si confronta un piano con tutte le regole dei requisiti.

**Suggested commit:**
`feat(training-plan): API dei piani periodizzati`

### T16: Host: consumer degli eventi, fatti delle attività e integrazione del matching

**Status:** completed
**Covers:** REQ-022, REQ-023, REQ-024, REQ-025 (persistenza), REQ-026, REQ-027, REQ-039, REQ-043 (parte), AC-013, AC-014, AC-016, AC-017, AC-022 (parte)
**Depends on:** T06, T10, T14, T15
**Tier:** strong — consumer idempotenti con ordine per istante, concorrenza e modifica di endpoint esistenti

**Action:**
- Tre consumer durevoli (`training-plan-activity-stored`, `-updated`, `-deleted`, con `ConsumerSettings` e sezioni `Consumers:*`) con `ActivityEventApplier` come in `analytics` (lock `pg_advisory_xact_lock` per utente e fonte, ordine per `OccurredAt` troncato al microsecondo, lapidi, chiave `(user_id, source, external_id)`), che aggiorna `activity_facts` (sport anche `other`, durate come double) e chiama `MatchingService` per il giorno e lo sport dell'attività (vecchi e nuovi se cambiano) nella stessa transazione.
- `MatchingService` (unico punto, usa `Matcher.Solve` di T06 e `OnEntryChanged`): costruisce `PlannedWorkoutFacts` dal documento della voce con `StepResolver.Resolve` chiamato con soglie vuote seguito da `PlannedTotals.Compute` (gli step con target relativo risultano `Unresolved`, durata e distanza si calcolano comunque) (il consumer non ha il token dell'utente, DEC-001); persiste in `matches` gli abbinamenti `automatic`, `manual`, `dissolved` con score e `dissolved_reason`, incrementa la `version` della voce a ogni cambio di stato (DEC-020); una coppia già `dissolved` riconfermata a mano aggiorna la riga esistente (indice unico su `(calendar_entry_id, activity_fact_id)`).
- Modificare `CalendarService` (T14) e l'applicazione dei piani (T15) perché ogni creazione, spostamento, modifica, cancellazione e generazione di voci chiami `MatchingService` nella stessa transazione; gli allenamenti multisport restano `notMatchable`.
- Ripubblicazione dello storico: stesso stato finale.

**Test cycle:**
1. Test (classi `ActivityEventOrderingTests` con tutte le permutazioni, `ActivityConsumersTests`, `MatchingTests`, `MatchLifecycleTests` con `[Trait("Area","Consumers")]` o `"Matching"`): AC-013, AC-014, AC-016, AC-017, rimozione e aggiornamento dell'attività, voce spostata con abbinamento manuale oltre ±3 giorni (sciolto con motivo), voce generata da un piano, multisport, isolamento tra utenti.
2. `dotnet test` di `Metrica.TrainingPlan.Tests` filtrando `Area=Consumers|Area=Matching`; atteso: fallisce.
3. Implementare.
4. Rieseguire; atteso verde, poi l'intera suite del servizio (T13–T15 non devono regredire).

**Verification:**
- Run: `dotnet test src/services/training-plan/tests/Metrica.TrainingPlan.Tests/Metrica.TrainingPlan.Tests.csproj`
- Expected: verde.

**Done when:**
- Lo stato degli abbinamenti converge indipendentemente dall'ordine e dai duplicati, e ogni modifica del calendario o dei piani aggiorna gli abbinamenti.

**Suggested commit:**
`feat(training-plan): consumer degli eventi e matching persistito`

### T28: Host: API di abbinamento (correzione manuale, spiegazione, aderenza)

**Status:** completed
**Covers:** REQ-011 (stato e aderenza per voce), REQ-025, REQ-028, REQ-029, REQ-039, REQ-043, AC-015, AC-018, AC-027 (parte backend)
**Depends on:** T11, T12, T16
**Tier:** strong — contratto API pubblico con concorrenza, calcolo dell'aderenza e dati di analytics

**Action:**
- Endpoint: `GET /calendar/entries/{id}/match` → `{state, dissolvedReason?, activityId?, explanation{rule, score, durationTolerance, distanceTolerance, windowDays}, adherence{volume{durationRatio, distanceRatio}, load{performedTss, plannedTss, ratio}?, loadUnavailableReason?}}`; `PUT /calendar/entries/{id}/match` (corpo `{activityId}`; stato `manual`; stesso sport, non multisport, entro ±3 giorni; sostituzione con coppia precedente `dissolved`, anche per l'altra voce se l'attività era già abbinata altrove, DEC-020; riconfermare a mano una coppia già `dissolved` ne aggiorna la riga e il motivo); `DELETE /calendar/entries/{id}/match` (stato `dissolved`); `GET /activities/{activityId}/match` → `{match?, candidates[]}` con i candidati di DEC-020. Tutte le modifiche richiedono `If-Match` con la versione della voce e rispondono 409 `urn:metrica:problem:version-conflict`.
- `GET /calendar` (T14) include per ogni voce stato e aderenza.
- Aderenza: volume dalle durate e distanze pianificate (T05) e svolte (`activity_facts`); carico: TSS svolto dal batch di T11 su TSS pianificato; analytics indisponibile o soglie mancanti → solo volume con il motivo (REQ-028).

**Test cycle:**
1. Test (classi `ManualMatchTests`, `MatchExplanationTests`, `AdherenceTests` con `[Trait("Area","MatchApi")]`): AC-015, AC-018, AC-027 lato servizio, sostituzione e conflitti, fuori finestra, sport diverso, multisport, isolamento.
2. `dotnet test` di `Metrica.TrainingPlan.Tests` filtrando `Area=MatchApi`; atteso: fallisce.
3. Implementare.
4. Rieseguire; atteso verde.

**Verification:**
- Run: `dotnet test src/services/training-plan/tests/Metrica.TrainingPlan.Tests/Metrica.TrainingPlan.Tests.csproj --filter "Area=MatchApi"`
- Expected: verde.

**Done when:**
- L'atleta corregge gli abbinamenti con concorrenza controllata e vede spiegazione e aderenza.

**Suggested commit:**
`feat(training-plan): API di abbinamento, spiegazione e aderenza`

### T29: Host: endpoint Dashboard

**Status:** completed
**Covers:** REQ-021 (parte), REQ-036 (backend), REQ-039, AC-026 (parte backend)
**Depends on:** T15, T16, T28
**Tier:** strong — contratto API pubblico aggregato con dati di analytics (DEC-021)

**Action:**
- `GET /dashboard` secondo DEC-021: settimana UTC corrente, voci con stato e aderenza, carico pianificato della settimana, carico svolto fino a oggi da `analytics` (assente con il motivo se indisponibile), aderenza di volume e carico, prossimi 5 allenamenti non svolti da oggi, piano attivo (`start_date` impostata e finestra che contiene oggi; più recente se più d'uno).

**Test cycle:**
1. Test (`DashboardTests`, `[Trait("Area","Dashboard")]`): settimana con voci svolte e future, piano attivo con più candidati, nessun piano, analytics indisponibile, isolamento tra utenti.
2. `dotnet test` di `Metrica.TrainingPlan.Tests` filtrando `Area=Dashboard`; atteso: fallisce.
3. Implementare.
4. Rieseguire; atteso verde.

**Verification:**
- Run: `dotnet test src/services/training-plan/tests/Metrica.TrainingPlan.Tests/Metrica.TrainingPlan.Tests.csproj --filter "Area=Dashboard"`
- Expected: verde.

**Done when:**
- La Dashboard ha un contratto unico, deterministico e testato.

**Suggested commit:**
`feat(training-plan): endpoint della Dashboard`

### T17: Host: esportazione FIT workout

**Status:** completed
**Covers:** REQ-030, REQ-031, AC-019, AC-020, DEC-016
**Depends on:** T13, T14
**Tier:** strong — nuovo formato binario esterno (CRC, specifica FIT) senza dispositivo reale per la prova

**Action:**
- `FitWorkoutWriter` nell'host (usa `Garmin.FIT.Sdk` con `Encode`, `FileIdMesg`, `WorkoutMesg`, `WorkoutStepMesg`): step, ripetizioni come step di ripetizione, durate a tempo o distanza, target assoluti risolti dalle soglie correnti, step non risolti senza target e segnalati nella risposta (intestazione `X-Metrica-Export-Warnings` con codici, senza valori).
- Primo passo del task: verificare nella specifica dell'SDK come si rappresentano le ripetizioni annidate, i target di passo e potenza e il multisport; se il formato consente un file multisport o ha vincoli diversi da DEC-016, **fermarsi e riportarlo all'utente**.
- Endpoint `GET /templates/{id}/export.fit` e `GET /calendar/entries/{id}/export.fit?segment=` (per i multisport un file per segmento; senza `segment` su un multisport 400), tipo `application/octet-stream`, nome file sanificato.
- Test: il file prodotto si rilegge con il decoder dell'SDK (intestazione, CRC, messaggi `WorkoutMesg` e `WorkoutStepMesg` attesi), AC-019, AC-020; la prova con un dispositivo reale resta un'azione dell'utente dichiarata in `coverage.md`.

**Test cycle:**
1. Test di andata e ritorno con il decoder dell'SDK, step non risolti, ripetizioni annidate, multisport per segmento, titoli con caratteri speciali nel nome del file.
2. `dotnet test` di `Metrica.TrainingPlan.Tests` filtrando `Area=FitExport`; atteso: fallisce.
3. Implementare.
4. Rieseguire; atteso verde.

**Verification:**
- Run: `dotnet test src/services/training-plan/tests/Metrica.TrainingPlan.Tests/Metrica.TrainingPlan.Tests.csproj --filter "Area=FitExport"`
- Expected: verde.

**Done when:**
- I file FIT workout sono validi per il decoder dell'SDK e rappresentano step e ripetizioni; la verifica su dispositivo è dichiarata come non eseguita.

**Suggested commit:**
`feat(training-plan): esportazione FIT workout`

### T18: Host: esportazione ICS, privacy, errori e prestazioni

**Status:** completed
**Covers:** REQ-032, REQ-039, REQ-041, REQ-042, REQ-043, REQ-044, REQ-045, AC-021, AC-022, AC-023, AC-024, AC-028
**Depends on:** T09, T14, T15, T16, T17, T28, T29
**Tier:** strong — nuovo endpoint di esportazione, gestore globale degli errori e verifiche trasversali di privacy, isolamento e concorrenza

**Action:**
- Endpoint `GET /calendar/export.ics?from=&to=` (massimo 366 giorni) con `IcsWriter` (T09), `text/calendar`.
- Gestore globale delle eccezioni e codici di errore stabili in ogni endpoint; test di privacy che esaminano i log di una sessione completa (template, calendario, piani, export, eventi) con soglie e identificatori sintetici riconoscibili: nessuna occorrenza nei log né nei messaggi.
- Test trasversali sui tre gruppi di risorse (template, calendario, piani, abbinamenti, export): `IsolationTests` (404 su risorse altrui, AC-022), `LimitsTests` (limiti di REQ-042, AC-023), `ConcurrencyTests` (`If-Match` e 409, AC-023), tutti parametrizzati sugli endpoint.
- Test di prestazioni (`PerformanceTests`): `GET /calendar` di un mese con 100 voci e `GET /plans/{id}` di un piano di 52 settimane in meno di 300 ms su dati sintetici in locale (analytics finto).
- Intestazione `X-Metrica-Export-Warnings` (codici senza valori) e `GET /dashboard` sono parte del contratto e restano documentati in OpenAPI e `coverage.md`.

**Test cycle:**
1. Test: AC-021, AC-024, AC-028; `ConfigurationFileTests` completo.
2. `dotnet test` di `Metrica.TrainingPlan.Tests` filtrando `Area=IcsExport|Area=Privacy|Area=Performance|Area=Isolation|Area=Limits|Area=Concurrency`; atteso: fallisce.
3. Implementare.
4. Rieseguire l'intera suite del servizio; atteso verde.

**Verification:**
- Run: `dotnet test src/services/training-plan/tests/Metrica.TrainingPlan.Tests/Metrica.TrainingPlan.Tests.csproj`
- Expected: verde.

**Done when:**
- ICS, privacy e prestazioni rispettano i requisiti con dati sintetici.

**Suggested commit:**
`feat(training-plan): esportazione ICS, privacy e prestazioni`

### T19: Test d'integrazione e inventari di sistema

**Status:** completed
**Covers:** REQ-022, REQ-040, REQ-046, AC-013, AC-022 (percorso completo)
**Depends on:** T03, T16, T17, T18, T28, T29
**Tier:** strong — scenario multi-servizio (gateway, identity, activities, analytics, training-plan) e inventario delle migrazioni e degli schemi

**Action:**
- `Metrica.IntegrationTests`: alias `TrainingPlanApp` nel csproj, avvio del servizio in `Support/EndToEndSystem.cs` (oggi elenca la porta 5084 di analytics), scenario completo (accesso, file o evento di attività → `activities` → NATS → `training-plan` e `analytics`; template, calendario, matching, aderenza, export) con il token vero del gateway di test.
- Aggiornare `SchemaIsolationTests` (inventario delle migrazioni approvate: aggiungere `InitialTrainingPlanSchema`; matrice di isolamento degli schemi con `training_plan`).

**Test cycle:**
1. Aggiungere lo scenario e l'attesa dell'inventario.
2. `$env:Sync__Enabled='false'; dotnet test tests/Metrica.IntegrationTests/Metrica.IntegrationTests.csproj`; atteso: fallisce.
3. Implementare.
4. Rieseguire; atteso verde.

**Verification:**
- Run: `$env:Sync__Enabled='false'; dotnet test tests/Metrica.IntegrationTests/Metrica.IntegrationTests.csproj`
- Expected: verde (instabilità note a parte).

**Done when:**
- Lo scenario completo passa e gli inventari conoscono `training-plan`.

**Suggested commit:**
`test(integration): scenario completo di training-plan`

### T20: Web: fondamenta della feature (client, navigazione, i18n, rotte)

**Status:** completed
**Covers:** REQ-038 (parte), DEC-018
**Depends on:** T18
**Tier:** standard — pattern esistente di `analytics` replicato nel web

**Action:**
- Script `gen:api:training-plan` (porta 5085) con avvio del servizio e `training-plan.d.ts` committato una volta sola, generato con il servizio in esecuzione quando tutti gli endpoint esistono (T13–T18, T28, T29); se l'API cambia dopo, si rigenera e si controlla il diff; `createTrainingPlanClient` e `trainingPlanBaseUrl` in `shared/api`.
- Confini tra feature (DEC-022): spostare `ChartFigure` e `TableDisclosure` da `features/analytics/display` a `src/web/src/shared/ui` con i loro test, aggiornare gli import di `analytics`; con loro si sposta `LoadingStatus` (usato da `ChartFigure`), le chiavi i18n `analytics.chart.*` passano a un namespace condiviso (con il test di parità it/en) e `shared/ui/index.ts` esporta i componenti; esportare da `features/analytics/index.ts` un componente nuovo `FitnessCurveSection` (curva CTL/ATL/TSB per un intervallo passato come prop, costruito sulla stessa query e sul `FitnessChart` esistenti; `FitnessSection` non è riusabile così com'è perché possiede lo stato dell'intervallo) usato solo dalla composizione in `app`; `pnpm lint` deve restare pulito (nessun import tra feature).
- Feature `src/web/src/features/training-plan` con `index.ts` e livello dati (errori tipizzati, scritture che restituiscono `Result`, `If-Match`); loader lazy in `app` (`trainingPlanLoader.ts`, `lazyTrainingPlan.tsx`); rotte `/dashboard`, `/libreria`, `/calendario`, `/piani` con pagine segnaposto; voci in `navItems.ts` (unioni tipizzate); chiavi i18n it/en e test di parità.
- Fake dell'API per i test (`fakeTrainingPlanApi.ts`) tipato dagli schemi generati, valori sintetici.

**Test cycle:**
1. Test Vitest: navigazione, rotte lazy, parità delle chiavi i18n, client con `If-Match`.
2. `pnpm --dir src/web test`; atteso: fallisce.
3. Implementare.
4. `pnpm --dir src/web lint`, `pnpm --dir src/web test`, `pnpm --dir src/web build`; atteso verdi.

**Verification:**
- Run: `pnpm --dir src/web lint; pnpm --dir src/web test; pnpm --dir src/web build`
- Expected: tutti verdi; il chunk iniziale non include la feature.

**Done when:**
- Le quattro rotte si raggiungono dalla navigazione e caricano la feature in lazy.

**Suggested commit:**
`feat(web): fondamenta della feature training-plan`

### T21: Web: Libreria allenamenti ed editor degli step

**Status:** completed
**Covers:** REQ-033, REQ-038 (parte), AC-025 (parte)
**Depends on:** T14, T17, T20
**Tier:** standard — pagina web con componenti e test sul modello esistente

**Action:**
- Elenco dei template con filtro per sport, editor degli step (aggiunta, ordine con azioni «su/giù», ripetizioni annidate, target relativo e assoluto, segmenti multisport), anteprima grafica del profilo di intensità con tabella accessibile alternativa (`ChartFigure` e `TableDisclosure` da `shared/ui`, DEC-022), totali con metodo e parzialità, esportazione FIT, azione «Pianifica» con selettore di data; errori per campo dai codici `type` tradotti, conflitto 409 con ricarica.
- Tutto da tastiera, layout a 375 e 1280 px.

**Test cycle:**
1. Test Vitest (`LibraryPage.test.tsx`, `StepEditor.test.tsx`) e Playwright (`library.spec.ts`).
2. `pnpm --dir src/web test`; atteso: fallisce.
3. Implementare.
4. Rieseguire lint, test, build, `pnpm --dir src/web test:e2e`; atteso verdi.

**Verification:**
- Run: `pnpm --dir src/web lint; pnpm --dir src/web test; pnpm --dir src/web build; pnpm --dir src/web test:e2e`
- Expected: verdi, senza overflow orizzontale a 375 px.

**Done when:**
- Si crea, modifica, esporta e pianifica un template solo da tastiera.

**Suggested commit:**
`feat(web): libreria allenamenti ed editor degli step`

### T22: Web: calendario

**Status:** completed
**Covers:** REQ-034, REQ-038 (parte), AC-025
**Depends on:** T18, T21, T28
**Tier:** standard — pagina web con componenti e test sul modello esistente

**Action:**
- Viste settimana e mese (griglia CSS, date UTC), voci con stato, aderenza e carico pianificato per giorno e settimana, azioni «Sposta» e «Copia» con selettore di data (DEC-006), modifica e cancellazione, esportazione ICS dell'intervallo, dichiarazione del limite del giorno UTC.
- Tabella accessibile equivalente alla griglia, tastiera completa, stati di caricamento, vuoto ed errore.

**Test cycle:**
1. Test Vitest (`CalendarPage.test.tsx`, aritmetica delle date) e Playwright (`calendar.spec.ts`).
2. `pnpm --dir src/web test`; atteso: fallisce.
3. Implementare.
4. Rieseguire lint, test, build, e2e; atteso verdi.

**Verification:**
- Run: `pnpm --dir src/web lint; pnpm --dir src/web test; pnpm --dir src/web build; pnpm --dir src/web test:e2e`
- Expected: verdi.

**Done when:**
- AC-025 è riprodotto nell'e2e: crea, pianifica, sposta, esporta.

**Suggested commit:**
`feat(web): calendario degli allenamenti`

### T23: Web: piani periodizzati

**Status:** completed
**Covers:** REQ-021, REQ-035, REQ-038 (parte), AC-026 (parte)
**Depends on:** T15, T22
**Tier:** standard — pagina web con componenti e test sul modello esistente

**Action:**
- Elenco dei piani, editor macrociclo/mesocicli/microcicli con anteprima del carico (grafico con tabella), avvisi di coerenza e di convenzione con testo dichiarato, creazione e conferma della bozza con le ipotesi mostrate, applicazione al calendario e riapplicazione con conteggio di sostituite e preservate, confronto settimanale pianificato/svolto con settimane future solo pianificate.

**Test cycle:**
1. Test Vitest (`PlansPage.test.tsx`, `PlanEditor.test.tsx`) e Playwright (`plans.spec.ts`).
2. `pnpm --dir src/web test`; atteso: fallisce.
3. Implementare.
4. Rieseguire lint, test, build, e2e; atteso verdi.

**Verification:**
- Run: `pnpm --dir src/web lint; pnpm --dir src/web test; pnpm --dir src/web build; pnpm --dir src/web test:e2e`
- Expected: verdi.

**Done when:**
- Si crea un piano dalla bozza, lo si modifica, lo si applica e si legge il confronto.

**Suggested commit:**
`feat(web): piani periodizzati`

### T24: Web: Dashboard e abbinamento nel dettaglio attività

**Status:** completed
**Covers:** REQ-021, REQ-029, REQ-036, REQ-037, REQ-038 (parte), AC-026, AC-027
**Depends on:** T23, T28, T29
**Tier:** standard — pagina web con componenti e test sul modello esistente

**Action:**
- Dashboard (solo web; il contratto è in T29): settimana corrente pianificata con aderenza e prossimi allenamenti da `GET /dashboard`, carico svolto della settimana e curva CTL/ATL/TSB resa da `FitnessCurveSection` (esportata dalla feature analytics e iniettata da `app` come prop, DEC-022; fino a oggi, DEC-015), stato del piano attivo; i limiti (UTC, multisport, mescolanza passato/futuro) dichiarati.
- Dettaglio attività: sezione «Allenamento abbinato» iniettata come prop e caricata in lazy come le metriche, con spiegazione dell'esito, azioni conferma, cambia (selezione tra allenamenti dello stesso sport) e scioglie, con `If-Match`.

**Test cycle:**
1. Test Vitest (`DashboardPage.test.tsx`, `ActivityMatch.test.tsx`) e Playwright (`dashboard.spec.ts`).
2. `pnpm --dir src/web test`; atteso: falliscono.
3. Implementare.
4. Rieseguire; atteso verde, poi lint, build e e2e.

**Verification:**
- Run: `pnpm --dir src/web lint; pnpm --dir src/web test; pnpm --dir src/web build; pnpm --dir src/web test:e2e`
- Expected: verdi.

**Done when:**
- AC-026 e AC-027 sono riprodotti nei test web.

**Suggested commit:**
`feat(web): dashboard e abbinamento nel dettaglio attività`

### T25: Web: coerenza di accessibilità, lingue e percorsi end to end

**Status:** completed
**Covers:** REQ-038, AC-025, AC-026, AC-027
**Depends on:** T21, T22, T23, T24
**Tier:** standard — verifica trasversale con test esistenti

**Action:**
- Passata di coerenza sulle quattro pagine: tabelle accessibili, uso da tastiera, stati di caricamento, vuoto ed errore, testi it/en senza chiavi mancanti, assenza di overflow orizzontale a 375 px, dichiarazione dei limiti.
- Un percorso Playwright completo (libreria → calendario → piano → Dashboard) con API intercettata, nei due viewport.
- Perimetro esteso su indicazione dell'utente (2026-12-21): chiudere in questo task le note non bloccanti emerse in T21–T24. Dal calendario (T22): modifica degli step di una voce (REQ-010, riuso dell'editor della Libreria), riga/colonna con totali per giorno nella tabella equivalente (REQ-034), ancora della vista, intervallo ICS che non si perde, niente sfarfallio al cambio periodo, PageUp/PageDown, stato vista nell'URL se economico. Dalla Libreria (T21): menu della metrica coerente dopo il cambio sport (e avviso prima di azzerare il documento), errori del server su durata e target mostrati sul campo, cancellazione di un template con conferma, test mancanti (focus dopo «Rimuovi», `revokeObjectURL`, cambio sport). Dai piani (T23): piano da bozza con `startDate` non presentato come «applicato» senza voci, conferma prima di scartare la bozza, guardia `isPlanComparison` piu' stretta, avviso al cambio sport del piano. Da T24: invalidare dashboard e abbinamenti dopo scritture di calendario e piani, 404 su attivita' rimossa con testo corretto, spiegazione automatica senza criterio, 30% e 3 giorni da un'unica fonte (DEC-013), `aria-controls`. Ogni voce non completata va dichiarata in `coverage.md` (T26).

**Test cycle:**
1. Aggiungere i controlli trasversali e il percorso completo.
2. `pnpm --dir src/web test:e2e`; atteso: eventuali difetti emergono.
3. Correggere.
4. Rieseguire tutto; atteso verde.

**Verification:**
- Run: `pnpm --dir src/web lint; pnpm --dir src/web test; pnpm --dir src/web build; pnpm --dir src/web test:e2e`
- Expected: verdi.

**Done when:**
- Le quattro pagine rispettano REQ-038 nei due viewport e nelle due lingue.

**Suggested commit:**
`test(web): percorsi completi e coerenza di accessibilità`

### T26: Documentazione, ADR 0012 e coverage

**Status:** completed
**Covers:** REQ-047
**Depends on:** T19, T25
**Tier:** standard — redazione tecnica con verifica sui fatti implementati

**Action:**
- `ARCHITECTURE/adr/0012-programmazione-e-matching.md` con le decisioni `DEC-001…022` in forma di ADR; aggiornare `ARCHITECTURE/00…05` e `README.md` (stato, roadmap punti 4 e 5, tabella dei servizi, albero, avvio), `src/services/training-plan/README.md` (rimuovere gli eventi `WorkoutMatched`, `PlanChanged`, `ThresholdsChanged`, `UserDeleted` come previsti, DEC-008), `docs/getting-started.md`, la guida di avvio, e dichiarare i limiti noti (UTC, multisport senza matching, avvisi come convenzioni, ruolo allenatore, cancellazione dell'account, FIT non provato su dispositivo).
- `coverage.md` con la mappa requisito/accettazione/implementazione/test per `REQ-001…047` e `AC-001…028`.

**Test cycle:**
1. Verificare ogni affermazione dei documenti contro il codice (nomi di file, endpoint, porte, comandi).
2. Eseguire `dotnet build Metrica.slnx -warnaserror` e i link relativi dei documenti con un controllo a mano delle sezioni toccate.

**Verification:**
- Run: `dotnet build Metrica.slnx -warnaserror`
- Expected: 0 avvisi; nessun documento afferma funzioni inesistenti.

**Done when:**
- La documentazione descrive solo ciò che esiste e `coverage.md` copre tutti i requisiti.

**Suggested commit:**
`docs(training-plan): ADR 0012, architettura e mappa di copertura`

### T27: Verifica finale

**Status:** completed
**Covers:** tutti i REQ e AC
**Depends on:** T26
**Tier:** standard — esecuzione delle verifiche complete e confronto con i requisiti

**Action:**
- Eseguire le verifiche complete, confrontare ogni `REQ` e `AC` con `coverage.md`, controllare l'assenza di dati reali nei test (REQ-045), preparare la revisione indipendente dell'intero sviluppo.

**Verification:**
- Run (in sequenza, un solo `dotnet` alla volta): `dotnet build Metrica.slnx -warnaserror`; `dotnet test Metrica.slnx --no-build` (con `Sync__Enabled=false` per `Metrica.IntegrationTests`); `pnpm --dir src/web lint; pnpm --dir src/web test; pnpm --dir src/web build; pnpm --dir src/web test:e2e`
- Expected: tutto verde, salvo le instabilità note che passano da sole.

**Done when:**
- Tutti i requisiti e gli scenari risultano verificati o con una lacuna dichiarata.

## Final verification

- Build con avvisi come errori, tutte le suite .NET e tutte le suite web (comandi di T27).
- Revisione indipendente unica dell'intero sviluppo (read-only) dopo T27, prima di `project-flow-close-feature`.
- Prova manuale dell'utente con l'app in esecuzione e Docker acceso (calendario, piano, matching con un'attività vera, esportazioni); la prova del file FIT su un dispositivo reale resta all'utente.

## Risks and rollback

- **Migrazione** (T10): una sola, approvata; il rollback è `dotnet ef migrations remove` solo su richiesta dell'utente. Nessuna migrazione in altri servizi.
- **Funzioni di `Formulas`** (T01): additive; se il golden cambia, il task si ferma.
- **FIT** (T17): rischio di specifica non verificabile senza dispositivo; mitigato dal decoder dell'SDK e dichiarato.
- **Dipendenza da `analytics` a runtime** (DEC-001): degradazione dichiarata nei requisiti.
- **Dimensione della feature**: 29 task; ogni task chiuso lascia il repository compilabile e testato, quindi la feature si può fermare a un confine di task senza regressioni.
- **Modifiche a identity, gateway e analytics** sono additive; il rollback è il revert dei commit dei task T01, T03 e T11.

## Review record

- **Giro 1 (indipendente, 2026-12-14):** Issues found. Bloccanti: ricalcolo del matching alle modifiche del calendario e dei piani non assegnato (T14/T15/T16); endpoint Dashboard senza contratto né task backend; contratti del flusso nel dettaglio attività non definiti (candidati, token di concorrenza, semantica di sostituzione); `plans.sport` e ancoraggio alle date; verifica del golden di T01 in un progetto sbagliato; dipendenze di T17/T18/T19/T20–T24; filtri dei test troppo larghi; percorsi di T02; tier di T02/T18/T19/T24; dimensione di T16. Corretti: nuove DEC-019/020/021, task T28 e T29, scissione di T16, trait `Area=`, dipendenze e tier.
- **Giro 2 (indipendente):** Issues found. Bloccanti: confini ESLint del web per `ChartFigure`/`TableDisclosure` e la curva CTL/ATL/TSB; `matches` senza `dissolved_reason`; `apply` senza effetto su `plans.start_date` e `version`. Corretti: DEC-022, colonna `dissolved_reason`, semantica di `apply` e della riapplicazione, conteggi.
- **Giro 3 (indipendente, mirato):** Approved, nessun bloccante. Note recepite: spostamento di `LoadingStatus` e delle chiavi i18n con i componenti condivisi, `FitnessCurveSection` come componente nuovo, `Resolve` con soglie vuote per i fatti del matching.

