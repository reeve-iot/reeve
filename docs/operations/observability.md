# Observability

Reeve plugs into the monitoring you already run. Prometheus can scrape it, any OpenTelemetry (OTLP) endpoint can receive
its metrics and traces, and the logs go to standard output, where your platform collects them. Dashboards for Grafana
and alert rules for Prometheus come with it, ready to import from `deploy/observability/`:

| File | Content |
|---|---|
| `deploy/observability/grafana/dashboards/*.json` | Dashboards for Grafana 10.0 or later, including `reeve-cluster.json` (the replicas, their grains and the replica bus). They expect a Prometheus data source and tell replicas apart by the scrape target's `instance` label |
| `deploy/observability/prometheus/alerts.yml` | Alert rules: group `reeve` for every installation, group `reeve-cluster` for the replica bus and the trigger runs (the bus rule needs more than one replica to fire). Check them with `promtool check rules deploy/observability/prometheus/alerts.yml` |

The Helm chart can also bundle the dashboards as a ConfigMap and render a ServiceMonitor ([Kubernetes](#kubernetes)).

## Channels

The backend emits OpenTelemetry metrics and traces and can serve a Prometheus scrape endpoint. Both metric channels
carry the same instruments; the choice is deployment policy, not application behaviour. A blank endpoint means that
channel is off.

| Channel | Transport | Setting | Chart value | Compose variable |
|---|---|---|---|---|
| Metrics | OTLP over HTTP/protobuf | `OpenTelemetry:MetricsEndpoint` (empty: no OTLP metrics exporter) | `observability.metrics.endpoint` | `OTEL_METRICS_ENDPOINT` |
| Traces | OTLP over HTTP/protobuf | `OpenTelemetry:TracesEndpoint` (empty: tracing is not registered) | `observability.traces.endpoint` | `OTEL_TRACES_ENDPOINT` |
| Metrics | Prometheus text at `GET /metrics` | `Metrics:PrometheusEnabled` (default `false`: the route is not mapped) | `metrics.prometheusEnabled` | `METRICS_PROMETHEUS_ENABLED` |

- **Enable only the channels something consumes.** Each metrics channel is its own reader with its own copy of every
  stream, so running the OTLP push and `/metrics` together doubles the memory the points occupy (see
  [stream cardinality](#stream-cardinality)).
- **`/metrics`.** With `Metrics:BearerToken` set, a scrape without `Authorization: Bearer <token>` answers 401; unset,
  the endpoint is open. The chart enables the endpoint automatically when `prometheus.enabled` and
  `prometheus.serviceMonitor.enabled` are both true, overriding an explicit `false`; set
  `metrics.prometheusEnabled: true` for another scraper. For Compose, set `METRICS_PROMETHEUS_ENABLED=true` in `.env`
  and restart the backend. Do this whenever you load the shipped alert rules, which alert when backend metrics are
  missing. A scrape that answers 200 without a content type is turned into a failure, so a broken exporter shows as a
  failed scrape rather than an empty one.
- **Tracing is off until `OpenTelemetry:TracesEndpoint` is set.** Until then the host does not subscribe to the ASP.NET
  Core, HttpClient, EF Core, Npgsql or workflow activity sources.

Runtime and ASP.NET Core metric instrumentation are always registered. A static scrape configuration:

```yaml
scrape_configs:
  - job_name: reeve
    static_configs:
      - targets: ["<api-host>:8080"]
    authorization:
      type: Bearer
      credentials: "<token>"
```

## Health checks

| Endpoint | Contract | Purpose |
|---|---|---|
| `GET /health/live` | `200` `text/plain` `Healthy` | Liveness: healthy whenever the process runs |
| `GET /health/ready` | `200` when every `ready`-tagged check passes, else `503` | Readiness: this replica has started and is not stopping. A PostgreSQL outage does not change it |
| `GET /health/details` | `200` `application/json`. Anonymous: `{ status, checks[{ name, status }] }`. With `home.manage`: also `duration`, `unresolvedSecretReferenceCount`, `unresolvedSecretReferencesAsOf` and each check's `description` and `duration` | Report for monitors and dashboards, including checks that do not affect readiness. A caller without `home.manage` gets the anonymous form, never a 401 or 403. It answers 503 when a check is unhealthy. The secret count is per replica; `null` means that replica's scan failed or has not completed |

Unmatched routes, a bare `/health` included, return an RFC 7807 `application/problem+json` document carrying a trace
id, not a health response.

| Check | Tag | Probe | Why that tag |
|---|---|---|---|
| `postgresql` | `degraded` | Open a connection | Every replica shares the database, so replicas stay in rotation and answer with a clear error |
| `host` | `ready` | The host has started and is not stopping | A replica takes requests from the end of its start to the begin of its stop |
| `self` | `live` | None | Liveness only |
| `postgresql-replica` | `degraded` | Open a connection to `ReplicaDatabase` and check `pg_is_in_recovery()`; healthy when none is configured | Replica-safe reads fall back to the primary |
| `secret-provider-<id>` | `degraded` | Authenticated provider health request | A provider outage affects references, not the whole instance |

Only `ready`-tagged checks affect `/health/ready`.

No check reads a pool, so that one crashing plugin, or a pool that is away, does not take the replica out of rotation. A
replica whose pool is
not connected stays ready; its signals are the `Faulted` instances (on a host that cannot read the fleet, the system status line of each pooled instance that found the pool away when it
started, with the cause `Pool`, linking to the Pools tab; otherwise the cause `Pool` is read from the fleet's
reports instead, for an instance of a pool that every serving replica reports a client fault of; an instance whose own
call was running when the pool ended is a fault of its own and counts in `reeve_plugin_errors_total`, [which instances the pool's alert
counts](../architecture/plugins.md#a-pool-that-is-not-connected-raises-one-alert)), the alert
`plugin.pool_not_connected` while a replica's client of the pool is faulted ([what "not connected"
means](plugin-pools.md#what-not-connected-means)). For a
[pool](../architecture/plugins.md#the-connection-of-a-pool) that is not connected, the signals are the same instances and
the same alert, raised from the clients' faults of the replicas. The shipped Prometheus rules do not see a pool that never
connected, since it has no error count; the alert `plugin.pool_not_connected` and the health cause `Pool` do. Every pool is a workload that the workload provider runs: these are its signals, and the backend writes none of its
output; the workload's page shows its state as for any workload. A pool that is away does not change the backend pod's readiness on Kubernetes.

The permission-filtered `GET /api/system/status` adds what a probe should not expose: the security box reports
key-ring posture, the active and oldest key-encryption-key versions and the count of key rows still wrapped by an older
version (read from envelope metadata, without decrypting rows), and the configured host CA certificates. The workloads
box reads each instance's live volume status one at a time. Watch the disks of the hosts, the database and the object
storage with your infrastructure monitoring.

## What to alert on

**Alert on `/health/details`, not on readiness.** An anonymous monitor sees each check's status; read the descriptions
with a `home.manage` credential. Degraded checks never pull a pod out of rotation, so readiness alone hides them.

### The `reeve` group

| Alert | Fires when | For | Severity |
|---|---|---|---|
| `HighErrorRate` | Server errors above 5 % of requests. A device command's `502` (the plugin did not carry it out) or `504` (adapter timeout) is a device outcome and is not counted; `reeve_device_commands_total` covers device health | 5 min | Critical |
| `WorkflowExecutionFailureSpike` | Automation failure rate above 10 % | 2 min | Warning |
| `UncaughtWorkflowErrors` | `reeve_workflow_node_errors_total{caught="false"}` above 0.1 per second | 5 min | Warning |
| `PluginUnhealthy` | `reeve_plugin_errors_total` above 0.1 per second; a start that met no pool does not increment it, so the pool's alert `plugin.pool_not_connected` is what names a pool that is away | 2 min | Warning |
| `DbConnectionsExhausted` | `pg_stat_activity_count` above 80 (needs a PostgreSQL exporter) | 1 min | Critical |
| `BackendDown` | `absent(reeve_workload_instances)`: the workload gauge is observed on every scrape, so it is present whenever the backend is | 2 min | Critical |

### The `reeve-cluster` group

Replicas are told apart by `instance`. A rolling deploy replaces the replicas one at a time, so the bus rule is silenced for an
hour by a replica that started or restarted (a new `instance` label or a counter reset).

| Alert | Fires when | Severity |
|---|---|---|
| `ClusterBusReceiveShortfall` | A replica receives under half of what the others publish, for 15 minutes, outside the hour after a restart | Warning |
| `ClusterTriggerRunsDropped` | `reeve_trigger_runs_dropped_total`, `shutting_down` excepted (every deploy produces it) | Warning |

A replica that is gone stops reporting, so add an `up` alert on the backend target of your own.

### Worth watching beyond the shipped rules

- Any increase in `reeve_trigger_runs_dropped_total`: a trigger fired and its run never ran. With
  `reason="queue_full"`, 1,000 fires waited in one queue of a replica: look for automations that fire without pause, for
  many runs that sleep without parking and hold the replica's 32 places, and for a slow PostgreSQL.
- Any increase in `reeve_device_ingest_queue_dropped_total`: device ingest items were dropped before they were stored.
  With `sink_kind="history"` and `reason="budget"`, PostgreSQL does not take the history of devices.
- A gap between `reeve_cluster_bus_published_total` and `reeve_cluster_bus_received_total` for one channel: missed
  broadcasts.
- The count of automations parked in a suspended state, the depth of parked plugin updates, telemetry table growth on
  any history table with no retention policy, and the blocked-egress log.

## Error reporting

Errors can go to any service that speaks the Sentry protocol (Sentry, Bugsink, GlitchTip). The backend and the browser
application switch on separately, each with its own project DSN. Both are off by default, and neither SDK loads while
its side is off. A DSN is a project's client key and only permits submitting events.

| Setting | Chart value | Compose variable |
|---|---|---|
| `ErrorReporting:Environment` (default `production`) | `errorReporting.environment` | `ERROR_REPORTING_ENVIRONMENT` |
| `ErrorReporting:Backend:Enabled`, `…:Dsn` | `errorReporting.backend.enabled`, `.dsn` | `ERROR_REPORTING_BACKEND_ENABLED`, `…_DSN` |
| `ErrorReporting:Frontend:Enabled`, `…:Dsn`, `…:Tunnel` | `errorReporting.frontend.enabled`, `.dsn`, `.tunnel` | `ERROR_REPORTING_FRONTEND_ENABLED`, `…_DSN`, `…_TUNNEL` |

A malformed setting refuses start-up rather than reporting nowhere: a side switched on without a DSN, a value that is
not a DSN, a frontend DSN whose key has characters other than letters, digits and `_` (the browser SDK refuses it, so a
dashed UUID the service itself accepts fails here; Bugsink shows its keys without dashes), or a tunnel that is not a
path on the application's own host (absolute and protocol-relative values are refused). The chart refuses the render
for a missing DSN.

**Backend.** Unhandled request exceptions and log events at Error and above become events; Information and Warning log
events ride along as breadcrumbs. The release is the backend's informational version. The SDK posts through the egress
guard like every outbound client, and follows no redirects, because its authentication header would travel with them.
A service on a private address needs a `PrivateHost` entry in the egress allowlist (the panel, or `Managed:Egress`);
a `Host` entry also works, but any `Host` entry rejects every host not on the list. A refused post shows in the blocked-egress log under the subsystem `core:error-reporting`. Events carry no
user, cookies or request bodies. The SDK does not wrap the backend's other HTTP clients, so plugin and workflow calls
get no trace headers or breadcrumbs from it. A network policy of your own has to allow egress to the DSN host's port; see
[Network policy](deployment.md#network-policy).

**Browser.** At start the application reads `GET /api/client-config`, which answers without a session because the
sign-in screen reports too; it carries only the frontend DSN, tunnel, environment and release (values every visitor's
browser receives anyway) and nothing while the frontend side is off. Reported are errors caught by error boundaries,
route errors (tagged with the route pattern; a route that does not exist is not an error), uncaught errors and unhandled
promise rejections. Events carry no user, cookies, headers, bodies or query strings, and the application's API calls get
no trace headers. The production CSP allows `connect-src 'self' wss: https:`, so a DSN host reached over plain HTTP needs a
tunnel.

**Tunnel.** With `Tunnel` set, the browser posts each event to that same-origin path instead of the DSN host. Route the
path to the service's envelope endpoint (`/api/<project>/envelope/`) in the ingress or gateway: it keeps the service off
the public internet and out of reach of content blockers. Empty posts straight to the DSN host.

**Source maps.** The bundle is built with hidden source maps and debug IDs; the image serves no maps. The `sourcemaps`
target of `frontend/Dockerfile` holds the bundle with its maps, for upload by the Sentry CLI (`sentry`, from `@sentry/cli` 4):

```bash
docker buildx build --target sourcemaps --output type=local,dest=./sourcemaps frontend
SENTRY_HOST=https://errors.example.com sentry sourcemaps upload ./sourcemaps
```

Debug IDs come from the files' content, so upload from the same build that produced the served image.

## Metrics

### Meters

| Meter | Emitted by |
|---|---|
| `Reeve.Domain` | Workflow execution, device commands, authentication, realtime delivery, discovery, the cluster bus |
| `Reeve.Analytics` | Analytics query routing |
| `Reeve.Workloads` | Managed workload instance state |
| `Reeve.MediaPlane` | Viewer negotiations through the media plane, when viewer STUN is configured |
| `Reeve.Helpers` | Helper evaluation: requests triggered, dependency rows |
| `Reeve.Infrastructure.Observability` | The secret-masking registry (`reeve_known_secret_*`) |
| `Microsoft.Orleans` | Microsoft Orleans, the library the backend cluster is built on: messages between the replicas, the list of running replicas, the work each one holds, saved state and scheduled wake-ups. The instruments and names are Orleans' own; in them a silo is a replica, and a grain is a piece of work that one replica holds at a time |
| `Reeve.Plugins.*` | Any loaded plugin, by wildcard; a plugin is collected from its pool process |

### Plugin meters

A plugin names its meter in `Reeve.Plugins.*` and is collected with no host change; the host knows about no specific
plugin. A plugin is heard in the pool process: the pool reports what it hears to the backend every five seconds, and the
backend records it on meters of the same names, instruments and tags, which the exporters read like any other. A value
reaches the exporters up to five seconds after the plugin records it.

- **Every series carries the label `pool_process`, and the Prometheus endpoint writes it twice.** It names the pool
  process that reported the series, its address and a number that is new at every start (`192.0.2.10:11111@123456789`),
  so a pool with several processes gives one series per process. The label is also a tag of the meter's scope, which
  keeps the processes' streams apart in the SDK, and the Prometheus exporter writes the scope tags as `otel_scope_*`
  labels, so each series carries both `pool_process` and `otel_scope_pool_process` with the same value. A plugin's total
  is `sum without (pool_process, otel_scope_pool_process)`. A plugin tag of that name is refused: the pool leaves the
  instrument that carries it out of its report and logs the instrument with the reason in its own log, and drops a
  measurement that carries it and counts it in the dropped warning below. A pool process that restarts has a new number,
  so its series are new and a counter starts from zero. The series of a process stop within 15 s after it is declared
  dead or gone from the list of the pool's replicas, and those of a pool that has ended stop the same way. A process
  that is stopping keeps reporting until it ends, so its series stay until then. A backend replica holds the
  series of at most 20 processes of one pool, and refuses the reports of a further process with `busy` (the pool logs
  `busy` as the reason a report was not delivered); the backend logs one warning naming the pool and the cap, and again
  only after the pool has dropped below the cap, and a process that left the pool is released at the next sweep. While
  the backend holds the series of at least one process of a pool, it reads the list of the pool's replicas every 15 s,
  and drops all series of the pool when the list holds none. A list that cannot be read leaves them as they are.
- **What grows with the processes.** The SDK keeps one stream per instrument, meter scope and reader, and every pool
  process is its own scope, so the streams of a plugin are its instruments times its pool processes times the readers
  (the Prometheus endpoint and the OTLP exporter are two). The SDK allows 1000 streams per reader by default, and
  streams beyond that are silently ignored. `OpenTelemetry:MetricCardinalityLimit` bounds the series of one stream, not
  the number of streams. The SDK also raises a `DuplicateMetricInstrument` event on its own event source for each
  instrument of the second and later process of a meter; it is harmless.
- **A restart of the pool resets the plugin's counters**, as a restart of the backend does.
- **Spans and runtime metrics of code in the pool are not exported.** See [Traces](#traces).
- **The measurements of the last seconds before a pool stops are lost.** The pool sends no final report: it tears down
  after it has left the pool.
- **A pool collects at most 256 meters and 1024 instruments** of the namespace, with bounded names, tags and series per
  instrument (the limits are listed in
  [plugin authoring](../development/plugin-authoring.md#user-interface-diagnostics-and-telemetry)). What is over a
  limit is left out, never cut.
- **The warning `The pool dropped <n> plugin measurements before they reached the backend.`** means the pool left out or
  lost n measurements since its last report: a measurement over a limit (a whole-number value beyond 2^53 included), a
  value that is not finite, a negative delta on a counter, or a report the backend did not receive or refused.
- **A pooled plugin's log.** The pool writes the plugin's log lines to its output under the plugin's category, and they
  are not in the backend's log: read them in the log of the pool's own workload, shown in the UI's workload logs, or, for
  a Manual pool, in the output of the container where you run it. The pool drops a line when its console queue is full.
- **The pool's own warnings.** A pool writes them to its output, which is not in the backend's log: it is in the log of
  the pool's own workload, the container or pod the workload provider runs for it. An installation that keeps Warning and above
  in the backend sees none of them, only the backend's warning above; read the pool's own log for the cause (see
  [troubleshooting plugins](troubleshooting.md#plugins)). The lines are:
  - `The instrument <name> of the meter <meter> is not collected: <reason>.` names an instrument the pool refuses,
    among other reasons because the pool has used every identifier it can number meters and instruments with.
  - `An instrument of a plugin meter could not be handled and is not collected.` an instrument that failed while the
    pool took it up.
  - `A metrics report was not delivered: <code>. Its measurements are counted as dropped.` a report the backend
    answered with a failure, and `A metrics report was not delivered because of an unexpected error. Its measurements
    are counted as dropped.` one that failed otherwise.
  - `<n> observable instrument callbacks failed during the flush; the other callbacks are reported.` callbacks that
    threw. The line appears when the number of failing callbacks differs from the previous flush's, not on every flush
    while the same number keeps failing; a different set of failing callbacks of the same size stays silent.
  - `The observable instrument callbacks ran without a failure again after <n> rounds with failures.` (Information)
    the first flush without a failing callback after flushes with failures, logged once; after a single such flush
    the text reads `after 1 round with failures`.
  - `The plugin metrics loop failed and reports no more measurements.` (Error) means the pool reports nothing more
    until it restarts.

### Conventions

- **Labels are bounded.** No label carries an unbounded value: trigger drop metrics, for example, carry no
  automation label.
- **Store-sampling gauges emit every state on each scrape**, 0 when absent, so a value that empties reports 0 instead
  of going stale. A store they cannot read publishes no measurement at all, so the series goes stale rather than
  reporting zero; a stale series is not "none".
- **Pushed per-instance gauges stop tracking beyond a cap.**
- **Cluster-wide gauges are reported by every replica.** Where a gauge reads the shared store (for example
  `reeve_workflow_active_suspensions`), every replica reports the same number: take one replica's, or the max, never
  the sum.

### Stream cardinality

Every metric stream (one instrument, per reader) allocates room for its cardinality limit, the number of distinct label
combinations it keeps, when the instrument is first seen, and holds it for the process lifetime. The host sizes the
limits itself:

| Streams | Limit |
|---|---|
| Every stream | `OpenTelemetry:MetricCardinalityLimit`, default 64; most labels are fixed enums |
| `dotnet.exceptions`, `reeve_plugin_errors_total`, `reeve_device_commands_total`, `reeve_discovery_scan_duration_seconds` | At least 200: a series per exception type or per installed plugin |
| Every `Reeve.Plugins.*` meter | At least 200: labels the host never sees |
| `reeve_workflow_node_errors_total`, `reeve_workflow_supersession_total` | At least 1 000 |
| `aspnetcore.routing.match_attempts` | At least 1 000: route template times match status |
| `http.server.request.duration` | At least 2 000 |

The per-instrument values are floors: a configured default above them applies to those instruments too. A stream that
sees more label combinations than its limit keeps counting; further measurements land in one extra series tagged
`otel.metric.overflow="true"`, so totals stay correct while the breakdown is lost. A pool keeps at most 2000 label
combinations of one plugin instrument in each five-second report; the limit above applies to what the backend records.
If that series appears on a dashboard, raise `OpenTelemetry:MetricCardinalityLimit`; each step costs memory for every
metric, per enabled reader.
The price is paid per reader: the two readers of a pod with about 100 instruments hold about 4 MiB of points between
them, and turning off the reader nobody consumes halves that. Histograms keep the bucket boundaries their instrument
advises.

### Metric families

| Family | Labels | Reads |
|---|---|---|
| HTTP server request duration | Method, status code, route; `error_type` on server errors only, naming the unhandled exception's type or the status code | Request rate and latency |
| Automation executions and duration | Status, trigger type | Throughput and failure rate; status is `succeeded`, `failed`, `cancelled` or `timed_out` |
| Plugin errors | Plugin | Per-plugin health |
| Device commands | Plugin, result | Actuation volume and failure by integration |
| Real-time messages sent | Filtered | Push activity |
| Login attempts | Result | Authentication health |
| Analytics routing | Source (`raw` or `hourly`) | Which store analytics queries land on; a ratio near zero or one means the routing threshold is mistuned for the workload |
| Database activity and query timing | — | Connection pressure and slow queries |

To compare the query plan and timing of a changed statement against the current one on a scaled copy of production
data, use `tools/sql-plan-compare`.

### Instruments

| Metric | Type | Labels and notes |
|---|---|---|
| `reeve_workflow_executions_total` | counter | `status`, `trigger_type`. A run is counted at most once, when it ends, with no `trigger_type`; a crash right after the finishing commit loses the count |
| `reeve_workflow_execution_duration_seconds` | histogram | `status`, `trigger_type`. The duration runs from the run's grant to its end, parks included, with no `trigger_type` |
| `reeve_active_workflows` | up-down counter | Absent until a workflow first runs. A run counts only while a replica executes it, not while it is parked. A process that dies takes its share of the count along |
| `reeve_workflow_run_image_size_bytes` | histogram | No labels. Size of the image each commit of a run stores. Buckets from 1 KiB to 16 MiB |
| `reeve_workflow_node_errors_total` | counter | `block_type`, `policy`, `caught`, `exception_type`. `caught` says that the node's error policy or an enclosing try/catch handled the error |
| `reeve_workflow_supersession_total` | counter | `workflow_id`, `mode`, `outcome` |
| `reeve_workflow_debug_sessions_total` | counter | `outcome` (`completed \| failed \| cancelled \| killed \| abandoned`) |
| `reeve_workflow_debug_pause_duration_seconds` | histogram | — |
| `reeve_workflow_active_suspensions` | observable gauge | `kind` (`trigger \| template \| sleep`). Parked runs, read from the store once per collection and per reader: `trigger` includes a wait on a device property and a `WaitTemplate` that reads helpers and not the time, `template` is a wait that is rechecked on a timer, and a run waiting to retry is not counted. Every replica reports the same cluster-wide number |
| `reeve_trigger_runs_dropped_total` | counter | `reason` (`queue_full \| shutting_down`) |
| `reeve_device_commands_total` | counter | `plugin`, `result` |
| `reeve_device_ingest_queue_dropped_total` | counter | `sink_kind`, `reason`: device ingest items dropped |
| `reeve_device_ingest_batch_size` | histogram | `plugin_type`: state updates per device ingest batch; buckets end at 50, the most one batch takes. Mostly `le="1"` means updates arrive further apart than `DeviceIngest:BatchWindow`, so the per-batch device view is loaded once per update |
| `reeve_plugin_errors_total` | counter | `plugin`, `error_type` |
| `reeve_auth_logins_total` | counter | `result` (`success \| failure \| locked`) |
| `reeve_signalr_messages_sent_total` | counter | `filtered` (`true \| false`; `true` marks a send that reached fewer users than were eligible) |
| `reeve_discovery_candidates_total` | counter | `type` |
| `reeve_discovery_scan_duration_seconds` | histogram | Per provider |
| `reeve_matter_bridge_button_presses_total` | counter | `outcome` (`delivered \| deduplicated \| send_failed \| forwarded`) |
| `reeve_cluster_bus_published_total` | counter | `channel`, counted once per message that is sent to at least one other replica |
| `reeve_cluster_bus_received_total` | counter | `channel`, counted once per subscriber |
| `reeve_workload_instances` | observable gauge | `state`, read from the repository on every scrape |
| `reeve_media_plane_viewer_negotiations_total` | counter | `result` (`connected \| fell-back \| no-fallback \| unreported`), `pair` (`lan \| public-port \| stun \| relay \| none`), `viewer_network` (`home \| outside \| unknown`), `plane_srflx`; counted by the replica that served the session, never an address, user or camera |
| `reeve_helper_evaluations_triggered_total` | counter | `trigger_source` (`device \| helper`) |
| `reeve_helper_dependencies_registered` | up-down counter | — |
| `reeve_known_secret_oversized_registrations_total` | counter | Observed secret values skipped by the masking registry for size ([secret masking](#secret-masking)) |
| `reeve.analytics.routing` | counter | `source` (`raw \| hourly`) |

## Traces

Two activity sources are registered by the application itself, beside the auto-instrumented ASP.NET Core, HttpClient,
EF Core and Npgsql spans.

**`Reeve.Infrastructure.Automations.WorkflowEngine`**:

```text
trigger.fire                              one span per fire that was queued for its start
  └── trigger.run                         automation.id, trigger.id
        └── (EF Core, HTTP, Npgsql spans from auto-instrumentation)
```

A run has no span of its own, and neither has a block.

The pool process exports no traces and no metrics of its own runtime, and neither does the process of a native plugin. The HTTP client spans and the runtime metrics
describe the backend process, so a plugin's HTTP calls, threads and allocations are in neither, and the pool's
memory is visible only as the container's. A plugin's own meters are collected ([plugin meters](#plugin-meters)); an
`Activity` a plugin starts is not exported.

An inbound request span carries the HTTP semantic-convention attributes ASP.NET Core sets, each once. Its `url.query`
keeps the parameter names and redacts every value.

**Spans carry no secrets.** Workflow input and output values, authentication tokens and signing keys, and broker
passwords or connection strings are omitted. An outbound HTTP span made through the plugin or workflow egress pipeline
carries no path text in `url.full`: the route template the plugin names, or a keyed fingerprint, stands in for it,
because a plugin's path can carry a token. A plugin's calls run in the pool process, which exports no span.
Anything added to a span is checked against that list.

## Logs

Logs go to standard output for the platform to collect. HttpClient request logs default to Warning; set
`Serilog__MinimumLevel__Override__System.Net.Http.HttpClient=Information` to see each request.

Two application-level logs are read through the interface rather than through log aggregation:

- **The blocked-egress log** records every refused outbound call with host, port, reason, subsystem and the plugin or
  automation it belongs to, so you can see at once when a refused call is why an integration gets no answer.
  `egress.view` reads it.
- **The plugin call log** summarises every outbound call through the vended client: method, host, path, status and
  duration. The calls of a plugin in a pool are lines in the binding's log instead
  (the instance's or the scope's, in the pool's own log) that end with
  "(reported by the plugin process)". Bodies, headers and the query string are never captured, nor is the path's text, since plugins carry
  credentials there (a webhook token, a bridge key): the log shows the route template the plugin names for the request,
  or `/<redacted:1a2b3c4d>`, a fingerprint that is equal for equal paths within the process that wrote the line (the
  backend, or for a plugin the pool process, whose key changes when it restarts) and shows nothing of the path.
  The HTTP Request block of a workflow keeps the path in the run log, which only those who can view the workflow's runs
  read.

Permission denials are logged with the exact missing code; the client sees a generic message.

**Levels worth knowing:**

- A `/health/ready` 503 whose only cause is that the replica starts or stops logs at Information. Any other unready answer
  logs at Error.

### The end of a workflow run

A run that completes logs nothing. A cancelled or timed-out run logs a line at Information. A failed run logs a
Warning when its target was removed or is offline, and otherwise an Error with the node, block type, code and message.
Each line names the workflow, the run and, when there is one, the automation. A run ended by name has no failure detail
in the log: open the run history. A failed attempt that is retried is not the end of the run.

### Secret masking

The host masks registered secret values immediately before configured Serilog sinks receive each event, and in
exported span attributes and status descriptions. Mutable span tags are rewritten; an immutable span event or link
that contains a match causes the span to be dropped before export.

| Entry class | Registration source | Lifetime and bounds |
|---|---|---|
| Configured secrets | Start-up configuration values whose keys identify passwords, secrets, tokens or signing keys, including the passwords parsed from database connection strings | Process lifetime; never evicted |
| Source-keyed current values | Integration, trigger, plugin OAuth, repository credential, config-flow and sensitive runtime-settings stores; resolved secret references keyed by their full reference string | Kept while current for their source key; on rotation the previous value stays for `Observability:KnownSecrets:RotationRetention` (24 hours). A reference is registered after successful resolution and refresh; a failed resolution registers nothing |
| Observed values | Plugin Data Protection protect and unprotect, unkeyed trigger and config-flow observations | LRU pool bounded by `Observability:KnownSecrets:MaximumValues` (20 000) and an estimated `MaximumMemoryBytes` (32 MiB); each value is capped at the smaller of `MaximumObservedValueBytes` (16 KiB) and one sixty-fourth of the pool budget. Oversized values are skipped and counted in `reeve_known_secret_oversized_registrations_total` |

`MinimumLength` defaults to eight characters. Matching covers percent-encoded, form-encoded, JSON-escaped and
base64/base64url substrings. Every new pattern rebuilds the matcher under a lock, so masking runs on an immutable
snapshot at the cost of work proportional to all registered patterns for each new value.

The matcher cannot recover a hashed, truncated or split value, workload container stdout, workflow run payloads or
memory dumps, and the `[start]` and `[managed]` lines a failed start writes to standard error bypass Serilog. Masking is a safety net:
code still avoids logging secrets, and workflow payload key masking stays in force. A pooled plugin's log lines are
written by the pool to its own output and never pass the backend's sinks, so they are not masked: a plugin that logs a
secret has a bug. Whoever can read the pool's workload log reads them unmasked, which takes `integrations.manage`
(workload logs); the diagnostics log needs `users.manage` and the replica log `home.manage`.

## The audit trail

The audit trail tells you who changed what, and when. Every privileged mutation writes a row: user and role
administration, plugin install, configuration and uninstall, automation version rollback, repository credentials, egress
changes, self-service password change, token issue and revocation, every second-factor lifecycle event, and any role sync
that changed a role set. Control of devices and scenes writes no row
([what is left out](../architecture/security/secrets-and-audit.md#the-audit-trail)). Anything that changes what an
account can do, or how it signs in, writes its row in the same save as the change, so the trail can neither describe a
rolled-back demotion nor miss a committed one. Metadata never carries a
plaintext secret; credential events record the identifier only.

Keep write access to the database to the backend and its operators, and keep backups that a database writer cannot alter.
The rows carry no append-only constraint and no hash chain, so somebody who can write to the database can rewrite the
trail without a trace. Read it as evidence for an operator, not as a tamper-proof record ([security
boundaries](../architecture/security/known-limitations.md)).

Plugins report operator-actionable problems through a separate issue registry with a stable code and a severity,
optionally with a fix hint and a guided repair ([repairs](../reference/repairs.md)). Health checks answer "is the system
up" and the audit trail answers "who did what"; neither is where an operator finds "this bridge needs re-authorising".
Issue metadata is visible to any administrator, so a plugin never puts a secret in it.

## Kubernetes

| Value | Effect |
|---|---|
| `prometheus.enabled`, `prometheus.serviceMonitor.enabled` | Renders a ServiceMonitor (interval `30s`, scrape timeout `10s`, extra `labels`, `honorLabels`) so the Prometheus operator discovers the backend, and turns `/metrics` on |
| `metrics.bearerToken`, `metrics.bearerTokenSource` | The scrape token. With a ServiceMonitor, Prometheus reads it from the rendered Secret, so the source is an inline value, an existing Secret or an external secret; a `file` source has no Secret to reference and is refused |
| `grafana.dashboards.enabled` | Bundles the dashboards as a ConfigMap labelled for a Grafana dashboard sidecar (`grafana.dashboards.label`, default `grafana_dashboard`, value `"1"`) |
| `observability.metrics.endpoint`, `observability.traces.endpoint` | The OTLP endpoints |

A workload can declare a metrics port and path in its manifest, which renders a named service port plus scrape
annotations; no custom resource is needed. **Per-node workloads need node-level scraping**: a host-network workload's
scrape annotations are emitted on its Service, and a ClusterIP Service round-robins across the per-node pods, so
annotation-based discovery samples one node per interval. Scrape the node addresses directly for per-node metrics.
