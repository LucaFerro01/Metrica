# Ricognizione del sistema (2026-12-28, `c9b591d`)

## Processi
| Servizio | Porta (appsettings) | DB (schema/ruolo, chiave di connessione) | Indirizzi verso altri |
|---|---|---|---|
| gateway | `localhost:5080` | nessuno | cluster YARP `ReverseProxy:Clusters:<nome>:Destinations:primary:Address`; `Auth:BackchannelAddress` |
| identity | `127.0.0.1:5083` | `ConnectionStrings:Identity`, `identity_svc` | NATS |
| ingestion | `127.0.0.1:5081` | `ConnectionStrings:Ingestion`, `ingestion_svc` | `Auth:BackchannelAddress`, `Identity:InternalAddress`, NATS |
| activities | `127.0.0.1:5082` | `ConnectionStrings:Activities` | `Auth:BackchannelAddress`, NATS |
| analytics | `127.0.0.1:5084` | `ConnectionStrings:Analytics` | `Auth:BackchannelAddress`, NATS |
| training-plan | `127.0.0.1:5085` | `ConnectionStrings:TrainingPlan` (da verificare il nome) | `Analytics:InternalAddress`, `Auth:BackchannelAddress`, NATS |

Indirizzi di ascolto: `Kestrel:Endpoints:Http:Url`. NATS: `Nats:Url`. Salute: `/health/live`, `/health/ready` (`ServiceDefaultsExtensions.MapServiceDefaults`).

## Vincoli
- Ogni `Program.cs` usa `ContentRootPath = AppContext.BaseDirectory` e applica `MigrateUnderLock()` solo in `Development`.
- `Auth:BackchannelAddress` e `Identity:InternalAddress`: https o loopback fuori da `Development`. Il gateway e `ingestion` aggiungono `X-Forwarded-Proto: https` solo sul canale http.
- OpenIddict rifiuta richieste non https fuori da `Development`.
- `identity`: `UseForwardedHeaders` (For, Proto) solo da `Identity:TrustedProxies` (soli indirizzi IP, non reti).
- Gateway: nessun `UseForwardedHeaders`; la rotta `identity` imposta `X-Forwarded-*` sui valori visti dal gateway.
- Il gateway blocca i percorsi interni di identity (`InternalPathBlockMiddleware`); chi parla direttamente con identity li vede.
- Chiavi fuori da `Development`: `Identity:SigningKeyPem`, `Identity:EncryptionKeyPem`, `Identity:TokenEncryption:{CurrentKeyId,Keys:<id>}`, `Identity:Gateway:ClientSecret` e `Bff:ClientSecret`, `Identity:Clients:Ingestion:ClientSecret` e `Identity:ClientSecret` (ingestion).
- Mappa: `Gateway:Maps:Directory`.
- Data Protection: nessuna configurazione (cartella predefinita nel profilo dell'utente del processo).
- `tests/Metrica.TestInfrastructure` monta `deploy/postgres/init/01-schemas.sql` e `deploy/nats/nats-server.conf`: non vanno cambiati in modo incompatibile.
- `.gitattributes` fissa LF per `*.sh`, `deploy/**/*.sql`, `deploy/**/*.conf`.
- CI: `.github/workflows/ci.yml` (push su `master` e PR verso `master`).
- PC di sviluppo: il 2026-12-28 il demone Docker non era avviato.
