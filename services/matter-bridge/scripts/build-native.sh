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

# cmake-js and node-addon-api are exact devDependencies in package-lock.json, so npm ci has installed them with their
# lockfile integrity; nothing here pulls an unpinned package into the build.
for tool in cmake-js node-addon-api; do
    test -d "$APP_DIR/node_modules/$tool" || { echo "FATAL: $tool is missing — it is a devDependency of the bridge, run npm ci"; exit 1; }
done

LDC_URL="$(sed -n 's|.*GIT_REPOSITORY[[:space:]]*\(http[^[:space:]]*\).*|\1|p' "$PKG/CMakeLists.txt" | head -n1)"
LDC_TAG="$(sed -n 's/.*GIT_TAG[[:space:]]*"\{0,1\}\([^"[:space:]]*\)"\{0,1\}.*/\1/p' "$PKG/CMakeLists.txt" | head -n1)"
test -n "$LDC_URL" && test -n "$LDC_TAG" || {
    echo "FATAL: could not read GIT_REPOSITORY/GIT_TAG out of node-datachannel's CMakeLists.txt"; exit 1; }

# The commit each libdatachannel tag must resolve to. A tag can be moved upstream; a commit cannot, and its submodules
# are pinned by it. When a node-datachannel update names a new tag, add its commit here
# (git ls-remote https://github.com/paullouisageneau/libdatachannel.git 'refs/tags/<tag>^{}').
expected_commit() {
    case "$1" in
        v0.24.6) echo 6b1e2e620f1e37f0eafeee702eaea0043cb305fd ;;
        *) echo "" ;;
    esac
}
LDC_COMMIT="$(expected_commit "$LDC_TAG")"
test -n "$LDC_COMMIT" || {
    echo "FATAL: libdatachannel $LDC_TAG has no pinned commit in scripts/build-native.sh; add it before building"; exit 1; }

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

    GOT_COMMIT="$(git -C "$BASE_DIR/libdatachannel-src" rev-parse HEAD)"
    if [ "$GOT_COMMIT" != "$LDC_COMMIT" ]; then
        echo "FATAL: libdatachannel $LDC_TAG resolved to $GOT_COMMIT, not the pinned $LDC_COMMIT; the tag was moved upstream."
        rm -rf "$BASE_DIR/libdatachannel-src"
        exit 1
    fi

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
