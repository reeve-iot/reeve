#!/usr/bin/env bash
set -euo pipefail

usage() {
  echo "Usage: test-upstream-python.sh [--sdk <checkout or revision of reeve-sdk>] [--image <image of the pool>]" >&2
  exit 2
}

here="$(cd "$(dirname "$0")" && pwd)"
root="$(cd "$here/../../../.." && pwd)"
repository=https://github.com/reeve-iot/reeve-sdk
revision="v$(sed -n 's:.*<ReeveSdkVersion>\(.*\)</ReeveSdkVersion>.*:\1:p' "$root/Directory.Packages.props")"
image=""
while [[ $# -gt 0 ]]; do
  [[ $# -ge 2 ]] || usage
  case "$1" in
    --sdk) if [[ -d "$2" ]]; then repository="$(cd "$2" && pwd)" revision=HEAD; else revision="$2"; fi ;;
    --image) image="$2" ;;
    *) usage ;;
  esac
  shift 2
done

case "$(uname -m)" in
  x86_64) platform=linux-x64 other=linux-arm64 ;;
  aarch64) platform=linux-arm64 other=linux-x64 ;;
  *) echo "A pool runs on x86_64 and aarch64, not on $(uname -m)." >&2; exit 1 ;;
esac

work="$(mktemp -d)"
echo "==> The builds of this run are in $work"

echo "==> Getting $revision of $repository"
git init --quiet "$work/sdk"
git -C "$work/sdk" fetch --quiet --depth 1 "$repository" "$revision"
git -C "$work/sdk" checkout --quiet FETCH_HEAD

if [[ -z "$image" ]]; then
  image=reeve-plugin-pool:upstream-python
  echo "==> Building the image of the pool"
  docker build --file "$root/backend/Dockerfile" --target plugin-pool --tag "$image" "$root"
fi

echo "==> Building the tests"
tests="$root/backend/tests/Reeve.PluginHost.Tests/Reeve.PluginHost.Tests.csproj"
dotnet build "$tests"
cp -r "$(dotnet msbuild "$tests" -getProperty:TargetDir)" "$work/tests"

echo "==> Building the launcher and the build tool"
python="$work/sdk/languages/python"
launchers="$python/dev/reeve_plugin_dev/launcher"
"$python/build-launcher.sh" "$launchers" "$platform"
cp -r "$launchers/$platform" "$launchers/$other"
uv build --wheel --out-dir "$work/tools" "$python/dev"
cp -r "$here/probe" "$work/probe"
uv add --project "$work/probe" --no-sync "$python"

for plugin in "lamp=$python/example" "probe=$work/probe"; do
  name="${plugin%%=*}" project="${plugin#*=}"
  echo "==> Building the plugin $name for $platform"
  uvx --from "$work"/tools/reeve_plugin_dev-*.whl reeve-python build --project "$project" --out "$work/build/$name"
  (
    cd "$work"
    dotnet run --project "$work/sdk/src/Reeve.PluginDev" --configuration Release -- pack --unsigned \
      --manifest "$project/reeve-plugin.json" --build "$platform=$work/build/$name/$platform" --out "$work/package/$name"
  )
  mkdir -p "$work/plugins"
  cp -r "$work/package/$name/$platform" "$work/plugins/$name"
done

chmod -R a+rX "$work"
echo "==> Running the plugins in $image"
docker run --rm --init --read-only --user 1654:1654 --cap-drop ALL --security-opt no-new-privileges \
  --volume /var/lib/reeve --env TMPDIR=/var/lib/reeve --tmpfs /tmp --env HOME=/tmp \
  --volume "$work/tests:/tests:ro" --volume "$work/plugins:/plugins:ro" --env REEVE_TEST_PYTHON_PLUGINS=/plugins \
  --workdir /tests --entrypoint dotnet "$image" \
  Reeve.PluginHost.Tests.dll -class Reeve.PluginHost.Tests.Python.UpstreamPythonTests -showLiveOutput -noColor
