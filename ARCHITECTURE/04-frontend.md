# 04 · Frontend

## Stack

| Ambito | Scelta | Stato nello scheletro |
|---|---|---|
| Linguaggio | TypeScript | In uso (5.9, `strict`) |
| Framework UI | **React** | In uso (19) |
| Build | **Vite** | In uso (8) |
| Routing | TanStack Router | In uso |
| Dati dal server | TanStack Query | In uso |
| Componenti | shadcn/ui (basato su Radix) con Tailwind CSS | Tailwind 4 in uso; componenti **scritti a mano** in `shared/ui` (DEC-016); shadcn/ui rimandato a quando arrivano calendario ed editor |
| Client API | Generato dall'OpenAPI dei servizi | In uso: `openapi-typescript` e `openapi-fetch`, tipi committati (`pnpm gen:api`) per `ingestion`, `activities`, `identity` e `analytics` |
| Lingue e icone | — | In uso: `i18next` e `react-i18next` (italiano e inglese), `lucide-react` (DEC-016) |
| Grafici | **Recharts** ([ADR 0011](adr/0011-analisi-e-metriche.md), DEC-013 della feature `analytics`; visx e SVG a mano scartati) | In uso nella pagina Analisi: componenti caricati in `lazy`, ogni grafico con la sua alternativa in tabella accessibile |
| Mappe | MapLibre GL | **Previsto**, non presente |
| PWA | `vite-plugin-pwa` (Workbox) | **Previsto**, non presente (nessun service worker) |
| Gestione pacchetti | pnpm | In uso (12, fissato in `packageManager`) |
| Test | Vitest, Testing Library, Playwright | In uso, vedi *Test* |

Motivazioni in [ADR 0005](adr/0005-frontend-react.md). In sintesi: ecosistema di componenti più ampio e miglior supporto degli strumenti di IA, a scapito di un'impronta leggermente maggiore rispetto a framework come Svelte o Solid.

## Stato dello scheletro

L'app dialoga solo con il gateway (`/api`, inoltrato dal dev server di Vite a `127.0.0.1:5080`, nessun CORS) e ha quattro pagine dei dati più tre di accesso e profilo ([README di `src/web`](../src/web/README.md)). Ogni pagina dei dati richiede la sessione (vedi *Sessione e accesso*):

| Pagina | Percorso | Contenuto |
|---|---|---|
| Carica | `/upload` | Un file `.gpx`/`.fit`, controllo dei 32 MiB **prima** dell'invio (il 413 di un file grande attraverso il gateway non è leggibile dal browser), avanzamento con `XMLHttpRequest`, annullamento, esiti `accepted`/`duplicate` ed errori tradotti |
| Elenco | `/activities?sport=&source=&page=` | Schede sotto 768 px e tabella da 768 px, fonte di ogni attività (file o Strava) e filtro per sport e per fonte, paginazione (20 per pagina), stati di caricamento, vuoto ed errore, righe «in elaborazione» per i file appena caricati |
| Dettaglio | `/activities/$activityId` | Riepilogo, valori di base, fonte, giri e segmenti (nome, distanza, tempo, PR e KOM dello sforzo dell'atleta; stato vuoto accessibile); «non disponibile» per i campi assenti, 404 per un id inesistente o di un altro utente; la sezione **Zone e carico** (da `analytics`: tempo nelle zone, TSS con il metodo, NP e IF, anomalie, oppure il motivo per cui mancano i dati, «in aggiornamento» durante il ricalcolo; un errore o un 404 di `analytics` non blocca il resto del dettaglio) |
| Analisi | `/analisi` | Curva CTL/ATL/TSB per un intervallo scelto, riepiloghi settimanali e mensili, record personali con il collegamento all'attività, stime di VO2max, FTP e TDEE con confidenza e avvertenza di indicatività, confronto tra due periodi, profilo fisiologico con storico e proposte di soglia da confermare, zone e costanti di carico; ogni numero ha una spiegazione consultabile (metodo, dati usati, limiti) costruita dai **codici** dell'API; stati di caricamento, vuoto, errore e «in aggiornamento» |

| Accedi | `/accedi` | Email e password, «Continua con Strava» (solo se `GET /api/identity/external/providers` risponde `strava: true`), messaggi per i parametri fissi `notice` ed `error` |
| Registrati | `/registrati` | Nome visualizzato, email e password (12–128 caratteri) |
| Profilo | `/profilo` | Nome, email, cambio password, «Aggiungi email e password» per gli account nati da Strava, collegamento e scollegamento di Strava e, con Strava collegato, lo **stato della sincronizzazione** (non avviata, in corso con avanzamento, in pausa per i limiti, completata con l'eventuale numero di errori, errore con il rimedio: ricollegare Strava, permesso `activity:read_all` mancante, recupero non riuscito) con «Sincronizza ora»; polling ogni 5 s in corso e 30 s in pausa; solo codici dal server, mai testo del server |

`/` riporta all'elenco. `/accedi` e `/registrati` sono pubbliche (guscio `PublicShell`); tutte le altre rotte, compresi i percorsi sconosciuti, stanno dietro la guardia della sessione. **Righe «in elaborazione»:** gli upload accettati (202) si ricordano **in memoria** (`pendingUploads`, mai in `localStorage`); per ciascuno una query `GET /activities?externalId=<id>&pageSize=1` ogni 2 secondi, sospesa a scheda nascosta, con timeout di 60 secondi dall'accettazione e un ultimo controllo alla scadenza (DEC-008, DEC-017). Le righe si mostrano **solo a pagina 1 e senza filtro per sport** (il rilevamento prosegue comunque). Vale solo per i file caricati nella sessione del browser: dopo un ricaricamento o da un altro dispositivo l'elenco non si aggiorna da solo.

Realizzato anche: tema chiaro/scuro con interruttore a tre posizioni (Sistema, Chiaro, Scuro) applicato prima del primo disegno e salvato tramite `shared/lib/storage`; italiano e inglese con test di parità delle chiavi (REQ-039); layout a due modalità con bersagli da 44 px, margini sicuri e `viewport-fit=cover` (DEC-015, REQ-037, REQ-038); base URL dell'API da `VITE_API_BASE_URL` (predefinito `/api`); regole di lint di architettura (vedi *Struttura per funzione*).

**Analisi** ([ADR 0011](adr/0011-analisi-e-metriche.md), feature `analytics`): realizzata la pagina `/analisi` e la sezione nel dettaglio; testi it/en da codici (mai testo del server), accessibile da tastiera, senza scorrimento orizzontale a 375 e 1280 px, nessun dato del profilo in `localStorage`, `sessionStorage`, indirizzo o console. Quando una risposta porta `recomputing` la pagina lo dice e interroga `GET /api/analytics/status` ogni 4 secondi solo durante il ricalcolo, invalidando poi le query. Un 401 su una scrittura porta al login come nel resto dell'app.

**Ancora previsto** (non esiste nel codice): Dashboard, Calendario e programmazione, Libreria allenamenti, PWA e offline, notifiche, mappe (oggi il dettaglio non mostra lo stream: chiede `maxPoints=2`), guscio nativo Capacitor (T21).

## Sessione e accesso

([ADR 0009](adr/0009-autenticazione-identity-openiddict.md); codice in `src/features/auth/` e `src/shared/api/`.)

- **Nessun token nel browser.** La sessione è il cookie `metrica.session` `HttpOnly` del gateway; il web non lo legge. `useSession()` interroga `GET /api/bff/session` (200 `{ userId, displayName }`, 401 = non autenticato). Il nome compare nel guscio con «Esci»; viene dalla sessione del gateway e, dopo una modifica del profilo, si aggiorna al prossimo accesso.
- **Guardia delle rotte:** una rotta di layout senza percorso (`_app`) con `beforeLoad` porta a `/accedi?next=<percorso>` senza sessione. Un errore diverso da 401 (rete, 5xx) mostra una pagina di errore con «Riprova» e non espelle. Un 401 a metà (dati o upload) riporta a `/accedi` e **svuota** la cache delle query e gli upload in sospeso: nessun dato dell'utente precedente resta.
- **Intestazione anti-CSRF:** `X-Metrica-Csrf: 1` su ogni richiesta con metodo diverso da GET, HEAD e OPTIONS, nei tre client `openapi-fetch` e nell'`XMLHttpRequest` dell'upload (il gateway altrimenti risponde 403, DEC-011).
- **Accesso:** dopo `POST /api/identity/account/login` o `register`, `identity` ha il proprio cookie e il web porta a pagina intera a `/api/bff/login?next=...` (o direttamente a `/api/identity/connect/authorize`, solo se `returnUrl` è esattamente quel percorso: più stretto di un controllo sul prefisso, contro il reindirizzamento aperto). «Continua con Strava» è una navigazione a pagina intera, non un popup (compatibile con il guscio nativo).
- **Esci:** `POST /api/bff/logout` e poi `POST /api/identity/account/logout`. Se la seconda fallisce si esce lo stesso con un avviso (`notice=identity-logout-failed`: su un computer condiviso chiudere il browser); se la prima fallisce si resta dentro con un errore (DEC-018). Il cambio password esce da tutto e porta a `/accedi?notice=password-changed`.
- **Messaggi di errore** (`problem.ts`): si legge solo il codice del `type` del problema, mai `title` o `detail` del server; `invalid-credentials` e `rate-limited` hanno testi generici che non dicono se l'email esiste. Parametri `next`, `returnUrl`, `notice` ed `error` sono validati su elenchi fissi (`parseLoginSearch`, `parseProfileSearch`).
- **Base URL:** `returnUrl` ammesso è fisso a `/api/identity/connect/authorize`: con un `VITE_API_BASE_URL` diverso da `/api` il `returnUrl` valido verrebbe scartato (ripiego sicuro: il flusso riparte dal login del gateway). Limite noto.

Next.js non è usato: l'app sta dietro autenticazione e non ha bisogno di rendering lato server; una SPA con Vite è più semplice da capire e da pubblicare come file statici.

## Struttura per funzione

Il codice è organizzato **per area funzionale**, non per tipo di file. Ogni area è un modulo con confini netti. Disegno completo (le cartelle marcate *previsto* non esistono ancora):

```text
src/web/
├── src/
│   ├── app/                  Avvio, router, provider, layout
│   ├── features/
│   │   ├── activities/       Elenco, dettaglio, upload (esiste: upload/, pending/, data/, display/, list/, detail/)
│   │   ├── analytics/        Pagina Analisi e sezione del dettaglio (esiste: page/, fitness/, summaries/, records/, estimates/, compare/, profile/ con il profilo fisiologico, zones/, load/, activity/, display/, data/)
│   │   ├── planning/         Calendario, template, piani (previsto)
│   │   └── auth/             Sessione, guardia, Accedi, Registrati e Profilo account (esiste: profile/ per la pagina `/profilo`)
│   ├── shared/
│   │   ├── ui/               Componenti di base riutilizzabili (scritti a mano)
│   │   ├── api/              Client generato dall'OpenAPI (tipi committati)
│   │   ├── i18n/             Italiano e inglese
│   │   └── lib/              Formattazione, storage, tema (unità: previste)
│   ├── test/                 Supporti ai test
│   └── main.tsx
├── tests/e2e/                Test Playwright
├── public/                   (previsto: non esiste ancora)
└── vite.config.ts
```

Regole (le prime due **imposte da `pnpm lint`**, con test che le provano con la vera API di ESLint):

- Una *feature* **non importa** da un'altra feature né da `app`; condivide solo tramite `shared/`, che a sua volta non importa da `features` né da `app`.
- Ogni feature espone un'interfaccia pubblica (`index.ts`); da fuori si importa solo da lì, il resto è interno.
- `localStorage`, `sessionStorage` e `window.open` sono vietati fuori da `shared/lib/storage.ts` (unica eccezione: lo script inline di `index.html` per il tema, con un test che verifica che la chiave coincida), perché il guscio nativo non li garantisce (DEC-015).
- Il client API è **generato** dalle descrizioni OpenAPI dei servizi (`ingestion` per l'upload, `activities` per elenco e dettaglio, `identity`, `analytics` per l'analisi), così i tipi seguono il backend; non si scrive a mano né si ridefiniscono a mano i tipi generati (lo schema di `explanation` di una proposta di soglia è dichiarato lato .NET come oggetto con valori numero o testo proprio per questo).
- Il dettaglio attività accetta una sezione opzionale (`metricsSection`) che la composizione in `app/router.tsx` riempie con `ActivityMetricsSection` della feature `analytics`: nessun import tra feature, regola di lint invariata (DEC-013 della feature `analytics`).
- Ogni testo sta in `shared/i18n/locales/{it,en}.json` con le stesse chiavi (test di parità).

## Mobile, desktop e guscio nativo

Una sola applicazione React, con **due modalità di layout** sulle stesse pagine e sugli stessi percorsi ([ADR 0008](adr/0008-frontend-responsivo-con-guscio-nativo.md)):

| | Telefono (sotto 768 px) | Desktop (da 768 px) |
|---|---|---|
| Chi lo usa | L'atleta | Chi pianifica (allenatore o atleta) e l'atleta per l'analisi |
| Navigazione | Barra in basso | Barra laterale |
| Elenco attività | Schede | Tabella |
| Azioni frequenti | Allenamento di oggi, attività appena fatta, caricare un file | Calendario, libreria e editor degli allenamenti, analisi |
| Piano di allenamento | Sola lettura | Modifica |

- Bersagli di tocco di almeno 44 px sul telefono; margini sicuri dello schermo (`viewport-fit=cover` e `env(safe-area-inset-*)`).
- **Predisposto per un guscio nativo** (Capacitor): base URL dell'API configurabile in build (`VITE_API_BASE_URL`), nessuna dipendenza da funzioni solo da browser (popup, download via link, accesso diretto a `localStorage` fuori da `shared/lib/storage`), selezione file con `<input type="file">`, instradamento servito dalla radice. Il guscio si aggiunge dopo lo scheletro del sistema (task T21), con l'account Apple Developer e una compilazione iOS su macchine macOS nel cloud per l'iPhone; l'Android si compila da Windows. Il gateway dovrà ammettere le origini del guscio (CORS).
- **PWA installabile**: **[Ipotesi]** in seguito, con `vite-plugin-pwa`; non fa parte dello scheletro. Su iPhone le notifiche push web funzionano solo ad app aggiunta alla schermata Home da Safari.
- Offline: **[Ipotesi]** lettura dei dati già visti (elenco e dettaglio recenti) e calendario; la scrittura offline non è un obiettivo iniziale.
- Notifiche push: in seguito (es. promemoria allenamento), dal guscio nativo o dalla PWA.
- Ruolo allenatore: il modello allenatore/atleta (chi pianifica per chi) non è deciso; cambia i confini di `identity` e `training-plan` (vedi [README](README.md#decisioni-aperte)).

## Prestazioni

- Divisione del codice per rotta (*lazy loading*), grafici e mappe caricati solo dove servono. **Realizzato per i grafici** (Recharts, circa 395 kB, in chunk `lazy` separati) **e per la feature Analisi**: la pagina `/analisi` (`lazyRouteComponent`, con `pendingComponent` accessibile) e la sezione «Zone e carico» del dettaglio attività (`React.lazy` con `Suspense` e un error boundary locale) si caricano a richiesta, attraverso l'unico import dinamico del barrel `@/features/analytics` in `src/app/analyticsLoader.ts`; le altre rotte restano importate in modo statico.
- **Dimensione dei chunk (risolto):** l'avviso di `vite build` sul chunk `index-*.js` oltre i 500 kB (649 kB al 2026-12-11, contro i 489 kB di `bcdb05b`) è stato eliminato con il *lazy loading* di pagina e sezione di Analisi (chunk `analytics-*.js`, 93 kB, 22 kB compressi) e separando in un chunk `vendor` le sole librerie condivise (React, TanStack, i18next, lucide; `codeSplitting.groups` in `vite.config.ts`, Recharts esclusa e sempre `lazy`). Dimensioni attuali: `index-*.js` 163 kB (47 kB compressi), `vendor-*.js` 395 kB (125 kB compressi), `analytics-*.js` 93 kB, `TooltipBox-*.js` (Recharts) 395 kB; nessun chunk supera i 500 kB e il limite dell'avviso non è stato alzato. Il codice caricato all'avvio resta di circa 558 kB (index più vendor, contro i 489 kB di prima di Analisi) perché le traduzioni di Analisi stanno nei file `locales/*.json` inclusi nel chunk iniziale: caricarle a richiesta è un possibile passo successivo.
- Grafici su dati ridotti dal server (downsampling), mai l'intero stream grezzo: il server lo supporta già (`maxPoints`); i grafici di Analisi leggono serie già aggregate (un punto per giorno) con una tabella accessibile equivalente.
- Cache di TanStack Query con invalidazione guidata dagli eventi dell'interfaccia. Aggiornamenti in tempo reale: oggi **polling a 2 secondi** solo mentre c'è un caricamento in elaborazione (DEC-008); SSE (es. "analisi in corso" → "pronta") è un'**[Ipotesi]** rimandata.

## Micro-frontend: sì o no?

**Decisione provvisoria: no, non all'inizio** ([ADR 0007](adr/0007-micro-frontend.md)).

I micro-frontend dividono la UI in applicazioni distribuite e rilasciate in modo indipendente (es. con Module Federation o web component). Il vantaggio principale è **organizzativo**: team diversi che rilasciano senza coordinarsi. Il costo è reale: dipendenze condivise da allineare, coerenza visiva e di navigazione, più complessità di build, test end-to-end più difficili, prestazioni peggiori se non curati.

| | Una sola app modulare | Micro-frontend |
|---|---|---|
| Sviluppatori | Uno o pochi | Più team autonomi |
| Rilasci indipendenti | Non necessari | Necessari |
| Complessità | Bassa | Alta |
| Coerenza UI | Facile | Da presidiare |
| Valore didattico | Basso su questo tema | Alto |

Con un solo sviluppatore il vantaggio organizzativo non esiste. La struttura per funzione sopra rende però la scissione futura poco costosa: ogni `feature` ha già confini netti e comunica solo tramite `shared/`.

**Quando rivalutare:** se più persone lavorano sulla UI, se una parte (es. l'editor di allenamenti) ha un ciclo di rilascio molto diverso, o se si decide di farne un **esperimento di apprendimento** a sé, isolando una sola area.

## Test

- Unitari e di componente con Vitest e Testing Library (jsdom): `pnpm test`.
- End-to-end con Playwright (`pnpm test:e2e`), ogni test a 375 px e a 1280 px, con le chiamate `/api/*` intercettate (caricamento, elenco, dettaglio, smoke del layout, e per l'analisi `analytics.spec.ts` per profilo, zone e costanti, `analytics-readings.spec.ts` per curva, riepiloghi, record, stime e confronto, `analytics-activity.spec.ts` per zone e carico nel dettaglio: italiano e inglese, senza scorrimento orizzontale, da tastiera). `real-stack.spec.ts` prova invece lo stack vero (Vite, gateway, identity, ingestion, NATS, activities, con registrazione e accesso reali), si salta salvo `E2E_REAL=1` e gira **solo a 1280 px** (si salta con una larghezza sotto 768 px); ogni esecuzione aggiunge attività al database di sviluppo. Solo Chromium è provato. Le pagine di accesso hanno i propri test (`auth.spec.ts`, `identity-pages.spec.ts`) con `GET /api/bff/session` e `/api/identity/*` intercettati. *Previsti, non presenti:* collegamento Strava simulato nel browser e pianificazione.
- Il vecchio test del matching nel PoC (`matching.test.ts`) serve da riferimento per i casi da riprodurre lato server.
