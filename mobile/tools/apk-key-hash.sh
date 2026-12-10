#!/usr/bin/env bash
set -eu

nl='
'

die() { printf 'apk-key-hash.sh: %s\n' "$1" >&2; exit 1; }

usage() {
    cat <<'USAGE'
Prints the TWO identifier forms of an Android signing certificate. They are the same 32 bytes
(SHA-256 of the signing CERTIFICATE, not of the key) in two encodings, they go to two different
places, and they are NOT interchangeable:

  /.well-known/assetlinks.json -> target.sha256_cert_fingerprints[]
      UPPERCASE COLON-SEPARATED HEX, 95 characters      e.g. 4A:C9:AD:19:...:F9

  Authentication:WebAuthn:AllowedOrigins[]
      android:apk-key-hash: + base64url, unpadded, 43   e.g. android:apk-key-hash:SsmtGSge...

Pasting the hex form into AllowedOrigins is the commonest way to make passkeys silently fail.
The host refuses to start on it (WebAuthnOptionsValidator / WebAuthnOriginPolicy), which is
why this script exists: neither value should ever be typed by hand.

Debug and Release are signed with DIFFERENT certificates, so run this once per artifact.
.NET-for-Android's debug keystore is NOT ~/.android/debug.keystore.

Usage:
  mobile/tools/apk-key-hash.sh apk      <path-to-apk>
  mobile/tools/apk-key-hash.sh debug
  mobile/tools/apk-key-hash.sh keystore <path> <alias> <storepass> [keypass]
  mobile/tools/apk-key-hash.sh hex      <64-hex-chars|colon-hex>
  mobile/tools/apk-key-hash.sh selftest

The OFFICIAL released app needs NEITHER value configured: the backend derives its apk-key-hash
origin from the fingerprint committed in assetlinks.json (ReeveAndroidApp / WebAuthnOriginPolicy).
Everything this script prints is for an APK YOU signed — or for reading an `origin_not_allowed`
audit row and seeing which certificate actually talked to you.
USAGE
}

normalize_hex() {
    local raw="${1-}" hex
    hex="$(printf '%s' "$raw" | tr -d ' :\r\n' | tr 'A-F' 'a-f')"

    if [[ -z "$hex" ]]; then
        die "extracted NOTHING from the certificate. An empty capture is not a fingerprint — refusing to print one. Re-run the extraction command by hand and read its output."
    fi
    case "$hex" in
        *[!0-9a-f]*) die "extracted '$raw', which is not hexadecimal. That is almost always a tool's error message being captured instead of a digest." ;;
        *) ;;
    esac
    if [[ "${#hex}" -ne 64 ]]; then
        die "extracted ${#hex} hex characters, expected 64 (a SHA-256 digest is 32 bytes). Got: $raw${nl}A 40-character value is the SHA-1 digest — Android's asset links and WebAuthn both want SHA-256."
    fi

    printf '%s' "$hex"
}

to_colon_hex() { printf '%s' "$1" | tr 'a-f' 'A-F' | sed 's/../&:/g; s/:$//'; }

to_b64url() { printf '%s' "$1" | xxd -r -p | base64 | tr -d '\n' | tr '+/' '-_' | tr -d '='; }

emit() {
    local hex colon b64url
    hex="$(normalize_hex "${1-}")"
    colon="$(to_colon_hex "$hex")"
    b64url="$(to_b64url "$hex")"

    [[ "${#b64url}" -eq 43 ]] || die "produced a ${#b64url}-character base64url hash, expected 43. Local base64/xxd behaved unexpectedly; do not use this output."
    [[ "${#colon}" -eq 95 ]] || die "produced a ${#colon}-character colon-hex value, expected 95."

    if [[ $# -ge 2 ]]; then
        printf '%s\n\n' "$2"
    fi
    printf 'assetlinks.json  target.sha256_cert_fingerprints[] entry:\n  %s\n\n' "$colon"
    printf 'AllowedOrigins entry (Authentication:WebAuthn:AllowedOrigins):\n  android:apk-key-hash:%s\n' "$b64url"
}

from_keytool() {
    local out status
    set +e
    out="$(keytool -list -v "$@" 2>&1)"
    status=$?
    set -e
    [[ "$status" -eq 0 ]] || die "keytool failed (exit $status):${nl}${out}"
    printf '%s' "$out" | sed -n 's/.*SHA256: //p' | head -n1 | tr -d ' :\r\n'
}

from_apk() {
    local apk="$1" tool out status digests count
    [[ -f "$apk" ]] || die "no such file: $apk"

    tool="$(command -v apksigner || true)"
    if [[ -z "$tool" ]]; then
        tool="$(ls "$HOME"/Android/Sdk/build-tools/*/apksigner 2>/dev/null | sort -V | tail -n1)"
    fi
    [[ -n "$tool" ]] && [[ -x "$tool" ]] || die "apksigner not found (Android SDK build-tools, or \$ANDROID_HOME/build-tools/*/apksigner). Do NOT substitute 'keytool -printcert -jarfile': it reports 'Not a signed jar file' on every v2/v3-signed Release APK and exits 0."

    set +e
    out="$("$tool" verify --print-certs "$apk" 2>&1)"
    status=$?
    set -e
    [[ "$status" -eq 0 ]] || die "apksigner could not verify $apk (exit $status):${nl}${out}"

    digests="$(printf '%s' "$out" | sed -n 's/.*certificate SHA-256 digest: *//p' | tr -d ' \r' | sort -u)"
    [[ -n "$digests" ]] || die "apksigner verified $apk but printed no 'certificate SHA-256 digest' line. Raw output:${nl}${out}"

    count="$(printf '%s\n' "$digests" | grep -c .)"
    if [[ "$count" -gt 1 ]]; then
        printf 'WARNING: %s signing certificates on this APK; printing the first. All of them:\n%s\n\n' \
            "$count" "$digests" >&2
    fi
    printf '%s\n' "$digests" | head -n1
}

selftest() {
    local failures=0
    check() {
        if [[ "$2" = "$3" ]]; then
            printf '  OK    %s\n' "$1"
        else
            printf '  FAIL  %s\n        expected: %s\n        actual:   %s\n' "$1" "$3" "$2"
            failures=$((failures + 1))
        fi
    }
    expect_die() {
        local name="$1" input="$2" out status
        set +e
        out="$(emit "$input" 2>&1)"
        status=$?
        set -e
        if [[ "$status" -ne 0 ]]; then
            printf '  OK    %s (refused: %s)\n' "$name" "$(printf '%s' "$out" | head -n1 | cut -c1-72)"
        else
            printf '  FAIL  %s — emit() ACCEPTED it and printed:\n%s\n' "$name" "$out"
            failures=$((failures + 1))
        fi
    }

    local release_hex='cdc90b1abf3e1fb66acf77b5847217c142fcc8c2c87de843f5c69ba60448e64a'
    local release_colon='CD:C9:0B:1A:BF:3E:1F:B6:6A:CF:77:B5:84:72:17:C1:42:FC:C8:C2:C8:7D:E8:43:F5:C6:9B:A6:04:48:E6:4A'
    local release_hash='zckLGr8-H7Zqz3e1hHIXwUL8yMLIfehD9cabpgRI5ko'

    echo "== apk-key-hash.sh selftest =="
    check 'release hex -> colon-hex'                    "$(to_colon_hex "$(normalize_hex "$release_hex")")"   "$release_colon"
    check 'release hex -> apk-key-hash'                 "$(to_b64url   "$(normalize_hex "$release_hex")")"    "$release_hash"
    check 'colon-hex round-trips through normalize_hex' "$(to_colon_hex "$(normalize_hex "$release_colon")")" "$release_colon"
    check 'uppercase bare hex is accepted'              "$(normalize_hex "$(printf '%s' "$release_hex" | tr 'a-f' 'A-F')")" "$release_hex"

    expect_die 'an EMPTY capture is refused, not printed' ''
    expect_die 'a whitespace-only capture is refused'     '   '
    expect_die 'a keytool error message is refused'       'Not a signed jar file'
    expect_die 'a SHA-1 digest is refused'                'd87042a0e92bc318395a8547d65bda1072af6ef7'
    expect_die 'a truncated digest is refused'            "${release_hex%??}"

    echo
    if [[ "$failures" -eq 0 ]]; then
        echo "selftest: PASS"
    else
        echo "selftest: $failures FAILED"
        return 1
    fi
}

case "${1-}" in
    apk)
        [[ $# -ge 2 ]] || die "usage: apk-key-hash.sh apk <path-to-apk>"
        emit "$(from_apk "$2")" "APK: $2"
        ;;
    debug)
        store="$HOME/.local/share/Xamarin/Mono for Android/debug.keystore"
        [[ -f "$store" ]] || die "no debug keystore at $store — build the Android head once first (it is created on first build). Note this is NOT ~/.android/debug.keystore."
        emit "$(from_keytool -keystore "$store" -alias androiddebugkey -storepass android -keypass android)" \
            "Debug keystore (this machine only): $store"
        ;;
    keystore)
        [[ $# -ge 4 ]] || die "usage: apk-key-hash.sh keystore <path> <alias> <storepass> [keypass]"
        [[ -f "$2" ]] || die "no such keystore: $2"
        keytool_args=(-keystore "$2" -storetype PKCS12 -alias "$3" -storepass "$4")
        if [[ $# -ge 5 ]]; then
            keytool_args+=(-keypass "$5")
        fi
        emit "$(from_keytool "${keytool_args[@]}")" "Keystore: $2 (alias $3)"
        ;;
    hex)
        [[ $# -ge 2 ]] || die "usage: apk-key-hash.sh hex <64-hex-chars|colon-hex>"
        emit "$2" "Fingerprint supplied on the command line"
        ;;
    selftest)
        selftest
        ;;
    -h|--help|help)
        usage
        ;;
    *)
        usage >&2
        exit 2
        ;;
esac
