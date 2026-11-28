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
  verify-backup.sh --input PATH [--env-file PATH]

Restores a backup to a temporary database, performs sanity checks, then cleans up.
Useful for validating backup integrity without affecting production.

Options:
  --input PATH      Backup file path (.sql or .sql.gz) - REQUIRED
  --env-file PATH   Path to .env file (default: deploy/.env)
  -h, --help        Show this help

Examples:
  ./deploy/scripts/verify-backup.sh --input deploy/backups/reeve-20260428-120000.sql.gz
  ./deploy/scripts/verify-backup.sh --input /mnt/backups/prod-export.sql.gz --env-file .env.prod
EOF
}

require_command() {
  local cmd="$1"
  if ! command -v "$cmd" >/dev/null 2>&1; then
    echo "Error: required command not found: ${cmd}" >&2
    exit 1
  fi
}

ENV_FILE="$DEFAULT_ENV_FILE"
INPUT_PATH=""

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

if [[ -f "$ENV_FILE" ]]; then
  set -a
  source "$ENV_FILE"
  set +a
fi

load_postgres_password_file "$DEPLOY_DIR"

POSTGRES_USER="${POSTGRES_USER:-postgres}"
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

prompt_if_empty POSTGRES_USER "PostgreSQL user (POSTGRES_USER)"
prompt_if_empty POSTGRES_PASSWORD "PostgreSQL password (POSTGRES_PASSWORD)" true
if [[ -z "$TIMESCALEDB_CONTAINER" ]]; then
  TIMESCALEDB_CONTAINER="$DEFAULT_CONTAINER_NAME"
fi
prompt_if_empty TIMESCALEDB_CONTAINER "TimescaleDB container name"

test_db_suffix=$(date +%s)_$$
test_db="verify_${test_db_suffix}"

echo "=========================================="
echo "Backup Verification"
echo "=========================================="
echo "Input backup: ${INPUT_PATH}"
echo "Temporary database: ${test_db}"
echo "Container: ${TIMESCALEDB_CONTAINER}"
echo ""

echo "[1/4] Checking if container is running..."
if ! docker inspect --format '{{.State.Running}}' "$TIMESCALEDB_CONTAINER" 2>/dev/null | grep -q true; then
  echo "Error: TimescaleDB container is not running: ${TIMESCALEDB_CONTAINER}" >&2
  exit 1
fi
echo "✓ Container is running"
echo ""

echo "[2/4] Waiting for database to be ready..."
if ! timeout 30 bash -c "until docker exec $TIMESCALEDB_CONTAINER pg_isready -U $POSTGRES_USER > /dev/null 2>&1; do sleep 1; done"; then
  echo "Error: database did not become ready" >&2
  exit 1
fi
echo "✓ Database is ready"
echo ""

read_backup() {
  if [[ "$INPUT_PATH" == *.gz ]]; then
    gzip -dc "$INPUT_PATH"
  else
    cat "$INPUT_PATH"
  fi
}

echo "[3/4] Reading the backup, creating and restoring to temporary database..."
if ! backup_facts="$(read_backup | awk '
    NR == 1 && /^-- timescaledb_version: [0-9][0-9.]*$/ { print "version " $3 }
    /^\\connect / { connect = 1 }
    /^-- PostgreSQL database dump complete$/ { complete = 1 }
    END { if (connect) print "connect"; if (complete) print "complete" }
  ')"; then
  echo "Error: the backup cannot be read to the end (corrupt or truncated): ${INPUT_PATH}" >&2
  exit 1
fi
if ! grep -qx complete <<< "$backup_facts"; then
  echo "Error: the backup ends before pg_dump's completion line (truncated): ${INPUT_PATH}" >&2
  exit 1
fi
if ! grep -qx connect <<< "$backup_facts"; then
  echo "Error: the backup has no \\connect line, so restore-db.sh cannot restore it in TimescaleDB's restoring mode: ${INPUT_PATH}" >&2
  exit 1
fi
timescaledb_version="$(sed -n 's/^version //p' <<< "$backup_facts")"
echo "  Backup read to the end; TimescaleDB extension version: ${timescaledb_version:-not recorded}"
if [[ -z "$timescaledb_version" ]]; then
  echo "Warning: the backup does not record its TimescaleDB version; the server's default version is created." >&2
fi

temp_create_err=$(mktemp)
if ! docker exec -e PGPASSWORD="$POSTGRES_PASSWORD" "$TIMESCALEDB_CONTAINER" \
  psql -U "$POSTGRES_USER" -d postgres -c "CREATE DATABASE \"${test_db}\" TEMPLATE template0;" 2>"$temp_create_err" > /dev/null; then
  echo "Error: failed to create temporary database" >&2
  cat "$temp_create_err" >&2
  rm -f "$temp_create_err"
  exit 1
fi
rm -f "$temp_create_err"
echo "  Created temporary database: ${test_db}"

restore_err=$(mktemp)
if ! {
    echo "CREATE EXTENSION IF NOT EXISTS timescaledb WITH SCHEMA public${timescaledb_version:+ VERSION '${timescaledb_version}'};"
    echo "SELECT public.timescaledb_pre_restore();"
    read_backup | grep -v -E "^(CREATE DATABASE|DROP DATABASE|ALTER DATABASE|COMMENT ON DATABASE|\\\\connect|\\\\c )" || exit 1
    echo "SELECT public.timescaledb_post_restore();"
  } | docker exec -i -e PGPASSWORD="$POSTGRES_PASSWORD" "$TIMESCALEDB_CONTAINER" \
      psql -U "$POSTGRES_USER" -d "$test_db" --set ON_ERROR_STOP=1 2>"$restore_err" > /dev/null; then
  echo "Error: restore failed" >&2
  cat "$restore_err" >&2
  rm -f "$restore_err"
  docker exec -e PGPASSWORD="$POSTGRES_PASSWORD" "$TIMESCALEDB_CONTAINER" \
    psql -U "$POSTGRES_USER" -d postgres -c "DROP DATABASE IF EXISTS \"${test_db}\" WITH (FORCE);" > /dev/null 2>&1 || true
  exit 1
fi
rm -f "$restore_err"
echo "✓ Restore completed to ${test_db}"
echo ""

echo "[4/4] Running sanity checks..."
echo "Target database name: ${test_db}"
echo ""

check_table() {
  local table="$1"
  local expect_nonempty="${2:-true}"

  local result
  result=$(docker exec -e PGPASSWORD="$POSTGRES_PASSWORD" "$TIMESCALEDB_CONTAINER" \
    psql -U "$POSTGRES_USER" -d "$test_db" -t -c "SELECT COUNT(*) FROM $table;" 2>/dev/null || echo "error")

  if [[ "$result" == "error" ]]; then
    echo "  ✗ $table: failed to query"
    return 1
  fi

  result=$(echo "$result" | tr -d ' ')

  if ! [[ "$result" =~ ^[0-9]+$ ]]; then
    echo "  ✗ $table: invalid row count"
    return 1
  fi

  if [[ "$expect_nonempty" == "true" && $result -eq 0 ]]; then
    echo "  ✗ $table: $result rows (expected > 0)"
    return 1
  fi

  echo "  ✓ $table: $result rows"
  return 0
}

checks_passed=0
checks_failed=0

for table in "core.logical_devices" "automation.automations"; do
  if check_table "$table" false; then
    ((++checks_passed)) || true
  else
    ((++checks_failed)) || true
  fi
done

for table in "auth.users" "auth.roles"; do
  if check_table "$table" true; then
    ((++checks_passed)) || true
  else
    ((++checks_failed)) || true
  fi
done

echo ""

if [[ $checks_failed -eq 0 ]]; then
  echo "=========================================="
  echo "✓ VERIFICATION PASSED"
  echo "=========================================="
  echo ""
  echo "Backup is valid and contains expected tables."
  echo ""

  echo "Cleaning up temporary database..."
  docker exec -e PGPASSWORD="$POSTGRES_PASSWORD" "$TIMESCALEDB_CONTAINER" \
    psql -U "$POSTGRES_USER" -d postgres -c "DROP DATABASE IF EXISTS \"${test_db}\" WITH (FORCE);" > /dev/null 2>&1 || true
  echo "✓ Temporary database dropped"

  exit 0
else
  echo "=========================================="
  echo "✗ VERIFICATION FAILED"
  echo "=========================================="
  echo ""
  echo "Backup validation failed ($checks_failed checks failed)."
  echo "Temporary database ${test_db} has been left for investigation."
  echo ""
  echo "To manually inspect:"
  echo "  psql -h localhost -U $POSTGRES_USER -d $test_db"
  echo ""
  echo "To clean up:"
  echo "  docker exec $TIMESCALEDB_CONTAINER psql -U $POSTGRES_USER -d postgres -c \"DROP DATABASE IF EXISTS \\\"${test_db}\\\" WITH (FORCE);\""
  echo ""
  exit 1
fi
