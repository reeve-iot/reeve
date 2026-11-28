#!/bin/sh
set -eu

APT_SOURCES="$(mktemp -d)"
if [ -f /etc/apt/sources.list.d/ubuntu.sources ]; then
    sed 's/^Components: .*/Components: main/' /etc/apt/sources.list.d/ubuntu.sources > "$APT_SOURCES/ubuntu.sources"
    set -- -o Dir::Etc::SourceParts="$APT_SOURCES" -o Dir::Etc::SourceList=/dev/null
fi

apt-get "$@" update
apt-get "$@" install -y --no-install-recommends libgssapi-krb5-2
rm -rf /var/lib/apt/lists/* "$APT_SOURCES"

mkdir -p /var/lib/reeve/plugins
chown -R app:app /var/lib/reeve
