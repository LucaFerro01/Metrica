# 03 · Dati

## Scelta di base

**PostgreSQL con l'estensione TimescaleDB**, un'unica istanza in sviluppo con **uno schema per servizio** (ADR [0004](adr/0004-database-postgres-timescale.md)).

- Dati relazionali (utenti, template, calendario) e serie temporali (stream delle attività) nello stesso motore.
- Ogni servizio ha un **proprio utente di database** con permessi solo sul proprio schema: l'isolamento è imposto dal database, non solo dalla disciplina.
- In produzione lo stesso schema logico può restare su una sola istanza o essere spostato su istanze separate senza cambiare il codice: ogni servizio usa la propria stringa di connessione.

## Cosa va dove

| Servizio | Schema | Tipo di dati principali |
|---|---|---|
| `identity` | `identity` | Utenti, autorizzazioni e token OIDC (`oidc_*`), collegamenti Strava con token cifrati, `outbox` (*realizzato*; le sessioni del browser stanno in memoria nel gateway, non nel database) |
| `ingestion` | `ingestion` | Registro dei caricamenti, stato di sincronizzazione Strava, coda di lavoro, eventi del webhook, `outbox` e `inbox` (*realizzati*); file grezzi (previsti, non conservati) |
| `activities` | `activities` | Attività (relazionale), **stream (hypertable Timescale)**, giri, segmenti (sforzi dell'atleta), lapidi e marcatori di revoca, `inbox`, `outbox`, `event_clock` e `republish_state` (*realizzati*) |
| `analytics` | `analytics` | Copia compatta delle attività (stream come array), profilo atleta con storico, zone e costanti di carico, metriche e record per attività, proposte di soglia, lavori di ricalcolo, lapidi, `inbox` (*realizzati*); carico giornaliero, CTL/ATL/TSB e riepiloghi **non** sono tabelle: si calcolano in lettura |
| `training-plan` | `training_plan` | Template (`workout_templates`), voci del calendario (`calendar_entries`), piani (`plans`), fatti sulle attività (`activity_facts`) ed esiti del matching (`matches`), `inbox` (*realizzati*); gli step e la struttura dei piani stanno in documenti JSONB, non in tabelle; nessun `outbox` |

Il servizio che **pubblica** eventi ha la tabella `outbox` e quello che **consuma** ha la tabella `inbox` (id dei messaggi già elaborati) per l'affidabilità descritta in [02-communication.md](02-communication.md): oggi `ingestion`, `identity` e `activities` hanno `outbox` (`training-plan` no: non pubblica eventi); `activities`, `ingestion`, `analytics` e `training-plan` hanno `inbox` (quella di `ingestion` serve ai consumatori degli eventi di collegamento). Né l'`outbox` né l'`inbox` hanno retention. Lo schema reale dello scheletro (tabelle, indici, ruoli, permessi per le hypertable) è nell'[ADR 0004](adr/0004-database-postgres-timescale.md).

### Schema `identity`

Ruolo `identity_svc`, migrazioni `InitialIdentitySchema` e `AddStravaConnectionStatus` (EF Core, `snake_case`, tabella di cronologia nello schema `identity`; si applica solo all'avvio in `Development` e nei test). Dettagli e colonne nel [README di `identity`](../src/services/identity/README.md) e in [ADR 0009](adr/0009-autenticazione-identity-openiddict.md) (DEC-013).

| Tabella | Contenuto |
|---|---|
| `users` | ASP.NET Core Identity (`IdentityUserContext<AppUser, Guid>`, **senza ruoli**) con `display_name` e `created_at`; `user_name` = id utente in formato "D" (mai l'email); email e password facoltative (un account nato da Strava non ha né l'una né l'altra: indice univoco su email normalizzata che ammette più nulli); `RequireUniqueEmail` falso, unicità garantita dal controllo applicativo e dall'indice |
| `user_claims`, `user_logins`, `user_tokens` | Identity; il collegamento Strava vive in `user_logins` (provider `Strava`, chiave = id atleta) |
| `oidc_applications`, `oidc_authorizations`, `oidc_scopes`, `oidc_tokens` | OpenIddict.EntityFrameworkCore, chiave `Guid`, nessuna colonna aggiunta; chiavi estere `NO ACTION` (la revoca è un `UPDATE`, un'eventuale potatura deve cancellare prima i token); crescono senza potatura |
| `strava_connections` | `user_id` (chiave ed estera → `users`, cascata), `athlete_id` univoco, `access_token_enc` e `refresh_token_enc` (AES-256-GCM), `key_id`, `expires_at`, `scope`, `linked_at`, `status` (`active` \| `reauth_required`, predefinito `active`, migrazione `AddStravaConnectionStatus`); tutte `NOT NULL`. Il rifiuto definitivo del rinnovo, o `POST /internal/strava/deauthorized`, porta a `reauth_required` (con quest'ultimo i token cifrati si cancellano) |
| `outbox` | Come in `ingestion`, con indice parziale |

Le tabelle hanno `ToTable` espliciti perché la convenzione `snake_case` darebbe nomi diversi (`open_iddict_*`). Il segreto del client `metrica-gateway` si conserva solo come hash. Le chiavi di cifratura dei token **non** stanno nel database: configurazione o, in sviluppo, file fuori dal repository.

### Schema `ingestion` (sincronizzazione Strava)

Ruolo `ingestion_svc`, migrazioni `InitialIngestionSchema` e `AddStravaSyncSchema` (sei tabelle nuove, nessun `DROP` in `Up`; `MigrateUnderLock` in Development). Dettagli e comportamento nel [README di `ingestion`](../src/services/ingestion/README.md) e in [ADR 0010](adr/0010-sincronizzazione-strava.md). Nessuna tabella di `ingestion` contiene token Strava, corpi di webhook, nomi di attività o coordinate.

| Tabella | Contenuto |
|---|---|
| `sync_jobs` | Coda durevole dei lavori (`backfill_page`, `activity_fetch`, `activity_delete`, `webhook_event`): `kind`, `payload` (solo identificativi), `priority` (webhook sopra il recupero storico), `state` (`queued`, `running`, `succeeded`, `failed`, `cancelled`), `attempts`, `next_attempt_at`, `locked_until` (lease; prenotazione con `FOR UPDATE SKIP LOCKED`), `dedup_key` (indice univoco parziale tra i soli lavori `queued`), `sync_id`, `user_id` (nullo per i lavori del webhook), `last_error_code` (solo un codice o il tipo dell'eccezione) |
| `strava_sync_state` | Una riga per utente: `status` (`not_started`, `running`, `completed`, `error`, `revoked`), `error_code` (`reauth-required`, `missing-scope`, `backfill-failed`), `sync_id`, finestra (`window_start`, `window_end`), `next_page`, `found_count`, `imported_count`, `failed_count`, `last_connection_event_at` (ordina `ConnectionLinked` e `ConnectionRevoked`), `last_synced_at`, `updated_at`. Su questa riga si prende il lock prima di toccare `sync_jobs` |
| `strava_activity_state` | `(user_id, external_id)`: hash SHA-256 dell'ultimo contenuto pubblicato e `published_at`; cancellata alla revoca e alla cancellazione dell'attività |
| `strava_rate_usage` | Riga unica (limiti **per applicazione**, non per utente): utilizzo e limite delle finestre di 15 minuti e giornaliera, `paused_until`; alimentata dalle intestazioni `X-RateLimit-*` di Strava |
| `webhook_events` | Un evento ricevuto: `dedup_key` univoca (`object_type:object_id:aspect_type:event_time`, con suffisso `:deauthorized` per la revoca), `owner_id`, `object_type`, `object_id`, `aspect_type`, `event_time`, `received_at`, `processed_at`; mai il corpo né i campi di `updates`. Nessuna retention |
| `inbox` | `(consumer, message_id)` per i consumatori `ingestion-connection-linked` e `ingestion-connection-revoked`; senza pulizia |

L'isolamento è imposto dal database: `ingestion_svc` non legge né scrive gli schemi `identity` e `activities` (errore `42501`, matrice 3×3 provata anche per le tabelle nuove). Le migrazioni di tutta la feature sono esattamente tre (`identity`, `activities`, `ingestion`), ciascuna approvata dall'utente prima di essere scritta, e un test lo verifica.

### Schema `activities`: aggiornamento, segmenti, lapidi

Migrazione `AddActivityUpdateAndSegments` (compatibile all'indietro: una colonna nullable e tre tabelle).

| Elemento | Contenuto |
|---|---|
| `activities.source_updated_at` | Versione dell'attività nella fonte (nulla per i file); per Strava è l'istante UTC in cui `ingestion` ha iniziato il recupero. Un messaggio è «più recente» solo se maggiore (confronto al microsecondo) |
| `activity_segment_efforts` | Sforzi dell'atleta sui segmenti: `activity_id` (chiave estera, `ON DELETE CASCADE`), `external_segment_id`, `name`, `distance_meters`, `elapsed_seconds`, `start_offset_seconds`, `end_offset_seconds`, `pr_rank`, `kom_rank`. Nessuna classifica né dato di altri atleti |
| `activity_tombstones` | `(user_id, source, external_id, deleted_at)`: un import con `SourceUpdatedAt` uguale o anteriore a `deleted_at` è ignorato (cancellazione prima della creazione) |
| `activity_source_revocations` | `(user_id, source, revoked_at)`: monotono; la purga cancella le attività della fonte con `source_updated_at` nullo o ≤ `revoked_at` e ogni import non successivo è ignorato |

La cancellazione degli stream (hypertable senza chiave esterna) visita tutti i chunk dell'utente: è il limite noto della purga per fonte.

### Schema `activities`: pubblicazione degli eventi

Migrazione `AddOutboxAndRepublishState` ([ADR 0011](adr/0011-analisi-e-metriche.md); tre tabelle nuove, nessun `DROP` in `Up`, `Down` che le elimina). Il numero di tabelle di `activities` passa da 8 a 11.

| Tabella | Contenuto |
|---|---|
| `outbox` | Come in `ingestion` e `identity` (mappatura `ApplyOutbox()` di `Metrica.Messaging`): `id` (= id della busta = `Nats-Msg-Id`), `subject`, `type`, `payload`, `created_at`, `published_at`, `attempts`, `last_error`, indice parziale `ix_outbox_unpublished`. Una riga può pesare fino a 8 MiB (stream completo); nessuna retention |
| `event_clock` | `(user_id, source)` e `last_occurred_at`: ultimo `OccurredAt` pubblicato per `(utente, fonte)`; rende l'istante degli eventi strettamente crescente (`max(orologio, ultimo + 1 µs)`) anche se l'orologio va indietro, dopo una cancellazione e nella ripubblicazione. Letta e aggiornata nella stessa transazione, sotto il lock `(utente, fonte)` |
| `republish_state` | Riga unica (`id` smallint): `round`, `status`, cursore `(last_user_id, last_activity_id)`, `updated_at`; stato del lavoro di ripubblicazione dello storico (`Republish:*`) |

### Schema `analytics`

Ruolo `analytics_svc`, migrazione `InitialAnalyticsSchema` (dieci tabelle, nessun `DROP`, `Down` che le elimina; `MigrateUnderLock` in Development; EF Core `snake_case`). Dettagli e motivazioni in [ADR 0011](adr/0011-analisi-e-metriche.md) e nel [README di `analytics`](../src/services/analytics/README.md). Ogni tabella con dati dell'utente ha `user_id` e ogni query è filtrata per l'utente del token.

| Tabella | Contenuto |
|---|---|
| `activities` | Copia compatta: `id` (di `analytics`), `user_id`, `source`, `external_id`, `activity_id` (id in `activities`, per i collegamenti), sport, inizio, durate, distanza, dislivello, FC e potenza medie e massime, cadenza media, `laps` (jsonb), le colonne dello stream come array `double precision[]` (`time_offset_seconds`, `heart_rate`, `power_watts`, `speed_mps`, `latitude`, `longitude`, `altitude_meters`), `source_updated_at`, `last_event_at` (l'ultimo `OccurredAt` applicato). Indici: univoco `(user_id, source, external_id)`, `(user_id, start_time)`, `(user_id, activity_id)` |
| `activity_tombstones` | `(user_id, source, external_id, deleted_at)`: la cancellazione non è annullata da un evento più vecchio |
| `inbox` | `(consumer, message_id)` per `analytics-activity-stored`, `-updated`, `-deleted`; senza pulizia |
| `profile_values` | Profilo con storico: `kind` (`hr_max`, `hr_rest`, `ftp`, `run_threshold_pace`, `css`, `weight`, `height`, `birth_date`, `sex`), `valid_from` (data), `value_number` (FC in bpm, FTP in W, ritmo e CSS in m/s, peso in kg, altezza in cm) o `value_text` (data di nascita ISO, sesso); univoco `(user_id, kind, valid_from)`; al massimo 1000 valori per `(utente, tipo)`. **Dati sulla salute** |
| `zone_overrides` | `(user_id, metric)` con `boundaries` (limiti sostituiti dall'atleta per `hr`, `power`, `run_pace`, `swim_pace`) |
| `load_settings` | Per utente, `ctl_days` e `atl_days` (predefiniti 42 e 7, interi 1-365) |
| `activity_metrics` | Una riga per attività (chiave ed estera → `activities.id`, cascata): `algorithm_version`, `computed_at`, `day` (giorno UTC), sport, `tss` con `tss_method`, `normalized_power`, `intensity_factor`, `pace_per_100m`, campioni per le stime (`vo2max_sample` con metodo, `energy_kj` con metodo), `zone_seconds`, `omitted` e `anomalies` (jsonb). Indice `(user_id, day)`; **nessun** indice su `algorithm_version` |
| `best_efforts` | Record per attività: `(activity_id, kind, window_key)`, `sport`, `value`; chiave estera → `activities.id` (cascata); indice `(user_id, kind, window_key)`; senza colonna di versione |
| `threshold_proposals` | Proposte di soglia: `kind`, `value_number`, `basis` (jsonb di codici e numeri), `basis_hash`, `confidence`, `status` (`pending`, `confirmed`, `rejected`, `superseded`); univoco `(user_id, kind, basis_hash)` |
| `recompute_jobs` | Coda dei ricalcoli: `reason` (`profile:<tipo>`, `zones:<metrica>`, `algorithm-version`), `from_date` e `to_date` (giorni UTC inclusi, nulli = illimitato), `algorithm_version`, `state` (`queued`, `running`, `completed`, `failed`), cursore `(cursor_start_time, cursor_activity_id)`, `processed_count`; indice `(user_id, state)`. Il lease non ha colonne: `running` e `updated_at` |

L'isolamento è imposto dal database: `analytics_svc` non legge né scrive `identity`, `ingestion` né `activities`, e gli altri ruoli non toccano `analytics` (errore `42501`, provato per tutte le coppie in `SchemaIsolationTests`). Le migrazioni della feature sono esattamente due (`activities` e `analytics`), ciascuna approvata dall'utente prima di essere scritta, e un test lo verifica.

### Schema `training_plan`

Ruolo `training_plan_svc`, migrazione `InitialTrainingPlanSchema` (sei tabelle, undici indici, tre chiavi esterne; `Down` che elimina le tabelle; approvata dall'utente prima di essere scritta e mai applicata con `dotnet ef database update`: si applica da sola solo in Development con `MigrateUnderLock`, e nei test; EF Core `snake_case`). Dettagli e motivazioni in [ADR 0012](adr/0012-programmazione-e-matching.md) e nel [README di `training-plan`](../src/services/training-plan/README.md). Ogni tabella con dati dell'utente ha `user_id` obbligatorio e ogni query passa da `ForUser`: l'isolamento tra utenti è una convenzione del codice, provata da test su ogni endpoint, non un filtro globale del modello. Il «giorno» è il giorno UTC. Nessun dato dell'atleta oltre a ciò che inserisce o a ciò che arriva negli eventi (nessuno stream).

| Tabella | Contenuto |
|---|---|
| `workout_templates` | Template: `user_id`, `name`, `sport` (`run`, `ride`, `swim`, `multisport`, con CHECK), `description`, `document` (albero degli step, JSONB come testo), `schema_version`, `version` (concorrenza), `created_at`, `updated_at`. Indici `(user_id, sport)` e `(user_id, updated_at)` |
| `plans` | Piani: `user_id`, `name`, `sport` (CHECK come sopra), `goal_name`, `goal_date`, `start_date` (derivate dal documento), `document` (macrociclo, mesocicli, microcicli), `schema_version`, `version`, date. Indice `(user_id)` |
| `calendar_entries` | Voci (snapshot del template): `user_id`, `day` (UTC), `sport`, `title`, `document`, `schema_version`, `plan_id` (chiave estera → `plans`, `ON DELETE SET NULL`) e `phase` se generata da un piano, `edited_by_user`, `version`, date. Indici `(user_id, day)` e `(plan_id)` |
| `activity_facts` | Fatti sulle attività: `user_id`, `source`, `external_id`, `activity_id` (id in `activities`), `sport` (`run`, `ride`, `swim`, `other`), `start_time`, `day`, `moving_seconds`, `elapsed_seconds`, `distance_meters`, `last_event_at` (ultimo `OccurredAt` applicato), `deleted_at` (lapide). Univoco `(user_id, source, external_id)`; indici `(user_id, day, sport)` e `(activity_id)` |
| `matches` | Esiti del matching: `user_id`, `calendar_entry_id` (→ `calendar_entries`, cascata), `activity_fact_id` (→ `activity_facts`, cascata), `state` (`automatic`, `manual`, `dissolved`, con CHECK), `dissolved_reason` (testo libero, senza CHECK), `score`, date. Univoci parziali sugli abbinamenti attivi (`state IN ('automatic', 'manual')`): al più uno per voce e al più uno per attività; univoco `(calendar_entry_id, activity_fact_id)` anche per i `dissolved` |
| `inbox` | `(consumer, message_id)` per `training-plan-activity-stored`, `-updated`, `-deleted`; senza pulizia |

I documenti hanno un'integrità interna garantita dal codice (`WorkoutValidator`, `PlanValidator`) e non dal database; ognuno porta `schema_version` (oggi 1). L'isolamento tra servizi è imposto dal database: `training_plan_svc` non legge né scrive gli altri schemi e gli altri ruoli non toccano `training_plan` (errore `42501`, provato in `SchemaIsolationTests.Ac022_TrainingPlanRoleIsIsolated_InBothDirections`); l'inventario delle migrazioni dei servizi comprende `InitialTrainingPlanSchema`. Limiti: i fatti con lapide e le righe `dissolved` non vengono mai ripuliti, e un documento salvato che non si legge più fa rispondere 500 alle letture che lo includono.

## Serie temporali

Gli stream (un campione ogni 1–few secondi per tempo, posizione, FC, potenza, ecc.) sono la parte più voluminosa.

- **Hypertable** `activities.activity_stream`, partizionata sulla colonna `time` (impostazioni predefinite di Timescale), **senza chiave primaria** (una chiave deve includere `time`: si usa l'indice non univoco `(activity_id, time)`); i punti si scrivono con `COPY` binario nella transazione del consumatore. *Realizzato nello scheletro.*
- **Compressione** nativa di Timescale sui dati più vecchi **[Ipotesi]**: non è configurata.
- **Downsampling per la lettura** *(realizzato)*: `GET /activities/{id}?maxPoints=` restituisce al massimo `maxPoints` punti (predefinito 1000, minimo 2, massimo `Activities:MaxStreamPoints`, predefinito 5000), sempre con il primo e l'ultimo, scelti **nel database** a passo costante con `row_number()` (dal database escono al massimo `maxPoints` righe). **Non** è un algoritmo come LTTB: LTTB resta un'**[Ipotesi]** da valutare quando arriveranno i grafici (DEC-018 e ADR 0004 per i dettagli).
- **Ordine tra punti allo stesso istante** (DEC-018): per `time` e, a parità di istante, per i valori delle colonne (`ASC NULLS LAST`); non è l'ordine del file e non dipende dal layout fisico (non si usa `ctid`). Se in futuro l'ordine di scrittura dovesse contare serve una colonna `seq` con una migrazione.
- **Filtro `externalId`** (DEC-017): uguaglianza esatta tra le attività dell'utente, senza un indice dedicato oltre all'indice univoco `(user_id, source, external_id)`.
- Aggregati continui (*continuous aggregates*) per riepiloghi di periodo, dove servono **[Ipotesi]**: non esistono. `analytics` non usa le hypertable: tiene lo stream come array per attività (compresso da TOAST) e calcola carico, CTL/ATL/TSB e riepiloghi in lettura da `activity_metrics` (una riga per attività, indice `(user_id, day)`), senza tabelle materializzate.

## Accesso ai dati in C#

**Deciso** ([ADR 0004](adr/0004-database-postgres-timescale.md), DEC-003): **EF Core** per tabelle, indici, outbox/inbox e migrazioni; **SQL diretto con Npgsql** (stesso servizio, stessa connessione del `DbContext`) per i due percorsi in cui serve controllo: `COPY` binario per scrivere gli stream e query parametrizzata per leggerli ridotti. Dapper non è usato. Nomi di tabelle e colonne in `snake_case` (`EFCore.NamingConventions`). `analytics` segue la stessa regola: EF Core per tabelle e migrazioni e SQL parametrizzato per gli upsert (proposte di soglia, ricalcolo), senza `COPY` perché gli stream sono array in una riga.

## Migrazioni

- Ogni servizio possiede e applica le proprie migrazioni.
- Le migrazioni sono **compatibili all'indietro** (si aggiunge, non si rimuove in un solo passaggio), così una versione nuova e una vecchia possono convivere durante un rilascio.
- In sviluppo si applicano all'avvio (solo con ambiente `Development`; altrove l'avvio non tocca lo schema); in produzione con il sottocomando `migrate`, eseguito da un contenitore `*-migrate` prima di avviare ciascun servizio ([ADR 0014](adr/0014-deploy-casalingo.md)).
- La migrazione dell'hypertable contiene un passo SQL scritto a mano (`create_hypertable`) che EF non genera: va riaggiunto se la migrazione si rigenera. Lo script di inizializzazione di PostgreSQL (`deploy/postgres/init/01-schemas.sql`) gira solo alla prima creazione del volume: dopo una modifica serve `down -v` (vedi [05-infrastructure.md](05-infrastructure.md)).

## Identificatori e tempo

- Identificatori **UUID** generati dal servizio proprietario. **[Ipotesi]** v7 dove disponibile, ordinabili nel tempo: nello scheletro solo l'id di `uploads` è v7 (`Guid.CreateVersion7()`); l'id della busta e quello delle attività sono `Guid.NewGuid()` (v4).
- Tutti gli istanti in **UTC**; il fuso orario dell'utente si applica solo in presentazione. In `analytics` il «giorno» (carico giornaliero, settimane lunedì-domenica, mesi) è **sempre il giorno UTC**: non c'è un fuso per atleta (limite dichiarato in [ADR 0011](adr/0011-analisi-e-metriche.md)).
- Unità interne in **SI** (metri, secondi, watt, m/s); conversioni (km/h, min/km, miglia) solo in presentazione.

## Dati personali

Posizione GPS, frequenza cardiaca e peso sono dati sensibili. Regole in [06-security.md](06-security.md): cifratura dei token (realizzata per quelli di Strava), cancellazione su `UserDeleted` (prevista, non realizzata: oggi l'account non si cancella), backup con la stessa politica di conservazione. Con `analytics` i **dati sulla salute** (peso, altezza, data di nascita, sesso, frequenze e soglie, in `profile_values`) e una copia dello stream (FC, potenza, posizione) stanno in un secondo schema: non sono cifrati a riposo oltre ciò che fa il database, non compaiono in log, tracce, messaggi di errore né eventi, e **non hanno un canale di cancellazione** finché non esiste `UserDeleted`.

## Backup

**Realizzato** il dump **manuale** con `deploy/scripts/backup.sh` e il ripristino con `restore.sh` (provati con dati sintetici da `deploy/tests/backup.sh`, mai su Linux): vedi [`docs/deploy.md`](../docs/deploy.md#11-backup-e-ripristino). Dump periodici, conservazione limitata e cifratura restano **[Ipotesi]**.
