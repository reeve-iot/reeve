# Multi-replica cluster

Reeve runs active-active. Every backend replica serves requests and answers for every installed type; a plugin
instance runs in its pool, which every replica reaches. One PostgreSQL database holds everything that
has to be true across replicas. It is the only service the backend needs. Every replica is
a silo of the Orleans [backend cluster](#the-backend-cluster), where Reeve's own grains run. A single replica is a
fleet of one and runs the same code paths.

The shared rules are in [constraints](constraints.md#concurrency-and-multi-replica-operation). Operator procedures
(scaling out) are in
[running multiple replicas](../operations/running-multiple-replicas.md).

```text
            clients (web app, companion)
                      |
          balancer / ingress (no affinity)
          /           |            \
    replica r1    replica r2    replica r3     each: every plugin, every hub, the configuration
          \           |            /           in memory, a silo of the backend cluster (silo port, mTLS),
                                               which carries the hint bus
   PostgreSQL: configuration, backend cluster membership and reminders (schema cluster)
```

## One cluster at every replica count

The app always runs as a cluster, with one replica or many. Requests between replicas, configuration writes and the
Matter bridge's state messages run at every replica count. No setting switches any of them off or declares a replica
count: the replicas that count are the active silos of the backend cluster.

### PostgreSQL decides

What must be true once is decided by a write in PostgreSQL, never by what replicas think of each other. A partition then
collapses to one question: can this replica reach the database? A silo that cannot reach the membership table while
another one does is [declared dead by it](#a-silo-cut-off-from-the-database), and a grain's effect that must not happen
twice is claimed in the database first.

See [the arbitration rule](constraints.md#postgres-arbitrates-ownership).

### State across requests has no in-memory twin

The second-factor, passkey, step-up and OIDC hand-off stores live in PostgreSQL at every replica count. There is no
in-memory implementation in production and no backend switch. Nothing pins a follow-up request to the replica that served
the first one, so a per-replica store would break the flow. While the database is down these flows fail closed. A new
store for cross-request state is written against PostgreSQL, or is a grain
([no correctness-critical state in one replica's memory](constraints.md#no-correctness-critical-state-in-one-replicas-memory)).

## The backend cluster

Every backend replica, a single one included, is a silo of one Orleans cluster, the backend cluster. It is
where Reeve's own grains run, and it carries the hint bus. Its membership, reminders and grain state are in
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

`AutomationClockGrain` has one activation in the backend cluster. It starts the schedule and sun triggers, requests the
helpers that read the time and asks the [runs waiting on a helper](#runs-waiting-on-a-helper) to check once its replica
has started and when the set of replicas changes, so none of this belongs to one replica for good. Orleans activates it
on another replica when its silo stops or dies. Two activations can exist while a silo is dying, so correctness does not
rest on there being one: the conditional write of a schedule's mark in PostgreSQL decides which of them starts a run
([automation](automation.md#one-clock-grain-serves-every-schedule)). Every other trigger is evaluated on the replica
that receives the event and needs no owner.

### Address, port and certificates

| Setting | Default | Meaning |
|---|---|---|
| `BackendCluster:SiloPort` | `11111` | The TCP port of the silo, 1 to 65535. The silo listens on all addresses (on all IPv6 addresses when it advertises an IPv6 one) |
| `BackendCluster:AdvertisedAddress` | unset | The address the other replicas dial, an IP written in full (`10.4.0.7`), never a host name |

Without `AdvertisedAddress` the silo advertises the lowest IPv4 address of the host that is neither loopback nor
link-local, so a container in two networks keeps its address over a restart. A host with none does not start: the process exits with a message that names the setting. A host name, an abbreviated address and a wildcard address are refused at start-up. The Helm chart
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

`BackendSiloHost` starts the silo in the `StartingAsync` step of the host, after the
configuration was loaded and before the web server and every other hosted service start. It waits until the silo is active, so a
service that starts, or a request that arrives, always finds a silo. `Hosting:StartupTimeoutSeconds` bounds this time
together with the rest of the host's start.

A silo lives exactly as long as its process. When it cannot start, the start of the host fails and the process exits. When
the cluster declares a running silo dead, Orleans' own fatal-error handler ends the process. In both cases the container
runtime starts the replica again; nothing restarts a silo inside a living process.

In the `StoppingAsync` step, before any hosted service stops, `BackendSiloHost` waits for the blocks that run on the
replica ([stop](#the-workflow-run-grain)). The pool clients, the plugin host and the egress proxy a block uses are still
there, and a host that was told to stop already starts no further block. The silo stops in the `StoppedAsync` step,
after every other hosted service has stopped, so a service can still call grains while it stops. The stop is bounded at
30 s (`BackendSilo.StopBudget`), and ends with the one `Hosting:ShutdownTimeoutSeconds` budget (45 s), of which it is a
part. A host that fails to start after its silo joined takes the silo out of the cluster when it is disposed.

Work that has to follow the last grain call implements `IAfterSiloStop` in the main container. `BackendSiloHost` calls it
once the silo has stopped, inside the same 30 s. A call that fails or runs out of time is logged and does not fail the
stop. The writers of [the device grain](#the-device-grain), [the helper grain](#the-helper-grain),
[device history](data.md#telemetry-ingest) and [the command log](data.md#the-command-log) store there what is still left.

Each silo of the backend writes its alive time every 5 s and reads the membership table every 5 s; the silos of a
[pool](plugins.md) do so every 15 s. The probes between silos keep Orleans' times, but two of Orleans' safeguards are
off, in the backend's silos and in [those of a pool](plugins.md) alike (`SiloMembership`), so that a silo that falls
silent, by a power loss or a cut network, is declared dead after about 10 s:

- `EnableConnectionLivenessCheck` holds back the vote against a silo from which a message arrived in the last minute.
- `EnableIndirectProbes` asks another silo to make the last probe. The silos of a pool wait for a cancelled call to be
  acknowledged (`WaitForCancellationAcknowledgement`, which the calls into a pool rely on), so the silo asked waits for
  the silent one and answers too late. Such a probe counts as unknown and brings no vote.

A process that ends resets its connections, so its peers notice at once. A silo joins only when every active silo of the
table answers it. A replica that crashed and returns at a new address therefore first has to evict its old silo: it
starts to probe it after about 15 s and declares it dead after three missed probes, so it is active after about 30 s.
One that returns at the same address replaces its old row at once. The only silo of a pool that crashed and returns at a
new address is active after about a minute, because the row of the old one counts as alive for 45 s, three of the
pool's periods.

#### A silo cut off from the database

The probes between silos do not show that a silo has lost the database. Such a silo would stay active and keep its part
of the grain directory, and after the next change of the membership it cannot bring that part up to date: calls to the
grains registered there would fail on every replica until its database came back.

`SiloHeartbeatWatch` therefore runs in every backend silo and reads the membership table every 30 s. An active peer whose
alive time stood still through four such rounds in a row is declared dead (`IClusterMembershipService.TryKill`), 120 to
150 s after it last wrote. Its grains start on the other replicas, and it ends its process once it reads the table again,
which can take a minute after its database is back.

A round that fails or takes longer than 10 s starts the count again. A silo judges its peers only while its own alive
time moves on, so an outage of the database for all replicas, or a database that takes no writes, costs no silo its
membership. Four rounds leave room for the return from such an outage: a write that still waits on a silent connection
ends after 32 s, with the default command timeout, and clears the pool of them, and Orleans waits up to 64 s before the
next attempt. A `Command Timeout` above 50 s in the connection string uses that room up, and a healthy replica can then
be declared dead after such an outage. A replica that starts counts a silo as alive for 110 s after its last sign of
life (`SiloHeartbeatWatch.MayStillWrite`), which covers this pause after an outage of less than about 45 s. After a
longer one the last sign of life can be older, so [an upgrade waits two minutes after an
outage](../operations/upgrading.md#how-start-up-enforces-it).

The watch opens connections of its own, outside the pool that the Orleans stores share, so that an exhausted pool does not
stop it from reading.

A silo judges only peers of its own build. The silos of a plugin pool have no such watch.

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

Not every object of the domain is a grain. One is a grain only when it holds something of its own, and anything else is
a definition: a row in PostgreSQL, which a replica holds in memory where a hot path reads it
([constraint](constraints.md#an-object-is-a-grain-only-when-it-holds-something-of-its-own)). An automation is such a
definition.

### What a grain decides

A grain decides nothing about the state of a run or of a budget. Every transition is a call into the workflow library's
kernel or run store; a grain decides only when and where to call. The tables the library owns stay the single truth, so a
grain that is lost with its silo loses nothing of a run or a budget, and the next activation reads the state again. What a
grain keeps besides, such as the fire keys and the remembered refusals of [the workflow grain](#the-workflow-grain), is lost with it.

A change of a grain interface or of a type it carries is a change of a message between replicas: it stays additive, or its
release ships an empty migration
([constraint](constraints.md#a-message-between-replicas-stays-additive)). Every grain interface, method and
serializable type carries an `[Alias]`.

### One grain syncs a repository

Every plugin, blueprint and widget repository and every resource index has one sync grain, keyed by kind and id. The
grain is not reentrant, so a second sync of a repository waits for the first. A sync ends after ten minutes or when the
replica that runs it stops, and its row records that it did not finish.

Calls go one way: an index sync calls the sync grains of the repositories the index names, and a plugin repository's sync
installs plugin updates. A sync that finds the index unchanged calls only those of its enabled repositories that were
never synced. A failed repository waits for its own retry. The install side never calls a sync grain ([why](#work-for-one-thing-at-a-time)).

### The workflow grain

`WorkflowGrain`, one per workflow, decides when the workflow library's kernel is asked about that workflow's budget. Only
[the front door](#the-front-door) starts a run through it.

- `Start` takes a run the front door has compiled and admitted. It arms the backstop, stores the run and decides its
  place in one transaction, and answers what became of it: started, queued, waiting for a restart, refused, or not
  stored. `Released`, `Reconcile` and `Cancel` are the other calls, and `Placed` waits until a queued or restart-pending
  run has a place or never gets one ([waiting callers](#a-caller-that-waits-for-the-outcome)).
- The activation keeps one workflow kernel, which remembers the store's last answer about the workflow's places, so that
  a start that finds a place free reads nothing. The store verifies that answer. A start or a reconcile that throws
  leaves nothing remembered, so the next start reads the places again.
- `Released` names a run that gave its place back and the revision of that commit. It reconciles when a run waits for a
  place or the kernel does not know the run, and otherwise does nothing. `PlaceReleased`, which a replica of an earlier
  build sends instead, reconciles.
- A start that has to wait for a place gives none to other waiting runs. They get one at the reconcile that follows a
  place given back, or at the next tick of the backstop.
- A reconcile asks the kernel to promote the waiting runs and decide the undecided ones, records the decisions, and tells the run grains to cancel or to run. The grain
  never awaits a run grain. Every reconcile tells every running run to run again, so a lost message is sent again.
- A run the kernel could not decide or promote is logged as a warning and tried again at the next reconcile. The
  decisions the reconcile did reach stand, and the running runs are still told to run.
- The backstop is a reminder of one minute, armed before the first start or reconcile of an activation. A tick lists the
  unfinished runs, reconciles only when one waits for a place or is not decided, tells the running ones to run, and
  disarms the reminder when no run needs it. It covers a silo that is lost after a run was stored and before the run was
  told to run.
- The same reminder covers a running run that has not parked yet, which holds no reminder of its own: every tick tells
  it to run, so one that is lost with its silo is driven again within about a minute.
- Refusals are kept in memory for five minutes, so that a caller waiting in `Placed` learns why its run was refused.
- After the kernel's commit, started, refused, queued and restart-pending runs are counted in the supersession metric. A refusal
  also goes to the log and to the audit sink, and so does a start that stood aside for a newer one, which is remembered
  like a refusal. A run that started after waiting in the queue or for a restart goes to the audit sink.
- A reconcile that fails after the commit loses these records, never the run itself, because running runs are told to
  run at every reconcile. A remembered refusal is lost with them, so `Placed` answers that the run is missing. A failing sink,
  meter or read is logged and does not change the decision.
- The cancel endpoints reach `Cancel` for a run that has a row in the run store. A run that waits for a place ends at
  once; for a running or parked one the grain forwards the cancel to the run grain, and the endpoint answers success
  when it was forwarded, not when the run has ended.
  The admin list and detail, the list of a workflow's active runs, the uninstall check of a plugin's blocks and the check
  before a helper's type change read the run store.
- `WorkflowBootSweep` reconciles every workflow that has an unfinished run, one after another, once the silo is active.
  It also decides a run that an earlier release stored without a place.
  It never delays or fails the start.

### The front door

`WorkflowStarts` is the entry that starts a run through the workflow grain. Every run of the installation starts here:
triggers, webhooks, schedules, script calls, the execute endpoint and debug sessions.

It takes a start in this order, and each step runs only after the one before it passed:

1. The call depth is checked.
2. The root's current version and the current version of every workflow it may call are taken from the
   [workflows group](#groups-with-special-rules), once each.
3. The host's start admission is asked about the root.
4. The scripting permission of the owner of each of those versions is asked.
5. Each version is compiled from the text the store holds, so that a resume compiles the same program.
6. The arguments are admitted, then the node validator judges each version.
7. The program is linked, which asks the host's start admission about each called workflow.
8. `Start` on the workflow grain stores the run with its place and answers what became of it.

A called workflow that is switched off, whose owner may not use a privileged block it holds, or that has import
references this installation could not resolve, refuses the whole start, not only the node that calls it. So does a called
workflow with an execution timeout or a retry policy of more than one attempt
([called workflows](../reference/automation-and-workflows.md#a-called-workflow-has-no-run-policy-of-its-own)).

| What happened | The caller gets | History row |
|---|---|---|
| The silo of this replica is not up yet | `WorkflowHostStartingException` | No |
| The workflows group is not loaded on this replica | `ConfigurationNotLoadedException`, 503 | No |
| Too deep | `WorkflowCallDepthExceededException` | No |
| No such workflow, no published version or unresolved import references | The library's not-found or validation exception | No |
| The host refuses the root or a called workflow | `WorkflowStartRefusedException` with the host's code | No |
| The host's admission or a validator cannot answer | `WorkflowStartRefusedException`, `start-admission-faulted` | No |
| A scripting permission is missing | `WorkflowScriptingPermissionException` | No |
| A version does not compile, or the compile cannot be answered | The library's exception for it | Yes |
| Arguments, a node or the link are refused | `WorkflowStartFindingsException` with the findings | Yes |
| The run would end while it starts: no blocks, or a container refused at its entry | `WorkflowStartRefusedException`, `machine_run_ends_at_start` | No |
| Admitted | Started, queued or restart pending, with the run's id | When the run gets a place |
| Skipped or dropped by the budget | Not started, with the outcome and reason | No |
| Over the budget with overflow `Error` | `WorkflowConcurrencyException` | No |
| The run could not be stored | `WorkflowStartUnansweredException`, `workflow_start_not_stored` | No |
| The workflow grain gave no answer | `WorkflowStartUnansweredException`, `workflow_start_undecided` | If the run was stored, when it gets a place |

A history row of a refusal has ended, carries the reason and one entry for each diagnostic or finding, and belongs to no
run. A run that would end while it starts and was asked for by a trigger writes the audit entry
`automation.run.refused_at_start`, because no caller is there to read the error: give the workflow a block, or fix the
container that refuses its entry.

`WorkflowStartUnansweredException` carries the workflow's and the run's id, and its `Kind` tells its three meanings
apart. Over HTTP each carries the ids as `workflowId` and `executionId`.

- `Undecided` (504, `workflow_start_undecided`): `Start` gave no answer, because its silo was lost, the call timed out or
  the database lost the answer of the commit. The run may be stored, and then the workflow grain's `backstop` drives it
  within about a minute. Look the run up in the history of the workflow before starting it again. A queued run appears
  there once it gets a place; one that never does was not stored, was refused by the budget or was cancelled while it
  waited.
- `NotStored` (503, `workflow_start_not_stored`): the grain could not store the run, and says why in the log. No run
  exists, and the workflow may be started again.
- `RunGone` (409, `workflow_run_gone`): the grain no longer holds the run. It was refused or removed and did not start,
  and it may be started again.

`machine_run_ends_at_start` answers 400.

A trigger, webhook or clock start counts `Undecided` as queued and logs a warning, so that a webhook does not answer 503
and start the run twice.

### A caller that waits for the outcome

`WorkflowCalls` starts a run through the front door and follows it to its end, for a script that starts a workflow and
for the execute endpoint. The workflow grain says that a run got its place (`Placed`), and the run grain that it settled
(`Settled`) and how it ended (`Ended`). The run grain answers both from memory, so a start that gets its place at once
costs the database no more when somebody waits for it. `Placed` reads the row once.

- `Settled` answers from what the activation read or stored last. It may reach the run before the `Run` that carries the
  [grant](#the-workflow-run-grain). The activation then stays unopened until that `Run` arrives, holds the other calls
  it gets, and reads the row after one second without it. Only the first `Settled` of a start waits like this.
- `Ended` hands over the image the run ended with, and the caller takes the outcome and the outputs from it. An image
  above 64 KiB is not handed over.
- A run that somebody waits for stays in memory for up to 30 seconds after its end, until `Ended` was called, so that a
  run that ends before its caller asks is not read either.
- The caller reads the row when `Ended` brings nothing: the image is large, the call failed, or the replica runs an
  earlier build that does not know it. An activation that starts anew, because the earlier one was lost, moved or gone,
  reads the row once.

What a caller is answered:

- A queued or restart-pending run is waited for until it has a place. One that is refused or stands aside for a newer one
  answers not started, and one that is cancelled answers cancelled.
- A run that sleeps is waited through. A run that parks until something happens, on a trigger or on a recheck, answers
  parked, and goes on without the caller.
- A silo that begins to stop fails the waiting calls of a run that is not running a step (asleep, held or waiting to try
  again, or not opened yet) and of a queued or restart-pending run. A step that is running keeps the grace of a stop,
  and a run that ends within it answers its outcome. A step that is cut off moves its run, and the caller asks again.
- A reconcile or a cancel of the workflow grain that fails also fails the calls that wait for a place: every one for a
  reconcile, the cancelled run's for a cancel. So does a start whose commit lost its answer, for every one. A reconcile that could not decide or promote a run fails those it cannot
  answer with a start or a refusal.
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

`WorkflowRunGrain`, keyed by the execution id, drives one machine run with the workflow library's driver kernel. Every
run that [the front door](#the-front-door) creates is a machine run.

**Grant.** The `Run` that follows a grant carries the row, the image and the history cursor as they were stored, so the
activation does not read the run. It travels beside the call, in the request context, so that a replica of an earlier
build ignores it. An image above 64 KiB is left out, and so is every later `Run`: that activation reads the row. When a
run's first block may run again after a crash, the start stores it as started and it runs without a commit of its own.
An activation that reads such a row, because the grant was lost or too old, runs the block again as recovered. A
debugged run is never stored that way, so that a breakpoint on its first block holds.

**Threads.** The calls the grain takes (`Run`, `Cancel`, `Deliver`, `HandBack`, a reminder) interleave with a running step:
they only tell the kernel, which applies them between two instructions. `Settled` and `Ended` interleave too; `Settled`
only waits until the run ends or parks ([waiting callers](#a-caller-that-waits-for-the-outcome)). A step runs off the
grain's scheduler, so a block that blocks its thread does not stop the grain from taking a cancel. Each activation has its
own kernel; its blocks share one application scope from one park to the next.

**Schedule.** A run holds no reminder of its own until it first parks: the
[workflow grain's](#the-workflow-grain) `backstop` covers it. From then on a running run holds a reminder `backstop` of
its own, due every minute, which brings it back when its silo is lost. A run parked on a sleep or a recheck holds it too
and wakes by a timer of the activation. A run parked on a trigger holds no `backstop`, and its timeout, if it has one, is
the reminder `wake`. It does not keep its activation alive, and a delivery that finds none activates one. A
`WaitForDuration` ends no earlier than its duration on the workflow clock, and possibly later.

**Place.** A replica starts only a leaf whose block is registered there
and, for a pooled block, whose pool serves the plugin type. A replica whose host is stopping
finishes the leaf it is running and starts no other: the activation migrates to another silo, or on the only replica
waits for the next start. While a block is not registered on the replica, or its pool is not connected there, the run
tries again once per retry interval (ten seconds). A block that stays
unavailable for `Workflow:Engine:RefusedReplayGiveUpAfterSeconds` ends the run
`machine_block_not_registered`.

**Stop.** A replica that stops waits up to 20 s for the leaves that run on it, until their results are saved, and stops no
hosted service before that. It then cancels the ones left, and their runs move to another silo. The silo's own stop gives
no further time. A sleeping, parked or paused run is not waited for. The activation sends what was queued for it,
deliveries and a cancel, to the next activation (the hand-back). A run whose silo is lost instead is brought back by
`backstop`, its own or the workflow's; what was queued on that silo is lost with it. In both cases a leaf that was cut off runs again only if its
block is idempotent, and otherwise fails `block_not_idempotent_during_recovery`. The hand-back needs another active silo
and an activation that succeeds there. It waits in [the run's lane](#waking-a-parked-run), so one whose activation fails
is repeated. On an installation with one replica, or when the replica stops before the next activation took it, a cancel
or a delivery still queued at the stop is lost with a warning, although its caller was told that it was taken: cancel
the run again. An activation that loses its run to another writer hands back the same way; a delivery that was lost
twice this way is dropped with a warning.

**Start.** A silo starts before the plugins. A run that was started before this replica, such as one a restart
interrupted, waits before its next block until the plugins are ready, at most 2 minutes from the start of the replica. A
run started since does not wait, and a cancel or a stop ends the wait.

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
by a trigger, by a recheck, when its timeout passes, or when a `WaitForDuration` ends, because an activation can outlive a
park. The run's own deadline ends the run without asking. A plugin's privileged block that is not registered when its run
is woken counts as unprivileged, and it is not asked about again when it registers while the run waits for it. A denial
ends the whole run `Failed` as `scripting_denied` and is written to the audit log with the run's id; a called workflow
that is denied ends its caller too.

**A block that is not registered.** After a restart a plugin may not have registered its blocks yet. An activation that
meets such a block fails and leaves the run as it is. A running run, and a run parked on a sleep or a recheck, is tried
again at every tick of `backstop`, the workflow's for a run that has not parked yet. A run parked on a trigger has only the `wake` reminder, which first fires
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
block. The blocks of a called workflow are not published, because its canvas is not the one the viewer has open: the
call block shows as running, and the steps inside it are in the history. A block that a cancel, the run's timeout or another early end
of the run interrupts is published as failed, unless the run ends in a later activation than the one that started the
block: then nothing is sent, and the view shows the block as running until it is opened again. A failed publish is
logged and does not touch the run: the history, written in the commit, stays complete.

### The debugger of a machine run

`MachineDebugSessions` is the debugger behind the debugger controller and hub.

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
run moves without a silo stop: another writer took over its row. The workflow grain keeps the
mark of a debug run in memory until the debugger attached, and then forgets it: a queued debug run whose workflow grain
is lost runs without its debugger.

A silo that dies tells no session. A resumed run is no longer marked, so its session on a living silo stays `Running`, or
`Paused` until a command finds that the run is not held; a read of the session ends it once the run's row is finished.
When only the session's silo is lost, a held run stays held until the orphan timeout and is then cancelled, and every
debugger call answers as for a session that does not exist.

### Waking a parked run

`WorkflowRunWaker` wakes the machine runs that are parked on a trigger or a device property. A trigger fire and a device
report call it. A run parked on helpers is woken by [the helper grain](#the-helper-grain) of each of them.

A trigger fire finds the runs in the wait index of the run store (`IMachineRunStore.FindWaitersAsync`). A device report
does not read the index: it gets the runs that wait on the properties it carries from [the device
grain](#the-device-grain), so it sends no statement to find them. The keys are the ones the blocks name: a trigger id,
for a property wait the device id and `{deviceId}/{propertyKey}`, and for a helper `helper/{helperId}`. Every delivery
carries the wait sequence of the waiter, and the kernel drops one whose sequence or key is not the run's, so a repeated
or late delivery does nothing and one fire never passes two waits.

The two ways follow one rule: a run that waits on a value attaches to its holder, and a run that waits for something
that happens is looked up when it happens
([constraint](constraints.md#an-object-is-a-grain-only-when-it-holds-something-of-its-own)). A device holds a value,
which the attach answers with. A helper holds one too, but the attach answers nothing: once the run has attached to
every helper of its park, it delivers itself one check, which reads them. A trigger fire is an event with nothing to
read again, and its lookup is exact: a row of the wait index appears with the commit that parks the run and leaves with
the commit that ends the park.

A fire asks its gate and builds its payload only when a run waits for the trigger. The lookup is complete before the
fire is answered, so a run the same fire starts afterwards is not woken by it. A device report wakes only the runs whose
workflow owner may view the device at that moment.

The waker does not wait for a delivery to be taken. `WorkflowRunCalls` keeps one ordered lane for each run, which the
run grain also uses for what it hands back, the helper grain for its waiting runs, and the workflow grain for a user's
cancel whose first call failed. The first call of an empty lane is sent at once. A call that fails, for example because
the activation meets a block that is not registered yet, is sent again after the retry interval (ten seconds), and the
calls behind it wait; other runs are not held up. A delivery that finds 256 calls waiting replaces the oldest delivery
that still waits, with a warning, so the newest value of a property is not the one that is lost. The lanes live in
memory: a replica that stops loses the calls that were not confirmed as taken, with a warning that counts them.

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

### The device grain

`DeviceGrain`, one per logical device, holds the device's current state in memory: for each source the raw payload, the
typed state, the captured and the observed instant and the state version. It also holds the workflow runs that wait on a
property of the device, the commands the device accepted in the last two seconds and the newest 20 commands that
finished, with no time limit ([the command log](data.md#the-command-log)). It prefers the replica of its first
caller (`[PreferLocalPlacement]`) and calls no other grain. It stays there (`[KeepAlive]`), however seldom the device
reports, until a reset, the stop of its replica or [a move to the replica that takes the reports of the active
source](#the-grain-follows-the-active-source): an activation that reads the database raises the state version, and the
next reading of every series would then be stored although it repeats the last one.

A call to the grain gives up after 2 s, so a replica that died does not hold a command answer, a change to a device or a
source's lock for half a minute. A reset that takes longer still finishes on the grain; only the caller stops waiting.

- **Activation**, unless [the grain has moved here](#the-grain-follows-the-active-source), asks the replica's
  `DeviceWakeLoader` for the sources of the device with their stored state, for its newest 20 logged commands and for
  the waiting runs, which it rebuilds from the wait index of the run store. A run whose property is not declared any
  more is named in a warning and ends at its timeout.
- **`Report`** takes several reports in order and answers each: accepted, with the new version, the typed state it
  replaced and the runs that wait on a property it carries; older than the held state; or not a source of this device. A
  report is older only when both instants are known and its own is the earlier one. For a source it does not know, the
  grain asks the loader for the sources of the device once more.
- **`Read`** takes the sources the caller expects and answers the held state of each source, the accepted commands, the
  waiting runs and the finished commands, without those older than the 90 days the command log is kept.
  When one of the named sources is unknown to the grain, it asks for the sources of the device once more, as `Report`
  does.
- **The state version** goes up by one with each accepted report, and a move keeps it. An activation that reads the
  database, and a source learned later, continue at the stored version plus 2^20. A version therefore does not go back
  when a replica is lost with states it had not stored, which matters to the [plugin pools](plugins.md) and the Matter
  bridge: they drop a state whose version is not above the last they saw. The versions repeat only when two such
  activations follow each other and no state of the device was stored between them.
- **`Attach` and `Detach`** name a run and its wait sequence. A later wait of the run replaces an earlier one, and a
  detach removes only the wait it names. `Attach` answers with the held state. [The run grain](#the-workflow-run-grain)
  calls both, described below.
- **`Reset`** has the replica's writers store the states and the command log rows they hold and deactivates the grain,
  also when a write fails.
- **The end of an activation**, by a reset, a move or the stop of its replica, waits until both writers have stored
  everything they hold, so the next activation reads the last state and the commands. A move waits at most one second, so that a database
  which does not answer keeps no grain from moving. When the states are not stored by the end, a warning names the
  device. An activation that reads the database then answers the stored state until the device reports again; a move
  takes the held state with it.

#### Devices that wake together

`DeviceWakeLoader`, one per replica, merges the database reads of the device grains that wake on it. One batch loads at
a time, and everyone who asks meanwhile forms the next one. No timer or window delays a batch, and no result is kept
after it is delivered.

A batch reads the sources and stored states of its devices with one statement and the newest logged commands of the
devices that need them with one statement, then looks up the wait index for the devices that are activating with one
statement. When runs wait on some of them, it reads the declared channel members of
those devices, looks the runs up by the keys of the catalogue properties and of the members, and reads the owners of the
runs found in pages. The statements run one after another, off the grains' schedulers.

A query starts only after each of its devices asked, so it sees everything the previous activation of that device
stored. A grain whose device is already in the running batch therefore waits for the next one. A failed batch fails
exactly the activations in it, and the next batch starts; the next call activates the grain again. An activation that is
cancelled ends only its own wait.

#### The grain follows the active source

A report of the device's active source names the replica that took it, unless that replica is stopping. When the grain
accepts such a report on another replica, it answers it and then moves to that replica (`MigrateOnIdle`). A report of
another source, a refused report and a location report, which a phone may send to any replica, move nothing. When the
named replica is not active in the backend cluster, the grain stays, and the next report tries again.

The move takes the activation's memory with it: every source with its version and state, the waiting runs, the
accepted commands with their age, so that none lives longer for the move, and the finished commands. Reports that wait
on the grain go with it. The grain reads neither the database nor the run store on the new replica. A grain that arrives
from a build that keeps finished commands for ten seconds only does not carry the history, and the new replica reads
the commands from the command log. A source whose last state the old
replica has not stored is stored in full with its next report, also when that report repeats the value. The old
replica's writer keeps that state and goes on trying; the database refuses it once a newer version is stored. When the move
itself fails, the activation ends, and the next call activates the grain from the database, as after a lost replica.

#### Waiting runs

The run grain attaches a run after it committed a park on a device property. It reads the value the device's active source
holds from the answer and delivers it to the run when the source has one and the workflow's owner may view the device, so
a value reported between the block's first read and the park, and still held, reaches the run. A value that another report
replaced before the park is not seen. The run grain detaches a wait when the run leaves the park, when the stored
row it reads or loses a commit to shows that the wait is over or that the run is gone, and when a delivery arrives for a
wait that is over or for a run that has finished.

An attach that fails is logged and leaves the run parked: it may miss reports and then ends at its timeout. The same
holds, without a log entry, when the replica of the run dies between the commit of the park and the attach while the
device grain lives on another replica, and when the park is committed but the answer of the database is lost. A run that ends while its own grain is not active, for example by its timeout
after the run grain was collected or by a cancel, leaves its entry in the device grain. The next report of the property
delivers to it, and the run grain detaches it then; on a device that reports nothing the entry stays until the device
grain ends. A detach that fails is handled the same way.

The announcement of a [switch of the active source](device-model.md#a-switch-of-the-active-source) reads the held state,
with the waiting runs, after the commit. A run that attaches later takes the new source's value itself, unless its
replica has not yet heard that the device changed; then it misses the switch until the next report.

#### Who asks the grain

Code that decides something from the current state asks the grain, through `ILiveDeviceStates`: the property blocks, the
state conditions of triggers, helper expressions, the Matter bridge, camera media access, the availability and
descriptor handling of the plugin event sink, the motion repeater of a camera, the read of one device, the bulk read of
devices, raw property commands and a location report that leaves the presence as it is. The lists of all devices read
PostgreSQL and lay over it the rows this replica's writer has not stored yet; they ask no grain, so a change another
replica holds appears in them once that replica has stored it.

The read of one device and the bulk read compose the same answer from the replica's memory and the grain: the device's
settings from the configuration state, access and presence from the access state, the descriptor, the capabilities and
the stored report times from the ingest view, plugin names from the plugin configuration, and the values and finished
commands from the grain alone. With the views held and the grains awake they run no SQL statement for a caller whose
access is not limited by a token. A bulk read asks the grains of all its devices, and when one does not answer, the
whole read fails with the same error as the read of that one device. A grain has two seconds to answer, and that
includes loading its device when it was not awake: a server short of processor time can miss them on the first read
after a start, and the next read finds the grains awake. On several replicas the read also fails for some seconds after
a replica died without stopping.

Camera media access loads no row of the device. It takes the device type, the active source and its descriptor from the
replica's [ingest view](constraints.md#every-commit-that-changes-a-device-ingest-view-reaches-the-cache) and asks the
grain for the state of that source, on which it judges privacy. Until the view is dropped after a switch on another
replica, the picture is asked of the source that was active before, so privacy switched on only at the new source is not
seen. The "set property" block takes the device type from the same view. A command reads the device type, the health,
priority and descriptor of its sources and the failover policy from PostgreSQL, so it goes to the source that is active
when it is given.

Code that needs the descriptor and not the values reads PostgreSQL: the device model gate, the exposure of a device
without an active source, and the check of a state trigger's capability key when an automation is saved.

An accepted typed command is reported to the grain after its log entry is saved; when that report fails, the command
stays accepted and a warning is logged. A read the grain does not answer fails the operation that asked; the stored row
does not stand in for it. When the grain answers but holds no state for a source, a reader that loaded the device keeps
the row it loaded, and a condition or a helper sees no value.

#### Who reports to the grain

The event sink of a plugin instance, which marks the reports of the active source, and `LocationService`, which reports
the presence of a phone. Nothing else writes the state columns of the current-state row or, but for the last-seen time,
its row of last-report times. The device model gate writes the descriptor and the last-seen time, with one statement
that also creates both rows, without a state and with version 0.

The sink takes a batch in three steps. It prepares every update, health included, sends one report per device to all
grains of the batch in parallel, and then derives telemetry, state events and pushes from the answers. It holds the locks
of the batch's sources from the first step until the last, because an availability report takes the same lock: without it
a push could say "online" for a source that went offline in between.

A grain that does not answer fails only its own device. The newest update of each of its sources goes back to its slot
in the queue, the rest of the batch goes on, and the next pass follows after a second. This never counts toward the
limit after which an update is dropped as poison. It happens for some seconds after another replica died. Until the cluster has
noticed the loss, such a device holds every pass it is in for the response timeout, so the other devices of that plugin
instance are late by a few seconds as well. The repeated update carries the
state only, so the telemetry of the first attempt is not stored; a report the grain took without the answer arriving in
time is taken again and shows no change, so its state event and its trigger are missing.

A batch does not wait for its history: it hands the telemetry and the state events to
[a writer](data.md#telemetry-ingest) that stores them once a second, so a database that does not answer delays neither
pushes nor triggers and sends no update back to its slot.

An availability report asks the grain before it stores the health. When the grain does not answer, the health has not
changed, and the plugin's next availability report is taken in full. A location report asks the grain before it stores
the location: when the grain does not answer, the request fails and the phone sends the report again. If the grain took
the presence and only its answer was lost, the repeat shows no change, so the state event and the presence trigger are
missing. Only the first report of a phone has stored something by then, its device and its location, because the grain
has to find the device. Its repeat then counts as a second fix at the same place, so the geofences it already stood in
are noted only with the next crossing.

**Reset follows the commit.** When a change removes a device, or deletes or moves one of its sources, the grain of the
device that lost it is reset after the transaction commits, or after the save when there is no transaction. A rollback
resets nothing, and a reset that fails is logged as a warning while the change stays. A source that moves within the
writer's window loses its last state that was not stored: the row is refused because the source no longer belongs to the
device. The next activation raises the state version, so the next reading of each series of the device, and of a moved
source, is stored even when it repeats the last row, and [a meter that sums deltas counts
it](security/known-limitations.md#operational-notes).

#### States are stored later

A report causes no database statement by itself. `DeviceStateWriter`, one per replica, holds the newest state of each
source that is not stored yet. The first change starts a delay of 250 ms, after which one statement stores every changed
state. A report that changes nothing but the time is stored one minute after the last write of its source, whether or
not another report follows, and within 250 ms when this replica has not written the source in the last minute. It
updates only the source's row in `core.device_last_reports`, which holds the times and the state version, and leaves the
row with the state documents alone. A raw payload that carries a time of its own counts as a change. A state that still
waits, or whose last write failed or was refused, is written in full by the next report, repeated or not. While nothing
waits, the writer has no timer and opens no connection.

Changed states and repeated ones take one statement each; a repeat whose small row is missing or newer goes through the
one for changed states. Both write a row only if the source still belongs to the device and the version is above the
stored one. A row refused for its version is logged as a warning: two activations of the grain reported at the same
time, or the answer to an earlier write of the same row was lost with its connection. A write that fails keeps its rows,
and the next attempt follows after 250 ms. When PostgreSQL rejects a value, the rows of that write are stored one by
one, and the rejected one is dropped with a warning that names its source.

A replica that stops stores what is left [after its silo has stopped](#start-and-stop). A replica that is lost takes
with it at most the last 250 ms of changes and the last minute of unchanged reports, or everything since the database
stopped answering; the next report of the source brings the state up to date. No other mechanism protects a single write.

### The helper grain

`HelperGrain`, one per helper, holds the value, the evaluation status and the version of the value in memory, and runs
the evaluations of an expression helper ([evaluation](automation.md#evaluation)). It prefers the replica of its first
caller and stays there (`[KeepAlive]`) until a reset or the stop of its replica.

- **Activation** is one statement that reads the row and raises its `value_version` by 2^20, so two activations never
  give the same version. The statement announces no configuration change. A helper without a row is answered as unknown,
  and the grain ends. The grain works with one whole definition of the helper, at first that of the row. Once the
  [configuration state](#configuration-writes) holds a record of the helper other than the one it held before that
  statement, the grain takes the name, attached device, expression, debounce and config from it, provided the record has
  the type and result type of the activation, which never change. A replica that has reloaded another type or result
  type requests the helper. The request ends the grain once the grain's own replica has reloaded, and the next call
  starts it from the stored row. An activation of an expression helper requests one evaluation, which makes up for one
  that ran or waited when the previous activation ended. Before the statement the grain reads from the wait index the
  runs that wait on the helper, and after it asks each of them to check ([waiting runs](#runs-waiting-on-a-helper)).
- **Calls.** `Read`, `Set`, `Increment`, `InputsChanged`, `SourceSwitched`, `Reset`, `Refused`, `Attach` and `Detach`.
  `SourceSwitched` drops the replica's view of the device before it requests an evaluation, so the evaluation reads the
  new source even when the replica has not yet heard of the switch. It and `InputsChanged` carry the time of a report
  that [arrived too late to start an automation](automation.md#evaluation). A refusal of a value is an answer, not an
  exception. `Read`, `Reset`, `Refused`, `Attach` and `Detach` give up after 2 s. Each accepted value or status raises
  the version by one and is handed to the writer. `Set` always stores and announces the value. An evaluation or an
  increment that ends with the held value announces nothing, and an evaluation that moves neither the value nor the
  status stores nothing. The grain announces a change in the same stretch as it takes it, so the changes of a helper
  keep their order. A listener of the state feed therefore never waits for a helper grain. A grain on a replica that is
  stopping hands the change of a `Set` or `Increment` back, and the caller's replica announces it, because the stopping
  one no longer listens. Two changes handed back at nearly the same moment may be announced in either order.
- **The writer.** `HelperValueWriter`, one per replica, stores changed values together within 250 ms, as [the writer of
  device states](#states-are-stored-later) does. A row is written only while the helper has the type and result type it
  was held under and the stored version is lower. A refused row, and a row of a removed helper, is told to the grain,
  which ends, and its next caller starts it from the stored row.
- **Reset** follows the commit of a change of the type, the result type or the config, and of a removal, also by the
  removal of the device. A writer follower of [the change channel](#configuration-writes) does it, after the replica has
  reloaded the configuration, and also after a save whose outcome is not known. It cancels the running evaluation, has the writer store what it holds, asks the waiting runs to
  check and ends the grain. A value accepted between the read of the grain that a type change makes and the reset was
  announced, and is then refused with a warning. A change whose reset failed holds once the grain's replica has reloaded
  the configuration. An expression helper whose type changed that way is evaluated at the next call to it.
- **The end of an activation** cancels the running evaluation and waits until the writer has stored what it holds. An
  orderly stop therefore loses nothing while the database answers.
- **A crash** takes with it at most the last 250 ms of helper values, those set by hand included, or everything since
  the database stopped answering. A run that set such a value goes on. While a dead replica is being noticed, a call to
  a helper it held fails or waits.

#### Runs waiting on a helper

A run parked on a helper key, which is how a `WaitTemplate` waits on the helpers it reads, attaches to the helper's
grain after the commit of the park, and then delivers itself one check, so a change made between the evaluation that
parked it and the attach is seen. The grain keeps the waiting runs in memory, each with its wait sequence. It asks all
of them to check when `Set`, `Increment` or an evaluation changes the value, on a replica that is stopping too, and at a
reset, which follows a removal. A change of the status alone asks nobody, and neither does a rename of the helper. A
check is a delivery with no value and no data: the run reads the helpers itself, and an unsatisfied check writes
nothing.

The list is not carried with a moved activation. Every activation of a helper that has a row reads it from the wait
index and asks each run once, which covers a move. The [clock grain](#the-automation-clock-is-one-grain) covers a change
that was stored but not delivered: once its replica has started, and again whenever the set of replicas changes, it
reads in one query which runs wait on any helper and asks each of them to check, after it has asked for the evaluations
of the helpers that depend on something; while one of those requests is not taken, it repeats the step and has not asked
the runs yet. So a value that a stopping replica stored and nothing delivered, and a delivery that was lost with a
replica that died, are checked when that replica stops being active, also when it was the only one and stopped in order:
the next start asks. A replica that stops in order hands its deliveries to the other replicas. The step writes nothing.

The run detaches as it does from a device ([waiting runs](#waiting-runs)). A run that was opened again by the ask of one
helper knows only that entry, so when it leaves the wait its entries at the other helpers stay. Such an entry, like one
of a run that ended while its grain was not active, is removed after the next check of that helper, which the run grain
answers with a detach, or with the end of the helper's activation.

**Who asks it.** The run grains of the runs that wait on it, the value and increment calls of the API, the blocks and
scripts that write a helper, state conditions of triggers, helper expressions and the reads of a helper. A list asks the
grains of the listed helpers all at once and shows the stored value of one that does not answer, so the first list after
a start activates every listed helper on that replica. An expression asks the grains of the helpers it reads once per
evaluation and takes their type and value from that answer; a grain that does not answer fails the evaluation.
Compiling, saving and starting a run read the types from PostgreSQL.

## Replica identity

A **replica** is a replica id: `REPLICA_ID` or `Workflow:Engine:ReplicaId`, required on every process
([constraint](constraints.md#every-process-has-one-replica-id)). A **process** is the
replica id plus a process id drawn once at process start, so a restarted pod that reuses its replica id is a different
process.

The occurrence log keys on the process id.

### The list of replicas

The [fleet reader](#replica-status-and-alerting), and with it the status page, the replica logs, the restart and the
alerts, takes the replicas from the membership of the backend cluster (`IBackendReplicas`). Reeve keeps no membership
table or heartbeat of its own. A replica that restarts under the same id is the same replica. Under Helm a replaced pod
is a new replica.

## Exclusive work

Work that must run on one replica is a grain of the backend cluster, which has one activation. Reeve elects no
coordinator and keeps no assignment map
([constraint](constraints.md#exclusive-work-is-a-grain)). Orleans places the activation and moves it when its replica
stops or dies. Two copies can run while a silo is dying, and for as long as the cut lasts when a silo is
[cut off from the database](#a-silo-cut-off-from-the-database), so an effect that must not happen twice is claimed
with a conditional write in the database first. Periodic clean-up and refresh work is a maintenance step
([background work](#background-work)).

### The workflow sweeps hold a session lock

The retention sweeps of the workflow library, of execution history and of superseded versions, run on one replica at a
time: `ClusterWorkflowLeaderGate` is Reeve's `IWorkflowLeaderGate`, without which every replica would
sweep. It takes a PostgreSQL session lock per sweep ([advisory locks](#advisory-locks)) and releases it after the pass. A
replica that does not get the lock skips the pass. The lock of a process that ended is free at once. Every sweep is a
delete that can be repeated, so two sweeps that overlap after a lost connection do no harm.

### Plugin operations hold no lock

Instance create, instance delete and the install, update and uninstall of a type take no lock. Create and delete are
refused with `409` while an operation of the type or an update cohort is open; an install, update or uninstall is an
operation itself, and a type has at most one open. The writes of a type's grant and consent take the type's advisory lock
and are refused while an install or update of the type has not committed.

### Each at-most-once use names its store and its outage policy

| Use | Primitive | When the store does not answer |
|---|---|---|
| Schedule occurrences, minimum intervals of camera triggers | Conditional write in PostgreSQL (`automations.trigger_marks`) | Refuses: nothing starts, and no run could start without PostgreSQL |

### A plugin's sign-in is refreshed on demand by one grain

The tokens of a sign-in in a config flow are stored in the transaction that creates or updates the instance, so a start
reads them. An update that brings new tokens also takes the instance's request for a new sign-in back, with its audit
entry, in that transaction, and clears the alert after the commit, before it waits for the start.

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
| `Done(detail, nextIn)` | Finished. The detail is a short text for the caller of "run now", or null. `nextIn` is set by a step that knows when it is needed again | After `nextIn`, or one period if that is shorter; without both, only when it is asked |
| `MoreToDo` | This run did its share and there is more | After one minute, or one period if that is shorter |
| An exception | The run failed. Its message is what a person reads | After five minutes, or one period if that is shorter; after one minute for a step without a period |

### Adding a step

1. Write the class in the folder of its feature. It takes its services from the constructor. Every run gets a fresh
   scope of the main container, so a `DbContext` is new each time.
2. Add one line to the file of its group in `backend/src/Reeve.Infrastructure/Maintenance/Registration/`:
   `AddMaintenanceStep<MyStep>("my-step", period, timeLimit)`. The name is unique and is also the name in the alert. The
   time limit is two minutes when none is given. A step whose work begins with a write of this backend is added with
   `AddMaintenanceStepOnRequest<MyStep>("my-step", timeLimit)` instead. It has no period: it runs when the grain starts,
   when that write calls `StartNowAsync` after its commit, and at the `nextIn` it returned. A request that is lost is
   logged, and the work waits for the next request or start.
3. Add a readable name to `frontend/src/features/system/backgroundWorkNames.ts` and a row to the operator's
   [table of steps](../operations/running-multiple-replicas.md#background-steps).

Rules for the class:

- **It can run again at any time.** A run may be cut off in the middle, may start again on another replica and may
  run twice while a replica is dying. An effect that must not happen twice claims it with a conditional
  `UPDATE` first.
- **It throws on failure.** It does not catch an error to log it. A step that works through a list finishes the other
  items first and then throws one error that names the ones that failed. A failed device-model job is the exception: it
  is stored in its own row and does not fail the step.
- **It passes `stop` on.** The token fires at the time limit and when the replica stops.
- **It limits one run.** A long backlog is worked off in parts with `MoreToDo`. `device-model-jobs` and
  `device-redescribe` are the exception: a person waits for their jobs, so a run ends only when no job is due.
- **It keeps nothing on its own.** Its instance ends with the run. What has to survive goes into the database. What may
  be lost with the replica can stay in a singleton, as the retry times of `catalogue` do.

### How the grain runs the steps

- Each step has its own timer, so a slow step delays no other one. A step never overlaps with itself.
- After the grain has started, the first runs of all steps are spread over one minute.
- "Run now" is a call to `IMaintenanceGrain`. `RunNowAsync(name)` waits for the run and answers `Completed`, `Failed` with
  the error, or `UnknownStep`. `StartNowAsync(name)` does not wait. A call that comes while the step runs waits for that
  run and then for one more, which all such calls share. The network scan, the refresh of secrets, the storage switch,
  the catalogue and the two device-model steps are started this way.
- A step that has failed for one hour without a success raises the alert `background.step_failing`. The next success
  clears it.
- `GET /api/system/background-work` (`home.manage`) answers the last success, the last error, since when the step fails
  and the next run. The box "Background work" on the Cluster tab shows it.

### After a crash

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
service, the replica link, and a publish sends the message to the link of every other active silo, or of the replicas
it names. A publish never reaches the publishing replica, never fails a caller and does not wait for the replicas.
Before the silo is active, on a single replica and in a composition without a silo it sends nothing.

- **Order.** The messages of one sender reach a subscriber in the order they were published. The sender keeps a queue per
  replica and sends the next message once that replica has taken the previous one, because Orleans does not keep the
  order of calls that are under way at the same time. The receiver has a queue per subscription, so a slow
  subscriber holds up nobody else.
- **Loss.** A message that cannot be sent is logged and dropped. Before anything else goes to that replica, the sender
  tells it that it missed something (`messages_missed`), once a second until the replica takes it or leaves the cluster. A handler that throws is logged,
  and the next message is handled. While a replica is frozen, the messages for it wait in the sender's memory and each
  one is given up after 30 s; once the cluster declares the replica dead, its queue is dropped. The other replicas are
  served meanwhile.
- **Reconcile.** A subscriber that mirrors other state passes a callback that reads it again. It runs when it subscribes
  whenever a replica joins or leaves the active ones, and when a sender says that a message was missed. The replica that
  left may have saved something and died before it told anyone.
  A subscriber that has to tell a loss from a replica joining passes a second callback, which runs instead after a
  missed message and after a replica left.

Publishes are best effort, and each channel has a database-authoritative backstop.

| Hint | Backstop |
|---|---|
| Workload reconcile request | The leader's periodic drift pass |
| Saved changes (`changes`) | On a reconcile every group reloads and every replica follower reconciles. After a loss the clients are told to read again |
| Hub credential revoked | Periodic authoritative credential revalidation |
| Pool membership changed | Each replica drops its copies on a reconcile |
| Storage state changed | Each replica's reload on a reconcile |
| Live update of a hub (`hub_relay`, [only to replicas with clients](#a-live-update-goes-only-to-replicas-with-clients)) | The client's refetch after a reconnect, and the next push |

Channel names are wire names. They are append-only and never renamed outside a
release with a migration ([frozen names](constraints.md#a-frozen-name-is-renamed-only-by-a-release-with-a-migration)), or
replicas of two builds silently drop each other's hints. A message is the payload as JSON, and its changes
[stay additive](constraints.md#a-message-between-replicas-stays-additive).

### A live update goes only to replicas with clients

A relay names the process that sent it: the replica id and the start of the process. Nothing else is exchanged while
nothing happens. A replica counts the connections of each hub and, when a relay reaches a hub that has none, asks the
sender to stop (`HubAudienceChanged`, a [request between replicas](#requests-between-replicas)). A sender relays a hub
to every active replica that has not asked it to stop, and with no such replica it neither serialises nor publishes. A
replica that has said nothing is listening: one that joined, one that restarted and one of a build that knows no such
request.

- **A client arrives at a replica without one.** The replica tells every sender it asked to stop that it has clients,
  and a connection waits for the answers before the handshake is answered, at most 2 s. After that it goes on with a
  warning that names the replicas that did not answer, and each of them is told again every second until it answers,
  leaves the cluster or the last client goes.
- **The last client leaves.** Nobody is told. The next relay leads to a stop.
- **A stop gets lost.** The relays go on, and the next one asks again.
- **A stop arrives late.** Each statement carries a revision that rises whenever the hub gets its first client or loses
  its last one, and a sender keeps the newest. A statement also names the process it is meant for, and another process
  ignores it.
- **A replica leaves the cluster.** Both sides forget it.

A replica of a build without this is never asked to stop, because its relays name no sender, and it never asks, so it
gets every relay.

### One grain per adapter knows which replica holds its session

An adapter's session terminates on exactly one replica, and only that replica holds its socket. Which one it is, is the
state of one grain per workload instance (`IAdapterSessionGrain`): the replica, the start of its process, the session and
when it connected. The state is stored, so it survives the loss of the grain's own replica. It is written only when an
adapter connects or disconnects.

- **Connect.** The replica that accepted the session tells the grain. The newest session holds, and the replica that
  holds an older one is asked once to close it. When that request is lost, the older session ends when it misses its
  heartbeats. A session the grain hears of after a newer one is closed itself.
- **Disconnect.** The replica tells the grain that the session ended. The grain clears only the session that holds.
- **The grain or the database does not answer.** The session stays open, and the replica tells the grain again every 5 s
  until it succeeds.
- **The replica that holds the session is gone.** Its sessions count as ended as soon as the backend cluster no longer
  lists it as active, also when it comes back under the same name.

A session is *here*, *at* a named replica, *nowhere* or *not known yet*. The replica that holds the socket answers *here*
without asking the grain. *Not known yet* is the answer when the grain gives none within 2 s, for example right after its
replica was lost. No reader takes it for a lost session: the health gate pauses its clock and a plugin's devices stay as
they are.

After a crash of the replica on which the grain was active, commands to the adapter's devices can fail until Orleans has
declared that replica dead: usually for 10 to 20 seconds, also when the adapter itself is connected to another replica.

The grain says only where a session is. Its details, such as its last activity, are read from the replica that holds it,
and the list of all sessions is asked of every active replica.

A command for a session on another replica goes there as one request, and the answer carries the adapter's response. It
is sent once and stored nowhere. A replica that is gone gives no session, and one that does not answer gives a timeout:
the adapter may have carried the command out. The workloads side is in [workloads](workloads.md).

### A button press for the Matter bridge is a bus message the link de-duplicates

A button press of an exposed device seen by a replica the Matter bridge is not connected to is published on its own
channel, `matter_bridge_button_press`. The link keeps the last 10 s of fire keys and admits a press once. A press is
at-most-once on this transport.

## Configuration writes

Every replica keeps the configuration in memory. PostgreSQL holds the truth, a message on the
[hint bus](#the-hint-bus) says what changed, and a replica that missed one reads every group again as soon as it learns of that ([loss and reconcile](#the-hint-bus)).

**Groups.** The configuration is divided into groups (`ConfigGroup`): plugins, devices, access, helpers, automations,
Matter, egress, utility meters, home, indexes, sign-in, object storage, media plane, workloads, workflows, alerts,
deployments, deliveries, upkeep, references, geofences and the baby monitor. Each group is
one immutable state that a replica loads from the primary database and swaps as a whole. A read of equal rows
keeps the state it has. A group loads by itself, so two groups can be a moment apart. Code reads a group through
`IConfigView<TState>` ([constraint](constraints.md#configuration-is-read-from-the-state-in-memory)).

**Parts.** The Matter, access, automations, helpers, workflows, devices, plugins, alerts and baby monitor groups are
read in parts of one statement each, each with the entities it depends on. A reload that knows which entities changed
reads the parts that name them and keeps the rows of the other parts from the last load. It reads everything when it does
not know what changed, when a changed entity is named by no part, at the start, on a reconcile and after a failed load.

**Snapshots.** A load of more than one statement runs in one `repeatable read` transaction. A reload of one part, and a
load of the geofences, home, utility meters, egress, indexes, sign-in, object storage, media plane and deliveries groups,
is one statement and runs without one.

A full load is one snapshot. After a reload of one part, its rows can be newer than the parts that were kept, until the
next reload, so the code that builds a state tolerates a row whose partner is missing.

**Integration settings.** The rows of `IntegrationSettings` share a table. A tracked save of one reloads the Matter,
sign-in or media plane group only when the row has the key that group reads, so a stored value of a plugin reloads none.
A bulk or raw write names no row and reloads all three.

**A save.** Once a transaction that wrote configuration has committed, the replica that took it reloads the groups the
transaction touched, waits for that at most 5 seconds and sends the other replicas one message that names the groups and
the entities whose rows changed, and they reload them. The request is answered after that. The answer therefore holds on the replica that gave it, and the others follow
within moments. Nothing waits for them, so a client that reaches another replica right after a save can still read the
earlier state. The alerts, deployments, deliveries, upkeep and references groups are the exception: their reload and message run
beside the writer, which waits for neither.

**What follows a change.** Work that a change leads to (plugin types and instances, the Matter bridge's state,
the recheck of open admin connections, the redaction of new secrets) runs after the reload, on every replica and outside the
request. Work that fails is repeated after 1, 5 and 15 seconds and then every 60 seconds, until it succeeds or a newer
state replaces it.

**Clients.** The same change tells web clients what to read again
([the device hub](../reference/signalr.md#what-changed)). Each replica that saved or received it tells them after its own
reloads have ended, also the ones no writer waits for, and no save waits for that. The audience of each kind is that of
the REST read of the same data. A replica with no client of its own and no replica that listens does no more than check
for that. State of plugin instances that no table holds is told by the replica on which it changes. A replica that lost a
message, or saw another leave, tells its own clients `changesMissed` after its reconcile.

**When a load fails.** A load ends after 15 seconds. The replica keeps the last state it has and tries again every 5
seconds. After two failed loads in a row its [status report](#replica-status-and-alerting) lists the group, until the
next good load. The alert reconciler holds one `configuration.not_loaded` alert per group for as long as any replica
lists it, so a replica that loads the group does not close the alert of one that cannot
([alerts](../reference/alerts.md#replica-status-reports)). The reconciler does nothing while the replica it runs on has
never loaded the `Alerts` group. A replica that has never loaded a group still starts
and serves. What needs that group is answered with 503 until the first load succeeds, a guarded outgoing request is
refused, and background work waits.

**After a missed message.** A replica that misses a message works with its earlier state until the sender reaches it
again or leaves the cluster. Two changes are announced by nobody: one made directly in the database, past Reeve, and the
loss of committed writes in a database failover. A replica reads the database's state after them with the next change of
the group (of the same part, for a group read in parts) or at its restart. A replica that is cut off from the database keeps the last rights, plugins and settings it
loaded for as long as the cut lasts. It stays in the load balancer, and its clients are judged by that state. The other
replicas [declare it dead](#a-silo-cut-off-from-the-database) after 120 to 150 seconds: from then on it takes no part in the
cluster, and it restarts once it reaches the database again.

### Groups with special rules

**Resource indexes.** The `Indexes` group watches only the configuration columns of `integration.resource_indexes`. The sync
job writes the state columns (ETag, sync times, error, publisher key) on the same row. An update that touches only
other columns announces nothing, so a sync pass never causes a reload. A write to `api/resource-indexes` calls
`EnsureWritable()` first. A manual sync does not. The boot seed reads the rows through EF, because it runs before the first
load.

**OIDC settings.** The `SignIn` group holds the enabled flags and the providers with their decrypted client secrets, the
deployment client secret already laid over the provider it is bound to. Sign-in, callback, session refresh and the
administrator's identity link read it through `IOidcSettingsReader`. While the group has not loaded, the reader reads the
settings store with the same overlay.

- A change registers each decrypted secret for log redaction and drops the cached metadata document of a provider whose
  issuer or metadata address changed.
- The binding of the deployment secret to the sole provider is recorded by a boot step on every replica and by every save
  of the OIDC settings.
- `UpdateOidcAsync` calls `EnsureWritable()` after its permission check.

**Workflows.** The `Workflows` group holds, per workflow, what a start reads of its row (name, owner, current version,
import warnings, timeout, retry policy, run mode and limits) and whether it is switched off. It holds no definition, so
saving a draft reloads nothing. A published version never changes: a replica reads it from PostgreSQL the first time it
is asked for and keeps it, up to 1024 versions, after which it forgets them all. A draft is rewritten in place and is
read every time. The engine's store (`IWorkflowStore`) answers from the two, for a start, the host's start admission,
the activation of a run and the compiler alike. The library's kernel still reads mode and limits from the row when it
decides a run.

The other replicas see a change moments after the one that saved it:

- They can start the previous version, or a workflow that was just switched off, until they have loaded the change.
- A publish there judges a calling workflow against the signature its callee had before.
- A new workflow can be started on them at once: a workflow that a replica does not hold, or holds without a published
  version, is read from PostgreSQL. Until the change arrives the replica takes it as switched on, and leaves what
  is decided about its runs out of the run counts and the admission audit.
- A deleted workflow is not run: the run is refused when it is stored. This holds for the workflow that is started. A
  workflow that calls a deleted one can still be started for a moment.

**Trusted signing keys.** Every verification and an instance start's revoked-key rule
read `integration.trusted_signing_keys` on every call, so a trust or revoke reaches every replica on its next read. When
the deployment declares `Managed:TrustedKeys`, the list is answered from the validated configuration snapshot instead and
writes to it are refused. The `Upkeep` group holds the stored list for one reader only, the check below.

The [plugin upkeep](../reference/plugin-installs.md#the-plugin-upkeep) checks the installed signatures again when the hash
of the effective lists differs from the one of its last check (runtime setting `plugins` / `trusted_keys_revalidated`).
It reads that setting only when the lists differ from the ones it last saw recorded. A changed verdict is a change of the
aggregate `plugin_type`. Every replica judges an installed plugin by the recorded verdict.

**Managed home.** When the deployment manages the home (`Managed:Home`), the record comes from the managed file on every
replica and not from the group. A changed `TimeZoneId` reaches the next device-access check on each
replica as soon as it reloads the file.

**Alerts, deployments, deliveries and upkeep.** These groups hold what the periodic passes ask for, so that a pass over
an idle home sends no statement for it. `Alerts` holds the open and the active alerts and the next end of a snooze.
`Deployments` holds the deployed applications, their workload rows, the installed workload groups, the retained volumes
that are not reattached or purged, and the plugin pools. `Deliveries` says whether a row of the [delivery
outbox](../reference/alerts.md#outbox) is pending; it is a group of its own because it changes with every notification,
and a claim of rows changes nothing it reads. A deleted alert, plugin instance, user notification or user reloads it
too, because the database deletes their rows of the outbox with them. `Upkeep` says whether a plugin operation is open,
a grant is staged or a device setup is unfinished, and holds the workload updates that ended within the last hour and
the stored trusted keys. The work itself still reads and locks the tables. A raise that repeats an alert with the same
content changes nothing a group reads and causes no reload. The look-up of the deployed Matter bridge, a plugin's
command to its workload and its question whether that workload is connected read `Deployments` too, and fall back to the
tables for a workload row the state does not know yet. The fresh/stale label of a device and the wait for the adapters
after a start read `Deployments` without a second look at the tables. Other screens and the actions of a person read the
tables. The session-outage pass judges from the state and reads the tables once more before it marks a device offline.

**References.** The `References` group holds what the [device
follow-ups](../reference/automation-and-workflows.md#device-follow-ups) judge and no other group holds: the current
version and run policy of each workflow, the names of scenes, shared dashboards and automations, the device of each
scene action, when each shared dashboard was last changed, the holds of automations and the open findings of the
device model. Every replica asks for a run of the step after it has loaded a change of this group, of the devices,
helpers, automations or installed plugins, or of the home; the step joins the requests. The state of the devices keeps
the last name of a device that was removed while the replica runs, so that the alert about a held automation can name
it.

### Saves are announced after they commit

`ReeveDbContext`, `WorkflowDbContext` and the workload library's `WorkloadsDbContext` share one `ChangeInterceptor`. It
learns what a save or a statement writes from the change tracker, from the LINQ expression or from the call site, and
publishes it after the commit, and also after a save that failed or was cancelled, because the database may have
committed it ([constraint](constraints.md#configuration-writes-are-announced-from-the-statements-themselves)). One
message per commit carries the configuration groups and the changes by kind and id; caches and grains follow the latter.
A workflow write that joins a transaction of the primary context is announced by that transaction's commit. A write
service marks nothing.

Writes that change nothing anybody follows announce nothing, for example a device state a plugin reported without a
change of its capability descriptor.

## Business events

A business event tells other domains what an operation did ([when to raise one](constraints.md#what-follows-in-another-domain-is-a-business-event)).
A stored event is a row of `core.business_events`, written in the transaction of the operation.
`core.business_event_receipts` holds one row per event and domain that has handled it, written in the transaction of
that domain, so a second delivery writes nothing. Each domain is one grain, which handles one event at a time.

One [home singleton](constraints.md#exactly-one-in-the-home-is-a-home-singleton), the dispatcher, delivers the stored
events in the order they were raised and deletes an event once every following domain has a receipt. It does not poll.
It reads the table when it starts, when the replica that committed an event wakes it, when the set of replicas changes
and when the pause of a failed event ends. A wake that is not accepted is repeated.

An event a domain cannot handle is tried again after 1, 5, 15 and 60 seconds and then every 5 minutes, without end.
Later events are delivered meanwhile. After the third failure the alert
[`events.not_delivered`](../reference/alerts.md) names the event, the domain and the error.

When a replica dies, nothing stored is lost. The transaction of a domain that had not committed rolls back with its
receipt, and the dispatcher, on a remaining replica, delivers the event to the domains still missing. Actions waiting
for a commit are lost with the replica. A direct event has no row and no receipt; what does not arrive is logged and
not sent again.

## Requests between replicas

A request to another replica goes through `IReplicaRequests`, a call between the silos of the
[backend cluster](#the-backend-cluster) that names one replica
([constraint](constraints.md#a-request-to-another-replica-goes-through-a-port)). A replica's report, its log lines, its stop
([logs and restart](#logs-and-restart-ask-one-named-replica)) and the Matter bridge's pairing actions and resync, which go to
the replica the bridge is connected to, are asked this way. So does a replica say whether it has
[clients of a hub](#a-live-update-goes-only-to-replicas-with-clients).

**No request is a durable command.** Opening a Matter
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

### The discovered devices are one grain

`IDiscoveryCandidatesGrain`, with the key 0, holds the [discovery candidates](../reference/discovery.md#model) of the home.
The scan and every replica with adapter sessions hand it what they saw, and the list and the dismissal of the API go to
it. When a candidate was last seen, its expiry and its signal strength live only in its memory, so a sighting that changes
nothing sends no statement, however many devices there are. It stores a candidate that is new, changed or dismissed
before it counts, and deletes one that is gone.

An activation reads the stored rows once, and the details of as many as the limit allows; the first pass deletes the rest. A replica that dies takes the last-seen times along, and the
next scan brings them back. When an insert meets a row the grain does not know, because another activation or an earlier
release stored it, that sighting is reported as not saved and the grain ends; the next call starts it from the stored rows.

### A flow is one grain

A configuration, options, action or repair flow is one activation of the dialog grain (`IDialogGrain`) in the memory of
one replica, and nothing of it is stored. The replica a step arrives at takes the turn from the grain, runs the step itself
and saves the result, so no step is forwarded. The grain gives one turn at a time and takes it back when its bound passes,
which covers a replica that dies inside a step. A step that comes back after its turn or its flow ended is refused.

Ending the grain returns the flow's state to exactly one caller, so an abort, a finish and a timeout that race have one
winner: a finish creates, updates or repairs nothing unless it is the one that ended the flow. A flow nobody continues runs
out in the grain, which ends it the same way. When the replica that holds the grain stops, the flow is gone and nobody is
told.

A step of a pooled type opens a scope in the pool, calls it and closes it (see [plugins](plugins.md#flows-of-a-pooled-type)).
A step of a flow whose pool this replica has no client for fails as the call of an instance does: a configuration, options
or repair step answers a retry, and a start answers the pool's absence.

### A workflow run is driven by its grain

A run is driven by its [run grain](#the-workflow-run-grain), on the silo that holds the grain, whichever replica asked for
the start. Which pools its blocks are in does not choose that silo. The run opens a scope grain of each pool it needs and
calls it from there ([the block](plugins.md#a-block-reaches-its-pool-from-the-replica-that-runs-the-workflow)).

### Redescribe is a background step

A manual redescribe is a durable job in the device-model job store. The [step](#background-work) `device-redescribe` runs
it: it asks the plugin instance in its pool and applies the answer through the instance's event sink, which every replica
can build. No other replica is asked. A new job starts the step at once, and a retry when it is due. The other model jobs run
in `device-model-jobs`, so a plugin that answers slowly does not hold them up
([model jobs](device-model.md#model-jobs-and-retention)).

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

## Replica status and alerting

`IFleetReports` is the one reader of what the replicas say about themselves. It takes the active replicas of the backend
cluster, asks all of them in parallel for their report and returns one entry per replica:

- The report of the replica that asks is read in memory. With one replica nothing leaves the process.
- A replica has 4 s to answer, longer than the 2 s a report waits for a plugin whose health getter hangs. One that does not
  answer stays in the list without a report.
- A replica that is gone by then drops out of the list.
- Nothing is stored. The status page, the plugin health view, the camera ingest peers and the replica
  alerts each ask when they need the answer.

A report holds the plugin faults and plugin health, the instances waiting for a secret, the secret providers, the unresolved
references, the errors of the managed configuration, the faulted pool clients, the configuration groups that fail to load
and, on a replica that
serves the camera plane's ingest, its ingest address. A replica reads that address to leave a camera path on the replica that
registered it ([replicas share one path](camera-webrtc-signalling.md#replicas-share-one-path-per-camera)).

**A replica that dies** leaves the list when Orleans declares it dead, about 30 seconds after a crash. Until then its row on
the Cluster tab reads "Did not answer". No table, history or alert follows it: the container platform shows a container that
does not start, and its reason is the last line of that container's log.

**Alerts.** The alert reconciler runs every 30 s in the [health pass](../reference/alerts.md#the-health-pass), on one replica. It raises on conditions a report
shows and clears one only while every active replica has answered. An unknown condition clears nothing. A replica that has
left the list holds nothing. When the fleet cannot be read, the pass does nothing. The alert row keeps the original raise
time.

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
7. The host starts: it loads the configuration, and then the silo becomes active
   ([start and stop](#start-and-stop)).
8. The other hosted services start one at a time, the web server among them, so HTTP opens only on a replica whose silo is
   active.

`Hosting:StartupTimeoutSeconds` (300 s, range 30 to 3600) bounds steps 7 and 8. Steps 2 to 6 are outside it, and the chart's startup probe covers all of them. A start that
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

`LiveBackends` reads the other backends from the membership table of the backend cluster: every row that is not dead,
does not carry this replica's id and has a heartbeat younger than 110 seconds on the database clock, which leaves a silo
room to [write again after a short outage](#a-silo-cut-off-from-the-database). On a database that a release before 1.6.0
still uses, a replica that holds a valid lease in `reeve_cluster.member` counts too. The two minutes of the start check
are 10 seconds more, so they outlive the row of a predecessor that crashed, and a restart never needs a hand. The host
that wrote the heartbeat and the database have to agree on the time, as they do for Orleans itself.

The start check asks nothing when there is nothing to migrate, so a database that is up to date never keeps a replica from
starting. It does not compare builds, because replicas of two builds over one schema may serve side by side
([upgrades](#upgrades)). It does not catch an old replica that starts in the seconds between the check and the new silo; that
replica logs errors until it is replaced.

The installer of the cluster store reads the same list and refuses to change the store's tables while another backend runs.
The version of the store is the hash of its scripts plus a revision, so a new Orleans package with unchanged scripts leaves
the store as it is.

### Liveness and readiness

`/health/live` answers while the process answers. `/health/ready` answers 200 once the host has started, which includes an
active silo, and until it begins to stop. PostgreSQL,
discovery and the read replica are shown as degraded in `/health/details` and never take a replica out of rotation: they fail
for every replica at once, and a request then gets a clear error instead of no backend
([constraint](constraints.md#readiness-says-that-the-replica-has-started)).

### The stop budget

`Hosting:ShutdownTimeoutSeconds` is the one budget of a stop, 45 s by default. Hosted services stop in reverse registration
order. The wait for the running blocks comes first, up to 20 s ([stop](#the-workflow-run-grain)). The web server
then lets the requests that are still running finish. The backend cluster's silo stops last, after every hosted
service, and may take 30 s. What still runs when the budget is spent, a very large upload for example, is cut off.

The chart and the Compose files set 45 s. Compose kills the process at 55 s, and the chart at 60 s, which includes a 5 s
preStop sleep. A values file whose grace period leaves no room after the sleep and the timeout does not render. A request that stays open
without a bound ends on host stop
([constraint](constraints.md#a-request-that-stays-open-ends-when-the-host-stops)).

## Timings

The timings of the backend cluster are constants, the same on every replica
([start and stop](#start-and-stop)). A release that changes them ships a migration, an empty one if it needs no other
([constraint](constraints.md#a-message-between-replicas-stays-additive)).

| Option | Value | What it bounds |
|---|---|---|
| `Hosting:ShutdownTimeoutSeconds`, grace period | 45 s, 60 s (chart, a 5 s preStop sleep included); 45 s, 55 s (Compose) | The whole stop, and when the orchestrator kills what is left |

A proxy in front of a replica that reads for less than 120 s cuts a plugin install with an inline pull, a bundle import or a
blueprint install.

## Load balancing without affinity

Nothing pins a client to a replica ([constraint](constraints.md#transport-and-proxies)).

**Real-time hub.** State pushes, availability and device events reach clients over one hub authenticated by the session
cookie the REST API uses, never a bearer token. Clients open the WebSocket without the SignalR `/negotiate` call, so a
connection is one request any replica can take. The server offers the WebSocket transport only. A route that drops
WebSocket upgrades gets no realtime, and nothing falls back to long polling or server-sent events.

- Every connection joins its user's group (`user_{userId}`). Each push goes to the groups of the users who may see the
  device, read from the `access` state at broadcast time. `RelayHubLifetimeManager` sends it to the local connections and then
  once over the bus, and every other replica hands it to its own connections.
- A replica that has not loaded the `access` state sends nothing.
- Alert pushes carry only the id and go to the view-permission group (or to the users who may see the subject).
- A client that left its group to mute the stream leaves it again after each reconnect, and anything pushed while the
  socket was down is re-read by the clients ([clients](clients.md), [SignalR reference](../reference/signalr.md)).

**Any replica answers for an installed type.** Whether a plugin type is installed is read from its installation record,
and every replica keeps its registry in step with the records. A replica asked for a type it does not know reads the
records before it answers. Starting, resuming and submitting a flow resolve the type the same way; for a type whose record
the replica refuses they answer `503 PLUGIN_TYPE_NOT_LOADED`, leaving the flow as it was. Every replica applies every enabled instance: an instance runs in its pool and every replica holds a proxy for it ([every replica runs the instances of a pool](plugins.md#every-replica-runs-the-instances-of-a-pool)). Creates, deletes, enables and disables reach each
replica as a change of the plugin configuration. See [plugins](plugins.md).

**Balancer resend rules.** The chart's ingress and the Compose balancer give a replica 2 s to accept a connection and then
try the next one. After a connection error or a `503` they resend an idempotent request, up to three tries, never more
than 5 s after it arrived and never after a read timeout ([constraint](constraints.md#transport-and-proxies)). A request that timed out may have committed.

The balancer matches the status alone, so it may resend a `PUT` or `DELETE` that was answered 503. What those handlers do
must be idempotent. The Compose balancer counts only connect errors and timeouts, so it does not take a replica out of
rotation for a `503`.

**The frontend re-resolves the backend.** The frontend image proxies `/api/` and `/hubs/` to an
upstream whose one server, `REEVE_BACKEND_UPSTREAM`, is re-resolved through every nameserver in the container's
`/etc/resolv.conf` (`valid=5s`). A name in `proxy_pass` is otherwise resolved once at start, so a backend recreated on
another address would answer 502 until the frontend restarts
([constraint](constraints.md#web-and-mobile-client-rules)). Unless the nameserver answers the short name,
`REEVE_BACKEND_UPSTREAM` must be fully qualified. The chart sets it from `clusterDomain`. An operator's own
`default.conf` is served untouched and resolves once at start.

## A plugin update across the replicas

The leader of the workloads library walks an update. Its host stage, `stage.host.plugin-roll`, commits the candidate of the
open operation on the installation record, the grant and the consent and is then done
([constraint](constraints.md#the-commit-of-a-plugin-version)). It asks no replica for anything and keeps no position. The
superseded artifacts in the shared store are pruned after the commit. What the operation stores meanwhile is in [the
states of an install and an update](../reference/plugin-installs.md#the-states-of-an-install-and-an-update).

Every replica takes the version from the installation record. It leaves the type alone while the update is open and
applies the committed version once the update has ended. A version
that does not load is that replica's plugin fault; it neither reopens the update nor stops another replica.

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
the status page counts the builds of the active replicas. The [plugin pools' update](applications.md) waits while they differ.

## Advisory locks

The start (the check, the migrations, the seeds and the cluster store) and each workflow sweep take a Postgres session
advisory lock on an unpooled connection of its own (`SessionLocks`), held for that step only
([constraint](constraints.md#advisory-locks)). Closing the connection
frees the lock, while a pooled connector would return to the pool still holding it. The advisory key of a lock name is derived
with a stable scheme shared by every build, so builds exclude each other.

A start waits for its lock as long as another process holds it, logs that every 30 s, and never runs the step without it. The
connection of the lock asks PostgreSQL for short TCP keepalives (15 s idle, then 3 probes 5 s apart), so the server drops the
session of a node that died with the lock after about 30 s. Behind a proxy that answers keepalives itself, a person ends the
dead session in PostgreSQL. The lock needs a database session that belongs to its client, so a pooler in front of PostgreSQL
runs in session mode.

Transaction-scoped advisory keys serialise short critical sections across replicas: creating the first data-protection key,
helper dependency-graph writes, workflow creation across the demo seeder and configuration import, and every writer of the
workload-gateway URLs. Advisory locks go through the shared package ([constraint](constraints.md#advisory-locks)).

## Related

- [Running multiple replicas](../operations/running-multiple-replicas.md): scaling out, status and restart.
- [Upgrading](../operations/upgrading.md): the full stop.
- [Workloads](workloads.md): sidecar sessions, the gateway and workload commands.
- [Data](data.md): the database, migrations and boot.
- [Plugins](plugins.md): install, activation and the type registry.
- [Clients](clients.md): reconnect behaviour of the web application and the companion.
