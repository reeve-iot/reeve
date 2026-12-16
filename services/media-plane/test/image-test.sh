#!/bin/sh
set -eu

here="$(cd "$(dirname "$0")" && pwd)"
root="$(cd "$here/../../.." && pwd)"
image="${MEDIA_PLANE_IMAGE:-reeve-media-plane:test}"
name="media-plane-test-$$"
password="Test-Pass_$$"

fail() {
    echo "media-plane image test: $*" >&2
    docker logs "$name" >&2 2>/dev/null || true
    exit 1
}

cleanup() {
    docker rm -f "$name" > /dev/null 2>&1 || true
}
trap cleanup EXIT

expect_refusal() {
    expected="$1"
    shift
    if output="$(docker run --rm "$@" "$image" 2>&1)"; then
        fail "the plane started although it should have refused: $*"
    fi
    case "$output" in
        *"$expected"*) ;;
        *) fail "the refusal for '$*' does not say '$expected': $output" ;;
    esac
}

wait_for() {
    attempts=0
    until "$@" > /dev/null 2>&1; do
        attempts=$((attempts + 1))
        [ "$attempts" -lt 50 ] || return 1
        docker exec "$name" true > /dev/null 2>&1 || return 1
        sleep 0.2
    done
}

status_of() {
    docker exec "$name" curl -s -o /dev/null -w '%{http_code}' "$@"
}

if [ -z "${MEDIA_PLANE_IMAGE:-}" ]; then
    docker build -q -f "$root/services/media-plane/Dockerfile" -t "$image" "$root" > /dev/null
fi

expect_refusal "MTX_AUTHINTERNALUSERS_0_PASS is empty"
expect_refusal "has no /dev/dri/renderD* device" -e MTX_AUTHINTERNALUSERS_0_PASS=x -e MEDIA_PLANE_ENCODER=vaapi
expect_refusal "is not a character device" -e MTX_AUTHINTERNALUSERS_0_PASS=x -e MEDIA_PLANE_ENCODER=vaapi -e MEDIA_PLANE_RENDER_DEVICE=/dev/null-gpu
expect_refusal "without a leading zero" -e MTX_AUTHINTERNALUSERS_0_PASS=x -e MEDIA_PLANE_READ_TIMEOUT_SECONDS=014

docker run -d --name "$name" --read-only --cap-drop ALL --security-opt no-new-privileges:true \
    --tmpfs /config:uid=1000,gid=1000 --tmpfs /tmp:uid=1000,gid=1000 \
    -e "MTX_AUTHINTERNALUSERS_0_PASS=$password" \
    -e MEDIA_PLANE_LAN_HOST=192.0.2.10 -e MEDIA_PLANE_PUBLIC_HOST=cameras.example.org \
    -e MEDIA_PLANE_STUN_URLS=stun:192.0.2.1:3478 -e MEDIA_PLANE_READ_TIMEOUT_SECONDS=12 \
    "$image" > /dev/null

for port in 8189 8889 9997 1984; do
    wait_for docker exec "$name" sh -c "netstat -ltn | grep -q ':$port '" || fail "nothing listens on TCP port $port"
done
wait_for docker exec "$name" sh -c "netstat -lun | grep -q ':8189 '" || fail "nothing listens on UDP port 8189"

[ "$(status_of http://127.0.0.1:9997/v3/paths/list)" = 401 ] || fail "the control API answers without the password"
config="$(docker exec "$name" curl -sf -u "reeve:$password" http://127.0.0.1:9997/v3/config/global/get)" \
    || fail "the control API refuses the provisioned password"
for expected in '"readTimeout":"12s"' '"webrtcHandshakeTimeout":"12s"' '"192.0.2.10","cameras.example.org"' '"url":"stun:192.0.2.1:3478"'; do
    case "$config" in
        *"$expected"*) ;;
        *) fail "the plane's configuration lacks $expected" ;;
    esac
done
[ "$(status_of http://127.0.0.1:1984/api/streams)" = 200 ] || fail "the remux API does not answer"
if docker exec "$name" sh -c 'tr "\0" "\n" < /proc/$(pidof go2rtc)/environ' | grep -q MTX_AUTHINTERNALUSERS_0_PASS; then
    fail "go2rtc can read the plane's password from its environment"
fi

docker exec "$name" sh -c 'kill "$(pidof go2rtc)"'
docker wait "$name" > /dev/null
[ "$(docker inspect -f '{{.State.ExitCode}}' "$name")" != 0 ] || fail "the plane exited cleanly although go2rtc died"

echo "media-plane image test: passed"
