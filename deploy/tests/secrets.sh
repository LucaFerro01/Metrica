#!/usr/bin/env bash
# Verifica deploy/scripts/init-secrets.sh e deploy/postgres/prod/02-role-passwords.sh (REQ-013…016, REQ-022, DEC-008,
# DEC-012, DEC-013, DEC-014, AC-006). Servono Docker, openssl, curl e l'SDK .NET; funziona con Git Bash e in Linux.
# Tutto è sintetico e sta in cartelle temporanee; contenitori, volumi e rete hanno un nome proprio e vengono rimossi.
set -euo pipefail
# Git Bash non deve riscrivere i percorsi interni ai contenitori (solo per Docker: openssl ha bisogno della conversione).
docker() { MSYS_NO_PATHCONV=1 command docker "$@"; }

cd "$(dirname "$0")/../.."
repo=$PWD

readonly SCRIPT=deploy/scripts/init-secrets.sh
readonly ROLES_SCRIPT=deploy/postgres/prod/02-role-passwords.sh
readonly PG_IMAGE=docker.io/timescale/timescaledb:latest-pg16
readonly WEB_IMAGE=metrica-web:test
readonly RUN_ID="metrica-secrets-test-$$"
readonly HOST=metrica.home.arpa
readonly INTERNAL=identity.metrica.internal
# L'hash del soggetto dipende solo dal nome della CA, non dalla chiave: il compose di produzione lo scrive fisso.
readonly CA_HASH=e95042ad
readonly SERVICES=(identity ingestion activities analytics training_plan)

tmp=$(mktemp -d)
failures=0

cleanup() {
    local ids
    ids=$(docker ps -aq --filter "name=^/?$RUN_ID-" 2>/dev/null || true)
    [ -z "$ids" ] || docker rm -f -v $ids >/dev/null 2>&1 || true
    ids=$(docker volume ls -q --filter "name=^$RUN_ID-" 2>/dev/null || true)
    [ -z "$ids" ] || docker volume rm $ids >/dev/null 2>&1 || true
    docker network rm "$RUN_ID-net" >/dev/null 2>&1 || true
    rm -rf "$tmp"
}
trap cleanup EXIT

fail() { echo "  FALLITO: $*" >&2; failures=$((failures + 1)); }
# Percorso come lo vuole il client Docker e dotnet (su Windows non è quello di Git Bash).
native() { cygpath -m "$1" 2>/dev/null || printf '%s' "$1"; }

[ -f "$SCRIPT" ] || { echo "FALLITO: manca $SCRIPT" >&2; exit 1; }
[ -f "$ROLES_SCRIPT" ] || { echo "FALLITO: manca $ROLES_SCRIPT" >&2; exit 1; }

secrets=$tmp/secrets
maps=$tmp/maps

# init <cartella> [mappe]: esegue lo script con una umask permissiva (i permessi li deve imporre lui).
init() {
    (umask 000; METRICA_MAPS_PATH="${2:-$maps}" bash "$repo/$SCRIPT" "$1") >"$tmp/out" 2>&1
}

echo "== generazione"
init "$secrets" || { cat "$tmp/out" >&2; echo "FALLITO: init-secrets.sh" >&2; exit 1; }

expected=(db_admin_password signing_key.pem encryption_key.pem token_key gateway_client_secret ingestion_client_secret
    strava_client_id strava_client_secret strava_webhook_path strava_webhook_verify ngrok.yml ca_root.pem ca_root.key
    "$CA_HASH.0")
for s in "${SERVICES[@]}"; do expected+=("db_role_$s" "cs_$s"); done
got=$(ls -A "$secrets" | LC_ALL=C sort)
want=$(printf '%s\n' "${expected[@]}" | LC_ALL=C sort)
[ "$got" = "$want" ] || fail "file diversi dall'atteso: $(diff <(echo "$want") <(echo "$got") | tr '\n' ' ')"
[ -d "$maps" ] || fail "manca la cartella delle mappe"

echo "== formati"
value() { cat "$secrets/$1"; }
# Nessun file finisce con un a capo né contiene CR (PEM: a capo interni ammessi).
for f in "${expected[@]}"; do
    [ -f "$secrets/$f" ] || continue
    if [ -s "$secrets/$f" ]; then
        last=$(tail -c 1 "$secrets/$f" | od -An -tx1 | tr -d ' ')
        [ "$last" != 0a ] && [ "$last" != 0d ] || fail "$f: a capo finale"
    fi
    [ "$(tr -cd '\r' <"$secrets/$f" | wc -c)" -eq 0 ] || fail "$f: contiene CR"
done
for f in strava_client_id strava_client_secret ngrok.yml; do
    [ -f "$secrets/$f" ] && [ ! -s "$secrets/$f" ] || fail "$f: deve esistere ed essere vuoto"
done
random=(db_admin_password gateway_client_secret ingestion_client_secret strava_webhook_path strava_webhook_verify)
for s in "${SERVICES[@]}"; do random+=("db_role_$s"); done
for f in "${random[@]}"; do
    v=$(value "$f")
    [[ $v =~ ^[A-Za-z0-9._~-]{32,}$ ]] || fail "$f: formato o lunghezza"
    [[ $v != .* && $v != dev_only_* ]] || fail "$f: inizio non ammesso"
done
distinct=$(for f in "${random[@]}"; do value "$f"; echo; done | sort -u | wc -l)
[ "$distinct" -eq "${#random[@]}" ] || fail "segreti casuali ripetuti"
[ "$(openssl base64 -d -A -in "$secrets/token_key" | wc -c)" -eq 32 ] || fail "token_key: non sono 32 byte in base64"

names=(Identity Ingestion Activities Analytics TrainingPlan)
for i in "${!SERVICES[@]}"; do
    s=${SERVICES[$i]}
    [ "$(value "cs_$s")" = "Host=postgres;Port=5432;Database=metrica;Username=${s}_svc;Password=$(value "db_role_$s")" ] \
        || fail "cs_$s non coerente con db_role_$s"
done

for f in signing_key.pem encryption_key.pem; do
    head -1 "$secrets/$f" | grep -q -- '-----BEGIN PRIVATE KEY-----' || fail "$f: non è PKCS#8 non cifrata"
    bits=$(openssl pkey -in "$secrets/$f" -noout -text 2>/dev/null | sed -n 's/^Private-Key: (\([0-9]*\) bit.*/\1/p')
    [ "${bits:-0}" -ge 2048 ] || fail "$f: RSA di ${bits:-?} bit"
    openssl rsa -in "$secrets/$f" -check -noout >/dev/null 2>&1 || fail "$f: chiave RSA non valida"
done
! cmp -s "$secrets/signing_key.pem" "$secrets/encryption_key.pem" || fail "firma e cifratura usano la stessa chiave"

echo "== CA"
openssl x509 -in "$secrets/ca_root.pem" -noout -text | tr -d '\r' >"$tmp/ca.txt"
ext() { grep -A"$2" "X509v3 $1:" "$tmp/ca.txt" || true; }
ext "Basic Constraints" 1 | grep -q 'critical' || fail "basicConstraints non critico"
ext "Basic Constraints" 1 | grep -q 'CA:TRUE, pathlen:1' || fail "basicConstraints: attesi CA:TRUE, pathlen:1"
ext "Key Usage" 1 | grep -q 'critical' || fail "keyUsage non critico"
ext "Key Usage" 1 | tail -1 | grep -qx ' *Certificate Sign, CRL Sign' || fail "keyUsage: attesi keyCertSign, cRLSign"
grep -q 'X509v3 Subject Key Identifier:' "$tmp/ca.txt" || fail "manca subjectKeyIdentifier"
ext "Name Constraints" 8 | grep -q 'critical' || fail "nameConstraints assente o non critico"
grep -qE "DNS:$HOST\$" "$tmp/ca.txt" || fail "nameConstraints: manca $HOST"
grep -qE "DNS:$INTERNAL\$" "$tmp/ca.txt" || fail "nameConstraints: manca $INTERNAL"
grep -q 'IP:0.0.0.0/0.0.0.0' "$tmp/ca.txt" || fail "nameConstraints: gli indirizzi IP non sono esclusi"
head -1 "$secrets/ca_root.key" | grep -q -- '-----BEGIN PRIVATE KEY-----' || fail "ca_root.key: cifrata o di altro formato"
[ "$(openssl x509 -in "$secrets/ca_root.pem" -noout -pubkey | tr -d '\r')" = "$(openssl pkey -in "$secrets/ca_root.key" -pubout | tr -d '\r')" ] \
    || fail "ca_root.key non è la chiave di ca_root.pem"
cmp -s "$secrets/ca_root.pem" "$secrets/$CA_HASH.0" || fail "$CA_HASH.0 diverso da ca_root.pem"
[ "$(openssl x509 -in "$secrets/ca_root.pem" -noout -subject_hash | tr -d '\r')" = "$CA_HASH" ] || fail "hash del soggetto diverso da $CA_HASH"

# signed <nome alternativo>: firma con la CA un certificato per quel nome e dice se openssl lo accetta.
signed() {
    (
        cd "$tmp"
        openssl req -newkey rsa:2048 -nodes -config leaf.cnf -keyout leaf.key -out leaf.csr 2>/dev/null
        printf 'subjectAltName=%s\nbasicConstraints=CA:FALSE\n' "$1" >leaf.ext
        openssl x509 -req -in leaf.csr -CA secrets/ca_root.pem -CAkey secrets/ca_root.key -set_serial 1 -days 2 -extfile leaf.ext -out leaf.pem 2>/dev/null
        openssl verify -CAfile secrets/ca_root.pem leaf.pem >/dev/null 2>&1
    )
}
printf '[req]\ndistinguished_name=dn\nprompt=no\n[dn]\nO=prova\n' >"$tmp/leaf.cnf"
signed "DNS:$HOST" || fail "certificato per $HOST rifiutato"
signed "DNS:$INTERNAL" || fail "certificato per $INTERNAL rifiutato"
! signed "DNS:banca.test" || fail "la CA vale anche per banca.test"
! signed "IP:192.0.2.1" || fail "la CA vale anche per un indirizzo IP"

echo "== permessi"
: >"$tmp/probe"
chmod 600 "$tmp/probe"
if [ "$(stat -c %a "$tmp/probe")" = 600 ]; then
    [ "$(stat -c %a "$secrets")" = 700 ] || fail "cartella dei segreti: $(stat -c %a "$secrets")"
    [ "$(stat -c %a "$maps")" = 755 ] || fail "cartella delle mappe: $(stat -c %a "$maps")"
    for f in "${expected[@]}"; do
        [ "$(stat -c %a "$secrets/$f" 2>/dev/null)" = 644 ] || fail "$f: permessi diversi da 644"
    done
else
    echo "  (il filesystem non conserva i permessi: si verificano in un contenitore Linux)"
    sdk_image=$(tr -d '\r' <deploy/docker/service.Dockerfile | sed -n 's/^FROM \([^ ]*sdk[^ ]*\).*/\1/p' | head -1)
    cat >"$tmp/perms.sh" <<'EOS'
set -eu
cd /t
export METRICA_MAPS_PATH=/x/maps
umask 000
mkdir /x /x/foreign
chmod 755 /x/foreign
: >/x/foreign/altro.txt
! bash deploy/scripts/init-secrets.sh /x/foreign >/dev/null 2>&1
[ "$(stat -c %a /x/foreign)" = 755 ] || { echo "cartella estranea modificata"; exit 1; }
for run in 1 2; do
    bash deploy/scripts/init-secrets.sh /x/s >/dev/null
    [ "$(stat -c %a /x/s)" = 700 ] || { echo "segreti: $(stat -c %a /x/s)"; exit 1; }
    [ "$(stat -c %a /x/maps)" = 755 ] || { echo "mappe: $(stat -c %a /x/maps)"; exit 1; }
    for f in /x/s/* /x/s/.[!.]*; do
        [ ! -e "$f" ] || [ "$(stat -c %a "$f")" = 644 ] || { echo "$f: $(stat -c %a "$f")"; exit 1; }
    done
    [ "$(ls -A /x/s | wc -l)" -eq 24 ] || { echo "file: $(ls -A /x/s | wc -l)"; exit 1; }
    chmod 600 /x/s/token_key   # la seconda esecuzione deve riportarlo a 644
done
echo PERMESSI-OK
EOS
    if docker image inspect "$sdk_image" >/dev/null 2>&1; then
        mkdir -p "$tmp/perms/t/deploy"
        cp -r deploy/scripts "$tmp/perms/t/deploy/"
        cp "$tmp/perms.sh" "$tmp/perms/t/"
        docker create --name "$RUN_ID-perms" --network none --entrypoint bash "$sdk_image" /t/perms.sh >/dev/null
        tar -C "$tmp/perms" --mode='u=rwX,go=rX' -cf - t | docker cp - "$RUN_ID-perms:/"
        docker start -a "$RUN_ID-perms" >"$tmp/perms.log" 2>&1 || true
        grep -qx PERMESSI-OK "$tmp/perms.log" || fail "permessi in Linux: $(cat "$tmp/perms.log")"
    else
        fail "permessi non verificati: manca l'immagine $sdk_image (non viene scaricata)"
    fi
fi

# Nessun valore nell'uscita: i segreti per intero, i PEM riga per riga.
no_values() {
    local f
    for f in "${expected[@]}"; do
        [ -s "$secrets/$f" ] || continue
        grep -v -- '-----' "$secrets/$f" | grep . >"$tmp/needles" || true
        ! grep -qF -f "$tmp/needles" "$tmp/out" || fail "$1: l'uscita contiene il valore di $f"
    done
}
no_values "prima generazione"

echo "== rieseguibile senza cambiare nulla"
printf 'sintetico-12345' >"$secrets/strava_client_id"   # compilato dall'utente
snapshot() { (cd "$secrets" && for f in $(ls -A | LC_ALL=C sort); do printf '%s %s %s\n' "$f" "$(cksum <"$f")" "$(stat -c %Y "$f")"; done); }
before=$(snapshot)
sleep 1
init "$secrets" || fail "seconda esecuzione fallita: $(cat "$tmp/out")"
[ "$(snapshot)" = "$before" ] || fail "la seconda esecuzione ha modificato dei file"
no_values "seconda esecuzione"

echo "== recupero di un file mancante"
old=$(value cs_activities)
rm "$secrets/cs_activities" "$secrets/$CA_HASH.0"
init "$secrets" || fail "rigenerazione fallita: $(cat "$tmp/out")"
[ "$(value cs_activities)" = "$old" ] || fail "cs_activities rigenerata diversa: la password del ruolo deve restare"
cmp -s "$secrets/ca_root.pem" "$secrets/$CA_HASH.0" || fail "$CA_HASH.0 non rigenerato"

echo "== errori"
# refuses <etichetta> <testo atteso> [cartella]: l'esecuzione fallisce, nomina il problema e non stampa valori.
refuses() {
    if init "${3:-$secrets}"; then fail "$1: lo script non è fallito"; fi
    grep -qF -- "$2" "$tmp/out" || fail "$1: il messaggio non nomina $2"
    no_values "$1"
}
cp -p "$secrets/token_key" "$tmp/keep"
: >"$secrets/token_key"
refuses "segreto generato vuoto" token_key
cp -p "$tmp/keep" "$secrets/token_key"
mv "$secrets/db_role_identity" "$tmp/keep"
refuses "stringa di connessione senza password del ruolo" db_role_identity
[ ! -e "$secrets/db_role_identity" ] || fail "db_role_identity generato incoerente con cs_identity"
mv "$tmp/keep" "$secrets/db_role_identity"
mv "$secrets/ca_root.key" "$tmp/keep"
refuses "CA senza chiave" ca_root.key
mv "$tmp/keep" "$secrets/ca_root.key"
# Ogni caso guasta un file, verifica il rifiuto e rimette l'originale.
spoil() { cp -p "$secrets/$1" "$tmp/keep"; }
restore() { cp -p "$tmp/keep" "$secrets/$1"; }
for f in strava_client_id token_key db_role_ingestion; do
    for ending in '\n' '\r\n' '\r'; do
        spoil "$f"
        printf "$ending" >>"$secrets/$f"
        refuses "$f con fine riga" "$f"
        restore "$f"
    done
done
spoil cs_identity
printf 'Host=postgres;Port=5432;Database=metrica;Username=identity_svc;Password=%s' "SINTETICA-diversa-$$" >"$secrets/cs_identity"
refuses "cs_identity incoerente con db_role_identity" cs_identity
restore cs_identity
spoil ca_root.key
openssl genpkey -algorithm RSA -pkeyopt rsa_keygen_bits:2048 2>/dev/null | tr -d '\r' >"$secrets/ca_root.key"
refuses "chiave di un'altra CA" ca_root.key
restore ca_root.key
mkdir "$secrets/.lock"
refuses "esecuzione concorrente" .lock
[ -d "$secrets/.lock" ] || fail "il lock altrui è stato rimosso"
rmdir "$secrets/.lock"
mkdir "$secrets/.init.vecchio"
printf 'SINTETICO' >"$secrets/.init.vecchio/token_key"
init "$secrets" || fail "esecuzione con residui: $(cat "$tmp/out")"
[ ! -e "$secrets/.init.vecchio" ] || fail "residuo .init.* non rimosso"
[ ! -e "$secrets/.lock" ] || fail "lock non rimosso a fine esecuzione"
mkdir "$tmp/foreign"
printf 'x' >"$tmp/foreign/documento.txt"
refuses "cartella con contenuto estraneo" documento.txt "$tmp/foreign"
[ "$(ls -A "$tmp/foreign")" = documento.txt ] || fail "cartella estranea modificata"
if METRICA_HOST=altro.test init "$secrets"; then fail "nome diverso da quello della CA accettato"; fi
grep -qF altro.test "$tmp/out" || fail "nome cambiato: il messaggio non lo nomina"
if METRICA_HOST='x, permitted;DNS:banca.test' init "$tmp/secrets-host"; then fail "METRICA_HOST non valido accettato"; fi
[ ! -e "$tmp/secrets-host/ca_root.pem" ] || fail "METRICA_HOST non valido: CA creata"
refuses "cartella dentro il repository" repository "$repo/.secrets-test-$$"
[ ! -e "$repo/.secrets-test-$$" ] || { fail "segreti creati nel repository"; rm -rf "$repo/.secrets-test-$$"; }
METRICA_HOST=casa.test init "$tmp/altro" || fail "METRICA_HOST diverso: $(cat "$tmp/out")"
openssl x509 -in "$tmp/altro/ca_root.pem" -noout -text | grep -qE 'DNS:casa\.test' || fail "METRICA_HOST non usato nella CA"
cmp -s "$tmp/altro/ca_root.pem" "$tmp/altro/$CA_HASH.0" || fail "il nome della copia cambia da una CA all'altra"
! cmp -s "$tmp/altro/db_admin_password" "$secrets/db_admin_password" || fail "due generazioni con la stessa password"

# --- Caddy e .NET con la CA generata ---
echo "== Caddy con la CA generata"
docker build --platform linux/amd64 -f deploy/docker/web.Dockerfile -t "$WEB_IMAGE" . </dev/null
docker network create "$RUN_ID-net" >/dev/null
docker create --name "$RUN_ID-web" --network "$RUN_ID-net" --network-alias "$HOST" --network-alias "$INTERNAL" \
    --dns 127.0.0.1 -p 127.0.0.1::443 -p 127.0.0.1::8443 "$WEB_IMAGE" >/dev/null
mkdir -p "$tmp/run/secrets"
cp "$secrets/ca_root.pem" "$secrets/ca_root.key" "$tmp/run/secrets/"
tar -C "$tmp/run" --mode='u=rwX,go=rX' -cf - secrets | docker cp - "$RUN_ID-web:/run/"
docker start "$RUN_ID-web" >/dev/null
port() { docker port "$RUN_ID-web" "$1/tcp" | head -1 | sed 's/.*://' | tr -d '\r'; }
p443=$(port 443)
p8443=$(port 8443)
curl_tls=()
if curl -V | grep -q Schannel; then curl_tls=(--ssl-revoke-best-effort); fi
status() { # <nome> <porta>: stato HTTP, 000 se il TLS fallisce
    (cd "$secrets" && curl -s -o /dev/null --max-time 10 ${curl_tls[@]+"${curl_tls[@]}"} --cacert ca_root.pem \
        --resolve "$1:$2:127.0.0.1" -w '%{http_code}' "https://$1:$2/") || true
}
for _ in $(seq 1 30); do [ "$(status "$HOST" "$p443")" = 200 ] && break; sleep 1; done
[ "$(status "$HOST" "$p443")" = 200 ] || { fail "curl non accetta il certificato di $HOST"; docker logs "$RUN_ID-web" >&2; }
# Senza identity il sito interno risponde 502: il TLS però è riuscito.
[ "$(status "$INTERNAL" "$p8443")" = 502 ] || fail "curl non accetta il certificato di $INTERNAL"
for pair in "$HOST $p443" "$INTERNAL $p8443"; do
    read -r name p <<<"$pair"
    (cd "$secrets" && openssl s_client -connect "127.0.0.1:$p" -servername "$name" -verify_hostname "$name" \
        -CAfile ca_root.pem -verify_return_error </dev/null) >"$tmp/tls" 2>&1 || true
    grep -q 'Verify return code: 0 (ok)' "$tmp/tls" || fail "openssl non verifica $name: $(grep -i 'verify' "$tmp/tls" | head -3)"
done

echo "== .NET con SSL_CERT_DIR"
mkdir -p "$tmp/client/src" "$tmp/client/trust"
cat >"$tmp/client/src/client.csproj" <<'EOF'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net10.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <UseAppHost>false</UseAppHost>
  </PropertyGroup>
</Project>
EOF
cat >"$tmp/client/src/Program.cs" <<'EOF'
using System.Security.Cryptography.X509Certificates;

using var client = new HttpClient();
foreach (var url in args)
{
    try
    {
        using var response = await client.GetAsync(url);
        Console.WriteLine($"TLS-OK {url} {(int)response.StatusCode}");
    }
    catch (HttpRequestException e)
    {
        Console.WriteLine($"ERRORE {url} {e.HttpRequestError}");
    }
}

using var roots = new X509Store(StoreName.Root, StoreLocation.LocalMachine);
roots.Open(OpenFlags.ReadOnly);
Console.WriteLine($"RADICI {roots.Certificates.Count}");
EOF
dotnet build "$(native "$tmp/client/src/client.csproj")" -c Release -o "$(native "$tmp/client/app")" --nologo >"$tmp/build.log" 2>&1 \
    || { cat "$tmp/build.log" >&2; fail "client .NET non compilato"; }
cp "$secrets/ca_root.pem" "$secrets/$CA_HASH.0" "$tmp/client/trust/"
runtime_image=$(tr -d '\r' <deploy/docker/service.Dockerfile | sed -n 's/^FROM \([^ ]*aspnet[^ ]*\).*/\1/p' | head -1)
dotnet_client() { # <valore di SSL_CERT_DIR>
    docker rm -f "$RUN_ID-client" >/dev/null 2>&1 || true
    docker create --name "$RUN_ID-client" --network "$RUN_ID-net" -e "SSL_CERT_DIR=$1" --entrypoint dotnet "$runtime_image" \
        /client/app/client.dll "https://$HOST/" "https://$INTERNAL:8443/" >/dev/null
    tar -C "$tmp" --mode='u=rwX,go=rX' -cf - client/app client/trust | docker cp - "$RUN_ID-client:/"
    docker start -a "$RUN_ID-client" >"$tmp/dotnet" 2>&1 || true
}
dotnet_client /client/trust:/etc/ssl/certs
grep -q "TLS-OK https://$HOST/ 200" "$tmp/dotnet" || fail ".NET non accetta $HOST: $(cat "$tmp/dotnet")"
grep -q "TLS-OK https://$INTERNAL:8443/ 502" "$tmp/dotnet" || fail ".NET non accetta $INTERNAL: $(cat "$tmp/dotnet")"
[ "$(sed -n 's/^RADICI //p' "$tmp/dotnet" | tr -d '\r')" -gt 20 ] 2>/dev/null || fail "mancano le radici di sistema"
dotnet_client /etc/ssl/certs
[ "$(grep -c '^ERRORE' "$tmp/dotnet")" -eq 2 ] || fail "senza SSL_CERT_DIR della CA il client dovrebbe rifiutare i due nomi"

# --- Password dei ruoli ---
# start_db <nome> <modo dello script> <cartella dei segreti>: PostgreSQL con i due script di init e ogni istruzione nel log.
start_db() {
    docker volume create "$RUN_ID-$1" >/dev/null
    docker create --name "$RUN_ID-$1" -v "$RUN_ID-$1:/var/lib/postgresql/data" -e POSTGRES_USER=metrica -e POSTGRES_DB=metrica \
        -e POSTGRES_PASSWORD_FILE=/run/secrets/db_admin_password "$PG_IMAGE" postgres -c log_statement=all >/dev/null
    tar -C "$(dirname "$3")" --mode='u=rwX,go=rX' -cf - "$(basename "$3")" | docker cp - "$RUN_ID-$1:/run/"
    tar -C deploy/postgres/init --mode=0644 -cf - 01-schemas.sql | docker cp - "$RUN_ID-$1:/docker-entrypoint-initdb.d/"
    tar -C deploy/postgres/prod --mode="$2" -cf - 02-role-passwords.sh | docker cp - "$RUN_ID-$1:/docker-entrypoint-initdb.d/"
    docker start "$RUN_ID-$1" >/dev/null
}
# Pronto solo quando risponde su TCP: il server temporaneo dell'init ascolta solo sul socket.
wait_db() {
    local _
    for _ in $(seq 1 90); do
        docker exec "$RUN_ID-$1" pg_isready -q -h 127.0.0.1 >/dev/null 2>&1 && return 0
        [ "$(docker inspect --format '{{.State.Running}}' "$RUN_ID-$1")" = true ] || return 1
        sleep 1
    done
    return 1
}
# login <contenitore> <ruolo> <comando che stampa la password>: autenticazione sull'indirizzo di rete (su 127.0.0.1 è «trust»).
login() {
    docker exec "$RUN_ID-$1" sh -c "PGPASSWORD=\"\$($3)\" psql -X -w -h \"\$(hostname -i)\" -U $2 -d metrica -tAc 'select current_user'" 2>&1 \
        | grep -qx "$2"
}
rejects_dev() { # <contenitore>
    local s
    for s in "${SERVICES[@]}"; do
        ! login "$1" "${s}_svc" "echo dev_only_$s" || fail "$1: ${s}_svc accetta ancora la password di sviluppo"
    done
}

docker image inspect "$PG_IMAGE" >/dev/null 2>&1 || docker pull "$PG_IMAGE" >/dev/null
for mode in 0644 0755; do   # 0644: lo script viene letto con «source»; 0755: eseguito
    echo "== password dei ruoli (script $mode)"
    start_db "pg$mode" "$mode" "$secrets"
    if ! wait_db "pg$mode"; then
        docker logs "$RUN_ID-pg$mode" >&2 || true
        fail "PostgreSQL non è partito"
        continue
    fi
    for s in "${SERVICES[@]}"; do
        login "pg$mode" "${s}_svc" "cat /run/secrets/db_role_$s" || fail "${s}_svc non accetta la password generata"
    done
    login "pg$mode" metrica "cat /run/secrets/db_admin_password" || fail "l'amministratore non accetta la password generata"
    rejects_dev "pg$mode"
    docker logs "$RUN_ID-pg$mode" >"$tmp/out" 2>&1
    how=sourcing
    [ "$mode" = 0644 ] || how=running
    grep -q "$how /docker-entrypoint-initdb.d/02-role-passwords.sh" "$tmp/out" || fail "lo script non è stato eseguito ($how)"
    grep -q 'statement:' "$tmp/out" || fail "nessuna istruzione nei log: la verifica non prova nulla"
    no_values "log di PostgreSQL ($mode)"
    docker inspect "$RUN_ID-pg$mode" >"$tmp/out"
    no_values "docker inspect ($mode)"
done

# Init che fallisce: file mancante, vuoto, con la password di sviluppo, e psql in errore a metà (un byte non UTF-8 nel
# quarto ruolo, dopo tre ALTER ROLE riusciti).
for case in missing empty devonly midway; do
    echo "== init che fallisce: $case"
    rm -rf "$tmp/broken"
    mkdir -p "$tmp/broken/secrets"
    cp "$secrets"/db_* "$tmp/broken/secrets/"
    named=db_role_analytics
    case $case in
        missing) rm "$tmp/broken/secrets/db_role_analytics" ;;
        empty) : >"$tmp/broken/secrets/db_role_analytics" ;;
        devonly) printf 'dev_only_analytics' >"$tmp/broken/secrets/db_role_analytics" ;;
        midway) printf 'sintetico\377' >"$tmp/broken/secrets/db_role_analytics"; named='invalid multibyte character' ;;
    esac
    start_db "$case" 0644 "$tmp/broken/secrets"
    if wait_db "$case"; then
        fail "PostgreSQL è partito ($case)"
    else
        code=$(docker wait "$RUN_ID-$case" | tr -d '\r')
        [ "$code" != 0 ] || fail "$case: uscita zero"
    fi
    docker logs "$RUN_ID-$case" >"$tmp/out" 2>&1
    grep -q "$named" "$tmp/out" || fail "$case: l'errore non nomina $named"
    no_values "log ($case)"
    # Al riavvio l'init non si ripete: nessun ruolo deve restare con la password di sviluppo.
    docker start "$RUN_ID-$case" >/dev/null
    wait_db "$case" || fail "$case: il database non riparte"
    # Controlli positivi: il database risponde davvero e i cinque ruoli non hanno password.
    login "$case" metrica "cat /run/secrets/db_admin_password" || fail "$case: l'amministratore non accede"
    nulls=$(docker exec "$RUN_ID-$case" psql -X -U metrica -d metrica -tAc \
        "select count(*) from pg_authid where rolname in ('identity_svc','ingestion_svc','activities_svc','analytics_svc','training_plan_svc') and rolpassword is null" | tr -d '\r')
    [ "$nulls" = 5 ] || fail "$case: ruoli senza password: $nulls su 5"
    rejects_dev "$case"
done

if [ "$failures" -ne 0 ]; then
    echo "secrets.sh: $failures verifiche fallite" >&2
    exit 1
fi
echo "secrets.sh: tutto verde"
