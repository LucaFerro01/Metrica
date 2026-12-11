---
schema_version: 1
kind: coverage
feature: analytics
updated_at: 2026-12-11
---

# Copertura: analisi (servizio `analytics`)

Ogni `REQ-*` e `AC-*` di `requirements.md` con la verifica che lo copre. **Come leggere gli esiti:**

- **verde (run T20)**: la verifica è stata **eseguita in questa verifica finale (T20, 2026-12-11)** e l'esito è quello dei totali sotto.
- **non verificabile qui**: richiede qualcosa che non c'è in locale (con il motivo).
- **revisione**: requisito di documentazione, verificato leggendo i file indicati (non c'è un test automatico).

I nomi sono quelli dei test nel repository. Le categorie sono tratti `[Trait("Category", ...)]`: `Consumers`, `Metrics`, `Profile`, `Api`, `Recompute`, `Host`, `Schema` in `Metrica.Analytics.Tests`; `Zones`, `Load`, `Records`, `Fitness`, `Summaries`, `Estimates` in `Metrica.Analytics.Formulas.Tests`; `Analytics` per gli scenari con i cinque servizi veri in `tests/Metrica.IntegrationTests/Scenarios/Analytics*.cs` (più `SchemaIsolationTests.cs`). Alcuni test hanno «Ac0NN» nel nome: sono quelli che dichiarano di provare quel criterio.

## Esiti della verifica finale (T20, 2026-12-11, branch `feature/analytics`)

Eseguiti uno alla volta, dalla radice, con `Sync__Enabled=false` per i test di integrazione e Docker Desktop acceso (Testcontainers):

| Comando | Esito |
|---|---|
| `dotnet build Metrica.slnx -warnaserror` | 0 avvisi, 0 errori |
| `dotnet test Metrica.slnx --no-build` | **3882 test, 0 falliti, 0 saltati**: Formulas.Tests 164, Contracts.Tests 87, TestInfrastructure.Tests 46, ServiceDefaults.Tests 250, Gateway.Tests 505, Messaging.Tests 141, Activities.Tests 579, Ingestion.Tests 790, IntegrationTests 103, Identity.Tests 625, Analytics.Tests 592 |
| `pnpm -C src/web install --frozen-lockfile` | lockfile aggiornato, nessun cambiamento |
| `pnpm -C src/web lint` | nessun errore né avviso |
| `pnpm -C src/web typecheck` (`tsc -b`) | nessun errore |
| `pnpm -C src/web test` (Vitest) | 45 file, **1079 test passati**, 0 falliti |
| `pnpm -C src/web build` | riuscita, senza avvisi sulla dimensione dei chunk (`index-*.js` 163 kB, `vendor-*.js` 395 kB, `analytics-*.js` 93 kB) |
| `pnpm -C src/web test:e2e` (Playwright, 375 e 1280 px) | **186 passati, 16 saltati** (i saltati comprendono `real-stack.spec.ts`, che richiede `E2E_REAL=1` e lo stack avviato), 0 falliti |
| `pnpm -C src/web gen:api` con i cinque servizi avviati da `scripts/dev.ps1 -NoWeb` | i quattro generatori riusciti; `activities.d.ts`, `identity.d.ts`, `ingestion.d.ts` identici ai committati; `analytics.d.ts` diverso solo nella riga `explanation` (correzione dello schema: `{ [key: string]: number \| string }` al posto di `Record<string, never>`); nessuna differenza di fine riga |
| `dotnet test ... --filter ApiOpenApiTests` (Analytics.Tests) prima della corsa completa | 4 passati, compreso il nuovo `ProposalExplanation_IsAnObjectWhoseValuesAreNumbersOrStrings` |

I totali .NET sono quelli stampati da `dotnet test` per ciascun progetto nella corsa completa; non sono i totali di `context.md`.

## Requisiti

| REQ | Verifica eseguita | Esito |
|---|---|---|
| REQ-001 eventi `ActivityStored`/`ActivityUpdated`/`ActivityRemoved` con outbox e id deterministico | `Metrica.Activities.Tests` `ActivityEventsTests` (`NewImport_PublishesOneActivityStored_WithEveryFieldOfTheSnapshot_StreamIncluded`, `NewerVersion_PublishesActivityUpdated_WithTheDataJustWritten`, `EventAndChange_AreCommittedTogether_InTheTransactionOfTheHandler`, `EnvelopeIds_AreDeterministic_AndDifferentFromTheOnesOfIngestion`, `Import_RolledBack_PublishesNothing_AndLeavesNoClock`); `Metrica.Contracts.Tests` `ActivityEventsTests` (`EnvelopeIds_AreDeterministic_AndSensitiveToEveryArgument`, `EnvelopeIds_AreVersion8Variant1Guids`); `Metrica.Messaging.Tests` `OutboxAddIfAbsentTests` | verde (run T20) |
| REQ-002 snapshot completo, unità SI, istanti UTC, limiti di dimensione | `Contracts.Tests` `ActivityEventsTests` (`Snapshot_RoundTrip_KeepsEveryField`, `Snapshot_WithoutOptionalValues_WritesExplicitNulls`, `WorstCase_100000PointsAllColumns_StaysUnderEightMegabytes`); `ActivityEventsTests` di `Activities.Tests` (`OccurredAt_IsTheClockOfActivitiesTruncatedToTheMicrosecond_NeverTheInstantOfIngestion`, `ClockGoingBackwards_StillGivesStrictlyIncreasingInstants_PerUserAndSource`); `Analytics.Tests` `ActivityEventValidationTests` | verde (run T20) |
| REQ-003 cancellazione e purga producono `ActivityRemoved`; dopo la revoca non si contano più | `ActivityEventsTests` (`Delete_PublishesActivityRemoved_AfterTheStored_EvenIfTheIngestionInstantIsEarlier_AndTheClockWentBack`, `Purge_PublishesOneActivityRemovedPerDeletedActivity_AndLeavesTheOthersAlone`, `PurgeAndDelete_RolledBack_LeaveTheActivitiesAndPublishNoRemoval`); scenario `AnalyticsFlowTests.Ac004_UnlinkingStrava_RemovesTheActivitiesMetricsAndRecordsFromAnalytics_KeepsTheFile` | verde (run T20) |
| REQ-004 ripubblicazione dello storico, idempotente e ripetibile | `Activities.Tests` `RepublishTests` (`EveryExistingActivity_IsPublishedExactlyOnce_PerRound_WithTheRepublishedId`, `ANewRound_RepublishesEverythingWithDifferentIds`, `Restart_ResumesFromTheCursor_WithoutRepublishingWhatIsDone`, `ConcurrentWithNormalEvents_NoEventIsLost_AndTheInstantsAreStrictlyOrdered`, `Host_ByDefault_DoesNotStartTheRepublication`); scenario `AnalyticsFlowTests.Ac005_RepublishingTheHistory_FillsAnalyticsWithThePreexistingActivities_AndIsIdempotent` | verde (run T20) |
| REQ-005 consumatori durevoli, inbox, DLQ, idempotenti e commutativi | `Analytics.Tests` `ActivityEventOrderingTests` (permutazioni), `ActivityEventHandlersTests`, `ActivityConsumersTests`, `ActivityEventValidationTests`; `Messaging.Tests` `ConsumerSettingsTests`; scenario `AnalyticsFlowTests.Ac002_StaleDuplicatedAndLateEvents_AreIgnored_AndDeleteWinsOverEverythingOlder` | verde (run T20) |
| REQ-006 profilo con storico, valore in vigore a una data | `Analytics.Tests` `ProfileApiTests.Ac006_AValueFromJanuaryAndADifferentOneFromJuly_AreReadByDate_AndZonesFollowThem`; `ActivityMetricsTests.Ac006_HeartRateZones_UseTheMaximumInForceAtTheActivityDate` | verde (run T20) |
| REQ-007 inserimento, correzione, cancellazione con validazione | `ProfileValidationTests` (`Ac007_InvalidValue_IsRejectedWithAFieldCode_AndTheProfileDoesNotChange`, `Ac007_MissingFields_AreReportedOnePerField`, `Ac007_RestingHeartRateAtOrAboveTheMaximum_IsRejected_InEitherOrder`, `Ac007_DeletingAMaximumThatWouldLeaveRestAboveIt_IsAConflict_AndTheValueStays`, `Ac007_UnknownProperties_AreRejected_SoATypoNeverSilentlyDropsData`), `ProfileValueLimitTests`, `RecomputeRequestTests`; web `ProfileSection.test.tsx`, `data/rules.test.ts` | verde (run T20) |
| REQ-008 proposte di soglia da confermare o rifiutare | `ProposalApiTests` (`Ac008_AGoodTwentyMinuteEffort_IsProposedWithExplanationAndConfidence_AndTheThresholdDoesNotChange`, `Ac008_Confirm_CreatesTheValueFromTodayUtc_AndTheRecomputeJob_InOneStep`, `Ac008_Reject_MarksTheProposal_AndTheSameDataAreNotProposedAgain`, `Ac008_ConfirmingAgain_IsAConflictWithoutData_AndCreatesNothingMore`); `ThresholdProposalFlowTests`; `Formulas.Tests` `ThresholdProposalsTests` | verde (run T20) |
| REQ-009 dati del profilo non in log, tracce, errori, eventi | `AnalyticsPrivacyTests` (integrazione, `Category=Analytics`: `Ac022_LogsAndSpans_OfAnalyticsActivitiesAndGateway_CarryNoProfileValueNoStreamValueNoPersonIdentifier`, `Regression_AnalyticsPublishesNothing_AndTheActivityEventsCarryNoProfileData`); `Analytics.Tests` `ReadPrivacyTests`, `UnhandledErrorTests`; web `features/analytics/privacy.test.tsx` | verde (run T20) |
| REQ-010 tempo nelle zone, zone da soglie in vigore, limiti sostituibili | `Formulas.Tests` `ZonesTests`; `ActivityMetricsTests`, `ActivityMetricsApiTests.Ac001_...`; `ZoneAndLoadApiTests` (`Ac009_TheMetricUsedByTheCalculation_FollowsTheStoredLimits_InTheUnitsOfTheCalculator`, `Ac009_InvalidLimits_AreRejectedWithAFieldCode_AndNothingChanges`) | verde (run T20) |
| REQ-011 carico (TSS) per sport con ripiego da FC dichiarato | `Formulas.Tests` `LoadFormulasTests`; `ActivityMetricsApiTests.Ac010_RideWithoutPower_FallsBackToHeartRate_AndDeclaresTheMethodAndTheMissingPrimary`, `ActivityMetricsTests.Ac011_SportNotCovered_IsOmittedUnlessTheHeartRateCanStandIn` | verde (run T20) |
| REQ-012 potenza normalizzata, IF, ritmo per 100 m | `LoadFormulasTests`; `ActivityMetricsTests.Ac001_RideWithPowerAndHeartRate_StoresPowerTssNpIfZonesRecordsAndEstimates`; scenario `AnalyticsFlowTests.Ac001_AFitFile_ReachesAnalytics_WithZonesTssNpIfAndLoad_ThroughTheGateway` (IF 1,0 per un'ora all'FTP) | verde (run T20) |
| REQ-013 dati mancanti omessi con motivo, dati anomali con regole | `ActivityMetricsTests` (`Ac011_*`, `Ac012_PowerSpikes_AreExcludedAndReported`, `Ac012_APauseAndAnAltitudeJump_AreReportedWithoutDistortingTheResult`); `ActivityMetricsApiTests` (`Ac011_*`, `Ac012_PowerSpikes_AreReportedAsAnomalyCodesWithCountsOnly`) | verde (run T20) |
| REQ-014 record personali per corsa, bici, nuoto | `Formulas.Tests` `RecordsTests`; `Analytics.Tests` `RecordsApiTests.Ac013_TheBestOfSeveralActivities_ComesWithItsSourceAndUnit_AndMissingWindowsAreListedWithAReason` | verde (run T20) |
| REQ-015 carico giornaliero, CTL, ATL, TSB | `Formulas.Tests` `FitnessTests`; `LoadApiTests.Ac014_SixtyDaysWithEmptyDays_MatchTheHandCalculatedCurve_WithDefaultThenCustomConstants`; scenario `Ac003` (carico dei giorni seguenti) | verde (run T20) |
| REQ-016 riepiloghi settimanali e mensili | `Formulas.Tests` `SummariesTests`; `SummariesAndCompareApiTests` (`Ac015_WeeklySummaries_AreMondayToSundayUtc_WithTotalsAndPerSport`, `Ac015_MonthlySummaries_AreCalendarMonthsUtc`) | verde (run T20) |
| REQ-017 confronto tra periodi | `SummariesAndCompareApiTests` (`Ac016_Compare_GivesTheTwoValues_TheAbsoluteDifference_AndThePercentageRelativeToA_AlsoPerSport`, `Ac016_WhenTheBaseIsZero_ThePercentageIsAbsent_NeverInfiniteOrNaN`); web `compare/CompareSection.test.tsx` | verde (run T20) |
| REQ-018 VO2max, FTP, TDEE con metodi documentati | `Formulas.Tests` `EstimatesTests`; `EstimatesApiTests.Ac017_FullProfileAndEnoughData_EveryEstimateHasValueMethodDataConfidenceLimitsAndTheIndicativeFlag`; documentazione: ADR 0011 e `FORMULAS.md` | verde (run T20) per il calcolo; i **metodi** sono letteratura, non validati su dati reali (vedi *Limiti*) |
| REQ-019 versione dell'algoritmo, formule pure con dati di riferimento | `Formulas.Tests` `FormulasPurityTests` (nessun riferimento a progetti o pacchetti), `Analytics.Tests` `AlgorithmGoldenTests` (fallisce se una formula cambia senza incrementare la versione); i test delle formule con valori calcolati a mano | verde (run T20) |
| REQ-020 aggiornamento e cancellazione ricalcolano metriche e carico | `ActivityMetricsConsumerTests.Ac003_UpdateThenRemoval_LeaveTheMetricsAndTheCurveOfAFromScratchCalculation`; scenario `AnalyticsFlowTests.Ac003_UpdatingAndDeletingAnActivity_ChangesTheLoadOfThatDayAndOfTheFollowingOnes` | verde (run T20) |
| REQ-021 ricalcolo in background, idempotente, interrompibile, con stato | `RecomputeJobsTests.Ac018_AnInterruptedRun_KeepsItsCursorAndCount_ResumesFromThere_ComputesEachActivityOnce_AndEqualsAFromScratchRun`, `RecomputeHostedTests.Ac018_...`, `RecomputeRequestTests`, `RecomputeResilienceTests`; scenario `AnalyticsApiSecurityTests.Ac018_Ac020_ChangingTheFtp_StartsTheRecompute_StatusGoesFromRecomputingToIdle_AndTheResultsChange`; web `AnalisiPage.test.tsx` e `analytics.spec.ts` (avviso «dati in aggiornamento») | verde (run T20) |
| REQ-022 aumento della versione riesegue tutto | `RecomputeJobsTests.Ac019_AVersionIncrease_RecomputesEveryResultToTheNewVersion_WithNothingLostOrDuplicated_AndNoDuplicateJobs` | verde (run T20) |
| REQ-023 API HTTP per profilo, zone, metriche, carico, riepiloghi, record, stime, confronto, solo dati dell'utente del token | `ProfileApiTests`, `ZoneAndLoadApiTests`, `ActivityMetricsApiTests`, `LoadApiTests`, `SummariesAndCompareApiTests`, `RecordsApiTests`, `EstimatesApiTests`, `ReadValidationTests` (`Ac020_TwoUsersWithDifferentData_EachReadsOnlyTheirOwn_OnEveryList`), `ApiSecurityTests` (`Ac020_AnotherUsersIds_Give404IdenticalToAnUnknownId_AndChangeNothing`), `ApiOpenApiTests` (documento OpenAPI, 4 test); `ReadEdgeCaseTests`, `ReadPerformanceTests` | verde (run T20) |
| REQ-024 audience `metrica-analytics`, via gateway con sessione e CSRF, altre audience rifiutate | `Contracts.Tests` `ActivityEventsTests.ApiAudiences_Analytics_IsDistinct`; `Identity.Tests` `OidcFlowTests.TheAnalyticsScope_BecomesOnlyTheAnalyticsAudience`; `Gateway.Tests` `RoutingTests.AnalyticsPaths_AreRewrittenWithoutThePrefix_AndTheQueryIsUntouched` (e le suite di sessione e CSRF già esistenti); scenario `AnalyticsApiSecurityTests.Ac020_OtherUsersOtherAudiencesAndMissingTokens_GetNoDataAndNoDetails` | verde (run T20) |
| REQ-025 schema e ruolo isolati, migrazioni approvate | `IntegrationTests` `SchemaIsolationTests` (`Ac021_AnalyticsRoleIsIsolated_InBothDirections`, `Ac016_AppliedMigrationsAreExactlyTheApprovedOnes_OfAllFourServices_NoOtherMigrationExists`, `Ac016_NoRoleReadsOrWritesTheSchemaOfAnotherService_...`); `Analytics.Tests` `SchemaTests` | verde (run T20) |
| REQ-026 log, tracce, errori senza dati del profilo, valori o identificativi | `AnalyticsPrivacyTests` (`Ac022_ADatabaseErrorThatCarriesTheValuesInItsMessage_DoesNotReachTheLogsOrTheSpans`, `Ac022_ADatabaseErrorInActivities_DoesNotLeakTheRowOrThePersonIdentifier`); `Analytics.Tests` `ReadPrivacyTests`, `UnhandledErrorTests`, `ConfigurationFileTests` | verde (run T20); residuo dichiarato negli altri servizi (vedi *Limiti*) |
| REQ-027 pagina Analisi con profilo, curva, riepiloghi, record, stime, confronto, spiegazioni | Vitest: `AnalisiPage.test.tsx`, `ProfileSection.test.tsx`, `FitnessSection.test.tsx`, `SummariesSection.test.tsx`, `RecordsSection.test.tsx`, `EstimatesSection.test.tsx`, `CompareSection.test.tsx`, `ZonesAndLoad.test.tsx`, `display/Explanation.test.tsx`; Playwright `analytics.spec.ts`, `analytics-readings.spec.ts` | verde (run T20), con API intercettata |
| REQ-028 dettaglio attività con zone e carico o dati mancanti e ricalcolo | Vitest `activity/ActivityMetricsSection.test.tsx`, `ActivityDetailPage.test.tsx`; Playwright `analytics-activity.spec.ts` | verde (run T20), con API intercettata |
| REQ-029 stati, lingue, tastiera, nessuno scorrimento orizzontale a 375 e 1280 px | Playwright `analytics*.spec.ts` (verifica dello scorrimento orizzontale, navigazione da tastiera, italiano e inglese), Vitest `AnalisiPage.test.tsx`, `privacy.test.tsx` (nessun testo del server) | verde (run T20); nessun audit di accessibilità con strumenti dedicati |
| REQ-030 suite di test a ogni livello, suite esistenti verdi | Esiti della tabella iniziale | verde (run T20) |
| REQ-031 ADR e documentazione aggiornati | `ARCHITECTURE/adr/0011-analisi-e-metriche.md`; `ARCHITECTURE/` 00, 01, 02, 03, 04, 05, 06, 08 e `README.md`; README di `analytics`, `activities`, `identity`, `gateway`, `contracts`, `Messaging`, `web`; `docs/getting-started.md`; `README.md` radice | revisione (verificati a mano i percorsi, le chiavi di configurazione e i comandi citati) |

## Criteri di accettazione

| AC | Verifica eseguita | Esito |
|---|---|---|
| AC-001 nuova attività raggiunge `analytics` | `AnalyticsFlowTests.Ac001_AFitFile_ReachesAnalytics_WithZonesTssNpIfAndLoad_ThroughTheGateway` e `Ac001_StravaActivities_ReachAnalytics_ThroughIngestionAndActivities` (servizi veri, Strava finto); `ActivityMetricsTests.Ac001_*` | verde (run T20) |
| AC-002 eventi duplicati, in ritardo o fuori ordine | `AnalyticsFlowTests.Ac002_*`; `ActivityMetricsConsumerTests` (`Ac002_TheSameEventTwice_...`, `Ac002_AnOlderUpdate_AndASaveAfterARemoval_...`); `ActivityEventOrderingTests` | verde (run T20) |
| AC-003 aggiornamento e cancellazione ricalcolano il carico | `AnalyticsFlowTests.Ac003_*`; `ActivityMetricsConsumerTests.Ac003_*` | verde (run T20) |
| AC-004 revoca di una fonte | `AnalyticsFlowTests.Ac004_UnlinkingStrava_RemovesTheActivitiesMetricsAndRecordsFromAnalytics_KeepsTheFile` | verde (run T20) |
| AC-005 storico delle attività già presenti | `AnalyticsFlowTests.Ac005_RepublishingTheHistory_FillsAnalyticsWithThePreexistingActivities_AndIsIdempotent`; `RepublishTests` | verde (run T20) |
| AC-006 profilo con storico | `ProfileApiTests.Ac006_*`; `ActivityMetricsTests.Ac006_*` | verde (run T20) |
| AC-007 validazione del profilo | `ProfileValidationTests` (`Ac007_*`), `ProfileValueLimitTests` | verde (run T20) |
| AC-008 stime proposte e confermate | `ProposalApiTests` (`Ac008_*`), `ThresholdProposalFlowTests.Ac008_AGoodTwentyMinuteEffort_ProducesAPendingFtpProposal_WithCodesOnly` | verde (run T20) |
| AC-009 zone configurabili | `ZoneAndLoadApiTests` (`Ac009_*`), `RecomputeRequestTests.Ac009_*`, `RecomputeJobsTests.Ac009_ChangingTheZoneLimits_RecomputesAllTheHistoryOfTheRightSportsAndFinishes` | verde (run T20) |
| AC-010 carico per sport e metodo dichiarato | `ActivityMetricsApiTests.Ac010_*`; `LoadFormulasTests` | verde (run T20) |
| AC-011 dati mancanti omessi con motivo | `ActivityMetricsTests` e `ActivityMetricsApiTests` (`Ac011_*`, quattro casi: senza stream, senza soglie, senza potenza, sport non coperto) | verde (run T20) |
| AC-012 dati anomali | `ActivityMetricsTests` e `ActivityMetricsApiTests` (`Ac012_*`) | verde (run T20) |
| AC-013 record personali | `RecordsApiTests.Ac013_*`; `RecordsTests` (Formulas) | verde (run T20) |
| AC-014 CTL/ATL/TSB | `LoadApiTests.Ac014_SixtyDaysWithEmptyDays_MatchTheHandCalculatedCurve_WithDefaultThenCustomConstants`; `FitnessTests` | verde (run T20) |
| AC-015 riepiloghi | `SummariesAndCompareApiTests` (`Ac015_*`); `SummariesTests` | verde (run T20) |
| AC-016 confronto tra periodi | `SummariesAndCompareApiTests` (`Ac016_*`) | verde (run T20) |
| AC-017 VO2max, FTP, TDEE | `EstimatesApiTests.Ac017_*`; `EstimatesTests` | verde (run T20) |
| AC-018 ricalcolo allo spostarsi di una soglia | `RecomputeJobsTests.Ac018_*`, `RecomputeHostedTests.Ac018_*`; scenario `AnalyticsApiSecurityTests.Ac018_Ac020_ChangingTheFtp_...` | verde (run T20) |
| AC-019 versione dell'algoritmo | `RecomputeJobsTests.Ac019_*`; `AlgorithmGoldenTests` | verde (run T20) |
| AC-020 API e isolamento | `ApiSecurityTests` (`Ac020_*`), `ReadValidationTests.Ac020_*`, scenario `AnalyticsApiSecurityTests.Ac020_OtherUsersOtherAudiencesAndMissingTokens_GetNoDataAndNoDetails` | verde (run T20) |
| AC-021 ruoli del database e migrazioni | `SchemaIsolationTests.Ac021_AnalyticsRoleIsIsolated_InBothDirections`, `Ac016_AppliedMigrationsAreExactlyTheApprovedOnes_...`; `Analytics.Tests` `SchemaTests` | verde (run T20) |
| AC-022 privacy dei log | `AnalyticsPrivacyTests` (`Ac022_*`, tre scenari con i servizi veri), `ReadPrivacyTests`; web `privacy.test.tsx` | verde (run T20) |
| AC-023 pagina Analisi | Vitest delle sezioni (elenco in REQ-027); Playwright `analytics.spec.ts` e `analytics-readings.spec.ts` a 375 e 1280 px | verde (run T20), con API intercettata |
| AC-024 dettaglio attività | Vitest `ActivityMetricsSection.test.tsx`; Playwright `analytics-activity.spec.ts` | verde (run T20), con API intercettata |
| AC-025 stati, lingue e responsive | Playwright `analytics*.spec.ts` (italiano e inglese, scorrimento orizzontale, tastiera); Vitest `AnalisiPage.test.tsx` | verde (run T20), con API intercettata |
| CI su GitHub Actions (`.github/workflows/ci.yml`) | Il workflow esiste (build `-warnaserror`, `dotnet test Metrica.slnx --no-build`, web: install, lint, build, test, Playwright); **non eseguito** | non verificabile qui (il branch non è pubblicato; gli stessi comandi sono stati eseguiti in locale, e `gen:api` non fa parte del workflow) |

## Limiti della copertura (cosa non è verificato)

- **Pagina Analisi contro i servizi veri nel browser:** gli e2e di Playwright intercettano `/api/*`; `real-stack.spec.ts` è stato saltato (richiede `E2E_REAL=1` e lo stack avviato) e comunque non tocca l'analisi. La catena servizi veri (file e Strava finto, ripubblicazione, ricalcolo, privacy) è provata da `IntegrationTests` (103 test), senza browser.
- **Strava vera:** gli scenari usano il finto Strava; i dati reali, le attività lunghe e le differenze tra dispositivi non sono provati. Le formule sono verificate su valori calcolati a mano, non confrontate con altri strumenti (TrainingPeaks, Golden Cheetah, Strava) su dati reali.
- **Accessibilità:** controlli da tastiera, etichette e assenza di scorrimento orizzontale sono nei test, ma nessun audit con strumenti dedicati (axe, lettore di schermo).
- **CI su GitHub:** non eseguita (sopra).
- **Chunk principale del web (risolto):** l'avviso di `vite build` su `index-*.js` (649 kB, 193 kB compressi; 489 kB prima di Analisi, commit `bcdb05b`) è eliminato caricando in `lazy` la pagina Analisi e la sezione «Zone e carico» del dettaglio attività (chunk `analytics-*.js`, 93 kB) e separando le librerie condivise in un chunk `vendor` (395 kB, Recharts esclusa). Dimensioni attuali: `index-*.js` 163 kB, nessun chunk oltre i 500 kB, limite non alzato. Resta noto che il codice iniziale (index più vendor, circa 558 kB) include le traduzioni di Analisi; vedi `ARCHITECTURE/04-frontend.md`, *Prestazioni*.
- **Limiti dichiarati del prodotto** (ADR 0011): nessun fuso orario per atleta (giorno UTC), nessun `UserDeleted` né cancellazione dell'account, nessuna retention dell'outbox di `activities` e dell'inbox di `analytics`, stream copiato in due servizi, distanza ricostruita, duplicati tra fonti contati due volte, record che non attraversano pause o dropout, nessun indice su `activity_metrics.algorithm_version`, `best_efforts` senza colonna di versione, lavori di profilo non ristretti per sport, un worker di ricalcolo per istanza senza equità tra utenti, filtro dei log di EF Core solo in `analytics` (residuo negli altri servizi), `EventConsumer` senza la causa radice, tetto di 1000 valori per tipo di profilo, ripubblicazione con lo snapshot corrente, fonte oltre 32 caratteri in DLQ, `MaxBatchBytes` almeno quanto la più grande attività, 404 al posto di 405, limiti di 1830 giorni e di 27 giorni di lead-in. Il ritmo corretto per pendenza e lo SWOLF non sono realizzati.
- **Flake noti:** nessun fallimento in questa corsa; i test di temporizzazione sotto carico (`ReadPerformanceTests`, `MetricsPerformanceTests`) dipendono dalla macchina.
