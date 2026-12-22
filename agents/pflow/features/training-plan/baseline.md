---
schema_version: 1
updated_at: 2026-12-14
---

# Baseline: sistema esistente rilevante per `training-plan`

Ricognizione del 2026-12-14 sul codice di `master` (5433e3f); i punti segnati (v) sono stati verificati direttamente sul sorgente, gli altri vengono dalla ricognizione dell'agente e vanno riverificati dal task che li usa. Nessun dato personale.

## Analytics: API da riusare (`src/services/analytics/src/Metrica.Analytics`)

- Esposto dal gateway su `/api/analytics`, audience `metrica-analytics`, ogni endpoint con `RequireAuthorization()`; l'utente è solo il `sub` del JWT. Errori `application/problem+json` con `type = urn:metrica:problem:<codice>`, validazione 400 `validation-failed` con `errors[] = (field, type)`.
- `GET /profile?on=` → `ProfileResponse`; tipi di valore: `hr_max`, `hr_rest` (bpm), `ftp` (W), `run_threshold_pace` e `css` (**m/s**), `weight`, `height`, `birth_date`, `sex`. Le soglie di cui serve `training-plan` sono tutte qui.
- `GET /zones?on=` → `ZonesResponse(On, Metrics[])`, metriche `hr`, `power`, `run_pace`, `swim_pace` (unità `bpm`, `W`, `s/km`, `s/100m`), con `Source` `default|custom`, `OmittedReason` (`missing-threshold`) e fasce `ZoneBandEntry(Number, Name, LowerBound?, UpperBound?)`; per il passo il limite inferiore è il valore numericamente più alto (più lento).
- `GET /activities/{activityId}/metrics` → `Load: ActivityLoadEntry(Tss, Method)?`, `IntensityFactor?`; 404 se l'attività è sconosciuta, di un altro utente o non ancora calcolata. **Non esiste un endpoint batch.** `activityId` è l'id di `activities`.
- `GET /load?from&to` e `GET /summaries?period=week|month&from&to` (settimane lunedì–domenica UTC): (v) `to` nel futuro → 400 `invalid-range`; massimo 1830 giorni. Il carico pianificato futuro non si legge da qui.
- `analytics` **non pubblica eventi** (nessun outbox) (v: ADR 0011 e README di `training-plan` citano `ThresholdsChanged`, che in `Metrica.Contracts` non esiste).

## Autenticazione tra servizi

- `AddServiceAuthentication(audience)` (`Metrica.ServiceDefaults`): JWT di identity, una sola audience per servizio; rifiuta i token il cui `sub` non è un GUID utente (un token `client_credentials` non passa in analytics).
- L'unico canale interno è `ingestion → identity` (client `metrica-ingestion`, scope `identity-internal`, ADR 0009/0010); nessun equivalente in analytics.
- Il BFF del gateway richiede gli scope `openid profile offline_access activities ingestion analytics` (`Bff/BffExtensions.cs:55`) e inoltra il token di sessione, con tutte le audience, a ogni route non-identity (`CredentialBoundary`). Per una nuova audience: `ApiAudiences.TrainingPlan` in Contracts, `ScopeResources` in `OidcServiceCollectionExtensions.cs` di identity, lo scope nel BFF; le sessioni esistenti richiedono un nuovo accesso.

## Formule (`Metrica.Analytics.Formulas`, libreria pura, solo BCL)

- Nessun `ProjectReference` o pacchetto consentito (`FormulasPurityTests`); un altro servizio può referenziarla (direzione `training-plan → Formulas`).
- (v) `PowerLoad`, `RunLoad`, `SwimLoad`, `HeartRateLoad`, `Compute(LoadInput)` prendono serie temporali; **nessuna funzione calcola il TSS da durata e fattore di intensità**. Formule interne: corsa `ore · IF² · 100`, nuoto `ore · IF³ · 100`, potenza `durata · NP · IF / (FTP · 3600) · 100`.
- `Zones.HeartRate/Power/RunPace/SwimPace(...)` pure; `AlgorithmInfo.Version` = 3 con `AlgorithmGoldenTests` che blocca un hash dei risultati: una modifica ai risultati esistenti obbliga a cambiare versione.

## Eventi sulle attività (`Metrica.Contracts`, `Metrica.Messaging`)

- Busta `EventEnvelope<T>(Id, Type, Version, OccurredAt, UserId, CorrelationId, Data)`. `ActivityStored` e `ActivityUpdated` portano `ActivitySnapshot` (`ActivityId`, `Source`, `ExternalId`, `Sport`, `StartTime` UTC, `ElapsedSeconds`, `MovingSeconds`, `DistanceMeters`, `Summary`, `Laps`, `Stream` fino a 100.000 punti/8 MiB, `SourceUpdatedAt?`); `ActivityRemoved(ActivityId, Source, ExternalId)` sul subject `activities.activity.deleted`.
- `Sport` del contratto: `run | ride | swim | other` (i requisiti dicono `bike`: da mappare).
- Consumo in analytics (`ActivityConsumers.cs`, `ActivityEventHandlers.cs`): consumer durable per evento via `AddEventConsumer<TDbContext,TData,THandler>`, inbox `(consumer, message_id)`, lock `pg_advisory_xact_lock` per (utente, fonte), ordine per `OccurredAt` troncato al microsecondo (Stored/Updated se strettamente più recente, Removed se ≥, a parità vince la cancellazione), chiave stabile `(user_id, source, external_id)`, lapidi; testato con tutte le permutazioni (`ActivityEventOrderingTests`).
- Ripubblicazione dello storico: `Republish:Enabled`/`Round` in `activities` (spenta di default); un nuovo consumer vede lo storico solo dopo un nuovo giro.
- Librerie condivise: `Metrica.Messaging` (outbox, relay, consumer, inbox), `Metrica.ServiceDefaults` (log JSON, health, autenticazione; nessun helper per problem+json né OpenAPI), `Metrica.TestInfrastructure` (`TimescaleFixture` con lo script reale di init e `ConnectionStringFor("training_plan")` già previsto, `NatsFixture`, `TestTokenIssuer`, `TestJwksServer`).

## Struttura da replicare (analytics)

- Un progetto per servizio `Metrica.<Servizio>` (Sdk.Web) più test in `src/services/<servizio>/tests/Metrica.<Servizio>.Tests`; `Program.cs`: `AddServiceDefaults`, `AddServiceAuthentication`, `AddNatsMessaging`, `AddDbContext`, consumer, health check `database`, JSON strict, OpenAPI, migrazioni solo in Development (`MigrateUnderLock`), `UnhandledErrorMiddleware`, fallback autenticato, `public partial class Program`.
- Schema, ruolo e prefisso `training-plan.>` già pronti (`deploy/postgres/init/01-schemas.sql`, `EventNames.EventsStreamSubjects`); **porta libera: 5085** (gateway 5080, ingestion 5081, activities 5082, identity 5083, analytics 5084).
- Tutte le soluzioni di test usano Testcontainers reali (niente mock di DB e NATS); trabocchetto: le impostazioni lette in registrazione vanno passate con `UseSetting`, non con `ConfigureAppConfiguration`.
- Test con liste fisse da aggiornare: `ConfigurationFileTests` e `BffTests` del gateway (cluster, route, scope), `Scenario`/`GatewayHost` (backend finti), `OidcFlowTests` e `InternalEndpointTests` di identity (audience e scope), `SchemaIsolationTests` (inventario delle migrazioni e matrice degli schemi).
- Script e documenti con elenchi dei servizi: `scripts/dev.ps1`, `scripts/dev.sh` (servizi, porte 5080–5084 e 5173), `docs/getting-started.md`.

## Gateway

- Route e cluster in `appsettings.json` (`ReverseProxy`): per analytics `/api/analytics/{**remainder}`, policy `session`, `PathRemovePrefix`, cluster su `127.0.0.1:5084`, `ActivityTimeout` 100 s. CSRF (`X-Metrica-Csrf`) e credenziali sono a codice e valgono per ogni nuova route senza modifiche.

## Web (`src/web`)

- React 19, TanStack Router (a codice) e Query, i18next (it/en, chiavi tipizzate, test di parità), Tailwind 4, Recharts, openapi-fetch; **nessuna libreria di calendario né di drag-and-drop**; test Vitest più Playwright con API intercettate (viewport 375 e 1280).
- Feature in `src/features/{activities,analytics,auth}` con solo `index.ts` pubblico; ESLint vieta import tra feature, e la composizione sta in `app` (esempio: la sezione metriche del dettaglio attività è iniettata come prop e caricata in lazy). Navigazione in `app/layout/navItems.ts` (unioni tipizzate da estendere).
- Client API: `pnpm gen:api:<servizio>` genera `src/shared/api/<servizio>.d.ts` (committati; la CI non li rigenera) da `/openapi/v1.json`, servito solo in Development; un client per servizio in `shared/api/client.ts`.
- Convenzioni di accessibilità da seguire: `ChartFigure` (figura con testo e legenda non solo a colore), `TableDisclosure`, tabelle con `th scope`, `ScrollRegion`, `role="status"`/`role="alert"`.

## FIT, ICS, matching

- `Garmin.FIT.Sdk` 21.221.0 è già nei pacchetti (letto in `ingestion/.../Parsing/FitParser.cs`; scritto nei test con `Encode`, `FileIdMesg`, `RecordMesg`); contiene `WorkoutMesg` e `WorkoutStepMesg`, ma nel repository non esiste nessuna scrittura di FIT workout. Licenza dell'SDK da rileggere prima di distribuire (DEC-002 di walking-skeleton-import).
- Nessun codice ICS. Nessun `matching.ts` né test di matching nel repository: i casi si scrivono dai requisiti.

## CI

- `.github/workflows/ci.yml`: job `backend` (`dotnet build Metrica.slnx -warnaserror`, `dotnet test Metrica.slnx`) e job `web` (lint, build, Vitest, Playwright chromium, `pnpm install --frozen-lockfile`). Per un nuovo servizio basta aggiungere i progetti a `Metrica.slnx`; le nuove dipendenze web aggiornano `pnpm-lock.yaml`.
