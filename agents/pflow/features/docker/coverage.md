---
schema_version: 1
kind: coverage
feature: docker
updated_at: 2026-12-29
---

# Copertura: Docker e deploy sul server di casa

Esito di ogni `REQ-*` e `AC-*` di `requirements.md`. **Come leggere gli esiti:**

- **coperto**: realizzato e verificato dalle prove indicate, su Docker Desktop (Windows) con dati sintetici.
- **parziale**: realizzato, ma con una parte non provata o un limite dichiarato.
- **non provato**: realizzato, mai eseguito.

Le prove `*.sh` sono in `deploy/tests/`. Nessuna è mai stata eseguita su un server Linux.

## Verifica finale (2026-12-29)

- `dotnet build Metrica.slnx -warnaserror`: pulita.
- `dotnet test` (con `Sync__Enabled=false`): 13 progetti, 5514 test, 0 falliti.
- Web: lint e build puliti. Test 1728/1728 da soli; in coda al resto della verifica 2 erano andati in timeout (20 s) per il carico. Il branch non modifica `src/web`.
- `images.sh`, `caddy.sh`, `secrets.sh`, `smoke.sh`, `backup.sh`: tutti con codice 0.

## Requisiti

| REQ | Implementazione | Prova | Esito |
|---|---|---|---|
| REQ-001 immagini dei servizi | `service.Dockerfile` | `images.sh` | coperto |
| REQ-002 web in Caddy | `web.Dockerfile`, `Caddyfile` | `caddy.sh` | coperto |
| REQ-003 compose di produzione, sviluppo invariato | `compose.prod.yaml` | `smoke.sh`, confronto col master | coperto |
| REQ-004 solo 80 e 443 | porte solo su `caddy` | `smoke.sh` | parziale: su Linux gli IP dei contenitori restano raggiungibili dal server stesso |
| REQ-005 versioni fissate | digest e nomi completi | `smoke.sh` | parziale: Podman non provato |
| REQ-006 riavvio e ordine | `restart`, `depends_on` | `smoke.sh` | parziale: riavvio del server non provato |
| REQ-007 persistenza | volumi, CA nei segreti | `smoke.sh` (down e up) | coperto |
| REQ-008 HTTPS e CA locale | `Caddyfile` | `caddy.sh`, `smoke.sh` | parziale: nessun browser o telefono vero |
| REQ-009 indirizzi dal nome | variabili del compose | `smoke.sh` (`redirect_uri`) | coperto |
| REQ-010 HTTPS interno verso identity | porta 8443, `SSL_CERT_DIR` | `smoke.sh` | parziale: Strava vero non provato |
| REQ-011 proxy attendibili | `TrustedProxies` | test unitari, `smoke.sh` | parziale: IP reale del client non visto su un server |
| REQ-012 percorsi interni | gateway, Caddy | `smoke.sh` | coperto |
| REQ-013 segreti su file | secrets del compose | `smoke.sh` (matrice) | coperto |
| REQ-014 generazione dei segreti | `init-secrets` | `secrets.sh` | coperto |
| REQ-015 password dei ruoli | `02-role-passwords` | `secrets.sh` | coperto |
| REQ-016 segreto mancante, nessun segreto nei log | `SecretFiles`, comandi | test unitari, `smoke.sh` | coperto |
| REQ-017 comando di migrazione | `migrate` | `MigrateCommandTests`, `smoke.sh` | coperto |
| REQ-018 dump e ripristino | `backup.sh`, `restore.sh` | `backup.sh` | parziale: Linux non provato |
| REQ-019 aggiornamento e ritorno | `docs/deploy.md` §10 | solo lettura | non provato |
| REQ-020 mappa | montaggio `/maps` | `smoke.sh` (file sintetico) | parziale: estratto vero non provato |
| REQ-021 tunnel ngrok | profilo `ngrok`, porta 8081 | `caddy.sh`, `smoke.sh` | parziale: tunnel vero non provato |
| REQ-022 Strava opzionale | segreti vuoti, `Sync__Enabled` | `smoke.sh` | parziale: Strava vero non provato |
| REQ-023 CI e GHCR | `ci.yml` | sintassi YAML | non provato: il workflow non è mai girato |
| REQ-024 prova in CI | job `images` | sintassi YAML | non provato |
| REQ-025 documentazione | `deploy.md`, ADR 0014, README, `ARCHITECTURE/` | revisione indipendente | coperto (i comandi della guida non sono stati eseguiti tutti) |

## Scenari di accettazione

| AC | Prova | Esito |
|---|---|---|
| AC-001 prima installazione | `smoke.sh` | parziale: mai su Linux |
| AC-002 esposizione | `smoke.sh` | parziale: non provato dal server Linux stesso |
| AC-003 aggiornamento e riavvio | `smoke.sh` | parziale: cambio di tag mai provato |
| AC-004 dump e ripristino | `backup.sh` | parziale: Linux non provato |
| AC-005 tunnel | `smoke.sh`, `caddy.sh` | parziale: tunnel vero non provato |
| AC-006 nessun segreto in immagini e log | `images.sh`, `smoke.sh` | coperto |

## Non provato e punti aperti

- **Server Linux:** nessuna prova, né degli script né del compose.
- **CI:** mai eseguita; la pubblicazione si vede solo dopo il merge su `master`. La PR va verso `master`.
- **Pacchetti GHCR:** privati di norma; il server deve fare `docker login` con un PAT `read:packages`.
- **ngrok e Strava veri:** mai provati.
- **CA su PC e telefoni:** installazione mai provata.
- **Cambio di tag e ritorno indietro:** mai provati.
- **Rete:** su Linux NATS (senza autenticazione) è raggiungibile dal server sull'IP del contenitore; il contenitore ngrok raggiunge LAN e servizi del server.
- **Ripristino con ngrok in errore a ripetizione:** `up --wait` può fallire.
- **Messaggi degli script:** `strava-webhook.sh` cita user-secrets e la porta 5080; `maps.sh` cita `Gateway__Maps__Directory`; `XDG_DATA_HOME` è seguito solo da `maps.sh`.
- **`TrustedProxies` di identity:** accetta ancora IPv4 abbreviati.
