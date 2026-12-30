#!/usr/bin/env bash
# Ripristina un dump di backup.sh, sull'installazione esistente o su volumi vuoti (REQ-018, AC-004, DEC-009).
# Verifica: deploy/tests/backup.sh.
#
# Uso:  bash deploy/scripts/restore.sh [--env-file FILE] [--project NOME] [--conferma] FILE.dump
#   --conferma   procede senza chiedere; senza, chiede di scrivere RIPRISTINA (e senza terminale rifiuta)
# Accanto a FILE.dump serve FILE.dump.versione. Segreti: gli stessi di quando il dump è stato fatto. Immagini: quelle di
# METRICA_IMAGE_TAG (i servizi *-migrate applicano le migrazioni che il dump non ha).
#
# Il database in uso non si tocca finché quello nuovo non è pronto:
#   1. il file si verifica per intero (impronta, versione di TimescaleDB disponibile, decodifica di tutto l'archivio);
#   2. si fermano i servizi e si ripristina in un database temporaneo, con timescaledb alla stessa versione,
#      timescaledb_pre_restore, pg_restore che si ferma al primo errore, timescaledb_post_restore;
#   3. in una sola transazione il database in uso diventa metrica_prima_<data> (conservato, chiuso alle connessioni) e il
#      temporaneo diventa metrica; poi si riavvia tutto.
# Se qualcosa va storto prima del punto 3 il temporaneo si elimina e tornano su i servizi che giravano, sui dati di prima.
# Serve spazio su disco per una seconda copia del database; i «metrica_prima_*» si eliminano a mano quando non servono.
# NATS non si salva né si ripristina (vedi backup.sh): ripristinando sopra un'installazione in uso, i messaggi rimasti nei
# flussi possono riferirsi a dati successivi al dump.
set -euo pipefail
# Git Bash non deve riscrivere i percorsi interni ai contenitori (solo per Docker).
docker() { MSYS_NO_PATHCONV=1 command docker "$@"; }

# Con l'uscita chiusa (pipe interrotta, terminale perso) lo script deve arrivare in fondo e riavviare i servizi: SIGPIPE
# si ignora e, al primo messaggio che non si può scrivere, l'uscita si butta (anche per docker, che la eredita).
trap '' PIPE
say() { echo "restore.sh: $*" 2>/dev/null || exec >/dev/null 2>&1; }
warn() { echo "restore.sh: $*" >&2 || exec >/dev/null 2>&1; }
die() { warn "$@"; exit 1; }
info() { say "$@"; }
native() { cygpath -m "$1" 2>/dev/null || printf '%s' "$1"; }
usage="uso: bash deploy/scripts/restore.sh [--env-file FILE] [--project NOME] [--conferma] FILE.dump"

deploy=$(cd "$(dirname "$0")/.." && pwd)
env_file=""
project=""
confirmed=""
file=""
while [ $# -gt 0 ]; do
    case $1 in
        --env-file) [ $# -ge 2 ] || die "$usage"; env_file=$2; shift 2 ;;
        --project) [ $# -ge 2 ] || die "$usage"; project=$2; shift 2 ;;
        --conferma) confirmed=yes; shift ;;
        -*) die "$usage" ;;
        *) [ -z "$file" ] || die "$usage"; file=$1; shift ;;
    esac
done
[ -n "$file" ] || die "$usage"
[ -f "$file" ] && [ -s "$file" ] || die "file di dump assente o vuoto: $file"
[ -n "$confirmed" ] || [ -t 0 ] || die "il ripristino sostituisce il database: senza terminale serve --conferma. Non è stato toccato nulla."
[ -f "$file.versione" ] || die "manca $file.versione (una riga «timescaledb=<versione>» del database da cui viene il dump)."
version=$(tr -d '\r' <"$file.versione" | sed -n 's/^timescaledb=//p')
[[ $version =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]] || die "$file.versione non ha una versione di TimescaleDB valida."
hash=$(tr -d '\r' <"$file.versione" | sed -n 's/^sha256=//p')
if [ -n "$hash" ]; then
    [ "$(sha256sum <"$file" | cut -d' ' -f1)" = "$hash" ] || die "l'impronta di $file non coincide: file corrotto o modificato."
fi

[ -n "$env_file" ] || { [ ! -f "$deploy/prod.env" ] || env_file=$deploy/prod.env; }
options=()
if [ -n "$env_file" ]; then
    [ -f "$env_file" ] || die "file env inesistente: $env_file"
    options+=(--env-file "$(native "$env_file")")
fi
[ -z "$project" ] || options+=(-p "$project")
compose() { docker compose ${options[@]+"${options[@]}"} -f "$(native "$deploy/compose.prod.yaml")" "$@"; }

# sql [database]: istruzioni da stdin, come superutente, sul socket del contenitore.
sql() { compose exec -T postgres psql -X -q -At -v ON_ERROR_STOP=1 -U metrica -d "${1:-postgres}" | tr -d '\r'; }
q() { sql "${2:-postgres}" <<<"$1"; }

stamp=$(date -u +%Y%m%dt%H%M%Sz)
# Nome fisso: CREATE DATABASE è atomico e fa da blocco contro due ripristini insieme.
new=metrica_ripristino
old=metrica_prima_${stamp}_$$
created=""
closed=""
swapped=""
stopped=""

cleanup() {
    local status=$? count
    trap '' INT TERM HUP
    set +e
    if [ -z "$swapped" ] && [ -n "$created$closed" ]; then
        # Lo scambio può essere riuscito anche se lo script si è interrotto subito dopo.
        count=$(q "SELECT count(*) FROM pg_database WHERE datname = '$old'") || count=""
        case $count in
            1) swapped=yes ;;
            0)
                if [ -n "$closed" ] && ! q "ALTER DATABASE metrica ALLOW_CONNECTIONS true" >/dev/null; then
                    warn "il database metrica è rimasto chiuso alle connessioni: esegui «ALTER DATABASE metrica ALLOW_CONNECTIONS true» sul database postgres."
                fi
                if [ -n "$created" ] && ! q "DROP DATABASE IF EXISTS $new WITH (FORCE)" >/dev/null; then
                    warn "resta il database temporaneo $new: eliminalo con DROP DATABASE."
                fi
                ;;
            *)
                # Non si sa quale database sia in uso: non si tocca nulla e non si riavvia.
                warn "stato incerto: il database non risponde. Controlla con «psql -l»: se c'è $old lo scambio è avvenuto, altrimenti i dati di prima sono in metrica e $new si può eliminare. I servizi restano fermi: poi «docker compose ... up -d»."
                [ "$status" -ne 0 ] || status=1
                exit "$status"
                ;;
        esac
    fi
    if [ "$status" -ne 0 ]; then
        if [ -n "$swapped" ]; then
            warn "il database è stato ripristinato, ma l'avvio non è riuscito: controlla «docker compose ... ps» e i log. Quello di prima è in $old."
        else
            warn "ripristino non riuscito: il database in uso non è cambiato."
            if [ -n "$stopped" ]; then
                # shellcheck disable=SC2086
                compose --profile ngrok start $stopped >/dev/null 2>&1 \
                    || warn "servizi non riavviati, avviali con «docker compose ... up -d»."
            fi
        fi
    fi
    exit "$status"
}
trap cleanup EXIT
trap 'exit 130' INT
trap 'exit 143' TERM
trap 'exit 129' HUP

# --- verifiche, senza toccare il database in uso ---
info "avvio di postgres e verifica del file"
compose up -d --wait --wait-timeout 300 postgres >/dev/null || die "postgres non parte."
# Riparazione di un'interruzione brutale avvenuta a connessioni chiuse: prima di ogni controllo che può fermare lo script.
sql <<<"SELECT 'ALTER DATABASE metrica ALLOW_CONNECTIONS true' FROM pg_database WHERE datname = 'metrica' \\gexec" >/dev/null
[ "$(q "SELECT count(*) FROM pg_available_extension_versions WHERE name = 'timescaledb' AND version = '$version'")" = 1 ] \
    || die "questa immagine di PostgreSQL non ha TimescaleDB $version: usa quella con cui è stato fatto il dump."
compose exec -T postgres pg_restore -f /dev/null <"$file" || die "$file non è un dump leggibile per intero."
busy="un altro ripristino è in corso, oppure ne è rimasto il database temporaneo: eliminalo con DROP DATABASE"
leftover=$(q "SELECT datname FROM pg_database WHERE datname LIKE 'metrica\_ripristino%' ORDER BY 1")
[ -z "$leftover" ] || die "$busy ($(tr '\n' ' ' <<<"$leftover"))."

if [ -z "$confirmed" ]; then
    printf 'Il database sarà sostituito con il contenuto di %s. Scrivi RIPRISTINA per procedere: ' "$file"
    read -r answer || answer=""
    [ "$answer" = RIPRISTINA ] || die "non confermato."
fi

# --- blocco ---
# Il database temporaneo si crea prima di fermare i servizi: chi arriva secondo si ferma qui senza aver toccato nulla. I
# segnali aspettano, per non lasciare un database di cui lo script non sa.
interrupted=""
trap 'interrupted=yes' INT TERM HUP
if q "CREATE DATABASE $new TEMPLATE template0 OWNER metrica" >/dev/null; then created=yes; fi
trap 'exit 130' INT
trap 'exit 143' TERM
trap 'exit 129' HUP
[ -n "$created" ] || die "$busy ($new)."
[ -z "$interrupted" ] || exit 143

# --- servizi fermi ---
all=$(compose --profile ngrok config --services | tr -d '\r' | grep -vxE 'postgres|nats|nats-init')
was_running=$(compose --profile ngrok ps --status running --services | tr -d '\r')
stopped=$(grep -xF -f <(printf '%s\n' "$all") <<<"$was_running" | tr '\n' ' ' || true)
info "arresto dei servizi"
# shellcheck disable=SC2086
compose --profile ngrok stop $all >/dev/null || die "i servizi non si fermano."

# --- ruoli ---
# I ruoli non sono nel dump: li crea l'init del volume. Se una password non è quella del segreto si riapplica lo script.
# L'accesso si prova dall'indirizzo del contenitore: su 127.0.0.1 l'immagine non chiede la password.
if ! compose exec -T postgres sh -c '
    for service in identity ingestion activities analytics training_plan; do
        PGPASSWORD="$(cat /run/secrets/db_role_$service)" psql -X -q -w -h "$(hostname -i)" -U "${service}_svc" -d postgres -c "SELECT 1" >/dev/null 2>&1 || exit 1
    done' </dev/null; then
    info "password dei ruoli diverse dai segreti: le riallineo"
    compose exec -T postgres bash /docker-entrypoint-initdb.d/02-role-passwords.sh </dev/null >/dev/null \
        || die "password dei ruoli non impostate: i ruoli di servizio possono essere rimasti senza password e i servizi non accedono al database. Correggi i file db_role_* dei segreti, poi «docker compose ... exec postgres bash /docker-entrypoint-initdb.d/02-role-passwords.sh»."
fi

# --- ripristino nel database temporaneo ---
info "ripristino in $new (TimescaleDB $version)"
# Prima istruzione di una sessione nuova, come richiede TimescaleDB.
q "CREATE EXTENSION timescaledb VERSION '$version'" "$new" >/dev/null
q "SELECT timescaledb_pre_restore()" "$new" >/dev/null
# Senza -j: il ripristino parallelo non è supportato da TimescaleDB.
compose exec -T postgres pg_restore -U metrica -d "$new" --exit-on-error <"$file" || die "pg_restore non riuscito."
q "SELECT timescaledb_post_restore()" "$new" >/dev/null
q "ANALYZE" "$new" >/dev/null
[ "$(q "SELECT count(*) FROM pg_namespace WHERE nspname IN ('identity', 'ingestion', 'activities', 'analytics', 'training_plan')" "$new")" = 5 ] \
    || die "il dump non contiene i cinque schemi di Metrica."
[ "$(q "SELECT current_setting('timescaledb.restoring')" "$new")" = off ] || die "il database ripristinato è rimasto in modalità restore."

# --- scambio dei nomi ---
info "scambio dei database"
if [ "$(q "SELECT count(*) FROM pg_database WHERE datname = 'metrica'")" = 1 ]; then
    closed=yes
    q "ALTER DATABASE metrica ALLOW_CONNECTIONS false" >/dev/null
    # La terminazione è asincrona: il nuovo nome si assegna quando non resta nessuno (processi di TimescaleDB compresi).
    for _ in $(seq 1 30); do
        left=$(q "SELECT count(pg_terminate_backend(pid)) FROM pg_stat_activity WHERE datname IN ('metrica', '$new')")
        [ "$left" != 0 ] || break
        sleep 1
    done
    sql <<SQL >/dev/null
BEGIN;
ALTER DATABASE metrica RENAME TO $old;
ALTER DATABASE $new RENAME TO metrica;
COMMIT;
SQL
    swapped=yes
    info "il database di prima è conservato in $old; quando non serve: docker compose ... exec postgres dropdb -U metrica $old"
else
    q "ALTER DATABASE $new RENAME TO metrica" >/dev/null
    swapped=yes
fi

# --- riavvio ---
info "avvio dei servizi"
profile=()
! grep -qx ngrok <<<"$was_running" || profile=(--profile ngrok)
compose ${profile[@]+"${profile[@]}"} up -d --wait --wait-timeout 300 >/dev/null || die "i servizi non sono diventati sani."
info "ripristino completato."
