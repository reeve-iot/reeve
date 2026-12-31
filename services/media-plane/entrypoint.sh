#!/bin/sh
set -eu

fail() {
    echo "media-plane: $*" >&2
    exit 64
}

seconds() {
    case "$2" in
        '' | *[!0-9]* | 0*) fail "$1 must be a whole number of seconds without a leading zero, not '$2'." ;;
        *) ;;
    esac
}

[ -n "${MTX_AUTHINTERNALUSERS_0_PASS:-}" ] || fail "MTX_AUTHINTERNALUSERS_0_PASS is empty; Reeve provisions the plane's password when it deploys the plane."
case "$MTX_AUTHINTERNALUSERS_0_PASS" in
    *[!A-Za-z0-9_-]*) fail "MTX_AUTHINTERNALUSERS_0_PASS holds a character other than A-Z, a-z, 0-9, '-' and '_'; Reeve generates the password, so deploy the plane from Reeve." ;;
    *) ;;
esac

read_timeout="${MEDIA_PLANE_READ_TIMEOUT_SECONDS:-14}"
seconds MEDIA_PLANE_READ_TIMEOUT_SECONDS "$read_timeout"
gather_timeout="${MEDIA_PLANE_TRACK_GATHER_TIMEOUT_SECONDS:-20}"
seconds MEDIA_PLANE_TRACK_GATHER_TIMEOUT_SECONDS "$gather_timeout"

export MTX_LOGLEVEL="${MEDIA_PLANE_LOG_LEVEL:-info}"
export MTX_READTIMEOUT="${read_timeout}s"
export MTX_WEBRTCHANDSHAKETIMEOUT="${read_timeout}s"
export MTX_PATHDEFAULTS_SOURCEONDEMANDSTARTTIMEOUT="${read_timeout}s"
export MTX_WEBRTCTRACKGATHERTIMEOUT="${gather_timeout}s"

hosts=""
for host in "${MEDIA_PLANE_LAN_HOST:-}" "${MEDIA_PLANE_PUBLIC_HOST:-}"; do
    [ -n "$host" ] && hosts="${hosts:+$hosts,}$host"
done
export MTX_WEBRTCADDITIONALHOSTS="$hosts"

if [ -n "${MEDIA_PLANE_STUN_URLS:-}" ]; then
    stun_timeout="${MEDIA_PLANE_STUN_GATHER_TIMEOUT_SECONDS:-2}"
    seconds MEDIA_PLANE_STUN_GATHER_TIMEOUT_SECONDS "$stun_timeout"
    export MTX_WEBRTCSTUNGATHERTIMEOUT="${stun_timeout}s"
    index=0
    old_ifs="$IFS"
    IFS=,
    for url in $MEDIA_PLANE_STUN_URLS; do
        export "MTX_WEBRTCICESERVERS2_${index}_URL=$url"
        index=$((index + 1))
    done
    IFS="$old_ifs"
fi

encoder="${MEDIA_PLANE_ENCODER:-none}"
device="${MEDIA_PLANE_RENDER_DEVICE:-}"
case "$encoder" in
    none) ;;
    vaapi)
        if [ -z "$device" ]; then
            for candidate in /dev/dri/renderD*; do
                [ -c "$candidate" ] && device="$candidate" && break
            done
        fi
        if [ -z "$device" ]; then
            echo "media-plane: MEDIA_PLANE_ENCODER is vaapi but the container has no /dev/dri/renderD* device, so the remux encodes in software; give the plane a GPU." >&2
            encoder=none
        elif [ ! -c "$device" ]; then
            echo "media-plane: MEDIA_PLANE_ENCODER is vaapi but $device is not a character device in the container, so the remux encodes in software; give the plane the GPU." >&2
            encoder=none
        fi
        ;;
    *) fail "MEDIA_PLANE_ENCODER must be none or vaapi, not '$encoder'." ;;
esac

remux_config=/config/go2rtc.yaml
[ -w /config ] || fail "/config is not writable by user $(id -u); the plane writes the remux configuration there."
cat > "$remux_config" <<CONFIG
api:
  listen: ":1984"
  username: "reeve"
  password: "$MTX_AUTHINTERNALUSERS_0_PASS"
  local_auth: true
  allow_paths: [/api/streams, /api/frame.jpeg, /api/stream.mp4, /api/ffmpeg/hardware]
rtsp:
  listen: "127.0.0.1:8654"
webrtc:
  listen: ""
srtp:
  listen: ""
hls:
  listen: ""
CONFIG
if [ "$encoder" = vaapi ]; then
    cat >> "$remux_config" <<CONFIG
ffmpeg:
  h264/vaapi: "-init_hw_device vaapi=va:$device -filter_hw_device va -c:v h264_vaapi -g 50 -bf 0"
CONFIG
fi

chmod 0400 "$remux_config"

plane=""
remux=""
stopping=0
stop() {
    kill -TERM $plane $remux 2>/dev/null || true
}
trap 'stopping=1; stop' TERM INT

/usr/local/bin/mediamtx /etc/media-plane/mediamtx.yml &
plane=$!
go2rtc -config "$remux_config" &
remux=$!

while kill -0 "$plane" 2>/dev/null && kill -0 "$remux" 2>/dev/null; do
    sleep 1 &
    wait $! || true
done

status=0
if [ "$stopping" = 0 ]; then
    if kill -0 "$plane" 2>/dev/null; then
        ended=go2rtc
        wait "$remux" || status=$?
    else
        ended=MediaMTX
        wait "$plane" || status=$?
    fi
    echo "media-plane: $ended ended (status $status), so the plane stops." >&2
    [ "$status" != 0 ] || status=1
fi
stop
wait || true
[ "$stopping" = 0 ] || status=0
exit "$status"
