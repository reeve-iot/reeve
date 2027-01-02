# Helpers

A helper is named, persistent automation state, such as a vacation toggle, a guest counter, an "alarm armed" boolean
or a tally of how often the door opened today. Workflows use helpers to share state from one run to the next. A standalone
helper belongs to no device or integration, so it stays when you replace either.

A helper is a separate entity and never a device source. It is either attached to a logical device for grouping or
standalone.

## Types and identity

| Type | Config | Notes |
|---|---|---|
| `Boolean` | none | |
| `Number` | `{ min?, max?, step?, unit? }` | The range is enforced on write. |
| `Counter` | `{ min?, max?, wrapAround?, defaultIncrement? }` | Atomic increment with clamp or wrap. |
| `DateTime` | `{ precision? }` (`date`, `minute` or `second`) | Stored as Unix seconds. A write accepts whole Unix seconds or an ISO-8601 timestamp between 1970-01-01 and 9999-12-31 UTC. |
| `ExpressionDerived` | `{ evaluationDebounceMs }` and a result type | Re-evaluated when a dependency changes. The result type is required at create. |

Give a wrap-around counter both a minimum and a maximum. A range with only one of them passes the validation and produces
a wrong value.

Names are slugs matching `^[a-z0-9_]{1,64}$`. The slug cannot change after creation. The display name and the type
config can change, and the type can change as described in [Type change](#type-change). Slugs are unique per scope:

| Scope | Namespace | Expression form |
|---|---|---|
| Standalone | One global namespace | `${helper.<name>}` |
| Attached | Unique per device, so the same name may recur on different devices | `${helper.<helper id>}` |

In an expression, a standalone helper's name and `${helper.<device>.<name>}` can be typed. Saving stores the id of the
helper in both cases, see [Names and ids](#names-and-ids).

Deleting a logical device deletes its attached helpers. Expressions that still reference a deleted helper resolve to
null and log one warning. A helper that read one raises `helper.reference_unresolved`
([references that cannot be found](#references-that-cannot-be-found)). Nothing is disabled automatically.

## API and permissions

Reading a helper (the list and the single read) needs `dashboards.view` or `helpers.manage`, so helper widgets work on
a dashboard shared with a viewer. Shared dashboards are visible to every such user, so the read is not narrowed to the
helpers a dashboard shows. Changing a value (the value and increment calls the widgets make) needs `devices.control` or
`helpers.manage`. Creating, editing and deleting helpers and the expression preview need `helpers.manage`. A personal
access token with a device filter cannot create, edit or preview a helper
([personal access tokens](../architecture/security/authorization.md#personal-access-tokens)).

Without `helpers.manage`, a helper attached to a device follows the caller's access to that device:

- When the device is hidden from the caller, the helper is left out of the list, `?deviceId=` of that device lists
  nothing, and the helper's read and value calls answer `404`.
- When the caller may only view the device, the helper reads normally and its value calls answer `403`.

An expression helper is not filtered by the devices its expression reads: whoever may read helpers sees its value, its
expression and its dependency list. To keep a value that comes from a restricted device private, attach the helper to that
device ([more on this](../architecture/security/known-limitations.md#attach-a-helper-that-summarises-a-restricted-device)).
Helper widgets disable their toggle, slider, input and counter buttons for a user without device control or helper
management, and, without helper management, on a helper attached to a device the user cannot control. The Helpers page
is gated on `helpers.manage`.

| Endpoint | Verb | Notes |
|---|---|---|
| `/api/helpers?deviceId=` | GET | Optionally filtered by attached device |
| `/api/helpers/reading-device/{deviceId}` | GET | Helpers that a rename of the device would stop updating. Stored expressions hold ids, so the list is empty |
| `/api/helpers/{id}` | GET / PUT / DELETE | PUT updates the display name and config (and, for an expression helper, the expression and debounce). A different `type` (with `valueJson`) or `resultType` is a [type change](#type-change). |
| `/api/helpers` | POST | Expression helpers supply `expressionBody` (at most 4096 characters), a required `resultType` and optionally `evaluationDebounceMs` |
| `/api/helpers/{id}/value` | POST | Type-checked against the config |
| `/api/helpers/{id}/increment` | POST | Counter only. Increments made at once add up |
| `/api/helpers/preview-expression` | POST | Types and evaluates an expression body without saving |

| Error code | Meaning |
|---|---|
| `helper_invalid_type`, `helper_invalid_name`, `helper_invalid_value` | Failed the type, slug or value check (`400`) |
| `value_out_of_range` | A write outside the configured bounds |
| `helper_name_conflict` | Duplicate slug in the same scope (`409`) |
| `helper_limit_reached` | The per-installation cap was hit (`400`) |
| `not_a_counter` | Increment called on a non-counter |
| `helper_cycle` | An expression save would create a dependency cycle (`422`) |
| `helper_type_change_refused` | A type change is held up. The body lists the blockers (`409`). |

## Type change

A `PUT` that names a different `type` on a value helper (Boolean, Number, Counter or DateTime, never to or from
`ExpressionDerived`), or a different `resultType` on an expression-derived helper, changes the helper's term. A value
helper's change must carry `valueJson`, which is checked as a literal of the new type against the `configJson` sent
with it. A `valueJson` without a type change, or a type change without one, is refused. Counter and DateTime are both
`Int`, so a change between them is held up only by a node that writes the helper or a trigger that compares its value.

Before it applies a change of term, Reeve checks what depends on the helper and refuses the change with
`helper_type_change_refused` if anything does. The response lists these blockers:

- A workflow version, current or draft, that reads the helper or writes it with a `SetHelperValue` or
  `IncrementHelper` node. Versions that unfinished runs are pinned to are checked as well.
- Unfinished runs of such a version, parked ones included.
- A `WaitForTrigger` node waiting on a trigger that compares the helper's value.
- A `StateChange` trigger of an automation that watches the helper and has a non-empty `fromValue` or `toValue`. Such a
  trigger compares the value as text of the old type, which a new type would never match or always mismatch. A trigger
  with neither value never fires and does not block. A trigger whose configuration cannot be read blocks and is named
  by its automation.
- An expression helper that reads this helper and no longer types against the new term, or that declares no result type.
- A run whose pinned versions cannot be read.

A change that keeps the term (Counter and DateTime) is not held up by compile checks or by the helpers that read it.

Nothing is rewritten when a change is applied. A value helper emits a value change when the stored text moved. An
expression helper keeps its body, is evaluated again, and its stored value is reset to null and emitted as a
value change. A value write or counter increment that is accepted while the change is being saved is announced and then
not stored, and the log warns. The change event of the type change may then carry an older previous value.

The check is a snapshot taken before the change commits. A version published, a run admitted or a run parked
meanwhile is not refused by it. The version is refused at its own next compile or admission, and a run that holds values
of the old type fails at the gate or on resume.

## Trigger integration

Helper writes go through the device event sink as synthetic events that carry a helper source type, a `helper:{id}`
external id, a `value` property key, and the previous and new values. An ordinary state-change trigger therefore fires
on a helper change. Such a trigger accepts a helper id as an alternative to a device id and then observes only helper
events for that id. There is no helper-specific trigger type; the message to browsers described under
[Open screens](#open-screens) triggers nothing. The trigger compares the helper's
stored value with its target by meaning: two JSON numbers are equal when they are the same number however they are
written, and two JSON strings when they decode to the same text, so an escaped `"R&B"` matches `"R&B"`.

On a helper, the automation form takes the target value by the helper's value type:

| Helper value | Target input |
|---|---|
| Boolean helper, or an expression with a Boolean result | true or false |
| Number helper, or an expression with a Number result | a number, with the numeric comparisons |
| Counter helper, or an expression with an Int result | a whole number, with the numeric comparisons |
| DateTime helper | a date (and time, by the helper's precision), stored as epoch seconds, with the numeric comparisons |
| Expression with a String result | plain text, stored as a JSON string |
| Any other expression result | the stored value's text as written |

A helper the form cannot list (it was removed, or the list could not be loaded) still shows its stored target, and the
form says why it cannot be changed there.

## Counters

Increments are applied one by one and announced one by one, on any replica, and the answer carries the new value. They
are stored together with other values within 250 ms.

## Open screens

The Helpers page, the linked helpers of a device and the helper widgets show a change without reading again. Every change
of the stored value, set by a person, by an automation or by an evaluation, and every change of the evaluation status or
detail alone, sends a [`HelperValueChanged` message](signalr.md#helper-values) to the browsers that may read the helper.
A helper sends at most one message a second and always ends with its latest value. A change made by editing a helper,
a [type change](#type-change) included, sends none by itself; other open screens show it at their next read. After a
reconnect the browser reads the helpers it shows again. The phone app does not show helpers.

## Runs that wait on a helper

A workflow run can wait until a condition over helpers holds
([wait blocks](automation-and-workflows.md#wait-blocks)). The condition is evaluated when the value of a helper it reads
changes, whether a person, an automation or an evaluation changed it. A change of the evaluation status alone and a
rename do not evaluate it. Deleting such a helper does, and an expression that then needs its value fails the run.

## Expression-derived helpers

An expression helper is event-driven and is never polled.

1. On save, the expression is parsed and its dependencies are stored with the helper. References normalise to
   colon-separated keys: `${device.<device id>.sensor.temperature}` becomes
   `device:<device id>:sensor:temperature`, `${deviceRaw.<device id>}` becomes `deviceRaw:<device id>` and
   `${helper.vacation_mode}` becomes `helper:vacation_mode`. The
   expression is also typed against the helper scope. A result that is not the declared type (or, for a nullable
   declaration, its non-null form) is refused with `expression-result-type-mismatch`.
2. When a device or helper it depends on changes, an evaluation of the dependent helper is requested.
3. Evaluations are debounced per helper (trailing edge), and a value is written only when it actually changes.
4. A change cascades. The new value is emitted as a synthetic event, so helpers that depend on this one are evaluated in
   turn. Expressions that read `now.*` are re-evaluated on a clock tick.
5. A removed or retired device and a new or removed standalone helper change what a reference leads to. Every helper that
   reads it is evaluated again ([alert](#references-that-cannot-be-found)). A rename of a device changes nothing for a
   helper.

### Names and ids

You may write a device by its name or by its id, and a helper by its name or by its id. An id is written as 32
hexadecimal digits without hyphens: `${device.<device id>.sensor.temperature}`, `${deviceRaw.<device id>}`,
`${helper.<helper id>}`. A device segment is looked up as an id first and then as a name. A one-segment helper path is
looked up as a name first and then as an id.

Names are for typing and reading; what is stored is the id. Saving an expression, in a helper or in a workflow, turns a
device name into the id of the device, and `${helper.<name>}` and `${helper.<device>.<name>}` into
`${helper.<helper id>}`. A device name is looked up among the live devices you can view. A standalone name that no
helper has stays as written. A stored expression that still holds a standalone name reads the helper by it.

For a helper, a device name that no such device or more than one has is refused, and so is a device name that has no
helper of the given name. A save answers `400`. The preview runs while you type, so it answers `200` with `ok` false and
the reason, and it reports a syntax error before a name.

Saving a workflow turns what it can and leaves the rest as written. The check of the workflow then shows it at its
block: the draft is kept, and it is not published until every name leads to one helper. Publishing a draft turns its
names first. A blueprint is a template for other homes and is not changed; the workflow made from it is.

A reference by id survives a rename and a second device of the same name, and it can name a device whose name cannot be
written. When devices are merged, or a device is replaced by a new one because its type changed, Reeve writes the new
device's id into the stored expressions. It does not do so after a [source collapse](devices.md#collapsing-sources),
because the property keys change: the id still leads to the retired device, and the alert
[names the helpers](#references-that-cannot-be-found) to edit. Nor does it do so for a device that you replace with
another one of the same name yourself: point such a helper at the new device by hand.

A save is refused when the expression reads a device you cannot view, by name or by id, and in the same words when an id
leads to nothing. A name of a device you cannot view is refused like a name that no device has. An update that sends the
stored expression unchanged, and no result type, is not checked.

### References that cannot be found

A standalone helper name has to lead to a helper, and an id to a device or helper that still exists. An id stops leading
to one when its device or helper is removed, or when a collapse retires the device. A device name that an expression
stored before the upgrade, and that fitted no device or several devices then, leads nowhere. A capability that the device
no longer has raises no alert. The helper keeps its last value, and automations go on acting on it.

The alert `helper.reference_unresolved` names the helper and each reference that cannot be found. For a device written by
name it says that the expression names the device and has to be pointed at it again. For a reference by id it gives the
last name of the device, if Reeve still knows it. It is raised for people with `helpers.manage`, whatever the helper's
evaluation state: a device that exists but has reported nothing yet raises none. It clears when every reference leads to
a device or helper again, when the expression is edited, or when the helper is deleted.

A device name with a hyphen, parentheses, a slash or a dot cannot be written in an expression. Its id can be written,
and the editor writes it.

A workflow expression raises no such alert. The check of the workflow refuses a reference that leads nowhere: a
published workflow that holds one does not start and leaves a Failed run with the reason in its history.

### The expression editor

*Insert value* in the helper dialog is a search box. It lists, by name, the properties and raw data of every device you
can view, the standalone helpers, and the helpers of those devices; a personal access token limited to some devices
gets only those. Type part of a device name, a room or a property to narrow the list; it shows 100 entries at a time.
Devices with the same name show their room. Picking a value, or a suggestion while you type, writes the id of a device
or of a helper. A suggestion is found by name, and the field shows the current name in place of the id.

A device or helper that no longer exists and one that you cannot view read the same. The dialog also shows names in
place of ids in the dependency list and in the evaluation warnings.

### Result type

An expression helper declares the term of its result at create. It is `Boolean`, `Int`, `Number`, `String` or
`DateTime`, any of them nullable (`Int?`), or a `Collection<...>` of one whose element may be nullable too
(`Collection<Int?>?`). `Json` is not a result type. A create without a result type is refused, and an update that
names a different one is a [type change](#type-change).

The expression is typed on create, and on an update that changes it or declares the type. An expression that does not
type is refused with the typer's rule id and message, and so is one whose result term is not the declared one. A stored
expression is not typed again by an update that leaves it unchanged, so a helper whose device was since deleted
can still be renamed. Each evaluation checks the same two things again. A failure records `UnresolvedReference`
or `EvaluationError` with the reason and keeps the stored value. The value stored is the result's JSON: `true` or
`false`, a number, a quoted string, a collection's array, or `null` when a nullable expression computes null.

`${helper.x}` answers the declared term. A stored value is read in that term's type only (`Int` as a 64-bit integer,
`Number` as a double, a collection as a list). A stored value off the term fails the read, and a stored `null` reads
only under a nullable declaration.

### The device namespaces

`${device.<id>.<type>.<member>}` (typed as `${device.kitchen.sensor.temperature}`, stored with the id) answers each capability key of
two segments that the device declares, with the term of its kind. It refuses every other path, including the
three-segment keys such as `outlet.power.power`, which are read through `deviceRaw`. The value is read from the
device's canonical state. A declared key with no value reads as absent, and a value off its term fails the read. A
retired device is not addressable.

`${deviceRaw.<id>}` answers the raw vendor payload as `Json?`. Read it through `jsonPath(x, "$.path", "Type")` or
`jsonPathText`. A device report re-evaluates every helper that reads either namespace. A path nothing answers, such as
a device that does not exist or a key nothing declares, records `UnresolvedReference`.

### Cycles

A helper save whose expressions would transitively depend on themselves is rejected before commit with
`helper_cycle`, and the response returns the cycle path by helper names. Members of
an existing cycle are skipped by the evaluator and keep their last stored value. Helpers that depend on them but are
outside the cycle continue to evaluate with that value, or null if there never was one. Breaking the cycle through any
member makes the members evaluate again.

### Evaluation timing

One evaluation of a helper runs at a time in the whole installation. A request for a helper that is already being
evaluated is kept, and one more pass then runs on freshly read state, however many requests arrived. The debounce is trailing-edge: the first request runs at once, and a request inside the window of the
previous evaluation is kept and runs when the window ends. A helper therefore evaluates at most once per window and
always ends on the last value, at the cost of up to one window of delay. With a device publishing at high frequency, a
100 ms debounce caps the helper at ten evaluations per second.

Every helper has one evaluator in the installation, and requests from every replica go to it. The debounce therefore
counts for all replicas together, and a new value emits one change event. When the replica that holds the evaluator
stops, the evaluator moves to another one.

### Stored values

A value is held in memory, announced at once and stored within 250 ms, so automations and dashboards see it before the
database does. A replica that stops in order stores what it holds. A replica that crashes loses at most the last 250 ms
of helper values, those set by hand and counter increments included, or everything since the database stopped answering;
a workflow run that set such a value goes on. While the other replicas are still noticing the crash, reading or changing
a helper the lost replica held fails or waits.

### Configuration

```json
{ "Helpers": { "MaxHelpers": 500, "WorkerMaxParallel": 4, "TimeTickIntervalSeconds": 60 } }
```

The values shown are the defaults. `evaluationDebounceMs` defaults to 100 and accepts 0 to 600000. A value outside
the range is rejected at save.

## Frontend surfaces

A Helpers page manages standalone helpers, the logical device page has a linked helpers section, and three dashboard
widgets are available: a boolean toggle, a number (slider when bounds are set, otherwise an inline input) and a counter
with increment and decrement buttons.

## Troubleshooting

| Symptom | Cause and fix |
|---|---|
| A helper is refused on save with `expression-result-type-mismatch` | The expression's result is not the declared result type. Declare the type it computes, or change the type through a [type change](#type-change). |
| A helper expression is rejected on save with a cycle | It transitively depends on itself. The returned path names the loop. |
| A `helper.reference_unresolved` alert | A reference in the expression does not lead to a device or helper. See [references that cannot be found](#references-that-cannot-be-found). |
| Helper creation fails at the limit | The per-installation cap (`Helpers:MaxHelpers`). Raise it or delete unused helpers. |
| Helpers vanish when a device is removed | Attached helpers are deleted with their logical device. References then resolve to null with one log warning. |
| A wrap-around counter drifts to a nonsense value | Only one bound was configured. Set both the minimum and the maximum. |
