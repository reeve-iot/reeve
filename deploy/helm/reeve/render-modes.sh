#!/usr/bin/env bash
set -u

CHART="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
TMP="$(mktemp -d)"
trap '[[ $BASHPID == '"$$"' ]] && rm -rf "$TMP"' EXIT
SETS=(
  --set "secrets.jwtSigningKey.value=render-modes-harness-jwt-key-not-a-real-secret-48c"
  --set "secrets.bootstrapAdminPassword.value=Sup3rStr0ngP@ss-x9"
  --set "secrets.oidcStateSigningKey.value=render-modes-harness-oidc-state-key-48chars-x"
  --set redis.builtin.enabled=true
  --set redis.builtin.allowNoPassword=true
  --set "cluster.ask.keySource.value=render-modes-harness-cluster-ask-key-48-chars-xx"
  --set "defaultPool.tokenSource.value=rpt_RenderModesDefaultPoolToken0123456789-_AbCd"
  --set "assetlinks.releaseFingerprint=00:11:22:33:44:55:66:77:88:99:AA:BB:CC:DD:EE:FF:00:11:22:33:44:55:66:77:88:99:AA:BB:CC:DD:EE:FF"
)
DEFAULT_POOL_TOKEN="rpt_RenderModesDefaultPoolToken0123456789-_AbCd"
POOL_TOKEN_EDGE="rpt_AbCdEfGhIjKlMnOpQrStUvWxYz0123456789-_AbCdEfG"
POOL_TOKEN_LAB="rpt_ZyXwVuTsRqPoNmLkJiHgFfEeDdCcBbAa9876543210_-ab"
cat >"$TMP/pools.yaml" <<POOLS
pools:
  - id: edge
    token: $POOL_TOKEN_EDGE
  - id: lab
    token: $POOL_TOKEN_LAB
POOLS
POOL_SETS=(-f "$TMP/pools.yaml")

K_REDIS_PASSWORD_ITEM='- name: redis-password$'
K_REDIS_PASSWORD_FILE_ENV='name: Redis__Password_FILE'
K_RE_REDIS='^redis$'
K_AWK_TARGET_NAME='/^  target:/{t=1;next} t&&/^    name:/{print $2;exit}'
K_RE_GET_LIST='"get".*"list"'
K_MOBILE_ASSETLINKS="MOBILE/ASSETLINKS"
K_RE_MEDIA_REMUX_CONFIG='-media-remux-config$'
K_ENCODER_HARDWARE_KEY='Cameras__MediaPlane__EncoderHardware'
K_OBS1_DEFAULTS="(obs-1) defaults"
K_OBS3_OVERRIDE="(obs-3) override"
K_REDIS_MAXMEMORY_KEY="redis.builtin.maxmemory"
K_ABSENT="<absent>"
K_RE_FRONTEND='-frontend$'
K_RE_MEDIA_PLANE_CONFIG='-media-plane-config$'
K_STUN_URL_ERROR="must be a stun: URL"
K_RE_MEDIA_PLANE='-media-plane$'
K_STUN_URLS_SET='cameras.mediaPlane.stunUrls={stun:192.0.2.1:3478}'
K_RE_BACKEND='-backend$'
K_RE_DB_MIGRATE='-db-migrate$'
K_REPLICA_ID_NAME='name: REPLICA_ID'
K_FIELD_PATH_NAME='fieldPath: metadata.name'
K_STRATEGY_RECREATE='type: Recreate'
K_RE_REL_BACKEND='^rel-reeve-backend$'
K_POOL_ID_EDGE='pools[0].id=edge'
K_POOL_TOKEN_PLACEHOLDER='pools[0].token=placeholder'
K_RE_REL_CLUSTER_ASK='^rel-reeve-cluster-ask$'

pass=0 fail=0
ok()   { echo "  PASS: $1"; pass=$((pass+1)); }
bad()  { echo "  FAIL: $1"; fail=$((fail+1)); }

tmpl() {
  local f="$1"; shift
  local out
  out="$(helm template "$CHART" "${SETS[@]}" "$@" -s "templates/$f" 2>&1)"
  if grep -q "could not find template templates/$f in chart" <<<"$out"; then
    printf ''
  else
    printf '%s' "$out"
  fi
}
empty() { [[ -z "$(printf '%s' "$1" | grep -v '^---' | grep -v '^[[:space:]]*#' | tr -d '[:space:]')" ]]; }

doc() {
  awk -v wk="$2" -v wn="$3" '
    /^---$/ { i++; next }
    { d[i] = d[i] $0 "\n"
      if ($1 == "kind:" && k[i] == "") k[i] = $2
      if ($1 == "name:" && n[i] == "") n[i] = $2 }
    END { for (j = 0; j <= i; j++) if (k[j] == wk && n[j] ~ wn) printf "%s", d[j] }
  ' <<<"$1"
}
clusterroles() { awk '/^kind: ClusterRole$/{c=1;next} /^kind: /{c=0} c' <<<"$1"; }
nrules() { printf '%s\n' "$1" | grep -cE '^ *- apiGroups:'; }

npcomponents() {
  awk '
    $1 == "policyTypes:" { exit }
    $1 == "matchExpressions:" { e = 1; next }
    e && $1 == "-" && $2 == "key:" { k = ($3 == "app.kubernetes.io/component"); v = 0; op = ""; next }
    e && k && $1 == "operator:" { op = $2; next }
    e && k && $1 == "values:" { v = 1; next }
    e && k && v && $1 == "-" && op == "In" { print $2 }
  ' <<<"$1"
}
podlabels() {
  awk '
    function ind(s) { match(s, /^ */); return RLENGTH }
    !t && $1 == "template:" { ti = ind($0); t = 1; next }
    t && !l { if (ind($0) <= ti) { t = 0; next } if ($1 == "labels:") { li = ind($0); l = 1 } next }
    l { if (ind($0) <= li) exit; line = $0; sub(/^ +/, "", line); print line }
  ' <<<"$1"
}
egressselector() {
  awk -v wanted="$2" '
    function emit() { if (port == wanted) { printf "%s", labels; printed = 1 } }
    /^  egress:/ { active = 1; next }
    active && /^  [^ ]/ { active = 0 }
    active && /^    - to:/ { if (rule) emit(); rule = 1; port = ""; labels = ""; capture = 0; next }
    rule && $1 == "port:" { port = $2 }
    rule && $1 == "matchLabels:" { capture = 1; next }
    rule && capture {
      if ($0 ~ /^              [^ ]/) { line = $0; sub(/^ +/, "", line); labels = labels line "\n"; next }
      capture = 0
    }
    END { if (rule && !printed) emit() }
  ' <<<"$1"
}
egressselects() {
  local selector labels pair
  selector="$(egressselector "$1" "$2")"
  labels="$(podlabels "$3")"
  [[ -n "$selector" ]] && [[ -n "$labels" ]] || return 1
  while IFS= read -r pair; do
    grep -qxF "$pair" <<<"$labels" || return 1
  done <<<"$selector"
}
poenv() { grep -A1 "name: $1\$" <<<"$2" | grep -qE "value: \"?$3\"?\$"; }
podcomponent() { podlabels "$1" | awk '$1 == "app.kubernetes.io/component:" { print $2 }'; }

env_order_ok() {
  awk '
    function indent(s) { match(s, /^ */); return RLENGTH }
    function finish_entry(    rest, ref) {
      rest = value
      while (match(rest, /\$\([A-Za-z_][A-Za-z0-9_]*\)/)) {
        ref = substr(rest, RSTART + 2, RLENGTH - 3)
        if (declared[ref] != generation) failed = 1
        rest = substr(rest, RSTART + RLENGTH)
      }
      if (name != "") declared[name] = generation
      name = ""; value = ""
    }
    /^---[[:space:]]*$/ { if (active) finish_entry(); active = 0; generation++; next }
    {
      level = indent($0)
      if (active && level <= env_indent) { finish_entry(); active = 0; generation++ }
      if ($1 == "env:") { active = 1; env_indent = level; generation++; name = ""; value = ""; next }
      if (!active) next
      if (level == env_indent + 2 && $1 == "-" && $2 == "name:") {
        finish_entry(); name = $3
        next
      }
      if (name != "" && level > env_indent + 2 && $1 == "value:") {
        value = substr($0, index($0, ":") + 1)
      }
    }
    END { if (active) finish_entry(); if (failed) exit 1 }
  ' <<<"$1"
}

file_env_mounts_ok() {
  awk '
    function indent(s) { match(s, /^ */); return RLENGTH }
    /^---[[:space:]]*$/ { container = ""; in_container = 0; env = 0; mounts = 0; next }
    /^[[:space:]]*- name: / && indent($0) <= 8 { container = $3; in_container = 1; env = 0; mounts = 0; next }
    in_container && $1 == "env:" { env = 1; mounts = 0; next }
    in_container && $1 == "volumeMounts:" { env = 0; mounts = 1; next }
    in_container && indent($0) <= 8 && $1 != "-" { env = 0; mounts = 0 }
    env && $1 == "-" && $2 == "name:" && $3 ~ /_FILE$/ { want = 1; name = $3; next }
    env && want && $1 == "value:" { path = $2; gsub(/[\047\042]/, "", path); want = 0; files[name] = path; owner[name] = container; next }
    mounts && ($1 == "mountPath:" || ($1 == "-" && $2 == "mountPath:")) {
      mp = ($1 == "-") ? $3 : $2; gsub(/[\047\042]/, "", mp); mounted[container,mp] = 1; next
    }
    END {
      for (name in files) {
        path = files[name]; container = owner[name]; found = 0
        if (path !~ /^\//) { failed = 1; continue }
        if (path ~ /^\/run\/csi\//) {
        }
        n = split(path, parts, "/"); parent = ""
        for (i = 1; i < n; i++) parent = parent "/" parts[i]
        for (mp in mounted) {
          split(mp, key, SUBSEP)
          if (key[1] == container && (path == key[2] || index(path, key[2] "/") == 1)) found = 1
        }
        if (!found) failed = 1
      }
      if (failed) exit 1
    }
  ' <<<"$1"
}

missing_secret_refs() {
  local rendered="$1" allowed="${2:-}" created refs ref
  created="$(awk '
    /^kind: Secret$/ { kind = "Secret"; next }
    /^kind: ExternalSecret$/ { kind = "ExternalSecret"; target = 0; next }
    /^---[[:space:]]*$/ { kind = ""; target = 0; next }
    kind == "Secret" && $1 == "name:" { print $2; kind = "" }
    kind == "ExternalSecret" && $1 == "target:" { target = 1; next }
    kind == "ExternalSecret" && target && $1 == "name:" { print $2; kind = ""; target = 0 }
  ' <<<"$rendered")"
  refs="$(awk '
    /secretKeyRef:|secretRef:/ || $1 == "secret:" || ($1 == "-" && $2 == "secret:") { keyref = 3; next }
    keyref && $1 == "name:" { print $2; keyref = 0; next }
    keyref { keyref-- }
    /secretName:/ { print $2; keyref = 0 }
    /^---[[:space:]]*$/ { keyref = 0 }
  ' <<<"$rendered")"
  while IFS= read -r ref; do
    [[ -n "$ref" ]] || continue
    ref="${ref#\"}"; ref="${ref%\"}"
    grep -qxF "$ref" <<<"$created" && continue
    case ",${allowed}," in *",${ref},"*) continue ;; esac
    printf '%s\n' "$ref"
  done <<<"$refs"
}
secret_refs_ok() { [[ -z "$(missing_secret_refs "$@")" ]]; }

CONSISTENCY_LOG="$TMP/consistency.log"
: >"$CONSISTENCY_LOG"
helm() {
  if [[ "${1:-}" != template ]]; then command helm "$@"; return; fi
  local out rc=0 a prev="" partial=0 allowed="reeve-db-app" missing capture
  capture="$(mktemp -p "$TMP")"
  command helm "$@" >"$capture" || rc=$?
  cat "$capture"; out="$(cat "$capture")"; rm -f "$capture"
  for a in "$@"; do
    [[ "$a" = "-s" ]] || [[ "$a" = "--show-only" ]] && partial=1
    case "$prev" in
      --set) case "$a" in *[Ss]ecret=*|*[Ss]ecret.name=*|*secretName=*) allowed="$allowed,${a#*=}" ;; *) ;; esac ;;
      --set-json)
        while [[ "$a" =~ \"existingSecret\"[[:space:]]*:[[:space:]]*\{[[:space:]]*\"name\"[[:space:]]*:[[:space:]]*\"([^\"]+)\" ]]; do
          allowed="$allowed,${BASH_REMATCH[1]}"
          a="${a#*${BASH_REMATCH[1]}}"
        done
        ;;
      *) ;;
    esac
    prev="$a"
  done
  [[ "$rc" -eq 0 ]] && [[ "$partial" -eq 0 ]] || return "$rc"
  missing="$(missing_secret_refs "$out" "$allowed" | sort -u | paste -sd, -)"
  [[ -z "$missing" ]] || printf '%s\n' "[$missing] <= ${*:3}" >>"$CONSISTENCY_LOG"
  return "$rc"
}

aux_source_case() {
  local label="$1" env_name="$2" raw_env="$3" allowed="$4" expected="$5"; shift 5
  local rendered rc=0
  rendered="$(helm template rel "$CHART" "${SETS[@]}" "$@" 2>&1)" || rc=$?
  local value_source="" value_secret_name="" value_secret_key=""
  for arg in "$@"; do
    case "$env_name:$arg" in
      REEVE_WORKLOAD_TOKEN:*workloadTokenSource.value=*) value_source="${arg#*workloadTokenSource.value=}" ;;
      MATTER_DAC_KEY:*dacKeySource.value=*) value_source="${arg#*dacKeySource.value=}" ;;
      Cameras__MediaPlane__Password:*auth.passwordSource.value=*) value_source="${arg#*auth.passwordSource.value=}" ;;
      Cameras__MediaPlane__IngestSecret:*ingest.secretSource.value=*) value_source="${arg#*ingest.secretSource.value=}" ;;
      *) ;;
    esac
  done
  if [[ -n "$value_source" ]]; then
    value_secret_name="$(grep -oE 'secretName: [^ ]+' <<<"$expected" | head -n1 | cut -d' ' -f2)"
    case "$env_name" in
      REEVE_WORKLOAD_TOKEN|MATTER_DAC_KEY) value_secret_key="$env_name" ;;
      Cameras__MediaPlane__Password) value_secret_key="password" ;;
      Cameras__MediaPlane__IngestSecret) value_secret_key="ingest-secret" ;;
      *) ;;
    esac
  fi
  if [[ "$rc" -eq 0 ]] && grep -q "name: ${env_name}_FILE" <<<"$rendered" \
    && ! grep -q "name: ${raw_env}$" <<<"$rendered" \
    && grep -qF "$expected" <<<"$rendered" \
    && env_order_ok "$rendered" && file_env_mounts_ok "$rendered" \
    && secret_refs_ok "$rendered" "$allowed"; then
    if [[ "$expected" == /run/csi/* ]] && ! grep -q 'mountPath: /run/csi' <<<"$rendered"; then
      bad "$label (file path has no pod mount)"
      return
    fi
    if [[ "$env_name" = Cameras__MediaPlane__Password ]] && ! grep -q 'name: MTX_AUTHINTERNALUSERS_0_PASS_FILE' <<<"$rendered"; then
      bad "$label (MediaMTX config init does not receive the password file path)"
      return
    fi
    if [[ -n "$value_source" ]]; then
      local value_secret_doc
      value_secret_doc="$(doc "$rendered" Secret "^${value_secret_name}$")"
      if [[ -z "$value_secret_name" ]] || [[ -z "$value_secret_key" ]] \
        || ! grep -q '^stringData:$' <<<"$value_secret_doc" \
        || ! grep -Fq "  ${value_secret_key}: \"${value_source}\"" <<<"$value_secret_doc" \
        || grep -q "^${value_secret_key}:" <<<"$value_secret_doc"; then
        bad "$label (value Secret payload is missing or its key is outside stringData)"
        return
      fi
    fi
    if grep -q 'kind: ExternalSecret' <<<"$rendered"; then
      local target extname wanted_target remote_expected target_key_expected external_doc
      wanted_target="$(grep -oE 'secretName: [^ ]+' <<<"$expected" | head -n1 | cut -d' ' -f2)"
      extname="$(awk -v wanted="$wanted_target" '
        /^kind: ExternalSecret$/ { active=1; resource=""; target=0; next }
        /^---[[:space:]]*$/ { active=0; target=0; next }
        active && !target && $1 == "name:" && resource == "" { resource=$2; next }
        active && $1 == "target:" { target=1; next }
        active && target && $1 == "name:" && $2 == wanted { print resource; exit }
      ' <<<"$rendered")"
      external_doc="$(doc "$rendered" ExternalSecret "^${extname}$")"
      target="$(awk "$K_AWK_TARGET_NAME" <<<"$external_doc")"
      for arg in "$@"; do
        case "$env_name:$arg" in
          REEVE_WORKLOAD_TOKEN:*workloadTokenSource.externalSecret.remoteRef.key=*) remote_expected="${arg#*remoteRef.key=}" ;;
          MATTER_DAC_KEY:*dacKeySource.externalSecret.remoteRef.key=*) remote_expected="${arg#*remoteRef.key=}" ;;
          Cameras__MediaPlane__Password:*auth.passwordSource.externalSecret.remoteRef.key=*) remote_expected="${arg#*remoteRef.key=}" ;;
          Cameras__MediaPlane__IngestSecret:*ingest.secretSource.externalSecret.remoteRef.key=*) remote_expected="${arg#*remoteRef.key=}" ;;
          *) ;;
        esac
      done
      case "$env_name" in
        REEVE_WORKLOAD_TOKEN|MATTER_DAC_KEY) target_key_expected="$env_name" ;;
        Cameras__MediaPlane__Password) target_key_expected="password" ;;
        Cameras__MediaPlane__IngestSecret) target_key_expected="ingest-secret" ;;
        *) ;;
      esac
      if ! grep -qF "secretName: $target" <<<"$rendered" \
        || ! grep -Fxq "    - secretKey: $target_key_expected" <<<"$external_doc" \
        || ! grep -Fxq "        key: \"$remote_expected\"" <<<"$external_doc"; then
        bad "$label (ExternalSecret remote key, target key, or mounted target is wrong)"
        return
      fi
    fi
    ok "$label"
  else
    bad "$label (missing _FILE, unmounted target, direct env value, expansion, or source reference)"
  fi
}

envis() { printf '%s\n' "$2" | grep -A1 "name: $1\$" | grep -q "value: \"$3\""; }
initc() {
  awk -v want="$2" '
    function indent(s) { match(s, /^ */); return RLENGTH }
    !on && $1 == "-" && $2 == "name:" && $3 == want { on = 1; level = indent($0); print; next }
    on && (/^---/ || indent($0) < level || (indent($0) == level && $1 == "-")) { on = 0 }
    on { print }
  ' <<<"$1"
}
rlstorage() { printf '%s\n' "$1" | grep -q "name: RateLimiting__Storage\$"; }

ONLY=""
if [[ "${1:-}" = "--only" ]]; then
  ONLY="${2:-}"
  case "$ONLY" in
    r|s|t|t2|u|y|z|obs|sd|gw|fh|rm|fe|er|stun|cl|ask|pool|dp) ;;
    "") echo "usage: render-modes.sh [--only <mode>]" >&2; exit 2 ;;
    *)  echo "render-modes.sh: unknown selectable mode '$ONLY' (selectable: r, s, t, t2, u, y, z, obs, sd, gw, fh, rm, fe, er, stun, cl, ask, pool, dp)" >&2; exit 2 ;;
  esac
elif [[ -n "${1:-}" ]]; then
  echo "usage: render-modes.sh [--only <mode>]" >&2; exit 2
fi
want() { [[ -z "$ONLY" ]] || [[ "$ONLY" = "$1" ]]; }

refuses() {
  local label="$1" needle="$2"; shift 2
  local out rc=0
  out="$(helm template rel "$CHART" "$@" 2>&1)" || rc=$?
  if [[ "$rc" -eq 0 ]]; then
    bad "$label (it rendered instead of refusing)"
  elif printf '%s\n' "$out" | grep -qi -- "$needle"; then
    ok "$label"
  else
    bad "$label (refused without naming $needle: $(printf '%s' "$out" | tr '\n' ' ' | cut -c1-120))"
  fi
}

if want rm; then
  echo "== (rm) Redis mode is required; built-in and external modes render =="
  refuses "no Redis mode refuses the render" "Redis is required" "${SETS[@]}" \
    --set redis.builtin.enabled=false --set redis.external.enabled=false
  refuses "both Redis modes refuse the render" "Redis mode is ambiguous" "${SETS[@]}" \
    --set redis.external.enabled=true
  if helm template rel "$CHART" "${SETS[@]}" --set redis.builtin.enabled=true >/dev/null 2>"$TMP"/redis-builtin.txt; then
    ok "built-in Redis mode renders"
  else
    bad "built-in Redis mode should render"; cat "$TMP"/redis-builtin.txt
  fi
  if helm template rel "$CHART" "${SETS[@]}" --set redis.builtin.enabled=false \
    --set redis.external.enabled=true --set redis.external.host=redis.example.com >/dev/null 2>"$TMP"/redis-external.txt; then
    ok "external Redis mode renders"
  else
    bad "external Redis mode should render"; cat "$TMP"/redis-external.txt
  fi
  redis_secret_default="$(helm template rel "$CHART" "${SETS[@]}" --set redis.builtin.enabled=false \
    --set redis.external.enabled=true --set redis.external.host=redis.example.com \
    --set redis.external.existingSecret=redis-credentials 2>&1)"
  if grep -A2 "$K_REDIS_PASSWORD_FILE_ENV" <<<"$redis_secret_default" | grep -q '/run/reeve-secrets/redis/password' \
    && grep -A2 'name: Redis__ConnectionString' <<<"$redis_secret_default" | grep -q 'redis.example.com:6379' \
    && grep -q 'secretName: redis-credentials' <<<"$redis_secret_default" \
    && grep -q 'key: password' <<<"$redis_secret_default" \
    && ! grep -q 'name: REDIS_PASSWORD' <<<"$redis_secret_default"; then
    ok "external Redis existingSecret is mounted as a file and its password is absent from env"
  else
    bad "external Redis existingSecret should feed its default password key to the authenticated connection"
  fi
  redis_secret_key="$(helm template rel "$CHART" "${SETS[@]}" --set redis.builtin.enabled=false \
    --set redis.external.enabled=true --set redis.external.host=redis.example.com \
    --set redis.external.existingSecret=redis-credentials --set redis.external.existingSecretPasswordKey=auth-token 2>&1)"
  if grep -A12 'name: redis-password' <<<"$redis_secret_key" | grep -q 'key: auth-token'; then
    ok "external Redis existingSecret honors an explicit password key in its file mount"
  else
    bad "external Redis existingSecret should reference the configured password key"
  fi
  redis_noauth="$(helm template rel "$CHART" "${SETS[@]}" --set redis.builtin.enabled=false \
    --set redis.external.enabled=true --set redis.external.host=redis.example.com 2>&1)"
  if grep -A2 'name: Redis__ConnectionString' <<<"$redis_noauth" | grep -q 'value: "redis.example.com:6379,abortConnect=false"' \
    && ! grep -q 'name: REDIS_PASSWORD' <<<"$redis_noauth"; then
    ok "external Redis without authentication keeps its unauthenticated connection"
  else
    bad "external Redis without authentication should not gain a password reference"
  fi
  redis_inline="$(helm template rel "$CHART" "${SETS[@]}" --set redis.builtin.enabled=false \
    --set redis.external.enabled=true --set redis.external.host=redis.example.com --set redis.external.password=secret 2>&1)"
  if grep -q "$K_REDIS_PASSWORD_FILE_ENV" <<<"$redis_inline" && ! grep -q 'name: REDIS_PASSWORD' <<<"$redis_inline"; then
    ok "external Redis inline password is mounted as a file, not an environment value"
  else
    bad "external Redis inline password reference follows its declaration"
  fi
  redis_source_external="$(helm template rel "$CHART" "${SETS[@]}" --set redis.builtin.enabled=false \
    --set redis.external.enabled=true --set redis.external.host=redis.example.com \
    --set redis.external.passwordSource.externalSecret.storeRef.name=vault \
    --set redis.external.passwordSource.externalSecret.remoteRef.key=reeve/redis 2>&1)"
  redis_es_doc="$(doc "$redis_source_external" ExternalSecret 'rel-reeve-redis-password')"
  redis_es_target="$(awk "$K_AWK_TARGET_NAME" <<<"$redis_es_doc")"
  if [[ -n "$redis_es_target" ]] && grep -q "secretName: $redis_es_target" <<<"$redis_source_external" \
    && grep -q "$K_REDIS_PASSWORD_FILE_ENV" <<<"$redis_source_external"; then
    ok "Redis externalSecret source creates the exact Secret mounted by the backend"
  else
    bad "Redis externalSecret must create and mount the same target Secret"
  fi
  metrics_source_external="$(helm template rel "$CHART" "${SETS[@]}" --set metrics.prometheusEnabled=true \
    --set metrics.bearerTokenSource.externalSecret.storeRef.name=vault \
    --set metrics.bearerTokenSource.externalSecret.remoteRef.key=reeve/metrics 2>&1)"
  metrics_es_doc="$(doc "$metrics_source_external" ExternalSecret 'rel-reeve-metrics-token')"
  metrics_es_target="$(awk "$K_AWK_TARGET_NAME" <<<"$metrics_es_doc")"
  if [[ -n "$metrics_es_target" ]] && grep -q "secretName: $metrics_es_target" <<<"$metrics_source_external" \
    && grep -q 'name: Metrics__BearerToken_FILE' <<<"$metrics_source_external"; then
    ok "metrics externalSecret target matches the backend-mounted Secret"
  else
    bad "metrics externalSecret must create and mount the same target Secret"
  fi
  redis_source_file="$(helm template rel "$CHART" "${SETS[@]}" --set redis.builtin.enabled=false \
    --set redis.external.enabled=true --set redis.external.host=redis.example.com \
    --set redis.external.passwordSource.file=/run/csi/redis-password 2>&1)"
  if grep -A2 "$K_REDIS_PASSWORD_FILE_ENV" <<<"$redis_source_file" | grep -q '/run/csi/redis-password' \
    && ! grep -q 'name: redis-password' <<<"$redis_source_file"; then
    ok "Redis file source points at the externally mounted file"
  else
    bad "Redis file source should pass its path through Redis__Password_FILE"
  fi

  echo "== (rm) the backend waits for Redis to answer PING, and its connection string tolerates a late Redis =="
  redis_builtin="$(helm template rel "$CHART" "${SETS[@]}" 2>&1)"
  wait_builtin="$(initc "$redis_builtin" wait-for-redis)"
  if [[ "$(grep -c 'name: wait-for-redis$' <<<"$redis_builtin")" -eq 1 ]] \
    && envis REDIS_HOST "$wait_builtin" redis && envis REDIS_PORT "$wait_builtin" 6379 \
    && grep -q 'readOnlyRootFilesystem: true' <<<"$wait_builtin" \
    && ! grep -q 'name: REDIS_AUTH_FILE' <<<"$wait_builtin" \
    && envis Redis__ConnectionString "$redis_builtin" 'redis:6379,abortConnect=false'; then
    ok "built-in Redis: one wait-for-redis init container pings the redis Service, and abortConnect=false is set"
  else
    bad "built-in Redis should render one unauthenticated wait-for-redis PING and abortConnect=false"
  fi
  wait_secret="$(initc "$redis_secret_default" wait-for-redis)"
  if envis REDIS_HOST "$wait_secret" redis.example.com \
    && envis REDIS_AUTH_FILE "$wait_secret" /run/reeve-secrets/redis/password \
    && grep -A1 -- "$K_REDIS_PASSWORD_ITEM" <<<"$wait_secret" | grep -q 'mountPath: /run/reeve-secrets/redis' \
    && file_env_mounts_ok "$redis_secret_default"; then
    ok "external Redis with a Secret password: wait-for-redis authenticates from the backend's own mounted Secret"
  else
    bad "wait-for-redis should mount the backend's Redis password Secret and authenticate its PING"
  fi
  redis_file_mounted="$(helm template rel "$CHART" "${SETS[@]}" --set redis.builtin.enabled=false \
    --set redis.external.enabled=true --set redis.external.host=redis.example.com --set redis.external.port=6380 \
    --set redis.external.passwordSource.file=/run/csi/redis-password --set redis.waitImage=registry.example/redis:8 \
    --set-json 'backend.extraVolumes=[{"name":"csi-redis","emptyDir":{}}]' \
    --set-json 'backend.extraVolumeMounts=[{"name":"csi-redis","mountPath":"/run/csi"}]' 2>&1)"
  wait_file="$(initc "$redis_file_mounted" wait-for-redis)"
  if envis REDIS_PORT "$wait_file" 6380 && envis REDIS_AUTH_FILE "$wait_file" /run/csi/redis-password \
    && grep -q 'mountPath: /run/csi' <<<"$wait_file" && ! grep -q 'name: redis-password' <<<"$wait_file" \
    && grep -q 'image: "registry.example/redis:8"' <<<"$wait_file" \
    && envis Redis__ConnectionString "$redis_file_mounted" 'redis.example.com:6380,abortConnect=false'; then
    ok "external Redis with a file password: wait-for-redis reads the file through backend.extraVolumeMounts"
  else
    bad "wait-for-redis should read a file password source through the backend's extra mounts, on redis.waitImage"
  fi
  wait_noauth="$(initc "$redis_noauth" wait-for-redis)"
  if envis REDIS_HOST "$wait_noauth" redis.example.com && ! grep -q 'name: REDIS_AUTH_FILE\|volumeMounts:' <<<"$wait_noauth"; then
    ok "external Redis without authentication: wait-for-redis pings without a password"
  else
    bad "wait-for-redis should not mount or read a password for an unauthenticated Redis"
  fi

  echo "== (rm) the built-in Redis takes an optional password; without one it renders as before =="
  rb_sts_off="$(doc "$redis_builtin" StatefulSet "$K_RE_REDIS")"
  if grep -qF 'command: ["redis-server", "/etc/redis/redis.conf"]' <<<"$rb_sts_off" \
    && [[ "$(grep -cF '"/bin/sh", "-c", "redis-cli ping | grep PONG"' <<<"$rb_sts_off")" -eq 2 ]] \
    && ! grep -q 'requirepass\|name: redis-password\|REDISCLI_AUTH' <<<"$rb_sts_off" \
    && ! grep -q "$K_REDIS_PASSWORD_FILE_ENV" <<<"$redis_builtin" \
    && empty "$(doc "$redis_builtin" Secret '^rel-reeve-redis$')"; then
    ok "built-in Redis without a password: no requirepass, unauthenticated probes, no Secret and no backend password file"
  else
    bad "built-in Redis without a password must render the unauthenticated server it rendered before"
  fi
  rb_pw="$(helm template rel "$CHART" "${SETS[@]}" --set redis.builtin.passwordSource.value=Builtin-R3dis-pw 2>&1)"
  rb_sts="$(doc "$rb_pw" StatefulSet "$K_RE_REDIS")"
  rb_cm="$(doc "$rb_pw" ConfigMap 'redis-conf$')"
  rb_secret="$(doc "$rb_pw" Secret '^rel-reeve-redis$')"
  if grep -q 'exec redis-server /etc/redis/redis.conf - <<EOF' <<<"$rb_sts" \
    && grep -qF 'requirepass "$escaped"' <<<"$rb_sts" \
    && grep -qF 'password="$(cat /run/reeve-secrets/redis/password && printf x)"' <<<"$rb_sts" \
    && ! grep -q 'requirepass' <<<"$rb_cm" \
    && ! grep -q 'Builtin-R3dis-pw' <<<"$rb_sts$rb_cm" \
    && grep -A1 -- "$K_REDIS_PASSWORD_ITEM" <<<"$rb_sts" | grep -q 'mountPath: /run/reeve-secrets/redis' \
    && grep -A2 -- "$K_REDIS_PASSWORD_ITEM" <<<"$rb_sts" | grep -q 'secretName: rel-reeve-redis' \
    && grep -q '^stringData:$' <<<"$rb_secret" && grep -qF '  password: "Builtin-R3dis-pw"' <<<"$rb_secret"; then
    ok "built-in Redis password: the server reads requirepass from its mounted Secret on stdin, never from the ConfigMap or argv"
  else
    bad "built-in Redis password must reach requirepass from the generated Secret without entering the ConfigMap or command line"
  fi
  if [[ "$(grep -cF '"/bin/sh", "-c", "p=\"$(cat /run/redis-auth/password && printf x)\" && REDISCLI_AUTH=\"${p%x}\" redis-cli ping | grep PONG"' <<<"$rb_sts")" -eq 2 ]] \
    && grep -qF "printf '%s' \"\$password\" > /run/redis-auth/password" <<<"$rb_sts" \
    && grep -A1 -- '- name: redis-auth$' <<<"$rb_sts" | grep -q 'mountPath: /run/redis-auth' \
    && grep -A2 -- '- name: redis-auth$' <<<"$rb_sts" | grep -q 'medium: Memory' \
    && ! grep -q '"/bin/sh", "-c", .*/run/reeve-secrets/redis' <<<"$rb_sts"; then
    ok "built-in Redis password: the probes authenticate with the copy the server started with, not the live Secret"
  else
    bad "built-in Redis password: probes reading the live Secret fail with WRONGPASS once it rotates under a running server"
  fi
  if grep -q '\[ -z "\$password" \]' <<<"$rb_sts" && grep -qF 'exit 1' <<<"$rb_sts"; then
    ok "built-in Redis password: an empty Secret value stops the server instead of starting it without a password"
  else
    bad "built-in Redis password: requirepass \"\" would run the server unauthenticated"
  fi
  rb_sum() { awk '$1 == "checksum/redis-password:" { print $2 }' <<<"$(doc "$1" StatefulSet "$K_RE_REDIS")"; }
  rb_sum_a="$(rb_sum "$rb_pw")"
  rb_sum_b="$(rb_sum "$(helm template rel "$CHART" "${SETS[@]}" --set redis.builtin.passwordSource.value=Builtin-R3dis-pw-2 2>&1)")"
  if [[ -n "$rb_sum_a" ]] && [[ -n "$rb_sum_b" ]] && [[ "$rb_sum_a" != "$rb_sum_b" ]] && [[ -z "$(rb_sum "$redis_builtin")" ]]; then
    ok "built-in Redis password: a changed chart-rendered password rolls the Redis pod with the backend"
  else
    bad "built-in Redis password: the Redis pod template must change with the rendered password, and carry nothing without one"
  fi
  rb_wait="$(initc "$rb_pw" wait-for-redis)"
  if envis Redis__Password_FILE "$rb_pw" /run/reeve-secrets/redis/password \
    && envis Redis__ConnectionString "$rb_pw" 'redis:6379,abortConnect=false' \
    && envis REDIS_AUTH_FILE "$rb_wait" /run/reeve-secrets/redis/password \
    && grep -A1 -- "$K_REDIS_PASSWORD_ITEM" <<<"$rb_wait" | grep -q 'mountPath: /run/reeve-secrets/redis' \
    && file_env_mounts_ok "$rb_pw"; then
    ok "built-in Redis password: the backend and wait-for-redis read it from the same file the external password uses"
  else
    bad "built-in Redis password must flow to the backend as Redis__Password_FILE and to wait-for-redis as REDIS_AUTH_FILE"
  fi
  rb_existing="$(helm template rel "$CHART" "${SETS[@]}" --set redis.builtin.passwordSource.existingSecret.name=redis-creds \
    --set redis.builtin.passwordSource.existingSecret.key=auth-token 2>&1)"
  rb_existing_sts="$(doc "$rb_existing" StatefulSet "$K_RE_REDIS")"
  rb_existing_be="$(doc "$rb_existing" Deployment "$K_RE_REL_BACKEND")"
  if grep -A4 -- "$K_REDIS_PASSWORD_ITEM" <<<"$rb_existing_sts" | grep -q 'secretName: redis-creds' \
    && grep -A6 -- "$K_REDIS_PASSWORD_ITEM" <<<"$rb_existing_sts" | grep -q 'key: auth-token' \
    && grep -A4 -- "$K_REDIS_PASSWORD_ITEM" <<<"$rb_existing_be" | grep -q 'secretName: redis-creds' \
    && grep -A6 -- "$K_REDIS_PASSWORD_ITEM" <<<"$rb_existing_be" | grep -q 'key: auth-token' \
    && empty "$(doc "$rb_existing" Secret '^rel-reeve-redis$')"; then
    ok "built-in Redis existingSecret: the server and the backend mount the same operator Secret and key"
  else
    bad "built-in Redis existingSecret must be mounted by both the Redis pod and the backend, with its key"
  fi
  rb_external="$(helm template rel "$CHART" "${SETS[@]}" \
    --set redis.builtin.passwordSource.externalSecret.storeRef.name=vault \
    --set redis.builtin.passwordSource.externalSecret.remoteRef.key=reeve/redis 2>&1)"
  rb_es_target="$(awk "$K_AWK_TARGET_NAME" <<<"$(doc "$rb_external" ExternalSecret 'rel-reeve-redis-password')")"
  if [[ -n "$rb_es_target" ]] \
    && grep -A2 -- "$K_REDIS_PASSWORD_ITEM" <<<"$(doc "$rb_external" StatefulSet "$K_RE_REDIS")" | grep -q "secretName: $rb_es_target" \
    && grep -q "$K_REDIS_PASSWORD_FILE_ENV" <<<"$rb_external"; then
    ok "built-in Redis externalSecret: the ExternalSecret target is the Secret the Redis pod mounts"
  else
    bad "built-in Redis externalSecret must create the Secret the Redis pod and the backend mount"
  fi
  rb_leftover="$(helm template rel "$CHART" "${SETS[@]}" --set redis.external.password=leftover-external 2>&1)"
  if ! grep -q 'name: Redis__Password_FILE\|requirepass\|leftover-external' <<<"$rb_leftover"; then
    ok "built-in Redis ignores a password left under redis.external"
  else
    bad "a password under redis.external must not reach the built-in Redis or its backend"
  fi
  echo "== (rm) the built-in Redis is never left open by default: the chart generates and keeps a password =="
  rb_default="$(helm template rel "$CHART" "${SETS[@]}" --set redis.builtin.allowNoPassword=false 2>&1)"
  rb_default_secret="$(doc "$rb_default" Secret '^rel-reeve-redis$')"
  if grep -qE '^  password: "[A-Za-z0-9]{48}"$' <<<"$rb_default_secret" \
    && grep -qF 'requirepass "$escaped"' <<<"$(doc "$rb_default" StatefulSet "$K_RE_REDIS")" \
    && envis Redis__Password_FILE "$rb_default" /run/reeve-secrets/redis/password; then
    ok "built-in Redis default: a generated 48-character password in rel-reeve-redis, required by the server and read by the backend"
  else
    bad "built-in Redis default must generate a password, keep it in rel-reeve-redis and require it"
  fi
  refuses "built-in Redis under ArgoCD without a passwordSource is refused, naming the out-of-band Secret" \
    "cannot keep a generated password across syncs" "${SETS[@]}" --set redis.builtin.allowNoPassword=false --set argocd.enabled=true
  refuses "the workloads Role is never bound to the namespace default ServiceAccount workload pods run under" \
    "cannot bind the workloads Role to the namespace's \"default\" ServiceAccount" "${SETS[@]}" \
    --set workloads.kubernetes.enabled=true --set serviceAccount.create=false --set serviceAccount.name=default
  sa_tokens="$(helm template rel "$CHART" "${SETS[@]}" "${POOL_SETS[@]}" --set adapters.matterBridge.enabled=true 2>&1)"
  if grep -q 'automountServiceAccountToken: false' <<<"$(doc "$sa_tokens" Deployment 'rel-reeve-frontend$')" \
    && grep -q 'automountServiceAccountToken: false' <<<"$(doc "$sa_tokens" Deployment 'matter-bridge$')" \
    && grep -q 'automountServiceAccountToken: false' <<<"$(doc "$sa_tokens" Deployment 'pool-edge$')" \
    && grep -q 'automountServiceAccountToken: false' <<<"$(doc "$sa_tokens" Deployment 'pool-lab$')"; then
    ok "the web app, the Matter bridge and the plugin pools run without the backend ServiceAccount's token"
  else
    bad "the web app, the Matter bridge and the plugin pools must not mount the backend ServiceAccount token, which may read Secrets"
  fi

  refuses "a file source for the built-in Redis password is refused" "file and ref are refused" "${SETS[@]}" \
    --set redis.builtin.passwordSource.file=/run/csi/redis-password
  refuses "a provider ref for the built-in Redis password is refused" "file and ref are refused" "${SETS[@]}" \
    --set redis.builtin.passwordSource.ref=home:redis#password
  refuses "two built-in Redis password sources name only the sources it takes" "Choose exactly one of value, existingSecret or externalSecret\." "${SETS[@]}" \
    --set redis.builtin.passwordSource.value=a --set redis.builtin.passwordSource.existingSecret=b

  refuses "a Redis password key without existingSecret is rejected" "existingSecretPasswordKey requires" "${SETS[@]}" \
    --set redis.external.enabled=true --set redis.builtin.enabled=false --set redis.external.host=redis.example.com \
    --set redis.external.existingSecretPasswordKey=token
  refuses "Redis existingSecret and inline password together are rejected" "cannot both be set" "${SETS[@]}" \
    --set redis.external.enabled=true --set redis.builtin.enabled=false --set redis.external.host=redis.example.com \
    --set redis.external.existingSecret=redis-creds --set redis.external.password=inline

  postgres_external="$(helm template rel "$CHART" "${SETS[@]}" \
    --set postgresql.external.useCnpgSecret=false \
    --set postgresql.external.host=db.example.com --set postgresql.external.existingSecret= --set database.password.value=secret 2>&1)"
  refuses "an external Postgres without any password source is refused" "database.password is required" "${SETS[@]}" \
    --set postgresql.external.useCnpgSecret=false --set postgresql.external.existingSecret=
  postgres_cnpg_default="$(helm template rel "$CHART" "${SETS[@]}" 2>&1)"
  if grep -qF 'Password=' <<<"$postgres_external" \
    && grep -qF 'Database__Password_FILE' <<<"$postgres_external" \
    && grep -qF 'Database__Password_FILE' <<<"$postgres_cnpg_default" \
    && ! grep -qF 'DB_PASS' <<<"$postgres_cnpg_default"; then
    ok "external Postgres and CNPG deliver the password through a mounted file"
  else
    bad "Postgres password reference follows its declaration"
  fi

  source_value="$(helm template rel "$CHART" "${SETS[@]}")"
  if env_order_ok "$source_value"; then
    ok "all Kubernetes expansion variables are declared before use in their container"
  else
    bad "a Kubernetes expansion variable is unresolved in its container"
  fi
  if file_env_mounts_ok "$source_value"; then
    ok "every rendered *_FILE environment path is mounted in the receiving container"
  else
    bad "a rendered *_FILE environment path has no mount in its receiving container"
  fi
  source_mount_regression="$(helm template rel "$CHART" "${SETS[@]}" \
    --set adapters.matterBridge.enabled=true \
    --set metrics.prometheusEnabled=true --set metrics.bearerTokenSource.value=render-metrics-token \
    --set cameras.mediaPlane.enabled=true --set cameras.mediaPlane.auth.passwordSource.value=render-media-password 2>&1)"
  if file_env_mounts_ok "$source_mount_regression"; then
    ok "Matter Bridge, metrics and media-plane file settings have receiving-container mounts"
  else
    bad "an optional backend *_FILE path has no mount in its receiving container"
  fi
  if secret_refs_ok "$source_value" reeve-db-app; then
    ok "every default pod Secret reference is chart-created or the CNPG operator Secret"
  else
    bad "default pod contains a Secret reference with no chart resource or operator source"
  fi
  if grep -q 'name: Authentication__Jwt__SigningKey_FILE' <<<"$source_value" \
    && grep -q 'name: BootstrapAdmin__InitialPassword_FILE' <<<"$source_value" \
    && ! grep -q 'name: Authentication__Jwt__SigningKey$' <<<"$source_value"; then
    ok "value sources become secret volumes and *_FILE variables"
  else
    bad "value sources should be mounted and never emitted as secret env values"
  fi
  source_existing="$(helm template rel "$CHART" "${SETS[@]}" --set secrets.jwtSigningKey.value= --set secrets.jwtSigningKey.existingSecret=jwt-secret --set secrets.bootstrapAdminPassword.value= --set secrets.bootstrapAdminPassword.existingSecret=bootstrap-secret 2>&1)"
  if grep -q 'secretName: jwt-secret' <<<"$source_existing" && grep -q 'secretName: bootstrap-secret' <<<"$source_existing" \
    && grep -q 'name: Authentication__Jwt__SigningKey_FILE' <<<"$source_existing" \
    && secret_refs_ok "$source_existing" "reeve-db-app,jwt-secret,bootstrap-secret"; then
    ok "existingSecret sources render mounted files and retain the string form"
  else
    bad "existingSecret sources should render secret volumes and *_FILE variables"
  fi
  source_file="$(helm template rel "$CHART" "${SETS[@]}" --set secrets.jwtSigningKey.value= --set secrets.jwtSigningKey.file=/run/csi/jwt --set secrets.bootstrapAdminPassword.value= --set secrets.bootstrapAdminPassword.file=/run/csi/bootstrap 2>&1)"
  if grep -q '/run/csi/jwt' <<<"$source_file" && grep -q '/run/csi/bootstrap' <<<"$source_file" \
    && ! grep -q 'name: secret-jwt' <<<"$source_file"; then
    ok "file sources point at externally mounted CSI/agent files"
  else
    bad "file sources should pass their mounted file paths through *_FILE"
  fi
  source_ref="$(helm template rel "$CHART" "${SETS[@]}" --set secrets.jwtSigningKey.value= --set secrets.jwtSigningKey.ref=bao:reeve/jwt#key \
    --set secrets.bootstrapAdminPassword.value= --set secrets.bootstrapAdminPassword.ref=bao:reeve/bootstrap#password \
    --set database.password.value= --set database.password.ref=bao:reeve/db#password 2>&1)"
  if grep -q 'name: Authentication__Jwt__SigningKey_REF' <<<"$source_ref" \
    && grep -q 'name: BootstrapAdmin__InitialPassword_REF' <<<"$source_ref" \
    && grep -q 'name: Database__Password_REF' <<<"$source_ref" \
    && ! grep -qE 'name: (secret-jwt|secret-bootstrap|secret-database-password)$' <<<"$source_ref"; then
    ok "startup references render as *_REF settings without Kubernetes Secret mounts"
  else
    bad "startup references should render only *_REF settings and no secret mounts"
  fi
  source_external="$(helm template rel "$CHART" "${SETS[@]}" --set secrets.jwtSigningKey.value= --set secrets.jwtSigningKey.externalSecret.storeRef.name=vault --set secrets.jwtSigningKey.externalSecret.remoteRef.key=reeve/jwt --set secrets.bootstrapAdminPassword.value=Sup3rStr0ngP@ss-x9 2>&1)"
  if grep -q 'kind: ExternalSecret' <<<"$source_external" && grep -q 'remoteRef:' <<<"$source_external" \
    && grep -q 'name: Authentication__Jwt__SigningKey_FILE' <<<"$source_external" \
    && secret_refs_ok "$source_external" reeve-db-app; then
    ok "externalSecret creates a remote object and mounts its target file"
  else
    bad "externalSecret should create an ExternalSecret and mount its target"
  fi
  source_database="$(helm template rel "$CHART" "${SETS[@]}" --set database.password.externalSecret.storeRef.name=vault --set database.password.externalSecret.remoteRef.key=reeve/db 2>&1)"
  db_ext_doc="$(doc "$source_database" ExternalSecret 'rel-reeve-database-password')"
  db_target="$(awk "$K_AWK_TARGET_NAME" <<<"$db_ext_doc")"
  if [[ -n "$db_target" ]] && grep -q "secretName: $db_target" <<<"$source_database" \
    && grep -q 'name: Database__Password_FILE' <<<"$source_database" && env_order_ok "$source_database" \
    && secret_refs_ok "$source_database" reeve-db-app; then
    ok "database ExternalSecret target matches a mounted secret and connection expansions resolve"
  else
    bad "database password ExternalSecret must match its mounted Secret and CNPG env references"
  fi
  source_database_value="$(helm template rel "$CHART" "${SETS[@]}" --set database.password.value=Db-Value-Source-1 2>&1)"
  if grep -q 'name: rel-reeve-postgresql-secret' <<<"$source_database_value" \
    && grep -q 'secretName: rel-reeve-postgresql-secret' <<<"$source_database_value" \
    && grep -qE 'password: "?Db-Value-Source-1' <<<"$source_database_value"; then
    ok "database password value creates the Secret mounted by CNPG pods"
  else
    bad "database password value must create the Secret mounted by CNPG pods"
  fi
  source_one_of_three="$(helm template rel "$CHART" "${SETS[@]}" --set secrets.oidcStateSigningKey.value=state-key-value \
    --set secrets.jwtSigningKey.value= --set secrets.jwtSigningKey.existingSecret=my-secret 2>&1)"
  if grep -q 'secretName: my-secret' <<<"$source_one_of_three" && secret_refs_ok "$source_one_of_three" "reeve-db-app,my-secret"; then
    ok "one setting's existingSecret beside the other settings' values renders and mounts"
  else
    bad "an existingSecret for one setting must render beside values for the others"
  fi
  refuses "two sources for one setting are rejected by name" "secrets.jwtSigningKey has multiple secret sources set: secrets.jwtSigningKey.value, secrets.jwtSigningKey.existingSecret" "${SETS[@]}" \
    --set secrets.jwtSigningKey.existingSecret=jwt-secret

  matter_common=(--set adapters.matterBridge.enabled=true)
  aux_source_case "Matter Bridge token value is mounted and read through *_FILE" REEVE_WORKLOAD_TOKEN REEVE_WORKLOAD_TOKEN reeve-db-app 'secretName: rel-reeve-matter-bridge-token' \
    "${matter_common[@]}" --set adapters.matterBridge.workloadTokenSource.value=rwt_test_value_source
  aux_source_case "Matter Bridge token existingSecret object is cross-referenced" REEVE_WORKLOAD_TOKEN REEVE_WORKLOAD_TOKEN 'reeve-db-app,operator-matter' 'secretName: operator-matter' \
    "${matter_common[@]}" --set adapters.matterBridge.workloadTokenSource.existingSecret.name=operator-matter --set adapters.matterBridge.workloadTokenSource.existingSecret.key=token
  aux_source_case "Matter Bridge token ExternalSecret target is mounted" REEVE_WORKLOAD_TOKEN REEVE_WORKLOAD_TOKEN reeve-db-app 'secretName: rel-reeve-matter-bridge-token' \
    "${matter_common[@]}" --set adapters.matterBridge.workloadTokenSource.externalSecret.storeRef.name=vault --set adapters.matterBridge.workloadTokenSource.externalSecret.remoteRef.key=reeve/matter
  aux_source_case "Matter Bridge token file source reaches *_FILE" REEVE_WORKLOAD_TOKEN REEVE_WORKLOAD_TOKEN reeve-db-app '/run/csi/matter-token' \
    "${matter_common[@]}" --set adapters.matterBridge.workloadTokenSource.file=/run/csi/matter-token \
    --set backend.extraVolumes[0].name=matter-csi --set 'backend.extraVolumes[0].emptyDir={}' \
    --set backend.extraVolumeMounts[0].name=matter-csi --set backend.extraVolumeMounts[0].mountPath=/run/csi \
    --set adapters.matterBridge.extraVolumes[0].name=matter-csi --set 'adapters.matterBridge.extraVolumes[0].emptyDir={}' \
    --set adapters.matterBridge.extraVolumeMounts[0].name=matter-csi --set adapters.matterBridge.extraVolumeMounts[0].mountPath=/run/csi
  refuses "Matter Bridge two token sources are refused" "adapters.matterBridge.workloadToken has multiple secret sources" "${SETS[@]}" "${matter_common[@]}" \
    --set adapters.matterBridge.workloadTokenSource.value=rwt_test_value_source --set adapters.matterBridge.workloadTokenSource.file=/run/csi/matter-token

  aux_source_case "Matter Bridge DAC key value is mounted and read through *_FILE" MATTER_DAC_KEY MATTER_DAC_KEY 'reeve-db-app,rel-reeve-matter-dac-key' 'secretName: rel-reeve-matter-dac-key' \
    "${matter_common[@]}" --set adapters.matterBridge.dacKeySource.value=TestDacKey
  aux_source_case "Matter Bridge DAC key existingSecret is cross-referenced" MATTER_DAC_KEY MATTER_DAC_KEY 'reeve-db-app,operator-dac' 'secretName: operator-dac' \
    "${matter_common[@]}" --set adapters.matterBridge.dacKeySource.existingSecret.name=operator-dac --set adapters.matterBridge.dacKeySource.existingSecret.key=dac-key
  aux_source_case "Matter Bridge DAC key ExternalSecret target is mounted" MATTER_DAC_KEY MATTER_DAC_KEY 'reeve-db-app,rel-reeve-matter-dac-key' 'secretName: rel-reeve-matter-dac-key' \
    "${matter_common[@]}" --set adapters.matterBridge.dacKeySource.externalSecret.storeRef.name=vault --set adapters.matterBridge.dacKeySource.externalSecret.remoteRef.key=reeve/matter-dac
  aux_source_case "Matter Bridge DAC key file source reaches *_FILE" MATTER_DAC_KEY MATTER_DAC_KEY reeve-db-app '/run/csi/matter-dac-key' \
    "${matter_common[@]}" --set adapters.matterBridge.dacKeySource.file=/run/csi/matter-dac-key \
    --set adapters.matterBridge.extraVolumes[0].name=dac-csi --set 'adapters.matterBridge.extraVolumes[0].emptyDir={}' \
    --set adapters.matterBridge.extraVolumeMounts[0].name=dac-csi --set adapters.matterBridge.extraVolumeMounts[0].mountPath=/run/csi
  refuses "Matter Bridge two DAC key sources are refused" "adapters.matterBridge.dacKey has multiple secret sources" "${SETS[@]}" "${matter_common[@]}" \
    --set adapters.matterBridge.dacKeySource.value=TestDacKey --set adapters.matterBridge.dacKeySource.file=/run/csi/matter-dac-key
  dac_default="$(tmpl matter-bridge-deployment.yaml "${matter_common[@]}")"
  if ! grep -q 'name: MATTER_DAC_KEY_FILE' <<<"$dac_default" && ! grep -q 'name: matter-dac-key' <<<"$dac_default"; then
    ok "Matter Bridge default DAC key source renders no env var or mount"
  else
    bad "Matter Bridge default DAC key source renders no env var or mount"
  fi
  dac_and_token="$(helm template rel "$CHART" "${SETS[@]}" "${matter_common[@]}" \
    --set adapters.matterBridge.dacKeySource.value=TestDacKey --set adapters.matterBridge.workloadTokenSource.value=rwt_token 2>&1)"
  if grep -q 'mountPath: /run/reeve-secrets/matter-bridge$' <<<"$dac_and_token" && grep -q 'mountPath: /run/reeve-secrets/matter-dac-key$' <<<"$dac_and_token"; then
    ok "Matter Bridge token and DAC key use distinct mount paths"
  else
    bad "Matter Bridge token and DAC key use distinct mount paths"
  fi

  media_common=(--set cameras.mediaPlane.enabled=true)
  aux_source_case "Media-plane auth value is mounted for backend and server file generation" Cameras__MediaPlane__Password Cameras__MediaPlane__Password reeve-db-app 'secretName: rel-reeve-media-plane-password' \
    "${media_common[@]}" --set cameras.mediaPlane.auth.passwordSource.value=SafePass1
  aux_source_case "Media-plane auth existingSecret object is cross-referenced" Cameras__MediaPlane__Password Cameras__MediaPlane__Password 'reeve-db-app,operator-media' 'secretName: operator-media' \
    "${media_common[@]}" --set cameras.mediaPlane.auth.passwordSource.existingSecret.name=operator-media --set cameras.mediaPlane.auth.passwordSource.existingSecret.key=media-pass
  aux_source_case "Media-plane auth ExternalSecret target is mounted for server config generation" Cameras__MediaPlane__Password Cameras__MediaPlane__Password reeve-db-app 'secretName: rel-reeve-media-plane-password' \
    "${media_common[@]}" --set cameras.mediaPlane.auth.passwordSource.externalSecret.storeRef.name=vault --set cameras.mediaPlane.auth.passwordSource.externalSecret.remoteRef.key=reeve/media
  aux_source_case "Media-plane auth file source reaches both *_FILE consumers" Cameras__MediaPlane__Password Cameras__MediaPlane__Password reeve-db-app '/run/csi/media-pass' \
    "${media_common[@]}" --set cameras.mediaPlane.auth.passwordSource.file=/run/csi/media-pass \
    --set backend.extraVolumes[0].name=media-csi --set 'backend.extraVolumes[0].emptyDir={}' \
    --set backend.extraVolumeMounts[0].name=media-csi --set backend.extraVolumeMounts[0].mountPath=/run/csi \
    --set cameras.mediaPlane.extraVolumes[0].name=media-csi --set 'cameras.mediaPlane.extraVolumes[0].emptyDir={}' \
    --set cameras.mediaPlane.extraVolumeMounts[0].name=media-csi --set cameras.mediaPlane.extraVolumeMounts[0].mountPath=/run/csi
  refuses "Media-plane auth two password sources are refused" "cameras.mediaPlane.auth.password has multiple secret sources" "${SETS[@]}" "${media_common[@]}" \
    --set cameras.mediaPlane.auth.passwordSource.value=SafePass1 --set cameras.mediaPlane.auth.passwordSource.file=/run/csi/media-pass

  media_ingest_common=(--set cameras.mediaPlane.enabled=true --set cameras.mediaPlane.auth.passwordSource.value=SafePass1 --set cameras.mediaPlane.ingest.enabled=true)
  aux_source_case "Media-plane ingest value is mounted and delivered through *_FILE" Cameras__MediaPlane__IngestSecret Cameras__MediaPlane__IngestSecret reeve-db-app 'secretName: rel-reeve-media-plane-ingest' \
    "${media_ingest_common[@]}" --set cameras.mediaPlane.ingest.secretSource.value=IngestValueSource-21
  aux_source_case "Media-plane ingest existingSecret object is cross-referenced" Cameras__MediaPlane__IngestSecret Cameras__MediaPlane__IngestSecret 'reeve-db-app,operator-ingest' 'secretName: operator-ingest' \
    "${media_ingest_common[@]}" --set cameras.mediaPlane.ingest.secretSource.existingSecret.name=operator-ingest --set cameras.mediaPlane.ingest.secretSource.existingSecret.key=ingest
  aux_source_case "Media-plane ingest ExternalSecret target is mounted" Cameras__MediaPlane__IngestSecret Cameras__MediaPlane__IngestSecret reeve-db-app 'secretName: rel-reeve-media-plane-ingest' \
    "${media_ingest_common[@]}" --set cameras.mediaPlane.ingest.secretSource.externalSecret.storeRef.name=vault --set cameras.mediaPlane.ingest.secretSource.externalSecret.remoteRef.key=reeve/ingest
  aux_source_case "Media-plane ingest file source reaches *_FILE" Cameras__MediaPlane__IngestSecret Cameras__MediaPlane__IngestSecret reeve-db-app '/run/csi/ingest-secret' \
    "${media_ingest_common[@]}" --set cameras.mediaPlane.ingest.secretSource.file=/run/csi/ingest-secret \
    --set backend.extraVolumes[0].name=ingest-csi --set 'backend.extraVolumes[0].emptyDir={}' \
    --set backend.extraVolumeMounts[0].name=ingest-csi --set backend.extraVolumeMounts[0].mountPath=/run/csi
  refuses "Media-plane ingest two sources are refused" "cameras.mediaPlane.ingest.secret has multiple secret sources" "${SETS[@]}" "${media_ingest_common[@]}" \
    --set cameras.mediaPlane.ingest.secretSource.value=IngestValueSource-21 --set cameras.mediaPlane.ingest.secretSource.file=/run/csi/ingest-secret
fi

PLANE_ON=(--set cameras.mediaPlane.enabled=true --set-string cameras.mediaPlane.auth.password=SafePass1)

if [[ -z "$ONLY" ]]; then

echo "== (a) default (plugin volume off): a Deployment, no StatefulSet =="
OUT="$(tmpl backend-deployment.yaml)"
echo "$OUT" | grep -q "^kind: Deployment" && ok "backend-deployment is a Deployment" || bad "backend-deployment should be a Deployment"
SS="$(tmpl backend-statefulset.yaml)"
empty "$SS" && ok "backend-statefulset renders empty" || bad "backend-statefulset should be empty without a plugin volume"

echo "== (b) ephemeral =="
OUT="$(tmpl backend-deployment.yaml --set persistence.plugins.enabled=true --set persistence.plugins.mode=ephemeral)"
echo "$OUT" | grep -q "^kind: Deployment" && ok "backend-deployment is a Deployment" || bad "backend-deployment should be a Deployment"
echo "$OUT" | awk '/^      volumes:/{v=1} v' | grep -A4 "^        - name: plugins" | grep -q "emptyDir: {}" && ok "plugins volume is emptyDir" || bad "plugins volume should be emptyDir"

echo "== (c) perReplica (replicas=2) =="
PR=(--set persistence.plugins.enabled=true --set persistence.plugins.mode=perReplica --set replicaCount=2)
SS="$(tmpl backend-statefulset.yaml "${PR[@]}")"
echo "$SS" | grep -q "^kind: StatefulSet" && ok "backend-statefulset is a StatefulSet" || bad "backend-statefulset should be a StatefulSet"
echo "$SS" | grep -q "volumeClaimTemplates:" && ok "has volumeClaimTemplates" || bad "should have volumeClaimTemplates"
echo "$SS" | grep -q "serviceName:" && ok "has serviceName" || bad "should have serviceName"
HS="$(tmpl backend-headless-service.yaml "${PR[@]}")"
echo "$HS" | grep -q "clusterIP: None" && ok "headless service clusterIP: None" || bad "headless service should be clusterIP: None"
DEP="$(tmpl backend-deployment.yaml "${PR[@]}")"
empty "$DEP" && ok "backend-deployment renders empty" || bad "backend-deployment should be empty in perReplica"

echo "== (e) guard DENIES an enabled plugin volume with no mode =="
if helm template "$CHART" "${SETS[@]}" --set persistence.plugins.enabled=true >/dev/null 2>"$TMP"/guard-err.txt; then
  bad "guard should FAIL enabled=true without a mode"
else
  grep -q "requires persistence.plugins.mode" "$TMP"/guard-err.txt && ok "guard fails and names the two modes" || bad "guard failed but without the expected message"
fi

echo "== (f) guard ALLOWS perReplica+replicas=2 =="
if helm template "$CHART" "${SETS[@]}" "${PR[@]}" >/dev/null 2>"$TMP"/allow-err.txt; then
  ok "perReplica + 2 replicas renders"
else
  bad "perReplica + 2 replicas should render"; cat "$TMP"/allow-err.txt
fi

echo "== (g) more than one replica renders with no rate-limit storage setting, and emits no Storage =="
if RL_TWO="$(helm template "$CHART" "${SETS[@]}" --set persistence.plugins.enabled=true --set persistence.plugins.mode=ephemeral --set replicaCount=2 2>"$TMP"/rl-two.txt)"; then
  ok "ephemeral+2 replicas renders"
  rlstorage "$RL_TWO" && bad "two replicas should not emit RateLimiting__Storage" \
    || ok "two replicas emit no RateLimiting__Storage"
else
  bad "ephemeral+2 replicas should render"; cat "$TMP"/rl-two.txt
fi

echo "== (j) the default single-replica render emits no Storage =="
if RL_DEF="$(helm template "$CHART" "${SETS[@]}" 2>"$TMP"/rl-default.txt)"; then
  rlstorage "$RL_DEF" && bad "the default render should not emit RateLimiting__Storage" || ok "the default render emits no RateLimiting__Storage"
else
  bad "the default render should succeed"; cat "$TMP"/rl-default.txt
fi

echo "== (k) the chart renders no HorizontalPodAutoscaler =="
helm template "$CHART" "${SETS[@]}" --set replicaCount=3 2>/dev/null | grep -q HorizontalPodAutoscaler \
  && bad "a replicaCount=3 render should carry no HorizontalPodAutoscaler" || ok "a replicaCount=3 render carries no HorizontalPodAutoscaler"

echo "== (l) ServiceMonitor selects ONLY the ClusterIP backend service (perReplica) =="
SVCS="$(helm template "$CHART" "${SETS[@]}" "${PR[@]}" --set prometheus.enabled=true --set prometheus.serviceMonitor.enabled=true 2>/dev/null)"
N_BACKEND=$(printf '%s' "$SVCS" | awk '/^kind: Service$/{s=1} /^kind: /{if($2!="Service")s=0} s&&/app.kubernetes.io\/component: backend$/{c++} END{print c+0}')
grep -q "app.kubernetes.io/component: backend-headless" <<<"$SVCS" && ok "headless service carries component=backend-headless" || bad "headless service should carry component=backend-headless"
grep -q "publishNotReadyAddresses: true" <<<"$SVCS" && ok "headless still publishes not-ready addresses" || bad "headless should still publish not-ready addresses"
awk '/name: .*-backend-headless/{h=1} h&&/selector:/{s=1} s&&/component: backend$/{print "SEL-OK"; exit}' <<<"$SVCS" | grep -q "SEL-OK" && ok "headless spec.selector still targets component=backend pods" || bad "headless spec.selector should still target component=backend pods"

SM=(--set prometheus.serviceMonitor.enabled=true)
for src in "value=render-metrics-token" "existingSecret.name=ops-metrics" \
  "externalSecret.storeRef.name=vault --set metrics.bearerTokenSource.externalSecret.remoteRef.key=reeve/metrics"; do
  # shellcheck disable=SC2086
  out="$(helm template rel "$CHART" "${SETS[@]}" "${SM[@]}" --set metrics.bearerTokenSource.$src 2>&1)"
  sm="$(doc "$out" ServiceMonitor 'rel-reeve-backend')"
  name="$(awk '/credentials:/{c=1;next} c&&$1=="name:"{print $2;exit}' <<<"$sm")"
  key="$(awk '/credentials:/{c=1;next} c&&$1=="key:"{print $2;exit}' <<<"$sm")"
  if [[ -n "$name" ]] && grep -B2 -A4 "secretName: $name" <<<"$out" | grep -q "key: $key" \
    && grep -q 'name: Metrics__BearerToken_FILE' <<<"$out"; then
    ok "ServiceMonitor sends the Secret the backend mounts (${src%%=*})"
  else
    bad "ServiceMonitor credentials must be the backend's metrics Secret (${src%%=*}): ${name:-none}/${key:-none}"
  fi
done
SM_OPEN="$(helm template rel "$CHART" "${SETS[@]}" "${SM[@]}" 2>&1)"
doc "$SM_OPEN" ServiceMonitor 'rel-reeve-backend' | grep -q 'authorization:' \
  && bad "a ServiceMonitor without a token source should send no credentials" || ok "a ServiceMonitor without a token source sends no credentials"
refuses "a file token source is refused for the ServiceMonitor" "bearerTokenSource.file" \
  "${SETS[@]}" "${SM[@]}" --set metrics.bearerTokenSource.file=/run/csi/metrics-token

echo "== (n) Workloads DISABLED by default: no workloads RBAC, no API-server egress =="
WL_RBAC_OFF="$(tmpl workloads-rbac.yaml --set serviceAccount.create=true)"
empty "$WL_RBAC_OFF" && ok "workloads-rbac renders empty by default" || bad "workloads-rbac should be empty when workloads disabled"
NP_OFF="$(tmpl networkpolicy.yaml --set networkPolicy.enabled=true)"
echo "$NP_OFF" | grep -q "6443" && bad "API-server egress should NOT render when workloads disabled" || ok "no API-server (:6443) egress when workloads disabled"

echo "== (o) Workloads ENABLED (release ns): Role + RoleBinding + API-server egress =="
WLSET=(--namespace reeve-rel --set workloads.kubernetes.enabled=true --set serviceAccount.create=true)
WL_RBAC="$(tmpl workloads-rbac.yaml "${WLSET[@]}")"
echo "$WL_RBAC" | grep -q "^kind: Role" && ok "workloads Role renders" || bad "workloads Role should render when enabled"
echo "$WL_RBAC" | grep -q "^kind: RoleBinding" && ok "workloads RoleBinding renders" || bad "workloads RoleBinding should render when enabled"
echo "$WL_RBAC" | awk '/resources: \["secrets"\]/{getline; print}' | grep -q '"delete"' && ok "secrets rule includes delete (blast-radius honest)" || bad "secrets rule should include delete"
echo "$WL_RBAC" | awk '/resources: \["configmaps"\]/{getline; print}' | grep -q '^ *verbs: \["get"\]$' && ok "configmaps is get-only" || bad "configmaps should be get-only"
echo "$WL_RBAC" | grep -q 'resources: \["resourcequotas"\]' && ok "namespaced Role grants resourcequotas" || bad "namespaced Role should grant resourcequotas"
echo "$WL_RBAC" | awk '/resources: \["resourcequotas"\]/{getline; print}' | grep -Eq '"get".*"list"|"list".*"get"' && ok "resourcequotas is get+list read-only" || bad "resourcequotas should be get+list"

echo "$WL_RBAC" | grep -Eq 'resources: \["deployments", ?"daemonsets"\]' && ok "apps rule names deployments+daemonsets (no statefulsets)" || bad "apps rule should name exactly deployments+daemonsets"
echo "$WL_RBAC" | awk '/resources: \["deployments", ?"daemonsets"\]/{getline; print}' | grep -Eq '"get".*"list".*"create".*"patch".*"delete"' && ok "apps rule verbs = get/list/create/patch/delete" || bad "apps rule verbs should be get/list/create/patch/delete"
echo "$WL_RBAC" | grep -E '^ *(- )?resources:' | grep -q 'statefulsets' && bad "statefulsets grant should be TRIMMED (unused)" || ok "no statefulsets grant (trimmed — unused)"
for res in services secrets persistentvolumeclaims events configmaps resourcequotas nodes; do
  echo "$WL_RBAC" | awk "/resources: \[\"$res\"\]/{getline; print}" | grep -q '"watch"' \
    && bad "$res rule should NOT grant watch (watch is scoped to deployments/daemonsets/pods/jobs)" \
    || ok "$res rule has no watch (correctly scoped)"
done
echo "$WL_RBAC" | awk '/resources: \["pods\/log"\]/{getline; print}' | grep -q '"watch"' \
  && bad "pods/log rule should NOT grant watch" || ok "pods/log rule has no watch (correctly scoped)"
echo "$WL_RBAC" | grep -E '^ *(- )?verbs:' | grep -q '"update"' && bad "update verb should be TRIMMED (SSA=patch, no Replace)" || ok "no update verb anywhere (trimmed — SSA is patch)"
echo "$WL_RBAC" | grep -E '^ *(- )?resources:' | grep -q 'deployments/scale' && bad "deployments/scale subresource should be TRIMMED (the orchestrator scales through a deployments patch)" || ok "no deployments/scale subresource (the orchestrator scales through a deployments patch)"
for res in services secrets persistentvolumeclaims; do
  echo "$WL_RBAC" | awk "/resources: \[\"$res\"\]/{getline; print}" | grep -Eq '"get".*"list".*"create".*"patch".*"delete"' \
    && ok "$res verbs = get/list/create/patch/delete" || bad "$res verbs should be get/list/create/patch/delete"
done
echo "$WL_RBAC" | grep -q 'resources: \["jobs"\]' && ok "Role grants batch jobs (scan-per-node)" || bad "Role should grant batch jobs"
echo "$WL_RBAC" | awk '/resources: \["jobs"\]/{getline; print}' | grep -q '"patch"' && ok "jobs rule includes patch (SSA-create needs it)" || bad "jobs rule MUST include patch (SSA apply-PATCH 403s without it)"
echo "$WL_RBAC" | awk '/resources: \["jobs"\]/{getline; print}' | grep -Eq '"get".*"list".*"watch".*"create".*"patch".*"delete"' && ok "jobs verbs = get/list/watch/create/patch/delete" || bad "jobs verbs should be get/list/watch/create/patch/delete"
echo "$WL_RBAC" | awk '/resources: \["pods"\]/{getline; print}' | grep -Eq "$K_RE_GET_LIST" && ok "pods is get/list (read-only)" || bad "pods should be get/list"
echo "$WL_RBAC" | grep -q 'resources: \["pods/log"\]' && ok "Role grants pods/log (log tailing)" || bad "Role should grant pods/log"
echo "$WL_RBAC" | awk '/resources: \["pods\/log"\]/{getline; print}' | grep -q '"get"' && ok "pods/log is get" || bad "pods/log should be get"
echo "$WL_RBAC" | awk '/resources: \["events"\]/{getline; print}' | grep -Eq "$K_RE_GET_LIST" && ok "events is get/list (read-only)" || bad "events should be get/list"
CR_NAMES="$(echo "$WL_RBAC" | awk '/^kind: ClusterRole(Binding)?$/{k=1; next} k&&/^  name:/{print $2; k=0}')"
echo "$CR_NAMES" | grep -qE -- '-workloads$' && bad "probe -workloads ClusterRole must NOT render without clusterRole.enabled" || ok "no opt-in probe -workloads ClusterRole without clusterRole.enabled"
echo "$WL_RBAC" | awk '/^kind: ClusterRole$/{k=1;next} /^kind: /{k=0} k&&/^  name: .*-workloads-nodes$/{print "CR"; exit}' | grep -q "CR" && ok "always-on -workloads-nodes ClusterRole renders" || bad "always-on -workloads-nodes ClusterRole should render even without clusterRole.enabled"
echo "$WL_RBAC" | awk '/^kind: ClusterRoleBinding$/{k=1;next} /^kind: /{k=0} k&&/^  name: .*-workloads-nodes$/{print "CRB"; exit}' | grep -q "CRB" && ok "always-on -workloads-nodes ClusterRoleBinding renders" || bad "always-on -workloads-nodes ClusterRoleBinding should render even without clusterRole.enabled"
echo "$WL_RBAC" | grep -q 'resources: \["nodes"\]' && ok "always-on ClusterRole grants nodes (default install can list nodes)" || bad "always-on ClusterRole should grant nodes"
echo "$WL_RBAC" | awk '/resources: \["nodes"\]/{getline; print}' | grep -Eq "$K_RE_GET_LIST" && ok "nodes is get/list (read-only) on default install" || bad "nodes should be get/list"
echo "$WL_RBAC" | awk '/^kind: ClusterRoleBinding$/{b=1} b&&/namespace:/{print; exit}' | grep -q "namespace: reeve-rel" && ok "nodes ClusterRoleBinding subject SA lives in the release namespace" || bad "nodes ClusterRoleBinding subject SA should be in the release namespace"
echo "$WL_RBAC" | awk '/^kind: Role$/{r=1} r&&/namespace:/{print; exit}' | grep -q "namespace: reeve-rel" && ok "Role namespace defaults to release namespace" || bad "Role should default to release namespace"
NP_ON="$(tmpl networkpolicy.yaml --set networkPolicy.enabled=true "${WLSET[@]}")"
echo "$NP_ON" | grep -q "port: 6443" && ok "API-server egress (:6443) renders" || bad "API-server egress (:6443) should render when workloads enabled"
echo "$NP_ON" | awk '/^ *- to: \[\]$/{d=1;next} d&&/^ *- to:/{d=0} d&&/port: 6443/{print "TO-OK"; exit}' | grep -q "TO-OK" && ok "API-server egress uses to:[] all-destinations" || bad "API-server egress should use to:[]"
BE="$(tmpl backend-deployment.yaml --set persistence.plugins.enabled=true --set persistence.plugins.mode=ephemeral "${WLSET[@]}")"
echo "$BE" | grep -q "Workloads__Kubernetes__" && bad "backend env must NOT export Workloads__Kubernetes__* — nothing binds them" || ok "backend env omits the unbound Workloads__Kubernetes__* block"
echo "$BE" | grep -q "Workloads__Kubernetes__AllowKubeconfig" && bad "backend env must NOT expose the AllowKubeconfig dev seam" || ok "backend env omits the AllowKubeconfig dev seam"
echo "$BE" | grep -q "Workloads__DefaultStorageClassName" && bad "backend env must NOT export Workloads__DefaultStorageClassName when the value is empty" || ok "backend env omits the storage-class seed by default"
BE_SC="$(tmpl backend-deployment.yaml --set workloads.defaultStorageClassName=longhorn)"
echo "$BE_SC" | grep -A1 "name: Workloads__DefaultStorageClassName" | grep -q 'value: "longhorn"' && ok "workloads.defaultStorageClassName renders as Workloads__DefaultStorageClassName" || bad "workloads.defaultStorageClassName should render as Workloads__DefaultStorageClassName"
echo "$BE" | grep -q "device-discovery-helper" && bad "backend env must NOT carry a device-discovery-helper component" || ok "backend env carries no device-discovery-helper component"

echo "== (p) Workloads dedicated namespace + ClusterRole =="
DNSET=(--namespace reeve-rel --set workloads.kubernetes.enabled=true --set serviceAccount.create=true --set workloads.kubernetes.namespace=reeve-workloads --set workloads.kubernetes.clusterRole.enabled=true)
WL_DN="$(tmpl workloads-rbac.yaml "${DNSET[@]}")"
echo "$WL_DN" | awk '/^kind: Role$/{r=1} r&&/namespace:/{print; exit}' | grep -q "namespace: reeve-workloads" && ok "Role lands in dedicated ns" || bad "Role should land in reeve-workloads"
echo "$WL_DN" | awk '/^kind: RoleBinding$/{r=1} r&&/metadata:/{m=1} m&&/namespace:/{print; exit}' | grep -q "namespace: reeve-workloads" && ok "RoleBinding metadata.namespace is dedicated ns" || bad "RoleBinding should be in reeve-workloads"
echo "$WL_DN" | awk '/^subjects:/{s=1} s&&/namespace:/{print; exit}' | grep -q "namespace: reeve-rel" && ok "RoleBinding subject SA namespace = release ns" || bad "subject SA namespace should be the release namespace"
echo "$WL_DN" | grep -q "^kind: ClusterRole" && ok "ClusterRole renders when opted in" || bad "ClusterRole should render with clusterRole.enabled"
echo "$WL_DN" | grep -q "^kind: ClusterRoleBinding" && ok "ClusterRoleBinding renders when opted in" || bad "ClusterRoleBinding should render with clusterRole.enabled"
echo "$WL_DN" | grep -q 'resources: \["persistentvolumes"\]' && ok "ClusterRole grants persistentvolumes" || bad "ClusterRole should grant persistentvolumes"
echo "$WL_DN" | awk '/resources: \["persistentvolumes"\]/{getline; print}' | grep -q '"get"' && ok "persistentvolumes is get (read-only)" || bad "persistentvolumes should be get"
echo "$WL_DN" | grep -q 'resources: \["namespaces"\]' && ok "ClusterRole still grants namespaces get" || bad "ClusterRole should still grant namespaces get"
echo "$WL_DN" | grep -q 'resources: \["nodes"\]' && ok "ClusterRole grants nodes" || bad "ClusterRole should grant nodes"
echo "$WL_DN" | awk '/resources: \["nodes"\]/{getline; print}' | grep -Eq "$K_RE_GET_LIST" && ok "nodes is get/list (read-only)" || bad "nodes should be get/list"
echo "$WL_DN" | grep -q 'resources: \["storageclasses"\]' && ok "ClusterRole grants storageclasses" || bad "ClusterRole should grant storageclasses"
echo "$WL_DN" | awk '/resources: \["storageclasses"\]/{getline; print}' | grep -Eq "$K_RE_GET_LIST" && ok "storageclasses is get/list (read-only)" || bad "storageclasses should be get/list"
echo "$WL_DN" | awk '/resources: \["namespaces"\]/{getline; print}' | grep -q '^ *verbs: \["get"\]$' && ok "namespaces is get-only" || bad "namespaces should be get-only"
echo "$WL_DN" | awk '/^kind: ClusterRole$/{c=1} /^kind: ClusterRoleBinding$/{c=0} c' | grep -Eq '"create"|"patch"|"update"|"delete"|"watch"' && bad "ClusterRole must be strictly read-only" || ok "ClusterRole is strictly read-only (get/list only)"

echo "== (q) BYO-SA guard: workloads enabled but no bindable ServiceAccount =="
if helm template "$CHART" "${SETS[@]}" --set workloads.kubernetes.enabled=true --set serviceAccount.create=false >/dev/null 2>"$TMP"/byosa-err.txt; then
  bad "guard should FAIL workloads-enabled + no bindable SA"
else
  grep -qi "bindable ServiceAccount\|serviceAccount.name\|default SA" "$TMP"/byosa-err.txt && ok "guard fails with the BYO-SA message" || bad "guard failed but without the BYO-SA message"
fi
BYO="$(helm template "$CHART" "${SETS[@]}" --namespace reeve-rel --set workloads.kubernetes.enabled=true --set serviceAccount.create=false --set serviceAccount.name=my-byo-sa -s templates/workloads-rbac.yaml 2>&1)"
grep -q "^kind: Role" <<<"$BYO" && ok "BYO-SA: workloads Role renders" || bad "BYO-SA: workloads Role should render"
awk '/^subjects:/{s=1} s&&/name:/{print; exit}' <<<"$BYO" | grep -q "name: my-byo-sa" && ok "BYO-SA: RoleBinding binds to serviceAccount.name" || bad "BYO-SA: RoleBinding should bind to serviceAccount.name"
if helm template "$CHART" "${SETS[@]}" --set workloads.kubernetes.enabled=true --set serviceAccount.create=true >/dev/null 2>"$TMP"/byosa-ok.txt; then
  ok "guard silent when serviceAccount.create=true"
else
  bad "guard should be silent when serviceAccount.create=true"; cat "$TMP"/byosa-ok.txt
fi

fi

if want r; then
echo "== (r) NetworkAttachmentDefinition read grant, NAMESPACED Role only =="

WL_NAD_OFF="$(tmpl workloads-rbac.yaml --set serviceAccount.create=true)"
empty "$WL_NAD_OFF" && ok "(r) no NAD grant by default (workloads-rbac renders empty when disabled)" || bad "(r) workloads-rbac should render EMPTY when workloads.kubernetes.enabled is false"

NADSET=(--namespace reeve-rel --set workloads.kubernetes.enabled=true --set serviceAccount.create=true)
WL_NAD="$(tmpl workloads-rbac.yaml "${NADSET[@]}")"
NAD_ROLE="$(doc "$WL_NAD" Role '-workloads$')"
[[ -n "$NAD_ROLE" ]] && ok "(r) namespaced Role slice extracted (assertions below are not vacuous)" || bad "(r) namespaced Role should render when workloads enabled"
grep -q 'resources: \["network-attachment-definitions"\]' <<<"$NAD_ROLE" && ok "(r) namespaced Role grants network-attachment-definitions" || bad "(r) namespaced Role should grant network-attachment-definitions — without it the NAD picker 403s"
awk '/resources: \["network-attachment-definitions"\]/{print prev} {prev=$0}' <<<"$NAD_ROLE" | grep -q 'apiGroups: \["k8s.cni.cncf.io"\]' && ok "(r) NAD rule is in the k8s.cni.cncf.io apiGroup" || bad "(r) NAD rule must name apiGroups k8s.cni.cncf.io (core \"\" would grant nothing)"
awk '/resources: \["network-attachment-definitions"\]/{getline; print}' <<<"$NAD_ROLE" | grep -Eq '^ *verbs: \["get", ?"list"\]$' && ok "(r) NAD verbs are exactly get+list (read-only)" || bad "(r) NAD verbs should be exactly [\"get\", \"list\"]"
awk '/resources: \["network-attachment-definitions"\]/{getline; print}' <<<"$NAD_ROLE" | grep -Eq '"create"|"patch"|"update"|"delete"|"watch"' && bad "(r) NAD rule must carry NO write/watch verb (create/patch are not granted)" || ok "(r) NAD rule carries no write or watch verb (no writes are granted)"

NAD_ROLE_RULES="$(nrules "$NAD_ROLE")"
[[ "$NAD_ROLE_RULES" -eq 11 ]] && ok "(r) namespaced Role has exactly 11 rules (10 + the one network-attachment-definitions grant)" || bad "(r) namespaced Role should have exactly 11 rules, found $NAD_ROLE_RULES"
for res in jobs pods pods/log; do
  n="$(printf '%s\n' "$NAD_ROLE" | grep -cE "^ *resources: \[\"$res\"\]$")"
  [[ "$n" -eq 1 ]] && ok "(r) exactly one $res rule (the probe Job adds no batch/pods grant)" || bad "(r) expected exactly one $res rule, found $n — the probe Job needs no extra batch/pods grant"
done

CR_DEFAULT="$(clusterroles "$WL_NAD")"
[[ -n "$CR_DEFAULT" ]] && ok "(r) always-on ClusterRole rendered (the no-NAD check below is not vacuous)" || bad "(r) the always-on -workloads-nodes ClusterRole should render by default"
grep -q 'network-attachment-definitions' <<<"$CR_DEFAULT" && bad "(r) NAD grant must NOT be on any ClusterRole (default posture) — cluster scope deletes the stated namespace limit" || ok "(r) no NAD grant on any ClusterRole (default posture)"
[[ "$(nrules "$(doc "$WL_NAD" ClusterRole '-workloads-nodes$')")" -eq 1 ]] && ok "(r) always-on -workloads-nodes ClusterRole still has exactly 1 rule (nodes)" || bad "(r) always-on -workloads-nodes ClusterRole should still have exactly 1 rule"

NADSET_CR=("${NADSET[@]}" --set workloads.kubernetes.clusterRole.enabled=true)
WL_NAD_CR="$(tmpl workloads-rbac.yaml "${NADSET_CR[@]}")"
CR_OPTIN="$(clusterroles "$WL_NAD_CR")"
[[ -n "$CR_OPTIN" ]] && ok "(r) opt-in ClusterRoles rendered (the no-NAD check below is not vacuous)" || bad "(r) ClusterRoles should render with clusterRole.enabled=true"
grep -q 'network-attachment-definitions' <<<"$CR_OPTIN" && bad "(r) NAD grant must NOT be on any ClusterRole (clusterRole.enabled=true)" || ok "(r) no NAD grant on any ClusterRole (clusterRole.enabled=true posture)"
[[ "$(nrules "$(doc "$WL_NAD_CR" ClusterRole '-workloads$')")" -eq 4 ]] && ok "(r) opt-in -workloads ClusterRole still has exactly 4 rules" || bad "(r) opt-in -workloads ClusterRole should still have exactly 4 rules"
[[ "$(nrules "$(doc "$WL_NAD_CR" ClusterRole '-workloads-nodes$')")" -eq 1 ]] && ok "(r) always-on -workloads-nodes ClusterRole still has exactly 1 rule (opt-in posture)" || bad "(r) always-on -workloads-nodes ClusterRole should still have exactly 1 rule (opt-in posture)"

fi

if want s; then
echo "== (s) Digital Asset Links (assetlinks.json) render-time validator =="

if helm template "$CHART" \
    --set "secrets.jwtSigningKey.value=render-modes-harness-jwt-key-not-a-real-secret-48c" \
    --set "secrets.bootstrapAdminPassword.value=Sup3rStr0ngP@ss-x9" \
    --set "secrets.oidcStateSigningKey.value=render-modes-harness-oidc-state-key-48chars-x" \
    --set redis.builtin.enabled=true \
    >/dev/null 2>"$TMP"/al-default.txt; then
  ok "(s-0) the shipped default plus one Redis mode renders"
else
  bad "(s-0) the SHIPPED default must render — an operator running the official app supplies no fingerprint. Guard said: $(tr -d '\n' < "$TMP"/al-default.txt | cut -c1-240)"
fi

CHART_FP="$(sed -n 's/^[[:space:]]*releaseFingerprint:[[:space:]]*"\(.*\)".*/\1/p' "$CHART/values.yaml" | head -1)"
STATIC_FP="$(grep -oE '[0-9A-F]{2}(:[0-9A-F]{2}){31}' "$CHART/../../../frontend/public/.well-known/assetlinks.json" | head -1)"
if [[ -n "$CHART_FP" ]] && [[ "$CHART_FP" = "$STATIC_FP" ]]; then
  ok "(s-0b) chart default equals the fingerprint committed at .well-known/assetlinks.json"
else
  bad "(s-0b) chart default ($CHART_FP) drifted from .well-known/assetlinks.json ($STATIC_FP)"
fi

OUT="$(tmpl frontend-assetlinks.yaml "${SETS[@]}")"
empty "$OUT" && ok "(s-1) default (no extraFingerprints): frontend-assetlinks renders empty (no ConfigMap, validator passed silently)" || bad "(s-1) frontend-assetlinks should render empty with no extraFingerprints"

if helm template "$CHART" "${SETS[@]}" --set ingress.enabled=true >/dev/null 2>"$TMP"/al-ingress.txt; then
  ok "(s-2) ingress.enabled=true with no extraFingerprints renders (stock default host is not .local so no host guard fires without extras)"
else
  bad "(s-2) ingress.enabled=true with no extraFingerprints should render"; cat "$TMP"/al-ingress.txt
fi

if helm template "$CHART" "${SETS[@]}" --set assetlinks.releaseFingerprint=deadbeef >/dev/null 2>"$TMP"/al-malformed.txt; then
  bad "(s-3) malformed fingerprint 'deadbeef' should FAIL the render"
else
  grep -q "$K_MOBILE_ASSETLINKS" "$TMP"/al-malformed.txt && grep -qi "malformed" "$TMP"/al-malformed.txt && ok "(s-3) malformed fingerprint refused with the correct reason" || bad "(s-3) render failed but without the expected malformed-fingerprint message"
fi

APKSIGNER_FORM="4ac9ad19281eb8e9902d9c9030d692916efa8f4772890fef07260f8f5a6f77aefc9f"
if helm template "$CHART" "${SETS[@]}" --set assetlinks.releaseFingerprint="$APKSIGNER_FORM" >/dev/null 2>"$TMP"/al-apksigner.txt; then
  bad "(s-4) apksigner-form (lowercase, unseparated) fingerprint should FAIL the render"
else
  grep -q "$K_MOBILE_ASSETLINKS" "$TMP"/al-apksigner.txt && ok "(s-4) apksigner-form fingerprint refused (must be colon-separated UPPERCASE hex)" || bad "(s-4) render failed but without the MOBILE/ASSETLINKS message"
fi

EXTRA_FP="AA:BB:CC:DD:EE:FF:00:11:22:33:44:55:66:77:88:99:AA:BB:CC:DD:EE:FF:00:11:22:33:44:55:66:77:88:99"
if helm template "$CHART" "${SETS[@]}" --set "assetlinks.extraFingerprints={$EXTRA_FP}" >/dev/null 2>"$TMP"/al-unack.txt; then
  bad "(s-5) unacknowledged extraFingerprints should FAIL the render"
else
  grep -q "$K_MOBILE_ASSETLINKS" "$TMP"/al-unack.txt && grep -qi "acknowledgeExtraSigningKeys" "$TMP"/al-unack.txt && ok "(s-5) unacknowledged extraFingerprints refused with the acknowledgement message" || bad "(s-5) render failed but without the acknowledgement message"
fi

if helm template "$CHART" "${SETS[@]}" --set ingress.enabled=true --set "ingress.hosts[0].host=reeve.example.com" --set "assetlinks.extraFingerprints={$EXTRA_FP}" --set assetlinks.acknowledgeExtraSigningKeys=true >/dev/null 2>"$TMP"/al-notls.txt; then
  bad "(s-6) extraFingerprints + empty ingress.tls should FAIL the render"
else
  grep -q "$K_MOBILE_ASSETLINKS" "$TMP"/al-notls.txt && grep -qi "ingress.tls is empty" "$TMP"/al-notls.txt && ok "(s-6) empty ingress.tls refused (Android's verifier rejects plaintext/self-signed)" || bad "(s-6) render failed but without the ingress.tls message"
fi

if helm template "$CHART" "${SETS[@]}" --set ingress.enabled=true --set "assetlinks.extraFingerprints={$EXTRA_FP}" --set assetlinks.acknowledgeExtraSigningKeys=true --set "ingress.tls[0].secretName=t" --set "ingress.tls[0].hosts[0]=reeve.local" >/dev/null 2>"$TMP"/al-local.txt; then
  bad "(s-7) ingress host reeve.local (default) + extraFingerprints should FAIL the render"
else
  grep -q "$K_MOBILE_ASSETLINKS" "$TMP"/al-local.txt && grep -qi "not a publicly resolvable domain" "$TMP"/al-local.txt && ok "(s-7) .local ingress host refused when a signing key is trusted" || bad "(s-7) render failed but without the not-publicly-resolvable message"
fi

if helm template "$CHART" "${SETS[@]}" --set ingress.enabled=true --set 'ingress.annotations.nginx\.ingress\.kubernetes\.io/rewrite-target=/' >/dev/null 2>"$TMP"/al-rewrite.txt; then
  bad "(s-8) rewrite-target annotation should FAIL the render even with no extraFingerprints set"
else
  grep -q "$K_MOBILE_ASSETLINKS" "$TMP"/al-rewrite.txt && grep -qi "rewrite" "$TMP"/al-rewrite.txt && ok "(s-8) rewrite-target annotation refused with NO fingerprints set (the critical unconditional-guard fix)" || bad "(s-8) render failed but without the rewrite-target message"
fi

OK_SET=("${SETS[@]}" --set ingress.enabled=true --set "ingress.hosts[0].host=reeve.example.com" --set "assetlinks.extraFingerprints={$EXTRA_FP}" --set assetlinks.acknowledgeExtraSigningKeys=true --set "ingress.tls[0].secretName=t" --set "ingress.tls[0].hosts[0]=reeve.example.com")
if helm template "$CHART" "${OK_SET[@]}" >/dev/null 2>"$TMP"/al-ok.txt; then
  ok "(s-9) two acknowledged keys + real host + tls renders"
else
  bad "(s-9) two acknowledged keys + real host + tls should render"; cat "$TMP"/al-ok.txt
fi
CM="$(tmpl frontend-assetlinks.yaml "${OK_SET[@]}")"
echo "$CM" | grep -q "^kind: ConfigMap" && ok "(s-9) ConfigMap renders when extraFingerprints is set" || bad "(s-9) ConfigMap should render when extraFingerprints is set"
echo "$CM" | grep -q "name: release-name-reeve-assetlinks" && ok "(s-9) ConfigMap is named <fullname>-assetlinks" || bad "(s-9) ConfigMap should be named <fullname>-assetlinks"
echo "$CM" | grep -q "00:11:22:33:44:55:66:77:88:99:AA:BB:CC:DD:EE:FF:00:11:22:33:44:55:66:77:88:99:AA:BB:CC:DD:EE:FF" && ok "(s-9) official releaseFingerprint is PRESERVED in the merged statement" || bad "(s-9) official releaseFingerprint should be preserved (never replaced)"
echo "$CM" | grep -q "$EXTRA_FP" && ok "(s-9) operator's extraFingerprints entry is ADDED to the merged statement" || bad "(s-9) operator's extraFingerprints entry should be added"

DEP_ON="$(tmpl frontend-deployment.yaml "${OK_SET[@]}")"
echo "$DEP_ON" | grep -q "checksum/assetlinks:" && ok "(s-10) frontend Deployment carries checksum/assetlinks when extraFingerprints is set" || bad "(s-10) frontend Deployment should carry checksum/assetlinks when extraFingerprints is set"
echo "$DEP_ON" | grep -q "subPath: assetlinks.json" && ok "(s-10) frontend Deployment mounts the ConfigMap via subPath (not a directory mount)" || bad "(s-10) frontend Deployment should mount assetlinks.json via subPath"
DEP_OFF="$(tmpl frontend-deployment.yaml "${SETS[@]}")"
echo "$DEP_OFF" | grep -q "checksum/assetlinks:" && bad "(s-10) frontend Deployment should NOT carry checksum/assetlinks by default (no extraFingerprints)" || ok "(s-10) no checksum/assetlinks by default (no extraFingerprints)"
echo "$DEP_OFF" | grep -q "name: assetlinks" && bad "(s-10) frontend Deployment should NOT reference an assetlinks volume by default" || ok "(s-10) no assetlinks volume/mount by default (no dangling ConfigMap reference)"

fi

if want t; then
echo "== (t) WebAuthn RpId: explicit value, ingress-derived default, and the two cases that must stay off =="

DEP_OFF="$(tmpl backend-deployment.yaml)"
echo "$DEP_OFF" | grep -q "Authentication__WebAuthn" && bad "(t-1) default install should render NO Authentication__WebAuthn env" || ok "(t-1) default install renders no WebAuthn env (feature stays off until declared)"

DEP_ING="$(tmpl backend-deployment.yaml --set ingress.enabled=true --set "ingress.hosts[0].host=reeve.example.com")"
echo "$DEP_ING" | grep -A1 "name: Authentication__WebAuthn__RpId" | grep -q 'value: "reeve.example.com"' && ok "(t-2) rpId defaults to the declared ingress host" || bad "(t-2) rpId should default to ingress.hosts[0].host"

DEP_EXP="$(tmpl backend-deployment.yaml --set ingress.enabled=true --set "ingress.hosts[0].host=app.example.com" --set authentication.webAuthn.rpId=example.com)"
echo "$DEP_EXP" | grep -A1 "name: Authentication__WebAuthn__RpId" | grep -q 'value: "example.com"' && ok "(t-3) an explicit rpId wins over the ingress host" || bad "(t-3) an explicit rpId should win over the ingress host"

DEP_NOING="$(tmpl backend-deployment.yaml --set authentication.webAuthn.rpId=example.com)"
echo "$DEP_NOING" | grep -A1 "name: Authentication__WebAuthn__RpId" | grep -q 'value: "example.com"' && ok "(t-4) an explicit rpId renders with ingress disabled" || bad "(t-4) an explicit rpId should render with ingress disabled"

DEP_IP="$(tmpl backend-deployment.yaml --set ingress.enabled=true --set "ingress.hosts[0].host=192.168.1.10")"
echo "$DEP_IP" | grep -q "Authentication__WebAuthn" && bad "(t-5) an IPv4 ingress host should derive NO rpId (an IP can never be an RP ID)" || ok "(t-5) an IPv4 ingress host derives no rpId"

DEP_LOCAL="$(tmpl backend-deployment.yaml --set ingress.enabled=true)"
echo "$DEP_LOCAL" | grep -q "Authentication__WebAuthn" && bad "(t-5b) the shipped reeve.local default should derive NO rpId (not publicly resolvable)" || ok "(t-5b) a non-publicly-resolvable ingress host derives no rpId"

echo "$DEP_ING" | grep -q "name: Authentication__WebAuthn__RpName" && ok "(t-6) the derived case still renders RpName" || bad "(t-6) the derived case should render RpName"
echo "$DEP_ING" | grep -q "name: Authentication__WebAuthn__ResidentKeyRequirement" && ok "(t-6) the derived case still renders ResidentKeyRequirement" || bad "(t-6) the derived case should render ResidentKeyRequirement"

DEP_ORIG="$(tmpl backend-deployment.yaml --set ingress.enabled=true --set "ingress.hosts[0].host=reeve.example.com" --set "authentication.webAuthn.allowedOrigins={https://reeve.example.com}")"
echo "$DEP_ORIG" | grep -q "name: Authentication__WebAuthn__AllowedOrigins__0" && ok "(t-7) declared allowedOrigins render as indexed env" || bad "(t-7) declared allowedOrigins should render as indexed env"

echo "$DEP_ING" | grep -q "Authentication__WebAuthn__AllowedOrigins__" && bad "(t-8) the chart should NOT invent an origin — the backend derives it" || ok "(t-8) no origin env when none is declared (the backend derives it, in one place)"

fi

if want u; then
echo "== (u) NetworkPolicy podSelector: the backend only — sibling pods sharing reeve.selectorLabels are NOT captured =="
NPS=(--set networkPolicy.enabled=true --set adapters.matterBridge.enabled=true --set redis.builtin.enabled=true)
NP="$(tmpl networkpolicy.yaml "${NPS[@]}")"
echo "$NP" | grep -q "^kind: NetworkPolicy" && ok "(u-1) the policy renders with networkPolicy.enabled=true" || bad "(u-1) the policy should render with networkPolicy.enabled=true"

SEL="$(awk '/^  podSelector:/{p=1;next} p&&/^  [^ ]/{exit} p' <<<"$NP")"
grep -q "app.kubernetes.io/name: reeve" <<<"$SEL" && ok "(u-2) podSelector still carries app.kubernetes.io/name" || bad "(u-2) podSelector should still carry app.kubernetes.io/name"
grep -q "app.kubernetes.io/instance: release-name" <<<"$SEL" && ok "(u-2) podSelector still carries app.kubernetes.io/instance" || bad "(u-2) podSelector should still carry app.kubernetes.io/instance"

ADMITS="$(npcomponents "$NP")"
[[ -n "$ADMITS" ]] && ok "(u-3) podSelector constrains app.kubernetes.io/component (an unconstrained selector admits EVERY pod in the release)" || bad "(u-3) podSelector must constrain app.kubernetes.io/component — without it the policy selects every pod this chart ships"
[[ "$(printf '%s\n' "$ADMITS" | sort | tr '\n' ',')" = "backend,db-migration," ]] && ok "(u-3) the admitted components are exactly backend + db-migration" || bad "(u-3) the admitted components should be exactly backend + db-migration, got: $(printf '%s' "$ADMITS" | tr '\n' ' ')"

selects() {
  local labels c
  labels="$(podlabels "$1")"
  grep -qxF "app.kubernetes.io/name: reeve" <<<"$labels" || return 1
  grep -qxF "app.kubernetes.io/instance: release-name" <<<"$labels" || return 1
  [[ -z "$ADMITS" ]] && return 0
  c="$(podcomponent "$1")"
  [[ -n "$c" ]] && grep -qxF "$c" <<<"$ADMITS"
}

BE_DEP="$(tmpl backend-deployment.yaml "${NPS[@]}")"
selects "$BE_DEP" && ok "(u-4) the backend Deployment IS selected" || bad "(u-4) the backend Deployment should be selected (component: $(podcomponent "$BE_DEP"))"
BE_SS="$(tmpl backend-statefulset.yaml "${NPS[@]}" --set persistence.plugins.enabled=true --set persistence.plugins.mode=perReplica)"
selects "$BE_SS" && ok "(u-4) the perReplica backend StatefulSet IS selected" || bad "(u-4) the perReplica backend StatefulSet should be selected (component: $(podcomponent "$BE_SS"))"

MIG="$(tmpl backend-migration-job.yaml "${NPS[@]}")"
selects "$MIG" && ok "(u-5) the db-migration Job IS selected (it needs the Postgres + DNS egress this policy grants)" || bad "(u-5) the db-migration Job should be selected (component: $(podcomponent "$MIG"))"

excluded() {
  local row="$1" file="$2" want="$3" why="$4" out got
  out="$(tmpl "$file" "${NPS[@]}" "${@:5}")"
  got="$(podcomponent "$out")"
  if [[ "$got" != "$want" ]]; then
    bad "($row) expected $file to render a pod template with component: $want, read: '${got:-<nothing>}'"
    return
  fi
  if selects "$out"; then
    bad "($row) the $want pod is STILL selected by the backend policy — $why"
  else
    ok "($row) the $want pod is NOT selected by the backend policy"
  fi
}

excluded u-6 matter-bridge-deployment.yaml matter-bridge \
  "it would lose egress to the backend Service (the workload gateway) the moment hostNetwork is turned off"

excluded u-7 frontend-deployment.yaml frontend \
  "this policy carries no rule the frontend needs"

excluded u-9 pool-deployment.yaml plugin-pool \
  "it would be given the backend's egress to the database and Redis, and the pool runs plugins" "${POOL_SETS[@]}"
REDIS_POD="$(tmpl redis-builtin.yaml "${NPS[@]}")"
egressselects "$NP" 6379 "$REDIS_POD" \
  && ok "(u-7) the Redis egress selector matches the built-in Redis pod labels" \
  || bad "(u-7) the Redis egress selector must match the built-in Redis pod labels"
redis_policy_selector() { awk '/^  podSelector:/{p=1;next} p&&/^  [^ ]/{exit} p&&/^      [a-z]/{sub(/^ +/,""); print}' <<<"$1"; }
redis_policy_peers() { awk '/^  ingress:/{p=1;next} p&&/^  [^ ]/{exit} p&&/^              [a-z]/{sub(/^ +/,""); print}' <<<"$1"; }
labels_match() {
  local selector="$1" labels pair
  labels="$(podlabels "$2")"
  [[ -n "$selector" ]] || return 1
  while IFS= read -r pair; do grep -qxF "$pair" <<<"$labels" || return 1; done <<<"$selector"
}
REDIS_NP="$(doc "$NP" NetworkPolicy '-redis$')"
REDIS_PEERS="$(redis_policy_peers "$REDIS_NP")"
if labels_match "$(redis_policy_selector "$REDIS_NP")" "$REDIS_POD" \
  && ! labels_match "$(redis_policy_selector "$REDIS_NP")" "$BE_DEP" \
  && [[ "$(sed -n '/^  policyTypes:/,/^  ingress:/p' <<<"$REDIS_NP" | grep -c '^    - ')" -eq 1 ]] \
  && grep -q '^    - Ingress$' <<<"$REDIS_NP"; then
  ok "(u-8) with networkPolicy.enabled a policy selects the built-in Redis pod, and only it, for ingress"
else
  bad "(u-8) networkPolicy.enabled must render an ingress policy selecting the built-in Redis pod"
fi
if [[ "$(grep -c '^    - from:' <<<"$REDIS_NP")" -eq 1 ]] && labels_match "$REDIS_PEERS" "$BE_DEP" && labels_match "$REDIS_PEERS" "$BE_SS" \
  && ! labels_match "$REDIS_PEERS" "$MIG" && ! labels_match "$REDIS_PEERS" "$(tmpl frontend-deployment.yaml "${NPS[@]}")" \
  && ! labels_match "$REDIS_PEERS" "$(tmpl matter-bridge-deployment.yaml "${NPS[@]}")" \
  && ! grep -q 'namespaceSelector\|ipBlock' <<<"$REDIS_NP" \
  && [[ "$(grep -c '^ *port: ' <<<"$REDIS_NP")" -eq 1 ]] && grep -q '^ *port: 6379$' <<<"$REDIS_NP"; then
  ok "(u-8) only backend pods reach the built-in Redis, on 6379; plugin workloads and other release pods do not"
else
  bad "(u-8) the Redis policy must admit backend pods on 6379 and nothing else"
fi
empty "$(doc "$(tmpl networkpolicy.yaml --set networkPolicy.enabled=false)" NetworkPolicy '-redis$')" \
  && empty "$(doc "$(tmpl networkpolicy.yaml "${NPS[@]}" --set redis.builtin.enabled=false --set redis.external.enabled=true --set redis.external.host=redis.example.com)" NetworkPolicy '-redis$')" \
  && ok "(u-8) no Redis policy without networkPolicy.enabled or without the built-in Redis" \
  || bad "(u-8) the Redis policy must render only with networkPolicy.enabled and the built-in Redis"
brokeregress() {
  awk -v cidr="cidr: $2" '
    function check() { if (index(rule, cidr "\n") && index(rule, "port: 1883\n") && index(rule, "port: 8883\n")) found = 1 }
    /^  egress:/ { active = 1; next }
    active && /^  [^ ]/ { active = 0 }
    active && /^    - to:/ { check(); rule = ""; next }
    active { line = $0; sub(/^ +/, "", line); rule = rule line "\n" }
    END { check(); exit !found }
  ' <<<"$1"
}
brokeregress "$NP" 0.0.0.0/0 \
  && ok "(u-7) the backend may reach an operator's MQTT broker on 1883 and 8883" \
  || bad "(u-7) the backend policy must allow egress to an operator's MQTT broker on 1883 and 8883"
brokeregress "$(tmpl networkpolicy.yaml "${NPS[@]}" --set networkPolicy.egressExternalServicesCidr=192.0.2.0/24)" 192.0.2.0/24 \
  && ok "(u-7) the broker egress follows networkPolicy.egressExternalServicesCidr" \
  || bad "(u-7) the broker egress must follow networkPolicy.egressExternalServicesCidr"
egressrule() {
  awk -v cidr="cidr: $2" -v port="port: $3" '
    function check() { if (index(rule, cidr "\n") && index(rule, port "\n")) found = 1 }
    /^  egress:/ { active = 1; next }
    active && /^  [^ ]/ { active = 0 }
    active && /^    - to:/ { check(); rule = ""; next }
    active { line = $0; sub(/^ +/, "", line); rule = rule line "\n" }
    END { check(); exit !found }
  ' <<<"$1"
}
NP_PORTS=(--set networkPolicy.enabled=true --set networkPolicy.egressExternalServicesCidr=192.0.2.0/24
  --set redis.builtin.enabled=false --set redis.external.enabled=true --set redis.external.host=redis.example.com
  --set redis.external.port=6380 --set postgresql.external.port=6432 --set postgresql.external.useCnpgSecret=false)
NP_EXT="$(tmpl networkpolicy.yaml "${NP_PORTS[@]}")"
egressrule "$NP_EXT" 192.0.2.0/24 6380 && egressrule "$NP_EXT" 192.0.2.0/24 6432 \
  && ! grep -qE 'port: (6379|5432)$' <<<"$NP_EXT" \
  && ok "(u-7) external PostgreSQL and Redis on non-default ports get egress on those ports, not 5432 and 6379" \
  || bad "(u-7) the egress to external PostgreSQL and Redis must use postgresql.external.port and redis.external.port"
WAIT_PG="$(initc "$(tmpl backend-deployment.yaml "${NP_PORTS[@]}")" wait-for-postgres)"
grep -q 'until nc -z reeve-db-rw 6432;' <<<"$WAIT_PG" \
  && ok "(u-7) wait-for-postgres probes the port the egress rule opens" \
  || bad "(u-7) wait-for-postgres must probe postgresql.external.port"

fi

echo
echo "== (v) matter-bridge camera media port: the declaration and the env var cannot drift =="

media_out="$(helm template rel "$CHART" "${SETS[@]}" \
  --set adapters.matterBridge.enabled=true \
  -s templates/matter-bridge-deployment.yaml 2>&1)"

media_declared="$(printf '%s\n' "$media_out" | grep -A 1 'name: matter-media' | grep 'containerPort:' | tr -dc '0-9')"
media_env="$(printf '%s\n' "$media_out" | grep -A 1 'name: MATTER_BRIDGE_MEDIA_PORT' | grep 'value:' | tr -dc '0-9')"

[[ -n "$media_declared" ]] \
  && ok "(v-1) a matter-media containerPort is declared ($media_declared)" \
  || bad "(v-1) no matter-media containerPort is declared — nothing tells an operator which port to open"
[[ -n "$media_env" ]] \
  && ok "(v-2) MATTER_BRIDGE_MEDIA_PORT is passed to the container ($media_env)" \
  || bad "(v-2) MATTER_BRIDGE_MEDIA_PORT is not set — the bridge would pick an ephemeral port"
[[ -n "$media_declared" ]] && [[ "$media_declared" = "$media_env" ]] \
  && ok "(v-3) the declaration and the env var are the same port" \
  || bad "(v-3) declared $media_declared but told the bridge $media_env — a firewall rule for the wrong port"
printf '%s\n' "$media_out" | grep -A 2 'name: matter-media' | grep -q 'protocol: UDP' \
  && ok "(v-4) the media port is UDP (ICE/DTLS/SRTP; TCP would be silently unreachable)" \
  || bad "(v-4) the media port is not declared UDP"

printf '%s\n' "$media_out" | grep -A 2 'name: matter-op-tcp' | grep -q 'protocol: TCP' \
  && ok "(v-4b) the Matter operational port is also declared TCP (WebRTC signalling needs it)" \
  || bad "(v-4b) 5540/tcp is not declared — a firewall rule from this chart would block WebRTC signalling"

media_over="$(helm template rel "$CHART" "${SETS[@]}" \
  --set adapters.matterBridge.enabled=true \
  --set adapters.matterBridge.mediaPort=6541 \
  -s templates/matter-bridge-deployment.yaml 2>&1)"
over_declared="$(printf '%s\n' "$media_over" | grep -A 1 'name: matter-media' | grep 'containerPort:' | tr -dc '0-9')"
over_env="$(printf '%s\n' "$media_over" | grep -A 1 'name: MATTER_BRIDGE_MEDIA_PORT' | grep 'value:' | tr -dc '0-9')"
[[ "$over_declared" = "6541" ]] && [[ "$over_env" = "6541" ]] \
  && ok "(v-5) an override reaches both the declaration and the env var" \
  || bad "(v-5) override reached declaration=$over_declared env=$over_env — one of them is hardcoded"

lan_out="$(helm template rel "$CHART" "${SETS[@]}" \
  --set adapters.matterBridge.enabled=true \
  --set adapters.matterBridge.hostNetwork=false \
  --set adapters.matterBridge.networkAttachment=lan-iot \
  -s templates/matter-bridge-deployment.yaml 2>&1)"
printf '%s\n' "$lan_out" | grep -q 'k8s.v1.cni.cncf.io/networks: "lan-iot"' \
  && ok "(v-6) the attachment is requested on the bridge pod" \
  || bad "(v-6) the attachment annotation never rendered — the pod would come up with no LAN NIC"
printf '%s\n' "$lan_out" | grep -q 'dnsPolicy: ClusterFirst$' \
  && ok "(v-7) dnsPolicy follows hostNetwork: false" \
  || bad "(v-7) dnsPolicy stayed ClusterFirstWithHostNet on a pod that no longer uses the host netns"
printf '%s\n' "$lan_out" | grep -A 1 'name: MATTER_BRIDGE_NETWORK_INTERFACE' | grep -q '"net1"' \
  && ok "(v-8) the advertise interface defaults to the one Multus creates (net1)" \
  || bad "(v-8) MATTER_BRIDGE_NETWORK_INTERFACE did not follow the attachment"
helm template rel "$CHART" "${SETS[@]}" \
  --set adapters.matterBridge.enabled=true \
  --set adapters.matterBridge.hostNetwork=false \
  --set adapters.matterBridge.networkAttachment=lan-iot \
  --set adapters.matterBridge.networkInterface=eth1 \
  -s templates/matter-bridge-deployment.yaml 2>&1 \
  | grep -A 1 'name: MATTER_BRIDGE_NETWORK_INTERFACE' | grep -q '"eth1"' \
  && ok "(v-9) and an explicit interface still wins over that default" \
  || bad "(v-9) networkInterface was overridden by the attachment default"
if helm template rel "$CHART" "${SETS[@]}" \
    --set adapters.matterBridge.enabled=true \
    --set adapters.matterBridge.networkAttachment=lan-iot \
    -s templates/matter-bridge-deployment.yaml >/dev/null 2>"$TMP"/mb-net.txt; then
  bad "(v-10) an attachment together with hostNetwork rendered"
else
  grep -q 'Set hostNetwork=false' "$TMP"/mb-net.txt \
    && ok "(v-10) an attachment together with hostNetwork is refused, by name" \
    || { bad "(v-10) refused, but not by the network guard"; head -1 "$TMP"/mb-net.txt; }
fi
printf '%s\n' "$(helm template rel "$CHART" "${SETS[@]}" \
  --set adapters.matterBridge.enabled=true \
  --set-string 'podAnnotations.example\.io/global=1' \
  -s templates/matter-bridge-deployment.yaml 2>&1)" | grep -q 'example.io/global' \
  && bad "(v-11) the chart-wide podAnnotations leak onto the bridge pod" \
  || ok "(v-11) the bridge pod takes only what its own settings put there"

echo
echo "== (w) media-plane credentials: what MediaMTX will not take must not render =="
plane_escaped="$(helm template rel "$CHART" "${SETS[@]}" --set cameras.mediaPlane.enabled=true \
  --set cameras.mediaPlane.auth.passwordSource.value=SafePass1 -s templates/mediamtx.yaml 2>&1)"
if grep -q 'MTX_AUTHINTERNALUSERS_0_PASS_FILE' <<<"$plane_escaped" \
  && grep -q "sed 's/" <<<"$plane_escaped" \
  && grep -q '/resolved/password' <<<"$plane_escaped"; then
  ok "MediaMTX init escapes quotes and backslashes while reading the password file"
else
  bad "MediaMTX init must escape password characters before writing YAML"
fi
plane_vals() {
  printf 'cameras:\n  mediaPlane:\n    enabled: true\n    auth:\n      username: %s\n      password: %s\n' \
    "$([[ "$1" = username ]] && printf '%s' "\"$2\"" || printf 'reeve')" \
    "$([[ "$1" = password ]] && printf '%s' "\"$2\"" || printf 'SafePass1')" > "$TMP"/plane.yaml
}
plane_denies() {
  plane_vals "$2" "$3"
  if helm template rel "$CHART" "${SETS[@]}" -f "$TMP"/plane.yaml -s templates/mediamtx.yaml >/dev/null 2>"$TMP"/plane-err.txt; then
    bad "(w) $1 — rendered, and would crash-loop the plane"
  else
    grep -q "will not accept in a credential" "$TMP"/plane-err.txt \
      && ok "(w) $1" || { bad "(w) $1 — refused, but not by the credential guard"; head -1 "$TMP"/plane-err.txt; }
  fi
}
plane_denies "a slash in the password, which plain base64 yields about half the time"  password '/'
plane_denies "a comma, which the server's own message calls legal"                     password ','
plane_denies "a space, which that message does not mention at all"                     password ' '
plane_denies "a backslash, which decodes to a DIFFERENT password rather than crashing" password '\\'
plane_denies "the same rule on the account name, which goes through the same check"    username 'ree/ve'
if helm template rel "$CHART" "${SETS[@]}" --set cameras.mediaPlane.enabled=true \
    --set-string "cameras.mediaPlane.auth.password=Ab9-_xY2zQ7=" -s templates/mediamtx.yaml >/dev/null 2>"$TMP"/plane-ok.txt; then
  ok "(w) what \`openssl rand -base64 32 | tr '+/' '-_'\` produces renders"
else
  bad "(w) the recommended generator does not render"; cat "$TMP"/plane-ok.txt
fi
if helm template rel "$CHART" "${SETS[@]}" --set cameras.mediaPlane.enabled=true \
    --set cameras.mediaPlane.auth.existingSecret=elsewhere \
    --set-string "cameras.mediaPlane.auth.password=aB1/zZ9" -s templates/mediamtx.yaml >/dev/null 2>&1; then
  ok "(w) a leftover inline password is ignored once existingSecret is set"
else
  bad "(w) a leftover inline password blocks the move to a Secret"
fi
printf 'cameras:\n  mediaPlane:\n    enabled: true\n    auth:\n      password: 12345678\n' > "$TMP"/coerce.yaml
if helm template rel "$CHART" "${SETS[@]}" -f "$TMP"/coerce.yaml -s templates/mediamtx.yaml >/dev/null 2>"$TMP"/coerce.txt; then
  bad "(w) an unquoted numeric password rendered as 1.2345678e+07"
else
  grep -q "was read as a" "$TMP"/coerce.txt && ok "(w) an unquoted numeric password is refused, not silently rewritten" \
    || bad "(w) refused, but not by the coercion guard"
fi

host_denies() {
  printf 'cameras:\n  mediaPlane:\n    enabled: true\n    %s: %s\n' "$2" "$3" > "$TMP"/host.yaml
  if helm template rel "$CHART" "${SETS[@]}" -f "$TMP"/host.yaml -s templates/mediamtx.yaml \
      >/dev/null 2>"$TMP"/host-err.txt; then
    bad "(x) $1 — rendered instead of failing"
  else
    grep -q "must be a bare host" "$TMP"/host-err.txt \
      && ok "(x) $1" || { bad "(x) $1 — refused, but not by the host guard"; head -1 "$TMP"/host-err.txt; }
  fi
}
host_denies "a port on the LAN address, which MediaMTX cannot be told"      lanHost    '"192.0.2.10:8189"'
host_denies "a scheme on the LAN address"                                   lanHost    '"http://192.0.2.10"'
host_denies "a port on the public name, the same rule on the other field"   publicHost '"cameras.example.org:8189"'
printf 'cameras:\n  mediaPlane:\n    enabled: true\n    auth:\n      password: "Ab9-_xY2zQ7="\n    lanHost: "192.0.2.10"\n    publicHost: "cameras.example.org"\n' > "$TMP"/hosts.yaml
if helm template rel "$CHART" "${SETS[@]}" -f "$TMP"/hosts.yaml -s templates/mediamtx.yaml 2>/dev/null \
    | grep -q 'webrtcAdditionalHosts: \["192.0.2.10", "cameras.example.org"\]'; then
  ok "(x) a LAN address and a public name are both announced"
else
  bad "(x) one announced host displaced the other"
fi

if want y; then
echo
echo "== (y) the fMP4 rung: RTSP on loopback, and a remux beside it in the same pod =="


rung_on="$(helm template rel "$CHART" "${SETS[@]}" "${PLANE_ON[@]}" 2>&1)"
printf '%s\n' "$rung_on" | grep -q "^Error:" \
  && bad "(y-0) the chart does not render with the plane enabled" \
  || ok "(y-0) the chart renders with the plane enabled"

rung_cfg="$(doc "$rung_on" ConfigMap "$K_RE_MEDIA_PLANE_CONFIG")"
rung_pod="$(doc "$rung_on" Deployment "$K_RE_MEDIA_PLANE")"

printf '%s\n' "$rung_cfg" | grep -qE '^ *rtsp: yes' \
  && ok "(y-1) the plane serves RTSP while the remux is enabled" \
  || bad "(y-1) the plane still renders rtsp: no — the remux would have nothing to read"

printf '%s\n' "$rung_cfg" | grep -qE '^ *rtspAddress: 127\.0\.0\.1:' \
  && ok "(y-2) the RTSP listener binds loopback only" \
  || bad "(y-2) the RTSP listener is not bound to 127.0.0.1 — it is reachable beyond the pod"

printf '%s\n' "$rung_on" | grep -q 'targetPort: rtsp' \
  && bad "(y-3) RTSP is published on a Service — one credential away from every camera" \
  || ok "(y-3) RTSP reaches no Service at all"

empty "$(doc "$rung_on" Deployment '-media-remux$')" \
  && ok "(y-4) no second Deployment is rendered" \
  || bad "(y-4) a separate remux Deployment is rendered"
printf '%s\n' "$rung_pod" | grep -q 'name: go2rtc' \
  && ok "(y-5) the remux is a container inside the plane's own pod" \
  || bad "(y-5) no go2rtc container in the media-plane pod — the rung is not deployed at all"

rung_cfgvol="$(printf '%s\n' "$rung_pod" \
  | awk '/^ *volumes:/{v=1} v && /- name: remux-config/{getline; gsub(/^ +| +$/,""); print; exit}')"
[[ "$rung_cfgvol" = "emptyDir: {}" ]] \
  && ok "(y-6) the remux config is a writable emptyDir (go2rtc persists each stream into it)" \
  || bad "(y-6) the remux-config volume is '$rung_cfgvol', not emptyDir — every registration would answer 400 having worked"
printf '%s\n' "$rung_pod" | grep -A 2 'mountPath: /config' | grep -q 'readOnly: true' \
  && bad "(y-6b) the remux config is mounted read-only — go2rtc cannot persist the stream it just took" \
  || ok "(y-6b) and it is not mounted read-only"

rung_remux_cfg="$(doc "$rung_on" ConfigMap "$K_RE_MEDIA_REMUX_CONFIG")"
empty "$rung_remux_cfg" \
  && bad "(y-7) no remux seed config is rendered — (y-8) below would pass on an empty string" \
  || ok "(y-7) a remux seed config is rendered"
printf '%s\n' "$rung_remux_cfg" | grep -q 'streams: {}' \
  && bad "(y-8) the seed carries streams: {} — go2rtc's writer refuses to write past it" \
  || ok "(y-8) the seed leaves the streams key for go2rtc to write"

rung_api="$(doc "$rung_on" Service '-media-plane-control$' | grep -A 2 'name: remux-api' | grep 'port:' | head -1 | tr -dc '0-9')"
[[ -n "$rung_api" ]] \
  && ok "(y-9) the remux API is on the plane's existing ClusterIP Service ($rung_api)" \
  || bad "(y-9) nothing serves the remux API — the backend could not register a stream"
rung_declared="$(printf '%s\n' "$rung_pod" | grep -A 1 'name: remux-api' | grep 'containerPort:' | tr -dc '0-9')"
{ [[ -n "$rung_declared" ]] && [[ "$rung_declared" = "$rung_api" ]]; } \
  && ok "(y-10) declared and served on the same port" \
  || bad "(y-10) declared '$rung_declared' but served '$rung_api' — one of them is hardcoded"

printf '%s\n' "$rung_on" | grep -q 'Cameras__MediaPlane__RemuxAddress' \
  && ok "(y-11) the backend is told where the remux is" \
  || bad "(y-11) the backend has no remux address — the rung would never be offered"
rung_remux_host="$(printf '%s\n' "$rung_on" | grep -A 1 'Cameras__MediaPlane__RemuxAddress' \
  | grep 'value:' | sed -E 's#.*//([^:/]+).*#\1#')"
printf '%s\n' "$rung_on" | awk '/^kind: Service$/{s=1} s&&/^  name: /{print $2; s=0}' | grep -qx "$rung_remux_host" \
  && ok "(y-11b) at a Service this chart renders ($rung_remux_host)" \
  || bad "(y-11b) the backend is sent to '$rung_remux_host', which this chart renders no Service for"
printf '%s\n' "$rung_on" | grep -A 1 'Cameras__MediaPlane__RtspAddress' | grep -q 'rtsp://127.0.0.1:' \
  && ok "(y-12) and to read the plane over loopback" \
  || bad "(y-12) the backend hands the remux an RTSP address that is not the loopback one it can reach"
rung_dialled="$(printf '%s\n' "$rung_on" | grep -A 1 'Cameras__MediaPlane__RtspAddress' \
  | grep 'value:' | sed -E 's#.*127\.0\.0\.1:([0-9]+).*#\1#')"
rung_bound="$(printf '%s\n' "$rung_cfg" | grep 'rtspAddress:' | sed -E 's#.*:([0-9]+) *$#\1#')"
{ [[ -n "$rung_dialled" ]] && [[ "$rung_dialled" = "$rung_bound" ]]; } \
  && ok "(y-12f) on the port the plane actually binds ($rung_bound)" \
  || bad "(y-12f) the backend dials port '$rung_dialled' but the plane binds '$rung_bound' — go2rtc takes a stream it cannot dial and answers 200"

printf '%s\n' "$rung_cfg" | grep -q 'user: any' \
  && ok "(y-12b) the plane takes an anonymous reader" \
  || bad "(y-12b) no anonymous reader — the remux would have to carry the plane's password"
rung_anon_ips="$(printf '%s\n' "$rung_cfg" \
  | awk '/user: any/{a=1} a && /ips:/{sub(/^ *ips: */,""); gsub(/ +$/,""); print; exit}')"
[[ "$rung_anon_ips" = "[127.0.0.1/32]" ]] \
  && ok "(y-12c) restricted to loopback, and to nothing else" \
  || bad "(y-12c) the anonymous reader reaches '$rung_anon_ips' — anything beyond loopback reads every camera"
rung_anon_perms="$(printf '%s\n' "$rung_cfg" \
  | awk '/user: any/{a=1} a && /permissions:/{sub(/^ *permissions: */,""); gsub(/ +$/,""); print; exit}')"
[[ "$rung_anon_perms" = "[{action: read}]" ]] \
  && ok "(y-12d) and read-only, with no other action" \
  || bad "(y-12d) the anonymous reader holds '$rung_anon_perms' — publish replaces a picture, api rewrites paths"
printf '%s\n' "$rung_on" | grep -A 1 'Cameras__MediaPlane__RtspAddress' | grep -q '@' \
  && bad "(y-12e) the address handed to the remux still carries a credential it can hand back" \
  || ok "(y-12e) so the address handed to the remux carries no credential at all"

rung_off="$(helm template rel "$CHART" "${SETS[@]}" "${PLANE_ON[@]}" \
  --set cameras.mediaPlane.remux.enabled=false 2>&1)"
printf '%s\n' "$(doc "$rung_off" ConfigMap "$K_RE_MEDIA_PLANE_CONFIG")" | grep -qE '^ *rtsp: no' \
  && ok "(y-13) with the remux off the plane is WebRTC-only again" \
  || bad "(y-13) RTSP is served with nothing to read it"
printf '%s\n' "$(doc "$rung_off" Deployment "$K_RE_MEDIA_PLANE")" | grep -q 'name: go2rtc' \
  && bad "(y-14) the remux container is there while disabled" \
  || ok "(y-14) and carries no remux container"
printf '%s\n' "$(doc "$rung_off" ConfigMap "$K_RE_MEDIA_PLANE_CONFIG")" | grep -q 'user: any' \
  && bad "(y-14b) an anonymous reader is left behind with nothing to read" \
  || ok "(y-14b) and no anonymous reader"

rung_np="$(helm template rel "$CHART" "${SETS[@]}" "${PLANE_ON[@]}" \
  --set networkPolicy.enabled=true -s templates/networkpolicy.yaml 2>&1)"
printf '%s\n' "$(doc "$rung_np" NetworkPolicy "$K_RE_MEDIA_PLANE")" | grep -qE "port: ${rung_api}\b" \
  && ok "(y-15) the plane's policy admits the backend on the remux API port" \
  || bad "(y-15) the remux API is denied to the backend under a policy"
empty "$(doc "$rung_np" NetworkPolicy '-media-remux$')" \
  && ok "(y-16) and no second policy exists for a second pod that no longer does" \
  || bad "(y-16) a media-remux NetworkPolicy is rendered for a pod that is not deployed"
fi


if want z; then
echo
echo "== (z) hardware encoding: the encoder wiring and the device, kept apart =="

PLUG_ON=("${PLANE_ON[@]}" --set cameras.mediaPlane.remux.gpu.enabled=true
  --set cameras.mediaPlane.remux.resources.limits.cpu=1000m
  --set cameras.mediaPlane.remux.resources.limits.memory=512Mi
  --set 'cameras.mediaPlane.remux.resources.limits.gpu\.intel\.com/i915=1')
plug_on="$(helm template rel "$CHART" "${SETS[@]}" "${PLUG_ON[@]}" 2>&1)"
plug_pod="$(doc "$plug_on" Deployment "$K_RE_MEDIA_PLANE")"
empty "$plug_pod" \
  && bad "(z-0) no media-plane Deployment rendered: $(printf '%s' "$plug_on" | head -2)" \
  || ok "(z-0) the plane renders with a card asked for as a resource"
plug_remux="$(printf '%s\n' "$plug_pod" | awk '/name: go2rtc/,0')"
printf '%s\n' "$plug_remux" | grep -q 'gpu.intel.com/i915: 1' \
  && ok "(z-1) the extended resource reaches the remux verbatim" \
  || bad "(z-1) the resource the operator asked for is not on the remux — nothing passes a device"
printf '%s\n' "$plug_remux" | awk '/limits:/,/requests:/' | grep -q 'memory:' \
  && ok "(z-2) beside the cpu and memory limits, not instead of them" \
  || bad "(z-2) naming a card dropped the remux's own cpu/memory limits"
printf '%s\n' "$plug_pod" | grep -q 'supplementalGroups\|gpu-render\|privileged: true' \
  && bad "(z-3) a resource-passed card still drags in a mount, a group or a privilege" \
  || ok "(z-3) and carries no mount, no group and no privilege"

printf '%s\n' "$plug_on" | grep -A 1 "$K_ENCODER_HARDWARE_KEY" | grep -q 'vaapi' \
  && ok "(z-4) the backend is told which encoder to ask for" \
  || bad "(z-4) a card is bound and the backend is never told — it would only ever ask for software"
printf '%s\n' "$(doc "$plug_on" ConfigMap "$K_RE_MEDIA_REMUX_CONFIG")" | grep -q 'init_hw_device' \
  && ok "(z-5) and the seed names the device to it" \
  || bad "(z-5) nothing names a device to the encoder — go2rtc's own template carries no reference"

cuda_on="$(helm template rel "$CHART" "${SETS[@]}" "${PLANE_ON[@]}" \
  --set cameras.mediaPlane.remux.gpu.enabled=true \
  --set cameras.mediaPlane.remux.gpu.encoder=cuda \
  --set 'cameras.mediaPlane.remux.gpu.ffmpeg.h264/cuda=-c:v h264_nvenc' \
  --set cameras.mediaPlane.remux.resources.limits.cpu=1000m \
  --set cameras.mediaPlane.remux.resources.limits.memory=512Mi \
  --set 'cameras.mediaPlane.remux.resources.limits.nvidia\.com/gpu=1' 2>&1)"
printf '%s\n' "$cuda_on" | grep -A 1 "$K_ENCODER_HARDWARE_KEY" | grep -q 'cuda' \
  && ok "(z-6) a non-vaapi encoder reaches the backend by name" \
  || bad "(z-6) the encoder name is not passed through — the chart is wired to one vendor"
cuda_cfg="$(doc "$cuda_on" ConfigMap "$K_RE_MEDIA_REMUX_CONFIG")"
printf '%s\n' "$cuda_cfg" | grep -q 'h264_nvenc' \
  && ok "(z-7) and its own ffmpeg entry is seeded" \
  || bad "(z-7) the operator's ffmpeg entry never reached the seed"
printf '%s\n' "$cuda_cfg" | grep -q 'vaapi' \
  && bad "(z-8) the vaapi entry is seeded alongside an encoder that is not vaapi" \
  || ok "(z-8) replacing the default outright, with no vaapi entry left behind"

HP_ON=("${PLANE_ON[@]}" --set cameras.mediaPlane.remux.gpu.enabled=true
  --set cameras.mediaPlane.remux.gpu.hostPath.enabled=true
  --set cameras.mediaPlane.remux.gpu.hostPath.privileged=true
  --set cameras.mediaPlane.remux.gpu.hostPath.renderGroupId=991)
hp_on="$(helm template rel "$CHART" "${SETS[@]}" "${HP_ON[@]}" 2>&1)"
hp_pod="$(doc "$hp_on" Deployment "$K_RE_MEDIA_PLANE")"
empty "$hp_pod" \
  && bad "(z-9) no media-plane Deployment rendered with a mounted device: $(printf '%s' "$hp_on" | head -2)" \
  || ok "(z-9) the plane renders with the device bind-mounted"
printf '%s\n' "$hp_pod" | awk '/^    spec:/{s=1} /^      containers:/{s=0} s' | grep -q 'supplementalGroups' \
  && ok "(z-10) the pod carries the render group" \
  || bad "(z-10) no supplementalGroups — a non-root container fails the file mode before the cgroup"
hp_group="$(printf '%s\n' "$hp_pod" | grep -A 1 'supplementalGroups:' | grep -oE '[0-9]+' | head -1)"
[[ "$hp_group" = "991" ]] \
  && ok "(z-11) and it is the one configured ($hp_group)" \
  || bad "(z-11) the pod carries group '$hp_group', not the configured 991"
printf '%s\n' "$hp_pod" | awk '/^      volumes:/,0' | grep -A 3 'name: gpu-render' | grep -q 'CharDevice' \
  && ok "(z-12) the node is mounted as a character device, so a typo fails at mount" \
  || bad "(z-12) the device is mounted without CharDevice — a typo would silently create a directory"
hp_remux="$(printf '%s\n' "$hp_pod" | awk '/name: go2rtc/,0')"
printf '%s\n' "$hp_remux" | grep -q 'name: gpu-render' \
  && ok "(z-13) into the remux, which is the only container that encodes" \
  || bad "(z-13) the device is not mounted into the go2rtc container"
printf '%s\n' "$hp_remux" | grep -q 'privileged: true' \
  && ok "(z-14) and the container is privileged, which is what makes the mount openable" \
  || bad "(z-14) an unprivileged container holds a device it cannot open"

refuses "(z-15) a bound encoder with nothing passing a device is refused" 'nothing to pass a device' \
  "${SETS[@]}" "${PLANE_ON[@]}" \
  --set cameras.mediaPlane.remux.gpu.enabled=true
refuses "(z-16) a mount without privilege is refused, by name" 'privileged' \
  "${SETS[@]}" "${PLANE_ON[@]}" \
  --set cameras.mediaPlane.remux.gpu.enabled=true \
  --set cameras.mediaPlane.remux.gpu.hostPath.enabled=true
refuses "(z-17) a mount without a render group is refused, by name" 'renderGroupId' \
  "${SETS[@]}" "${PLANE_ON[@]}" \
  --set cameras.mediaPlane.remux.gpu.enabled=true \
  --set cameras.mediaPlane.remux.gpu.hostPath.enabled=true \
  --set cameras.mediaPlane.remux.gpu.hostPath.privileged=true
refuses "(z-18) a device mounted for an encoder never told about it is refused" 'without gpu.enabled' \
  "${SETS[@]}" "${PLANE_ON[@]}" \
  --set cameras.mediaPlane.remux.gpu.hostPath.enabled=true
refuses "(z-19) an encoder the chart cannot seed for, with no entry of its own, is refused" \
  'must name its go2rtc entry' \
  "${SETS[@]}" "${PLANE_ON[@]}" \
  --set cameras.mediaPlane.remux.gpu.enabled=true \
  --set cameras.mediaPlane.remux.gpu.encoder=cuda \
  --set cameras.mediaPlane.remux.gpu.hostPath.enabled=true \
  --set cameras.mediaPlane.remux.gpu.hostPath.privileged=true \
  --set cameras.mediaPlane.remux.gpu.hostPath.renderGroupId=991

gpu_off="$(helm template rel "$CHART" "${SETS[@]}" "${PLANE_ON[@]}" 2>&1)"
gpu_off_pod="$(doc "$gpu_off" Deployment "$K_RE_MEDIA_PLANE")"
printf '%s\n' "$gpu_off_pod" | grep -q 'supplementalGroups\|gpu-render\|/dev/dri\|privileged: true' \
  && bad "(z-21) hardware encoding is off and the pod still carries a device, a group or a privilege" \
  || ok "(z-21) with it off the pod carries none of it"
fi

if want t2; then
echo
echo "== (t2) the remux can transcode at all: its own RTSP leg, on loopback and nowhere else =="
t2_on="$(helm template rel "$CHART" "${SETS[@]}" "${PLANE_ON[@]}" 2>&1)"
t2_cfg="$(doc "$t2_on" ConfigMap "$K_RE_MEDIA_REMUX_CONFIG")"
t2_pod="$(doc "$t2_on" Deployment "$K_RE_MEDIA_PLANE")"

printf '%s\n' "$t2_cfg" | grep -A 1 '^ *rtsp:' | grep -q 'listen: ""' \
  && bad "(t2-1) the remux has no RTSP leg — every transcoding source is refused, software included" \
  || ok "(t2-1) the remux has an RTSP leg, so a transcoding source can publish back through it"
t2_listen="$(printf '%s\n' "$t2_cfg" | grep -A 1 '^ *rtsp:' | grep 'listen:' | sed -E 's/.*listen: *"?([^"]*)"?.*/\1/')"
case "$t2_listen" in
  127.0.0.1:*) ok "(t2-2) bound to loopback only ($t2_listen), reachable from inside this pod and nowhere else" ;;
  *) bad "(t2-2) the remux RTSP leg listens on '$t2_listen' — anything but loopback is a second way into every stream" ;;
esac
t2_plane_rtsp="$(printf '%s\n' "$(doc "$t2_on" ConfigMap "$K_RE_MEDIA_PLANE_CONFIG")" | grep 'rtspAddress:' | sed -E 's/.*:([0-9]+) *$/\1/')"
t2_remux_rtsp="${t2_listen##*:}"
[[ -n "$t2_remux_rtsp" ]] && [[ "$t2_remux_rtsp" != "$t2_plane_rtsp" ]] \
  && ok "(t2-3) on a different port from the plane's own ($t2_remux_rtsp vs $t2_plane_rtsp)" \
  || bad "(t2-3) the remux and the plane both bind port '$t2_remux_rtsp' in one namespace — one of them will not start"
printf '%s\n' "$t2_on" | awk '/^kind: Service$/,/^---/' | grep -qE "port: ${t2_remux_rtsp}\b" \
  && bad "(t2-4) a Service publishes the remux RTSP port — that IS the second way in" \
  || ok "(t2-4) and no Service publishes it"
printf '%s\n' "$t2_pod" | grep -qE "containerPort: ${t2_remux_rtsp}\b" \
  && bad "(t2-5) the remux RTSP port is declared as a containerPort, which invites a Service later" \
  || ok "(t2-5) nor is it declared as a container port"

t2_gpu="$(helm template rel "$CHART" "${SETS[@]}" "${PLANE_ON[@]}" \
  --set cameras.mediaPlane.remux.gpu.enabled=true \
  --set cameras.mediaPlane.remux.resources.limits.cpu=1000m \
  --set cameras.mediaPlane.remux.resources.limits.memory=512Mi \
  --set 'cameras.mediaPlane.remux.resources.limits.gpu\.intel\.com/i915=1' 2>&1)"
printf '%s\n' "$(doc "$t2_gpu" ConfigMap "$K_RE_MEDIA_REMUX_CONFIG")" | grep -q 'init_hw_device' \
  && ok "(t2-6) with a card bound, the remux is told which device to encode on" \
  || bad "(t2-6) a card is bound but no ffmpeg entry names it — go2rtc inserts hwupload with no device and ffmpeg refuses"
printf '%s\n' "$t2_cfg" | grep -q 'init_hw_device' \
  && bad "(t2-7) an encoder device is named with no card bound" \
  || ok "(t2-7) and nothing names a device when no card is bound"

printf '%s\n' "$t2_gpu" | grep -A 1 "$K_ENCODER_HARDWARE_KEY" | grep -q 'vaapi' \
  && ok "(t2-8) and the backend is told a card is there, so it can ask for it" \
  || bad "(t2-8) a card is bound but the backend is never told — it would only ever ask for software"
printf '%s\n' "$t2_on" | grep -q "$K_ENCODER_HARDWARE_KEY" \
  && bad "(t2-9) the backend is told of a card with none bound — every re-encode would dial a dark tile" \
  || ok "(t2-9) and never told of one that is not there"
t2_norem="$(helm template rel "$CHART" "${SETS[@]}" "${PLANE_ON[@]}" \
  --set cameras.mediaPlane.remux.enabled=false \
  --set cameras.mediaPlane.remux.gpu.enabled=true \
  --set cameras.mediaPlane.remux.resources.limits.cpu=1000m \
  --set cameras.mediaPlane.remux.resources.limits.memory=512Mi \
  --set 'cameras.mediaPlane.remux.resources.limits.gpu\.intel\.com/i915=1' 2>&1)"
printf '%s\n' "$t2_norem" | grep -q "$K_ENCODER_HARDWARE_KEY" \
  && bad "(t2-10) a card alone renders the variable with no remux deployed — the guards have drifted apart" \
  || ok "(t2-10) and a card without a remux renders nothing at all"
fi

if want obs; then
echo
echo "== (obs) observation replication: the knobs, their defaults, and Redis maxmemory in bytes =="
obsenv() {
  awk -v n="Workloads__ObservationReplication__$2" -v absent="$K_ABSENT" '
    $1 == "-" && $2 == "name:" { hit = ($3 == n); next }
    hit && $1 == "value:" { v = $2; gsub(/"/, "", v); print v; found = 1; exit }
    END { if (!found) print absent }
  ' <<<"$1"
}
obsis() {
  local got; got="$(obsenv "$2" "$3")"
  [[ "$got" = "$4" ]] && ok "$1: $3=$4" || bad "$1: $3 should be $4, got $got"
}
obsrender() { tmpl backend-deployment.yaml "$@"; }

o_def="$(obsrender --set redis.builtin.enabled=false --set redis.external.enabled=true \
  --set redis.external.host=redis.example.com)"
obsis "(obs-1) defaults, the backend decides" "$o_def" Enabled "$K_ABSENT"
obsis "$K_OBS1_DEFAULTS" "$o_def" PerStreamBudgetBytes 8388608
obsis "$K_OBS1_DEFAULTS" "$o_def" TotalBudgetPercentOfMaxmemory 20
obsis "$K_OBS1_DEFAULTS" "$o_def" HandoverGraceMilliseconds 5000
obsis "$K_OBS1_DEFAULTS" "$o_def" PollIntervalMilliseconds 250
obsis "$K_OBS1_DEFAULTS" "$o_def" IdlePollIntervalMilliseconds 5000
obsis "(obs-1) defaults, the backend chooses the reader mode" "$o_def" ReaderMode "$K_ABSENT"
obsis "$K_OBS1_DEFAULTS" "$o_def" CheckpointIntervalSeconds 60
obsis "$K_OBS1_DEFAULTS" "$o_def" DormantAfterHours 24
obsis "(obs-1) defaults, a null total is not rendered" "$o_def" TotalBudgetBytes "$K_ABSENT"
obsis "(obs-1) defaults, external Redis maxmemory unknown" "$o_def" RedisMaxmemoryBytes "$K_ABSENT"
printf '%s\n' "$o_def" | grep -A1 'Workloads__ObservationReplication__' | grep -Eq 'value: ("")?$|value: "?(null|<nil>)"?$' \
  && bad "(obs-1) an unset knob rendered as an empty or null value" \
  || ok "(obs-1) no knob renders as an empty or null value"

o_one="$(obsrender)"
obsis "(obs-10) default one-replica enablement remains absent" "$o_one" Enabled "$K_ABSENT"
envis Coordination__Clustered "$o_one" false \
  && ok "(obs-10) one replica resolves replication off by default" \
  || bad "(obs-10) single replica should disable coordination"
o_single_on="$(obsrender --set workloads.observationReplication.enabled=true)"
obsis "(obs-10) explicit enablement on one replica" "$o_single_on" Enabled true
o_two="$(obsrender --set replicaCount=2)"
envis Coordination__Clustered "$o_two" true \
  && ok "(obs-10) two replicas enable the inherited replication setting" \
  || bad "(obs-10) multi-replica coordination should be enabled"
o_two_off="$(obsrender --set replicaCount=2 --set workloads.observationReplication.enabled=false)"
obsis "(obs-10) explicit off survives scaling" "$o_two_off" Enabled false

envis Workloads__PluginRoll__FleetSize "$o_one" 1 \
  && ok "(roll-1) one replica, a fleet of one" || bad "(roll-1) FleetSize should be 1 by default"
o_three="$(obsrender --set replicaCount=3)"
envis Workloads__PluginRoll__FleetSize "$o_three" 3 \
  && ok "(roll-1) a fixed replicaCount is the fleet" || bad "(roll-1) FleetSize should be 3 at replicaCount=3"
o_roll_override="$(obsrender --set replicaCount=3 --set workloads.pluginRoll.fleetSize=2)"
envis Workloads__PluginRoll__FleetSize "$o_roll_override" 2 \
  && ok "(roll-1) an explicit plugin roll target overrides the chart derivation" \
  || bad "(roll-1) FleetSize should honor workloads.pluginRoll.fleetSize"
o_unclustered_three="$(obsrender --set replicaCount=3 --set coordination.clustered=false)"
envis Workloads__PluginRoll__FleetSize "$o_unclustered_three" 1 \
  && ok "(roll-1) explicitly unclustered hosts use a fleet of one" \
  || bad "(roll-1) unclustered FleetSize should be one"

o_on="$(obsrender --set redis.builtin.enabled=true)"
obsis "(obs-2) feature on, built-in Redis at its 256mb default" "$o_on" RedisMaxmemoryBytes 268435456
o_ss="$(tmpl backend-statefulset.yaml --set redis.builtin.enabled=true \
  --set persistence.plugins.enabled=true --set persistence.plugins.mode=perReplica --set replicaCount=2)"
obsis "(obs-2) the StatefulSet pod spec carries Redis settings" "$o_ss" RedisMaxmemoryBytes 268435456

o_ovr="$(obsrender --set workloads.observationReplication.perStreamBudgetBytes=16777216 \
  --set workloads.observationReplication.totalBudgetBytes=134217728 \
  --set workloads.observationReplication.totalBudgetPercentOfMaxmemory=35 \
  --set workloads.observationReplication.handoverGraceMilliseconds=8000 \
  --set workloads.observationReplication.pollIntervalMilliseconds=500 \
  --set workloads.observationReplication.checkpointIntervalSeconds=120 \
  --set workloads.observationReplication.dormantAfterHours=72 \
  --set workloads.observationReplication.readerMode=Adaptive \
  --set workloads.observationReplication.idlePollIntervalMilliseconds=8000)"
obsis "$K_OBS3_OVERRIDE" "$o_ovr" PerStreamBudgetBytes 16777216
obsis "$K_OBS3_OVERRIDE" "$o_ovr" TotalBudgetBytes 134217728
obsis "$K_OBS3_OVERRIDE" "$o_ovr" TotalBudgetPercentOfMaxmemory 35
obsis "$K_OBS3_OVERRIDE" "$o_ovr" HandoverGraceMilliseconds 8000
obsis "$K_OBS3_OVERRIDE" "$o_ovr" PollIntervalMilliseconds 500
obsis "$K_OBS3_OVERRIDE" "$o_ovr" CheckpointIntervalSeconds 120
obsis "$K_OBS3_OVERRIDE" "$o_ovr" DormantAfterHours 72
obsis "$K_OBS3_OVERRIDE" "$o_ovr" ReaderMode Adaptive
obsis "$K_OBS3_OVERRIDE" "$o_ovr" IdlePollIntervalMilliseconds 8000
o_null="$(obsrender --set workloads.observationReplication.perStreamBudgetBytes=null)"
obsis "(obs-3) a knob set to null is left to the backend default" "$o_null" PerStreamBudgetBytes "$K_ABSENT"

EXT=(--set workloads.observationReplication.enabled=true \
  --set redis.builtin.enabled=false \
  --set redis.external.enabled=true --set redis.external.host=redis.example.com)
o_ext="$(obsrender "${EXT[@]}")"
obsis "(obs-4) external Redis" "$o_ext" Enabled true
obsis "(obs-4) external Redis, maxmemory unknown" "$o_ext" RedisMaxmemoryBytes "$K_ABSENT"
o_ext_mm="$(obsrender "${EXT[@]}" --set workloads.observationReplication.redisMaxmemoryBytes=4294967296)"
obsis "(obs-4) external Redis, maxmemory stated" "$o_ext_mm" RedisMaxmemoryBytes 4294967296
o_bi_mm="$(obsrender --set redis.builtin.enabled=true --set redis.builtin.maxmemory=1gb --set workloads.observationReplication.redisMaxmemoryBytes=1000)"
obsis "(obs-4) a stated maxmemory wins over the built-in one" "$o_bi_mm" RedisMaxmemoryBytes 1000

for pair in 256mb:268435456 256m:256000000 1gb:1073741824 1g:1000000000 2GB:2147483648 \
            512kb:524288 512k:512000 1048576:1048576 100b:100 64Mb:67108864; do
  raw="${pair%%:*}" want_bytes="${pair##*:}"
  o_u="$(obsrender --set redis.builtin.enabled=true --set-string "redis.builtin.maxmemory=$raw")"
  obsis "(obs-5) maxmemory $raw" "$o_u" RedisMaxmemoryBytes "$want_bytes"
done
o_num="$(obsrender --set redis.builtin.enabled=true --set redis.builtin.maxmemory=268435456)"
obsis "(obs-5) maxmemory as a YAML number" "$o_num" RedisMaxmemoryBytes 268435456
printf '%s\n' "$(tmpl redis-builtin.yaml --set redis.builtin.enabled=true --set redis.builtin.maxmemory=1gb)" | grep -q '^ *maxmemory 1gb$' \
  && ok "(obs-5) the built-in Redis is given the same value the backend is told of" \
  || bad "(obs-5) redis.conf no longer carries redis.builtin.maxmemory as given"

refuses "(obs-6) a maxmemory Redis would reject is refused" "$K_REDIS_MAXMEMORY_KEY" \
  "${SETS[@]}" --set redis.builtin.enabled=true --set-string redis.builtin.maxmemory=1.5gb
refuses "(obs-6) an unknown maxmemory unit is refused" "$K_REDIS_MAXMEMORY_KEY" \
  "${SETS[@]}" --set redis.builtin.enabled=true --set-string redis.builtin.maxmemory=12x
refuses "(obs-6) a knob that is not a whole number is refused" "pollIntervalMilliseconds" \
  "${SETS[@]}" --set-string workloads.observationReplication.pollIntervalMilliseconds=fast
refuses "(obs-6) a negative knob is refused" "dormantAfterHours" \
  "${SETS[@]}" --set workloads.observationReplication.dormantAfterHours=-1

printf 'redis:\n  builtin:\n    enabled: true\n    maxmemory: 268435456\n' >"$TMP/obs-maxmemory.yaml"
o_file_conf="$(tmpl redis-builtin.yaml -f "$TMP/obs-maxmemory.yaml")"
printf '%s\n' "$o_file_conf" | grep -q '^ *maxmemory 268435456$' \
  && ok "(obs-7) a numeric maxmemory from a values file reaches redis.conf as a whole number" \
  || bad "(obs-7) redis.conf should carry 'maxmemory 268435456', got: $(printf '%s\n' "$o_file_conf" | grep -E '^ *maxmemory ' | head -1)"
obsis "(obs-7) a numeric maxmemory from a values file" "$(obsrender -f "$TMP/obs-maxmemory.yaml")" RedisMaxmemoryBytes 268435456
printf 'workloads:\n  observationReplication:\n    perStreamBudgetBytes: 16777216\n' >"$TMP/obs-knob.yaml"
obsis "(obs-7) a numeric knob from a values file" "$(obsrender -f "$TMP/obs-knob.yaml")" PerStreamBudgetBytes 16777216

for case in perStreamBudgetBytes:1023 perStreamBudgetBytes:17179869185 totalBudgetBytes:1023 \
            totalBudgetPercentOfMaxmemory:0 totalBudgetPercentOfMaxmemory:101 handoverGraceMilliseconds:0 \
            handoverGraceMilliseconds:300001 pollIntervalMilliseconds:0 pollIntervalMilliseconds:49 \
            pollIntervalMilliseconds:10001 checkpointIntervalSeconds:4 checkpointIntervalSeconds:3601 \
            dormantAfterHours:0 dormantAfterHours:8761 redisMaxmemoryBytes:1099511627777 \
            idlePollIntervalMilliseconds:249 idlePollIntervalMilliseconds:30001; do
  knob="${case%%:*}" value="${case##*:}"
  refuses "(obs-8) $knob=$value is outside the backend's range and is refused" "$knob" \
    "${SETS[@]}" --set "workloads.observationReplication.$knob=$value"
done
for case in perStreamBudgetBytes:1024 totalBudgetPercentOfMaxmemory:100 handoverGraceMilliseconds:300000 \
            pollIntervalMilliseconds:50 pollIntervalMilliseconds:10000 checkpointIntervalSeconds:5 \
            dormantAfterHours:8760 redisMaxmemoryBytes:0 redisMaxmemoryBytes:1099511627776 \
            idlePollIntervalMilliseconds:250 idlePollIntervalMilliseconds:30000; do
  knob="${case%%:*}" value="${case##*:}" key="${knob^}"
  obsis "(obs-8) $knob at the edge of its range renders" \
    "$(obsrender --set "workloads.observationReplication.$knob=$value")" "$key" "$value"
done
refuses "(obs-8) a built-in maxmemory above what the backend accepts is refused" "$K_REDIS_MAXMEMORY_KEY" \
  "${SETS[@]}" --set redis.builtin.enabled=true --set-string redis.builtin.maxmemory=1025gb

for v in 99999999999999999999 18446744073709551616; do
  refuses "(obs-9) a redisMaxmemoryBytes of $v, too large for 64 bits, is refused" "redisMaxmemoryBytes" \
    "${SETS[@]}" --set-string "workloads.observationReplication.redisMaxmemoryBytes=$v"
  refuses "(obs-9) a built-in maxmemory of $v, too large for 64 bits, is refused" "$K_REDIS_MAXMEMORY_KEY" \
    "${SETS[@]}" --set redis.builtin.enabled=true --set-string "redis.builtin.maxmemory=$v"
done
refuses "(obs-9) a built-in maxmemory whose bytes overflow 64 bits is refused" "$K_REDIS_MAXMEMORY_KEY" \
  "${SETS[@]}" --set redis.builtin.enabled=true --set-string redis.builtin.maxmemory=9000000000gb

refuses "(obs-11) an unknown reader mode is refused" "readerMode" \
  "${SETS[@]}" --set workloads.observationReplication.readerMode=Sometimes
for mode in Polling Interrupt Adaptive; do
  obsis "(obs-11) reader mode $mode renders" "$(obsrender --set "workloads.observationReplication.readerMode=$mode")" \
    ReaderMode "$mode"
done

refuses "(obs-12) idle below poll under Interrupt is refused" "must not be less than" \
  "${SETS[@]}" --set workloads.observationReplication.readerMode=Interrupt \
    --set workloads.observationReplication.pollIntervalMilliseconds=6000 \
    --set workloads.observationReplication.idlePollIntervalMilliseconds=5000
refuses "(obs-12) idle below poll under Adaptive is refused" "must not be less than" \
  "${SETS[@]}" --set workloads.observationReplication.readerMode=Adaptive \
    --set workloads.observationReplication.pollIntervalMilliseconds=6000 \
    --set workloads.observationReplication.idlePollIntervalMilliseconds=5000
o_pollhigh_unset="$(obsrender --set workloads.observationReplication.pollIntervalMilliseconds=6000 \
  --set workloads.observationReplication.idlePollIntervalMilliseconds=5000)"
obsis "(obs-12) unset mode with idle below poll renders" "$o_pollhigh_unset" PollIntervalMilliseconds 6000
if printf '%s\n' "$o_pollhigh_unset" | rg -q 'Workloads__ObservationReplication__ReaderMode'; then
  fail "(obs-12) unset mode with idle below poll stays unset for backend Polling resolution"
fi
o_pollhigh_polling_explicit="$(obsrender --set workloads.observationReplication.readerMode=Polling \
  --set workloads.observationReplication.pollIntervalMilliseconds=6000 \
  --set workloads.observationReplication.idlePollIntervalMilliseconds=5000)"
obsis "(obs-12) idle below poll under an explicit Polling still renders" \
  "$o_pollhigh_polling_explicit" ReaderMode Polling
refuses "(obs-12) explicit Adaptive with unset idle interval compares backend's 5000 default" \
  "must not be less than" \
  "${SETS[@]}" --set workloads.observationReplication.readerMode=Adaptive \
    --set workloads.observationReplication.pollIntervalMilliseconds=6000 \
    --set workloads.observationReplication.idlePollIntervalMilliseconds=null
o_equal="$(obsrender --set workloads.observationReplication.readerMode=Interrupt \
  --set workloads.observationReplication.pollIntervalMilliseconds=1000 \
  --set workloads.observationReplication.idlePollIntervalMilliseconds=1000)"
obsis "(obs-12) an equal idle and poll interval is accepted" "$o_equal" IdlePollIntervalMilliseconds 1000
o_padded_idle="$(obsrender --set workloads.observationReplication.readerMode=Interrupt \
  --set workloads.observationReplication.pollIntervalMilliseconds=6000 \
  --set-string workloads.observationReplication.idlePollIntervalMilliseconds=" 8000")"
obsis "(obs-12) a padded idle interval is parsed the same way it renders, and accepted" \
  "$o_padded_idle" IdlePollIntervalMilliseconds 8000
refuses "(obs-12) a padded poll interval is parsed the same way it renders, and still refused" \
  "must not be less than" \
  "${SETS[@]}" --set workloads.observationReplication.readerMode=Interrupt \
    --set-string workloads.observationReplication.pollIntervalMilliseconds=" 6000" \
    --set workloads.observationReplication.idlePollIntervalMilliseconds=5000
fi

if want sd; then
echo "== (sd) the two deadlines a stopping replica saves inside, and the switch they exist for =="

sd_set=(--set backend.shutdown.timeoutSeconds=200 --set backend.shutdown.gracePeriodSeconds=210 --set backend.shutdown.preStopSleepSeconds=0)
sd_deploy="$(doc "$(helm template rel "$CHART" "${SETS[@]}" "${sd_set[@]}" 2>&1)" Deployment -backend$)"
printf '%s\n' "$sd_deploy" | grep -q '^ *terminationGracePeriodSeconds: 210$' \
  && ok "(sd-1) the Deployment carries the kill deadline" \
  || bad "(sd-1) the Deployment has no terminationGracePeriodSeconds: 210"
printf '%s\n' "$sd_deploy" | grep -A1 'name: Hosting__ShutdownTimeoutSeconds' | grep -q 'value: "200"' \
  && ok "(sd-1) the Deployment carries the host's own window" \
  || bad "(sd-1) the Deployment has no Hosting__ShutdownTimeoutSeconds: 200"

sd_sts="$(tmpl backend-statefulset.yaml --set persistence.plugins.enabled=true --set persistence.plugins.mode=perReplica "${sd_set[@]}")"
printf '%s\n' "$sd_sts" | grep -q '^ *terminationGracePeriodSeconds: 210$' \
  && ok "(sd-2) the StatefulSet carries the kill deadline too" \
  || bad "(sd-2) the StatefulSet has no terminationGracePeriodSeconds: 210"
printf '%s\n' "$sd_sts" | grep -A1 'name: Hosting__ShutdownTimeoutSeconds' | grep -q 'value: "200"' \
  && ok "(sd-2) the StatefulSet carries the host's own window too" \
  || bad "(sd-2) the StatefulSet has no Hosting__ShutdownTimeoutSeconds: 200"

refuses "(sd-3) a kill deadline the host's window would run past is refused, by both numbers" \
  'must exceed backend.shutdown.timeoutSeconds' \
  "${SETS[@]}" --set backend.shutdown.gracePeriodSeconds=35
refuses "(sd-3) exactly ten seconds of room is the floor, and nine is refused" \
  'must exceed backend.shutdown.timeoutSeconds' \
  "${SETS[@]}" --set backend.shutdown.timeoutSeconds=200 --set backend.shutdown.gracePeriodSeconds=209 \
    --set backend.shutdown.preStopSleepSeconds=0
helm template rel "$CHART" "${SETS[@]}" "${sd_set[@]}" >/dev/null 2>&1 \
  && ok "(sd-3) exactly ten seconds of room renders" \
  || bad "(sd-3) a ten-second gap should render and did not"

sd_sleep_deploy="$(doc "$(helm template rel "$CHART" "${SETS[@]}" 2>&1)" Deployment -backend$)"
printf '%s\n' "$sd_sleep_deploy" | grep -A2 '^ *preStop:' | grep -q 'seconds: 5$' \
  && ok "(sd-5) the backend sleeps in preStop by default" \
  || bad "(sd-5) the backend Deployment has no preStop sleep of 5 s"
sd_sleep_sts="$(tmpl backend-statefulset.yaml --set persistence.plugins.enabled=true --set persistence.plugins.mode=perReplica)"
printf '%s\n' "$sd_sleep_sts" | grep -A2 '^ *preStop:' | grep -q 'seconds: 5$' \
  && ok "(sd-5) the StatefulSet sleeps in preStop too" \
  || bad "(sd-5) the backend StatefulSet has no preStop sleep of 5 s"
printf '%s\n' "$sd_deploy" | grep -q 'preStop:' \
  && bad "(sd-5) a zero sleep still rendered a preStop" \
  || ok "(sd-5) a zero sleep renders no preStop"
refuses "(sd-5) the sleep comes out of the kill deadline, so nine seconds of room after it is refused" \
  'must exceed backend.shutdown.timeoutSeconds' \
  "${SETS[@]}" --set backend.shutdown.timeoutSeconds=200 --set backend.shutdown.gracePeriodSeconds=214 \
    --set backend.shutdown.preStopSleepSeconds=5
helm template rel "$CHART" "${SETS[@]}" --set backend.shutdown.timeoutSeconds=200 \
  --set backend.shutdown.gracePeriodSeconds=215 --set backend.shutdown.preStopSleepSeconds=5 >/dev/null 2>&1 \
  && ok "(sd-5) ten seconds of room after the sleep renders" \
  || bad "(sd-5) ten seconds of room after the sleep should render and did not"
refuses "(sd-5) a sleep past the chart's ceiling is refused" \
  "preStopSleepSeconds must be at most 60, the most the chart accepts" \
  "${SETS[@]}" --set backend.shutdown.preStopSleepSeconds=61

refuses "(sd-4) a stop window past what the backend accepts is refused" "timeoutSeconds must be at most 600" \
  "${SETS[@]}" --set backend.shutdown.timeoutSeconds=601 --set backend.shutdown.gracePeriodSeconds=700
refuses "(sd-4) a stop window below what the backend accepts is refused" "timeoutSeconds must be at least 5" \
  "${SETS[@]}" --set backend.shutdown.timeoutSeconds=4
refuses "(sd-4) a stop window that is not a number is refused, not read as zero" \
  "timeoutSeconds must be a non-negative whole number" \
  "${SETS[@]}" --set-string backend.shutdown.timeoutSeconds=thirty

refuses "(sd-4) a kill deadline past the chart's own ceiling is refused" \
  "gracePeriodSeconds must be at most 3600, the most the chart accepts" \
  "${SETS[@]}" --set backend.shutdown.gracePeriodSeconds=3601
refuses "(sd-4) a kill deadline that is not a number is refused" \
  "gracePeriodSeconds must be a non-negative whole number" \
  "${SETS[@]}" --set-string backend.shutdown.gracePeriodSeconds=soon
refuses "(sd-4) a kill deadline below the chart's own floor is refused as a floor, not as a gap" \
  "gracePeriodSeconds must be at least 15, the least the chart accepts" \
  "${SETS[@]}" --set backend.shutdown.gracePeriodSeconds=14

if sd_default="$(helm template rel "$CHART" "${SETS[@]}" 2>&1)"; then
  printf '%s\n' "$sd_default" \
    | grep -A1 'name: Workflow__Engine__DurableSleepParkWhenAtLeastSeconds' \
    | grep -q 'value: "30"' \
    && ok "(sd-5) the default park threshold reaches the backend" \
    || bad "(sd-5) the default park threshold did not reach the backend"
else
  bad "(sd-5) the default render failed, so the absence of a park threshold proves nothing"
fi
helm template rel "$CHART" "${SETS[@]}" --set automations.durableSleep.parkWhenAtLeastSeconds=300 2>&1 \
  | grep -A1 'name: Workflow__Engine__DurableSleepParkWhenAtLeastSeconds' | grep -q 'value: "300"' \
  && ok "(sd-5) a park threshold an operator set reaches the backend" \
  || bad "(sd-5) a park threshold of 300 did not reach the backend"
helm template rel "$CHART" "${SETS[@]}" --set automations.durableSleep.parkWhenAtLeastSeconds=null 2>&1 \
  | grep -A1 'name: Workflow__Engine__DurableSleepParkWhenAtLeastSeconds' | grep -q 'value: ""' \
  && ok "(sd-5) null disables parking by rendering an empty backend value" \
  || bad "(sd-5) null did not render an empty backend value"
refuses "(sd-5) a park threshold below the engine's range is refused" \
  "parkWhenAtLeastSeconds must be at least 1" \
  "${SETS[@]}" --set automations.durableSleep.parkWhenAtLeastSeconds=0
refuses "(sd-5) a park threshold above the engine's range is refused" \
  "parkWhenAtLeastSeconds must be at most 86400" \
  "${SETS[@]}" --set automations.durableSleep.parkWhenAtLeastSeconds=86401
fi

if want gw; then
echo "== (gw) the gateway Service name the workloads library derives from is the one the chart renders =="
gwenv() {
  awk '
    $1 == "-" && $2 == "name:" { hit = ($3 == "Workloads__GatewayEndpoint__BackendServiceName"); next }
    hit && $1 == "value:" { v = $2; gsub(/"/, "", v); print v; hit = 0 }
  ' <<<"$1"
}
svcselects() {
  awk '
    function ind(s) { match(s, /^ */); return RLENGTH }
    $1 == "selector:" { si = ind($0); s = 1; next }
    s && ind($0) <= si { exit }
    s && $1 == "app.kubernetes.io/component:" { print $2 }
  ' <<<"$1"
}
gwcase() {
  local label="$1" kind="$2"; shift 2
  local out wl vals svc
  if ! out="$(helm template rel "$CHART" "${SETS[@]}" "$@" 2>&1)"; then
    bad "$label: the render failed, so it proves nothing"; return
  fi
  wl="$(doc "$out" "$kind" "$K_RE_BACKEND")"
  vals="$(gwenv "$wl")"
  if [[ -z "$wl" ]]; then bad "$label: no backend $kind rendered"; return; fi
  if [[ "$(printf '%s\n' "$vals" | grep -c .)" -ne 1 ]]; then
    bad "$label: the backend $kind should carry the Service name exactly once, got [$vals]"; return
  fi
  svc="$(doc "$out" Service "^${vals}\$")"
  if [[ -z "$svc" ]]; then
    bad "$label: the env names '$vals', and no Service of that name is rendered"
  elif [[ "$(svcselects "$svc")" != "backend" ]]; then
    bad "$label: Service '$vals' exists but does not select the backend pods"
  else
    ok "$label: adapter pods are pointed at Service '$vals', which selects the backend"
  fi
}
gwcase "(gw-1) default release name" Deployment
gwcase "(gw-2) fullnameOverride, a release not named reeve" Deployment --set fullnameOverride=custom
gwcase "(gw-3) nameOverride" Deployment --set nameOverride=home
gwcase "(gw-4) perReplica StatefulSet" StatefulSet --set fullnameOverride=custom \
  --set persistence.plugins.enabled=true --set persistence.plugins.mode=perReplica --set replicaCount=2
ca_inline="$(doc "$(helm template rel "$CHART" "${SETS[@]}" --set-string 'tls.trustedCaCertificates=-----BEGIN CERTIFICATE-----\\nYWJj\\n-----END CERTIFICATE-----' 2>&1)" Deployment "$K_RE_BACKEND")"
grep -A1 'name: Tls__TrustedCaCertificates' <<<"$ca_inline" | grep -Fq 'value: "-----BEGIN CERTIFICATE-----\\nYWJj\\n-----END CERTIFICATE-----"' \
  && ok "(gw-6) inline trusted CA is quoted and remains a single-line escaped PEM" \
  || bad "(gw-6) inline trusted CA was not emitted as a quoted single-line value"
ca_configmap="$(doc "$(helm template rel "$CHART" "${SETS[@]}" --set tls.trustedCaCertificatesFrom.configMap=trusted-roots --set tls.trustedCaCertificatesFrom.key=bundle 2>&1)" Deployment "$K_RE_BACKEND")"
grep -A4 'name: Tls__TrustedCaCertificates' <<<"$ca_configmap" | grep -q 'name: "trusted-roots"' \
  && grep -A4 'name: Tls__TrustedCaCertificates' <<<"$ca_configmap" | grep -q 'key: "bundle"' \
  && ok "(gw-7) ConfigMap trusted CA uses valueFrom" \
  || bad "(gw-7) ConfigMap trusted CA valueFrom was not rendered"
ca_both="$(helm template rel "$CHART" "${SETS[@]}" --set-string 'tls.trustedCaCertificates=x' --set tls.trustedCaCertificatesFrom.configMap=trusted-roots --set tls.trustedCaCertificatesFrom.key=bundle 2>&1 || true)"
grep -Fq 'set either tls.trustedCaCertificates or tls.trustedCaCertificatesFrom, not both' <<<"$ca_both" \
  && ok "(gw-9) the inline and ConfigMap trusted CA forms are mutually exclusive" \
  || bad "(gw-9) setting both trusted CA forms should fail the render"
gw_extra="$(doc "$(helm template rel "$CHART" "${SETS[@]}" --set 'backend.extraEnv[0].name=Workloads__GatewayEndpoint__BackendServiceName' \
  --set 'backend.extraEnv[0].value=proxy' 2>&1)" Deployment "$K_RE_BACKEND")"
[[ "$(gwenv "$gw_extra" | tail -n1)" = "proxy" ]] \
  && ok "(gw-5) backend.extraEnv still overrides the derived Service name" \
  || bad "(gw-5) backend.extraEnv should win over the chart's Service name, got [$(gwenv "$gw_extra" | tr '\n' ' ')]"
fi

if want fh; then
echo
echo "== (fh) forwarded headers: trusted by default behind the ingress, and the operator's networks override it =="
fhenv() {
  awk -v n="ForwardedHeaders__$2" -v absent="$K_ABSENT" '
    $1 == "-" && $2 == "name:" { hit = ($3 == n); next }
    hit && $1 == "value:" { v = $2; gsub(/"/, "", v); last = v; found = 1; hit = 0 }
    END { print (found ? last : absent) }
  ' <<<"$1"
}
fhis() {
  local got; got="$(fhenv "$2" "$3")"
  [[ "$got" = "$4" ]] && ok "$1: $3=$4" || bad "$1: $3 should be $4, got $got"
}
fh_def="$(tmpl backend-deployment.yaml)"
fhis "(fh-1) default: honoured" "$fh_def" Enabled true
fhis "(fh-1) default: the backend's own trust list, loopback plus the private ranges" "$fh_def" TrustedNetworks "$K_ABSENT"
fhis "(fh-1) default: the ingress is the one hop" "$fh_def" ForwardLimit 1
fh_set="$(tmpl backend-deployment.yaml --set 'forwardedHeaders.trustedNetworks={10.42.0.0/16,192.0.2.4}')"
fhis "(fh-2) a list is handed over whole" "$fh_set" TrustedNetworks "10.42.0.0/16,192.0.2.4"
fh_str="$(tmpl backend-deployment.yaml --set 'forwardedHeaders.trustedNetworks=10.42.0.0/16')"
fhis "(fh-3) a single string is handed over as written" "$fh_str" TrustedNetworks "10.42.0.0/16"
fh_off="$(tmpl backend-deployment.yaml --set forwardedHeaders.enabled=false --set 'forwardedHeaders.trustedNetworks={10.42.0.0/16}')"
fhis "(fh-4) turned off, it says so" "$fh_off" Enabled false
fhis "(fh-4) turned off, no trust list renders" "$fh_off" TrustedNetworks "$K_ABSENT"
fh_two="$(tmpl backend-deployment.yaml --set forwardedHeaders.forwardLimit=2)"
fhis "(fh-5) a further proxy in front adds a hop" "$fh_two" ForwardLimit 2
refuses "(fh-6) a hop count of 0 is refused, not rendered" "forwardedHeaders.forwardLimit" "${SETS[@]}" --set forwardedHeaders.forwardLimit=0
fh_extra="$(tmpl backend-deployment.yaml --set 'backend.extraEnv[0].name=ForwardedHeaders__Enabled' --set-string 'backend.extraEnv[0].value=false')"
fhis "(fh-7) backend.extraEnv still has the last word" "$fh_extra" Enabled false
fhis "(fh-8) default: the client address is read from X-Forwarded-For" "$fh_def" ForwardedForHeaderName X-Forwarded-For
fh_cdn="$(tmpl backend-deployment.yaml --set forwardedHeaders.forwardedForHeader=CF-Connecting-IP)"
fhis "(fh-8) a CDN's header is handed over" "$fh_cdn" ForwardedForHeaderName CF-Connecting-IP
fhis "(fh-8) turned off, no header name renders" "$fh_off" ForwardedForHeaderName "$K_ABSENT"
refuses "(fh-9) an empty header name is refused" "forwardedHeaders.forwardedForHeader" "${SETS[@]}" --set forwardedHeaders.forwardedForHeader=
refuses "(fh-9) a header name with a colon is refused" "forwardedHeaders.forwardedForHeader" "${SETS[@]}" --set 'forwardedHeaders.forwardedForHeader=X-Real-IP: 1'
refuses "(fh-9) X-Original-For is refused: the middleware strips it before it could be read" "X-Original-For" "${SETS[@]}" --set forwardedHeaders.forwardedForHeader=X-Original-For
refuses "(fh-9) X-Original-For is refused case-insensitively" "x-original-for" "${SETS[@]}" --set forwardedHeaders.forwardedForHeader=x-original-for
fi

echo "== (na) media-plane camera NIC: requested on the plane's pod, and on no other =="
na_on="$(helm template rel "$CHART" "${SETS[@]}" "${PLANE_ON[@]}" \
  --set cameras.mediaPlane.networkAttachment=cameras-lan 2>&1)"
na_plane="$(doc "$na_on" Deployment "$K_RE_MEDIA_PLANE")"
printf '%s\n' "$na_plane" | grep -q 'k8s.v1.cni.cncf.io/networks: "cameras-lan"' \
  && ok "(na-1) the attachment is requested on the media-plane pod" \
  || bad "(na-1) the attachment annotation never rendered — the plane would dial cameras through the router"
na_all="$(printf '%s\n' "$na_on" | grep -c 'k8s.v1.cni.cncf.io/networks:')"
[[ "$na_all" = "1" ]] \
  && ok "(na-2) no other pod in the release gets the camera NIC" \
  || bad "(na-2) the attachment reached $na_all pods, expected the plane alone"
helm template rel "$CHART" "${SETS[@]}" "${PLANE_ON[@]}" -s templates/mediamtx.yaml 2>&1 \
  | grep -q 'k8s.v1.cni.cncf.io/networks' \
  && bad "(na-3) an unset attachment still rendered an annotation" \
  || ok "(na-3) left empty, the plane asks Multus for nothing"

echo "== (rt) media-plane readTimeout: one value moves every timer on the plane's pull =="
for rt in 10 14 16; do
  rt_cfg="$(tmpl mediamtx.yaml "${PLANE_ON[@]}" --set cameras.mediaPlane.readTimeout=${rt}s)"
  if grep -q "readTimeout: \"${rt}s\"" <<<"$rt_cfg" && grep -q "webrtcHandshakeTimeout: \"${rt}s\"" <<<"$rt_cfg" \
    && grep -q "sourceOnDemandStartTimeout: \"${rt}s\"" <<<"$rt_cfg"; then
    ok "(rt) ${rt}s reaches readTimeout, webrtcHandshakeTimeout and the on-demand start timeout"
  else
    bad "(rt) ${rt}s did not reach all three server timers"
  fi
done
for rt in 9s 17s 014s 14; do
  refuses "(rt) readTimeout=$rt is refused" "readTimeout" "${SETS[@]}" "${PLANE_ON[@]}" --set cameras.mediaPlane.readTimeout=$rt
done

echo "== (etp) media-plane externalTrafficPolicy: absent unless asked, and only on the media Service =="
etp_default="$(tmpl mediamtx.yaml "${PLANE_ON[@]}")"
if [[ -z "$(doc "$etp_default" Service 'media-plane$')" ]]; then
  bad "(etp) the default render has no media Service, so its missing policy proves nothing"
elif doc "$etp_default" Service 'media-plane$' | grep -q '^  externalTrafficPolicy:'; then
  bad "(etp) the media Service carries a policy nobody asked for"
else
  ok "(etp) the media Service leaves the policy to the cluster by default"
fi
etp_local="$(tmpl mediamtx.yaml "${PLANE_ON[@]}" --set cameras.mediaPlane.externalTrafficPolicy=Local)"
doc "$etp_local" Service 'media-plane$' | grep -q '^  externalTrafficPolicy: Local$' \
  && ok "(etp) Local reaches the media Service" \
  || bad "(etp) externalTrafficPolicy=Local did not reach the media Service"
doc "$etp_local" Service 'media-plane-control$' | grep -q '^  externalTrafficPolicy:' \
  && bad "(etp) the ClusterIP control Service took an external policy" \
  || ok "(etp) the control Service stays without one"
refuses "(etp) a policy the API server does not know is refused at render" "must be Cluster or Local" \
  "${PLANE_ON[@]}" --set cameras.mediaPlane.externalTrafficPolicy=local
refuses "(etp) a policy on a ClusterIP media Service is refused at render" "only on LoadBalancer and NodePort" \
  "${PLANE_ON[@]}" --set cameras.mediaPlane.externalTrafficPolicy=Local --set cameras.mediaPlane.serviceType=ClusterIP
doc "$(tmpl mediamtx.yaml "${PLANE_ON[@]}" --set cameras.mediaPlane.externalTrafficPolicy=Local --set cameras.mediaPlane.serviceType=NodePort)" \
  Service 'media-plane$' | grep -q '^  externalTrafficPolicy: Local$' \
  && ok "(etp) NodePort takes the policy too" \
  || bad "(etp) externalTrafficPolicy=Local did not reach a NodePort media Service"

if want fe; then
echo "== (fe) frontend replicas and independent scheduling affinity =="
fe_default="$(doc "$(helm template rel "$CHART" "${SETS[@]}" 2>&1)" Deployment "$K_RE_FRONTEND")"
printf '%s\n' "$fe_default" | grep -q '^  replicas: 1$' \
  && ok "(fe-1) frontend defaults to replicaCount" || bad "(fe-1) frontend default replica count differs"
printf '%s\n' "$fe_default" | grep -q 'topologyKey: kubernetes.io/hostname' \
  && printf '%s\n' "$fe_default" | grep -q 'app.kubernetes.io/component: frontend' \
  && ok "(fe-2) default anti-affinity targets frontend pods by hostname" \
  || bad "(fe-2) default frontend anti-affinity is missing or targets the wrong pods"
fe_two="$(helm template rel "$CHART" "${SETS[@]}" --set replicaCount=2 2>&1)"
doc "$fe_two" Deployment "$K_RE_BACKEND" | grep -q '^  replicas: 2$' \
  && ok "(fe-3) backend Deployment follows replicaCount" || bad "(fe-3) backend Deployment does not follow replicaCount"
doc "$fe_two" Deployment "$K_RE_FRONTEND" | grep -q '^  replicas: 2$' \
  && ok "(fe-3) frontend defaults to replicaCount=2" || bad "(fe-3) frontend did not follow replicaCount=2"
fe_three="$(helm template rel "$CHART" "${SETS[@]}" --set replicaCount=2 --set frontend.replicaCount=3 2>&1)"
doc "$fe_three" Deployment "$K_RE_FRONTEND" | grep -q '^  replicas: 3$' \
  && ok "(fe-4) frontend replica override is independent" || bad "(fe-4) frontend replica override was ignored"
doc "$fe_three" Deployment "$K_RE_BACKEND" | grep -q '^  replicas: 2$' \
  && ok "(fe-4) backend replica count ignores frontend override" || bad "(fe-4) frontend override changed backend replicas"
doc "$(helm template rel "$CHART" "${SETS[@]}" --set frontend.replicaCount=0 2>&1)" Deployment "$K_RE_FRONTEND" \
  | grep -q '^  replicas: 0$' \
  && ok "(fe-4) explicit zero frontend replicas is preserved" || bad "(fe-4) explicit zero frontend replicas was ignored"
fe_none="$(doc "$(helm template rel "$CHART" "${SETS[@]}" --set-json 'frontend.affinity={}' 2>&1)" Deployment "$K_RE_FRONTEND")"
printf '%s\n' "$fe_none" | grep -q '^      affinity:' \
  && bad "(fe-5) empty frontend affinity still rendered affinity" \
  || ok "(fe-5) empty frontend affinity disables affinity"
fe_custom="$(doc "$(helm template rel "$CHART" "${SETS[@]}" --set frontend.affinity.nodeAffinity.requiredDuringSchedulingIgnoredDuringExecution.nodeSelectorTerms[0].matchExpressions[0].key=disktype --set frontend.affinity.nodeAffinity.requiredDuringSchedulingIgnoredDuringExecution.nodeSelectorTerms[0].matchExpressions[0].operator=In --set frontend.affinity.nodeAffinity.requiredDuringSchedulingIgnoredDuringExecution.nodeSelectorTerms[0].matchExpressions[0].values[0]=ssd 2>&1)" Deployment "$K_RE_FRONTEND")"
printf '%s\n' "$fe_custom" | grep -q 'key: disktype' \
  && ok "(fe-6) custom frontend affinity replaces the default" \
  || bad "(fe-6) custom frontend affinity did not render"
fe_upstream() { printf '%s\n' "$1" | grep -A1 'name: REEVE_BACKEND_UPSTREAM$' | tail -1 | sed 's/^ *value: //'; }
[[ "$(fe_upstream "$fe_default")" = '"rel-reeve-backend.default.svc.cluster.local:80"' ]] \
  && ok "(fe-7) frontend proxies to the backend Service's fully qualified name and port" \
  || bad "(fe-7) frontend REEVE_BACKEND_UPSTREAM is $(fe_upstream "$fe_default")"
fe_domain="$(doc "$(helm template rel "$CHART" "${SETS[@]}" --namespace home --set clusterDomain=corp.internal --set service.backend.port=8080 2>&1)" Deployment "$K_RE_FRONTEND")"
[[ "$(fe_upstream "$fe_domain")" = '"rel-reeve-backend.home.svc.corp.internal:8080"' ]] \
  && ok "(fe-7) the upstream follows the namespace, clusterDomain and the backend Service port" \
  || bad "(fe-7) frontend REEVE_BACKEND_UPSTREAM is $(fe_upstream "$fe_domain")"
printf '%s\n' "$fe_default" | grep -q 'mountPath: /var/cache/nginx$' \
  && ok "(fe-7) /var/cache/nginx, where the image renders its config, is a writable mount" \
  || bad "(fe-7) /var/cache/nginx is not mounted; the entrypoint cannot render the config"
printf '%s\n' "$fe_default" | grep -q 'mountPath: /etc/nginx/conf.d' \
  && bad "(fe-7) a conf.d mount shadows the image's config" || ok "(fe-7) conf.d is left to the image"
fi

if want stun; then
echo "== (stun) STUN for the media plane: the plane's list, the browser's list, the gather timeout =="
stun_render() { helm template rel "$CHART" "${SETS[@]}" "${PLANE_ON[@]}" "$@" 2>&1; }
stun_cfg() { doc "$1" ConfigMap "$K_RE_MEDIA_PLANE_CONFIG"; }
stun_env() { doc "$1" Deployment "$K_RE_BACKEND" | grep -A1 "name: Cameras__MediaPlane__ViewerStunUrls__$2\$" | tail -1 | sed 's/^ *value: //'; }

stun_off="$(stun_render)"
if [[ -z "$(stun_cfg "$stun_off")" ]] || [[ -z "$(doc "$stun_off" Deployment "$K_RE_BACKEND")" ]]; then
  bad "(stun-1) the render with nothing configured produced no plane config or backend Deployment"
elif stun_cfg "$stun_off" | grep -qE 'webrtcICEServers2|webrtcSTUNGatherTimeout' \
    || printf '%s\n' "$stun_off" | grep -q 'ViewerStunUrls'; then
  bad "(stun-1) STUN keys render with nothing configured"
else
  ok "(stun-1) with stunUrls unset the plane and the backend are untouched"
fi

stun_on="$(stun_render --set 'cameras.mediaPlane.stunUrls={stun:192.0.2.1:3478,stun:198.51.100.2:3478}')"
stun_c="$(stun_cfg "$stun_on")"
if printf '%s\n' "$stun_c" | grep -q -- '- url: "stun:192.0.2.1:3478"' \
    && printf '%s\n' "$stun_c" | grep -q -- '- url: "stun:198.51.100.2:3478"' \
    && printf '%s\n' "$stun_c" | grep -q 'webrtcSTUNGatherTimeout: "2s"'; then
  ok "(stun-2) stunUrls renders webrtcICEServers2 and a 2s gather timeout"
else
  bad "(stun-2) stunUrls did not render both entries and the 2s timeout"
fi
stun_backend="$(doc "$stun_on" Deployment "$K_RE_BACKEND")"
if [[ -z "$stun_backend" ]]; then
  bad "(stun-3) the render with stunUrls alone produced no backend Deployment"
elif ! printf '%s\n' "$stun_backend" | grep -q 'ViewerStunUrls'; then
  ok "(stun-3) stunUrls alone renders no Cameras__MediaPlane__ViewerStunUrls"
else
  bad "(stun-3) stunUrls alone leaked into the backend's ViewerStunUrls"
fi
stun_t="$(stun_cfg "$(stun_render --set "$K_STUN_URLS_SET" --set cameras.mediaPlane.stunGatherTimeout=4s)")"
printf '%s\n' "$stun_t" | grep -q 'webrtcSTUNGatherTimeout: "4s"' \
  && ok "(stun-4) the gather timeout is configurable" || bad "(stun-4) stunGatherTimeout was ignored"

stun_ov="$(stun_render --set "$K_STUN_URLS_SET" --set 'cameras.mediaPlane.viewerStunUrls={stun:stun.example.org:3478,stun:[2001:db8::1]:3478}')"
if [[ "$(stun_env "$stun_ov" 0)" = '"stun:stun.example.org:3478"' ]] && [[ "$(stun_env "$stun_ov" 1)" = '"stun:[2001:db8::1]:3478"' ]] \
    && [[ -z "$(stun_env "$stun_ov" 2)" ]] \
    && stun_cfg "$stun_ov" | grep -q -- '- url: "stun:192.0.2.1:3478"' \
    && ! stun_cfg "$stun_ov" | grep -q 'stun.example.org'; then
  ok "(stun-5) viewerStunUrls fills the backend's list and leaves MediaMTX's alone"
else
  bad "(stun-5) viewerStunUrls did not fill only the browser's list"
fi
stun_vo="$(stun_render --set 'cameras.mediaPlane.viewerStunUrls={stun:stun.example.org:3478}')"
if [[ "$(stun_env "$stun_vo" 0)" = '"stun:stun.example.org:3478"' ]] && ! stun_cfg "$stun_vo" | grep -qE 'webrtcICEServers2|webrtcSTUNGatherTimeout'; then
  ok "(stun-6) viewerStunUrls alone fills the backend and adds nothing to MediaMTX"
else
  bad "(stun-6) viewerStunUrls alone changed MediaMTX or did not reach the backend"
fi

stun_both="$(stun_cfg "$(stun_render --set "$K_STUN_URLS_SET" --set cameras.mediaPlane.publicHost=cameras.example.org --set cameras.mediaPlane.lanHost=192.0.2.10)")"
if printf '%s\n' "$stun_both" | grep -q 'webrtcAdditionalHosts: \["192.0.2.10", "cameras.example.org"\]' \
    && printf '%s\n' "$stun_both" | grep -q -- '- url: "stun:192.0.2.1:3478"'; then
  ok "(stun-7) stunUrls with publicHost renders both and refuses neither"
else
  bad "(stun-7) stunUrls together with publicHost did not render both"
fi

refuses "(stun-8) a turn: entry in stunUrls is refused" "$K_STUN_URL_ERROR" "${SETS[@]}" "${PLANE_ON[@]}" --set 'cameras.mediaPlane.stunUrls={stun:192.0.2.1:3478,turn:192.0.2.9:3478}'
refuses "(stun-8) a stuns: entry in stunUrls is refused" "$K_STUN_URL_ERROR" "${SETS[@]}" "${PLANE_ON[@]}" --set 'cameras.mediaPlane.stunUrls={stuns:192.0.2.1:5349}'
refuses "(stun-8) a stuns: entry in viewerStunUrls is refused too" "$K_STUN_URL_ERROR" "${SETS[@]}" "${PLANE_ON[@]}" --set 'cameras.mediaPlane.viewerStunUrls={stuns:192.0.2.1:5349}'
for stun_bad in 'stun://192.0.2.1:3478' 'stun:user@192.0.2.1:3478' 'stun:192.0.2.1:3478/path' 'stun:192.0.2.1:3478?transport=udp' 'stun:192.0.2.1:port' 'stun:[2001:db8::1'; do
  refuses "(stun-8) \"$stun_bad\" is refused in stunUrls" "$K_STUN_URL_ERROR" "${SETS[@]}" "${PLANE_ON[@]}" --set-string "cameras.mediaPlane.stunUrls[0]=$stun_bad"
  refuses "(stun-8) \"$stun_bad\" is refused in viewerStunUrls" "$K_STUN_URL_ERROR" "${SETS[@]}" "${PLANE_ON[@]}" --set-string "cameras.mediaPlane.viewerStunUrls[0]=$stun_bad"
done
for stun_port in 0 65536 99999; do
  refuses "(stun-8) port $stun_port is refused in viewerStunUrls" "must be 1 to 65535" "${SETS[@]}" "${PLANE_ON[@]}" --set-string "cameras.mediaPlane.viewerStunUrls[0]=stun:192.0.2.1:$stun_port"
done
refuses "(stun-8) port 0 after an IPv6 literal is refused in stunUrls" "must be 1 to 65535" "${SETS[@]}" "${PLANE_ON[@]}" --set-string "cameras.mediaPlane.stunUrls[0]=stun:[2001:db8::1]:0"
stun_p="$(stun_render --set-string 'cameras.mediaPlane.viewerStunUrls[0]=stun:192.0.2.1:65535' --set-string 'cameras.mediaPlane.viewerStunUrls[1]=stun:[2001:db8::1]')"
[[ "$(stun_env "$stun_p" 0)" = '"stun:192.0.2.1:65535"' ]] && [[ "$(stun_env "$stun_p" 1)" = '"stun:[2001:db8::1]"' ]] \
  && ok "(stun-8) port 65535 and a portless IPv6 literal render" || bad "(stun-8) a valid port or portless IPv6 entry was refused"
refuses "(stun-8) a bare scheme is refused" "$K_STUN_URL_ERROR" "${SETS[@]}" "${PLANE_ON[@]}" --set 'cameras.mediaPlane.stunUrls={stun:}'
refuses "(stun-8) an https URL is refused" "$K_STUN_URL_ERROR" "${SETS[@]}" "${PLANE_ON[@]}" --set 'cameras.mediaPlane.stunUrls={https://stun.example.org}'
refuses "(stun-8) a scalar instead of a list is refused" "not a list" "${SETS[@]}" "${PLANE_ON[@]}" --set-string 'cameras.mediaPlane.stunUrls=stun:192.0.2.1:3478'
refuses "(stun-8) a turn: entry in viewerStunUrls is refused" "$K_STUN_URL_ERROR" "${SETS[@]}" "${PLANE_ON[@]}" --set 'cameras.mediaPlane.viewerStunUrls={turn:192.0.2.9:3478}'
refuses "(stun-8) a malformed gather timeout is refused" "stunGatherTimeout" "${SETS[@]}" "${PLANE_ON[@]}" --set cameras.mediaPlane.stunGatherTimeout=2
refuses "(stun-8) a gather timeout the 8s retry deadline has no room for is refused" "above the 6s" "${SETS[@]}" "${PLANE_ON[@]}" --set cameras.mediaPlane.stunGatherTimeout=7s
stun_c6="$(stun_cfg "$(stun_render --set "$K_STUN_URLS_SET" --set cameras.mediaPlane.stunGatherTimeout=6s)")"
printf '%s\n' "$stun_c6" | grep -q 'webrtcSTUNGatherTimeout: "6s"' \
  && ok "(stun-8) the largest allowed gather timeout renders" || bad "(stun-8) 6s was refused or not rendered"

stun_np="$(doc "$(stun_render --set networkPolicy.enabled=true --set "$K_STUN_URLS_SET")" NetworkPolicy "$K_RE_MEDIA_PLANE")"
if [[ -n "$stun_np" ]] && ! printf '%s\n' "$stun_np" | grep -q 'Egress' \
    && printf '%s\n' "$stun_np" | grep -A1 'protocol: UDP' | grep -q 'port: 8189'; then
  ok "(stun-9) the plane's policy leaves egress unrestricted and admits the media port with STUN on"
else
  bad "(stun-9) the plane's NetworkPolicy restricts egress or drops the media port"
fi
fi

echo "== (coord) explicit ownership mode follows replicaCount and operator override =="
coord_one="$(tmpl backend-deployment.yaml --set replicaCount=1)"
coord_two="$(tmpl backend-deployment.yaml --set replicaCount=2)"
coord_override_off="$(tmpl backend-deployment.yaml --set replicaCount=3 --set coordination.clustered=false)"
coord_override_on="$(tmpl backend-deployment.yaml --set replicaCount=1 --set coordination.clustered=true)"
coord_prod="$(tmpl backend-deployment.yaml --set replicaCount=2 --set coordination.clustered=true --set workloads.pluginRoll.fleetSize=2)"
envis Coordination__Clustered "$coord_one" false && ok "(coord) one replica disables coordination by default" || bad "(coord) one replica should disable coordination"
if grep -q "$K_REPLICA_ID_NAME" <<<"$coord_one" && grep -A4 "$K_REPLICA_ID_NAME" <<<"$coord_one" | grep -q "$K_FIELD_PATH_NAME"; then ok "(coord) one replica derives REPLICA_ID from pod name"; else bad "(coord) one replica must derive REPLICA_ID from pod name"; fi
if grep -q "$K_REPLICA_ID_NAME" <<<"$coord_two" && grep -A4 "$K_REPLICA_ID_NAME" <<<"$coord_two" | grep -q "$K_FIELD_PATH_NAME"; then ok "(coord) clustered Deployment derives REPLICA_ID from pod name"; else bad "(coord) clustered Deployment must derive REPLICA_ID from pod name"; fi
if grep -q "$K_REPLICA_ID_NAME" <<<"$coord_override_off" && grep -A4 "$K_REPLICA_ID_NAME" <<<"$coord_override_off" | grep -q "$K_FIELD_PATH_NAME"; then ok "(coord) explicit unclustered mode still derives REPLICA_ID from pod name"; else bad "(coord) explicit unclustered mode must derive REPLICA_ID from pod name"; fi
coord_stateful="$(tmpl backend-statefulset.yaml --set replicaCount=2 --set persistence.plugins.enabled=true --set persistence.plugins.mode=perReplica)"
if grep -q 'kind: StatefulSet' <<<"$coord_stateful" && grep -q "$K_REPLICA_ID_NAME" <<<"$coord_stateful" && grep -A4 "$K_REPLICA_ID_NAME" <<<"$coord_stateful" | grep -q "$K_FIELD_PATH_NAME"; then ok "(coord) clustered StatefulSet derives REPLICA_ID from pod name"; else bad "(coord) clustered StatefulSet must derive REPLICA_ID from pod name"; fi
echo "$coord_one" | grep -q "$K_STRATEGY_RECREATE" && ok "(coord) non-clustered Deployment prevents backend overlap" || bad "(coord) non-clustered Deployment must use Recreate"
envis Coordination__Clustered "$coord_two" true && ok "(coord) two replicas enable coordination by default" || bad "(coord) two replicas should enable coordination"
envis Coordination__Clustered "$coord_override_off" false && ok "(coord) explicit false wins at three replicas" || bad "(coord) explicit false should win"
envis Coordination__Clustered "$coord_override_on" true && ok "(coord) explicit true wins at one replica" || bad "(coord) explicit true should win"
if grep -q "$K_REPLICA_ID_NAME" <<<"$coord_override_on" && grep -A4 "$K_REPLICA_ID_NAME" <<<"$coord_override_on" | grep -q "$K_FIELD_PATH_NAME"; then ok "(coord) explicitly clustered single replica gets REPLICA_ID"; else bad "(coord) explicitly clustered single replica must get REPLICA_ID"; fi
envis Coordination__Clustered "$coord_prod" true && envis Workloads__PluginRoll__FleetSize "$coord_prod" 2 && ! rlstorage "$coord_prod" \
  && ok "(coord) replicaCount=2 with clustering and a fleet of two renders clustered, fleet of two, no storage key" \
  || bad "(coord) the production-shaped values should render clustered, fleet of two, no storage key"
refuses "(coord) multi-replica perReplica refuses unclustered overlapping upgrades" "requires coordination.clustered=true" \
  "${SETS[@]}" --set persistence.plugins.enabled=true --set persistence.plugins.mode=perReplica --set replicaCount=2 --set coordination.clustered=false
echo "== (mig) the db-migrate Job carries the secrets --migrate-only needs and none of the serving-only ones =="
file_env_map() {
  awk '$1 == "-" && $2 == "name:" && $3 ~ /_(FILE|REF)$/ { n = $3; next }
       n && $1 == "value:" { v = $2; gsub(/"/, "", v); print n "=" v; n = "" }
       n && $1 == "-" { n = "" }' <<<"$1" | sort
}
mig_drift() {
  local line
  while IFS= read -r line; do
    case "${line%%=*}" in
      Database__Password_FILE|Database__Password_REF|BootstrapAdmin__InitialPassword_FILE|BootstrapAdmin__InitialPassword_REF|DataProtection__Kek_FILE|DataProtection__Kek_REF|DataProtection__KekPrevious_FILE|DataProtection__KekPrevious_REF) ;;
      *) continue ;;
    esac
    grep -qxF "$line" <<<"$(file_env_map "$2")" || printf '%s\n' "$line"
  done <<<"$(file_env_map "$1")"
}
mig_case() {
  local label="$1"; shift
  local full backend job drift serving
  full="$(helm template rel "$CHART" "${SETS[@]}" "$@" 2>&1)"
  backend="$(doc "$full" StatefulSet "$K_RE_BACKEND")"; [[ -n "$backend" ]] || backend="$(doc "$full" Deployment "$K_RE_BACKEND")"
  job="$(doc "$full" Job "$K_RE_DB_MIGRATE")"
  if [[ -z "$backend" ]] || [[ -z "$job" ]]; then bad "$label (no backend workload or no db-migrate Job rendered)"; return; fi
  drift="$(mig_drift "$backend" "$job")"
  serving="$(file_env_map "$job" | grep -E '^Authentication__' | tr '\n' ' ')"
  if [[ -n "$drift" ]]; then bad "$label (the migrate Job lacks: $(printf '%s' "$drift" | tr '\n' ' '))"
  elif [[ -n "$serving" ]]; then bad "$label (the migrate Job carries serving-only secrets: $serving)"
  elif ! grep -Eq 'Authentication__Oidc__StateSigningKey_(FILE|REF)' <<<"$backend"; then bad "$label (the backend carries no OIDC state key)"
  elif ! file_env_mounts_ok "$job"; then bad "$label (a *_FILE path of the migrate Job is not mounted in it)"
  else ok "$label"; fi
}
mig_case "(mig-1) inline values"
mig_case "(mig-3) existingSecret for every secret" \
  --set secrets.jwtSigningKey.value= --set secrets.jwtSigningKey.existingSecret=my-jwt \
  --set secrets.bootstrapAdminPassword.value= --set secrets.bootstrapAdminPassword.existingSecret=my-bootstrap \
  --set secrets.oidcStateSigningKey.value= --set secrets.oidcStateSigningKey.existingSecret=my-state
mig_case "(mig-4) file paths for every secret" \
  --set secrets.jwtSigningKey.value= --set secrets.jwtSigningKey.file=/run/ext/jwt \
  --set secrets.bootstrapAdminPassword.value= --set secrets.bootstrapAdminPassword.file=/run/ext/bootstrap \
  --set secrets.oidcStateSigningKey.value= --set secrets.oidcStateSigningKey.file=/run/ext/state --set database.password.file=/run/ext/db \
  --set-json 'backend.extraVolumes=[{"name":"ext","emptyDir":{}}]' --set-json 'backend.extraVolumeMounts=[{"name":"ext","mountPath":"/run/ext"}]'
mig_case "(mig-5) externalSecret for every secret" \
  --set secrets.jwtSigningKey.value= --set secrets.jwtSigningKey.externalSecret.storeRef.name=default --set secrets.jwtSigningKey.externalSecret.remoteRef.key=reeve/jwt \
  --set secrets.bootstrapAdminPassword.value= --set secrets.bootstrapAdminPassword.externalSecret.storeRef.name=default --set secrets.bootstrapAdminPassword.externalSecret.remoteRef.key=reeve/bootstrap \
  --set secrets.oidcStateSigningKey.value= --set secrets.oidcStateSigningKey.externalSecret.storeRef.name=default --set secrets.oidcStateSigningKey.externalSecret.remoteRef.key=reeve/state
mig_case "(mig-kek-1) operator-created KEK Secrets reach migration Job" \
  --set dataProtection.kek.value= --set dataProtection.kek.existingSecret=precreated-current --set dataProtection.kekPrevious.existingSecret=precreated-previous
mig_case "(mig-kek-2) KEK file sources reach migration Job" \
  --set dataProtection.kek.file=/run/ext/current --set dataProtection.kekPrevious.file=/run/ext/previous \
  --set-json 'backend.extraVolumes=[{"name":"ext","emptyDir":{}}]' --set-json 'backend.extraVolumeMounts=[{"name":"ext","mountPath":"/run/ext"}]'
mig_ref="$(helm template rel "$CHART" "${SETS[@]}" --set dataProtection.kek.ref=vault:dp#current --set dataProtection.kekPrevious.ref=vault:dp#previous 2>&1)"
mig_ref_job="$(doc "$mig_ref" Job "$K_RE_DB_MIGRATE")"
if grep -q 'DataProtection__Kek_REF' <<<"$mig_ref_job" && grep -q 'DataProtection__KekPrevious_REF' <<<"$mig_ref_job"; then ok "(mig-kek-3) provider references reach migration Job"; else bad "(mig-kek-3) provider references are missing from migration Job"; fi
ref_job_render="$(helm template rel "$CHART" "${SETS[@]}" --set argocd.enabled=true --set databaseMigration.enabled=true --set databaseMigration.serviceAccountName=provider-migrate --set serviceAccount.name=provider-auth 2>&1)"
ref_job="$(doc "$ref_job_render" Job "$K_RE_DB_MIGRATE")"
ref_sa="$(doc "$ref_job_render" ServiceAccount '^provider-auth$')"
ref_migration_sa="$(doc "$ref_job_render" ServiceAccount "$K_RE_DB_MIGRATE")"
if grep -q 'serviceAccountName: provider-migrate' <<<"$ref_job" \
  && grep -q 'serviceAccountName: provider-auth' <<<"$(doc "$ref_job_render" Deployment "$K_RE_BACKEND")$(doc "$ref_job_render" StatefulSet "$K_RE_BACKEND")" \
  && ! grep -Eq 'helm.sh/hook|argocd.argoproj.io/hook' <<<"$ref_sa" \
  && [[ -z "$ref_migration_sa" ]]; then
  ok "(mig-6) existing migration identity is operator-owned and release identity remains an ordinary resource"
else
  bad "(mig-6) existing migration identity or release ServiceAccount lifecycle is wrong"
fi
default_job_render="$(helm template rel "$CHART" "${SETS[@]}" --set argocd.enabled=true --set databaseMigration.enabled=true 2>&1)"
default_job="$(doc "$default_job_render" Job "$K_RE_DB_MIGRATE")"
default_backend_sa="$(doc "$default_job_render" ServiceAccount '^rel-reeve$')"
default_migration_sa="$(doc "$default_job_render" ServiceAccount '^rel-reeve-db-migrate$')"
if grep -q 'serviceAccountName: rel-reeve-db-migrate' <<<"$default_job" \
  && grep -q 'helm.sh/hook-weight.*-15' <<<"$default_migration_sa" \
  && grep -q 'argocd.argoproj.io/sync-wave.*-12' <<<"$default_migration_sa" \
  && ! grep -Eq 'helm.sh/hook|argocd.argoproj.io/hook' <<<"$default_backend_sa" \
  && grep -q 'secretName: reeve-db-app' <<<"$default_job" \
  && grep -q 'secretName: rel-reeve-db-migrate-bootstrap' <<<"$default_job"; then
  ok "(mig-6) default Job has its lower-weight hook identity, operator DB credential, and owned bootstrap credential"
else
  bad "(mig-6) default Job identity, credential ownership, or hook ordering is wrong"
fi
extra_env_job="$(doc "$(helm template rel "$CHART" "${SETS[@]}" --set-json 'backend.extraEnv=[{"name":"Authentication__Jwt__SigningKey_REF","value":"home:reeve/jwt#key"},{"name":"SecretProviders__0__Id","value":"home"}]' 2>&1)" Job "$K_RE_DB_MIGRATE")"
if ! grep -Eq 'Authentication__Jwt__SigningKey(_FILE|_REF)?' <<<"$extra_env_job" && grep -q 'SecretProviders__0__Id' <<<"$extra_env_job"; then
  ok "(mig-9) extra serving-secret refs are filtered while provider configuration reaches the Job"
else
  bad "(mig-9) serving-secret refs leaked through backend.extraEnv or provider configuration was lost"
fi
state_ref_render="$(helm template rel "$CHART" "${SETS[@]}" --set secrets.oidcStateSigningKey.value= --set secrets.oidcStateSigningKey.ref=home:reeve/state#key 2>&1)"
if grep -q 'Authentication__Oidc__StateSigningKey_REF' <<<"$state_ref_render" \
  && ! grep -q 'secret-oidc-state' <<<"$state_ref_render"; then
  ok "(mig-10) OIDC state key refs render without a Secret mount"
else
  bad "(mig-10) OIDC state key ref delivery did not use *_REF"
fi
refuses "(mig-11) startup references require the startup probe" "startupProbe.enabled must remain true" \
  "${SETS[@]}" --set secrets.jwtSigningKey.value= --set secrets.jwtSigningKey.ref=home:reeve/jwt#key --set startupProbe.enabled=false
refuses "(mig-12) reference timeout leaves a 60-second cold-start margin" "leave at least 60 seconds" \
  "${SETS[@]}" --set secrets.jwtSigningKey.value= --set secrets.jwtSigningKey.ref=home:reeve/jwt#key --set backend.secretReferenceTimeoutSeconds=271
no_ref_small_probe="$(helm template rel "$CHART" "${SETS[@]}" --set startupProbe.failureThreshold=1 --set startupProbe.enabled=true --set backend.secretReferenceTimeoutSeconds=9999 --set backend.postgresStartupWaitSeconds=0 2>&1)"
if grep -q '^kind: Deployment$' <<<"$no_ref_small_probe" && grep -q 'failureThreshold: 1' <<<"$no_ref_small_probe"; then
  ok "(mig-13) no-ref render keeps its small enabled probe and long reference timeout"
else
  bad "(mig-13) chart rejected or failed to render a no-ref configuration with a small enabled probe budget"
fi
db_copy_render="$(helm template rel "$CHART" "${SETS[@]}" --set databaseMigration.enabled=true --set database.password.value=render-db-copy-secret 2>&1)"
db_copy_job="$(doc "$db_copy_render" Job "$K_RE_DB_MIGRATE")"
db_copy_release_secret="$(doc "$db_copy_render" Secret '^rel-reeve-postgresql-secret$')"
db_copy_migration_secret="$(doc "$db_copy_render" Secret '^rel-reeve-db-migrate-database$')"
if grep -q 'secretName: rel-reeve-db-migrate-database' <<<"$db_copy_job" \
  && grep -q 'password: .*render-db-copy-secret' <<<"$db_copy_release_secret" \
  && grep -q 'password: .*render-db-copy-secret' <<<"$db_copy_migration_secret"; then
  ok "(mig-14) the migration DB copy follows the release Secret source"
else
  bad "(mig-14) the migration DB copy differs from the release Secret source"
fi
argocd_bootstrap_secret="$(doc "$(helm template rel "$CHART" "${SETS[@]}" --set databaseMigration.enabled=true --set argocd.enabled=true 2>&1)" Secret '^rel-reeve-db-migrate-bootstrap$')"
if grep -q 'helm.sh/hook.*pre-install,pre-upgrade' <<<"$argocd_bootstrap_secret" \
  && grep -q 'argocd.argoproj.io/hook.*PreSync' <<<"$argocd_bootstrap_secret"; then
  ok "(mig-15) generated migration Secret is a Helm and Argo hook"
else
  bad "(mig-15) generated migration Secret lost its hook identity"
fi
argocd_external_secret="$(doc "$(helm template rel "$CHART" "${SETS[@]}" --set databaseMigration.enabled=true --set argocd.enabled=true --set secrets.bootstrapAdminPassword.value= --set secrets.bootstrapAdminPassword.externalSecret.storeRef.name=default --set secrets.bootstrapAdminPassword.externalSecret.remoteRef.key=reeve/bootstrap 2>&1)" ExternalSecret '^rel-reeve-db-migrate-bootstrap-source$')"
if grep -q 'helm.sh/hook.*pre-install,pre-upgrade' <<<"$argocd_external_secret" \
  && grep -q 'argocd.argoproj.io/hook.*PreSync' <<<"$argocd_external_secret"; then
  ok "(mig-16) migration ExternalSecret is a Helm and Argo hook"
else
  bad "(mig-16) migration ExternalSecret lost its hook identity"
fi
extra_env_ref_refusal="$(helm template rel "$CHART" "${SETS[@]}" --set-json 'backend.extraEnv=[{"name":"Database__Password_REF","value":"home:reeve/db#password"}]' --set startupProbe.enabled=false 2>&1)"
if grep -q 'startupProbe.enabled must remain true' <<<"$extra_env_ref_refusal"; then
  ok "(mig-17) extraEnv provider refs participate in the startup-probe guard"
else
  bad "(mig-17) startup-probe guard missed a provider ref supplied through extraEnv"
fi
state_ref_refusal="$(helm template rel "$CHART" "${SETS[@]}" --set-json 'backend.extraEnv=[{"name":"Authentication__Oidc__StateSigningKey_REF","value":"home:reeve/state#key"}]' --set startupProbe.enabled=false 2>&1)"
if grep -q 'startupProbe.enabled must remain true' <<<"$state_ref_refusal"; then
  ok "(mig-17) extraEnv OIDC state references participate in the startup-probe guard"
else
  bad "(mig-17) startup-probe guard missed an OIDC state ref supplied through extraEnv"
fi
startup_ref_config_case() {
  local label="$1"; shift
  local sufficient insufficient
  sufficient="$(helm template rel "$CHART" "${SETS[@]}" "$@" 2>&1)"
  insufficient="$(helm template rel "$CHART" "${SETS[@]}" "$@" --set startupProbe.failureThreshold=1 2>&1)"
  if grep -q '^kind: Deployment$' <<<"$sufficient"; then
    ok "(mig-18) $label renders with a sufficient startup probe"
  else
    bad "(mig-18) $label should render with a sufficient startup probe"
  fi
  if grep -q 'leave at least 60 seconds' <<<"$insufficient"; then
    ok "(mig-18) $label refuses an insufficient startup probe"
  else
    bad "(mig-18) $label should refuse an insufficient startup probe"
  fi
}
startup_ref_config_case "Data Protection KEK reference" \
  --set dataProtection.kek.value= --set dataProtection.kek.ref=home:reeve/dp#kek
startup_ref_config_case "previous Data Protection KEK reference" \
  --set dataProtection.kekPrevious.value= --set dataProtection.kekPrevious.ref=home:reeve/dp#previous
startup_ref_config_case "arbitrary extraEnv _REF setting" \
  --set-json 'backend.extraEnv=[{"name":"Metrics__BearerToken_REF","value":"home:reeve/metrics#token"}]'
startup_ref_config_case "extraEnv _REF supplied through valueFrom" \
  --set-json 'backend.extraEnv=[{"name":"Metrics__BearerToken_REF","valueFrom":{"secretKeyRef":{"name":"rel-reeve-jwt","key":"signing-key"}}}]'
startup_ref_config_case "lower-case extraEnv _ref setting" \
  --set-json 'backend.extraEnv=[{"name":"Database__Password_ref","value":"home:reeve/db#password"}]'
pg_wait_render="$(helm template rel "$CHART" "${SETS[@]}" --set databaseMigration.enabled=true --set backend.postgresStartupWaitSeconds=45 2>&1)"
if grep -A1 'name: Database__StartupWaitSeconds' <<<"$(doc "$pg_wait_render" Deployment "$K_RE_BACKEND")" | grep -q 'value: "45"' \
  && grep -A1 'name: Database__StartupWaitSeconds' <<<"$(doc "$pg_wait_render" Job "$K_RE_DB_MIGRATE")" | grep -q 'value: "45"'; then
  ok "(mig-19) the Postgres start-up wait reaches the backend and the migration Job"
else
  bad "(mig-19) Database__StartupWaitSeconds is missing from the backend or the migration Job"
fi
refuses "(mig-19) the Postgres wait must fit inside the startup probe" "postgresStartupWaitSeconds plus 20 seconds" \
  "${SETS[@]}" --set backend.postgresStartupWaitSeconds=600
refuses "(mig-19) the Postgres wait counts against the reference timeout's margin" "leave at least 60 seconds" \
  "${SETS[@]}" --set secrets.jwtSigningKey.value= --set secrets.jwtSigningKey.ref=home:reeve/jwt#key --set backend.postgresStartupWaitSeconds=150
refuses "(mig-19) the Postgres wait is range-checked" "between 0 and 600" \
  "${SETS[@]}" --set backend.postgresStartupWaitSeconds=601
refuses "(mig-19) extraEnv cannot bypass the Postgres wait's budget check" "use backend.postgresStartupWaitSeconds" \
  "${SETS[@]}" --set-json 'backend.extraEnv=[{"name":"Database__StartupWaitSeconds","value":"9999"}]'
mig_full="$(helm template rel "$CHART" "${SETS[@]}" 2>&1)"
mig_job="$(doc "$mig_full" Job "$K_RE_DB_MIGRATE")"
mig_backend="$(doc "$mig_full" StatefulSet "$K_RE_BACKEND")"; [[ -n "$mig_backend" ]] || mig_backend="$(doc "$mig_full" Deployment "$K_RE_BACKEND")"
mig_stripped="$(grep -v 'BootstrapAdmin__InitialPassword_FILE' <<<"$mig_job")"
mig_drift "$mig_backend" "$mig_stripped" | grep -q 'BootstrapAdmin__InitialPassword_FILE' \
  && ok "(mig-14) a migrate Job without a secret --migrate-only needs is reported" \
  || bad "(mig-14) the drift check did not notice a migrate Job without the bootstrap password"
refuses "(mig-9) value KEKs are refused before the migration Job can depend on a sync Secret" "pre-upgrade migration Job" \
  "${SETS[@]}" --set dataProtection.kek.value=Y2hhbmdlLW1lLXN5bnRoZXRpYy1rZXk=
refuses "(mig-10) externalSecret KEKs are refused before the migration Job can depend on an ESO sync" "pre-upgrade migration Job" \
  "${SETS[@]}" --set dataProtection.kek.externalSecret.storeRef.name=vault --set dataProtection.kek.externalSecret.remoteRef.key=reeve/dp
refuses "(mig-11) value previous KEKs are refused before the migration Job can depend on a sync Secret" "pre-upgrade migration Job" \
  "${SETS[@]}" --set dataProtection.kekPrevious.value=Y2hhbmdlLW1ldGEtc3ludGhldGljLWtleQ==
refuses "(mig-12) externalSecret previous KEKs are refused before the migration Job can depend on an ESO sync" "pre-upgrade migration Job" \
  "${SETS[@]}" --set dataProtection.kekPrevious.externalSecret.storeRef.name=vault --set dataProtection.kekPrevious.externalSecret.remoteRef.key=reeve/dp-old
refuses "(mig-13) no OIDC state key source refuses the render" "oidcStateSigningKey" \
  "${SETS[@]}" --set secrets.oidcStateSigningKey.value=
refuses "(mig-15) the refusal names every source form" "externalSecret, file, or ref" \
  "${SETS[@]}" --set secrets.oidcStateSigningKey.value=

if want er; then
echo
echo "== (er) error reporting: off by default, each side on its own, refused without a DSN =="
ER_DSN="https://public@errors.example.com/7"
er_def="$(tmpl backend-deployment.yaml)"
grep -q 'name: ErrorReporting__' <<<"$er_def" \
  && bad "(er-1) the default render should carry no ErrorReporting env" || ok "(er-1) the default render carries no ErrorReporting env"
er_fe="$(tmpl backend-deployment.yaml --set errorReporting.frontend.enabled=true \
  --set errorReporting.frontend.dsn="$ER_DSN" --set errorReporting.frontend.tunnel=/errors \
  --set errorReporting.environment=home)"
envis ErrorReporting__Frontend__Enabled "$er_fe" true && envis ErrorReporting__Frontend__Dsn "$er_fe" "$ER_DSN" \
  && envis ErrorReporting__Frontend__Tunnel "$er_fe" /errors && envis ErrorReporting__Environment "$er_fe" home \
  && ok "(er-2) the frontend alone renders its DSN, tunnel and environment" || bad "(er-2) the frontend env is incomplete"
grep -q 'name: ErrorReporting__Backend__' <<<"$er_fe" \
  && bad "(er-2) the frontend alone should leave the backend off" || ok "(er-2) the frontend alone leaves the backend off"
er_be="$(tmpl backend-deployment.yaml --set errorReporting.backend.enabled=true --set errorReporting.backend.dsn="$ER_DSN")"
envis ErrorReporting__Backend__Enabled "$er_be" true && envis ErrorReporting__Backend__Dsn "$er_be" "$ER_DSN" \
  && ! grep -q 'name: ErrorReporting__Frontend__' <<<"$er_be" \
  && ok "(er-3) the backend alone renders its DSN and leaves the frontend off" || bad "(er-3) the backend-only env is wrong"
refuses "(er-4) the backend switched on without a DSN refuses the render" "errorReporting.backend.dsn" \
  "${SETS[@]}" --set errorReporting.backend.enabled=true
refuses "(er-4) the frontend switched on without a DSN refuses the render" "errorReporting.frontend.dsn" \
  "${SETS[@]}" --set errorReporting.frontend.enabled=true
erport() {
  local np off; np="$(tmpl networkpolicy.yaml --set networkPolicy.enabled=true \
    --set errorReporting.backend.enabled=true --set errorReporting.backend.dsn="$1")"
  off="$(tmpl networkpolicy.yaml --set networkPolicy.enabled=true)"
  comm -13 <(grep -oE 'port: [0-9]+' <<<"$off" | sort) <(grep -oE 'port: [0-9]+' <<<"$np" | sort) \
    | awk '{print $2}' | grep -qx "$2" \
    && ok "(er-5) egress to the DSN host on $2 ($1)" || bad "(er-5) egress for $1 should be port $2"
}
erport "$ER_DSN" 443
erport "http://public@errors.monitoring.svc:8000/1" 8000
erport "http://public@errors/1" 80
diff -q <(tmpl networkpolicy.yaml --set networkPolicy.enabled=true) \
  <(tmpl networkpolicy.yaml --set networkPolicy.enabled=true --set errorReporting.frontend.enabled=true \
    --set errorReporting.frontend.dsn="$ER_DSN") >/dev/null \
  && ok "(er-6) the frontend alone adds no backend egress" || bad "(er-6) the frontend alone should add no backend egress"
fi

echo "== (providers) mounted provider configuration =="
provider_kube="$(helm template rel "$CHART" "${SETS[@]}" --set databaseMigration.enabled=true --set-json 'secretProviders=[{"id":"bao","type":"vault","parameters":{"address":"https://bao.example","kvMount":"kv","caBundle":{"configMap":"bao-ca","key":"ca.crt"},"auth":{"method":"kubernetes","kubernetes":{"mountPath":"k8s","role":"reeve","audience":"openbao","expirationSeconds":7200}},"allowedPrefixes":["reeve/","home/"]}}]' 2>&1)"
provider_np="$(helm template rel "$CHART" "${SETS[@]}" --set networkPolicy.enabled=true --set-json 'secretProviders=[{"id":"bao","type":"vault","parameters":{"address":"https://192.0.2.4:8200","kvMount":"kv","auth":{"method":"token","token":{"existingSecret":{"name":"token","key":"token"}}}}}]' -s templates/networkpolicy.yaml 2>&1)"
grep -q 'port: 8200' <<<"$provider_np" \
  && ok "(providers-np-1) provider address port is allowed by backend egress" \
  || bad "(providers-np-1) provider address port should be allowed by backend egress"
provider_np_default="$(helm template rel "$CHART" "${SETS[@]}" --set networkPolicy.enabled=true --set-json 'secretProviders=[{"id":"bao","type":"vault","parameters":{"address":"https://192.0.2.4","kvMount":"kv","auth":{"method":"token","token":{"existingSecret":{"name":"token","key":"token"}}}}}]' -s templates/networkpolicy.yaml 2>&1)"
grep -q 'port: 443' <<<"$provider_np_default" \
  && ok "(providers-np-2) HTTPS provider defaults to port 443" \
  || bad "(providers-np-2) HTTPS provider should default to port 443"
provider_np_cidr="$(helm template rel "$CHART" "${SETS[@]}" --set networkPolicy.enabled=true --set-json 'networkPolicy.egressSecretProviders=[{"cidr":"192.0.2.10/32","port":8443}]' -s templates/networkpolicy.yaml 2>&1)"
grep -q '192.0.2.10/32' <<<"$provider_np_cidr" && grep -q 'port: 8443' <<<"$provider_np_cidr" \
  && ok "(providers-np-3) explicit provider CIDR and port are allowed" \
  || bad "(providers-np-3) explicit provider CIDR/port rule is missing"
provider_kube_job="$(doc "$provider_kube" Job "$K_RE_DB_MIGRATE")"
provider_kube_backend="$(doc "$provider_kube" StatefulSet "$K_RE_BACKEND")"; [[ -n "$provider_kube_backend" ]] || provider_kube_backend="$(doc "$provider_kube" Deployment "$K_RE_BACKEND")"
if grep -q 'SecretProviders__0__Parameters__Auth__Kubernetes__ServiceAccountTokenFile' <<<"$provider_kube_backend" \
  && grep -q 'audience:.*openbao' <<<"$provider_kube_backend" \
  && grep -q 'expirationSeconds: 7200' <<<"$provider_kube_backend" \
  && grep -q 'Parameters__CaBundle' <<<"$provider_kube_backend" \
  && grep -q 'name: "bao-ca"' <<<"$provider_kube_backend" \
  && grep -q 'SecretProviders__0__Id' <<<"$provider_kube_job" \
  && grep -q 'audience:.*openbao' <<<"$provider_kube_job"; then
  ok "kubernetes auth projects audience token and CA in backend and migration pods"
else
  bad "kubernetes provider configuration or migration pod projection is missing"
fi
provider_vault="$(helm template rel "$CHART" "${SETS[@]}" -f "$CHART/tests/values-secret-providers-vault.yaml" 2>&1)"
provider_vault_backend="$(doc "$provider_vault" StatefulSet "$K_RE_BACKEND")"; [[ -n "$provider_vault_backend" ]] || provider_vault_backend="$(doc "$provider_vault" Deployment "$K_RE_BACKEND")"
provider_vault_job="$(doc "$provider_vault" Job "$K_RE_DB_MIGRATE")"
if grep -q 'SecretProviders__0__Parameters__Address' <<<"$provider_vault_backend" \
  && grep -q 'https://bao.example:8200' <<<"$provider_vault_backend" \
  && grep -q 'SecretProviders__0__Parameters__Auth__Kubernetes__Role' <<<"$provider_vault_backend" \
  && grep -q 'expirationSeconds: 3600' <<<"$provider_vault_backend" \
  && grep -q 'SecretProviders__0__Id' <<<"$provider_vault_job" \
  && grep -q 'audience:.*openbao' <<<"$provider_vault_job" \
  && grep -q 'DataProtection__Kek_REF' <<<"$provider_vault_job"; then
  ok "vault values render valid provider config and projected auth for backend and migration Job"
else
  bad "vault provider values or migration Job projection are incomplete: ${provider_vault:0:300}"
fi
provider_approle="$(helm template rel "$CHART" "${SETS[@]}" --set-json 'secretProviders=[{"id":"vault","type":"vault","parameters":{"address":"https://vault.example","kvMount":"secret","auth":{"method":"approle","approle":{"roleId":{"existingSecret":{"name":"vault-ids","key":"role_id"}},"secretId":{"existingSecret":{"name":"vault-ids","key":"secret_id"}}}}}}]' 2>&1)"
if grep -q 'AppRole__RoleId__File' <<<"$provider_approle" \
  && grep -q 'AppRole__SecretId__File' <<<"$provider_approle" \
  && grep -q 'path: role-id' <<<"$provider_approle" \
  && grep -q 'path: secret-id' <<<"$provider_approle" \
  && ! grep -q 'value:.*role_id\|value:.*secret_id' <<<"$provider_approle"; then
  ok "approle credentials are mounted from existingSecret files"
else
  bad "approle provider credentials are not file-backed"
fi
provider_token="$(helm template rel "$CHART" "${SETS[@]}" --set-json 'secretProviders=[{"id":"vault","type":"vault","parameters":{"address":"https://vault.example","kvMount":"secret","auth":{"method":"token","token":{"existingSecret":{"name":"vault-token","key":"token"}}}}}]' 2>&1)"
if grep -q 'Auth__Token__File' <<<"$provider_token" \
  && grep -q 'secretName: "vault-token"' <<<"$provider_token" \
  && ! grep -q 'value:.*vault-token' <<<"$provider_token"; then
  ok "token auth reads its existingSecret key through a mounted file"
else
  bad "token auth is not file-backed"
fi
provider_two="$(helm template rel "$CHART" "${SETS[@]}" --set-json 'secretProviders=[{"id":"one","type":"vault","parameters":{"address":"https://one","kvMount":"kv","auth":{"method":"token","token":{"existingSecret":{"name":"token-one","key":"token"}}}}},{"id":"two","type":"vault","parameters":{"address":"https://two","kvMount":"secret","auth":{"method":"token","token":{"existingSecret":{"name":"token-two","key":"token"}}}}}]' 2>&1)"
if grep -q 'SecretProviders__0__Id' <<<"$provider_two" && grep -q 'SecretProviders__1__Id' <<<"$provider_two"; then
  ok "two providers receive distinct indexed configuration"
else
  bad "two provider entries did not render as distinct indices"
fi
provider_empty="$(helm template rel "$CHART" "${SETS[@]}" 2>&1)"
if ! grep -q 'SecretProviders__' <<<"$provider_empty" && ! grep -q 'secret-provider-[0-9]' <<<"$provider_empty"; then
  ok "empty provider list renders no provider environment or volumes"
else
  bad "empty provider list rendered provider resources"
fi
provider_empty_omitted="$(helm template rel "$CHART" "${SETS[@]}" 2>&1)"
provider_empty_explicit="$(helm template rel "$CHART" "${SETS[@]}" --set-json 'secretProviders=[]' 2>&1)"
if [[ "$provider_empty_omitted" = "$provider_empty_explicit" ]]; then
  ok "omitted and explicitly empty provider lists render byte-identical manifests"
else
  bad "an explicitly empty provider list changes the manifests"
fi
refuses "unknown provider auth method" "must be kubernetes, approle, or token" "${SETS[@]}" \
  --set-json 'secretProviders=[{"id":"bad","type":"vault","parameters":{"address":"https://vault","kvMount":"kv","auth":{"method":"jwt"}}}]'
refuses "kubernetes provider requires role and audience" "requires role and audience" "${SETS[@]}" \
  --set-json 'secretProviders=[{"id":"bad","type":"vault","parameters":{"address":"https://vault","kvMount":"kv","auth":{"method":"kubernetes","kubernetes":{"audience":"vault"}}}}]'
refuses "short projected token lifetime is rejected" "expirationSeconds must be at least 600" "${SETS[@]}" \
  --set-json 'secretProviders=[{"id":"bad","type":"vault","parameters":{"address":"https://vault","kvMount":"kv","auth":{"method":"kubernetes","kubernetes":{"role":"reeve","audience":"vault","expirationSeconds":599}}}}]'
refuses "provider values cannot be duplicated in backend.extraEnv" "cannot override SecretProviders__" "${SETS[@]}" \
  --set-json 'secretProviders=[{"id":"bao","type":"vault","parameters":{"address":"https://bao","kvMount":"kv","auth":{"method":"token","token":{"existingSecret":{"name":"token","key":"token"}}}}}]' \
  --set-json 'backend.extraEnv=[{"name":"SecretProviders__0__Id","value":"other"}]'
refuses "provider address is required" "parameters.address is required" "${SETS[@]}" \
  --set-json 'secretProviders=[{"id":"bad","type":"vault","parameters":{"kvMount":"kv","auth":{"method":"token","token":{"existingSecret":{"name":"t","key":"token"}}}}}]'
refuses "provider id is required" "id is required" "${SETS[@]}" \
  --set-json 'secretProviders=[{"type":"vault","parameters":{"address":"https://vault","kvMount":"kv","auth":{"method":"token","token":{"existingSecret":{"name":"t","key":"token"}}}}}]'
refuses "provider id uses the stable lowercase vocabulary" "id must contain lowercase letters" "${SETS[@]}" \
  --set-json 'secretProviders=[{"id":"Bad_ID","type":"vault","parameters":{"address":"https://vault","kvMount":"kv","auth":{"method":"token","token":{"existingSecret":{"name":"t","key":"token"}}}}}]'
refuses "unknown provider type is rejected" "type must be vault" "${SETS[@]}" \
  --set-json 'secretProviders=[{"id":"bad","type":"unknown","parameters":{"address":"https://vault","kvMount":"kv","auth":{"method":"token","token":{"existingSecret":{"name":"t","key":"token"}}}}}]'
refuses "provider KV mount is required" "parameters.kvMount is required" "${SETS[@]}" \
  --set-json 'secretProviders=[{"id":"bad","type":"vault","parameters":{"address":"https://vault","auth":{"method":"token","token":{"existingSecret":{"name":"t","key":"token"}}}}}]'
refuses "duplicate provider ids are rejected" "duplicates" "${SETS[@]}" \
  --set-json 'secretProviders=[{"id":"same","type":"vault","parameters":{"address":"https://one","kvMount":"kv","auth":{"method":"token","token":{"existingSecret":{"name":"t","key":"token"}}}}},{"id":"same","type":"vault","parameters":{"address":"https://two","kvMount":"kv","auth":{"method":"token","token":{"existingSecret":{"name":"t","key":"token"}}}}}]'
refuses "approle provider requires existingSecret credentials" "approle.roleId requires existingSecret.name and existingSecret.key" "${SETS[@]}" \
  --set-json 'secretProviders=[{"id":"bad","type":"vault","parameters":{"address":"https://vault","kvMount":"kv","auth":{"method":"approle","approle":{}}}}]'
refuses "token provider requires an existingSecret credential" "token auth requires existingSecret.name and existingSecret.key" "${SETS[@]}" \
  --set-json 'secretProviders=[{"id":"bad","type":"vault","parameters":{"address":"https://vault","kvMount":"kv","auth":{"method":"token"}}}]'
refuses "CA source requires a key" "caBundle requires configMap or secret and key" "${SETS[@]}" \
  --set-json 'secretProviders=[{"id":"bad","type":"vault","parameters":{"address":"https://vault","kvMount":"kv","caBundle":{"configMap":"ca"},"auth":{"method":"token","token":{"existingSecret":{"name":"t","key":"token"}}}}}]'
refuses "CA source accepts only one Kubernetes object" "accepts only one of configMap or secret" "${SETS[@]}" \
  --set-json 'secretProviders=[{"id":"bad","type":"vault","parameters":{"address":"https://vault","kvMount":"kv","caBundle":{"configMap":"ca","secret":"ca-secret","key":"ca.crt"},"auth":{"method":"token","token":{"existingSecret":{"name":"t","key":"token"}}}}}]'

if want cl; then
echo "== (cl) the cluster library: replica id, timings, full-stop upgrade, drain budget, ingress retries =="
clenv() { printf '%s\n' "$1" | grep -A1 "name: $2\$" | sed -n 's/^ *value: "\{0,1\}\([^"]*\)"\{0,1\}$/\1/p' | head -n1; }
clsecs() { IFS=: read -r h m x <<<"$1"; echo $((10#$h * 3600 + 10#$m * 60 + 10#$x)); }
clreplica() { grep -A4 "$K_REPLICA_ID_NAME" <<<"$1" | grep -q "$K_FIELD_PATH_NAME"; }

cl_one="$(tmpl backend-deployment.yaml --set replicaCount=1)"
cl_three="$(tmpl backend-deployment.yaml --set replicaCount=3)"
cl_sts="$(tmpl backend-statefulset.yaml --set replicaCount=3 --set persistence.plugins.enabled=true --set persistence.plugins.mode=perReplica)"
clreplica "$cl_one" && clreplica "$cl_three" && clreplica "$cl_sts" \
  && ok "(cl-1) REPLICA_ID is the pod name at one and three replicas and in the StatefulSet" \
  || bad "(cl-1) REPLICA_ID must come from metadata.name at every replica count and workload kind"

cl_job="$(tmpl backend-migration-job.yaml)"
if [[ "$(clenv "$cl_job" REPLICA_ID)" = reeve-migrate ]] && ! grep -qi 'redis' <<<"$cl_job"; then
  ok "(cl-2) the migration Job names itself reeve-migrate and carries no Redis setting"
else
  bad "(cl-2) the migration Job needs REPLICA_ID=reeve-migrate and no Redis setting"
fi

cl_three_stop="$(tmpl backend-deployment.yaml --set replicaCount=3 --set cluster.fullStopUpgrade=true)"
clroll() { grep -q 'type: RollingUpdate' <<<"$1" && grep -q 'maxSurge: 0' <<<"$1" && grep -q 'maxUnavailable: 1' <<<"$1"; }
clroll "$cl_three" && ! grep -q "$K_STRATEGY_RECREATE" <<<"$cl_three" \
  && ok "(cl-3) by default a clustered Deployment rolls one pod at a time with no spare" \
  || bad "(cl-3) a clustered Deployment must render RollingUpdate with maxSurge 0 and maxUnavailable 1 by default"
grep -q "$K_STRATEGY_RECREATE" <<<"$cl_three_stop" && ! grep -q 'type: RollingUpdate' <<<"$cl_three_stop" \
  && ok "(cl-3) with fullStopUpgrade on a clustered Deployment stops every replica before the new release starts" \
  || bad "(cl-3) fullStopUpgrade=true must render a clustered Deployment as Recreate"
cl_roll="$(tmpl backend-deployment.yaml --set replicaCount=3 --set cluster.fullStopUpgrade=false)"
clroll "$cl_roll" \
  && ok "(cl-3) an explicit fullStopUpgrade=false renders the same strategy as the default" \
  || bad "(cl-3) fullStopUpgrade=false must render RollingUpdate with maxSurge 0 and maxUnavailable 1"
cl_roll_one="$(tmpl backend-deployment.yaml --set replicaCount=1 --set cluster.fullStopUpgrade=false)"
grep -q "$K_STRATEGY_RECREATE" <<<"$cl_roll_one" && ! grep -q 'type: RollingUpdate' <<<"$cl_roll_one" \
  && ok "(cl-3) a single replica still never overlaps its replacement" \
  || bad "(cl-3) an unclustered Deployment must stay Recreate whatever fullStopUpgrade says"

clstrategy() { awk '$1 == "updateStrategy:" { getline; print $2; exit }' <<<"$1"; }
cl_sts_stop="$(tmpl backend-statefulset.yaml --set replicaCount=3 --set persistence.plugins.enabled=true --set persistence.plugins.mode=perReplica --set cluster.fullStopUpgrade=true)"
cl_sts_one="$(tmpl backend-statefulset.yaml --set replicaCount=1 --set persistence.plugins.enabled=true --set persistence.plugins.mode=perReplica --set cluster.fullStopUpgrade=true)"
cl_sts_new="$(tmpl backend-statefulset.yaml --set replicaCount=3 --set persistence.plugins.enabled=true --set persistence.plugins.mode=perReplica --set cluster.fullStopUpgrade=true --set image.backend.tag=v9.9.9)"
[[ "$(clstrategy "$cl_sts_stop")" = OnDelete ]] && [[ "$(clstrategy "$cl_sts_one")" = OnDelete ]] \
  && ok "(cl-3) with fullStopUpgrade on a StatefulSet replaces no pod by itself" \
  || bad "(cl-3) a StatefulSet must render updateStrategy OnDelete while fullStopUpgrade is on (got '$(clstrategy "$cl_sts_stop")' and '$(clstrategy "$cl_sts_one")')"
[[ "$(clstrategy "$cl_sts_new")" = OnDelete ]] && grep -q 'ghcr.io/reeve-iot/reeve-backend:v9.9.9' <<<"$cl_sts_new" \
  && ok "(cl-3) a new backend image tag changes the pod template and still leaves a full-stop StatefulSet on OnDelete" \
  || bad "(cl-3) a new image tag must not move a full-stop StatefulSet off OnDelete"
[[ "$(clstrategy "$cl_sts")" = RollingUpdate ]] \
  && ok "(cl-3) by default a StatefulSet rolls its pods" \
  || bad "(cl-3) the default must render a StatefulSet updateStrategy RollingUpdate (got '$(clstrategy "$cl_sts")')"
cl_sts_roll="$(tmpl backend-statefulset.yaml --set replicaCount=3 --set persistence.plugins.enabled=true --set persistence.plugins.mode=perReplica --set cluster.fullStopUpgrade=false)"
[[ "$(clstrategy "$cl_sts_roll")" = RollingUpdate ]] \
  && ok "(cl-3) an explicit fullStopUpgrade=false renders a StatefulSet RollingUpdate, as the default does" \
  || bad "(cl-3) fullStopUpgrade=false must render a StatefulSet updateStrategy RollingUpdate"
grep -q "$K_STRATEGY_RECREATE" <<<"$cl_three_stop" && [[ "$(clstrategy "$cl_sts_stop")" = OnDelete ]] \
  && ok "(cl-3) the same value stops the Deployment (Recreate) and the StatefulSet (OnDelete)" \
  || bad "(cl-3) fullStopUpgrade must drive both workload kinds"

clpart() { awk '$1 == "partition:" { print $2; exit }' <<<"$1"; }
cl_sts_part="$(tmpl backend-statefulset.yaml --set replicaCount=3 --set persistence.plugins.enabled=true --set persistence.plugins.mode=perReplica --set cluster.rollingUpdate.partition=2)"
cl_sts_part_stop="$(tmpl backend-statefulset.yaml --set replicaCount=3 --set persistence.plugins.enabled=true --set persistence.plugins.mode=perReplica --set cluster.fullStopUpgrade=true --set cluster.rollingUpdate.partition=2)"
[[ "$(clpart "$cl_sts")" = 0 ]] && [[ "$(clpart "$cl_sts_part")" = 2 ]] \
  && ok "(cl-8) a rolling StatefulSet renders partition 0 by default and the value given" \
  || bad "(cl-8) cluster.rollingUpdate.partition must render in a rolling StatefulSet (got '$(clpart "$cl_sts")' and '$(clpart "$cl_sts_part")')"
[[ -z "$(clpart "$cl_sts_part_stop")" ]] && [[ "$(clstrategy "$cl_sts_part_stop")" = OnDelete ]] \
  && ok "(cl-8) under the full stop the partition value is ignored and OnDelete stays" \
  || bad "(cl-8) a partition set beside fullStopUpgrade must not reach an OnDelete StatefulSet"

clmaxu() { awk '$1 == "maxUnavailable:" { print $2; exit }' <<<"$1"; }
clru() { awk '$1 == "updateStrategy:" { getline; getline; print; exit }' <<<"$1" | sed 's/^ *//'; }
cl_sts_mu_ok=1
for kv in "" 1.33.0 1.35.2 1.36.4 1.37.0 v1.37.2-eks-0a1b2c3; do
  cl_sts_kv="$(tmpl backend-statefulset.yaml ${kv:+--kube-version "$kv"} --set replicaCount=3 --set persistence.plugins.enabled=true --set persistence.plugins.mode=perReplica --set cluster.rollingUpdate.partition=1)"
  { [[ "$(clmaxu "$cl_sts_kv")" = 1 ]] && [[ "$(clpart "$cl_sts_kv")" = 1 ]]; } || { cl_sts_mu_ok=0; cl_sts_mu_bad="${kv:-default}"; }
done
[[ "$cl_sts_mu_ok" = 1 ]] \
  && ok "(cl-9) a rolling StatefulSet renders maxUnavailable beside the partition on every Kubernetes version, so the chart owns every field the API server can default" \
  || bad "(cl-9) a rolling StatefulSet must render maxUnavailable 1 and the partition whatever the Kubernetes version (failed at ${cl_sts_mu_bad:-})"
cl_sts_stop_p1="$(tmpl backend-statefulset.yaml --set replicaCount=3 --set persistence.plugins.enabled=true --set persistence.plugins.mode=perReplica --set cluster.fullStopUpgrade=true --set cluster.rollingUpdate.partition=1)"
[[ "$(clstrategy "$cl_sts_stop_p1")" = OnDelete ]] && [[ "$(clru "$cl_sts_stop_p1")" = "rollingUpdate: null" ]] \
  && [[ -z "$(clmaxu "$cl_sts_stop_p1")" ]] && [[ -z "$(clpart "$cl_sts_stop_p1")" ]] \
  && ok "(cl-9) the full-stop render owns no rollingUpdate field, so an apply turning it on removes the ones the rolling render owned" \
  || bad "(cl-9) fullStopUpgrade=true must render OnDelete with rollingUpdate null and neither partition nor maxUnavailable (got '$(clru "$cl_sts_stop_p1")')"

cl_pdb_one="$(tmpl pdb.yaml --set replicaCount=1)"
cl_pdb_three="$(tmpl pdb.yaml --set replicaCount=3)"
cl_pdb_three_stop="$(tmpl pdb.yaml --set replicaCount=3 --set cluster.fullStopUpgrade=true)"
cl_pdb_off="$(tmpl pdb.yaml --set replicaCount=3 --set podDisruptionBudget.enabled=false)"
cl_pdb_forced="$(tmpl pdb.yaml --set replicaCount=1 --set podDisruptionBudget.enabled=true)"
[[ -z "$cl_pdb_one" ]] && ! grep -q 'kind: PodDisruptionBudget' <<<"$(helm template rel "$CHART" "${SETS[@]}" 2>&1)" \
  && ok "(cl-8) a single replica renders no PodDisruptionBudget by default" \
  || bad "(cl-8) the default single-replica render must carry no PodDisruptionBudget"
grep -q 'kind: PodDisruptionBudget' <<<"$cl_pdb_three" && grep -q 'minAvailable: 1' <<<"$cl_pdb_three" \
  && grep -q 'kind: PodDisruptionBudget' <<<"$cl_pdb_three_stop" \
  && ok "(cl-8) more than one replica renders the PodDisruptionBudget with the full stop on and off" \
  || bad "(cl-8) replicaCount above 1 must render the PodDisruptionBudget by default"
[[ -z "$cl_pdb_off" ]] && grep -q 'kind: PodDisruptionBudget' <<<"$cl_pdb_forced" \
  && ok "(cl-8) podDisruptionBudget.enabled overrides the replica-count default both ways" \
  || bad "(cl-8) podDisruptionBudget.enabled=false must drop it and true must render it at one replica"

cl_dg=sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef
cl_dg_args=(--set "image.backend.digest=$cl_dg" --set "image.frontend.digest=$cl_dg" --set "adapters.matterBridge.enabled=true" --set "adapters.matterBridge.image.digest=$cl_dg")
cl_img() { printf '%s\n' "$1" | sed -n 's/^ *image: "\{0,1\}\(ghcr\.io\/reeve-iot[^"]*\)"\{0,1\}$/\1/p' | sort -u; }
cl_dg_sts="$(tmpl backend-statefulset.yaml --set replicaCount=3 --set persistence.plugins.enabled=true --set persistence.plugins.mode=perReplica "${cl_dg_args[@]}")"
cl_dg_dep="$(tmpl backend-deployment.yaml "${cl_dg_args[@]}")"
cl_dg_job="$(tmpl backend-migration-job.yaml "${cl_dg_args[@]}")"
cl_dg_fe="$(tmpl frontend-deployment.yaml "${cl_dg_args[@]}")"
cl_dg_mb="$(tmpl matter-bridge-deployment.yaml "${cl_dg_args[@]}")"
cl_be="ghcr.io/reeve-iot/reeve-backend@$cl_dg"
[[ "$(cl_img "$cl_dg_sts")" = "$cl_be" ]] && [[ "$(cl_img "$cl_dg_dep")" = "$cl_be" ]] && [[ "$(cl_img "$cl_dg_job")" = "$cl_be" ]] \
  && ok "(cl-7) image.backend.digest is the image of the StatefulSet pods, the Deployment pods and the migration Job" \
  || bad "(cl-7) image.backend.digest must replace the tag everywhere the backend image is named (got '$(cl_img "$cl_dg_sts")' '$(cl_img "$cl_dg_dep")' '$(cl_img "$cl_dg_job")')"
[[ "$(cl_img "$cl_dg_fe")" = "ghcr.io/reeve-iot/reeve-frontend@$cl_dg" ]] \
  && ok "(cl-7) image.frontend.digest is the frontend image" \
  || bad "(cl-7) image.frontend.digest must render repository@digest (got '$(cl_img "$cl_dg_fe")')"
[[ "$(cl_img "$cl_dg_mb")" = "ghcr.io/reeve-iot/reeve-matter-bridge@$cl_dg" ]] \
  && ok "(cl-7) adapters.matterBridge.image.digest is the Matter bridge image" \
  || bad "(cl-7) adapters.matterBridge.image.digest must render repository@digest (got '$(cl_img "$cl_dg_mb")')"
cl_tag_pods="$(cl_img "$(tmpl backend-deployment.yaml --set replicaCount=3 --set image.backend.tag=v7.7.7)")"
cl_tag_job="$(cl_img "$(tmpl backend-migration-job.yaml --set image.backend.tag=v7.7.7)")"
[[ "$cl_tag_job" = "$cl_tag_pods" ]] && [[ "${cl_tag_pods##*:}" = "v7.7.7" ]] \
  && ok "(cl-7) with no digest the image carries the tag given, in the pods and the migration Job alike" \
  || bad "(cl-7) with no digest the migration Job and the pods must both name the tag given (pods '$cl_tag_pods', job '$cl_tag_job')"
cl_dg_tag="$(tmpl backend-deployment.yaml --set image.backend.tag=v9.9.9 --set "image.backend.digest=$cl_dg")"
[[ "$(cl_img "$cl_dg_tag")" = "$cl_be" ]] \
  && ok "(cl-7) a digest wins over a tag that is also set" \
  || bad "(cl-7) with both a tag and a digest the pod image must be repository@digest (got '$(cl_img "$cl_dg_tag")')"
refuses "(cl-7) a digest that is not sha256:<64 hex> is refused" "must read sha256" \
  "${SETS[@]}" --set image.backend.digest=latest
refuses "(cl-7) a truncated digest is refused" "must read sha256" \
  "${SETS[@]}" --set image.frontend.digest=sha256:0123

cl_stop="$(clsecs "$(clenv "$cl_three" Cluster__StopBudget)")"
cl_proxy="$(clsecs "$(clenv "$cl_three" Cluster__ProxyReadTimeout)")"
cl_renew="$(clsecs "$(clenv "$cl_three" Cluster__RenewTimeout)")"
cl_timeout="$(clenv "$cl_three" Hosting__ShutdownTimeoutSeconds)"
cl_drain=$((cl_stop + cl_proxy + 2 * cl_renew + (5 * cl_timeout + 15) / 16))
cl_grace="$(printf '%s\n' "$cl_three" | sed -n 's/^ *terminationGracePeriodSeconds: \([0-9]*\)$/\1/p')"
if [[ "$cl_proxy" -gt 0 ]] && [[ "$cl_timeout" -ge "$cl_drain" ]] && [[ "$cl_grace" -gt "$cl_drain" ]] && [[ "$cl_grace" -ge $((cl_timeout + 10)) ]]; then
  ok "(cl-4) the rendered grace period outlasts both drains and the host's stop window by their margins"
else
  bad "(cl-4) grace ($cl_grace) and timeout ($cl_timeout) must cover the drains ($cl_drain) with the 10 s margin"
fi
refuses "(cl-4) a grace period no longer than the drain is refused" "cluster.stopBudgetSeconds" \
  "${SETS[@]}" --set backend.shutdown.timeoutSeconds=121 --set backend.shutdown.gracePeriodSeconds=131 \
    --set backend.shutdown.preStopSleepSeconds=0
refuses "(cl-4) a stop window shorter than the drain is refused" "the host would stop before the drain does" \
  "${SETS[@]}" --set backend.shutdown.timeoutSeconds=100 --set backend.shutdown.gracePeriodSeconds=300
refuses "(cl-4) the pair sized for the library's drain alone is refused, naming the member-request drain" "member-request drain" \
  "${SETS[@]}" --set backend.shutdown.timeoutSeconds=140 --set backend.shutdown.gracePeriodSeconds=150 \
    --set backend.shutdown.preStopSleepSeconds=0
refuses "(cl-4) one second under the combined drain is refused" "member-request drain" \
  "${SETS[@]}" --set backend.shutdown.timeoutSeconds=190 --set backend.shutdown.gracePeriodSeconds=200 \
    --set backend.shutdown.preStopSleepSeconds=0
helm template rel "$CHART" "${SETS[@]}" --set backend.shutdown.timeoutSeconds=191 --set backend.shutdown.gracePeriodSeconds=201 \
  --set backend.shutdown.preStopSleepSeconds=0 >/dev/null 2>&1 \
  && ok "(cl-4) exactly the combined drain renders" \
  || bad "(cl-4) a stop window equal to both drains should render and did not"
refuses "(cl-4) a proxy read timeout past the frontend's own is refused" "cluster.proxyReadTimeoutSeconds must not exceed" \
  "${SETS[@]}" --set cluster.proxyReadTimeoutSeconds=121 --set backend.shutdown.timeoutSeconds=140 --set backend.shutdown.gracePeriodSeconds=160
refuses "(cl-4) a much longer proxy read timeout is refused even with a matching stop window" "cluster.proxyReadTimeoutSeconds must not exceed" \
  "${SETS[@]}" --set cluster.proxyReadTimeoutSeconds=300 --set backend.shutdown.timeoutSeconds=330 --set backend.shutdown.gracePeriodSeconds=345
cl_short="$(tmpl backend-deployment.yaml --set cluster.proxyReadTimeoutSeconds=60)"
[[ "$(clsecs "$(clenv "$cl_short" Cluster__ProxyReadTimeout)")" = 60 ]] \
  && ok "(cl-4) a shorter proxy read timeout renders as hh:mm:ss" \
  || bad "(cl-4) a proxy read timeout of 60 s should render as 00:01:00"
cl_sync_off="$(tmpl backend-deployment.yaml --set cluster.checkSynchronousReplication=false)"
[[ "$(clenv "$cl_three" Cluster__CheckSynchronousReplication)" = true ]] && [[ "$(clenv "$cl_sync_off" Cluster__CheckSynchronousReplication)" = false ]] \
  && ok "(cl-5) the synchronous-replication check is on unless the deployment turns it off" \
  || bad "(cl-5) Cluster__CheckSynchronousReplication must default to true and follow checkSynchronousReplication"
refuses "(cl-5) a timing that is not a whole number of seconds is refused" "cluster.reconcileTimeoutSeconds" \
  "${SETS[@]}" --set-string cluster.reconcileTimeoutSeconds=soon

cl_ing="$(helm template rel "$CHART" "${SETS[@]}" --set ingress.enabled=true --set-string 'ingress.annotations.cert-manager\.io/cluster-issuer=le' -s templates/ingress.yaml)"
cl_main="$(doc "$cl_ing" Ingress '^rel-reeve$')"
cl_hubs="$(doc "$cl_ing" Ingress -long$)"
ann() { printf '%s\n' "$1" | grep -F "nginx.ingress.kubernetes.io/$2\"" | sed 's/^.*": *"\([^"]*\)"$/\1/'; }
if [[ "$(ann "$cl_main" proxy-next-upstream)" = "error http_503" ]] && [[ "$(ann "$cl_main" proxy-next-upstream-tries)" = 3 ]] \
  && [[ "$(ann "$cl_main" proxy-read-timeout)" = "$cl_proxy" ]] && grep -q 'path: /api$' <<<"$cl_main" \
  && ! grep -q 'path: /hubs' <<<"$cl_main" && ! grep -q 'path: /ws/workloads' <<<"$cl_main"; then
  ok "(cl-6) /api retries a 503 on another replica, never a timeout, and reads as long as the library declared"
else
  bad "(cl-6) the /api Ingress needs proxy-next-upstream 'error http_503', 3 tries and the declared read timeout, without the hub paths"
fi
if [[ "$(ann "$cl_hubs" proxy-next-upstream)" = "error http_503" ]] && [[ "$(ann "$cl_hubs" proxy-read-timeout)" -ge 3600 ]] \
  && grep -q 'path: /hubs$' <<<"$cl_hubs" && grep -q 'path: /ws/workloads$' <<<"$cl_hubs" && ! grep -q 'path: /api' <<<"$cl_hubs"; then
  ok "(cl-6) /hubs and /ws/workloads sit in a second Ingress with a long read timeout"
else
  bad "(cl-6) /hubs and /ws/workloads need their own Ingress with a read timeout of at least an hour"
fi
grep -q 'cert-manager.io/cluster-issuer' <<<"$cl_main" && grep -q 'cert-manager.io/cluster-issuer' <<<"$cl_hubs" \
  && ok "(cl-6) the operator's own annotations reach both Ingress objects" \
  || bad "(cl-6) ingress.annotations must be merged into both Ingress objects"
cl_ing_user="$(helm template rel "$CHART" "${SETS[@]}" --set ingress.enabled=true \
  --set-string 'ingress.annotations.nginx\.ingress\.kubernetes\.io/proxy-read-timeout=150' -s templates/ingress.yaml)"
[[ "$(ann "$(doc "$cl_ing_user" Ingress '^rel-reeve$')" proxy-read-timeout)" = 150 ]] \
  && ok "(cl-6) a longer read timeout the operator sets wins over the chart's" \
  || bad "(cl-6) an operator's proxy-read-timeout above the declared one must win"
refuses "(cl-6) an operator read timeout below the declared proxy read timeout is refused" "ingress.annotations nginx.ingress.kubernetes.io/proxy-read-timeout" \
  "${SETS[@]}" --set ingress.enabled=true --set-string 'ingress.annotations.nginx\.ingress\.kubernetes\.io/proxy-read-timeout='$((cl_proxy - 1))
cl_ing_short="$(helm template rel "$CHART" "${SETS[@]}" --set ingress.enabled=true --set cluster.proxyReadTimeoutSeconds=60 -s templates/ingress.yaml)"
[[ "$(ann "$(doc "$cl_ing_short" Ingress '^rel-reeve$')" proxy-read-timeout)" = 60 ]] \
  && ok "(cl-6) the /api read timeout follows cluster.proxyReadTimeoutSeconds" \
  || bad "(cl-6) the /api read timeout must equal cluster.proxyReadTimeoutSeconds"
fi

if want ask; then
echo "== (ask) the replicas' Ask relay is authenticated by default =="
ASK_NONE=(--set cluster.ask.keySource.value=)
askenv() { printf '%s\n' "$2" | grep -A1 "name: $1\$" | sed -n 's/^ *value: "\{0,1\}\([^"]*\)"\{0,1\}$/\1/p' | head -n1; }
hasenv() { grep -q "name: $1\$" <<<"$2"; }
askvol() { grep -A4 -- "- name: secret-$2\$" <<<"$1"; }

ask_default="$(helm template rel "$CHART" "${SETS[@]}" "${ASK_NONE[@]}" 2>&1)"
ask_default_backend="$(doc "$ask_default" Deployment "$K_RE_REL_BACKEND")"
if grep -qE '^  key: "[A-Za-z0-9]{64}"$' <<<"$(doc "$ask_default" Secret "$K_RE_REL_CLUSTER_ASK")" \
  && [[ "$(askenv Cluster__Redis__AskAuthenticationKey_FILE "$ask_default_backend")" = /run/reeve-secrets/cluster-ask/key ]] \
  && grep -q 'secretName: rel-reeve-cluster-ask$' <<<"$(askvol "$ask_default_backend" cluster-ask)" \
  && grep -q 'mountPath: /run/reeve-secrets/cluster-ask$' <<<"$ask_default_backend" \
  && ! hasenv Cluster__Redis__AllowNoAskAuthenticationKey "$ask_default_backend" \
  && ! hasenv Cluster__Redis__AcceptUnauthenticatedAsks "$ask_default_backend"; then
  ok "(ask) default: a generated 64-character key in rel-reeve-cluster-ask, mounted and read by the backend as a file"
else
  bad "(ask) by default the chart must generate the Ask key into rel-reeve-cluster-ask and hand it to the backend as a file"
fi
refuses "(ask) under ArgoCD with no keySource the render is refused, naming the out-of-band Secret" \
  "cannot keep a generated key across syncs" "${SETS[@]}" "${ASK_NONE[@]}" --set argocd.enabled=true
ask_argocd="$(helm template rel "$CHART" "${SETS[@]}" "${ASK_NONE[@]}" --set argocd.enabled=true \
  --set cluster.ask.keySource.existingSecret.name=rel-reeve-cluster-ask-auth --set cluster.ask.keySource.existingSecret.key=key 2>&1)"
if grep -q 'secretName: rel-reeve-cluster-ask-auth$' <<<"$(askvol "$(doc "$ask_argocd" Deployment "$K_RE_REL_BACKEND")" cluster-ask)" \
  && [[ -z "$(doc "$ask_argocd" Secret "$K_RE_REL_CLUSTER_ASK")" ]]; then
  ok "(ask) under ArgoCD an out-of-band existingSecret renders and the chart creates no key of its own"
else
  bad "(ask) under ArgoCD an existingSecret keySource must render and replace the generated Secret"
fi

ask_value_backend="$(tmpl backend-deployment.yaml)"
[[ "$(askenv Cluster__Redis__AskAuthenticationKey_FILE "$ask_value_backend")" = /run/reeve-secrets/cluster-ask/key ]] \
  && grep -q 'key: "render-modes-harness-cluster-ask-key-48-chars-xx"' <<<"$(tmpl secret.yaml)" \
  && ok "(ask) a keySource.value goes into rel-reeve-cluster-ask and is read as a file" \
  || bad "(ask) a keySource.value must be stored in rel-reeve-cluster-ask and read through the mounted file"

ask_existing="$(helm template rel "$CHART" "${SETS[@]}" "${ASK_NONE[@]}" --set cluster.ask.keySource.existingSecret.name=ask-auth --set cluster.ask.keySource.existingSecret.key=k 2>&1)"
ask_existing_vol="$(askvol "$(doc "$ask_existing" Deployment "$K_RE_REL_BACKEND")" cluster-ask)"
grep -q 'secretName: ask-auth$' <<<"$ask_existing_vol" && grep -q 'key: k$' <<<"$ask_existing_vol" \
  && [[ -z "$(doc "$ask_existing" Secret "$K_RE_REL_CLUSTER_ASK")" ]] \
  && ok "(ask) an existingSecret keySource mounts the named Secret and key" \
  || bad "(ask) an existingSecret keySource must mount ask-auth/k and render no generated Secret"
ask_existing_string="$(helm template rel "$CHART" "${SETS[@]}" "${ASK_NONE[@]}" --set cluster.ask.keySource.existingSecret=ask-auth-plain 2>&1)"
grep -q 'secretName: ask-auth-plain$' <<<"$(askvol "$(doc "$ask_existing_string" Deployment "$K_RE_REL_BACKEND")" cluster-ask)" \
  && ok "(ask) the string form of existingSecret names the Secret with the default key" \
  || bad "(ask) existingSecret as a string must name the mounted Secret"

ask_external="$(helm template rel "$CHART" "${SETS[@]}" "${ASK_NONE[@]}" --set cluster.ask.keySource.externalSecret.storeRef.name=vault --set cluster.ask.keySource.externalSecret.remoteRef.key=reeve/cluster-ask 2>&1)"
ask_external_doc="$(doc "$ask_external" ExternalSecret "$K_RE_REL_CLUSTER_ASK")"
grep -q 'key: "reeve/cluster-ask"' <<<"$ask_external_doc" && grep -q 'secretKey: key$' <<<"$ask_external_doc" \
  && grep -q 'secretName: rel-reeve-cluster-ask$' <<<"$(askvol "$(doc "$ask_external" Deployment "$K_RE_REL_BACKEND")" cluster-ask)" \
  && [[ -z "$(doc "$ask_external" Secret "$K_RE_REL_CLUSTER_ASK")" ]] \
  && ok "(ask) an externalSecret keySource renders the ExternalSecret the backend mounts" \
  || bad "(ask) an externalSecret keySource must render rel-reeve-cluster-ask as an ExternalSecret and mount it"

ask_file="$(helm template rel "$CHART" "${SETS[@]}" "${ASK_NONE[@]}" --set cluster.ask.keySource.file=/run/csi/ask-key -s templates/backend-deployment.yaml 2>&1)"
[[ "$(askenv Cluster__Redis__AskAuthenticationKey_FILE "$ask_file")" = /run/csi/ask-key ]] \
  && ! grep -q 'name: secret-cluster-ask$' <<<"$ask_file" \
  && ok "(ask) a file keySource is passed through and mounts nothing" \
  || bad "(ask) a file keySource must set the _FILE path and mount no Secret"
ask_ref="$(helm template rel "$CHART" "${SETS[@]}" "${ASK_NONE[@]}" --set cluster.ask.keySource.ref=home:reeve/cluster#ask-key -s templates/backend-deployment.yaml 2>&1)"
[[ "$(askenv Cluster__Redis__AskAuthenticationKey_REF "$ask_ref")" = 'home:reeve/cluster#ask-key' ]] \
  && ! hasenv Cluster__Redis__AskAuthenticationKey_FILE "$ask_ref" \
  && ok "(ask) a ref keySource reaches the backend as _REF" \
  || bad "(ask) a ref keySource must render Cluster__Redis__AskAuthenticationKey_REF"
refuses "(ask) two sources for the key are refused" "cluster.ask.keySource has multiple secret sources" \
  "${SETS[@]}" --set cluster.ask.keySource.file=/run/csi/ask-key

ask_rotate="$(helm template rel "$CHART" "${SETS[@]}" --set cluster.ask.previousKeySource.value=render-modes-previous-cluster-ask-key-48-chars-x 2>&1)"
ask_rotate_backend="$(doc "$ask_rotate" Deployment "$K_RE_REL_BACKEND")"
[[ "$(askenv Cluster__Redis__AskAuthenticationPreviousKey_FILE "$ask_rotate_backend")" = /run/reeve-secrets/cluster-ask-previous/key ]] \
  && grep -q 'secretName: rel-reeve-cluster-ask-previous$' <<<"$(askvol "$ask_rotate_backend" cluster-ask-previous)" \
  && grep -q 'key: "render-modes-previous-cluster-ask-key-48-chars-x"' <<<"$(doc "$ask_rotate" Secret '^rel-reeve-cluster-ask-previous$')" \
  && [[ "$(askenv Cluster__Redis__AskAuthenticationKey_FILE "$ask_rotate_backend")" = /run/reeve-secrets/cluster-ask/key ]] \
  && ok "(ask) a previousKeySource is mounted beside the key for a rotation" \
  || bad "(ask) a previousKeySource must reach the backend as Cluster__Redis__AskAuthenticationPreviousKey_FILE"

ask_intro="$(tmpl backend-deployment.yaml --set cluster.ask.acceptUnauthenticated=true)"
[[ "$(askenv Cluster__Redis__AcceptUnauthenticatedAsks "$ask_intro")" = true ]] \
  && [[ "$(askenv Cluster__Redis__AskAuthenticationKey_FILE "$ask_intro")" = /run/reeve-secrets/cluster-ask/key ]] \
  && ok "(ask) acceptUnauthenticated keeps the key and also accepts unsigned Asks during the introducing roll" \
  || bad "(ask) acceptUnauthenticated=true must render Cluster__Redis__AcceptUnauthenticatedAsks=true beside the key"

ask_open="$(helm template rel "$CHART" "${SETS[@]}" "${ASK_NONE[@]}" --set cluster.ask.allowNoKey=true 2>&1)"
ask_open_backend="$(doc "$ask_open" Deployment "$K_RE_REL_BACKEND")"
[[ "$(askenv Cluster__Redis__AllowNoAskAuthenticationKey "$ask_open_backend")" = true ]] \
  && ! grep -q 'AskAuthenticationKey_' <<<"$ask_open_backend" \
  && [[ -z "$(doc "$ask_open" Secret "$K_RE_REL_CLUSTER_ASK")" ]] \
  && ok "(ask) allowNoKey runs the relay unauthenticated, says so to the backend and generates nothing" \
  || bad "(ask) allowNoKey=true must render Cluster__Redis__AllowNoAskAuthenticationKey=true and no key"
ask_open_argocd="$(helm template rel "$CHART" "${SETS[@]}" "${ASK_NONE[@]}" --set cluster.ask.allowNoKey=true --set argocd.enabled=true 2>&1)" \
  && ok "(ask) allowNoKey also renders under ArgoCD" \
  || bad "(ask) allowNoKey must render under ArgoCD: ${ask_open_argocd:0:200}"
refuses "(ask) a previous key without a key is refused" "previousKeySource only verifies during a rotation" \
  "${SETS[@]}" "${ASK_NONE[@]}" --set cluster.ask.allowNoKey=true --set cluster.ask.previousKeySource.value=render-modes-previous-cluster-ask-key-48-chars-x
refuses "(ask) accepting unsigned Asks without a key is refused" "acceptUnauthenticated only applies while introducing" \
  "${SETS[@]}" "${ASK_NONE[@]}" --set cluster.ask.allowNoKey=true --set cluster.ask.acceptUnauthenticated=true

ask_job="$(tmpl backend-migration-job.yaml --set databaseMigration.enabled=true)"
! grep -q 'Cluster__Redis__\|cluster-ask' <<<"$ask_job" \
  && ok "(ask) the migration Job runs no relay and carries no Ask key" \
  || bad "(ask) the migration Job must not carry the Ask key"
ask_sts="$(tmpl backend-statefulset.yaml --set replicaCount=3 --set persistence.plugins.enabled=true --set persistence.plugins.mode=perReplica)"
[[ "$(askenv Cluster__Redis__AskAuthenticationKey_FILE "$ask_sts")" = /run/reeve-secrets/cluster-ask/key ]] \
  && grep -q 'secretName: release-name-reeve-cluster-ask$' <<<"$(askvol "$ask_sts" cluster-ask)" \
  && ok "(ask) the StatefulSet backend reads the same key" \
  || bad "(ask) the StatefulSet backend must mount the Ask key too"
fi

echo "== (managed) the managed configuration directory =="
mg_files='managed.files={"egress.json":{"Managed":{"Egress":{"Entries":[]}}}}'
mg_job="$(helm template rel "$CHART" "${SETS[@]}" --set-json "$mg_files" -s templates/backend-migration-job.yaml)"
grep -qi 'managed__directory\|managed-config' <<<"$mg_job" \
  && bad "(managed) the migration hook Job must not mount or name the managed directory (its ConfigMap is no hook resource)" \
  || ok "(managed) the migration hook Job neither mounts nor names the managed directory"
mg_sts="$(helm template rel "$CHART" "${SETS[@]}" --set-json "$mg_files")"
grep -q 'name: Managed__Directory' <<<"$mg_sts" && grep -q 'name: managed-config' <<<"$mg_sts" \
  && ok "(managed) the backend mounts the managed ConfigMap and names its directory" \
  || bad "(managed) the backend must mount the managed ConfigMap and set Managed__Directory"
mg_wl='managed.files={"workloads.json":{"Managed":{"WorkloadProviders":{"Manual":{"ExternalGatewayUrl":""}},"WorkloadOrchestrator":{"Provider":"manual"}}}}'
mg_wl_cm="$(helm template rel "$CHART" "${SETS[@]}" --set-json "$mg_wl" -s templates/managed-configmap.yaml)"
grep -q 'WorkloadProviders' <<<"$mg_wl_cm" && grep -q 'WorkloadOrchestrator' <<<"$mg_wl_cm" \
  && ok "(managed) the workload sections render into the managed ConfigMap" \
  || bad "(managed) the workload sections must render into the managed ConfigMap"

if want pool; then
echo "== (pool) extra plugin pools: a Deployment and a token Secret each, the proxy port, the ingress path, the policies =="
po_all="$(helm template rel "$CHART" "${SETS[@]}" "${POOL_SETS[@]}" --set networkPolicy.enabled=true --set ingress.enabled=true 2>&1)"
po_backend="$(doc "$po_all" Deployment "$K_RE_REL_BACKEND")"
po_deps="$(doc "$po_all" Deployment '-pool-')"

if [[ "$(grep -c '^kind: Deployment$' <<<"$po_deps")" -eq 2 ]]; then
  ok "(pool-1) two entries render two pool Deployments"
else
  bad "(pool-1) two entries must render two pool Deployments, found $(grep -c '^kind: Deployment$' <<<"$po_deps")"
fi

po_backend_image="$(awk '/^ +- name: backend$/ { p = 1 } p && /^ +image:/ { print $2; exit }' <<<"$po_backend")"
for po_id in edge lab; do
  po_dep="$(doc "$po_all" Deployment "pool-$po_id\$")"
  if [[ -n "$po_dep" ]] \
    && grep -qx '  replicas: 1' <<<"$po_dep" && grep -qx '    type: Recreate' <<<"$po_dep" \
    && [[ -n "$po_backend_image" ]] && grep -qxF "          image: $po_backend_image" <<<"$po_dep" \
    && grep -qxF '          command: ["dotnet", "/app/Reeve.PluginHost.dll"]' <<<"$po_dep"; then
    ok "(pool-2) pool $po_id: one replica, Recreate, the backend's image and the plugin host entrypoint"
  else
    bad "(pool-2) pool $po_id must run one replica with Recreate, the backend's image and the plugin host entrypoint"
  fi
  if poenv REEVE_POOL_ID "$po_dep" "$po_id" \
    && poenv REEVE_POOL_URL "$po_dep" 'http://rel-reeve-backend\.default\.svc:80' \
    && poenv REEVE_POOL_TOKEN_FILE "$po_dep" '/run/reeve-secrets/pool/token' \
    && poenv REEVE_POOL_FILES_DIR "$po_dep" '/var/lib/reeve'; then
    ok "(pool-3) pool $po_id: its id, the backend's URL, the token file and the files directory"
  else
    bad "(pool-3) pool $po_id must set REEVE_POOL_ID, REEVE_POOL_URL, REEVE_POOL_TOKEN_FILE and REEVE_POOL_FILES_DIR"
  fi
  if grep -qx '      automountServiceAccountToken: false' <<<"$po_dep" && ! grep -q 'serviceAccountName' <<<"$po_dep" \
    && grep -qx '      shareProcessNamespace: true' <<<"$po_dep" && grep -qx '      terminationGracePeriodSeconds: 30' <<<"$po_dep" \
    && grep -q 'readOnlyRootFilesystem: true' <<<"$po_dep"; then
    ok "(pool-4) pool $po_id: no service account token and not the backend's account, a shared process namespace, 30 s, the backend's security context"
  else
    bad "(pool-4) pool $po_id must mount no service account token, name no account, share its process namespace, end in 30 s and keep the backend's security context"
  fi
  if grep -qxF "            secretName: rel-reeve-pool-$po_id-token" <<<"$po_dep" \
    && ! grep -qE 'name: REEVE_POOL_TOKEN$' <<<"$po_dep" \
    && ! grep -qF "rpt_" <<<"$po_dep" \
    && ! grep -qF "$POOL_TOKEN_EDGE" <<<"$po_dep" && ! grep -qF "$POOL_TOKEN_LAB" <<<"$po_dep"; then
    ok "(pool-5) pool $po_id: the token comes from a Secret and is in no Deployment"
  else
    bad "(pool-5) pool $po_id must read its token from a Secret and carry no token in the Deployment"
  fi
  if grep -qx '              mountPath: /var/lib/reeve' <<<"$po_dep" && grep -qx '              mountPath: /tmp' <<<"$po_dep" \
    && [[ "$(grep -c 'emptyDir' <<<"$po_dep")" -eq 2 ]]; then
    ok "(pool-6) pool $po_id: the fetched plugin files and the temporary files each have an emptyDir"
  else
    bad "(pool-6) pool $po_id must mount an emptyDir at /var/lib/reeve and one at /tmp"
  fi
  if poenv REEVE_POOL_READY_FILE "$po_dep" '/tmp/reeve-pool-ready' \
    && [[ "$(grep -c 'name: REEVE_POOL_READY_FILE$' <<<"$po_dep")" -eq 1 ]] \
    && ! grep -q 'REEVE_POOL_READY_FILE' <<<"$po_backend"; then
    ok "(pool-21) pool $po_id: the ready file is in the pod's /tmp, and the backend does not set it"
  else
    bad "(pool-21) pool $po_id must set REEVE_POOL_READY_FILE to a file in /tmp and the backend must not set it"
  fi
  if [[ "$(grep -c 'readinessProbe:' <<<"$po_dep")" -eq 1 ]] \
    && grep -qxF "          readinessProbe:" <<<"$po_dep" \
    && grep -qxF "            exec:" <<<"$po_dep" \
    && grep -qxF "                - /bin/sh" <<<"$po_dep" && grep -qxF "                - -c" <<<"$po_dep" \
    && grep -qxF "                - '[ -f \"\$REEVE_POOL_READY_FILE\" ]'" <<<"$po_dep" \
    && grep -qxF "            failureThreshold: 1" <<<"$po_dep" \
    && ! grep -qE 'livenessProbe|startupProbe' <<<"$po_dep"; then
    ok "(pool-22) pool $po_id: readiness is the existence of the ready file, with no liveness and no startup probe"
  else
    bad "(pool-22) pool $po_id must probe readiness with /bin/sh -c '[ -f \"\$REEVE_POOL_READY_FILE\" ]' and set no other probe"
  fi
done

po_secrets="$(doc "$po_all" Secret '-pool-[a-z0-9-]+-token$')"
if [[ "$(grep -c '^kind: Secret$' <<<"$po_secrets")" -eq 2 ]] \
  && grep -qxF "  token: \"$POOL_TOKEN_EDGE\"" <<<"$(doc "$po_all" Secret 'pool-edge-token$')" \
  && grep -qxF "  token: \"$POOL_TOKEN_LAB\"" <<<"$(doc "$po_all" Secret 'pool-lab-token$')"; then
  ok "(pool-7) an entry with a token renders a Secret that holds it"
else
  bad "(pool-7) each entry with a token must render one Secret that holds it"
fi

po_ex="$(helm template rel "$CHART" "${SETS[@]}" --set pools[0].id=lab --set pools[0].existingSecret.name=reeve-pool-lab \
  --set pools[0].existingSecret.key=pool-token 2>&1)"
po_ex_dep="$(doc "$po_ex" Deployment 'pool-lab$')"
if [[ -n "$po_ex_dep" ]] && [[ -z "$(doc "$po_ex" Secret '-pool-[a-z0-9-]+-token$')" ]] \
  && grep -qxF '            secretName: reeve-pool-lab' <<<"$po_ex_dep" && grep -qxF '              - key: pool-token' <<<"$po_ex_dep"; then
  ok "(pool-8) an entry with existingSecret renders no Secret and mounts the one named"
else
  bad "(pool-8) an entry with existingSecret must render no Secret and mount the Secret and key it names"
fi

po_default="$(helm template rel "$CHART" "${SETS[@]}" --set networkPolicy.enabled=true --set ingress.enabled=true 2>&1)"
if ! grep -q 'plugin-pool' <<<"$po_default" && ! grep -q 'pool-egress' <<<"$po_default" \
  && ! grep -q '0\.0\.0\.0' <<<"$(grep -A1 'Plugins__Pools__EgressProxy' <<<"$po_default")"; then
  ok "(pool-9) without pools nothing of a pool renders: no Deployment, Secret, Service port or proxy on every address"
else
  bad "(pool-9) without pools the chart must render no pool Deployment or Secret, no Service port and no proxy on every address"
fi
po_default_child="$(helm template rel "$CHART" "${SETS[@]}" --set defaultPool.mode=child --set networkPolicy.enabled=true --set ingress.enabled=true 2>&1)"
if ! grep -q 'plugin-pool' <<<"$po_default_child" && ! grep -q 'Plugins__Pools__' <<<"$po_default_child" \
  && ! grep -q 'pool-egress' <<<"$po_default_child"; then
  ok "(pool-9) without pools and with the default pool a child nothing of a pool renders, no backend variable included"
else
  bad "(pool-9) without pools and with defaultPool.mode=child the chart must render nothing of a pool"
fi

if poenv Plugins__Pools__EgressProxy__ListenAddress "$po_backend" '0\.0\.0\.0' \
  && poenv Plugins__Pools__EgressProxy__Port "$po_backend" 1080 \
  && poenv Plugins__Pools__EgressProxy__AdvertisedHost "$po_backend" '\$\(REEVE_POD_IP\)'; then
  ok "(pool-10) with pools the backend listens for the proxy on every address, on 1080, advertised as its own pod address"
else
  bad "(pool-10) with pools the backend must set the egress proxy's address, port and advertised host"
fi
po_child="$(doc "$(helm template rel "$CHART" "${SETS[@]}" "${POOL_SETS[@]}" --set defaultPool.mode=child 2>&1)" Deployment "$K_RE_REL_BACKEND")"
if poenv Plugins__Pools__EgressProxy__ListenAddress "$po_child" '0\.0\.0\.0' \
  && poenv Plugins__Pools__EgressProxy__Port "$po_child" 1080 \
  && poenv Plugins__Pools__EgressProxy__AdvertisedHost "$po_child" 'rel-reeve-backend' \
  && ! grep -q 'Plugins__Pools__Default__' <<<"$po_child"; then
  ok "(pool-10) with pools and the default pool a child the backend advertises its Service"
else
  bad "(pool-10) with pools and defaultPool.mode=child the backend must advertise its Service and set no default pool variable"
fi
po_svc="$(doc "$po_all" Service "$K_RE_REL_BACKEND")"
if grep -qx '    - port: 1080' <<<"$po_svc" && grep -qx '      targetPort: 1080' <<<"$po_svc" \
  && [[ "$(grep -c 'targetPort:' <<<"$po_svc")" -eq 2 ]]; then
  ok "(pool-11) the backend Service carries the proxy port with the same number as its target port"
else
  bad "(pool-11) the backend Service must carry the proxy port, targeting the same number"
fi
po_port="$(helm template rel "$CHART" "${SETS[@]}" "${POOL_SETS[@]}" --set networkPolicy.enabled=true --set backend.poolEgressProxy.port=3128 2>&1)"
if poenv Plugins__Pools__EgressProxy__Port "$(doc "$po_port" Deployment "$K_RE_REL_BACKEND")" 3128 \
  && grep -qx '    - port: 3128' <<<"$(doc "$po_port" Service "$K_RE_REL_BACKEND")" \
  && grep -qx '          port: 3128' <<<"$(doc "$po_port" NetworkPolicy 'rel-reeve-pool$')"; then
  ok "(pool-12) backend.poolEgressProxy.port moves the backend variable, the Service port and the policy"
else
  bad "(pool-12) backend.poolEgressProxy.port must move the backend variable, the Service port and the policy"
fi

po_ing="$(helm template rel "$CHART" "${SETS[@]}" --set ingress.enabled=true -s templates/ingress.yaml 2>&1)"
po_long="$(doc "$po_ing" Ingress 'rel-reeve-long$')"
po_short="$(doc "$po_ing" Ingress 'rel-reeve$')"
if grep -qx '          - path: /ws/pools' <<<"$po_long" \
  && grep -q 'name: rel-reeve-backend' <<<"$(awk '/- path: \/ws\/pools$/ { p = 1; next } p && /- path:/ { exit } p' <<<"$po_long")" \
  && ! grep -q '/ws/pools' <<<"$po_short"; then
  ok "(pool-13) /ws/pools is in the long Ingress, to the backend, and not in the ordinary one"
else
  bad "(pool-13) /ws/pools must be in the long Ingress to the backend and not in the ordinary one"
fi

po_np="$(helm template rel "$CHART" "${SETS[@]}" "${POOL_SETS[@]}" --set networkPolicy.enabled=true 2>&1)"
po_be_np="$(doc "$po_np" NetworkPolicy 'rel-reeve$')"
po_rule="$(awk '
  /^  ingress:/ { p = 1; next }
  /^  egress:/ { p = 0 }
  p && /^    - from:/ { if (r ~ /plugin-pool/) printf "%s", r; r = "" }
  p { r = r $0 "\n" }
  END { if (r ~ /plugin-pool/) printf "%s", r }
' <<<"$po_be_np")"
if [[ -n "$po_rule" ]] && grep -qx '          port: 8080' <<<"$po_rule" && grep -qx '          port: 1080' <<<"$po_rule" \
  && [[ "$(grep -c 'port:' <<<"$po_rule")" -eq 2 ]] \
  && [[ "$(npcomponents "$po_be_np" | sort | tr '\n' ',')" = "backend,db-migration," ]]; then
  ok "(pool-14) the backend's policy admits the pool pods on 8080 and the proxy port, and still selects only the backend and the migration Job"
else
  bad "(pool-14) the backend's policy must admit the pool pods on 8080 and the proxy port and nothing more"
fi

po_pol="$(doc "$po_np" NetworkPolicy 'rel-reeve-pool$')"
po_pod="$(doc "$(helm template rel "$CHART" "${SETS[@]}" "${POOL_SETS[@]}" -s templates/pool-deployment.yaml 2>&1)" Deployment 'pool-edge$')"
po_sel="$(awk '/^  podSelector:/ { p = 1; next } p && /^  [^ ]/ { exit } p && /^      [a-z]/ { sub(/^ +/, ""); print }' <<<"$po_pol")"
po_labels="$(podlabels "$po_pod")"
po_sel_ok=1
while IFS= read -r po_pair; do grep -qxF "$po_pair" <<<"$po_labels" || po_sel_ok=0; done <<<"$po_sel"
if [[ -n "$po_pol" ]] && [[ "$po_sel_ok" -eq 1 ]] && grep -qx 'app.kubernetes.io/component: plugin-pool' <<<"$po_sel" \
  && [[ "$(sed -n '/^  policyTypes:/,/^  egress:/p' <<<"$po_pol" | grep -c '^    - ')" -eq 2 ]] \
  && ! grep -q '^  ingress:' <<<"$po_pol" \
  && [[ "$(grep -c '^    - to:' <<<"$po_pol")" -eq 2 ]] \
  && egressselects "$po_pol" 1080 "$po_backend" \
  && grep -q 'kubernetes.io/metadata.name: kube-system' <<<"$po_pol" \
  && ! grep -q 'ipBlock' <<<"$po_pol"; then
  ok "(pool-15) the pool pods have a policy of their own: egress to the backend and to DNS, no ingress"
else
  bad "(pool-15) the pool pods must have a policy selecting them by their component with egress to the backend's ports and to DNS only and no ingress"
fi
if empty "$(doc "$(helm template rel "$CHART" "${SETS[@]}" "${POOL_SETS[@]}" 2>&1)" NetworkPolicy 'rel-reeve-pool$')" \
  && ! grep -q 'plugin-pool' <<<"$(helm template rel "$CHART" "${SETS[@]}" --set networkPolicy.enabled=true -s templates/networkpolicy.yaml 2>&1)"; then
  ok "(pool-16) no pool policy and no backend rule without networkPolicy.enabled or without pools"
else
  bad "(pool-16) the pool policy and the backend's rule must render only with networkPolicy.enabled and pools"
fi

poolrefuses() {
  local label="$1" needle="$2"; shift 2
  local out rc=0
  out="$(helm template rel "$CHART" "${SETS[@]}" "$@" 2>&1)" || rc=$?
  if [[ "$rc" -eq 0 ]]; then
    bad "$label (it rendered instead of refusing)"
  elif printf '%s\n' "$out" | grep -qiF -- "$needle"; then
    ok "$label"
  else
    bad "$label (refused with another text)"
  fi
}
poolrefuses "(pool-17) an id that is not a pool id is refused" "must be a quoted string of 1 to 63 characters" \
  --set 'pools[0].id=Not_A_Pool' --set "$K_POOL_TOKEN_PLACEHOLDER"
poolrefuses "(pool-17) the id default is refused" "that id is the default pool, which runs as a sidecar" \
  --set 'pools[0].id=default' --set "$K_POOL_TOKEN_PLACEHOLDER"
poolrefuses "(pool-17) a duplicate id is refused" "is listed twice" \
  --set "$K_POOL_ID_EDGE" --set "$K_POOL_TOKEN_PLACEHOLDER" --set 'pools[1].id=edge' --set 'pools[1].token=placeholder'
poolrefuses "(pool-17) token and existingSecret together are refused" "exactly one of token and existingSecret" \
  --set "$K_POOL_ID_EDGE" --set "$K_POOL_TOKEN_PLACEHOLDER" \
  --set 'pools[0].existingSecret.name=pool-edge' --set 'pools[0].existingSecret.key=token'
poolrefuses "(pool-17) neither token nor existingSecret is refused" "exactly one of token and existingSecret" \
  --set "$K_POOL_ID_EDGE"
poolrefuses "(pool-17) an existingSecret without a key is refused" "existingSecret must be a map" \
  --set "$K_POOL_ID_EDGE" --set 'pools[0].existingSecret.name=pool-edge'
poolrefuses "(pool-17) pools with several replicas are refused" "clustered backend" \
  "${POOL_SETS[@]}" --set replicaCount=2
poolrefuses "(pool-17) pools that are not a list are refused" "pools must be a list" \
  --set 'pools=edge'
poolrefuses "(pool-17) an entry that is not a map is refused" "must be a map" \
  --set 'pools[0]=edge'
poolrefuses "(pool-17) a token that is not a string is refused" "token must be a string" \
  --set "$K_POOL_ID_EDGE" --set 'pools[0].token=12345'
poolrefuses "(pool-17) an id that ends with a hyphen is refused" "must begin and end with a letter or digit" \
  --set 'pools[0].id=edge-' --set "$K_POOL_TOKEN_PLACEHOLDER"
poolrefuses "(pool-17) an id that begins with a hyphen is refused" "must begin and end with a letter or digit" \
  --set 'pools[0].id=-edge' --set "$K_POOL_TOKEN_PLACEHOLDER"
poolrefuses "(pool-17) an id that makes a name over 63 characters is refused" "more than 63 characters" \
  --set 'pools[0].id=a123456789a123456789a123456789a123456789a123456789a1234567' --set "$K_POOL_TOKEN_PLACEHOLDER"
poolrefuses "(pool-17) pools with coordination.clustered are refused" "clustered backend" \
  "${POOL_SETS[@]}" --set coordination.clustered=true
poolrefuses "(pool-17) the proxy on the backend's HTTP port is refused" "must not be 8080" \
  "${POOL_SETS[@]}" --set backend.poolEgressProxy.port=8080
poolrefuses "(pool-17) the proxy on the Service's port is refused" "must not equal service.backend.port" \
  "${POOL_SETS[@]}" --set backend.poolEgressProxy.port=80
poolrefuses "(pool-17) the proxy on a moved Service port is refused" "must not equal service.backend.port" \
  "${POOL_SETS[@]}" --set service.backend.port=1080
po_rot_a="$(helm template rel "$CHART" "${SETS[@]}" "${POOL_SETS[@]}" 2>&1)"
po_rot_b="$(helm template rel "$CHART" "${SETS[@]}" "${POOL_SETS[@]}" --set 'pools[0].token=rpt_NewTokenForTheRotationTest0123456789-_abcdefgh' 2>&1)"
po_rot_stamp() { doc "$1" Deployment "pool-$2\$" | grep -E '^ +checksum/pool-token: [0-9a-f]{64}$' | tr -d ' '; }
po_rot_edge_a="$(po_rot_stamp "$po_rot_a" edge)"
po_rot_edge_b="$(po_rot_stamp "$po_rot_b" edge)"
if [[ -n "$po_rot_edge_a" && -n "$po_rot_edge_b" && "$po_rot_edge_a" != "$po_rot_edge_b" ]] \
  && [[ -n "$(po_rot_stamp "$po_rot_a" lab)" && "$(po_rot_stamp "$po_rot_a" lab)" == "$(po_rot_stamp "$po_rot_b" lab)" ]] \
  && [[ "$(grep -c 'rpt_' <<<"$(doc "$po_rot_b" Deployment '-pool-')")" -eq 0 ]]; then
  ok "(pool-20) a new token changes the pod template of its pool only, and no token is in a Deployment"
else
  bad "(pool-20) a new token must change the pod template's checksum of its pool alone and no token may be in a Deployment"
fi
po_rot_token_digest="$(printf %s "$POOL_TOKEN_EDGE" | sha256sum | cut -d' ' -f1)"
if [[ -n "$po_rot_edge_a" && "${po_rot_edge_a#checksum/pool-token:}" != "$po_rot_token_digest" ]] \
  && [[ "$(grep -c -F "$po_rot_token_digest" <<<"$po_rot_a")" -eq 0 ]]; then
  ok "(pool-20) no rendered object carries the digest of a token"
else
  bad "(pool-20) no rendered object may carry the digest of a token"
fi
po_rot_ex="$(helm template rel "$CHART" "${SETS[@]}" --set 'pools[0].id=lab' --set 'pools[0].existingSecret.name=reeve-pool-lab' \
  --set 'pools[0].existingSecret.key=pool-token' 2>&1)"
if [[ -n "$(doc "$po_rot_ex" Deployment 'pool-lab$')" ]] && [[ "$(grep -c 'checksum/pool-token' <<<"$po_rot_ex")" -eq 0 ]]; then
  ok "(pool-20) an existingSecret entry carries no token checksum"
else
  bad "(pool-20) an existingSecret entry must carry no token checksum"
fi
if helm template rel "$CHART" "${SETS[@]}" --set defaultPool.mode=child --set backend.poolEgressProxy.port=8080 >/dev/null 2>&1; then
  ok "(pool-18) the proxy port is checked only when pools are set or the default pool is a sidecar"
else
  bad "(pool-18) a proxy port must not stop a render that sets no pools and runs the default pool as a child"
fi

if po_pkg="$(sh "$CHART/../package-chart.sh" v0.0.1 "$TMP/pool-package" 2>/dev/null)" && [[ -f "$po_pkg" ]]; then
  ok "(pool-19) package-chart.sh still finds its three empty image tags and packages the chart"
else
  bad "(pool-19) package-chart.sh must still find the three empty image tags"
fi
fi

if want dp; then
echo "== (dp) the default pool: a sidecar of the backend pod, its token, its loop, its egress and its refusals =="
dp_all="$(helm template rel "$CHART" "${SETS[@]}" --set networkPolicy.enabled=true 2>&1)"
dp_pod="$(doc "$dp_all" Deployment "$K_RE_REL_BACKEND")"
dp_init="$(awk '/^      containers:/ { exit } { print }' <<<"$dp_pod")"
dp_main="$(awk '/^      containers:/ { p = 1 } /^      volumes:/ { p = 0 } p' <<<"$dp_pod")"
dp_vols="$(awk '/^      volumes:/ { p = 1 } p' <<<"$dp_pod")"
dp_side="$(initc "$dp_pod" default-pool)"
dp_mount() { awk -v n="$2" '$1 == "-" && $2 == "name:" && $3 == n { getline; print $2; exit }' <<<"$1"; }
dp_volume() { awk -v n="$2" '$1 == "-" && $2 == "name:" { on = ($3 == n) } /^      [a-z]/ && !/^      volumes:/ { on = 0 } on' <<<"$1"; }

if [[ -n "$dp_side" ]] && grep -qx '        - name: default-pool' <<<"$dp_init" && grep -qx '          restartPolicy: Always' <<<"$dp_side" \
  && ! grep -qx '        - name: default-pool' <<<"$dp_main" && [[ "$(grep -c 'name: default-pool$' <<<"$dp_pod")" -eq 1 ]]; then
  ok "(dp-1) by default the default pool is a native sidecar: an init container with restartPolicy Always, not a regular container"
else
  bad "(dp-1) by default the default pool must be an entry of initContainers with restartPolicy Always and no regular container"
fi
if ! grep -qE 'readinessProbe|livenessProbe|startupProbe|REEVE_POOL_READY_FILE' <<<"$dp_side" \
  && grep -qx '            requests:' <<<"$dp_side" && ! grep -q 'limits:' <<<"$dp_side"; then
  ok "(dp-1) the sidecar has no probe and no ready file, a resource request and no limit"
else
  bad "(dp-1) the sidecar must set no probe and no ready file, and a resource request without a limit"
fi
if poenv Plugins__Pools__Default__Launch "$dp_main" None \
  && poenv Plugins__Pools__Default__Token_FILE "$dp_main" '/run/reeve-secrets/default-pool/token' \
  && [[ "$(dp_mount "$dp_main" default-pool-token)" = "/run/reeve-secrets/default-pool" ]] \
  && poenv REEVE_POOL_TOKEN_FILE "$dp_side" '/run/reeve-secrets/pool/token' \
  && [[ "$(dp_mount "$dp_side" default-pool-token)" = "/run/reeve-secrets/pool" ]] \
  && poenv REEVE_POOL_ID "$dp_side" default && poenv REEVE_POOL_URL "$dp_side" 'http://127\.0\.0\.1:8080' \
  && ! grep -qE 'name: REEVE_POOL_TOKEN$' <<<"$dp_side"; then
  ok "(dp-2) the backend does not launch the pool and reads the token file, and the sidecar dials the pod's loopback with the same file from the same volume"
else
  bad "(dp-2) the backend must set Launch=None and Token_FILE, and the sidecar its id, the loopback URL and the token file of the same volume"
fi
dp_tokvol="$(dp_volume "$dp_vols" default-pool-token)"
if [[ "$(grep -c -- '- key:' <<<"$dp_tokvol")" -eq 1 ]] && grep -qx '                path: token' <<<"$dp_tokvol" \
  && grep -qxF '            secretName: rel-reeve-default-pool-token' <<<"$dp_tokvol" \
  && [[ "$(grep -c 'name: default-pool-token$' <<<"$dp_pod")" -eq 3 ]] \
  && ! grep -qF "$DEFAULT_POOL_TOKEN" <<<"$dp_pod"; then
  ok "(dp-2) the token volume holds one key, is mounted by the backend container and the sidecar only, and no token is in the Deployment"
else
  bad "(dp-2) the token volume must hold the one key, be mounted by the backend and the sidecar alone and carry no token in the Deployment"
fi
dp_paths="$(awk '/^          volumeMounts:/ { p = 1; next } p && $1 == "mountPath:" { print $2 } p && /^          [a-z]/ { p = 0 }' <<<"$dp_side" | sort | tr '\n' ' ')"
dp_extra="$(initc "$(doc "$(helm template rel "$CHART" "${SETS[@]}" --set persistence.plugins.enabled=true --set persistence.plugins.mode=ephemeral \
  --set-json 'backend.extraVolumes=[{"name":"operator-files","emptyDir":{}}]' --set-json 'backend.extraVolumeMounts=[{"name":"operator-files","mountPath":"/operator","readOnly":true}]' 2>&1)" Deployment "$K_RE_REL_BACKEND")" default-pool)"
dp_extra_paths="$(awk '/^          volumeMounts:/ { p = 1; next } p && $1 == "mountPath:" { print $2 } p && /^          [a-z]/ { p = 0 }' <<<"$dp_extra" | sort | tr '\n' ' ')"
if [[ "$dp_paths" = "/run/reeve-secrets/pool /tmp /var/lib/reeve " ]] && [[ "$dp_extra_paths" = "$dp_paths" ]] \
  && grep -q 'emptyDir' <<<"$(dp_volume "$dp_vols" default-pool-files)" && grep -q 'sizeLimit: 1Gi' <<<"$(dp_volume "$dp_vols" default-pool-tmp)"; then
  ok "(dp-3) the sidecar mounts its token, a files directory and /tmp of its own and none of the backend's volumes, with plugin storage and extra volumes set"
else
  bad "(dp-3) the sidecar must mount only its token, its own files emptyDir and its own /tmp emptyDir (got '$dp_paths' and '$dp_extra_paths')"
fi

dp_child="$(doc "$(helm template rel "$CHART" "${SETS[@]}" --set defaultPool.mode=child 2>&1)" Deployment "$K_RE_REL_BACKEND")"
dp_child_all="$(helm template rel "$CHART" "${SETS[@]}" --set defaultPool.mode=child 2>&1)"
if [[ -n "$dp_child" ]] && ! grep -q 'default-pool' <<<"$dp_child" && ! grep -q 'Plugins__Pools__' <<<"$dp_child" \
  && ! grep -q 'restartPolicy: Always' <<<"$dp_child" \
  && empty "$(doc "$dp_child_all" Secret 'default-pool-token$')"; then
  ok "(dp-4) defaultPool.mode=child renders no sidecar, no default pool volume or Secret and no Plugins__Pools__Default__ or egress variable"
else
  bad "(dp-4) defaultPool.mode=child must render no sidecar, no default pool volume or Secret and no Plugins__Pools__ variable"
fi

dp_cl="$(doc "$(helm template rel "$CHART" "${SETS[@]}" --set replicaCount=2 2>&1)" Deployment "$K_RE_REL_BACKEND")"
dp_cl2="$(doc "$(helm template rel "$CHART" "${SETS[@]}" --set coordination.clustered=true 2>&1)" Deployment "$K_RE_REL_BACKEND")"
if [[ -n "$dp_cl" ]] && [[ -n "$dp_cl2" ]] && ! grep -q 'default-pool' <<<"$dp_cl$dp_cl2" && ! grep -q 'Plugins__Pools__' <<<"$dp_cl$dp_cl2" \
  && poenv Coordination__Clustered "$dp_cl" true; then
  ok "(dp-5) a clustered backend, by replicas or by coordination.clustered, gets the child and no sidecar"
else
  bad "(dp-5) a clustered backend must render the default pool as a child, with no sidecar and no Plugins__Pools__ variable"
fi
refuses "(dp-5) a clustered backend refuses the sidecar by name" "launches its own default pool on every replica" \
  "${SETS[@]}" --set replicaCount=2 --set defaultPool.mode=sidecar
refuses "(dp-5) coordination.clustered refuses the sidecar by name" "defaultPool.mode=sidecar cannot be combined with a clustered backend" \
  "${SETS[@]}" --set coordination.clustered=true --set defaultPool.mode=sidecar
dp_two="$(helm template rel "$CHART" "${SETS[@]}" --set replicaCount=2 --set coordination.clustered=false 2>&1)"
dp_two_pod="$(doc "$dp_two" Deployment "$K_RE_REL_BACKEND")"
if grep -qx '        - name: default-pool' <<<"$dp_two_pod" && grep -qx '  replicas: 2' <<<"$dp_two_pod" && poenv Plugins__Pools__Default__Launch "$dp_two_pod" None; then
  ok "(dp-5) replicaCount=2 with coordination.clustered=false renders the sidecar in the pod every replica runs"
else
  bad "(dp-5) replicaCount=2 with coordination.clustered=false must render the sidecar"
fi
refuses "(dp-5) a value that is not a mode is refused" "defaultPool.mode=\"both\" is invalid" "${SETS[@]}" --set defaultPool.mode=both

dp_free=(--set "defaultPool.tokenSource.value=")
refuses "(dp-6) argocd.enabled with no token source is refused and names the token source" "defaultPool.tokenSource to value, existingSecret or externalSecret" \
  "${SETS[@]}" "${dp_free[@]}" --set argocd.enabled=true
refuses "(dp-6) argocd.enabled with no token source is refused and names the child" "or set defaultPool.mode=child" \
  "${SETS[@]}" "${dp_free[@]}" --set argocd.enabled=true
dp_argo_ex="$(helm template rel "$CHART" "${SETS[@]}" "${dp_free[@]}" --set argocd.enabled=true --set defaultPool.tokenSource.existingSecret.name=operator-pool --set defaultPool.tokenSource.existingSecret.key=pool-token 2>&1)"
dp_argo_child="$(helm template rel "$CHART" "${SETS[@]}" "${dp_free[@]}" --set argocd.enabled=true --set defaultPool.mode=child 2>&1)"
if grep -qxF '            secretName: operator-pool' <<<"$dp_argo_ex" && grep -qxF '              - key: pool-token' <<<"$dp_argo_ex" \
  && empty "$(doc "$dp_argo_ex" Secret 'default-pool-token$')" \
  && [[ -n "$(doc "$dp_argo_child" Deployment "$K_RE_REL_BACKEND")" ]] && ! grep -q 'default-pool' <<<"$dp_argo_child"; then
  ok "(dp-6) under argocd.enabled an existingSecret token renders and so does the child"
else
  bad "(dp-6) under argocd.enabled an existingSecret token and defaultPool.mode=child must render"
fi
refuses "(dp-7) a file token source is refused with the reason" "no provider for a ref and no access to the backend's hostSecretMounts" \
  "${SETS[@]}" "${dp_free[@]}" --set defaultPool.tokenSource.file=/run/token
refuses "(dp-7) a ref token source is refused with the reason" "does not support file or ref" \
  "${SETS[@]}" "${dp_free[@]}" --set defaultPool.tokenSource.ref=vault:reeve/pool#token
refuses "(dp-7) two token sources are refused" "defaultPool.tokenSource has multiple secret sources set" \
  "${SETS[@]}" --set defaultPool.tokenSource.existingSecret.name=operator-pool --set defaultPool.tokenSource.existingSecret.key=pool-token

dp_gen="$(helm template rel "$CHART" "${SETS[@]}" "${dp_free[@]}" 2>&1)"
dp_gen_secret="$(doc "$dp_gen" Secret 'default-pool-token$')"
dp_gen_token="$(sed -n 's/^  token: "\(.*\)"$/\1/p' <<<"$dp_gen_secret")"
if [[ "$dp_gen_token" =~ ^rpt_[A-Za-z0-9]{43}$ ]] && [[ "$(grep -c -F "$dp_gen_token" <<<"$dp_gen")" -eq 1 ]]; then
  ok "(dp-8) with no token source the chart generates rpt_ and 43 characters into <fullname>-default-pool-token, and the token is in that Secret alone"
else
  bad "(dp-8) the generated token must be rpt_ and 43 letters or digits, in the <fullname>-default-pool-token Secret alone (got '${dp_gen_token:0:8}')"
fi
dp_val_secret="$(doc "$dp_all" Secret 'default-pool-token$')"
if grep -qxF "  token: \"$DEFAULT_POOL_TOKEN\"" <<<"$dp_val_secret" && [[ "$(grep -c -F "$DEFAULT_POOL_TOKEN" <<<"$dp_all")" -eq 1 ]]; then
  ok "(dp-8) a value token renders a Secret that holds it and no other object does"
else
  bad "(dp-8) a value token must be in the <fullname>-default-pool-token Secret alone"
fi
dp_ex="$(helm template rel "$CHART" "${SETS[@]}" "${dp_free[@]}" --set defaultPool.tokenSource.existingSecret.name=operator-pool --set defaultPool.tokenSource.existingSecret.key=pool-token 2>&1)"
if empty "$(doc "$dp_ex" Secret 'default-pool-token$')" && grep -qxF '            secretName: operator-pool' <<<"$dp_ex" && grep -qxF '              - key: pool-token' <<<"$dp_ex" \
  && grep -qxF '                path: token' <<<"$dp_ex"; then
  ok "(dp-8) an existingSecret token renders no Secret and mounts the Secret and key named, as the file token"
else
  bad "(dp-8) an existingSecret token must render no Secret and mount the Secret and key it names"
fi
dp_es="$(helm template rel "$CHART" "${SETS[@]}" "${dp_free[@]}" --set defaultPool.tokenSource.externalSecret.storeRef.name=store --set defaultPool.tokenSource.externalSecret.remoteRef.key=reeve/default-pool 2>&1)"
dp_es_doc="$(doc "$dp_es" ExternalSecret 'default-pool-token$')"
if [[ -n "$dp_es_doc" ]] && grep -qx '    - secretKey: token' <<<"$dp_es_doc" && grep -qx '    name: rel-reeve-default-pool-token' <<<"$dp_es_doc" \
  && empty "$(doc "$dp_es" Secret 'default-pool-token$')" && grep -qxF '            secretName: rel-reeve-default-pool-token' <<<"$dp_es"; then
  ok "(dp-8) an externalSecret token renders an ExternalSecret into <fullname>-default-pool-token and no Secret"
else
  bad "(dp-8) an externalSecret token must render an ExternalSecret for <fullname>-default-pool-token and no Secret"
fi
dp_sum() { doc "$1" Deployment "$K_RE_REL_BACKEND" | grep -E '^ +checksum/secret: [0-9a-f]{64}$' | tr -d ' '; }
dp_sum_a="$(dp_sum "$dp_all")"
dp_sum_b="$(dp_sum "$(helm template rel "$CHART" "${SETS[@]}" --set 'defaultPool.tokenSource.value=rpt_AnotherTokenForTheRotationTest0123456789-_a' 2>&1)")"
dp_sum_c="$(dp_sum "$(helm template rel "$CHART" "${SETS[@]}" 2>&1)")"
if [[ -n "$dp_sum_a" && -n "$dp_sum_b" && "$dp_sum_a" != "$dp_sum_b" && "$dp_sum_a" = "$dp_sum_c" ]]; then
  ok "(dp-8) a new token changes the pod template's checksum, so the pod restarts, and the same token does not"
else
  bad "(dp-8) a new default pool token must change checksum/secret of the backend pod and the same token must not"
fi

dp_main_nomount="$(grep -c 'mountPath: /var/run/secrets/kubernetes.io/serviceaccount' <<<"$dp_main")"
dp_proj="$(dp_volume "$dp_vols" kube-api-access)"
if grep -qx '      automountServiceAccountToken: false' <<<"$dp_pod" && [[ "$dp_main_nomount" -eq 1 ]] \
  && ! grep -q 'serviceaccount' <<<"$dp_init" && ! grep -q 'kube-api-access' <<<"$dp_init" \
  && [[ "$(grep -c 'name: kube-api-access$' <<<"$dp_pod")" -eq 2 ]] \
  && grep -qx '                  path: token' <<<"$dp_proj" && grep -qx '                  name: kube-root-ca.crt' <<<"$dp_proj" \
  && grep -qx '                      path: ca.crt' <<<"$dp_proj" && grep -qx '                    - path: namespace' <<<"$dp_proj" \
  && grep -qx '                        fieldPath: metadata.namespace' <<<"$dp_proj" && grep -qx '              - serviceAccountToken:' <<<"$dp_proj" \
  && [[ "$(grep -c -E '^              - (serviceAccountToken|configMap|downwardAPI):$' <<<"$dp_proj")" -eq 3 ]] \
  && ! grep -q 'shareProcessNamespace' <<<"$dp_pod"; then
  ok "(dp-9) the pod mounts no account token itself: only the backend container mounts a projected token, ca.crt and namespace, and the pod shares no process namespace"
else
  bad "(dp-9) automount must be off and only the backend container may mount the projected serviceAccountToken, kube-root-ca.crt and namespace, with no shared process namespace"
fi
if grep -qx '      automountServiceAccountToken: false' <<<"$dp_child" && [[ "$(grep -c 'mountPath: /var/run/secrets/kubernetes.io/serviceaccount' <<<"$dp_child")" -eq 1 ]]; then
  ok "(dp-9) with the default pool a child the pod has the same shape: no automount and the backend container's projected token"
else
  bad "(dp-9) with defaultPool.mode=child the pod must also set no automount and project the token into the backend container"
fi

if poenv Plugins__Pools__EgressProxy__ListenAddress "$dp_main" '127\.0\.0\.1' && poenv Plugins__Pools__EgressProxy__Port "$dp_main" 1080 \
  && poenv Plugins__Pools__EgressProxy__AdvertisedHost "$dp_main" '127\.0\.0\.1' \
  && ! grep -q 'pool-egress' <<<"$dp_all" && ! grep -q 'port: 1080' <<<"$dp_all"; then
  ok "(dp-10) without pools the proxy listens and is advertised on the loopback address, with no Service port and no policy rule"
else
  bad "(dp-10) without pools the proxy must be on 127.0.0.1 alone, with no Service port and no policy rule"
fi
dp_po="$(helm template rel "$CHART" "${SETS[@]}" "${POOL_SETS[@]}" --set networkPolicy.enabled=true 2>&1)"
dp_po_pod="$(doc "$dp_po" Deployment "$K_RE_REL_BACKEND")"
dp_po_np="$(doc "$dp_po" NetworkPolicy 'rel-reeve$')"
dp_ip_line="$(grep -n 'name: REEVE_POD_IP$' <<<"$dp_po_pod" | cut -d: -f1)"
dp_host_line="$(grep -n 'name: Plugins__Pools__EgressProxy__AdvertisedHost$' <<<"$dp_po_pod" | cut -d: -f1)"
dp_in_rule="$(awk '
  /^  ingress:/ { p = 1; next }
  /^  egress:/ { p = 0 }
  p && /^    - from:/ { if (r ~ /component: backend/) printf "%s", r; r = "" }
  p { r = r $0 "\n" }
  END { if (r ~ /component: backend/) printf "%s", r }
' <<<"$dp_po_np")"
if [[ "$(grep -c 'name: REEVE_POD_IP$' <<<"$dp_po_pod")" -eq 1 ]] && [[ -n "$dp_ip_line" && -n "$dp_host_line" && "$dp_ip_line" -lt "$dp_host_line" ]] \
  && poenv Plugins__Pools__EgressProxy__ListenAddress "$dp_po_pod" '0\.0\.0\.0' \
  && poenv Plugins__Pools__EgressProxy__AdvertisedHost "$dp_po_pod" '\$\(REEVE_POD_IP\)' \
  && grep -qE '^ +fieldPath: status.podIP$' <<<"$dp_po_pod"; then
  ok "(dp-10) with pools the proxy listens on every address and is advertised as the pod's own address, which is defined once, before it"
else
  bad "(dp-10) with pools the proxy must be advertised as \$(REEVE_POD_IP), defined once and before the egress variables"
fi
if [[ -n "$dp_in_rule" ]] && grep -qx '          port: 1080' <<<"$dp_in_rule" && [[ "$(grep -c 'port:' <<<"$dp_in_rule")" -eq 1 ]] \
  && egressselects "$dp_po_np" 1080 "$dp_po_pod" \
  && [[ "$(grep -c -x '          port: 1080' <<<"$dp_po_np")" -ge 3 ]]; then
  ok "(dp-10) with pools the backend's policy gains an ingress rule and an egress rule for the backend pods on the proxy port"
else
  bad "(dp-10) with pools the backend's policy must admit and allow the backend pods on the proxy port"
fi
dp_media="$(helm template rel "$CHART" "${SETS[@]}" --set cameras.mediaPlane.enabled=true --set cameras.mediaPlane.auth.passwordSource.value=SafePass1 --set cameras.mediaPlane.ingest.enabled=true --set cameras.mediaPlane.ingest.secretSource.value=IngestValueSource-21 2>&1)"
dp_media_pod="$(doc "$dp_media" Deployment "$K_RE_REL_BACKEND")"
if [[ "$(grep -c 'name: REEVE_POD_IP$' <<<"$dp_media_pod")" -eq 1 ]] && poenv Cameras__MediaPlane__IngestAddress "$dp_media_pod" 'http://\$\(REEVE_POD_IP\):8080/' \
  && [[ "$(grep -n 'name: REEVE_POD_IP$' <<<"$dp_media_pod" | cut -d: -f1)" -lt "$(grep -n 'name: Cameras__MediaPlane__IngestAddress$' <<<"$dp_media_pod" | cut -d: -f1)" ]]; then
  ok "(dp-10) the pod's own address is defined once, with media ingest on too, before the variables that use it"
else
  bad "(dp-10) REEVE_POD_IP must be defined once, before the media ingest address that uses it"
fi
dp_moved="$(doc "$(helm template rel "$CHART" "${SETS[@]}" --set backend.poolEgressProxy.port=3128 2>&1)" Deployment "$K_RE_REL_BACKEND")"
if poenv Plugins__Pools__EgressProxy__Port "$dp_moved" 3128; then
  ok "(dp-10) backend.poolEgressProxy.port moves the sidecar's proxy too"
else
  bad "(dp-10) backend.poolEgressProxy.port must set the proxy port with the sidecar and no pools"
fi
refuses "(dp-10) the proxy on the backend's HTTP port is refused with the sidecar and no pools" "must not be 8080" \
  "${SETS[@]}" --set backend.poolEgressProxy.port=8080
refuses "(dp-10) a proxy port that is not a port is refused with the sidecar and no pools" "backend.poolEgressProxy.port" \
  "${SETS[@]}" --set backend.poolEgressProxy.port=70000

dp_env_default='[{"name":"Plugins__Pools__Default__Token_FILE","value":"/operator/token"}]'
dp_env_proxy='[{"name":"plugins__pools__egressproxy__port","value":"3128"}]'
refuses "(dp-11) backend.extraEnv with a default pool setting is refused, naming defaultPool" "Remove it and use defaultPool and backend.poolEgressProxy" \
  "${SETS[@]}" --set-json "backend.extraEnv=$dp_env_default"
refuses "(dp-11) backend.extraEnv with a proxy setting is refused in any letter case" "which the chart sets itself while the default pool runs as a sidecar" \
  "${SETS[@]}" --set-json "backend.extraEnv=$dp_env_proxy"
dp_env_child="$(doc "$(helm template rel "$CHART" "${SETS[@]}" --set defaultPool.mode=child --set-json "backend.extraEnv=$dp_env_default" 2>&1)" Deployment "$K_RE_REL_BACKEND")"
if poenv Plugins__Pools__Default__Token_FILE "$dp_env_child" '/operator/token'; then
  ok "(dp-11) with the default pool a child backend.extraEnv may still set its settings"
else
  bad "(dp-11) with defaultPool.mode=child backend.extraEnv must render the pool settings it holds"
fi
dp_ee="$(doc "$(helm template rel "$CHART" "${SETS[@]}" --set-json 'backend.extraEnv=[{"name":"OPERATOR_BACKEND_ONLY","value":"1"}]' \
  --set-json 'defaultPool.extraEnv=[{"name":"DOTNET_gcServer","value":"0"}]' --set defaultPool.resources.limits.memory=2Gi 2>&1)" Deployment "$K_RE_REL_BACKEND")"
dp_ee_side="$(initc "$dp_ee" default-pool)"
if poenv DOTNET_gcServer "$dp_ee_side" 0 && poenv XDG_CACHE_HOME "$dp_ee_side" '/tmp/\.cache' && ! grep -q 'OPERATOR_BACKEND_ONLY' <<<"$dp_ee_side" \
  && grep -q 'OPERATOR_BACKEND_ONLY' <<<"$dp_ee" && grep -qx '              memory: 2Gi' <<<"$dp_ee_side" \
  && [[ "$(grep -n 'name: DOTNET_gcServer$' <<<"$dp_ee_side" | cut -d: -f1)" -gt "$(grep -n 'name: XDG_CACHE_HOME$' <<<"$dp_ee_side" | cut -d: -f1)" ]] \
  && ! grep -q 'DOTNET_gcServer' <<<"$dp_main"; then
  ok "(dp-12) the sidecar's environment is its own: defaultPool.extraEnv in it after the cache directory, backend.extraEnv not in it, and defaultPool.resources its resources"
else
  bad "(dp-12) the sidecar must get defaultPool.extraEnv and defaultPool.resources, and nothing of backend.extraEnv"
fi

dp_script="$TMP/dp-loop.sh"
awk '/^ +- \|$/ { p = 1; next } p { sub(/^              /, ""); print }' <<<"$dp_side" >"$dp_script"
dp_stubs="$TMP/dp-stubs"; mkdir -p "$dp_stubs"
dp_real_sleep="$(command -v sleep)"
dp_stub() { printf '#!/bin/sh\n%s\n' "$2" >"$dp_stubs/$1"; chmod +x "$dp_stubs/$1"; }
dp_stub sleep 'echo "$1" >>"$DP_SLEEPS"'
dp_stub date 'echo 1000'
dp_stub dotnet 'n=$(cat "$DP_RUNS" 2>/dev/null || echo 0); n=$((n + 1)); echo "$n" >"$DP_RUNS"; [ "$n" -le "$DP_FAILS" ] || exit 2; exit 1'
dp_run() { : >"$TMP/dp-sleeps"; rm -f "$TMP/dp-runs"; DP_SLEEPS="$TMP/dp-sleeps" DP_RUNS="$TMP/dp-runs" PATH="$dp_stubs:$PATH" "$@"; }
if grep -qx '            - /bin/sh' <<<"$dp_side" && grep -qx '            - -c' <<<"$dp_side" && grep -q 'dotnet /app/Reeve.PluginHost.dll' "$dp_script" \
  && ! grep -qE 'exec |shareProcessNamespace' "$dp_script"; then
  ok "(dp-13) the sidecar's command is the loop under /bin/sh -c, and the loop starts the pool program"
else
  bad "(dp-13) the sidecar must run /bin/sh -c with a loop that starts dotnet /app/Reeve.PluginHost.dll"
fi
dp_stub dotnet 'n=$(cat "$DP_RUNS" 2>/dev/null || echo 0); n=$((n + 1)); echo "$n" >"$DP_RUNS"; [ "$n" -gt "$DP_OK" ] || exit "${DP_CODE:-1}"; exit 2'
DP_OK=0 dp_run sh "$dp_script"; dp_rc=$?
if [[ "$dp_rc" -eq 2 && ! -s "$TMP/dp-sleeps" ]]; then
  ok "(dp-13) a pool program that ends with exit code 2 ends the loop with 2 at once, without a pause"
else
  bad "(dp-13) exit code 2 of the pool program must end the loop with 2 and no pause (rc $dp_rc, pauses '$(tr '\n' ' ' <"$TMP/dp-sleeps")')"
fi
DP_OK=8 dp_run sh "$dp_script"; dp_rc=$?
dp_pauses="$(tr '\n' ' ' <"$TMP/dp-sleeps")"
if [[ "$dp_rc" -eq 2 && "$dp_pauses" = "1 2 4 8 16 30 30 30 " ]]; then
  ok "(dp-13) a pool program that keeps ending is started again after pauses of 1, 2, 4, 8, 16 and 30 seconds, 30 at most"
else
  bad "(dp-13) the pauses must double from 1 to 30 seconds (rc $dp_rc, pauses '$dp_pauses')"
fi
printf '%s\n' 0 1 1 2 2 100 100 101 101 >"$TMP/dp-dates"
dp_stub date 'v=$(head -n 1 "$DP_DATES"); tail -n +2 "$DP_DATES" >"$DP_DATES.next"; mv "$DP_DATES.next" "$DP_DATES"; echo "$v"'
DP_OK=4 DP_DATES="$TMP/dp-dates" dp_run sh "$dp_script"; dp_rc=$?
dp_pauses="$(tr '\n' ' ' <"$TMP/dp-sleeps")"
if [[ "$dp_rc" -eq 2 && "$dp_pauses" = "1 2 1 2 " ]]; then
  ok "(dp-13) a run of more than 60 seconds starts the pauses over at 1 second"
else
  bad "(dp-13) a run of more than 60 seconds must reset the pause to 1 second (rc $dp_rc, pauses '$dp_pauses')"
fi
dp_stub date 'echo 1000'
cat >"$dp_stubs/dotnet" <<STUB
#!/bin/sh
trap 'trap "" TERM; echo term >>"\$DP_LOG"; kill "\$s" 2>/dev/null; exit 0' TERM
$dp_real_sleep 300 &
s=\$!
echo up >"\$DP_FIFO"
wait
STUB
rm -f "$TMP/dp-fifo" "$TMP/dp-log"; mkfifo "$TMP/dp-fifo"
: >"$TMP/dp-sleeps"
DP_FIFO="$TMP/dp-fifo" DP_LOG="$TMP/dp-log" DP_SLEEPS="$TMP/dp-sleeps" PATH="$dp_stubs:$PATH" sh "$dp_script" &
dp_pid=$!
dp_up="$(timeout 30 head -n 1 "$TMP/dp-fifo")"
kill -TERM "$dp_pid" 2>/dev/null
( "$dp_real_sleep" 30; kill -KILL "$dp_pid" 2>/dev/null ) &
dp_guard=$!
wait "$dp_pid"; dp_rc=$?
kill "$dp_guard" 2>/dev/null; wait "$dp_guard" 2>/dev/null
if [[ "$dp_up" = "up" && "$dp_rc" -eq 0 && "$(cat "$TMP/dp-log" 2>/dev/null)" = "term" && ! -s "$TMP/dp-sleeps" ]]; then
  ok "(dp-13) SIGTERM reaches the running pool program, and once it has ended the loop ends with 0 and starts nothing again"
else
  bad "(dp-13) SIGTERM must be passed to the pool program and end the loop with 0 after it (started '$dp_up', rc $dp_rc, log '$(cat "$TMP/dp-log" 2>/dev/null)')"
fi
cat >"$dp_stubs/dotnet" <<'STUB'
#!/bin/sh
exit 1
STUB
dp_stub sleep 'echo $$ >"$DP_PAUSE_PID"; echo up >"$DP_FIFO"; exec '"$dp_real_sleep"' 300'
rm -f "$TMP/dp-fifo" "$TMP/dp-pause-pid"; mkfifo "$TMP/dp-fifo"
DP_FIFO="$TMP/dp-fifo" DP_PAUSE_PID="$TMP/dp-pause-pid" PATH="$dp_stubs:$PATH" sh "$dp_script" &
dp_pid=$!
dp_up="$(timeout 30 head -n 1 "$TMP/dp-fifo")"
dp_sleep_pid="$(cat "$TMP/dp-pause-pid" 2>/dev/null)"
kill -TERM "$dp_pid" 2>/dev/null
( "$dp_real_sleep" 30; kill -KILL "$dp_pid" 2>/dev/null ) &
dp_guard=$!
wait "$dp_pid"; dp_rc=$?
kill "$dp_guard" 2>/dev/null; wait "$dp_guard" 2>/dev/null
if [[ "$dp_up" = "up" && -n "$dp_sleep_pid" && "$dp_rc" -eq 0 ]] && ! kill -0 "$dp_sleep_pid" 2>/dev/null; then
  ok "(dp-13) SIGTERM during the pause ends the loop with 0 and leaves no pause running"
else
  bad "(dp-13) SIGTERM during the pause must end the loop with 0 and end the pause (started '$dp_up', rc $dp_rc, pause pid '$dp_sleep_pid')"
fi
fi

echo "== (consistency) every full render references only Secrets it creates or the operator names =="
if [[ ! -s "$CONSISTENCY_LOG" ]]; then
  ok "(consistency) no render references a Secret that nothing creates"
else
  while IFS= read -r line; do bad "(consistency) unresolved Secret reference: ${line:0:300}"; done < <(sort -u "$CONSISTENCY_LOG")
fi
echo
echo "TOTAL: $pass passed, $fail failed"
[[ "$fail" -eq 0 ]]
