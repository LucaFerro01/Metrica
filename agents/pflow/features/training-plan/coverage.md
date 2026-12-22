---
schema_version: 1
kind: coverage
feature: training-plan
updated_at: 2026-12-22
---

# Copertura: programmazione degli allenamenti

Ogni `REQ-*` e `AC-*` di `requirements.md` con l'implementazione e i test che lo coprono. I nomi sono quelli presenti nel repository (classi di test, non rieseguite per questa tabella). **Come leggere gli esiti:**

- **coperto**: implementato e verificato dai test indicati (per le pagine web, i test e2e usano API simulate con `page.route`: nessun servizio reale; il contratto web↔API è protetto solo dai tipi generati in `training-plan.d.ts` e dal fake `fakeTrainingPlanApi`; la prova con browser, gateway e servizio reali spetta all'utente) (esito verde registrato in `context.md` alla chiusura del task).
- **parziale**: implementato, ma con una parte non provata o con un limite dichiarato in *Non provato / non fatto*.
- **non fatto**: non realizzato o non provato nel modo richiesto.

Percorsi abbreviati: **Core** = `src/services/training-plan/src/Metrica.TrainingPlan.Core`; **host** = `src/services/training-plan/src/Metrica.TrainingPlan`; **test host** = `src/services/training-plan/tests/Metrica.TrainingPlan.Tests` (richiede Docker); **test Core** = `.../Metrica.TrainingPlan.Core.Tests`; **IT** = `tests/Metrica.IntegrationTests` (`Category=TrainingPlan`); **web** = `src/web/src/features/training-plan`; **e2e** = `src/web/tests/e2e`.

Ultimi totali registrati in `context.md` (non rieseguiti): test host 870/870, test Core 506/506, Vitest 1624/1624, Playwright 269 passati sulla build di produzione (tre esecuzioni consecutive del 2026-12-21, rilevate in sessione e riportate in `context.md` con T26), IntegrationTests 106/106.

## Requisiti

| REQ | Implementazione | Test | Esito |
|---|---|---|---|
| REQ-001 CRUD template | Core `WorkoutModel.cs`, `WorkoutValidator.cs`; host `TemplateEndpoints.cs`, `TemplateService.cs` | test host `TemplateEndpointsTests`, `TemplateReadTests`; test Core `WorkoutDocumentJsonTests`; web `LibraryPage.test.tsx` | coperto |
| REQ-002 step, durate, blocchi ripetuti (2-99 ripetizioni, 2 livelli di annidamento) | Core `WorkoutModel.cs`, `WorkoutLimits.cs`, `WorkoutValidator.cs` | test Core `StepValidationTests`, `UnitCompatibilityTests`; test host `TemplateValidationTests` | coperto (durata `open` aggiunta dopo la revisione di T17: vedi sotto) |
| REQ-003 target relativo e assoluto | Core `WorkoutModel.cs`, `StepResolver.cs` | test Core `TargetResolutionTests`, `StepValidationTests` | coperto |
| REQ-004 precedenza e fallback del target | Core `StepResolver.cs`; host `TemplateResolution.cs` | test Core `TargetResolutionTests` (Ac002, Ac003); test host `TemplateReadTests` (Ac002, Ac003) | coperto |
| REQ-005 nuoto (passo per 100 m) | Core `StepResolver.cs`, `UnitConversions.cs` | test Core `TargetResolutionTests`, `UnitCompatibilityTests` | coperto |
| REQ-006 multisport e transizioni | Core `WorkoutModel.cs`, `WorkoutValidator.cs` | test Core `MultisportTemplateTests`; test host `TemplateValidationTests` (Ac005), `CalendarReadTests` (`Ac005_APlannedTriathlon_...`) | coperto |
| REQ-007 durata, distanza e TSS pianificati, stesso metodo di `analytics` | Core `PlannedTotals.cs`; `Metrica.Analytics.Formulas` (carico pianificato) | test Core `PlannedTotalsTests` (Ac001, Ac002, Ac003, Ac005); `Metrica.Analytics.Formulas.Tests` `PlannedLoadTests` (`PlannedPower_MatchesPowerLoadOnConstantSeries`, `PlannedRun_...`, `PlannedSwim_...`, `PlannedHeartRate_MatchesHeartRateLoadOnConstantSeries`) | coperto |
| REQ-008 errori per campo, codici leggibili | Core `WorkoutValidator.cs`, `TextRules.cs`; host `ApiProblems.cs`, `TemplateRequestParser.cs` | test Core `StepValidationTests`, `TextRulesTests`; test host `TemplateValidationTests` (Ac004) | coperto |
| REQ-009 pianificazione come snapshot | host `CalendarService.cs`, `CalendarPlanning.cs`, `CalendarEndpoints.cs` | test host `CalendarEndpointsTests` (`Ac006_TheEntryIsASnapshot_...`) | coperto |
| REQ-010 modifica, sposta, copia, cancella | host `CalendarEndpoints.cs`, `CalendarService.cs`; web `calendar/EditEntryForm.tsx` | test host `CalendarEndpointsTests`; Vitest `CalendarPage.test.tsx` (blocco «Modifica degli step di una voce (REQ-010)»); e2e `calendar.spec.ts` | coperto (la modifica degli step dalla UI è stata aggiunta in T25) |
| REQ-011 lettura per intervallo, stati, esito | host `CalendarRangeQuery.cs`, `CalendarService.cs` | test host `CalendarReadTests` (`Ac007_...`, 366 giorni, stati, una sola query SQL per un mese di 100 voci) | coperto |
| REQ-012 riferimento a piano e fase | host `CalendarPlanning.cs`, `TrainingPlanEntities.cs` (FK `plan_id`, SET NULL) | test host `CalendarPlanLinkTests`, `PlanApplyTests` | coperto |
| REQ-013 CRUD piani gerarchici | Core `PlanModel.cs`, `PlanDocumentJson.cs`, `PlanValidator.cs`; host `PlanEndpoints.cs`, `PlanService.cs` | test Core `PlanStructureTests`; test host `PlanEndpointsTests`; web `PlansPage.test.tsx`, `PlanEditor.test.tsx` | coperto |
| REQ-014 fasi dal catalogo | Core `PhaseDefaults.cs` | test Core `PlanStructureTests`, `DraftGeneratorTests` | coperto |
| REQ-015 carico obiettivo e settimane di scarico | Core `PlanModel.cs`, `PlanValidator.cs` | test Core `PlanStructureTests` | coperto |
| REQ-016 taper (default 50% su 14 giorni, limiti) | Core `TaperDefaults.cs`, `PlanValidator.cs` | test Core `PlanStructureTests`, `PlanWarningsTests`, `DraftGeneratorTests` | coperto (default dichiarati come convenzione, vedi `decisions.md`) |
| REQ-017 coerenza del piano, errori bloccanti | Core `PlanValidator.cs` | test Core `PlanStructureTests` (Ac008, Ac009); test host `PlanEndpointsTests` | coperto |
| REQ-018 avvisi non bloccanti con nota di convenzione | Core `PlanWarnings.cs` | test Core `PlanWarningsTests` (`Ac010_TwentyFivePercentIncrease_AndSixWeeksWithoutRecovery_WarnWithConventionNote`) | coperto |
| REQ-019 voci nei microcicli, applicazione a una data | Core `PlanExpansion.cs`; host `PlanService.cs` | test Core `PlanExpansionTests`; test host `PlanApplyTests` (AC-012) | coperto |
| REQ-020 bozza generata non salvata | Core `DraftGenerator.cs`; host `PlanService.cs` | test Core `DraftGeneratorTests`; test host `PlanDraftTests` (AC-011) | coperto |
| REQ-021 confronto settimanale pianificato/svolto | Core `WeeklyComparison.cs`; host `PlanComparisonService.cs`, `AnalyticsClient.cs` | test Core `WeeklyComparisonTests`; test host `PlanComparisonTests`; web `ComparisonPanel.test.tsx` | coperto |
| REQ-022 consumo idempotente e commutativo degli eventi | host `ActivityConsumers.cs`, `ActivityEventHandlers.cs`, `ActivityEventValidation.cs` | test host `ActivityConsumersTests`, `ActivityEventOrderingTests` (`EveryArrivalOrder_ProducesTheSameFactsAndMatches_AsTheCorrectOrder`, `DuplicatedAndInterleavedDeliveries_...`); IT `Ac013_AFitFile_ReachesTrainingPlanThroughActivitiesAndNats_...` | coperto |
| REQ-023 candidati e scelta, tolleranze | Core `Matcher.cs`, `MatchingRules.cs`; host `MatchingService.cs` | test Core `MatchingTests` (Ac013-Ac016, `Rules_AreInOnePlace`); test host `MatchingTests` (`Ac013_...`, `Ac014_TwoCandidates_...`), `MatchingClosureTests`, `MatchingRaceTests` | coperto |
| REQ-024 al più un abbinamento per lato | `TrainingPlanEntities.cs`, migrazione `InitialTrainingPlanSchema` (indici unici parziali `ux_matches_activity_active`, `ux_matches_entry_active`) | test host `MatchLifecycleTests`, `MatchingRaceTests`, `ModelTests`, `SchemaTests` | coperto |
| REQ-025 stati automatico/manuale/sciolto e correzione | Core `MatchTransitions.cs`; host `MatchApiService.cs`, `MatchEndpoints.cs`, `MatchRequestParser.cs` | test Core `MatchingTests`; test host `ManualMatchTests` (`Ac015_ReplacingAnAutomaticMatch_...`, `Put_OfAnActivityMatchedToAnotherEntry_MovesIt_..._Ac027`), `MatchLifecycleTests` | coperto |
| REQ-026 rimozione e aggiornamento dell'attività (DEC-024) | host `ActivityEventHandlers.cs`, `MatchingService.cs` | test host `MatchLifecycleTests` (Ac016), `ActivityEventOrderingTests` | coperto |
| REQ-027 multisport «non abbinabile» | Core `Matcher.cs`; host `CalendarService.cs` | test Core `MatchingTests`; test host `CalendarReadTests`, `MatchExplanationTests` | coperto |
| REQ-028 aderenza di volume e di carico | host `AdherenceCalculator.cs`, `AnalyticsClient.cs` | test host `AdherenceTests` (`Ac018_AnAthleteWithoutThresholds_GetsOnlyTheVolume_...`), `AnalyticsClientMappingTests`, `AnalyticsClientDegradationTests`; analytics `ActivityLoadBatchTests` | coperto |
| REQ-029 tracciato dell'abbinamento e correzione dal dettaglio | host `MatchApiService.cs`, `MatchResponses.cs`; web `data/matchRules.ts` | test host `MatchExplanationTests`; Vitest `ActivityMatch.test.tsx` | coperto |
| REQ-030 FIT per singolo sport | host `FitWorkoutWriter.cs`, `FitExport.cs`, `FitExportEndpoints.cs`, `FitDownload.cs` | test host `FitWorkoutWriterTests`, `FitExportEndpointTests`, `FitDownloadTests` | **parziale**: mai caricato su un dispositivo reale |
| REQ-031 multisport: un FIT per segmento | host `FitExportEndpoints.cs` (parametro `segment`) | test host `FitExportEndpointTests` (Ac020) | **parziale**: come REQ-030 |
| REQ-032 ICS con UID stabile | Core `IcsWriter.cs`, `IcsEvent.cs`; host `IcsExportEndpoints.cs` | test Core `IcsWriterTests`; test host `IcsExportEndpointTests` (`Ac021_AWeekWithSeveralWorkouts_...`) | coperto |
| REQ-033 pagina Libreria | web `library/*`, route `/libreria` | Vitest `LibraryPage.test.tsx`, `StepEditor.test.tsx`; e2e `library.spec.ts` | coperto |
| REQ-034 pagina Calendario | web `calendar/*`, route `/calendario` | Vitest `CalendarPage.test.tsx` (anche «totali per giorno nella tabella equivalente (REQ-034)»); e2e `calendar.spec.ts` | parziale: vista e ancora del calendario non sono nell'URL |
| REQ-035 pagina Piani | web `plans/*`, route `/piani` | Vitest `PlansPage.test.tsx`, `PlanEditor.test.tsx`, `ComparisonPanel.test.tsx`; e2e `plans.spec.ts` | coperto |
| REQ-036 Dashboard | host `DashboardEndpoints.cs`, `DashboardService.cs`; web `dashboard/*`, route `/dashboard` | test host `DashboardTests`; Vitest `DashboardPage.test.tsx`; e2e `dashboard.spec.ts` | coperto (orizzonte `upcoming` di 90 giorni: scelta documentata, DEC-021) |
| REQ-037 dettaglio attività | host `MatchEndpoints.cs` (`/activities/{id}/match`); web sezione «Allenamento abbinato» | Vitest `ActivityMatch.test.tsx`; e2e `dashboard.spec.ts` (AC-027) | coperto |
| REQ-038 accessibilità, stati, i18n, responsive | web (tabelle alternative, tastiera, it/en) | Vitest per pagina, `i18nKeys.test.ts`; e2e a 375 e 1280 px, `journey.spec.ts` | **parziale**: vedi *Non provato / non fatto* |
| REQ-039 isolamento per utente, 404 identico | host `UserScope.cs`, filtri su `user_id` in ogni query | test host `IsolationTests`, `UserIsolationTests`; IT `Ac022_AnotherUser_SeesNothingOf...` | coperto |
| REQ-040 JWT, rotta del gateway, audience | host `Program.cs`; gateway `appsettings.json`; identity (audience `metrica-training-plan`) | test host `ApiSecurityTests`; gateway `RoutingTests`, `BffTests`, `CsrfTests`, `ConfigurationFileTests`; identity `OidcFlowTests`, `OidcConfigurationTests` | coperto |
| REQ-041 nessun dato personale nei log | host `UnhandledErrorMiddleware.cs`, `GlobalProblems.cs` | test host `PrivacyTests` (`AFullSession_OfTheApiAndTheConsumers_LeavesNoDataInAnyLog`), `GlobalErrorTests`, `ConfigurationFileTests` | coperto |
| REQ-042 limiti (500, 200, 50, 104, 5000) | Core `WorkoutLimits.cs`, `PlanLimits.cs`; host `ApiProblems.cs` | test host `LimitsTests`, `TemplateEndpointsTests` (limite 500), `CalendarEndpointsTests` (limite 5000) | coperto |
| REQ-043 concorrenza ottimistica, 409 | host `ApiETag.cs` | test host `ConcurrencyTests`, `VersionTests`, `TemplateEndpointsTests` (`ConcurrentPuts_WithTheSameETag_ExactlyOneSucceeds_TheOtherIs409`) | coperto |
| REQ-044 prestazioni | host `CalendarRangeQuery.cs`, `PlanService.cs` | test host `PerformanceTests` (`AMonthWith100Entries_IsReadInUnder300Ms_AtTheP95`, `APlanOf52Weeks_IsReadInUnder300Ms_AtTheP95`) | coperto (campione di 10 misure, vedi sotto) |
| REQ-045 solo dati sintetici | tutti i test | revisione manuale dei dati di test in T18, T19, T20–T25 (nessun test automatico) e grep mirato in T27 | coperto |
| REQ-046 schema, ruolo, migrazioni approvate | `TrainingPlanDbContext.cs`, migrazione `InitialTrainingPlanSchema` | test host `SchemaTests`, `ModelTests`; IT `SchemaIsolationTests` (`Ac022_TrainingPlanRoleIsIsolated_InBothDirections`, inventario delle migrazioni) | coperto |
| REQ-047 documentazione | ADR 0012, `ARCHITECTURE/00...08`, README dei servizi, `README.md`, `docs/getting-started.md`, questo file | controllo dei link relativi a mano (T26); nessun test automatico | coperto |

## Scenari di accettazione

| AC | Implementazione | Test | Esito |
|---|---|---|---|
| AC-001 template a step con ripetizioni | Core `PlannedTotals.cs`; host `TemplateEndpoints.cs` | test Core `PlannedTotalsTests`; test host `TemplateReadTests`; test host `FitWorkoutWriterTests` | coperto |
| AC-002 precedenza del relativo | Core `StepResolver.cs` | test Core `TargetResolutionTests`, `PlannedTotalsTests`; test host `TemplateReadTests` | coperto |
| AC-003 soglia mancante | Core `StepResolver.cs` | test Core `TargetResolutionTests`, `PlannedTotalsTests`; test host `TemplateReadTests` | coperto |
| AC-004 template non valido | Core `WorkoutValidator.cs` | test host `TemplateValidationTests` (Ac004) | coperto |
| AC-005 multisport | Core `WorkoutValidator.cs`, `PlannedTotals.cs` | test Core `MultisportTemplateTests`, `PlannedTotalsTests`; test host `TemplateValidationTests` (Ac005), `CalendarReadTests` | coperto |
| AC-006 calendario come snapshot | host `CalendarService.cs` | test host `CalendarEndpointsTests` (Ac006) | coperto |
| AC-007 calendario per intervallo | host `CalendarRangeQuery.cs` | test host `CalendarReadTests` (Ac007) | coperto |
| AC-008 piano valido | Core `PlanValidator.cs` | test Core `PlanStructureTests` (Ac008) | coperto |
| AC-009 piano incoerente | Core `PlanValidator.cs` | test Core `PlanStructureTests` (Ac009) | coperto |
| AC-010 avvisi di carico | Core `PlanWarnings.cs` | test Core `PlanWarningsTests` (Ac010) | coperto |
| AC-011 bozza generata | Core `DraftGenerator.cs` | test Core `DraftGeneratorTests`; test host `PlanDraftTests` | coperto |
| AC-012 applicazione al calendario | Core `PlanExpansion.cs`; host `PlanService.cs` | test host `PlanApplyTests`; test Core `PlanExpansionTests` | coperto |
| AC-013 matching automatico | Core `Matcher.cs`; host `MatchingService.cs` | test Core `MatchingTests`; test host `MatchingTests` (Ac013); IT `Ac013_AFitFile_ReachesTrainingPlanThroughActivitiesAndNats_...` | coperto |
| AC-014 due candidati | Core `Matcher.cs` | test Core `MatchingTests`; test host `MatchingTests` (Ac014), `ActivityEventOrderingTests` (`Ac014_TwoActivitiesSameDay_...`) | coperto |
| AC-015 correzione manuale non sovrascritta | Core `MatchTransitions.cs`; host `MatchApiService.cs` | test host `ManualMatchTests` (Ac015), `MatchLifecycleTests` (Ac015); test Core `MatchingTests` | coperto |
| AC-016 cancellazione dell'attività | host `ActivityEventHandlers.cs` | test host `MatchLifecycleTests` (Ac016); test Core `MatchingTests` | coperto |
| AC-017 eventi duplicati e fuori ordine | host `ActivityConsumers.cs`, `ActivityEventHandlers.cs` | test host `ActivityEventOrderingTests`, `ActivityConsumersTests` | coperto |
| AC-018 aderenza senza soglie | host `AdherenceCalculator.cs` | test host `AdherenceTests` (Ac018) | coperto |
| AC-019 esportazione FIT | host `FitWorkoutWriter.cs`, `FitExportEndpoints.cs` | test host `FitWorkoutWriterTests` (Ac019), `FitExportEndpointTests` (Ac019); IT (stesso scenario di Ac013, esportazioni) | **parziale**: non provato su dispositivo |
| AC-020 esportazione multisport | host `FitExportEndpoints.cs` | test host `FitExportEndpointTests` (Ac020) | **parziale**: non provato su dispositivo |
| AC-021 esportazione ICS | Core `IcsWriter.cs`; host `IcsExportEndpoints.cs` | test Core `IcsWriterTests`; test host `IcsExportEndpointTests` (Ac021) | coperto |
| AC-022 isolamento tra utenti | `UserScope.cs` e ruolo `training_plan_svc` | test host `IsolationTests`, `UserIsolationTests`; IT `Ac022_AnotherUser_SeesNothingOf...`, `SchemaIsolationTests.Ac022_TrainingPlanRoleIsIsolated_InBothDirections` | coperto |
| AC-023 concorrenza e limiti | `ApiETag.cs`, limiti Core | test host `ConcurrencyTests`, `LimitsTests`, `VersionTests` | coperto |
| AC-024 privacy | `UnhandledErrorMiddleware.cs` | test host `PrivacyTests` | coperto |
| AC-025 interfaccia libreria e calendario | web `library/*`, `calendar/*` | e2e `calendar.spec.ts` («AC-025: crea un template, lo pianifica, lo sposta di giorno e lo esporta (FIT e ICS), solo da tastiera»), `library.spec.ts`; Vitest `LibraryPage.test.tsx`, `CalendarPage.test.tsx` | coperto (il FIT scaricato non è aperto su un dispositivo) |
| AC-026 interfaccia piani e Dashboard | web `plans/*`, `dashboard/*` | e2e `dashboard.spec.ts` (AC-026), `plans.spec.ts`; Vitest `DashboardPage.test.tsx` (blocco «settimana corrente (AC-026)») | coperto |
| AC-027 interfaccia nel dettaglio attività | web sezione «Allenamento abbinato» | e2e `dashboard.spec.ts` (AC-027, da tastiera); Vitest `ActivityMatch.test.tsx` (blocco «Cambia (AC-027)») | coperto |
| AC-028 prestazioni | host `CalendarRangeQuery.cs` | test host `PerformanceTests` | coperto (campione di 10 misure) |

## Non provato / non fatto

- **FIT su dispositivo reale: NON fatto.** I file FIT sono verificati solo dai test automatici (struttura, CRC, step, ripetizioni, conversioni). Nessun file è stato caricato su un orologio o un ciclocomputer: la compatibilità reale è **non verificata**.
- **Comportamento del dispositivo con ripetizioni annidate e con i limiti di testo** (15 e 49 byte indicati in `context.md`): non verificato; i valori vengono dal contesto, non da una prova su un dispositivo.
- **`target_type=open`** (durata aperta) è stato aggiunto dopo la revisione di T17, non era nel primo giro di test del writer FIT.
- **Il tetto di 250 step nel FIT** è un limite del servizio, non un limite confermato del formato o dei dispositivi.
- **Dal lavoro di T25:**
  - vista e ancora del calendario non sono nell'URL (servirebbe `validateSearch` nel router dell'app);
  - non c'è un audit separato, pagina per pagina, di tastiera, caricamento, vuoto ed errore (ci sono i controlli dentro i test di ogni pagina e `journey.spec.ts`);
  - il finto `fakeTrainingPlanApi` non simula il ricalcolo degli abbinamenti automatici dopo la modifica di una durata;
  - il percorso completo `journey.spec.ts` non ha una versione solo da tastiera e verifica i totali in modo debole (solo la presenza di `:`);
  - `i18nKeys.test.ts` non vede le chiavi costruite da costanti.
- **Latenza con `analytics` irraggiungibile**: su Windows circa 2 s per richiesta prima del timeout (`Analytics:TimeoutSeconds`, 5); non ottimizzata.
- **Limiti generali dichiarati:** giorno UTC; multisport pianificabile ma non abbinabile; avvisi e default dei piani sono convenzioni, non soglie di sicurezza; nessun ruolo allenatore; nessuna cancellazione dell'account (l'evento `UserDeleted` non esiste, quindi i dati dell'utente restano).
- **Stabilità dei test e2e**: l'instabilità vista in T25 (server di sviluppo con compilazione a freddo dei moduli lazy) è risolta eseguendo i test sulla build di produzione (tre esecuzioni verdi, 269/269, `retries: 1`). Resta non spiegata un'instabilità isolata in IntegrationTests registrata in T19 (105/106, poi 106/106 senza modifiche).
- **Eseguire i test**: questo file non rilancia nulla; i totali sopra sono quelli di `context.md`.

## Questioni chiuse

Decise dall'utente il 2026-12-22.

1. **Orizzonte `upcoming` di 90 giorni** (`DashboardService.UpcomingHorizonDays`): si tiene e si documenta (DEC-021, ADR 0012). Un allenamento oltre 90 giorni non compare tra i prossimi.
2. **Campo facoltativo `plannedUntilToday`**: non si aggiunge. A inizio settimana il rapporto di carico resta poco leggibile; la nota «non è una percentuale di aderenza» resta.
3. **Degradazione per riga** di un documento corrotto: rinviata. Lista, calendario, Dashboard ed esportazione ICS continuano a rispondere 500 `stored-document-invalid`; limite noto.
4. **File di problemi separati** (`MatchApiProblems.cs`, `FitExportProblems.cs`): restano separati da `ApiProblems.cs` (ISO-8859, non toccato).
5. **Note non bloccanti della revisione di T18**: accettate come limiti noti, senza interventi: tetto di chiusura transitiva a 16; test deboli per il limite del corpo e per la gara concorrente; manca il test 415→401 senza autenticazione; cache statica in `FallbackEndpoint`; nessun massimo su `Analytics:TimeoutSeconds` (il validatore controlla solo `> 0`); test di prestazione con soli 10 campioni.


## Note della revisione finale (T27)

- Revisione indipendente dell'intero sviluppo: nessun difetto funzionale o di sicurezza bloccante; i tre bloccanti erano di documentazione e sono corretti.
- `retries: 1` anche in locale: un test che passa al secondo tentativo risulta verde; nelle tre esecuzioni del 2026-12-21 e nell'esecuzione finale di T27 (269 passati, 19 saltati) non è stato segnalato alcun test instabile.
- IntegrationTests: l'instabilità isolata di T19 resta non spiegata; in T27 la suite è 106/106. Prima del merge conviene rilanciarla più volte.
- Non c'è un test mirato su «voce spostata a mano e piano riapplicato» (`PlanService.cs`, slot del giorno originale): REQ-019 e AC-012 sono coperti senza questo caso.
- Commenti nel codice con numeri di requisito sbagliati: `UserScope.cs` cita REQ-043 per l'isolamento (è REQ-039); `PrivacyTests.cs` cita REQ-034 per la privacy dei log (è REQ-041). Non corretti (solo commenti).
- Nessun vincolo composito tra `matches.user_id` e gli utenti di voce e fatto: l'isolamento dipende dal codice (`ForUser`), come difesa in profondità basta.