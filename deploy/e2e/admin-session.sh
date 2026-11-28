#!/usr/bin/env bash
set -euo pipefail

API="${E2E_API_BASE_URL:-http://127.0.0.1:5000}"
USER_NAME="${E2E_ADMIN_USERNAME:-admin}"
INITIAL_PASSWORD="${E2E_ADMIN_PASSWORD:-admin123!}"
NEXT_PASSWORD="${E2E_BOOTSTRAP_NEW_PASSWORD:-ReeveE2E-Foundation!1}"
JAR="${1:-${E2E_COOKIE_JAR:-/tmp/reeve-e2e-session.jar}}"

rm -f "${JAR}"

authenticated() {
  curl -sf -o /dev/null -b "${JAR}" "${API}/api/auth/me"
}

for password in "${INITIAL_PASSWORD}" "${NEXT_PASSWORD}"; do
  body="$(curl -s -c "${JAR}" -b "${JAR}" -X POST "${API}/api/auth/login" \
    -H 'Content-Type: application/json' \
    -d "{\"userName\":\"${USER_NAME}\",\"password\":\"${password}\"}")"

  if [[ "$(jq -r '.requiresPasswordChange // false' <<<"${body}")" == "true" ]]; then
    curl -sf -o /dev/null -c "${JAR}" -b "${JAR}" -X POST "${API}/api/auth/change-bootstrap-password" \
      -H 'Content-Type: application/json' \
      -d "{\"currentPassword\":\"${password}\",\"newPassword\":\"${NEXT_PASSWORD}\"}"
  fi

  if authenticated; then
    printf '%s\n' "${JAR}"
    exit 0
  fi
done

echo "could not open an admin session on ${API} (tried the initial and the rotated password)" >&2
exit 1
