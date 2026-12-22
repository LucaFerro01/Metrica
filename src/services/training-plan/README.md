# training-plan

Programmazione degli allenamenti e confronto con quanto svolto.

- **Responsabilità:** libreria di template, allenamenti a step, calendario (snapshot dei template), piani periodizzati su più settimane con bozza generata, matching tra allenamento pianificato e attività svolta con indicatore di aderenza, Dashboard, esportazione FIT workout e ICS.
- **Dati posseduti:** schema `training_plan` (ruolo `training_plan_svc`): `workout_templates`, `plans`, `calendar_entries`, `activity_facts`, `matches`, `inbox`.
- **Pubblica:** nessun evento. `WorkoutMatched` e `PlanChanged` **non esistono** (DEC-008): nessun servizio li consumerebbe, quindi non ci sono outbox né relay.
- **Consuma:** `ActivityStored`, `ActivityUpdated` e `ActivityRemoved` di `activities`. **Non** consuma `ThresholdsChanged` e `UserDeleted`, che non esistono (la cancellazione dell'account non è realizzata): soglie, zone e TSS svolto si leggono dalle API di `analytics` con il token dell'utente della richiesta.
- **Stato:** implementato ([ADR 0012](../../../ARCHITECTURE/adr/0012-programmazione-e-matching.md); mappa requisito → codice → test in `agents/pflow/features/training-plan/coverage.md`). Il file FIT **non è stato provato su un dispositivo reale**.
- **Origine nel PoC:** `scheduling.routes.ts` e le tabelle `scheduled_workouts`, `workout_steps`, `workout_templates_library` hanno ispirato il disegno; `matching.ts` e il suo test **non sono nel repository**, quindi le regole del matching sono scritte dai requisiti (DEC-013).

## Progetti

| Progetto | Contenuto |
|---|---|
| `src/Metrica.TrainingPlan` | Host (ASP.NET Core minimal API, EF Core/Npgsql, consumatori NATS, client di `analytics`, scrittura FIT con `Garmin.FIT.Sdk`), migrazione `InitialTrainingPlanSchema`, `127.0.0.1:5085` |
| `src/Metrica.TrainingPlan.Core` | Logica **pura** (solo la libreria di base e `Metrica.Analytics.Formulas`, verificato da `CoreDependencyTests`): modello e validazione degli step e dei piani, risoluzione dei target, durata, distanza e carico, punteggio e transizioni del matching, avvisi di coerenza, bozza generata, confronto settimanale, scrittura ICS |
| `tests/Metrica.TrainingPlan.Tests` | Test dell'host con TimescaleDB e NATS veri (Testcontainers: **serve Docker o Podman**) |
| `tests/Metrica.TrainingPlan.Core.Tests` | Test della logica pura |

Il servizio referenzia `Metrica.Analytics.Formulas` (direzione `training-plan → Formulas`, DEC-002): il TSS pianificato di uno step costante usa le stesse formule del TSS svolto.

## API

Tutto dietro il gateway come `/api/training-plan/...` (il prefisso è tolto; sessione, CSRF e audience `metrica-training-plan` con scope `training-plan`). Il servizio ascolta solo su `127.0.0.1:5085`; senza token valido per l'audience ogni percorso è 401, con un token valido un percorso inesistente (o un metodo sbagliato) è 404 e un corpo non JSON su un endpoint con corpo è 415. Il documento OpenAPI è servito solo in `Development` (`/openapi/v1.json`) e genera i tipi del web (`pnpm -C src/web gen:api:training-plan`).

| Endpoint | Note |
|---|---|
| `GET /templates?sport=` | Elenco (al più 500, dal modificato più di recente), filtro facoltativo per sport; durata e distanza senza soglie e senza chiamare `analytics` |
| `POST /templates` | Crea (201, `Location`, `ETag`); al più 500 per utente (409 `limit-exceeded`) |
| `GET /templates/{id}` | Template con step risolti, durata, distanza, carico (TSS) e metodo per step, totali con i flag `partial` e i motivi |
| `PUT /templates/{id}`, `DELETE /templates/{id}` | Richiedono `If-Match`; le voci di calendario già create restano (snapshot) |
| `GET /calendar?from=&to=` | Voci di un intervallo (al più 366 giorni, estremi inclusi) con stato, abbinamento, piano e fase, carico pianificato, totali per giorno e per settimana (lunedì-domenica UTC) |
| `POST /calendar/entries` | Pianifica da un `templateId` (copia) o da un documento; al più 5000 voci per utente |
| `GET/PUT/DELETE /calendar/entries/{id}` | PUT sostituisce titolo, sport e documento (la voce risulta modificata a mano); PUT e DELETE richiedono `If-Match` |
| `POST /calendar/entries/{id}/move`, `.../copy` | Spostare (nello stesso giorno è idempotente, senza nuova versione) e copiare (la copia non è modificata a mano e perde il piano); `If-Match` |
| `GET/PUT/DELETE /calendar/entries/{id}/match` | Stato dell'abbinamento (`none`, `automatic`, `manual`, `dissolved`, `notMatchable`), spiegazione (regola, punteggio, tolleranze, finestra) e aderenza; PUT abbina a mano `{activityId}` (conferma o sostituisce), DELETE scioglie (200 con il corpo); `If-Match` |
| `GET /activities/{activityId}/match` | Abbinamento corrente di un'attività e fino a 50 voci candidate (stesso sport, entro ±3 giorni, non multisport) |
| `GET /plans`, `POST /plans`, `GET/PUT/DELETE /plans/{id}` | Piani (al più 50 per utente, 104 settimane); gli avvisi tornano nella risposta; PUT e DELETE con `If-Match` |
| `POST /plans/draft` | Bozza generata, **non salvata**: solo dai dati della richiesta, con le ipotesi usate; non legge né scrive dati dell'utente |
| `POST /plans/{id}/apply` | Applica o riapplica a una data di inizio (`If-Match`); una transazione, tutto o niente |
| `GET /plans/{id}/comparison` | Confronto settimanale carico pianificato / svolto (400 `plan-not-applied` senza data di inizio) |
| `GET /templates/{id}/export.fit`, `GET /calendar/entries/{id}/export.fit?segment=` | FIT workout |
| `GET /calendar/export.ics?from=&to=` | ICS del calendario (al più 366 giorni) |
| `GET /dashboard` | Settimana corrente, carichi, aderenza, prossimi 5 allenamenti e piano attivo (`no-store`, nessun ETag) |
| `GET /health/live`, `GET /health/ready` | Salute (la prontezza guarda solo il database) |

### Convenzioni

- **Errori:** `application/problem+json` con `type` = `urn:metrica:problem:<codice>`. Validazione: 400 `validation-failed` con `errors[]` (`field`, `type`; i campi del documento iniziano con `document.`), mai il valore ricevuto; corpo illeggibile: 400 `invalid-body` (corpo al massimo 256 KiB); parametri di query: `invalid-query`, `invalid-range`, `range-too-large`. Gli errori inattesi sono sempre un 500 `internal-error` con il solo `traceId`. Codici dei tre gruppi: template e voci (`template-not-found`, `entry-not-found`, `plan-not-found`, `limit-exceeded`, `stored-document-invalid`), abbinamento (`activity-not-found`, `activity-not-candidate` con `reason` `sport-mismatch`, `outside-window` o `multisport`, `no-active-match`), esportazione (`segment-required`, `invalid-segment`, `segment-not-applicable`, `too-many-steps`).
- **Concorrenza:** ogni risorsa modificabile ha una versione intera; le letture danno l'`ETag` (un solo ETag forte **tra virgolette**, ad esempio `"3"`; `*` non è accettato) e PUT, DELETE e le azioni (`move`, `copy`, `apply`, `match`) richiedono `If-Match`: assente 428 `precondition-required`, malformato 400 `invalid-if-match`, superato 409 `version-conflict`. Ordine dei controlli: `If-Match`, corpo, esistenza, versione.
- **Isolamento:** l'utente viene solo dal `sub` del token; una risorsa di un altro utente, o un riferimento a una sua risorsa nel corpo, risponde 404 con gli stessi byte di un id inesistente.
- **Date:** `yyyy-MM-dd`, giorno **UTC**.
- **Degradazione:** se `analytics` non risponde o non ha le soglie, la lettura resta 200: durata e distanza si calcolano comunque, il carico è parziale o assente e un campo `analytics`/`...Reason` dice perché (`no-token`, `timeout`, `unauthorized`, `server-error`, `bad-request`, `not-found`, `network`, `invalid-response`, `thresholds-missing`, `planned-load-unavailable`, `not-computed`). I valori non calcolabili sono `null` con il motivo, mai inventati.
- **Documenti illeggibili:** un documento salvato che non si legge più fa rispondere 500 `stored-document-invalid` (vedi limiti).

### Matching e aderenza

- **Automatico:** un'attività è candidata a un allenamento a sport singolo se ha lo stesso sport, lo stesso giorno UTC e **durata in movimento o distanza** entro ±30% del pianificato; il punteggio è 1 meno lo scarto relativo minore; l'assegnazione è greedy per punteggio decrescente con ordine stabile e uno-a-uno (non massimizza il punteggio totale). Il risultato non dipende dall'ordine né dalla duplicazione degli eventi (`ActivityEventOrderingTests`). Regola `auto-same-day-tolerance`; valori in `MatchingRules` (`Tolerance`, `ManualDayWindow`).
- **Manuale:** stesso sport (mai multisport) e attività entro ±3 giorni UTC. Confermare un automatico lo rende manuale; sostituire scioglie la coppia precedente (`manual-replaced`) e toglie l'attività all'altra voce (`activity-reassigned`); sciogliere (`athlete-dissolved`) non è riproposto in automatico. Un abbinamento manuale non cambia con un `ActivityUpdated`; spostando o modificando la voce resta se sport e finestra reggono, altrimenti si scioglie (`entry-moved`, `sport-changed`).
- **Rimozione dell'attività:** la riga dell'abbinamento (automatica o manuale) è **eliminata**, non sciolta (DEC-024); la voce torna «non svolta» e può avere un nuovo candidato.
- **Multisport:** mai abbinato; la voce risulta `notMatchable` con il motivo `multisport`.
- **Aderenza:** volume (durata e distanza svolte su pianificate, senza tetto) dai fatti locali; carico (TSS svolto su pianificato) con **una** chiamata a lotti ad `analytics` dopo il commit. Se manca un pezzo l'aderenza si riduce al volume con il motivo. Il carico svolto del rapporto in Dashboard è «fino a oggi su pianificato dell'intera settimana»: non è una percentuale di aderenza.

### Piani

Documento `macrociclo → mesocicli (1-6 microcicli) → microcicli (settimane di 7 giorni)` fino a 104 settimane, fasi `base`, `sviluppo`, `picco`, `taper`, `gara`, `recupero` (durate consentite e default in `PhaseDefaults`, **convenzione di progetto**). Il taper di default è un taglio del volume del 50% su 14 giorni, modificabile (al più 21 giorni, riduzione dal 30% al 70%): è una convenzione di allenamento, non una regola né un'indicazione medica. Gli errori di coerenza (buchi, sovrapposizioni, taper che non finisce il giorno della gara, fasi fuori durata) **bloccano** il salvataggio; gli avvisi (aumento di carico oltre il 10% tra settimane consecutive, più di 4 settimane senza scarico, taper sotto i 7 giorni, gara passata) sono convenzioni e **non bloccano**. Con `goal_date` l'ultimo giorno del piano è il giorno della gara (DEC-023). `apply` fissa la data di inizio e genera le voci; riapplicando sostituisce solo le voci del piano future, non abbinate e non modificate a mano.

### Esportazione

- **FIT workout:** `application/octet-stream`, target relativi convertiti in valori assoluti con le soglie **del momento**; uno step non risolto è esportato senza target e l'intestazione `X-Metrica-Export-Warnings` porta i soli codici (`unresolved-target`, `thresholds-missing`, `analytics-unavailable`). Un multisport si esporta un segmento alla volta (`?segment=`, indice da zero tra i segmenti di sport, transizioni escluse). Intestazioni: `Content-Disposition` con nome sanificato (`filename` ASCII e `filename*`), `Cache-Control: no-store`, `X-Content-Type-Options: nosniff`, `ETag` della versione. Limiti: al più 250 step per file (422 `too-many-steps`, limite del servizio), nome del workout 15 byte e note 49 byte (campi FIT da 16 e 50 byte). **Non provato su un dispositivo reale.**
- **ICS:** `text/calendar`, un evento di giorno intero per voce con titolo, descrizione (sport, durata, distanza, carico) e UID stabile (SHA-256), testi sanificati contro l'iniezione di righe e proprietà, nome file fisso `metrica-calendario.ics`.

## Configurazione

In `appsettings.json` (chiavi sconosciute e valori non validi fanno fallire l'avvio, con il nome della chiave e mai il valore):

| Chiave | Predefinito | Significato |
|---|---|---|
| `Kestrel:Endpoints:Http:Url` | `http://127.0.0.1:5085` | Solo `127.0.0.1` |
| `Nats:Url` | `nats://127.0.0.1:4222` | Bus degli eventi |
| `Consumers:ActivityStored`, `:ActivityUpdated`, `:ActivityRemoved` | `AckWaitSeconds` 120 | Opzioni dei consumatori durevoli `training-plan-activity-stored`, `-updated`, `-deleted` (come `ConsumerSettings` di `Metrica.Messaging`) |
| `Plans:SummariesDeadlineSeconds` | 20 | Scadenza complessiva delle chiamate `/summaries` del confronto di un piano (maggiore di 0, al più 300) |
| `Analytics:InternalAddress` | `http://127.0.0.1:5084` | Indirizzo di `analytics` (HTTP o HTTPS assoluto) |
| `Analytics:TimeoutSeconds` | 5 | Timeout per chiamata HTTP (maggiore di 0; nessun massimo). Con `analytics` irraggiungibile ogni richiesta che serve le soglie costa circa 2 s di connessione su Windows |
| `Auth:Issuer`, `Auth:BackchannelAddress` | in `appsettings.Development.json` | Come negli altri servizi |
| `ConnectionStrings:TrainingPlan` | in `appsettings.Development.json` (`training_plan_svc`, password `dev_only_*`) | Fuori da `Development` va fornita dalla configurazione |

Le migrazioni si applicano da sole **solo in `Development`** (`MigrateUnderLock`) e nei test; non si lancia mai `dotnet ef database update`. L'EF Core filtra le categorie di log che porterebbero valori (`Update` e `Query` a `None`, `Database.Command` a `Warning`).

## Eventi

| Evento | Direzione | Note |
|---|---|---|
| `ActivityStored`, `ActivityUpdated`, `ActivityRemoved` | consumati da `activities` | Inbox `(consumer, message_id)`, lock per `(utente, fonte)`, ordine per `OccurredAt` troncato al microsecondo (la cancellazione vince a parità), lapidi; per ogni attività un fatto (id e fonte, sport, inizio, giorno UTC, durate, distanza), lo stream non si conserva. L'applicazione dell'evento e l'aggiornamento degli abbinamenti sono nella stessa transazione |

## Limiti noti

- **Giorno UTC**, nessun fuso per atleta (un'attività a cavallo della mezzanotte UTC appartiene al giorno dell'inizio).
- **Multisport** pianificato ed esportato (un file per segmento) ma mai abbinato.
- **Avvisi di piano** e **default del taper** sono convenzioni, non soglie di sicurezza.
- **Nessun ruolo allenatore**; **nessuna cancellazione dell'account** (`UserDeleted` non esiste): template, voci, piani e abbinamenti restano.
- **FIT non provato su dispositivo reale**; il comportamento dei dispositivi sulle ripetizioni annidate, sui limiti di testo e di step non è verificato.
- **Soglie correnti, non storiche** per il carico pianificato e per i target esportati.
- **Un documento illeggibile** fa rispondere 500 all'intera lettura che lo include (elenco del calendario, Dashboard, esportazione ICS, elenco dei template): la degradazione per riga è rinviata per decisione dell'utente (limite noto, vedi `coverage.md`).
- **Orizzonte di 90 giorni** dei prossimi allenamenti della Dashboard: valore introdotto in T29 e confermato dall'utente il 2026-12-22 (DEC-021).
- **Nessuna retention** dei fatti con lapide, delle righe `dissolved` e dell'`inbox`.
- `HEAD` e `OPTIONS` non sono gestiti sugli endpoint di esportazione.
- Le sessioni aperte prima dell'aggiunta dello scope `training-plan` devono rifare l'accesso.
