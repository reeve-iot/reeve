#!/bin/sh
set -eu

BASE_DIR="${REEVE_BASE_DIR:-/opt/reeve-base}"
APP_DIR="${REEVE_APP_DIR:-/app}"
PKG="$APP_DIR/node_modules/node-datachannel"

test -d "$PKG" || { echo "FATAL: $PKG is missing — npm ci has not run"; exit 1; }

drop_git_credential() {
    if [ -n "${GIT_CONFIG_GLOBAL:-}" ]; then
        rm -f "$GIT_CONFIG_GLOBAL"
        unset GIT_CONFIG_GLOBAL
    fi
}

if ! command -v cmake >/dev/null 2>&1; then
    echo "toolchain: installing the apt build dependencies"
    apt-get update -qq
    apt-get install -y -qq --no-install-recommends cmake g++ make git ca-certificates libssl-dev pkg-config python3
    rm -rf /var/lib/apt/lists/*
fi

cd "$APP_DIR"
npm install --no-save --no-audit --no-fund --loglevel=error cmake-js node-addon-api

LDC_URL="$(sed -n 's|.*GIT_REPOSITORY[[:space:]]*\(http[^[:space:]]*\).*|\1|p' "$PKG/CMakeLists.txt" | head -n1)"
LDC_TAG="$(sed -n 's/.*GIT_TAG[[:space:]]*"\{0,1\}\([^"[:space:]]*\)"\{0,1\}.*/\1/p' "$PKG/CMakeLists.txt" | head -n1)"
test -n "$LDC_URL" && test -n "$LDC_TAG" || {
    echo "FATAL: could not read GIT_REPOSITORY/GIT_TAG out of node-datachannel's CMakeLists.txt"; exit 1; }

HAVE_TAG="$(cat "$BASE_DIR/libdatachannel.tag" 2>/dev/null || echo none)"
if [ "$HAVE_TAG" = "$LDC_TAG" ] && [ -d "$BASE_DIR/libdatachannel-src" ]; then
    echo "libdatachannel $LDC_TAG: already fetched, nothing to clone"
else
    echo "libdatachannel $HAVE_TAG -> $LDC_TAG: cloning $LDC_URL"
    export GIT_TERMINAL_PROMPT=0
    mkdir -p "$BASE_DIR"

    if [ -n "${GITHUB_TOKEN:-}" ]; then
        GIT_CONFIG_GLOBAL="$(mktemp)"
        export GIT_CONFIG_GLOBAL
        git config --global "url.https://x-access-token:${GITHUB_TOKEN}@github.com/.insteadOf" "https://github.com/"
        echo "github: authenticating the clone"
    fi

    attempt=1
    max="${REEVE_CLONE_ATTEMPTS:-8}"
    until git -c protocol.version=0 clone --quiet --depth 1 --branch "$LDC_TAG" \
              --recurse-submodules --shallow-submodules "$LDC_URL" "$BASE_DIR/libdatachannel-src"; do
        rm -rf "$BASE_DIR/libdatachannel-src"
        if [ "$attempt" -ge "$max" ]; then
            echo "FATAL: $LDC_URL @ $LDC_TAG refused $max times."
            echo "FATAL: pass a GITHUB_TOKEN to avoid the anonymous rate limit."
            drop_git_credential
            exit 1
        fi
        delay=$((attempt * 30))
        echo "clone attempt $attempt of $max failed; retrying in ${delay}s"
        sleep "$delay"
        attempt=$((attempt + 1))
    done
    drop_git_credential

    find "$BASE_DIR/libdatachannel-src" -name .git -prune -exec rm -rf {} +
    printf '%s\n' "$LDC_TAG" > "$BASE_DIR/libdatachannel.tag"
fi

cd "$PKG"
"$APP_DIR/node_modules/.bin/cmake-js" build --out build \
    --CDFETCHCONTENT_SOURCE_DIR_LIBDATACHANNEL="$BASE_DIR/libdatachannel-src"

install -D "$PKG/build/Release/node_datachannel.node" "$BASE_DIR/node_datachannel.node"
node -p "require('$PKG/package.json').version" > "$BASE_DIR/node-datachannel.version"

rm -rf "$PKG/build/_deps" "$PKG/build/CMakeFiles" "$PKG/build/Makefile" "$PKG/build/CMakeCache.txt"
rm -rf "$APP_DIR/node_modules/cmake-js" "$APP_DIR/node_modules/node-addon-api"
echo "native: node-datachannel $(cat "$BASE_DIR/node-datachannel.version") built from source"
