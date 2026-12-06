#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
FETCH="${SCRIPT_DIR}/fetch-plugin-artifact.sh"

VIRTUAL_DEVICES_VERSION="${VIRTUAL_DEVICES_VERSION:-1.0.1}"
NOTIFICATIONS_VERSION="${NOTIFICATIONS_PLUGIN_VERSION:-1.0.0}"

"${FETCH}" "${PLUGIN_REPO:-reeve-iot/reeve-plugin-virtual-devices}" "${VIRTUAL_DEVICES_VERSION}" \
  "${SCRIPT_DIR}/device-source" "Reeve.Plugins.VirtualDevices.dll"

mkdir -p "${SCRIPT_DIR}/notifications-source"
if ! "${FETCH}" "${NOTIFICATIONS_PLUGIN_REPO:-reeve-iot/reeve-common-plugins/notifications}" \
      "${NOTIFICATIONS_VERSION}" "${SCRIPT_DIR}/notifications-source" "Reeve.Plugins.Notifications.dll"; then
  mkdir -p "${SCRIPT_DIR}/notifications-source"
  echo
  echo "=================================================================="
  echo "WARNING: could not fetch or declare the notifications plugin ${NOTIFICATIONS_VERSION}."
  echo
  echo "Check that the repository is public or set REEVE_REGISTRY_TOKEN."
  echo
  echo "The stack still comes up; the 5 specs that create a 'notifications'"
  echo "plugin instance will fail on 'create notifications plugin'."
  echo "=================================================================="
  echo
fi
