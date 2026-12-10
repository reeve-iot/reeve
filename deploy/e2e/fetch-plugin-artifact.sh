#!/usr/bin/env bash
set -euo pipefail

PLUGIN_REPO="${1:?usage: fetch-plugin-artifact.sh <repo> <version> <target-dir> <expected-file>}"
PLUGIN_VERSION="${2:?missing version}"
TARGET_DIR="${3:?missing target dir}"
EXPECTED_FILE="${4:?missing expected file}"

REGISTRY="${REGISTRY:-ghcr.io}"

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "${SCRIPT_DIR}/../.." && pwd)"

STAMP="${TARGET_DIR}/.fetched-digest"

fail() { echo "ERROR: $*" >&2; exit 1; }

CURL_AUTH=()
CRED_SOURCE="anonymous"
if [[ -n "${REEVE_REGISTRY_TOKEN:-}" ]]; then
  CURL_AUTH=(-u "${REEVE_REGISTRY_USER:-reeve}:${REEVE_REGISTRY_TOKEN}")
  CRED_SOURCE="REEVE_REGISTRY_TOKEN"
elif [[ -n "${GITHUB_TOKEN:-}" ]]; then
  CURL_AUTH=(-u "${GITHUB_ACTOR:-reeve}:${GITHUB_TOKEN}")
  CRED_SOURCE="GITHUB_TOKEN"
fi

echo "==> plugin artifact: ${PLUGIN_REPO}:${PLUGIN_VERSION} -> ${TARGET_DIR} (auth: ${CRED_SOURCE})"

BEARER="$(curl -sf ${CURL_AUTH[@]+"${CURL_AUTH[@]}"} \
  "https://${REGISTRY}/token?service=${REGISTRY}&scope=repository:${PLUGIN_REPO}:pull" \
  | sed -n 's/.*"token":"\([^"]*\)".*/\1/p')"
[[ -n "${BEARER}" ]] || fail "the registry issued no token for ${PLUGIN_REPO} — is the repository public, or are the credentials valid for ${REGISTRY}?"

TMP="$(mktemp -d)"
trap 'rm -rf "${TMP}"' EXIT

curl -sf -H "Authorization: Bearer ${BEARER}" \
  -H "Accept: application/vnd.oci.image.manifest.v1+json, application/vnd.docker.distribution.manifest.v2+json" \
  "https://${REGISTRY}/v2/${PLUGIN_REPO}/manifests/${PLUGIN_VERSION}" -o "${TMP}/manifest.json" \
  || fail "no manifest for ${PLUGIN_REPO}:${PLUGIN_VERSION} — was the tag published?"
MANIFEST="$(cat "${TMP}/manifest.json")"
MANIFEST_DIGEST="sha256:$(sha256sum "${TMP}/manifest.json" | cut -d' ' -f1)"

LAYER_DIGEST="$(printf '%s' "${MANIFEST}" | sed -n 's/.*"layers":\[{[^}]*"digest":"\([^"]*\)".*/\1/p')"
case "${LAYER_DIGEST}" in
  sha256:*) ;;
  *) fail "could not read a layer digest out of the ${PLUGIN_VERSION} manifest (got '${LAYER_DIGEST}') — has the manifest shape changed?" ;;
esac

CONFIG_DIGEST="$(printf '%s' "${MANIFEST}" | tr -d ' \n' | sed -n 's/.*"config":{[^}]*"digest":"\([^"]*\)".*/\1/p')"
case "${CONFIG_DIGEST}" in
  sha256:*) ;;
  *) fail "could not read a config digest out of the ${PLUGIN_VERSION} manifest (got '${CONFIG_DIGEST}') — has the manifest shape changed?" ;;
esac

if [[ -z "${FORCE:-}" ]] && [[ -f "${STAMP}" ]] && [[ "$(cat "${STAMP}")" = "${MANIFEST_DIGEST}" ]]; then
  echo "    already present (${MANIFEST_DIGEST}) — skipping download"
  exit 0
fi

curl -sfL --proto '=https' --proto-redir '=https' -H "Authorization: Bearer ${BEARER}" \
  "https://${REGISTRY}/v2/${PLUGIN_REPO}/blobs/${LAYER_DIGEST}" -o "${TMP}/layer.tar" \
  || fail "could not download layer ${LAYER_DIGEST}"

mkdir -p "${TMP}/unpacked"
tar -xf "${TMP}/layer.tar" -C "${TMP}/unpacked"

curl -sfL --proto '=https' --proto-redir '=https' -H "Authorization: Bearer ${BEARER}" \
  "https://${REGISTRY}/v2/${PLUGIN_REPO}/blobs/${CONFIG_DIGEST}" -o "${TMP}/unpacked/reeve-plugin.json" \
  || fail "could not download config ${CONFIG_DIGEST}"

# reeve-plugindev pack puts the assemblies under the target framework folder (net11.0/); the backend searches the
# plugin folder recursively, so the layer is copied as it is.
[[ -n "$(find "${TMP}/unpacked" -type f -name "${EXPECTED_FILE}" -print -quit)" ]] \
  || fail "the ${PLUGIN_REPO}:${PLUGIN_VERSION} layer contains no ${EXPECTED_FILE} — wrong artifact?"

command -v dotnet >/dev/null || fail "dotnet is required to declare the plugin"
command -v jq >/dev/null || fail "jq is required to declare the plugin"
SDK_VERSION="$(sed -n 's:.*<ReeveSdkVersion>\(.*\)</ReeveSdkVersion>.*:\1:p' "${SCRIPT_DIR}/../../Directory.Packages.props")"
[[ -n "${SDK_VERSION}" ]] || fail "ReeveSdkVersion is not set in Directory.Packages.props"
dotnet tool install Reeve.PluginDev --version "${SDK_VERSION}" --tool-path "${TMP}/plugindev" --add-source https://api.nuget.org/v3/index.json >"${TMP}/tool-install.log" 2>&1 \
  || { tail -30 "${TMP}/tool-install.log" >&2; fail "Reeve.PluginDev ${SDK_VERSION} did not install"; }
BEFORE_DECLARE="$(jq -cS . "${TMP}/unpacked/reeve-plugin.json")"
"${TMP}/plugindev/reeve-plugindev" declare --manifest "${TMP}/unpacked/reeve-plugin.json" \
  || fail "declare refused ${PLUGIN_REPO}:${PLUGIN_VERSION}"
if [[ "$(jq -cS . "${TMP}/unpacked/reeve-plugin.json")" != "${BEFORE_DECLARE}" ]] \
  && jq -e '[.. | objects | .signature? | strings] | length > 0' "${TMP}/unpacked/reeve-plugin.json" >/dev/null; then
  fail "declare changed the signed manifest of ${PLUGIN_REPO}:${PLUGIN_VERSION}; the signature covers the manifest, so the release must already carry its declared block"
fi

SCHEMA_VERSION="$(jq -r '.declared.schemaVersion // empty' "${TMP}/unpacked/reeve-plugin.json")"
[[ -n "${SCHEMA_VERSION}" ]] || fail "declare left no declared.schemaVersion in the manifest of ${PLUGIN_REPO}:${PLUGIN_VERSION}"
jq -c '{declared: {schemaVersion: .declared.schemaVersion}}' "${TMP}/unpacked/reeve-plugin.json"

rm -rf "${TARGET_DIR}"
mkdir -p "${TARGET_DIR}"
cp -r "${TMP}/unpacked/." "${TARGET_DIR}/"
printf '%s' "${MANIFEST_DIGEST}" > "${STAMP}"

echo "    installed $(find "${TARGET_DIR}" -type f ! -name '.fetched-digest' | wc -l) files into ${TARGET_DIR} (${MANIFEST_DIGEST})"
