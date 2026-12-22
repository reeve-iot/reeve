#!/usr/bin/env bash
set -uo pipefail

OUT="${1:?usage: collect-kubernetes-logs.sh <output-directory>}"
NAMESPACE="${E2E_KUBE_NAMESPACE:-reeve}"

mkdir -p "${OUT}/pods"
kubectl get events -A --sort-by=.lastTimestamp > "${OUT}/events.txt" 2>&1
kubectl describe pods -A > "${OUT}/describe-pods.txt" 2>&1
kubectl get pods -A -o wide > "${OUT}/pods.txt" 2>&1

for pod in $(kubectl -n "${NAMESPACE}" get pods -o jsonpath='{.items[*].metadata.name}'); do
  kubectl -n "${NAMESPACE}" logs "${pod}" --all-containers --prefix --timestamps > "${OUT}/pods/${pod}.log" 2>&1
  restarted="$(kubectl -n "${NAMESPACE}" get pod "${pod}" -o json \
    | jq -r '[.status.initContainerStatuses[]?, .status.containerStatuses[]?] | map(select(.restartCount > 0) | .name) | .[]')"
  for container in ${restarted}; do
    kubectl -n "${NAMESPACE}" logs "${pod}" -c "${container}" --previous --prefix --timestamps > "${OUT}/pods/${pod}.${container}.previous.log" 2>&1
  done
done
exit 0
