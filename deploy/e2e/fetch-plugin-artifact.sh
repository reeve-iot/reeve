#!/usr/bin/env bash
set -euo pipefail

PLUGIN_REPO="${1:?usage: fetch-plugin-artifact.sh <repo> <version> <target-dir> <expected-file>}"
PLUGIN_VERSION="${2:?missing version}"
TARGET_DIR="${3:?missing target dir}"
EXPECTED_FILE="${4:?missing expected file}"

REGISTRY="${REGISTRY:-ghcr.io}"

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

MANIFEST="$(curl -sf -H "Authorization: Bearer ${BEARER}" \
  -H "Accept: application/vnd.oci.image.manifest.v1+json, application/vnd.docker.distribution.manifest.v2+json" \
  "https://${REGISTRY}/v2/${PLUGIN_REPO}/manifests/${PLUGIN_VERSION}")" \
  || fail "no manifest for ${PLUGIN_REPO}:${PLUGIN_VERSION} — was the tag published?"

LAYER_DIGEST="$(printf '%s' "${MANIFEST}" | sed -n 's/.*"layers":\[{[^}]*"digest":"\([^"]*\)".*/\1/p')"
case "${LAYER_DIGEST}" in
  sha256:*) ;;
  *) fail "could not read a layer digest out of the ${PLUGIN_VERSION} manifest (got '${LAYER_DIGEST}') — has the manifest shape changed?" ;;
esac

if [[ -z "${FORCE:-}" ]] && [[ -f "${STAMP}" ]] && [[ "$(cat "${STAMP}")" = "${LAYER_DIGEST}" ]]; then
  echo "    already present (${LAYER_DIGEST}) — skipping download"
  exit 0
fi

TMP="$(mktemp -d)"
trap 'rm -rf "${TMP}"' EXIT
curl -sfL -H "Authorization: Bearer ${BEARER}" \
  "https://${REGISTRY}/v2/${PLUGIN_REPO}/blobs/${LAYER_DIGEST}" -o "${TMP}/layer.tar" \
  || fail "could not download layer ${LAYER_DIGEST}"

mkdir -p "${TMP}/unpacked"
tar -xf "${TMP}/layer.tar" -C "${TMP}/unpacked"

# reeve-plugindev pack puts the assemblies under the target framework folder (net11.0/); the backend searches the
# plugin folder recursively, so the layer is copied as it is.
[[ -n "$(find "${TMP}/unpacked" -type f -name "${EXPECTED_FILE}" -print -quit)" ]] \
  || fail "the ${PLUGIN_REPO}:${PLUGIN_VERSION} layer contains no ${EXPECTED_FILE} — wrong artifact?"

rm -rf "${TARGET_DIR}"
mkdir -p "${TARGET_DIR}"
cp -r "${TMP}/unpacked/." "${TARGET_DIR}/"
printf '%s' "${LAYER_DIGEST}" > "${STAMP}"

echo "    installed $(find "${TARGET_DIR}" -type f ! -name '.fetched-digest' | wc -l) files into ${TARGET_DIR} (${LAYER_DIGEST})"
