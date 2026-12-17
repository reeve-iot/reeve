#!/bin/sh
set -eu

psql -v ON_ERROR_STOP=1 --username "$POSTGRES_USER" --dbname postgres \
  --set orleans_password="$POSTGRES_PASSWORD" <<'SQL'
CREATE ROLE reeve_orleans LOGIN PASSWORD :'orleans_password';
CREATE DATABASE reeve_orleans OWNER reeve_orleans;
SQL
