#!/bin/sh
set -eu

DIR="$(cd "$(dirname "$0")/.." && pwd)"
NETWORK="reeve-balancer-check-$$"
BALANCER="$NETWORK-balancer"
NGINX_IMAGE="${NGINX_IMAGE:-nginx:alpine}"
PYTHON_IMAGE="${PYTHON_IMAGE:-python:3.15-alpine}"
CONTAINERS="$BALANCER"

cleanup() {
  # shellcheck disable=SC2086
  docker rm -f $CONTAINERS >/dev/null 2>&1 || true
  docker network rm "$NETWORK" >/dev/null 2>&1 || true
}
trap cleanup EXIT HUP INT TERM

docker network create "$NETWORK" >/dev/null

stub() {
  name=$1
  shift
  docker create --name "$NETWORK-$name" --network "$NETWORK" --network-alias "$name" "$PYTHON_IMAGE" \
    python3 /probe.py "$@" >/dev/null
  CONTAINERS="$CONTAINERS $NETWORK-$name"
  docker cp "$DIR/scripts/balancer-retry-probe.py" "$NETWORK-$name:/probe.py"
  docker start "$NETWORK-$name" >/dev/null
}
stub backend stub 503
stub backend2 stub 200
stub backend3 stub 200

docker create --name "$BALANCER" --network "$NETWORK" --network-alias balancer "$NGINX_IMAGE" >/dev/null
docker cp "$DIR/balancer/nginx.conf" "$BALANCER:/etc/nginx/conf.d/default.conf"

restart_balancer() {
  docker restart "$BALANCER" >/dev/null
  sleep 2
  [ "$(docker inspect -f '{{.State.Running}}' "$BALANCER")" = true ] || { docker logs "$BALANCER"; exit 1; }
}
restart_balancer

probe() {
  client="$NETWORK-client-$1"
  CONTAINERS="$CONTAINERS $client"
  docker create --name "$client" --network "$NETWORK" "$PYTHON_IMAGE" python3 /probe.py client "$1" >/dev/null
  docker cp "$DIR/scripts/balancer-retry-probe.py" "$client:/probe.py"
  docker start -a "$client"
}
probe GET
probe POST
probe slow
probe all-503

docker rm -f "$NETWORK-backend" >/dev/null
stub backend unreachable
restart_balancer
probe unreachable
CONTAINERS="$CONTAINERS $NETWORK-client-leaving"
probe leaving &
leaving=$!
sleep 1
docker network disconnect "$NETWORK" "$NETWORK-backend"
wait "$leaving"

docker exec "$BALANCER" sed -i 's/proxy_read_timeout 120s/proxy_read_timeout 6s/' /etc/nginx/conf.d/default.conf
restart_balancer
probe read-timeout

echo "balancer retries a 503 GET and not a POST, passes a fleet-wide 503 through, skips a backend that accepts no" \
  "connection for a GET and a POST, answers every GET while such a backend disappears, and sends a slow request once"
