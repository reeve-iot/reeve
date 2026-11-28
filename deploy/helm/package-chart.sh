#!/bin/sh
# Packages the chart for a release tag (v1.2.3): chart version and appVersion become 1.2.3. The image tags in
# values.yaml stay empty, so every image defaults to the appVersion and the chart version names its images.
set -eu

[ "$#" -eq 2 ] || { echo "usage: package-chart.sh TAG OUTDIR" >&2; exit 2; }
TAG="$1"
OUT="$2"
HERE="$(cd "$(dirname "$0")" && pwd)"

VERSION="${TAG#v}"
printf '%s\n' "$VERSION" | grep -Eq '^[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.-]+)?$' \
  || { echo "package-chart: $TAG is not a vX.Y.Z release tag" >&2; exit 2; }

tags="$(grep -Ec '^[[:space:]]+tag:[[:space:]]*""[[:space:]]*$' "$HERE/reeve/values.yaml" || true)"
[ "$tags" -eq 3 ] || { echo "package-chart: values.yaml must leave the three image tags empty, found $tags" >&2; exit 1; }

mkdir -p "$OUT"
helm package "$HERE/reeve" --version "$VERSION" --app-version "$VERSION" --destination "$OUT" >&2
PKG="$OUT/reeve-$VERSION.tgz"
[ -f "$PKG" ] || { echo "package-chart: $PKG was not written" >&2; exit 1; }

helm show chart "$PKG" | grep -q "^appVersion: \"\{0,1\}$VERSION\"\{0,1\}\$" \
  || { echo "package-chart: $PKG does not carry appVersion $VERSION" >&2; exit 1; }
printf '%s\n' "$PKG"
