#!/usr/bin/env bash
set -euo pipefail

FIXTURE="${1:?usage: push-probe-plugin.sh <built-fixture-directory>}"
PROBE_REF="${MIRROR_REGISTRY:-127.0.0.1:${MIRROR_PORT:-5010}}/roll/probe:1.0.0"

work="$(mktemp -d)"
trap 'rm -rf "${work}"' EXIT
cp "${FIXTURE}/reeve-plugin.json" "${work}/"
tar -C "${FIXTURE}" -cf "${work}/layer.tar" Roll.Probe.dll

echo "==> pushing the probe plugin to the mirror"
cd "${work}"
oras push --plain-http "${PROBE_REF}" \
  --config reeve-plugin.json:application/vnd.reeve.plugin.config.v1+json \
  layer.tar:application/vnd.reeve.plugin.layer.v1.tar
