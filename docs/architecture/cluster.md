# Multi-replica cluster

Reeve runs active-active. Every backend replica serves requests and answers for every installed type; a native plugin
instance runs at the host of its pool and a WASM instance on every replica. One PostgreSQL database decides ownership,
liveness and held slots. One Redis carries hints and short-lived coordination that is safe to lose. A single replica is
a fleet of one and runs the same code paths.

The shared rules are in [constraints](constraints.md#concurrency-and-multi-replica-operation). Operator procedures
(scaling out, removing a replica, skips, floors) are in
[running multiple replicas](../operations/running-multiple-replicas.md).

```text
            clients (web app, companion)
                      |
          balancer / ingress (no affinity)
          /           |            \
    replica r1    replica r2    replica r3     each: every plugin, every hub, an applier
          \           |            /
   PostgreSQL: members and leases, owned units, held slots, change log,
               status sections, command rows, boot state, roll turns
   Redis:      hint bus, member-ask transport, window claims, SignalR backplane,
               sessions and sign-in flow stores, rate-limit counters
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

`Coordination:Clustered` (unset means off) turns on only the coordination a fleet needs beside the library: the Matter
bridge's live-state relay, the plugin roll's census, observation replication's default and a few defaults that follow.
Owned work, held mutexes, fire de-duplication, the host-build check, requests between replicas and configuration writes
run through the library at every replica count.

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
"running".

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
triggers only: a trigger of a pooled type is armed at the replica that holds the pool's session), the OAuth token
refresh, the Matter bridge link, the workflow journal reconcile, the helper time tick, the baby monitor evaluator, the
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
They take `BootLock`, a PostgreSQL session lock on its own connection, bounded at 60 attempts 2 s apart with an unguarded
fallback ([constraint](constraints.md#advisory-locks)). Without the fallback a slow first boot would become a crash loop.

### Each at-most-once use names its store and its outage policy

| Use | Primitive | When the store does not answer |
|---|---|---|
| Fire de-duplication, trigger cooldowns, the baby monitor's sound and test-alert claims | Redis claim, `Grant` policy (`WindowClaim`) | Admits: each replica that sees the event runs it, and a cooldown admits |
| Workflow run slots (`Parallel`, `Queued`), camera viewer and event-media slots | PostgreSQL held slot | Admits |
| OIDC refresh lease | PostgreSQL held slot, limit one | Refuses |
| Host slot of a pool (`plugin-pool-host:{poolId}`) | PostgreSQL held slot, limit one, id this backend's replica id joined with the pool process's replica id | Refuses a new admission (`host_slot_unknown`); a session already admitted stays, its renewal is tried again and the outage is a Warning once; after an outage longer than the slot's time to live the first renewal once the database answers ends the session and the pool dials again. A fence ends the session at the abort of its connection |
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

The client secret an instance's plugin set lives in the process of the pool's host. When another backend hosts the pool, the
unit's owner reads the refresh context from the host by a [forward](#requests-between-replicas) of the host-side target
`plugin.oauth.refresh-context.read` before the `EnsureOwner()` check, with the call deadline (`PoolDeadlines.Call`), and
continues as it does for a context it holds. Anything but an answer that carries a context ends that pass for that instance
with the warning "No OAuth refresh context known", never in a refresh failure, so the count that flags an instance for
re-authorisation does not move: the host is away or not known, the forward was not delivered, it ended unconfirmed, or the
host holds no context.

## The hint bus

`IClusterBus` is one Redis pub/sub bus for every cross-replica hint. A broker fault never fails a caller. Publishes are best
effort, and each channel has a database-authoritative backstop.

| Hint | Backstop |
|---|---|
| Workload command nudge and completion | The caller's database poll of the command row |
| Workload reconcile request | The leader's periodic drift pass |
| Workload settings changed | The settings cache's short time to live and its reload on reconnect |
| Hub credential revoked | Periodic authoritative credential revalidation |
| Device ingest view changed | The view's absolute time to live |
| Gateway presence events | The shared presence store |
| Session frame nudge (`reauth`) | The next sweep |
| Device-history sweep requested, observation appended | The owner's or reader's own timer |
| Pooled feed states (`pooled_feed_states`) | The stored current state the plugin reads through `IDeviceReadAccess`, and the source's next change |

Channel names (including `workload_module_swap_ack`) are wire names. They are append-only and never renamed outside a
full-stop release ([frozen names](constraints.md#a-frozen-name-is-renamed-only-by-a-full-stop-release)), or a mixed-build
fleet silently drops every hint. Each message carries the sender's replica id and a schema version. A receiver skips its own
origin and tolerates payload changes, which the
[overlap rule](constraints.md#a-change-is-measured-against-every-build-in-the-window) keeps additive.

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
| `SendWithoutRosterAsync` | A process, no roster read | Callbacks to the process that forwarded a pool call |
| `SendToReplicaAsync` | A replica id, no process check | Replica logs, the recovery restart, the redescribe walk, a plugin's holder call |
| `ListLivePeersAsync` | The running peers | Peer lookups |

A request for a unit kind's holder (the Matter link's verbs and its holder question) goes over the library's keyed ask to
the `matter-bridge-link` unit instead.

A request for whoever owns a keyed resource's key goes through `IOwnerRouter` and not the relay. The pool forwards and
the flow starts of a pooled type use it, keyed by [the pool's host key](plugins.md#which-replica-hosts-a-pool)
(`plugin-pool-host`, the pool id). The router seals the request as the relay does, with no process, refuses one that
does not fit before it sends it, and asks the library's keyed ask with three bounds: the answer budget plus its 2 s
ask share, a take bound and an owner wait. The owner's member dispatcher answers it: the dispatcher is registered as the
ask handler of every keyed kind the router sends to. The library resolves the owner from its owned row in PostgreSQL,
not from status reports, and asks again once when the owner it asked declines because its tenure ended. The owner wait
counts the polls for an owner, so a key no replica holds ends after it and not at the failover bound.

The router answers one of three results, and every caller maps them in one place:

| Result | Meaning | From |
|---|---|---|
| `Ran` | The owner ran the request; the answer is its reply | An answer that opened with `ok` |
| `NotRun` | Nothing ran, safe to send again: `NoOwner` (no replica owns the key within the owner wait), `NotTaken` (nobody took it within the take bound, or the owner was stopping or had no handler for the kind) or `TooLarge` (the sealed request does not fit) | The library's `NoOwner` and `NotTaken`, a `busy` or `gone` answer, the size check |
| `Unconfirmed` | It may have run: `NoAnswer` (taken and not answered in time, or the owner lost the key after it took it) or `Fault` (an answer that carries a transport error, does not open or names another status) | The library's `TakenUnanswered` and `OwnerLost`, a faulted answer |

The router retries nothing. A forward that cannot read the owner's row because PostgreSQL is unreachable ends as the
library ends it, never from a report.

A request the router delivered runs under the owner's tenure of the key. When that tenure stops while the request runs,
because the owner is fenced, the handler's token is cancelled, which cancels the pool call it makes, and the sender gets
`Unconfirmed`: the call may have run. A fenced owner takes no new request for the key; the request finds no other owner
and ends `NotRun`. A graceful stop does not cut a request this way: the member-ask dispatcher stops before the library
releases the tenures and lets the requests it took finish ([shutdown order](#start-up-and-shutdown)).

**Sealed.** Every request and answer is a format byte followed by JSON sealed with ASP.NET Data Protection (purpose
`Reeve.ReplicaRequestRelay`, one sub-purpose per direction) on the key ring the replicas share. The library keeps both
directions in Redis in plain text, and a flow submit carries raw form answers and the user id; an OAuth refresh-context read
carries the instance's client secret in the answer. A handler's exception and a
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

### Flow starts of a pooled type run at the host of its pool

A flow of a plugin type that runs in a pool is owned by the process that hosts the pool. A start that arrives at another
replica is relayed whole to that process, before anything is written, as `configflow.start` (configuration, options and
action) or `repairflow.start` (repair), and runs there through the same code the host runs for a start of its own. The
flow's owner is the host process, so every later submit, the end and the expiry already route to it, and the
hosting replica needs no forward in its pool calls.

- Where a start runs is decided before it runs: here, or at the owner of the pool's host key. A start of a type
  assigned to a pool this replica does not hold, and an action start of an instance that does not run here, goes to the
  owner of the host key of the type's pool through `IOwnerRouter`. A pool whose key no replica owns within 2 s answers
  503 `not_pool_host`.
- The caller is rebuilt as a submit's is, the permission set is read again from the database or the token, and the
  integrations permission (configuration, options, action) or the right to act on the alert's kind (repair) is checked at
  the host. The sender has already checked both. A fenced host does not serve the pool's host key, so the start finds no
  owner and answers 503 `not_pool_host`, or `FLOW_OWNER_BUSY` when it was delivered before the fence; a host never relays
  a start again.
- The sender waits the type's catch-up timeout plus the 30 s pool call plus a margin of 10 s for a configuration or an
  options start, and the pool call plus the margin for an action and a repair start. The host has 5 s to take it.
- A host that did not take the start answers 503 `FLOW_OWNER_BUSY`. A host that took it and did not answer in time gives
  504 `FLOW_OWNER_NO_ANSWER`: the flow may have been started, and a configuration, options or action flow then holds one
  of the user's active flow slots until it expires, while a repair flow ends by itself 15 minutes after its last use. A
  host that failed answers 500. A start that does not fit the relay is not sent and answers 413. A relayed answer is the host's
  answer unchanged, except that a 503 for a type that is not loaded carries no `Retry-After` header. Nothing is retried.
- The five flow kinds (`configflow.start`, `configflow.submit`, `configflow.end`, `repairflow.start`, `repairflow.submit`) are
  ungated Ask kinds: a build without the handler answers `NotTaken`, so the sender answers 503 `FLOW_OWNER_BUSY`. The
  relay handlers, start and submit alike, are registered by one hosted service and are not behind the safe-mode fence of
  the HTTP pipeline; only a fenced replica refuses them.
- A start that the sender placed here and a race that then finds the instance at another host can still write an action
  flow at the sender. Its first submit ends it with the text that says to start it again.
- A flow whose owner is no longer the host of its pool is not moved. At its next submit, where a host is known and it
  is not the flow's owner, the answer ends the flow with an error that says to start it again. Where no host is known the
  submit answers a retry with the refusal's text. The end hook that cannot reach the pool stays a warning.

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

A plugin that runs in a pool reaches step 1 through its pool. A pooled copy that itself owns the resource runs the
call in its own pool, without a round trip, and the plugin's exception comes back unchanged. Otherwise the pool sends
the call to its backend as `host.holder.command`, `host.holder.typed-command` or `host.holder.resync` with a 45 s
deadline and no lane, and from there the call goes through the steps above. On the holder, a pooled instance runs
the call in its pool with the forwarded mark in the request, so a holder call made inside it is refused in the pool
without a host call and answers `forwarded-again`. A deadline that passes in the pool is an unconfirmed call. The
backend of a pooled instance holds the lease for it, and releases it only when its pool cannot be acting on it
([the pooled lease](plugins.md#a-pooled-plugin-holds-its-connection-lease-through-the-backend)).

A call that did not run (no holder, a failed lookup, not taken, `not-holder`, `unreadable`) throws
`PluginHolderUnavailableException`. An unanswered call, an answer this build cannot read or a relay failure throws
`PluginHolderCallUnconfirmedException`, a `TimeoutException`, because the holder may have run it. Nothing waits for a new
holder.

The answer budget is `Workloads:Gateway:CommandTimeoutSeconds`, capped at `Cluster:ActionTimeBudget` minus the relay's 2 s
ask share. The take budget is at most 5 s of that. An action budget below 3 s is refused at start.

### A call for a pooled instance goes to the host of its pool

A replica that does not host a pool sends a call for a running instance of that pool to the host as the request kind
`plugin.pool-forward`, through `IOwnerRouter` to the owner of the pool's host key. The sender knows the instance, its
pool, the pool replica and the incarnation from the status reports ([remote instances](plugins.md#the-instances-of-a-pool-another-backend-hosts)),
and the key's owner in PostgreSQL decides where the call goes. The host's checks of the pool replica and the incarnation
refuse a call built from a report older than the pool's current session. The request carries
the sender's build, the pool, the pool replica, the instance, its incarnation, the target, the body and the caller's
deadline at send time, rounded up to whole milliseconds. A call without a positive, finite deadline is refused at the
sender. The host answers in this order, and the first that applies ends the check:

| Answer | Meaning | The sender's exception code |
|---|---|---|
| `build_mismatch` | The sender's build is not the host's | `build_mismatch` |
| `refused` | The target is not one the host forwards | `forward_refused` |
| `not-host` | No live session of that pool replica here | `not-host` |
| `host_fenced` | This replica's eligibility is off (a fenced host serves no key, so this answers only a request delivered just before the fence) | `host_fenced` |
| `gone` | The instance or its incarnation does not run here | `gone` |
| `not-host` | The instance runs here, but not bound to that pool replica, or it is not a pooled instance | `not-host` |
| `not-admitted` | It runs, but the host does not admit calls to it now, or the call is the plugin's HTTP endpoint and the instance holds no HTTP-endpoints grant | `not-admitted` |
| `ok` | The pool answered; the body is its answer | |
| `failed` | The pool's call failed; the answer carries its code, message and data | the pool's code |
| `forward_too_large` | The answer would not fit the relay | `forward_too_large` |
| `unreadable` | The host could not read the request, or its deadline was not positive; nothing ran | `forward_not_taken` |

The targets the host forwards are the instance calls of a running plugin: device commands and resync, redescribe, notification
sinks, peer calls, views, the menu, diagnostics, source removal, discovery, onboarding, the HTTP endpoint, the camera
reads and the camera's WebRTC, the start and end of an action, and the telemetry, discovery and data frames of an adapter
session that terminates at another backend. Lifecycle calls, health, observation, checkpoints and drain are not forwarded,
and neither is anything at type level, which has [its own forward](#a-call-for-a-type-of-a-pool-another-backend-hosts). The host replays the call through the pool
session with the caller's own deadline, and a cancelled ask cancels the pool call. The open, the send and the close of a
camera's WebRTC session are the exception: the host runs them itself, as it runs them for its own viewers, and the
signals the plugin raises come back as [callbacks](#a-webrtc-session-for-a-viewer-at-another-backend). Two more targets are
run by the host itself and are not pool calls: `plugin.oauth.refresh-context.read` (the body names the instance; the answer
is an object that holds the refresh context or none) and `plugin.instance.reload` (the body names the actor; the host runs
the service's reload of that instance here only, under that user, and answers its response with the host's replica id).
A third, `plugin.instance.reload-preview.read` (the body names the instance; the answer carries the loaded and the pending
build the host holds for it), only reads at the host and serves the preview of a reload. A replica that cannot get an
answer shows the two builds as unknown. Each registers as its own set of host-side targets, a target name two sets answer
stops the backend at startup, and the host asks a host-side target to stop at the deadline the sender carried and answers
`deadline_exceeded` when it does; the ask does not guarantee an answer at the deadline, because a target answers when it
has stopped. The reload is the exception: the host does not stop it at the deadline, and it runs to its end under the
host's stopping token. A target the host runs
itself answers every failure as `failed` with the code the sender maps back to the same exception, and an exception it
cannot name as `forward_failed`. The reload answers `gone` when the instance does not run on the host, and one of five codes
for the answers a local reload gives: `reload_not_found`, `reload_deleting`, `reload_forbidden`, `reload_not_running`, and
`reload_refused` for any `InvalidOperationException` that is not a database fault, before or after the stop, with its text,
which answers 409 exactly as a local reload does; it is also the answer to a second forwarded reload of an instance that is
already reloading at the host, including while the first holds the instance stopped. The host does not place a reload by
the incarnation the sender saw: the reload target itself answers, in order, `reload_refused` for an instance already
reloading, `gone` for one that does not run, then `not-host` and `not-admitted` as for any forwarded call, so a forwarded
reload is not pinned to an incarnation. The sender throws the matching exception, and a code a nothing-ran outcome gave ends as a
refused forward. The reload's answer carries `reloadCompletedAtUtc`, taken at the host after the reload returns, besides
`reloadedAtUtc`, which is taken before the stop. The member is added to an answer that refuses unknown members: the
host-side reload wire is private, and both ends of a relay are checked by `build_mismatch` first. The reload dialog
compares the host's `reloadCompletedAtUtc` with the `reportedAtUtc` of the health it reads, and a report published
before the reload ended neither confirms nor fails it; the filter assumes the replicas' clocks agree to well under the
dialog's one-second poll. A host that loses the pool while it reloads answers `gone` after it has written the `requested` and
`failed` audit entries. A Redis outage, a lost optimistic race or a data error at the host ends as a 500 for a forwarded
reload, where a local reload answers 503, 409 or 400/422.

The router's results end the call at the sender as follows. A pool whose host key no replica owns within 2 s ends
`not_pool_host`, which counts as nothing ran. A request nobody took ends `forward_not_taken`: nothing ran, because the
host could not read the request, is stopping, runs another build without the handler, or has its 64 inbound slots full.
A request taken and never answered ends in a `TimeoutException`, "forward unconfirmed": the call may have run. A request
the host could not answer ends `forward_failed`. The forward retries nothing.

The answer budget is the call's own deadline plus the router's 2 s ask share, the host's take bound is the smaller of
that and 5 s, and the wait for the key's owner is 2 s. A forwarded call costs more time than the same call on the host, so a caller's own timeout, such as alert
delivery's 30 s, fires earlier than it would locally. The host's 64 inbound slots are shared by every request kind: a forward
that stays open (a commission, an endpoint request, a view build) holds one, and while all are held the flow submits, holder
calls, redescribes, recovery restarts and replica logs sent to that host end as not taken. A forwarded reload of an instance
holds one for as long as the host takes to reload the instance. The sender waits `PoolForwardBudget.Reload`, 90 s, for the
answer and then ends in "forward unconfirmed"; the host finishes the reload anyway and the instance's state shows the result.
The 90 s is a waiting bound and not a sum of stages, because the wait in the instance's queue and the evacuation of
sessions are not bounded on the host either. The targets the host runs itself (the WebRTC session, the reload, the OAuth
read and the reload preview) are not pool calls; the OAuth read and the preview carry the call deadline of 30 s. The wait
is below the 120 s read timeout of the proxies the product ships; a proxy of the operator's own has to allow at least 100 s
on the reload route and on the assignment route (`PUT /api/plugins/pools/{id}/types/{pluginTypeId}`, whose forward waits
`PoolForwardBudget.Assign`, 90 s, and ends in `assignment_unconfirmed`), or the person sees the proxy's 504 while the host
finishes: for an assignment that 504 has no `errorCode` and the host may still write, so the operator reads the pool list. The host takes one forwarded
reload of an instance at a time: a second one that arrives while the first runs is refused with `reload_refused`, so a
retry does not hold another inbound slot. A reload that hangs at the host refuses every later reload of that instance
until it ends or the host restarts.

A forwarded call carries less than the same call on the host. A local call may be 1 MiB after one layer of JSON (the pool
frame); a forwarded call is the body inside the forward's JSON inside the relay envelope, and the sealed result has to fit
1 MiB. A plain ASCII body of 512 KiB (the endpoint's own limit) seals to 524,965 bytes. The forward's own JSON is written with relaxed escaping too, so a non-ASCII character costs its UTF-8 bytes and not a six-byte escape. A body of characters that JSON
escapes takes more: 512 KiB of quotation marks or control characters is over the limit, locally and forwarded. A request that
does not fit is refused at the sender as `forward_too_large`, and an answer that does not fit, a failure answer included, is answered `forward_too_large`. A JSON null answer from the pool is a `malformed_response` failure, as it is for a call on the host.

An adapter frame forwarded to the host carries less than the same frame that arrives at the host, and the host admits it
only like any other call: an instance the host does not admit (its pinned generation does not admit it) answers
`not-admitted`, and a frame that cannot be forwarded is dropped, never retried or buffered. The gateway accepts a message
of up to 1 MiB. A frame whose payload is plain text forwards up to a payload within about 1 KiB of that limit. A frame
whose JSON text is mostly quotation marks (a long array of short strings) forwards up to about 400,000 characters, 40 %
of the limit, because each quotation mark is escaped once in the call and again in the relay envelope. A frame that does
not fit ends as `forward_too_large` and is dropped with the sink's rate-limited error.

A configuration write a pooled plugin makes during a forwarded call is not acknowledged before the call's answer, as it is not
for a call on the host ([the rule](constraints.md#a-configuration-write-is-answered-once-every-serving-replica-has-applied-it)).

### A call for a type of a pool another backend hosts

A call that belongs to a plugin type and not to a running instance goes to the host of the type's pool as the request
kind `plugin.pool-type-forward`, through `IOwnerRouter` to the owner of the pool's host key. The sender needs nothing
but the pool the type is assigned to, which it reads from the committed assignment, so no status report is involved:
right after a pool moves the call reaches the new host. A pool whose key no replica owns within 2 s ends as
`not_pool_host`. The request carries the sender's build, the pool, the pool replica, the plugin type, the operation, the body,
the caller's deadline at send time and, for a block, the forwarding process, a call id and the run the block executes in:
the run's owner, its execution id and the script trigger chain, outermost workflow last. The host trusts the run as it
trusts the actor of `pool.assign`, because the forward is a channel between peer backends of one build; it refuses a
block forward without a run as `malformed_request`. It is the answer of the instance
forward that comes back, with the statuses `ok`, `failed`, `refused`, `not-host`, `host_fenced`, `build_mismatch`,
`forward_too_large` and `unreadable`. The host answers in this order, and the first that applies ends the check:
`build_mismatch`; `refused` for an operation outside its table; `not-host` when it does not publish a live session of
that pool (the pool replica field is written empty and not read);
`host_fenced`; then it runs the operation and answers `ok` with the body, or `failed` with the code, message and data of
the failure. The operations are `block.execute`, `alert.deliver` and `pool.assign`. The body of `pool.assign` is the acting user's id
and the caller (`Actor` or `System`) and its answer is an empty object; the host runs the assignment of the type to its
pool under that user, within 90 s, and never forwards it again. The host stops an operation at the deadline the forward carried and answers `deadline_exceeded` when it
does. A `failed` answer is turned back into the failure the pool call would have been, at the sender, by the rules of a local
call.

The type forward changes nothing of the instance forward: its payloads, its target table and its statuses stay as they are.
It uses the instance forward's parts: the writer, the exact size of an answer, the router, the budget arithmetic (the
call's deadline plus the router's ask share, the host's take bound the smaller of that and 5 s, an owner wait of 2 s)
and the switch over the router's results. A request nobody took ends `forward_not_taken`, a request taken and never
answered ends in "forward unconfirmed" and may have run, a request or an answer that does not fit the relay ends as too
large, and the text says which of the two it was. Nothing is retried. The texts of a type forward name the pool, never an instance
or a replica.

The call runs at the host as a whole, with services the host builds. Nothing of a type scope is split between two backends,
and the only thing that crosses back during a call is the reveal of a block's secret input, which rides
`plugin.pool-callback` ([the block](plugins.md#a-block-of-a-type-whose-pool-another-backend-hosts)). A script host call
of a forwarded block is served at the host as the carried run's owner, and a workflow the script triggers starts at the
host ([the script host](plugins.md#a-script-block-of-a-pooled-type-reaches-the-host-as-the-runs-owner)). The forward holds one
of the host's 64 inbound slots while it runs, as an instance forward does. Like the other pool forwards, `plugin.pool-type-forward`
is an ungated Ask kind: a build without its handler answers `NotTaken`, and the sender ends `forward_not_taken`.

### A workflow run starts at the host of its pools

A run whose pooled blocks all belong to pools another backend hosts is started at that backend, so its block calls are
local there instead of one `plugin.pool-type-forward` per block. Two starts are placed this way: the run of a trigger
fire and a debug run. A workflow started by a script, a run started through the library's `/execute` endpoint, a run
resumed after a restart and a sub-workflow (which runs in its parent's process) start where they are asked.

- Where a run starts is decided before admission, from the workflow's current version and every workflow it calls,
  followed through their current versions. Each block type that belongs to a pooled plugin type names the pool its type
  is assigned to in the committed assignment. A run with no pooled block, or with a block of a pool this replica hosts,
  or on a backend that is not clustered, starts here. Otherwise it goes whole to the owner of the host key of the first
  of its pools in ordinal order, with the list of every pool it names. The sender cannot know whether those pools share
  one host; the host can.
- The placement is a forecast. Each block call still reads where its type is placed when it runs and forwards the call
  when that is another backend ([the type forward](#a-call-for-a-type-of-a-pool-another-backend-hosts)). A type that moves
  to another pool while the run is going, a run whose pools have several hosts and a run that started here because the
  host did not take it all end correctly, through the per-block forward.
- A fire start is the request kind `workflow.fire-start`, a debug start `workflow.debug-start`. Both go through
  `IOwnerRouter` with an answer bound of 30 s, a take bound of 5 s and the host key's owner wait of 2 s. The host checks,
  in order: that it can read the request (`unreadable`), that it is not fenced (`fenced`), that it publishes a live
  session of every pool the request names (`not-host`) and, for a fire, that one of its run workers is free to start
  it now (`busy`). A host whose workers are all taken declines rather than queue the start, so two replicas whose runs
  each start at the other never hold their workers waiting on each other, and the start then runs where it was asked.
  A request that fails a check is declined and nothing ran.
- A fire start runs on the host's trigger run lane through the same start the host uses for a fire of its own, and the
  host answers once admission has decided (admitted, queued, refused or failed). The sender holds the fire's admission
  ordering ticket until that answer, so the order of one automation's fires stays best effort across the move, bounded
  as on one replica by `AdmissionOrderWaitSeconds` ([the order](automation.md#a-fire-queues-its-run-and-never-runs-it-on-the-thread-that-fired)).
  The host takes the start only onto a free worker, so it starts as soon after the sender's match check as a local start
  does. A debug start re-reads
  the caller as a forwarded flow start does, checks the automations permission and the session's owner at the host, and
  answers with the response the host gave: status, body, content type and `Retry-After` are relayed unchanged.
- A start the host declined or did not take (no owner within 2 s, not taken, too large) starts here. A start the host
  took and did not answer is not started here, because it may have run at the host: a fire is logged at warning and a
  debug start answers 504 with a text that says the run may have started. Nothing is retried.
- Both kinds are ungated Ask kinds: a build without the handler answers `NotTaken`, and the sender starts the run itself.
  The handlers are not behind the safe-mode fence of the HTTP pipeline; only a fenced replica declines them.
- A failure to read the placement itself (the workflow's versions in PostgreSQL) ends the start without running it: a fire
  is logged as a failed run, and a debug start answers 500. It is not started here on a guess.
- The caller of a forwarded debug start is installed as the request's principal at the host for the length of the start,
  so a personal access token's scope bounds every permission the start reads (automations, scripting) as it does for a
  start at the replica the token reached.

### A WebRTC session for a viewer at another backend

A viewer's signalling socket lives at the backend the viewer reached, and the camera's plugin at the host of its pool. The
backend of the viewer holds a remote source for the instance. It chooses the session id and holds the session in a table
under that id before it forwards the open, because the plugin may raise a signal before the open returns. The open carries
the backend's own replica and process, the source id and the session id. The host opens the session in the pool as it does
for its own viewers, under the id the forwarder chose, and holds it with the forwarder's process. `CanNegotiate` is a plain
forward of the pool read. A viewer's signal is a forward of the send, and the end of the session a forward of the close; a
close for a session the host does not hold is answered `failed` with the code `gone` (the status `gone` would make the sender forget the instance) and counts as done.
A callback holds one of the forwarder's 64 inbound slots until it is answered, as a forward holds one at the host. The kind also carries the secret reveal of a forwarded block execute, with its own bound: the session is held for the length of the execute with the bound `RevealCallbackBudget` (20 s), and the host waits that plus the relay's send overhead for the answer.

Each signal the plugin raises is sent to the forwarder as the member request kind `plugin.pool-callback`, process-addressed
and sent without a roster read, one at a time and in the order the plugin raised them: the host's queue of 256 signals per
session and its drop with a warning are the ones of a local viewer, and the next callback waits for the answer to the last.
The request carries the sender's build, the forwarder's process, the session id, a sequence number that starts at 1 and the
signal. The forwarder delivers a callback only when its sequence is the last one plus 1, and answers in this order:
`build_mismatch`, `fenced` (this replica's eligibility is off), `unknown-session` (another process, or a session it does not
hold), `out-of-order` for a gap or a repeat, then it hands the signal to the viewer's sink and answers `ok`. A delivery the
viewer's sink does not take within the callback budget, 5 s (`PoolCallbackBudget.CallbackAnswerBudget`) less the relay's
send overhead, answers `late`, and a sink that throws answers `failed`. The host's take bound is the smaller of the budget
and 5 s.

A session ends on either side by one of these, and a session that ended is held at neither end:

- Host side: any callback answer but `ok`, a relay outcome that is not an answer (the forwarder is gone, the request was not
  taken, no answer came, the relay failed), a signal that does not fit the relay, the end of the pool's binding (the viewer
  is first sent an `End` with the reason `Unknown`), an `End` signal of the plugin (delivered, then closed), a close of the
  forwarder, and a refresh of the host's roster that no longer lists the forwarder's process among the running members. The
  host then closes the session's handle and sends the close to the pool, outside the pump that delivers signals and without
  waiting for the pool in it. The `End` and the close of the pool session start together, so an ended session releases its
  handle without waiting for the `End`. Whenever the host ends a
  session on its own (any case above but an `End` signal of the plugin, delivered or not, which includes the binding's end), it sends
  the forwarder one `End` through the same kind, once, without a retry; a forwarder that cannot take it is logged at warning
  level. A forwarder that answers `fenced` ends its own session, so its viewer gets the `End`.
- Forwarder side: a gap, a late delivery or a failing sink, a send the host answers `gone` or `not-host`, and a refresh that names another host process for the pool or none. The viewer's sink is sent an
  `End`, the session is dropped from the table, so later callbacks for it answer `unknown-session`, and a close is forwarded
  to the host in the background; a close that fails is logged at warning level, because one of the instance's 48 session slots
  then stays held at the host until the plugin's binding ends. A table that is only too old to be known ends nothing.

What remains: when the one `End` the host sends cannot be delivered (the forwarder's 64 inbound slots are full, the relay
loses it), the viewer's picture stops without an end, and the forwarder learns of it at the viewer's next signal or close
(the host answers `gone`), or when its own refresh names another host process for the pool or none. The callback budget is
5 s: the forwarder's delivery bound is the budget less the relay's send overhead and has to be positive, and the `End`
raised for a session that ended late has the close bound of a session, 10 s.

An open that ends without an answer (the sender's timeout, a cancellation, `forward_failed`) may have opened the session,
so the forwarder follows it with a close for the same session id in the background; one that ran nothing is not followed by
a close, and what a close misses ends with the refresh of the host. A refresh counts a running member only when its report
is fresh and names its process, so a member whose report is older than 45 s is treated as gone.

### Redescribe walks the running peers

A manual redescribe asks its local plugin instance first, then each running peer in turn over the member ask. A native
instance runs only at the host of its pool, so on any other replica the walk is how the job reaches the host. Only the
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
`Retry-After: 1`, whether or not `Coordination:Clustered` is set. What stays open is what a fenced member serves, which
includes the Cluster tab. OIDC answers 503 and advertises no providers, so the login screen shows the local form recovery
needs. With `DisableLocalLogin` set, only accounts holding the Administrator role may sign in locally there
([authentication](security/authentication.md)).

The replica stays `Serving` in the cluster library. It answers member asks (the restart relay), reports its status,
applies the log and runs the database-only unit kinds. The placer gives it no kind that skips in safe mode or needs a
running plugin, and it does not take the `workloads-engine` mutex. A replica that boots in safe mode resets its failure
count at `ApplicationStarted`, so the restart a startup probe causes does not count as a failed boot.

On a single replica under Kubernetes the Service then has no endpoint. The exits are in
[troubleshooting](../operations/troubleshooting.md).

## Replica status and alerting

Each replica's status report is its `reeve` section of the library's status registry. It is written to PostgreSQL every
`Cluster:StatusReportInterval` (refused above 22.5 s) and includes the unit kinds the replica holds, its process id and the pools it hosts with their running instances and the facts the other replicas call them by (`HostedPools`, described under [which replica hosts a pool](plugins.md#which-replica-hosts-a-pool)). A
replica the status page expects is Silent while its section is absent, unreadable or older than 45 s. A replica fenced for
longer than `LeaseTtl` reads Silent, and so does one that exited while fenced, until the same id joins again.

`GET /api/admin/cluster/status` answers the library's whole read to `home.manage` only, on a fenced replica too. Using
PostgreSQL rather than Redis keeps the status page and alerts working while Redis is down.

The alert reconciler runs every 30 s on the owner of `replica-status-alert`. It raises on known-present conditions and
clears only on positive evidence of absence. An unknown condition or an unreported replica clears nothing, and an expected
replica without a fresh report holds every clear until it reports or leaves the window. A refused replica is silent, so its
refusal is read from its own boot-state row. The alert row keeps the original raise time. A stored recovery override is
announced and dropped once, by the owner of the alert reconciler.

## Start-up and shutdown

**Start-up order.**

1. Before it reads boot state, the backend retries an unreachable Postgres for `Database:StartupWaitSeconds` (90 s).
2. Each boot step takes a Postgres session advisory lock for that step only ([below](#advisory-locks)).
3. The start-up window check runs before any migration.
4. The host starts, and its hosted services start one at a time.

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
peers can adopt its work. The pool sessions stop after the library's services: `ExternalPoolSessions` releases the host slot
of each pool then, bounded by 3 s, and a release that fails is a Warning and leaves the slot to its time to live.

The chart sizes `Hosting:ShutdownTimeoutSeconds` (199 s, after a 5 s preStop sleep) and the termination grace period
(214 s) for both drains: the library's `StopBudget` + `ProxyReadTimeout` + 2 × `RenewTimeout` (131 s) plus 5/16 of the
timeout. Compose sets 204 s and 214 s. A values file that sets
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
| Pooled connection lease: check, loss notice, holder call | 5 s, 2 s, 45 s | The pool asks the backend every 5 s whether its leases hold; a pool that does not acknowledge a loss notice within 2 s is abandoned, and the backend releases what it held for it when the grace of its session has ended; a holder call from a pool waits at most 45 s ([constraint](constraints.md#the-tenure-contract)) |
| `Plugins:Pools:HeartbeatSeconds`, pool grace | 5 s, 30 s | Not a cluster timing and not governed by the rule above: a replica's own setting, which both ends of each of its pool sessions take from the handshake, so replicas may differ and a change needs no full stop. A session ends after three silent heartbeats and the leases of a pool are freed one [grace](plugins.md#one-session-per-pool-the-slot-and-the-grace) later, which must outlast `ClusterMutex:TimeToLive` minus `Cluster:SafetyMargin` or the host refuses to start ([constraint](constraints.md#a-pooled-lease-is-released-only-when-its-pool-cannot-act-on-it)). The host slot of a pool lives for the grace plus `ClusterMutex:RenewInterval` plus `Cluster:SafetyMargin`, so it always outlasts the grace and no second refusal guards it |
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
- Alert pushes carry only the id and go to the view-permission group (or to the users who may see the subject). Fleet
  safe-mode state goes only to `home.manage` holders.
- A client that left its group to mute the stream leaves it again after each reconnect, and anything pushed while the
  socket was down is re-read by the clients ([clients](clients.md), [SignalR reference](../reference/signalr.md)).

**Any replica answers for an installed type.** Whether a plugin type is installed is read from its installation record,
not from the serving replica's registry. A replica asked to create an instance of an installed type it has not loaded
yet applies the install itself and answers once the type registers. After `Plugins:TypeCatchUpTimeout` it answers 503.
Starting, resuming and submitting a flow resolve the type the same way and answer `503 PLUGIN_TYPE_NOT_LOADED`, leaving
the flow as it was. Every replica applies every enabled instance: a WASM instance runs on each, and a native instance
runs at the host of its pool and is a remote object on the others ([the instances of a pool another backend
hosts](plugins.md#the-instances-of-a-pool-another-backend-hosts)). Creates, deletes, enables and disables reach each
replica through the `plugin_instance` generation. See [plugins](plugins.md).

**Balancer resend rules.** The chart's ingress and the Compose balancer resend a request to another replica after a
connection error or a `503`, up to three tries, for idempotent methods only, and never after a read timeout
([constraint](constraints.md#transport-and-proxies)). A refusal at admission means nothing ran. A request that timed out
may have committed.

The balancer matches the status alone, so it may resend a `PUT` or `DELETE` answered `503 write_refused`. What those
handlers do outside configuration must be idempotent. The web application and the companion retry an admission refusal once
after `Retry-After` and never retry `write_refused`. The Compose balancer counts only connect errors and timeouts, so it
does not take a replica out of rotation for a `503`.

**The frontend re-resolves the backend.** The frontend image proxies `/api/`, `/hubs/` and `/ws/pools/` to an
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
turn itself in one row per plugin type, `cluster.plugin_roll_turns`, written by single autocommitted statements that use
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
fresh reports and a fleet of at least `FleetSize` live replicas has answered at the new version. After every live replica
runs the target, superseded artifacts in the shared store are pruned once. The stage's id and placement are a cross-build
key ([constraint](constraints.md#the-plugin-roll)).

**Module swap coordination.** The leader commits the target version on the grant and on the installation record of the
source repository, idempotently. It reloads nothing and never rolls back. Replicas publish what they run for every
targetable type on `workload_module_swap_ack` and hand the same publish to their own coordinator, because the bus never
delivers a replica its own publish. A blank version is the leader's re-announce nudge, not an acknowledgement. Reports of
replicas the census has not listed for two intervals are forgotten, and a census fault skips the tick, so an unknown fleet
never makes a peer look gone. After a reconnect a replica re-announces its own state and nudges the fleet to re-announce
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
and replica counts. A clustered host refuses a plugin update (`fleet_size_unset`, 409) unless
`Workloads:PluginRoll:FleetSize` is set, because the walk target comes from configuration alone. With `FleetSize` 1 a turn
may fence the only replica serving.

**A fixed fleet size, no autoscaling.** The Helm chart renders no HorizontalPodAutoscaler. A count an autoscaler moves
gives the roll no value to wait for: below the target the walk stalls, above it a replica joins mid-roll. Backend replicas
and `FleetSize` follow `replicaCount`. Frontend replicas follow it unless `frontend.replicaCount` is set.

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

**The host roll harness.** Run by hand, it builds the candidate image from the commit under test with `REEVE_ROLL_FROM` set
for the pair, pulls the old release image, and rolls a three-replica stack from one to the other under checks. A window with
nothing released inside it starts no stack and exits 0. See [end-to-end testing](../development/e2e-testing.md).

## Advisory locks

A boot step (the database initializer, the demo seed) takes a Postgres session advisory lock on its own unpooled
connection, held for that step only ([constraint](constraints.md#advisory-locks)). Closing the connection frees the lock,
while a pooled connector would return to the pool still holding it. The advisory key of a lock name is derived with a
stable scheme shared by every build in the window, so builds exclude each other during a rolling upgrade. The step retries
a bounded number of times and then runs unguarded with a warning. It never waits without bound. The lock needs a database
session that belongs to its client, so a pooler in front of PostgreSQL runs in session mode.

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
