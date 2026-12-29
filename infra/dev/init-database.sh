#!/bin/sh
set -eu

case "$1" in
    gateway)
        psql -X -q -v ON_ERROR_STOP=1 <<'SQL'
\getenv gateway_password DEV_GATEWAY_PASSWORD
SELECT 'CREATE ROLE companion_api LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOINHERIT'
WHERE NOT EXISTS (SELECT FROM pg_roles WHERE rolname = 'companion_api')
\gexec
ALTER ROLE companion_api PASSWORD :'gateway_password';
SELECT format('ALTER DATABASE %I OWNER TO companion_api', current_database())
\gexec
SET ROLE companion_api;
CREATE TABLE IF NOT EXISTS public."__EFMigrationsHistory" (
    migration_id character varying(150) NOT NULL,
    product_version character varying(32) NOT NULL,
    CONSTRAINT pk___ef_migrations_history PRIMARY KEY (migration_id)
);
RESET ROLE;
SQL
        ;;
    extraction)
        role_exists=$(psql -X -At -v ON_ERROR_STOP=1 -c "SELECT 1 FROM pg_roles WHERE rolname = 'extraction_svc'")
        grants=/dev-bootstrap/extraction-role.sql
        if [ "$role_exists" = 1 ]; then
            # On restart, refresh the live grants without recreating the login.
            existing_role_grants=$(sed '/^CREATE ROLE extraction_svc /d' "$grants")
            psql -X -q -v ON_ERROR_STOP=1 -c "$existing_role_grants"
        else
            psql -X -q -v ON_ERROR_STOP=1 -f "$grants"
        fi
        psql -X -q -v ON_ERROR_STOP=1 <<'SQL'
\getenv extraction_password DEV_EXTRACTION_PASSWORD
ALTER ROLE extraction_svc PASSWORD :'extraction_password';
SQL
        ;;
    *)
        exit 2
        ;;
esac
