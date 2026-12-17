#!/bin/sh

orleans_password="${ORLEANS_PASSWORD:-$(cat "${ORLEANS_PASSWORD_FILE:-/run/secrets/orleans_password}")}"

[ -n "$orleans_password" ] || { echo "the Orleans role password is missing: set ORLEANS_PASSWORD or mount the orleans_password secret" >&2; exit 1; }

psql -v ON_ERROR_STOP=1 --username "$POSTGRES_USER" --dbname postgres \
  --set orleans_password="$orleans_password" <<'SQL'
CREATE ROLE reeve_orleans LOGIN PASSWORD :'orleans_password';
CREATE DATABASE reeve_orleans OWNER reeve_orleans TEMPLATE template0;
SQL
