# contracts

Definizioni **condivise** tra i servizi: buste e payload degli eventi, e poco altro.

Regole:

- Solo **definizioni** (tipi, schemi): nessuna logica, nessun accesso a dati o rete.
- Un evento si può solo **estendere** con campi opzionali; un cambio incompatibile richiede una nuova `version`.
- È l'unico codice che più servizi possono condividere.

Formato: record C# in `Metrica.Contracts` (DEC-005), serializzati con `ContractJson.Options` (camelCase, enum come stringhe minuscole, `null` espliciti). Tipi: `EventEnvelope<T>`, `ActivityImported` (versione 1) con `ActivitySummary`, `LapData`, `StreamColumns` (stream a colonne) e, opzionali, `SourceUpdatedAt` e `Segments` (`SegmentEffortData`, al massimo 1000), `ActivityDeleted` e `ActivitySourceRevoked`, `ActivitySnapshot` e `ActivityRemoved` (eventi di `activities`), gli eventi di `identity` (`UserRegistered`, `ConnectionLinked`, `ConnectionRevoked`), `Sport`, `EventNames` (nomi di evento, subject e stream `EVENTS`/`DLQ`), `StreamLimits` (massimo 100.000 punti), `ApiAudiences`, `EnvelopeIds` (id di busta deterministici: GUID derivati con SHA-256) e `ActivityContentHash` (hash del contenuto di un'attività, esclusi fonte, id esterno e `SourceUpdatedAt`). L'arrotondamento dei valori dello stream (DEC-012) è un obbligo del produttore (ingestion), non applicato dal contratto. Busta e convenzioni in [`ARCHITECTURE/02-communication.md`](../../../ARCHITECTURE/02-communication.md).

## Eventi

Implementati: `ActivityImported` (versione 1, con i campi opzionali `SourceUpdatedAt` e `Segments` aggiunti per la sincronizzazione Strava senza una versione 2: i messaggi dei file non li scrivono e i consumatori ignorano i campi sconosciuti), `ActivityDeleted` e `ActivitySourceRevoked` di `ingestion` ([ADR 0010](../../../ARCHITECTURE/adr/0010-sincronizzazione-strava.md)), gli eventi di `identity` (tranne `UserDeleted`) e gli eventi di `activities` (`ActivityStored`, `ActivityUpdated`, `ActivityRemoved`, pubblicati con outbox e consumati da `analytics`, [ADR 0011](../../../ARCHITECTURE/adr/0011-analisi-e-metriche.md)). Gli altri sono **previsti** e non hanno ancora una definizione nel progetto.

| Evento | Pubblicato da | Stato |
|---|---|---|
| `UserRegistered`, `ConnectionLinked`, `ConnectionRevoked` | identity | **Implementati** (subject `identity.user.registered`, `identity.connection.linked`, `identity.connection.revoked`; gli ultimi due li consuma `ingestion`) |
| `UserDeleted` | identity | Previsto |
| `ActivityImported` | ingestion | **Implementato** (subject `ingestion.activity.imported`, consumato da activities) |
| `ActivityDeleted`, `ActivitySourceRevoked` | ingestion | **Implementati** (subject `ingestion.activity.deleted` e `ingestion.activity-source.revoked`, consumati da activities) |
| `ActivityStored`, `ActivityUpdated` | activities | **Implementati** (subject `activities.activity.stored` e `activities.activity.updated`; stesso payload `ActivitySnapshot`: id di `activities`, fonte (al massimo 32 caratteri), id esterno, sport, inizio, durate, distanza, dislivello, sintesi, giri, stream a colonne con altitudine, `SourceUpdatedAt`; il tipo sta in `EventEnvelope.Type`, non esiste un record separato; consumati da analytics) |
| `ActivityRemoved` | activities | **Implementato** (subject `activities.activity.deleted`; payload: id di `activities`, fonte, id esterno; è distinto da `ActivityDeleted` di `ingestion`; uno per attività cancellata, anche per purga; consumato da analytics) |
| `MetricsUpdated`, `ThresholdsChanged` | analytics | Non esistono (`analytics` non pubblica eventi; previsti dal disegno iniziale, non decisi) |
| `WorkoutMatched`, `PlanChanged` | training-plan | Non esistono (`training-plan` non pubblica eventi, DEC-008 della feature `training-plan`, [ADR 0012](../../../ARCHITECTURE/adr/0012-programmazione-e-matching.md)); consuma `ActivityStored`, `ActivityUpdated` e `ActivityRemoved` |

### Identificatori degli eventi di `activities`

Lo stream `EVENTS` deduplica per `Nats-Msg-Id` su tutti i subject: gli id di `activities` hanno `kind` propri (`EnvelopeIds.ForActivityStored|ForActivityUpdated|ForActivityRemoved` e `ForActivityRepublished`, con numero di giro) e non coincidono mai con quelli di `ingestion`, anche per la stessa attività e lo stesso istante. L'istante entra nel calcolo troncato al microsecondo (la precisione di `timestamptz`), così l'id coincide con quello ricalcolato da un valore riletto dal database. L'ordine tra eventi è dato da `OccurredAt` della busta, non dall'id: `activities` lo rende strettamente crescente per `(utente, fonte)` e `analytics` applica un evento solo se è più recente dell'ultimo applicato per la chiave `(utente, fonte, id esterno)`. Audience dell'API di `analytics`: `ApiAudiences.Analytics` (`metrica-analytics`).

## Test

`dotnet test src/shared/contracts/tests/Metrica.Contracts.Tests` (senza contenitori): serializzazione con `ContractJson.Options`, nomi di eventi e subject, e il caso peggiore di 100.000 punti con tutte le colonne, che deve restare sotto 8 MiB.
