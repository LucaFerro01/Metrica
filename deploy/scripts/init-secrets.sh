#!/usr/bin/env bash
# Genera i segreti mancanti del deploy (REQ-013, REQ-014, REQ-015, DEC-008, DEC-012, DEC-013): un file per segreto, senza
# a capo finale. Non sovrascrive mai un file esistente e non stampa mai un valore. Verifica: deploy/tests/secrets.sh.
#
# Uso:  bash deploy/scripts/init-secrets.sh [cartella]
#
# Cartella: l'argomento, poi METRICA_SECRETS_PATH, poi ~/.config/metrica/secrets. Sta fuori dal repository.
# METRICA_MAPS_PATH (predefinita ~/.local/share/Metrica/maps): cartella delle mappe, creata se manca.
# METRICA_HOST (predefinito metrica.home.arpa): nome pubblico; la CA generata vale solo per questo nome e per
# identity.metrica.internal. Per cambiarlo serve una CA nuova.
#
# La cartella è 0700 e i file 0644: la cartella chiusa li protegge sul server, i permessi aperti li rendono leggibili
# dagli utenti non privilegiati dei contenitori. Restano vuoti, da compilare a mano: strava_client_id,
# strava_client_secret, ngrok.yml.
#
# La cartella, se esiste, deve contenere solo file di questo script. Una sola esecuzione alla volta (cartella .lock).
# I segreti di una riga non devono avere CR né a capo, anche se scritti a mano (ngrok.yml è YAML e ne è esente).
#
# Richiede: bash e openssl.
set -euo pipefail
umask 077

die() { printf '[errore] %s\n' "$*" >&2; exit 1; }
info() { printf '[segreti] %s\n' "$*"; }

[ $# -le 1 ] || die "Un solo argomento: la cartella dei segreti."
command -v openssl >/dev/null 2>&1 || die "openssl non trovato: installalo e riprova."

host=${METRICA_HOST:-metrica.home.arpa}
readonly INTERNAL_HOST=identity.metrica.internal
# Il nome finisce nella configurazione di openssl: solo un nome DNS.
label='[A-Za-z0-9]([A-Za-z0-9-]*[A-Za-z0-9])?'
[[ $host =~ ^($label\.)*[A-Za-z]([A-Za-z0-9-]*[A-Za-z0-9])?$ ]] || die "METRICA_HOST non è un nome DNS valido."

dir=${1:-${METRICA_SECRETS_PATH:-${HOME:?}/.config/metrica/secrets}}
maps=${METRICA_MAPS_PATH:-${HOME:?}/.local/share/Metrica/maps}

repo=$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd -P)
# La cartella può non esistere ancora: si risale al primo antenato esistente prima di crearla.
probe=$dir
while [ ! -d "$probe" ]; do probe=$(dirname "$probe"); done
case "$(cd "$probe" && pwd -P)/" in
    "$repo"/*) die "La cartella dei segreti non può stare dentro il repository." ;;
esac

if [ ! -d "$maps" ]; then
    # Creata qui perché altrimenti la creerebbe Docker, di proprietà di root; il gateway la deve solo leggere.
    mkdir -p "$maps"
    chmod 755 "$maps"
    info "creata la cartella delle mappe: $maps"
fi
services=(identity ingestion activities analytics training_plan)
# Prima di toccare i permessi: in una cartella esistente ci può stare solo ciò che questo script gestisce.
if [ -e "$dir" ]; then
    [ -d "$dir" ] || die "$dir non è una cartella."
    known=" db_admin_password signing_key.pem encryption_key.pem token_key gateway_client_secret ingestion_client_secret"
    known+=" strava_client_id strava_client_secret strava_webhook_path strava_webhook_verify ngrok.yml ca_root.pem ca_root.key .lock "
    for service in "${services[@]}"; do known+="db_role_$service cs_$service "; done
    shopt -s dotglob nullglob
    for path in "$dir"/*; do
        name=${path##*/}
        [[ $known == *" $name "* || $name == .init.* || $name =~ ^[0-9a-f]{8}\.0$ ]] \
            || die "La cartella $dir contiene $name, che non è un file dei segreti: scegline una vuota o dedicata."
    done
    shopt -u dotglob nullglob
fi

mkdir -p "$dir"
chmod 700 "$dir"
cd "$dir"

tmp=""
locked=""
cleanup() {
    [ -z "$tmp" ] || rm -rf "$tmp"
    [ -z "$locked" ] || rmdir .lock
}
trap cleanup EXIT
mkdir .lock 2>/dev/null \
    || die "C'è $dir/.lock: un'altra esecuzione è in corso. Se è stata interrotta, rimuovi la cartella .lock e riprova."
locked=yes
# Con il lock preso, le cartelle temporanee rimaste sono di esecuzioni interrotte.
rm -rf .init.*
tmp=$(mktemp -d .init.XXXXXX)

# exists <file>: vero se il segreto c'è già; una cartella con quel nome (la crea Docker se monta un file assente) è un errore.
exists() {
    [ ! -d "$1" ] || die "$1 è una cartella e non un file: rimuovila."
    [ -e "$1" ] || return 1
    chmod 644 "$1"
}
# one_line <file>: CR e a capo finirebbero nel valore. Il messaggio nomina il file, mai il contenuto.
one_line() {
    local content
    # Il punto in coda conserva gli a capo finali, che la sostituzione di comando toglierebbe.
    content=$(cat "$1" && printf .)
    [[ $content != *$'\n'* && $content != *$'\r'* ]] || die "$1 contiene un CR o un a capo: riscrivilo su una riga sola, senza a capo finale."
}
# keep <file>: come exists, ma un segreto generato non può essere vuoto.
keep() {
    exists "$1" || return 1
    [ -s "$1" ] || die "$1 esiste ma è vuoto: rimuovilo per rigenerarlo."
    case $1 in
        *.pem | *.key) ;;
        *) one_line "$1" ;;
    esac
}
# put <file> <valore>: scrittura atomica, senza a capo finale. Il valore passa solo da comandi interni della shell.
put() {
    printf '%s' "$2" >"$tmp/$1"
    chmod 644 "$tmp/$1"
    mv -n "$tmp/$1" "$1"
    info "creato $1"
}
# random <openssl rand: opzione> <byte>: su Windows openssl può scrivere CRLF.
random() { openssl rand "$1" "$2" | tr -d '\r\n'; }
# generate_hex <file>: 64 caratteri esadecimali, ammessi ovunque (stringhe di connessione, percorsi degli URL).
generate_hex() {
    local value
    keep "$1" && return 0
    value=$(random -hex 32)
    [ "${#value}" -eq 64 ] || die "openssl non ha prodotto il valore di $1."
    put "$1" "$value"
}

# --- password del database e stringhe di connessione ---
generate_hex db_admin_password
for service in "${services[@]}"; do
    if ! keep "db_role_$service"; then
        # Una password nuova non coinciderebbe con quella già scritta nella stringa di connessione.
        [ ! -e "cs_$service" ] || die "Manca db_role_$service ma c'è cs_$service: ripristinalo, o rimuovi entrambi (solo se il database non esiste ancora)."
        generate_hex "db_role_$service"
    fi
    if keep "cs_$service"; then
        [[ ";$(<"cs_$service");" == *";Password=$(<"db_role_$service");"* ]] \
            || die "cs_$service non ha la password di db_role_$service: correggi uno dei due."
    else
        put "cs_$service" "Host=postgres;Port=5432;Database=metrica;Username=${service}_svc;Password=$(<"db_role_$service")"
    fi
done

# --- chiavi e segreti dei servizi ---
for key in signing_key.pem encryption_key.pem; do
    keep "$key" && continue
    pem=$(openssl genpkey -algorithm RSA -pkeyopt rsa_keygen_bits:2048 2>/dev/null | tr -d '\r') \
        || die "openssl non ha generato $key."
    put "$key" "$pem"
done
if ! keep token_key; then
    value=$(random -base64 32)
    [ "${#value}" -eq 44 ] || die "openssl non ha prodotto il valore di token_key."
    put token_key "$value"
fi
generate_hex gateway_client_secret
generate_hex ingestion_client_secret
generate_hex strava_webhook_path
generate_hex strava_webhook_verify

# --- compilati dall'utente (facoltativi: vuoti = funzione spenta) ---
for file in strava_client_id strava_client_secret; do
    if exists "$file"; then one_line "$file"; else put "$file" ""; fi
done
exists ngrok.yml || put ngrok.yml ""

# --- CA radice (DEC-012) ---
if exists ca_root.pem || exists ca_root.key; then
    keep ca_root.pem || die "C'è ca_root.key ma manca ca_root.pem: ripristinalo, o rimuovi entrambi per una CA nuova."
    keep ca_root.key || die "C'è ca_root.pem ma manca ca_root.key: ripristinalo, o rimuovi entrambi per una CA nuova."
    cert_key=$(openssl x509 -in ca_root.pem -noout -pubkey | tr -d '\r') || die "ca_root.pem non è un certificato leggibile."
    # -passin evita che una chiave cifrata apra una richiesta di password.
    own_key=$(openssl pkey -in ca_root.key -passin pass: -pubout 2>/dev/null | tr -d '\r') \
        || die "ca_root.key non è una chiave privata leggibile e non cifrata."
    [ "$cert_key" = "$own_key" ] || die "ca_root.key non è la chiave di ca_root.pem: ripristina la coppia."
    # Se la CA ha vincoli sui nomi, deve valere per quello richiesto (una CA fornita a mano senza vincoli va bene).
    constraints=$(openssl x509 -in ca_root.pem -noout -text | tr -d '\r')
    if [[ $constraints == *"Name Constraints"* ]]; then
        grep -qE "^ *DNS:${host//./\\.}\$" <<<"$constraints" \
            || die "La CA esistente non vale per $host: rimuovi ca_root.pem, ca_root.key e la copia col nome hash per generarne una nuova (va poi reinstallata sui dispositivi)."
    fi
else
    cat >"$tmp/ca.cnf" <<EOF
[req]
distinguished_name = dn
x509_extensions = v3
prompt = no
[dn]
CN = Metrica CA locale
[v3]
basicConstraints = critical, CA:TRUE, pathlen:1
keyUsage = critical, keyCertSign, cRLSign
subjectKeyIdentifier = hash
# Installata sui dispositivi, la CA può certificare solo questi due nomi e nessun indirizzo IP.
nameConstraints = critical, permitted;DNS:$host, permitted;DNS:$INTERNAL_HOST, excluded;IP:0.0.0.0/0.0.0.0, excluded;IP:0:0:0:0:0:0:0:0/0:0:0:0:0:0:0:0
EOF
    openssl req -x509 -newkey rsa:3072 -nodes -days 3650 -config "$tmp/ca.cnf" \
        -keyout "$tmp/key.raw" -out "$tmp/cert.raw" 2>/dev/null || die "openssl non ha generato la CA."
    value=$(tr -d '\r' <"$tmp/key.raw")
    put ca_root.key "$value"
    value=$(tr -d '\r' <"$tmp/cert.raw")
    put ca_root.pem "$value"
fi

# Copia col nome che OpenSSL cerca in SSL_CERT_DIR.
hash=$(openssl x509 -in ca_root.pem -noout -subject_hash | tr -d '\r')
[[ $hash =~ ^[0-9a-f]{8}$ ]] || die "Hash di ca_root.pem non calcolabile."
if exists "$hash.0"; then
    cmp -s ca_root.pem "$hash.0" || die "$hash.0 non corrisponde a ca_root.pem: rimuovilo."
else
    put "$hash.0" "$(<ca_root.pem)"
fi

info "segreti pronti in $(pwd -P)"
info "da compilare a mano, se servono (senza a capo finale): strava_client_id, strava_client_secret, ngrok.yml"
