#!/bin/sh
# Avvia il comando ricevuto e toglie dalla sua uscita ciò che non deve finire nei log: ngrok, se il server rifiuta il
# token, lo riporta nell'errore («Your authtoken: …»), e gli errori su ngrok.yml citano pezzi del file.
# Il comando scrive in una FIFO, non in una pipe: così se ne conoscono processo e uscita. Il TERM di `docker stop`, che con
# `init: true` arriva a questa shell, gli viene inoltrato; l'uscita è la sua, dopo le ultime righe.
# awk e non sed: quello di BusyBox trattiene le righe finché il buffer non è pieno.
dir=$(mktemp -d) && mkfifo "$dir/out" || exit 1

awk '{
    gsub(/[Aa]uthtoken[^:=]?[^:=]?[^:=]?[:=] *[\\"\047]*[^ \\"\047]+/, "authtoken: ***")
    gsub(/`[^`]*`/, "`***`")
    gsub(/\/webhooks\/strava\/[^ "?\\]+/, "/webhooks/strava/***")
    gsub(/[A-Za-z0-9_]{40,}/, "***")
    print
    fflush()
}' <"$dir/out" &
filter=$!

child=""
stopping=""
trap 'stopping=1; [ -z "$child" ] || kill -TERM "$child" 2>/dev/null' TERM INT
"$@" >"$dir/out" 2>&1 &
child=$!

# Un segnale interrompe `wait`: si torna ad aspettare finché non è l'uscita del comando.
while :; do
    stopping=""
    wait "$child"
    status=$?
    [ -n "$stopping" ] || break
done
wait "$filter"
rm -rf "$dir"
exit "$status"
