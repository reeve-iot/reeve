# sql-plan-compare

Compares the query plans of two SQL statements, and the cost of two code paths, on one production-sized dataset, so a hand-written SQL statement and its LINQ equivalent are measured the same way every time. The policy it supports is in
[the architecture constraints](../../docs/architecture/constraints.md#hand-written-sql-needs-a-reason-linq-cannot-meet).
It produces evidence for a pull request and is not a CI job.

| Piece | Where |
|---|---|
| Dataset rebuild: dump, restore, scale-up, ANALYZE | `build-dataset.sh` |
| Plan comparison and its self-check | `plan_compare.py` |
| Round trips per operation | `backend/tests/Shared/RoundTripCounter.cs` |
| Client-side time and allocations of a hot path | `backend/tests/Shared/HotPathComparison.cs` |

It needs Python 3 (standard library only) and Docker. Building the dataset also needs `psql` and `pg_dump` on the
machine, of the PostgreSQL major version of the source database or newer.

## The dataset

The dataset is a read-only `pg_dump` of a Reeve database you operate, restored into a local TimescaleDB container with
the same PostgreSQL major and TimescaleDB version, then scaled up synthetically because a single household keeps only
the retention window of data. One command rebuilds everything:

```bash
tools/sql-plan-compare/build-dataset.sh          # dump -> restore -> scale -> ANALYZE
tools/sql-plan-compare/build-dataset.sh status   # what is in it
```

Steps can run alone: `dump`, `restore`, `scale` and `analyze`. `restore` needs a fresh `dump`, because it deletes the
dump when it succeeds.

`REEVE_PLAN_SOURCE` is required for the dump. It is a libpq connection string of the database to copy, for example
`"host=db.example.com dbname=reeve user=reeve_readonly"`. Keep the password in `~/.pgpass` or `PGPASSWORD`, not in the
string. Optional variables are `REEVE_PLAN_DATA_DIR`, `REEVE_PLAN_CONTAINER`,
`REEVE_PLAN_PORT`, `REEVE_PLAN_DB` (database name, default `reeve`), `REEVE_PLAN_IMAGE` (TimescaleDB image, default the source's version), `REEVE_PLAN_SCALE_TELEMETRY`, `REEVE_PLAN_SCALE_STATE_EVENTS`, `REEVE_PLAN_SCALE_EVENT_LOGS` (`1`
disables a table's scale-up) and `REEVE_PLAN_MAX_DUMP_GB`.

### Planner settings

The planner must see what the source database's planner sees. The dump step reads the source's planner settings
(`pg_settings`: cost parameters, `effective_cache_size`, `work_mem`, `default_statistics_target`, JIT, parallelism,
`plan_cache_mode`, every `enable_*` including TimescaleDB's) and the database's collation and encoding into
`planner-settings.tsv`, together with the database's role-level settings (`ALTER ROLE ... SET`). The restore creates the
database with that locale, starts the image without `timescaledb-tune` and applies the settings as database defaults,
and the role settings to the same roles (created without login). `plan_compare.py` prints the settings and exits with
status 2 when the container differs. The tool's own session is `postgres`, so a role-level setting is compared but not
in effect for it, and the tool warns when the source has one.

### What is read and what is kept

- The source is only read. `psql` and `pg_dump` connect with `REEVE_PLAN_SOURCE` in a read-only transaction. Nothing is
  written and no extension changes. The script refuses when the database would exceed 30 GB (`REEVE_PLAN_MAX_DUMP_GB`)
  or a third of the free disk. In that case, dump the hypertables by time window by hand.
- The data stays on the machine that built it. The dump, the container volume and `dataset-info.txt` live in
  `~/datasets/reeve-plan/` (mode 700) and the Docker volume `reeve-plan-db-data`. The container `reeve-plan-db` listens
  on `127.0.0.1:55432` only, and the tool talks to it through `docker exec`. Never copy any of it into a repository,
  notes, CI or an upload.
- The schema is dumped, but not the rows, of every table that holds a credential, token, key or secret setting:
  `auth.local_credentials`, `auth.one_time_tokens`, `auth.personal_access_tokens`, `auth.refresh_tokens`,
  `auth.user_backup_codes`, `auth.user_push_devices`, `auth.user_sessions`,
  `auth.user_totp_enrollments`, `auth.user_webauthn_credentials`,
  `integration.data_protection_keys`, `integration.oauth_client_tokens`, `integration.repository_credentials`,
  `integration.workload_tokens`, `integration.workload_commands`, `integration.integration_settings`,
  `core.runtime_settings`, `core.object_storage`, `core.object_storage_migration_objects`,
  `workloads.workload_instances` (parameters may carry secrets), `automations.webhook_invocations` (headers),
  `automation.workflow_debug_blobs` and `automation.workflow_debug_snapshots`. For a hypertable among them the chunks
  are excluded too, and the restore fails if any listed table holds a row.
- Secrets also hide in configuration columns, such as a webhook trigger's `secret`. After the restore,
  `strip-secrets.sql` removes every key named like `secret`, `token`, `password`, `apiKey`, `private key`, `credential`
  or `authorization`, at any depth, from every JSON column and from text columns that hold JSON. A guard then fails the
  build if such a key with a value survives anywhere, or if a secret-named text or bytes column is not empty. The dump
  is deleted once that passes, because it still holds the data from before the strip. The stripped tables are rewritten
  (`VACUUM FULL`) and a checkpoint is taken. WAL segments the server has already written are recycled, not wiped, so a
  pre-strip value can remain in the volume's `pg_wal` until it is overwritten. That is why a rebuild removes the volume
  instead of reusing it.
- Everything else is real data, including user names and e-mail addresses, geofence and location history (GPS) and
  device history. Keep the disk encrypted.
- The scale-up clones telemetry, state events and the device event log in place. Each row is copied (factor - 1)
  times under a device id derived from the original and a new row id, keeping its timestamp, so the chunk layout and
  the 90-day retention window stay as in the source. The clones have no `core.logical_devices` row, so a statement that
  joins telemetry to devices sees only the original devices' share. The continuous aggregate is refreshed afterwards.
  The scheduled jobs (retention, refresh, compression) are switched off, or they would delete or rewrite the dataset.

`dataset-info.txt` records the scale and row counts actually built.

## Comparing two statements

Give each statement as the command text the server receives, with `$1`, `$2`... placeholders, and the parameters as a JSON
array (`--old-params` once per parameter set: repeat it for a hot, a cold and an empty value, since a plan can depend on
the value; the new statement must have as many sets, default the old ones). A command captured with EF Core's `ToQueryString()` works as it is: its `-- @name='value'` lines become the
parameters and `@name` becomes `$n`. Capture the old statement from the Npgsql command log (or copy the constant in
the source and number the placeholders) and the new one from `query.ToQueryString()`, building the LINQ against a
`DbContext` configured with `UseNpgsql("Host=unused")`; nothing connects. A statement read through `FromSql` or
`SqlQuery<T>` is sent as written, so copy its text and number the placeholders. Array parameters are refused in `ToQueryString` form; pass JSON params and
`--*-types`. A parameter without a type is inferred from context and reported, because that can hide a driver type
mismatch; give the types the driver sends.

```bash
tools/sql-plan-compare/plan_compare.py \
  --old old.sql --old-types uuid,text --old-params '["<device-uuid>", "outlet.power.power"]' \
  --new new.sql                                  # --new-params defaults to the old ones
```

Useful options: `--runs N` (default 21, at least 5), `--modes custom,generic`, `--old-types uuid,timestamptz` (the types
the driver sends), `--no-result-check` for a statement that returns no rows, `--old-setup SQL` / `--new-setup SQL` to run statements inside each run's
transaction first (this is how the self-test drops an index), `--large-rows N` (default 10000), `--json`. The exit status
is 1 when anything is flagged, 2 on an error, a container whose planner settings differ from the source's, or two
statements that do not return the same rows.

How it measures:

- Each run is `BEGIN; EXPLAIN (ANALYZE, BUFFERS, FORMAT JSON) EXECUTE ...; ROLLBACK;`, so a write statement is executed
  for real and leaves nothing behind. One untimed warm-up per statement; old and new runs alternate, and the order
  flips every round, so cache warming and drift hit both.
- Every statement is a prepared statement run twice over: `plan_cache_mode = force_custom_plan` (the parameters are
  known to the planner) and `force_generic_plan` (they are not, as for a driver that reuses a plan). TimescaleDB
  chunk exclusion has to survive the generic plan; a statement that touches more chunks there than before is flagged.
- **Chunks touched** counts chunk relations the executor actually opened (`Actual Loops > 0`); **planned** counts those
  in the plan; the **excluded at start** figure is TimescaleDB's `Chunks excluded during startup` plus PostgreSQL's
  `Subplans Removed`.
- Before measuring, each statement runs once into a temporary table (rolled back) and the md5 of the sorted rows must
  match; a different result is an error with no verdict, a different order only a warning.
- Indexes are reported by name without the per-chunk prefix. Buffers are shared hit plus read of the root node plus any
  data-modifying CTE nothing reads from, which runs after the root; temp blocks (sort or hash spill) are reported
  alongside. Buffers of AFTER triggers are not visible in the plan and not counted.

What is flagged, per mode:

| Flag | Rule |
|---|---|
| new Seq Scan on a large relation | the new plan scans sequentially a relation (a chunk counts for itself) of at least `--large-rows` estimated rows that the old plan did not scan sequentially; a seq scan of a small chunk excuses nothing |
| more chunks touched | chunks opened by the new plan exceed the old plan's |
| more buffers | the new median of shared hit+read buffers is above every one of the old runs |
| more temp blocks | the new median of temp blocks read or written is above every old run |
| slower median / slower per execution | the new median exceeds the old one by more than the noise, and a one-sided Mann-Whitney test over the runs gives p < 0.01; in custom mode the figure is planning plus execution, because Reeve plans every execution of a statement outside the driver's prepared set |

The noise is measured, not assumed: it is the larger of the two statements' inter-quartile ranges of execution time over
their own runs. A difference smaller than that, or one the rank test cannot separate from the runs' scatter, is not a
regression.

### Self-check

```bash
tools/sql-plan-compare/plan_compare.py --self-test
```

Runs a control (the same statement against itself must flag nothing) and six plants, all inside rolled-back
transactions: every index on `telemetry.device_telemetry` dropped (new Seq Scan, more buffers); a seq scan of a large chunk
behind the seq scan of a tiny new chunk; a planning-time regression (a statement that takes milliseconds longer to plan
than to run, flagged only because planning counts in custom mode); a predicate that can no longer exclude chunks (more
chunks touched); a statement made slower by a sleep (slower median); and two statements with different results, which
must be refused. It also checks the parsing, statistics and plan analysis against hand-built values, among them that
planning time counts in custom mode only. It needs the dataset and a matching container, because the plants are only
visible at scale.

## Round trips and client-side cost

Both helpers are linked into `Reeve.Infrastructure.Tests` and `Reeve.Infrastructure.IntegrationTests`; link them into
another test project the same way as `PerformanceFactAttribute.cs`.

```csharp
// Round trips: listens to Npgsql's ActivitySource, below EF Core and raw ADO.NET alike; counts the operation's own trace.
var statements = await RoundTripCounter.MeasureAsync(() => service.LoadAsync(id));
statements.Should().HaveCount(1);

// Hot path: time and allocations per call, old against new. Opt-in, never in CI.
public sealed class MyBenchmark(ITestOutputHelper output) : HotPathComparisonTestBase(output)
{
    [PerformanceFact]
    public void Predicate_cost() =>
        AssertNotWorse(HotPath.Compare("raw", () => OldForm(), "linq", () => NewForm()));
}
```

`HotPath.Compare` (and `CompareAsync` for an async path, which reads the process-wide allocations and so needs the process
to itself) runs both forms interleaved for 15 rounds of 2000 calls, flags a new median slower than the old one by
more than the larger inter-quartile range of the rounds, and flags an allocation above every old round. A dynamically
built LINQ predicate that defeats the query cache shows up here, not in the plan.

Run with `REEVE_RUN_PERFORMANCE_TESTS=1`; without it `[PerformanceFact]` skips.

## Example

`ConsumptionCalculationService.GetSamplesAsync` reads the first page of a meter's samples from
`telemetry.device_telemetry` with an interpolated raw statement. `examples/telemetry-window.raw.sql` is that statement as
the server receives it, and `examples/telemetry-window.linq.sql` is the `ToQueryString()` of the equivalent LINQ
(`Where(...).OrderBy(RecordedAtUtc).ThenBy(Id).Select(...).Take(10000)`). The examples carry the nil UUID as the device
id, and the command swaps in a device that has samples in the local dataset:

```bash
cd tools/sql-plan-compare
DEVICE=$(docker exec reeve-plan-db psql -X -A -t -U postgres -d reeve -c \
  "select logical_device_id from telemetry.device_telemetry where \"MetricName\" = 'outlet.power.power' limit 1")
NIL=00000000-0000-0000-0000-000000000000
./plan_compare.py --old-types uuid,text,timestamptz,timestamptz,int4 \
  --old examples/telemetry-window.raw.sql --old-params "$(sed "s/$NIL/$DEVICE/" examples/telemetry-window.params.json)" \
  --new <(sed "s/$NIL/$DEVICE/" examples/telemetry-window.linq.sql)
```

Both forms produce the same SQL, so nothing is flagged and the numbers agree within the noise. The comparison also shows
something about the statement itself. Planned with the parameters known (the custom plan), the statement can walk the
primary key in time order and filter, which reads far more buffers. Planned as a generic plan, it can use the device
and metric index. A conversion in this area should be judged in both modes, which is why the tool runs both. The
telemetry rules in [data.md](../../docs/architecture/data.md) explain the index.
