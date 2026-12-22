# Multi-replica cluster

Reeve runs active-active. Every backend replica serves requests and answers for every installed type; a plugin
instance runs in its pool, which every replica reaches. One PostgreSQL database decides ownership,
liveness and held slots. One Redis carries hints and short-lived coordination that is safe to lose. Every replica is
also a silo of the Orleans [backend cluster](#the-backend-cluster), where Reeve's own grains run. A single replica is a
fleet of one and runs the same code paths.

The shared rules are in [constraints](constraints.md#concurrency-and-multi-replica-operation). Operator procedures
(scaling out, skips) are in
[running multiple replicas](../operations/running-multiple-replicas.md).

```text
            clients (web app, companion)
                      |
          balancer / ingress (no affinity)
          /           |            \
    replica r1    replica r2    replica r3     each: every plugin, every hub, an applier,
          \           |            /           a silo of the backend cluster (silo port, mTLS),
                                               which carries the hint bus
   PostgreSQL: members and leases, owned units, held slots, change log,
               roll turns,
               backend cluster membership and reminders (schema cluster)
   Redis:      member-ask transport, workflow signals,
               SignalR backplane, sessions and sign-in flow stores, rate-limit counters
```

## The cluster library

Every replica, a single one included, is a member of the cluster library (`Reeve.Cluster`) and holds its lease on the
database clock. Reeve builds on these primitives:

| Primitive | Store | What Reeve uses it for |
|---|---|---|
| Members and leases (`reeve_cluster.member`) | PostgreSQL | The roster, liveness, the wait set of a configuration write |
| Owned units (`reeve_cluster.owned`, one fencing token per tenure) | PostgreSQL | Work that runs on exactly one serving replica |
| Held slots (`reeve_cluster.slot`) | PostgreSQL | Per-key mutexes and concurrency limits |
| Change log and generations | PostgreSQL | Configuration state rebuilt on every replica |
| Member ask | Redis | Requests between replicas |

The `reeve_cluster` schema belongs to the library. Reeve reads it for diagnosis and through the library's API, and writes
it only through the library. The one direct read is the [start check](#the-start-check).

The app always runs as a cluster, with one replica or many. Owned work, held mutexes,
requests between replicas, configuration writes, the Matter bridge's state messages and the plugin roll's census run at
every replica count. No setting switches any of them off or declares a replica count: the replicas that count are the
active silos of the backend cluster.

### PostgreSQL decides, Redis hints

Every ownership and liveness decision goes through PostgreSQL. A partition then collapses to one question: can this
replica reach the database? Releasing ownership decentrally is safe. Claiming it decentrally is not, because divergent
membership views produce two owners or none.

Redis is mandatory on every deployment ([constraint](constraints.md#redis-is-mandatory-on-every-deployment)) but holds
nothing whose loss breaks correctness. Each Redis use states what happens when Redis does not answer. See
[the arbitration rule](constraints.md#postgres-arbitrates-ownership).

### State kept in Redis has no in-memory twin

The second-factor, passkey, step-up and OIDC hand-off stores, repair-flow sessions and widget previews live in Redis at
every replica count. There is no in-memory implementation in production and no backend switch. Nothing pins a follow-up
request to the replica that served the first one, so a per-replica store would break the flow. While Redis is down these
flows fail closed, as sessions do. A new store for cross-request state is written against Redis or PostgreSQL
([no correctness-critical state in one replica's memory](constraints.md#no-correctness-critical-state-in-one-replicas-memory)).

## The backend cluster

Every backend replica, a single one included, is a silo of one Orleans cluster, the backend cluster. The cluster library
places exclusive work, holds mutexes and carries configuration; the backend cluster is where Reeve's own grains run. The
two do not share state: the library's rows are in `reeve_cluster`, the backend cluster's membership, reminders and grain state are in
the schema `cluster` ([the cluster store](../operations/deployment.md#the-cluster-store)). Plugin code never joins the
backend cluster: its silos are backend replicas only ([constraint](constraints.md#the-backend-cluster-is-backend-replicas-only)).

### Silos are replicas

`ClusterId` and `ServiceId` are `backend`, constants. A plugin pool's cluster is `pool:{pool id}`, so the two never
collide in the one store. A silo is named `backend/{build}/{replica id}`, so a row of `cluster.OrleansMembershipTable`
reads as the replica it belongs to and the build it runs. The column holds 150 characters, and a replica with a longer
name does not start: the message names `REPLICA_ID`. The silo runs in an inner host of its own, never in the web host,
but its life is the life of the process ([start and stop](#start-and-stop)). It has no gateway port. The replica's own
process is the only client of its silo, and nothing outside the process dials in.

`IBackendReplicas` is the list of replicas, read from the membership of the silo and kept in memory. `Self` is this
replica, `Active` is every replica whose silo is active, this one first, and `Changed` is raised when the set of active
silos changes. A `ReplicaInfo` carries the replica id, the build, the advertised address and the start time of the silo.
Before the silo is active the list holds only this replica, without an address.

The cluster store holds the membership table (Orleans' ADO.NET clustering), the reminder table (Orleans' ADO.NET
reminder service) and the state of grains (Orleans' ADO.NET grain storage, registered as the default provider). A grain
that wants its state kept takes an `IPersistentState<T>`. Domain data belongs in ordinary tables, the durable state of a
run lives in the workflow library's tables, and no secret goes into grain state.

### The automation clock is one grain

`AutomationClockGrain` has one activation in the backend cluster. It starts the schedule and sun triggers and requests
the helpers that read the time, so none of this is an owned unit. Orleans activates it on another replica when its silo
stops or dies. For a moment two activations can exist, so correctness does not rest on there being one: the conditional
write of a schedule's mark in PostgreSQL decides which of them starts a run
([automation](automation.md#one-clock-grain-serves-every-schedule)). Every other trigger is evaluated on the replica that
receives the event and needs no owner.

### Address, port and certificates

| Setting | Default | Meaning |
|---|---|---|
| `BackendCluster:SiloPort` | `11111` | The TCP port of the silo, 1 to 65535. The silo listens on all addresses (on all IPv6 addresses when it advertises an IPv6 one) |
| `BackendCluster:AdvertisedAddress` | unset | The address the other replicas dial, an IP written in full (`10.4.0.7`), never a host name |

Without `AdvertisedAddress` the silo advertises the first IPv4 address of the host that is neither loopback nor
link-local. A host with none does not start: the process exits with a message that names the setting. A host name, an abbreviated address and a wildcard address are refused at start-up. The Helm chart
sets the address to the pod address and the port to `backend.silo.port`; Compose needs neither, because the replicas share
a network and the automatic choice finds the container's address.

Every connection between silos, inbound and outbound, requires a certificate. The leaf has the subject `backend-silo` and
comes from the same authority as the pool certificates (`IPoolCertificateAuthority.IssueBackendSiloAsync`, client and
server authentication, never a CA), fetched anew at each silo start. It is issued, and the authority's validity checked, on the wall clock and never on the
workflow clock, because a certificate follows real time ([one clock](constraints.md#one-clock)). The authority itself is created at its first use on the injected workflow clock, so a store whose authority was first created while that clock was moved ahead cannot issue backend-silo leaves until the operator deletes the `poolCluster` / `ca` setting and restarts, which creates a new authority. `PoolCertificateValidator.ForBackendSilo` accepts only
that subject: a silo refuses `backend` and `pool:*` leaves, and the pool validators refuse `backend-silo`. A refused
certificate logs one Warning that names the reason and the subject. A leaf is valid for a year and nothing renews it, so
a replica that runs longer than a year has to be restarted, as a pool process does.

### Start and stop

`BackendSiloHost` starts the silo in the `StartingAsync` step of the host, after the cluster library has joined and loaded
the configuration and before the web server and every other hosted service start. It waits until the silo is active, so a
service that starts, or a request that arrives, always finds a silo. `Hosting:StartupTimeoutSeconds` bounds this time
together with the rest of the host's start.

A silo lives exactly as long as its process. When it cannot start, the start of the host fails and the process exits. When
the cluster declares a running silo dead, Orleans' own fatal-error handler ends the process. In both cases the container
runtime starts the replica again; nothing restarts a silo inside a living process.

The silo stops in the `StoppedAsync` step, after every other hosted service has stopped, so a service can still call grains
while it stops. The stop is bounded at 30 s (`BackendSilo.StopBudget`), and that time is part of what the one
`Hosting:ShutdownTimeoutSeconds` budget (199 s with the chart, 204 s with Compose) spends. A host that fails to start after
its silo joined takes the silo out of the cluster when it is disposed.

Each silo writes its alive time every 5 s and reads the membership table every 5 s. The probes between silos keep Orleans'
times, but two of Orleans' safeguards are off, in the backend's silos and in [those of a pool](plugins.md) alike
(`SiloMembership`), so that a silo that falls silent, by a power loss or a cut network, is declared dead after about 10 s:

- `EnableConnectionLivenessCheck` holds back the vote against a silo from which a message arrived in the last minute.
- `EnableIndirectProbes` asks another silo to make the last probe. The silos of a pool wait for a cancelled call to be
  acknowledged (`WaitForCancellationAcknowledgement`, which the calls into a pool rely on), so the silo asked waits for
  the silent one and answers too late. Such a probe counts as unknown and brings no vote.

A process that ends resets its connections, so its peers notice at once. A silo joins only when every active silo of the
table answers it. A replica that crashed and returns at a new address therefore first has to evict its old silo: it
starts to probe it after about 15 s and declares it dead after three missed probes, so it is active after about 30 s.
One that returns at the same address replaces its old row at once. A membership table that cannot be written for a while
costs no silo its membership, because silos that answer each other's probes do not declare each other dead.

### The gate

`IBackendCluster` is the one way code in the main host reaches the silo. `Grains` returns the silo's `IGrainFactory` once
the silo is active. Before that the accessor throws `WorkflowHostStartingException`, which the API
answers as `503` with `errorCode` `workflow_host_starting` and `Retry-After: 1`. The main container registers neither
`IGrainFactory` nor `IClusterClient`: the pool clients are separate hosts too, and the gate leaves no ambiguity about which
cluster a caller reaches.

No health check reads the silo: a replica that answers HTTP has an active silo, because the silo starts
before the web server and the process ends with it.

### The bridge to application services

A grain lives in the silo's own container and reaches the main host's services only through three narrow doors:

- `services.AddBackendSiloService<T>()` in the main container, after `T` is registered, records `T` for forwarding. When a
  silo starts, the inner host registers each recorded type as a singleton resolved from the main root provider. Only
  singletons are forwarded; a service that is not registered or is scoped is refused at registration. The inner container does
  not own the forwarded instances and never disposes them.
- `IApplicationScopes.Open()` opens a scope of the main host, for a scoped service such as the workflow `DbContext`. The
  grain disposes the scope when its call ends.
- `IApplicationClock.Time` is the main host's `TimeProvider`, the workflow clock. The silo's own `TimeProvider` stays the
  wall clock Orleans needs for membership and reminders, which the workflow clock, being settable in tests, must not drive.
  The silo's `ILoggerFactory` is the main host's wrapped so that the categories of Orleans are floored at Warning.

A grain asks for these in its constructor and for nothing else of the main host. `IApplicationScopes.Open()` returns a full
scope of the main host, so that limit is held by review and not by the type: a grain resolves from the scope only the scoped
services of its own feature.

### Which grains a backend silo hosts

A backend silo hosts the grain classes of an explicit allow-list of assemblies (`BackendSilo.GrainAssemblies`, which holds
`Reeve.Infrastructure`) and the assembly of Orleans' runtime (`Orleans.Runtime`, which holds the system grains such as the management grain, and which the silo cannot start without), and no others. Orleans' assemblies are not signed, so no key identifies them and no name is trusted: the runtime assembly is the one that holds `UseOrleans` (`OrleansSiloGenericHostExtensions`). `Reeve.Api` references `Reeve.PluginHost`, whose Orleans
assembly part would otherwise register the pool's grains (`PluginInstanceGrain`, `HostRegistryGrain`, `TypeScopeGrain`,
`PoolSupervisorGrain`, `SiloTypeReleaseGrain`), and plugin-hosting grains must never be placeable on the backend cluster. A
feature keeps its grain interfaces and classes in its own folder of `Reeve.Infrastructure`, which references
`Microsoft.Orleans.Sdk` so that the Orleans code generator runs for it.

### What a grain decides

A grain decides nothing about the state of a run or of a budget. Every transition is a call into the workflow library's
kernel or run store; a grain decides only when and where to call. The tables the library owns stay the single truth, so a
grain that is lost with its silo loses nothing, and the next activation reads the state again.

A change of a grain interface or of a type it carries is a change of a message between replicas: it stays additive, or its
release ships an empty migration
([constraint](constraints.md#a-message-between-replicas-stays-additive)). Every grain interface, method and
serializable type carries an `[Alias]`.

### One grain syncs a repository

Every plugin, blueprint and widget repository and every resource index has one sync grain, keyed by kind and id. The
grain is not reentrant, so a second sync of a repository waits for the first. A sync ends after ten minutes or when the
replica that runs it stops, and its row records that it did not finish.

Calls go one way: an index sync calls the sync grains of the repositories the index names, and a plugin repository's sync
installs plugin updates. The install side never calls a sync grain ([why](#work-for-one-thing-at-a-time)).

### A stopping replica leaves the others' grains alone

The backend silo runs Orleans' distributed grain directory (`AddDistributedGrainDirectory`), not the default local one.
With the local directory, a silo that starts to stop makes every other silo deactivate each activation whose directory
entry it owned, so a replica that stops during a roll would also end the grains of the replicas that stay whose entries
it held, about one in N of them in a fleet of N. The distributed directory hands its ranges over when a silo stops, so
only the activations of the stopping silo end with it. The API is marked experimental in Orleans 10 (`ORLEANSEXP003`,
suppressed on that one call).

Every silo of the backend cluster has to run the same directory: a silo with the local directory and one with the
distributed directory do not agree on where an activation is registered. A release that changes the directory therefore
ships a migration, an empty one if it needs no other.

## Replica identity

A **replica** is a replica id: `REPLICA_ID` or `Workflow:Engine:ReplicaId`, required on every process
([constraint](constraints.md#every-process-has-one-replica-id-and-a-role-that-can-read-replication)). A **process** is the
replica id plus a process id drawn once at process start, so a restarted pod that reuses its replica id is a different
process.

The plugin roll's census and stage, the module-swap acknowledgement, the occurrence log and a member ask's expected
process all key on the process id. The library's epoch is not used, because it changes at every join, including an
in-process fence and rejoin. A running peer that has not reported makes the roll's census incomplete, and the roll waits.

### Two lists of replicas

The [fleet reader](#replica-status-and-alerting), and with it the status page, the replica logs, the restart and the
alerts, takes the replicas from the membership of the backend cluster (`IBackendReplicas`). The plugin roll's census
and the request relay go through the cluster library's members. Reeve keeps no
membership table or heartbeat of its own. In the library a crashed replica stops counting as running when its lease runs
out (`Cluster:LeaseTtl`).

A replica is **running** while its member row reads `joining` or `active` with a valid lease, or `fenced`. A `draining`
row, an expired lease and an id with no row are not running. The library never deletes a member row, so "has a row" is not
"running". A replica that restarts under the same id is the same replica. Under Helm a replaced pod is a new replica.

A fenced replica's process lives and is readmitted, so its flows wait rather than being adopted. A replica that exits
while fenced keeps its `fenced` row and reads as running until the same id joins again, and its flows wait. This case (a
pod replaced, or a StatefulSet scaled down, during a fence) is refused, not handled. The operator deletes the row
([running multiple replicas](../operations/running-multiple-replicas.md)).

Applied-snapshot agreement counts the active replicas of the fleet report. A replica that joins after an activation, one
that returns under its old id included, installs the active version.

## Exclusive work

The cluster library places work that must run on one replica. Reeve elects no coordinator and keeps no assignment map
([constraint](constraints.md#exclusive-work-is-placed-by-the-cluster-library)). Placement is best effort and correctness
is hard: churn can cause a brief gap or a duplicated attempt, never double execution, because a holder checks its tenure
before an effect outside the cluster. [The tenure contract](constraints.md#the-tenure-contract) tabulates when each
holder learns it lost its tenure and how far it can overlap a successor.

### Every unit kind is placed, non-convergent and registered on every replica

Every unit kind goes through `AddReeveUnit`, `AddReeveTenureUnit` or `AddReeveJob`. It uses the placer, is not convergent
and is registered on every replica, because the placer places only kinds its own replica registered. A unit with an effect
outside the cluster calls `EnsureOwner()` immediately before it. A unit whose feature is off is still placed and does
nothing.

The unit host retries a start that threw, with a backoff growing from 1 s to 30 s. A single node starts its unit kinds one
placement pass after it serves.

Singleton work placed this way includes the workflow journal reconcile, the repair of the plugin artifact store and the
pool follower. The operator's list is in
[placed unit kinds](../operations/running-multiple-replicas.md#placed-unit-kinds). Periodic clean-up and refresh work is
not a unit kind but a maintenance step ([background work](#background-work)).

### Each placed job is a unit kind of its own

Every job that is placed (the setup-flow reconciliation, the grant restore, the trusted-keys revalidation and the applied snapshots) is its own unit kind, run only while its replica owns
the kind. One kind per job lets the placer spread jobs over the fleet and hand each over on
its own.

A job checks its tenure before each effect outside the cluster. A job that finishes is not rerun in that tenure. One that
throws is rerun after a backoff. A job whose first pass must not wait for its interval runs one at the start of its tenure
(the workflow journal reconcile does).

### A per-key mutex is a held slot with a limit of one

`ClusterMutex` is a held slot with a limit of one: a 30 s time to live renewed every 10 s, and a final `Lost` token. A
drain does not end it. It stays held until its holder releases it. The plugin connection leases, the workflow
run lock and the plugin operation locks are mutexes.

No mutex is granted before the replica serves or while it is fenced, at any replica count. A crashed holder's key is free
after 30 s ([constraint](constraints.md#a-per-key-mutex-is-a-held-slot-that-its-holder-checks)).

### Plugin operations hold mutexes; the initialiser keeps a session lock

The plugin install, update-start, retention and broadcaster-apply locks are `ClusterMutex` keys. These operations
check the mutex's `Lost` token between steps and stop at the next one, so a draining or fenced replica stops installing
while a peer takes over.

- An install that stops before its record commits answers `409 install_in_progress`. After the record commits, it runs
  its tail.
- Instance create and delete take the update-start mutex for one commit and carry no `Lost` check.

The start of a process (the check, the migrations, the seeds and the cluster store) runs before the replica serves, when
every cluster primitive refuses an acquire. It takes `BootLock`, a PostgreSQL session lock on its own connection, and
waits for it as long as it is held ([advisory locks](#advisory-locks)).

### Each at-most-once use names its store and its outage policy

| Use | Primitive | When the store does not answer |
|---|---|---|
| Schedule occurrences, minimum intervals of camera triggers | Conditional write in PostgreSQL (`automations.trigger_marks`) | Refuses: nothing starts, and no run could start without PostgreSQL |
| Workflow run slots (`Parallel`, `Queued`), camera viewer and event-media slots | PostgreSQL held slot | Admits |
| OIDC refresh lease | PostgreSQL held slot, limit one | Refuses |
| Per-key mutexes | PostgreSQL held slot, limit one | Refuses |

A slot is held by a run or a socket on one replica, so it must end at that replica's fence, which only the database's
member rows can tell. Only a serving replica takes a slot.

A single node behaves the same: it takes a PostgreSQL slot for each `Parallel` or `Queued` run.

### A plugin's sign-in is refreshed on demand by one grain

`IPluginOAuthGrain`, one activation per plugin instance, refreshes the instance's OAuth tokens. Nothing scans for tokens that
run out: a plugin that asks for its token gets the stored one while more than `Plugins:OAuth:RefreshAheadSeconds` are left,
and otherwise the replica that serves the call asks the grain and reads the row again. The grain runs one refresh at a
time, so replicas that ask together spend the refresh token once. A daily maintenance step asks the grain to renew the
sign-in of every enabled instance whose tokens were not renewed for 7 days, so a sign-in nobody uses does not lapse.

The client secret an instance's plugin set lives in the instance, in its pool. The grain reads the refresh context with
`plugin.oauth.refresh-context.read` (5 s limit) and then asks the provider (10 s limit). A stop of the process before the
request ends the refresh. Once the request is sent, the request, the read of the answer and the save run to their end,
because the provider consumes the old refresh token at the send. Every save is one conditional update on the encrypted
tokens the grain read, so a sign-in a person completed meanwhile always wins.

Only the provider's `invalid_grant`, or a stored sign-in that cannot be decrypted, flags the instance for a new sign-in. The
grain's answer names the outcome and never holds a token:

| Outcome | What the plugin gets |
|---|---|
| Fresh | The token |
| The provider is unreachable (transport error, timeout, 429, 5xx), refused with any other error, or the instance is not running | The stored token while it is valid, then an error that names the case |
| Sign-in required | An error that asks for a new sign-in in the plugin's settings |

## Background work

Periodic work that has to run once in the home (clean-ups, refreshes, the network scan, the repository sync, the storage
switch) is a list of small steps. One grain, `MaintenanceGrain`, runs them all. It is a
[home singleton](constraints.md#exactly-one-in-the-home-is-a-home-singleton), so it is active on one replica at a time.
The steps, their periods and what a person notices are in
[running multiple replicas](../operations/running-multiple-replicas.md#background-steps).

### What a step is

A step is a class that implements `IMaintenanceStep`. It has one method, `RunAsync(CancellationToken stop)`, that does
the work once and returns how it ended:

| Result | Meaning | Next run |
|---|---|---|
| `Done(detail)` | Finished. The detail is a short text for the caller of "run now", or null | After one period |
| `MoreToDo` | This run did its share and there is more | After one minute, or one period if that is shorter |
| An exception | The run failed. Its message is what a person reads | After five minutes, or one period if that is shorter |

### Adding a step

1. Write the class in the folder of its feature. It takes its services from the constructor. Every run gets a fresh
   scope of the main container, so a `DbContext` is new each time.
2. Add one line to the file of its group in `backend/src/Reeve.Infrastructure/Maintenance/Registration/`:
   `AddMaintenanceStep<MyStep>("my-step", period, timeLimit)`. The name is unique and is also the name in the alert. The
   time limit is two minutes when none is given.
3. Add a readable name to `frontend/src/features/system/backgroundWorkNames.ts` and a row to the operator's
   [table of steps](../operations/running-multiple-replicas.md#background-steps).

Rules for the class:

- **It can run again at any time.** A run may be cut off in the middle, may start again on another replica and, for a
  moment while a replica is dying, may run twice. An effect that must not happen twice claims it with a conditional
  `UPDATE` first.
- **It throws on failure.** It does not catch an error to log it. A step that works through a list finishes the other
  items first and then throws one error that names the ones that failed.
- **It passes `stop` on.** The token fires at the time limit and when the replica stops.
- **It limits one run.** A long backlog is worked off in parts with `MoreToDo`.
- **It keeps nothing on its own.** Its instance ends with the run. What has to survive goes into the database. What may
  be lost with the replica can stay in a singleton, as the retry times of `catalogue` do.

### How the grain runs the steps

- Each step has its own timer, so a slow step delays no other one. A step never overlaps with itself.
- After the grain has started, the first runs of all steps are spread over one minute.
- "Run now" is a call to `IMaintenanceGrain`. `RunNowAsync(name)` waits for the run and answers `Completed`, `Failed` with
  the error, or `UnknownStep`. `StartNowAsync(name)` does not wait. A call that comes while the step runs waits for that
  run and then for one more, which all such calls share. The network scan, the refresh of secrets and the storage switch
  are started this way.
- A step that has failed for one hour without a success raises the alert `background.step_failing`. The next success
  clears it.
- `GET /api/system/background-work` (`home.manage`) answers the last success, the last error, since when the step fails
  and the next run. The box "Background work" on the Cluster tab shows it.

### What is lost in a crash

The times and errors live only in the memory of the grain. When its replica stops, another active replica starts the
grain, and every step runs again within the first minute. The box is empty until then, the hour before an alert starts
again, and a daily step runs once more. A step that was cut off starts from the beginning. No step runs while no replica
has started.

### Work for one thing at a time

A step runs once in the home. Work that has to exclude only a second run for the same thing is a grain per thing:
[one per repository](#one-grain-syncs-a-repository) and
[one per plugin sign-in](#a-plugins-sign-in-is-refreshed-on-demand-by-one-grain). A step may call such a grain. The step
`catalogue` calls the sync grain of every repository and index that is due.

The sync grains are not reentrant, so their calls go one way only: from an index to its repositories, and from a
repository to the installation of plugin updates. Nothing calls back. A call back would wait for the sync that made it,
until its time runs out.

The demo content is a grain too (`DemoContentGrain`). It keeps the last run in grain storage, so a run that its replica
did not finish reads as interrupted, and a person or the demo mode starts it again.

## The hint bus

`IClusterBus` carries every cross-replica hint over the [backend cluster](#the-backend-cluster). Each silo runs one grain
service, the replica link, and a publish sends the message to the link of every other active silo. A publish never
reaches the publishing replica, never fails a caller and does not wait for the replicas. Before the silo is active, on a
single replica and in a composition without a silo it sends nothing.

- **Order.** The messages of one sender reach a subscriber in the order they were published. The sender keeps a queue per
  replica and sends the next message once that replica has taken the previous one, because Orleans does not keep the
  order of calls that are under way at the same time. The receiver has a queue per subscription, so a slow
  subscriber holds up nobody else.
- **Loss.** A message that cannot be sent is logged and dropped, and nothing is repeated. A handler that throws is logged,
  and the next message is handled. While a replica is frozen, the messages for it wait in the sender's memory and each
  one is given up after 30 s; once the cluster declares the replica dead, its queue is dropped. The other replicas are
  served meanwhile.
- **Reconcile.** A subscriber that mirrors other state passes a callback that reads it again. It runs when it subscribes
  and whenever a replica appears among the active ones.

Publishes are best effort, and each channel has a database-authoritative backstop.

| Hint | Backstop |
|---|---|
| Workload reconcile request | The leader's periodic drift pass |
| Workload settings changed | The settings cache's short time to live and its reload when a replica appears |
| Hub credential revoked | Periodic authoritative credential revalidation |
| Device ingest view changed | The view's absolute time to live |
| Storage state changed | Each replica's reload every 60 s |
| Adapter session list of a replica | The same list, sent again every 30 s |
| Adapter session terminate | The session's own check of its token |

Channel names (including `workload_module_swap_ack`) are wire names. They are append-only and never renamed outside a
release with a migration ([frozen names](constraints.md#a-frozen-name-is-renamed-only-by-a-release-with-a-migration)), or
replicas of two builds silently drop each other's hints. A message is the payload as JSON, and its changes
[stay additive](constraints.md#a-message-between-replicas-stays-additive).

The workflow library sends its restart and debugger signals over its own Redis publish/subscribe, not over this bus.

### Every replica knows which replica holds an adapter session

An adapter's session terminates on exactly one replica. Each replica keeps its own sessions and the last list of every
other active replica in memory. A replica sends its list when a session opens or closes and every 30 s, and asks a replica
it has no list from once. The lists of a replica that is no longer active are dropped.

A session is *here*, *at* a named replica, *nowhere* or *not known yet*. Nowhere is said only when every active replica has
sent its list. Until then a read waits up to 2 s for the open question and then answers not known yet, which no reader
takes for a lost session: the health gate pauses its clock and a plugin's devices stay as they are.

When an adapter reconnects on another replica, the message that announces the new session closes the older one. The list
sent every 30 s only repairs what the replicas know and closes nothing.

A command for a session on another replica goes there as one request, and the answer carries the adapter's response. It
is sent once and stored nowhere. A replica that is gone gives no session, and one that does not answer gives a timeout:
the adapter may have carried the command out. The workloads side is in [workloads](workloads.md).

### A button press for the Matter bridge is a bus message the link de-duplicates

A button press seen by a replica the Matter bridge is not connected to is published on its own channel,
`matter_bridge_button_press`. The link keeps the last 10 s of fire keys and admits a press once. A press is at-most-once
on this transport.

## Configuration writes

A configuration write appends to the cluster library's change log in the transaction that commits it. Every replica's
applier reads the log, rebuilds the state of each changed aggregate type from one database snapshot with one reconciler per
type, and publishes it as a new generation. A request reads the generation it pinned at admission
([constraint](constraints.md#configuration-derived-state-is-read-through-a-generation)).

The request that made the write is answered only once every serving replica has applied it
([constraint](constraints.md#a-configuration-write-is-answered-once-every-serving-replica-has-applied-it)). The wait set
is the replicas holding a lease on the database clock. A replica that lost its lease or fenced is not waited for, and a
starting replica catches up before it serves.

| Outcome | Answer |
|---|---|
| A wait that runs out | `202 write_unconfirmed` |
| A commit a fenced replica refuses | `503 write_refused` |

A write waits for the slowest serving replica. A crashed replica holds it at most `AckTimeout` (51 s). A stalled one
fences after `ReconcileTimeout` plus `ApplyStallLimit` (45 s). The web application and the companion show a notice and
re-read on both answers. Some components converge after the answer (plugin instance starts, the pool a plugin type runs
in, the Matter exposure gate, the egress allowlist). The dispatch checks refuse a stale instance key and a
moved grant meanwhile; none reads the pool of a type, so an instance keeps serving in the pool it runs in until that
pool is sent the set without it ([moving a type](plugins.md#moving-a-type)).

### Aggregate types with special rules

**Resource indexes.** The `indexes` type captures only the configuration columns of `integration.resource_indexes`. The sync
job writes the state columns (ETag, sync times, error, publisher key) on the same row. An update that touches only
uncaptured columns appends no entry, so a sync pass never wakes the applier. A write to `api/resource-indexes` calls
`EnsureWritable()` first. A manual sync does not. The boot seed reads the rows through EF, because it runs before the first
generation exists.

**OIDC settings.** The `oidc` type holds the enabled flags and the providers with their decrypted client secrets, the
deployment client secret already laid over the provider it is bound to. Sign-in, callback, session refresh and the
administrator's identity link read it through `IOidcSettingsReader`.

- On a serving replica the reader answers the generation the request pinned, so a login sees every provider edit whose
  write was answered.
- On a replica that does not serve, or when the pin is not the generation the replica holds, it reads the settings store
  with the same overlay and redaction. Sign-in paths are allowed on such a replica.
- The reconciler registers each decrypted secret for log redaction and drops the cached metadata document of a provider
  whose issuer or metadata address changed. It writes nothing.
- The binding of the deployment secret to the sole provider is recorded by a boot step on every replica and by every save
  of the OIDC settings. It appends no entry.
- `UpdateOidcAsync` calls `EnsureWritable()` after its permission check.

A client secret that cannot be decrypted is `null` in the record until the next write to the OIDC settings or a restart.
Restoring the data-protection key ring alone does not bring it back on a serving replica.

**Trusted signing keys.** They are not part of a generation. Every verification and an instance start's revoked-key rule
read `integration.trusted_signing_keys` on every call, so a trust or revoke reaches every replica on its next read, and a
replica that has not started serving can still verify an artifact it restores at boot. When the deployment declares
`Managed:TrustedKeys`, the list is answered from the validated configuration snapshot instead and writes to it are refused.

The `trusted-keys-revalidation` job revalidates the installed signatures on one replica when the hash of the effective
lists differs from the one it last revalidated (runtime setting `plugins` / `trusted_keys_revalidated`). A key write through
the API wakes it, locally and through the hint channel `trusted_keys_revalidation_requested`. A lost hint costs at most one
30 s check. A pass that keeps failing on the same list is retried after a delay doubling from 30 s to 15 minutes.

**Managed home.** When the deployment manages the home (`Managed:Home`), the `home` reconciler reads no rows and the record
comes from the managed snapshot on every replica. A changed `TimeZoneId` reaches the next device-access check on each
replica as soon as it reloads the file, with no change entry.

### Saves are captured where they commit

`ReeveDbContext` and `WorkflowDbContext` carry the cluster capture, added after their DI
interceptors ([constraint](constraints.md#configuration-saves-are-captured-into-the-change-log)), so the entries land in the
transaction that commits. The workloads context has no capture. The host registers the cluster library and the capture
mapping itself, not through `AddInfrastructure`. A context built without them throws, so a hand-built test container that
builds a primary context calls `AddClusterCapture`.

When you add a mapped entity:

- An entity type maps to one aggregate type. `DeviceSource` exposes its owning device's id as a mapped property so the
  capture key can read it. Plugin type ids are lower-cased in capture keys.
- `Home` maps to `access`, so the home and location write services and the onboarding completion append the `home` entry
  themselves, in the transaction of the save (`IConfigChangeWriter`).

A write the capture cannot see appends its entry itself:

- The write that begins a transaction appends last and commits (`ConfigWrite`).
- A write that joins an open transaction hands its entry to the committer that adopted the transaction
  (`ConfigWrite.Defer`, `ConfigWrite.Adopt`). A transaction whose committer has not adopted it is refused, because
  appending inside it would hold the cluster-wide change-log lock for the rest of its work.
- The workflow editor appends one `workflow` entry before its commit (`IWorkflowWriteLog`), because promote and rollback
  are bulk updates the capture cannot see. A publish or rollback reaches peers at the applier's poll, not by wake-up.

Raw writes that change nothing a reconciler reads append nothing: runtime settings, the OIDC deployment binding, the
rewrite of sensitive plugin configuration into its encrypted form, a stored-secret replacement, a plugin's own settings
writes and plugin-reported device columns.

## Requests between replicas

A replica's report, its log lines and its stop are asked through `IReplicaRequests`, a call between the silos of the
[backend cluster](#the-backend-cluster) that names one replica
([logs and restart](#logs-and-restart-ask-one-named-replica)). Every other request to another replica goes through the port
`IReplicaRequestRelay`, which runs over the library's member ask
([constraint](constraints.md#a-request-to-another-replica-goes-through-a-port)).

| Call | Addresses | Used for |
|---|---|---|
| `SendAsync` | A process | Flow submits, the flow end hook |
| `SendToReplicaAsync` | A replica id, no process check | A plugin's holder call |
| `ListLivePeersAsync` | The running peers | Peer lookups |

The Matter bridge's pairing actions and its resync go through `IReplicaRequests` to the replica the bridge is connected to.

**Sealed.** Every request and answer is a format byte followed by JSON sealed with ASP.NET Data Protection (purpose
`Reeve.ReplicaRequestRelay`, one sub-purpose per direction) on the key ring the replicas share. The library keeps both
directions in Redis in plain text, and a flow submit carries raw form answers and the user id; a pooled OAuth refresh-context read
carries the instance's client secret in the answer, but it travels as a call on the pool's grain and not through this relay. A handler's exception and a
request that does not open answer `failed` with no text, logged on the serving replica. A replica whose key ring differs
from its peers' can neither serve their requests nor read their answers.

**Size.** A sealed request or answer is at most 1 MiB, the library's limit for the relay (`AskMaxPayloadBytes`); a larger
request is not sent and a larger answer is replaced by a handler error. The envelope's JSON is written with relaxed escaping
(it is sealed and never shown in a page, so markup characters are written as themselves) and a fixed-width issue time, and
every reader decodes either form. The relay gives the exact sealed size of a request for a kind and a payload (addressed to a process or to a replica) and of
an answer for a body, so a caller can refuse a request that cannot fit before it sends it. The host sets the library's
limit from the one value the size check uses.

**Outcomes.** A process-addressed send asks only a target the roster reads as running. The target answers `gone` when
another process of that replica id took the request. `gone` is the only outcome that lets a flow be adopted elsewhere.
Roster faults, busy or fenced targets and unanswered asks never yield it.

A request that never ran (nobody took it, the target was stopping or had no handler, the roster was unreadable) is safe to
retry. A roster that cannot be read in time throws, which differs from "not running". A replica that crashed inside its
lease reads as running until the lease expires, so a request to it waits its whole budget. A forwarded flow submit is
withdrawn when not taken within 5 s and answers `503 FLOW_OWNER_BUSY`. A stopping process takes no new request, and peers
read it as running until its drain writes `draining`.

**No request is a durable command.** The host registers no handler for the library's durable commands. Opening a Matter
pairing window, rotating its code and removing a fabric need their answer now, and a replay after the fact is wrong.
Redescribe stays a durable job of its own, and workload commands stay durable in the workloads library.

### A request over the replica link

`IReplicaRequests.AskAsync` asks one replica by its id over the replica link of the [backend cluster](#the-backend-cluster).
A feature registers its handler with `AddReplicaRequestHandler<THandler, TRequest, TAnswer>()`. The request type is the
key, a second handler for it is refused at registration, and the handler runs in a scope of its own in the main host. A
request to the own replica runs the same handler without the network.

| Answer | Meaning |
|---|---|
| `Answered` | The handler's answer, which may be null |
| `Gone` | No active replica has the id, or the replica died before it answered |
| `NoAnswer` | The timeout passed, the message was refused, or the replica has no handler or its handler failed. Both replicas log what they know |

The caller's cancellation surfaces as an exception. The caller's timeout ends the wait, not the handler, and no
caller waits longer than 10 minutes for another replica. A replica that crashed without a trace counts as active until the cluster declares it dead,
so a request to it waits until then or until the timeout. Nothing is repeated: the caller decides whether to ask again.

### Flow submits are forwarded to the owning process

A plugin config, options, action or repair flow is owned by the process that started it, because a plugin may keep the
flow's work in memory. A submit arriving elsewhere is forwarded through the relay and runs on the owner. A forwarded submit
is never forwarded again, and when the owner is gone the receiver adopts the flow.

- A submit made with a personal access token carries the token's id. The owner runs it as that token, resolved again from
  the database, so the scope applies there too. A token revoked or expired meanwhile answers 401.
- The forwarding wait is the owner's submit timeout plus a margin, so the owner's answer to a timed-out plugin arrives
  first.
- A fenced replica runs no flow step until readmitted. A draining one starts no work that could outlive the plugin host.
  A retry reaches a peer.
- When a peer adopts a flow while a step runs, the step's write is refused and the client retries on the code alone.
- Relay handlers stay registered until the process exits, so requests already taken finish while stopping.
- Flow finish payloads can contain secrets, so the result is populated only on the action branch.

The web application and the companion retry a busy owner for 249 s, which covers the longest stop and the lease of a
replica killed before it wrote `draining`.

### Flows of a pooled type run on any replica

A flow of a plugin type that runs in a pool keeps its work in the pool, in the type's factory, not in a backend process, so
no replica owns it in the sense above. A start runs on the replica that received it. A submit arriving at another replica
than the flow's recorded owner is not forwarded: that replica takes the flow over with the same check-and-set that
adopts a flow whose owner is gone (`FlowPlacement.Roaming`), so one takeover wins and a replica that loses it answers
503 `FLOW_OWNER_BUSY`, which the client retries. The step then runs here: the replica opens a scope in the pool, calls it
and closes it (see [plugins](plugins.md)).

- No start is relayed. `configflow.start` and `repairflow.start` do not exist, and a start refuses nothing because of the
  replica it arrived at.
- `configflow.submit`, `repairflow.submit` and `configflow.end` still exist, for the flows of types that run in the
  backend process.
- A step of a flow whose pool this replica has no client for fails as the call of an instance does: a configuration, options
  or repair step answers a retry, and a start answers the pool's absence.

### Plugin calls go to the connection-lease holder

A plugin keeps a long-lived connection on the replica that holds its connection lease, a held slot keyed
`plugin-conn:<type>:<instance>:<resource>`. A command or resync that reaches the instance on another replica is passed on
by the plugin through `IPluginConnectionOwnership`, and the host carries it:

1. When this replica holds a valid lease on the key, the call runs here.
2. Otherwise the slot holder read names the replica whose slot on the key is valid by the database clock. More than one
   holder, like none, is no holder.
3. The call goes to that replica as the member request kind `plugin.holder-call`, sealed like every relay request.
4. The holder answers `unreadable` for a payload it does not know and runs nothing. It runs the call only when it runs that
   instance of that type and holds a valid lease on the key. The call is marked as forwarded, so a call that reaches the
   facility again on that flow is refused. Otherwise it answers `not-holder`. A plugin failure answers
   `failed:<reason code>` with no message text.

A plugin that runs in a pool takes no part in these steps: the pool grants its lease and runs the call on the instance itself ([a pooled plugin's connection lease](plugins.md#a-pooled-plugins-connection-lease-is-answered-in-the-pool)), so a holder call for a pooled resource is answered in the pool and never reaches the relay.

A call that did not run (no holder, a failed lookup, not taken, `not-holder`, `unreadable`) throws
`PluginHolderUnavailableException`. An unanswered call, an answer this build cannot read or a relay failure throws
`PluginHolderCallUnconfirmedException`, a `TimeoutException`, because the holder may have run it. Nothing waits for a new
holder.

The answer budget is `Workloads:Gateway:CommandTimeoutSeconds`, capped at `Cluster:ActionTimeBudget` minus the relay's 2 s
ask share. The take budget is at most 5 s of that. An action budget below 3 s is refused at start.

### A workflow run starts where it is asked

A run starts on the replica that is asked to start it: the one that evaluated the trigger, the one a debug request
reached, or the one that resumes it. Which pools its blocks are in does not move it. The run opens a scope grain of each
pool it needs and calls it from where it runs ([the block](plugins.md#a-block-reaches-its-pool-from-the-replica-that-runs-the-workflow)).

### Redescribe runs on the replica that has the job

The replica that claims a manual redescribe job runs it: it asks the plugin instance in its pool and applies the answer
through the instance's event sink, which every replica can build. No other replica is asked. The job stays durable in the
device-model job store. Its lease is at least `DeviceModel:RedescribeCallTimeout` (120 s) and is renewed while the job
runs.

### Logs and restart ask one named replica

`GET /api/system/replicas/{id}/logs` and `POST /api/system/replicas/{id}/restart` ask the replica the path names, this one
included, through `IReplicaRequests` and wait at most 5 s. Without session affinity the replica serving a request is
whichever the balancer picked, so no request means "this replica".

| Answer | Status |
|---|---|
| The replica answered | 200 for logs, 202 for a restart |
| The replica is not an active member of the backend cluster | 404 `REPLICA_NOT_RUNNING` |
| The replica did not answer in time | 503 `REPLICA_NO_ANSWER` |

A restart needs `confirm: true` (400 `REPLICA_RESTART_CONFIRM_REQUIRED` otherwise) and the managed capability
`HostOperations`. The audit entry is written before the request is sent. The replica answers first, waits 500 ms and stops
its host with exit code 0, and the container runtime starts it again. `503` does not say that nothing happened: a replica
that took the request and went down before its answer arrived looks the same.

## Fencing

A replica fences itself when it cannot keep the acknowledgement's promise by its own account: its lease cannot be renewed,
its applier has stalled past `ReconcileTimeout` plus `ApplyStallLimit`, an attempt is stuck, a fatal fault occurred, or the
database has moved to a new timeline. It never fences by comparison with its peers, because lag measured relative to peers
cascades: one pod restarting past a failed entry would make every peer look behind.

A fenced replica:

- refuses requests outside the reachable-when-fenced set with `503 replica_fenced`. That set is sign-in, `me`, health,
  metrics, `version`, `client-config`, system status, replica logs and restart, and the cluster status and skips;
- aborts the connections it tracks and stops its unit kinds and mutexes;
- rejoins with a full load.

A single-replica home fenced by a long pause is an outage of the whole interface until it rejoins. A type whose full load
keeps failing keeps the replica out of service. A skip opens the way when no replica has acknowledged the entry. Otherwise
only a release that fixes the reconciler does.

### Eligibility after a fence

Actors that act for the fleet but hold no tenure (background plugin dispatch, peer calls, discovery providers, flow steps,
device-model job claims, trigger fires) read the singleton `ReplicaEligibility`. The fence sink turns it off at fence step
4 and `ReplicaReadmissionHostedService` turns it on again
([constraint](constraints.md#exclusive-work-stops-while-the-replica-is-fenced)). Readmission reads the local phase, never
the readiness status, and requires that no fence was counted since the `Serving` read.

## Replica status and alerting

`IFleetReports` is the one reader of what the replicas say about themselves. It takes the active replicas of the backend
cluster, asks all of them in parallel for their report and returns one entry per replica:

- The report of the replica that asks is read in memory. With one replica nothing leaves the process.
- A replica has 4 s to answer, longer than the 2 s a report waits for a plugin whose health getter hangs. One that does not
  answer stays in the list without a report.
- A replica that is gone by then drops out of the list.
- Nothing is stored. The status page, the plugin health view, the applied snapshots, the camera ingest peers and the replica
  alerts each ask when they need the answer.

A report holds the plugin faults and plugin health, the instances waiting for a secret, the secret providers, the unresolved
references, the errors of the managed configuration, the declared snapshots, the faulted pool clients and, on a replica that
serves the camera plane's ingest, its ingest address. A replica reads that address to leave a camera path on the replica that
registered it ([replicas share one path](camera-webrtc-signalling.md#replicas-share-one-path-per-camera)).

**A replica that dies** leaves the list when Orleans declares it dead, about 30 seconds after a crash. Until then its row on
the Cluster tab reads "Did not answer". No table, history or alert follows it: the container platform shows a container that
does not start, and its reason is the last line of that container's log.

**Alerts.** The alert reconciler runs every 30 s in the [health pass](../reference/alerts.md#the-health-pass), on one replica. It raises on conditions a report
shows and clears one only while every active replica has answered. An unknown condition clears nothing. A replica that has
left the list holds nothing. When the fleet cannot be read, the pass does nothing. The alert row keeps the original raise
time.

`GET /api/admin/cluster/status` answers the cluster library's own read of its members, their fences and their status sections
to `home.manage` only, on a fenced replica too. The replica that holds a unit kind is in `reeve_cluster.owned`.

## Start-up and shutdown

A backend process has one way in and one way out. It checks the database, migrates it when that is safe, starts its silo and
serves. If any step fails it exits, and the container runtime starts it again. Failed starts are neither counted nor stored,
and there is no reduced mode of operation.

### The start sequence

1. The settings are read and validated.
2. The process waits for a PostgreSQL that does not accept connections yet, up to `Database:StartupWaitSeconds` (90 s).
3. It takes the migration lock ([advisory locks](#advisory-locks)) for steps 4 to 6.
4. It runs the [start check](#the-start-check).
5. It applies the pending migrations and the seeds, in the order of
   [the schema constraint](constraints.md#the-schema-is-a-migration-chain-applied-at-boot-under-a-lock).
6. It creates or updates the tables of the cluster store and releases the lock.
7. The host starts: it waits for Redis, joins the cluster library, loads the configuration, and then the silo becomes active
   ([start and stop](#start-and-stop)).
8. The other hosted services start one at a time, the web server among them, so HTTP opens only on a replica whose silo is
   active.

`Hosting:StartupTimeoutSeconds` (300 s, range 30 to 3600) bounds steps 7 and 8. The library's join and first full load retry
without limit inside it. Steps 2 to 6 are outside it, and the chart's startup probe covers all of them. A start that
legitimately needs longer repeats until the operator raises the setting and the probe.

**A failed start** writes one line, `[start] <type>: <message>`, to standard error and exits with code 75. An invalid managed
configuration has its own line and exits with 78. A host that ends through a fault after it had started exits with 75 too, and
a requested stop exits with 0. A start that always fails, for example on a bad setting, therefore repeats until a person reads
that line and fixes the cause.

### The start check

`SchemaCheck` compares the migrations this build knows with the ones the database has, for the host's, the workflow library's
and the workloads library's chain, and reads which other backends are alive.

| Database | Other backends | Result |
|---|---|---|
| Has a migration newer than the newest this build knows | any | Refused at once: the database is newer than this build |
| Lacks a migration | none alive | Migrates |
| Lacks a migration | at least one alive | Looks again every 5 s for 2 minutes, then is refused and names the replicas that still run |
| Has every migration | any | Starts beside the others |

A migration id starts with its timestamp, and only an applied id that sorts after the last known one counts as newer. An older
unknown id is ignored, because a squashed chain leaves its ids in the history.

`LiveBackends` reads the other backends from the membership table of the backend cluster: every row that is not dead, does not
carry this replica's id and has a heartbeat younger than about 30 seconds on the database clock. A replica that holds a valid
lease in `reeve_cluster.member` counts too. Two minutes outlive the row of a predecessor that crashed, so a restart never needs
a hand. The host that wrote the heartbeat and the database have to agree on the time, as they do for Orleans itself.

The start check asks nothing when there is nothing to migrate, so a database that is up to date never keeps a replica from
starting. It does not compare builds, because replicas of two builds over one schema may serve side by side
([upgrades](#upgrades)). It does not catch an old replica that starts in the seconds between the check and the new silo; that
replica logs errors until it is replaced.

The installer of the cluster store reads the same list and refuses to change the store's tables while another backend runs.
The version of the store is the hash of its scripts plus a revision, so a new Orleans package with unchanged scripts leaves
the store as it is.

### Liveness and readiness

`/health/live` answers while the process answers. `/health/ready` answers 200 once the host has started, which includes an
active silo, and until it begins to stop, while the cluster library reports the replica as serving. PostgreSQL, Redis,
discovery and the read replica are shown as degraded in `/health/details` and never take a replica out of rotation: they fail
for every replica at once, and a request then gets a clear error instead of no backend
([constraint](constraints.md#readiness-says-that-the-replica-started-and-serves)).

### The stop budget

`Hosting:ShutdownTimeoutSeconds` is the one budget of a stop, 45 s by default. Hosted services stop in reverse registration
order. The member-ask dispatcher stops first and keeps a quarter of the budget to finish the requests it took. Then the
library's drain starts. It waits out the requests running at its start (up to `ProxyReadTimeout`) and ends by writing
`draining`, so requests a replica took finish before peers can adopt its work. The backend cluster's silo stops last, after
every hosted service, and may take 30 s. What still runs when the budget is spent, a very large upload for example, is cut
off.

The chart sets 199 s, after a 5 s preStop sleep, and a termination grace period of 214 s, which hold the library's drain in
full: `StopBudget` + `ProxyReadTimeout` + 2 × `RenewTimeout` (131 s) plus 5/16 of the timeout. Compose sets 204 s and 214 s. A
values file that sets the shutdown below that does not render. A request that stays open without a bound ends on host stop
([constraint](constraints.md#a-request-that-stays-open-ends-when-the-host-stops)).

## Timings

The cluster timings are the same on every replica and sized for a Raspberry Pi 4 on an SD card, whose multi-second I/O
stalls must not fence it. The library has no per-replica option, so a mixed fleet takes the slowest node's numbers.
A release that changes them ships a migration, an empty one if it needs no other
([constraint](constraints.md#a-message-between-replicas-stays-additive)).

| Option | Value | What it bounds |
|---|---|---|
| `Cluster:LeaseTtl` | 30 s | Member lease; a crashed replica's hold on writes and roster |
| `PlacementInterval`, `StopBudget`, `FencedTransactionTimeout` | 2 s, 5 s, 5 s | With `LeaseTtl`, a unit's failover after a crash: 41 s |
| `RenewInterval`, `RenewTimeout` | 3 s, 3 s | Lease renewal |
| `ClusterMutex:TimeToLive`, `ClusterMutex:RenewInterval` | 30 s, 10 s | A crashed or draining holder's key; three renewals per time to live ride out a missed one |
| `Cluster:ReconcileTimeout` | 15 s | One reconciler attempt, a full load included |
| `ApplyStallLimit`, `AckTimeout` (derived) | 30 s, 51 s | Fence after a stall (45 s with `ReconcileTimeout`); the longest a write waits |
| `Cluster:ActionTimeBudget` | 55 s | The longest a writing handler is declared to take |
| `Cluster:ProxyReadTimeout` | 120 s | The shortest read timeout of any proxy in front of a replica |
| `Hosting:ShutdownTimeoutSeconds`, grace period | 199 s, 214 s (chart); 204 s, 214 s (Compose) | Both drains: 194 s in all with the chart's value, 195 s with Compose's |

`ProxyReadTimeout` must exceed `ReadIndexTimeout` plus `ActionTimeBudget` plus `AckTimeout`, which the library checks at
start. A 60 s proxy read timeout would leave a 13 s `ActionTimeBudget`, too short for a plugin install with an inline
pull, a bundle import or a blueprint install. A 10 s `ReconcileTimeout` fences a Pi on an ordinary stall.

## Load balancing without affinity

Nothing pins a client to a replica ([constraint](constraints.md#transport-and-proxies)).

**Real-time hub.** State pushes, availability and device events reach clients over one hub authenticated by the session
cookie the REST API uses, never a bearer token. Clients open the WebSocket without the SignalR `/negotiate` call, so a
connection is one request any replica can take. The server offers the WebSocket transport only. A route that drops
WebSocket upgrades gets no realtime, and nothing falls back to long polling or server-sent events.

- Every connection joins its user's group (`user_{userId}`). Each push goes to the groups of the users who may see the
  device, read from the `access` state at broadcast time. The Redis backplane carries it to whichever replica holds the
  socket.
- A replica that is not serving sends nothing, rather than push from a state that may miss a revocation.
- Alert pushes carry only the id and go to the view-permission group (or to the users who may see the subject).
- A client that left its group to mute the stream leaves it again after each reconnect, and anything pushed while the
  socket was down is re-read by the clients ([clients](clients.md), [SignalR reference](../reference/signalr.md)).

**Any replica answers for an installed type.** Whether a plugin type is installed is read from its installation record,
not from the serving replica's registry. A replica asked to create an instance of an installed type it has not loaded
yet applies the install itself and answers once the type registers. After `Plugins:TypeCatchUpTimeout` it answers 503.
Starting, resuming and submitting a flow resolve the type the same way and answer `503 PLUGIN_TYPE_NOT_LOADED`, leaving
the flow as it was. Every replica applies every enabled instance: an instance runs in its pool and every replica holds a proxy for it ([every replica runs the instances of a pool](plugins.md#every-replica-runs-the-instances-of-a-pool)). Creates, deletes, enables and disables reach each
replica through the `plugin_instance` generation. See [plugins](plugins.md).

**Balancer resend rules.** The chart's ingress and the Compose balancer give a replica 2 s to accept a connection and then
try the next one. After a connection error or a `503` they resend an idempotent request, up to three tries, never more
than 5 s after it arrived and never after a read timeout ([constraint](constraints.md#transport-and-proxies)). A refusal at admission means nothing ran. A request that timed out
may have committed.

The balancer matches the status alone, so it may resend a `PUT` or `DELETE` answered `503 write_refused`. What those
handlers do outside configuration must be idempotent. The web application and the companion retry an admission refusal once
after `Retry-After` and never retry `write_refused`. The Compose balancer counts only connect errors and timeouts, so it
does not take a replica out of rotation for a `503`.

**The frontend re-resolves the backend.** The frontend image proxies `/api/` and `/hubs/` to an
upstream whose one server, `REEVE_BACKEND_UPSTREAM`, is re-resolved through every nameserver in the container's
`/etc/resolv.conf` (`valid=5s`). A name in `proxy_pass` is otherwise resolved once at start, so a backend recreated on
another address would answer 502 until the frontend restarts
([constraint](constraints.md#web-and-mobile-client-rules)). Unless the nameserver answers the short name,
`REEVE_BACKEND_UPSTREAM` must be fully qualified. The chart sets it from `clusterDomain`. An operator's own
`default.conf` is served untouched and resolves once at start.

## Plugin roll

A plugin update reloads one replica at a time.

**Turns are leases on the database clock.** The roll's leader sends one replica at a time its turn. The replica claims the
turn itself in one row per plugin type, `integration.plugin_roll_turns`, written by single autocommitted statements that use
`now()`, so every age, expiry and fence bound is on the database clock. The holder renews the lease while the turn runs, up
to a turn budget, and releases the row with the turn's outcome.

No replica may fence before the row's expiry plus the gateway's longest fence hold, and a turn cannot outlive its lease
(enforced by options validation). The peers go first, ordered by replica id, and the leader takes its own turn last.

A native plugin's workflow blocks are swapped in each replica's own turn, after its instance reloads, when their shapes are
unchanged. During a roll, and after a fallback on some replicas, replicas hold different block code. A block id only the
new version exports exists only on replicas that swapped or restarted.

**The walk keeps no position.** Each call of the stage recomputes from the row, the census and the states the replicas
report, so a new leader, a new turn or a retry starts empty. The walk answers done only after it has asked the fleet for
fresh reports and every active silo of the backend cluster has a live replica that has answered at the new version. After every live replica
runs the target, superseded artifacts in the shared store are pruned once. The stage's id and placement are a cross-build
key ([constraint](constraints.md#the-plugin-roll)).

**Module swap coordination.** The leader commits the target version on the grant and on the installation record of the
source repository, idempotently. It reloads nothing and never rolls back. Replicas publish what they run for every
targetable type on `workload_module_swap_ack` and hand the same publish to their own coordinator, because the bus never
delivers a replica its own publish. A blank version is the leader's re-announce nudge, not an acknowledgement. Reports of
replicas the census has not listed for two intervals are forgotten, and a census fault skips the tick, so an unknown fleet
never makes a peer look gone. When a replica appears, each one re-announces its own state and nudges the fleet to re-announce
theirs.

**Halts, Retry and Give up.** A turn that fails, a turn that does not finish, and a fault at the new version reported from
anywhere in the fleet each halt the walk in the row. A fault is keyed `[replica, incarnation, subject, version]`, the
subject being `instance:{id}` or `registration:{type}`. A halt that gains a key is a new halt, so a Retry never acknowledges
a fault its operator was not shown.

A halt survives a restart, a crash and a leader failover. It ends only by an operator's action:

- **Retry** acknowledges the faults it listed and continues.
- **Give up** ends the update `RollbackFailed` with nothing undone.

Both act only on an update the library reads as open at the plugin roll, and never inside the fence bound of an unreleased
turn. A row left unreleased after a failed turn is read as a halt. The pin is committed, so each replica still loads the new
version at its next boot, and a restart neither clears a halt nor works around it. Deleting the instance under update, or
the repository its module loads from, is refused. The operator side is in [upgrading](../operations/upgrading.md). With one
replica a turn may fence the only replica serving.

**The fleet is the active silos, no autoscaling.** The roll counts the active silos of the backend cluster on every
call and waits until as many replicas are live. When the silos cannot be counted, the walk waits and says so; it never
answers done on a count it could not read. A replica that stops gracefully leaves the census and the silos, so the roll
does not wait for it and the replica loads the pinned version at its next boot. The roll waits only for a replica whose
silo is still active but which the census does not count, such as a fenced one, or a crashed one until Orleans declares
it dead. The Helm chart renders no HorizontalPodAutoscaler. A count an autoscaler moves
makes the walk stall below it and a replica join mid-roll above it. Frontend replicas follow `replicaCount`
unless `frontend.replicaCount` is set.

## Upgrades

A release with a migration needs every replica stopped: stop all, then start the new image. The
[start check](#the-start-check) holds this, because a build that has to migrate does not start beside a running backend. A
release without a migration may replace the replicas one at a time, and two builds then serve side by side over one database
([constraint](constraints.md#a-schema-change-needs-every-replica-stopped)). What two builds say to each other stays additive,
or the release ships an empty migration, which turns the upgrade into a stop
([constraint](constraints.md#a-message-between-replicas-stays-additive)).

An older build does not start on a database a newer one has migrated. Going back over a migration is a restore of the backup
taken before the upgrade ([upgrading](../operations/upgrading.md)).

The build string is the full informational version, so two builds with different metadata are two builds. The version box of
the status page counts the builds of the active replicas.

## Advisory locks

The start (the check, the migrations, the seeds and the cluster store) takes a Postgres session advisory lock
on its own unpooled connection, held for that step only ([constraint](constraints.md#advisory-locks)). Closing the connection
frees the lock, while a pooled connector would return to the pool still holding it. The advisory key of a lock name is derived
with a stable scheme shared by every build, so builds exclude each other.

A process waits for the lock as long as another one holds it, logs that every 30 s, and never runs the step without it. The
connection of the lock asks PostgreSQL for short TCP keepalives (15 s idle, then 3 probes 5 s apart), so the server drops the
session of a node that died with the lock after about 30 s. Behind a proxy that answers keepalives itself, a person ends the
dead session in PostgreSQL. The lock needs a database session that belongs to its client, so a pooler in front of PostgreSQL
runs in session mode.

Transaction-scoped advisory keys serialise short critical sections across replicas: creating the first data-protection key,
helper dependency-graph writes, workflow creation across the demo seeder and configuration import, and every writer of the
workload-gateway URLs. Advisory locks go through the shared package ([constraint](constraints.md#advisory-locks)).

## Related

- [Running multiple replicas](../operations/running-multiple-replicas.md): scaling out, status and restart, skips.
- [Upgrading](../operations/upgrading.md): the full stop, plugin-roll halts.
- [Workloads](workloads.md): sidecar sessions, the gateway and workload commands.
- [Data](data.md): the database, migrations and boot.
- [Plugins](plugins.md): install, activation and the type registry.
- [Clients](clients.md): reconnect behaviour of the web application and the companion.
