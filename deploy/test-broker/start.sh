#!/bin/sh
set -eu

username="${MQTT_USERNAME:-reeve}"
password="${MQTT_PASSWORD:-reeve}"
rm -f /tmp/passwd
mosquitto_passwd -b -c /tmp/passwd "$username" "$password"
chmod 0600 /tmp/passwd
exec /docker-entrypoint.sh mosquitto -c /mosquitto/config/mosquitto.conf
