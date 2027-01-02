# Automation and workflows

In Reeve you draw what should happen as a workflow, and an automation says when it runs. The workflow is a graph of typed
blocks, stored as JSON and executed by topological sort, and the automation binds it to one or more triggers. This page
covers the graph model, blocks, triggers, execution, waits, webhooks and the debugger.

Related: [expressions](expressions.md) · [helpers](helpers.md) · [blueprints](blueprints.md).

## The editor is a library

The graph editor and the workflow engine are separate libraries. The editor is published on npm as
`@reeve-iot/workflow-core` (headless model, editor store, port-type registry, validation), `@reeve-iot/workflow-mui`
(canvas, palette, dialogs, configuration panel) and `@reeve-iot/workflow-adapters` (reads the server's port-type
vocabulary). The engine is the `ReeveWorkflow.*` NuGet packages. Sources:
[github.com/reeve-iot/reeve-workflow](https://github.com/reeve-iot/reeve-workflow).

The libraries know nothing about devices, rooms, scenes or C#. Reeve draws its own block palette and adds these parts:

| Part | Behaviour |
|---|---|
| Port types | Read once per sign-in from `GET /api/workflows/port-types`, the vocabulary the server's compiler enforces: the library's built-ins plus `Device`, its subtypes, the channel atoms, `Room`, `Scene` and `Property<T>`. Collection types (`Collection<Device>`) are derived. Until the read succeeds the editor shows as unavailable, with the reason and a retry. |
| Pickers | The device select lists only devices of a subtype input's type. Other pickers: sub-workflow, command, raw property, `Property<T>` target (on the three Property blocks and on each `Property<X>` argument of a `SubWorkflow` node), and the wait-block hints. |
| Live analysis | `POST /api/workflows/analysis` (needs `automations.manage` and the same scripting gate as a save) compiles the draft as a save would, writes nothing, and returns the diagnostics and every node's ports. The editor posts each edit, debounced, and lists the diagnostics, together with its own checks, in one panel below the canvas. The panel is closed until it is opened or a save finds problems, and its bar always shows the count. Each problem is listed once. A click or Enter on a row selects its block. A save's or publish's compile result shows only while there is no live answer. |
| Projection controls | On a direct wire from a `Json` output they set the wire's `projection`: a path, a *Read as JSON text* toggle and, where the target type is unknown, a type picker. In Expression mode the same fields write `jsonPath(${previous.<node>.<output>}, "<path>", "<type>")`, or `jsonPathText` in JSON text mode. *Suggest from a sample* proposes paths and types from pasted JSON. |
| Node ids | `n` plus 12 random hex digits (`n3f9a2b7c41d0`). A UUID would not work because its `-` cannot appear in `${previous.<id>.Value}`. |

In a node's panel the expression editor knows the blocks wired before that node: *Insert value* lists each one's
outputs ("Get Property → Value") and inserts `${previous.<id>.<output>}` at the caret, and the autocomplete offers them
under `previous`. A node whose id an expression cannot read (a UUID, a blueprint's `light-on`) is listed disabled with
"add the block again". A field that takes only an expression, such as the `Predicate` of `WaitForProperty`, opens in
Expression mode while it is empty.

A block can be given a name in its panel (*Block name*). The name takes the place of the block type's name on the
canvas, in the findings and diagnostics, in *Insert value*, in the debugger, in the version comparison and in the run
history, where the type is shown next to it. A block without a name reads by its type. The name is only a label:
expressions read a block by its id, which a name does not change, and two blocks may carry the same name.

An open workflow has the address `/app/workflows?edit=<workflow id>`, so a reload or a bookmark opens it again and the
browser's Back leaves the editor. Leaving with unsaved changes asks first. An address of a workflow that does not exist
shows the list with a message.

## Graph rules that hard-block a save

The rules are enforced on import and again before execution, not only in the editor.

| Rule | Why |
|---|---|
| Exactly one node has no incoming connection, and it is the **Workflow Input** node | Orphan roots are never auto-connected. |
| Every node is reachable | A disconnected subgraph would be silently dead. |
| A node input has **at most one** incoming connection | Two edges into one input would be ambiguous. |
| A sub-workflow's target is a **literal id in node configuration**, never a wire or an expression | The version manifest must be known before the run starts. |
| The graph reads only the root inputs the version declares and writes only the root outputs it declares | The declarations are the version's signature. A node output a branch forwards must be declared too. |

The Workflow Input node is present even with zero declared parameters. To carry a value past a node's direct children
use passthrough, not a second root.

**A workflow can be switched off.** Reeve stores the flag in `automation.workflow_enabled_states`. One check decides
every start: trigger and schedule fires, webhooks, a script's `Host.TriggerWorkflowAsync`, debug runs and
`POST /api/workflows/{id}/execute`, and it refuses the whole start of a workflow that calls a switched-off one. The execute endpoint checks
ownership first, so a refusal does not reveal another user's workflow. A refused start is a 400 on the execute
endpoint, `NotRunnable` for a script and a logged verdict for a trigger. A workflow with no state row runs. A replica
answers from the configuration it has loaded, so a database fault does not change the answer. The workflow list and
detail endpoints show the stored value, and `PUT /api/workflows/{id}/enabled` is the only write.

Switching off stops new runs, not admitted ones. A workflow switched off during a two-hour delay still finishes that
run, because a run killed mid-sequence can leave devices half-set. To stop a run, cancel it (see
[Cancelling a run](#concurrency)). A blueprint update or repair turns a workflow back on only when a binding error had
turned it off.

A connection carries no transform or condition. Such a field in a stored graph is dropped on load and never
executed. Every coercion is an explicit conversion block.

## Publishing and versioning

**Save publishes.** The editor's primary Save creates a new published version. Saving a draft is a separate secondary
action, and automations always run the published version. A draft raises a persistent banner naming the version
automations actually run. Parameters declared in a draft do not reach the automation binding form until published.

A workflow with a draft opens on that draft. Until it has been read the editor shows no canvas and offers no Save,
Save as draft or banner Publish. A failed read says so and offers Retry. The editor asks before closing when the canvas
or any workflow setting (name, description, folder, parameters, concurrency, timeout and retry policy)
differs from what was last loaded or saved.

**A save that does not compile is stored, and does not run.** Every write answers with one of seven outcomes. The
caller acts on the outcome, not on the status code:

| Outcome | Meaning |
|---|---|
| `Published` | The written version is current. |
| `Unchanged` | No text was written: Save on an unchanged canvas, a rename, a folder move, or the current text sent back. |
| `DraftCompiles`, `DraftDoesNotCompile`, `DraftUnchanged`, `DraftNotJudged` | A draft was written but is not current. |
| `PublishDeferred` | A publish is still owed and nothing is known to be wrong. |

A create that does not compile is therefore **201 with a draft**, not a refusal. The workflow exists, the
diagnostics say why it cannot run, and automations keep running the version already published. An import that does not
compile is refused with 400 and creates nothing ([sharing and import](#sharing-and-import)). The editor clears its
"not published" markers only on `Published` and `DraftCompiles`, and never offers Publish on `Unchanged`.

`PublishDeferred` is a **503** carrying the stored draft and a `Retry-After`. Resubmitting would create a second
workflow, so the retry is the publish alone. The simple automation wizard waits out the `Retry-After` and then
publishes. Closing it during the wait publishes nothing and removes the stored draft.

**A workflow with no block is not published.** Workflow Input and Workflow Output do not count. A publish or a rollback
of one answers 400. A save that publishes, a create or an import stores it as a draft with the finding
`workflow-has-no-blocks`. A refused rollback leaves the copy of the old version as the draft, in place of the previous
draft.

Rollback creates a *new* version based on the target, so history is kept, and needs its own permission on top of
ownership. Diff lists added, removed and modified nodes, added and removed edges, and parameter changes. Renaming a
block writes a new version like any other edit, and the diff does not list it. A background service prunes versions past
a maximum count and an age threshold, but never the active version, the latest draft, versions referenced by recent
executions or versions an unfinished run is pinned to, called workflows included.

**A publish holds only the automations it breaks.** Save, Publish of a draft and Rollback compare the input
parameters the new version declares with those of the version it replaces. Editing inside the graph (configuration,
expressions, nodes, edges) leaves the declared inputs alone, so it places no inputs hold. A blueprint update,
repair or rollback publishes a re-rendered version and applies the same rule.

When the declarations did change, a bound automation gets the [hold](#switch-and-holds) `workflow inputs changed` only
if its stored inputs no longer fit a parameter this publish changed. Its switch is not touched:

| Change to a parameter | Holds an automation that |
|---|---|
| Added as required, or made required | has no value for it (by the automation form's own test: a boolean is never missing, a device capability needs both halves) |
| Removed or renamed | sets a value for the old name |
| Type changed | sets a value for it |

Adding an optional parameter, making one optional, a relabel or a reorder holds nothing. A mismatch on a parameter
the publish did not touch is not blamed on it. Save returns the switched-on automations it held, with the parameters
that broke them, and the editor stays open to show them. Publish and Rollback apply the same rule but return no list.
A draft save publishes nothing and holds nothing.

The holds are stored in the transaction that makes the version current. When they cannot be stored, nothing is published:
Save keeps the draft and answers as any publish still owed does, Publish and Rollback fail, and the version that ran
before keeps running. The same transaction stores the device findings of the workflow, of the workflows that call it
and of their automations, and their holds. Deleting a workflow clears its findings. Create and import store the workflow and its switch together, so neither exists without the other.

Access to another user's workflow (versions, diffs, executions, publish, rollback) returns **not found**, never
forbidden, so existence is not leaked. The cross-user execution history is gated on audit viewing.

`GET api/workflows/executions` lists runs across users. It filters by workflow, start date, any number of `status`
values (anything but a single status name, such as a number or a comma list, is `400`) and `pluginTypeId`, which
selects the live runs that use that plugin's workflow blocks. The plugin filter can miss runs whose blocks only a peer
replica holds, until that peer has reported its block ids. The answer carries `Reeve-Applied-Filters` naming the
filters it applied. A replica that cannot filter sends no such header, and the page then shows that instead of a list
with Cancel.

**The detail of a run** lists its steps and log entries. The values the run worked with are removed from its stored state
[after a day](../operations/configuration.md#automation-run-history), which leaves this history as it is. A run with a retry policy keeps every attempt in one detail:
when there are several, the steps stand under a heading for each attempt and the log entries name theirs. The steps of a called workflow stand under the call block they
ran in, with the name of that workflow, and the replay on the canvas shows only the blocks of the run's own workflow. A
run that waited for its place says so, and since when it has been running. The live view follows the opened run only,
also while other runs of the same workflow are under way. The page of a running run refreshes until
the run ends.

The HTTP Request block adds a log entry for each call: the method, the host, the path without the query, the status or
that no response came, and the duration. The entry is there also when the run does not record its log entries. It is
stored when the block's result is, so a call whose replica stops or dies before that leaves none. A cancelled run keeps
the entry of the call it interrupted.

### A called workflow has no run policy of its own

The execution timeout and the retry policy are settings of a workflow that is started. For a workflow that a
`SubWorkflow` block calls, the timeout and the retry belong on the call node. A change that would give a called
workflow an execution timeout or a retry policy of more than one attempt is refused with the code
`subworkflow-callee-run-policy`:

| Change | Answer |
|---|---|
| Setting or changing the timeout or the retry policy on a workflow that the current version or the draft of another workflow calls | The save is refused and names the callers. |
| Publishing a call to a workflow that has such a setting, by a save, a publish or a rollback | The publish is refused. A draft is stored and shows the finding. |
| Importing a workflow that calls one with such a setting | It is imported as a draft with the finding. |
| Any other edit of a workflow that is in this state already | It saves and publishes, and the save shows the finding. |

Remove the setting from the called workflow and set the timeout and the retry on the call node of each calling
workflow. A workflow that is in this state already does not start: the start is refused with the same code, and the alert
[`workflow.called_run_policy`](../operations/upgrading.md#workflows-that-call-a-workflow-with-its-own-run-policy) names
it. A workflow that calls such a workflow does not start either. A blueprint update is not judged.

## A run is pinned to the version tree it started with

At root start the engine records the root's version and builds a **manifest** pinning every statically referenced
sub-workflow to its then-published version. Every wake, move and recovery of the run reloads the pinned versions,
never the live current version.

There is no fallback. An unresolvable pin fails the run with an explicit reason. Edits reach only new runs, and a
resumed run behaving "as though it were the old graph" is behaving correctly. A sub-workflow target must be a literal
id because the manifest is built statically. A wire or an expression on that input is rejected at save, import and
publish.

**A start compiles what it runs, and a refusal is recorded.** Admission re-compiles the pinned version, so a workflow
whose stored version no longer compiles (its plugin uninstalled, a script refused) does not start. The run is recorded
as **Failed** with a `failureReason` and appears under "has errors" in the automation's history:

| `failureReason` | Meaning |
|---|---|
| `did-not-compile` | The version does not compile. The diagnostics are the version's. |
| `compilation-unanswered` | Whether it compiles could not be answered. |
| `start-arguments-invalid` | The start arguments do not fit the workflow's parameters. |
| `node-validation-refused` | A node the host's validator refuses. |

A run already under way is never re-judged. A refusal is reported by door:

- A trigger's start, a webhook's included, logs the refusal once per verdict at Warning.
- A script's `Host.TriggerWorkflowAsync` throws `WorkflowStartRefusedException` with the reason and the problems. The
  reason is `NotAdmitted` when the concurrency mode did not let the run start.
- A debug execute answers the refusal and ends the session `Cancelled`. For the two findings reasons the answer is a
  400 with the findings under `diagnostics`.

A script-started run that parks on a wait before reaching an ending (`WaitForTrigger`, `WaitForProperty`,
`WaitTemplate`, or a `SubWorkflow` whose child parks) is not refused. `Host.TriggerWorkflowAsync` throws
`WorkflowParkedException` with the `WorkflowId` and the parked run's `ExecutionId`, and the run goes on by itself. A
`WaitForDuration` is not such a wait: the script waits through it, for at most 24 hours.

A replica that stops ends the waits of its script and execute callers with `child_outcome_lost` while the run goes on
([a caller that waits](../architecture/cluster.md#a-caller-that-waits-for-the-outcome)). A script that is cancelled does
not cancel the run it started.

## Triggers

The trigger types are built in, and [the table](#trigger-types) is complete. A plugin cannot add one: it reports a state
or a device event of its device, and a `StateChange` or `DeviceEvent` trigger starts the automation. A save with an
unknown trigger type is refused. A stored trigger of an unknown type stays stored and never fires. The form says that the
type does not exist any more and offers another one, and System status shows `automation.trigger_unarmed`.

### Where a trigger is evaluated

A start comes from one of four sources. Each event is evaluated once, on the replica that learns about it:

| Source | Triggers | Evaluated on |
|---|---|---|
| Device report | `StateChange` (devices and helpers), `DeviceEvent`, the camera triggers | The replica that processes the report or the helper change |
| Location report | `GeofenceEnter`, `GeofenceLeave` | The replica that takes the report |
| Webhook call | `Webhook` | The replica that receives the call |
| Clock | `Cron`, `Sun` | The one replica that runs [the clock](#schedules-and-missed-occurrences) |

Every replica holds the automations and their triggers in memory, taken from the configuration it has loaded. An edit
to an automation or a trigger is in effect on the replica that saved it when the save is answered, and on the others
normally moments later. Until then another replica can still start an automation that was switched off or edited, with
the workflow, inputs and debug mode it had before, and a replaced webhook secret stays valid there. An `All` automation
whose other triggers were edited or removed elsewhere is started or held back by the older set for as long. A replica
that missed the message keeps its earlier state until it reconciles, as with every other setting. Before a fire or a
webhook call is refused because this copy does not agree with it, the row in PostgreSQL is read and decides, so a new or
just enabled automation starts for a schedule or a webhook call at once. A device, helper or location report starts it as
soon as the replica that takes the report has loaded it.

Workflows are held the same way. A publish, a switch or a change of settings is in effect on the replica that saved it
when the save is answered, and on the others normally moments later. Until then another replica can start the previous
version, or a workflow that was just switched off. A workflow that was just created can be run on every replica at once.

One event that matches two triggers is two fires and starts two runs.

**A device the automation's owner may not view.** A trigger bound to one device (`StateChange` on a device,
`DeviceEvent`, `CameraMotion`, `CameraObjectDetected`, `CameraPlateRecognized` or `CameraSoundDetected`) asks, when it
fires, whether the owner of the automation may view that device. The check is the one the device read blocks use,
including time windows. If the owner may not view the device, the fire is dropped: it starts no run and wakes no
parked run. The drop is logged once per automation and device until the owner may view the device again. A failed
lookup drops its fires with a warning.

### Schedules and missed occurrences

One clock serves `Cron` and `Sun` triggers for the whole installation. It runs on one replica and moves to another when
that replica stops. It reads the enabled schedules when it starts, when an automation changes and when a
schedule is due.

Each schedule has a stored mark: the time up to which its occurrences are handled. The clock moves the mark forward
before it starts a run, and only the caller that moved it starts one. An occurrence therefore starts at most once, also
when the clock moves to another replica at that moment.

The clock looks at the occurrences after the mark, or after the trigger's creation while it has no mark, and never at one
from before the last edit of the automation. An automation enabled or edited at 07:05 does not run its 07:00 occurrence.

| Situation | Result |
|---|---|
| The newest open occurrence is at most 10 minutes old | It runs once, late if it has to. Earlier ones are passed over without an alert, so an every-minute schedule runs once after a pause. |
| Every open occurrence is older than 10 minutes | Nothing runs. The event alert `automation.schedule_missed` names the automation and the first missed time, once for the whole gap. |
| The start fails, or is not decided within 30 seconds | The occurrence counts as missed and raises the same alert. |
| PostgreSQL does not answer | No run can start. The clock tries again at each tick, under the same 10-minute rule. |

The 10 minutes are fixed. After a missed occurrence, start the automation by hand if it still matters. An automation saved
in the seconds between its due time and its start skips that occurrence.

### Trigger types

| Trigger | Fires on |
|---|---|
| `StateChange` | A device capability transition (`Any → Y` or `X → Y`), or a helper change. `Any → Y` compares with an **operator**: `eq` (default), `ne`, `gt`, `gte`, `lt`, `lte`. |
| `Cron` | A schedule, evaluated in the **household time zone** (an unset or unknown zone degrades to UTC). A non-string expression is validated at save. |
| `Sun` | Sunrise or sunset with an optional `offsetMinutes` (a whole number, negative for before), from **household coordinates**. |
| `DeviceEvent` | A momentary device event such as a button press or a dial rotation. |
| `Webhook` | An inbound HTTP request (see [Webhook triggers](#webhook-triggers)). |
| `GeofenceEnter` / `GeofenceLeave` | A monitored geofence crossing. |
| `CameraObjectDetected` | A camera recognised an object (`camera.objectDetected`). Optional filters: object class, zone, confidence floor, and a cluster-wide minimum interval between fires. |
| `CameraPlateRecognized` | A camera read a plate (`camera.plateRecognized`), matched against the trigger's own list in one of three modes: one of the list, not in the list, any plate. |
| `CameraSoundDetected` | A camera named a sound (`camera.soundDetected`). Optional comma-separated list of sound classes (matched ignoring case) and a cluster-wide minimum interval per sound class. |
| `CameraMotion` | A camera's motion started or stopped (`camera.motionStarted` / `camera.motionStopped`), from whichever source saw it. Bound to one camera with an `edge` of `started` (default) or `stopped`. Fires on that edge of each stretch of motion. Optional cluster-wide minimum interval. |

| Rule | Detail |
|---|---|
| Coordinates gate sun triggers | A sun trigger has no firing time while the home has no location (`latitude` and `longitude` are `null`; `0, 0` is a real place). Setting the location later does not run or report the events before it. System status shows `home.location_missing` with the count of enabled automations whose sun triggers wait. |
| One subject per state-change trigger | Exactly one of a device id or a helper id. A device form must supply the **canonical** capability key; a vendor-only key is rejected. Switching the subject in the automation form clears the other one. |
| A state-change trigger needs a target value | `toValue` is required and a blank string counts as missing. The form marks the field required and refuses the save while it, or the device, capability or helper, is empty. |
| A comparison fires on the crossing | `Any → Y` fires when the comparison starts holding and stays quiet while it keeps holding. `lt 20` fires at 19.9 and not again at 19.8. It fires a second time only after the value leaves the predicate and re-enters. |
| Equality compares meaning | `eq`, `ne` and `fromValue` match two numbers that are the same number however written (`1E+16` and `10000000000000000`) on a Number capability and on a helper holding a JSON number. On a helper they also match two JSON strings that decode to the same text (`"R\u0026B"` and `"R&B"`). Everything else, including every Text, OpenEnum and Enum capability, compares as exact text, so `1.1` and `1.10` differ. |
| A comparison needs numbers on both sides | `gt`/`gte`/`lt`/`lte` parse both sides invariantly. A side that does not parse makes the predicate false, so a text capability compared numerically never fires. An absent observed value satisfies nothing, `ne` included, so a device that stopped reporting does not read as "not equal to 22". |
| An operator and a `fromValue` are mutually exclusive | `X → Y` is an equality on both ends, so pairing it with an operator is refused at admission. A configuration key holding JSON `null` counts as absent. An unrecognised operator name is refused too. A hand-edited row carrying one never fires. |
| Helper changes | Helper writes emit synthetic events, so ordinary state-change triggers fire on them. The trigger compares the change's own previous and new value. |
| Geofence consent | A geofence trigger follows the automation's owner. One whose `userId` names another user never fires. |
| No expressions in trigger config | Expressions apply to action-block input ports only. |

**The previous value of a state change.** The previous value of a device `StateChange` is the held state that the report
replaced. The trigger keeps no value of its own, so a restart or an edit loses no edge, and the first alarm after it still
fires. A replica that dies can take its last changes with it ([what happens
then](../operations/running-multiple-replicas.md#automations-when-a-replica-dies)).

| Report | Result |
|---|---|
| The replaced state holds the capability | Its value is the previous value. The trigger fires if that is the configured transition. |
| The report repeats the held value | No edge. |
| The first report ever, or the replaced state cannot read the capability or held no typed state (raw-only) | No previous value, so no fire. The next change is seen. |
| A report without a typed state (raw-only), or one from a source that is not the active one | No fire. |
| A report older than `Automations:Freshness:StaleTtlSeconds` | No fire. A later fresh report with the same value has no edge either. |
| A helper change computed from such a report | The helper takes the new value. No fire. |

A switch of the active source is no report and fires nothing. The first report after it is compared with the last state of that source. A helper change
carries its own previous and new value.

**Configuring a trigger in the editor.** Every trigger type has a form of its own. `GET /api/trigger-types` lists the types
with their configuration and payload fields. A sensitive field takes a typed value only, never a secret provider
reference.

**Trigger secrets are encrypted at rest.** A sensitive field (the `Webhook` secret) is stored
as `enc:` plus data-protection ciphertext, and the owner-facing API shows it as `***`. A value that cannot be
decrypted (a lost key) becomes a random string, so the webhook refuses every caller. Trigger secrets are never
resolved through a secret provider: a save that puts a `ref:` value in a Sensitive field is refused with a bad request
that names the field and not the value. They are exempt from `SecretReferences:RequireReferences`, so a deployment
that requires references still takes typed trigger secrets, and they are not listed under **Secrets, Stored secrets**.

**Secret headers.** `HttpRequest` `Headers` are secret-capable: values are stored as `enc:` under a per-workflow
purpose, or as a `ref:` through the binding policy. Imports (bundle import, blueprint install)
drop what an edit would refuse and list it as `droppedSecrets`. Exports mask protected values. See [secrets and audit](../architecture/security/secrets-and-audit.md#secret-headers-of-workflow-nodes).

**The workflow schema at boot.** The workflow library migrates its own tables before the host's migration, at
every start and under the same lock.

### Camera triggers

The camera triggers bind to the canonical `Camera` type, not to a vendor. Any camera plugin can drive them, and one
that cannot detect never fires.

- The zone filter matches the **first** zone the plugin reported. An object in both `porch` and `driveway` may not
  match `zone=driveway`.
- The object, sound and motion triggers have a minimum interval (`cooldownSeconds`). The plate trigger has none. The
  interval counts per trigger and, for objects, per object class and zone, for sounds per sound class. The time of the
  last fire is stored in PostgreSQL, so the interval holds across replicas and restarts. A replica remembers it and refuses
  without asking the database while the interval runs; a shortened interval applies at once. A fire takes the interval before
  its run starts, so a run that the match gate or the concurrency mode refuses still spends it.
- A plate is a claim made by whatever published to the camera's broker, which listens anonymously on the workload
  network. A wrong firing can open a gate.
- React to a sound with `CameraSoundDetected`, not `DeviceEvent`: the generic trigger carries no sound class. A sound
  reported without a class never matches a sound filter.

`CameraMotion` fires on the published edges of a stretch of motion. Each edge carries the stretch id
(`${trigger.stretchId}`) so a workflow can pair a start with its stop.

`CameraMotion` differs from a `StateChange` on `camera.motion`. `StateChange` watches only the owning plugin's own
motion sensor and is not PTZ-masked. `CameraMotion` counts every source. Motion that starts during or just after a
camera move is held back until it pauses for about 6 s, while motion already visible before the move keeps counting. A
camera whose plugin reports no motion at all (an RTSP-only camera) can only use `CameraMotion`.

A `DeviceEvent` trigger with no event type on a camera whose plugin reports motion also fires on each motion edge. Set
its event type, or use `CameraMotion`.

A dial of a remote sends `dial.rotated` while it turns, about twice a second, so one turn fires a `DeviceEvent` trigger
several times. `buttonIndex` names the dial and `steps` says how far it turned since the previous event, positive for
clockwise. A trigger with no event type also fires on rotation; set its event type to leave rotation out.

The event is delivered at once, while the value of `scenecontroller.lastUsedDial` is stored a moment later. An
automation therefore picks the dial by the event's `buttonIndex` and does not combine a `dial.rotated` trigger with a
condition on `lastUsedDial`. Give such an automation the run mode `Queued` with a queue size: `Single` skips the turns
that arrive while a run is going, and a full queue drops them.

### How a fire becomes a run

**What a fire payload may carry.** The host drops, with a warning naming the key and the rule (never the value), in the
server log and in the history of the run the fire starts and of each parked run it wakes: an empty key, a top-level
date (it would read as text after a wait; send an ISO string or a number), a value that does not serialise to JSON, a
value over 1024 bytes with its key, and every key past the 32nd. An object or array is kept as a read-only JSON copy
taken at the fire, and `${trigger.<field>}` reads it whole as `Json`.

A device or location report never waits for a run. Its fires go into queues in the memory of the replica, eight of them
with room for 1,000 fires each. The automation decides the queue, so the fires of one automation start in the order in
which they arrived. A full queue drops the new fire, counts it in `reeve_trigger_runs_dropped_total` with
`reason="queue_full"` and logs a throttled warning. A webhook call and the clock do not use the queues: they wait until
the start is decided.

Every fire takes these steps in this order:

| Step | What happens |
|---|---|
| Minimum interval | A camera trigger with a minimum interval ends here while the interval runs. |
| Device access | The fire ends here if the owner of the automation may not view the firing device. |
| Payload | Keys that break the limits above are dropped. |
| Waiting runs | Every run parked on this trigger is woken, before the fire's own run starts, so a run that waits on its own trigger is not woken by the fire that started it. A run is woken even if the match gate then refuses the new run. Once the replica has loaded that the automation was switched off, held or deleted, that the trigger was disabled or deleted, or that the trigger was edited, a fire from before the change wakes nothing. A wake that fails is logged and does not stop the start. |
| Match gate | The run is skipped when the replica has loaded that the automation was switched off, held or deleted, that the trigger was disabled or deleted, or that the trigger was edited, since the fire (see [Switch and holds](#switch-and-holds)). An `All` automation checks its other triggers now. |
| Start | The run starts with the fire, the automation's inputs and its debug flag. The concurrency mode decides what happens if a run is already going (see [Concurrency](#concurrency)). The step ends when the start is accepted, queued or refused, and never waits for the end of the run. |

| Rule | Detail |
|---|---|
| A configuration edit does not cancel a run | A run that a trigger has started goes on when the trigger is edited or disabled. A workflow with an unfinished run cannot be deleted. |
| Fires in memory end with their replica | A crash loses the fires still waiting in its queues. The state of runs is in PostgreSQL. |

## Combining triggers

An automation's triggers combine one of two ways, set by `TriggerMatchMode`:

| Mode | Meaning |
|---|---|
| `Any` | Default. Whichever trigger fires, the run starts. |
| `All` | A trigger firing starts the run only when **every other enabled trigger is satisfied at that moment**. |

The mode is in the Advanced automation editor under the trigger list, from the first trigger on.

In `All` mode every trigger keeps its own edge, and a change to any of them wakes the check. "Inside below 20 **and**
outside below 10" fires whichever threshold crosses last: inside crossing while outside is still 11 starts nothing, and
outside crossing later finds inside satisfied and runs. One physical situation starts exactly one run.

Only `StateChange` (a device canonical capability or a helper value) can answer "satisfied now?". `DeviceEvent`,
`Webhook`, `Cron`, `Sun`, `Camera*` and `Geofence*` cannot, because an event has no
value outside its own instant. A sibling bound to a device the automation's owner may not view counts as not satisfied,
and its state is not read, so the run cannot leak the device state one bit per fire. A failed lookup counts those
siblings as not satisfied.

| Rule | Detail |
|---|---|
| At most one event in an `All` set | Two events never happen at the same moment. Refused at admission, on the automation endpoints and on the single-trigger ones. |
| An `X → Y` state change counts as an event | It can be the one edge but never answers as a sibling. |
| A leaf that cannot be evaluated holds the run back | Device deleted, value never reported, an evaluator that threw. The skip is logged, no audit row is written. |
| A disabled trigger is not a leaf | It is neither counted at admission nor consulted at fire time. Wakes still go out on a held-back fire. |
| The firing trigger is checked at fire time | Its type and configuration must equal those the event was matched with, or the run is refused. The run then uses the workflow, inputs and debug mode the automation holds at that moment on the replica that starts it. |
| Siblings are read at fire time | A sibling edit takes effect at once on the replica that saved it, and on another once it has loaded the edit. |
| An automation that cannot be read does not run | The run needs PostgreSQL, and so does the gate when the copy in memory does not agree with the fire. Every uncertainty about a sibling holds the run back too. |

Time-of-day and sun windows are not available as `All` leaves: a window that opens needs a scheduled wake at its
boundary, or "inside below 20 and after sunset" would go silent when sunset arrives after the temperature crossed.

## Blocks

Block factories declare their input ports, output ports, sub-canvas names and configuration schema. The config panel,
sub-canvas navigation and the palette are generated from those declarations. Plugins register further action
blocks through the block-plugin interface; only the host's own blocks hold sub-canvases, suspend or evaluate
expressions (see [plugin authoring](../development/plugin-authoring.md#workflow-blocks-are-actions)). `*` marks a required input. Any input port also accepts an `expr:` expression.

**A block the host cannot describe is not registered.** A plugin block that throws while the host reads its
description (for example one built against an incompatible SDK) is refused at registration and logged at Error with
its block type id. It is then absent from the palette and from every run, as an uninstalled one is. Rebuild the plugin
against a compatible SDK. For a plugin that runs in a pool the pool reads the description: a block that throws while
the pool reads it fails the description of the whole assembly, so none of the plugin's blocks is described and every
pooled type of that assembly fails to start with `factory_failed` naming the block factory class.

The backend registers the blocks of a pooled plugin from that description. Until they are registered, a start of a
version that holds one is refused, because it does not compile, and a run already under way waits for the block
([a block that is not registered](../architecture/cluster.md#the-workflow-run-grain)).

### Property blocks

`Property<T>` is one canonical property of one device. Its only JSON form, which is also its literal form, is
`{ "deviceId": "<uuid>", "key": "<string>" }`. The reader is strict: a missing, extra or duplicate member, a `deviceId`
that is not a `D`-format UUID string, or a `key` that is not a string is refused, and `{}` never reads.

The allowed `T` are `Boolean`, `Number`, `String` and `Collection<String>`, and the key alone gives it. A catalogue key
of kind `Toggle` gives `Boolean`, `Number` gives `Number`, `Enum`, `Text` and `OpenEnum` give `String`, and `TokenSet`
gives `Collection<String>`. A channel member key (`switch.channels[N].isOn`) gives `Boolean` when the catalogue lists
the type's `<path>.channels`. A `Color` key, a `Channel` list, a scene controller's member key and any other key give
no `T`.

`SetProperty`, `GetProperty` and `WaitForProperty` (category `Devices`) take `Target: Property<$T>`, and
`AdjustProperty` takes `Target: Property<Number>`, so it has no `T`. `Target` has no
configuration field, since an object has no field type. Its literal is a mapping on an incoming edge keyed by the input
name, and a root node gets it on the edge from `__workflow_input__`. The `Value` of `SetProperty` is a literal or an
expression under `Value` in the node's configuration, which its panel writes, or a mapping on an incoming edge. The node carries
`typeArguments: { "T": "<X>" }`. A wired `Target` binds `T` from the wire. The editor's target picker offers the
device's keys that give a `T` and writes the literal and `T` together. On a `SubWorkflow` node it offers the same
picker for each `Property<X>` input of the child and writes only the literal. An automation's `Property<T>` input is
stored as the same object. The automation form binds it with the same picker, refuses to save a required input
without a whole object, and shows a saved key the picker no longer offers as stored.

| Block | Run time |
|---|---|
| `SetProperty` | Builds the canonical command of the key's kind from `Value` and sends it as a direct command is sent. A device the owner may view but not control keeps the access refusal. A failed command fails the node. Idempotent. |
| `GetProperty` | Reads the active source's canonical state as the CLR type of `T`. Fails with `device.capability.missing` or `device.channel.missing` when no source declares the key, and with a failure without a code when the state holds no value for it (a `Number` that is not finite is no value). Idempotent. |
| `AdjustProperty` | Adds `Delta` to a number property, or to `InitialValue` when the property holds no value, keeps the result between `Minimum` and `Maximum`, sends it as `SetProperty` does and returns it as `Value`. It fails as `GetProperty` and `SetProperty` do. Not idempotent ([details](#adjusting-a-property)). |
| `WaitForProperty` | Reads as `GetProperty` does. If the state holds a value, it evaluates `Predicate` over `value`. `true` ends the node `satisfied` with that value and no park. Otherwise it parks (below). Not idempotent. |

#### Adjusting a property

A device reports a change after it has made it, and a light that fades reports levels in between. `AdjustProperty`
therefore adds `Delta` to the value last commanded for that device and key, when a command carrying it was accepted less
than 2 seconds ago, and to the held state otherwise. The device grain holds these commands, so those of every origin and
every replica count; they are lost when the replica that holds the device stops. A command that failed, timed out or was
refused does not count, and neither does a raw-property write. Without either value it starts from the optional
`InitialValue`, as for the colour temperature of a lamp that is showing a colour, and without that the node fails.

A lamp showing a colour does not show the `light.colorTemperature` it stores. For that key the lamp counts as showing a
colour when a `light.color` command was accepted less than 2 seconds ago and no temperature command after it, or, with
neither, when `light.colorMode` reports a mode other than `color_temp` and `white`. The block then starts from
`InitialValue` when it is given and from the stored value otherwise, and always sends the result, also at the end of the
range, so that the lamp turns white. A lamp that declares `light.color` and reports no `light.colorMode` may be showing
a colour too: with no recent light command the block starts from the stored value, or from `InitialValue` when there is
none, and always sends the result.

The result stays in the range the device declares for the key. `Minimum` and `Maximum` can only narrow that range, never
widen it, and a side with neither has no limit. When nothing is left between the two ends, such as `Minimum` above
`Maximum`, the node fails. When the result equals the stored value it started from, the node succeeds and sends
nothing, except in the colour lamp cases above. A result that equals a commanded value is sent again, so that the next adjustment within 2 seconds starts from
it too.

Two runs, or a run and a restart, that adjust the same property at the same moment may both start from the older value,
so one adjustment is lost.

A target that names no device, a device hidden from the run's owner, or a device with no source at all fails the
property blocks with `device.not-found`. The code leads the node's error message and lands in `_error.code`. A device
none of whose sources is online fails the read blocks (including both raw device-property blocks) with
`device.offline`, even though its last readings are stored: a run does not act on stale state. A triggered run that
fails on an offline device, or on an `ActivateScene` whose every action was skipped as offline or timed out, is logged
as a warning naming the node, without a stack trace. That holds inside a loop, a branch or a called workflow too.

**The predicate wait.** `WaitForProperty` parks with kind `Predicate`. `TimeoutSeconds` defaults to 300 and must be
above zero. Each report on the device's **active source**, after the batch committed, wakes the runs parked on that
device and property, once per report. A switch of the active source wakes them with the new source's value. The library evaluates the predicate: a satisfied one resumes the run, a false
one leaves it parked, and the library's own pass times a row out. `Outcome` is `satisfied` or `timed_out`, and `Value`
is the value for which the predicate held, null on a timeout. A parked run whose workflow owner may not view the
device is not woken, as if the device were silent for that owner. It stays parked until its timeout, or until a report
after the owner may view the device again.

After the park the run takes the value the active source holds, so a report between the first read and the park counts
unless a later one replaced its value before the park.
A snapshot dropped under pressure, a report of a source that is not active, and a report without a value for the key
wake nothing. The timeout bounds the wait. A predicate that fails at
run time fails the node. Like the other waits it may sit inside a loop, a branch or a try/catch.

**Checks.** Checks for `Property<T>`, subtype and channel inputs read static facts only. Device existence,
retirement, whether a source declares the key and whether it is controllable are device-model facts, judged by the
device-model scan (see [Switch and holds](#switch-and-holds)). A device that does
not exist or is retired passes the checks below.

| Code | Raised when |
|---|---|
| `property.key-not-in-catalogue` | The key is not a catalogue key that gives a `T`, does not belong to the device's concrete type, or is not a member of a channel atom's list. |
| `property.type-mismatch` | The `T` the key gives differs from the site's `Property<X>`. |
| `property.target-malformed` | The object does not read. |
| `device.type-unknown` | The device's type is `Unknown`. Raised at Save and Publish, passes at Admission. |
| `device.type-mismatch` | A device of another concrete type feeds a subtype input, in every phase. |

The checks run at these sites:

| Where | Phase and answer |
|---|---|
| A node literal of a `Property<X>`, subtype or `Collection<XDevice>` input (any nesting depth) | Save, Publish and Admission: a finding on the node and port. A Publish finding stops the promotion. A malformed literal is also refused by the compile. |
| An automation's binding of such a parameter | Save phase of the automation create and update: a 400 carrying the first refusal's code. An unbound or null parameter follows the missing-value path. An id the JSON form cannot read is left to admission. |
| A start argument | Admission: a finding naming the parameter refuses the start. |

The device-model scan treats a `Property<T>` literal, a `SubWorkflow` argument literal and an automation's binding as
references to the property, or to the device alone for a blank or non-canonical key. A channel renumber moves the
device and key of such a literal in a draft, and a binding on the old number gets a `device.channel.renumbered`
finding. A collapse moves both.

The simple automation wizard's action step emits a `SetProperty` node with a literal `Target` and `Value` and
`typeArguments` taken from the picked key's catalogue kind.

#### Turning a light's colour

`AdjustHue` (category `Devices`) takes `Light: LightDevice`, `Delta: Number` in degrees and an optional
`Saturation: Number` from 0 to 100. It adds `Delta` to the light's hue, wraps the result into 0 to 360, sends the new
colour to `light.color` and returns the hue as `Hue`. It starts from the colour last commanded for the light when a
command carrying it was accepted less than 2 seconds ago and no `light.colorTemperature` command was accepted after it,
otherwise from the reported colour. It starts from hue 0 and saturation 100 when there is neither, after such a colour
temperature command, and when `light.colorMode` reports `color_temp` or `white`, where the reported colour is the tint
of the white. Without `Saturation` the light keeps its own; a saturation under 1, a white or
grey light, becomes 100. The command keeps the colour model of the colour it started from. With no colour it takes hue
and saturation when `light.colorMode` declares `hs`, xy when it declares `xy`, and RGB otherwise. When it started from the reported colour and neither the hue nor the saturation changes, as with a
`Delta` of 0 or 360, the node succeeds and sends nothing. A light without a
`light.color` it may write fails with the same codes as a `SetProperty` on a missing or read-only capability. Not
idempotent.

### Device subtypes

Reeve registers one port type per device type except `Unknown` (`LightDevice`, `OutletDevice`,
`SmokeCoDetectorDevice`, ...). Each has `Device`'s id-string JSON and literal form and widens to `Device`. A subtype
feeds a `Device` input, and `Collection<LightDevice>` feeds `Collection<Device>`. A plain `Device` or another subtype
never feeds a subtype input, and the compile says `port-type-mismatch`. The device type fixes the subtype and no block
derives one. A channel is not part of the type: a channel member goes through `Property<T>`.

The device pickers for a `Device` or a subtype list only devices of that type and show an unknown stored id as
`Unknown device <id>`. A `Collection<XDevice>` has no picker: the automation form takes its value as JSON, and the
save refuses a member of another type at any depth.

### Channel atoms

`OutletChannel` and `SwitchChannel` are port types whose JSON and literal form is the `Property` object. Each widens
to `Property<Boolean>`, so a channel feeds a `Property<Boolean>` input and a `SetProperty` `Target`. Nothing feeds a
channel input except another channel of its list.

### Rules for authoring a block

| Rule | Consequence of breaking it |
|---|---|
| A config field whose name matches an input port is declared **non-required** | The editor validates required config independently of wiring and blocks Save on a node whose value arrives over a wire. |
| Match the dictionary-of-plain-objects shape, not JSON elements | A block matching only the element-typed shape never matches a real value from config, mappings or input parameters. |
| Looping blocks enforce a maximum-iteration cap and **throw** on reaching it | Warn-and-continue is not offered. Under the default policy the throw fails the run. The outcome is configurable per node. |
| A block computing a target set from an input **fails closed** when the input is present but unresolvable | Silently dropping an unrecognised room or device-type filter returns, and can actuate, **every device in the home**. |
| Guard for strings before iterating a collection | A string is enumerable. Wiring one iterates its characters. |
| Do not reflect case-sensitively over item properties | An object in a JSON-derived collection is a dictionary and has no such properties, so the block matches nothing and returns empty with no error. The `Filter` block reads no properties itself: it evaluates its `Predicate` expression with each item as `${item}`, and a predicate that fails fails the node. |
| Parse operator-typed numbers with float-only styles | Permissive styles read a decimal comma as a thousands separator, inflating the value a hundred-fold. |
| Read blocks name the device port `Device`, write blocks `DeviceId` | Pick one for a new block and keep the other as an alias. Existing graphs persist their mappings. |
| Accept both `connections` and `edges`, case-insensitively | A definition's edge list may be spelled either way. Anything that diffs, scans, imports or migrates must handle both. |
| Never let a double-underscore config key reach a block | Those keys are editor-only. The same exclusion covers the retry and timeout resilience keys. |
| Read plugin configuration from the block context's service provider at execution time | Factories take no constructor arguments, except the three wait factories, which take a `TimeProvider` from `BuiltInWorkflowBlocks`; the host builds that with the system clock. Sensitive values arrive decrypted. The call returns an empty dictionary, never null. |
| Declare `IsIdempotent` explicitly | The default is `false`, so a factory that never mentions it is never retried. |

`IsIdempotent` matters when the engine retries only idempotent blocks: it gates a node that says nothing about retries
itself. A read is idempotent. So is a write that sets an absolute target state: `SetProperty`, `SetHelperValue` and
`ActivateScene` land in the same place however often they run. Anything that toggles, appends, sends or spends is not:
`AdjustProperty`, `AdjustHue`, `IncrementHelper`, both notification blocks, `HttpRequest` (the method is an input, so it may be a POST),
`SetRawDeviceProperty` (the host does not know what the vendor key means), `CSharpScript` and `SubWorkflow`. Every
container answers `false`, because a retry re-runs its whole body. A node's own retry setting beats the factory's
answer.

### Input resolution

| Rule | Detail |
|---|---|
| A wired input beats node configuration | A configuration key a wire already set is not merged, so the panel must not offer an editable field the engine ignores. |
| A dangling wire is **skipped**, not written as null | The node's own configuration still applies, and a genuinely missing value surfaces as the block's clean error. Only "present and null" writes null. |
| Expression inputs are pre-evaluated | The exception is the wait-for-expression block. A custom block storing an expression for later re-evaluation **must** declare its raw-expression inputs. |
| A sub-canvas is seeded only with its own input node | Parameter references mean the branching node's resolved inputs. Outputs of top-level nodes are **not** in scope. |
| A sub-workflow must belong to the running workflow's owner | The block re-checks the target id against that owner. A workflow the owner cannot open is refused. Depth is capped at 10 (runaway-recursion error). |

### Crossing the sub-canvas boundary

A sub-canvas has no ambient scope. Nothing from the outer graph is visible inside a branch unless the branching node
carries it in, and nothing a branch computes leaves it unless the branching node declares a port for it. Both are
authored on the **parent** node, never inside the branch.

| Direction | How | Where |
|---|---|---|
| Into a branch | The branch's `Workflow Input` is seeded with the branching node's **resolved inputs**: every value a wire or the node's own configuration supplied, whether or not the block declares a port for it. Blocks add fixed extras (`ForLoop.Index`, `TryCatch.Error`). | Node panel: wire it in, or give it a value |
| Out of a branch | A declared output port on the node, with a source key per branch. The branch's `Workflow Output` exposes that key as an input port, and the executor projects it onto the parent port name. A branch whose source key is empty produces nothing, which is how "only `Then` returns this" is expressed. | Node panel: *Declared Outputs* |

**A branch the node declares and the definition does not contain runs empty.** Never opened, opened and left empty,
and absent from the stored graph are the same thing to the run, the compiler and the diff. An unopened `Catch`
catches and ignores, as an opened empty one does. A declared output that takes its source key from a branch never
opened returns null, and the editor warns at save: "Branch '<name>' of '<block>' does not set output '<port>' (returns
null)".

**Passthrough is a different mechanism.** At runtime `node.passthrough` re-emits named inputs as the node's own
**outputs**, so a node *after* the block can read a value that entered *before* it. It does not inject anything into a
branch. Injection needs only that the value is among the node's inputs. The editor also derives the node's virtual
**input** ports from the passthrough list, so ticking a passthrough name is also how a branch gets a port to read.

The editor's **Workflow Parameters** dialog is the root workflow's own signature and is disabled inside a sub-canvas,
because a parameter declared there would land on the main workflow, not on the branch.

## Error handling

Three layers: a per-node error policy, try/catch/finally blocks wrapping sub-canvases, and normalized error records
with metrics and trace spans.

| Node error policy | Effect |
|---|---|
| `FailWorkflow` | Default: the run fails. |
| `ContinueWithDefault` | The node emits its default output and execution continues. |
| `EmitError` | A structured error is emitted on a virtual error port. |
| `Skip` | The node and everything downstream of it are skipped. |

**The policy lives on the node** as `errorPolicy`. A policy written into the node's configuration is never read, and
the compiler refuses it on every canvas (`error-policy-in-configuration`, `error-policy-route-unread`), so such a
definition cannot be published or started. The virtual error port is typed `Json` and exists exactly when the policy
is `EmitError`. A downstream handler that declares no input for it does not get the wire.

**Timeouts.** A block with no `timeoutSeconds` of its own runs under thirty seconds. A container (a loop, an if/else,
a try/catch, anything holding a sub-canvas) runs under **no deadline** unless the deployment sets
`Workflow:Engine:ContainerTimeoutSeconds` (1 to 86400). The engine cannot size a container's body. A thirty-second
guess would cut off a branch that opened a valve, waited ten minutes and closed it, leaving the valve open.

If you set the ceiling, it applies to every container, nested ones included, so an outer one must cover everything its
inner ones do. A container that exceeds it fails. The editor's **Resiliency** section has a Timeout field on every
node. A number written there beats both the deployment's ceiling and the block default, so on a container leave it
empty unless you mean it.

The looping blocks take a maximum as configuration (`WhileLoop` defaults to 100 iterations, `ForLoop` to 10000,
`IterateOver` to 10000 items), and reaching it throws. `IfElse` and `TryCatch` do not loop, so what is unbounded there
is how long their branch takes.

**The size of a run.** The loop maximums are what bounds a run's nodes, iterations and CPU. The author sets each one, the
host adds no ceiling of its own, and nested loops multiply: a `ForLoop` at its default inside another runs its body up to
a hundred million times. Lower the maximums when you nest loops.

**Retry.** A node's own word is `retryEnabled` (the editor's Resiliency section writes it as On or Off), and it wins
over everything below. A `retryCount` or `retryBackoffSeconds` stored without it is ignored. With the node silent,
`Workflow:Engine:RetryOnlyIdempotentBlocks` decides. It defaults to **true**: a block that declares itself idempotent
is retried and any other runs once. The editor shows this as **Default: the block decides**. A plugin block forwards
what its plugin declares. With the key `false`, a silent
node is retried whatever its block says.

A retry covers a fixed list of exception types: a timeout, an `HttpRequestException`, and a `TaskCanceledException` the
run itself did not cause. Anything else fails on the first attempt. `HttpRequest` with `ThrowOnFailure` raises an
`HttpRequestException` for any non-success status, a refused egress and a malformed URL alike, so a POST answered 409 is
sent again wherever that node's retry is on. A retry repeats the block three times after the first attempt unless the
node stores another count. The backoff starts from `retryBackoffSeconds` (one second when unset) and grows exponentially
with jitter. A workflow's own `retryPolicy` is separate: it re-runs the whole graph on an ordinary failure, blocks that
said `false` included. A block of a pooled plugin whose pool is lost while it runs, or is lost before or while its type
is verified at the block's first use, fails with the code `plugin-pool-lost`, an `HttpRequestException`, so a node that
retries runs it again in a fresh pool scope once the pool is back, and a node that does not goes through its error
policy. The codes `plugin-block-input-too-large` and `plugin-block-input-not-carried` are not retried: the first means
the inputs do not fit into one pool call of 1 MiB, the second that an input holds a value that cannot be written as
JSON.

Retries are exhausted **first**. The node's error policy applies only afterwards. Some failures escape the policy and
fail the run whatever it says, such as a definition the engine cannot read, a denied scripting permission or a run that
cannot be linked again. The error object exposed downstream is normalized. Raw exceptions and stack traces never reach a
downstream handler or a plugin:

```json
{ "type": "…", "exceptionType": "…", "code": "…", "message": "…", "blockTypeId": "HttpRequest", "nodeId": "…",
  "caughtBy": "TryCatch | errorPolicy | null", "policy": "EmitError | FailWorkflow | …", "timestampUtc": "…" }
```

`type` and `exceptionType` are the short name of the exception, and `code` is the code the exception carries, or
`block-failed` when it carries none. A failure that passes a loop, a branch, a container or a called workflow keeps the
code of its cause. A block of a pooled plugin adds these codes: `plugin-pool-lost` when its pool was
lost while it ran, `plugin-block-input-too-large` and `plugin-block-input-not-carried` when its inputs cannot cross to
the pool, and `block-output-too-large` and `block-output-type-mismatch` when its outputs cannot cross back or do not
read as the port type. A failure of such a block that carries no code, is not an `HttpRequestException` and is not a
`TaskCanceledException` has the type `PooledBlockException`, and its message starts with the type name of the exception
the block threw. A block that meets `plugin_files_unavailable`, because a pool could not
fetch or check the build's files, ends as `block-failed` with a message that starts with the call's code, and a retry
node does not retry it. A build the backend cannot list fails the block with that exception's type and no code.

Execution status is one of `Running`, `Succeeded`, `Failed`, `Cancelled`, `TimedOut`. "Skipped" is not an execution
status (a single-mode skip is an audit event), but steps use `Succeeded`, `Failed` or `Skipped`. `Cancelled` covers
host shutdown, restart supersession and operator cancel, and a cancelled row without an operator request carries a
reason. `TimedOut` is the engine cancelling its own timeout.

## C# scripting

The `CSharpScript` block is provided by the plugin `csharp-script`, installed from the plugin catalogue. The
host ships no script block of its own and no host block may take the id. Scripts run in the plugin's pool and reach
the host through the script host (`Host`), whose calls act as the workflow owner. A script runs arbitrary code with the access
the plugin's grants and the owner's permissions give it, so the control is the privilege level: the block id needs
the `workflows.scripting` permission (administrators only) on create, update, import, live analysis and blueprint
install, whether or not the plugin is installed. Treat that permission as deploy access, and never feed untrusted
input (webhook bodies, device payloads) into a script without strict validation.

A script needs the plugin's grant of `workflows.script-host`. Its `CreateHttpClient` goes through the plugin's outbound
egress, which needs `http.outbound`; the operator's egress configuration decides what it reaches and `GuardEgress` has
no effect. The `Reeve.Api.Contracts` types are not available to a script.

A failed `Host` call arrives in the script as one of these exceptions:

| Failure | Exception |
|---|---|
| The plugin lacks `workflows.script-host` | `PluginPermissionDeniedException` |
| An argument the host refuses, such as a command the device does not accept or a value a helper refuses, or a value that cannot cross as JSON | `ArgumentException` |
| An object that does not exist or that the owner may not use (a device, scene, workflow or helper), a device that is offline, a device whose plugin takes no canonical commands, a helper that is not a counter, or a call outside a run | `InvalidOperationException` |
| A call that outlived its deadline | `TimeoutException` |
| A start of `TriggerWorkflowAsync` the gate refuses | `WorkflowStartRefusedException`, `WorkflowVersionRefusedException` or `WorkflowParkedException` |
| An unexpected failure of the host, which the backend logs at Error; a device adapter that does not answer in time is one, logged at Warning | `HostCallFailedException` |

A script reads its inputs from `Input` and writes its results to `Output`, both keyed by port name. A `Device` or
`Room` port, a device subtype port included, carries a `DeviceRef` or a `RoomRef` whose `Id` is the device's or room's
id: `var lamp = (DeviceRef)Input["Lamp"]!;` and then `await Host.GetDeviceAsync(lamp.Id)`. A `Scene` port carries the
scene's `Guid`. An output crosses back from the pool as JSON and is read as its port's declared type; a value that does not read as that type fails the node with `block-output-type-mismatch`, a port typed `Json` holds a `JsonElement`, and a key written to `Output` that names no declared port is dropped.

A script runs in the pool process and is stopped only through its `CancellationToken`. When the node times out or the
run is cancelled, a script that ignores the token keeps running in the pool and using its CPU until the pool restarts,
and the pool's other plugins share that CPU, so write loops that check `CancellationToken`. Restarting the pool, from
the panel or by deleting its pod, stops it ([plugin pools](../operations/plugin-pools.md)).

The inputs and outputs of `Host.TriggerWorkflowAsync` cross as JSON values: a whole number arrives as a `long`, any
other number as a `double`, text, a date or an id as a `string`, a list or an object as a `JsonElement`, so a script
reads `(long)outputs["Count"]`.

A workflow that holds the block, or calls a workflow that does, does not start while no plugin has registered the
block (the plugin is not installed, or its pool has not described it yet): the start is refused with
`code: "script-plugin-missing"` and a message naming the plugin. While scripting is on and no `csharp-script` plugin
is installed, the condition alert `workflow.script_plugin_missing` counts the workflows whose current version holds
the block. The editor reports the library's `block-type-unknown` diagnostic for such a node. The editor's script
cheatsheet comes from `GET /api/workflow-scripting-metadata`, which describes the SDK's
`Reeve.PluginAbstractions.CSharpScriptEnvironment`.

## Concurrency

A workflow's run mode decides what happens when a trigger fires while a run is in progress. **The budget is per
workflow, not per trigger**: several triggers on one workflow share it, and it holds across replicas. A running run and a
run in a `WaitForDuration` hold a place. A run parked on a trigger, a property or a condition does not.

| Field | Default | Meaning |
|---|---|---|
| `Mode` | `Single` | The policy, below |
| `MaxConcurrentRuns` | `1` | Permits. Ignored in `Single` and `Restart` (always 1) |
| `MaxQueuedRuns` | `10` | Wait-queue capacity, `Queued` only |
| `OverflowBehavior` | `Drop` | `Drop` silently, `Log` with a warning, or `Error` (throws, audited) |

| Mode | Budget free | Budget full | Overflow consulted |
|---|---|---|---|
| `Single` | Run | Skip | No |
| `Restart` | Run | Cancel the running run, start the new one | No |
| `Queued` | Run | Enqueue if the queue has room, else apply overflow | Yes |
| `Parallel` | Run | Apply overflow directly, no queue | Yes |

**Order of fires.** Fires of one automation reach admission in the order in which they arrived at the replica, so an "on"
and an "off" trigger of the same `Restart` automation in one ingest batch leave the newer run standing. The order is per
replica.

**Changing the budget.** A reconfiguration applies to runs already queued. A lowered queue capacity keeps its waiters
and refuses the next one. A `Restart` trigger waiting for the permit stands aside when a newer one queues behind it,
and is answered `Skipped` with the reason `restart_mode_superseded_by_a_newer_trigger`. A woken `Single` or `Restart`
run takes a place like a fresh run and, with none free, stays parked and is tried again. A decision that
does not start a run immediately (skipped, restarted, queued, dropped) writes no audit row. Metrics and logs record it.

`POST /api/workflows/{id}/execute` surfaces the outcome as a status code:

| Outcome | Status | Body |
|---|---|---|
| Ran, or the trigger was absorbed without error | `200` | Resolved outputs, or an empty map |
| Unknown workflow (`404`), or definition or inputs failed validation (`400`) | `404` / `400` | Problem details |
| Overflow set to `Error` and the budget is exhausted | `409` | `{ workflowId, mode, outcome, message }` |
| The version, or a sub-workflow it calls, holds the C# script block and the deployment turned scripting off | `403` | Problem details with `code: "scripting-switched-off"` |
| The version, or a sub-workflow it calls, holds the C# script block and the plugin `csharp-script` is not installed | `403` | Problem details with `code: "script-plugin-missing"`, naming the plugin |
| The version, or a sub-workflow it calls, holds a block of a plugin whose uninstall this replica is retiring | `403` | Problem details with `code: "plugin-uninstalled"`, naming the plugin |
| The run was cancelled while the request was open | `499` | Empty |
| The workflow's own timeout stopped the run | `200` | An empty map, like a run whose node failed |
| A newer restart-mode trigger claimed the single permit (host shutdown and client disconnect are not mapped to `499`) | `499` | Empty |
| The workflow has no blocks, or a container refuses its entry | `400` | Problem details with `code: "machine_run_ends_at_start"` |
| The run parked on a trigger or a condition | `200` | An empty map; the run goes on |
| The wait for the outcome was lost, or the start gave no answer and the run may be stored | `504` | Problem details with `code: "child_outcome_lost"` or `"workflow_start_undecided"`, the workflow's and the run's id |
| The run could not be stored; the workflow may be started again | `503` | Problem details with `code: "workflow_start_not_stored"`, the workflow's and the run's id |
| The run was refused or removed before it started | `409` | Problem details with `code: "workflow_run_gone"` |

**Deleting a workflow** is refused while it has an unfinished run, and so is deleting a blueprint-installed workflow
while its installation record exists.

**Cancelling a run.** The workflow's owner lists its non-terminal runs (Pending, Running, Sleeping, Waiting,
Suspended) with `GET /api/workflows/{id}/active-runs` (the 100 newest, and `moreRunning` when there are more) and
cancels one with `POST /api/workflows/{id}/active-runs/{executionId}/cancel`. This needs `automations.manage` and
ownership. Another user's workflow, or a run of another workflow, is a `404`. An operator with `audit.view` and
`home.manage` cancels any run through `POST /api/workflows/executions/{id}/cancel`.

A run that waits for a place ends at once. A running or parked run is told to cancel, and the call succeeds when the
cancel was forwarded, not when the run has ended (`409` when it had already ended). The block that is running is
cancelled, a wait ends, and the remaining blocks never execute. A called workflow runs inside its caller's run, so the
cancel reaches it, and a called workflow that fails fails the `SubWorkflow` node, whose error policy applies. The web app
shows runs in progress with a Cancel button above a workflow's history and refreshes the list every 15 seconds and after
each cancel.

**A replica that stops or is lost.** A stopping replica starts no further block and gives the ones that run up to 20
seconds to finish: its runs move to another replica, or on the only one wait for the next start. A run whose replica is
lost is brought back. A block that was cut off, by a loss or after the 20 seconds, runs again only if it is idempotent;
otherwise it fails, and its error policy applies. A run that a restart interrupted waits for the plugins, and after a
restart of every backend also for the adapters, at most 2 minutes, before its next block; a new run does not wait
([how a run is driven](../architecture/cluster.md#the-workflow-run-grain)).

## Wait blocks

These blocks pause a run until a condition arrives or a timeout elapses. The run parks in the database and survives a
restart. A trigger fire, a device report or a change of a helper it reads wakes it, and it goes on once.

| Block | Config | Outputs |
|---|---|---|
| `WaitForTrigger` | `TriggerIds*` (comma-separated), `TimeoutSeconds*` | `Outcome` = `satisfied`/`timed_out`, `TriggerData` |
| `WaitTemplate` | `Expression*` (must start with `expr:`), `TimeoutSeconds*` | `Outcome`, `LastEvaluation` |
| `WaitForProperty` | `Predicate*`, `TimeoutSeconds` (default 300); `Target` is a port | `Outcome` = `satisfied`/`timed_out`, `Value` |
| `WaitForDuration` | `DurationMs*` | `Completed`, `DurationMs` |

A wait's timeout counts on the workflow clock. A timeout or a sleep never ends early, and a long one may end later.

**A wait needs a bound.** A `WaitForTrigger` or `WaitTemplate` node whose `TimeoutSeconds` is empty, or is a written
number of zero or less, does not compile (`wait-bound-required`): the draft is kept with the finding, and a publish and a
start are refused. There is no upper limit. A bound that comes from a wire or an
expression is checked when the node runs. An empty `TimeoutSeconds` on a `WaitForProperty` means 300 seconds, so that node
compiles; zero or less fails it when it runs.

A wait may sit inside a loop, a branch or a try/catch.

Prefer `WaitForTrigger` when a purpose-built trigger exists. It is event-driven and costs nothing idle. Only a
trigger fire or its timeout ends one. A fire reads the parked runs at that moment, so a run parked a moment ago, or by a
peer replica, is still woken. A `TriggerIds` entry that parses as a GUID is stored in
lower-case hyphenated form, so a hand-typed upper-case or braced id still works. Every id must be a trigger on one of
the workflow owner's own automations. Any other id, another user's trigger included, fails the node. The check uses the
configuration the replica has loaded, and reads PostgreSQL for an id it does not confirm. A trigger deleted moments ago
on another replica can therefore still be accepted, and the wait then ends at its timeout.

**`TriggerData` after a resume is JSON text, not a Json value.** A downstream block wired to `TriggerData` receives the
envelope's JSON as a `String`. Hand it to a `String` input, or read a field with `ParseJson`. (`${trigger.<field>}`
is a `Json` value.) A fire whose payload the host clipped also adds one **Warning** entry to the history of a run it
started or woke, naming the keys and the rule, never a value. A queued run has no history yet, so only the backend log
names them.

`WaitTemplate` evaluates its expression when the run arrives. If it is not yet true, what the expression reads decides
when it is evaluated again:

| The expression reads | It is evaluated again |
|---|---|
| Helpers, with or without `${trigger.…}` | When one of those [helpers](helpers.md#runs-that-wait-on-a-helper) changes |
| The time (`${now.…}`) | Every 5 seconds, and when a helper it also reads changes |
| A helper that does not exist, when the wait starts | Every 5 seconds, and when a helper it also reads changes |
| Neither helpers nor the time | No change and no schedule asks for it, as its answer cannot change: the wait ends `timed_out` at its timeout |

The run stores nothing between the start and the end of the wait, however often the expression is evaluated. The wait
ends `satisfied` at the first evaluation that is true, and `timed_out` at its timeout otherwise. A read of a helper that
fails, or an expression that cannot be evaluated, fails the run. Renaming a helper does not evaluate the expression; the
next evaluation of one that names the helper by its old name fails the run, and a reference by id is not affected.

A delivery that a stopping replica did not hand over is logged with a warning and counted there. A run that waits on a
trigger or a property then waits to its timeout and takes the timeout branch. Runs that wait on helpers are asked again
after a start and after the set of replicas changes.

### Modelling a process that takes hours or days

A run is for work that is happening now. A run parked for hours or days stays on the version it started with, so an
edit does not reach it, and it cannot be corrected except by cancelling it. While it sleeps, a `Single` workflow skips
every new fire. When a process has a long pause, end the run at the pause and let a second workflow continue. The two
share a [helper](helpers.md) that says what is due and when.

Example: the filter fan should stop 8 hours after the last cleaning.

| Part | What it does |
|---|---|
| Helper `fan_stop_at`, type `DateTime` | Holds the moment the work is due, as Unix seconds. `0` means nothing is due. |
| Workflow A, started by the cleaning | Its last block is `SetHelperValue` on the helper, with the value `expr:${now.epoch} + 8 * 3600`. The run then ends. |
| Workflow B, started by a `Cron` trigger, for example `*/5 * * * *` | An `IfElse` whose condition is `expr:${helper.fan_stop_at} > 0 && ${helper.fan_stop_at} <= ${now.epoch}`. `Then` turns the fan off and sets the helper back to `0`. `Else` stays empty. |

What this gives, and what to decide:

- **A second cleaning moves the moment.** A writes the helper again and B sees only the newest value.
- **A missed check does no harm.** The condition compares with the current time, so the first check after a restart
  finds work that came due meanwhile. The work starts up to one Cron interval late.
- **The state is visible.** The helper shows what is due, and changing its value reschedules or drops the work.
- **Where B resets the helper decides what a failure does.** Reset it after the work when repeating the work is
  harmless, as turning a device off is: a failed run leaves the helper set and the next check tries again. Reset it
  before the work when it must not happen twice: a failed run then does not repeat it.
- **One helper holds one piece of work.** Give each device or process its own helper.

When the second half waits for something to happen and not for a moment, use a helper that names the phase and give
workflow B a `StateChange` trigger on that helper or on the device. The two do not replace the check above: a helper
that holds a moment does not change when the moment comes, so a `StateChange` trigger on it can only notice that A
wrote it. `Cron` and `StateChange` combined as [`All`](#combining-triggers) start B at a tick at which the state
matches. That suits a helper that names a phase, but a trigger cannot compare a helper with the current time.

A wait inside a run fits a pause of seconds or minutes: a light that goes off two minutes after the last motion, or a
door that should close before the alarm is armed.

### A sleeping run

A `WaitForDuration` of any length parks the run until its wake time. It ends no earlier than its duration and possibly
later. The sleeping run holds its place in the run mode: a `Single` fire is skipped while it sleeps, with the reason
`single_mode_parked_sleep`, and a `Restart` fire cancels it.

**Suspension metrics.** `reeve_workflow_active_suspensions` is read from the database at each collection and reports
every kind, 0 included. It is the same cluster-wide number on every replica, so take one replica's value or the max,
never the sum, and it goes stale instead of reporting zero when the database cannot be read.

## Webhook triggers

```
POST /api/automations/triggers/webhook/{webhookId}
```

The endpoint is anonymous and rate-limited. The path segment is the caller-chosen id from the trigger's configuration.

The budget is **5 requests per 10 seconds per webhook id on each replica**, so a caller that posts more often
than about once every two seconds to one replica gets 429. The limiter runs before the id is looked up, so unknown ids
are counted too.

Any replica takes the call. It finds the webhook in the configuration it has loaded, and reads PostgreSQL before it
refuses an unknown id or a wrong secret. It then stores the call, decides the start and answers:

| Status | Meaning |
|---|---|
| `202` | The call is stored and its start is decided; the body carries the `invocationId`. It is the answer too when the match gate or the concurrency mode does not start a run. |
| `404` | Unknown id, inactive trigger or wrong secret. |
| `429` | Over the budget. |
| `503` with `Retry-After: 5` | The call could not be stored, or the start failed. A stored call shows 503 in the history. Call again. |

A caller that closes the connection after the call is stored does not cancel the start. A caller whose timeout is shorter
than the start takes, and that calls again, can start two runs; raise its timeout.

| Config field | Type | Required | Notes |
|---|---|---|---|
| `webhookId` | Text | yes | Becomes the path segment. An id that a trigger of another user holds is refused when the trigger is saved, and so are an id with leading or trailing whitespace and an id that is not a JSON string. When two triggers of one user carry an id, the one with the lower trigger id answers. |
| `secret` | Password | no | Compared in constant time against the `X-Webhook-Secret` header. |

**A webhook is a fire signal, not a data channel.** The body is **not** mapped into workflow input ports, and the
workflow runs with its own defaults. For an accepted call, the body, headers (minus the secret) and source address are
stored as an invocation record for inspection and replay only. Each record carries the user whose trigger held the id
when the call arrived, and the history, the counters and the replay cover only that user's records for the exact id. A
record without an owner (stored before owners were recorded, or by a replica that has not been upgraded yet) is never
shown or replayed; the upgrade deletes the ones that exist when it runs. A replay is refused when the trigger that now
holds the id belongs to another user. When an id that no trigger holds is claimed again (its owner deleted the trigger, the
automation or the account), the history recorded under it is deleted first, so the next owner never sees the previous
owner's calls.

Give every webhook a secret. The header secret is the only credential the endpoint checks, the body carries no
signature, and **an unconfigured secret leaves that id open to anyone who can reach the endpoint.** An unknown id, an
inactive trigger and a wrong secret all return the same not-found response so ids cannot be enumerated. A missing or
wrong secret is written to the backend log with the id and source address, and nothing of the call is stored. Replay
sends a stored invocation down the same path, answers once its start is decided and does not re-check the secret.

## Debugger

A step-through debugger pauses a run before each node carrying a breakpoint, captures a snapshot of the variables in
scope, and waits for a command. The commands are **step, step-into, step-over, resume and kill**. Variable
mutation is rejected because an injected value can land in the wrong type slot.

**Set a breakpoint** by right-clicking a block in the editor, before a debug run or during one. Breakpoints are not saved
with the workflow. A debug run uses the published version, so a breakpoint on a block that is only in the draft does not
hold.

> **Warning:** a debugged run whose replica stops or is lost, a deploy included, goes on **without its debugger**, past
> its breakpoints, and really commands devices. So does a retried attempt after the first.

Sessions and their newest 50 snapshots live in memory for 24 hours after the last use and are lost with their replica.
When the session is gone, the panel says that it was lost. A run that was moving goes on without the debugger. A paused
run goes on too when its own replica was lost, and is cancelled after the 300 seconds below when only the session's
replica was. The panel notices when its connection comes back, on its regular read of the session, or when a command
answers `NotFound`.
Any replica answers a command. A pause nobody answers within 300 seconds (`Debug:OrphanedSessionTimeoutSeconds`) cancels
the run, because an unattended half-stepped workflow can leave devices and external services mid-state. A second
`execute` of a session answers 409.

A Step, Resume or Kill is written to the audit log. A session ends `Completed` when the run it watched succeeded, `Failed` when that run failed or timed out (a
block threw, the network egress policy refused a request), and `Cancelled` otherwise. The panel shows `Failed` in the
error colour.

| Method | Path |
|---|---|
| POST | `/api/workflows/{workflowId}/debug-sessions`: create idle, optional `breakpointNodeIds` |
| POST | `/api/workflows/debug-sessions/{sessionId}/execute`: optional body `{ inputParametersJson }`, a JSON object keyed by parameter name (anything else is 400) |
| GET | `/api/workflows/debug-sessions/{sessionId}` and `…/snapshots` |
| DELETE | `/api/workflows/debug-sessions/{sessionId}`: cancel the run, then delete the session |

`execute` starts the run and answers once admission has decided: 202, or a refusal that ends the session `Cancelled`.
The refusals are the start refusals described under [A run is pinned](#a-run-is-pinned-to-the-version-tree-it-started-with),
as 400 with `diagnostics`
when the version does not compile or the start refuses the inputs (a missing required parameter included), 503 with
`Retry-After` when that could not be answered, 400 for no published version or unresolved import references, 403 when
the owner may not run the scripts the workflow holds, 404 when the workflow is gone, and 409 when the run mode or a full
queue refuses it, scripting is switched off (`errorCode` `capability_switched_off`), a retiring plugin's block is in
the version (`code` `plugin-uninstalled`) or the version holds a script block no plugin provides (`code`
`script-plugin-missing`). A session no run binds after a 202 ends `Cancelled` too.

The realtime hub is `/hubs/workflow-debug`, gated on automation management, with per-method checks requiring session
ownership or household management. A personal access token with a device filter cannot create or run a debug session
or connect to the hub, and cannot create, change or switch on automations and workflows
([personal access tokens](../architecture/security/authorization.md#personal-access-tokens)). Server events: `Paused`, `Resumed`, `Completed`, `SnapshotCaptured`. Client
methods: `JoinDebugSession`, `LeaveDebugSession`, `Step`, `StepInto`, `StepOver`, `Resume`, `Kill`, `SetBreakpoints`.

## Sharing and import

Export produces a self-contained document. Import validates it, reports missing block types and references needing
remapping, then creates the workflow and publishes a version immediately. Internal ids are regenerated and only
natural keys survive. An expression of the export names a standalone [helper](helpers.md), so the import finds the
helper of that name here. A helper of a device stays an id, as a device does, and a document that reads one imports only
into the installation it was written in. Device and room mappings are applied before the version is created. Import is **rejected
outright** when a referenced block type is not installed. Device and room mismatches do not block it. A document with
a named block is refused with `stored-key-unknown` by a Reeve from before block names.

A document is judged as sent: it is validated as received, the unmapped device, room and `Property<T>` ids are mapped,
and it is validated again. The only rewrite is that a helper name in an expression becomes the id of that helper, see
[names and ids](helpers.md#names-and-ids). This holds at every door (single import, plugin API, bundle,
blueprint install, rollback, update and repair, and `import/validate`). A document that does not compile (for example
a `SetDeviceState` node, an alias or `Any` type name, or a text literal on a `Boolean`, `Int` or `Number` site) is
refused with a 400 and the diagnostics a publish would answer. A bundle holding one is refused whole, and its
refusal names the workflow. Only a publish that could not be finished after the commit leaves a draft (see the
[save outcomes](#publishing-and-versioning)). A backup restore is not an import and keeps such a workflow as a draft.

A bundle of workflows is imported as one unit. Callees are imported first and each sub-workflow call is pointed at its
callee's copy. Workflows that call each other, or one that calls itself, stay drafts: publishing a caller whose callee
has no published version is refused, and a cycle never gets one. A call to a workflow that is in neither the bundle
nor this installation refuses the whole bundle with a 400. A bundle whose manifest does not name each workflow's
`sourceId` has its calls refused unless the callee already exists here.

A workflow document or bundle is not a backup: no devices, telemetry, accounts or audit history travel with it. Move
an installation with the database backup (see [backup and restore](../operations/backup-and-restore.md)).

## Scenes

Scene access is checked per user and per scene, with optional hidden overrides and allowed time windows evaluated in
the household time zone. A scene the user cannot see returns **not found**, so its existence is not disclosed. A
visible scene outside its window is forbidden.

**A scene does as much as it can.** An undispatchable action (device removed, access denied, typed commands
unsupported, value unparseable, descriptor rejected) is reported in a **skipped list** and does not abort the rest.
Dispatched plus skipped always equals the stored action count. Devices are dispatched in parallel, at most 8 at a
time. A fault outside the per-device skips, or a caller cancellation, aborts the whole activation.

A scene marked to bypass executor permissions actuates through a privileged dispatcher instead of the access-checked
path. The mark is off for a new scene, and an update request that omits the field is refused with 400.

**A scene action outlives its device.** No device deletion removes scene actions. An action whose device is gone is
reported as `DeviceMissing`, counted in `MissingDeviceActionCount`, and skipped at activation with `DeviceNotFound`, so
no command reaches a plugin. An update keeps such an action when the scene already held it, and refuses a new one on a
device that does not exist. See [missing references](#missing-references).

## Missing references

A stored id of a device, helper, scene, workflow or geofence with no row behind it is a missing reference.
It is computed on read, batched, so a list costs a fixed number of queries whatever its length. A retired device is
still a row and is never missing. It raises `device.replaced` instead. The scan covers:

| Where | Reference label |
|---|---|
| Scene actions | `action:<id>` |
| Automation triggers (the trigger's device, a `StateChange` trigger's `helperId`, and a geofence trigger's `geofenceId`) | `trigger:<id>` |
| Bound inputs that take a device, a device capability or a scene | `input:<parameter>` |
| Blocks of the bound workflow's current version: literal device targets, and the literal `HelperId` of `SetHelperValue` or `IncrementHelper`, `Scene` of `ActivateScene` and `WorkflowId` of `SubWorkflow` | `workflow:<node reference>` |
| The same blocks, device targets excepted, of the current version of every workflow that one calls, at any depth | `workflow:<node reference>`, with `calledWorkflowId` and `calledWorkflowName` |
| Dashboard widgets: device, camera, chart and statistics-table references, and the `helperId` of the three helper widgets | `widget:<path>` |

A literal id counts wherever it is stored, in the block or on its incoming connection. A workflow that calls itself
through others is read once. The alert of an automation names up to three called workflows with a missing reference.
The scan does not look at a device inside a called workflow or at a scene or helper handed to it as an argument, and
does not follow wired or expression targets, `Raw*Property` vendor blocks or custom-widget bindings.

Before a scene, workflow or geofence is deleted, its dialog lists what stops working
(`GET /api/scenes/{id}/dependents`, `/api/workflows/{id}/dependents`, `/api/geofences/{id}/dependents`): your automations
and published workflows that name it, directly or through a called workflow, and for a scene the shared dashboards and
your own dashboards with a tile for it. Automations and workflows are listed only with the right to manage automations,
and those of other users are not listed. The list does not block the deletion. A workflow that an automation runs directly cannot be deleted, and its dialog lists
such automations under **Used by**.

The automation summary reports `BrokenTriggerCount` (triggers), `MissingReferenceCount` (distinct places),
`MissingInputCount` and `MissingBlockCount` (the inputs and workflow blocks among them). Every dashboard response
carries `MissingReferences`, `AutomationResponse.MissingReferences` lists them, and each trigger sets
`HasMissingDeviceReference`. A run that fails on a removed target (`device.not-found`, a missing device or a missing
helper) is logged as one warning with the workflow, trigger, node and message and no stack.

The [device follow-ups](#device-follow-ups) reconcile one Condition alert per automation, scene and shared dashboard
with a missing reference (see [alerts](alerts.md#device-and-automation-alerts)). The demo seeder rebuilds demo scenes,
dashboards and automations that miss a device or a helper, replacing the user's edits to them.

## Troubleshooting

| Symptom | Cause and fix |
|---|---|
| The automation runs, the log says success, nothing happened | It was saved as a **draft**, and the automation ran the older published version. Publish, and read the banner. |
| An automation stopped after a workflow was saved | The publish changed a declared input its values no longer fit (see [publishing](#publishing-and-versioning)). Check its inputs, give every required one a value and save. A switched-on automation then starts by itself. |
| A workflow input value silently becomes empty | An edge maps a source output that no longer exists. The dangling wire is skipped. Fix or delete the mapping. |
| A workflow does not compile and reports `expression-unknown-namespace` on `${device.…}` or `${deviceRaw.…}` | Only a helper expression reads a device directly. Read state with a device-property block and reference that node's output (see [expressions](expressions.md#device-state-in-a-workflow)). |
| Inside a branch, a reference to an earlier top-level node resolves to nothing | The sub-canvas is seeded only with the branching node's inputs. Carry the value in on the parent node: ticking its name in that node's **passthrough** list gives the parent the input port to wire it into. See [crossing the sub-canvas boundary](#crossing-the-sub-canvas-boundary). |
| A waiting run ends only with its timeout | For a trigger wait, the referenced trigger belongs to an automation that does not run, or has a type that does not exist. For an expression wait, the condition did not become true. |
| An automation never fires and System status shows `automation.trigger_unarmed` | A trigger can never fire: its type does not exist, or its schedule or configuration is invalid. The message names the type and the reason. Correct the trigger or choose another type. |
| A scheduled automation did not run and System status shows `automation.schedule_missed` | No replica could start it within 10 minutes of its due time. Start it by hand if it still matters (see [schedules](#schedules-and-missed-occurrences)). |
| A sun-triggered automation never fires | The home has no location. There is no execution record and the debugger shows nothing. System status carries `home.location_missing`. |
| `${trigger.<field>}` is empty inside an `IfElse` branch, a `ForLoop`, `IterateOver` or `WhileLoop` body, or a `TryCatch` branch | Sub-canvases start with no trigger and no envelope. Read the field in the outer graph and pass it into the sub-canvas as an input. |
| A camera media link answers "the camera workload answered unexpectedly" | The plugin's retention has expired the file, and the upstream 404 is restated as a gateway error. The same wording covers a genuinely broken workload, so the age of the link tells them apart. |
| A camera plate trigger blocks every save of its automation, including a rename | Its watched-plate list is longer than 100 entries. The cap is enforced in the editor only, so a list written through the API runs fine but cannot be saved from the editor, which re-validates every trigger on submit. Trim the list through the API. |

## What to use for common needs

| You want to | Use |
|---|---|
| Convert or test a value between two blocks | An explicit conversion or condition block. Ports are typed, and a connection only carries the value. |
| Start an automation when a condition over several values changes | An expression-derived [helper](helpers.md) that holds the condition, and a `StateChange` trigger on it |
| Start an automation from something a plugin reports | A `StateChange` or `DeviceEvent` trigger on the plugin's device |
| Hold back a trigger that fires often | The minimum interval of the camera triggers, or the workflow's [run mode](#concurrency), which skips or queues a fire that comes while a run is in progress |
| Continue when another workflow has finished | A `SubWorkflow` block, which runs the other workflow inside the caller's run |
| Continue at a certain time, or hours later | A helper that holds the moment, and a second workflow on a `Cron` trigger ([example](#modelling-a-process-that-takes-hours-or-days)) |
| Look at what a run holds halfway through | A breakpoint in the [debugger](#debugger), which shows the variables in scope |
| Share a workflow | An exported file, or a [blueprint repository](blueprints.md) with checksums |
| Back up the whole installation | A backup of the database, with your own PostgreSQL tools or the scripts that come with Reeve ([backup and restore](../operations/backup-and-restore.md)) |

## Switch and holds

An automation has a **switch**, which only a person changes, and **holds**, which only Reeve places and lifts. It runs
when the switch is on and it has no hold. An automation that does not run is started by no trigger: not by a device,
a helper or another event, a schedule, the sun or a webhook.

| Hold | Placed when | Lifted when |
|---|---|---|
| `device model` | the device model has an open error finding on a trigger, on the workflow, or on any workflow it reaches through statically configured sub-workflow nodes. Warning findings place none | no such finding is left |
| `device removed` | a device the automation needs no longer exists (see [Removed device hold](#removed-device-hold)) | the automation needs no removed device any more |
| `workflow inputs changed` | a publish changed a declared input that the stored values no longer fit (see [publishing](#publishing-and-versioning)) | the automation is saved with a value for every required input, or the workflow is published so that the stored values fit again |

An automation has at most one hold of each kind, each with a time and, where known, a detail that names the cause: for
the device model the message of the oldest blocking finding (the device and the missing capability or channel), for a
removed device its name, for inputs the parameters. It runs again only when the last hold is gone.

Holds are placed and lifted whether the switch is on or off. Switching on or off during a hold is accepted; an
automation switched on during a hold starts when the last hold is lifted.

A hold is placed at once. It is lifted at the end of the operation that removes the cause: a save of the automation or
a trigger, a publish, rollback or deletion of a workflow, a scan after a device change, or the
[device follow-ups](#device-follow-ups). The operation itself lifts only at its end, after it has judged the whole
change. The follow-ups run on their own, so when a save or publish swaps one fault for another they may lift the old
hold just before the new fault is found: the automation then runs for that moment and is held again.

A switched-on automation that stops running gets an `automation.disabled` audit row and alert (see
[alerts](alerts.md#automationdisabled)).

**A switched-on automation starts by itself** when its last hold is lifted, also right after the repair is saved or
published. Switch off an automation that must not. The start writes an `automation.resumed` audit row (actor: the
system) with the lifted reasons, raises the Info event `automation.resumed` and resolves the `automation.disabled`
alert. Scheduled times that passed during the hold are not made up.

The inputs hold remembers the inputs the workflow declared before the publish and is judged against them, so publishing
the old inputs back lifts it. Saving the automation drops that memory, also when nothing in it changed; then only a
required input without a value holds it, until a later publish changes something under the saved values, which is
remembered again. A save also drops the values for inputs that the published workflow does not have.

Saving an automation, a trigger, the switch or a scene as it already is writes nothing, audits nothing and keeps the time
of the last change, unless the save drops the memory of an inputs hold.

In the API, `isSwitchedOn` is the switch, `holds` lists the holds (`reason`, `detail`, `placedAtUtc`) and `isEnabled`
says whether the automation runs now. `PUT /api/automations/{id}/enabled` sets the switch only.
`modelDisabled`, `disabledReason` and `disabledDetail` are derived from the holds, and `repairable` is always false.
In the web app the switch on the list and in the edit form shows `isSwitchedOn` and can be changed during a hold. Each
hold is listed beside it with its reason and detail, and a switched-on held automation is marked `On hold`.

## Automation and workflow folders

Deleting a folder moves its automations and workflows to the root. An automation or
workflow moved out of the folder while the deletion waited keeps its new folder. Saving an automation, or
writing a workflow, in a folder that is being deleted is refused: an automation save answers 404, and a workflow write
answers 400 with `host-metadata-folder-not-found`.

A workflow's folder is the `folderId` key of its host metadata. Reeve checks the metadata before the editor is asked to
save, and refuses with HTTP 400 and the problem body's `code`: `host-metadata-key-refused` for any metadata key but
`folderId`, `host-metadata-folder-malformed` for a value that is not a 36-character GUID in its `D` form, and
`host-metadata-folder-not-found` for a folder that does not exist for this caller.

Null and an empty map both mean no folder. The bundle import form field `folderId` follows the same rules, and a bundle
archive itself carries no folder. A blueprint install's `folderId` and the device-model gate's draft rewrite keep a
workflow where it is. A deletion removes the `folderId` key and nothing else.

**Saving over a newer revision.** `WorkflowResponse.revision` counts the writes to a workflow. `PUT /api/workflows/{id}`
takes `expectedRevision`, the revision the caller's copy was read at. While the row still holds it the save goes
through. Otherwise nothing is written and the host answers `409` with the problem body's `code` `revision-mismatch`. A
`409` without a code means the draft or the version history moved. Without `expectedRevision` the check is skipped.
The bundled web editor does not send it, so its saves are not checked, and it offers Reload on a `409`. Deleting a
folder moves the revision of every workflow it unfiles.

## Removed device hold

An automation, switched on or off, gets the hold `device removed` when a device that no longer exists is named
by a bound input, by a published workflow block, or by its enabled triggers so that it can no longer fire. In `All`
mode any such trigger counts. In `Any` mode every enabled trigger must be affected, so an `Any` automation that loses
one of several triggers keeps running on the others. The detail names the device ("Device 'Oven plug' was removed.",
or "Device '{name}' and {n} more were removed."; a device whose name is no longer known is given by its id).

The `device-follow-ups` [maintenance step](#device-follow-ups) places the hold after a device was deleted (device
removal, plugin uninstall, instance removal, a plugin reporting a device gone, a merge or the retired-device purge),
and after an automation was published, imported or saved with a reference that was already missing. The name of a
deleted device is known to a replica that was running when it was deleted.

A fire does not check for removed devices. The hold is normally placed within seconds of the removal, and a
replica refuses fires once it has loaded it
([configuration writes](../architecture/cluster.md#configuration-writes)). Until then a trigger that fires may still
start a run. The blocks before the one that uses the removed device take effect, and the run fails at that block if it
reaches it.

A sub-workflow's blocks and wired or expression targets are not checked ahead of time, so a run that reaches a removed
device there still fails and is logged as one warning line.

A merge re-points the merged device's references before it deletes the merged device (see
[devices](devices.md#sources-merging-and-failover)). Trigger configurations, stored inputs and workflow drafts get the
target's id. Published versions are not rewritten, so an automation whose published workflow names the merged device is
held after the merge commits until its rewritten draft is published.

### Device follow-ups

The `device-follow-ups` step first places and lifts [holds](#switch-and-holds) for every automation. It then raises and
clears the alerts about devices, missing references, automations that are held, a missing home location, a missing C#
Script plugin, called workflows with their own run policy and
[helpers with a reference that cannot be found](helpers.md#references-that-cannot-be-found). It has no period. It runs
after a restart, a minute after a run that failed, and after a
change of what it judges: a device, a helper, a geofence, an automation or its triggers, the name, current version or
run policy of a workflow, a scene, a shared dashboard, a finding of the device model, the installed plugins
or the home. Device reports, helper values, runs and health changes do not run it. A change made directly in the
database, past Reeve, is seen with the next change made through Reeve or after a restart. An alert that cannot be
written does not stop the others; the run fails and is tried again. The alert about an automation the step has just
stopped is the exception: a failure to write it is logged and not tried again, and the automation itself still shows why
it does not run.
