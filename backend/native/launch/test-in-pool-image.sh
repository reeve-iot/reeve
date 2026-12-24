#!/bin/sh
set -eu
root="$(cd "$(dirname "$0")/../../.." && pwd)"
tests="$1"
shift
image="$(sed -n 's/^ARG DOTNET_ASPNET_IMAGE=//p' "$root/backend/Dockerfile")"
environment="$(sed -n '/^FROM .* AS plugin-pool$/,/^ENTRYPOINT/s/^ENV //p' "$root/backend/Dockerfile")"
exec docker run --rm --init --read-only --user 1654:1654 --cap-drop ALL --security-opt no-new-privileges \
    --tmpfs /tmp:exec,mode=1777 --env HOME=/tmp --env REEVE_TEST_POOL_IMAGE=1 ${environment:+--env "$environment"} --volume "$(cd "$tests" && pwd):/tests:ro" --workdir /tests \
    --entrypoint dotnet "$image" Reeve.PluginHost.Tests.dll -namespace 'Reeve.PluginHost.Tests.NativePlugins*' "$@"
