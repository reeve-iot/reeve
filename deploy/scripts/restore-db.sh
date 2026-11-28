#!/usr/bin/env bash

set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
DEPLOY_DIR="$(cd "${SCRIPT_DIR}/.." && pwd)"
# shellcheck source=lib/db-common.sh
source "${SCRIPT_DIR}/lib/db-common.sh"
DEFAULT_ENV_FILE="${DEPLOY_DIR}/.env"

usage() {
  cat <<'EOF'
Usage:
  restore-db.sh --input PATH [--env-file PATH] [--dry-run]

Options:
  --input PATH      Backup file path (.sql or .sql.gz)
  --env-file PATH   Path to .env file (default: deploy/.env)
  --dry-run         Validate backup file and target DB connection without writing
                    (opt-in pre-flight; without it the script restores for real).
                    Needs POSTGRES_USER and POSTGRES_PASSWORD (env file,
                    environment or deploy/secrets/postgres-password) and a
                    running TimescaleDB container; without credentials it exits 2.
                    Reads the whole backup (refuses a corrupt or truncated one),
                    then runs pg_dump --schema-only against the target DB
                    (connection check) and refuses a backup whose TimescaleDB
                    version the target server does not provide.
  -h, --help        Show this help

Exit codes (--dry-run mode):
  0   Dry-run pre-flight passed (backup readable + target DB connectable)
  1   Backup file error (corrupt, truncated, or not taken with backup-db.sh),
      or the target server lacks the backup's TimescaleDB version
  2   Target DB connection error (pg_dump --schema-only failed), missing
      credentials, or tooling missing

Examples:
  ./deploy/scripts/restore-db.sh --input deploy/backups/reeve-20260428-120000.sql.gz
  ./deploy/scripts/restore-db.sh --input deploy/backups/reeve.sql
  ./deploy/scripts/restore-db.sh --input deploy/backups/reeve.sql.gz --dry-run
EOF
}

require_command() {
  local cmd="$1"
  if ! command -v "$cmd" >/dev/null 2>&1; then
    echo "Error: required command not found: ${cmd}" >&2
    if [[ "$DRY_RUN" -eq 1 ]]; then
      exit 2
    fi
    exit 1
  fi
}

ENV_FILE="$DEFAULT_ENV_FILE"
INPUT_PATH=""
DRY_RUN=0

while [[ $# -gt 0 ]]; do
  case "$1" in
    --env-file)
      ENV_FILE="$2"
      shift 2
      ;;
    --input)
      INPUT_PATH="$2"
      shift 2
      ;;
    --dry-run)
      DRY_RUN=1
      shift
      ;;
    -h|--help)
      usage
      exit 0
      ;;
    *)
      echo "Unknown argument: $1" >&2
      usage
      exit 1
      ;;
  esac
done

if [[ -z "$INPUT_PATH" ]]; then
  echo "Error: --input is required." >&2
  usage
  exit 1
fi

if [[ ! -f "$INPUT_PATH" ]]; then
  echo "Error: backup file not found: ${INPUT_PATH}" >&2
  exit 1
fi

require_command docker

if [[ "$INPUT_PATH" == *.gz ]]; then
  require_command gzip
fi

read_backup() {
  if [[ "$INPUT_PATH" == *.gz ]]; then
    gzip -dc "$INPUT_PATH"
  else
    cat "$INPUT_PATH"
  fi
}

inspect_backup() {
  if ! backup_facts="$(read_backup | awk '
      NR == 1 && /^-- timescaledb_version: [0-9][0-9.]*$/ { print "version " $3 }
      /^\\connect / { connect = 1 }
      !database && /^CREATE DATABASE / { database = $3; gsub(/"/, "", database) }
      /^-- PostgreSQL database dump complete$/ { complete = 1 }
      END { if (connect) print "connect"; if (complete) print "complete"; if (database) print "database " database }
    ')"; then
    echo "Error: the backup cannot be read to the end (corrupt or truncated): ${INPUT_PATH}. Nothing was restored." >&2
    exit 1
  fi
  if ! grep -qx complete <<< "$backup_facts"; then
    echo "Error: the backup ends before pg_dump's completion line (truncated): ${INPUT_PATH}. Nothing was restored." >&2
    exit 1
  fi
  if ! grep -qx connect <<< "$backup_facts"; then
    echo "Error: the backup has no \\connect line, so it was not taken with backup-db.sh (pg_dump --create) and cannot be restored in TimescaleDB's restoring mode. Nothing was restored." >&2
    exit 1
  fi
  timescaledb_version="$(sed -n 's/^version //p' <<< "$backup_facts")"
  restored_database="$(sed -n 's/^database //p' <<< "$backup_facts")"
}

refuse_unavailable_extension_version() {
  if [[ -z "$timescaledb_version" ]]; then
    return
  fi
  available_versions="$(docker exec -e PGPASSWORD="$POSTGRES_PASSWORD" "$TIMESCALEDB_CONTAINER" \
    psql -U "$POSTGRES_USER" -d postgres -At -c "SELECT string_agg(version, ' ' ORDER BY version) FROM pg_available_extension_versions WHERE name = 'timescaledb'")"
  if [[ " ${available_versions} " != *" ${timescaledb_version} "* ]]; then
    echo "Error: the backup needs TimescaleDB ${timescaledb_version}, which this server does not provide (it offers: ${available_versions:-none})." >&2
    echo "Restore on an image that provides ${timescaledb_version}, then move to the newer image and run ALTER EXTENSION timescaledb UPDATE. Nothing was restored." >&2
    exit 1
  fi
}

if [[ -f "$ENV_FILE" ]]; then
  set -a
  # shellcheck disable=SC1090
  source "$ENV_FILE"
  set +a
fi

load_postgres_password_file "$DEPLOY_DIR"

POSTGRES_USER="${POSTGRES_USER:-}"
POSTGRES_PASSWORD="${POSTGRES_PASSWORD:-}"
TIMESCALEDB_CONTAINER="${TIMESCALEDB_CONTAINER:-${POSTGRES_CONTAINER_NAME:-}}"
COMPOSE_PROJECT="${COMPOSE_PROJECT_NAME:-deploy}"
DEFAULT_CONTAINER_NAME="${COMPOSE_PROJECT}-timescaledb-1"

if [[ -z "$TIMESCALEDB_CONTAINER" ]] && command -v docker >/dev/null 2>&1; then
  compose_container_id="$(docker compose -p "$COMPOSE_PROJECT" -f "${DEPLOY_DIR}/docker-compose.yml" --env-file "$ENV_FILE" ps -q timescaledb 2>/dev/null || true)"
  if [[ -n "$compose_container_id" ]]; then
    TIMESCALEDB_CONTAINER="$compose_container_id"
  fi
fi

if [[ "$DRY_RUN" -eq 1 ]]; then
  if [[ -z "$TIMESCALEDB_CONTAINER" ]]; then
    TIMESCALEDB_CONTAINER="$DEFAULT_CONTAINER_NAME"
  fi

  echo "╔══════════════════════════════════════════════════╗"
  echo "║  [DRY-RUN]  restore-db pre-flight — no DB write  ║"
  echo "╚══════════════════════════════════════════════════╝"
  echo ""
  echo "DRY-RUN: --dry-run is opt-in; without it the script restores for real."
  echo ""

  echo "--- reading the whole backup ---"
  inspect_backup
  echo "  Backup readable to the end; TimescaleDB extension version: ${timescaledb_version:-not recorded}"
  echo "--------------------------------"
  echo ""

  if [[ -z "$POSTGRES_USER" ]] || [[ -z "$POSTGRES_PASSWORD" ]]; then
    echo "Error: POSTGRES_USER and POSTGRES_PASSWORD (or deploy/secrets/postgres-password) are required: without them --dry-run cannot check the target database." >&2
    echo "  Set them in the env file or the environment." >&2
    exit 2
  fi
  echo "--- pg_dump --schema-only (target DB connection check) ---"
  if docker exec -e PGPASSWORD="$POSTGRES_PASSWORD" "$TIMESCALEDB_CONTAINER" \
      pg_dump -U "$POSTGRES_USER" --schema-only -d postgres >/dev/null 2>&1; then
    echo "  Target DB connection: OK"
  else
    echo "Error: pg_dump --schema-only failed — cannot connect to target DB or container not running." >&2
    exit 2
  fi
  refuse_unavailable_extension_version
  if [[ -n "$timescaledb_version" ]]; then
    echo "  Target server provides TimescaleDB ${timescaledb_version}: OK"
  fi
  echo "----------------------------------------------------------"

  echo ""
  echo "DRY-RUN complete. No data written."
  exit 0
fi

prompt_if_empty POSTGRES_USER "PostgreSQL user (POSTGRES_USER)"
prompt_if_empty POSTGRES_PASSWORD "PostgreSQL password (POSTGRES_PASSWORD)" true
if [[ -z "$TIMESCALEDB_CONTAINER" ]]; then
  TIMESCALEDB_CONTAINER="$DEFAULT_CONTAINER_NAME"
fi
prompt_if_empty TIMESCALEDB_CONTAINER "TimescaleDB container name"

echo "Restoring backup from: ${INPUT_PATH}"
echo "Target container: ${TIMESCALEDB_CONTAINER}"

inspect_backup
echo "TimescaleDB extension version of the backup: ${timescaledb_version:-not recorded}"
if [[ -n "${POSTGRES_DB:-}" && -n "$restored_database" && "$POSTGRES_DB" != "$restored_database" ]]; then
  echo "Warning: the backup recreates ${restored_database}, not ${POSTGRES_DB} from the env file; point the backend at ${restored_database} or rename it afterwards." >&2
fi
refuse_unavailable_extension_version
create_extension="CREATE EXTENSION IF NOT EXISTS timescaledb WITH SCHEMA public${timescaledb_version:+ VERSION '${timescaledb_version}'};"

in_restoring_mode() {
  awk -v create_extension="$create_extension" '
    { print }
    !entered && /^\\connect / {
      print create_extension
      print "SELECT public.timescaledb_pre_restore();"
      entered = 1
    }
    END { print "SELECT public.timescaledb_post_restore();" }
  '
}

read_backup | in_restoring_mode | docker exec -i -e PGPASSWORD="$POSTGRES_PASSWORD" "$TIMESCALEDB_CONTAINER" \
  psql -U "$POSTGRES_USER" -d postgres --set ON_ERROR_STOP=1

echo "Restore completed."
