#!/bin/sh
set -eu

here="$(cd "$(dirname "$0")" && pwd)"
root="$(cd "$here/../../.." && pwd)"
image="${MEDIA_PLANE_IMAGE:-reeve-media-plane:test}"
name="media-plane-test-$$"
password="Test-Pass_$$"

fail() {
    echo "media-plane image test: $*" >&2
    ! docker inspect "$name" > /dev/null 2>&1 || docker logs "$name" >&2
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
expect_refusal "holds a character other than" -e 'MTX_AUTHINTERNALUSERS_0_PASS=x"y'
expect_refusal "without a leading zero" -e MTX_AUTHINTERNALUSERS_0_PASS=x -e MEDIA_PLANE_READ_TIMEOUT_SECONDS=014

start_plane() {
    docker rm -f "$name" > /dev/null 2>&1 || true
    docker run -d --name "$name" --read-only --cap-drop ALL --security-opt no-new-privileges:true \
        --mount type=tmpfs,destination=/config --mount type=tmpfs,destination=/tmp \
        -e "MTX_AUTHINTERNALUSERS_0_PASS=$password" \
        -e MEDIA_PLANE_LAN_HOST=192.0.2.10 -e MEDIA_PLANE_PUBLIC_HOST=cameras.example.org \
        -e MEDIA_PLANE_STUN_URLS=stun:192.0.2.1:3478 -e MEDIA_PLANE_READ_TIMEOUT_SECONDS=12 \
        "$@" "$image" > /dev/null
}

expect_stop_on_death() {
    process="$1"
    start_plane
    wait_for docker exec "$name" sh -c "netstat -ltn | grep -q ':1984 '" || fail "the remux never listened"
    docker exec "$name" sh -c "kill -9 \"\$(pidof $process)\""
    docker wait "$name" > /dev/null
    [ "$(docker inspect -f '{{.State.ExitCode}}' "$name")" != 0 ] || fail "the plane exited cleanly although $process died"
}

start_plane -e MEDIA_PLANE_ENCODER=vaapi -e MEDIA_PLANE_RENDER_DEVICE=/dev/null-gpu
wait_for sh -c "docker logs '$name' 2>&1 | grep -q 'not a character device in the container, so the remux encodes in software'" \
    || fail "a vaapi plane without its device does not fall back to software encoding"
[ "$(docker inspect -f '{{.State.Running}}' "$name")" = true ] || fail "a vaapi plane without its device stopped"

start_plane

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
[ "$(status_of http://127.0.0.1:1984/api/streams)" = 401 ] || fail "the remux API answers without the password"
[ "$(status_of -u "reeve:$password" http://127.0.0.1:1984/api/streams)" = 200 ] || fail "the remux API refuses the provisioned password"
[ "$(status_of -u "reeve:$password" http://127.0.0.1:1984/api/config)" = 404 ] || fail "the remux API serves its configuration"

start_plane --user 2000:2000
for port in 9997 1984; do
    wait_for docker exec "$name" sh -c "netstat -ltn | grep -q ':$port '" || fail "a plane running as user 2000 does not listen on TCP port $port"
done

expect_stop_on_death go2rtc
expect_stop_on_death mediamtx

echo "media-plane image test: passed"
