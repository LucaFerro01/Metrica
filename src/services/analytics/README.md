# analytics

Calcolo di metriche, carico, zone, stime fisiologiche e riepiloghi.

- **Responsabilità:** profilo fisiologico con storico; metriche per attività (zone, TSS, record); CTL/ATL/TSB; VO2max, FTP e TDEE stimati; riepiloghi settimanali e mensili; ricalcolo in background quando cambiano le soglie.
- **Dati posseduti:** schema `analytics`.
- **Pubblica:** `MetricsUpdated`, `ThresholdsChanged`.
- **Consuma:** `ActivityStored`, `ActivityUpdated`, `ActivityDeleted`, `UserDeleted`.
- **Origine nel PoC:** `metrics.service.ts`, `metrics.routes.ts`, pagina `Analytics.tsx`.
- **Principio:** le formule sono funzioni pure, testate con dati di riferimento.
- **Stato:** implementato solo lo scheletro (T06): host `Metrica.Analytics` con autenticazione per audience (`AddServiceAuthentication(ApiAudiences.Analytics)`: token firmati da `identity` con audience `metrica-analytics`), `/health/live` e `/health/ready` (database), OpenAPI in `Development`, `AnalyticsDbContext` vuoto sullo schema `analytics` (nessuna migrazione, nessuna tabella) e la libreria `Metrica.Analytics.Formulas` (solo BCL, nessun riferimento a progetti o pacchetti) senza ancora alcuna formula. Nessun endpoint di dominio: senza token o con un'altra audience ogni percorso risponde 401, con un token valido 404. Nessun evento consumato né pubblicato. Il ruolo `analytics_svc` e lo schema `analytics` sono creati da `deploy/postgres/init/01-schemas.sql`; `EventNames.EventsStreamSubjects` riserva il prefisso `analytics.>`.
- **Host:** `dotnet run --project src/services/analytics/src/Metrica.Analytics` (il profilo di avvio imposta `ASPNETCORE_ENVIRONMENT=Development`); Kestrel solo su `http://127.0.0.1:5084`, raggiungibile dal web attraverso il gateway (`/api/analytics`).

Vedi [`08-analytics.md`](../../../ARCHITECTURE/08-analytics.md).
