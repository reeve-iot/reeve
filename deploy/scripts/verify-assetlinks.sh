#!/usr/bin/env bash
set -u

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"

usage() {
  cat <<'USAGE'
Verifies https://<host>/.well-known/assetlinks.json is served the way Android's Digital Asset
Links verifier actually requires it, not just "reachable".

A 200 with content-type text/html (an SPA fallback swallowing the path) is worse than a 404:
uptime monitors and `curl -f` report healthy while App Links fall back to a browser and passkeys
fail their origin check, with nothing logged. Google's verifier reports ERROR_CODE_WRONG_CONTENT_TYPE.

The one-line uptime-monitor check that catches this failure (status alone does not):
  curl -sS -D- -o/dev/null -w '\n--> http_code=%{http_code} content_type=%{content_type}\n' \
    https://your.domain/.well-known/assetlinks.json
  PASS = 200, application/json, and NO Location: header.

Usage:
  ./deploy/scripts/verify-assetlinks.sh https://your.domain [--apk path/to.apk] [--no-google]
  ./deploy/scripts/verify-assetlinks.sh --selftest

  --apk <path>   Also cross-check the fingerprint in assetlinks.json against the signing
                 certificate of this APK, and check whether the APK's manifest actually
                 declares this host.

                 The certificate is read with `apksigner verify --print-certs`, because Release
                 APKs are signed with APK Signature Scheme v2/v3 only and carry no META-INF
                 signature files. The v1 JAR path (`unzip -p ... | keytool -printcert`) is a
                 fallback for when apksigner is absent. Asking for this check and not getting it
                 is a FAILURE, never a warning.

                 The declared-host half reads the manifest with `aapt2 dump xmltree` (found on
                 PATH or in the Android SDK build-tools) and considers ONLY a genuine App Links
                 intent-filter: VIEW + BROWSABLE + an https scheme. The https host an APK can
                 verify is fixed at compile time, so there are three outcomes:
                   OK    the build declares an App Links host covering the host under test;
                   FAIL  it declares App Links host(s), none of which cover it: a property of
                         the APK, which no edit to the server's assetlinks.json can fix;
                   WARN  it declares no https App Links filter at all, so there is no host to
                         compare. A custom-URI-scheme android:host (an OIDC redirect handoff) is
                         never reported as one.
  --selftest     Run the offline known-answer tests for the fingerprint plumbing and exit.
                 No network, no APK, no keystore needed.
  --no-google    Skip the call to Google's public digitalassetlinks.googleapis.com verifier.
                 It is the primary check, because it is the only observer sharing Android's
                 vantage point; a same-origin curl from your own network sits on the privileged
                 side of the gates that block it (an access proxy with an operator bypass, a VPN
                 without public ingress, split-horizon DNS, bot protection, a stale edge cache).
                 Skip only for an offline/air-gapped run.

Every check runs regardless of earlier failures; the script exits non-zero if ANY failed.
USAGE
}

BASE_URL=""
APK=""
DO_GOOGLE=1
DO_SELFTEST=0

while [[ $# -gt 0 ]]; do
  case "$1" in
    --apk)
      APK="${2:-}"
      shift 2
      ;;
    --selftest)
      DO_SELFTEST=1
      shift
      ;;
    --no-google)
      DO_GOOGLE=0
      shift
      ;;
    -h|--help)
      usage
      exit 0
      ;;
    http://*|https://*)
      BASE_URL="$1"
      shift
      ;;
    *)
      echo "verify-assetlinks.sh: unrecognised argument '$1'" >&2
      usage >&2
      exit 2
      ;;
  esac
done

pass=0
fail=0
ok()   { echo "  OK    $1"; pass=$((pass + 1)); }
bad()  { echo "  FAIL  $1"; fail=$((fail + 1)); }
warn() { echo "  WARN  $1"; }

fp_to_colon_hex() {
  local raw="${1-}" hex
  hex="$(printf '%s' "${raw}" | tr -d ' :\r\n' | tr 'A-F' 'a-f')"
  [[ -n "${hex}" ]] || return 2
  case "${hex}" in
    *[!0-9a-f]*) return 1 ;;
  esac
  [[ "${#hex}" -eq 64 ]] || return 1
  printf '%s' "${hex}" | tr 'a-f' 'A-F' | sed 's/../&:/g; s/:$//'
}

find_build_tool() {
  local tool="${1-}" found root
  [[ -n "${tool}" ]] || return 1
  found="$(command -v "${tool}" 2>/dev/null)"
  if [[ -n "${found}" ]]; then
    printf '%s' "${found}"
    return 0
  fi
  for root in "${ANDROID_HOME:-}" "${ANDROID_SDK_ROOT:-}" "${HOME}/Android/Sdk" \
              "${HOME}/Library/Android/sdk" /usr/lib/android-sdk /opt/android-sdk; do
    [[ -n "${root}" ]] && [[ -d "${root}/build-tools" ]] || continue
    found="$(ls "${root}"/build-tools/*/"${tool}" 2>/dev/null | sort -V | tail -n1)"
    if [[ -n "${found}" ]] && [[ -x "${found}" ]]; then
      printf '%s' "${found}"
      return 0
    fi
  done
  return 1
}

find_apksigner() { find_build_tool apksigner; }

apksigner_digests() {
  sed -n 's/.*certificate SHA-256 digest: *//p' | tr -d ' \r' | sort -u | grep .
}

served_fingerprints() {
  local body="${1-}"
  [[ -f "${body}" ]] || return 0
  if command -v jq >/dev/null 2>&1 && jq -e . "${body}" >/dev/null 2>&1; then
    jq -r '.[]?.target?.sha256_cert_fingerprints[]? // empty' "${body}" 2>/dev/null | tr 'a-f' 'A-F'
  else
    grep -oE '([0-9a-fA-F]{2}:){31}[0-9a-fA-F]{2}' "${body}" 2>/dev/null | tr 'a-f' 'A-F'
  fi
}

cross_check_fingerprint() {
  local fp="${1-}" body="${2-}" diag="${3-}" served line
  if [[ -z "${fp}" ]]; then
    bad "--apk was passed but NO signing certificate could be read from it, so the certificate cross-check — the entire reason to pass --apk — did NOT run. This is a failure, not a skip. ${diag}"
    return 1
  fi
  served="$(served_fingerprints "${body}")"
  while IFS= read -r line; do
    [[ -n "${line}" ]] || continue
    if [[ "${line}" = "${fp}" ]]; then
      ok "the APK's signing certificate (${fp}) IS listed in the served statement"
      return 0
    fi
  done <<EOF_SERVED
${served}
EOF_SERVED
  local served_flat="(none)"
  if [[ -n "${served}" ]]; then
    served_flat="$(printf '%s' "${served}" | tr '\n' ' ' | sed 's/ *$//')"
  fi
  bad "the APK's signing certificate is NOT listed in the served statement — this build cannot verify against this host regardless of how the file is served. APK signed by: ${fp}. Statement trusts: ${served_flat}"
  return 1
}

applinks_hosts() {
  awk '
    function value(line,   v) {
      sub(/[ \t\r]+$/, "", line)
      if (match(line, /\(Raw: "[^"]*"\)$/)) return substr(line, RSTART + 7, RLENGTH - 9)
      if (match(line, /="[^"]*"$/))        return substr(line, RSTART + 2, RLENGTH - 3)
      v = line
      sub(/^[^=]*=/, "", v)
      gsub(/[ \t\r]/, "", v)
      return "!unresolved:" v
    }
    function reset() { hosts = ""; schemes = ""; paths = ""; ports = ""; av = 0; view = 0; brow = 0 }
    function emit(   n, arr, i, ph, po) {
      if (!started) return
      started = 0
      if (view && brow && index(schemes "|", "|https|")) {
        ph = paths; po = ports
        sub(/^ +/, "", ph); sub(/ +$/, "", ph)
        sub(/^ +/, "", po); sub(/ +$/, "", po)
        if (ph == "") ph = "-"
        if (po == "") po = "-"
        n = split(hosts, arr, "|")
        for (i = 1; i <= n; i++)
          if (arr[i] != "") print arr[i] "\t" ph "\t" po "\t" av
      }
      reset()
    }
    BEGIN { started = 0; filt_ind = 0; reset() }
    /^[ \t]*E: / {
      ind = match($0, /[^ \t]/) - 1
      ename = $0; sub(/^[ \t]*E: /, "", ename); sub(/[ \t].*$/, "", ename)
      if (started && ind <= filt_ind) emit()
      if (ename == "intent-filter") { started = 1; filt_ind = ind; reset() }
      next
    }
    /^[ \t]*A: / {
      if ($0 ~ /android:name\(0x01010003\)=/) {
        v = value($0)
        if (v == "android.intent.action.VIEW") view = 1
        else if (v == "android.intent.category.BROWSABLE") brow = 1
      }
      else if ($0 ~ /android:scheme\(/) { schemes = schemes "|" value($0) }
      else if ($0 ~ /android:host\(/)   { hosts   = hosts   "|" value($0) }
      else if ($0 ~ /android:port\(/)   { ports   = ports   " " value($0) }
      else if ($0 ~ /android:path/)     { paths   = paths   " " value($0) }
      else if ($0 ~ /android:autoVerify\([^)]*\)=(true|0xffffffff|-1)/) { av = 1 }
      next
    }
    END { emit() }
  '
}

host_matches() {
  local declared tested apex
  declared="${1-}"
  tested="$(printf '%s' "${2-}" | tr 'A-Z' 'a-z')"
  [[ -n "${declared}" ]] && [[ -n "${tested}" ]] || return 1
  case "${declared}" in
    '*') return 0 ;;
    '*.'*)
      apex="${declared#\*.}"
      [[ -n "${apex}" ]] || return 1
      [[ "${tested}" = "${apex}" ]] && return 0
      case "${tested}" in *".${apex}") return 0 ;; esac
      return 1
      ;;
    *) [[ "${declared}" = "${tested}" ]] ;;
  esac
}

report_declared_host() {
  local rows="${1-}" tested="${2-}" src="${3-}"
  local host paths ports av row_count=0 unresolved=0 declared_list="" matched=0
  local matched_paths="-" matched_ports="-" matched_av=0

  while IFS="$(printf '\t')" read -r host paths ports av; do
    [[ -n "${host}" ]] || continue
    case "${host}" in
      '!unresolved:'*) unresolved=$((unresolved + 1)); continue ;;
    esac
    row_count=$((row_count + 1))
    declared_list="${declared_list}${declared_list:+, }${host}"
    if [[ "${matched}" -eq 0 ]] && host_matches "${host}" "${tested}"; then
      matched=1
      matched_paths="${paths:--}"
      matched_ports="${ports:--}"
      matched_av="${av:-0}"
    fi
  done <<EOF_ROWS
${rows}
EOF_ROWS

  if [[ "${row_count}" -eq 0 ]]; then
    if [[ "${unresolved}" -gt 0 ]]; then
      warn "this build's App Links intent-filter declares its host through a string resource that ${src} could not resolve to a literal, so the declared host is UNKNOWN and was not compared against ${tested}. This is not a verdict either way — decode the APK's resources to read it"
      return 0
    fi
    warn "this build declares NO https App Links intent-filter (no VIEW + BROWSABLE filter carrying an https scheme anywhere in its manifest), so it declares no App Links host at all — not ${tested}, and not any other host. App Links CANNOT verify for this build however correctly ${tested} serves its statement; the statement is still exactly what passkeys (get_login_creds) and any future App Links build need, so nothing above is wasted. Any android:host such a build does carry belongs to a non-https custom-URI-scheme filter (an OAuth/OIDC redirect handoff, typically) and says nothing whatsoever about ${tested} — it is NOT a declared App Links host and is not reported as one"
    return 0
  fi

  if [[ "${matched}" -eq 1 ]]; then
    ok "the APK declares App Links host(s) [${declared_list}], which cover the host under test (${tested})"
    [[ "${matched_paths}" != "-" ]] && warn "that App Links filter is restricted to path(s) [${matched_paths}] — only URLs under it open in the app; the rest fall back to a browser even with a perfect statement"
    [[ "${matched_ports}" != "-" ]] && warn "that App Links filter declares android:port [${matched_ports}] — Android fetches the statement from that port, not 443"
    [[ "${matched_av}" != "1" ]] && warn "that App Links filter has no android:autoVerify=\"true\", so Android will NOT auto-verify it at install time; the link opens in a browser until the user assigns it by hand in Settings > Open by default"
    return 0
  fi

  bad "the APK declares App Links host(s) [${declared_list}], which do NOT cover the host under test (${tested}). Android fetches the statement from the host the INSTALLED BUILD declares, so this build can never verify ${tested} — and if you are self-hosting on your own domain, that is a property of this APK, not of your server: your domain is not compiled into it, and no edit to ${tested}'s assetlinks.json can change that. Either build the app with your own host declared, or accept that links open in a browser"
  return 1
}

check_declared_host() {
  local tool="${1-}" xmltree="${2-}" tested="${3-}"
  if [[ -z "${tool}" ]]; then
    warn "neither aapt2 nor aapt was found (not on PATH, and no build-tools/*/aapt2 under \$ANDROID_HOME, \$ANDROID_SDK_ROOT, ~/Android/Sdk, ~/Library/Android/sdk, /usr/lib/android-sdk or /opt/android-sdk) — the declared-App-Links-host check did NOT run, so nothing above says anything about which host this build declares. Install Android SDK build-tools, or point \$ANDROID_HOME at an SDK, to get it"
    return 0
  fi
  if [[ -z "${xmltree}" ]]; then
    bad "${tool} produced no manifest tree, so the declared-App-Links-host check could not run. This is a failure, not a skip: an empty capture must never be read as 'this build declares no host'"
    return 1
  fi
  report_declared_host "$(printf '%s\n' "${xmltree}" | applinks_hosts)" "${tested}" "${tool##*/}"
}

selftest() {
  local failures=0
  st_check() {
    if [[ "${2-}" = "${3-}" ]]; then
      printf '  OK    %s\n' "$1"
    else
      printf '  FAIL  %s\n        expected: %s\n        actual:   %s\n' "$1" "${3-}" "${2-}"
      failures=$((failures + 1))
    fi
  }
  st_refuses() {
    local name="$1" input="$2" want="$3" out status
    out="$(fp_to_colon_hex "${input}")"
    status=$?
    if [[ "${status}" = "${want}" ]] && [[ -z "${out}" ]]; then
      printf '  OK    %s\n' "${name}"
    else
      printf '  FAIL  %s — expected refusal status %s with no output; got status %s and: %s\n' \
        "${name}" "${want}" "${status}" "${out}"
      failures=$((failures + 1))
    fi
  }

  local rel_lower='cdc90b1abf3e1fb66acf77b5847217c142fcc8c2c87de843f5c69ba60448e64a'
  local rel_colon='CD:C9:0B:1A:BF:3E:1F:B6:6A:CF:77:B5:84:72:17:C1:42:FC:C8:C2:C8:7D:E8:43:F5:C6:9B:A6:04:48:E6:4A'
  local dbg_colon='4A:C9:AD:19:28:1E:B8:E9:90:2D:9C:90:30:D6:92:91:6E:FA:8F:47:72:89:F0:72:60:8F:5A:6F:77:AE:FC:F9'

  local apksigner_out="Signer #1 certificate DN: CN=Reeve Mobile, O=Reeve, C=PL
Signer #1 certificate SHA-256 digest: ${rel_lower}
Signer #1 certificate SHA-1 digest: d87042a0e92bc318395a8547d65bda1072af6ef7
Signer #1 certificate MD5 digest: 0dcb65e0c4057793a0f975fe60ef40b1"

  echo "== verify-assetlinks.sh --selftest =="

  st_check "apksigner's lowercase unseparated digest becomes UPPERCASE colon-hex" \
    "$(fp_to_colon_hex "${rel_lower}")" "${rel_colon}"
  st_check "keytool's UPPERCASE colon-hex round-trips unchanged" \
    "$(fp_to_colon_hex "${rel_colon}")" "${rel_colon}"
  st_check "the converted value satisfies check #7's assetlinks.json shape rule" \
    "$(printf '%s' "$(fp_to_colon_hex "${rel_lower}")" | grep -Ec '^([0-9A-F]{2}:){31}[0-9A-F]{2}$')" "1"

  st_refuses 'an EMPTY capture is refused as "captured nothing", not turned into a fingerprint' '' 2
  st_refuses 'a whitespace-and-colons-only capture is refused as "captured nothing"' ' : : '   2
  st_refuses "a tool's error message is refused as a non-digest" 'Not a signed jar file'        1
  st_refuses 'a 64-character NON-hex capture is refused (length alone cannot catch this)' \
    'zzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzz'                          1
  st_refuses 'a SHA-1 digest is refused'   'd87042a0e92bc318395a8547d65bda1072af6ef7'           1
  st_refuses 'a truncated digest is refused' "${rel_lower%??}"                                  1

  st_check "the release digest is parsed out of a real apksigner block" \
    "$(printf '%s\n' "${apksigner_out}" | apksigner_digests)" "${rel_lower}"
  st_check "the SHA-1/MD5 lines in that same block are NOT mistaken for the SHA-256 digest" \
    "$(printf '%s\n' "${apksigner_out}" | apksigner_digests | grep -c .)" "1"
  st_check "apksigner output with no digest line yields nothing (never an empty 'success')" \
    "$(printf 'DOES NOT VERIFY\n' | apksigner_digests; printf '<%s>' "$?")" "<1>"

  local st_body
  st_body="$(mktemp)"
  printf '[{"relation":["delegate_permission/common.get_login_creds"],"target":{"namespace":"android_app","package_name":"dev.reeve_iot.mobile","sha256_cert_fingerprints":["%s"]}}]\n' \
    "${rel_colon}" >"${st_body}"

  local st_log st_before_fail
  st_log="$(mktemp)"
  st_before_fail="${fail}"

  cross_check_fingerprint "${rel_colon}" "${st_body}" '' >"${st_log}" 2>&1
  st_check "a MATCHING certificate reports OK" \
    "$(sed -n 's/^  \([A-Z]*\).*/\1/p' "${st_log}")" "OK"

  cross_check_fingerprint "${dbg_colon}" "${st_body}" '' >"${st_log}" 2>&1
  st_check "a NON-matching certificate reports FAIL" \
    "$(sed -n 's/^  \([A-Z]*\).*/\1/p' "${st_log}")" "FAIL"
  st_check "the mismatch message names the APK's certificate" \
    "$(grep -Fc "${dbg_colon}" "${st_log}")" "1"
  st_check "the mismatch message names what the statement trusts" \
    "$(grep -Fc "${rel_colon}" "${st_log}")" "1"

  cross_check_fingerprint '' "${st_body}" 'diagnostic-marker' >"${st_log}" 2>&1
  st_check "an UNREADABLE certificate reports FAIL, not WARN" \
    "$(sed -n 's/^  \([A-Z]*\).*/\1/p' "${st_log}")" "FAIL"
  st_check "that failure carries the tool diagnostic" \
    "$(grep -Fc 'diagnostic-marker' "${st_log}")" "1"
  st_check "those three verdicts moved the FAILURE counter by exactly 2 (so the exit code follows)" \
    "$((fail - st_before_fail))" "2"

  fail="${st_before_fail}"
  rm -f "${st_body}" "${st_log}"

  local st_zipdir st_zip_tool st_unzip_status
  st_zipdir="$(mktemp -d)"
  mkdir -p "${st_zipdir}/META-INF"
  printf 'PRETEND-PKCS7-SIGNATURE-BLOCK' >"${st_zipdir}/META-INF/ANDROIDD.RSA"
  st_zip_tool="$(command -v zip 2>/dev/null || command -v jar 2>/dev/null)"
  if [[ -z "${st_zip_tool}" ]]; then
    printf '  FAIL  %s\n' "cannot build the unzip-status fixture: neither zip nor jar is on PATH (this check must not be skipped silently)"
    failures=$((failures + 1))
  else
    case "${st_zip_tool}" in
      */zip) ( cd "${st_zipdir}" && "${st_zip_tool}" -q -r fixture.zip META-INF ) ;;
      */jar) ( cd "${st_zipdir}" && "${st_zip_tool}" cf fixture.zip META-INF ) ;;
    esac
    unzip -p "${st_zipdir}/fixture.zip" 'META-INF/*.RSA' 'META-INF/*.DSA' 'META-INF/*.EC' \
      >"${st_zipdir}/sig.bin" 2>/dev/null
    st_unzip_status=$?
    st_check "the v1 fallback keeps a signature block that unzip wrote while exiting ${st_unzip_status} (status must not gate it)" \
      "$([[ -s "${st_zipdir}/sig.bin" ]] && printf 'captured' || printf 'discarded')" "captured"
  fi
  rm -rf "${st_zipdir}"

  local TAB
  TAB="$(printf '\t')"

  local xt_custom_scheme_only='          E: activity (line=66)
            A: http://schemas.android.com/apk/res/android:name(0x01010003)="dev.reeve_iot.mobile.MainActivity" (Raw: "dev.reeve_iot.mobile.MainActivity")
              E: intent-filter (line=67)
                  E: action (line=68)
                    A: http://schemas.android.com/apk/res/android:name(0x01010003)="android.intent.action.MAIN" (Raw: "android.intent.action.MAIN")
                  E: category (line=69)
                    A: http://schemas.android.com/apk/res/android:name(0x01010003)="android.intent.category.LAUNCHER" (Raw: "android.intent.category.LAUNCHER")
          E: activity (line=73)
            A: http://schemas.android.com/apk/res/android:name(0x01010003)="crc64ea2d3100eb5f5ab3.WebAuthenticationCallbackActivity" (Raw: "crc64ea2d3100eb5f5ab3.WebAuthenticationCallbackActivity")
              E: intent-filter (line=74)
                  E: action (line=75)
                    A: http://schemas.android.com/apk/res/android:name(0x01010003)="android.intent.action.VIEW" (Raw: "android.intent.action.VIEW")
                  E: category (line=76)
                    A: http://schemas.android.com/apk/res/android:name(0x01010003)="android.intent.category.DEFAULT" (Raw: "android.intent.category.DEFAULT")
                  E: category (line=77)
                    A: http://schemas.android.com/apk/res/android:name(0x01010003)="android.intent.category.BROWSABLE" (Raw: "android.intent.category.BROWSABLE")
                  E: data (line=78)
                    A: http://schemas.android.com/apk/res/android:host(0x01010028)="auth-callback" (Raw: "auth-callback")
                  E: data (line=79)
                    A: http://schemas.android.com/apk/res/android:scheme(0x01010027)="dev.reeve-iot.mobile" (Raw: "dev.reeve-iot.mobile")
          E: service (line=82)
            A: http://schemas.android.com/apk/res/android:name(0x01010003)="dev.reeve_iot.mobile.ReeveCommissioningService" (Raw: "dev.reeve_iot.mobile.ReeveCommissioningService")'

  local xt_applinks_ok='              E: intent-filter (line=90)
                A: http://schemas.android.com/apk/res/android:autoVerify(0x010104ee)=true
                  E: action (line=91)
                    A: http://schemas.android.com/apk/res/android:name(0x01010003)="android.intent.action.VIEW" (Raw: "android.intent.action.VIEW")
                  E: category (line=92)
                    A: http://schemas.android.com/apk/res/android:name(0x01010003)="android.intent.category.DEFAULT" (Raw: "android.intent.category.DEFAULT")
                  E: category (line=93)
                    A: http://schemas.android.com/apk/res/android:name(0x01010003)="android.intent.category.BROWSABLE" (Raw: "android.intent.category.BROWSABLE")
                  E: data (line=94)
                    A: http://schemas.android.com/apk/res/android:scheme(0x01010027)="https" (Raw: "https")
                  E: data (line=95)
                    A: http://schemas.android.com/apk/res/android:host(0x01010028)="reeve.example.org" (Raw: "reeve.example.org")'

  local xt_applinks_mismatch="${xt_applinks_ok//reeve.example.org/apps.example.com}"

  local xt_both="${xt_custom_scheme_only}
${xt_applinks_ok}"

  st_check "the custom-scheme-only build yields NO App Links host (auth-callback is NOT one)" \
    "$(printf '%s\n' "${xt_custom_scheme_only}" | applinks_hosts)" ""
  st_check "a correct https App Links filter yields its host, autoVerify flagged" \
    "$(printf '%s\n' "${xt_applinks_ok}" | applinks_hosts)" "reeve.example.org${TAB}-${TAB}-${TAB}1"
  st_check "a mismatching App Links filter yields the OTHER host" \
    "$(printf '%s\n' "${xt_applinks_mismatch}" | applinks_hosts)" "apps.example.com${TAB}-${TAB}-${TAB}1"
  st_check "a custom-scheme filter alongside a real one contributes NOTHING to the host set" \
    "$(printf '%s\n' "${xt_both}" | applinks_hosts)" "reeve.example.org${TAB}-${TAB}-${TAB}1"

  st_check "an https VIEW filter WITHOUT category.BROWSABLE is not an App Links filter" \
    "$(printf '%s\n' "${xt_applinks_ok//android.intent.category.BROWSABLE/android.intent.category.APP_BROWSER}" | applinks_hosts)" ""
  st_check "a VIEW+BROWSABLE filter on http:// (not https) is not an App Links filter" \
    "$(printf '%s\n' "${xt_applinks_ok//\"https\"/\"http\"}" | applinks_hosts)" ""

  local xt_multi="${xt_applinks_ok}
                  E: data (line=96)
                    A: http://schemas.android.com/apk/res/android:host(0x01010028)=\"www.reeve.example.org\" (Raw: \"www.reeve.example.org\")"
  st_check "several hosts in one App Links filter all come back, one row each" \
    "$(printf '%s\n' "${xt_multi}" | applinks_hosts | tr '\n' ' ' | sed 's/ *$//')" \
    "reeve.example.org${TAB}-${TAB}-${TAB}1 www.reeve.example.org${TAB}-${TAB}-${TAB}1"

  local xt_prefix="${xt_applinks_ok}
                  E: data (line=96)
                    A: http://schemas.android.com/apk/res/android:pathPrefix(0x0101002c)=\"/app\" (Raw: \"/app\")"
  st_check "android:pathPrefix is carried through, not silently dropped" \
    "$(printf '%s\n' "${xt_prefix}" | applinks_hosts)" "reeve.example.org${TAB}/app${TAB}-${TAB}1"

  st_check "a filter without autoVerify is reported with the flag clear" \
    "$(printf '%s\n' "${xt_applinks_ok//android:autoVerify(0x010104ee)=true/android:label(0x01010001)=@0x7f0f0001}" | applinks_hosts)" \
    "reeve.example.org${TAB}-${TAB}-${TAB}0"

  st_check "v1 aapt's short android: attribute spelling parses identically to aapt2's URI form" \
    "$(printf '%s\n' "${xt_applinks_ok//http:\/\/schemas.android.com\/apk\/res\/android:/android:}" | applinks_hosts)" \
    "reeve.example.org${TAB}-${TAB}-${TAB}1"

  st_check "an unresolved @resource host is surfaced, not dropped" \
    "$(printf '%s\n' "${xt_applinks_ok//\"reeve.example.org\" (Raw: \"reeve.example.org\")/@0x7f0a0001}" | applinks_hosts)" \
    "!unresolved:@0x7f0a0001${TAB}-${TAB}-${TAB}1"

  st_check "an uppercase android:scheme=\"HTTPS\" is NOT an App Links filter (Android matches case-sensitively)" \
    "$(printf '%s\n' "${xt_applinks_ok//\"https\" (Raw: \"https\")/\"HTTPS\" (Raw: \"HTTPS\")}" | applinks_hosts)" ""

  local xt_applinks_then_custom="${xt_applinks_ok}
              E: intent-filter (line=100)
                  E: action (line=101)
                    A: http://schemas.android.com/apk/res/android:name(0x01010003)=\"android.intent.action.VIEW\" (Raw: \"android.intent.action.VIEW\")
                  E: category (line=102)
                    A: http://schemas.android.com/apk/res/android:name(0x01010003)=\"android.intent.category.BROWSABLE\" (Raw: \"android.intent.category.BROWSABLE\")
                  E: data (line=103)
                    A: http://schemas.android.com/apk/res/android:host(0x01010028)=\"auth-callback\" (Raw: \"auth-callback\")
                  E: data (line=104)
                    A: http://schemas.android.com/apk/res/android:scheme(0x01010027)=\"dev.reeve-iot.mobile\" (Raw: \"dev.reeve-iot.mobile\")"
  st_check "an App Links filter FOLLOWED by a sibling filter is still emitted (flushed at the sibling, not only at EOF)" \
    "$(printf '%s\n' "${xt_applinks_then_custom}" | applinks_hosts)" "reeve.example.org${TAB}-${TAB}-${TAB}1"

  local xt_host_outside="              E: meta-data (line=110)
                A: http://schemas.android.com/apk/res/android:host(0x01010028)=\"stray.example.com\" (Raw: \"stray.example.com\")
${xt_applinks_ok}"
  st_check "an android:host outside every intent-filter is ignored" \
    "$(printf '%s\n' "${xt_host_outside}" | applinks_hosts)" "reeve.example.org${TAB}-${TAB}-${TAB}1"

  local xt_all_loose='              E: meta-data (line=110)
                A: http://schemas.android.com/apk/res/android:name(0x01010003)="android.intent.action.VIEW" (Raw: "android.intent.action.VIEW")
                A: http://schemas.android.com/apk/res/android:name(0x01010003)="android.intent.category.BROWSABLE" (Raw: "android.intent.category.BROWSABLE")
                A: http://schemas.android.com/apk/res/android:scheme(0x01010027)="https" (Raw: "https")
                A: http://schemas.android.com/apk/res/android:host(0x01010028)="stray.example.com" (Raw: "stray.example.com")'
  st_check "VIEW + BROWSABLE + https + host scattered OUTSIDE any intent-filter declare nothing" \
    "$(printf '%s\n' "${xt_all_loose}" | applinks_hosts)" ""

  st_check "a plain =\"value\" attribute with no (Raw: ...) suffix is read the same way" \
    "$(printf '%s\n' "${xt_applinks_ok// (Raw: \"reeve.example.org\")/}" | applinks_hosts)" \
    "reeve.example.org${TAB}-${TAB}-${TAB}1"

  st_check "host_matches: an exact host matches"        "$(host_matches 'reeve.example.org' 'reeve.example.org'; printf '%s' $?)" "0"
  st_check "host_matches: a different host does not"    "$(host_matches 'apps.example.com' 'reeve.example.org'; printf '%s' $?)" "1"
  st_check "host_matches: an UPPERCASE host under test is lowercased (Android lowercases the URI)" \
    "$(host_matches 'reeve.example.org' 'REEVE.Example.ORG'; printf '%s' $?)" "0"
  st_check "host_matches: a MIXED-CASE declared host does NOT match (Android compares the manifest verbatim)" \
    "$(host_matches 'Reeve.Example.ORG' 'reeve.example.org'; printf '%s' $?)" "1"
  st_check "host_matches: an empty host under test matches nothing, not even *" \
    "$(host_matches '*' ''; printf '%s' $?)" "1"
  st_check "host_matches: an empty declared host matches nothing" \
    "$(host_matches '' 'reeve.example.org'; printf '%s' $?)" "1"
  st_check "host_matches: *.example.org covers the apex example.org"      "$(host_matches '*.example.org' 'example.org'; printf '%s' $?)" "0"
  st_check "host_matches: *.example.org covers a subdomain"             "$(host_matches '*.example.org' 'reeve.example.org'; printf '%s' $?)" "0"
  st_check "host_matches: *.example.org does NOT cover example.org.evil.tld (no substring matching)" \
    "$(host_matches '*.example.org' 'example.org.evil.tld'; printf '%s' $?)" "1"
  st_check "host_matches: a bare * covers anything" "$(host_matches '*' 'reeve.example.org'; printf '%s' $?)" "0"
  st_check "host_matches: an exact host is NOT a suffix match (example.org vs evil-example.org)" \
    "$(host_matches 'example.org' 'evil-example.org'; printf '%s' $?)" "1"
  st_check "host_matches: an exact host is NOT a prefix match (reeve.example.org vs reeve.example.org.evil.tld)" \
    "$(host_matches 'reeve.example.org' 'reeve.example.org.evil.tld'; printf '%s' $?)" "1"

  local st_dh_pass st_dh_fail
  st_log="$(mktemp)"
  st_dh_pass="${pass}"
  st_dh_fail="${fail}"

  report_declared_host "$(printf '%s\n' "${xt_custom_scheme_only}" | applinks_hosts)" 'reeve.example.org' 'aapt2' >"${st_log}" 2>&1
  st_check "a custom-scheme-only build reports WARN — not FAIL and not OK" \
    "$(sed -n 's/^  \([A-Z]*\).*/\1/p' "${st_log}")" "WARN"
  st_check "that WARN says the build declares no App Links host" \
    "$(grep -c 'declares NO https App Links intent-filter' "${st_log}")" "1"
  st_check "that WARN never presents auth-callback as a declared host" \
    "$(grep -Fc 'auth-callback' "${st_log}")" "0"

  report_declared_host "$(printf '%s\n' "${xt_applinks_ok}" | applinks_hosts)" 'reeve.example.org' 'aapt2' >"${st_log}" 2>&1
  st_check "a matching App Links host reports OK, with no trailing caveats" \
    "$(sed -n 's/^  \([A-Z]*\).*/\1/p' "${st_log}" | tr '\n' ' ' | sed 's/ *$//')" "OK"
  st_check "the OK message names the host(s) the APK declares" \
    "$(grep -Fc 'App Links host(s) [reeve.example.org]' "${st_log}")" "1"
  st_check "the OK message names the host under test" \
    "$(grep -Fc 'the host under test (reeve.example.org)' "${st_log}")" "1"

  report_declared_host "$(printf '%s\n' "${xt_applinks_mismatch}" | applinks_hosts)" 'reeve.example.org' 'aapt2' >"${st_log}" 2>&1
  st_check "a genuine host mismatch reports FAIL" \
    "$(sed -n 's/^  \([A-Z]*\).*/\1/p' "${st_log}")" "FAIL"
  st_check "the mismatch names the host the APK declares" \
    "$(grep -Fc 'App Links host(s) [apps.example.com]' "${st_log}")" "1"
  st_check "the mismatch names the host under test as the thing compared against" \
    "$(grep -Fc 'the host under test (reeve.example.org)' "${st_log}")" "1"
  st_check "the mismatch tells a self-hoster it is a property of the APK, not of their server" \
    "$(grep -c 'property of this APK, not of your server' "${st_log}")" "1"

  st_check "those three verdicts moved the counters by exactly +1 pass and +1 fail (WARN moves neither)" \
    "$((pass - st_dh_pass)):$((fail - st_dh_fail))" "1:1"

  report_declared_host "$(printf '%s\n' "${xt_applinks_ok//\"reeve.example.org\" (Raw: \"reeve.example.org\")/@0x7f0a0001}" | applinks_hosts)" \
    'reeve.example.org' 'aapt2' >"${st_log}" 2>&1
  st_check "an UNRESOLVED App Links host reports WARN, not a manufactured mismatch FAIL" \
    "$(sed -n 's/^  \([A-Z]*\).*/\1/p' "${st_log}")" "WARN"
  st_check "that WARN says the declared host is UNKNOWN rather than naming a resource id as a host" \
    "$(grep -c 'the declared host is UNKNOWN' "${st_log}")" "1"
  st_check "an unresolved host is never presented as a declared App Links host" \
    "$(grep -Fc 'declares App Links host(s)' "${st_log}")" "0"

  local st_dh_fail2="${fail}"
  check_declared_host '/opt/sdk/build-tools/36.0.0/aapt2' '' 'reeve.example.org' >"${st_log}" 2>&1
  st_check "an EMPTY tool capture reports FAIL, never 'this build declares no host'" \
    "$(sed -n 's/^  \([A-Z]*\).*/\1/p' "${st_log}")" "FAIL"
  st_check "that empty-capture FAIL does NOT reuse the no-App-Links-filter wording" \
    "$(grep -c 'declares NO https App Links intent-filter' "${st_log}")" "0"
  st_check "the empty-capture FAIL moved the failure counter (so the exit code follows)" \
    "$((fail - st_dh_fail2))" "1"

  check_declared_host '' '' 'reeve.example.org' >"${st_log}" 2>&1
  st_check "no aapt2/aapt at all reports WARN and says the check did NOT run" \
    "$(sed -n 's/^  \([A-Z]*\).*/\1/p' "${st_log}")" "WARN"
  st_check "that WARN states the check did not run, rather than implying a verdict" \
    "$(grep -c 'did NOT run' "${st_log}")" "1"

  check_declared_host '/opt/sdk/build-tools/36.0.0/aapt2' "${xt_applinks_ok}" 'reeve.example.org' >"${st_log}" 2>&1
  st_check "a non-empty tree is dispatched through to the host comparison" \
    "$(sed -n 's/^  \([A-Z]*\).*/\1/p' "${st_log}")" "OK"

  pass="${st_dh_pass}"
  fail="${st_dh_fail}"
  rm -f "${st_log}"

  st_check "find_apksigner returns 1 (and does not abort) when no SDK exists anywhere" \
    "$( ( PATH=/nonexistent; ANDROID_HOME=/nonexistent; ANDROID_SDK_ROOT=/nonexistent; HOME=/nonexistent
          find_apksigner >/dev/null 2>&1; printf '%s' "$?" ) )" "1"
  st_check "usage() ends with the exit-status rule" \
    "$(usage | sed '/^[[:space:]]*$/d' | tail -1 | sed 's/^[[:space:]]*//')" "Every check runs regardless of earlier failures; the script exits non-zero if ANY failed."
  st_check "usage() does not leak the internal set -u / pipefail rationale" \
    "$(usage | grep -c 'pipefail')" "0"
  st_check "usage() documents the three declared-host outcomes" \
    "$(usage | grep -c 'it declares no https App Links filter at all')" "1"

  st_check "find_build_tool aapt2 returns 1 (and does not abort) when no SDK exists anywhere" \
    "$( ( PATH=/nonexistent; ANDROID_HOME=/nonexistent; ANDROID_SDK_ROOT=/nonexistent; HOME=/nonexistent
          find_build_tool aapt2 >/dev/null 2>&1; printf '%s' "$?" ) )" "1"

  local st_sdk st_sentinel='reeve-selftest-build-tool'
  st_sdk="$(mktemp -d)"
  mkdir -p "${st_sdk}/build-tools/9.0.0" "${st_sdk}/build-tools/36.0.0"
  printf '#!/bin/sh\nexit 0\n' >"${st_sdk}/build-tools/9.0.0/${st_sentinel}"
  printf '#!/bin/sh\nexit 0\n' >"${st_sdk}/build-tools/36.0.0/${st_sentinel}"
  chmod +x "${st_sdk}/build-tools/9.0.0/${st_sentinel}" "${st_sdk}/build-tools/36.0.0/${st_sentinel}"
  st_check "find_build_tool finds a build-tool under \$ANDROID_HOME when it is NOT on PATH" \
    "$( ANDROID_HOME="${st_sdk}" ANDROID_SDK_ROOT=/nonexistent find_build_tool "${st_sentinel}" )" \
    "${st_sdk}/build-tools/36.0.0/${st_sentinel}"
  st_check "find_build_tool picks build-tools 36.0.0 over 9.0.0 (version sort, not lexical)" \
    "$( ANDROID_HOME="${st_sdk}" ANDROID_SDK_ROOT=/nonexistent find_build_tool "${st_sentinel}" | sed 's#.*/build-tools/##; s#/.*##' )" \
    "36.0.0"
  st_check "find_build_tool searches \$ANDROID_SDK_ROOT too, not only \$ANDROID_HOME" \
    "$( ANDROID_HOME=/nonexistent ANDROID_SDK_ROOT="${st_sdk}" find_build_tool "${st_sentinel}" )" \
    "${st_sdk}/build-tools/36.0.0/${st_sentinel}"
  mkdir -p "${st_sdk}/onpath"
  printf '#!/bin/sh\nexit 0\n' >"${st_sdk}/onpath/${st_sentinel}"
  chmod +x "${st_sdk}/onpath/${st_sentinel}"
  st_check "find_build_tool honours the tool NAME and prefers a copy on PATH over the SDK" \
    "$( PATH="${st_sdk}/onpath:${PATH}" ANDROID_HOME="${st_sdk}" ANDROID_SDK_ROOT=/nonexistent \
        find_build_tool "${st_sentinel}" )" "${st_sdk}/onpath/${st_sentinel}"
  rm -rf "${st_sdk}"

  echo
  if [[ "${failures}" -eq 0 ]]; then
    echo "selftest: PASS"
    return 0
  fi
  echo "selftest: ${failures} FAILED"
  return 1
}

if [[ "${DO_SELFTEST}" = "1" ]]; then
  selftest
  exit $?
fi

if [[ -z "${BASE_URL}" ]]; then
  usage >&2
  exit 2
fi

echo "== verify-assetlinks.sh: ${BASE_URL} =="
echo

PATH_PART="$(printf '%s' "${BASE_URL}" | sed -E 's#^[a-zA-Z]+://[^/]+##')"
if [[ -n "${PATH_PART}" ]] && [[ "${PATH_PART}" != "/" ]]; then
  bad "base URL carries a path (${PATH_PART}) — pass the ORIGIN only, e.g. https://reeve.example.com, not a sub-path; Android verifies the origin's /.well-known/assetlinks.json and there is no subpath form"
else
  ok "base URL is a bare origin"
fi

PORT="$(printf '%s' "${BASE_URL}" | sed -nE 's#^[a-zA-Z]+://[^/:]+:([0-9]+).*#\1#p')"
if [[ -n "${PORT}" ]] && [[ "${PORT}" != "443" ]]; then
  warn "base URL carries an explicit non-443 port (:${PORT}). Android fetches port 443 unless the APK's manifest declares android:port — a green run against :${PORT} does not mean the app can verify"
else
  ok "no non-443 port in the base URL"
fi

case "${BASE_URL}" in
  https://*) ok "scheme is https" ;;
  http://*) bad "scheme is http — Android's Digital Asset Links verifier only ever fetches https. Never test the http URL: the live ingress already redirects it and the redirect itself is harmless (checked in #5), but testing http here proves nothing about verification" ;;
  *) bad "unrecognised scheme in ${BASE_URL}" ;;
esac

TARGET_URL="${BASE_URL%/}/.well-known/assetlinks.json"
echo
echo "-- fetching ${TARGET_URL} --"

TLS_ERR_FILE="$(mktemp)"
trap 'rm -f "${TLS_ERR_FILE}"' EXIT
if curl -sS -o /dev/null "${TARGET_URL}" 2>"${TLS_ERR_FILE}"; then
  ok "TLS chain validates against the system trust store (no -k needed)"
else
  CURL_EXIT=$?
  if [[ "${CURL_EXIT}" -eq 60 ]]; then
    bad "TLS certificate is not publicly trusted (curl exit 60). This machine's trust store may not be the one Android ships with — a private/internal CA silently 'validates' here and nowhere else"
  else
    bad "could not connect at all (curl exit ${CURL_EXIT}): $(cat "${TLS_ERR_FILE}")"
    echo
    echo "TOTAL: ${pass} passed, ${fail} failed"
    exit 1
  fi
fi

HEADERS_FILE="$(mktemp)"
BODY_FILE="$(mktemp)"
trap 'rm -f "${TLS_ERR_FILE}" "${HEADERS_FILE}" "${BODY_FILE}"' EXIT
HTTP_CODE="$(curl -sS -D "${HEADERS_FILE}" -o "${BODY_FILE}" -w '%{http_code}' "${TARGET_URL}" 2>/dev/null)"
if [[ "${HTTP_CODE}" = "200" ]]; then
  ok "HTTP 200"
else
  bad "HTTP ${HTTP_CODE} (expected 200)"
  LOCATION="$(grep -i '^location:' "${HEADERS_FILE}" | tr -d '\r' || true)"
  if [[ -n "${LOCATION}" ]]; then
    bad "redirected: ${LOCATION} — Android does NOT follow redirects here; whatever answers this URL directly must be the statement itself"
  fi
fi

CONTENT_TYPE="$(grep -i '^content-type:' "${HEADERS_FILE}" | tr -d '\r' | sed 's/^[Cc]ontent-[Tt]ype: *//' | head -1)"
case "${CONTENT_TYPE}" in
  application/json*)
    ok "Content-Type: ${CONTENT_TYPE}"
    ;;
  text/html*)
    if [[ "${HTTP_CODE}" = "200" ]]; then
      bad "Content-Type: ${CONTENT_TYPE} with HTTP 200 — this is the SPA fallback (or a reverse-proxy rewrite swallowing the path). This is EXACTLY the failure Reeve's live deployment had: 200 OK, text/html, and every uptime monitor reads it as healthy"
    else
      bad "Content-Type: ${CONTENT_TYPE} (expected application/json)"
    fi
    ;;
  "")
    bad "no Content-Type header at all"
    ;;
  *)
    bad "Content-Type: ${CONTENT_TYPE} (expected application/json)"
    ;;
esac

if command -v jq >/dev/null 2>&1; then
  if jq -e . "${BODY_FILE}" >/dev/null 2>&1; then
    ok "body is valid JSON"
    NAMESPACE_COUNT="$(jq '[.[] | select(.target.namespace != "android_app")] | length' "${BODY_FILE}" 2>/dev/null || echo "?")"
    if [[ "${NAMESPACE_COUNT}" = "0" ]]; then
      ok "every statement's target.namespace is android_app"
    else
      bad "found a statement whose target.namespace is not android_app"
    fi
    PACKAGE_NAME="$(jq -r '.[0].target.package_name // empty' "${BODY_FILE}" 2>/dev/null)"
    if [[ -n "${PACKAGE_NAME}" ]]; then
      ok "package_name: ${PACKAGE_NAME}"
    else
      bad "could not read target.package_name from the first statement"
    fi
    HANDLE_ALL="$(jq -e '.[0].relation | index("delegate_permission/common.handle_all_urls")' "${BODY_FILE}" >/dev/null 2>&1 && echo yes || echo no)"
    GET_CREDS="$(jq -e '.[0].relation | index("delegate_permission/common.get_login_creds")' "${BODY_FILE}" >/dev/null 2>&1 && echo yes || echo no)"
    [[ "${HANDLE_ALL}" = "yes" ]] && ok "relation includes delegate_permission/common.handle_all_urls (App Links)" || warn "relation is missing delegate_permission/common.handle_all_urls — fine if App Links are intentionally not used"
    [[ "${GET_CREDS}" = "yes" ]] && ok "relation includes delegate_permission/common.get_login_creds (passkeys)" || warn "relation is missing delegate_permission/common.get_login_creds — passkey credential sharing will not work"
    FP_COUNT="$(jq '.[0].target.sha256_cert_fingerprints | length' "${BODY_FILE}" 2>/dev/null || echo 0)"
    if [[ "${FP_COUNT}" -gt 1 ]] 2>/dev/null; then
      warn "${FP_COUNT} signing certificates are trusted — every one of them can claim this domain's App Links AND request your users' passkeys. Confirm that is intentional (your own build, or a key-rotation window)"
    fi
    BAD_FP=0
    while IFS= read -r fp; do
      [[ -z "${fp}" ]] && continue
      if printf '%s' "${fp}" | grep -Eq '^([0-9A-F]{2}:){31}[0-9A-F]{2}$'; then
        ok "fingerprint ${fp} is well-formed (32 UPPERCASE hex byte pairs, colon-separated)"
      else
        bad "fingerprint '${fp}' is NOT well-formed — Android requires 32 UPPERCASE hex byte pairs separated by colons; \`apksigner --print-certs\` prints the same bytes lowercase and unseparated, which looks plausible and never verifies"
        BAD_FP=1
      fi
    done <<EOF_FP
$(jq -r '.[0].target.sha256_cert_fingerprints[]? // empty' "${BODY_FILE}" 2>/dev/null)
EOF_FP
    if [[ "${FP_COUNT}" = "0" ]] && [[ "${BAD_FP}" = "0" ]]; then
      bad "no sha256_cert_fingerprints at all"
    fi
  else
    bad "body is not valid JSON"
  fi
else
  warn "jq not found on PATH — skipping body-shape checks (namespace/package_name/relations/fingerprints). Install jq to get full coverage"
fi

AGE="$(grep -i '^age:' "${HEADERS_FILE}" | tr -d '\r' || true)"
CF_CACHE="$(grep -i '^cf-cache-status:' "${HEADERS_FILE}" | tr -d '\r' || true)"
[[ -n "${AGE}" ]] && warn "response carries ${AGE} — it may be a cached answer; re-run after purging any CDN cache if you just changed the statement"
[[ -n "${CF_CACHE}" ]] && warn "response carries ${CF_CACHE}"

ROBOTS_URL="${BASE_URL%/}/robots.txt"
ROBOTS_BODY="$(curl -sS "${ROBOTS_URL}" 2>/dev/null || true)"
if printf '%s' "${ROBOTS_BODY}" | grep -qi '^Disallow:[[:space:]]*/\.well-known'; then
  bad "robots.txt disallows /.well-known/ — Google's verifier respects robots.txt and will refuse to fetch the statement"
else
  ok "robots.txt does not disallow /.well-known/"
fi

echo
echo "-- Google's digitalassetlinks.googleapis.com verifier --"
if [[ "${DO_GOOGLE}" = "1" ]]; then
  HOST_ONLY="$(printf '%s' "${BASE_URL}" | sed -E 's#^[a-zA-Z]+://##; s#[:/].*##')"
  PACKAGE_FOR_GOOGLE="${PACKAGE_NAME:-dev.reeve_iot.mobile}"
  GOOGLE_RESPONSE="$(curl -sS -G "https://digitalassetlinks.googleapis.com/v1/statements:list" \
    --data-urlencode "source.web.site=https://${HOST_ONLY}" \
    --data-urlencode "relation=delegate_permission/common.handle_all_urls" \
    2>/dev/null || true)"
  if [[ -z "${GOOGLE_RESPONSE}" ]]; then
    bad "no response from digitalassetlinks.googleapis.com (network issue, or offline — pass --no-google to skip this check)"
  elif command -v jq >/dev/null 2>&1; then
    ERROR_CODE="$(printf '%s' "${GOOGLE_RESPONSE}" | jq -r '.errorCode[]? // empty' 2>/dev/null)"
    DEBUG_STRING="$(printf '%s' "${GOOGLE_RESPONSE}" | jq -r '.debugString // empty' 2>/dev/null)"
    if [[ -n "${ERROR_CODE}" ]]; then
      bad "Google's verifier could not fetch/parse the statement — errorCode: ${ERROR_CODE}"
    else
      MATCHED="$(printf '%s' "${GOOGLE_RESPONSE}" | jq -r --arg pkg "${PACKAGE_FOR_GOOGLE}" \
        '[(.statements // [])[] | select(.target.androidApp.packageName == $pkg)] | length' 2>/dev/null)"
      if [[ "${MATCHED:-0}" -gt 0 ]] 2>/dev/null; then
        ok "Google's verifier confirms the link (handle_all_urls, target ${PACKAGE_FOR_GOOGLE})"
      else
        bad "Google's verifier fetched the statement but found no handle_all_urls entry for target package ${PACKAGE_FOR_GOOGLE} (it may list a different/no package, or nothing at all)"
      fi
    fi
    [[ -n "${DEBUG_STRING}" ]] && echo "         debugString: ${DEBUG_STRING}"
  else
    warn "jq not found — printing Google's raw response instead of parsing it:"
    echo "${GOOGLE_RESPONSE}"
  fi
  warn "maxAge is ~600s — Google's verifier caches its own fetch; re-run this script about ten minutes after changing the statement before trusting a red result"
else
  warn "skipped Google's verifier (--no-google)"
fi

if [[ -n "${APK}" ]]; then
  echo
  echo "-- --apk ${APK}: signing certificate + declared App Links host --"
  if [[ ! -f "${APK}" ]]; then
    bad "--apk ${APK}: file not found"
  else
    APK_FP=""
    APK_FP_DIAG=""

    APKSIGNER_BIN="$(find_apksigner || true)"
    if [[ -n "${APKSIGNER_BIN}" ]]; then
      APKSIGNER_OUT="$("${APKSIGNER_BIN}" verify --print-certs "${APK}" 2>&1)"
      APKSIGNER_STATUS=$?
      if [[ "${APKSIGNER_STATUS}" -ne 0 ]]; then
        APK_FP_DIAG="${APKSIGNER_BIN} verify exited ${APKSIGNER_STATUS}: $(printf '%s' "${APKSIGNER_OUT}" | head -3 | tr '\n' ' ')"
      else
        APK_DIGESTS="$(printf '%s\n' "${APKSIGNER_OUT}" | apksigner_digests)"
        if [[ -z "${APK_DIGESTS}" ]]; then
          APK_FP_DIAG="${APKSIGNER_BIN} verified the APK but printed no 'certificate SHA-256 digest' line."
        else
          APK_DIGEST_COUNT="$(printf '%s\n' "${APK_DIGESTS}" | grep -c .)"
          if [[ "${APK_DIGEST_COUNT}" -gt 1 ]]; then
            warn "${APK_DIGEST_COUNT} signing certificates on this APK; checking the first. All: $(printf '%s' "${APK_DIGESTS}" | tr '\n' ' ')"
          fi
          APK_FP_RAW="$(printf '%s\n' "${APK_DIGESTS}" | head -1)"
          APK_FP="$(fp_to_colon_hex "${APK_FP_RAW}")" \
            || APK_FP_DIAG="${APKSIGNER_BIN} printed '${APK_FP_RAW}', which is not a 32-byte SHA-256 digest."
        fi
      fi
    else
      APK_FP_DIAG="apksigner not found (not on PATH, and no build-tools/*/apksigner under \$ANDROID_HOME, \$ANDROID_SDK_ROOT or ~/Android/Sdk)."
      if command -v keytool >/dev/null 2>&1 && command -v unzip >/dev/null 2>&1; then
        APK_TMP="$(mktemp -d)"
        unzip -p "${APK}" 'META-INF/*.RSA' 'META-INF/*.DSA' 'META-INF/*.EC' >"${APK_TMP}/sig.bin" 2>/dev/null
        if [[ -s "${APK_TMP}/sig.bin" ]]; then
          APK_FP_RAW="$(keytool -printcert -file "${APK_TMP}/sig.bin" 2>/dev/null | sed -n 's/.*SHA256: *//p' | head -1)"
          APK_FP="$(fp_to_colon_hex "${APK_FP_RAW}")" \
            || APK_FP_DIAG="${APK_FP_DIAG} The v1 JAR-signature fallback found a signature block but keytool yielded no usable SHA-256 from it."
          [[ -n "${APK_FP}" ]] && warn "read the certificate from the v1 JAR signature block (apksigner absent). Install Android SDK build-tools to check v2/v3-signed APKs, which is every Release build."
        else
          APK_FP_DIAG="${APK_FP_DIAG} The v1 JAR-signature fallback found no META-INF/*.{RSA,DSA,EC} either — expected, because Release APKs are signed with APK Signature Scheme v2/v3 ONLY. Install Android SDK build-tools (apksigner), or point \$ANDROID_HOME at an SDK."
        fi
        rm -rf "${APK_TMP}"
      else
        APK_FP_DIAG="${APK_FP_DIAG} keytool and/or unzip are missing too, so there is no fallback."
      fi
    fi

    cross_check_fingerprint "${APK_FP}" "${BODY_FILE}" "${APK_FP_DIAG}"

    HOST_ONLY="${HOST_ONLY:-$(printf '%s' "${BASE_URL}" | sed -E 's#^[a-zA-Z]+://##; s#[:/].*##')}"
    XMLTREE=""
    XMLTREE_SRC=""
    AAPT2_BIN="$(find_build_tool aapt2 || true)"
    if [[ -n "${AAPT2_BIN}" ]]; then
      XMLTREE="$("${AAPT2_BIN}" dump xmltree --file AndroidManifest.xml "${APK}" 2>/dev/null)"
      XMLTREE_SRC="${AAPT2_BIN}"
    else
      AAPT_BIN="$(find_build_tool aapt || true)"
      if [[ -n "${AAPT_BIN}" ]]; then
        XMLTREE="$("${AAPT_BIN}" dump xmltree "${APK}" AndroidManifest.xml 2>/dev/null)"
        XMLTREE_SRC="${AAPT_BIN}"
      fi
    fi

    check_declared_host "${XMLTREE_SRC}" "${XMLTREE}" "${HOST_ONLY}"
  fi
fi

echo
echo "-- ground truth (run on the device, after installing this build) --"
echo "   adb shell pm get-app-links <package-name>"
echo "   Must read 'verified' for this host. Android caches the verdict at install/update time, so a"
echo "   FIXED edge can still show a broken phone until:"
echo "     adb shell pm verify-app-links --re-verify <package-name>"
echo "   or a reinstall. This script's PASS is necessary but not sufficient — only the device confirms it."

echo
echo "TOTAL: ${pass} passed, ${fail} failed"
[[ "${fail}" -eq 0 ]]
