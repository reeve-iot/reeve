#!/bin/sh
set -eu

OUT="${1:?usage: build.sh <out-dir>}"
SRC="$(cd "$(dirname "$0")" && pwd)"
SDK_VERSION="$(sed -n 's:.*<ReeveSdkVersion>\(.*\)</ReeveSdkVersion>.*:\1:p' "${SRC}/../../../Directory.Packages.props")"
[ -n "${SDK_VERSION}" ] || { echo "ReeveSdkVersion is not set in Directory.Packages.props" >&2; exit 1; }
BUILD="$(mktemp -d)"

dotnet tool install Reeve.PluginDev --version "${SDK_VERSION}" --tool-path "${BUILD}/plugindev" >"${BUILD}/tool.log" 2>&1 \
  || { tail -30 "${BUILD}/tool.log" >&2; echo "Reeve.PluginDev ${SDK_VERSION} did not install" >&2; exit 1; }

fixture() {
  name="$1" project="$2" template="$3" dll="$4" type_id="$5"
  shift 5
  dotnet publish "${SRC}/${project}" -c Release -o "${BUILD}/${name}" "$@" >"${BUILD}/${name}.log" 2>&1 \
    || { tail -40 "${BUILD}/${name}.log" >&2; echo "${name} did not build" >&2; exit 1; }
  mkdir -p "${OUT}/${name}"
  cp "${BUILD}/${name}/${dll}" "${OUT}/${name}/"
  sha="$(sha256sum "${OUT}/${name}/${dll}" | cut -d' ' -f1)"
  sed -e "s/__PLUGIN_TYPE_ID__/${type_id}/" -e "s/__DLL__/${dll}/" -e "s/__SDK__/${SDK_VERSION}/" -e "s/__SHA256__/${sha}/" \
    "${SRC}/${template}" >"${OUT}/${name}/reeve-plugin.json"
  "${BUILD}/plugindev/reeve-plugindev" declare --manifest "${OUT}/${name}/reeve-plugin.json"
}

fixture switch RollSwitch/RollSwitch.csproj switch.json Roll.Switch.dll roll.switch-endpoint
fixture probe RollProbe/RollProbe.csproj probe.json Roll.Probe.dll roll.probe
for n in 1 2 3; do
  fixture "echo-${n}" RollEcho/RollEcho.csproj echo.json "Roll.Echo${n}.dll" "roll.echo-${n}" "-p:RollEchoNumber=${n}"
done
