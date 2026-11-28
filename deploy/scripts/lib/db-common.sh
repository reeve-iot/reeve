# shellcheck shell=bash

prompt_if_empty() {
  local var_name="$1"
  local prompt="$2"
  local secret="${3:-false}"
  local value="${!var_name:-}"
  if [[ -n "$value" ]]; then
    return
  fi

  if [[ ! -t 0 ]]; then
    echo "Error: ${var_name} is not set and there is no terminal to ask on. Set it in the environment or the env file." >&2
    exit 1
  fi

  if [[ "$secret" == "true" ]]; then
    read -r -s -p "${prompt}: " value
    echo
  else
    read -r -p "${prompt}: " value
  fi
  printf -v "$var_name" '%s' "$value"
}

load_postgres_password_file() {
  local deploy_dir="$1"
  local password_file="${POSTGRES_PASSWORD_FILE:-${deploy_dir}/secrets/postgres-password}"
  if [[ -z "${POSTGRES_PASSWORD:-}" && -r "$password_file" ]]; then
    POSTGRES_PASSWORD="$(<"$password_file")"
  fi
}
