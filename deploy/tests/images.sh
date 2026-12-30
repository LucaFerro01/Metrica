#!/usr/bin/env bash
# Costruisce le immagini dei sei servizi (metrica-<servizio>:test) e ne verifica il contenuto e il comportamento
# (REQ-001, REQ-005, AC-006). Serve solo Docker; funziona con Git Bash su Windows e in Linux. Tutti i valori sono sintetici.
set -euo pipefail
export MSYS_NO_PATHCONV=1   # Git Bash non deve riscrivere i percorsi interni ai contenitori

cd "$(dirname "$0")/../.."

readonly DOCKERFILE=deploy/docker/service.Dockerfile
readonly APP_UID=1654
readonly DP_DIR=home/app/.aspnet/DataProtection-Keys
readonly RUN_ID="metrica-images-test-$$"
readonly SECRET="SINTETICO-password-$$"
readonly DB_USER="utente-segnaposto-$$"
# servizio | progetto | chiave che deve essere nominata senza configurazione | nome della stringa di connessione
readonly SERVICES="
identity|src/services/identity/src/Metrica.Identity/Metrica.Identity.csproj|ConnectionStrings:Identity|Identity
ingestion|src/services/ingestion/src/Metrica.Ingestion/Metrica.Ingestion.csproj|ConnectionStrings:Ingestion|Ingestion
activities|src/services/activities/src/Metrica.Activities/Metrica.Activities.csproj|ConnectionStrings:Activities|Activities
analytics|src/services/analytics/src/Metrica.Analytics/Metrica.Analytics.csproj|ConnectionStrings:Analytics|Analytics
training-plan|src/services/training-plan/src/Metrica.TrainingPlan/Metrica.TrainingPlan.csproj|ConnectionStrings:TrainingPlan|TrainingPlan
gateway|src/services/gateway/src/Metrica.Gateway/Metrica.Gateway.csproj|'Bff'|
"

tmp=$(mktemp -d)
failures=0

cleanup() {
    local ids
    ids=$(docker ps -aq --filter "name=^/?$RUN_ID-" 2>/dev/null || true)
    [ -z "$ids" ] || docker rm -f $ids >/dev/null 2>&1 || true
    docker volume rm "$RUN_ID-dp" >/dev/null 2>&1 || true
    docker image rm "$RUN_ID-build" >/dev/null 2>&1 || true
    rm -rf "$tmp"
}
trap cleanup EXIT

fail() { echo "  FALLITO: $*" >&2; failures=$((failures + 1)); }

# run_expect_failure <etichetta> <testo atteso> <argomenti di docker run dopo --rm ...>
run_expect_failure() {
    local label=$1 expected=$2 status=0
    shift 2
    timeout -k 10 90 docker run --rm --name "$RUN_ID-run" --network none "$@" >"$tmp/out" 2>&1 || status=$?
    if [ "$status" -eq 0 ] || [ "$status" -eq 124 ] || [ "$status" -eq 137 ]; then
        docker rm -f "$RUN_ID-run" >/dev/null 2>&1 || true
        fail "$label: uscita $status, attesa diversa da zero"
    fi
    grep -qF -- "$expected" "$tmp/out" || { fail "$label: l'uscita non contiene \"$expected\""; head -c 1500 "$tmp/out" >&2; }
    # Server e nome del database compaiono nel log di errore di Entity Framework: non sono segreti.
    if grep -qF -e "$SECRET" -e "$DB_USER" -e "Password=" "$tmp/out"; then
        fail "$label: credenziali o stringa di connessione in uscita"
    fi
}

check_filesystem() {
    local image=$1 assembly=$2 found
    docker create --name "$RUN_ID-fs" "$image" >/dev/null
    docker export "$RUN_ID-fs" >"$tmp/fs.tar"
    docker rm "$RUN_ID-fs" >/dev/null
    tar -tf - <"$tmp/fs.tar" >"$tmp/files"

    # Sorgenti, configurazione di sviluppo, segreti, mappa.
    found=$(grep -E '\.(cs|csproj|slnx?|pfx|p12|key|pmtiles)$|(^|/)appsettings\.Development\.json$|(^|/)\.env(\.[^/]*)?$|(^|/)secrets\.json$' "$tmp/files" || true)
    [ -z "$found" ] || fail "file non ammessi: $found"
    # I .pem delle radici di sistema fanno parte dell'immagine di base.
    found=$(grep -E '\.pem$' "$tmp/files" | grep -vE '^(etc/ssl/|usr/lib/ssl/|usr/share/ca-certificates/)' || true)
    [ -z "$found" ] || fail "file .pem: $found"
    # SDK, compilatore, cache dei pacchetti.
    found=$(grep -E '(^|/)dotnet/(sdk|sdk-manifests|templates|packs)/|(^|/)csc\.dll$|\.nupkg$|(^|/)\.nuget/' "$tmp/files" | head -5 || true)
    [ -z "$found" ] || fail "SDK o pacchetti: $found"

    grep -qx "app/$assembly.dll" "$tmp/files" || fail "manca app/$assembly.dll"
    grep -qx "app/appsettings.json" "$tmp/files" || fail "manca app/appsettings.json"
    found=$(grep -E '^app/.*\.json$' "$tmp/files" | grep -vE '^app/appsettings\.json$|\.(deps|runtimeconfig)\.json$' || true)
    [ -z "$found" ] || fail "JSON non ammessi: $found"

    tar --numeric-owner -tvf - <"$tmp/fs.tar" | grep -E " $DP_DIR/\$" >"$tmp/dp" || true
    grep -qE "^drwx------ $APP_UID/$APP_UID " "$tmp/dp" || fail "$DP_DIR assente, non di $APP_UID o non 700: $(cat "$tmp/dp")"
}

# Nessun segreto nelle variabili dell'immagine né nei comandi che l'hanno costruita (AC-006).
check_metadata() {
    local image=$1
    docker image inspect --format '{{json .Config.Env}}' "$image" >"$tmp/meta"
    docker history --no-trunc --format '{{.CreatedBy}}' "$image" >>"$tmp/meta"
    if grep -qiE -e 'password=|passwd=|secret|token=|connectionstrings|private key|sintetico' "$tmp/meta"; then
        fail "possibili segreti in .Config.Env o in docker history"
    fi
}

# Ogni pacchetto del deps.json che ha una versione in Directory.Packages.props deve avere proprio quella.
check_versions() {
    local assembly=$1 name version central count=0
    tar -xOf - "app/$assembly.deps.json" <"$tmp/fs.tar" >"$tmp/deps.json" || { fail "deps.json assente"; return; }
    while IFS=/ read -r name version; do
        central=$(tr -d '\r' <Directory.Packages.props | sed -n "s/.*PackageVersion Include=\"${name//./\\.}\" Version=\"\([^\"]*\)\".*/\1/p")
        [ -n "$central" ] || continue
        count=$((count + 1))
        [ "$central" = "$version" ] || fail "$name $version, ma la versione centrale è $central"
    done < <(grep -oE '"[A-Za-z0-9_.-]+/[0-9][^"/]*": *\{' "$tmp/deps.json" | sed 's/^"\([^"]*\)".*/\1/' | sort -u)
    [ "$count" -gt 0 ] || fail "nessun pacchetto confrontato con Directory.Packages.props"
    echo "  versioni centralizzate: $count pacchetti confrontati"
}

build() {
    docker build --platform linux/amd64 -f "$DOCKERFILE" --build-arg "PROJECT=$2" -t "$1" "${@:3}" . </dev/null
}

# --- Immagini di base fissate per digest (REQ-005) ---
unpinned=$(tr -d '\r' <"$DOCKERFILE" | grep -E '^FROM ' | grep -vE '@sha256:[0-9a-f]{64}( |$)' || true)
[ -z "$unpinned" ] || fail "FROM senza digest: $unpinned"

# --- Costruzione (una alla volta) ---
while IFS='|' read -r service project _ _; do
    [ -n "$service" ] || continue
    echo "== costruzione metrica-$service:test"
    build "metrica-$service:test" "$project"
done <<<"$SERVICES"

# --- SDK richiesto da global.json ---
echo "== SDK della fase di build"
build "$RUN_ID-build" src/services/gateway/src/Metrica.Gateway/Metrica.Gateway.csproj --target build >/dev/null
wanted=$(tr -d '\r' <global.json | sed -n 's/.*"version": *"\([0-9]*\.[0-9]*\)\..*/\1/p')
used=$(docker run --rm --name "$RUN_ID-sdk" --workdir /src "$RUN_ID-build" dotnet --version | tr -d '\r')
case "$used" in
    "$wanted".*) echo "  SDK $used" ;;
    *) fail "SDK '$used', richiesto $wanted.x da global.json" ;;
esac
sdk_image=$(tr -d '\r' <"$DOCKERFILE" | sed -n 's/^FROM \([^ ]*\) AS build$/\1/p')

while IFS='|' read -r service project missing connection <&3; do
    [ -n "$service" ] || continue
    image="metrica-$service:test"
    assembly=$(basename "$project" .csproj)
    echo "== verifica $image"

    platform=$(docker image inspect --format '{{.Os}}/{{.Architecture}}' "$image")
    [ "$platform" = linux/amd64 ] || fail "piattaforma $platform"
    user=$(docker image inspect --format '{{.Config.User}}' "$image")
    case "$user" in
        "" | root | root:* | 0 | 0:*) fail "utente '$user'" ;;
    esac
    entrypoint=$(docker image inspect --format '{{json .Config.Entrypoint}}' "$image")
    [ "$entrypoint" = '["dotnet","/app/service.dll"]' ] || fail "ENTRYPOINT $entrypoint"

    check_filesystem "$image" "$assembly"
    check_metadata "$image"
    check_versions "$assembly"

    run_expect_failure "avvio senza configurazione" "$missing" "$image"

    if [ -n "$connection" ]; then
        cs="Host=db-sintetico.invalid;Database=sintetico;Username=$DB_USER;Password=$SECRET;Timeout=3"
        run_expect_failure "migrate senza configurazione" "$missing" "$image" migrate
        run_expect_failure "migrate senza database" "Migrazione fallita" -e "ConnectionStrings__$connection=$cs" "$image" migrate
        run_expect_failure "healthcheck senza servizio" "Controllo di salute fallito" \
            -e "ConnectionStrings__$connection=$cs" "$image" healthcheck
    else
        config=(-e Bff__PublicOrigin=https://metrica.test -e Bff__ClientId=sintetico -e "Bff__ClientSecret=$SECRET"
            -e Auth__Issuer=https://metrica.test -e Auth__BackchannelAddress=https://identity.invalid:8443)
        run_expect_failure "migrate del gateway" "non ha migrazioni" "${config[@]}" "$image" migrate
        run_expect_failure "healthcheck senza servizio" "Controllo di salute fallito" "${config[@]}" "$image" healthcheck

        # Servizio avviato: healthcheck deve riuscire (il gateway è l'unico senza database).
        docker run -d --name "$RUN_ID-up" --network none "${config[@]}" "$image" >/dev/null
        healthy=no
        for _ in $(seq 1 20); do
            if docker exec "$RUN_ID-up" dotnet /app/service.dll healthcheck >"$tmp/out" 2>&1; then
                healthy=yes
                break
            fi
            sleep 1
        done
        [ "$healthy" = yes ] || { fail "healthcheck con il servizio avviato"; docker logs "$RUN_ID-up" >&2; }
        docker logs "$RUN_ID-up" >"$tmp/out" 2>&1
        [ -s "$tmp/out" ] || fail "nessun log del servizio avviato"
        ! grep -qF -- "$SECRET" "$tmp/out" || fail "valore segreto nei log del servizio avviato"
        docker rm -f "$RUN_ID-up" >/dev/null
    fi
done 3<<<"$SERVICES"

# --- Un volume nominato nuovo eredita il proprietario della cartella di Data Protection ---
echo "== volume di Data Protection"
docker volume create "$RUN_ID-dp" >/dev/null
docker create --name "$RUN_ID-vol" -v "$RUN_ID-dp:/$DP_DIR" metrica-identity:test >/dev/null
docker rm "$RUN_ID-vol" >/dev/null
owner=$(docker run --rm --name "$RUN_ID-stat" -v "$RUN_ID-dp:/volume" "$sdk_image" stat -c '%u:%g' /volume | tr -d '\r')
[ "$owner" = "$APP_UID:$APP_UID" ] || fail "proprietario del volume $owner"

echo "== dimensioni"
docker image ls --filter 'reference=metrica-*:test' --format '  {{.Repository}}: {{.Size}}'

if [ "$failures" -ne 0 ]; then
    echo "images.sh: $failures verifiche fallite" >&2
    exit 1
fi
echo "images.sh: tutto verde"
