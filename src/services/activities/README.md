# activities

Archivio canonico delle attività e delle loro serie temporali.

- **Responsabilità:** salvataggio, aggiornamento e cancellazione di attività, stream, giri e segmenti; API di lettura (elenco con filtri, dettaglio, stream ridotti per i grafici); correzioni manuali.
- **Dati posseduti:** schema `activities` (ruolo `activities_svc`): `activities` (indice univoco `(user_id, source, external_id)` per la deduplicazione; `source_updated_at` è la versione dell'attività nella fonte, nulla per i file), `activity_laps`, `activity_segment_efforts` (sforzi dell'atleta sui segmenti, `ON DELETE CASCADE`), `activity_stream` (hypertable Timescale senza chiave primaria, indice `(activity_id, time)`), `activity_tombstones` (lapidi `(user_id, source, external_id, deleted_at)`), `activity_source_revocations` (marcatori `(user_id, source, revoked_at)`), `inbox`, `outbox` (eventi da pubblicare), `event_clock` (ultimo istante pubblicato per `(user_id, source)`) e `republish_state` (stato della ripubblicazione dello storico, riga unica creata a runtime da `RepublishService`). Le ultime tre tabelle vengono dalla migrazione `AddOutboxAndRepublishState` (le tabelle del servizio sono 11). Dettagli e motivazioni in [ADR 0004](../../../ARCHITECTURE/adr/0004-database-postgres-timescale.md).
- **Pubblica (implementato):** `ActivityStored`, `ActivityUpdated` (payload `ActivitySnapshot`) e `ActivityRemoved` (payload `ActivityRemoved`, non l'`ActivityDeleted` di ingestion che questo servizio consuma) sullo stream `EVENTS`, con subject `activities.activity.stored`, `activities.activity.updated` e `activities.activity.deleted`, tramite outbox e relay (vedi «Pubblicazione degli eventi»).
- **Consuma:** `ActivityImported` (**implementato**, consumatore durevole `activities-activity-imported` sul subject `ingestion.activity.imported`); `ActivityDeleted` (**implementato**, `activities-activity-deleted` su `ingestion.activity.deleted`); `ActivitySourceRevoked` (**implementato**, `activities-activity-source-revoked` su `ingestion.activity-source.revoked`); `UserDeleted` (previsto, non implementato).
- **Origine nel PoC:** `activities.routes.ts`, tabelle attività in `schema.ts`.
- **Stato:** implementati l'importazione di `ActivityImported` (consumatore con inbox e scrittura di attività, giri e stream) e le API di lettura (elenco con filtri, dettaglio con stream ridotto e filtro `externalId`, DEC-017). Con la sincronizzazione Strava ([ADR 0010](../../../ARCHITECTURE/adr/0010-sincronizzazione-strava.md)): aggiornamento di un'attività esistente, segmenti, cancellazione con lapide e purga per fonte (vedi sotto), e `source`, `segments` e filtro `source` nelle API di lettura. Copertura dei requisiti in `agents/pflow/features/strava-sync/coverage.md`. Pubblica gli eventi sulle proprie attività (`ActivityStored`, `ActivityUpdated`, `ActivityRemoved`, vedi sotto; li consuma `analytics`, [ADR 0011](../../../ARCHITECTURE/adr/0011-analisi-e-metriche.md)). Non ancora implementati: il consumo di `UserDeleted` e le correzioni manuali.
- **Host:** `dotnet run --project src/services/activities/src/Metrica.Activities` (il profilo di avvio imposta `ASPNETCORE_ENVIRONMENT=Development`); Kestrel solo su `http://127.0.0.1:5082`, raggiungibile dal web attraverso il gateway (`/api/activities`). Migrazioni e `/openapi/v1.json` solo in `Development`; `/health/ready` controlla solo il database. Autenticazione: `AddServiceAuthentication(ApiAudiences.Activities)`, cioè token JWT firmati da `identity` (sezione `Auth` di `appsettings.Development.json`: `Auth:Issuer` e `Auth:BackchannelAddress`); l'`appsettings` **non** imposta `Dev:UserId`: l'identità fissa esiste solo se `Dev:UserId` è configurato a mano in `Development` (ad esempio con la variabile `Dev__UserId`, vedi `docs/getting-started.md`). Il token deve avere audience `metrica-activities`; dal browser la richiesta passa dal gateway, che richiede la sessione e vi aggiunge il Bearer. Fuori da `Development` ogni richiesta protetta senza token valido risponde 401.

Vedi [`03-data.md`](../../../ARCHITECTURE/03-data.md).

## Consumo di `ActivityImported`

`ActivityImportedHandler` valida l'evento **prima** di toccare il database (`ActivityImportedValidation`: versione e tipo della busta, campi obbligatori, numeri finiti, `Sport` definito, al massimo 100.000 punti, colonne di uguale lunghezza, `SourceUpdatedAt` rappresentabile e segmenti: al massimo 1.000, id esterno di 1-64 caratteri e nome di al massimo 200 senza caratteri di controllo, numeri finiti, piazzamenti da 1 a 32.767): un evento non valido va direttamente in DLQ (`dlq.activities-activity-imported`), senza ritentativi. Poi, nella transazione del consumatore, `INSERT ... ON CONFLICT (user_id, source, external_id) DO NOTHING` e, se la riga è nuova, giri, segmenti e punti (`StreamWriter`, `COPY` binario); se esiste già e il messaggio ha `SourceUpdatedAt` più recente di quello memorizzato (o l'esistente non ne ha), nella stessa transazione aggiorna il riepilogo e sostituisce giri, stream e segmenti (stesso `id` e stesso `created_at`); un messaggio non più recente o senza `SourceUpdatedAt` non cambia nulla (comportamento di sempre per i file); l'`user_id` viene solo dalla busta. Lo stesso evento consegnato due volte produce una sola attività. Opzioni (sezione `Consumers:ActivityImported`: `MaxDeliver`, `AckWaitSeconds`, `BackoffMilliseconds:N`; predefiniti 5, 60 s e 1, 2, 5, 10 s) validate all'avvio; concorrenza 1. Limiti noti: uno `sport` o numeri obbligatori mancanti nell'evento non sono distinguibili da un valore predefinito (`run`, 0); uno stream con 0 punti è accettato (il dettaglio lo gestisce); un messaggio che fallisce di continuo occupa lo slot del consumatore per circa 18 s prima della DLQ. Il comportamento di retry, inbox e DLQ è descritto nel [README di `Messaging`](../../shared/Messaging/README.md).

## Aggiornamento, cancellazione e purga (sincronizzazione Strava)

Contratto: `ActivityImported` (versione 1) ha i campi opzionali `SourceUpdatedAt` e `Segments`; i messaggi dei file non li scrivono e restano validi, i campi sconosciuti sono ignorati. `SourceUpdatedAt` di una attività Strava è l'istante in cui `ingestion` inizia a recuperarla (un solo orologio) ed è la versione con cui si ordinano aggiornamenti, cancellazioni e revoche (DEC-005, DEC-017).

- **Aggiornamento.** Vedi sopra: più recente = sostituzione atomica; stesso istante o più vecchio = nessuna modifica. L'istante è ridotto al microsecondo (la risoluzione di `timestamptz`) prima del confronto, così la riconsegna dello stesso messaggio non è mai «più recente» di sé stessa.
- **Cancellazione.** `ActivityDeletedHandler` (consumatore `activities-activity-deleted`, opzioni `Consumers:ActivityDeleted:*`) cancella l'attività con giri, stream e segmenti e scrive la lapide con `deleted_at` = `OccurredAt` dell'envelope. Cancellare un'attività inesistente scrive solo la lapide; ripetere la cancellazione non cambia nulla; una consegnata in ritardo non fa arretrare la lapide. Un `ActivityImported` con `SourceUpdatedAt` uguale o anteriore alla lapide è ignorato, anche se arriva dopo (anche come aggiornamento). Non tocca altre fonti, altri id esterni né altri utenti.
- **Purga per fonte.** `ActivitySourceRevokedHandler` (consumatore `activities-activity-source-revoked`, opzioni `Consumers:ActivitySourceRevoked:*`) cancella le attività dell'utente con quella fonte il cui `source_updated_at` è nullo o non successivo a `revoked_at` (= `OccurredAt` dell'envelope), con giri, stream e segmenti; un import più recente della revoca (un recupero dopo il ricollegamento) non si tocca anche se la purga arriva in ritardo. Scrive il marcatore `(user_id, source, revoked_at)`, che non torna mai indietro: da lì in poi ogni import con `SourceUpdatedAt` non successivo è ignorato (chiude la corsa con un backlog ancora da consumare). La cancellazione degli stream (ipertabella senza chiave esterna) visita i chunk dell'utente: limite noto (DEC-014).
- **Commutatività.** I tre eventi arrivano da consumatori diversi e possono essere elaborati insieme: ogni gestore prende all'inizio un blocco consultivo di transazione sulla coppia (utente, fonte) (`pg_advisory_xact_lock`), quindi l'esito non dipende dall'ordine. Validazione di `ActivityDeleted` e `ActivitySourceRevoked` (`ActivitySourceEventsValidation`): come per l'import, un evento non valido va in DLQ senza ritentativi; `source` al massimo 32 caratteri (colonna `varchar(32)`).
- **Avvio e migrazioni.** In `Development` le migrazioni si applicano con `MigrateUnderLock` (blocco consultivo di sessione): con più di una migrazione due istanze che partono insieme potevano rieseguire la seconda (`42701`), come in `identity`.

## Pubblicazione degli eventi

`activities` pubblica un evento per ogni modifica **accettata** delle proprie attività, nella stessa transazione della modifica (outbox: `AddOutbox<ActivitiesDbContext>()` e relay `AddOutboxRelay<ActivitiesDbContext>()` di `Metrica.Messaging`, stesse opzioni `Outbox:*` degli altri servizi). Il codice è in `Events/ActivityEventPublisher.cs`; i gestori lo chiamano dopo il blocco consultivo `LockSourceAsync`.

| Evento | Quando | Subject | Payload |
| --- | --- | --- | --- |
| `ActivityStored` | attività nuova | `activities.activity.stored` | `ActivitySnapshot` |
| `ActivityUpdated` | attività sostituita da una versione più recente | `activities.activity.updated` | `ActivitySnapshot` |
| `ActivityRemoved` | attività cancellata, anche dalla purga di una fonte revocata: **uno per attività** | `activities.activity.deleted` | `ActivityRemoved` (id, fonte, id esterno) |

- **Fotografia.** `ActivitySnapshot` si legge dai dati appena scritti nella stessa transazione (attività, giri e stream con `ActivityStreamReader`, fino a 100.000 punti, senza riduzione). Un evento con stream pesa fino a 8 MiB per riga di outbox.
- **Nessun evento per i messaggi ignorati:** lapide o marcatore di revoca non anteriori, versione non più recente, duplicato dell'inbox o della chiave, cancellazione di un'attività inesistente (scrive solo la lapide), purga senza attività. Se la transazione fallisce (rollback) non resta né l'evento né l'aggiornamento dell'orologio.
- **Istante (`OccurredAt`).** È l'orologio di `activities` (`TimeProvider` iniettabile, `TimeProvider.System` in produzione), letto dopo il blocco, **mai** l'istante della busta di `ingestion`. Ridotto al microsecondo e reso strettamente crescente per `(utente, fonte)` per tutti i tipi di evento con la tabella `event_clock`: `max(orologio, ultimo + 1 µs)`, letto e aggiornato nella stessa transazione, sotto il blocco. Quindi un `ActivityRemoved` è sempre più recente dell'`ActivityStored` già pubblicato anche se l'orologio va indietro o l'istante di `ingestion` della cancellazione è anteriore; ogni evento di una purga consuma un istante. La lapide e il marcatore di revoca continuano a usare l'istante della busta in ingresso (regola di ordinamento degli import, invariata).
- **Ids.** Deterministici e distinti da quelli di `ingestion` (`EnvelopeIds.ForActivityStored|ForActivityUpdated|ForActivityRemoved`, derivati anche dall'istante troncato al microsecondo) e scritti con `AddIfAbsentAsync`; sono il `Nats-Msg-Id` che deduplica lo stream.
- **Limite sulla fonte.** `source` di `ActivityImported` è ora al massimo 32 caratteri (come negli eventi di cancellazione e revoca e nelle colonne `event_clock.source`, lapidi e marcatori): un evento con una fonte più lunga va in DLQ alla validazione.
- **Limiti noti.** Nessuna retention dell'outbox (le righe pubblicate restano) né dell'`inbox`; un messaggio che fallisce sempre blocca quelli dopo nell'outbox (limite di `Metrica.Messaging`); una purga grande scrive una riga di outbox per attività nella stessa transazione. `OutboxRelay` e consumatori condividono lo stesso database: il relay parte con l'host (in `Development` anche nei test d'integrazione).

### Ripubblicazione dello storico

Un lavoro in background (`RepublishService`) ripubblica come `ActivityStored` le attività già salvate, così `analytics` ottiene lo storico. È **spento di default**: senza `Republish:Enabled=true` non legge né scrive nulla. Si avvia con la configurazione (variabili d'ambiente `Republish__Enabled=true`, `Republish__Round=1`, oppure user-secrets) e riavviando il servizio; a fine scorrimento si ferma da solo (stato `completed`).

| Chiave | Significato | Predefinito |
| --- | --- | --- |
| `Republish:Enabled` | accende il lavoro | `false` |
| `Republish:Round` | numero del giro, intero ≥ 1; un valore diverso da quello salvato in `republish_state` ricomincia da capo, lo stesso di un giro concluso non fa nulla | `1` |
| `Republish:BatchSize` | attività per lotto (e per transazione), da 1 a 100 | `20` |
| `Republish:MaxBatchBytes` | il lotto termina quando la somma dei payload supera questo valore; il lotto pubblica comunque almeno una attività. Deve essere almeno quanto l'attività più grande (fino a circa 8 MiB), altrimenti ogni lotto contiene una sola attività | `16777216` (16 MiB) |

Le chiavi sconosciute e i valori non validi fanno fallire l'avvio. Per ripetere la ripubblicazione si imposta un `Round` nuovo (gli id degli eventi dipendono dal giro, quindi `analytics` li riceve come nuovi); si può interrompere e riavviare in qualsiasi momento: riprende dal cursore `(last_user_id, last_activity_id)` di `republish_state` (riga unica creata a runtime), senza duplicare nulla nello stesso giro.

- **Ordine.** Le attività si scorrono per `(user_id, id)`. Per ciascuna, sotto il blocco `(utente, fonte)`, si rilegge: se è stata cancellata nel frattempo si salta (e il cursore avanza). `OccurredAt` = `max(orologio, CreatedAt, SourceUpdatedAt, ultimo di event_clock + 1 µs)`, quindi strettamente crescente per `(utente, fonte)` insieme agli eventi normali.
- **Transazione.** Un lotto è una transazione: eventi, `event_clock` e cursore si confermano insieme, dopo un guasto si riprende dall'ultimo lotto confermato. Il lavoro è serializzato anche tra più istanze con un blocco consultivo.
- **Fonti lunghe.** Le righe con `source` oltre 32 caratteri (anteriori al limite) si saltano; a fine giro si registra solo il loro numero.
- **Costo.** Non c'è un indice su `(user_id, id)`: ogni lotto ordina la tabella. Va bene come lavoro una tantum, non da lasciare acceso.

## API di lettura

Tutti gli endpoint richiedono l'autenticazione; l'utente viene solo dal principal (mai da parametri o intestazioni). Un'attività di un altro utente risponde 404 come un id inesistente.

- `GET /activities` — elenco paginato dell'utente, dalla più recente (`startTime` decrescente, poi `id`). Risposta `{ items, page, pageSize, total }`.
- `GET /activities/{id}?maxPoints=` — dettaglio con giri e stream ridotto.

Parametri di query di `GET /activities`, tutti opzionali e validati a mano (valore non valido, vuoto o ripetuto = 400 `ProblemDetails` `urn:metrica:problem:invalid-query`, mai una correzione silenziosa):

| Parametro | Regola | Predefinito |
| --- | --- | --- |
| `sport` | uno tra `run`, `ride`, `swim`, `other` (minuscolo) | nessun filtro |
| `page` | intero ≥ 1 | 1 |
| `pageSize` | intero tra 1 e 100 | 20 |
| `source` | fonte dell'attività: `file` o `strava` (minuscolo), una sola volta; altro valore = 400 | nessun filtro |
| `externalId` | testo, corrispondenza **esatta** e sensibile alle maiuscole (uguaglianza con parametro SQL, mai `LIKE`: `%` e `_` non sono jolly); da 1 a 128 caratteri, senza spazi né caratteri di controllo, una sola volta | nessun filtro |

I filtri si combinano e `total` conta le attività dell'utente che li soddisfano tutti. Nessuna corrispondenza: 200 con `items` vuoto e `total` 0 (non 404). Il filtro `externalId` serve al web per riconoscere in modo esatto un file appena importato (DEC-017); l'unicità è per `(utente, fonte, externalId)`, quindi con più fonti lo stesso identificativo potrebbe restituire più righe (per la fonte `file` l'identificativo è lo SHA-256 esadecimale). I limiti del filtro (da 1 a 128 caratteri, senza spazi) sono volutamente più stretti di quelli dell'importer (256 caratteri, spazi ammessi): lo SHA-256 esadecimale della fonte `file` ha 64 caratteri senza spazi; un identificativo più lungo o con spazi (una fonte futura) si può memorizzare ma non è raggiungibile con il filtro (400), e in quel caso i due limiti vanno riallineati. Il valore ricevuto non compare mai nelle risposte di errore né nei log.

Il documento OpenAPI (`/openapi/v1.json`, solo in Development) descrive `externalId` come stringa opzionale con `maxLength: 128` e `source` come stringa opzionale con enum `file`, `strava`.

**Fonte e segmenti (REQ-022).** Ogni elemento dell'elenco e il dettaglio hanno `source` (`file` o `strava`, mai nullo). Il filtro `source` limita l'elenco a una fonte (200 con `items` vuoto se non c'è nulla) e si combina con `sport`, `externalId`, `page` e `pageSize`. Campi aggiunti, nessuno rimosso: i client esistenti restano compatibili.

## Dettaglio e stream ridotto

`GET /activities/{id}?maxPoints=` restituisce i campi dell'elenco più `movingSeconds`, `summary` (frequenza cardiaca media e massima, potenza e cadenza medie, ciascuna nulla se assente), `laps` e `stream` (formato a colonne, come in `StreamColumns` dei contratti). Il dettaglio ha anche `source` e `segments`: gli sforzi dell'atleta sui segmenti (`externalSegmentId`, `name`, `distanceMeters`, `elapsedSeconds`, `startOffsetSeconds`, `endOffsetSeconds` in secondi dall'inizio dell'attività, `prRank` e `komRank` nulli se non noti), ordinati per posizione nell'attività (inizio, poi fine, poi id per stabilità); lista vuota, mai nulla, se l'attività non ne ha. Nessuna classifica né dato di altri atleti. I segmenti si leggono solo dopo aver trovato l'attività per id **e** utente. Un id inesistente o di un altro utente risponde 404 (`urn:metrica:problem:activity-not-found`).

- `maxPoints`: intero da 2 (il minimo, perché primo e ultimo punto stiano sempre entrambi) a `Activities:MaxStreamPoints` (predefinito 5000, configurabile da 1000 a 100.000, validato all'avvio); predefinito 1000 (REQ-018, AC-011).
- La riduzione avviene **nel database** (`ActivityStreamReader`): `row_number()` e indici a passo costante, con sempre il primo e l'ultimo punto; dal database escono al massimo `maxPoints` righe. Non è LTTB.
- **Ordine tra punti con lo stesso istante** (DEC-018): per `time` e, a parità, per i valori delle colonne (`ASC NULLS LAST`); non è l'ordine del file e non dipende dal layout fisico (non si usa `ctid`).
- Una colonna senza alcun valore nell'attività è `null`; con almeno un valore resta un array (anche se i punti scelti sono tutti nulli); con 0 punti `timeOffsetSeconds` è vuoto.
- Limite noto: `WHERE activity_id = @id` non ha un vincolo su `time` e visita tutti i chunk della hypertable (accettabile ora, da rivedere con molti chunk).

## Test

`dotnet test src/services/activities/tests/Metrica.Activities.Tests`: richiede Docker o Podman avviato (TimescaleDB e NATS veri con Testcontainers, tramite `tests/Metrica.TestInfrastructure`). Si possono filtrare per categoria (`--filter Category=Persistence`, `Consumer`, `Api`, `Upsert`, `Segments`, `Tombstones`, `Purge`, `Events`, `Republish` o `Compatibility`). I test non usano `TRUNCATE`: ogni test usa identificativi nuovi nel database condiviso del contenitore di prova (non in quello di sviluppo). Negli override di configurazione degli host di test usare `UseSetting` e non `ConfigureAppConfiguration` (arriva dopo la costruzione dell'host e viene ignorato, ad esempio per `Dev:UserId` e per `Consumers:*`). Gli scenari che coinvolgono anche `ingestion` e il gateway sono in `tests/Metrica.IntegrationTests`.
