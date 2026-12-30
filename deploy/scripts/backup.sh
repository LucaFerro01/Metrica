#!/usr/bin/env bash
# Dump del database dell'installazione di produzione (REQ-018, AC-004, DEC-009). Si lancia a mano, anche con i servizi
# accesi (il dump è un'istantanea coerente); serve il contenitore postgres in esecuzione. Verifica: deploy/tests/backup.sh.
#
# Uso:  bash deploy/scripts/backup.sh [--env-file FILE] [--project NOME] [CARTELLA]
#   --env-file   come per compose; predefinito deploy/prod.env, se c'è
#   --project    nome del progetto compose; predefinito quello del compose (metrica-prod)
#   CARTELLA     predefinita METRICA_BACKUP_PATH, altrimenti ~/.local/share/Metrica/backups (0700). Con sudo dipende da HOME: se sudo la
#                conserva è la cartella dell'utente, ma con file di root; altrimenti è quella di /root
#
# Scrive metrica-<data UTC>.dump (formato custom di pg_dump) e metrica-<data UTC>.dump.versione (versione di TimescaleDB
# e impronta, servono a restore.sh: vanno copiati insieme), 0600, senza mai sovrascrivere. Il file .dump compare solo se
# è completo e riletto per intero. Gli avvisi di pg_dump sui «circular foreign-key constraints» di TimescaleDB sono normali.
#
# Cosa NON c'è nel dump, e va salvato a parte:
#   - le impostazioni a livello di database (ALTER DATABASE ... SET, GRANT su DATABASE): Metrica non ne usa, quelle
#     aggiunte a mano vanno rifatte dopo il ripristino;
#   - la cartella dei segreti (init-secrets.sh), compresi token_key, ca_root.key e ngrok.yml: il ripristino usa gli stessi
#     segreti, e senza token_key i token di Strava salvati non si leggono più;
#   - NATS (volume nats-data): contiene solo messaggi in transito. Ripristinando, quelli già spediti e non ancora elaborati
#     al momento del dump si perdono; quelli non ancora spediti sono nel database (outbox) e ripartono;
#   - identity-keys e gateway-keys (chiavi di Data Protection): senza, gli utenti devono solo rifare l'accesso;
#   - caddy-data (si rigenera dalla CA) e le mappe (scripts/maps.sh).
# Il dump contiene tutti i dati degli utenti, non cifrati: va custodito come i segreti.
set -euo pipefail
umask 077
# Git Bash non deve riscrivere i percorsi interni ai contenitori (solo per Docker).
docker() { MSYS_NO_PATHCONV=1 command docker "$@"; }

die() { echo "backup.sh: $*" >&2; exit 1; }
native() { cygpath -m "$1" 2>/dev/null || printf '%s' "$1"; }
usage="uso: bash deploy/scripts/backup.sh [--env-file FILE] [--project NOME] [CARTELLA]"

deploy=$(cd "$(dirname "$0")/.." && pwd)
env_file=""
project=""
dir=""
while [ $# -gt 0 ]; do
    case $1 in
        --env-file) [ $# -ge 2 ] || die "$usage"; env_file=$2; shift 2 ;;
        --project) [ $# -ge 2 ] || die "$usage"; project=$2; shift 2 ;;
        -*) die "$usage" ;;
        *) [ -z "$dir" ] || die "$usage"; dir=$1; shift ;;
    esac
done
[ -n "$dir" ] || dir=${METRICA_BACKUP_PATH:-$HOME/.local/share/Metrica/backups}
[ -n "$env_file" ] || { [ ! -f "$deploy/prod.env" ] || env_file=$deploy/prod.env; }
options=()
if [ -n "$env_file" ]; then
    [ -f "$env_file" ] || die "file env inesistente: $env_file"
    options+=(--env-file "$(native "$env_file")")
fi
[ -z "$project" ] || options+=(-p "$project")
compose() { docker compose ${options[@]+"${options[@]}"} -f "$(native "$deploy/compose.prod.yaml")" "$@"; }

running=$(compose ps --status running --services | tr -d '\r') || die "docker compose non risponde."
grep -qx postgres <<<"$running" || die "postgres non è in esecuzione: avvialo con «docker compose ... up -d postgres»."

if [ -d "$dir" ]; then
    # Su Windows i permessi POSIX non ci sono: la cartella resta protetta dal profilo dell'utente.
    case $(uname -s) in
        MINGW* | MSYS* | CYGWIN*) ;;
        *) [ "$(stat -c %a "$dir")" = 700 ] || die "$dir è accessibile ad altri: chmod 700, oppure usa un'altra cartella." ;;
    esac
else
    mkdir -p "$dir"
    chmod 700 "$dir"
fi

# Tutto si prepara in una cartella temporanea accanto al risultato (stesso filesystem), rimossa comunque vada.
tmp=""
cleanup() { [ -z "$tmp" ] || rm -rf "$tmp"; }
trap cleanup EXIT
trap 'exit 130' INT
trap 'exit 143' TERM
trap 'exit 129' HUP
tmp=$(mktemp -d "$dir/.backup.XXXXXX")

version=$(compose exec -T postgres psql -X -q -At -U metrica -d metrica \
    -c "SELECT extversion FROM pg_extension WHERE extname = 'timescaledb'" </dev/null | tr -d '\r')
[ -n "$version" ] || die "l'estensione timescaledb non è nel database."

compose exec -T postgres pg_dump -U metrica -d metrica -Fc </dev/null >"$tmp/dump" || die "pg_dump non riuscito: nessun file scritto."
# L'elenco (--list) non si accorge di un file troncato: si decodifica tutto l'archivio.
compose exec -T postgres pg_restore -f /dev/null <"$tmp/dump" || die "il dump non si rilegge: nessun file scritto."
hash=$(sha256sum <"$tmp/dump" | cut -d' ' -f1)
printf 'timescaledb=%s\nsha256=%s\n' "$version" "$hash" >"$tmp/versione"
chmod 600 "$tmp/dump" "$tmp/versione"
sync "$tmp/dump" "$tmp/versione" 2>/dev/null || true

# publish <da> <a>: non sovrascrive mai. ln fallisce se il nome esiste; dove i collegamenti non ci sono (dischi FAT) si
# ripiega su mv -n.
publish() {
    ln "$1" "$2" 2>/dev/null && return 0
    [ ! -e "$2" ] || return 1
    mv -n "$1" "$2" && [ ! -e "$1" ]
}
base="metrica-$(date -u +%Y%m%dT%H%M%SZ)"
target=""
for suffix in "" -2 -3 -4 -5 -6 -7 -8 -9; do
    candidate=$dir/$base$suffix.dump
    [ ! -e "$candidate" ] && [ ! -e "$candidate.versione" ] || continue
    # Prima la versione: un .dump presente ha sempre la sua.
    cp "$tmp/versione" "$tmp/versione.copia"
    publish "$tmp/versione.copia" "$candidate.versione" || { rm -f "$tmp/versione.copia"; continue; }
    publish "$tmp/dump" "$candidate" || { rm -f "$candidate.versione"; continue; }
    target=$candidate
    break
done
[ -n "$target" ] || die "nome del dump già occupato: riprova tra un secondo."
# Anche i nomi appena creati devono arrivare sul disco.
sync "$dir" 2>/dev/null || true
echo "dump scritto in $target ($(wc -c <"$target" | tr -d ' ') byte, con $(basename "$target").versione)"
