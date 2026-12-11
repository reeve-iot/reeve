#!/usr/bin/env bash
set -euo pipefail

DEPLOY_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
SECRET_DIR="${DEPLOY_DIR}/secrets"
mkdir -p "${SECRET_DIR}"
chmod 700 "${SECRET_DIR}"
umask 077

keep_existing_secret() {
  local file="$1"
  if [[ -f "${SECRET_DIR}/${file}" ]]; then
    chmod 644 "${SECRET_DIR}/${file}"
    return 0
  fi
  return 1
}

announce_secret() {
  chmod 644 "${SECRET_DIR}/$1"
  echo "Created ${SECRET_DIR}/$1"
}

write_secret() {
  local file="$1" bytes="$2"
  keep_existing_secret "${file}" && return 0
  openssl rand -hex "${bytes}" > "${SECRET_DIR}/${file}"
  announce_secret "${file}"
}

write_pool_token() {
  local file="$1"
  keep_existing_secret "${file}" && return 0
  printf 'rpt_%s\n' "$(openssl rand -base64 32 | tr '+/' '-_' | tr -d '=\n')" > "${SECRET_DIR}/${file}"
  announce_secret "${file}"
}

write_secret postgres-password 32
write_secret jwt-signing-key 64
write_secret bootstrap-admin-password 32
write_secret oidc-state-signing-key 48
write_secret redis-password 32
write_secret cluster-ask-key 32
write_pool_token default-pool-token
echo "Initial administrator password: ${SECRET_DIR}/bootstrap-admin-password"
