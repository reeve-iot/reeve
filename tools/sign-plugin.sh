#!/usr/bin/env bash
set -euo pipefail

dll="${1:?Usage: sign-plugin.sh <plugin.dll> <private-key.pem>}"
key="${2:?Usage: sign-plugin.sh <plugin.dll> <private-key.pem>}"

if [ ! -f "$dll" ]; then
    echo "Error: DLL file not found: $dll" >&2
    exit 1
fi

if [ ! -f "$key" ]; then
    echo "Error: Private key file not found: $key" >&2
    exit 1
fi

hash="$(sha256sum "$dll" | awk '{print $1}')"

tmpfile="$(mktemp)"
trap 'rm -f "$tmpfile"' EXIT
printf '%s' "$hash" > "$tmpfile"

openssl pkeyutl -sign -inkey "$key" -rawin -in "$tmpfile" | base64 -w0
