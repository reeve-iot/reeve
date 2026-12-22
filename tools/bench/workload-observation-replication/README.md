# Workload observation replication bench

Load and memory tooling for workload observation replication, described in
[Workloads](../../../docs/architecture/workloads.md). It measures what one stream costs in Redis, what a non-owning
replica costs in CPU, and how far a follower lags, and it checks that no replica silently loses an observation.

| File | What it is |
|---|---|
| `wsframes.py` | Reassembles captured WebSocket frames, to get frame kinds and sizes |
| `streammem.py` | Measures what one stream entry costs in Redis |
| `streamload.py` | The load driver. `engine=synthetic` is a Python stand-in for writer and reader. `engine=real` drives the host's own store, writer and reader |
| `run-bench.sh` | Starts a throwaway Redis, builds the console and runs the nine rows below |
| `run-idle-bench.sh` | Starts a throwaway Redis and runs the reader-mode rows, see [Reader modes](#reader-modes-at-idle-and-at-low-rates) |
| `../ObservationLoad/` | The console that `engine=real` launches: `--role writer` and `--role reader`, one JSON object per run |

## Running it

```bash
tools/bench/workload-observation-replication/run-bench.sh [results-file]
```

The script starts its own Redis (`redis:8.10.3-alpine`, one CPU, `maxmemory 256mb`, `noeviction`, AOF `everysec` and the
same `--save` pairs as `deploy/docker-compose.yml`), builds `Reeve.ObservationLoad` in Release once, runs the nine rows
and writes one JSON line per row. It refuses to run against a Redis it did not start, because the driver runs
`FLUSHALL` before every row. `PORT`, `NAME`, `SHORT`, `LONG`, `ENGINE` and `ROW_TIMEOUT` override the defaults. A full
run takes about fifteen minutes. It exits non-zero when any row breaks an acceptance condition and names the
conditions.

Every reader runs on the product's own reader loop (`ObservationReaderService.StartAsync`), except reader 0 of the row
with a polling lag, because `--lag-ms` needs a manual loop.

The writer and the readers are processes without a backend silo, so the append hints travel over the bench's own Redis
publish/subscribe and not over the product's hint bus.

`streamload.py` runs `FLUSHALL` against `$PORT` before every scenario. When you drive it by hand, give it a Redis you
started for it. It refuses a Redis that holds keys it does not own, and port 6379 outright. `OBS_BENCH_FLUSH_OK=1`
overrides both refusals, and nothing gives the data back.

```bash
PORT=56379 python3 streamload.py engine=real,dotnet=<path>/Reeve.ObservationLoad.dll,instances=5,rate=500,size=2000,seconds=60
PORT=56379 python3 streamload.py instances=1,rate=10,size=300,seconds=20
```

### The console

The console can be driven by hand. `--role` names the role and is the only flag without a default. The other flags:

| Flag | Meaning |
|---|---|
| `--redis`, `--seconds`, `--instances`, `--rate`, `--size` | The scenario. `--rate` may be fractional: `0.2` is one entry every five seconds |
| `--poll-ms` | The interval both roles poll on |
| `--workload-id` | The workload the bench instances are created under |
| `--options <json>` | Any `WorkloadObservationReplicationOptions` knob, including `ReaderMode` by name (`Polling`, `Interrupt` or `Adaptive`) |
| `--id-file` | Pairs a writer with its readers on the same instance ids |
| `--checkpoint-bytes`, `--checkpoint-seconds` | Size and cadence of the owner's checkpoints |
| `--open-timeout-s`, `--drain-timeout-s` | Bound the wait for a writer that never opens and for a role that never finishes |
| `--consumer-delay-ms` | Makes one reader slow in its plugin |
| `--lag-ms` | Makes one reader slow in its polling by running a manual poll loop. The console refuses it together with a `ReaderMode` other than `Polling`, because the product loop ignores the delay |

### Checkpoints

The bench plugin publishes a real checkpoint of `--checkpoint-bytes` (4 KiB by default) every `--checkpoint-seconds`
(5 s, against the product's 60 s default, so a 60 s row holds a cadence instead of a single write), and one more when
the row ends. The per-stream ratio is measured over the stream key and its `:ckpt` key together. Checkpoints also make
the followers' `complete` condition meaningful, because a cold follower with no checkpoint to restore never vouches for
its instance.

## What a row has to hold

Ratios alone cannot tell a healthy run from a catastrophic one: a writer that appended nothing and a reader that read
nothing also produce a ratio near zero. `row_ok` is therefore the conjunction of the memory bound and of every way the
bench knows to lose data. `failed` names the conditions a row broke.

| Condition | What it would otherwise hide |
|---|---|
| Both memory ratios are at most 1.5 | The bound itself |
| No writer paused, and all writers ended `Closed` | A writer whose Redis refused it appends nothing |
| The writer queue drained, and the owner appended every `q` the bench gave it | Frames the owner never wrote: a pump left behind, or a writer closed under its own queue |
| At least one checkpoint was accepted | The checkpoint half of the bound was never exercised |
| No reader failed a poll round | A reader that faulted every round reads nothing |
| Every reader followed every instance and vouches for it | A reader that never attached, or knows its view has holes |
| No reader reported a gap reason beyond its cold start | Drop markers standing in for frames, a trim that overtook a reader, a full delivery queue |
| Every reader reached the owner's last `q` | A follower that stopped short of the owner and never said so |
| Every sequence a reader was not handed was carried past by a restore of its own | Entries that reached no plugin by any route the design allows |

The last condition is the expensive one. A follower may legitimately never be handed a sequence: a checkpoint restore
can carry it past entries whose effect the checkpoint already holds. The bench records, for every restore, the instance
and the sequence the restored checkpoint carried the follower to. It reads that back out of Redis, and accepts it only
when the record still holds the checkpoint JSON the plugin was handed, which a per-checkpoint nonce makes identifiable.
A hole between two delivered sequences counts as accounted for only when a restore made since the entry before the
hole reached the sequence the hole ends at. A restore earlier in the run, a restore on another instance and a restore
whose record could not be read back cover nothing, and the row fails naming the holes.

The delivered count is `advances`: observations that raised their instance's highest sequence. It excludes the tail a
follower replays after it restores a checkpoint. Row nine inverts its conditions: the stalled reader must lose entries,
must still be delivered something, must report a loss, and may report only the reasons a trim overtaking a reader
produces, while its companion must stay whole.

The denominator is what the owner appended, read after the run from its own `cur.lastQ`, and a row fails when that
differs from what the bench handed it. A frame the bench assigned while the pump was still draining is not a loss: the
writer waits for its queue to empty before it closes, and a reader lets its dispatch finish before it reports, both
bounded by `--drain-timeout-s`.

A passing row proves that everything the owner's cursor says it appended either reached every healthy follower's
plugin or was carried past by a restore that demonstrably held it. It does not prove that no frame was ever lost: a
frame the bench handed the writer and the writer never queued is caught only by the `appended == written` condition,
and anything that never reached the bench is outside what it can see. A follower is forgiven up to two seconds of the
row's rate before its first delivery, to cover the console's process start and its first poll.

## Reference results

The figures below come from one run on a desktop x86 workstation (12th Gen Intel Core i9-12900H, 20 logical cores,
30 GB RAM, Linux, .NET 10, Redis 8.10.1 in Docker limited to one CPU) where writer, readers and Redis shared the
machine. The console was built in Release. They were not repeated on smaller hardware. On a Raspberry-class host, the
host-side CPU columns would move first, because the writer and each reader serialise and deserialise every
observation. Read them as coefficients for what one entry and one replica cost, not as a fleet size: what an
installation can carry depends on its hardware, its Redis, its frame rates and sizes, and its replica count. The
metrics in [Running multiple replicas](../../../docs/operations/running-multiple-replicas.md) report the same
quantities from a live host.

### The nine rows

The ratios are the acceptance bound: the peak bytes of one stream over the share the writer reported, and the peak
bytes of all streams over the total. The bound is 1.5 for both. The driver samples `MEMORY USAGE` every 0.5 s, so the
ratios bound the resting size of a stream, what it holds between one trim and the next append. The window between an
append and the trim that follows it inside the same pipelined round trip is sub-millisecond and no 0.5 s sampler can
see it. The rows measure that the trim keeps up. All nine rows held every condition, with a share of 8 MiB.

| Streams × rate × frame | Readers, poll | Written/s | Redis CPU (real) | Stream peak MiB (real, one / all) | Lag p50/p99 ms (real) | Ratio stream / total |
|---|---|---:|---:|---:|---:|---:|
| 1 × 10/s × 300 B | 2, 250 ms | 10 | 1.7% | 0.22 / 0.22 | 153 / 276 | 0.03 / 0.00 |
| 1 × 100/s × 1 KB ¹ | 2, 250 ms | 100 | 2.4% | 8.00 / 8.00 | 155 / 301 | 1.00 / 0.12 |
| 1 × 500/s × 2 KB | 2, 250 ms | 500 | 3.9% | 8.05 / 8.05 | 165 / 342 | 1.01 / 0.13 |
| 5 × 500/s × 2 KB | 2, 250 ms | 2 501 | 10.6% | 8.11 / 40.32 | 185 / 484 | 1.01 / 0.63 |
| 5 × 500/s × 2 KB | 4, 100 ms | 2 501 | 13.7% | 8.09 / 40.36 | 106 / 270 | 1.01 / 0.63 |
| 1 × 50/s × 64 KB ² | 2, 250 ms | 50 | 6.0% | 8.15 / 8.15 | 160 / 833 | 1.02 / 0.13 |
| 1 × 5/s × 1 MiB ³ | 2, 250 ms | 5 | 3.1% | 8.01 / 8.01 | 137 / 270 | 1.00 / 0.12 |
| 5 × 2000/s × 2 KB | 2, 250 ms | 10 003 | 21.1% | 8.23 / 40.77 | 155 / 298 | 1.03 / 0.64 |
| 1 × 500/s × 2 KB, one reader stalled ⁴ | 2, 250 ms | 500 | 3.1% | 8.03 / 8.03 | 7 904 / 9 563 | 1.00 / 0.13 |

1. This row runs 120 s instead of 60 s, because at 100 entries/s of 1 KB an 8 MiB share is not reached inside a minute.
2. 8 MiB of 64 KiB entries is about 128 of them, two and a half seconds of history. That is less than a 5 s checkpoint
   cadence, so a restoring follower resumes from an id the trim has already taken and reports a `SequenceJump`. The row
   checkpoints every second. The interaction is a sizing rule written up in
   [Running multiple replicas](../../../docs/operations/running-multiple-replicas.md).
3. Entries of 1 MiB need `MaxEntryBytes` raised from its 256 KiB default, or the writer replaces them with `too-large`
   markers. The row passes `--options {"MaxEntryBytes":1048576}`. Every other row runs on the shipped defaults.
4. One of the two readers waits 10 s on top of the 250 ms poll interval on every round, so the owner's trim overtakes
   its cursor. Its lag column is that stall, not a delivery cost.

The real writer's exact trim keeps a stream at its budget: at 1 MiB entries the synthetic `XTRIM MINID ~` left 9.00 MiB
against an 8 MiB budget where the real writer left 8.01 MiB, and the largest real resting peak was 8.23 MiB, a ratio of
1.03. Elsewhere the real engine is the more expensive of the two, so read the synthetic column as a floor.

#### What a restore does to a follower's counts

With real checkpoints, a reader's `observations` exceed its `delivered`, by one on the quietest row and by up to 1 070
on the busiest. Restoring a checkpoint rewinds the follower to the checkpoint's resume point and replays from there,
which the plugin contract allows because applying an observation is idempotent. A restore can equally carry a follower
forward past sequences it was never handed (2 685 of 600 200 on the 10 000 entries/s row), because the checkpoint
already holds the state those entries would have applied. Those are not losses and no gap is reported for them. The lag
columns count first deliveries only, because a replayed entry's age is a rewind, not a delay.

#### The stalled reader

The stalled reader was delivered 1 113 of 30 010 frames, attached 1 199 late, skipped 24 217 more and reached sequence
26 529. It made six checkpoint restores and reported six `SequenceJump` gaps, while its companion got all 30 010 and
reported only its cold start. None of the skipped entries is covered by a restore in the strict sense the other rows are
held to, which is what the row exists to produce, and why its own accounting is reported but not gated. The follower is
not silently short: it reported a gap for every one of those holes.

It does not report `TrimmedPast`, and that is correct. `TrimmedPast` names a predecessor's tail missed across a
handover, read off the open marker's `priorLastQ`. Inside one live session, a trim overtaking a reader shows up as
`SequenceJump` on the next entry. It shows up as `ChainBroken` only on the first entry of a session whose open marker
has itself been trimmed away.

A reader that is slow in its consumer behaves differently. Holding each observation 50 ms delivered 1 142 of 30 000
and raised 174 `ReaderOverflow` gaps, while its companion got everything: the reader's
own bounded delivery queue drops first, so the trim never passes it. Reproduce it with `consumer_delay_ms=50` on any row.

### Host CPU on a non-owner

Each role reports its own `Process.TotalProcessorTime` over the measured window, as a percentage of one core. The
figures include the owner's checkpoint cadence and each follower's restores.

| Load | Readers, poll | Writer process | Reader process, per non-owner |
|---|---|---:|---:|
| 10 entries/s into one stream | 2, 250 ms | 9.7% | 3.5% and 3.2% |
| 500 entries/s into one stream | 2, 250 ms | 12.1% | 6.7% and 7.0% |
| 2 500 entries/s over five streams | 2, 250 ms | 28.8% | 12.9% and 13.3% |
| 2 500 entries/s over five streams | 4, 100 ms | 25.8% | 10.2%, 10.1%, 9.9% and 10.0% |
| 10 000 entries/s over five streams | 2, 250 ms | 45.9% | 16.2% and 16.0% |

Read the writer column as an order of magnitude. Across repeated runs the writer's figure moved by up to threefold,
and the 500 entries/s row has come out at both 12% and 40% of a core, while each reader's figure stayed within about a
point. What holds across runs is the shape. Reader cost grows far more slowly than the rate: twenty times the entries
per second took under three times the reader CPU, because per-round overheads dominate at the low end. Polling four
times as often does not cost more per reader at this load (10.1% at 100 ms against 13.1% at 250 ms over the same 2 500
entries/s), and buys the lower lag in the table.

## Reader modes at idle and at low rates

```bash
tools/bench/workload-observation-replication/run-idle-bench.sh [results-file]
```

The script runs the three `ReaderMode` values (`Polling`, `Interrupt`, `Adaptive`) over instances × rate of `1 × 0`,
`1 × 0.2`, `1 × 1`, `10 × 0`, `10 × 0.2` and `10 × 1`, each with `engine=real`, and writes one JSON line per row with
its own `reader_mode`. The `0.2` rate, one entry every five seconds, gives `Adaptive` a row where it goes idle between
entries. At an integer rate of 1 it never accumulates the eight empty full rounds it needs to leave its busy state.

Every row runs on the product's own reader loop, `Polling` included. `Polling` subscribes to nothing and publishes no
hint, so it costs the loop's own overhead with none of the bus cost, which keeps the modes comparable.

The script starts its own Redis as `run-bench.sh` does, refuses a port that is already listening or a container that
already exists, and refuses the container name `reeve-unit-redis` and port 6379. `PORT`, `NAME`, `SECONDS_PER_ROW` and
`ROW_TIMEOUT` override the container, port, per-row duration and per-row kill timeout. `MODES`, `INSTANCES` and `RATES`
narrow the sweep (comma-separated, for example `MODES=Interrupt INSTANCES=1 RATES=1` for one row). It exits non-zero
when a row fails outright or breaks an acceptance condition, naming the rows.

It exports `DOTNET_DbgEnableMiniDump=1`, `DOTNET_DbgMiniDumpType=1`, `DOTNET_EnableCrashReport=1` and
`DOTNET_DbgMiniDumpName=<results-dir>/crash-%p.dmp` before the sweep. The role processes inherit them, so a writer or
reader that aborts leaves a `crash-<pid>.dmp` and a `.crashreport.json` with its stack next to the results file.

`--options` JSON passes through `streamload.py`'s row parser as written. The parser splits a scenario only on a comma
followed by `key=`, and no JSON key in `{"ReaderMode":"Interrupt","IdlePollIntervalMilliseconds":5000}` is followed by
`=`.

The table comes from a run of 90 s per row, two readers, 300-byte frames, a `PollInterval`
of 250 ms and an `IdlePollInterval` of 5 s. The machine was shared with other work, so read the CPU column to about a
point. The rounds column is counted, not sampled.

| Mode | Instances × entries/s | Rounds/s per reader | Reader CPU | Lag p50 / p99 |
|---|---|---:|---:|---:|
| `Polling` | 1 × 0 | 3.72 | 3.0% | none |
| `Polling` | 10 × 0 | 3.69 | 3.4% | none |
| `Polling` | 1 × 0.2 | 3.72 | 2.8 to 2.9% | 163 / 267 ms |
| `Polling` | 10 × 1 | 3.72 | 4.4% | 162 / 308 ms |
| `Interrupt` | 1 × 0 | 0.18 | 1.2% | none |
| `Interrupt` | 10 × 0 | 0.18 | 1.7% | none |
| `Interrupt` | 1 × 0.2 | 0.37 | 2.1 to 2.3% | 30 / 97 ms |
| `Interrupt` | 10 × 1 | 2.0 | 4.0% | 29 / 180 ms |
| `Adaptive` | 1 × 0 | 0.25 | 1.5% | none |
| `Adaptive` | 10 × 0 | 0.25 | 1.9 to 2.2% | none |
| `Adaptive` | 1 × 0.2 | 1.74 | 3.0% | 25 / 157 ms |
| `Adaptive` | 10 × 1 | 3.7 | 3.3 to 3.4% | 161 / 277 ms |

At idle, a reader waiting on hints runs a twentieth of the rounds of a polling one and about half its CPU, and the rest
of the idle cost is the process itself. Hints bring the first entry after a quiet spell in about 30 ms, where polling
takes half an interval on average. `Adaptive` goes busy on any delivery and stays busy for eight empty rounds, so at one
entry every five seconds it spends most of its time polling, and at one entry a second it matches `Polling` in cost and
lag. `Interrupt` coalesces hints: ten instances at one entry a second each took two dirty rounds a second. Nothing in
this range needs `Adaptive`. It is meant for a hint rate far above it, up to the 50 hints a second per instance that the
writer's batching allows.
