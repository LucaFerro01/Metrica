# ADR 0014 · Deploy sul server di casa: compose, HTTPS locale, segreti in file, immagini da GHCR

- **Stato:** Accettata
- **Data:** 2026-12-28

## Contesto

Esisteva solo il compose di sviluppo (database e bus). Metrica deve girare su un PC di casa con dati di salute e posizione di un atleta, essere usata in HTTPS dalla rete locale e ricevere il webhook di Strava. L'applicazione non è pronta per Internet: registrazione aperta, nessuna verifica dell'email né reset della password, nessun limite di richieste generale. Le decisioni sono state prese con l'utente e sono registrate come DEC-001…DEC-016 in `agents/pflow/features/docker/decisions.md`. La guida operativa è [`docs/deploy.md`](../../docs/deploy.md).

## Decisione

1. **Bersaglio:** un solo server Linux x86-64 con Docker Compose (`deploy/compose.prod.yaml`); il compose di sviluppo resta invariato.
2. **Accesso solo dalla rete di casa.** Caddy è l'ingresso unico: serve il web e inoltra `/api/*` al gateway. Sono pubblicate solo le porte 80 e 443.
3. **HTTPS con una CA propria**, sul nome `metrica.home.arpa`. La radice la genera `deploy/scripts/init-secrets.sh`, con vincoli sui due nomi usati; Caddy la usa e i servizi la trovano con `SSL_CERT_DIR` insieme alle radici di sistema.
4. **Canale interno verso `identity`** in TLS su un sito di Caddy (porta 8443, non pubblicata), così la regola «https o loopback» non si allenta. Il gateway chiama `identity` direttamente.
5. **Indirizzi fissi** nelle reti di compose; Caddy e gateway sono proxy attendibili dichiarati (`Identity:TrustedProxies`, `Gateway:TrustedProxies`).
6. **Segreti in file**, uno per chiave, montati come secret solo dove servono e letti da `/run/secrets`; password dei ruoli impostate al primo avvio da `deploy/postgres/prod/02-role-passwords.sh`.
7. **Migrazioni e salute come sottocomandi** (`migrate`, `healthcheck`): un contenitore `*-migrate` per database precede il servizio. Le immagini dei servizi non hanno shell.
8. **Webhook con ngrok**, profilo opzionale e spento: il tunnel raggiunge solo la porta 8081 di Caddy, su una rete propria, che inoltra solo `/webhooks/strava/*`.
9. **Immagini costruite e provate da GitHub Actions**, pubblicate su GHCR solo da `master` con tag `sha-<commit>` e `latest`. Il server non compila.
10. **Backup manuale** con `backup.sh` e `restore.sh` (`pg_dump`/`pg_restore` con le funzioni di TimescaleDB, ripristino in un database temporaneo e scambio dei nomi).

## Alternative considerate

- **Tailscale** (raccomandata), Internet con dominio proprio o Cloudflare Tunnel: l'utente ha scelto la sola rete di casa.
- **Let's Encrypt con DNS-01:** nessun certificato da installare, ma servono dominio e token DNS. **HTTP semplice:** richiede di allentare le regole nel codice.
- **Funnel di Tailscale o Cloudflare Tunnel** per il webhook: un componente in più o un dominio necessario.
- **Build sul server:** nessun registro, ma codice non verificato e compilazione a ogni aggiornamento.
- **File `.env`** o SOPS/age per i segreti; **migrazione all'avvio** del servizio; **backup notturno** automatico (raccomandato, rifiutato).

## Conseguenze

- Ogni dispositivo deve installare la CA e risolvere il nome. La chiave della CA e `token_key` vanno copiati a mano: persi, non si recuperano.
- La pipeline e la pubblicazione si verificano solo dopo un push su `master`; il server ha bisogno di un token di lettura se i pacchetti restano privati.
- Senza un dump recente un guasto del disco fa perdere i dati.
- ngrok decifra il traffico del webhook; il contenitore ha un'uscita da cui raggiunge anche la rete di casa.
- Versioni di terzi fissate per digest: si aggiornano a mano.
- NATS non ha autenticazione: chi è nella rete interna di Docker vi accede.
- Il compose usa solo funzioni standard ([ADR 0006](0006-contenitori-docker-podman.md)), ma Podman non è provato.

## Limiti e prove non fatte

Provato con `deploy/tests/{images,caddy,secrets,smoke,backup}.sh` su Docker Desktop per Windows. **Non provati:** server Linux, CI, browser e telefoni, tunnel ngrok vero, Strava vera, indirizzo reale del client, riavvio dell'host, rotazione della CA. L'elenco è in [`docs/deploy.md`](../../docs/deploy.md#limiti-e-cose-non-verificate).
