# Metrica sul server di casa

Guida operativa per un PC **Linux x86-64** con Docker, nella rete di casa. Le scelte e i motivi sono nell'[ADR 0014](../ARCHITECTURE/adr/0014-deploy-casalingo.md); per lo sviluppo vale [getting-started.md](getting-started.md).

> **Prima di iniziare.** Sono provati solo gli script e il compose coperti da `deploy/tests/`, su Docker Desktop per Windows, con segreti e dati sintetici. **Le procedure di questa guida non sono state eseguite così come sono scritte.** **Un server Linux, la pipeline CI, i browser e i telefoni, un tunnel ngrok vero e Strava vera non sono mai stati provati.** L'elenco completo è in [Limiti e cose non verificate](#limiti-e-cose-non-verificate).

Si raggiunge `https://metrica.home.arpa` **solo dalla rete di casa**; l'unica cosa esposta a Internet, se la accendi, è il webhook di Strava. La registrazione è aperta: chiunque sia nella rete di casa può crearsi un account.

Indice: [requisiti](#1-requisiti) · [file e immagini](#2-file-e-immagini) · [segreti](#3-segreti) · [prod.env](#4-prodenv) · [primo avvio](#5-primo-avvio) · [certificato](#6-certificato-sui-dispositivi) · [verifica](#7-verifica) · [mappe](#8-mappe) · [Strava e ngrok](#9-strava-e-ngrok) · [aggiornare e tornare indietro](#10-aggiornare-e-tornare-indietro) · [backup e ripristino](#11-backup-e-ripristino) · [CA e nome](#12-rotazione-della-ca-e-cambio-di-nome) · [problemi](#13-risoluzione-dei-problemi) · [limiti](#limiti-e-cose-non-verificate)

## 1. Requisiti

**Programmi sul server**

- Docker Engine con il plugin Compose (`docker compose`). Engine **26 o successivo, meglio 28**; Compose recente (la versione minima non è stata determinata).
- `bash`, `git`, `openssl`, `curl`, `tar`.
- Un server SSH, per lavorare da un altro PC e copiare il certificato con `scp`.
- Solo per lo sfondo della mappa: `pmtiles` (vedi [Mappe](#8-mappe)).

Docker deve partire con il server, così i contenitori (`restart: unless-stopped`) tornano dopo un riavvio:

```bash
sudo systemctl enable --now docker
docker version
docker compose version
```

**Usa sempre lo stesso utente, senza `sudo`.** Le cartelle predefinite dipendono da `$HOME`: con `sudo` può diventare `/root` e compose cercherebbe segreti e mappe altrove. L'utente va quindi nel gruppo `docker` (che equivale a dargli i permessi di root sul server); poi esci e rientra:

```bash
sudo usermod -aG docker "$USER"
```

**Rete**

- Il server ha un indirizzo fisso (prenotazione DHCP nel router o IP statico).
- Nel DNS di casa (di solito nel router) crea un record `A`: `metrica.home.arpa` verso l'IP del server. Se il router non lo permette, aggiungi la riga `<IP-del-server> metrica.home.arpa` al file `hosts` di ogni PC (sui telefoni non è in genere possibile). `identity.metrica.internal` è un nome interno a Docker: **non** va nel DNS.
- Le porte **80 e 443 (TCP)** del server devono essere libere. Sono le sole pubblicate: PostgreSQL, NATS e i servizi non lo sono. **Non** inoltrarle dal router verso Internet. Le porte pubblicate da Docker di norma non sono filtrate da `ufw`.
- In uscita servono: `ghcr.io` e Docker Hub (immagini), Strava e ngrok (se usati), Protomaps e GitHub (mappe).
- Le reti interne usano `10.213.87.0/24`. Se si sovrappone a una rete tua, imposta `METRICA_SUBNET_PREFIX` in [`prod.env`](#4-prodenv).

## 2. File e immagini

Sul server servono i **file del repository** (compose, script, configurazioni) e le **immagini** da GHCR. Le due cose devono venire dallo stesso commit.

```bash
umask 022    # con 077 i contenitori non leggerebbero SQL e configurazioni montati dal repository
git clone https://github.com/LucaFerro01/Metrica.git
cd Metrica
git checkout <commit-di-master>    # il commit di cui userai le immagini (master è il ramo predefinito)
```

**Tutti i comandi di questa guida si lanciano dalla radice del repository.**

La CI pubblica sette immagini, `ghcr.io/lucaferro01/metrica-<nome>` (`identity`, `ingestion`, `activities`, `analytics`, `training-plan`, `gateway`, `web`), **solo dai push su `master`**, con i tag:

- `sha-<commit>` (i 40 caratteri del commit): **usa questo**, è ciò che permette di tornare indietro;
- `latest`: segue la testa di `master`, è il predefinito del compose.

Finché la feature non è su `master` e la CI non è passata, le immagini **non esistono**.

I pacchetti GHCR sono di norma **privati**: serve un token GitHub (classic) con il solo permesso `read:packages`. (In alternativa si possono rendere pubblici i pacchetti; GitHub non permette di tornare privati.)

```bash
read -r -s -p 'Token GitHub (read:packages): ' CR_PAT; echo
printf '%s' "$CR_PAT" | docker login ghcr.io -u <utente-github> --password-stdin
unset CR_PAT
```

Docker conserva il token in `~/.docker/config.json`, di norma non cifrato. `docker logout ghcr.io` lo rimuove.

## 3. Segreti

### Variabili della shell

`init-secrets.sh` legge `METRICA_HOST`, `METRICA_SECRETS_PATH` e `METRICA_MAPS_PATH` **solo dall'ambiente, non da `prod.env`**, e i comandi di questa guida usano le stesse variabili. All'inizio **e in ogni nuova shell** esporta i valori che non lasci predefiniti (gli stessi che metterai in [`prod.env`](#4-prodenv)), poi definisci le due scorciatoie:

```bash
# Togli il commento solo per i valori non predefiniti (percorsi assoluti):
# export METRICA_HOST=<nome>
# export METRICA_SECRETS_PATH=<cartella-dei-segreti>
# export METRICA_MAPS_PATH=<cartella-delle-mappe>
S=${METRICA_SECRETS_PATH:-$HOME/.config/metrica/secrets}
H=${METRICA_HOST:-metrica.home.arpa}
```

### Generare i segreti

```bash
bash deploy/scripts/init-secrets.sh
```

Lo script va eseguito **prima** di compose. Crea i file mancanti, non sovrascrive quelli esistenti e non stampa valori. Si può rilanciare quando vuoi: controlla anche che i file compilati a mano non abbiano a capo.

- Segreti: `~/.config/metrica/secrets` (cartella 0700, file 0644), o `METRICA_SECRETS_PATH`. Non può stare nel repository e deve contenere solo i file dello script.
- Mappe: `~/.local/share/Metrica/maps` (variabile `METRICA_MAPS_PATH`), creata vuota.
- CA radice «Metrica CA locale» (valida 10 anni), limitata ai nomi `metrica.home.arpa` e `identity.metrica.internal`.

Generati dallo script: password del database e dei ruoli (`db_admin_password`, `db_role_*`), stringhe di connessione (`cs_*`), chiavi di `identity` (`signing_key.pem`, `encryption_key.pem`, `token_key`), segreti dei client (`gateway_client_secret`, `ingestion_client_secret`), segreti del webhook (`strava_webhook_path`, `strava_webhook_verify`), `ca_root.pem`, `ca_root.key` e la copia `e95042ad.0`.

Creati **vuoti**, da compilare solo se vuoi la funzione: `strava_client_id`, `strava_client_secret`, `ngrok.yml` (vedi [Strava e ngrok](#9-strava-e-ngrok)). I file di una riga vanno scritti **senza a capo finale e senza CR**: un editor di solito aggiunge un a capo, quindi usa i comandi della sezione 9.

`db_admin_password` e `token_key` persi **non si recuperano**: senza `token_key` i token di Strava salvati non si leggono più. Fai subito la [copia](#11-backup-e-ripristino) della cartella.

## 4. prod.env

```bash
cp deploy/prod.env.example deploy/prod.env
echo "METRICA_IMAGE_TAG=sha-$(git rev-parse HEAD)" >> deploy/prod.env
```

`deploy/prod.env` non è versionato e **non contiene segreti**. Tutte le righe sono facoltative.

| Variabile | Predefinito | Quando cambiarla |
|---|---|---|
| `METRICA_IMAGE_TAG` | `latest` | sempre: usa `sha-<commit>` |
| `METRICA_REGISTRY` | `ghcr.io/lucaferro01` | immagini da un altro registro |
| `METRICA_HOST` | `metrica.home.arpa` | altro nome; dallo anche a `init-secrets.sh` (vedi [CA e nome](#12-rotazione-della-ca-e-cambio-di-nome)) |
| `METRICA_SECRETS_PATH`, `METRICA_MAPS_PATH` | vedi sopra | altre cartelle; **percorsi assoluti** (`~` non si espande) |
| `METRICA_SUBNET_PREFIX` | `10.213.87` | la rete si sovrappone a una esistente |
| `Sync__Enabled` | `false` | per accendere la sincronizzazione Strava |
| `Strava__Webhook__SubscriptionId` | vuoto | dopo la sottoscrizione del webhook |
| `COMPOSE_PROFILES` | vuoto | `ngrok` per tenere il tunnel sempre acceso |

Una variabile con lo stesso nome già esportata nella shell **prevale** su `prod.env`.

`METRICA_HOST`, `METRICA_SECRETS_PATH` e `METRICA_MAPS_PATH`, se li usi, vanno scritti qui **e** [esportati nella shell](#variabili-della-shell), con gli stessi valori.

## 5. Primo avvio

Definisci questa scorciatoia (va ridefinita in ogni nuova shell); il resto della guida la usa:

```bash
metrica() { docker compose --env-file deploy/prod.env -f deploy/compose.prod.yaml "$@"; }
```

```bash
metrica pull
metrica up -d
metrica ps -a
```

Le migrazioni del database sono applicate dai servizi `*-migrate`, che partono prima del servizio e terminano. Attendi qualche minuto, poi `metrica ps -a` deve mostrare:

- `postgres`, `nats`, `identity`, `ingestion`, `activities`, `analytics`, `training-plan`, `gateway`, `caddy` **healthy**;
- `nats-init` e i cinque `*-migrate` **Exited (0)**.

Le password dei ruoli si impostano **solo alla prima creazione** del volume del database. Se il primo avvio fallisce o viene interrotto in quella fase, correggi la causa e ricrea il volume. **Cancella il database: solo su un'installazione nuova, senza dati.**

```bash
metrica --profile ngrok down
docker volume rm metrica-prod_postgres-data
metrica up -d
```

## 6. Certificato sui dispositivi

Ogni PC e telefono deve fidarsi della CA radice. Si distribuisce **solo** `ca_root.pem`, **mai** `ca_root.key`. Dal computer di destinazione, per esempio:

```bash
scp <utente>@<IP-del-server>:.config/metrica/secrets/ca_root.pem metrica-ca.crt
```

Con un altro `METRICA_SECRETS_PATH`, usa il suo percorso al posto di `.config/metrica/secrets`.

I passi seguenti sono quelli usuali dei sistemi operativi: **non sono stati provati con questa CA**, e i nomi dei menu cambiano con la versione.

- **Windows** (Edge, Chrome), in PowerShell nella cartella del file; conferma l'avviso:

  ```powershell
  Import-Certificate -FilePath .\metrica-ca.crt -CertStoreLocation Cert:\CurrentUser\Root
  ```

- **Android:** copia il file sul telefono, poi Impostazioni, Sicurezza, «Crittografia e credenziali», «Installa un certificato», **Certificato CA**. Le app che non usano le CA dell'utente lo ignorano.
- **iPhone/iPad:** invia il file al dispositivo, installa il profilo (Impostazioni, «Profilo scaricato»), poi **abilitalo** in Impostazioni, Generali, Info, «Impostazioni attendibilità certificati».
- **Linux** (Debian, Ubuntu), per i programmi di sistema:

  ```bash
  sudo cp metrica-ca.crt /usr/local/share/ca-certificates/metrica-ca.crt
  sudo update-ca-certificates
  ```

  Su Fedora: copia in `/etc/pki/ca-trust/source/anchors/` e `sudo update-ca-trust`.
- **Firefox** (e Chrome su Linux) possono usare un archivio proprio: importa il file dalle impostazioni dei certificati del browser, tra le **autorità**.

## 7. Verifica

Dal server, senza passare dal DNS di casa (con `S` e `H` [definite](#variabili-della-shell)):

```bash
ca="$S/ca_root.pem"
at="--resolve $H:443:127.0.0.1"
curl -s -o /dev/null -w '%{http_code}\n' --cacert "$ca" $at "https://$H/"   # 200
curl -s -o /dev/null -w '%{http_code}\n' --cacert "$ca" $at "https://$H/api/activities"   # 401: serve l'accesso
curl -s -o /dev/null -w '%{http_code}\n' --cacert "$ca" $at "https://$H/api/identity/internal/strava/athletes/1"   # 404: percorso interno
curl -s -o /dev/null -w '%{http_code}\n' -H "Host: $H" http://127.0.0.1/                                 # 308: verso https
```

Poi da un PC di casa apri `https://metrica.home.arpa` (o il tuo `METRICA_HOST`; senza avvisi sul certificato), registrati, carica un file GPX o FIT e apri l'attività.

```bash
metrica ps -a
metrica logs --tail 100 gateway
```

## 8. Mappe

Facoltativo: senza sfondo il percorso si vede comunque, su fondo neutro. Scegli un'area ampia (una regione), non un riquadro stretto attorno a casa: chi distribuisce i dati può risalire all'area scaricata. Riquadro, opzioni e licenze sono descritti in [getting-started.md](getting-started.md#sfondo-della-mappa).

Installa `pmtiles` dalle [release di `protomaps/go-pmtiles`](https://github.com/protomaps/go-pmtiles/releases) (un eseguibile da mettere nel `PATH`), poi:

```bash
umask 022    # il gateway gira con un altro utente e deve poter leggere i file
bash scripts/maps.sh --bbox <minLon,minLat,maxLon,maxLat> --dry-run
bash scripts/maps.sh --bbox <minLon,minLat,maxLon,maxLat>
```

La cartella predefinita dello script coincide con quella del compose, **tranne se hai impostato `XDG_DATA_HOME`** (lo segue solo `maps.sh`) o `METRICA_MAPS_PATH` (che `maps.sh` non legge). In quei casi indica la cartella del compose:

```bash
bash scripts/maps.sh --bbox <minLon,minLat,maxLon,maxLat> --directory "${METRICA_MAPS_PATH:-$HOME/.local/share/Metrica/maps}"
```

La cartella è montata in sola lettura nel gateway: non serve riavviare. Ignora il messaggio finale dello script su `Gateway__Maps__Directory` (riguarda lo sviluppo). **Nessun estratto vero è mai stato scaricato:** dimensione e aspetto non sono verificati.

## 9. Strava e ngrok

Facoltativo. Due livelli: l'**accesso con Strava** (solo le credenziali dell'app) e la **sincronizzazione** delle attività (in più `Sync__Enabled=true` e, per gli eventi, il webhook con ngrok). **Nulla è stato provato con Strava vera.**

### 9.1 App Strava e credenziali

Su <https://www.strava.com/settings/api> crea l'applicazione; come **Authorization Callback Domain** scrivi `metrica.home.arpa` (o il tuo `METRICA_HOST`). Il ritorno avviene nel browser, su `https://metrica.home.arpa/api/identity/external/strava/callback`: che Strava accetti un nome risolto solo in casa **non è verificato**.

Con `S` [definita](#variabili-della-shell), scrivi le credenziali senza che finiscano nella cronologia della shell e senza a capo:

```bash
read -r -p 'Strava Client ID: ' v; printf '%s' "$v" > "$S/strava_client_id"
read -r -s -p 'Strava Client Secret: ' v; echo; printf '%s' "$v" > "$S/strava_client_secret"
unset v
bash deploy/scripts/init-secrets.sh
metrica up -d --force-recreate identity
```

L'ultimo comando serve perché compose non si accorge che il contenuto di un file è cambiato.

### 9.2 Tunnel ngrok

Serve solo al webhook. Crea un account ngrok e prendi il token («Your Authtoken») e il dominio statico («Domains»). Poi copia l'esempio sul file vuoto e sostituisci `INCOLLA_QUI_IL_TOKEN` e `IL-TUO-DOMINIO`, lasciando `upstream` a `http://caddy:8081`:

```bash
cp deploy/ngrok/ngrok.yml.example "$S/ngrok.yml"
nano "$S/ngrok.yml"
```

Non lasciare nella cartella dei segreti copie di riserva dell'editor: `init-secrets.sh` si rifiuta di lavorare se trova file che non conosce.

```bash
metrica --profile ngrok up -d
metrica logs --tail 50 ngrok
curl -s -o /dev/null -w '%{http_code}\n' https://<dominio>.ngrok-free.app/    # atteso 404
```

- Per tenerlo acceso: `COMPOSE_PROFILES=ngrok` in `prod.env`.
- Dopo una modifica a `ngrok.yml`: `metrica --profile ngrok up -d --force-recreate ngrok`.
- Per spegnerlo (un `up -d` senza profilo **non** lo ferma): togli `COMPOSE_PROFILES`, poi `metrica --profile ngrok rm -sf ngrok`.

Attraverso il tunnel passa solo `/webhooks/strava/<segreto>`; tutto il resto è 404. ngrok però decifra quel traffico (vede il segreto nel percorso e il token di verifica): **non** attivare la cattura completa del traffico nella dashboard. Il contenitore ngrok, per uscire su Internet, raggiunge anche la rete di casa e i servizi in ascolto sul server (comprese le porte 80 e 443): per impedirlo serve un firewall sul server, non incluso.

### 9.3 Sottoscrizione del webhook

Con il sistema e il tunnel accesi. `scripts/strava-webhook.sh` non accetta segreti come parametri: li legge dalle **variabili d'ambiente**. Assegnandole sulla stessa riga del comando, lette dai file, nella cronologia restano solo i nomi dei file, e le variabili esistono solo per quel processo:

```bash
Strava__ClientId="$(cat "$S/strava_client_id")" \
Strava__ClientSecret="$(cat "$S/strava_client_secret")" \
Strava__Webhook__VerifyToken="$(cat "$S/strava_webhook_verify")" \
Strava__Webhook__PathSecret="$(cat "$S/strava_webhook_path")" \
bash scripts/strava-webhook.sh create --public-url https://<dominio>.ngrok-free.app
```

Non usare `export` e non lanciare il comando con `bash -x` (stamperebbe i valori). Lo script maschera i segreti nei suoi messaggi.

Lo script stampa l'**id** della sottoscrizione. I suoi messaggi citano «user-secrets» e il gateway sulla porta 5080: valgono per lo sviluppo. Qui scrivi in `deploy/prod.env`:

```bash
Sync__Enabled=true
Strava__Webhook__SubscriptionId=<id>
```

e applica con `metrica up -d`. Poi collega Strava dal **Profilo** nel web.

Per vedere o eliminare la sottoscrizione (una sola per app: va ricreata se cambi dominio):

```bash
Strava__ClientId="$(cat "$S/strava_client_id")" Strava__ClientSecret="$(cat "$S/strava_client_secret")" \
bash scripts/strava-webhook.sh list
```

Con `delete` al posto di `list` elimina l'unica esistente (o `delete --id <id>`); poi togli `Strava__Webhook__SubscriptionId` da `prod.env`.

## 10. Aggiornare e tornare indietro

### Aggiornare

**Sempre il dump prima**: le migrazioni non si annullano.

```bash
bash deploy/scripts/backup.sh
git rev-parse HEAD                  # annota il commit attuale
umask 022
git fetch origin
git checkout <nuovo-commit-di-master>
sed -i "s/^METRICA_IMAGE_TAG=.*/METRICA_IMAGE_TAG=sha-$(git rev-parse HEAD)/" deploy/prod.env
bash deploy/scripts/init-secrets.sh    # crea gli eventuali segreti nuovi
metrica pull
metrica up -d --force-recreate
metrica ps -a
```

`--force-recreate` serve perché compose non si accorge che è cambiato un file montato dal repository (`nats-server.conf`, script di PostgreSQL, file di ngrok). Se ngrok è acceso senza `COMPOSE_PROFILES`, ricrealo anche: `metrica --profile ngrok up -d --force-recreate ngrok`.

`postgres`, `nats`, `ngrok` e le immagini di base hanno versioni fissate (per digest) nel repository e **si aggiornano a mano**, con un commit: non c'è nessun aggiornamento automatico. Un cambio dell'immagine di PostgreSQL/TimescaleDB su un database con dati non è coperto né provato: leggi le note di quella modifica prima di applicarla.

### Tornare al tag precedente

Controlla se tra le due versioni sono cambiate le migrazioni:

```bash
git diff --stat <commit-precedente> <commit-attuale> -- 'src/services/*/Migrations/*'
```

Poi, in entrambi i casi:

```bash
umask 022
git checkout <commit-precedente>
sed -i "s/^METRICA_IMAGE_TAG=.*/METRICA_IMAGE_TAG=sha-$(git rev-parse HEAD)/" deploy/prod.env
```

- **Nessuna migrazione diversa:** `metrica up -d --force-recreate` (e ngrok come sopra).
- **Migrazioni diverse:** ripristina il dump fatto prima dell'aggiornamento (si perde ciò che è stato scritto dopo):

  ```bash
  bash deploy/scripts/restore.sh ~/.local/share/Metrica/backups/metrica-<data>.dump
  ```

## 11. Backup e ripristino

Solo manuale: **senza un dump recente, un guasto del disco fa perdere i dati.**

### Dump

```bash
bash deploy/scripts/backup.sh                  # in ~/.local/share/Metrica/backups
bash deploy/scripts/backup.sh <cartella>       # oppure qui (o METRICA_BACKUP_PATH); deve essere 0700 se esiste
```

Serve `postgres` acceso; i servizi possono restare attivi. Produce `metrica-<data UTC>.dump` e `metrica-<data UTC>.dump.versione`. Gli avvisi di `pg_dump` sui «circular foreign-key constraints» sono normali. Lo script usa `deploy/prod.env` se c'è.

### Copia fuori dal server

Copia su un altro supporto **tutti e tre**:

1. il `.dump`;
2. il suo `.dump.versione`;
3. la cartella dei segreti (comprende `token_key`, `ca_root.key`, `ngrok.yml`), più `deploy/prod.env`.

```bash
(umask 077; tar -czf <destinazione>/metrica-segreti.tar.gz -C "$S" .)
cp deploy/prod.env <destinazione>/
cp ~/.local/share/Metrica/backups/metrica-<data>.dump ~/.local/share/Metrica/backups/metrica-<data>.dump.versione <destinazione>/
```

Il `prod.env` copiato registra in `METRICA_IMAGE_TAG` (`sha-<commit>`) il commit da usare nel ripristino. Copialo insieme al dump: il dump fatto prima di un aggiornamento appartiene al tag **precedente**.

**Né il dump né l'archivio sono cifrati** e contengono dati personali e chiavi: custodiscili di conseguenza.

Non sono nel dump e non si salvano: NATS (solo messaggi in transito), le chiavi di Data Protection (si rifà l'accesso), i certificati di Caddy (si rigenerano dalla CA), le mappe (si riscaricano) e le impostazioni del database aggiunte a mano.

### Ripristino sull'installazione esistente

```bash
bash deploy/scripts/restore.sh <cartella>/metrica-<data>.dump
```

Chiede di scrivere `RIPRISTINA` (`--conferma` per saltare la domanda; obbligatorio senza terminale). Servono accanto il file `.versione`, gli **stessi segreti** e un'immagine di PostgreSQL con la stessa versione di TimescaleDB. Ferma i servizi, ripristina in un database temporaneo, scambia i nomi e riavvia: se fallisce prima dello scambio, i dati di prima restano.

- Se `ngrok` si sta riavviando di continuo, [spegnilo](#92-tunnel-ngrok) prima: l'attesa finale dello script potrebbe fallire (non provato).
- Serve spazio su disco per **due copie** del database.
- I due comandi qui sotto usano la scorciatoia `metrica` del [primo avvio](#5-primo-avvio): in una nuova shell va ridefinita (`metrica() { docker compose --env-file deploy/prod.env -f deploy/compose.prod.yaml "$@"; }`).
- Il database di prima resta come `metrica_prima_<data>_<numero>` (lo script stampa il nome). Eliminalo a mano quando sei sicuro: `metrica exec postgres dropdb -U metrica <nome>`.
- Dopo un'interruzione brutale (`kill -9`) può restare `metrica_ripristino`: `metrica exec postgres dropdb -U metrica metrica_ripristino`.
- NATS non torna indietro: i messaggi rimasti possono riferirsi a dati successivi al dump.

### Installazione nuova (altro server o dischi vuoti)

1. Sezioni 1 e 2, facendo `git checkout` del commit scritto in `METRICA_IMAGE_TAG` nel `prod.env` salvato (`grep METRICA_IMAGE_TAG <origine>/prod.env`). Con un commit successivo cambia anche il tag.
2. [Esporta le variabili della shell](#variabili-della-shell) come nel `prod.env` salvato, poi rimetti i segreti **prima** di lanciare lo script:

   ```bash
   S=${METRICA_SECRETS_PATH:-$HOME/.config/metrica/secrets}
   mkdir -p "$S"
   tar -xzpf <origine>/metrica-segreti.tar.gz -C "$S"
   cp <origine>/prod.env deploy/prod.env
   bash deploy/scripts/init-secrets.sh
   metrica() { docker compose --env-file deploy/prod.env -f deploy/compose.prod.yaml "$@"; }
   ```

3. `bash deploy/scripts/restore.sh <origine>/metrica-<data>.dump` (avvia lui PostgreSQL e poi tutto). `ngrok` si riaccende come in 9.2.

Con la stessa CA i dispositivi non vanno riconfigurati; aggiorna il record DNS se cambia l'IP.

## 12. Rotazione della CA e cambio di nome

La CA vale solo per il nome con cui è stata creata. Per cambiare `METRICA_HOST` (o sostituire la CA) se ne genera una nuova e la si reinstalla **su tutti i dispositivi**. **Questa procedura non è mai stata provata.**

Con `S` e `metrica` [definite](#variabili-della-shell) (il primo comando è il dump):

```bash
bash deploy/scripts/backup.sh
metrica --profile ngrok down
export METRICA_HOST=<nome>                                  # il nome nuovo; per la sola CA, quello attuale
H=$METRICA_HOST
sed -i '/^METRICA_HOST=/d' deploy/prod.env
echo "METRICA_HOST=$METRICA_HOST" >> deploy/prod.env
rm "$S/ca_root.pem" "$S/ca_root.key" "$S/e95042ad.0"
bash deploy/scripts/init-secrets.sh
docker volume rm metrica-prod_caddy-data                    # certificati emessi con la CA vecchia
metrica up -d
```

`down` senza `-v` conserva i dati; se usi ngrok senza `COMPOSE_PROFILES`, riaccendilo come in 9.2. Poi: aggiorna il DNS e l'**Authorization Callback Domain** dell'app Strava (per un nome nuovo); rimuovi la vecchia CA dai dispositivi e installa la nuova ([sezione 6](#6-certificato-sui-dispositivi)). Se `ca_root.key` è stata esposta, rimuovere la vecchia CA dai dispositivi è la parte importante.

Cambiare gli altri segreti generati non è un'operazione prevista (le password dei ruoli, per esempio, si impostano solo alla creazione del volume).

## 13. Risoluzione dei problemi

Primo passo: `metrica ps -a` e `metrica logs --tail 100 <servizio>`. Un segreto mancante o non valido fa fallire l'avvio con un messaggio che nomina la chiave, mai il valore.

| Sintomo | Causa probabile e rimedio |
|---|---|
| `pull` risponde `denied` o `manifest unknown` | Manca `docker login ghcr.io`, il token non ha `read:packages`, oppure il tag non è stato pubblicato (controlla la CI su `master`). |
| Compose non trova un file di segreto o la cartella delle mappe | Non hai lanciato `init-secrets.sh`, o `METRICA_SECRETS_PATH`/`METRICA_MAPS_PATH`/`HOME` sono diversi (`sudo`). |
| `init-secrets.sh`: «C'è …/.lock» | Un'esecuzione interrotta: controlla che non ce ne sia un'altra e rimuovi la cartella `.lock`. |
| Errori di permesso su SQL, `nats-server.conf`, `run.sh`, mappe | Creati con `umask 077`. Dai lettura (`chmod -R go+rX deploy` e sulla cartella delle mappe), **non** sulla cartella dei segreti. |
| `port is already allocated` su 80 o 443 | Un altro programma usa la porta: fermalo. |
| `Pool overlaps` o rete già in uso | Imposta `METRICA_SUBNET_PREFIX`, poi `metrica --profile ngrok down` e `metrica up -d`. |
| `postgres` non diventa healthy al primo avvio | `metrica logs postgres`; vedi [Primo avvio](#5-primo-avvio) per ricreare il volume. |
| Un `*-migrate` esce con errore e il servizio non parte | `metrica logs <servizio>-migrate`. Dopo un aggiornamento, torna al tag precedente. |
| Il nome non si apre da un dispositivo | DNS di casa (o «DNS privato»/DNS sicuro del dispositivo, che ignora il router). Con l'indirizzo IP non funziona: si usa il nome. |
| Avviso sul certificato | CA non installata o non abilitata sul dispositivo, oppure nome diverso da quello della CA. |
| `ngrok` si riavvia di continuo o il tunnel non risponde | `metrica logs ngrok`: `ngrok.yml` vuoto o errato, token o dominio sbagliati. Il resto del sistema funziona lo stesso. |
| `strava-webhook.sh create` risponde 400 | Tunnel spento, `ingestion` non in salute, o sottoscrizione già esistente (`list`, poi `delete`). |
| Strava collegato ma nessuna attività | `Sync__Enabled=true` in `prod.env` e `metrica up -d`; controlla anche l'id della sottoscrizione. |
| Dopo un riavvio bisogna rifare l'accesso | Previsto: le sessioni sono in memoria nel gateway. |

## Limiti e cose non verificate

**Mai provato**

- Un server **Linux**: permessi dei file, porte 80/443 con utente non privilegiato, riavvio dell'host, script di backup e ripristino con permessi veri.
- La **CI**: il workflow non è mai stato eseguito, quindi nessuna immagine è ancora stata pubblicata e `docker login`/`pull` da GHCR non sono provati.
- L'installazione della CA su **browser e telefoni**, compresi i vincoli sui nomi (provati con Caddy, `curl` e .NET).
- **ngrok** con un token vero (connessione, unione dei due file di configurazione, ispettore spento, log).
- **Strava vera**, compresi il `redirect_uri` sul nome di casa e le chiamate https dai contenitori.
- **Indirizzo IP reale del client** attraverso Caddy sul server: se arrivasse l'indirizzo di Docker, il limite di richieste di accesso sarebbe unico per tutti.
- Uno sfondo della mappa vero; la rotazione della CA e il cambio di nome.

**Limiti noti**

- Solo `amd64` e Docker; Podman, ARM, Windows e NAS come server sono fuori ambito.
- Nessun accesso da fuori casa (salvo il webhook), nessun backup automatico, nessun monitoraggio né scansione delle immagini.
- NATS senza autenticazione, sulla sola rete interna di Docker.
- «Solo 80 e 443» vale per la rete di casa: **dal server stesso**, su Linux, si raggiungono anche gli indirizzi IP dei contenitori, compreso NATS senza autenticazione.
- Al riavvio del server Docker non rispetta `depends_on`: l'ordine di partenza non è garantito (comportamento del riavvio non provato).
- Cambio di tag (aggiornamento) e ritorno al precedente non sono mai stati provati.
- Il ripristino con `ngrok` in riavvio continuo può fallire in `up --wait` (non provato): spegnilo prima.
- Caddy non aggiunge intestazioni di sicurezza né HSTS.
- Il limite di richieste del webhook è unico per tutto il tunnel.
- Il contenitore ngrok raggiunge la rete di casa (vedi 9.2).
- Restano i limiti dell'applicazione ([`06-security.md`](../ARCHITECTURE/06-security.md)): registrazione aperta, nessuna verifica dell'email, reset della password o cancellazione dell'account.
