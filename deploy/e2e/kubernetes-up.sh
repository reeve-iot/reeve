#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "${SCRIPT_DIR}/../.." && pwd)"
MANIFESTS="${SCRIPT_DIR}/kubernetes"
CLUSTER="${E2E_KIND_CLUSTER:-reeve-e2e}"
NAMESPACE="${E2E_KUBE_NAMESPACE:-reeve}"
MIRROR_CONTAINER="${MIRROR_CONTAINER:-reeve-e2e-mirror}"
MIRROR_IN_CLUSTER="${E2E_KUBE_MIRROR_REGISTRY:-${MIRROR_CONTAINER}:5000}"
BACKEND_IMAGE="${E2E_BACKEND_IMAGE:-reeve-e2e-backend:ci}"
RELEASE=reeve
DEADLINE_S="${E2E_UP_TIMEOUT_S:-600}"
INSTALL_DEADLINE_S=300

fail() { echo "ERROR: $*" >&2; exit 1; }

cluster() {
  : "${KIND_NODE_IMAGE:?KIND_NODE_IMAGE names the kind node image, with its digest}"
  cd "${REPO_ROOT}"
  [[ -d deploy/e2e/notifications-source ]] || fail "deploy/e2e/notifications-source is missing: run deploy/e2e/fetch-device-source.sh first, kind mounts it into every node"
  kind create cluster --name "${CLUSTER}" --image "${KIND_NODE_IMAGE}" --config "${MANIFESTS}/kind.yaml" --wait 180s
  kubectl wait --for=condition=Ready nodes --all --timeout=180s
  kubectl taint nodes -l node-role.kubernetes.io/control-plane node-role.kubernetes.io/control-plane-
  local tainted
  tainted="$(kubectl get nodes -o jsonpath='{range .items[*]}{.metadata.name}{" "}{.spec.taints[?(@.key=="node-role.kubernetes.io/control-plane")].key}{"\n"}{end}' | awk 'NF>1')"
  [[ -z "${tainted}" ]] || fail "a node still has the control-plane taint, so not every node schedules pods: ${tainted}"
  [[ "$(kubectl get nodes --no-headers | wc -l)" -eq 3 ]] || fail "the cluster must have three nodes"
  kubectl create namespace "${NAMESPACE}"
}

print_backend_state() {
  local pod container
  kubectl -n "${NAMESPACE}" get pods -o wide || true
  for pod in $(kubectl -n "${NAMESPACE}" get pods -l app.kubernetes.io/component=backend -o jsonpath='{.items[*].metadata.name}'); do
    for container in $(kubectl -n "${NAMESPACE}" get pod "${pod}" -o jsonpath='{.spec.initContainers[*].name} {.spec.containers[*].name}'); do
      echo "==> last lines of ${pod}/${container}"
      kubectl -n "${NAMESPACE}" logs "${pod}" -c "${container}" --tail=60 || true
      echo "==> last lines of the previous run of ${pod}/${container}"
      kubectl -n "${NAMESPACE}" logs "${pod}" -c "${container}" --previous --tail=60 || true
    done
  done
}

write_secret_file() {
  printf '%s' "$2" > "$1"
}

deploy() {
  : "${E2E_ADMIN_PASSWORD:?E2E_ADMIN_PASSWORD is the bootstrap administrator password the specs sign in with}"
  : "${E2E_POOL_IMAGE_DIGEST:?E2E_POOL_IMAGE_DIGEST is the digest push-pool-image.sh printed}"
  cd "${REPO_ROOT}"

  local nodes node networks
  nodes="$(kind get nodes --name "${CLUSTER}")"
  [[ -n "${nodes}" ]] || fail "kind cluster ${CLUSTER} has no nodes"

  networks="$(docker inspect -f '{{json .NetworkSettings.Networks}}' "${MIRROR_CONTAINER}")"
  if [[ "${networks}" != *'"kind"'* ]]; then
    docker network connect kind "${MIRROR_CONTAINER}"
  fi

  local pool_ref="${MIRROR_IN_CLUSTER}/reeve-iot/reeve-plugin-pool@${E2E_POOL_IMAGE_DIGEST}"
  for node in ${nodes}; do
    docker exec "${node}" mkdir -p "/etc/containerd/certs.d/${MIRROR_IN_CLUSTER}"
    docker exec -i "${node}" tee "/etc/containerd/certs.d/${MIRROR_IN_CLUSTER}/hosts.toml" >/dev/null <<TOML
server = "http://${MIRROR_IN_CLUSTER}"

[host."http://${MIRROR_IN_CLUSTER}"]
  capabilities = ["pull", "resolve"]
TOML
    docker exec "${node}" crictl pull "${pool_ref}" >/dev/null \
      || fail "containerd on ${node} cannot pull ${pool_ref}: either it does not read /etc/containerd/certs.d/${MIRROR_IN_CLUSTER}/hosts.toml or the mirror container ${MIRROR_CONTAINER} is not reachable on the kind network"
  done

  kind load docker-image "${BACKEND_IMAGE}" --name "${CLUSTER}"

  secrets="$(mktemp -d)"
  trap 'rm -rf "${secrets}"' EXIT
  umask 077
  openssl rand -base64 64 | tr -d '\n' > "${secrets}/jwt-signing-key"
  openssl rand -base64 64 | tr -d '\n' > "${secrets}/oidc-state-signing-key"
  write_secret_file "${secrets}/bootstrap-admin-password" "${E2E_ADMIN_PASSWORD}"
  openssl rand -hex 16 | tr -d '\n' > "${secrets}/db-password"
  kubectl -n "${NAMESPACE}" create secret generic reeve-app-secrets \
    --from-file=jwt-signing-key="${secrets}/jwt-signing-key" \
    --from-file=oidc-state-signing-key="${secrets}/oidc-state-signing-key" \
    --from-file=bootstrap-admin-password="${secrets}/bootstrap-admin-password"
  kubectl -n "${NAMESPACE}" create secret generic reeve-db --from-file=password="${secrets}/db-password"

  kubectl -n "${NAMESPACE}" apply -f "${MANIFESTS}/timescaledb.yaml" -f "${MANIFESTS}/mailhog.yaml" -f "${MANIFESTS}/runner-service.yaml"
  kubectl -n "${NAMESPACE}" rollout status deployment/timescaledb --timeout="${DEADLINE_S}s"

  local values="${secrets}/values-dynamic.yaml"
  cat > "${values}" <<YAML
backend:
  extraEnv:
    - name: Plugins__PluginsDirectory
      value: /app/plugins/e2e-notifications-source
    - name: Repositories__AllowedHosts__0
      value: ${MIRROR_CONTAINER}
    - name: Repositories__AllowedHosts__1
      value: ${MIRROR_IN_CLUSTER}
    - name: Repositories__PlainHttpRegistries__0
      value: ${MIRROR_IN_CLUSTER}
    - name: Workloads__ProductImages__Components__plugin-pool__Ref
      value: ghcr.io/reeve-iot/reeve-plugin-pool
    - name: Workloads__ProductImages__Components__plugin-pool__Digest
      value: ${E2E_POOL_IMAGE_DIGEST}
YAML
  local image_repository="${BACKEND_IMAGE%:*}" image_tag="${BACKEND_IMAGE##*:}"
  helm install "${RELEASE}" "${REPO_ROOT}/deploy/helm/reeve" --namespace "${NAMESPACE}" \
    -f "${MANIFESTS}/values.yaml" -f "${values}" \
    --set-string "image.backend.repository=${image_repository}" --set-string "image.backend.tag=${image_tag}" \
    --wait --timeout "${INSTALL_DEADLINE_S}s" || {
      print_backend_state >&2
      fail "helm install did not succeed within ${INSTALL_DEADLINE_S} seconds; the pods and the backend's last log lines are above"
    }

  local pod
  pod="$(kubectl -n "${NAMESPACE}" get pods -l app.kubernetes.io/component=backend -o jsonpath='{.items[0].metadata.name}')"
  kubectl -n "${NAMESPACE}" exec "${pod}" -- getent hosts "${MIRROR_CONTAINER}" >/dev/null \
    || fail "the backend pod ${pod} cannot resolve ${MIRROR_CONTAINER}: pod DNS does not reach Docker's resolver, so plugin installs from the mirror cannot work"

  local deadline=$((SECONDS + DEADLINE_S))
  until curl -sf -o /dev/null -m 5 "http://127.0.0.1:5000/api/auth/login-options"; do
    (( SECONDS < deadline )) || fail "the backend does not answer on 127.0.0.1:5000 through the NodePort e2e-backend-runner after ${DEADLINE_S} seconds"
    sleep 3
  done
  echo "==> kubernetes stack up: backend on 127.0.0.1:5000, mailhog on 127.0.0.1:8025"
}

case "${1:-}" in
  cluster) cluster ;;
  deploy) deploy ;;
  *) echo "usage: kubernetes-up.sh cluster|deploy" >&2; exit 2 ;;
esac
