#!/usr/bin/env bash
# Prova di deploy/scripts/backup.sh e restore.sh (REQ-018, AC-004, DEC-009): installazione intera in un progetto compose
# con nome proprio, sottorete libera, porte casuali solo su 127.0.0.1, segreti generati per la prova, dati sintetici
# caricati dalle API. Poi dump, guasti iniettati, ripristino sull'installazione esistente e su volumi nuovi con gli stessi
# segreti. Rimuove soltanto il proprio progetto (contenitori, reti, volumi).
#
# Uso:  bash deploy/tests/backup.sh
#   BACKUP_SKIP_BUILD=1   non ricostruisce le immagini metrica-*:test
#
# Servono Docker con compose, openssl e curl; funziona con Git Bash su Windows e in Linux.
set -euo pipefail
# Git Bash non deve riscrivere i percorsi interni ai contenitori (solo per Docker).
docker() { MSYS_NO_PATHCONV=1 command docker "$@"; }

cd "$(dirname "$0")/../.."
repo=$PWD

readonly COMPOSE=deploy/compose.prod.yaml
readonly BACKUP=$repo/deploy/scripts/backup.sh
readonly RESTORE=$repo/deploy/scripts/restore.sh
readonly PROJECT="metrica-backup-$$"
readonly HOST=metrica.home.arpa
readonly SERVICES=(identity ingestion activities analytics training-plan gateway)
readonly APPS=(caddy "${SERVICES[@]}")
readonly ROLES=(identity ingestion activities analytics training_plan)

fatal() { echo "backup.sh (prova): FALLITO: $*" >&2; exit 1; }
failures=0
fail() { echo "  FALLITO: $*" >&2; failures=$((failures + 1)); }
step() { echo "== $*"; }
native() { cygpath -m "$1" 2>/dev/null || printf '%s' "$1"; }
windows() { case $(uname -s) in MINGW* | MSYS* | CYGWIN*) return 0 ;; *) return 1 ;; esac; }

[ -z "$(docker ps -aq --filter "label=com.docker.compose.project=$PROJECT")" ] || fatal "il progetto $PROJECT esiste già"

tmp=$(mktemp -d)
secrets=$tmp/secrets
maps=$tmp/maps
dumps=$tmp/dumps
: >"$tmp/out.log"
printf '# vuoto\n' >"$tmp/empty.env"

compose() { docker compose -p "$PROJECT" --env-file "$(native "$tmp/empty.env")" -f "$(native "$repo/$COMPOSE")" "$@"; }

started=""
original_path=$PATH
cleanup() {
    local status=$?
    # Un segnale durante un guasto iniettato lascerebbe il sostituto di docker nel PATH.
    PATH=$original_path
    if [ -n "$started" ]; then
        if [ "$status" -ne 0 ] || [ "$failures" -ne 0 ]; then
            compose ps -a >&2 || true
            compose logs --no-color --tail 25 >&2 || true
            tail -60 "$tmp/out.log" >&2 || true
        fi
        compose --profile ngrok down --volumes --remove-orphans --timeout 20 >/dev/null 2>&1 || echo "backup.sh (prova): pulizia di $PROJECT non riuscita" >&2
    fi
    rm -rf "$tmp"
}
trap cleanup EXIT
trap 'exit 130' INT
trap 'exit 143' TERM

if [ -z "${BACKUP_SKIP_BUILD:-}" ]; then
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

step "segreti e configurazione"
METRICA_MAPS_PATH="$maps" METRICA_HOST="$HOST" bash deploy/scripts/init-secrets.sh "$secrets" >/dev/null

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
unset Sync__Enabled Strava__Webhook__SubscriptionId COMPOSE_PROFILES COMPOSE_PROJECT_NAME METRICA_BACKUP_PATH

# --- accesso al database ---
# sql <database>: istruzioni da stdin, come superutente, sul socket del contenitore.
sql() { compose exec -T postgres psql -X -q -At -v ON_ERROR_STOP=1 -U metrica -d "${1:-metrica}" | tr -d '\r'; }
q() { sql "${2:-metrica}" <<<"$1"; }
# as_role <ruolo> <sql>: con la password del suo segreto, dall'indirizzo del contenitore (127.0.0.1 non la chiederebbe).
as_role() {
    compose exec -T postgres sh -c 'PGPASSWORD="$(cat /run/secrets/db_role_'"$1"')" psql -X -q -At -v ON_ERROR_STOP=1 -h "$(hostname -i)" -U '"$1"'_svc -d metrica -c "$1"' sh "$2" 2>&1 | tr -d '\r'
}

# snapshot: contenuto delle tabelle dei servizi e struttura (permessi, proprietari, hypertable, estensione).
# Di identity solo gli account: token e autorizzazioni cambiano a ogni accesso.
snapshot() {
    sql <<'SQL'
SELECT format('SELECT %L, count(*), md5(coalesce(string_agg(t::text, E''\n'' ORDER BY t::text), '''')) FROM %I.%I t;',
              schemaname || '.' || tablename, schemaname, tablename)
FROM pg_tables
WHERE schemaname IN ('ingestion', 'activities', 'analytics', 'training_plan')
   OR (schemaname = 'identity' AND tablename IN ('users', 'AspNetUsers', 'asp_net_users'))
ORDER BY 1
\gexec
SELECT 'schema', nspname, pg_get_userbyid(nspowner), coalesce((SELECT string_agg(a::text, ',' ORDER BY a::text) FROM unnest(nspacl) a), '')
FROM pg_namespace WHERE nspname IN ('public', 'identity', 'ingestion', 'activities', 'analytics', 'training_plan') ORDER BY 2;
SELECT 'relazione', n.nspname, c.relname, c.relkind, pg_get_userbyid(c.relowner), coalesce(c.relacl::text, '')
FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
WHERE n.nspname IN ('identity', 'ingestion', 'activities', 'analytics', 'training_plan') ORDER BY 2, 3;
SELECT 'ruolo', rolname, rolconfig::text FROM pg_roles WHERE rolname LIKE '%\_svc' ORDER BY 2;
SELECT 'estensione', extversion FROM pg_extension WHERE extname = 'timescaledb';
SELECT 'hypertable', hypertable_schema, hypertable_name, num_chunks FROM timescaledb_information.hypertables ORDER BY 2, 3;
SELECT 'restoring', current_setting('timescaledb.restoring');
SQL
}
database_oid() { q "SELECT oid FROM pg_database WHERE datname = 'metrica'" postgres; }
databases() { q "SELECT datname FROM pg_database WHERE NOT datistemplate AND datname <> 'postgres' ORDER BY 1" postgres | tr '\n' ' '; }
running() { compose ps --status running --services | tr -d '\r' | LC_ALL=C sort | tr '\n' ' '; }

# script <etichetta> <script> <argomenti>: esegue backup.sh o restore.sh con il progetto di prova, senza terminale.
# L'uscita va in last.log (e si accumula in out.log); lo stato in $status.
script() {
    local label=$1 file=$2
    shift 2
    status=0
    (cd "$tmp" && bash "$file" --env-file "$tmp/empty.env" --project "$PROJECT" "$@") </dev/null >"$tmp/last.log" 2>&1 || status=$?
    { echo "--- $label (uscita $status)"; cat "$tmp/last.log"; } >>"$tmp/out.log"
}
ok() { [ "$status" -eq 0 ] || { fail "$1: uscita $status: $(tail -5 "$tmp/last.log")"; return 1; }; }
refused() { [ "$status" -ne 0 ] || fail "$1: riuscito, doveva fallire"; }
newest() { ls -t "$dumps"/*.dump 2>/dev/null | head -1; }

# Sostituto di docker per iniettare guasti a metà di backup e ripristino.
mkdir "$tmp/shim"
cat >"$tmp/shim/docker" <<'EOF'
#!/usr/bin/env bash
case "$SHIM: $* " in
    dump-fail:*" pg_dump "*) "$REAL_DOCKER" "$@" | head -c 3000; exit 1 ;;
    dump-short:*" pg_dump "*) "$REAL_DOCKER" "$@" | head -c 3000; exit 0 ;;
    restore-fail:*" pg_restore "*" -d "*) head -c "$SHIM_BYTES" | "$REAL_DOCKER" "$@"; exit $? ;;
    restore-wait:*" pg_restore "*" -d "*) : >"$SHIM_FLAG"; sleep 6 ;;
    # Da quando pg_restore fallisce anche psql non risponde più.
    unsure:*" pg_restore "*" -d "*) : >"$SHIM_FLAG"; exit 1 ;;
    unsure:*" psql "*) [ ! -e "$SHIM_FLAG" ] || exit 1 ;;
    # Falliscono lo scambio dei nomi e poi la riapertura delle connessioni.
    alter-fail:*" psql "*)
        input=$(cat)
        case $input in
            *"RENAME TO metrica_prima"*) : >"$SHIM_FLAG"; exit 1 ;;
            *"ALLOW_CONNECTIONS true"*) [ ! -e "$SHIM_FLAG" ] || exit 1 ;;
        esac
        printf '%s\n' "$input" | "$REAL_DOCKER" "$@"
        exit $? ;;
    # Un altro ripristino crea il suo database temporaneo subito dopo il controllo iniziale.
    race:*" psql "*)
        input=$(cat)
        printf '%s\n' "$input" | "$REAL_DOCKER" "$@" || exit $?
        case $input in
            *"SELECT datname"*ripristino*) "$REAL_DOCKER" "${@:1:$#-2}" -d postgres -c "CREATE DATABASE metrica_ripristino" </dev/null >/dev/null ;;
        esac
        exit 0 ;;
    roles-fail:*"02-role-passwords.sh "*) exit 1 ;;
esac
exec "$REAL_DOCKER" "$@"
EOF
chmod 755 "$tmp/shim/docker"
export REAL_DOCKER
REAL_DOCKER=$(type -P docker)

# --- installazione e dati sintetici ---
step "avvio (progetto $PROJECT, sottorete $prefix.0/24)"
started=yes
up() { compose up -d --wait --wait-timeout 300 --pull never "$@"; }
up >"$tmp/up.log" 2>&1 || { cat "$tmp/up.log" >&2; fatal "il compose non è partito"; }

cd "$tmp"
curl_tls=()
if curl -V | grep -q Schannel; then curl_tls=(--ssl-revoke-best-effort); fi
public="https://$HOST"
p443=""
ports() { p443=$(compose port caddy 443 | head -1 | sed 's/.*://' | tr -d '\r'); }
ports
jar=jar-a
req() {
    : >body
    curl -s --max-time 90 ${curl_tls[@]+"${curl_tls[@]}"} --cacert secrets/ca_root.pem \
        --connect-to "$HOST:443:127.0.0.1:$p443" -c "$jar" -b "$jar" -o body -w '%{http_code}' "$@" || true
}
expect() {
    local label=$1 wanted=$2 got
    shift 2
    got=$(req "$@")
    [ "$got" = "$wanted" ] || { fail "$label: stato $got, atteso $wanted"; head -c 400 body >&2; echo >&2; }
}
json=(-H "Content-Type: application/json" -H "X-Metrica-Csrf: 1")
readonly PASSWORD="SINTETICA-frase-lunga-$$-$RANDOM"
register() { # <email>
    expect "registrazione $1" 201 "${json[@]}" --data "{\"email\":\"$1\",\"password\":\"$PASSWORD\",\"displayName\":\"Atleta di prova\"}" "$public/api/identity/account/register"
}
# login <email>: accesso a identity e sessione del gateway in un barattolo nuovo.
login() {
    rm -f "$jar"
    expect "accesso $1" 204 "${json[@]}" --data "{\"email\":\"$1\",\"password\":\"$PASSWORD\"}" "$public/api/identity/account/login"
    expect "sessione $1" 200 -L "$public/api/bff/login?next=/"
}
poll() { # <etichetta> <espressione> <url>
    local _
    for _ in $(seq 1 45); do
        [ "$(req "$3")" = 200 ] && grep -qE -- "$2" body && return 0
        sleep 2
    done
    fail "$1: nel corpo non compare $2"
    return 1
}

step "dati sintetici dalle API"
jar=jar-b
register secondo-sintetico@example.test
jar=jar-a
register atleta-sintetico@example.test
login atleta-sintetico@example.test
yesterday=$(date -u -d yesterday +%Y-%m-%d)
sed "s/2024-05-01/$yesterday/g" "$repo/src/services/ingestion/tests/Metrica.Ingestion.Tests/Samples/run.gpx" >attivita.gpx
upload=$(req -H "X-Metrica-Csrf: 1" -F "file=@attivita.gpx;type=application/gpx+xml" "$public/api/ingestion/uploads")
case $upload in 200 | 201 | 202) ;; *) fail "caricamento: stato $upload" ;; esac
poll "attività" '"id":"[0-9a-f-]{36}"' "$public/api/activities" || fatal "nessuna attività"
activity=$(grep -oE '"id":"[0-9a-f-]{36}"' body | head -1 | cut -d'"' -f4)
monday=$(date -u -d "$((($(date -u +%u) - 1) + 7)) days ago" +%Y-%m-%d)
race=$(date -u -d "+70 days" +%Y-%m-%d)
expect "bozza del piano" 200 "${json[@]}" \
    --data "{\"sport\":\"run\",\"raceDate\":\"$race\",\"startDate\":\"$monday\",\"weeklyHours\":5,\"availableDays\":[\"monday\",\"wednesday\",\"saturday\"]}" \
    "$public/api/training-plan/plans/draft"
document=$(sed -n 's/^{"plan":\(.*\),"assumptions":\[.*$/\1/p' body)
printf '{"name":"Piano sintetico","sport":"run","document":%s}' "$document" >plan.json
expect "creazione del piano" 201 "${json[@]}" --data-binary @plan.json "$public/api/training-plan/plans"
plan=$(grep -oE '"id":"[0-9a-f-]{36}"' body | head -1 | cut -d'"' -f4)
poll "confronto" '"performedHours":(0\.[0-9]*[1-9]|[1-9])' "$public/api/training-plan/plans/$plan/comparison" || true
expect "dettaglio" 200 "$public/api/activities/$activity"
cp body detail.before
cd "$repo"
[ "$(q 'SELECT count(*) > 0 FROM activities.activity_stream')" = t ] || fatal "nessun campione nella serie temporale"

# --- dump ---
step "dump con i servizi accesi"
script "primo dump" "$BACKUP" "$dumps"
ok "dump" || fatal "backup.sh non riuscito"
first=$(newest)
[ -s "$first" ] || fatal "nessun file di dump"
[ -s "$first.versione" ] || fail "manca il file della versione"
grep -qF "${first##*/}" "$tmp/last.log" || fail "il percorso del dump non è stampato"
if ! windows; then
    [ "$(stat -c %a "$dumps")" = 700 ] || fail "cartella non 0700"
    for f in "$dumps"/*; do [ "$(stat -c %a "$f")" = 600 ] || fail "${f##*/} non 0600"; done
fi

step "nessuna sovrascrittura"
# Occupati tutti i nomi dei prossimi secondi: il dump nuovo ne deve scegliere un altro.
now=$(date -u +%s)
for i in $(seq 0 40); do printf 'SENTINELLA' >"$dumps/metrica-$(date -u -d "@$((now + i))" +%Y%m%dT%H%M%SZ).dump"; done
cp "$first" "$tmp/first.copy"
before=$(ls "$dumps" | wc -l)
script "dump con nomi occupati" "$BACKUP" "$dumps"
ok "dump con nomi occupati" || true
cmp -s "$first" "$tmp/first.copy" || fail "il primo dump è cambiato"
[ "$(grep -l -a '^SENTINELLA$' "$dumps"/*.dump | wc -l)" -eq 41 ] || fail "un file esistente è stato sovrascritto"
[ "$(ls "$dumps" | wc -l)" = $((before + 2)) ] || fail "attesi due file nuovi"
for f in "$dumps"/*.dump; do [ "$(head -c 10 "$f")" != SENTINELLA ] || rm -f "$f"; done

step "un dump fallito non lascia file"
for mode in dump-fail dump-short; do
    before=$(ls -A "$dumps" | tr '\n' ' ')
    SHIM=$mode PATH="$tmp/shim:$PATH" script "$mode" "$BACKUP" "$dumps"
    refused "$mode"
    [ "$(ls -A "$dumps" | tr '\n' ' ')" = "$before" ] || fail "$mode: file rimasti: $(ls -A "$dumps" | tr '\n' ' ')"
done
compose stop -t 30 postgres >/dev/null 2>&1
before=$(ls -A "$dumps" | tr '\n' ' ')
script "postgres fermo" "$BACKUP" "$dumps"
refused "dump con postgres fermo"
[ "$(ls -A "$dumps" | tr '\n' ' ')" = "$before" ] || fail "postgres fermo: file rimasti"
up >/dev/null 2>&1 || fatal "il compose non riparte"
ports

step "dump di riferimento (servizi fermi, per confrontare i contenuti)"
compose stop -t 30 "${APPS[@]}" >/dev/null 2>&1
snapshot >"$tmp/reference"
grep -q '^activities.activity_stream|[1-9]' "$tmp/reference" || fail "istantanea senza la serie temporale"
grep -qE '^identity\.(users|AspNetUsers|asp_net_users)\|2\|' "$tmp/reference" || fail "istantanea senza i due utenti: $(grep '^identity' "$tmp/reference")"
grep -qE '^training_plan\..*\|[1-9]' "$tmp/reference" || fail "istantanea senza il piano"
grep -q '^hypertable|activities|activity_stream|[1-9]' "$tmp/reference" || fail "istantanea senza hypertable"
script "dump di riferimento" "$BACKUP" "$dumps"
ok "dump di riferimento" || fatal "dump di riferimento non riuscito"
reference=$(newest)
up >/dev/null 2>&1 || fatal "il compose non riparte"
ports

# Dopo il dump: una modifica che il ripristino deve togliere e il database precedente conservare.
q "CREATE TABLE activities.dopo_il_dump (nota text); INSERT INTO activities.dopo_il_dump VALUES ('SINTETICO')" >/dev/null
q "ALTER TABLE activities.dopo_il_dump OWNER TO activities_svc" >/dev/null

# unchanged <etichetta>: dopo un rifiuto o un guasto il database è lo stesso di prima e i servizi girano.
remember() { oid=$(database_oid); apps=$(running); dbs=$(databases); }
unchanged() {
    [ "$(database_oid)" = "$oid" ] || fail "$1: il database è stato sostituito"
    [ "$(q 'SELECT count(*) FROM activities.dopo_il_dump')" = 1 ] || fail "$1: dati persi"
    [ "$(q 'SELECT current_setting($$timescaledb.restoring$$)')" = off ] || fail "$1: database in modalità restore"
    [ "$(q "SELECT datallowconn FROM pg_database WHERE datname = 'metrica'" postgres)" = t ] || fail "$1: connessioni chiuse"
    [ "$(databases)" = "$dbs" ] || fail "$1: database rimasti: $(databases)"
    [ "$(running)" = "$apps" ] || fail "$1: servizi [$(running)], prima [$apps]"
}
remember

step "rifiuto senza conferma"
script "senza conferma" "$RESTORE" "$reference"
refused "senza conferma"
grep -q -- '--conferma' "$tmp/last.log" || fail "il rifiuto non dice come confermare"
unchanged "senza conferma"

step "dump corrotti rifiutati"
size=$(wc -c <"$reference")
head -c $((size / 2)) "$reference" >"$tmp/corrotto.dump"
cp "$reference.versione" "$tmp/corrotto.dump.versione"
script "dump troncato (con impronta)" "$RESTORE" --conferma "$tmp/corrotto.dump"
refused "dump troncato"
unchanged "dump troncato"
# Senza l'impronta deve accorgersene la lettura integrale dell'archivio.
grep -v '^sha256=' "$reference.versione" >"$tmp/corrotto.dump.versione"
script "dump troncato (senza impronta)" "$RESTORE" --conferma "$tmp/corrotto.dump"
refused "dump troncato senza impronta"
unchanged "dump troncato senza impronta"
printf 'non sono un dump' >"$tmp/corrotto.dump"
script "file qualsiasi" "$RESTORE" --conferma "$tmp/corrotto.dump"
refused "file qualsiasi"
unchanged "file qualsiasi"
cp "$reference" "$tmp/altra.dump"
printf 'timescaledb=0.0.1\n' >"$tmp/altra.dump.versione"
script "versione non disponibile" "$RESTORE" --conferma "$tmp/altra.dump"
refused "versione non disponibile"
unchanged "versione non disponibile"
rm "$tmp/altra.dump.versione"
script "versione mancante" "$RESTORE" --conferma "$tmp/altra.dump"
refused "versione mancante"
unchanged "versione mancante"

step "guasto a metà del ripristino"
SHIM=restore-fail SHIM_BYTES=$((size * 2 / 3)) PATH="$tmp/shim:$PATH" script "guasto a metà" "$RESTORE" --conferma "$reference"
refused "guasto a metà"
grep -qi 'pg_restore' "$tmp/last.log" || fail "guasto a metà: pg_restore non è arrivato a girare"
unchanged "guasto a metà"

step "interruzione (TERM) durante il ripristino"
rm -f "$tmp/flag"
(cd "$tmp" && SHIM=restore-wait SHIM_FLAG="$tmp/flag" PATH="$tmp/shim:$PATH" exec bash "$RESTORE" --env-file "$tmp/empty.env" --project "$PROJECT" --conferma "$reference") </dev/null >"$tmp/last.log" 2>&1 &
pid=$!
for _ in $(seq 1 90); do [ -e "$tmp/flag" ] && break; sleep 1; done
[ -e "$tmp/flag" ] || fail "interruzione: il ripristino non è arrivato a pg_restore"
kill -TERM "$pid" 2>/dev/null || true
status=0
wait "$pid" || status=$?
{ echo "--- interruzione (uscita $status)"; cat "$tmp/last.log"; } >>"$tmp/out.log"
refused "interruzione"
unchanged "interruzione"

# leftovers: i database temporanei rimasti. recover: rimette l'installazione com'era dopo un guasto lasciato apposta.
leftovers() { q "SELECT datname FROM pg_database WHERE datname LIKE 'metrica\\_ripristino%' ORDER BY 1" postgres; }
recover() {
    local db
    for db in $(leftovers); do q "DROP DATABASE $db WITH (FORCE)" postgres >/dev/null; done
    q "ALTER DATABASE metrica ALLOW_CONNECTIONS true" postgres >/dev/null
    up >/dev/null 2>&1 || fatal "il compose non riparte"
    ports
}
allows() { q "SELECT datallowconn FROM pg_database WHERE datname = 'metrica'" postgres; }
started_at() { docker inspect --format '{{.State.StartedAt}}' "$(compose ps -q gateway | tr -d '\r')" | tr -d '\r'; }

step "interruzione brutale precedente: connessioni chiuse e temporaneo rimasto"
q "CREATE DATABASE metrica_ripristino" postgres >/dev/null
q "ALTER DATABASE metrica ALLOW_CONNECTIONS false" postgres >/dev/null
script "dopo kill -9" "$RESTORE" --conferma "$reference"
refused "dopo kill -9"
[ "$(allows)" = t ] || fail "dopo kill -9: le connessioni restano chiuse"
[ "$(leftovers)" = metrica_ripristino ] || fail "dopo kill -9: il temporaneo altrui è stato toccato"
recover
remember

step "un altro ripristino parte dopo il controllo iniziale"
since=$(started_at)
SHIM=race PATH="$tmp/shim:$PATH" script "concorrente" "$RESTORE" --conferma "$reference"
refused "concorrente"
[ "$(leftovers)" = metrica_ripristino ] || fail "concorrente: il temporaneo dell'altro è stato toccato: $(leftovers)"
[ "$(started_at)" = "$since" ] || fail "concorrente: i servizi sono stati fermati"
recover
unchanged "concorrente"
remember

step "uscita chiusa (pipe) durante un ripristino che fallisce"
(cd "$tmp" && SHIM=restore-fail SHIM_BYTES=$((size * 2 / 3)) PATH="$tmp/shim:$PATH" bash "$RESTORE" --env-file "$tmp/empty.env" --project "$PROJECT" --conferma "$reference" </dev/null 2>&1) | sed '/arresto dei servizi/q' >/dev/null || true
unchanged "uscita chiusa"
recover
remember

step "stato incerto: il database non risponde durante la pulizia"
rm -f "$tmp/flag"
SHIM=unsure SHIM_FLAG="$tmp/flag" PATH="$tmp/shim:$PATH" script "stato incerto" "$RESTORE" --conferma "$reference"
refused "stato incerto"
grep -q 'stato incerto' "$tmp/last.log" || fail "stato incerto: messaggio assente"
grep -qE 'metrica_prima_[0-9a-z_]+' "$tmp/last.log" && grep -q 'metrica_ripristino' "$tmp/last.log" || fail "stato incerto: mancano i nomi dei database"
! grep -q 'non è cambiato' "$tmp/last.log" || fail "stato incerto: dichiara il database invariato"
[[ " $(running)" != *" gateway "* ]] || fail "stato incerto: servizi riavviati"
recover
unchanged "stato incerto"
remember

step "scambio fallito e connessioni non riaperte"
rm -f "$tmp/flag"
SHIM=alter-fail SHIM_FLAG="$tmp/flag" PATH="$tmp/shim:$PATH" script "ALTER fallito" "$RESTORE" --conferma "$reference"
refused "ALTER fallito"
grep -q 'ALTER DATABASE metrica ALLOW_CONNECTIONS true' "$tmp/last.log" || fail "ALTER fallito: non segnalato"
[ "$(database_oid)" = "$oid" ] || fail "ALTER fallito: database sostituito"
[ -z "$(leftovers)" ] || fail "ALTER fallito: temporaneo rimasto"
recover
unchanged "ALTER fallito"
remember

step "password dei ruoli non impostate"
q "ALTER ROLE activities_svc PASSWORD 'SINTETICA-altra-password'" >/dev/null
SHIM=roles-fail PATH="$tmp/shim:$PATH" script "ruoli" "$RESTORE" --conferma "$reference"
refused "ruoli"
grep -q 'senza password' "$tmp/last.log" && grep -q '02-role-passwords.sh' "$tmp/last.log" || fail "ruoli: il messaggio non dice come rimediare"
compose exec -T postgres bash /docker-entrypoint-initdb.d/02-role-passwords.sh >/dev/null 2>&1 </dev/null || fail "ruoli: rimedio non riuscito"
recover
unchanged "ruoli"
remember

step "ripristino sull'installazione esistente"
# Una password di ruolo diversa dal segreto: il ripristino la riallinea.
q "ALTER ROLE activities_svc PASSWORD 'SINTETICA-altra-password'" >/dev/null
script "ripristino sull'esistente" "$RESTORE" --conferma "$reference"
ok "ripristino sull'esistente" || fatal "restore.sh non riuscito"
ports
[ "$(database_oid)" != "$oid" ] || fail "il database non è stato sostituito"
[ "$(q "SELECT to_regclass('activities.dopo_il_dump') IS NULL")" = t ] || fail "restano dati successivi al dump"
previous=$(q "SELECT datname FROM pg_database WHERE datname LIKE 'metrica\_prima\_%'" postgres)
[ -n "$previous" ] || fail "il database precedente non è conservato"
grep -qF "$previous" "$tmp/last.log" || fail "il nome del database precedente non è stampato"
[ "$(q "SELECT datallowconn FROM pg_database WHERE datname = '$previous'" postgres)" = f ] || fail "il precedente accetta connessioni"
q "ALTER DATABASE $previous ALLOW_CONNECTIONS true" postgres >/dev/null
[ "$(q 'SELECT count(*) FROM activities.dopo_il_dump' "$previous")" = 1 ] || fail "il precedente non ha i suoi dati"
[ "$(running)" = "$apps" ] || fail "servizi dopo il ripristino: [$(running)], prima [$apps]"
[ "$(as_role activities 'SELECT 1')" = 1 ] || fail "password di activities_svc non riallineata"

step "volumi nuovi, stessi segreti"
compose down --volumes --timeout 30 >/dev/null 2>&1 || fail "down"
[ -z "$(docker volume ls -q --filter "label=com.docker.compose.project=$PROJECT")" ] || fatal "volumi non rimossi"
script "ripristino su volumi nuovi" "$RESTORE" --conferma "$reference"
ok "ripristino su volumi nuovi" || fatal "restore.sh su volumi nuovi non riuscito"
ports
snapshot >"$tmp/restored"
diff "$tmp/reference" "$tmp/restored" >"$tmp/diff" || fail "contenuti o permessi diversi: $(cat "$tmp/diff")"
for service in "${APPS[@]}" postgres nats; do
    id=$(compose ps -q "$service" | tr -d '\r')
    [ -n "$id" ] && [ "$(docker inspect --format '{{.State.Health.Status}}' "$id" | tr -d '\r')" = healthy ] || fail "$service: non sano dopo il ripristino"
done

step "isolamento tra ruoli"
for role in "${ROLES[@]}"; do
    [ "$(as_role "$role" 'SELECT current_user')" = "${role}_svc" ] || fail "$role: non accede con il suo segreto"
    for other in "${ROLES[@]}"; do
        [ "$role" != "$other" ] || continue
        [ "$(q "SELECT has_schema_privilege('${role}_svc', '$other', 'USAGE') OR has_schema_privilege('${role}_svc', '$other', 'CREATE')")" = f ] \
            || fail "$role vede lo schema $other"
    done
    [ "$(q "SELECT has_schema_privilege('${role}_svc', 'public', 'CREATE')")" = f ] || fail "$role crea in public"
done
got=$(as_role identity 'SELECT count(*) FROM activities.activity_stream' || true)
[[ $got == *"permission denied"* ]] || fail "identity legge la serie temporale: $got"
[[ $(as_role activities 'SELECT count(*) FROM activities.activity_stream') =~ ^[1-9][0-9]*$ ]] || fail "activities non legge la serie"

step "login, attività e scritture dopo il ripristino"
cd "$tmp"
jar=jar-a
login atleta-sintetico@example.test
expect "attività" 200 "$public/api/activities/$activity"
cmp -s body detail.before || fail "il dettaglio dell'attività è cambiato"
expect "confronto" 200 "$public/api/training-plan/plans/$plan/comparison"
jar=jar-b
login secondo-sintetico@example.test
# Un caricamento nuovo: scrive nella hypertable ripristinata e passa per NATS (vuoto).
sed 's/2024-05-01/2024-06-01/g' "$repo/src/services/ingestion/tests/Metrica.Ingestion.Tests/Samples/run.gpx" >seconda.gpx
upload=$(req -H "X-Metrica-Csrf: 1" -F "file=@seconda.gpx;type=application/gpx+xml" "$public/api/ingestion/uploads")
case $upload in 200 | 201 | 202) ;; *) fail "caricamento dopo il ripristino: stato $upload" ;; esac
poll "attività nuova" '"id":"[0-9a-f-]{36}"' "$public/api/activities" || true
cd "$repo"

step "nessun segreto in uscita"
for file in "$secrets"/*; do
    name=${file##*/}
    case $name in ca_root.pem | *.0 | ngrok.yml) continue ;; esac
    [ -s "$file" ] || continue
    { grep -v -- '-----' "$file" || true; } | tr -d '\r' | grep . >"$tmp/needles" || true
    ! grep -qF -f "$tmp/needles" "$tmp/out.log" || fail "il valore di $name è nell'uscita degli script"
done
for value in "$PASSWORD" atleta-sintetico@example.test SINTETICA-altra-password; do
    ! grep -qF -- "$value" "$tmp/out.log" || fail "dati riservati nell'uscita degli script"
done

if [ "$failures" -ne 0 ]; then
    echo "backup.sh (prova): $failures verifiche fallite" >&2
    exit 1
fi
echo "backup.sh (prova): tutto verde"
