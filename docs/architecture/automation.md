# Automation

This page describes the model and rules of Reeve's automation: the workflow engine and how the backend hosts it,
triggers, the path from a fire to a run, waits and recovery, helpers, scenes, utility metering and blueprints. Block
catalogue, trigger fields, endpoints and traps are in
[automation and workflows](../reference/automation-and-workflows.md), [expressions](../reference/expressions.md),
[helpers](../reference/helpers.md), [blueprints](../reference/blueprints.md) and
[utility resources](../reference/utility-resources.md).

## Building blocks

| Part | What it is |
|---|---|
| Workflow | A versioned JSON graph of typed nodes. The engine, graph model and editor come from the workflow library (ReeveWorkflow on the backend, `@reeve-iot/workflow-*` on the frontend), and the backend hosts the engine. |
| Automation | Binds one workflow to one or more triggers, with run parameters (input bindings, debug mode) and a match mode, `Any` or `All`. |
| Trigger | One of the built-in types: device state change, device event, the camera triggers, geofence, webhook, schedule and sun. |
| Helper | Named, persistent automation state (boolean, number, counter, expression-derived), standalone or attached to a logical device. |
| Scene | A stored set of device actions dispatched together. |
| Blueprint | A parameterised workflow template fetched from a checksummed repository. |
| Utility meter and tariff | Counters read from device telemetry, and the cost formulas applied to them. |
| Expression | A closed infix language opted into on block inputs and used by expression helpers. |

A trigger is evaluated on the replica that learns about the event. Its fire is checked against the automation in
PostgreSQL, admitted by the workflow's coordinator against its run mode and the cluster-wide gates, and, when it waits,
parked in PostgreSQL and resumed by exactly one
replica.

## The engine and its host

### Blocks

The library owns the blocks that say nothing about the home: branches, loops, Try/Catch, conversions, `Expression`,
`Filter`, `Math`, `ParseJson`, `WaitForDuration`, `HttpRequest` and `SubWorkflow`. The blocks in this repository each
name a device, a room, a scene, a helper, a camera or the script host. Block type ids are stored in saved definitions
and never change.

A block id is registered once, and a plugin block cannot shadow a registered id. A plugin block is an action block with
fixed ports and one execution; a plugin block that declares sub-canvases, declared, dynamic or generic outputs, ports
resolved elsewhere, suspension or an expression port is refused alone, and its plugin's other blocks register (see
[plugins](plugins.md#a-plugin-block-is-an-action-control-flow-belongs-to-the-host)). A refused built-in block fails
startup and a plugin block the library refuses to describe is declined at plugin load. A plugin update replaces the
plugin's whole set and never removes a block another owner holds. A block factory that cannot describe itself is dropped from the palette with an Error log.
A native plugin's blocks are registered from its manifest before any run can start.

### Every start passes one gate for switched-off workflows

Whether a workflow runs is stored in `automation.workflow_enabled_states`. One gate refuses the start of a switched-off
workflow before the library's admission. It is asked where a start enters the engine: Reeve's start door (triggers,
webhooks, scripts and debug runs), the sub-workflow block, and an endpoint filter in front of the library's execute
endpoint. A missing row means enabled, and an unreadable row lets the start through with a warning, so a transient fault
never silences the home. Resuming, replaying and recovering an admitted run are not starts and are not gated.

A start that admission did not let run (a `Single` run in flight, no room under a `Drop` or `Log` overflow)
answers as a refusal, not as a run with empty outputs. Admission also refuses, across the workflows the version calls:

| Code | When |
|---|---|
| `scripting-switched-off` | The version holds the C# script block while scripting is switched off. |
| `script-plugin-missing` | The version holds the C# script block while scripting is on and no plugin has registered it (the plugin `csharp-script` is not installed, its pool is starting or has crashed, or its registration was refused). The message says the block is not available and names the plugin to install or its pool to check. |
| `plugin-uninstalled` | The version holds a block of a native plugin this replica is retiring after an uninstall (`Manual` and `Trigger` starts only; see [plugins](plugins.md#an-uninstall-retires-a-native-plugins-blocks-once-no-live-run-uses-them)). |

The library's execute endpoint answers these with `403` and the code, a debug-session start with `409`. A trigger start
is logged.

## Graph and data flow

- There is no implicit conversion and no transform or condition
  field on a connection.
- A definition is refused unless exactly one node has no incoming connection and it is the
  Workflow Input node, every node is reachable, and each input has at most one feed. The rules apply at save, import and
  before execution.
- An unopened `Catch` catches and ignores, and a declared output
  whose source key lives in an unopened branch returns null.
- A node id or block-type id over 100 characters is refused at compile (`node-id-too-long`,
  `block-type-id-too-long`), because the run's node log stores them in `character varying(100)` columns.
- New nodes get ids an expression can read (`n` plus 12 random hex digits), because the lexer reads no `-` inside
  `${…}`. An existing unreadable id is kept and listed disabled in the expression editor.

A per-node error policy (fail the workflow, the default; continue with a default; emit a structured error on a virtual
error port; skip the node and its downstream) applies after retries are exhausted. Try/catch/finally blocks wrap
sub-canvases. Handlers and plugins see a normalised error object, never a raw exception or stack trace. A policy found in
a node's configuration instead of on the node is refused by the compiler.

Expressions are opted into with the `expr:` prefix on a block input. They support arithmetic, comparison, logic,
ternary, concatenation, variable paths under `${…}` and a fixed function table, with no loops, closures, assignment,
regex, reflection or I/O. Depth, syntax-tree size and length are capped. An expression is typed before it runs, so an
unknown function or a type mismatch is refused at compile. A value missing at run time, an overflow or a division by
zero fails the node.

## Saving, versions and import

### Saving publishes, and a draft is the explicit exception

The editor's primary save publishes a new version, and saving a draft is a separate action. Automations always run the
published version. An existing draft raises a banner naming the version that runs, and inputs declared only in a draft
do not reach the automation binding form until published.

Every create, update and import answers one of seven outcomes with its diagnostics: `Published`, `Unchanged`,
`DraftCompiles`, `DraftDoesNotCompile`, `DraftUnchanged`, `DraftNotJudged`, `PublishDeferred`. A write that does not
compile is a success holding a draft: the published version keeps running and the diagnostics say why. A publish still
owed answers 503 with the stored draft and a `Retry-After`, and the retry is the publish alone, because resending a
create would make a second workflow.

### A run is pinned to the version tree current when it started

At root start the engine records the root's version and a manifest pinning every statically referenced sub-workflow to
its then-published version. Suspend, resume, restart and recovery reload those versions. An unresolvable pin fails the
run with an explicit reason and never falls back to the current version, and a pinned version that does not compile is
recorded `Failed` with `did-not-compile` or `compilation-unanswered`. A sub-workflow's target must therefore be a
literal id in node configuration: a wire or an expression is refused at save, import and publish.

### A publish switches off only the automations whose inputs it breaks

A publish from the editor compares the input parameters of the new version with the ones it replaces, and switches off
an enabled automation only when its stored inputs do not fit a parameter this publish changed. A typeless parameter is
refused. Blueprint update and repair publish a re-rendered version without this check.

### Every import door validates the same way

All import doors and the validate endpoints share one order (read, rules, compile) that stores nothing, so validate and
import cannot disagree. An import calling a workflow the host lacks is refused before anything is written, and callees
are imported first. A graph whose device or room references cannot be resolved arrives switched off. A document that fails
validation is refused with the diagnostics a publish would answer. Drafts of a host transaction are published after
the commit, callee first, and a refused publish leaves a draft.

A workflow's folder is the `folderId` key of its host metadata (the only key accepted), a GUID in `D` form. A workflow
with a live execution refuses deletion with 409. After the deletion each replica cancels the runs it held for the
deleted workflow and writes one `automation.run.cancelled_by_delete` audit entry per run.

## Automations and save-time validation

### A trigger that could never fire is refused at save

A trigger that never fires would show a healthy card, so the save refuses a device-bound trigger whose device does not exist, a state-change key the device cannot resolve (channel membership comes
from the active source's descriptor), an unknown comparison operator (or one paired with a `fromValue`), an unknown edge
name or match mode, a watch list past the editor's bounds and a Cron expression that does not parse. An edit is one unit
of work: triggers reconcile before the single save.

### An all-match set must be satisfiable by shape alone

In `All` mode a fire starts the run only when every other enabled trigger is satisfied at that moment. Save judges
whether a set can ever hold from configuration shape alone, with no I/O, so a device that has not reported yet cannot
make a legitimate automation unsavable. A set with two events is refused, because two events never coincide. A sibling
must be a type that answers "satisfied at this moment" (the state-condition registry) and its configuration must
describe a state, not a transition. Time windows are not `All` siblings.

### Bindings, ownership and secrets

- Device and property bindings are checked from static facts, in one predicate, for node literals, bindings and
  start arguments. The device type fixes the subtype, and another concrete type is refused in every phase. An `Unknown`
  type is refused at save and publish but not at admission. A missing or retired device is never refused here, because
  existence is admission's job. A `Property<T>` value has one JSON form, `{deviceId, key}`.
- An automation runs only its owner's workflows, and a sub-workflow block checks the owner of the running workflow.
  Another user's workflow, versions and executions answer not found
  ([access filtering](constraints.md#access-is-filtered-in-sql-and-an-inaccessible-resource-is-not-found)).
- A field a trigger type declares Sensitive is stored in an `enc:` envelope and shown
  as `***`. A mask on a new trigger is refused, and on an existing trigger the stored value is restored before
  validation. An edit preserving an envelope the active key ring cannot decrypt is refused, and a value that cannot be
  decrypted at run time becomes a random string, so a webhook check refuses every caller. See
  [secrets and audit](security/secrets-and-audit.md).
- Automation row writes take a transaction, lock the rows in ascending id order (after any device advisory lock),
  refresh the tracked copies, and only then decide and write. A writer that skips this can deadlock or overwrite.

## Triggers

### Four sources, one path

| Source | Types | Evaluated on |
|---|---|---|
| Device report | `StateChange`, `DeviceEvent`, the camera triggers | The replica that processes the report, on its in-process feeds. A helper change is such an event too. |
| Location report | Geofence enter and leave | The replica that takes the report, after it won the crossing |
| Webhook call | `Webhook` | The replica that receives the call |
| Clock | `Cron`, `Sun` | The replica that holds the clock grain |

Each source builds one record of the fire: the automation, the trigger with the type and configuration it was matched
with, the time of the event, the payload, the firing device and an optional minimum interval. All four hand it to one
service, `IAutomationFires`, which ends in one call, `IAutomationRunStarts.StartAsync`. That call returns when the start is
accepted, queued or refused, and never waits for the run.

An event reaches exactly one replica, so there is one evaluation and one fire, and no replica is responsible for a
trigger. Two events are protected by a conditional write instead, because two replicas can meet them at once: a schedule
by its mark and a geofence crossing by its latch. When a replica dies, the reports go to another replica, which holds the
same triggers in memory. Only fires that wait in the dead replica's queues are lost
([running multiple replicas](../operations/running-multiple-replicas.md#automations-when-a-replica-dies)).

The trigger types are a static catalogue: the id, the texts, the configuration fields and the payload fields. The screens,
the validation at save and the protection of secrets read it. A plugin contributes no trigger type.

### Matching holds no state

An index of the enabled triggers by device and by helper is built from the automation configuration the replica has
loaded, and is built again when that configuration changes. The matchers are functions of the trigger's configuration and
the event. Nothing is started or stopped when an automation changes, and nothing has to be restored after a restart.

A handler on a feed does no I/O: it matches and queues the fire, because the ingest of a device waits for it. A trigger
whose configuration cannot be parsed is left out of the index with one warning and is named by the alert
`automation.trigger_unarmed`.

### One clock grain serves every schedule

`AutomationClockGrain` is a grain of the [backend cluster](cluster.md#the-backend-cluster) with one activation for the
installation. It reads every enabled trigger of the enabled automations with one query, when it activates, when the
automation configuration changes and at least every 60 seconds, and sets its timer to the nearest due time, at most 60
seconds ahead. It also evaluates helpers that depend on the time ([evaluation](#evaluation)) and keeps the alert
`automation.trigger_unarmed`.

- **The mark.** `automations.trigger_marks` stores per schedule the time up to which its occurrences are handled. Before
  a start the clock advances the mark with one statement that writes only when the stored time is earlier. If no row
  changed, another activation handled the occurrence and nothing starts. The mark is written first, so a crash between
  mark and start loses that occurrence and never runs it twice. A replica that is shutting down no longer advances marks,
  so an occurrence that falls due meanwhile is caught up by the next one.
- **The start point.** The clock looks at occurrences later than the mark (the trigger's creation while it has none) and
  later than the last edit of the automation. Enabling or editing an automation therefore never runs a past occurrence.
- **Catching up.** The newest occurrence that is at most 10 minutes old runs once. When every open one is older, the mark
  moves to now and `automation.schedule_missed` is raised with the first missed time. A start that fails or is not decided
  within 30 seconds is reported the same way. The 10 minutes are a constant: a field per trigger would serve few people.
- **Failover.** After a crash of its replica the grain activates on another one within seconds to about a minute, after a
  power cut within about 70 seconds. The marks make it run what was due in between.
- **Plugins first.** A clock that has just activated starts nothing until every enabled plugin instance runs, for at most
  2 minutes, because a run that starts earlier could not command a device. After a start of the only backend it also waits
  for the adapters, within the same 2 minutes.
- **PostgreSQL away.** The mark, the gate and the run all need it, so nothing starts. The clock keeps its last list and
  tries again at each tick, under the same 10-minute rule.

A `Cron` schedule fires at the household's local wall-clock time, read again at each tick, and an unset or unknown zone
degrades to UTC. A `Sun` trigger has no firing time until the household coordinates are set, and it writes no execution
record to say why.

### State-change triggers

- A missing canonical value is a clean non-fire, never a raw-payload comparison.
- The previous value is read from the row that the sink's upsert replaced, and the current one from the report itself. No
  trigger remembers a value and none is read back from the database, so two changes in one ingest batch keep the
  intermediate edge and the first alarm of a CO, smoke or leak automation after a restart fires.
- A first report, or one whose replaced row holds no typed state for the capability, has no previous value and does not
  fire. A repeated report has no edge.
- A batch that fails before its commit is processed again, and the repeated upserts then find no difference. The feed
  messages collected before the failure are therefore still sent, so the edge is not lost.
- An absent operator means equality, and an unrecognised one makes the trigger silent. An absent value satisfies
  nothing, not even `ne`.
- A change older than the configured maximum age has its side effect dropped, and the state is still stored. A later
  fresh report of the same value has no edge.
- A trigger reacts to a device or a helper, never both.

### The fire payload

A trigger type declares the leaves it populates. Each fire carries them into the run as `${trigger.<field>}`, into a
wait-for-trigger block's trigger data and into the stored suspension, and a declared field is always present (null when
the device reported nothing).

- `id` and `firedAt` are written last by the host. `id` is the trigger's own
  id and does not tell two runs apart.
- A key breaking the payload bounds is dropped on its own and recorded in the run history by name and rule, never by
  value. The namespace is empty inside a sub-canvas.

### Camera triggers

Object detection and plate recognition have their own trigger types, bound to the canonical camera type and event tokens,
so every camera plugin drives them. Their filters only narrow: an unrecognised plate match mode falls back to the
narrowest one, and a zoneless detection never matches a zone filter.

The minimum interval of the object, sound and motion triggers is a row per trigger and subject in
`automations.trigger_marks`. The subject is the object class and zone, the sound class or the motion. One conditional
upsert takes the interval, so it holds across replicas and restarts. It is taken before the match gate and never
released, so a run the gate or the concurrency mode drops still spends it.

A watched plate list holds registration numbers only, with no names and no mapping to a person. A plate that fires a workflow is written raw into the trigger envelope, execution variables, debug snapshots, audit
metadata, device-event history and the realtime push, bounded by retention (ninety days for event history and terminal
execution state, a year for audit by default, seven days for debug snapshots). A plate is a claim by whatever published
to the camera's broker, so a wrong firing on a gate automation can open the gate. See [camera media](camera-media.md) and
[a camera event's source](constraints.md#a-camera-events-source-does-not-matter).

### A webhook is a fire signal, not a data channel

The webhook endpoint is anonymous, rate-limited per webhook id on each replica, and optionally protected by a
shared secret compared in constant time. The body is never mapped into workflow inputs, because that would be an
untrusted path into blocks, scripting included.

- An accepted call stores the body, the headers minus the secret and the source address for replay. A call refused for
  its secret is only logged.
- An unknown id, an inactive trigger and a wrong secret answer identically, so ids cannot be enumerated. An
  unconfigured secret leaves the id open to anyone who can reach it.
- Every replica serves the endpoint and looks the webhook up in PostgreSQL. It stores the call, waits until the start is
  decided and then answers 202, also when the gate or the run mode refuses the start. When the call cannot be stored or
  the start fails, it answers 503 with `Retry-After`, so 202 always means that the call was handled. The caller's
  connection counts only until the call is stored.
- Users see and replay only their own webhooks: an invocation record carries the owner of the trigger at the time of the
  call, and a record without an owner is never served. A replay takes the same path without the secret check.

### Location fixes, presence and geofence crossings

Each location report is attributed to a reporter, a handset identified by source kind and label. The label is stored
trimmed and lower-cased, and an empty label, a null one and `default` are one reporter. A report without a label that
came with a personal access token takes the label `pat:` plus the token id (a sent label with that prefix is refused),
so a new token is a new reporter.

One presence row stands for each reporter. A report claims the row for the device that holds its source (restoring a
row a merge removed, or taking it over from another device), never moving a row of another user. A new reporter counts against the limit of 10 per user (revoked or expired token reporters are not counted). Over
the limit the answer is 409 with `errorCode` `location.reporter-limit`.

A geofence crossing is computed per reporter from that reporter's previous fix. PostgreSQL decides which crossings are
news (an upsert with zero affected rows means the direction was already announced). A reporter with no previous fix
seeds the latch and never announces. The replica that won a crossing starts the geofence triggers for it. After the first
save of a report the work no longer depends on the phone's connection, so a phone that drops the line loses no arrival,
and a notification that fails is logged and does not stop the triggers.

A report with `sentAtUtc`, as the phone's has, is dated by its age (now minus the gap between the client's send and
capture stamps), so a clock offset neither reorders fixes nor moves them into the future. A report without it keeps the
client time, clamped to now when it is more than five minutes ahead. A fix captured before the reporter's latest stored
fix is history only: it moves neither presence nor a geofence latch and is not published, so a replayed backlog cannot
announce a leave the phone is already past.

Geofences are circles with no hysteresis margin. A geofence trigger follows the automation's owner, and one
whose configuration names another user never fires. One report gives at most one fire per trigger.

## From fire to run

### Every fire takes the same steps

1. The minimum interval, for a camera trigger that has one.
2. Whether the owner of the workflow may view the firing device.
3. The payload bounds.
4. The wake of every run that waits for this trigger. It comes before the start, so a run cannot be resumed by the fire
   that started it, and it goes out even when the gate then refuses the new run.
5. The match gate. It reads the automation from PostgreSQL at that moment. A disabled, deleted or edited automation or
   trigger skips the run, and so does an automation that cannot be read. An `All` automation evaluates its siblings, and
   a leaf that cannot be evaluated holds the run back.
6. The start, which returns with the admission decision while the run goes on.

A device or location report does not wait for these steps. Its fires go into one of eight bounded in-memory queues, chosen
by the automation, because a run or a database read in the feed would stall every later state change of the device. Each
queue is read in order, so the starts of one automation keep the order of their events on that replica. A full queue drops
the newest fire and counts it, and queued fires are lost with their replica. A webhook call and the clock await the steps
instead, because the caller needs the answer.

A replica executes at most 32 trigger-started runs at once. A start above that waits for a free place, so more than 32 runs
that sleep without parking hold back the others.

### A run starts where it is asked

A run starts on the replica that is asked to start it, wherever its blocks' pools are, and calls the scope grains of those
pools from there ([the run start](cluster.md#a-workflow-run-starts-where-it-is-asked)).

### Run modes are budgeted per workflow, with two cluster gates

One coordinator per workflow applies its mode (`Single`, `Restart`, `Queued`, `Parallel`), and the budget is per
workflow, not per trigger. Coordinators are per replica, so two cross-replica gates hold the budget: a run lock for
`Single` and `Restart`, and a held-slot gate for `Parallel` and `Queued`. A host that leaves one
unfilled does not start, and the error names the missing seams. Above one replica the newest `Restart` trigger is
decided by a generation read from the database, not by a clock.

The run lock is a cluster mutex. A held key and a replica that is not serving both answer `null`, never a throw,
because a throw reads as "degrade open" and would run unlocked. The lock reads invalid from a fence's first step and
from drain start, so a run ends at its next heartbeat, at most 10 s later. A readmitted replica does not resume a run it
lost ([held tenures](constraints.md#the-tenure-contract)). The run-slot gate holds one self-renewing PostgreSQL slot per
run, and an acquire the database cannot answer admits the run on its in-process permit
([Postgres arbitrates held slots](constraints.md#postgres-arbitrates-ownership)).

Restart supersession, debugger commands and breakpoint sets travel on the workflow library's Redis publish/subscribe with
Reeve's channel names and message bodies. Changing one of these shapes is a wire change that would silence mid-rollout peers.

## Waits, suspension and recovery

### Wait blocks suspend to the database, and exactly one wake resumes a run

`WaitForTrigger`, `WaitTemplate`, `WaitForProperty` and a long `WaitForDuration` store their state as a suspension row
and survive a restart. Trigger fires and the typed canonical feed (active source only) publish wakes for the rows parked
on them. A `WaitTemplate` is evaluated on the waker's pass every `Workflow:WaitPollIntervalSeconds`. One
compare-and-swap decides which wake resumes the run. A wait answers at once if its predicate already holds, and a wait
inside a container is refused, because nothing could resume it.

A wait's timeout is a named wall-clock concern under [One clock](constraints.md#one-clock): `WaitForTrigger`,
`WaitTemplate` and `WaitForProperty` read the `TimeProvider` they were built with, which the host builds as the system
clock, because the waker compares `TimeoutAtUtc` with the database's time and a timeout stamped on the workflow clock
would be due at once wherever that clock is pinned.

The three wait blocks also implement ReeveWorkflow's experimental leaf wait contract (`RWMACHINE001`), which only tests
use. `WaitForTrigger` answers a trigger wait on every trigger id it parks on, `WaitTemplate` a recheck wait on its
`Expression` input at the host's recheck interval, and `WaitForProperty` either its outputs, when the predicate already
holds, or a trigger wait on the device key and the `device/property` key with the predicate as its check and the
property target as host data. Each wait times out after exactly `TimeoutSeconds`, counted from the same instant as the
row the workflow executor parks.

A `WaitForDuration` of at least `Workflow:Engine:DurableSleepParkWhenAtLeastSeconds` (30 s by default; empty disables)
parks as a `Sleep` suspension instead of holding the run, its slot and its outputs in memory. It parks only on the root
canvas of a root run in `Single` or `Restart` mode with no debugger, recorded run log, execution timeout or
multi-attempt retry. Otherwise it sleeps in process. Outputs before the sleep come back as JSON shapes after the wake.

### Execution state changes only by compare-and-swap

Execution state is transient state in PostgreSQL, protected only by database backup. Every transition is one conditional
`UPDATE` on the expected status. A lost race is an answer, and the caller re-reads. Optional fences narrow a swap:

| Fence | Prevents |
|---|---|
| Expected owner replica | A recovered owner flipping back a row a peer legitimately reclaimed |
| Expected block path | A late resume of a wait the run has walked past re-entering it |
| Expected wait key | An old row put back after the run parked again re-running the segment between |
| Expected version | A retry landing on a row other than the one it read |

Ending a row works only while this replica owns it. Only failed runs get audit rows, and audit metadata never carries
variables.

### Recovery

The library's sweep finds the runs a dead replica left behind. A recovered run is replayed from the start only when
every block in its pinned definition, including every block inside a container, is idempotent. Otherwise it ends
`Failed`. A replay that admission refuses is retried only for `RefusedReplayGiveUpAfterSeconds` after the run started,
then ends `Failed` with `not_admitted`. Recovery does not run while a pooled plugin's blocks are not
yet registered at boot. Retention deletes a terminal row after ninety days, so the journal reconciler first closes the
open journal entries that row names.

Structured workflow values pass through the library's bounded redaction, which masks sensitive keys at every depth. The
engine checkpoint is never logged. Container deadlines are unset by default, because a guessed deadline can cut a branch
between opening and closing a valve.

### The workflow debugger

The debugger's pause-and-resume rendezvous lives in one replica's memory, the one narrow exception to
[no in-memory correctness state](constraints.md#no-correctness-critical-state-in-one-replicas-memory). The commands are
step, step into, step over, resume and kill. Mutating variables is refused, because an injected value can land in the
wrong type slot. A command sent to a replica that does not hold the session is not confirmed, and a lost command leaves
the run paused until the orphan timeout (300 s by default) kills it.

This describes the workflow library's engine, which runs every debugged workflow. A machine run holds its pause in its
[run grain](cluster.md#the-debugger-of-a-machine-run), which every replica reaches; no start site uses it yet.

## Blocks the host provides

### Scripts run in the `csharp-script` plugin behind `workflows.scripting`

The host ships no script block. The id `CSharpScript` belongs to the native plugin type `csharp-script`: the registry
gives it to that plugin's block only when the block declares itself privileged and scripting is on, and refuses it to
a host block at start. Its scripts run in the plugin's pool and reach the backend through the script host targets, as
the run's owner and in the run's execution, as
[a script block of a pooled type reaches the host as the run's owner](plugins.md#a-script-block-of-a-pooled-type-reaches-the-host-as-the-runs-owner)
describes. The id counts as privileged whether or not it is registered, so `workflows.scripting`, which administrators
hold and which is not part of `automations.manage`, is checked when a workflow holding it is created, updated, imported
or installed from a blueprint, and again at execution against the workflow's owner, before the plugin is installed as
much as after. See
[scripting is unsandboxed](constraints.md#scripting-is-unsandboxed-and-the-permission-is-the-control).

While the block is not registered, a start of a version that holds it, including via a sub-workflow, is refused with
`script-plugin-missing`, naming the plugin. The per-minute alert reconciliation raises the condition alert
`workflow.script_plugin_missing` with the number of workflows whose current version holds the block while scripting is
on and no `csharp-script` installation exists, and clears it once one does or no such workflow is left.

A resume is not admitted again. A run parked ahead of a `CSharpScript` node that wakes while the block is not
registered, because the plugin is not installed, its pool is starting or has crashed, or its registration was refused,
finds its pinned version failing to compile with `block-type-unknown`; the resumer abandons the run with the reason
`pinned_version_uncompilable`. A run that wakes after the block is registered again resumes.

`Managed:Capabilities:CSharpScripting`, read once at start, can switch the block off. It is then missing from the
registry, the palette and the compile, and no plugin, `csharp-script` included, can register the id `CSharpScript`.

- Create, update, import, publish of a stored draft, rollback and blueprint install refuse a workflow holding the block
  with `409` and `capability_switched_off`.
- A start of a version that holds the block, including via a sub-workflow, is refused with `scripting-switched-off`. The
  refusal leaves no run-history row and raises the `workflow.scripting_switched_off` event alert once per workflow
  version and process.
- `GET api/workflows/script-holders` (behind `automations.manage`) lists the caller's workflows that hold the block in
  the current version (`publishedHolderIds`) or in the draft (`draftHolderIds`). A workflow that only calls a holder is
  not listed, although its start is refused too.

A workflow chain that triggers itself (A triggers B triggers A) is refused, and script blocks are non-idempotent.

### Other block rules

- Notification sinks receive text only, never device ids or media links (a link would need a credential in the URL).
- Each factory states its idempotence, because recovery replays only idempotent graphs and the default is `false`.
  Set-property commands an absolute value, never a flip. A raw vendor-property write is non-idempotent.
- A Room or DeviceType filter that is present but unresolvable throws instead
  of broadening the set. Raw vendor-property blocks are a labelled escape hatch: pass-through, no coercion, audited.
- Camera blocks apply the media route's own rules, so a workflow cannot address a camera its owner may not view.
- The HTTP block is SSRF-guarded at connect time and reports a boundary refusal separately from a network failure
  ([egress](security/network-egress.md), [guarded clients](constraints.md#every-outbound-client-is-guarded)).

## Helpers

### A helper is its own entity, addressed by name

A helper is named persistent state, standalone or attached to a logical device, never a device source. Its slug is
immutable. `${helper.*}` resolves one segment as a standalone helper and two as a live device's helper. An expression
can name a device only by a friendly name unique among live devices, so a device rename wakes every helper registered
against the old name. Attached helpers cascade away with their device. Helper writes ride the device event sink as
synthetic events, which is how ordinary state-change triggers fire on them.

A write that changes a helper's expression is checked for cycles under a transaction-scoped advisory lock that reads the
whole graph, so a helper another replica committed meanwhile is visible. A cycle is refused with 422 naming the path.
Expressions are parsed and size-checked at write time.

### Evaluation

- Evaluation is trailing-edge debounced: a request inside a helper's debounce window is kept and one evaluation runs
  when the window ends. A request during an evaluation marks the helper dirty and one more pass follows.
- Helpers that read the clock are requested by the [clock grain](#one-clock-grain-serves-every-schedule) every
  `Helpers:TimeTickIntervalSeconds`, and evaluated on its replica. When the clock starts and when the set of replicas
  changes, it requests every helper with a dependency once, so a change that a dead replica had not evaluated is caught
  up.
- Every pass takes a per-helper PostgreSQL advisory lock before it reads the helper, its inputs and its stored value,
  because every replica runs a dispatcher and a worker. The change event is emitted after the commit, and the value is
  written only when it changed.
- The dispatcher dispatches only when a helper in the current graph depends on the device or the event
  comes from a helper. The freshness gate runs before dispatch, so a stale
  replay cannot chain into automations.
- Counter increments are debounced per replica (200 ms) and flushed under a per-helper cluster-wide advisory lock, so
  none is lost across replicas.

Changing a helper's value type is refused, listing the blockers, while any of these names the helper: an unfinished
run or parked suspension of a version that reads or writes it, a `SetHelperValue` or `IncrementHelper` node, a state-change trigger
comparing a value, an expression helper that would not type-check against the new type, or a row that cannot be read.
Stored values are never rewritten or converted, and scripts are graded at run time. The check is a snapshot: a run or
version landing meanwhile is refused at its own admission, compile or resume.

## Model errors and missing references

### An automation is blocked by open model errors, and only scans release it

An automation is blocked when an open Error finding sits on it, on its workflow, or on any workflow it reaches through
static sub-workflow nodes. A block disables the automation and records the cause, decided under the automation row locks
in the caller's transaction, so two scans cannot both report one disable. A publish or delete only blocks or releases. A
scan resumes an automation only when it was enabled when the model disabled it and is untouched since (every operator
write clears the resume marker). See
[device model disable and re-enable](../reference/automation-and-workflows.md#automatic-resume).

Removing a device or helper deletes nothing that refers to it. A reference is missing when its device has no
`logical_devices` row or its helper no `helpers` row (a retired device is still a row). One batched reader computes this
on read for scene actions, automation triggers, bound inputs, the literal device and helper blocks of the bound
workflow's current version, and dashboard widgets. Scene actions keep their device id with no foreign key.

Every object with a missing reference shows it in its list and detail, and a one-minute pass reconciles one Condition
alert per automation, scene and shared dashboard. Sub-workflows, wired or expression targets, raw vendor blocks and
custom-widget bindings are not scanned and surface when a run fails. Device ids are never reused, so re-pairing or a
merge leaves the old references missing until re-pointed. Activation skips a removed device's action with
`DeviceNotFound`.

## Scenes

### Activation is access-checked per user and partial by design

Scene access is checked per user and per scene, with optional hidden overrides and time windows in the household time
zone. A scene the user cannot see answers not found, and a visible scene outside its window is forbidden.

An action that cannot be applied is reported in a skipped list instead of aborting the rest. The reasons are device
removed, offline, access denied, typed commands unsupported, value unparseable, and command failed or unanswered.
Dispatched plus skipped always equals the stored action count, and every activation surface must show the skips. New
reasons are appended, so readers treat an unknown one as a generic skip.

### A command the plugin did not carry out is a failure

A device command the plugin reports as failed is recorded `Failed`, and every command endpoint answers 502 with
`errorCode` `device.command.failed`, the plugin's reason and the command log id. 200 means the plugin took the command.
An unanswered command is `TimedOut` and 504, and a device with no active source is a 400 worded as offline. In a scene a
failed action is skipped as `CommandFailed`, and a Set Property step fails. A device-side failure is alerted on from the
per-plugin command failure counter, not the server-error alert.

### Dispatch and capture

Activation dispatches different devices concurrently, at most 8 at a time, each in its own DI scope. A device's actions
stay one batched command in saved order, and order across devices is not guaranteed. Typed refusals and timeouts are
skips. Any other fault fails the activation, but only after every other device got its command. An activation over the
API goes on when its caller leaves and ends after 30 seconds at the latest with a 504
([A command outlives its caller](device-drivers.md#a-command-outlives-its-caller)). That limit, or the cancellation of
an activating workflow step, can leave up to eight command-log rows `Pending` until the command cleanup marks them.

"Capture current state" takes controllable capabilities whose catalogue role resolves to `Control` (no role also does),
and only resting tokens of command capabilities, since replaying "stop" halts a cover part-way. A `Setting` or
`Diagnostic` is left out, because replaying a calibration or schedule rewrites the device's configuration. A new action
must name an existing device, and its value JSON is checked for shape only.

## Utility metering and tariffs

### Counter use is computed from time-ordered readings

The last reading at or before a window's start is the baseline for its first step.

- A fall to under half the previous reading is a reset, and the new reading is the use since.
- A smaller fall counts no use and becomes the baseline. A negative reading is skipped.
- Buckets are `(start, end]` on a fixed UTC epoch grid, and a bucket with no step is absent.

One read feeds the total, the tariff and the buckets.

### Tariffs

An advanced tariff stores a variable-cost expression, evaluated per time bucket while a scheduled coefficient is
active, and a fixed-cost expression, evaluated once per billing period. A standing charge in the variable expression
would be multiplied by the bucket count, and nothing validates that a term belongs in the fixed one. A hand-written
parser reads both. The gas volume-to-energy factor is a user-configured constant with no default. Expressions are
parsed at write time (blank is a legal no-op), and a stored one that reaches evaluation unvalidated is a 400.

- A period variable is evaluated once per period only if it is additive. Non-additive ones are seeded with the real
  value. Non-finite results are coerced to 0 with a data-quality warning.
- A `CumulativeCounter` bucket takes a baseline. `DeltaUsage` and `InstantaneousPower` do not.

Utility enums are parsed strictly, because they are stored as ordinals. A missing meter reference is a 404, and an
invalid date range or one too wide for its granularity is refused. The Utilities widget shows costs in its tariff's currency, or the home's without a tariff. A stored `USD` override is
ignored when the tariff or home has another currency, because `USD` is the picker's stored default.

## Blueprints

### Repository entries are verified against a declared checksum

Administrators register repositories fetched over plain HTTP, and every entry is verified against its declared checksum.
A mismatch marks the entry tampered: it is listed for diagnostics and is never installable, updatable or repairable. A
community-trust blueprint carrying a script node needs explicit approval at every install, update, repair and rollback.

### Install remaps identifiers first, then substitutes placeholders once

Install first replaces every GUID-shaped string outside `inputs.*` with a fresh id. It then replaces every placeholder
(`{{input.X}}`) in one pass by the bound value as its native JSON type, without recursing into a bound value and without
the expression engine, so install-time placeholders and runtime expressions never mix. An unbound input first takes its declared
default, which is merged into the bindings before validation and substitution. A `time_range` input does not wrap midnight.

### Install, update, repair and rollback go through one apply gate

The gate refuses, with the same 403 on every door: tampered entries, missing or unreadable content, a script node
without `workflows.scripting`, and a community-trust script node without approval. A script node is a `CSharpScript`
node or a node of any block type the block registry marks privileged, plugin blocks included. The gate looks on every
canvas, in the stored template and again after the input bindings are substituted, so an input that supplies a block
type cannot bring a script past it.

A re-render runs in one transaction. The workflow revision moves first, so a concurrent editor publish waits on the row
lock, and the new version becomes current only if it compiles and the secret rules accept it. Install and rollback are
imports. Update and repair are edits by the user who runs them, who needs `secrets.bind` for newly bound references.

### Repository sync is fail-closed and crash-safe

The swap of the live catalogue depends solely on the sync cycle's explicit outcome, never on the staged row count. An
empty upstream that changed still swaps, and an unresolvable commit counts as unchanged and leaves the catalogue
untouched. The recorded commit advances only after the swap and blob promotion, so a failure before the swap leaves the
catalogue as it was, and a failure during blob promotion is healed by the next sync.

The periodic sync and the daily binding re-validation are [maintenance steps](cluster.md#background-work), which run once in
the home, and write one audit row. A manual "Sync now" runs the same cycle. Every sync of a repository runs in that repository's sync grain, one after
another ([cluster](cluster.md#one-grain-syncs-a-repository)).

Re-validation resolves entities with the entity-level validator, because a schema-only check never notices that a
device is gone. A stale installation flips to `BindingError`, and its workflow, when it was on, is switched off. A
blueprint that left the catalogue flips none of its installations. Blueprint content is read as a workflow export, and
any member outside the published schema is refused by name.

