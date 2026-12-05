# contracts

Definizioni **condivise** tra i servizi: buste e payload degli eventi, e poco altro.

Regole:

- Solo **definizioni** (tipi, schemi): nessuna logica, nessun accesso a dati o rete.
- Un evento si può solo **estendere** con campi opzionali; un cambio incompatibile richiede una nuova `version`.
- È l'unico codice che più servizi possono condividere.

Formato: record C# in `Metrica.Contracts` (DEC-005), serializzati con `ContractJson.Options` (camelCase, enum come stringhe minuscole, `null` espliciti). Tipi: `EventEnvelope<T>`, `ActivityImported` (versione 1) con `ActivitySummary`, `LapData`, `StreamColumns` (stream a colonne) e, opzionali, `SourceUpdatedAt` e `Segments` (`SegmentEffortData`, al massimo 1000), `ActivityDeleted` e `ActivitySourceRevoked`, gli eventi di `identity` (`UserRegistered`, `ConnectionLinked`, `ConnectionRevoked`), `Sport`, `EventNames` (nomi di evento, subject e stream `EVENTS`/`DLQ`), `StreamLimits` (massimo 100.000 punti), `ApiAudiences`, `EnvelopeIds` (id di busta deterministici: GUID derivati con SHA-256) e `ActivityContentHash` (hash del contenuto di un'attività, esclusi fonte, id esterno e `SourceUpdatedAt`). L'arrotondamento dei valori dello stream (DEC-012) è un obbligo del produttore (ingestion), non applicato dal contratto. Busta e convenzioni in [`ARCHITECTURE/02-communication.md`](../../../ARCHITECTURE/02-communication.md).

## Eventi

Implementati: `ActivityImported` (versione 1, con i campi opzionali `SourceUpdatedAt` e `Segments` aggiunti per la sincronizzazione Strava senza una versione 2: i messaggi dei file non li scrivono e i consumatori ignorano i campi sconosciuti), `ActivityDeleted` e `ActivitySourceRevoked` di `ingestion` ([ADR 0010](../../../ARCHITECTURE/adr/0010-sincronizzazione-strava.md)) e gli eventi di `identity` (tranne `UserDeleted`). Gli altri sono **previsti** e non hanno ancora una definizione nel progetto.

| Evento | Pubblicato da | Stato |
|---|---|---|
| `UserRegistered`, `ConnectionLinked`, `ConnectionRevoked` | identity | **Implementati** (subject `identity.user.registered`, `identity.connection.linked`, `identity.connection.revoked`; gli ultimi due li consuma `ingestion`) |
| `UserDeleted` | identity | Previsto |
| `ActivityImported` | ingestion | **Implementato** (subject `ingestion.activity.imported`, consumato da activities) |
| `ActivityDeleted`, `ActivitySourceRevoked` | ingestion | **Implementati** (subject `ingestion.activity.deleted` e `ingestion.activity-source.revoked`, consumati da activities) |
| `ActivityStored`, `ActivityUpdated`, `ActivityDeleted` (di activities) | activities | Previsto |
| `MetricsUpdated`, `ThresholdsChanged` | analytics | Previsto |
| `WorkoutMatched`, `PlanChanged` | training-plan | Previsto |

## Test

`dotnet test src/shared/contracts/tests/Metrica.Contracts.Tests` (senza contenitori): serializzazione con `ContractJson.Options`, nomi di eventi e subject, e il caso peggiore di 100.000 punti con tutte le colonne, che deve restare sotto 8 MiB.
