#!/bin/sh
set -eu

OUT="${1:?usage: build.sh <out-dir>}"
SRC="$(cd "$(dirname "$0")" && pwd)"
SDK_VERSION="$(sed -n 's:.*<ReeveSdkVersion>\(.*\)</ReeveSdkVersion>.*:\1:p' "${SRC}/../../../Directory.Packages.props")"
[ -n "${SDK_VERSION}" ] || { echo "ReeveSdkVersion is not set in Directory.Packages.props" >&2; exit 1; }
BUILD="$(mktemp -d)"
trap 'rm -rf "${BUILD}"' EXIT

dotnet tool install Reeve.PluginDev --version "${SDK_VERSION}" --tool-path "${BUILD}/plugindev" >"${BUILD}/tool.log" 2>&1 \
  || { tail -30 "${BUILD}/tool.log" >&2; echo "Reeve.PluginDev ${SDK_VERSION} did not install" >&2; exit 1; }
dotnet publish "${SRC}/ProbePlugin.csproj" -c Release -o "${BUILD}/probe" >"${BUILD}/probe.log" 2>&1 \
  || { tail -40 "${BUILD}/probe.log" >&2; echo "the probe plugin did not build" >&2; exit 1; }

mkdir -p "${OUT}"
cp "${BUILD}/probe/E2e.Probe.dll" "${OUT}/"
sha="$(sha256sum "${OUT}/E2e.Probe.dll" | cut -d' ' -f1)"
sed -e "s/__SDK__/${SDK_VERSION}/" -e "s/__SHA256__/${sha}/" "${SRC}/reeve-plugin.template.json" >"${OUT}/reeve-plugin.json"
"${BUILD}/plugindev/reeve-plugindev" declare --manifest "${OUT}/reeve-plugin.json"
