#!/usr/bin/env bash

set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
DEPLOY_DIR="$(cd "${SCRIPT_DIR}/.." && pwd)"
# shellcheck source=lib/db-common.sh
source "${SCRIPT_DIR}/lib/db-common.sh"
DEFAULT_ENV_FILE="${DEPLOY_DIR}/.env"
DEFAULT_OUTPUT_DIR="${DEPLOY_DIR}/backups"

usage() {
  cat <<'EOF'
Usage:
  backup-db.sh [--env-file PATH] [--output PATH]

Options:
  --env-file PATH   Path to .env file (default: deploy/.env)
  --output PATH     Output file path (.sql or .sql.gz)
  -h, --help        Show this help

Examples:
  ./deploy/scripts/backup-db.sh
  ./deploy/scripts/backup-db.sh --output deploy/backups/reeve.sql.gz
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
OUTPUT_PATH=""

while [[ $# -gt 0 ]]; do
  case "$1" in
    --env-file)
      ENV_FILE="$2"
      shift 2
      ;;
    --output)
      OUTPUT_PATH="$2"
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

require_command docker
require_command date
require_command mkdir

if [[ -f "$ENV_FILE" ]]; then
  set -a
  # shellcheck disable=SC1090
  source "$ENV_FILE"
  set +a
fi

load_postgres_password_file "$DEPLOY_DIR"

POSTGRES_DB="${POSTGRES_DB:-}"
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

prompt_if_empty POSTGRES_DB "PostgreSQL database name (POSTGRES_DB)"
prompt_if_empty POSTGRES_USER "PostgreSQL user (POSTGRES_USER)"
prompt_if_empty POSTGRES_PASSWORD "PostgreSQL password (POSTGRES_PASSWORD)" true
if [[ -z "$TIMESCALEDB_CONTAINER" ]]; then
  TIMESCALEDB_CONTAINER="$DEFAULT_CONTAINER_NAME"
fi
prompt_if_empty TIMESCALEDB_CONTAINER "TimescaleDB container name"

if [[ -z "$OUTPUT_PATH" ]]; then
  timestamp="$(date +%Y%m%d-%H%M%S)"
  OUTPUT_PATH="${DEFAULT_OUTPUT_DIR}/${POSTGRES_DB}-${timestamp}.sql.gz"
fi

mkdir -p "$(dirname "$OUTPUT_PATH")"

echo "Creating backup: ${OUTPUT_PATH}"

timescaledb_version="$(docker exec -e PGPASSWORD="$POSTGRES_PASSWORD" "$TIMESCALEDB_CONTAINER" \
  psql -U "$POSTGRES_USER" -d "$POSTGRES_DB" -At -c "SELECT extversion FROM pg_extension WHERE extname = 'timescaledb'")"

legacy_roll_table="$(docker exec -e PGPASSWORD="$POSTGRES_PASSWORD" "$TIMESCALEDB_CONTAINER" \
  psql -U "$POSTGRES_USER" -d "$POSTGRES_DB" -At -c "SELECT to_regclass('cluster.plugin_roll_turns') IS NOT NULL")"
if [[ "$legacy_roll_table" == "t" ]]; then
  echo "Error: this database still holds cluster.plugin_roll_turns, which this backup would leave out with the schema cluster. Take this backup with the release the database is on, or finish the upgrade to 1.6.0 first." >&2
  exit 1
fi

dump() {
  printf -- '-- timescaledb_version: %s\n' "$timescaledb_version"
  docker exec -e PGPASSWORD="$POSTGRES_PASSWORD" "$TIMESCALEDB_CONTAINER" \
    pg_dump -U "$POSTGRES_USER" -d "$POSTGRES_DB" --clean --if-exists --create --no-owner --no-privileges --exclude-schema=cluster
}

PARTIAL_PATH="${OUTPUT_PATH}.partial"
trap 'rm -f "$PARTIAL_PATH"' EXIT

if [[ "$OUTPUT_PATH" == *.gz ]]; then
  require_command gzip
  dump | gzip > "$PARTIAL_PATH"
else
  dump > "$PARTIAL_PATH"
fi

mv "$PARTIAL_PATH" "$OUTPUT_PATH"

echo "Backup completed."
