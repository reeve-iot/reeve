#!/usr/bin/env bash
set -euo pipefail

DEPLOY_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
SECRET_DIR="${DEPLOY_DIR}/secrets"
mkdir -p "${SECRET_DIR}"
chmod 700 "${SECRET_DIR}"
umask 077

write_secret() {
  local file="$1" bytes="$2"
  if [[ -f "${SECRET_DIR}/${file}" ]]; then
    chmod 644 "${SECRET_DIR}/${file}"
    return 0
  fi
  openssl rand -hex "${bytes}" > "${SECRET_DIR}/${file}"
  chmod 644 "${SECRET_DIR}/${file}"
  echo "Created ${SECRET_DIR}/${file}"
}

write_secret postgres-password 32
write_secret jwt-signing-key 64
write_secret bootstrap-admin-password 32
write_secret oidc-state-signing-key 48
write_secret redis-password 32
write_secret cluster-ask-key 32
echo "Initial administrator password: ${SECRET_DIR}/bootstrap-admin-password"
