#!/usr/bin/env bash
# Costruisce l'immagine di Caddy con il web (metrica-web:test) e ne verifica TLS ed esposizione con backend finti
# (REQ-002, REQ-008, REQ-009, REQ-010, REQ-012, REQ-021, AC-002, AC-005). Servono Docker, openssl e curl; funziona con
# Git Bash su Windows e in Linux. CA e valori sono sintetici; le porte sono pubblicate solo su 127.0.0.1.
set -euo pipefail
export MSYS_NO_PATHCONV=1   # Git Bash non deve riscrivere i percorsi interni ai contenitori

cd "$(dirname "$0")/../.."

readonly DOCKERFILE=deploy/docker/web.Dockerfile
readonly IMAGE=metrica-web:test
readonly RUN_ID="metrica-caddy-test-$$"
readonly HOST=metrica.home.arpa                  # predefinito di METRICA_HOST: qui non si imposta
readonly INTERNAL=identity.metrica.internal      # sito interno verso identity (porta 8443)
readonly SECRET="SINTETICO-percorso-webhook-0123456789abcdef-$$"
readonly UPLOAD_BYTES=$((32 * 1024 * 1024))

tmp=$(mktemp -d)
# Percorso della cartella temporanea come lo vuole il client Docker (su Windows non è quello di Git Bash).
hosttmp=$(cygpath -m "$tmp" 2>/dev/null || printf '%s' "$tmp")
failures=0

cleanup() {
    local ids
    ids=$(docker ps -aq --filter "name=^/?$RUN_ID-" 2>/dev/null || true)
    [ -z "$ids" ] || docker rm -f -v $ids >/dev/null 2>&1 || true
    docker network rm "$RUN_ID-net" >/dev/null 2>&1 || true
    rm -rf "$tmp"
}
trap cleanup EXIT

fail() { echo "  FALLITO: $*" >&2; failures=$((failures + 1)); }

# --- Immagini di base fissate per digest (REQ-005) ---
unpinned=$(tr -d '\r' <"$DOCKERFILE" | grep -E '^FROM ' | grep -vE '@sha256:[0-9a-f]{64}( |$)' || true)
[ -z "$unpinned" ] || fail "FROM senza digest: $unpinned"

echo "== costruzione $IMAGE"
docker build --platform linux/amd64 -f "$DOCKERFILE" -t "$IMAGE" . </dev/null

# --- Contenuto dell'immagine ---
echo "== contenuto dell'immagine"
user=$(docker image inspect --format '{{.Config.User}}' "$IMAGE")
case "$user" in
    "" | root | root:* | 0 | 0:*) fail "utente '$user'" ;;
esac
docker create --name "$RUN_ID-fs" "$IMAGE" >/dev/null
docker export "$RUN_ID-fs" >"$tmp/fs.tar"
docker rm -v "$RUN_ID-fs" >/dev/null
tar -tf - <"$tmp/fs.tar" >"$tmp/files"
grep -qx "srv/index.html" "$tmp/files" || fail "manca srv/index.html"
found=$(grep -E '^srv/.*\.(ts|tsx|map)$|^srv/.*(node_modules|package\.json|pnpm-lock)|(^|/)\.env(\.[^/]*)?$|^src/|\.(key|pfx|p12)$|^run/secrets/' "$tmp/files" | head -5 || true)
[ -z "$found" ] || fail "file non ammessi: $found"
found=$(grep -E '\.(pem|crt)$' "$tmp/files" | grep -vE '^(etc/ssl/|etc/ssl1\.1/|usr/share/ca-certificates/|usr/local/share/ca-certificates/)' || true)
[ -z "$found" ] || fail "certificati fuori dalle radici di sistema: $found"
asset=$(grep -E '^srv/assets/.*\.js$' "$tmp/files" | head -1 || true)
[ -n "$asset" ] || fail "nessun file JavaScript in srv/assets"
docker image inspect --format '{{json .Config.Env}}' "$IMAGE" >"$tmp/meta"
docker history --no-trunc --format '{{.CreatedBy}}' "$IMAGE" >>"$tmp/meta"
! grep -qiE 'password=|secret|token=|private key|sintetico' "$tmp/meta" || fail "possibili segreti in .Config.Env o in docker history"

# --- CA di prova (la genererà lo script dei segreti, T06) ---
mkdir "$tmp/secrets"
chmod 755 "$tmp/secrets"   # leggibile dall'utente di Caddy anche con umask 077
(
    cd "$tmp"
    cat >ca.cnf <<'EOF'
[req]
distinguished_name = dn
x509_extensions = v3
prompt = no
[dn]
CN = Metrica CA di prova
[v3]
basicConstraints = critical, CA:TRUE, pathlen:1
keyUsage = critical, keyCertSign, cRLSign
subjectKeyIdentifier = hash
EOF
    openssl req -x509 -newkey rsa:2048 -nodes -days 30 -config ca.cnf -keyout secrets/ca_root.key -out secrets/ca_root.pem 2>/dev/null
    openssl req -x509 -newkey rsa:2048 -nodes -days 30 -config ca.cnf -keyout altra.key -out altra.pem 2>/dev/null
    chmod 644 secrets/*
)

# --- Senza i file della CA Caddy non parte: non deve mai generarne una sua ---
echo "== avvio senza CA"
status=0
timeout -k 10 40 docker run --rm --name "$RUN_ID-noca" --network none "$IMAGE" >"$tmp/out" 2>&1 || status=$?
if [ "$status" -eq 0 ] || [ "$status" -eq 124 ] || [ "$status" -eq 137 ]; then
    docker rm -f -v "$RUN_ID-noca" >/dev/null 2>&1 || true
    fail "avvio senza CA: uscita $status, attesa diversa da zero"
fi
grep -q "ca_root" "$tmp/out" || fail "avvio senza CA: l'errore non nomina il file"

# --- Rete, backend finti, Caddy ---
echo "== avvio"
docker network create "$RUN_ID-net" >/dev/null
node_image=$(tr -d '\r' <"$DOCKERFILE" | sed -n 's/^FROM \([^ ]*\) AS build$/\1/p')
# Il backend risponde con ciò che ha ricevuto e scrive una riga per richiesta (senza il percorso).
backend_js='require("http").createServer((q, r) => { let n = 0; q.on("data", c => n += c.length); q.on("end", () => {
console.log("RICHIESTA"); r.setHeader("content-type", "application/json");
r.end(JSON.stringify({ backend: process.env.NAME, method: q.method, url: q.url, bytes: n, headers: q.headers })); }); })
.listen(Number(process.env.PORT));'
for backend in gateway:5080 identity:5083; do
    docker run -d --name "$RUN_ID-${backend%:*}" --network "$RUN_ID-net" --network-alias "${backend%:*}" \
        -e "NAME=${backend%:*}" -e "PORT=${backend#*:}" "$node_image" node -e "$backend_js" >/dev/null
done
# --dns 127.0.0.1: i nomi dei contenitori si risolvono, gli altri no. Senza, con il gateway spento il nome "gateway"
# può essere risolto dal DNS della rete di casa e la richiesta finire fuori da Docker.
docker create --name "$RUN_ID-web" --network "$RUN_ID-net" --network-alias "$INTERNAL" --dns 127.0.0.1 \
    -p 127.0.0.1::80 -p 127.0.0.1::443 -p 127.0.0.1::8443 -p 127.0.0.1::8081 "$IMAGE" >/dev/null
docker cp "$hosttmp/secrets" "$RUN_ID-web:/run/secrets" >/dev/null
docker start "$RUN_ID-web" >/dev/null

port() { docker port "$RUN_ID-web" "$1/tcp" | head -1 | sed 's/.*://' | tr -d '\r'; }
p80=$(port 80)
p443=$(port 443)
p8443=$(port 8443)
p8081=$(port 8081)

cd "$tmp"
# Con Schannel (curl di Windows) una CA privata senza CRL va accettata senza controllo di revoca.
curl_tls=()
if curl -V | grep -q Schannel; then curl_tls=(--ssl-revoke-best-effort); fi

# req <argomenti di curl>: stampa lo stato HTTP (000 se la connessione o il TLS falliscono); corpo in body, intestazioni in head.
req() {
    : >body
    : >head
    curl -s --path-as-is --max-time 60 ${curl_tls[@]+"${curl_tls[@]}"} --cacert secrets/ca_root.pem \
        --resolve "$HOST:$p443:127.0.0.1" --resolve "$HOST:$p8443:127.0.0.1" \
        --resolve "$INTERNAL:$p443:127.0.0.1" --resolve "$INTERNAL:$p8443:127.0.0.1" \
        -o body -D head -w '%{http_code}' "$@" || true
}
expect() { # <etichetta> <stato atteso> <argomenti di curl>
    local label=$1 wanted=$2 got
    shift 2
    got=$(req "$@")
    [ "$got" = "$wanted" ] || fail "$label: stato $got, atteso $wanted"
}
has() { grep -qF -- "$2" body || fail "$1: il corpo non contiene $2"; }
lacks() { ! grep -qF -- "$2" body || fail "$1: il corpo contiene $2"; }

ready=no
for _ in $(seq 1 30); do
    if [ "$(req "https://$HOST:$p443/")" = 200 ] && [ "$(req "https://$HOST:$p443/api/pronto")" = 200 ] \
        && [ "$(req "https://$INTERNAL:$p8443/pronto")" = 200 ]; then
        ready=yes
        break
    fi
    sleep 1
done
if [ "$ready" != yes ]; then
    docker logs "$RUN_ID-web" >&2 || true
    fail "Caddy o i backend non rispondono"
    exit 1
fi

public="https://$HOST:$p443"
internal="https://$INTERNAL:$p8443"

echo "== redirect da http"
expect "redirect" 308 -H "Host: $HOST" "http://127.0.0.1:$p80/attivita/1?pagina=2"
grep -qiF "Location: https://$HOST/attivita/1?pagina=2" head || fail "redirect: $(grep -i '^location' head)"
expect "redirect da un altro nome" 308 -H "Host: altro.test" "http://127.0.0.1:$p80/"
grep -qiF "Location: https://$HOST/" head || fail "redirect da un altro nome: $(grep -i '^location' head)"
expect "redirect del webhook sulla 80" 308 "http://127.0.0.1:$p80/webhooks/strava/x"

echo "== certificato"
expect "certificato della CA di prova" 200 "$public/"
expect "un'altra CA non lo accetta" 000 --cacert altra.pem "$public/"
expect "nome sconosciuto" 000 --resolve "altro.test:$p443:127.0.0.1" "https://altro.test:$p443/"

echo "== statici e rotte della SPA"
for path in / /attivita /piani/123/confronto /index.html; do
    expect "SPA $path" 200 -L "$public$path"
    has "SPA $path" 'id="root"'
    grep -qiE '^cache-control: *no-cache' head || fail "SPA $path: manca Cache-Control no-cache"
done
expect "file statico" 200 "$public/${asset#srv/}"
grep -qiE '^content-type: *(text|application)/javascript' head || fail "tipo del file JavaScript"
lacks "file statico" 'id="root"'
grep -qiE '^cache-control:.*immutable' head || fail "file statico: manca immutable"
expect "asset inesistente" 404 "$public/assets/non-esiste.js"
! grep -qiE '^cache-control:.*immutable' head || fail "asset inesistente: il 404 ha immutable"

echo "== inoltro di /api"
expect "/api" 200 -H "X-Forwarded-For: 6.6.6.6" -H "X-Forwarded-Proto: http" -H "X-Forwarded-Host: falso.test" \
    -H "Forwarded: for=6.6.6.6" "$public/api/activities/1?x=1"
has "/api" '"backend":"gateway"'
has "/api" '"url":"/api/activities/1?x=1"'
has "/api" '"x-forwarded-proto":"https"'
has "/api" '"x-forwarded-for":"'
lacks "/api: intestazioni del client" '6.6.6.6'
lacks "/api: intestazioni del client" 'falso.test'

echo "== sito interno"
expect "sito interno" 200 -H "X-Forwarded-For: 6.6.6.6" -H "X-Forwarded-Proto: http" "$internal/connect/token"
has "sito interno" '"backend":"identity"'
has "sito interno" '"url":"/connect/token"'
has "sito interno" '"x-forwarded-proto":"https"'
lacks "sito interno: X-Forwarded-For" '6.6.6.6'
# La cache dei certificati di Caddy è una sola: il TLS può riuscire, ma la richiesta si ferma sul 404.
expect "8443 col nome pubblico" 404 "https://$HOST:$p8443/connect/token"
lacks "8443 col nome pubblico" '"backend"'
expect "443 col nome interno" 404 "https://$INTERNAL:$p443/connect/token"
lacks "443 col nome interno" '"backend"'
for target in "$INTERNAL" "$INTERNAL:8443" identity identity:5083; do
    expect "443 con Host $target" 404 -H "Host: $target" "$public/connect/token"
    lacks "443 con Host $target" '"backend"'
    expect "8081 con Host $target" 404 -H "Host: $target" "http://127.0.0.1:$p8081/connect/token"
    lacks "8081 con Host $target" '"backend"'
    expect "80 con Host $target" 308 -H "Host: $target" "http://127.0.0.1:$p80/connect/token"
    lacks "80 con Host $target" '"backend"'
done
expect "443 con Host interno" 404 -H "Host: $INTERNAL" "$public/connect/token"
expect "8443 con Host pubblico" 404 -H "Host: $HOST" "$internal/connect/token"

# Come lo vede un servizio: dalla rete interna, fidandosi della sola CA.
docker run --rm --name "$RUN_ID-client" --network "$RUN_ID-net" -e "CA=$(cat secrets/ca_root.pem)" "$node_image" sh -c \
    'printf "%s\n" "$CA" >/tmp/ca.pem && NODE_EXTRA_CA_CERTS=/tmp/ca.pem node -e "fetch(\"https://'"$INTERNAL"':8443/x\").then(r => r.text()).then(console.log)"' \
    >body 2>&1 || true
has "sito interno dalla rete" '"backend":"identity"'

echo "== porta del tunnel (8081)"
tunnel="http://127.0.0.1:$p8081"
expect "webhook GET" 200 "$tunnel/webhooks/strava/$SECRET?hub.mode=subscribe&hub.challenge=abc"
has "webhook GET" '"backend":"gateway"'
has "webhook GET" "\"url\":\"/webhooks/strava/$SECRET?hub.mode=subscribe&hub.challenge=abc\""
expect "webhook POST" 200 -H "X-Forwarded-For: 6.6.6.6" -H "X-Forwarded-Proto: https" -H "Content-Type: application/json" \
    --data '{"object_type":"activity"}' "$tunnel/webhooks/strava/$SECRET"
lacks "webhook: X-Forwarded-For" '6.6.6.6'
has "webhook: proto" '"x-forwarded-proto":"http"'

before=$(docker logs "$RUN_ID-gateway" 2>&1 | grep -c RICHIESTA || true)
for path in / /index.html /api /api/activities /connect/token /webhooks /webhooks/strava /webhooks/strava/ \
    /webhooks/strava/. /webhooks/strava/.. "/webhooks/strava/$SECRET/" "/webhooks/strava/$SECRET/altro" \
    /webhooks/strava/../../api/activities "/webhooks/strava/$SECRET/../../../api" \
    /webhooks/strava/%2e%2e/%2e%2e/api/activities /webhooks/strava/%2E%2E /webhooks/strava/..%2f..%2fapi%2factivities \
    "/webhooks/strava/$SECRET%2f..%2f..%2fapi" /api/identity/..%2f..%2fwebhooks/strava/x /api/..%2fwebhooks/strava/x \
    /api/%2e%2e/webhooks/strava/x /x/../webhooks/strava/x /api/../webhooks/strava/x "/WEBHOOKS/STRAVA/$SECRET" \
    "/Webhooks/strava/$SECRET" "//webhooks/strava/$SECRET" "/webhooks//strava/$SECRET" "/webhooks/strava//$SECRET" \
    "/webhooks%2fstrava%2f$SECRET" "/%77ebhooks/strava/$SECRET" '/webhooks/strava/..\..\api' /webhooks/strava/a%00; do
    expect "8081 $path" 404 "$tunnel$path"
    lacks "8081 $path" '"backend"'
done
for method in PUT DELETE PATCH OPTIONS; do
    expect "8081 $method" 404 -X "$method" "$tunnel/webhooks/strava/$SECRET"
done
after=$(docker logs "$RUN_ID-gateway" 2>&1 | grep -c RICHIESTA || true)
[ "$before" -gt 0 ] || fail "nessuna richiesta nei log del gateway: il confronto non prova nulla"
[ "$before" = "$after" ] || fail "il gateway ha ricevuto $((after - before)) richieste che dovevano fermarsi su Caddy"

echo "== dimensione del corpo"
head -c "$UPLOAD_BYTES" /dev/zero >big
expect "corpo di 32 MiB" 200 -H "Content-Type: application/octet-stream" --data-binary @big "$public/api/ingestion/upload"
has "corpo di 32 MiB" "\"bytes\":$UPLOAD_BYTES"
head -c $((34 * 1024 * 1024)) /dev/zero >big
expect "corpo di 34 MiB" 413 -H "Content-Type: application/octet-stream" --data-binary @big "$public/api/ingestion/upload"
head -c $((1024 * 1024)) /dev/zero >big
expect "corpo grande sul webhook" 413 -H "Content-Type: application/json" --data-binary @big "$tunnel/webhooks/strava/$SECRET"
rm -f big

echo "== utente, amministrazione, CA"
uid=$(docker exec "$RUN_ID-web" id -u | tr -d '\r')
[ "$uid" != 0 ] || fail "Caddy gira da root"
! docker exec "$RUN_ID-web" wget -q -T 5 -O - http://127.0.0.1:2019/config/ >/dev/null 2>&1 || fail "admin endpoint in ascolto"
docker exec "$RUN_ID-web" sh -c 'test ! -e /data/caddy/pki/authorities/local/root.key' || fail "Caddy ha generato una radice"

echo "== log senza il percorso del webhook"
docker stop -t 5 "$RUN_ID-gateway" >/dev/null
readonly COOKIE="SINTETICO-cookie-sessione-$$"
cookie=(-H "Cookie: metrica.session=$COOKIE")
expect "webhook con gateway spento" 502 "${cookie[@]}" --data '{}' "$tunnel/webhooks/strava/$SECRET"
expect "webhook GET con gateway spento" 502 "${cookie[@]}" "$tunnel/webhooks/strava/$SECRET?hub.challenge=abc"
expect "/api con gateway spento" 502 "${cookie[@]}" -H "Referer: $public/webhooks/strava/$SECRET" "$public/api/webhooks/strava/$SECRET"
req "${cookie[@]}" "$tunnel/webhooks/strava/$SECRET/altro" >status
sleep 1
docker logs "$RUN_ID-web" >logs 2>&1
grep -qE '"level":"error"' logs || fail "nessun errore del proxy nei log: la verifica del segreto non prova nulla"
! grep -qF -- "$SECRET" logs || fail "il segreto del webhook è nei log di Caddy"
! grep -qF -- "$COOKIE" logs || fail "il cookie di sessione è nei log di Caddy"
! grep -qiE 'acme|installing root certificate|certificate installed' logs || fail "ACME o installazione della CA nei log"

if [ "$failures" -ne 0 ]; then
    echo "caddy.sh: $failures verifiche fallite" >&2
    exit 1
fi
echo "caddy.sh: tutto verde"
