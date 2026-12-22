#!/usr/bin/env bash

set -euo pipefail

SOURCE="${REEVE_PLAN_SOURCE:-}"
DATA_DIR="${REEVE_PLAN_DATA_DIR:-$HOME/datasets/reeve-plan}"
CONTAINER="${REEVE_PLAN_CONTAINER:-reeve-plan-db}"
PORT="${REEVE_PLAN_PORT:-55432}"
DBNAME="${REEVE_PLAN_DB:-reeve}"
MAX_DUMP_GB="${REEVE_PLAN_MAX_DUMP_GB:-30}"
SCALE_TELEMETRY="${REEVE_PLAN_SCALE_TELEMETRY:-10}"
SCALE_STATE_EVENTS="${REEVE_PLAN_SCALE_STATE_EVENTS:-500}"
SCALE_EVENT_LOGS="${REEVE_PLAN_SCALE_EVENT_LOGS:-50}"

BENIGN_RESTORE_ERRORS='^$'
DUMP="$DATA_DIR/source.dump"
INFO="$DATA_DIR/dataset-info.txt"
SETTINGS="$DATA_DIR/planner-settings.tsv"
STRIP_SQL="$(dirname "$0")/strip-secrets.sql"

PLANNER_GUCS="'random_page_cost','seq_page_cost','cpu_tuple_cost','cpu_index_tuple_cost','cpu_operator_cost','parallel_setup_cost',
'parallel_tuple_cost','effective_cache_size','effective_io_concurrency','work_mem','hash_mem_multiplier','default_statistics_target',
'jit','jit_above_cost','jit_inline_above_cost','jit_optimize_above_cost','max_parallel_workers_per_gather','max_parallel_workers',
'min_parallel_table_scan_size','min_parallel_index_scan_size','plan_cache_mode','from_collapse_limit','join_collapse_limit','geqo',
'geqo_threshold','constraint_exclusion','cursor_tuple_fraction'"

EXCLUDED_DATA=(
  auth.local_credentials auth.one_time_tokens auth.personal_access_tokens auth.refresh_tokens auth.user_backup_codes
  auth.user_push_devices auth.user_sessions auth.user_totp_enrollments auth.user_webauthn_credentials
  integration.data_protection_keys integration.oauth_client_tokens integration.repository_credentials
  integration.workload_tokens integration.workload_commands integration.integration_settings
  core.runtime_settings core.object_storage core.object_storage_migration_objects
  workloads.workload_instances automations.webhook_invocations
  automation.workflow_debug_blobs automation.workflow_debug_snapshots
)

die() { echo "build-dataset: $*" >&2; exit 1; }
local_psql() { docker exec -i "$CONTAINER" psql -X -q -v ON_ERROR_STOP=1 -U postgres -d "$DBNAME" "$@"; }

source_psql() {
  [[ -n "$SOURCE" ]] || die "set REEVE_PLAN_SOURCE to a libpq connection string of the database to copy (keep the password in ~/.pgpass or PGPASSWORD)"
  PGOPTIONS="-c default_transaction_read_only=on" psql -X -At -d "$SOURCE" "$@"
}

do_dump() {
  mkdir -p "$DATA_DIR"; chmod 700 "$DATA_DIR"
  local size_bytes free_bytes
  echo "== source database (read-only)"
  source_psql -c "select 'version', version()" -c "select 'timescaledb', extversion from pg_extension where extname='timescaledb'" -c "
    select 'hypertable', hypertable_schema||'.'||hypertable_name, num_chunks, pg_size_pretty(hypertable_size(format('%I.%I',hypertable_schema,hypertable_name)::regclass)),
           approximate_row_count(format('%I.%I',hypertable_schema,hypertable_name)::regclass)
    from timescaledb_information.hypertables order by 2"
  size_bytes="$(source_psql -c "select pg_database_size(current_database())")"
  free_bytes="$(df --output=avail -B1 "$DATA_DIR" | tail -1 | tr -d ' ')"
  echo "database size: $((size_bytes / 1048576)) MiB; free here: $((free_bytes / 1048576)) MiB"
  if (( size_bytes > MAX_DUMP_GB * 1073741824 || size_bytes * 3 > free_bytes )); then
    die "full dump would exceed ${MAX_DUMP_GB} GB or the local disk; dump the hypertables with a time window by hand and document it"
  fi
  local args=(--format=custom --compress=3 --no-owner --no-acl --no-comments --jobs=1 --dbname="$SOURCE")
  for t in "${EXCLUDED_DATA[@]}"; do args+=(--exclude-table-data="$t"); done
  local list chunk
  list="$(printf "'%s'," "${EXCLUDED_DATA[@]}")"
  while read -r chunk; do
    [[ -z "$chunk" ]] || args+=(--exclude-table-data="$chunk")
  done < <(source_psql -c "select format('%I.%I', chunk_schema, chunk_name) from timescaledb_information.chunks
                         where format('%I.%I', hypertable_schema, hypertable_name) in (${list%,})")
  echo "== pg_dump -> $DUMP"
  (umask 077; PGOPTIONS="-c default_transaction_read_only=on" pg_dump "${args[@]}" > "$DUMP.partial")
  mv "$DUMP.partial" "$DUMP"
  date -u +%FT%TZ > "$DATA_DIR/dumped-at"
  record_settings
  source_psql -c "select extversion from pg_extension where extname='timescaledb'" > "$DATA_DIR/timescaledb.version"
  source_psql -c "select current_setting('server_version_num')::int / 10000" > "$DATA_DIR/pg.major"
  ls -lh "$DUMP"
}

record_settings() {
  source_psql -F $'\t' -c "select name, current_setting(name), context from pg_settings
      where context in ('user', 'superuser')
        and (name in ($PLANNER_GUCS) or name like 'enable\_%' or name like 'timescaledb.enable\_%') order by name" > "$SETTINGS.partial"
  source_psql -F $'\t' -c "select '@encoding', pg_encoding_to_char(encoding), '' from pg_database where datname = current_database()
      union all select '@datcollate', datcollate, '' from pg_database where datname = current_database()
      union all select '@datctype', datctype, '' from pg_database where datname = current_database()
      union all select '@datlocprovider', datlocprovider::text, '' from pg_database where datname = current_database()
      union all select '@datlocale', coalesce(datlocale, ''), '' from pg_database where datname = current_database()" >> "$SETTINGS.partial"
  source_psql -F $'\t' -c "with s as (select '@role:' || r.rolname || ':' || case when d.setdatabase = 0 then '*' else 'db' end || ':' || split_part(c, '=', 1) as k,
                                    substr(c, strpos(c, '=') + 1) as v
                                from pg_db_role_setting d join pg_roles r on r.oid = d.setrole cross join unnest(d.setconfig) c
                                where d.setrole <> 0 and d.setdatabase in (0, (select oid from pg_database where datname = current_database())))
      select '@rolesettings', count(*)::text, '' from s union all select k, v, '' from s" >> "$SETTINGS.partial"
  mv "$SETTINGS.partial" "$SETTINGS"
  echo "recorded $(wc -l < "$SETTINGS") planner settings and locale facts in $SETTINGS"
}

fact() { awk -F'\t' -v k="@$1" '$1 == k { print $2 }' "$SETTINGS"; }

create_database() {
  local prov args=(-T template0 -E "$(fact encoding)" --lc-collate="$(fact datcollate)" --lc-ctype="$(fact datctype)")
  prov="$(fact datlocprovider)"
  case "$prov" in
    c) args+=(--locale-provider=libc) ;;
    b) args+=(--locale-provider=builtin --builtin-locale="$(fact datlocale)") ;;
    i) args+=(--locale-provider=icu --icu-locale="$(fact datlocale)") ;;
    *) die "unknown locale provider '$prov' in $SETTINGS" ;;
  esac
  docker exec "$CONTAINER" createdb -U postgres "${args[@]}" "$DBNAME"
}

apply_settings() {
  local name value ctx sql=""
  while IFS=$'\t' read -r name value ctx; do
    [[ "$name" == @* ]] && continue
    sql+="alter database \"$DBNAME\" set \"$name\" = '${value//\'/\'\'}';"$'\n'
  done < "$SETTINGS"
  docker exec -i "$CONTAINER" psql -X -q -v ON_ERROR_STOP=1 -U postgres -d postgres <<< "$sql"
}

apply_role_settings() {
  local key value rest role scope name sql=""
  while IFS=$'\t' read -r key value _; do
    [[ "$key" == @role:* ]] || continue
    rest="${key#@role:}"; role="${rest%%:*}"; rest="${rest#*:}"; scope="${rest%%:*}"; name="${rest#*:}"
    sql+="do \$\$ begin create role \"$role\" nologin; exception when duplicate_object then null; end \$\$;"$'\n'
    if [[ "$scope" == db ]]; then
      sql+="alter role \"$role\" in database \"$DBNAME\" set \"$name\" = '${value//\'/\'\'}';"$'\n'
    else
      sql+="alter role \"$role\" set \"$name\" = '${value//\'/\'\'}';"$'\n'
    fi
  done < "$SETTINGS"
  [[ -z "$sql" ]] || docker exec -i "$CONTAINER" psql -X -q -v ON_ERROR_STOP=1 -U postgres -d postgres <<< "$sql"
}

do_restore() {
  [[ -f "$SETTINGS" ]] || die "no $SETTINGS; run the dump step first"
  [[ -f "$DUMP" ]] || die "no dump at $DUMP; run the dump step first"
  local ver major image
  ver="$(<"$DATA_DIR/timescaledb.version")"; major="$(<"$DATA_DIR/pg.major")"
  image="${REEVE_PLAN_IMAGE:-timescale/timescaledb:${ver}-pg${major}}"
  echo "== restoring into $CONTAINER ($image), bound to 127.0.0.1:$PORT"
  docker rm -f "$CONTAINER" >/dev/null 2>&1 || true
  docker volume rm -f "${CONTAINER}-data" >/dev/null
  docker run -d --name "$CONTAINER" -p "127.0.0.1:${PORT}:5432" -e NO_TS_TUNE=true \
    -e POSTGRES_PASSWORD="$(head -c 24 /dev/urandom | base64 | tr -dc 'A-Za-z0-9')" \
    -v "${CONTAINER}-data:/var/lib/postgresql" "$image" \
    -c shared_buffers=1GB -c max_locks_per_transaction=512 -c max_wal_size=8GB \
    -c timescaledb.telemetry_level=off -c timescaledb.max_background_workers=0 >/dev/null
  for _ in $(seq 1 120); do
    docker logs "$CONTAINER" 2>&1 | grep -q 'init process complete' \
      && docker exec "$CONTAINER" pg_isready -U postgres -h /var/run/postgresql >/dev/null 2>&1 && break
    sleep 1
  done
  docker exec "$CONTAINER" pg_isready -U postgres -h /var/run/postgresql >/dev/null || die "container did not become ready"
  create_database
  docker exec "$CONTAINER" psql -X -q -U postgres -c "create role reeve nologin"
  local_psql -c "create extension if not exists timescaledb" -c "select timescaledb_pre_restore()"
  restore_dump
  local_psql -c "select timescaledb_post_restore()"
  local_psql -At -c "select alter_job(job_id, scheduled => false) from timescaledb_information.jobs" >/dev/null
  local_psql -At -c "select count(*) || ' hypertables restored' from timescaledb_information.hypertables"
  echo "== stripping secret-shaped JSON keys, then the guard"
  local_psql -f - < "$STRIP_SQL"
  apply_settings
  apply_role_settings
  assert_excluded_empty
  rm -f "$DUMP"
  echo "dump deleted: it holds the data from before the strip"
}

assert_excluded_empty() {
  local t n bad=""
  for t in "${EXCLUDED_DATA[@]}"; do
    n="$(local_psql -At -c "select count(*) from $t")"
    [[ "$n" == 0 ]] || bad+="  $t: $n rows"$'\n'
  done
  [[ -z "$bad" ]] || die "excluded tables hold data:"$'\n'"$bad"
}

restore_dump() {
  local log="$DATA_DIR/pg_restore.log" unexpected
  docker exec -i "$CONTAINER" pg_restore -U postgres -d "$DBNAME" --no-owner --no-acl < "$DUMP" 2> "$log" || true
  unexpected="$(grep -E '^pg_restore: error' "$log" | grep -vE "$BENIGN_RESTORE_ERRORS" || true)"
  [[ -z "$unexpected" ]] || die "pg_restore reported errors, the dataset would be partial (full log: $log):
$unexpected"
}

scale_one() {
  local table="$1" copies="$2" cols
  (( copies > 1 )) || return 0
  cols="$(local_psql -At -c "select string_agg(case when column_name='Id' then 'gen_random_uuid()'
      when column_name='logical_device_id' then 'md5(logical_device_id::text || ''#'' || k)::uuid'
      else quote_ident(column_name) end, ', ' order by ordinal_position)
    from information_schema.columns where table_schema='telemetry' and table_name='$table'")"
  echo "== scale-up telemetry.$table x$copies"
  local_psql <<SQL
create temp table src as select * from telemetry."$table";
do \$\$ declare k int; begin
  for k in 1..$((copies - 1)) loop
    insert into telemetry."$table" select $cols from src;
  end loop;
end \$\$;
SQL
}

do_scale() {
  scale_one device_telemetry "$SCALE_TELEMETRY"
  scale_one device_state_events "$SCALE_STATE_EVENTS"
  scale_one device_event_logs "$SCALE_EVENT_LOGS"
  local_psql -c "call refresh_continuous_aggregate('telemetry.device_telemetry_hourly', null, null)"
}

do_analyze() {
  echo "== VACUUM ANALYZE"
  local_psql -c "vacuum (analyze)"
  write_info
}

write_info() {
  {
    echo "built: $(date -u +%FT%TZ)"
    echo "source: dump $(<"$DATA_DIR/dumped-at"), timescaledb $(<"$DATA_DIR/timescaledb.version"), PG $(<"$DATA_DIR/pg.major")"
    echo "scale: telemetry x$SCALE_TELEMETRY, state_events x$SCALE_STATE_EVENTS, event_logs x$SCALE_EVENT_LOGS"
    echo "excluded data: ${EXCLUDED_DATA[*]}"
    local_psql -At -c "select hypertable_schema||'.'||hypertable_name||' chunks='||num_chunks||' rows~'||approximate_row_count(format('%I.%I',hypertable_schema,hypertable_name)::regclass)||' size='||pg_size_pretty(hypertable_size(format('%I.%I',hypertable_schema,hypertable_name)::regclass)) from timescaledb_information.hypertables order by 1"
  } | tee "$INFO"
}

case "${1:-all}" in
  dump) do_dump ;;
  restore) do_restore ;;
  scale) do_scale ;;
  analyze) do_analyze ;;
  status) cat "$INFO" ;;
  all) do_dump; do_restore; do_scale; do_analyze ;;
  *) die "usage: $0 [all|dump|restore|scale|analyze|status]" ;;
esac
