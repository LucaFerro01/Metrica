---
schema_version: 1
kind: coverage
feature: strava-sync
updated_at: 2026-12-05
---

# Copertura: sincronizzazione Strava

Ogni `REQ-*` e `AC-*` di `requirements.md` con la verifica che lo copre. **Come leggere gli esiti:**

- **verde (Tnn)**: l'esito è quello registrato in `context.md` alla chiusura del task indicato (build `-warnaserror` 0/0 e test del progetto verdi); la tabella non rilancia nulla.
- **da registrare**: dipende dalla *verifica finale* di T17 (sezione sotto), eseguita a parte; l'esito va scritto qui quando c'è.
- **da eseguire dall'utente**: richiede Strava vera, un tunnel e segreti personali; non è automatizzabile.

I nomi sono quelli dei test nel repository (`Category=StravaSync` per gli scenari con i servizi veri in `tests/Metrica.IntegrationTests/Scenarios/StravaSync*.cs`, più `SchemaIsolationTests.cs`). Il finto Strava è `TestStravaServer` (e `TestIdentityServer` per `identity`) in `tests/Metrica.TestInfrastructure`.

Ultimi totali registrati in `context.md` (non rieseguiti per questa tabella): Contracts.Tests 75/75 (T01), Identity.Tests 624/624 (T03), Gateway.Tests 487/487 (T04), Activities.Tests 520/520 (T06), ServiceDefaults.Tests 250/250 (T08), TestInfrastructure.Tests 43/43 (T08), Ingestion.Tests 792/792 (T12-T15), IntegrationTests 89/89 (T15), web: lint 0, Vitest 782/782, build ok, Playwright 140 passati e 16 saltati (`real-stack`) (T16).

## Requisiti

| REQ | Verifica eseguita | Task | Esito |
|---|---|---|---|
| REQ-001 endpoint interno dei token | `Metrica.Identity.Tests`: `InternalEndpointTests` (`Tokens_ForALinkedUser_ReturnsTheAccessTokenAndTheAthlete_WithoutCallingStrava`, `Tokens_ForAnExpiringToken_RefreshesItAtStrava_AndReturnsTheNewOne`, `Tokens_ForAUserWithoutStrava_OrAnUnknownUser_Answers404NotLinked_Identically`, `Tokens_AfterADefinitiveRefusalAtStrava_Answers409ReauthRequired_AndDoesNotRetry`); `StravaTokenTests` (margine, rinnovo); `Metrica.Ingestion.Tests`: `IdentityTokenClientTests` | T02, T03, T08 | verde |
| REQ-002 rinnovo atomico, un solo rinnovo, «da ricollegare» | `StravaTokenTests`: `ARefresh_StoresBothTokensEncrypted_Atomically_AndTheRefreshTokenRotates`, `ConcurrentCalls_ProduceASingleRefreshAtStrava_AndAllGetTheNewToken`, `ADefinitiveRefusal_MarksReauthRequired_AndNoFurtherAttemptIsMade`, `ARefresh_RunningWhileTheUserRelinks_DoesNotOverwriteTheFreshTokens`; scenario `Ac007_TwoConcurrentRequests_RenewOnce_...` | T02, T14 | verde |
| REQ-003 endpoint non raggiungibile dal browser né dal gateway, solo chiamante di servizio | `InternalEndpointTests`: `WithoutCredentials_EveryInternalEndpointAnswers401_EvenWithAUserSessionCookie`, `UserTokens_AreRejected_WhateverTheirAudience`, `AServiceTokenForAnotherClientOrAudience_IsRejected`, `TheGatewayClient_CannotObtainTheInternalScope_NorUseClientCredentials`; `Metrica.Gateway.Tests` `WebhookTests.InternalPathsAndTokenEndpoints_Are404_AndNoBackendIsContacted`; scenario `Ac008_TheInternalEndpointAndConnectToken_AreNotReachableThroughTheGateway_...` | T03, T04, T14 | verde |
| REQ-004 emendamento a REQ-012 di `identity` | Documentazione: `ARCHITECTURE/adr/0010-sincronizzazione-strava.md` (DEC-002), `ARCHITECTURE/06-security.md` (*Token dei servizi esterni*), README di `identity` (*Canale interno verso ingestion*), nota in ADR 0009. Il token non compare in log, eventi, risposte, errori: `InternalEndpointTests.EveryInternalFlow_LeavesNoTokenSecretOrUserAthleteLinkInTheLogs_NorInErrorResponses`, `StravaTokenTests.Refreshes_LeaveNoTokenSecretOrStravaAddressInTheLogs_NorInAnyRowOrEvent`, scenari `Ac015_*` | T03, T15, T17 | verde (test); documento scritto in T17 |
| REQ-005 atleta → utente senza leggere lo schema di `identity` | `InternalEndpointTests`: `Athletes_ResolvesTheUserOfTheAthlete_OrAnswers404WithoutDistinction`, `Athletes_StillResolvesAnAthleteWhoseConnectionNeedsReauthorization`; `Ingestion.Tests` `WebhookTests.AnEventOfAnAthleteNobodyLinked_IsDiscardedMarkedProcessed_WithNoJobs`; scenario `Ac006` (atleta non collegato) e `Ac016` (nessun accesso a `identity`). La risoluzione è live (DEC-004), quindi vale per gli utenti collegati prima della feature; **nessun test dedicato** al ricollegamento ad altro atleta | T03, T12, T14, T15 | verde |
| REQ-006 rotta pubblica del webhook senza sessione né CSRF | `Gateway.Tests` `WebhookTests`: `Get_WithoutSessionAndWithoutCsrf_ReachesIngestion_...`, `Post_WithoutSessionAndWithoutCsrf_ReachesIngestion_...`, `PostToApiWithoutTheCsrfHeader_StaysForbidden`, `WithAValidSessionCookie_TheSessionTokenIsNotForwarded`; scenario `Ac005_TheChallengeAndTheEventsGoThroughTheGatewayWithoutSessionOrCsrf_WhileAnApiPostWithoutTheHeaderIsStill403` | T04, T14 | verde |
| REQ-007 risposta entro 2 s, accodamento durevole, un solo effetto per evento ripetuto | `Ingestion.Tests` `WebhookTests`: `Post_NeverCallsIdentity_AndAnswersWithinTwoSeconds_EvenWithIdentityUnreachable`, `Post_TheSameEventTwice_Answers200_WithOneRowAndOneJob`, `Post_ManyConcurrentCopies_ProduceOneRowAndOneJob_AndAlwaysAnswer200`; scenari `Ac002` (Strava lenta di 3 s: il 200 non la attende) e `Ac006` (duplicato) | T12, T14 | verde |
| REQ-008 corpo non fidato, difese contro l'abuso | `WebhookTests`: `Post_WithAWrongSubscriptionId_IsRejectedWithoutEffects`, `Post_WithABodyThatIsNotAnEvent_...`, `Post_WithAnInvalidField_...`, `Post_WithABodyOverTheLimit_Answers413_...`, `Post_WithAWrongSecretAndAHugeBody_Answers404_NotTheBodyLimit`, `EveryRefusal_LooksTheSame_AndDoesNotRevealTheReason`; `Gateway.Tests` `WebhookTests` (limite di corpo e di frequenza 429); scenario `Ac006_TheWebhookDefences_...` | T04, T12, T14 | verde |
| REQ-009 create/update importano, delete cancella, revoca segue REQ-020 | `WebhookTests`: `ACreateEvent_QueuesAHighPriorityFetchWithoutSyncId_ThatImportsTheActivity`, `ADeleteEvent_QueuesADeleteWithTheInstantFixedInThePayload_ThatPublishesActivityDeleted`, `AnAthleteEventWithAuthorizedFalse_RevokesTheSyncAndMarksTheConnectionDeauthorized`; scenari `Ac002`, `Ac003`, `Ac004`, `Ac011` (revoca dal webhook) | T09, T12, T14 | verde |
| REQ-010 script della sottoscrizione | `scripts/strava-webhook.ps1` e `.sh` (`create`, `list`, `delete`, segreti mascherati `***`): in T13 provati con entrambi gli script contro un finto Strava in node, 0 occorrenze dei segreti nell'output (il finto non è nel repository: non ripetibile da qui); sintassi di `strava-webhook.sh` ricontrollata in T17 con `bash -n` (ok), `.ps1` non rieseguito. Guida in `docs/getting-started.md`. Prova vera: AC-017 e AC-020 | T13, T17 | parziale: provato col finto; **da eseguire dall'utente** con Strava vera |
| REQ-011 recupero automatico al collegamento, durevole, idempotente | `Ingestion.Tests` `BackfillTests` (`Backfill_30ActivitiesWith5OutsideTheWindow_ImportsOnlyThe25_...`, `Backfill_AfterACrashBetweenTheCommitAndTheClosureOfAPage_ResumesWithoutDuplicates`, `Backfill_AReplayedPageJob_IsSkippedAndChangesNothing`), `ConnectionEventTests`, `ConnectionConsumerTests`; scenari `Ac001`, `Ac010` | T10, T11, T14 | verde |
| REQ-012 limiti di richieste, priorità del webhook | `StravaRateLimiterTests`, `JobWorkerTests`, `StravaApiClientTests`, `BackfillTests.Backfill_WhenStravaAnswers429InTheMiddle_PausesWithoutLosingWork_ThenResumes`; scenario `Ac009_A429MidWay_PausesWithoutLosingOrDuplicating_AndAWebhookEventDuringThePauseGoesFirstWhenItResumes`. I **valori reali** dei limiti non sono verificati (ripiego 100/1000 dalla documentazione) | T07, T08, T10, T14 | verde col finto; limiti reali: AC-020 |
| REQ-013 stato di sincronizzazione leggibile | `BackfillTests` (`Reader_*`), `BackfillApiTests` (`Get_ReportsTheStoredStateOfTheCaller_ErrorCodeIncluded`, `Get_ComputesPausedUntilFromTheLimiter_OnlyForARunningSyncWithQueuedWork`, `Get_IsIsolated_...`); web `StravaSync.test.tsx` e `stravaSyncApi.test.ts`; Playwright `strava-sync.spec.ts` | T10, T16 | verde |
| REQ-014 risincronizzazione manuale | `BackfillTests` (`Resync_AfterCompletion_StartsANewSyncWithResetCounters_AndRepublishesNothingUnchanged`, `Start_WhileRunning_DoesNotCreateAnotherSync`, `Start_ConcurrentFirstStarts_CreateExactlyOneSync`), `BackfillApiTests` (`Post_WhileRunning_Answers409SyncInProgress_...`, `Post_WhenIdentityReportsNotLinked_Answers404NotLinked_...`, `Post_WhenIdentityIsUnavailable_Answers503_...`); web: «Sincronizza ora» in `StravaSync.test.tsx` | T10, T16 | verde |
| REQ-015 riepilogo e stream nel modello comune, sport, senza stream, riduzione oltre il tetto | `Ingestion.Tests` `ActivityMapperTests` (24), `ActivityJobTests`; scenari `Ac001`, `Ac018_UnusualActivities_...` | T09, T14 | verde |
| REQ-016 identificativo deterministico | `Contracts.Tests` `StravaContractsTests` (`EnvelopeIds_AreStable_AndSensitiveToEveryArgument`, `EnvelopeIds_AreVersion8Variant1Guids`, `ContentHash_*`); `ActivityJobTests` (id e hash, stato per attività); scenario `Ac003` (ritorno al contenuto precedente). L'id dipende anche dall'istante di recupero (DEC-017, che sostituisce DEC-009) | T01, T09, T14 | verde |
| REQ-017 solo i propri sforzi sui segmenti | `ActivityMapperTests` (segmenti: campi dello sforzo, troncamenti, offset), `ActivityUpsertTests`, `ActivitySourceAndSegmentsApiTests`; scenari `Ac001`, `Ac002` (segmenti presenti). Il client chiama solo elenco, dettaglio e stream (`StravaApiClientTests`): nel codice non esiste alcuna chiamata a classifiche | T05, T06, T09 | verde |
| REQ-018 contratto compatibile | `StravaContractsTests` (`OldV1Json_WithoutNewProperties_Deserializes`, `UnknownProperties_AreIgnored`, `RoundTrip_WithoutNewFields_KeepsThemNull`); `ActivityUpsertTests` (`V1MessageProducedByFiles_WithoutTheNewFields_StillWorks`, `UnknownFields_AreIgnored`); scenario `Ac014`; scelta registrata in DEC-005 | T01, T05, T14 | verde |
| REQ-019 aggiornamento atomico, nessuna regressione | `ActivityUpsertTests`: `NewerMessage_ReplacesSummaryLapsStreamAndSegments_WithoutDuplicates`, `OlderMessage_DoesNotRegressTheStoredState`, `Update_FailingMidway_IsAtomic_TheOldStateSurvivesTheRollback`; scenario `Ac003` | T05, T14 | verde |
| REQ-020 revoca: stop, annullamento dei lavori, cancellazione per fonte idempotente | `ActivityDeletionAndPurgeTests` (`Revoke_RemovesOnlyTheSourceOfTheUser_WithLapsStreamAndSegments`, `Revoke_Twice_IsIdempotent`, `Revoke_KeepsAnActivityImportedAfterTheRevocation_EvenIfThePurgeArrivesLate`); `ConnectionEventTests`; `WebhookTests.ARevocationEvent_CancelsTheQueuedJobsOfTheUser`; scenari `Ac011` (scollegamento a metà recupero e `authorized=false` con backlog in coda) | T05, T11, T12, T14 | verde |
| REQ-021 cancellazione fuori ordine | `ActivityDeletionAndPurgeTests` (`DeleteBeforeCreate_TheLaterImportWithAnOlderOrEqualSourceUpdatedAt_IsIgnored`, `DeleteOfAMissingActivity_IsNotAnError_AndWritesOnlyTheTombstone`); scenario `Ac004` (anche due volte e prima dell'import) | T05, T14 | verde |
| REQ-022 fonte e segmenti nell'API, OpenAPI e tipi rigenerati | `ActivitySourceAndSegmentsApiTests` (incl. `OpenApi_DescribesSourceSegmentsAndTheSourceFilter`); tipi `src/web/src/shared/api/*.d.ts` **aggiornati a mano in T16** | T06, T16 | verde (API); rigenerazione con `gen:api` e `git diff --exit-code`: eseguita in T17 con i servizi attivi: tipi rigenerati e adottati |
| REQ-023 Profilo: stato, «Sincronizza ora», rimedi, it/en, 375/1280 px | Vitest `StravaSync.test.tsx`, `stravaSyncApi.test.ts`; Playwright `strava-sync.spec.ts` (stati, polling, 409/404, errori, inglese, nessuno scorrimento orizzontale a 375 e 1280 px) | T16 | verde (T16) |
| REQ-024 segmenti e fonte nel dettaglio, fonte nella lista | Vitest `ActivityDetailPage.test.tsx`; Playwright `strava-sync.spec.ts` (`Attività: fonte e segmenti`) | T16 | verde (T16) |
| REQ-025 isolamento dei servizi, migrazioni approvate | Scenari `Ac016_NoRoleReadsOrWritesTheSchemaOfAnotherService_IngestionCannotReachIdentityNorActivities` e `Ac016_TheFeatureMigrationsAreExactlyTheThreeApproved_NoOtherMigrationExists`; `Ingestion.Tests` `IsolationTests`. Approvazioni delle tre migrazioni in chat: 2026-12-01 (`AddStravaConnectionStatus`), 2026-12-02 (`AddActivityUpdateAndSegments`), 2026-12-03 (`AddStravaSyncSchema`), registrate in `context.md` | T02, T05, T07, T15 | verde |
| REQ-026 privacy dei log | Scenari `Ac015_*` (`StravaSyncPrivacyTests`: client HTTP, log del gateway sulla rotta del webhook, span con `url.path` mascherato) e rilevatore di perdite alla fine di ogni scenario; `IdentityTokenClientTests`/`StravaApiClientTests` a livello `Trace`; `WebhookTests.NoLogLine_AtTraceLevel_ContainsTheSecretTheVerifyTokenOrTheBody`; `ServiceDefaults.Tests` `TelemetryRedactionTests`, `HttpClientTelemetryPrivacyTests`; `Gateway.Tests` `WebhookTests.ThePathSecretAndTheQuery_NeverAppearInLogsEvenAtTraceLevel`. Dichiarato: gli id di atleta e attività restano nei percorsi degli span in uscita | T04, T08, T12, T15 | verde |
| REQ-027 nessun segreto nel repository | `ConfigurationFileTests` (ingestion: `NoAppSettingsFile_ContainsAWebhookValueThatIsNotDevOnly`; identity: `InternalConfigurationTests`; il webhook non ha valori in `appsettings.Development.json`); ricerca in T17 di coppie chiave-valore sospette nei file tracciati: nessun segreto (solo valori `dev_only_*` e la costante di test `DefaultClientSecret` del finto) | T03, T08, T12, T17 | verde |
| REQ-028 finto Strava esteso, test con i servizi veri, suite verdi, CI verde | `TestStravaServer`/`TestIdentityServer` (TestInfrastructure.Tests 43/43); 15 scenari `Category=StravaSync` + privacy e ruoli (IntegrationTests 89/89, T15). **CI di GitHub Actions** (`.github/workflows/ci.yml`: build, test .NET, lint/test/build/e2e web): non verificabile da qui (branch non pubblicato, `gh` assente) | T08, T14, T15 | verde in locale; CI: **da registrare** |
| REQ-029 documentazione e annotazione della prova vera | ADR 0010, `ARCHITECTURE/00…07` e `README`, `docs/getting-started.md`, README di `identity`, `gateway`, `ingestion`, `activities`, `contracts`, `README.md` radice. L'esito della prova con Strava vera si annota nella sezione *Esito della prova con Strava vera* qui sotto | T13, T17 | documentazione scritta in T17; annotazione della prova: **da eseguire dall'utente** |

## Scenari di accettazione

| AC | Verifica eseguita | Task | Esito |
|---|---|---|---|
| AC-001 recupero storico al collegamento | `Ac001_TheLinkStartsA12MonthHistory_25RecentActivitiesWithStreamsAndSegments_NotTheOld5_AndTheStateIsCompleted` (identity + ingestion + activities + gateway, finto Strava con 30 attività); `BackfillTests.Backfill_30ActivitiesWith5OutsideTheWindow_...` | T10, T14 | verde |
| AC-002 nuova attività da webhook | `Ac002_ACreateEventThroughTheGateway_AnswersWithin2Seconds_AndTheActivityAppearsWithStreamAndSegments` (con Strava lenta di 3 s) | T12, T14 | verde |
| AC-003 aggiornamento | `Ac003_AnUpdateReplacesTheActivity_BackToThePreviousContentWorks_AndAnOlderMessageDoesNotRegressIt`; `ActivityUpsertTests` | T05, T14 | verde |
| AC-004 cancellazione | `Ac004_ADeleteEvent_RemovesTheActivityWithLapsStreamAndSegments_AlsoRepeatedAndBeforeTheImport_AndItDoesNotComeBack`; `ActivityDeletionAndPurgeTests` | T05, T14 | verde |
| AC-005 verifica della sottoscrizione | `Ac005_TheChallengeAndTheEventsGoThroughTheGatewayWithoutSessionOrCsrf_WhileAnApiPostWithoutTheHeaderIsStill403`; `Gateway.Tests` `WebhookTests`; `WebhookTests.Get_WithTheRightSecretTokenAndMode_EchoesTheChallenge` | T04, T12, T14 | verde |
| AC-006 difese del webhook | `Ac006_TheWebhookDefences_WrongSubscriptionUnlinkedAthleteMalformedWrongPathBigBodyAndDuplicate_CreateNoActivityAndNoWork` | T12, T14 | verde |
| AC-007 rinnovo del token | `Ac007_TwoConcurrentRequests_RenewOnce_TheNewTokensAreStoredEncrypted_AndARejectedRenewalStopsTheSync`; `StravaTokenTests` | T02, T14 | verde |
| AC-008 confine dell'endpoint interno | `Ac008_TheInternalEndpointAndConnectToken_AreNotReachableThroughTheGateway_AndOtherCallersAreRejected`; `InternalEndpointTests`; `Gateway.Tests` | T03, T04, T14 | verde |
| AC-009 limiti di richieste | `Ac009_A429MidWay_PausesWithoutLosingOrDuplicating_AndAWebhookEventDuringThePauseGoesFirstWhenItResumes` (attende il confine del quarto d'ora UTC); `StravaRateLimiterTests`; `BackfillTests` | T07, T10, T14 | verde |
| AC-010 ripresa dopo il riavvio | `Ac010_RestartingIngestionMidHistory_ResumesFromWhereItWas_WithoutDuplicates` (riavvio **ordinato**); `BackfillTests.Backfill_AfterACrashBetweenTheCommitAndTheClosureOfAPage_ResumesWithoutDuplicates`; lease scaduto in `JobWorkerTests`/`SyncJobQueueTests`. **Non provato** in e2e: kill brusco di `ingestion` e due istanze | T07, T10, T14 | verde (con il limite dichiarato) |
| AC-011 revoca | `Ac011_UnlinkingFromTheProfileMidHistory_...` e `Ac011_StravaNotifiesTheDeauthorization_...` (le attività da file restano; il ricollegamento riporta le attività) | T05, T11, T12, T14 | verde |
| AC-012 segmenti | `ActivitySourceAndSegmentsApiTests` (sforzi con tutti i campi, ordinati, isolamento per utente), `ActivityMapperTests` (solo campi dello sforzo), Playwright `strava-sync.spec.ts` («il dettaglio mostra fonte e segmenti con PR e KOM»), scenari `Ac001`/`Ac002` | T05, T06, T09, T16 | verde col finto; i campi reali `segment_efforts`, `pr_rank`, `kom_rank`: AC-020 |
| AC-013 stato e risincronizzazione | `BackfillApiTests`, `BackfillTests`; Vitest `StravaSync.test.tsx`; Playwright `strava-sync.spec.ts` (non avviata, in corso, in pausa, completata con errori, errori, 409, 404). Nessuno scenario del browser contro i servizi veri (`real-stack.spec.ts` non copre Strava) | T10, T16 | verde |
| AC-014 compatibilità del contratto | `Ac014_FitAndGpxFilesAndAV1MessageWithoutTheNewFields_WorkAsBeforeAlongsideStrava_WithoutErrors`; `StravaContractsTests`; `ActivityUpsertTests` | T01, T05, T14 | verde |
| AC-015 privacy dei log | `Ac015_TheHttpClientsToStravaAndIdentity_LogNoUrlNoAuthorizationHeaderAndNoToken`, `Ac015_TheGatewayOnTheWebhookRoute_LogsNeitherThePathSecretNorTheVerifyTokenNorTheBodies_WhateverTheOutcome`, `Ac015_TheSpans_MaskThePathOfTheWebhook_AndCarryNoSecretInAnyTag`; rilevatore di perdite (esteso in T15, provato con perdite iniettate: `TheLedgerCheck_FlagsAnInjectedLeak_AndIsCleanOnceItIsRemoved`) a fine di ogni scenario | T15 | verde |
| AC-016 isolamento | `Ac016_NoRoleReadsOrWritesTheSchemaOfAnotherService_...` (matrice 3×3, `42501`, anche `__EFMigrationsHistory`), `Ac016_TheFeatureMigrationsAreExactlyTheThreeApproved_...` | T15 | verde |
| AC-017 sviluppo locale | Script `strava-webhook.ps1`/`.sh` e guida `docs/getting-started.md` (*Webhook di Strava*): provati in T13 contro un finto Strava; **tunnel, attività di prova e eliminazione con Strava vera: da eseguire dall'utente** (passi nella sezione sotto) | T13, T17 | **da eseguire dall'utente** (provato col finto) |
| AC-018 casi anomali | `Ac018_UnusualActivities_AreImportedWithoutErrors_NoStreamOtherSportReducedStreamNoSegments`; `ActivityMapperTests` | T09, T14 | verde |
| AC-019 doppioni tra fonti | `Ac019_TheSameWorkoutFromAFileAndFromStrava_AreTwoRows_EachWithItsOwnSource_NoAutomaticDeduplication` | T14 | verde |
| AC-020 prova con Strava vera | Nessuna verifica automatica possibile (app Strava personale, tunnel, sottoscrizione) | T17 | **da eseguire dall'utente** (passi e annotazioni sotto) |

## Verifica finale di T17 (esiti da registrare)

Da `plan.md`, *Final verification*; gli esiti vanno scritti qui da chi li esegue (la verifica è condotta a parte e non è stata rieseguita per redigere questa tabella).

| Passo | Comando | Esito |
|---|---|---|
| 1 | `dotnet build Metrica.slnx -warnaserror` | verde, 0 warning, 0 errori (2026-12-05) |
| 2 | `dotnet test Metrica.slnx` (Contracts, ServiceDefaults, TestInfrastructure, Identity, Ingestion, Activities, Gateway, IntegrationTests) | verde (2026-12-05): Contracts 75, ServiceDefaults 250, TestInfrastructure 43, Gateway 487, Messaging 105, Activities 520, Ingestion 792, Identity 624, IntegrationTests 89 |
| 3 | `pnpm -C src/web install --frozen-lockfile`, `lint`, `test`, `test:e2e`, `build` | lint 0 errori, Vitest 782/782, build ok, Playwright 140 passati + 16 saltati (`real-stack`) (2026-12-05); `install --frozen-lockfile` non rieseguito |
| 4 | Con i servizi avviati da `scripts/dev.ps1`: `pnpm -C src/web gen:api` e `git diff --exit-code src/web/src/shared/api` (attenzione ai fine riga; i `.d.ts` di T16 sono stati scritti a mano); `E2E_REAL=1 pnpm -C src/web exec playwright test real-stack` | `dev.ps1` con quattro servizi `live` e `-Stop -StopInfra` puliti; `gen:api` eseguito con i servizi attivi: i `.d.ts` rigenerati (ordine dei path/query, interi `number | string`) sostituiscono quelli scritti a mano, lint/tsc/Vitest/build verdi; **`E2E_REAL=1 ... real-stack` non eseguito** |
| 5 | Prova manuale con Strava vera | **da eseguire dall'utente** |
| 6 | CI di GitHub Actions verde (`.github/workflows/ci.yml`) | da registrare (non verificabile senza pubblicare il branch) |

## Prova con Strava vera (AC-017, AC-020): da eseguire dall'utente

Una app Strava **non approvata** è utilizzabile in pratica solo dal proprietario: la prova è con **un solo atleta**. Strava ammette **una sola sottoscrizione per applicazione**: non condividerla con un altro ambiente. Non incollare in questo documento, in chat o nei log token, segreti, coordinate, frequenze, nomi di attività o email: annota **forme e nomi di campo, numeri e durate**, non i valori personali.

### Prerequisiti

- Un'applicazione Strava tua (https://www.strava.com/settings/api) con **Authorization Callback Domain** `localhost`; `Strava:ClientId` e `Strava:ClientSecret` nei segreti utente di `Metrica.Identity` (vedi `docs/getting-started.md`, *Accesso con Strava*).
- Un tunnel **https** verso il **gateway** (`http://localhost:5080`), non verso Vite (5173) né `ingestion` (5081): per esempio `cloudflared tunnel --url http://localhost:5080` o `ngrok http 5080`. Annota l'indirizzo pubblico, senza barra finale.
- Segreti di `ingestion` (segreti utente di `Metrica.Ingestion`, mai nel repository): `Strava:Webhook:PathSecret` (almeno 32 caratteri, solo `A-Z a-z 0-9 - _ . ~`) e `Strava:Webhook:VerifyToken`, casuali; il `Strava:Webhook:SubscriptionId` si imposta dopo la creazione.
- La sincronizzazione è **spenta di default**: avvia lo stack con `Sync__Enabled=true` nell'ambiente (o `dotnet user-secrets set "Sync:Enabled" true --project src/services/ingestion/src/Metrica.Ingestion`).
- Per verificare che i file restino dopo lo scollegamento: carica prima un file GPX o FIT dalla pagina «Carica».

### Passi

1. **Avvio.** Con i segreti e `Sync__Enabled=true` impostati, `scripts\dev.ps1` (o `bash scripts/dev.sh`), poi apri solo `http://localhost:5173`. Avvia il tunnel e annota l'indirizzo.
2. **Sfida e sottoscrizione.** `scripts\strava-webhook.ps1 create -PublicUrl https://<tunnel>` (o `bash scripts/strava-webhook.sh create --public-url https://<tunnel>`): Strava fa prima la `GET` di verifica, a cui `ingestion` risponde con `PathSecret` e `VerifyToken`. Lo script stampa l'**id**: impostalo come `Strava:Webhook:SubscriptionId` e riavvia `ingestion`. `list` deve mostrare la sottoscrizione (segreto mascherato `***`). *Annota:* forma della risposta di `create` e di `list`; se `create` fallisce, il codice HTTP (cause tipiche in `docs/getting-started.md`, *Problemi comuni*).
3. **Collegamento.** Dal Profilo collega Strava (o accedi con «Continua con Strava»), **lasciando concesso `activity:read_all`**. Il collegamento avvia da solo il recupero storico. *Annota:* lo scope realmente concesso; se compare un errore del ritorno.
4. **Recupero storico.** Guarda lo stato nel Profilo (non avviata → in corso con avanzamento → eventuale «in pausa» → completata). *Annota:* **quanto dura** dal collegamento a «completata», quante attività dichiara Strava negli ultimi 12 mesi contro quante `found`/`imported`/`failed` mostra lo stato, se compare la pausa per i limiti e fino a quando; la lista dalla più recente con fonte «Strava» e, per un'attività con segmenti, i segmenti nel dettaglio (nome, distanza, tempo, PR/KOM). Opzionale (database di sviluppo, credenziali `dev_only_*` degli `appsettings`): `SELECT status, found_count, imported_count, failed_count, last_synced_at FROM ingestion.strava_sync_state;`.
5. **Limiti reali.** Dopo il recupero: `SELECT limit_15min, usage_15min, limit_day, usage_day, paused_until FROM ingestion.strava_rate_usage;` (come `ingestion_svc`). Se i limiti differiscono da 100 e 1000 sono quelli dichiarati dalle intestazioni `X-RateLimit-Limit`/`X-RateLimit-Usage`. *Annota:* i **limiti reali** (15 minuti e giornaliero), il **formato** delle intestazioni (per esempio la lista separata da virgola) e se compare un 429.
6. **`before` e `page`.** Confronta il numero di attività elencate da Strava nella finestra con `found_count`: se il cursore `before` fisso con `page` crescente salta o ripete voci (DEC-018) il conteggio non torna. *Annota:* **come si comportano davvero `before` e `page`** (pagine di 100, ordine dalla più recente, ultima pagina vuota o più corta, eventuali duplicati tra pagine).
7. **Nuova attività** (create). Registra o inserisci a mano un'attività su Strava. *Annota:* entro quanto compare nella lista, con stream e segmenti (un'attività manuale non ha stream); la riga in `ingestion.webhook_events` (solo identificativi) e il tempo di risposta del webhook.
8. **Modifica** (update). Cambia **titolo o sport** (la documentazione di Strava indica che l'evento `update` riguarda titolo, tipo e visibilità: da confermare). *Annota:* se l'attività si aggiorna senza doppioni e quali campi Strava ha davvero spinto con l'evento.
9. **Cancellazione** (delete). Elimina l'attività su Strava: deve sparire dalla lista (con giri, stream e segmenti) e non tornare. *Annota:* arrivo dell'evento `delete` e assenza di errori.
10. **Scollegamento.** Dal Profilo «Scollega Strava» (serve una password sull'account: se è nato da Strava aggiungi prima email e password). Devono sparire le attività con fonte «Strava», restare quelle da file e fermarsi la sincronizzazione. *Annota:* esito e tempi. Facoltativo: ricollega e rivedi il recupero; poi revoca l'accesso dalle impostazioni di Strava (*My Apps*): il Profilo deve mostrare «da ricollegare» e le attività Strava sparire (evento `athlete update` con `authorized=false`).
11. **Pulizia.** `strava-webhook delete` (senza id elimina l'unica esistente) e `list` vuota; chiudi il tunnel; togli `Sync__Enabled` e, se vuoi, i segreti del webhook.

### Cosa annotare (da riportare in `context.md` come esito di AC-020 e azioni umane compiute)

| Voce | Da dove |
|---|---|
| Formato reale delle risposte: token/scope del collegamento, elenco attività (campi usati: `id`, `start_date`), dettaglio (`sport_type`, `segment_efforts[]`: `start_index`/`end_index`, `pr_rank`, `kom_rank`), stream con `key_by_type`, corpo dell'evento del webhook, risposte di `create`/`list` della sottoscrizione | Osservazione delle risposte (solo forme e nomi di campo) |
| Limiti reali di richieste (15 minuti, giornaliero) e formato delle intestazioni | `ingestion.strava_rate_usage` (passo 5) |
| Durata del recupero di 12 mesi (numero di attività, ore) e comportamento della pausa | Profilo, `ingestion.strava_sync_state` |
| Comportamento reale di `before` e `page` | Confronto con le attività su Strava (passo 6) |
| Eventi `update` effettivamente emessi (campi) e ritardi di consegna | Passi 7-9 |
| Differenze rispetto a quanto assunto dal finto (campi mancanti, tipi, scope) e deviazioni da correggere | Tutti i passi |

### Esito della prova con Strava vera

*Da compilare dall'utente dopo la prova (data, atleta singolo, esito per passo, valori annotati sopra).*

**2026-12-07: tentativo interrotto al passo 2.** Strava ha risposto 403 `Application/Status/Inactive`: l'accesso alle API e' riservato agli abbonati e l'account e' gratuito. La prova e' rinviata dall'utente; AC-017 e AC-020 restano «da eseguire».

| Passo | Esito | Note |
|---|---|---|
| 2 sfida e sottoscrizione | da eseguire | |
| 3 collegamento e scope | da eseguire | |
| 4 recupero storico (durata) | da eseguire | |
| 5 limiti reali | da eseguire | |
| 6 `before` e `page` | da eseguire | |
| 7 nuova attività | da eseguire | |
| 8 modifica | da eseguire | |
| 9 cancellazione | da eseguire | |
| 10 scollegamento (e revoca da Strava) | da eseguire | |

## Limiti della copertura (cosa non è verificato)

- **Strava vera:** formato reale delle risposte, limiti reali, durata del recupero e comportamento di `before`/`page` sono assunti dalla documentazione e dal finto (AC-020).
- **CI su GitHub:** non verificabile da qui; il branch non è pubblicato.
- **AC-010:** solo il riavvio ordinato in e2e; kill brusco e due istanze di `ingestion` non provati.
- **REQ-005:** nessun test dedicato al ricollegamento ad altro atleta (segue dalla risoluzione live, DEC-004).
- **REQ-010 / AC-017:** gli script sono stati provati in T13 con un finto non conservato nel repository; non c'è un test automatico che li copra.
- **Web contro servizi veri:** nessuno scenario di browser su sincronizzazione Strava con i servizi veri (`real-stack.spec.ts` non la copre); gli e2e di Playwright intercettano le chiamate `/api/*`.
- **Flake noti** dei test (`UploadKestrelTests(chunked:False)`, due `UploadErrorTests` sotto carico, sporadico AC-003/AC-010 in T14) e residui dichiarati in `context.md` e nell'ADR 0010.
