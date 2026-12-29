#!/usr/bin/env bash
# Prova completa di deploy/compose.prod.yaml (REQ-003…012, REQ-016, REQ-020, REQ-022, AC-001, AC-002, AC-003, AC-006,
# DEC-016): segreti generati per la prova, progetto compose con nome proprio, sottorete libera, porte casuali solo su
# 127.0.0.1. Rimuove soltanto il proprio progetto (contenitori, reti, volumi). Tutti i dati sono sintetici.
#
# Uso:  bash deploy/tests/smoke.sh
#   SMOKE_SKIP_BUILD=1   non ricostruisce le immagini metrica-*:test
#
# Servono Docker con compose, openssl e curl; funziona con Git Bash su Windows e in Linux.
set -euo pipefail
# Git Bash non deve riscrivere i percorsi interni ai contenitori (solo per Docker).
docker() { MSYS_NO_PATHCONV=1 command docker "$@"; }

cd "$(dirname "$0")/../.."
repo=$PWD

readonly COMPOSE=deploy/compose.prod.yaml
readonly PROJECT="metrica-smoke-$$"
readonly HOST=metrica.home.arpa
readonly SERVICES=(identity ingestion activities analytics training-plan gateway)
readonly DATABASES=(identity ingestion activities analytics training-plan)
readonly LONG_RUNNING=(postgres nats "${SERVICES[@]}" caddy)

fatal() { echo "smoke.sh: FALLITO: $*" >&2; exit 1; }
failures=0
fail() { echo "  FALLITO: $*" >&2; failures=$((failures + 1)); }
step() { echo "== $*"; }
# Percorso come lo vuole il client Docker (su Windows non è quello di Git Bash).
native() { cygpath -m "$1" 2>/dev/null || printf '%s' "$1"; }

[ -f "$COMPOSE" ] || fatal "manca $COMPOSE"
[ -z "$(docker ps -aq --filter "label=com.docker.compose.project=$PROJECT")" ] || fatal "il progetto $PROJECT esiste già"

tmp=$(mktemp -d)
secrets=$tmp/secrets
maps=$tmp/maps
: >"$tmp/empty.env"
: >"$tmp/all.log"
: >"$tmp/all.inspect"

compose() { docker compose -p "$PROJECT" --env-file "$(native "$tmp/empty.env")" -f "$(native "$repo/$COMPOSE")" "$@"; }

started=""
cleanup() {
    local status=$? ids
    ids=$(docker ps -aq --filter "name=^/?$PROJECT-client" 2>/dev/null || true)
    [ -z "$ids" ] || docker rm -f -v $ids >/dev/null 2>&1 || true
    if [ -n "$started" ]; then
        if [ "$status" -ne 0 ] || [ "$failures" -ne 0 ]; then
            compose ps -a >&2 || true
            compose logs --no-color --tail 40 >&2 || true
        fi
        compose --profile ngrok down --volumes --remove-orphans --timeout 20 >/dev/null 2>&1 || echo "smoke.sh: pulizia di $PROJECT non riuscita" >&2
    fi
    rm -rf "$tmp"
}
trap cleanup EXIT

# --- Immagini del progetto ---
if [ -z "${SMOKE_SKIP_BUILD:-}" ]; then
    for service in "${SERVICES[@]}"; do
        step "costruzione metrica-$service:test"
        case $service in
            identity) name=Identity ;; ingestion) name=Ingestion ;; activities) name=Activities ;;
            analytics) name=Analytics ;; training-plan) name=TrainingPlan ;; gateway) name=Gateway ;;
        esac
        docker build -q --platform linux/amd64 -f deploy/docker/service.Dockerfile \
            --build-arg "PROJECT=src/services/$service/src/Metrica.$name/Metrica.$name.csproj" \
            -t "metrica-$service:test" . </dev/null >/dev/null
    done
    step "costruzione metrica-web:test"
    docker build -q --platform linux/amd64 -f deploy/docker/web.Dockerfile -t metrica-web:test . </dev/null >/dev/null
fi

# --- Segreti, mappe, configurazione ---
step "segreti e configurazione"
METRICA_MAPS_PATH="$maps" METRICA_HOST="$HOST" bash deploy/scripts/init-secrets.sh "$secrets" >/dev/null
# ngrok.yml compilato come direbbe la guida, dall'esempio, con token e dominio finti: ngrok non viene mai avviato.
readonly NGROK_TOKEN="SINTETICOtokenNgrokFinto0123456789abcdefgh$$"
[ -f deploy/ngrok/ngrok.yml.example ] || fatal "manca deploy/ngrok/ngrok.yml.example"
sed -e "s/INCOLLA_QUI_IL_TOKEN/$NGROK_TOKEN/" -e 's/IL-TUO-DOMINIO/sintetico/' deploy/ngrok/ngrok.yml.example >"$secrets/ngrok.yml"

# Sottorete /24 che non collide con le reti Docker esistenti.
used=$(docker network inspect $(docker network ls -q) --format '{{range .IPAM.Config}}{{.Subnet}} {{end}}')
prefix=""
for i in $(seq 0 49); do
    candidate="10.$((200 + ($$ + i) % 50)).$((($$ / 50 + i) % 250))"
    case " $used" in *" $candidate."* | *" ${candidate%.*}.0.0/"*) continue ;; esac
    prefix=$candidate
    break
done
[ -n "$prefix" ] || fatal "nessuna sottorete libera"

export METRICA_REGISTRY=docker.io/library METRICA_IMAGE_TAG=test METRICA_HOST="$HOST"
export METRICA_SECRETS_PATH="$(native "$secrets")" METRICA_MAPS_PATH="$(native "$maps")"
export METRICA_SUBNET_PREFIX="$prefix" METRICA_PUBLISH_ADDRESS=127.0.0.1 METRICA_HTTP_PORT=0 METRICA_HTTPS_PORT=0
unset Sync__Enabled Strava__Webhook__SubscriptionId

# Immagini di terzi fissate per digest (REQ-005).
unpinned=$(tr -d '\r' <"$COMPOSE" | grep -E '^ *image:' | grep -v 'METRICA_REGISTRY' | grep -vE '@sha256:[0-9a-f]{64}' || true)
[ -z "$unpinned" ] || fail "immagine senza digest: $unpinned"

# Con i predefiniti (senza le variabili di prova) sono pubblicate la 80 e la 443, su tutti gli indirizzi, e basta.
defaults=$(unset METRICA_PUBLISH_ADDRESS METRICA_HTTP_PORT METRICA_HTTPS_PORT; compose config | tr -d '\r')
# Senza profilo il tunnel non c'è (REQ-021).
! compose config --services | tr -d '\r' | grep -qx ngrok || fail "ngrok è tra i servizi senza profilo"
compose --profile ngrok config --services | tr -d '\r' | grep -qx ngrok || fail "ngrok manca con il profilo"
[ "$(grep -E '^ +published:' <<<"$defaults" | tr -dc '0-9\n' | tr '\n' ' ')" = "80 443 " ] || fail "porte predefinite diverse da 80 e 443"
grep -qE '^ +host_ip: 0\.0\.0\.0$' <<<"$defaults" || fail "indirizzo di pubblicazione predefinito"

port() { compose port caddy "$1" | head -1 | sed 's/.*://' | tr -d '\r'; }
cid() { compose ps -aq "$1" | head -1 | tr -d '\r'; }
up() { compose up -d --wait --wait-timeout 300 --pull never "$@"; }
# Log e inspect spariscono con il contenitore: si raccolgono prima di ogni ricreazione, per il controllo finale.
collect() {
    compose logs --no-color >>"$tmp/all.log" 2>&1 || true
    docker inspect $(compose ps -aq) >>"$tmp/all.inspect" 2>&1 || true
}

step "avvio (progetto $PROJECT, sottorete $prefix.0/24)"
started=yes
up || fatal "il compose non è partito"

p80=$(port 80)
p443=$(port 443)

# --- Salute, ordine di avvio, opzioni dei contenitori ---
step "salute e opzioni dei contenitori"
inspect() { docker inspect --format "$2" "$(cid "$1")" | tr -d '\r'; }
for service in "${LONG_RUNNING[@]}"; do
    [ -n "$(cid "$service")" ] || { fail "$service: nessun contenitore"; continue; }
    state=$(inspect "$service" '{{.State.Status}}/{{if .State.Health}}{{.State.Health.Status}}{{end}}')
    [ "$state" = running/healthy ] || fail "$service: stato $state"
    [ "$(inspect "$service" '{{.HostConfig.RestartPolicy.Name}}')" = unless-stopped ] || fail "$service: restart"
done
one_shot=(nats-init)
for service in "${DATABASES[@]}"; do one_shot+=("$service-migrate"); done
for service in "${one_shot[@]}"; do
    [ -n "$(cid "$service")" ] || { fail "$service: nessun contenitore"; continue; }
    [ "$(inspect "$service" '{{.State.Status}}/{{.State.ExitCode}}')" = exited/0 ] || fail "$service: non terminato con 0"
done
[ -z "$(docker ps -aq --filter "label=com.docker.compose.project=$PROJECT" --filter label=com.docker.compose.service=ngrok)" ] \
    || fail "ngrok parte senza profilo"
for service in "${LONG_RUNNING[@]}" "${one_shot[@]}"; do
    [ -n "$(cid "$service")" ] || continue
    [ "$(inspect "$service" '{{json .HostConfig.CapDrop}}')" = '["ALL"]' ] || fail "$service: cap_drop"
    [[ $(inspect "$service" '{{json .HostConfig.SecurityOpt}}') == *no-new-privileges* ]] || fail "$service: no-new-privileges"
    [ "$(inspect "$service" '{{.HostConfig.LogConfig.Type}}:{{index .HostConfig.LogConfig.Config "max-size"}}:{{index .HostConfig.LogConfig.Config "max-file"}}')" = json-file:10m:5 ] \
        || fail "$service: rotazione dei log"
    if [ "$service" != nats-init ]; then
        user=$(inspect "$service" '{{.Config.User}}')
        case $user in "" | root | root:* | 0 | 0:*) fail "$service: utente '$user'" ;; esac
    fi
    env=$(inspect "$service" '{{json .Config.Env}}')
    [[ $env != *ASPNETCORE_FORWARDEDHEADERS_ENABLED* ]] || fail "$service: ASPNETCORE_FORWARDEDHEADERS_ENABLED"
    [[ $env != *ENVIRONMENT=Development* ]] || fail "$service: ambiente Development"
done
[[ $(inspect ingestion '{{json .Config.Env}}') == *'"Sync__Enabled=false"'* ]] || fail "ingestion: sincronizzazione non spenta"
# Chi si fida della nostra CA tiene anche le radici di sistema (chiamate https a Strava).
for service in ingestion activities analytics training-plan gateway; do
    [[ $(inspect "$service" '{{json .Config.Env}}') == *'"SSL_CERT_DIR=/etc/metrica-ca:/etc/ssl/certs"'* ]] || fail "$service: SSL_CERT_DIR"
done

step "segreti per contenitore (matrice del piano)"
# mounts <servizio>: i file montati da secrets (sotto /run/secrets e /etc/metrica-ca), ordinati.
mounts() {
    inspect "$1" '{{range .Mounts}}{{println .Destination}}{{end}}' | grep -E '^/(run/secrets|etc/metrica-ca)/' | LC_ALL=C sort | tr '\n' ' '
}
matrix() { # <servizio> <destinazioni attese...>
    local service=$1 wanted got
    shift
    wanted=$([ $# -eq 0 ] || printf '%s\n' "$@" | LC_ALL=C sort | tr '\n' ' ')
    got=$(mounts "$service" || true)
    [ "$got" = "$wanted" ] || fail "$service: segreti montati [$got], attesi [$wanted]"
}
s=/run/secrets
ca=(/etc/metrica-ca/ca_root.pem /etc/metrica-ca/e95042ad.0)
matrix postgres $s/POSTGRES_PASSWORD_FILE $s/db_role_{identity,ingestion,activities,analytics,training_plan}
matrix identity $s/ConnectionStrings__Identity $s/Identity__SigningKeyPem $s/Identity__EncryptionKeyPem \
    $s/Identity__TokenEncryption__Keys__k1 $s/Identity__Gateway__ClientSecret $s/Identity__Clients__Ingestion__ClientSecret \
    $s/Strava__ClientId $s/Strava__ClientSecret
matrix ingestion $s/ConnectionStrings__Ingestion $s/Identity__ClientSecret $s/Strava__Webhook__PathSecret $s/Strava__Webhook__VerifyToken "${ca[@]}"
matrix activities $s/ConnectionStrings__Activities "${ca[@]}"
matrix analytics $s/ConnectionStrings__Analytics "${ca[@]}"
matrix training-plan $s/ConnectionStrings__TrainingPlan "${ca[@]}"
matrix gateway $s/Bff__ClientSecret "${ca[@]}"
matrix caddy $s/ca_root.pem $s/ca_root.key
matrix identity-migrate $s/ConnectionStrings__Identity
matrix ingestion-migrate $s/ConnectionStrings__Ingestion
matrix activities-migrate $s/ConnectionStrings__Activities
matrix analytics-migrate $s/ConnectionStrings__Analytics
matrix training-plan-migrate $s/ConnectionStrings__TrainingPlan
matrix nats
matrix nats-init

step "esposizione e reti"
for service in "${LONG_RUNNING[@]}" "${one_shot[@]}"; do
    [ -n "$(cid "$service")" ] || continue
    published=$(inspect "$service" '{{range $p, $b := .HostConfig.PortBindings}}{{range $b}}{{$p}}@{{.HostIp}} {{end}}{{end}}')
    if [ "$service" = caddy ]; then
        [ "$published" = "443/tcp@127.0.0.1 80/tcp@127.0.0.1 " ] || fail "caddy: porte pubblicate [$published]"
    else
        [ -z "$published" ] || fail "$service: porte pubblicate [$published]"
    fi
done
[ "$(docker network inspect --format '{{.Internal}}' "${PROJECT}_backend" | tr -d '\r')" = true ] || fail "la rete backend non è interna"
# Ogni nome tra i servizi è un indirizzo fisso o sta in /etc/hosts: nessuna richiesta al DNS della rete di casa.
for service in "${SERVICES[@]}" "${DATABASES[@]/%/-migrate}"; do
    [[ $(inspect "$service" '{{json .HostConfig.ExtraHosts}}') == *postgres* ]] || [ "$service" = gateway ] || fail "$service: postgres non fissato"
done
for service in ingestion activities analytics training-plan gateway; do
    [[ $(inspect "$service" '{{json .HostConfig.ExtraHosts}}') == *"identity.metrica.internal"*"$prefix."* ]] || fail "$service: identity.metrica.internal non fissato"
done
for service in "${SERVICES[@]}" caddy; do
    env=$(inspect "$service" '{{range .Config.Env}}{{println .}}{{end}}')
    found=$(grep -E '(UPSTREAM|__Address|Nats__Url|Analytics__InternalAddress|TrustedProxies__[0-9])=' <<<"$env" | grep -vE "=((nats|http)://)?${prefix//./\\.}\.[0-9]+(:[0-9]+)?\$" || true)
    [ -z "$found" ] || fail "$service: indirizzi non fissi: $found"
done

step "identity e ingestion solo sulla rete backend"
# probe <rete> <indirizzo:porta>: GET /health/live da un contenitore di quella rete.
probe() {
    docker run --rm --name "$PROJECT-client" --network "${PROJECT}_$1" metrica-web:test \
        wget -q -T 5 -O - "http://$2/health/live" 2>&1 || true
}
for target in identity:5083 ingestion:5081; do
    service=${target%:*}
    for network in backend egress; do
        address=$(inspect "$service" "{{(index .NetworkSettings.Networks \"${PROJECT}_$network\").IPAddress}}")
        [ -n "$address" ] || { fail "$service: senza indirizzo sulla rete $network"; continue; }
        got=$(probe "$network" "$address:${target#*:}")
        if [ "$network" = backend ]; then
            # Controllo positivo: la sonda funziona.
            [ "$got" = Healthy ] || fail "$service: non risponde sulla rete backend: $got"
        else
            [[ $got == *"Connection refused"* ]] || fail "$service: risponde (o non rifiuta) sulla rete egress: $got"
        fi
    done
done
[ "$(inspect postgres '{{.Config.StopTimeout}}')" = 60 ] || fail "postgres: stop_grace_period diverso da 1 minuto"

# --- Flusso base attraverso Caddy, con la CA di prova ---
cd "$tmp"
# Con Schannel (curl di Windows) una CA privata senza CRL va accettata senza controllo di revoca.
curl_tls=()
if curl -V | grep -q Schannel; then curl_tls=(--ssl-revoke-best-effort); fi
public="https://$HOST"
# req <argomenti di curl>: stampa lo stato HTTP; corpo in body, intestazioni in head. Gli URL sono quelli pubblici veri
# (porta 443): --connect-to li porta sulla porta casuale di 127.0.0.1, così anche i redirect di accesso funzionano.
req() {
    : >body
    : >head
    curl -s --max-time 90 ${curl_tls[@]+"${curl_tls[@]}"} --cacert secrets/ca_root.pem \
        --connect-to "$HOST:443:127.0.0.1:$p443" -c jar -b jar -o body -D head -w '%{http_code}' "$@" || true
}
expect() { # <etichetta> <stato atteso> <argomenti di curl>
    local label=$1 wanted=$2 got
    shift 2
    got=$(req "$@")
    [ "$got" = "$wanted" ] || { fail "$label: stato $got, atteso $wanted"; head -c 400 body >&2; echo >&2; }
}
has() { grep -qF -- "$2" body || fail "$1: il corpo non contiene $2"; }
json=(-H "Content-Type: application/json" -H "X-Metrica-Csrf: 1")

step "https, redirect, web"
expect "redirect da http" 308 -H "Host: $HOST" "http://127.0.0.1:$p80/attivita"
grep -qiF "Location: https://$HOST/attivita" head || fail "redirect: $(grep -i '^location' head)"
expect "web" 200 "$public/"
has "web" 'id="root"'
expect "provider senza credenziali" 200 "$public/api/identity/external/providers"
has "provider senza credenziali" '"strava":false'

step "registrazione, accesso, sessione"
readonly EMAIL="atleta-sintetico@example.test"
readonly PASSWORD="SINTETICA-frase-lunga-$$-$RANDOM"
credentials="{\"email\":\"$EMAIL\",\"password\":\"$PASSWORD\"}"
expect "registrazione" 201 "${json[@]}" --data "{\"email\":\"$EMAIL\",\"password\":\"$PASSWORD\",\"displayName\":\"Atleta di prova\"}" "$public/api/identity/account/register"
expect "uscita da identity" 204 "${json[@]}" -X POST "$public/api/identity/account/logout"
expect "accesso" 204 "${json[@]}" --data "$credentials" "$public/api/identity/account/login"
expect "accesso del gateway" 200 -L "$public/api/bff/login?next=/"
expect "sessione" 200 "$public/api/bff/session"
has "sessione" '"userId"'
grep -E "metrica\.session" jar | awk -F'\t' '$4 != "TRUE" { exit 1 }' || fail "cookie di sessione non Secure"

step "mappe (cartella vuota, poi un file sintetico)"
expect "mappa assente" 404 "$public/api/maps/prova.json"
printf '{"sintetico":true}' >maps/prova.json
chmod 644 maps/prova.json
expect "mappa presente" 200 "$public/api/maps/prova.json"
has "mappa presente" '"sintetico"'

step "caricamento e lettura di un'attività sintetica"
yesterday=$(date -u -d yesterday +%Y-%m-%d)
sed "s/2024-05-01/$yesterday/g" "$repo/src/services/ingestion/tests/Metrica.Ingestion.Tests/Samples/run.gpx" >attivita.gpx
status=$(req -H "X-Metrica-Csrf: 1" -F "file=@attivita.gpx;type=application/gpx+xml" "$public/api/ingestion/uploads")
case $status in 200 | 201 | 202) ;; *) fail "caricamento: stato $status"; cat body >&2 ;; esac
# poll <etichetta> <espressione estesa> <url>: attende fino a 90 s che il corpo la contenga (gli eventi passano da NATS).
poll() {
    local _
    for _ in $(seq 1 45); do
        [ "$(req "$3")" = 200 ] && grep -qE -- "$2" body && return 0
        sleep 2
    done
    fail "$1: nel corpo non compare $2"
    head -c 600 body >&2
    echo >&2
    return 1
}
activity=""
if poll "attività" '"id":"[0-9a-f-]{36}"' "$public/api/activities"; then
    activity=$(grep -oE '"id":"[0-9a-f-]{36}"' body | head -1 | cut -d'"' -f4)
    expect "dettaglio dell'attività" 200 "$public/api/activities/$activity"
fi

step "piano e confronto (training-plan chiama analytics)"
monday=$(date -u -d "$((($(date -u +%u) - 1) + 7)) days ago" +%Y-%m-%d)
race=$(date -u -d "+70 days" +%Y-%m-%d)
expect "bozza del piano" 200 "${json[@]}" \
    --data "{\"sport\":\"run\",\"raceDate\":\"$race\",\"startDate\":\"$monday\",\"weeklyHours\":5,\"availableDays\":[\"monday\",\"wednesday\",\"saturday\"]}" \
    "$public/api/training-plan/plans/draft"
document=$(sed -n 's/^{"plan":\(.*\),"assumptions":\[.*$/\1/p' body)
[ -n "$document" ] || fail "bozza senza documento"
printf '{"name":"Piano sintetico","sport":"run","document":%s}' "$document" >plan.json
expect "creazione del piano" 201 "${json[@]}" --data-binary @plan.json "$public/api/training-plan/plans"
plan=$(grep -oE '"id":"[0-9a-f-]{36}"' body | head -1 | cut -d'"' -f4 || true)
if [ -n "$plan" ]; then
    if poll "confronto" '"performedHours":(0\.[0-9]*[1-9]|[1-9])' "$public/api/training-plan/plans/$plan/comparison"; then
        grep -qE '"analytics":\{"available":true' body || fail "confronto: analytics non disponibile"
    fi
else
    fail "piano senza id"
fi

step "percorsi interni"
expect "rotta interna di identity" 404 "$public/api/identity/internal/strava/athletes/1"
expect "token dal gateway" 404 -H "X-Metrica-Csrf: 1" --data "grant_type=client_credentials" "$public/api/identity/connect/token"
expect "sito interno dalla 443" 404 -H "Host: identity.metrica.internal" "$public/connect/token"

step "webhook dalla porta del tunnel (8081)"
path_secret=$(cat secrets/strava_webhook_path)
verify_token=$(cat secrets/strava_webhook_verify)
tunnel() { # <query>: GET sulla 8081 dall'interno di Caddy
    compose exec -T caddy wget -q -T 10 -O - "http://127.0.0.1:8081/webhooks/strava/$path_secret$1" 2>&1
}
challenge=$(tunnel "?hub.mode=subscribe&hub.verify_token=$verify_token&hub.challenge=sintetico123" || true)
[[ $challenge == *sintetico123* ]] || fail "webhook: la sfida non arriva a ingestion"
# Serve il 404 di Caddy: un comando fallito per altri motivi (porta chiusa, 401 del gateway) non prova nulla.
refused=$(compose exec -T caddy wget -S -q -T 5 -O /dev/null http://127.0.0.1:8081/api/bff/session 2>&1 || true)
grep -q 'HTTP/1.1 404' <<<"$refused" || fail "la 8081 non risponde 404 a /api: $refused"
[ -z "$(compose port caddy 8081 2>/dev/null | grep -E ':[1-9]' || true)" ] || fail "8081 pubblicata"

step "tunnel ngrok (profilo, senza avviarlo)"
cd "$repo"
ngrok() { compose --profile ngrok "$@"; }
# Il contenitore si crea senza avviarlo: basta per leggere con quali opzioni girerebbe.
ngrok create --pull never ngrok >/dev/null 2>&1 || fail "ngrok: contenitore non creato"
if [ -n "$(ngrok ps -aq ngrok 2>/dev/null)" ]; then
    of() { docker inspect --format "$1" "$(ngrok ps -aq ngrok | head -1 | tr -d '\r')" | tr -d '\r'; }
    [ "$(of '{{.State.Status}}')" = created ] || fail "ngrok: avviato"
    [ "$(of '{{.HostConfig.RestartPolicy.Name}}')" = unless-stopped ] || fail "ngrok: restart"
    [ "$(of '{{.Config.User}}')" = 1000:100 ] || fail "ngrok: utente $(of '{{.Config.User}}')"
    [ "$(of '{{json .HostConfig.CapDrop}}')" = '["ALL"]' ] || fail "ngrok: cap_drop"
    [[ $(of '{{json .HostConfig.SecurityOpt}}') == *no-new-privileges* ]] || fail "ngrok: no-new-privileges"
    [ "$(of '{{.HostConfig.LogConfig.Type}}:{{index .HostConfig.LogConfig.Config "max-size"}}:{{index .HostConfig.LogConfig.Config "max-file"}}')" = json-file:10m:5 ] \
        || fail "ngrok: rotazione dei log"
    [ -z "$(of '{{range $p, $b := .HostConfig.PortBindings}}{{$p}} {{end}}')" ] || fail "ngrok: porte pubblicate"
    [[ $(of '{{json .Config.Env}}') != *NGROK* ]] || fail "ngrok: configurazione in variabili d'ambiente"
    command_line=$(of '{{json .Config.Entrypoint}} {{json .Config.Cmd}}')
    [[ $command_line == *'"--config","/run/secrets/ngrok.yml","--config","/etc/ngrok/agent.yml"'* ]] \
        || fail "ngrok: le nostre impostazioni non sono l'ultima configurazione: $command_line"
    [ "$(of '{{range $n, $v := .NetworkSettings.Networks}}{{$n}} {{end}}')" = "${PROJECT}_ngrok-egress ${PROJECT}_tunnel " ] \
        || fail "ngrok: reti $(of '{{range $n, $v := .NetworkSettings.Networks}}{{$n}} {{end}}')"
    [ "$(of '{{range .Mounts}}{{println .Destination}}{{end}}' | grep . | LC_ALL=C sort | tr '\n' ' ')" = "/etc/ngrok/agent.yml /etc/ngrok/run.sh /run/secrets/ngrok.yml " ] \
        || fail "ngrok: file montati diversi da ngrok.yml, agent.yml e run.sh"
    docker inspect "$(ngrok ps -aq ngrok | head -1 | tr -d '\r')" >>"$tmp/all.inspect"
fi
[ "$(docker network inspect --format '{{.Internal}}' "${PROJECT}_tunnel" 2>/dev/null | tr -d '\r')" = true ] || fail "la rete tunnel non è interna"

# in_ngrok <programma> [argomenti]: nelle reti, con i segreti e le opzioni di ngrok, ma con un altro programma.
in_ngrok() {
    local entrypoint=$1
    shift
    ngrok run --rm --no-deps -T --pull never --name "$PROJECT-client" --entrypoint "$entrypoint" ngrok "$@" 2>&1 | tr -d '\r'
}
# Il file dell'utente e il nostro, ciascuno valido da solo (le chiavi sconosciute sono rifiutate).
for file in /run/secrets/ngrok.yml /etc/ngrok/agent.yml; do
    got=$(in_ngrok ngrok config check --config "$file" || true)
    [[ $got == *"Valid configuration file"* ]] || fail "ngrok: $file non valido: ${got//$NGROK_TOKEN/***}"
done
# L'esempio inoltra in un solo posto: la porta del webhook.
upstreams=$(tr -d '\r' <deploy/ngrok/ngrok.yml.example | grep -E '^[^#]*(upstream|addr|url: *(http|tcp|tls)://)' | sed 's/^ *//' | tr '\n' ' ')
[ "$upstreams" = "upstream: url: http://caddy:8081 " ] || fail "ngrok: upstream dell'esempio diversi da http://caddy:8081: $upstreams"
# Controllo negativo: una chiave sconosciuta è rifiutata, quindi il «valido» di sopra prova qualcosa.
got=$(in_ngrok /bin/sh -c 'printf "version: 3\nagent:\n  chiave_inventata: 1\n" >/tmp/x.yml; ngrok config check --config /tmp/x.yml' || true)
[[ $got == *"field chiave_inventata not found"* && $got != *"Valid configuration file"* ]] || fail "ngrok: config check accetta una chiave sconosciuta: $got"
for setting in 'web_addr: false' 'update_check: false' 'remote_management: false' 'console_ui: false'; do
    grep -qE "^ +$setting([[:space:]]|\$)" deploy/ngrok/agent.yml 2>/dev/null || fail "ngrok: manca $setting"
done
# Il filtro dei log: ngrok, quando il server rifiuta il token, lo riporta nel messaggio d'errore.
got=$(in_ngrok /bin/sh /etc/ngrok/run.sh printf '%s\n' "Your authtoken: $NGROK_TOKEN" "err=\"Your authtoken: corto123\\r\\n\"" \
    'cannot unmarshal !!str `corto123...` into config.Agent' 'authtoken: "virgolette1"' "authtoken: 'virgolette2'" \
    'err="Your authtoken: \"virgolette3\""' '"authtoken":"virgolette4"' "url=/webhooks/strava/percorso-sintetico?x=1" "$NGROK_TOKEN" riga-innocua || true)
[[ $got == *riga-innocua* ]] || fail "ngrok: il filtro dei log non lascia passare le righe: ${got//$NGROK_TOKEN/***}"
for value in "$NGROK_TOKEN" corto123 percorso-sintetico virgolette{1,2,3,4}; do
    [[ $got != *"$value"* ]] || fail "ngrok: il filtro dei log lascia passare un valore riservato (${value//$NGROK_TOKEN/token})"
done

# E consegna ogni riga subito: un log trattenuto in un buffer non si vedrebbe mentre il tunnel gira.
got=$(in_ngrok /bin/sh -c '/bin/sh /etc/ngrok/run.sh sh -c "echo subito; sleep 4" | { read -r line; s=$(date +%s); cat >/dev/null; echo "$line $(($(date +%s) - s))"; }' || true)
[[ $got =~ subito\ [34] ]] || fail "ngrok: il filtro trattiene le righe: $got"

# Il filtro non nasconde com'è andata: l'uscita è quella del programma, con le ultime righe.
got=$(in_ngrok /bin/sh -c 'sh /etc/ngrok/run.sh sh -c "echo ultima-riga; exit 3"; echo uscita=$?' || true)
[[ $got == *ultima-riga*uscita=3* ]] || fail "ngrok: run.sh non riporta l'uscita 3: $got"
# Un TERM a run.sh arriva al programma, che può chiudere; run.sh ne riporta l'uscita.
got=$(in_ngrok /bin/sh -c 'sh /etc/ngrok/run.sh sh -c "trap \"echo ricevuto-TERM; exit 7\" TERM; while :; do sleep 1; done" & p=$!; sleep 2; kill -TERM $p; wait $p; echo uscita=$?' || true)
[[ $got == *ricevuto-TERM*uscita=7* ]] || fail "ngrok: il TERM non arriva al programma: $got"

# Isolamento. Prima il controllo positivo: dalla sua rete ngrok raggiunge la 8081 e il webhook arriva a ingestion.
got=$(in_ngrok wget -q -T 10 -O - "http://caddy:8081/webhooks/strava/$path_secret?hub.mode=subscribe&hub.verify_token=$verify_token&hub.challenge=dalTunnel42" || true)
[[ $got == *dalTunnel42* ]] || fail "ngrok: il webhook non passa da caddy:8081: $got"
address() { docker inspect --format "{{(index .NetworkSettings.Networks \"${PROJECT}_$2\").IPAddress}}" "$(cid "$1")" 2>/dev/null | tr -d '\r'; }
targets="caddy:80 caddy:443 caddy:8443 gateway:5080 identity:5083 ingestion:5081 activities:5082 analytics:5084 training-plan:5085 postgres:5432 nats:4222 nats:8222"
backend_ip=$(address caddy backend)
edge_ip=$(address caddy edge)
[ -n "$backend_ip" ] && [ -n "$edge_ip" ] || fail "caddy: senza indirizzo su backend o edge"
# Sull'indirizzo edge la 80 e la 443 sono pubblicate: Docker le apre anche alle altre reti, come a chiunque raggiunga il
# server (limite noto, vedi il compose). Le altre porte devono restare chiuse.
targets+=" $backend_ip:80 $backend_ip:443 $backend_ip:8443 $backend_ip:8081 $edge_ip:8443 $edge_ip:8081"
for target in gateway:5080 identity:5083 ingestion:5081 activities:5082 analytics:5084 training-plan:5085 postgres:5432 nats:4222 nats:8222; do
    ip=$(address "${target%:*}" backend)
    [ -n "$ip" ] || { fail "$target: senza indirizzo"; continue; }
    targets+=" $ip:${target#*:}"
done
probe_script='for t in "$@"; do if nc -w 3 "${t%:*}" "${t#*:}" </dev/null >/dev/null 2>&1; then echo "APERTA $t"; else echo "chiusa $t"; fi; done'
got=$(in_ngrok /bin/sh -c "$probe_script" sh caddy:8081 $targets || true)
grep -qx 'APERTA caddy:8081' <<<"$got" || fail "ngrok: la sonda non apre caddy:8081, le altre non provano nulla: $got"
[ "$(grep -c '^chiusa ' <<<"$got")" -eq "$(wc -w <<<"$targets")" ] || fail "ngrok raggiunge: $(grep '^APERTA' <<<"$got" | tr '\n' ' ')"
ngrok rm -sf ngrok >/dev/null 2>&1 || fail "ngrok: rimozione"
# Anche dalle altre reti: la 8081 risponde solo dal tunnel e la 8443 solo dalla rete interna.
caddy_listens=$(compose exec -T caddy netstat -ltn | awk '$6 == "LISTEN" && $4 !~ /^127\.0\.0\.11:/ { print $4 }' | LC_ALL=C sort | tr -d '\r' | tr '\n' ' ')
wanted=$(printf '%s\n' 127.0.0.1:{80,443,8081} "$prefix".10:{80,443,8443} "$prefix".130:{80,443} "$prefix".194:8081 | LC_ALL=C sort | tr '\n' ' ')
[ "$caddy_listens" = "$wanted" ] || fail "caddy ascolta su [$caddy_listens], atteso [$wanted]"

# Dopo un riavvio del server ngrok può partire prima di Caddy: non deve prenderne l'indirizzo. Qui al posto di ngrok c'è
# un programma finto dietro run.sh (nessun tunnel), che serve anche a provare `docker stop`.
cat >"$tmp/ngrok-fake.yml" <<'EOF'
services:
  ngrok:
    entrypoint: ["/bin/sh", "/etc/ngrok/run.sh", "/bin/sh", "-c", "trap 'echo ricevuto-TERM; exit 7' TERM; while :; do sleep 1; done", "sh"]
EOF
caddy_id=$(cid caddy)
docker stop "$caddy_id" >/dev/null
ngrok -f "$(native "$tmp/ngrok-fake.yml")" up -d --no-deps --pull never ngrok >/dev/null 2>&1 || fail "ngrok finto: non parte"
fake=$(ngrok ps -aq ngrok | head -1 | tr -d '\r')
if [ -n "$fake" ]; then
    got=$(docker inspect --format "{{(index .NetworkSettings.Networks \"${PROJECT}_tunnel\").IPAddress}}" "$fake" | tr -d '\r')
    [ "$got" = "$prefix.195" ] || fail "ngrok: indirizzo sul tunnel $got, atteso $prefix.195"
fi
if docker start "$caddy_id" >/dev/null 2>"$tmp/caddy.err"; then :; else fail "caddy non riparte con ngrok già avviato: $(cat "$tmp/caddy.err")"; fi
if [ -n "$fake" ]; then
    sleep 2
    docker stop -t 20 "$fake" >/dev/null
    [ "$(docker inspect --format '{{.State.ExitCode}}' "$fake" | tr -d '\r')" = 7 ] || fail "ngrok: docker stop, uscita $(docker inspect --format '{{.State.ExitCode}}' "$fake" | tr -d '\r'), attesa 7"
    [[ $(docker logs "$fake" 2>&1) == *ricevuto-TERM* ]] || fail "ngrok: docker stop non arriva al programma"
fi
ngrok rm -sf ngrok >/dev/null 2>&1 || fail "ngrok finto: rimozione"
# Se Caddy non era ripartito, ora l'indirizzo è libero.
up --no-deps caddy >/dev/null 2>&1 || fail "caddy non riparte"
p80=$(port 80)
p443=$(port 443)
cd "$tmp"

step "indirizzo del client"
login_status() { req "${json[@]}" --data '{"email":"nessuno@example.test","password":"sbagliata-sintetica"}' "$@" "$public/api/identity/account/login"; }
# L'accesso è limitato a 10 al minuto per indirizzo: dall'host si esaurisce il limite, anche dichiarando un altro indirizzo.
# Con un'email inesistente: sull'account di prova i tentativi falliti lo bloccherebbero.
got=""
for _ in $(seq 1 14); do got=$(login_status); [ "$got" != 429 ] || break; done
[ "$got" = 429 ] || fail "limite di accesso mai raggiunto (ultimo stato $got)"
[ "$(login_status -H "X-Forwarded-For: 192.0.2.77")" = 429 ] || fail "X-Forwarded-For del client accettato"
# Da un altro indirizzo (un contenitore sulla rete pubblicata) il limite è un altro: identity vede l'indirizzo vero.
caddy_edge=$(docker inspect --format "{{(index .NetworkSettings.Networks \"${PROJECT}_edge\").IPAddress}}" "$(cid caddy)" | tr -d '\r')
docker run --rm --name "$PROJECT-client" --network "${PROJECT}_edge" --add-host "$HOST:$caddy_edge" metrica-web:test \
    wget -S -q -T 15 -O - --no-check-certificate --header 'Content-Type: application/json' --header 'X-Metrica-Csrf: 1' \
    --post-data '{"email":"nessuno@example.test","password":"sbagliata-sintetica"}' "$public/api/identity/account/login" >client.log 2>&1 || true
grep -q 'HTTP/1.1 400' client.log || { fail "da un altro indirizzo il limite non è separato"; cat client.log >&2; }
# Che indirizzo vede Caddy per chi arriva dalla porta pubblicata (Docker Desktop lo sostituisce con il proprio).
(sleep 6 | openssl s_client -connect "127.0.0.1:$p443" -servername "$HOST" >/dev/null 2>&1) &
sleep 3
seen=$(compose exec -T caddy netstat -tn 2>/dev/null | awk '$4 ~ /:443$/ && $6 == "ESTABLISHED" { print $5 }' | head -1 | tr -d '\r')
edge_gateway=$(docker network inspect --format '{{(index .IPAM.Config 0).Gateway}}' "${PROJECT}_edge" | tr -d '\r')
wait
echo "  NOTA: dalla porta pubblicata Caddy vede il client come ${seen:-sconosciuto} (gateway della rete Docker: $edge_gateway)"

step "credenziali Strava sintetiche, sincronizzazione spenta"
cd "$repo"
collect
printf 'sintetico-12345' >"$secrets/strava_client_id"
printf 'SINTETICO-strava-secret-%s' "$$" >"$secrets/strava_client_secret"
up --force-recreate identity >/dev/null 2>&1 || fail "identity non riparte con le credenziali Strava"
cd "$tmp"
expect "provider con credenziali" 200 "$public/api/identity/external/providers"
has "provider con credenziali" '"strava":true'
expect "avvio dell'accesso con Strava" 302 "$public/api/identity/external/strava/start"
grep -qiF "redirect_uri=https%3A%2F%2F$HOST%2Fapi%2Fidentity%2Fexternal%2Fstrava%2Fcallback" head || fail "redirect_uri di Strava: $(grep -i '^location' head)"

step "migrazione fallita: il servizio non parte"
cd "$repo"
collect
cp -p "$secrets/cs_activities" "$tmp/cs_activities"
readonly WRONG_PASSWORD="SINTETICA-errata-$$-$RANDOM"
printf 'Host=postgres;Port=5432;Database=metrica;Username=activities_svc;Password=%s' "$WRONG_PASSWORD" >"$secrets/cs_activities"
if up --force-recreate activities-migrate activities >"$tmp/up.log" 2>&1; then fail "up riuscito con la migrazione fallita"; fi
[ "$(inspect activities-migrate '{{.State.ExitCode}}')" != 0 ] || fail "activities-migrate: uscita zero"
[ -z "$(cid activities)" ] || [ "$(inspect activities '{{.State.Running}}')" = false ] || fail "activities è partito lo stesso"
collect
cp -p "$tmp/cs_activities" "$secrets/cs_activities"

step "riavvio con dati conservati"
streams() { compose exec -T nats wget -q -O - http://127.0.0.1:8222/jsz | tr -d ' \r\n' | grep -oE '"(streams|messages)":[0-9]+' | tr '\n' ' '; }
before_streams=$(streams)
collect
compose down --timeout 30 >/dev/null 2>&1 || fail "down"
up >/dev/null 2>&1 || fatal "il compose non riparte"
p80=$(port 80)
p443=$(port 443)
for service in "${LONG_RUNNING[@]}"; do
    [ "$(inspect "$service" '{{.State.Health.Status}}')" = healthy ] || fail "$service: non sano dopo il riavvio"
done
[ "$(streams)" = "$before_streams" ] || fail "stream di NATS: prima $before_streams, dopo $(streams)"
[[ $before_streams == *'"streams":'[1-9]* ]] || fail "nessuno stream JetStream: la verifica non prova nulla"
cd "$tmp"
expect "cookie di identity dopo il riavvio (chiavi di Data Protection)" 200 "$public/api/identity/account/me"
expect "accesso dopo il riavvio" 204 "${json[@]}" --data "$credentials" "$public/api/identity/account/login"
expect "nuova sessione" 200 -L "$public/api/bff/login?next=/"
expect "attività conservata" 200 "$public/api/activities"
[ -n "$activity" ] && has "attività conservata" "$activity"

step "errori del proxy senza il percorso del webhook"
cd "$repo"
compose stop -t 10 ingestion >/dev/null 2>&1
cd "$tmp"
tunnel "?hub.mode=subscribe&hub.verify_token=$verify_token&hub.challenge=x" >/dev/null && fail "webhook riuscito con ingestion fermo"
cd "$repo"
compose stop -t 10 gateway >/dev/null 2>&1
cd "$tmp"
tunnel "?hub.mode=subscribe&hub.verify_token=$verify_token&hub.challenge=x" >/dev/null && fail "webhook riuscito con il gateway fermo"
sleep 2
cd "$repo"
collect

step "nessun segreto in log e docker inspect"
grep -q '"level":"error"' "$tmp/all.log" || fail "nessun errore del proxy nei log: la verifica del webhook non prova nulla"
for file in "$secrets"/*; do
    name=${file##*/}
    # I certificati sono pubblici.
    # Di ngrok.yml è segreto solo il token: le altre righe (version: 3, ...) sono testo comune.
    case $name in ca_root.pem | *.0 | ngrok.yml) continue ;; esac
    [ -s "$file" ] || continue
    { grep -v -- '-----' "$file" || true; } | tr -d '\r' | grep . >"$tmp/needles" || true
    # L'ultima riga senza a capo è compresa.
    ! grep -qF -f "$tmp/needles" "$tmp/all.log" || fail "il valore di $name è nei log"
    ! grep -qF -f "$tmp/needles" "$tmp/all.inspect" || fail "il valore di $name è in docker inspect"
done
! grep -qF -- "$WRONG_PASSWORD" "$tmp/all.log" || fail "la password errata iniettata è nei log"
! grep -qF -- "$WRONG_PASSWORD" "$tmp/all.inspect" || fail "la password errata iniettata è in docker inspect"
! grep -qF -- "$NGROK_TOKEN" "$tmp/all.log" || fail "il token di ngrok è nei log"
! grep -qF -- "$NGROK_TOKEN" "$tmp/all.inspect" || fail "il token di ngrok è in docker inspect"
for value in "$PASSWORD" "$EMAIL"; do
    ! grep -qF -- "$value" "$tmp/all.log" || fail "dati dell'utente nei log"
done

if [ "$failures" -ne 0 ]; then
    echo "smoke.sh: $failures verifiche fallite" >&2
    exit 1
fi
echo "smoke.sh: tutto verde"
