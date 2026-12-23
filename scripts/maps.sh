#!/usr/bin/env bash
# Installa o aggiorna lo sfondo della mappa (Linux, macOS, Git Bash): font, icone ed estratto PMTiles nella cartella che il
# gateway serve sotto /api/maps (DEC-007, DEC-008). Stesse opzioni e stessi messaggi di scripts/maps.ps1.
# Non installa nulla (serve "pmtiles" nel PATH) e nella cartella sovrascrive solo i file che installa.
set -euo pipefail

ASSETS_COMMIT='028c18f713baecad011301ff7a69acc39bcc2ae7'
ASSETS_URL="https://github.com/protomaps/basemaps-assets/archive/$ASSETS_COMMIT.tar.gz"
BUILDS_URL='https://build.protomaps.com'
# I font chiesti dallo stile del web (@protomaps/basemaps).
FONTS=('Noto Sans Regular' 'Noto Sans Medium' 'Noto Sans Italic' 'Noto Sans Devanagari Regular v1')
# Nel commit fissato, in questa cartella sono file veri solo gli intervalli elencati: gli altri sono collegamenti simbolici a
# Noto Sans Regular, che il tar di Windows non sa creare. Si estraggono per nome e il resto si copia da Noto Sans Regular.
LINKED_FONT='Noto Sans Devanagari Regular v1'
LINKED_OWN=(62720-62975.pbf 62976-63231.pbf 63232-63487.pbf 63488-63743.pbf)
LINK_TARGET='Noto Sans Regular'
SPRITES=(light.json light.png 'light@2x.json' 'light@2x.png' dark.json dark.png 'dark@2x.json' 'dark@2x.png')
ATTEMPTS=5
RETRY_SECONDS=2

WORK=''
PARTIAL=''

info() { printf '[maps] %s\n' "$*"; }
die() { printf '[errore] %s\n' "$*" >&2; exit 1; }

# Solo i file temporanei creati da questo script.
cleanup() {
  [ -z "$WORK" ] || rm -rf -- "$WORK"
  [ -z "$PARTIAL" ] || rm -f -- "$PARTIAL"
}
trap cleanup EXIT
trap 'exit 130' INT
trap 'exit 143' TERM

show_help() {
  cat <<'EOF'
Uso: bash scripts/maps.sh --bbox minLon,minLat,maxLon,maxLat [opzioni]

Installa o aggiorna lo sfondo della mappa: font, icone ed estratto PMTiles del riquadro indicato.
Scegli un'area ampia (una regione): non un riquadro stretto attorno a casa.

Opzioni:
  --bbox <riquadro>       minLon,minLat,maxLon,maxLat in gradi decimali (obbligatorio)
  --directory <cartella>  destinazione (predefinita: quella del gateway in Development)
  --max-zoom <0-15>       zoom massimo dell'estratto (predefinito 14)
  --build-date <AAAAMMGG> build di Protomaps (predefinita: ieri, UTC)
  --dry-run               stampa i comandi senza eseguirli (niente rete, nessun file)
  --help                  mostra questo aiuto

Serve "pmtiles" nel PATH (non viene installato). Guida: docs/getting-started.md
EOF
}

is_windows() { case "$(uname -s)" in MINGW* | MSYS* | CYGWIN*) return 0 ;; *) return 1 ;; esac; }

# La cartella predefinita è quella di LocalApplicationData per .NET: su macOS non è ~/.local/share.
default_directory() {
  if is_windows; then
    [ -n "${LOCALAPPDATA:-}" ] || die 'Cartella dei dati locali non trovata: indica --directory.'
    printf '%s/Metrica/maps' "$(cygpath -u "$LOCALAPPDATA")"
  elif [ "$(uname -s)" = Darwin ]; then
    printf '%s/Library/Application Support/Metrica/maps' "${HOME:?}"
  else
    case "${XDG_DATA_HOME:-}" in
      /*) printf '%s/Metrica/maps' "$XDG_DATA_HOME" ;;
      *) printf '%s/.local/share/Metrica/maps' "${HOME:?}" ;;
    esac
  fi
}

# Percorso come lo vuole il gateway (su Windows "C:/...").
native_path() { if is_windows; then cygpath -m "$1"; else printf '%s' "$1"; fi; }

check_bbox() {
  local bad="Riquadro non valido ('$1'): servono quattro numeri minLon,minLat,maxLon,maxLat con minLon<maxLon, minLat<maxLat, longitudini tra -180 e 180, latitudini tra -90 e 90."
  local number='[[:space:]]*-?[0-9]{1,3}(\.[0-9]+)?[[:space:]]*'
  local pattern="^$number,$number,$number,$number\$"
  [[ $1 =~ $pattern ]] || die "$bad"
  BOX=${1//[[:space:]]/}
  LC_ALL=C awk -v box="$BOX" 'BEGIN {
    split(box, n, ",")
    for (i = 1; i <= 4; i++) n[i] += 0
    ok = n[1] >= -180 && n[3] <= 180 && n[2] >= -90 && n[4] <= 90 && n[1] < n[3] && n[2] < n[4]
    exit !ok
  }' || die "$bad"
}

check_date() {
  local bad="Data della build non valida ('$1'): formato AAAAMMGG."
  [[ $1 =~ ^[0-9]{8}$ ]] || die "$bad"
  local y=$((10#${1:0:4})) m=$((10#${1:4:2})) d=$((10#${1:6:2}))
  local days=(0 31 28 31 30 31 30 31 31 30 31 30 31)
  if ((y % 4 == 0 && (y % 100 != 0 || y % 400 == 0))); then days[2]=29; fi
  ((y >= 1 && m >= 1 && m <= 12 && d >= 1)) || die "$bad"
  ((d <= days[m])) || die "$bad"
}

install_assets() {
  local dir=$1 src font sprite file source members=() sources
  WORK=$(mktemp -d)
  info "Scarico font e icone (basemaps-assets ${ASSETS_COMMIT:0:12})..."
  curl -fL --proto '=https' --proto-redir '=https' --retry 3 -o "$WORK/basemaps-assets.tar.gz" "$ASSETS_URL" || die 'Download di font e icone non riuscito.'
  for file in "${LINKED_OWN[@]}"; do members+=("basemaps-assets-$ASSETS_COMMIT/fonts/$LINKED_FONT/$file"); done
  (cd "$WORK" && tar -xzf basemaps-assets.tar.gz --exclude "*/fonts/$LINKED_FONT/*" &&
    tar -xzf basemaps-assets.tar.gz "${members[@]}") || die 'Estrazione di font e icone non riuscita.'

  src="$WORK/basemaps-assets-$ASSETS_COMMIT"
  # Prima si controlla che ci sia tutto, poi si copia.
  for font in "${FONTS[@]}"; do
    [ "$font" = "$LINKED_FONT" ] || [ -f "$src/fonts/$font/0-255.pbf" ] || die "Nell'archivio di font e icone manca 'fonts/$font/0-255.pbf'."
  done
  for file in "${LINKED_OWN[@]}"; do
    [ -f "$src/fonts/$LINKED_FONT/$file" ] || die "Nell'archivio di font e icone manca 'fonts/$LINKED_FONT/$file'."
  done
  for sprite in "${SPRITES[@]}"; do
    [ -f "$src/sprites/v4/$sprite" ] || die "Nell'archivio di font e icone manca 'sprites/v4/$sprite'."
  done
  for font in "${FONTS[@]}"; do
    mkdir -p -- "$dir/fonts/$font" || die "Copia di font e icone in $(native_path "$dir") non riuscita."
    # Per la cartella dei collegamenti: prima tutto Noto Sans Regular, poi sopra i suoi file veri.
    sources=("$font")
    if [ "$font" = "$LINKED_FONT" ]; then sources=("$LINK_TARGET" "$font"); fi
    for source in "${sources[@]}"; do
      for file in "$src/fonts/$source"/*.pbf; do
        cp -f -- "$file" "$dir/fonts/$font/" || die "Copia di font e icone in $(native_path "$dir") non riuscita."
      done
    done
  done
  if [ -f "$src/fonts/OFL.txt" ]; then
    cp -f -- "$src/fonts/OFL.txt" "$dir/fonts/" || die "Copia di font e icone in $(native_path "$dir") non riuscita."
  fi
  mkdir -p -- "$dir/sprites/v4" || die "Copia di font e icone in $(native_path "$dir") non riuscita."
  for sprite in "${SPRITES[@]}"; do
    cp -f -- "$src/sprites/v4/$sprite" "$dir/sprites/v4/" || die "Copia di font e icone in $(native_path "$dir") non riuscita."
  done
  rm -rf -- "$WORK"
  WORK=''
}

install_extract() {
  local dir=$1 url=$2 zoom=$3 target partial i
  target="$dir/basemap.pmtiles"
  # Nome che inizia con "." (il gateway non lo serve) e nella stessa cartella (la rinomina non copia).
  PARTIAL="$dir/.basemap-$$.partial.pmtiles"
  info 'Estraggo il riquadro (può richiedere molto tempo)...'
  pmtiles extract "$url" "$PARTIAL" "--bbox=$BOX" "--maxzoom=$zoom" ||
    die 'pmtiles extract non riuscito (la build potrebbe non esistere: prova --build-date con una data di maps.protomaps.com/builds).'
  [ -s "$PARTIAL" ] || die 'pmtiles extract non ha prodotto il file.'

  # Da qui il file è completo: se la rinomina fallisce si tiene.
  partial=$PARTIAL
  PARTIAL=''
  for ((i = 1; i <= ATTEMPTS; i++)); do
    # Se basemap.pmtiles fosse una cartella, mv ci sposterebbe dentro il file.
    if [ ! -d "$target" ] && mv -f -- "$partial" "$target" 2>/dev/null; then return 0; fi
    if ((i < ATTEMPTS)); then
      info "Non riesco a sostituire basemap.pmtiles (tentativo $i di $ATTEMPTS): riprovo..."
      sleep "$RETRY_SECONDS"
    fi
  done
  die "Non riesco a sostituire $(native_path "$target") dopo $ATTEMPTS tentativi: forse è in uso (il gateway lo sta leggendo) o non è scrivibile. Chiudi le mappe aperte o ferma il gateway e rinomina a mano $(native_path "$partial") in basemap.pmtiles."
}

main() {
  local bbox='' dir='' zoom=14 date='' dry_run=0 has_bbox=0 name value url shown font file
  while (($#)); do
    name=$1
    case $name in
      --dry-run) dry_run=1 ;;
      --help | -h) show_help; return 0 ;;
      --bbox | --directory | --max-zoom | --build-date | --bbox=* | --directory=* | --max-zoom=* | --build-date=*)
        if [[ $name == *=* ]]; then
          value=${name#*=}
          name=${name%%=*}
        else
          (($# >= 2)) || die "Manca il valore di $name."
          value=$2
          shift
        fi
        case $name in
          --bbox) bbox=$value has_bbox=1 ;;
          --directory) dir=$value ;;
          --max-zoom) zoom=$value ;;
          --build-date) date=$value ;;
        esac
        ;;
      *) die "Opzione sconosciuta: $name (vedi --help)." ;;
    esac
    shift
  done

  ((has_bbox)) || die 'Manca il riquadro: --bbox minLon,minLat,maxLon,maxLat.'
  check_bbox "$bbox"
  [[ $zoom =~ ^([0-9]|1[0-5])$ ]] || die "Zoom massimo non valido ('$zoom'): un intero da 0 a 15."
  if [ -z "$date" ]; then
    # GNU date, poi BSD date (macOS).
    date=$(date -u -d yesterday +%Y%m%d 2>/dev/null || date -u -v-1d +%Y%m%d)
  fi
  check_date "$date"
  [ -n "$dir" ] || dir=$(default_directory)
  if is_windows; then dir=$(cygpath -u "$dir"); fi
  # Il gateway vuole un percorso assoluto.
  case $dir in /*) ;; *) dir="$PWD/$dir" ;; esac
  while [[ $dir == ?*/ ]]; do dir=${dir%/}; done
  url="$BUILDS_URL/$date.pmtiles"
  shown=$(native_path "$dir")

  if ((dry_run)); then
    info 'Dry run: nessun comando eseguito, niente rete, nessun file creato.'
    info "Cartella: $shown"
    info 'Comandi (<tmp> = cartella temporanea):'
    printf '  curl -fL --proto =https --proto-redir =https --retry 3 -o "<tmp>/basemaps-assets.tar.gz" "%s"\n' "$ASSETS_URL"
    printf '  cd "<tmp>" && tar -xzf basemaps-assets.tar.gz --exclude "*/fonts/%s/*"\n' "$LINKED_FONT"
    printf '  cd "<tmp>" && tar -xzf basemaps-assets.tar.gz'
    for file in "${LINKED_OWN[@]}"; do printf ' "basemaps-assets-%s/fonts/%s/%s"' "$ASSETS_COMMIT" "$LINKED_FONT" "$file"; done
    printf '\n'
    for font in "${FONTS[@]}"; do
      if [ "$font" = "$LINKED_FONT" ]; then
        printf '  copia "<tmp>/basemaps-assets-%s/fonts/%s/*.pbf" in "%s/fonts/%s/"\n' "$ASSETS_COMMIT" "$LINK_TARGET" "$shown" "$font"
      fi
      printf '  copia "<tmp>/basemaps-assets-%s/fonts/%s/*.pbf" in "%s/fonts/%s/"\n' "$ASSETS_COMMIT" "$font" "$shown" "$font"
    done
    printf '  copia "<tmp>/basemaps-assets-%s/fonts/OFL.txt" in "%s/fonts/"\n' "$ASSETS_COMMIT" "$shown"
    printf '  copia "<tmp>/basemaps-assets-%s/sprites/v4/{light,dark}[@2x].{json,png}" in "%s/sprites/v4/"\n' "$ASSETS_COMMIT" "$shown"
    printf '  pmtiles extract "%s" "%s/.basemap-<pid>.partial.pmtiles" "--bbox=%s" --maxzoom=%s\n' "$url" "$shown" "$BOX" "$zoom"
    printf '  rinomina "%s/.basemap-<pid>.partial.pmtiles" in "%s/basemap.pmtiles"\n' "$shown" "$shown"
    return 0
  fi

  # Tutti i programmi si controllano prima di scaricare o creare qualcosa.
  command -v pmtiles >/dev/null 2>&1 ||
    die "'pmtiles' non trovato nel PATH. Installalo da https://github.com/protomaps/go-pmtiles/releases (vedi docs/getting-started.md), riapri il terminale e riprova."
  command -v curl >/dev/null 2>&1 || die "'curl' non trovato nel PATH."
  command -v tar >/dev/null 2>&1 || die "'tar' non trovato nel PATH."

  mkdir -p -- "$dir" || die "Non riesco a creare la cartella $shown."
  install_assets "$dir"
  install_extract "$dir" "$url" "$zoom"

  info "Fatto: sfondo installato in $shown (build $date, zoom massimo $zoom)."
  info 'Se la cartella non è quella predefinita, avvia il gateway con Gateway__Maps__Directory impostata a quel percorso.'
  info 'Dati della mappa: © OpenStreetMap contributors (ODbL), Protomaps.'
}

main "$@"
