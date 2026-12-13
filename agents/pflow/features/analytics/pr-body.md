## Cosa fa

Nuovo servizio **analytics** (porta 5084) e pagina **Analisi** nel web: zone, carico (CTL/ATL/TSB), riepiloghi, record, stime di VO2max/FTP/TDEE, confronto tra periodi, profilo dell'atleta e zone e carico nel dettaglio dell'attività.

- `activities` pubblica `ActivityStored/Updated/Deleted` con outbox e ripubblicazione dello storico; analytics consuma solo quelli (DEC-001…017 in `agents/pflow/features/analytics/decisions.md`).
- Formule pure in `Metrica.Analytics.Formulas` (`FORMULAS.md`), metriche per attività salvate, carico/stime calcolati in lettura, ricalcolo in background e alla modifica della versione dell'algoritmo (oggi 3).
- Gateway e identity: scope e audience `analytics`; chi è già autenticato deve rifare l'accesso.
- Web: sezione Analisi (lazy), barra superiore unica con impostazioni in un pannello, altezza/nascita/sesso senza data di validità.
- Pacchetti vulnerabili aggiornati: `dotnet build Metrica.slnx -warnaserror` pulito con l'audit NuGet attivo.
- ADR 0011 e `ARCHITECTURE/` aggiornati.

## Migrazioni

`AddOutboxAndRepublishState` (activities) e `InitialAnalyticsSchema` (analytics), approvate; non applicate fuori dai test.

## Verifica

Build `-warnaserror` pulita; Analytics 592, Formulas 175, Activities 579, Gateway 505, Ingestion 790, Identity 625, Messaging 141, ServiceDefaults 250, Contracts 87, TestInfrastructure 46, Integration 103 (eseguire con `Sync__Enabled=false`); web lint, Vitest 1105, Playwright 200 passati e 16 saltati. Revisione indipendente dell'intero sviluppo senza bloccanti. Provato sull'app in esecuzione.

Requisiti e accettazione: `agents/pflow/features/analytics/coverage.md`.

## Note per chi rivede

- Nessun segreto o dato personale nei file; i test usano dati sintetici.
- Residui dichiarati in `context.md` (sezione Closure): un test Playwright instabile sotto carico, VO2max «corrente» che mescola corsa e bici, costante ACSM, codice iniziale web ≈558 kB.
- Dopo il merge: riavviare identity e analytics; gli utenti rifanno l'accesso per lo scope `analytics`.

🤖 Generated with [Claude Code](https://claude.com/claude-code)
