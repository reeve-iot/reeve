#!/bin/sh
set -eu

BASE_DIR="${REEVE_BASE_DIR:-/opt/reeve-base}"
RECIPE="$BASE_DIR/runtime-deps.sh"

WANT="$(sha256sum "$RECIPE" | cut -d' ' -f1)"
HAVE="$(cat "$BASE_DIR/runtime.sha256" 2>/dev/null || echo none)"

if [ "$WANT" = "$HAVE" ]; then
    echo "runtime: the runtime stage was built from this runtime-deps.sh — no apt"
else
    echo "runtime: runtime-deps.sh changed since the runtime stage (stage=$HAVE source=$WANT) — running the recipe."
    sh "$RECIPE"
    sha256sum "$RECIPE" | cut -d' ' -f1 > "$BASE_DIR/runtime.sha256"
fi

if ! ldconfig -p | grep -q 'libgssapi_krb5\.so\.2'; then
    echo "FATAL: libgssapi_krb5.so.2 is not in the runtime image — Npgsql will fail to connect."
    exit 1
fi
echo "runtime: libgssapi_krb5.so.2 present"

SHIPPED="$(dotnet --list-runtimes | cut -d' ' -f1,2)"
while read -r FRAMEWORK VERSION; do
    if ! printf '%s\n' "$SHIPPED" | grep -qxF "$FRAMEWORK $VERSION"; then
        echo "FATAL: the SDK that compiled the app ships $FRAMEWORK $VERSION; the runtime image carries:"
        printf '%s\n' "$SHIPPED"
        echo "FATAL: DOTNET_ASPNET_IMAGE and DOTNET_SDK_IMAGE in backend/Dockerfile must be one .NET release."
        exit 1
    fi
done < "$BASE_DIR/sdk-runtimes"
echo "runtime: carries the runtimes of the SDK that compiled the app"
