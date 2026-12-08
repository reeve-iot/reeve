#!/usr/bin/env bash
set -euo pipefail

SOURCE="${1:?usage: declare-artifact.sh <source-reference> <target-reference>}"
TARGET="${2:?missing target reference}"

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "${SCRIPT_DIR}/../.." && pwd)"

CONFIG_MEDIA_TYPE="application/vnd.reeve.plugin.config.v1+json"
LAYER_MEDIA_TYPE="application/vnd.reeve.plugin.layer.v1.tar"
ORAS_IMAGE="ghcr.io/oras-project/oras:v1.2.0"

fail() { echo "ERROR: $*" >&2; exit 1; }

for tool in jq tar dotnet sha256sum; do
  command -v "${tool}" >/dev/null || fail "${tool} is required"
done

WORK="$(mktemp -d)"
trap 'rm -rf "${WORK}"' EXIT

if command -v oras >/dev/null 2>&1; then
  oras_run() { oras "$@"; }
else
  command -v docker >/dev/null || fail "oras or docker is required"
  oras_run() {
    docker run --rm -i --network host -u "$(id -u):$(id -g)" -v "${WORK}:${WORK}" -w "${WORK}" "${ORAS_IMAGE}" "$@"
  }
fi

repository_of() {
  local reference="${1%@*}"
  if [[ "${reference##*/}" == *:* ]]; then reference="${reference%:*}"; fi
  printf '%s' "${reference}"
}

SOURCE_REPOSITORY="$(repository_of "${SOURCE}")"
TARGET_REPOSITORY="$(repository_of "${TARGET}")"
SOURCE_REGISTRY="${SOURCE%%/*}"

SOURCE_ARGS=()
if [ -n "${SOURCE_PLAIN_HTTP:-}" ]; then
  SOURCE_ARGS+=(--plain-http)
fi
REGISTRY_TOKEN="${REEVE_REGISTRY_TOKEN:-${GITHUB_TOKEN:-}}"
if [ -z "${MIRROR_USE_DOCKER_CREDS:-}" ] && [ -n "${REGISTRY_TOKEN}" ]; then
  REGISTRY_CONFIG="${WORK}/registry-config.json"
  (umask 077; printf '{"auths":{"%s":{"auth":"%s"}}}' "${SOURCE_REGISTRY}" \
    "$(printf '%s:%s' "${REEVE_REGISTRY_USER:-reeve}" "${REGISTRY_TOKEN}" | base64 -w0)" > "${REGISTRY_CONFIG}")
  SOURCE_ARGS+=(--registry-config "${REGISTRY_CONFIG}")
fi

echo "==> declaring ${SOURCE} -> ${TARGET}"

oras_run manifest fetch "${SOURCE_ARGS[@]+"${SOURCE_ARGS[@]}"}" "${SOURCE}" --output "${WORK}/manifest.json" \
  || fail "could not fetch the manifest of ${SOURCE}"

[ "$(jq -r '.config.mediaType' "${WORK}/manifest.json")" = "${CONFIG_MEDIA_TYPE}" ] \
  || fail "the config of ${SOURCE} is not ${CONFIG_MEDIA_TYPE} — is it a plugin artifact?"
[ "$(jq -r '[.layers[] | select(.mediaType == "'"${LAYER_MEDIA_TYPE}"'")] | length' "${WORK}/manifest.json")" = "1" ] \
  || fail "${SOURCE} does not hold exactly one ${LAYER_MEDIA_TYPE} layer"

CONFIG_DIGEST="$(jq -r '.config.digest' "${WORK}/manifest.json")"
LAYER_DIGEST="$(jq -r '.layers[] | select(.mediaType == "'"${LAYER_MEDIA_TYPE}"'") | .digest' "${WORK}/manifest.json")"

oras_run blob fetch "${SOURCE_ARGS[@]+"${SOURCE_ARGS[@]}"}" "${SOURCE_REPOSITORY}@${LAYER_DIGEST}" --output "${WORK}/layer.tar" \
  || fail "could not download the layer ${LAYER_DIGEST}"
oras_run blob fetch "${SOURCE_ARGS[@]+"${SOURCE_ARGS[@]}"}" "${SOURCE_REPOSITORY}@${CONFIG_DIGEST}" --output "${WORK}/config.json" \
  || fail "could not download the config ${CONFIG_DIGEST}"

ARTIFACT_DIR="${WORK}/artifact"
mkdir -p "${ARTIFACT_DIR}"
tar -xf "${WORK}/layer.tar" -C "${ARTIFACT_DIR}"
cp "${WORK}/config.json" "${ARTIFACT_DIR}/reeve-plugin.json"

SDK_VERSION="$(sed -n 's:.*<ReeveSdkVersion>\(.*\)</ReeveSdkVersion>.*:\1:p' "${SCRIPT_DIR}/../../Directory.Packages.props")"
[[ -n "${SDK_VERSION}" ]] || fail "ReeveSdkVersion is not set in Directory.Packages.props"
dotnet tool install Reeve.PluginDev --version "${SDK_VERSION}" --tool-path "${WORK}/plugindev" --add-source https://api.nuget.org/v3/index.json >"${WORK}/tool-install.log" 2>&1 \
  || { tail -30 "${WORK}/tool-install.log" >&2; fail "Reeve.PluginDev ${SDK_VERSION} did not install"; }
BEFORE_DECLARE="$(sha256sum "${ARTIFACT_DIR}/reeve-plugin.json" | cut -d' ' -f1)"
"${WORK}/plugindev/reeve-plugindev" declare --manifest "${ARTIFACT_DIR}/reeve-plugin.json"
if [ "$(sha256sum "${ARTIFACT_DIR}/reeve-plugin.json" | cut -d' ' -f1)" != "${BEFORE_DECLARE}" ] \
  && jq -e '[.. | objects | .signature? | strings] | length > 0' "${ARTIFACT_DIR}/reeve-plugin.json" >/dev/null; then
  fail "declare changed the signed manifest of ${SOURCE}; the signature covers the manifest, so the release must already carry its declared block"
fi

NEW_CONFIG="${ARTIFACT_DIR}/reeve-plugin.json"
SCHEMA_VERSION="$(jq -r '.declared.schemaVersion // empty' "${NEW_CONFIG}")"
[ -n "${SCHEMA_VERSION}" ] || fail "declare left no declared.schemaVersion in the config of ${SOURCE}"
jq -c '{declared: {schemaVersion: .declared.schemaVersion}}' "${NEW_CONFIG}"
NEW_DIGEST="sha256:$(sha256sum "${NEW_CONFIG}" | cut -d' ' -f1)"
NEW_SIZE="$(stat -c '%s' "${NEW_CONFIG}")"
cp "${NEW_CONFIG}" "${WORK}/new-config.json"

oras_run blob push --plain-http "${TARGET_REPOSITORY}@${LAYER_DIGEST}" "${WORK}/layer.tar" >/dev/null \
  || fail "could not push the layer ${LAYER_DIGEST} to ${TARGET_REPOSITORY}"
oras_run blob push --plain-http "${TARGET_REPOSITORY}@${NEW_DIGEST}" "${WORK}/new-config.json" >/dev/null \
  || fail "could not push the config ${NEW_DIGEST} to ${TARGET_REPOSITORY}"

jq --arg digest "${NEW_DIGEST}" --argjson size "${NEW_SIZE}" \
  '.config |= (del(.data) | .digest = $digest | .size = $size)' "${WORK}/manifest.json" > "${WORK}/new-manifest.json"
oras_run manifest push --plain-http --media-type "$(jq -r '.mediaType // "application/vnd.oci.image.manifest.v1+json"' "${WORK}/new-manifest.json")" \
  "${TARGET}" "${WORK}/new-manifest.json" >/dev/null \
  || fail "could not push the manifest to ${TARGET}"

echo "    pushed ${TARGET} (layer ${LAYER_DIGEST}, config ${NEW_DIGEST})"
