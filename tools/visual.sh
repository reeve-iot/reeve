#!/usr/bin/env bash

set -euo pipefail

repo="$(git -C "$(dirname "${BASH_SOURCE[0]}")" rev-parse --show-toplevel)"
cmd="${1:-}"
[[ "$cmd" == seed || "$cmd" == capture || "$cmd" == compare || "$cmd" == npm ]] || {
  echo "usage: tools/visual.sh seed|capture|compare|npm <arguments...>" >&2
  exit 2
}
shift

eval "$("$repo/tools/visual-stack.sh" env)"

version="$(grep -A1 '"node_modules/@playwright/test"' "$repo/frontend/package-lock.json" | sed -n 's/.*"version": "\([^"]*\)".*/\1/p')"
image="reeve-visual:$version"
browsers=reeve-visual-browsers

if ! docker image inspect "$image" >/dev/null 2>&1; then
  docker build -q -t "$image" --build-arg "PLAYWRIGHT_VERSION=$version" -f "$repo/tools/visual.Dockerfile" "$repo/tools" >/dev/null
fi
if ! docker volume inspect "$browsers" >/dev/null 2>&1; then
  docker volume create "$browsers" >/dev/null
  docker run --rm -v "$browsers":/pw busybox chown "$(id -u):$(id -g)" /pw
fi

args=() mounts=()
prev=
for a in "$@"; do
  if [[ "$cmd" != npm && "$prev" != --only && "$prev" != --theme && "$prev" != --viewports && "$prev" != --workers && ( "$prev" == --out || "$a" != -* ) ]]; then
    a="$(realpath -m "$a")"
    [[ "$a" == "$repo"/* ]] || { mkdir -p "$a"; mounts+=(-v "$a:$a"); }
  fi
  args+=("$a")
  prev="$a"
done

run=(npm run)
if [[ "$cmd" == npm ]]; then run=(npm); fi
[[ "$cmd" == npm ]] || run+=("visual:$cmd" --)

envs=(-e HOME=/tmp/home -e PLAYWRIGHT_BROWSERS_PATH=/pw -e npm_config_update_notifier=false)
for name in E2E_API_BASE_URL E2E_VIRTUAL_DEVICES_BASE_URL E2E_COMPOSE_NETWORK E2E_WORKLOAD_GATEWAY_URL E2E_MIRROR_REGISTRY \
  E2E_PLUGIN_OCI_REFERENCE E2E_ADMIN_PASSWORD E2E_BOOTSTRAP_NEW_PASSWORD VISUAL_PORT; do envs+=(-e "$name"); done
lockmode=-s
[[ "$cmd" != seed && "$cmd" != capture ]] || lockmode=-x
exec 8>"${XDG_RUNTIME_DIR:-/tmp}/${VISUAL_STACK}.lock"
flock "$lockmode" 8

launch='mkdir -p "$HOME" && npx playwright install chromium >&2 && exec "$@"'
container() {
  timeout --kill-after=60 "${VISUAL_TIMEOUT_MIN:-60}m" docker run --rm --init --network host --ipc=host --user "$(id -u):$(id -g)" \
    "${envs[@]}" -v "$browsers":/pw -v "$repo":"$repo" "${mounts[@]}" -w "$repo/frontend" "$image" \
    sh -c "$launch" sh "${run[@]}" "${args[@]}" 8>&-
}
container </dev/null
