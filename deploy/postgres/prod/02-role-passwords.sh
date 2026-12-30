#!/usr/bin/env bash
# Init di PostgreSQL in produzione (DEC-014, REQ-015): dopo 01-schemas.sql sostituisce le password di sviluppo dei ruoli
# con quelle dei file in /run/secrets. L'entrypoint lo esegue o lo legge con «source» (dipende dal bit di esecuzione):
# tutto sta in una sottoshell, per non cambiare le opzioni della shell che lo legge. Verifica: deploy/tests/secrets.sh.
#
# Prima toglie la password a tutti i ruoli di servizio, poi imposta le nuove in una sola transazione: se un file manca, è
# vuoto o di sviluppo, o se psql fallisce, non resta un database con le password di sviluppo (i ruoli restano senza).
(
    set -euo pipefail

    services=(identity ingestion activities analytics training_plan)
    secrets=/run/secrets

    # Le password non stanno sulla riga di comando: psql legge lo script da stdin e i valori dai file. Nei log del server
    # non finiscono nemmeno le istruzioni, neppure quelle in errore.
    run_psql() {
        {
            cat <<'SQL'
SET log_statement = 'none';
SET log_min_error_statement = 'panic';
SET log_min_duration_statement = -1;
SET log_min_duration_sample = -1;
SET log_transaction_sample_rate = 0;
SET track_activities = off;
SET password_encryption = 'scram-sha-256';
SQL
            cat
        } | PGHOST= PGHOSTADDR= psql -X -q -v ON_ERROR_STOP=1 --no-password --username "$POSTGRES_USER" --dbname "${POSTGRES_DB:-$POSTGRES_USER}"
    }

    # Per prima cosa nessun ruolo ha più la password di sviluppo: qualunque errore da qui in poi li lascia senza. L'init
    # non si ripete, quindi si recupera correggendo i file e ricreando il volume del database.
    for service in "${services[@]}"; do
        echo "ALTER ROLE ${service}_svc PASSWORD NULL;"
    done | run_psql

    bad=""
    for service in "${services[@]}"; do
        file=$secrets/db_role_$service
        # Vuoto anche se contiene solo a capo; un CR resterebbe nella password e non nella stringa di connessione.
        if [ ! -f "$file" ] || [ ! -r "$file" ] || [ -z "$(tr -d '\n' <"$file")" ] || grep -q $'\r' "$file"; then
            echo "02-role-passwords.sh: file $file mancante, vuoto o con fine riga Windows" >&2
            bad=yes
        elif [[ $(<"$file") == dev_only_* ]]; then
            echo "02-role-passwords.sh: file $file con una password di sviluppo (dev_only_*)" >&2
            bad=yes
        fi
    done
    if [ -n "$bad" ]; then
        echo "02-role-passwords.sh: ruoli di servizio senza password; correggi i file e ricrea il volume del database" >&2
        exit 1
    fi

    # O tutte le password o nessuna: se psql si ferma a metà, la transazione non viene confermata.
    {
        echo "BEGIN;"
        for service in "${services[@]}"; do
            printf '\\set password `cat %s`\nALTER ROLE %s_svc PASSWORD :%s;\n' "$secrets/db_role_$service" "$service" "'password'"
        done
        echo "COMMIT;"
    } | run_psql
    echo "02-role-passwords.sh: password dei ruoli impostate"
)
