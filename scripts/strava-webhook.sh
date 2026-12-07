#!/usr/bin/env bash
# Sottoscrizione webhook di Strava (push_subscriptions): crea, vedi, elimina (Linux, macOS, Git Bash).
# Stessa interfaccia e stessi messaggi di scripts/strava-webhook.ps1 (REQ-010, REQ-027).
#
# Uso:  bash scripts/strava-webhook.sh <create|list|delete> [opzioni]
#
#   create   --public-url <https://indirizzo-del-tunnel>   crea la sottoscrizione (una per app Strava)
#   list                                                   mostra la sottoscrizione esistente
#   delete   [--id <id>]                                   elimina (senza --id: l'unica esistente)
#
# Opzioni comuni:
#   --api-base-url <url>   indirizzo dell'API di Strava (predefinito https://www.strava.com/api/v3;
#                          o STRAVA_API_BASE_URL): serve per provare lo script contro un finto
#   --help
#
# Valori, in ordine di precedenza: variabile d'ambiente, poi user-secrets (letti dal file secrets.json
# del profilo, senza avviare dotnet). I segreti NON si passano mai come parametri e NON si stampano:
# nei messaggi compaiono mascherati (***), anche nel percorso dell'indirizzo di callback.
#
#   Strava__ClientId, Strava__ClientSecret             user-secrets di Metrica.Identity (o di Metrica.Ingestion)
#   Strava__Webhook__VerifyToken, Strava__Webhook__PathSecret   user-secrets di Metrica.Ingestion
#   METRICA_WEBHOOK_PUBLIC_URL                         alternativa a --public-url
#   Strava__Webhook__SubscriptionId                    alternativa a --id (delete)
#
# Richiede: bash e curl.

set -u

INGESTION_SECRETS_ID="metrica-ingestion-7d3e9a41-5c2b-4f86-b1a0-2e8f6c94d357"
IDENTITY_SECRETS_ID="metrica-identity-4b1f2c7e-6a0d-4d53-9a8e-3f5b1c2d7e90"
DEFAULT_API="https://www.strava.com/api/v3"

die() { echo "[errore] $*" >&2; exit 1; }
info() { echo "[strava-webhook] $*"; }

usage() { sed -n '2,/^# Richiede/p' "${BASH_SOURCE[0]}" | sed 's/^# \{0,1\}//'; }

COMMAND=""
PUBLIC_URL="${METRICA_WEBHOOK_PUBLIC_URL:-}"
API_BASE="${STRAVA_API_BASE_URL:-$DEFAULT_API}"
SUB_ID="${Strava__Webhook__SubscriptionId:-}"

while [ $# -gt 0 ]; do
  case "$1" in
    create|list|delete) [ -z "$COMMAND" ] || die "Un solo comando alla volta."; COMMAND="$1"; shift ;;
    --public-url) [ $# -ge 2 ] || die "--public-url richiede un valore."; PUBLIC_URL="$2"; shift 2 ;;
    --api-base-url) [ $# -ge 2 ] || die "--api-base-url richiede un valore."; API_BASE="$2"; shift 2 ;;
    --id) [ $# -ge 2 ] || die "--id richiede un valore."; SUB_ID="$2"; shift 2 ;;
    --help|-h) usage; exit 0 ;;
    *) die "Opzione sconosciuta: $1 (vedi --help)." ;;
  esac
done
[ -n "$COMMAND" ] || { usage >&2; exit 1; }
command -v curl >/dev/null 2>&1 || die "curl non trovato: installalo e riprova."

# --- user-secrets ----------------------------------------------------------------------------
secrets_file() {
  local id="$1" dir
  if [ -n "${APPDATA:-}" ]; then dir="$APPDATA/Microsoft/UserSecrets/$id"; else dir="$HOME/.microsoft/usersecrets/$id"; fi
  echo "$dir/secrets.json"
}

# secret_from <id> <chiave>: valore di una chiave piatta ("A:B": "valore") di secrets.json, o vuoto.
secret_from() {
  local file; file="$(secrets_file "$1")"
  [ -f "$file" ] || return 0
  sed -n -E 's/^[[:space:]]*"'"$2"'"[[:space:]]*:[[:space:]]*"(([^"\\]|\\.)*)"[[:space:]]*,?[[:space:]]*\r?$/\1/p' "$file" | head -n 1 | sed -e 's/\\"/"/g' -e 's/\\\\/\\/g'
}

# resolve <variabile> <chiave> <id user-secrets>...: ambiente, poi user-secrets.
resolve() {
  local var="$1" key="$2" v; shift 2
  v="${!var:-}"
  if [ -z "$v" ]; then
    local id
    for id in "$@"; do v="$(secret_from "$id" "$key")"; [ -z "$v" ] || break; done
  fi
  printf '%s' "$v"
}

missing=()
need() { # need <valore> <descrizione>
  [ -n "$1" ] || missing+=("$2")
}

CLIENT_ID="$(resolve Strava__ClientId "Strava:ClientId" "$IDENTITY_SECRETS_ID" "$INGESTION_SECRETS_ID")"
CLIENT_SECRET="$(resolve Strava__ClientSecret "Strava:ClientSecret" "$IDENTITY_SECRETS_ID" "$INGESTION_SECRETS_ID")"
need "$CLIENT_ID" "Strava:ClientId (variabile Strava__ClientId, o user-secrets di Metrica.Identity)"
need "$CLIENT_SECRET" "Strava:ClientSecret (variabile Strava__ClientSecret, o user-secrets di Metrica.Identity)"

VERIFY_TOKEN=""; PATH_SECRET=""
if [ "$COMMAND" = "create" ]; then
  VERIFY_TOKEN="$(resolve Strava__Webhook__VerifyToken "Strava:Webhook:VerifyToken" "$INGESTION_SECRETS_ID")"
  PATH_SECRET="$(resolve Strava__Webhook__PathSecret "Strava:Webhook:PathSecret" "$INGESTION_SECRETS_ID")"
  need "$VERIFY_TOKEN" "Strava:Webhook:VerifyToken (variabile Strava__Webhook__VerifyToken, o user-secrets di Metrica.Ingestion)"
  need "$PATH_SECRET" "Strava:Webhook:PathSecret (variabile Strava__Webhook__PathSecret, o user-secrets di Metrica.Ingestion)"
  need "$PUBLIC_URL" "indirizzo pubblico del tunnel (--public-url, o variabile METRICA_WEBHOOK_PUBLIC_URL)"
fi

if [ ${#missing[@]} -gt 0 ]; then
  echo "[errore] Mancano questi valori (nessun segreto viene mai stampato):" >&2
  for m in "${missing[@]}"; do echo "  - $m" >&2; done
  echo "Vedi docs/getting-started.md, sezione 'Webhook di Strava'." >&2
  exit 1
fi

if [ "$COMMAND" = "create" ]; then
  [ "${#PATH_SECRET}" -ge 32 ] || die "Strava:Webhook:PathSecret e' troppo corto (servono almeno 32 caratteri; il valore non viene mostrato)."
  case "$PATH_SECRET" in *[!A-Za-z0-9._~-]*) die "Strava:Webhook:PathSecret contiene caratteri non ammessi (solo A-Z a-z 0-9 - _ . ~; il valore non viene mostrato)." ;; esac
  case "$PUBLIC_URL" in https://*) ;; *) die "L'indirizzo pubblico deve iniziare con https:// (Strava non accetta altro)." ;; esac
  case "$PUBLIC_URL" in *\?*|*\#*) die "L'indirizzo pubblico non deve contenere query o frammento." ;; esac
fi
API_BASE="${API_BASE%/}"
case "$API_BASE" in http://*|https://*) ;; *) die "L'indirizzo dell'API di Strava non e' valido: $API_BASE" ;; esac

# --- maschera ---------------------------------------------------------------------------------
mask() {
  local s="$1" v
  for v in "$CLIENT_SECRET" "$VERIFY_TOKEN" "$PATH_SECRET"; do
    [ -z "$v" ] || s="${s//"$v"/***}"
  done
  # Qualunque percorso /webhooks/strava/<segreto> viene mascherato comunque (anche quelli di altre sottoscrizioni).
  printf '%s' "$s" | sed -E 's#(/webhooks/strava/)[^/"?[:space:]\\]+#\1***#g'
}

cfg_escape() { local s="${1//\\/\\\\}"; printf '%s' "${s//\"/\\\"}"; }

# call <metodo> <percorso> [campo=valore ...]: i segreti viaggiano nella configurazione di curl letta da stdin,
# mai negli argomenti del processo. Imposta HTTP_CODE e BODY.
call() {
  local method="$1" path="$2"; shift 2
  local cfg out f
  cfg="url = \"$(cfg_escape "$API_BASE$path")\"
silent
show-error
max-time = 30
write-out = \"\\n%{http_code}\"
"
  case "$method" in
    POST) cfg+="request = \"POST\"
" ;;
    GET) cfg+="get
" ;;
    DELETE) cfg+="request = \"DELETE\"
get
" ;;
  esac
  cfg+="data-urlencode = \"client_id=$(cfg_escape "$CLIENT_ID")\"
data-urlencode = \"client_secret=$(cfg_escape "$CLIENT_SECRET")\"
"
  for f in "$@"; do cfg+="data-urlencode = \"$(cfg_escape "$f")\"
"; done
  out="$(printf '%s' "$cfg" | curl -K - 2>&1)" || {
    local rc=$?
    die "Impossibile raggiungere l'API di Strava all'indirizzo $API_BASE (curl: codice $rc). $(mask "${out%%$'\n'*}")"
  }
  HTTP_CODE="${out##*$'\n'}"
  BODY="${out%$'\n'*}"
  [ "$out" != "$HTTP_CODE" ] || BODY=""
}

# json_field <campo numerico> <corpo>
json_id() { printf '%s' "$1" | sed -n -E 's/.*"id"[[:space:]]*:[[:space:]]*([0-9]+).*/\1/p' | head -n 1; }

fail_http() { # fail_http <azione>
  echo "[errore] $1: Strava ha risposto HTTP $HTTP_CODE." >&2
  local b; b="$(mask "$BODY")"
  [ -z "$b" ] || echo "Risposta (segreti mascherati): ${b:0:600}" >&2
  case "$HTTP_CODE" in
    400) echo "Suggerimento: Strava verifica l'indirizzo con una GET prima di creare. Il tunnel deve puntare al gateway (porta 5080), ingestion deve essere avviato con Strava:Webhook:{PathSecret,VerifyToken} e 'create' non deve essere gia' stata eseguita (una sola sottoscrizione per app)." >&2 ;;
    401|403) echo "Suggerimento: controlla Strava:ClientId e Strava:ClientSecret (i valori non vengono mostrati). Con 403 e errore Application/Status/Inactive l'app risulta inattiva: l'accesso alle API di Strava puo' essere riservato agli abbonati (verifica la pagina strava.com/settings/api)." >&2 ;;
    429) echo "Suggerimento: limite di richieste di Strava raggiunto, riprova piu' tardi." >&2 ;;
  esac
  exit 1
}

case "$COMMAND" in
  create)
    CALLBACK="${PUBLIC_URL%/}/webhooks/strava/$PATH_SECRET"
    info "Creo la sottoscrizione verso ${PUBLIC_URL%/}/webhooks/strava/*** (API: $API_BASE)."
    call POST "/push_subscriptions" "callback_url=$CALLBACK" "verify_token=$VERIFY_TOKEN"
    case "$HTTP_CODE" in 200|201) ;; *) fail_http "Creazione non riuscita" ;; esac
    ID="$(json_id "$BODY")"
    [ -n "$ID" ] || die "Strava ha risposto $HTTP_CODE ma senza un id di sottoscrizione riconoscibile."
    info "Sottoscrizione creata: id $ID."
    info "Imposta Strava:Webhook:SubscriptionId = $ID (user-secrets di Metrica.Ingestion o variabile Strava__Webhook__SubscriptionId) e riavvia ingestion: senza l'id vero gli eventi vengono rifiutati (400)."
    ;;
  list)
    call GET "/push_subscriptions"
    [ "$HTTP_CODE" = "200" ] || fail_http "Elenco non riuscito"
    if [ "$(printf '%s' "$BODY" | tr -d '[:space:]')" = "[]" ] || [ -z "$(printf '%s' "$BODY" | tr -d '[:space:]')" ]; then
      info "Nessuna sottoscrizione."
    else
      info "Sottoscrizioni (segreti mascherati):"
      mask "$BODY"; echo
    fi
    ;;
  delete)
    if [ -z "$SUB_ID" ]; then
      call GET "/push_subscriptions"
      [ "$HTTP_CODE" = "200" ] || fail_http "Elenco non riuscito"
      count="$(printf '%s' "$BODY" | grep -o '"id"' | wc -l | tr -d ' ')"
      [ "$count" -ne 0 ] || { info "Nessuna sottoscrizione da eliminare."; exit 0; }
      [ "$count" -eq 1 ] || die "Ci sono $count sottoscrizioni: indica quale eliminare con --id."
      SUB_ID="$(json_id "$BODY")"
    fi
    case "$SUB_ID" in ''|*[!0-9]*) die "L'id della sottoscrizione deve essere un intero positivo." ;; esac
    call DELETE "/push_subscriptions/$SUB_ID"
    case "$HTTP_CODE" in 200|204) ;; 404) die "La sottoscrizione $SUB_ID non esiste (gia' eliminata?)." ;; *) fail_http "Eliminazione non riuscita" ;; esac
    info "Sottoscrizione $SUB_ID eliminata. Togli o aggiorna Strava:Webhook:SubscriptionId: il webhook di ingestion non ricevera' piu' eventi."
    ;;
esac
