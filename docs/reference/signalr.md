# Realtime hubs

The backend exposes five SignalR hubs:

| Hub | Path | Carries |
| --- | --- | --- |
| `DeviceUpdatesHub` | `/hubs/devices` | Device state, availability, command status, logical-device lifecycle, helper values, automation notifications, [what changed](#what-changed) |
| `WorkflowExecutionHub` | `/hubs/workflows` | Per-workflow node start and finish events for the editor's live replay |
| `WorkflowDebugHub` | `/hubs/workflow-debug` | Step-through debugger state and snapshots |
| `AdminUpdatesHub` | `/hubs/admin` | Workload-status updates (`integrations.view` or `integrations.manage`), recovery updates (`home.manage`), `AlertsChanged` (the view permission of the alert's kind) and `HelperValueChanged` (`dashboards.view` or `helpers.manage`) |
| `WorkloadLogStreamHub` | `/hubs/workload-logs` | Live log lines of a workload instance (`integrations.manage`); `StreamLogs` follows the log, `StreamReplicaLogs` that of one named replica; the hub polls the provider every 2 seconds and sends only lines that extend what was already sent |

The admin hub has no single admin group. A connection joins one `perm:{code}` group for each realtime permission
it holds (`integrations.manage`, `home.manage`, `dashboards.view`, `helpers.manage` and the view permission of every alert kind), and one group shared by the
holders of `integrations.view` or `integrations.manage`, which receives only `WorkloadStatusChanged` (without its state message), so a message reaches
exactly the holders of the permission that guards the same data over REST. `AlertsChanged` for an alert whose kind is
filtered by a device, automation or workflow goes to per-user `alerts_user:{id}` groups instead, which a connection joins while it holds the view
permission of a device, automation or workflow alert kind, because who may see that alert depends on the subject and not on a permission code alone.
A scene alert goes the same way to `alerts_user_scenes:{id}`, joined while the connection holds `scenes.manage`, so a token without
that permission keeps its device and automation pushes.

### Helper values

The admin hub and the device hub both send it.

`HelperValueChanged` carries `id`, `valueJson`, `lastEvaluationStatus`, `lastEvaluationDetail`, `updatedAtUtc`,
`lastEvaluationStatusChangedAtUtc` and `version`. `version` is the one `HelperDto` carries: it never goes back, and a
client skips a message, or a read, that is not newer than what it holds. A helper sends at most one message a second
per replica that evaluates or writes it; the first goes out at once, and what changes within the second is sent as its
latest state when the second ends. A message that cannot be sent is logged and not repeated.

The audience follows the [helper read rules](helpers.md#api-and-permissions). A holder of `dashboards.view` or
`helpers.manage` joins `helper_readers`, which receives the messages of helpers attached to no device, and
`helper_reader:{id}`. A helper attached to a device goes to `perm:helpers.manage` and to the `helper_reader:{id}` groups
of the users who may see that device, whatever their
access time windows. A personal access token joins `helper_reader:{id}` only when it stands in for its
owner: no scope, or every permission over all devices. A narrower token gets no messages of attached helpers without
`helpers.manage`. No message reads the database.

The device hub admits every access token. A personal access token stands in for its owner when it has no scope, or every
permission over all devices. A narrower token joins only the [change](#what-changed) and helper groups its permissions allow:
it gets no device values, no device ids and no notifications. No token joins the baby-monitor group.

A connection opened with a personal access token is bounded by the permissions its claims carried at connect: the recheck gives it the intersection of the owner's current permissions and that ceiling, so it can lose a group but never gain one, and the connection of a revoked or expired token is closed.

Admin and device hub group membership is rechecked against the replica's access state in memory when it has loaded an access change and with the periodic credential check (`SignalR:CredentialRevalidation:Interval`, 60 s by default). A user who loses one permission leaves that permission's group and keeps the others; one who loses all leaves every group. The sockets of a user who is no longer active are closed. Replicas recheck their own connections, and a database outage changes no membership and closes no socket.

All require the same authorization policy as the REST surface. The app authenticates with an HttpOnly session
cookie, never a bearer token: the browser sends it with the WebSocket upgrade, so the client has no access-token
factory.

Execution events carry node data in `Inputs` (`NodeStarted`, `NodeCompleted`, `NodeFailed`) and `Outputs`
(`NodeCompleted`). They always go to the workflow's group, whether or not anyone is in it. The hub adds a connection to
the group after its workflow ownership check, and a client receives the events of a run on any replica.

The hub masks secret-looking keys in structured values and applies `Workflow:MaxPayloadValueBytes` per value. JSON
carried inside a string is text, and failure `Error` text is capped but not masked. Debug `Paused` and
`SnapshotCaptured` events sanitise the input, output and variable maps in their snapshot JSON. Unknown output shapes,
malformed values and truncated previews are redacted before broadcast, and a debug event over 1 MiB is replaced by
`{}`.

The REST debug-session snapshot endpoint and execution detail endpoint return stored snapshots/checkpoints without
this SignalR sanitizer. There is no server-sent-event route for workflow node data.

## Connecting without negotiate

Every client opens the hub WebSocket directly, skipping the `/negotiate` round trip. A negotiated connection id
exists only in the memory of the replica that issued it, and a balancer without session affinity sends the
transport request that follows to another replica, which answers 404. A direct socket is a single request, so
it works behind plain round-robin. The route to Reeve has to let WebSocket upgrades through: one that drops them
gets no realtime at all, because the hubs offer the WebSocket transport only.

In the web application every hub connection is built by `hubConnectionBuilder` in `frontend/src/lib/hubConnection.ts`.
The Android app's `SignalRDeviceHubConnectionFactory` sets the same two options (WebSockets only, negotiation skipped).
Every hub accepts WebSockets only, so a client cannot fall back to server-sent events or long polling.
A replica that stops closes its open sockets.

When a connection closes, the web application's restart loop (`createRestartLoop`) reconnects, normally to another
replica. The device, admin, workflow and workflow-debug hubs use that loop. It starts a closed connection every 5 s plus up to 1 s of random delay, at once
when the browser comes back online, and never gives up.

## What changed

The device hub tells a client which data to read again.

- `changed` carries `{ kind, ids? }`. `kind` is a `ChangeKind` of `Reeve.Api.Contracts/Changes`. Without `ids`, everything
  of that kind may have changed: something was deleted, a statement changed many rows, more than 50 objects changed
  within a window, or some holders of the permission may not see every object. For `User`, `Access`, `Token`,
  `Preferences` and `Notification` an id is the id of the user concerned.
- `changesMissed` has no content. A replica sends it to its own connections after it lost a message between replicas,
  or a replica left, and it has read its state again. The client reads everything again. A start and a new replica lose
  nothing and send none.

A connection joins one group per kind it may hear, so the audience is that of the REST read of the same data:

| Kind | Heard by | Ids |
| --- | --- | --- |
| `Home`, `Widget` | every connection | yes |
| `Room`, `Geofence` | `rooms.view`, `geofences.view` | yes |
| `Meter`, `Tariff` | `utility.view` | yes |
| `PluginType`, `PluginInstance`, `PluginPool`, `PluginRepository`, `TrustedKey`, `ResourceIndex`, `Workload` | `integrations.view` or `integrations.manage` | yes |
| `RepositoryCredential` | `integrations.manage` | yes |
| `Blueprint` | `blueprints.install` or `blueprints.repositories.manage` | yes |
| `Egress` | `egress.view` | yes |
| `Setting` | `integrations.view`, `integrations.manage`, `home.manage` or `cameras.media.view` | yes |
| `ObjectStorage` | `home.manage` | yes |
| `Device` | each user the ids the user may see; `devices.view` or `devices.control` without ids | yes |
| `DeviceSource`, `MergeSuggestion` | `devices.view` or `devices.control` | no |
| `DeviceFinding`, `Dashboard` | `devices.view`, `dashboards.view` | no |
| `MatterExposure` | `integrations.view` or `integrations.manage` | no |
| `Scene` | `scenes.manage`, `scenes.control`, `integrations.view` or `integrations.manage` | no |
| `Helper` | `helpers.manage` or `dashboards.view` | no |
| `Automation`, `AutomationFolder`, `Workflow` | `automations.manage` | no |
| `Alert` | the view permission of any alert kind | no |
| `Onboarding`, `DiscoveredCandidate` | `devices.onboard`, `integrations.manage` | no |
| `BabyMonitor` | every session, and `babymonitor.manage` | no |
| `User`, `Token` | the user, and `users.manage` | yes |
| `Access` | the user, and `users.manage` or `roles.manage` | yes |
| `Preferences`, `Notification` | the user | yes |

`LiveDevice`, `LiveHelper` and `BusinessEvent` are told to no client.

A replica tells clients after the configuration groups it reloads for the change have loaded, or failed to; no save
waits for this. The replica that saved tells every client, and so does each replica that received the
[change message](../architecture/cluster.md#configuration-writes), after its own reloads, so a client can hear one change
once per replica. Per kind a replica sends the first message at once and then at most one a second, with the ids joined.
The state of a plugin instance and of a plugin type that no table holds is told as `PluginInstance` and `PluginType` by
the replica on which it changes.

## Delivery

The device hub has no subscriptions: every connection receives every event its user may see, and the client
applies a push only to the devices it holds in its cache. Its one client-callable method is
`SetDeviceStream(bool enabled)`. `false` takes the connection out of the groups of device values, helper values and
changes; `true` puts it back. Baby monitor messages and notifications still arrive, because the phone mutes a
connection it keeps while suspended.

A connection of a session, or of a token that stands in for its owner, joins its user's device group
(`user_{userId}`) on connect, and every device notifier delivers through
those groups, never to a connection id: a per-connection send reaches only the connections on the replica that
raised the event, while a group send is relayed to the other replicas.

The notifier asks for the device's viewers in the `access` state the replica holds at that moment. For a removal the
viewers are read before the device's rows are deleted, because the delete takes its access overrides with it. The audience is
built with the state, not cached on its own, so a change to a role, override or user status filters the next push of
every replica that has loaded it. Each audience carries its viewers' group-name list, shared by every device with the same viewer set, so an
event goes out in **one** `Clients.Groups(list)` call and is serialized once, not once per authorized user. The command
status event is the exception: its `requestedBy` depends on
[who receives it](../architecture/security/authorization.md#who-sees-who-sent-a-command), so it goes out once with the
name and once without. A device no override names reaches the default audience, so a device created a moment ago is delivered. One nobody may see
sends nothing, and so does a replica that has not loaded the `access` state: the push is skipped, not queued.

## Device state and device definition

A device's values and its definition are separate messages.

- `deviceStateChanged` carries the values of the device, which are those of its active source: the canonical and raw
  state, the capture and last-report times, freshness, silence and the device type. `deviceSourceId` names the active
  source, and `sourceState` and `sourceCanonicalState` repeat its values. It carries no capability descriptor, so a
  client keeps the one it has.
- `deviceSourceStateChanged` carries the values of one source that is not the active one, named by `deviceSourceId`:
  its canonical and raw state, its capture and last-report times and its freshness. It says nothing about the device.
- `deviceDefinitionChanged` carries the definition: `deviceType`, the device's `availabilityDescriptor` (the active
  source's, with channel names and critical flags applied) and `sources`, one entry per source with its
  `deviceSourceId`, `deviceType` and own `availabilityDescriptor`. It equals what the REST reads answer, it is complete
  (a null descriptor means there is none) and it has no capture time.

`deviceStateChanged` gives the values, the freshness and the silence that a read of the device gives at that moment.
For a device that can go silent, it is also sent without a report when the device goes silent, when that is taken back,
and when its type, silence window or sources change. A client applies `silent` from it even when the message is older than what the client holds.
`deviceSourceStateChanged` gives the values and the freshness that a read of that source gives. The
[device model](../architecture/device-model.md#availability-health-and-freshness) lists where a message and a read
differ.

The definition is sent after the change is stored: when capabilities are declared with a difference, the active source
switches, sources are merged, or a channel name or a critical capability is edited. A declaration that changes nothing
sends none. The definition goes out before the values mapped with it, except when a report itself switches the active
source: that report's values go first. A switch made without a report also sends the new source's values. A message
that cannot be sent is logged and not repeated; the client gets the definition with its next read of the device.

## Client rules

- **After a reconnect or a restart after a drop, and after `changesMissed`, everything is read again by one rule.**
  Pushes missed during the gap are not replayed. At a random moment within five seconds the web application reads
  `me`, marks every query stale and reads what is on screen once. The random delay spreads the clients that
  reconnect together after a backend restart. The first connection reads only the cached device details and the
  helpers read before it.
- **After [`changed`](#what-changed), read what shows that kind.** The web application collects messages for 100 ms,
  reads the matching queries on screen and marks the others stale. A query in its first load is read again when
  that load ends, otherwise the change is lost. A change of `Access` that concerns the signed-in user reads
  everything, `me` included.
- **A push is written to the cache again once a fetch of the same entry that was in flight when it landed
  settles.** A command's follow-up read can reach the database just before the device's state frame is ingested
  and still be answered after the push, which would put the older state over the newer one. The push is the newer
  truth, so no further GET is made; this covers detail entries, lists and the availability, command-status and
  logical-device patches. A caller that folds a fetched device into the list itself (the Home tile) skips the fold
  when a push was counted during its fetch, and never moves `capturedAtUtc` backwards.
- **An availability verdict older than the last one applied for that device is dropped.** Its `updatedAtUtc` is
  the device row's change stamp, which never moves backwards (a write whose clock reads earlier keeps the stored
  stamp), so a verdict that arrives late, from another sender or from a replica whose clock lags cannot overwrite a
  newer one. Two verdicts with the same stamp both apply, in arrival order. The stamps applied so far are forgotten
  when the hub connects or reconnects; the refetch after the gap covers what was missed, and a refetch needs no reset
  because the next verdict's stamp is never below the last. The web app and the phone app both do this.
- **The device hub probes the session before a restart and when a reconnect begins, not before its first
  connection.** A 401 on that probe is caught by the shared HTTP interceptor, which tears the session down cleanly.

See [frontend.md](../development/frontend.md#real-time-updates) for how the web client wires this, and
[mobile.md](mobile.md#shell-and-lifecycle) for the phone's lifecycle handling.

## Telemetry

| Metric | Labels | Meaning |
| --- | --- | --- |
| `reeve_signalr_messages_sent_total` | `filtered=true\|false` | Device-event deliveries, one per authorized user of each send. `filtered=true` marks a send that reached fewer users than were eligible. |

See [operations: observability](../operations/observability.md) for the full instrument catalog.

## What the device hub sends

- **Everything its user may see.** A connection takes no per-device or per-room subscription, so a client that
  renders a few devices drops the rest of the pushes itself.
- **Device events, helper values, in-app notifications, baby monitor messages and [what changed](#what-changed).**
  Workflow events travel on the two workflow hubs.

## Delivery mechanics

- **One relay between replicas.** A send to a group, a user or everyone goes to the connections of the sending replica
  and then once over the cluster bus. Every replica that receives it hands it to its own connections, with the same
  JSON. With one replica nothing leaves the process. Groups are local to each replica, so joining one needs no message.
- **Only replicas with clients get the relay.** A replica without a client of a hub tells each sender to stop relaying
  that hub to it, and tells them to resume when a client arrives, before it answers the client's handshake. A client
  that has connected therefore gets the updates sent after that. When a replica does not answer within 2 s, the
  handshake goes on, the log names that replica, and the client may miss its updates until it answers
  ([details](../architecture/cluster.md#a-live-update-goes-only-to-replicas-with-clients)).
- **A lost relay is not sent again.** A client that reconnects reads everything again, and a missed push is corrected by
  the next one or the next refetch. Automation notifications reach the user's backgrounded phones the same way.
- The `notification` frame announces a message the server has already stored. Its `id` is the one `GET /api/notifications`
  returns, so a client that shows a frame keeps that id and asks only for what came after it. A frame that is lost is not
  sent again; the client reads the message when it connects again.
- **State ingest does not wait for its pushes.** The pushes a plugin instance raises for its devices are queued once
  the write commits and sent in commit order by one task per instance. A failed send is skipped and logged. The queue
  is bounded by bytes (`DeviceIngest:SinkQueueByteBudget`, at most 10 000 pushes, and the process-wide
  `DeviceIngest:RealtimeProcessQueueByteBudget` of 64 MiB). When it is full, the oldest push is dropped and counted in
  `reeve_device_ingest_queue_dropped_total{sink_kind="realtime",reason="evicted"}`. A push that cannot fit even in an
  empty queue is dropped with `reason="budget"`, and one larger than the queue's budget with `reason="oversized"`.
  Pushes still queued when the instance stops are dropped. A dropped push is not replayed: the client reads the
  device again on its next push or reconnect. A device event is still sent inline, in the plugin's call.
- A debugger command answers with its outcome, `Applied` when it took effect.
