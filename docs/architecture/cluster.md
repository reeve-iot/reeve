# Multi-replica cluster

Reeve runs active-active. Every backend replica serves requests and answers for every installed type; a plugin
instance runs in its pool, which every replica reaches. One PostgreSQL database decides ownership,
liveness and held slots. One Redis carries hints and short-lived coordination that is safe to lose. Every replica is
also a silo of the Orleans [backend cluster](#the-backend-cluster), where Reeve's own grains run. A single replica is a
fleet of one and runs the same code paths.

The shared rules are in [constraints](constraints.md#concurrency-and-multi-replica-operation). Operator procedures
(scaling out, removing a replica, skips, floors) are in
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
               status sections, command rows, boot state, roll turns,
               backend cluster membership and reminders (schema cluster)
   Redis:      member-ask transport, workflow signals, window claims,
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
| Status registry (`reeve_cluster.member_status`) | PostgreSQL | Each replica's status report |
| Claims | Redis | At-most-once windows |
| Member ask and keyed ask | Redis | Requests between replicas |

The `reeve_cluster` schema belongs to the library. Reeve reads it for diagnosis and through the library's API, and writes
it only through the library. The one direct read is the start-up window check ([rolling upgrades](#rolling-upgrades)).

The app always runs as a cluster, with one replica or many. Owned work, held mutexes, fire de-duplication, the
host-build check, requests between replicas, configuration writes, the Matter bridge's live-state relay, the plugin
roll's census and observation replication (on by default) run at every replica count. Only observation replication has an off switch,
and no setting declares a replica count: the replicas that count are the active silos of the backend cluster.

### PostgreSQL decides, Redis hints

Every ownership and liveness decision goes through PostgreSQL. A partition then collapses to one question: can this
replica reach the database? Releasing ownership decentrally is safe. Claiming it decentrally is not, because divergent
membership views produce two owners or none.

Redis is mandatory on every deployment ([constraint](constraints.md#redis-is-mandatory-on-every-deployment)) but holds
nothing whose loss breaks correctness. Each Redis use states what happens when Redis does not answer. See
[the arbitration rule](constraints.md#postgres-arbitrates-ownership-windows-are-redis-claims).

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
Before the silo is active, and in safe mode, the list holds only this replica, without an address.

The cluster store holds the membership table (Orleans' ADO.NET clustering), the reminder table (Orleans' ADO.NET
reminder service) and the state of grains (Orleans' ADO.NET grain storage, registered as the default provider). A grain
that wants its state kept takes an `IPersistentState<T>`. Domain data belongs in ordinary tables, the durable state of a
run lives in the workflow library's tables, and no secret goes into grain state.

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
service that starts, or a request that arrives, always finds a silo. The start-up watchdog counts this time. In safe mode
the replica starts no silo for the whole life of the process.

A silo lives exactly as long as its process. When it cannot start, the start of the host fails and the process exits. When
the cluster declares a running silo dead, Orleans' own fatal-error handler ends the process. In both cases the container
runtime starts the replica again; nothing restarts a silo inside a living process.

The silo stops in the `StoppedAsync` step, after every other hosted service has stopped, so a service can still call grains
while it stops. The stop is bounded at 30 s (`BackendSilo.StopBudget`), and that time is part of what the one
`Hosting:ShutdownTimeoutSeconds` budget (235 s with the chart, 240 s with Compose) spends. A host that fails to start after
its silo joined takes the silo out of the cluster when it is disposed.

Each silo writes its alive time every 5 s and reads the membership table every 5 s. The probes between silos keep Orleans'
defaults. A silo joins only when every active silo of the table answers it. A replica that crashed and returns at a new
address therefore first has to evict its old silo: it starts to probe it after about 15 s and declares it dead after three
missed probes, so it is active after about 30 s. One that returns at the same address replaces its old row at once. A
membership table that cannot be written for a while costs no silo its membership, because silos that answer each other's
probes do not declare each other dead.

### The gate

`IBackendCluster` is the one way code in the main host reaches the silo. `Grains` returns the silo's `IGrainFactory` once
the silo is active. Before that, and in safe mode, the accessor throws `WorkflowHostStartingException`, which the API
answers as `503` with `errorCode` `workflow_host_starting` and `Retry-After: 1`. The main container registers neither
`IGrainFactory` nor `IClusterClient`: the pool clients are separate hosts too, and the gate leaves no ambiguity about which
cluster a caller reaches.

No health check reads the silo: a replica that answers HTTP outside safe mode has an active silo, because the silo starts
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
grain that is lost with its silo loses nothing of a run or a budget, and the next activation reads the state again. What a
grain keeps besides, such as the fire keys and the remembered refusals of [the workflow grain](#the-workflow-grain), is lost with it.

A change of a grain interface or of the Orleans package changes what two builds can say to each other, so it is a full stop
([overlap rule](constraints.md#a-change-is-measured-against-every-build-in-the-window)). Every grain interface, method and
serializable type carries an `[Alias]`.

### The workflow grain

`WorkflowGrain`, one per workflow, decides when the workflow library's kernel is asked about that workflow's budget. Only
[the front door](#the-front-door) starts a run through it.

- `Open` is the call before a run is admitted. It arms the backstop, then refuses a fire whose de-duplication key is
  held. `Admit` reconciles and answers what became of the run: started, queued, waiting for a restart, refused, cancelled
  before it got a place, or missing. `PlaceReleased`, `Reconcile` and `Cancel` are the other calls, and `Placed` waits
  until a queued or restart-pending run has a place or never gets one ([waiting callers](#a-caller-that-waits-for-the-outcome)).
- A reconcile asks the kernel to decide, records the decisions, and tells the run grains to cancel or to run. The grain
  never awaits a run grain. Every reconcile tells every running run to run again, so a lost message is sent again.
- The backstop is a reminder of one minute, armed before the first reconcile of an activation. A tick reconciles, and
  disarms the reminder when no run needs it and no `Open` came since the tick before. It covers a front door that died
  between admission and `Admit`, unless the grain's silo is lost as well between `Open` and the stored row. A new
  activation does not know of that `Open`, so a tick that comes before the row disarms the reminder, and the run is
  decided at the next start of the workflow or the next start of a silo.
- Fire de-duplication keys and refusals (kept five minutes, so that a second `Admit` answers the same) live in memory.
  A new activation has neither: a fire repeated across a deactivation or the loss of the silo is admitted again.
- After the kernel's commit, started, refused, queued and restart-pending runs are counted in the supersession metric. A refusal
  also goes to the log and to the audit sink, and so does a start that stood aside for a newer one, which is remembered
  like a refusal. A run that started after waiting in the queue or for a restart goes to the audit sink.
- A reconcile that fails after the commit loses these records, never the run itself, because running runs are told to
  run at every reconcile. A remembered refusal is lost with them, so a repeated `Admit` answers that the run is missing. A failing sink,
  meter or read is logged and does not change the decision.
- The cancel endpoints reach `Cancel` for a run that has a row in the run store. A run that waits for a place ends at
  once; for a running or parked one the grain forwards the cancel to the run grain, and the endpoint answers success
  when it was forwarded, not when the run has ended. A run without such a row is a run of the workflow library's engine
  and is cancelled there. The admin list and detail, the list of a workflow's active runs, the uninstall check of a plugin's blocks and the check
  before a helper's type change read both stores.
- `WorkflowBootSweep` reconciles every workflow that has an unfinished run, one after another, once the silo is active.
  It never delays or fails the start.

### The front door

`WorkflowStarts` is the entry that starts a run through the workflow grain. No start site calls it yet: every run of the
installation is started by the workflow library's engine.

It takes a start in this order, and each step runs only after the one before it passed:

1. `Open` on the workflow grain claims the fire's de-duplication key, in every workflow mode. A key that names only a
   payload is claimed for the replica that sends it, so that replica may repeat it.
2. The call depth is checked.
3. The root's current version and the current version of every workflow it may call are read, once each.
4. The host's start admission is asked about the root.
5. The scripting permission of the owner of each of those versions is asked.
6. Each version is compiled from the text the store holds, so that a resume compiles the same program.
7. The arguments are admitted, then the node validator judges each version.
8. The program is linked, which asks the host's start admission about each called workflow.
9. The run is stored as an admitted row, and `Admit` on the workflow grain answers what became of it.

A called workflow that is switched off, whose owner may not use a privileged block it holds, or that has import
references this installation could not resolve, refuses the whole start, not only the node that calls it.

| What happened | The caller gets | History row |
|---|---|---|
| The fire is held | Not started, `dropped` with reason `fire_dedup` | No |
| This replica is in safe mode, or its silo is not up | `WorkflowHostStartingException`; nothing was claimed | No |
| Too deep | `WorkflowCallDepthExceededException` | No |
| No such workflow, no published version or unresolved import references | The library's not-found or validation exception | No |
| The host refuses the root or a called workflow | `WorkflowStartRefusedException` with the host's code | No |
| The host's admission or a validator cannot answer | `WorkflowStartRefusedException`, `start-admission-faulted` | No |
| A scripting permission is missing | `WorkflowScriptingPermissionException` | No |
| A version does not compile, or the compile cannot be answered | The library's exception for it | Yes |
| Arguments, a node or the link are refused | `WorkflowStartFindingsException` with the findings | Yes |
| The run would end while it starts: no blocks, or a container refused at its entry | `WorkflowStartRefusedException`, `machine_run_ends_at_start` | No |
| Admitted | Started, queued, restart pending or cancelled, with the run's id | When the run gets a place |
| Skipped or dropped by the budget | Not started, with the outcome and reason | No |
| Over the budget with overflow `Error` | `WorkflowConcurrencyException` | No |

A history row of a refusal has ended, carries the reason and one entry for each diagnostic or finding, and belongs to no
run. A run that would end while it starts and was asked for by a trigger writes the audit entry
`automation.run.refused_at_start`, because no caller is there to read the error: give the workflow a block, or fix the
container that refuses its entry.

`WorkflowStartUnansweredException` carries the workflow's and the run's id, and its `Kind` tells its two meanings
apart. Over HTTP both carry the ids as `workflowId` and `executionId`.

- `Undecided` (504, `workflow_start_undecided`): `Admit` failed. The run is stored and the workflow grain's `backstop`
  decides it ([except when the grain's silo was lost too](#the-workflow-grain)), so do not start the workflow again. Look
  the run up in the history of the workflow. A queued run appears there once it gets a place; one that never does was
  refused by the budget or cancelled while it waited.
- `RunGone` (409, `workflow_run_gone`): the grain no longer holds the run. It was refused or removed and did not start,
  and it may be started again.

`machine_run_ends_at_start` answers 400. Two other faults reach the caller as they are. When `Open` fails with an Orleans
error, the fire may be claimed already, so a repeat inside the window may answer `fire_dedup`. When the database fails
while the run is stored, it is unknown whether the run was stored. The `backstop` decides a stored run within about a
minute (with the same exception), and it appears in the history once it gets a place, so wait for that before starting
the workflow again.

### A caller that waits for the outcome

`WorkflowCalls` starts a run through the front door and follows it to its end, for a script that starts a workflow and
for the execute endpoint. No start site uses it yet. A grain says only that a run got its place (`Placed`) or settled
(`Settled`); the caller then reads how it ended from the run's row.

- A queued or restart-pending run is waited for until it has a place. One that is refused or stands aside for a newer one
  answers not started, and one that is cancelled answers cancelled.
- A run that sleeps is waited through. A run that parks until something happens, on a trigger or on a recheck, answers
  parked, and goes on without the caller.
- A silo that begins to stop fails the waiting calls of a run that is not running a step (asleep, held or waiting to try
  again) and of a queued or restart-pending run. A step that is running keeps the grace of a stop, and a run that ends
  within it answers its outcome. A step that is cut off fails the call as well.
- A reconcile or a cancel of the workflow grain that fails also fails the calls that wait for a place: every one for a
  reconcile, the cancelled run's for a cancel.
- When a waiting call fails, the row is read once. A finished run answers its outcome. Otherwise the caller gets
  `child_outcome_lost` (504 over HTTP): the run may still be going, so look it up in the history of the workflow, where a
  queued run appears once it gets a place, and do not assume it did nothing. Nothing asks again after a failed call; a
  run that moves to another silo without a silo stop, or loses its row to another writer, makes the caller ask again.
- After `child_outcome_lost` or `workflow_start_undecided`, a retry policy of the script block does not repeat the block,
  but a retry policy of the workflow repeats the run and so starts the workflow again: leave that one off where the
  workflow must not run twice.
- One waiting call lasts at most 24 hours. A run that neither ends nor parks in that time is answered as lost.

A caller of the execute endpoint that goes away cancels its run. A script that goes away does not cancel the run it
started, and neither does a cancel of the script's own run. A workflow called by a `SubWorkflow` block runs inside its
caller's run, so a cancel reaches it.

### The workflow run grain

`WorkflowRunGrain`, keyed by the execution id, drives one machine run with the workflow library's driver kernel. Only
[the front door](#the-front-door) creates a machine run, and no start site calls it yet, so none is driven.

**Threads.** The calls the grain takes (`Run`, `Cancel`, `Deliver`, `HandBack`, a reminder) interleave with a running step:
they only tell the kernel, which applies them between two instructions. `Settled` interleaves too and only waits until the
run ends or parks ([waiting callers](#a-caller-that-waits-for-the-outcome)). A step runs off the grain's scheduler, so a block
that blocks its thread does not stop the grain from taking a cancel. Each activation has its own kernel; its blocks share
one application scope from one park to the next.

**Schedule.** A running run holds the reminder `backstop`, due every retry interval (one minute), which brings it back when
its silo is lost. A run parked on a sleep or a recheck keeps `backstop` and wakes by a timer of the activation. A run
parked on a trigger holds no `backstop` while nothing is queued for it, and its timeout, if it has one, is the reminder
`wake`. It does not keep its activation alive, and a delivery that finds none activates one. A `WaitForDuration` ends no
earlier than its duration on the workflow clock, and possibly later.

**Place.** Only a replica that is eligible ([fencing](#fencing)) starts a leaf, and only a leaf whose block is registered
and, for a pooled block, whose pool serves the plugin type. A replica that was fenced finishes the leaf it is running and
starts no other: the activation migrates to another silo. While every silo is fenced, the run tries again once per retry
interval. A block that stays unavailable for `Workflow:Engine:RefusedReplayGiveUpAfterSeconds` ends the run
`machine_block_not_registered`.

**Stop.** A silo that stops gives a running leaf 20 s and then cancels it. The activation sends what was queued for it,
deliveries and a cancel, to the next activation (the hand-back), which starts on another silo. A run whose silo is lost
instead is brought back by `backstop`, and a leaf that was running runs again only if its block is idempotent; what was
queued on that silo is lost with it. The hand-back needs another active silo and an activation that succeeds there. It
waits in [the run's lane](#waking-a-parked-run), so one whose activation fails is repeated. On an installation with one
replica, or when the replica stops before the next activation took it, a cancel or a delivery still queued at the stop is
lost with a warning, although its caller was told that it was taken: cancel the run again. An activation that loses its
run to another writer hands back the same way; a delivery that was lost twice this way is dropped with a warning.

**Sweep.** A silo that starts calls `Run` for every running and parked run, so that a run whose reminder is gone, such as
after the cluster store was emptied, is driven too. The backend silo runs this sweep and `WorkflowBootSweep`.

**Program.** A run is linked again each time it is activated, from the versions its image pins, as the store holds them.
It ends `Failed` as `run_image_program_mismatch` when that program differs from the one that wrote the image, when a pinned
version no longer compiles, or when the root version or the version of a called workflow is gone. A program changes with a
linked version, a callee's owner, the shape of a block it uses, the resolved ports of the workflows it calls, the checked
type of a helper an expression reads, the type vocabulary, the expression namespaces, the compiler version and the
lowering. While a plugin update that changes the shape of a block rolls out, the replicas hold different shapes, so a run
that moves between them ends the same way. Nothing recovers such a run: the operator starts the workflow again.

**Scripting.** The owner of the run's workflow, and of each workflow it calls, needs the scripting permission for a
privileged block of that workflow's version; a script block counts as privileged even while it is not registered. The
permission is asked at every activation, once for each version after it compiled, and again before a parked run is woken
by a trigger, by a recheck or when its timeout passes, because an activation can outlive a park. It is not asked again
when a `WaitForDuration`, or a deadline that passes during one, ends in a living activation. A plugin's privileged block
that is not registered when its run is woken counts as unprivileged, and it is not asked about again when it registers
while the run waits for it. A denial ends the whole run `Failed` as `scripting_denied` and is written to the audit log
with the run's id; a called workflow that is denied ends its caller too.

**A block that is not registered.** After a restart a plugin may not have registered its blocks yet. An activation that
meets such a block fails and leaves the run as it is. A running run, and a run parked on a sleep or a recheck, is tried
again once per retry interval by `backstop`. A run parked on a trigger has only the `wake` reminder, which first fires
at the timeout and then once per retry interval, so before that only a delivery or a call tries again, and without a
timeout nothing else does. The run grain keeps nothing of a delivery or a cancel that caused the failed activation: its
caller gets the error. [The run's lane](#waking-a-parked-run) repeats a delivery of the waker, what an activation hands
back and a user's cancel until the run grain took it. A cancel sent because a newer `Restart` start waits is repeated by
the next reconcile. Once the block has been missing for
`Workflow:Engine:RefusedReplayGiveUpAfterSeconds` the next activation ends the run `machine_block_not_registered`. Each
replica counts that time for each version from the first failed activation, and starts again when the set of registered
blocks changes. It counts separately for a block that goes missing after the run was activated, so a run can wait up to
twice the setting.

**Metrics.** An activation counts its run in `reeve_active_workflows` from the first block it runs or the first commit
that leaves the run running, until a commit parks or finishes it or the activation closes. After the commit that finishes
a run, it is counted in `reeve_workflow_executions_total` and `reeve_workflow_execution_duration_seconds`
([instruments](../operations/observability.md#instruments)) at most once: a crash right after that commit loses the
count.

**Live view.** After each commit the activation publishes the commit's block starts and ends to `WorkflowExecutionHub`,
in the order they happened, and the run does not wait for it. A start carries no inputs; they come with the end of the
block. A block of a called workflow goes to the viewers of that workflow, with the execution id of the root run, and is
not shown to the viewers of the caller, where the call block is running. A block that a cancel, the run's timeout or another early end
of the run interrupts is published as failed, unless the run ends in a later activation than the one that started the
block: then nothing is sent, and the view shows the block as running until it is opened again. A failed publish is
logged and does not touch the run: the history, written in the commit, stays complete.

### The debugger of a machine run

`MachineDebugSessions` debugs a machine run. The debugger controller and hub reach the workflow library's engine through
the same interface, and only that implementation is registered for them, so no start site uses the machine one yet.

`WorkflowDebugSessionGrain`, one per debug session, holds the session, its breakpoints and its last 50 snapshots in
memory. The session id is the execution id of its run. The grain records what happens: audit events, metrics and the
notices to the hub. Its activation is kept for 24 hours after the last call, and a session whose grain is lost with its
silo is gone. The grain reads the run's row when the session is read and the run reported no end.

A debug start goes through [the front door](#the-front-door) like any other. The workflow grain marks the call that runs
such a run, and the run grain attaches the session before the first step, so the run holds at a breakpoint on its first
block. A run that waits for its place leaves the session `Bound` until it gets one. A session that was deleted or ended
before its run attaches cancels the run. The pause itself is in the run grain, and every replica reaches it: step and
resume release it, breakpoints set while the run runs apply to it, and a pause nobody answers within the orphan timeout
(300 s by default) cancels the run. Step, step into and step over are one command.

A debug session follows one activation of its run. A run that is activated again, after its silo stopped or died, goes
on without its debugger, and so does every attempt after the first of a run that is retried. Debugging also ends when the
run moves without a silo stop: its replica was fenced, or another writer took over its row. The workflow grain keeps the
mark of a debug run in memory until the debugger attached, and then forgets it: a queued debug run whose workflow grain
is lost runs without its debugger.

A silo that dies tells no session. A resumed run is no longer marked, so its session on a living silo stays `Running`, or
`Paused` until a command finds that the run is not held; a read of the session ends it once the run's row is finished.
When only the session's silo is lost, a held run stays held until the orphan timeout and is then cancelled, and every
debugger call answers as for a session that does not exist.

### Waking a parked run

`WorkflowRunWaker` wakes the machine runs that are parked on a trigger or a device property. Nothing calls it yet: the
runs of the installation are woken by the workflow library's engine.

It finds the runs in the wait index of the run store (`IMachineRunStore.FindWaitersAsync`). The index keys are the ones
the blocks name, with no prefix: a trigger id, and for a property wait the device id and `{deviceId}/{propertyKey}`. Every
delivery carries the wait sequence of the waiter the index returned, and the kernel drops one whose sequence or key is not
the run's, so a repeated or late delivery does nothing and one fire never passes two waits.

A fire asks its gate and builds its payload only when a run waits for the trigger. The lookup is complete before the
fire is answered, so a run the same fire starts afterwards is not woken by it. A device report makes one lookup over the
keys of the values it holds, and wakes only the runs whose workflow owner may view the device at that moment.

The waker does not wait for a delivery to be taken. `WorkflowRunCalls` keeps one ordered lane for each run, which the run
grain also uses for what it hands back, and the workflow grain for a user's cancel whose first call failed. The first call of an empty lane is sent at once. A call that fails, for example
because the activation meets a block that is not registered yet, is sent again after the retry interval (one minute), and
the calls behind it wait; other runs are not held up. A delivery that finds 256 calls waiting replaces the oldest delivery
that still waits, with a warning, so the newest value of a property is not the one that is lost. The lanes live in memory:
a replica that stops loses the calls that were not confirmed as taken, with a warning that counts them.

### A stopping replica leaves the others' grains alone

The backend silo runs Orleans' distributed grain directory (`AddDistributedGrainDirectory`), not the default local one.
With the local directory, a silo that starts to stop makes every other silo deactivate each activation whose directory
entry it owned, so a replica that stops during a roll would also end the grains of the replicas that stay whose entries
it held, about one in N of them in a fleet of N. The distributed directory hands its ranges over when a silo stops, so
only the activations of the stopping silo end with it. The API is marked experimental in Orleans 10 (`ORLEANSEXP003`,
suppressed on that one call).

Every silo of the backend cluster has to run the same directory: a silo with the local directory and one with the
distributed directory do not agree on where an activation is registered. Every build that has a backend silo runs the
distributed directory, so no two builds in a window differ here, and a change of the directory is a full stop.

## Replica identity

A **replica** is a replica id: `REPLICA_ID` or `Workflow:Engine:ReplicaId`, required on every process
([constraint](constraints.md#every-process-has-one-replica-id-and-a-role-that-can-read-replication)). A **process** is the
replica id plus a process id drawn once at process start, so a restarted pod that reuses its replica id is a different
process.

The plugin roll's census and stage, the module-swap acknowledgement, the occurrence log and a member ask's expected
process all key on the process id. A peer's process id comes from its `reeve` status section. The library's epoch is not
used, because it changes at every join, including an in-process fence and rejoin. A running peer without a fresh `reeve`
section makes the roll's census incomplete, and the roll waits.

### The roster is the library's

Every roster reader goes through the library's members: the status page, replica removal, the plugin roll's census, the
host-build check, observation shares, requests between replicas, the recovery restart, the replica logs and the redescribe
walk. Reeve keeps no membership table or heartbeat of its own. A crashed replica stops counting as running when its lease
runs out (`Cluster:LeaseTtl`).

A replica is **running** while its member row reads `joining` or `active` with a valid lease, or `fenced`. A `draining`
row, an expired lease and an id with no row are not running. The library never deletes a member row, so "has a row" is not
"running". A replica has **left** when its row reads `draining`, its lease is no longer valid and it ended more than 5 minutes
ago on the database clock; only then does the status roster stop expecting a cleanly stopped replica. A replica that
restarts under the same id is the same replica. Under Helm a replaced pod is a new replica, and its old id stops being
expected 5 minutes after its lease ended. A crashed replica (an expired lease on a row that does not read `draining`)
stays expected until its id joins again or `Coordination:MissingReplicaWindow` ends. A fenced replica stays expected
until its id joins again; the window does not end it, and the operator step is in
[running multiple replicas](../operations/running-multiple-replicas.md).

A fenced replica's process lives and is readmitted, so its flows wait rather than being adopted. A replica that exits
while fenced keeps its `fenced` row and reads as running until the same id joins again. Its flows wait, its removal is
refused and it holds alert clears. This case (a pod replaced, or a StatefulSet scaled down, during a fence) is refused,
not handled. The operator deletes the row
([running multiple replicas](../operations/running-multiple-replicas.md)).

Applied-snapshot agreement stops counting a fenced row 5 minutes after its lease ended, read on the database clock. After
`Cluster:LeaseTtl` (30 s by default) a fenced replica's status writes are refused, so its report can only block an
activation, never agree with one. A replica that returns under the same id gets a new epoch and installs the active
version like any replica that joins after an activation.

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
placement pass after it serves. The kinds a replica holds are in its `reeve` status section and on the Cluster tab. The
list is advisory, because a kind can show on two replicas for a moment while it moves.

Singleton work placed this way includes the repository syncs, the trigger host (which arms the leader-owned and feed
triggers only), the OAuth token
refresh, the Matter bridge link, the workflow journal reconcile, the helper time tick, the
workload presence, orphan and observation sweeps and the demo content runs.

### Each single-runner job is a unit kind of its own

Every job that needs a single runner (alert maintenance and delivery, command cleanup, device-model retention, discovery
cleanup, resource-index sync, object-storage migration, the device-history orphan sweep and similar) is its own unit kind,
run only while its replica owns the kind. One kind per job lets the placer spread jobs over the fleet and hand each over on
its own.

A job checks its tenure before each effect outside the cluster. A job that finishes is not rerun in that tenure. One that
throws is rerun after a backoff. A job whose first pass must not wait for its interval runs one at the start of its tenure
(the workflow journal reconcile does).

### A per-key mutex is a held slot with a limit of one

`ClusterMutex` is a held slot with a limit of one: a 30 s time to live renewed every 10 s, and a final `Lost` token. A
drain does not end it. It stays held until its holder releases it. The plugin connection leases, the workflow
run lock, the workloads engine's leadership and the plugin operation locks are mutexes.

No mutex is granted before the replica serves or while it is fenced, at any replica count. A crashed holder's key is free
after 30 s ([constraint](constraints.md#a-per-key-mutex-is-a-held-slot-that-its-holder-checks)).

### Plugin operations hold mutexes; the boot steps keep a session lock

The plugin install, update-start, sync, retention and broadcaster-apply locks are `ClusterMutex` keys. These operations
check the mutex's `Lost` token between steps and stop at the next one, so a draining or fenced replica stops installing
while a peer takes over.

- A sync walk saves once, so an abandoned one leaves nothing and the next trigger redoes it.
- An install that stops before its record commits answers `409 install_in_progress`. After the record commits, it runs
  its tail.
- A sync that fails after losing its lock records no error, because a peer may hold the key.
- Instance create and delete take the update-start mutex for one commit and carry no `Lost` check.

The database initialiser and the demo seed run before the replica serves, when every cluster primitive refuses an acquire.
They take `BootLock`, a PostgreSQL session lock on its own connection ([constraint](constraints.md#advisory-locks)). The
initialiser waits for it as long as another replica holds it and never runs without it.

### Each at-most-once use names its store and its outage policy

| Use | Primitive | When the store does not answer |
|---|---|---|
| Fire de-duplication, trigger cooldowns | Redis claim, `Grant` policy (`WindowClaim`) | Admits: each replica that sees the event runs it, and a cooldown admits |
| Workflow run slots (`Parallel`, `Queued`), camera viewer and event-media slots | PostgreSQL held slot | Admits |
| OIDC refresh lease | PostgreSQL held slot, limit one | Refuses |
| Per-key mutexes | PostgreSQL held slot, limit one | Refuses |

Fire de-duplication and cooldowns are best effort, so they are not worth a database write per event. A slot is held by
a run or a socket on one replica, so it must end at that replica's fence, which only the database's member rows can tell.

The windows are the stated exception to at-most-once. While Redis does not answer,
`reeve_cluster_redis_policy_uses_total` counts each admission, and a Redis failover that loses a key can admit one event
twice. A use that must fail closed is not a Redis claim. Only a serving replica wins a claim or takes a slot.

`WindowClaim` is first-claimant-wins and nothing releases it. `HolderWindowClaim` lets the first claimant hold the key for
the window: later claims by the same process admit and renew, others are refused until a window passes with no holder claim,
and a restarted process is a different holder. The cooldown gate is a cluster-wide minimum interval between fires. It
admits on a non-positive window and on any backend failure, and refuses while the replica is not serving.

A single node behaves the same: it claims each keyed fire in Redis, takes a PostgreSQL slot for each `Parallel` or `Queued`
run, and drops a fire queued while it is not serving. The host's claim is the only de-duplication.

### A tenure is checked before an effect outside the cluster

The OAuth token refresh shows the pattern and its one exception. The `oauth-token-refresh` unit calls `EnsureOwner()`
immediately before each refresh request. From the send on, the request, the read of the answer and the save of the rotated
token run to the end even if the stop begins meanwhile, because the identity provider consumes the old refresh token at the
send. A pause longer than the member lease between the check and the send can still send one stale request.

The client secret an instance's plugin set lives in the instance, in its pool. For a pooled instance the unit's owner reads
the refresh context with `plugin.oauth.refresh-context.read`, a call on the instance's grain, before the `EnsureOwner()`
check, with the call deadline (`PoolDeadlines.Call`), and continues as it does for a context it holds. Anything but an
answer that carries a context ends that pass for that instance with the warning "No OAuth refresh context known", never in
a refresh failure, so the count that flags an instance for re-authorisation does not move: the instance is not running,
the pool is not reachable, the call ended unconfirmed, or the instance holds no context.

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
| Workload command nudge and completion | The caller's database poll of the command row |
| Workload reconcile request | The leader's periodic drift pass |
| Workload settings changed | The settings cache's short time to live and its reload when a replica appears |
| Hub credential revoked | Periodic authoritative credential revalidation |
| Device ingest view changed | The view's absolute time to live |
| Gateway presence events | The shared presence store |
| Session frame nudge (`reauth`) | The next sweep |
| Device-history sweep requested, observation appended | The owner's or reader's own timer |

Channel names (including `workload_module_swap_ack`) are wire names. They are append-only and never renamed outside a
full-stop release ([frozen names](constraints.md#a-frozen-name-is-renamed-only-by-a-full-stop-release)), or a mixed-build
fleet silently drops every hint. A message is the payload as JSON, and the
[overlap rule](constraints.md#a-change-is-measured-against-every-build-in-the-window) keeps its changes additive.

The workflow library sends its restart and debugger signals over its own Redis publish/subscribe, not over this bus.

### Adapter commands use durable rows plus lossy hints

An adapter's session terminates on exactly one replica. A command for a session held by a peer is written as a durable
command row and the owner is nudged on the bus. The owner delivers it on its own socket and the caller waits on the row.

The row moves `Pending`, `Delivered`, then one terminal state. The first terminal write wins, and a late response
completes the row only if it has not already timed out. Payload and response are encrypted at rest. A non-owner never
answers `NoSession`, because the bus is lossy and that would strand a caller whose session landed on a peer. The workloads
side is in [workloads](workloads.md).

### A forwarded button press is a bus message with a holder-side dedup

A Matter button press ingested on a replica that does not hold the bridge link goes to the holder on its own channel,
`matter_bridge_button_press`. The holder keeps the last 10 s of fire keys and admits a press once. A press is at-most-once
on this transport and is dropped after 3 s.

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
in, trigger arms, the Matter exposure gate, the egress allowlist). The dispatch checks refuse a stale instance key
and a moved grant meanwhile; none reads the pool of a type, so an instance keeps serving in the pool it runs in until
its reload, and for as long as the assigned pool refuses the type
([moving a type](plugins.md#moving-a-type)).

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

`ReeveDbContext`, `ObjectStorageGateDbContext` and `WorkflowDbContext` carry the cluster capture, added after their DI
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

`IReplicaRequestRelay` is the port every caller uses for a request to another replica. It runs over the library's member
ask ([constraint](constraints.md#a-request-to-another-replica-goes-through-the-relay-port-sealed)).

| Call | Addresses | Used for |
|---|---|---|
| `SendAsync` | A process | Flow submits, the flow end hook |
| `SendToReplicaAsync` | A replica id, no process check | Replica logs, the recovery restart, the redescribe walk, a plugin's holder call |
| `ListLivePeersAsync` | The running peers | Peer lookups |

A request for a unit kind's holder (the Matter link's verbs and its holder question) goes over the library's keyed ask to
the `matter-bridge-link` unit instead.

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

The web application and the companion retry a busy owner for 285 s, which covers the longest stop and the lease of a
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

A run starts on the replica that is asked to start it: the one that holds the trigger's fire, the one a debug request
reached, or the one that resumes it. Which pools its blocks are in does not move it. The run opens a scope grain of each
pool it needs and calls it from where it runs ([the block](plugins.md#a-block-reaches-its-pool-from-the-replica-that-runs-the-workflow)).

### Redescribe walks the running peers

A manual redescribe asks its local plugin instance first, then each running peer in turn over the member ask. Only the
plugin knows which connection lease serves a device, so the host has no lease key to read a holder for. A peer that
crashed inside its lease still reads as running, and the ask to it waits `DeviceModel:RedescribeCallTimeout` (120 s) plus
2 s before the walk moves on. The job stays durable in the device-model job store. Its lease is at least that timeout and
is renewed while the job runs.

### A recovery restart names its replica, and that replica confirms it

While the roster holds a running replica other than this one, a recovery restart that names no target is refused with 400
and stops nothing. When the roster holds only this replica, or none, an unnamed restart stops this replica, fenced or
joining included. Without session affinity the replica serving a request is whichever pod the balancer picked, so an
implicit target would be a guess.

A named peer is asked over the member ask. It checks that the id is its own, resets its failure count, schedules its stop
and answers before the API returns 202, in any phase.

| Outcome | Status |
|---|---|
| Accepted | 202 |
| Peer is not running | 404 |
| Roster unreadable within 2 s, or the peer does not take the request | 503 |
| Peer does not answer | 504 |
| Peer fails | 502 |

Some outcomes are ambiguous: "no running replica has that id" can look identical to a reply lost just after the target took
the request and restarted. The status endpoint reports a peer's safe mode from that peer's status report, so a stopped
peer's safe mode can show for the report's 45 s time to live.

## Fencing

A replica fences itself when it cannot keep the acknowledgement's promise by its own account: its lease cannot be renewed,
its applier has stalled past `ReconcileTimeout` plus `ApplyStallLimit`, an attempt is stuck, a fatal fault occurred, or the
database has moved to a new timeline. It never fences by comparison with its peers, because lag measured relative to peers
cascades: one pod restarting past a failed entry would make every peer look behind.

A fenced replica:

- refuses requests outside the reachable-when-fenced set with `503 replica_fenced`. That set is sign-in, `me`, health,
  metrics, `version`, `client-config`, system status, replica logs, the recovery endpoints, plugin list, toggle and
  restart, and the cluster status and skips;
- aborts the connections it tracks and stops its unit kinds and mutexes;
- rejoins with a full load.

A single-replica home fenced by a long pause is an outage of the whole interface until it rejoins. A type whose full load
keeps failing keeps the replica out of service. A skip opens the way when no replica has acknowledged the entry. Otherwise
only a release that fixes the reconciler does. Safe mode runs the reconcilers too, so it is no way out.

### Eligibility after a fence

Actors that act for the fleet but hold no tenure (background plugin dispatch, peer calls, discovery providers, flow steps,
device-model job claims, trigger fires) read the singleton `ReplicaEligibility`. The fence sink turns it off at fence step
4 and `ReplicaReadmissionHostedService` turns it on again
([constraint](constraints.md#exclusive-work-stops-while-the-replica-is-fenced)). Readmission reads the local phase, never
the readiness status, and requires that no fence was counted since the `Serving` read.

## Safe mode

Safe mode starts the host without plugins so an operator can recover from a plugin that breaks boot. It is engaged by the
`--safe-mode` flag, or automatically after `Bootstrap:AutoEngageThreshold` consecutive failed boots of this replica.

- **Immutable for the process.** It is set once in `Program.Main`. There is no runtime toggle, because anyone reaching an
  admin endpoint could then disable OIDC mid-flight. A restart is the only way out.
- **Per-replica boot streak.** Each replica keeps its own streak in `bootstrap.replica_boot_state`, keyed by replica id and
  written before the host exists, so a healthy replica cannot mask a crash-looping sibling. A hosted service registered
  last resets the streak once every hosted service has started. Only a failure the database records counts
  ([constraint](constraints.md#only-a-boot-failure-the-database-records-counts)).
- **Refusals are not failures.** A start-up window refusal is recorded as a reason (prefix `[window] `) and a time, never
  as a count, so the orchestrator's restarts never engage safe mode.
- **The fleet row is observational.** The singleton `bootstrap.boot_state` row is for operator and recovery-UI visibility
  and never drives the automatic decision.
- **It cannot cure the database.** Safe mode only withholds plugins. It does not help with an unmigrated or missing
  database, a failing configuration load or a build outside the window.

### A safe-mode replica leaves rotation and is fenced on the host side

While a replica runs in safe mode, `/health/ready` answers 503 (the `safe-mode` check) and `/health/live` stays 200. A
middleware answers every request whose endpoint is not marked `AllowWhenFenced` with 503 `replica_not_serving` and
`Retry-After: 1`. What stays open is what a fenced member serves, which
includes the Cluster tab. OIDC answers 503 and advertises no providers, so the login screen shows the local form recovery
needs. With `DisableLocalLogin` set, only accounts holding the Administrator role may sign in locally there
([authentication](security/authentication.md)).

A safe-mode replica starts no silo of the backend cluster ([the backend cluster](#start-and-stop)).

The replica stays `Serving` in the cluster library. It answers member asks (the restart relay), reports its status,
applies the log and runs the database-only unit kinds. The placer gives it no kind that skips in safe mode or needs a
running plugin, and it does not take the `workloads-engine` mutex. A replica that boots in safe mode resets its failure
count at `ApplicationStarted`, so the restart a startup probe causes does not count as a failed boot.

On a single replica under Kubernetes the Service then has no endpoint. The exits are in
[troubleshooting](../operations/troubleshooting.md).

## Replica status and alerting

Each replica's status report is its `reeve` section of the library's status registry. It is written to PostgreSQL every
`Cluster:StatusReportInterval` (refused above 22.5 s) and includes the unit kinds the replica holds, its process id and the pool clients that are faulted. A
replica the status page expects is Silent while its section is absent, unreadable or older than 45 s. A replica fenced for
longer than `LeaseTtl` reads Silent, and so does one that exited while fenced, until the same id joins again.

A replica that serves the camera plane's ingest also writes a `media-plane` section holding its `IngestAddress`. A
replica reads it to leave a camera path on the running replica that registered it
([replicas share one path](camera-webrtc-signalling.md#replicas-share-one-path-per-camera)).

`GET /api/admin/cluster/status` answers the library's whole read to `home.manage` only, on a fenced replica too. Using
PostgreSQL rather than Redis keeps the status page and alerts working while Redis is down.

The alert reconciler runs every 30 s in the [health pass](../reference/alerts.md#the-health-pass), on one replica. It raises on known-present conditions and
clears only on positive evidence of absence. An unknown condition or an unreported replica clears nothing, and an expected
replica without a fresh report holds every clear until it reports or leaves the window. A refused replica is silent, so its
refusal is read from its own boot-state row. The alert row keeps the original raise time. A stored recovery override is
announced and dropped once, by the health pass.

## Start-up and shutdown

**Start-up order.**

1. Before it reads boot state, the backend retries an unreachable Postgres for `Database:StartupWaitSeconds` (90 s).
2. Each boot step takes a Postgres session advisory lock for that step only ([below](#advisory-locks)).
3. The start-up window check runs before any migration.
4. The host joins the cluster library and loads the configuration, and then the backend cluster's silo becomes active
   ([the backend cluster](#start-and-stop)).
5. The other hosted services start one at a time, the web server among them.

**Two bounds.**

- The start-up watchdog (`Bootstrap:MaxStartupSeconds`) gives the backend's own start a running-time budget. It expires
  once and ends the process with code 75 as a counted boot failure. Its clock stops while the Redis start-up wait and the
  cluster library's join run, so waiting for a dependency is not a failed boot
  ([constraint](constraints.md#waiting-for-a-dependency-is-not-a-failed-boot)).
- `Hosting:StartupTimeoutSeconds` (300 s, range 30 to 3600) is the host's own start timeout. It bounds the cluster
  library's join and first full load, which retry without limit before the server listens, and every hosted service after
  them. Past it the process exits 75 and the orchestrator restarts it. It matches the chart's startup probe. A start that
  legitimately needs longer is a crash loop until the operator raises the setting and the probe.

Migrations run before the host starts and are outside both bounds.

**Database outages at boot.** A failure the database cannot take, because it is unreachable or not migrated yet, is logged
as not counted and the process exits 75. A Postgres outage longer than the wait is therefore a restart loop that never
reaches safe mode, and a failure before the boot-state table exists on a first install is not counted either.

**Shutdown order.** Hosted services stop in reverse registration order. The member-ask dispatcher stops first and keeps a
quarter of the shutdown timeout to finish the requests it took. Then the library's drain starts. It waits out the requests
running at its start (up to `ProxyReadTimeout`) and ends by writing `draining`, so requests a replica took finish before
peers can adopt its work. The backend cluster's silo stops last, after every hosted service, within 30 s
(`BackendSilo.StopBudget`).

The chart sizes `Hosting:ShutdownTimeoutSeconds` (235 s, after a 5 s preStop sleep) and the termination grace period
(250 s) for the three in turn: 5/16 of the timeout for the member-request drain, the library's `StopBudget` +
`ProxyReadTimeout` + 2 × `RenewTimeout` (131 s), and the silo's 30 s. Compose sets 240 s and 250 s. A values file that sets
the shutdown below that does not render. A request that stays open without a bound ends on host stop
([constraint](constraints.md#a-request-that-stays-open-ends-when-the-host-stops)).

## Timings

The cluster timings are the same on every replica and sized for a Raspberry Pi 4 on an SD card, whose multi-second I/O
stalls must not fence it. The library has no per-replica option, so a mixed fleet takes the slowest node's numbers.
Changing them is a full-stop release
([overlap rule](constraints.md#a-change-is-measured-against-every-build-in-the-window)).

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
| `Hosting:ShutdownTimeoutSeconds`, grace period | 235 s, 250 s (chart); 240 s, 250 s (Compose) | Both drains and the silo's stop (30 s): 235 s in all with the chart's value, 236 s with Compose's |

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
- Alert pushes carry only the id and go to the view-permission group (or to the users who may see the subject). Fleet
  safe-mode state goes only to `home.manage` holders.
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

A plugin update reloads one replica at a time, so a reconnecting adapter refused by the reloading replica connects to
another one.

**Turns are leases on the database clock.** The roll's leader sends one replica at a time its turn. The replica claims the
turn itself in one row per plugin type, `integration.plugin_roll_turns`, written by single autocommitted statements that use
`now()`, so every age, expiry and fence bound is on the database clock. The holder renews the lease while the turn runs, up
to a turn budget, checks the claim immediately before raising each registration fence
([constraint](constraints.md#the-plugin-roll)) and releases the row with the turn's outcome.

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
subject being `instance:{id}`, `registration:{type}` or `safe-mode`. A halt that gains a key is a new halt, so a Retry never
acknowledges a fault its operator was not shown.

A halt survives a restart, a crash and a leader failover. It ends only by an operator's action:

- **Retry** acknowledges the faults it listed and continues.
- **Give up** ends the update `RollbackFailed` with nothing undone.

Both act only on an update the library reads as open at the plugin roll, and never inside the fence bound of an unreleased
turn. A row left unreleased after a failed turn is read as a halt. The pin is committed, so each replica still loads the new
version at its next boot, and a restart neither clears a halt nor works around it. Auto safe mode counts as a fault at the
new version. Manual safe mode stays outside the walk. Deleting the instance under update, or the repository its module
loads from, is refused. The operator side is in [upgrading](../operations/upgrading.md).

**Safety gates.** A plugin update does not start while live replicas run different host builds. The gate reports versions
and replica counts. With one replica a turn may fence the only replica serving.

**The fleet is the active silos, no autoscaling.** The roll counts the active silos of the backend cluster on every
call and waits until as many replicas are live. When the silos cannot be counted, the walk waits and says so; it never
answers done on a count it could not read. A replica that stops gracefully leaves the census and the silos, so the roll
does not wait for it and the replica loads the pinned version at its next boot. The roll waits only for a replica whose
silo is still active but which the census does not count, such as a fenced one, or a crashed one until Orleans declares
it dead. The Helm chart renders no HorizontalPodAutoscaler. A count an autoscaler moves
makes the walk stall below it and a replica join mid-roll above it. Frontend replicas follow `replicaCount`
unless `frontend.replicaCount` is set.

## Rolling upgrades

A release inside the running build's window is installed by a rolling update, replica by replica. A full-stop release and a
jump from below the window are installed by a [full stop](../operations/upgrading.md#the-full-stop)
([constraint](constraints.md#a-release-rolls-inside-its-window-and-a-full-stop-is-kept-for-the-rest)).

**The window.** Every build carries `ReeveRollFrom`, the oldest host version it may serve beside. Its window is every build
at or above it by SemVer precedence. A build that sets none has the exact window (an identical informational version).
Every change is measured against the whole window
([overlap rule](constraints.md#a-change-is-measured-against-every-build-in-the-window)), and a window spans at most two
adjacent releases of the cluster library ([constraint](constraints.md#releases-and-libraries)).

**Build identity.** The build string is the full informational version, so two builds with different metadata are two
builds. `IHostBuildConsensus` compares this replica's build string with the `Version` of every member that holds a valid
lease and reads `joining` or `active`, at every replica count. A read fault, or this replica missing from the read, is a
split. The install gate, the auto-update wait, the workload update, the roll stage and the status version box hold their
work while the fleet runs more than one build. `ReeveRollFrom` is read from the `Reeve.Api` assembly and only the host
checks it.

**The start-up window check.** Before it migrates anything, a replica reads `reeve_cluster.member` itself, counts every
unexpired lease on the database clock in any state except its own replica id, and compares the versions with its window.
It then migrates the cluster library, raises the library's version floor to `ReeveRollFrom` and migrates the host's chain.
The migration job and a replica that migrates nothing run the same steps.

A refusal exits with code 76 and writes its reason into the replica's boot-state row. It is not a boot failure. Two builds
that both pass before either has joined, and an old replica that rejoins after its lease expired, are not caught by the
exact window. The `ReeveRollFrom` floor closes both. Rolling back after a gate has raised the floor is a full stop.

## Advisory locks

A boot step (the database initializer, the demo seed) takes a Postgres session advisory lock on its own unpooled
connection, held for that step only ([constraint](constraints.md#advisory-locks)). Closing the connection frees the lock,
while a pooled connector would return to the pool still holding it. The advisory key of a lock name is derived with a
stable scheme shared by every build in the window, so builds exclude each other during a rolling upgrade. The initializer
tries every 2 s without a limit, logs at most every 30 s that it waits, and never runs without the lock. The connection of
the lock sets short TCP keepalives on the server side, so PostgreSQL ends the session of a node that died, and frees its lock,
after about 30 s. The lock needs a database session that belongs to its client, so a pooler in front of PostgreSQL runs in
session mode.

Transaction-scoped advisory keys serialise short critical sections across replicas: creating the first data-protection key,
helper dependency-graph writes, workflow creation across the demo seeder and configuration import, and every writer of the
workload-gateway URLs. Advisory locks go through the shared package ([constraint](constraints.md#advisory-locks)).

## Related

- [Running multiple replicas](../operations/running-multiple-replicas.md): scaling out, removing a replica, skips, floors.
- [Upgrading](../operations/upgrading.md): rolling and full-stop upgrades, plugin-roll halts.
- [Workloads](workloads.md): sidecar sessions, the gateway and workload commands.
- [Data](data.md): the database, migrations and boot.
- [Plugins](plugins.md): install, activation and the type registry.
- [Clients](clients.md): reconnect behaviour of the web application and the companion.
