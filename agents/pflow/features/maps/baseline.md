# Baseline: Mappe

Rilevato su `master` a `d63dc68` (2026-12-23).

## Dettaglio attività (web)
- `src/web/src/features/activities/detail/ActivityDetailPage.tsx`: una sola query `activityKeys.detail(id)` → `fetchActivityDetail`; sezioni `metricsSection` e `matchSection` iniettate da `app`, poi `SegmentsSection` e `LapsSection`.
- `data/activitiesApi.ts`: `DETAIL_MAX_POINTS = 2`; validazione `isActivityDetail` (controlla solo `id`: ogni altro campo va letto in modo difensivo).
- Tipi generati `shared/api/activities.d.ts`: `ActivityDetail { startTime, distanceMeters, laps: LapData[] { startTime, elapsedSeconds, distanceMeters }, stream: StreamColumns { timeOffsetSeconds: number[]; latitude, longitude, altitudeMeters, …: (number|null)[] | null } }`.
- Pezzi condivisi: `shared/ui/ChartFigure` (figura `role="img"` con `Suspense`), `shared/ui/TableDisclosure`, `LoadingStatus`; `shared/lib/theme.ts` (classe `dark` su `<html>`, preferenza con `subscribeThemePreference`); `shared/i18n/useFormatters`.
- Caricamento a richiesta: `app/analyticsLoader.ts` e `lazyAnalytics.tsx` (`SectionBoundary` + `Suspense`); Recharts è sempre `lazy`; i componenti dei grafici di `analytics` non sono importabili da `activities` (lint).
- `vite.config.ts`: proxy `/api` → `127.0.0.1:5080` (solo dev server; `vite preview` usa la stessa configurazione `server.proxy` per default), chunk `vendor` esplicito.

## Test (web)
- `src/test/fakeActivitiesApi.ts` (`makeDetail`, stream con colonne `null`), `mountActivityDetail.ts`, `renderApp.tsx`; `detail/ActivityDetailPage.test.tsx` usa già uno stream con coordinate inventate.
- e2e in `tests/e2e/` con `/api/*` intercettate, progetti `telefono-375` e `desktop-1280`, build di produzione.

## Servizio `activities` (invariato)
- `GET /activities/{id}?maxPoints=N`: N tra 2 e `Activities:MaxStreamPoints` (predefinito 5000, minimo configurabile 1000); oltre = 400. Riduzione a passo costante sugli indici, primo e ultimo sempre presenti.

## Gateway
- `Program.cs`: middleware CSRF (solo metodi non sicuri sotto `/api`), blocco percorsi interni, autenticazione BFF, poi `MapServiceDefaults`, `MapBff`, `MapReverseProxy`. Le rotte protette usano la politica `session` (401 a corpo vuoto). `Yarp.ReverseProxy` è a livello Warning.
- `GatewayOptions` (sezione `Gateway`, chiavi sconosciute = avvio fallito), con sottosezione `Webhook` come modello.
- Test in `src/services/gateway/tests/Metrica.Gateway.Tests/` (`GatewayHost`, `BffHarness`, `SessionRoutesTests`, `OptionsTests`, `PrivacyTests`, `ConfigurationFileTests`).

## Infrastruttura
- Nessun Dockerfile né server di file statici di produzione; nessuna Content-Security-Policy trovata.
- `scripts/dev.ps1` e `dev.sh` avviano i servizi in `Development`.
