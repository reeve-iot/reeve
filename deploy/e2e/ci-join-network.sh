#!/usr/bin/env bash
set -euo pipefail

NETWORK="${1:?usage: ci-join-network.sh <network-name> [alias]}"
ALIAS="${2:-e2e-runner}"

resolve_self_cid() {
  local cid=''

  cid="$(grep -oE '[0-9a-f]{64}' /proc/self/cgroup 2>/dev/null | head -n1 || true)"

  if [[ -z "$cid" ]]; then
    cid="$(grep -oE '[0-9a-f]{64}' /proc/self/mountinfo 2>/dev/null | head -n1 || true)"
  fi

  if [[ -z "$cid" ]]; then
    cid="$(hostname)"
  fi

  printf '%s' "$cid"
}

SELF_CID="$(resolve_self_cid)"

if ! docker inspect "$SELF_CID" >/dev/null 2>&1; then
  echo "=================================================================="
  echo "Could not identify this job's own container (tried /proc/self/cgroup,"
  echo "/proc/self/mountinfo and \`hostname\`; best guess was '$SELF_CID',"
  echo "which the Docker daemon does not know)."
  echo
  echo "The job has to run inside a container the daemon can see so that it"
  echo "can join the stack network and reach the backend by container name."
  echo "=================================================================="
  exit 1
fi

ATTACHED_NETWORKS="$(docker inspect -f '{{range $n, $_ := .NetworkSettings.Networks}}{{$n}}{{"\n"}}{{end}}' "$SELF_CID")"
if grep -qx "$NETWORK" <<<"$ATTACHED_NETWORKS"; then
  echo "==> job container $SELF_CID is already on network $NETWORK"
  exit 0
fi

echo "==> attaching job container $SELF_CID to network $NETWORK as '$ALIAS'"
docker network connect --alias "$ALIAS" "$NETWORK" "$SELF_CID"
echo "    attached"
