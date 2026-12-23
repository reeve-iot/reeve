#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "${SCRIPT_DIR}/../.." && pwd)"
LAMP_REF="${MIRROR_REGISTRY:-127.0.0.1:${MIRROR_PORT:-5010}}/e2e/native-lamp"

work="$(mktemp -d)"
trap 'rm -rf "${work}"' EXIT

echo "==> building the native plugin"
docker build \
  --build-arg "DOTNET_SDK_IMAGE=${DOTNET_SDK_IMAGE:-$(sed -n 's/^ARG DOTNET_SDK_IMAGE=//p' "${REPO_ROOT}/backend/Dockerfile")}" \
  --build-arg "POOL_IMAGE=${E2E_POOL_IMAGE:-reeve-e2e-plugin-pool:local}" \
  --build-arg "SDK_VERSION=$(sed -n 's:.*<ReeveSdkVersion>\(.*\)</ReeveSdkVersion>.*:\1:p' "${REPO_ROOT}/Directory.Packages.props")" \
  --output "type=local,dest=${work}" "${SCRIPT_DIR}/native-plugin"

echo "==> pushing the native plugin to the mirror"
for version in 1.0.0 1.1.0; do
  (cd "${work}/${version}" && oras push --plain-http "${LAMP_REF}:${version}" \
    --annotation "e2e.public-key=$(cat "${work}/public-key")" \
    --config reeve-plugin.json:application/vnd.reeve.plugin.config.v1+json \
    layer.tar:application/vnd.reeve.plugin.layer.v1.tar)
done
