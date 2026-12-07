#!/usr/bin/env bash
# Prints the base64 Ed25519 signature for a plugin artefact.
#
#   sign-plugin.sh <build-directory> <private-key.pem>
#       A native build (an OCI layer's netN.0/ directory, or the top of a flat layer): signs the canonical
#       listing of every file in it, the scheme the host requires once a build holds more than its entry
#       assembly. See PluginBuildDigest in backend/src/Reeve.Application/Versioning.
#
#   sign-plugin.sh <plugin.dll | module.wasm> <private-key.pem>
#       A single-file artefact (a WASM module, or a GitHub or GitLab release's one assembly): signs the
#       lowercase hex SHA-256 of the file.
set -euo pipefail

target="${1:?Usage: sign-plugin.sh <build-directory | plugin.dll | module.wasm> <private-key.pem>}"
key="${2:?Usage: sign-plugin.sh <build-directory | plugin.dll | module.wasm> <private-key.pem>}"

if [[ ! -f "$key" ]]; then
    echo "Error: Private key file not found: $key" >&2
    exit 1
fi

tmpfile="$(mktemp)"
trap 'rm -f "$tmpfile"' EXIT

if [[ -d "$target" ]]; then
    if [[ -n "$(cd "$target" && find . -type l -print -quit)" ]]; then
        echo "Error: $target holds a symbolic link; a build is regular files only." >&2
        exit 1
    fi
    nl=$'\n'
    cr=$'\r'
    if [[ -n "$(cd "$target" && find . -type f \( -name '*\\*' -o -name "*${nl}*" -o -name "*${cr}*" \) -print -quit)" ]]; then
        echo "Error: $target holds a file name with a backslash or a line break." >&2
        exit 1
    fi
    if [[ -n "$(cd "$target" && find . -type f -iname '*.pdb' -print -quit)" ]]; then
        echo "Error: $target holds debug symbols (.pdb). The host does not extract them, so a signature that covers them never verifies. Delete them from the build and from the layer." >&2
        exit 1
    fi
    digest="$(cd "$target" \
        && find . -type f ! -path ./reeve-plugin.json ! -path ./.artifact-sha256 -printf '%P\0' \
        | LC_ALL=C sort -z \
        | xargs -0 -r sha256sum -- \
        | sha256sum | awk '{print $1}')"
    printf 'reeve-build-v1:%s' "$digest" > "$tmpfile"
elif [[ -f "$target" ]]; then
    hash="$(sha256sum "$target" | awk '{print $1}')"
    printf '%s' "$hash" > "$tmpfile"
else
    echo "Error: not a file or directory: $target" >&2
    exit 1
fi

openssl pkeyutl -sign -inkey "$key" -rawin -in "$tmpfile" | base64 -w0
