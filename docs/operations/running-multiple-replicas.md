# Running multiple replicas

Reeve can run as several backend replicas side by side. Each of them answers the browsers and phones in the house, and when one stops, the others take over its work. PostgreSQL holds the shared state, so a replica can come and go without anything to copy or move.

Read this page before you scale the backend out. It covers what to configure, what you will see and what to plan for. The design behind it (PostgreSQL as the arbiter, grains for work that runs once, configuration in memory) is in [the cluster architecture](../architecture/cluster.md).

The backend always runs as a cluster, whether it has one replica or many. You don't have to declare it, and a single replica has every feature. What the cluster needs runs at every replica count:

- the Matter bridge's state and button-press messages between replicas
- the list of running replicas behind the status page
- [requests between replicas](#requests-between-replicas) and [how configuration reaches every replica](#how-configuration-reaches-every-replica)

The replicas talk to each other over mutual TLS on the TCP port `BackendCluster:SiloPort` (11111), and together they form the backend cluster ([how it works](../architecture/cluster.md#the-backend-cluster)). The list of running replicas is kept in the [cluster store](deployment.md#the-cluster-store). A replica that cannot join the others, or that they declare dead, ends its process, and the container runtime starts it again. One that is cut off from the database ends once it [reaches the database again](#requests-between-replicas). Scaling out needs no change for it; the chart sets the address and port ([Network policy](deployment.md#network-policy)).

## Scaling out

**Helm.** Raise `replicaCount` to N. A single replica already runs as a cluster, so no first step is needed.

**Compose.** Set `REPLICA_ID=reeve-backend` in `.env` if you want another id, run `docker compose up -d backend`, and when it is healthy apply `docker-compose.multi.yml` to start the peers. The base file defaults the id to `reeve-backend`; the overlay gives each peer its own id.

**Docker workloads.** The Docker workload provider drives the one daemon its backend reaches. Either every backend replica reaches the same Docker socket, or only one replica runs. Reeve does not check this (see [the Docker workload provider](#the-docker-workload-provider)).

**Frontend fleet.** The chart's `replicaCount` sizes the backend fleet and, unless overridden, the frontend fleet. Set `frontend.replicaCount` to scale the stateless SPA independently. Frontend pods prefer separate nodes by default, and `frontend.affinity` replaces that preference. The top-level `affinity` applies to backend pods only.

## What becomes mandatory

| Requirement | Why |
|---|---|
| A non-blank `REPLICA_ID` or `Workflow:Engine:ReplicaId`, unique to each replica | Cluster membership and the replica id plugins read (`IPluginHostServices.ReplicaId`) use this one identity. Start-up refuses a host without either setting and names both in its error. With duplicate ids a request to one replica can reach the other ([replica identity](#replica-identity-and-status)). |
| `ForwardedHeaders:Enabled=true` (the chart's default), the ingress inside the trusted networks (the private ranges unless `forwardedHeaders.trustedNetworks` is set), and every proxy in front of the ingress counted in `forwardedHeaders.forwardLimit`, trusted and passing the client address on | Otherwise the per-address sign-in and 2FA limits and the failed-login lock see the ingress's address for every client. One client can then spend every user's budget, and one person's wrong passwords block everyone. Every replica must carry the same trust configuration, or the lock counts differently on each. See [configuration](configuration.md#rate-limiting-and-shedding). |
| Every replica stopped for a release with a migration | A replica that has to migrate does not start while another one runs. One that crashed counts as running until 110 seconds after its last heartbeat, so an upgrade right after a crash waits up to two minutes. Among replicas that start together, one migrates under a lock and the others wait for it ([the full stop](upgrading.md#the-full-stop)). |
| A session-affine route for the database pool | Start-up takes session-level advisory locks on it, so a transaction-pooling proxy must not reassign the session without clearing advisory locks. Use direct PostgreSQL or session pooling for `Database:Pool`. |
| `transaction_timeout` and `statement_timeout` at 0 | A timeout cuts long migrations and storage transfers ([database session settings](#database-session-settings)). |
| The same shutdown timings on every replica | One replica's wait covers its peers' budgets ([timings](#timings)). |
| A fixed replica count | You set it yourself: `replicaCount` on Helm, the Compose files on Compose. The chart renders no autoscaler. |

## Requests between replicas

A request one replica sends another goes over the backend cluster, straight to the replica it names, at every replica count: a replica's report, its logs, its restart ([logs and
restart](../architecture/cluster.md#logs-and-restart-ask-one-named-replica)), and the Matter bridge's pairing actions and resync, which go to the replica the bridge is connected to.

A replica is **running** while its silo is active. One that stopped, or that Orleans declared dead, is not.

A replica that cannot reach the database while the others can leaves the cluster after two to two and a half minutes. Until then the work it does for the home stands still. Then another replica logs a warning with its address, and that work moves to the others. It restarts by itself within about a minute after it reaches the database again. An outage of the database for all replicas, or a database that takes no writes, removes none of them ([details](../architecture/cluster.md#a-silo-cut-off-from-the-database)).

A request through the `/api` proxies has 120 s to answer. A polling step's single submit may run for up to `ConfigFlow:PollingSubmitTimeoutMs` (180 s), but the `/api` proxies (the frontend image, the Compose balancer and the chart's ingress) cut the request at 120 s. The step then gets a 504 with no error code from the proxy, which the web application does not retry. A plugin keeps each poll short by running a long operation in the background and answering the poll at once.

**Manual device redescribe** runs in the [background step](#background-steps) `device-redescribe`, which asks the plugin
instance in its pool. An instance that is not running produces `failed/plugin-not-running`. While the pool is not connected, the job is
tried again until its deadline, and then fails with the same reason.

## Load balancing without session affinity

The ingress needs no session affinity. Plain round-robin works, and so does a controller with no cookie persistence at all, such as Cilium's Gateway API implementation. The web application and the companion app open the hub WebSocket directly instead of negotiating a connection id first, so one connection is one request, and the cluster bus carries every group and broadcast to whichever replica holds the socket. The route to the backend must pass WebSocket upgrades, because nothing falls back to server-sent events or long polling.

Everything else a client does across requests (sessions, OIDC, passkey and TOTP challenges, plugin OAuth, widget previews) is held in PostgreSQL or a signed cookie, whatever the replica count. A config or repair flow is held in the memory of one replica and reachable from all of them. Every second-factor attempt, challenge and one-time token is spent atomically in PostgreSQL. Rate limits count per replica. See [authentication](../architecture/security/authentication.md).

### Clients that negotiate need affinity

The hubs still answer the SignalR negotiate call (offering the WebSocket transport only). A script built on a stock SignalR client, or a companion build that negotiates, connects fine against one replica or behind a sticky balancer and fails with an unknown connection id behind a round-robin one. Keep cookie affinity on the ingress until every such client is updated. The chart sets none. On ingress-nginx, add it under `ingress.annotations`:

```yaml
ingress:
  annotations:
    nginx.ingress.kubernetes.io/affinity: "cookie"
    nginx.ingress.kubernetes.io/affinity-mode: "persistent"
    nginx.ingress.kubernetes.io/session-cookie-name: "reeve-affinity"
    nginx.ingress.kubernetes.io/session-cookie-path: "/"
    nginx.ingress.kubernetes.io/session-cookie-samesite: "Lax"
```

### Config and repair flows across replicas

A flow runs each step on the replica the submit reaches, one step at a time. Its state is in the memory of one replica, normally the one that started it, so the flow ends with that replica and is started again.

Work that a plugin keeps in memory for a flow stays in the plugin's pool, whichever backend replica a step reaches.

| Answer | Meaning | Client behaviour |
|---|---|---|
| `409` | Another step of the flow is still running. | Shown to the person. |
| `503` `PLUGIN_TYPE_NOT_LOADED` | The replica running the flow does not offer its plugin type: it refuses the installed version. The flow is kept. | Retried for 249 s. A start is not retried. If it persists, the replica's log names the reason; install a version this backend supports. |
| `504` with no error code | From the proxy, for a step that ran past its 120 s. | Not retried. |
| `410` | The flow finished, was aborted, ran out or ended with the replica that held it. | The person starts it again. |

### The Compose multi-replica stack

`deploy/docker-compose.multi.yml` adds two peers (`backend2`, `backend3`) and a `balancer` in front of all three.

| Topic | Behaviour |
|---|---|
| Balancing | The balancer (`deploy/balancer/nginx.conf`) is plain round-robin with no affinity, so one browser's consecutive requests land on different replicas, as behind an affinity-free ingress. The frontend's nginx proxies to the name `backend`, which the overlay links to the balancer for the frontend alone. Docker's embedded DNS is re-read every 5 s, so a recreated replica is found on its new address. The `X-Reeve-Upstream` header carries the address of the replica that answered. |
| Retries | A replica that does not accept a connection within 2 s is skipped, whatever the method, because nothing was sent yet. A `503` of an idempotent method (a GET) is resent to another replica, and one of a POST or PATCH is not. There are up to three tries, and nothing is resent once 5 s have passed, so a slow request reaches one replica only. A GET that still ends in the balancer's own 502, which happens when a replica leaves the list while the request waits for it, is sent once more. When every replica answers 503, the client sees that 503. A 503 never ejects a replica from rotation (`max_fails=0`), or a fleet-wide 503 would answer 502. `deploy/scripts/balancer-retry-check.sh` runs the real balancer configuration against stub replicas to check this. |
| Readiness | nginx open source counts only connect errors and timeouts as failures, so a replica that listens but fails `/health/ready` stays in rotation. |
| Timeouts | `/api/` and `/` are read for 120 s, long enough for a plugin install with an inline pull. `/hubs/` and `/ws/` stay open for an hour. The balancer adds no request-size limit of its own. The frontend's nginx enforces them. |
| Forwarded hops | The balancer appends itself to `X-Forwarded-For`, so the replicas unwind two forwarded hops (the frontend's nginx and the balancer) from `TRUST_SUBNETS`. Unset, that trusts loopback and the private ranges, which also trusts every other container reachable on them (workload sidecars, the Docker gateway). Narrow it to the project network's own subnet if that matters. Every replica carries the same trust. |
| No Docker workloads | No replica has the Docker socket, the `docker` group or the `reeve-workloads` network. The Docker workloads overlay is for a single backend, so leave it out. Workloads run on the Manual provider with the adapter on the host. |
| Per-replica state | No replica keeps plugin files on a volume. Every replica carries the same set of Android passkey origins (`AUTHENTICATION__WEBAUTHN__ANDROIDOWNBUILDORIGIN`, generated with `mobile/tools/apk-key-hash.sh`). |
| Shutdown | Each peer sets `stop_grace_period: 55s` and `Hosting__ShutdownTimeoutSeconds: "45"`, so the stop ends before the container is killed. |

### What trails a change made on another replica

Plugin install and instance changes, config and repair flows, the restart of a named replica, workflow deletion, the object-storage switch, the identity-provider session refresh and the second-factor counters hold on any replica. The behaviours below remain per replica. Cookie affinity would only hide some of them from the user who made the change, so you don't need to add it for their sake.

| Area | Effect behind round-robin |
|---|---|
| Replica-count consumers | The device event sink reads the declared count. Workload session relays and defaulted cluster-port warnings run on every replica. The Matter state publisher runs on every replica, and the database probe on the one the bridge is connected to. |
| Matter bridge | State and button presses behind round-robin are in [the Matter bridge guide](matter-bridge.md#how-commands-behave-across-replicas). |
| Device and energy access | Every access check (device reads, lists and commands, camera media, analytics and utility meters) and every realtime push is decided from the `access` configuration state each replica holds. A role, override, time window or user-status change is honoured at once on the replica that saved it and within moments on the others. A replica that has not loaded the state yet refuses an access check with 503 and sends no push. A replica cut off from the database keeps the last rights it loaded. |
| Automations and helpers | An automation or trigger edit is in effect on a replica once it has loaded the edit: each builds its trigger index from the configuration it holds. Until then it can still start an automation that was switched off or edited, with the workflow, inputs and debug mode it had before, wake a run that waits for such a trigger, and accept a webhook secret that was replaced. An `All` automation whose other triggers were edited or removed elsewhere is started or held back by the older set for as long. Before a schedule or a webhook call is refused because the loaded copy does not agree with it, the automation is read from PostgreSQL, so a new or just enabled one starts at once on any replica. A helper edit or a device rename re-wires a replica's helper graph when the replica has loaded it. |
| Workflows | Until a replica has loaded a change, it can still start a workflow that was just switched off, or its previous version. A workflow that was just created or first published can be run on every replica at once. |
| Device lists | A replica holds the state of a device in memory and stores a change within 250 ms, and a report that changes nothing but the time within a minute. A list served by another replica shows the change once it is stored, so it can be behind a push by that much. The values on the page of one device are always the held ones; the last-seen time of its sources follows like a list. |
| Egress allowlist | Each replica checks against the allowlist it has loaded. |
| Plugin instance page | The blocked-outcome fields (*Rejected*, *Backend too old*) describe the replica that served the page; for an instance that runs in a pool they are empty there. The loaded build comes from the pool's status report for such an instance, one or two status intervals after the pool reads it, and is empty while that report is not read. The health badge names the replica the health comes from. Reload completion is reported once the replica that ran the reload, the host for such an instance, reports healthy or running in the fleet health. A workload the operator switched to Manual keeps its Docker binding, so its logs and status are unavailable on every replica that mounts no Docker socket until it is reinstalled on Kubernetes or run on a backend that mounts the Docker socket. |
| Install remedy badges | Remedy bookkeeping is in memory, per replica, one slot per instance. *Backend too old*: this backend does not provide the SDK or the .NET version the build needs, and the reason names it; a restart does not change that. *Rejected*: the replica refuses the installed version for another reason, which the badge names. A successful start of the instance clears a badge, and a later install replaces or clears it. Only the replica that served the install writes *Rejected*; a start or reload on any replica can write *Backend too old* ([the outcome table](../architecture/plugins.md#an-install-reports-why-its-version-is-not-offered) holds the conditions). |
| Cross-replica commands | Opening a Matter bridge pairing window, rotating its code and removing a fabric answer 200 only once the bridge's own report shows the result, whichever replica served the call and whichever the bridge is connected to. A resync answers 200 once the link has requested the rebuild. A 400 means the bridge is not connected or its link does not run. A 503 with `Retry-After: 1` means the replica does not know yet where the bridge is connected, so nothing ran. A 504 means no confirmation came in time and the outcome is unknown. |
| Device source removal notice | When an operator removes a device source or a whole device, the replica that served the DELETE tells the owning plugin (if it implements `IDeviceSourceRemovalHandler`) once the removal has committed, from a detached task bounded to 30 s. A replica that stops between the commit and the call, a timeout or a plugin failure leaves the plugin untold, and nothing retries. |
| Plugin instance deletion notice | The replica that served the DELETE tells the plugin (if it implements `IInstanceRemovalHandler`) and waits up to 15 s. If that replica stops meanwhile, the instance stays marked Deleting, and nothing continues on its own. Delete it again after 30 s on any replica; the plugin is then told again. |
| Plugin permission grants | A permission change reaches every replica as a change of the plugin configuration. The pool's supervisor reloads the instances of that type, and each replica rebuilds disagreeing plugin alert subscribers. The convergence repeats after 1, 5 and 15 seconds and then every 60 seconds until everything agrees. The supervisor retries a start that failed. An unreadable grant row keeps the old grant until the database answers. A start whose grant identity could not be resolved runs on an empty grant until the next change or restart corrects it. The reload is a stop and start, so a plugin holding work between calls loses it. |
| Object-storage backend switch | Each replica keeps in memory which backend is active and whether a switch is open. A message from the replica that changed it arrives within moments. A replica that missed it follows as soon as it can be reached; until then it reads the old backend and refuses writes. Nothing is copied before every active replica has confirmed that it refuses writes ([object-storage backend switch](#object-storage-backend-switch)). |
| Camera viewer budget | Counted per replica in memory. A camera admits its limit on every replica, so three replicas allow three times as many viewers. |

## How coordination works

What must happen once is decided by a write in PostgreSQL, so a partition collapses to one question for each replica: can it reach the database? Rate limits count in the memory of each replica.

Work that must run on one replica is a grain of the backend cluster: [the background steps](#background-steps), [the workloads engine](#the-workloads-engine), the clock of the schedules, the watch for silent devices, every workflow run. Orleans runs it on one replica and starts it on another when that one stops or dies. Reeve elects no coordinator and keeps no assignment map. Two copies can run while a replica is dying, or for as long as one is cut off from the database, so such work can be repeated or claims its effect in the database first.

Two things take a session advisory lock: the start of a replica (the check, the migrations and the seeds) and the workflow retention sweeps. It needs a database session that belongs to its client: connect directly or through a pooler in session mode. Under transaction pooling the lock stays on a pooled server session after the client closes, so a second replica can land on it and also acquire. Npgsql has no multiplexing. A `ConnectionStrings__PrimaryDatabase` that sets `Multiplexing=true` is refused when it is parsed, so the backend does not start. Remove the keyword.

The database initializer creates the first data-protection key before any replica loads its key ring, under a transaction-scoped advisory lock. The lock makes concurrent replicas create at most one replacement when all stored keys have expired or been revoked. A replica that cannot reach PostgreSQL ends its start and is started again by the container runtime, so it never serves with a key ring of its own.

A replica raises its own alerts from a buffer every 10 s and at shutdown. Everything that derives alerts from the state of the home, and the snooze expiry and the purge, run in the [health pass](../reference/alerts.md#the-health-pass) on one replica of the backend cluster. A delivery row that a replica had claimed when it stopped keeps its claim until it expires and is then sent by another one.

The Matter bridge link runs on the replica the bridge is connected to. How its commands behave across replicas is in [the Matter bridge guide](matter-bridge.md#how-commands-behave-across-replicas).

### Background steps

Periodic clean-up and refresh work is a list of steps. One replica runs them all for the whole home. Another one takes over within a minute after that replica stopped or was declared dead by Orleans; after a power cut that is about 75 seconds in all. After such a move, and after a restart, every step runs once within the first minute. That is safe, because every step can be repeated.

System status, tab Cluster, box "Background work" shows each step with its last success, its next run and its last error. The times start again when the work moves to another replica. A step without a next run waits until there is work for it. A step that keeps failing is tried again after five minutes at the latest, and after an hour without a success it raises the alert `background.step_failing` ([alerts](../reference/alerts.md)). How the steps work inside is in [the cluster architecture](../architecture/cluster.md#background-work).

| Step | In the box | Period | What you notice |
|---|---|---|---|
| `catalogue` | Sync the repositories | When the next one is due, and at once when one is added or changed | Plugin, blueprint and widget repositories and indexes that are due are synced: 6 hours after a success, and 5, 10, 20 minutes and so on up to 6 hours after failures. A failed repository shows its error on its own row and does not make the step fail. |
| `storage-switch` | Switch the file store | When you press Switch | Runs an open switch of the object storage. |
| `discovery-scan` | Scan the network for devices | `Discovery:IntervalSeconds` (5 minutes), and on "Scan now" | New devices appear among the discovered devices. The network of the replica that runs the step is scanned, and every running plugin that finds devices is asked, in whichever pool it runs. |
| `secret-references` | Check the secrets for changes | `SecretReferences:RefreshIntervalSeconds` (15 minutes), and on "Refresh secret references" | A plugin restarts once when a secret it uses has changed. |
| `command-clean-up` | Delete old device commands | 1 hour | Commands older than 90 days are deleted. |
| `onboarding-sessions` | Close expired device setups | 1 minute | A device setup that nobody finished ends as expired or failed. |
| `onboarding-purge` | Delete old device setups | 1 day | Finished device setups past their retention are deleted. |
| `device-follow-ups` | Follow up on changed devices | When something it judges changes, and 1 minute after a failure | Alerts about devices, helpers, automations, scenes, dashboards and workflows are raised and cleared, and automations are put on hold or released. |
| `device-model-jobs` | Apply changes of device models | When there is work, and when a retry is due | After a device changed, the automations, scenes and workflows that use it are checked, and devices that replace others take over from them. |
| `device-redescribe` | Read devices again on request | When there is work, and when a retry is due | A device is read again after you press Rediscover. |
| `device-model-retention` | Delete retired devices | 1 hour | Old model events and retired devices are deleted. |
| `device-history-orphans` | Delete the history of removed devices | 10 minutes, 1 minute while there is more | The history of removed devices is deleted. |
| `media-paths` | Remove unused camera streams | 5 minutes, 1 minute while a path is in use | Camera paths that no camera needs any more leave the media plane. |
| `workload-orphans` | Remove workloads without a plugin | `Workloads:OrphanSweep:Interval` (5 minutes) | Workloads that no plugin and no application owns are removed. The step is missing from the list when `Workloads:OrphanSweep:Enabled` is `false`. |
| `meter-hours` | Add up meter consumption | 10 minutes after every full hour, and when a meter is added or changed | The consumption of each meter is stored hour by hour. A power meter whose value ended waits up to 2 days for the device to return. |
| `storage-class-seed` | Set the storage class of workloads | 1 day | `Workloads:DefaultStorageClassName` is written to the workload settings while they have never been saved. |
| `blueprint-validation` | Check the installed blueprints | 1 day | An installed blueprint that names a device or another part that is gone turns `BindingError`, and its workflow is switched off. |
| `discovery-clean-up` | Delete old hardware records | 1 day | A hardware device of a node that was not seen for `Discovery:InventoryTtlMinutes` is no longer offered. |
| `audit-retention` | Delete old audit entries | 1 day | Audit entries older than `Audit:RetentionDays` are deleted. |
| `blocked-egress-retention` | Delete old blocked requests | 1 day | Old entries of blocked requests are deleted. |
| `workload-token-retention` | Delete old workload tokens | 1 day | Workload tokens that were revoked or expired more than 90 days ago are deleted. |
| `idle-sign-ins` | Keep unused plugin sign-ins alive | 1 day | A plugin sign-in that was not renewed for 7 days is renewed, so it does not lapse. |

A daily step has no fixed hour. It runs a day after its last run, counted from the last start or move of the background work.

**Secret reference refresh.** The step `secret-references` runs once in the home, on its interval and on `POST /api/secrets/references/refresh` on any replica. It asks every replica to read the referenced secrets again and restarts each affected plugin instance once, after all of them did.

- The call waits for the pass and answers `202`, or `503` with the reason when the pass failed. A request during a pass is served by one more pass after it. Past the proxy read timeout of 120 s the browser sees a `504` while the refresh still completes.
- A replica that does not answer within 60 s is named in the log, and the pass goes on without it. If it was the only one that held the old value, restart the plugins that use the secret.

**Demo content.** It is not a step. It is seeded by one run at a time for the whole installation, not inside the request that asks for it. A start while a run is active answers that run. Any replica answers the state of the last run. When the replica that carries the run stops, the run fails with "The run was interrupted by a restart. Start it again.", and a new run reuses what it left. Content is built only when every device the simulator lists is in the database within 5 minutes; otherwise the run fails and says how many arrived. When the plugin instance cannot run, the outcome says why.

**Storage switch.** The step `storage-switch` has no time limit. A switch asked of any replica starts the step at once; if that request does not reach it, a warning is logged and the switch stays pending until the background work starts again, which a restart of the replica that runs it brings about. When the replica that copies stops, the switch stays open and the next run copies again from the start. A switch that fails is shown on the Object storage page, not as a failed step, and does not run again by itself. An abort asked of any replica marks the switch failed directly, and the run ends at its next progress save. See [object-storage backend switch](#object-storage-backend-switch).

### The workloads engine

The workload library's reconciler, watch plane, retained-volume scan and repairs run under a leader the library elects
itself. That leadership makes a node the leader of nothing else: the node that leads plugin communication does not have
to lead the workloads. The orphan sweep is a [background step](#background-steps).

The backend cluster chooses the replica that runs the engine, and the engine starts there within 5 s. When that replica stops, the engine stops its units. Another replica takes over within a minute after that replica stopped or was declared dead; after a power cut that is about 75 seconds in all. Running containers are not affected in between. For seconds after a network split two engines may run; their steps are journaled and a workload row refuses a lost update.

### The lock of the workflow sweeps

The two workflow retention sweeps (execution history and superseded versions) take a session advisory lock for one pass, so
each runs on one replica at a time. The lock of a replica that crashed is free at once, and that of a machine that lost
its power about 30 seconds later. The next pass goes on.

A workflow run takes no lock: [one replica holds it at a time](../architecture/cluster.md#the-workflow-run-grain), and
its commits are conditioned on its stored row.

### Database session settings

Keep **`transaction_timeout`** and **`statement_timeout`** at 0, PostgreSQL's default, for the database role, the database and the session. Neither the Compose stack nor the Helm chart sets them, and Reeve does not check them. A timeout cuts a long migration or the upload of a large object.

Leave `idle_in_transaction_session_timeout` unset for the Reeve role, or above your longest upload. A storage call keeps its transaction open for the whole transfer, and the timeout would fail it after the object landed.

## How configuration reaches every replica

Configuration is written to PostgreSQL. After the commit the writing replica reloads the changed group from the database and tells the others over the bus, and each of them reloads it too. This covers users, roles and access overrides, plugin installations, instances and grants, devices and their sources, helpers, automations and triggers, workflows, utility meters, the egress allowlist, OIDC, media-plane, workload and Matter bridge settings.

A write is answered once the replica that took it has reloaded, or after 5 seconds. What follows a reload runs after the answer: loading plugin types, sending the pools their instances, rebuilding the Matter exposure gate, rechecking open admin connections and dropping cached OIDC metadata. Until that is done, an instance the write retired can still answer for a moment, and the Matter gate keeps its previous contents. Work that fails is repeated after 1, 5 and 15 seconds and then every 60 seconds.

A write does not wait for the other replicas, so one of them can answer from its earlier state until it has reloaded. That takes moments. A replica that missed the message is told so as soon as it can be reached and reads the whole configuration again. Every replica also does that when another one joins or leaves.

Restart the replicas after a change made directly in the database, past Reeve, and after a database failover that lost committed writes. The replicas are not told about either.

A replica that cannot load a group keeps the last state it has, and tries again every 5 seconds. After two failures in a row the alert `configuration.not_loaded` names the group and every replica in that state, within 30 seconds; it stays open until all active replicas have answered and none of them has the trouble ([alerts](../reference/alerts.md#replica-status-reports)). The replica that raises it must have loaded the alerts settings at least once; if it never did, read the replica logs. A replica that has never loaded a group starts all the same, and answers 503 to requests that need it until the first load succeeds. A replica that is cut off from the database keeps the last rights and settings it loaded for as long as the cut lasts, and it stays in the load balancer. Stop such a replica when the removal of a right must take effect at once.

### Timings

The chart and the Compose files set the shutdown timeout and the grace period; a deployment of your own sets the grace period itself. Give every replica the same values.

| Option | Value | What it bounds |
|---|---|---|
| `Hosting:ShutdownTimeoutSeconds`, grace period | 45 s, 60 s (chart, a 5 s preStop sleep included); 45 s, 55 s (Compose) | The whole stop, and when the orchestrator kills what is left |

**One shutdown budget.** Every hosted service shares the one timeout, and the orchestrator's kill deadline (the pod's `terminationGracePeriodSeconds`, Compose's `stop_grace_period`) must be longer. A request that is still running when the budget is spent is cut off.

With a synchronous PostgreSQL standby a commit waits for the standby before the save is answered. With an asynchronous one it does not. See [PostgreSQL with a standby](deployment.md#postgresql-with-a-standby-cloudnativepg). The proxy rules (skip a replica that accepts no connection, resend only a `503`, read for at least 120 s) are in [deployment](deployment.md#ingress). A release with a migration upgrades by a [full stop](upgrading.md#the-full-stop). A release without one may replace the replicas [one at a time](upgrading.md#upgrading-one-replica-at-a-time).

## What changes when you scale out

| Area | Behaviour |
|---|---|
| Plugins | Every replica reads every plugin's manifest. A plugin has one copy, which runs in its pool. A plugin holding a long-lived connection must take a connection-ownership lease before connecting and self-fence when it loses it, because a frozen pool process that was replaced can still run a copy. A follower is healthy with a follower annotation, not degraded. |
| Device commands | The command goes from the replica that received it to the plugin instance in the pool ([plugins](../architecture/plugins.md#every-replica-runs-the-instances-of-a-pool)). A command to a workload whose session another replica holds is sent there once, as one request. It fails when that replica stops before it answers, and the adapter may still have carried it out. The holder of a plugin's connection lease is its own instance ([plugins](../reference/plugins.md)). |
| Plugin updates | An update commits the new version in the database, and every replica then loads it by itself ([below](#a-plugin-update-reaches-every-replica-from-the-database)). |
| Plugin code | Every replica registers the installed plugin types from the installation records: at boot, after a change of a record, and before it answers a request for a type it does not know. No file is copied between replicas. The install markers (*Rejected*, *Backend too old*) are per replica; the reload of an instance in a pool runs in the pool's supervisor, reached from the replica that took the call. The replica that served the install writes *Rejected*; *Backend too old* can be written by any replica that refuses a start ([the outcome table](../architecture/plugins.md#an-install-reports-why-its-version-is-not-offered)). Instance create, delete, enable, disable and edit reach every replica as a change of the plugin configuration. The pool's supervisor stops an instance whose row is disabled or gone and reloads one whose row an operator's edit has moved on. A plugin's own writes to its settings row advance no revision and restart nothing. |
| Plugin workflow blocks per replica | Each replica swaps or retires a plugin's blocks itself and logs what it did. An uninstall answers with the outcome of the replica that served it. *Runs that use this plugin* opens the executions list filtered to the plugin's live runs, where each can be cancelled. Once none is left, a replica that kept the blocks still needs its restart to drop them. |
| A replica that missed an uninstall | It reads the installation records as soon as it learns that it missed a message, and withdraws a type that has none. A file of the type left on its disk is never loaded. |
| An uninstall interrupted midway | The records of the type are removed in one commit. Before it the type is still installed; after it every replica withdraws the type, and a second uninstall answers 404. The stored artifact can stay behind, because object storage has no sweep. |
| Plugin artifacts | The cluster keeps one copy of each installed artifact in object storage, and a replica reads it when it needs a file of the plugin. When the copy is missing, the replica downloads the recorded release again and puts it back. When neither has the files, the plugin's instances cannot start; the backend boots all the same ([where an installed artifact lives](../reference/plugin-installs.md#where-an-installed-artifact-lives)). |
| An install, update or uninstall whose replica went away | The [plugin upkeep](../reference/plugin-installs.md#the-states-of-an-install-and-an-update) ends it as `interrupted` within about a minute and a half after the cluster drops the replica, and the type can be installed again. An update whose containers are already being replaced goes on, on another replica. |
| Config, options, action and repair flows | A step runs on the replica it reaches. The flow ends when the replica that holds it stops ([config and repair flows](#config-and-repair-flows-across-replicas)). |
| Automations | Every event is evaluated once, on the replica that receives it: device and helper changes, location reports and webhook calls. Schedule and sun triggers are started by one clock for the installation, which moves to another replica when its own stops ([what happens when a replica dies](#automations-when-a-replica-dies)). |
| Egress allowlist | Every replica reloads the allowlist after a committed edit. |
| Deleting a workflow | Refused while the workflow has an unfinished run. |
| Expression-derived helpers | The dependency graph comes from the helpers and devices the replica holds in memory. The cycle check on save reads PostgreSQL under a graph-wide advisory lock, so two edits on different replicas cannot save a cycle together. Every helper has one evaluator in the installation, so its evaluations run one at a time and its debounce counts for all replicas together. That evaluator also holds the value of the helper and stores it within 250 ms; a list shows the held value. |
| Peer plugin calls | Resolve through the instances that run on the replica and those that run in a pool, each instance once. A call to the second kind goes to the instance in its pool. |
| Restart of a replica | `POST /api/system/replicas/{id}/restart` with `{"confirm": true}` stops exactly the replica it names and answers 202 once that replica has taken it. Every restart names its replica: read the ids from `GET /api/system/status`. An id no active replica has is a 404 `REPLICA_NOT_RUNNING`. A replica that does not answer within 5 s is a 503 `REPLICA_NO_ANSWER`, and may be stopping all the same, so read the status before you try again. The container runtime starts the replica again. |
| The workflow debugger | A session lives in the memory of one replica, and any replica answers its commands. A run that loses its replica goes on without its debugger. |
| Sign-in and second-factor limits | Every second-factor challenge, its attempt counter and every one-time token is counted or consumed in one atomic step in PostgreSQL, so requests spread across replicas get no more tries than one replica allows. The named rate limits, the failed-login gate, the global concurrency cap and the workload handshake limiter count per replica, so N replicas allow up to N times as many tries. |
| Object-storage backend switch | One replica copies, and every active replica has to take part ([object-storage backend switch](#object-storage-backend-switch)). |
| Plugin object storage | Shared across replicas but last-write-wins with no version precondition. Pair it with a lease when mutual exclusion matters. A filesystem backend makes it per replica. |
| MQTT client ids of plugins | Must be replica-unique; a plugin derives them from `ReplicaId` ([replica identity](#replica-identity-and-status)). For a plugin that has one copy, `ReplicaId` is the id of the replica that answered the instance's spec at its start, which can change when the instance starts again. An id derived from it stays unique because there is one copy. |
| Telemetry | No replica is elected to write it ([telemetry de-duplication](#telemetry-de-duplication)). |
| MQTT ingest | Zigbee2MQTT and Home Assistant MQTT discovery each have one copy, the instance in its pool. It alone connects to the broker, and every replica sends its commands and a Resync there. |
| A device's push | Who may receive it is read at broadcast time from the `access` state the replica holds. A revoked or disabled user is out of the audience of a replica once it has loaded the change. A replica that has not loaded the state skips the push. |
| Replica status reports | See [replica identity and status](#replica-identity-and-status). |
| The admin hub | Each replica rechecks its own admin connections against its access state in memory when it has loaded an access change and with the 60 s credential check. A database outage closes no socket and takes no connection out of a group. |
| Adapter frames | A sidecar's session terminates on one replica. That replica sends each frame to the plugin's one copy, the instance in its pool ([adapter frames of a plugin with one copy](#adapter-frames-of-a-plugin-with-one-copy)). |

### A plugin update reaches every replica from the database

The last stage of a workload update records the new version on the plugin's installation, grant and consent and ends. It waits for no replica and counts none. Once the update is closed, every replica reads the new version from the database and registers it by itself, at about the same time as the others, and the pool's supervisor reloads the plugin's instances. A replica that is down or still starting loads the version when it comes up.

No adapter session is closed for the update; the adapters reconnect once after the instances have started ([plugin reloads and adapter sessions](#plugin-reloads-and-adapter-sessions)). A replica that cannot load the version raises the plugin's own load fault and keeps the update finished; the way on is a fixed version.

An instance that another operation (a permission-grant reload, a configuration restart) was restarting while the new version arrived can come back on the previous build. The next set the pool receives names the installed build and moves it there, so no pod restart is needed.

## Replica identity and status

**Every process needs a replica id**: `REPLICA_ID`, else `Workflow:Engine:ReplicaId`. The host refuses to start without one, or when `backend/<build>/<replica id>` is longer than 150 characters. The same id serves the list of running replicas and the plugins' `ReplicaId`. A process also draws a process id at start, so a restarted pod that reuses its replica id is a different process. Nothing detects two live processes with one id. The Cluster tab then lists the id twice; give each process its own. The chart sets `REPLICA_ID` to the pod name.

**MQTT.** The host has no MQTT client. A plugin that talks to a broker opens its own connection and derives its client id from `ReplicaId`, so ids are distinct per replica; the broker disconnects the older of two connections that share an id, so a fixed id across replicas is a permanent reconnect storm. A plugin that has one copy sees the id of the replica that answered the instance's spec at its start, which can change when the instance starts again, and only one connection carries it at a time.

**Status reports.** System status asks every active replica of the backend cluster for its report when the page is read, and waits at most 4 s. The answering replica's own report is read in memory. A replica that does not answer stays on the Cluster tab as "Did not answer". A replica that stopped leaves the list at once, and one that crashed leaves it about 30 seconds later, when the other replicas declare it dead. Nothing is stored, so there is no history and nothing to remove. A container that does not start is shown by the container platform, not by Reeve.

The [health pass](../reference/alerts.md#the-health-pass) asks the same question every 30 s and raises the plugin-fault, secret-provider, unresolved-reference and configuration-not-loaded alerts while a report shows the condition. An alert clears only while every active replica has answered and none reports the condition. A replica that has left the list holds no alert open. A replica that has just restarted reports what it does not know yet as unknown, which keeps the alert as it is. The details are in [alerts](../reference/alerts.md#replica-status-reports).

## Automations when a replica dies

No trigger belongs to a replica, so nothing has to be moved or registered again.

| Trigger | What happens |
|---|---|
| Device, helper and camera triggers | The reports go to another replica, which holds the same triggers in memory. A change that happened in between is seen at the next report. For a device that the lost replica held, the previous value is then the last one stored in PostgreSQL. A replica that dies takes up to the last 250 ms of changes with it, or everything since the database stopped answering. A trigger that a lost change had already started can then start once more at the next report, and a change back to the stored value starts nothing. |
| Schedules and sun triggers | The clock starts on another replica within a minute after its replica stopped or was declared dead by Orleans; after a power cut that is about 75 seconds in all. It runs what was due in between once, if it is at most 10 minutes old. An older occurrence is not run and raises `automation.schedule_missed` ([schedules](../reference/automation-and-workflows.md#schedules-and-missed-occurrences)). |
| Geofences | The phone sends its next report to another replica. The zone a phone was in is stored, so a crossing that was not stored yet is seen then. |
| Webhooks | A call whose connection breaks got no 202 and has to be repeated by its caller. Any replica answers it. A stored call without a run can remain in the history. |

A replica that dies also takes up to the last second of [device history](../architecture/data.md#telemetry-ingest) and of the
[command log](../architecture/data.md#the-command-log) with it, or everything since the database stopped answering.

A replica that dies also takes up to the last 250 ms of helper values with it, those set by hand included, or
everything since the database stopped answering. No report brings them back, and a run that set one goes on. A call to a
helper it held fails or waits until the loss is noticed.

A run that had started is brought back ([recovery](../architecture/automation.md#recovery)). A fire that still waited in
the memory of the dead replica is not repeated, and neither is an occurrence whose mark was stored but whose run had not
started. While PostgreSQL is away no automation starts on any replica.

## Telemetry de-duplication

No replica is elected to write telemetry. Each device report reaches one replica, and that replica stores it. A row's key is derived from the reading: the device's own timestamp when it lies within `TelemetryIngest:SourceTimeWindow` (two minutes) of capture, plus source, metric and value. A duplicate insert is skipped, so a timestamped reading that arrives twice is stored once.

Change-only storage compares each reading with the last value the receiving replica stored for that series, which it keeps in memory. The state of a device source carries a version that grows by one with every report that is accepted, whichever replica took it. When the version is not one above the last one a replica saw for that source, another replica has taken a report in between or the device was loaded again (after a restart, or after one of its sources was deleted or moved), and the replica drops what it remembers of that source. A value that returns to an earlier one is therefore stored however the reports were split. The remembered value moves when the row is taken over for storing, once a second, and is forgotten when that row had to be dropped.

A replica that remembers nothing stores the next reading of every series, even when it repeats the last row: one extra row per series after a restart, and per source when its reports move to another replica or its device was loaded again. A utility meter that sums deltas counts such a row, so a delta the plugin re-sends from its cache right after a restart is counted a second time.

## Adapter sessions across replicas

A workload adapter holds one session, on one replica. The plugin has one copy, whatever the number of replicas, and it
hears the frames of every session. Its device state feed is described in [the state feed of a pooled
plugin](#the-state-feed-of-a-pooled-plugin).

### Adapter frames of a plugin with one copy

A pooled plugin has one copy, the instance in its pool, which every backend replica calls. An adapter session that terminates on any replica reaches it directly: each snapshot entry, state, discovery and data frame is one call to the instance, awaited before the next frame of the session is read, so the order within one session holds. What this costs and where it stops:

- Order is not kept across two sessions of one workload. When the adapter reconnects to another replica while frames are in flight, the two sessions' frames can interleave, and the new session's snapshot re-asserts the state.
- A snapshot of k entries is k calls to the instance, one after the other.
- A call is bounded by its own 30 s. The gateway closes a session whose dispatch stalls only after at least 270 s. One hanging call delays the session without closing it, but a snapshot is one dispatch: when a hanging pool makes its entries each wait their 30 s, the gateway closes the session after the stall bound and the reconnect sends the snapshot again.
- A frame whose call fails is dropped and the session stays open. The sink logs one line per plugin instance every 10 minutes: at Warning when the pool is not connected, at Error for any other failure.
- A frame for an instance that is reloading or restarting is dropped. The replica that holds the session asks the adapter to reconnect when the pool's observation first shows the instance running again, so the snapshot follows the start.

### Plugin reloads and adapter sessions

There is nothing to do after installing a plugin update or editing an instance's configuration. A reload closes no adapter session and refuses none. Once the instance runs again, each replica asks the adapters whose sessions it holds to reconnect, so expect one session recycle per workload instance. The adapter reconnects within its first backoff step and sends a full snapshot, which re-asserts what the plugin missed while it was restarting.

## The state feed of a pooled plugin

A pooled plugin runs in its pool, on any machine, while devices report to every backend. The device-state and typed-state
feeds of `IDeviceReadAccess` of a pooled instance therefore carry the states every backend ingests. The feed of an
installation of one backend carries what that backend ingests.

- **Sending.** Each backend reads the pools' observations it already applies for the instances that run, and sends every
  plain and typed state it ingests to each running pooled instance whose type the backend's own grant lets
  read the device: `devices.read` with a device type scope that admits it, or the instance's own device. The pool drops
  what no handler of the instance wants, so the instance publishes nothing and a handler subscribed at any time gets the
  next state. The call is one-way: a backend does not wait for the pool, and a state it cannot send is dropped. Nothing
  goes over the cluster bus, no backend sends another's states, and a backend that ingests nothing sends nothing.
- **Cost.** One call per ingested state change and running pooled instance whose grant admits the device, subscribed or
  not, to the pool's gateway, which the backend already
  reaches for every other call. A snapshot is at most 1 MiB of JSON; a larger one is not sent, with a Warning at most once a
  minute. The backend holds nothing for a slow pool: the queue of each handler, at most 256 snapshots and then the newest
  of each source, is in the pool.
- **Order and duplicates.** A pool delivers the plain states one backend sends for a device in the order that backend sent
  them, and drops one that was overtaken. The plain states two backends send for one device have no order between them.
  A typed state carries the version of its source, and the pool drops one that is not newer than the newest it took for
  that source, whichever backend sent it. A state is delivered once per sending.
- **Gaps.** A state sent while the instance is not running, or before it subscribed, is dropped, and so is one sent while
  the pool is not reachable; the source's next change corrects it. The first states of a device that is new to the fleet reach a
  handler only once the backend has applied the device.

## Read replicas

A second, read-only database context binds to the optional `ReplicaDatabase` connection. It is injected only into services classified replica-safe: analytics, device and location history and utility aggregation. Everything else stays on the primary, lists of configuration included.

Read-only is not replica-safe. Token revocation, one-time-code replay protection and session role sync are read-only, and a stale answer to any of them is a security defect. Authentication, authorization, security and rate-limiting reads therefore never leave the primary. Neither does any read-after-create target (get-by-id, detail views, personal dashboards), which is why no read-your-writes stickiness is needed. The `postgresql-replica` health check asserts that the endpoint is a standby (`pg_is_in_recovery()`), so a connection string pointing at the primary is reported rather than accepted. Unset the connection and every read falls back to the primary.

## Readiness and degradation

`/health/live` answers while the process runs. `/health/ready` says that this replica has started and is not stopping. PostgreSQL and the read replica are degraded-tagged. They appear in `/health/details` for alerting and never pull a pod out of rotation. Every replica shares them, so taking the pods out of the load balancer during an outage would only replace a clear error with no answer at all. PostgreSQL is required, but that is enforced at start-up, not by the readiness probe. See [observability](observability.md#health-checks).

### Object-storage backend switch

An object-storage backend switch holds on any number of replicas. Every replica keeps the active backend and the open switch in memory, reads both from the database before its first storage call, and reads them again when a peer announces a change, when a replica joins or leaves, and when it learns that it missed a message. Before anything is copied, every active replica is asked to read that state again and, for a filesystem target, to read a file the running replica just wrote there. A replica that cannot, or does not answer within 10 seconds, fails the switch, and the error names it. Purge the old backend a minute after the admin page shows the migration done, when no replica reads it any more. Do not switch backends while replicas of two releases run. The provider list is configuration that every replica keeps in memory: adding, editing or removing a provider reaches every replica within a moment of the save, and after a lost message as soon as the replica can be reached.

- From the moment every replica answered, writes are refused everywhere. The copy starts 30 seconds later, so a write that was already running ends first and is part of what is copied. A write that runs longer can fail the switch, which then names the object, or be missing in the new backend, because the final comparison sees only names and sizes. Start a switch while no large upload is running.
- A switch whose replica stops keeps its place: the next run of the maintenance step `storage-switch` starts the copy again from the beginning, and what the target holds in excess is deleted before the switch ends. Only the latest run of a switch counts: one that was only cut off ends at its next progress save, within 100 objects, and changes nothing of the switch.
- While a migration runs, object-storage writes are blocked, so an install refuses with `artifact_store_migrating` and a `503` until it finishes. Reads reach the source backend throughout, so a cold replica can still boot from a stored artifact.
- A replica that missed the announcement of the end keeps reading the old backend and refusing writes until it can be reached.

### Connection pools

Budget PostgreSQL `max_connections` for every replica's pools, at their caps:

| Pool | Cap |
|---|---|
| Application | `Database__Pool__MaxSize` |
| Configuration loads | 4 |
| Cluster store | two pools, one for the backend replicas and one for the plugin pools, capped at 10 each when the store is in the application's database; a `ConnectionStrings__ClusterStore` you write keeps its own `Maximum Pool Size` (100 unless it names one) |

Each replica also needs one connection outside the pools: every 5 seconds it opens a short one, at most one at a time, to show the other replicas that it reaches the database.

Real use is a handful of connections, but a burst can reach the caps.

## The MQTT broker is the operator's

MQTT integrations connect to the broker you run, the one named in the plugin instance's settings, however many replicas the backend has. For highly available MQTT, point them at a clustered broker.

Reeve's Home Assistant discovery plugin uses `homeassistant/status`, a topic Reeve stands in for. A real Home Assistant on the same broker writes its own `offline` Will there with the same payload, so the plugin answers it with `online` and every device that listens to the topic republishes its discovery each time. Do not share that topic between Reeve and a real Home Assistant.

## Plugin pools

A [plugin pool](plugin-pools.md) is a cluster of its own, and every backend replica is a client of it, so no replica hosts
a pool and the load balancer's choice of replica does not matter to it. A multi-replica host accepts every part of a pool's
life:

- A pool can be deployed and assigned a type. Docker has no replicas, so a pool on Docker runs one process ([where Reeve runs a
  pool](plugin-pools.md#where-reeve-runs-a-pool)).
- The plugin instances of a pool's types run in the pool, and every replica reaches them directly
  ([a pool on a multi-replica backend](plugin-pools.md#a-pool-on-a-multi-replica-backend)). Each replica must reach the gateway
  port of every replica of the pool.
- Every backend takes `Plugins:Pools:EgressProxy` and advertises its own address. A type whose effective grant includes
  `http.outbound` runs in a pool.

The Compose files run no pool and give `backend`, `backend2` and `backend3` an egress proxy section of their own,
advertised as the service's own name. A pool of the multi-replica stack, deployed with the Manual provider, calls the
balancer: set the provider's external gateway URL to `http://balancer:8080` for a pool on the stack's network. The
balancer needs no setting for it. The attempt limit of the pool cluster endpoints counts
each pool under its own address behind this balancer ([plugin pools](plugin-pools.md#the-cluster-stores-limits)).
On the chart the Kubernetes provider deploys the pools, which call the backend Service with any number of backend
replicas, and the chart sets the egress proxy section, advertised as the pod's own address, on every backend pod ([the
chart's plugin pools](helm-values.md#plugin-pools)).

## The Docker workload provider

The Docker workload provider drives the one daemon its backend reaches. Reeve registers its auto-detect probe and accepts a save that selects it at every replica count, and refuses nothing at boot. Only the leader applies container workloads, so either every backend replica reaches the same Docker socket, or only one replica runs. For replicas on several machines use Kubernetes or Manual. Docker has no replicas: a plugin pool may not run more than one replica on a provider that lacks the workloads library's `WorkloadFeature.Replicas`.
