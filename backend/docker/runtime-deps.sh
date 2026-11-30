#!/bin/sh
set -eu

APT_SOURCES="$(mktemp -d)"
if [ -f /etc/apt/sources.list.d/ubuntu.sources ]; then
    sed 's/^Components: .*/Components: main/' /etc/apt/sources.list.d/ubuntu.sources > "$APT_SOURCES/ubuntu.sources"
    set -- -o Dir::Etc::SourceParts="$APT_SOURCES" -o Dir::Etc::SourceList=/dev/null
fi

# A mirror that answers 5xx for a moment (seen as "520" from security.ubuntu.com) would otherwise fail the
# whole image build, so each step retries before it gives up.
set -- -o Acquire::Retries=5 "$@"
retry() {
    attempt=1
    until "$@"; do
        if [ "$attempt" -ge 5 ]; then
            return 1
        fi
        echo "runtime-deps: '$*' failed (attempt $attempt); retrying in $((attempt * 10)) s" >&2
        sleep $((attempt * 10))
        attempt=$((attempt + 1))
    done
}

retry apt-get "$@" update
retry apt-get "$@" install -y --no-install-recommends libgssapi-krb5-2
rm -rf /var/lib/apt/lists/* "$APT_SOURCES"

mkdir -p /var/lib/reeve/plugins
chown -R app:app /var/lib/reeve
