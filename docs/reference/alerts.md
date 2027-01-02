# Alerts

Alerts tell an operator that something needs attention: a plugin that failed to start, a pool that is not connected, an automation that is on hold. They are listed on the System status page, counted in the navigation badge and can be sent to a notification sink.

Every alert has a kind. The kind fixes its stable code, lifecycle, severity (where it has a fixed one), the status box that shows it, the permissions needed to see and act on it, and the optional parameter that names the subject (a device, automation, scene or workflow) whose access rules filter who may see it.

- A **condition** holds while the problem holds. Clearing it resolves it, and it stops needing attention without an acknowledgement.
- An **event** records something that happened. Clearing it deactivates it, but it stays listed until someone acknowledges it. A later raise reopens it.

Severities are Info, Warning, Error and Critical.

## Alert kinds

"Needs" is the permission to see the alert, and, after a slash, the permission to act on it when that differs. Boxes group kinds on the System status page.

| Kind | Box | Severity | Type | Needs | Meaning and what to do |
| --- | --- | --- | --- | --- | --- |
| `plugin.issue` | plugins | set by the plugin | condition | `integrations.manage` | A plugin instance reported a problem. Follow the fix hint on the alert. See [repairs](repairs.md#which-alert-an-issue-becomes). |
| `plugin.secret_unreadable` | plugins | Error | condition | `integrations.manage` / `secrets.bind` | The instance cannot start because a secret reference does not resolve. Fix the secret on the Secrets page. |
| `plugin.load_fault` | plugins | Error | condition | `integrations.manage` | The instance failed to start on one or more replicas. Open its diagnostics page. |
| `plugin.pool_not_connected` | plugins | Error | condition | `integrations.manage` | A [plugin pool](../architecture/plugins.md#the-connection-of-a-pool) is not available: a backend replica's connection to a pool whose required process count is 1 has been faulted for two minutes, whether or not an instance waits; a pool whose required process count is 0 raises none. For a pool that was stopped the text says only that. Start the pool on its card in the Pools tab and read its own log, on its workload's page or in its container, and the backend's Warning `The client of the pool … is not connected`. The text ends with the instances the pool was last seen starting, when there are any. See [plugin pools](../operations/plugin-pools.md#what-not-connected-means). The text names the fault and each replica that reports it; the alert is marked as lost everywhere when every serving replica reports it ([what the backend does with a pool's gateways](../operations/plugin-pools.md#what-the-backend-does-with-a-pools-gateways)). |
| `plugin.pool_degraded` | plugins | Warning | condition | `integrations.manage` | A [plugin pool](../architecture/plugins.md#the-connection-of-a-pool) has had fewer active replicas than its replica count continuously for two minutes, as in "Pool 'garage' runs 1 of 3 replicas.". It is judged once per pass, by the replica that runs the alert check, from the list of the pool's running replicas; a stopped pool and a pool whose required process count is 0 raise none. The alert clears at the first pass in which every replica is active. Read the pool's workload and its log for the replica that is missing, or lower the replica count on the Pools tab if fewer replicas are meant. The text ends with the instances the pool was last seen starting, when there are any. See [a pool's replicas](../operations/plugin-pools.md#when-fewer-replicas-run-than-configured). |
| `workload.diagnostic` | workloads | set by the raise | condition | `integrations.manage` / `workloads.approve` | A workload container reported a problem. Open the instance's deployment page. |
| `workload.rollback_failed` | workloads | set by the raise | condition | `integrations.manage` / `workloads.approve` | Rolling a workload back failed. Open the instance's deployment page. |
| `workload.volumes_awaiting_decision` | workloads | Warning | condition | `integrations.manage` / `workloads.approve` | A retained volume is detached and no workload instance claims it. Reattach it or delete it. |
| `egress.denied` | egress | Error | event | `egress.view` / `egress.manage` | A caller was refused a connection to a host and port. Allow the destination on the Egress page or fix the caller. |
| `tls.certificate_rejected` | certificates | Error | event | `home.manage` | A TLS handshake was refused because the certificate was not trusted. Install the issuing CA or fix the certificate. |
| `secrets.provider_unhealthy` | secrets | Error | condition | `secrets.bind` | A secret provider failed its health check on one or more replicas. Check the provider and its credentials. |
| `secrets.references_unresolved` | secrets | Warning | condition | `secrets.bind` | Some stored secret references do not resolve. Find them on the Stored secrets page. |
| `background.step_failing` | cluster | Warning | condition | `home.manage` | A piece of background work has failed for more than an hour without a success. The message gives its last error; the box Background work on the Cluster tab shows every piece of work with its last success. The alert clears after the next successful run. |
| `events.not_delivered` | cluster | Error | condition | `home.manage` | A part of the backend (the domain) failed three times to handle an event that an operation raised, so what should follow that operation in the domain has not happened yet. The message names the event, the domain and the last error. The event is stored and tried again at least every 5 minutes, and later events are delivered meanwhile. Remove the cause the error names; the backend log holds its details. There is one alert per event and domain, and it clears once no event of that kind still fails in that domain. |
| `configuration.invalid` | cluster | Error | condition | `home.manage` | A replica refused a managed configuration change. See [managed configuration](../operations/managed-configuration.md). |
| `configuration.pending` | cluster | Warning | condition | `home.manage` | A declared configuration is not applied yet. See [declared workload settings](../operations/managed-configuration.md#declared-workload-settings). |
| `configuration.not_loaded` | cluster | Critical for `Access` and `Plugins`, else Warning | condition | `home.manage` | At least one replica failed twice in a row to load the named group of the configuration it keeps in memory; the message names every such replica. A replica in that state works with the last state it loaded and tries again every 5 seconds. Read the error in its log. The alert is derived from the [replica status reports](#replica-status-reports) and clears once every active replica has answered and none of them has the trouble. |
| `helper.reference_unresolved` | automations | Warning | condition | `helpers.manage` | A helper expression reads a device or helper that cannot be found, or still names a device by name. Edit the expression ([references](helpers.md#references-that-cannot-be-found)). |
| `automation.disabled` | automations | Error | condition | `automations.manage` | A switched-on automation is on hold because something it depends on changed. It starts by itself once that is put right. |
| `workflow.scripting_switched_off` | automations | Warning | event | `automations.manage` | A workflow was not started because it holds a C# script block while `Managed:Capabilities:CSharpScripting` is `false`. |
| `workflow.script_plugin_missing` | plugins | Warning | condition | `integrations.manage` | Workflows hold the C# Script block and the plugin `csharp-script` is not installed. Install it from the plugin catalogue. |
| `workflow.called_run_policy` | automations | Warning | condition | `automations.manage` | Workflows call a workflow that has its own execution timeout or retry policy, so they, and workflows that call them, do not start. Move the setting to the call node ([upgrading](../operations/upgrading.md#workflows-that-call-a-workflow-with-its-own-run-policy)). |
| `automation.resumed` | automations | Info | event | `automations.manage` | A held automation runs again: what stopped it is gone. |
| `automation.trigger_unarmed` | automations | Warning | condition | `automations.manage` | An enabled trigger can never fire: its type does not exist, or its schedule or configuration is invalid. Correct it or choose another trigger. |
| `automation.schedule_missed` | automations | Warning | event | `automations.manage` | A schedule or sun trigger did not run because no replica could start it within 10 minutes of its due time. Start the automation by hand if it still matters. |
| `home.location_missing` | automations | Warning | condition | `automations.manage` | Sun triggers never fire because the home has no location. Set the location in the home settings (needs `home.manage`). |
| `automation.references_missing` | automations | Warning | condition | `automations.manage` | An automation refers to a removed device, helper, scene, called workflow or geofence. See [removed devices](../operations/troubleshooting.md#removed-devices). |
| `scene.references_missing` | automations | Warning | condition | `scenes.manage` | A scene has actions on removed devices; activation skips them. |
| `dashboard.references_missing` | automations | Warning | condition | `dashboards.manage` | A shared dashboard shows removed devices or helpers. |
| `device.dependencies_broken` | devices | Error | condition | `devices.manage` | Objects refer to features the device no longer has. Open the device and fix the findings. |
| `device.kept_for_meters` | devices | Warning | condition | `devices.manage` | A plugin removed a device, but utility meters read from it, so it is kept as unavailable. Point the meters elsewhere or delete them, then delete the device. |
| `device.safety_sensor_unreachable` | devices | Error | condition | `devices.manage` | A smoke, carbon monoxide or gas sensor has had no working source for 10 minutes. Check its battery, power and plugin. |
| `device.exposure_changed` | devices | Warning | event | `devices.manage` | Endpoints of a device exposed through the Matter bridge changed. Re-add the device in Google Home or Apple Home if the message says so. |
| `device.rehomed` | devices | Warning | event | `devices.manage` | A source moved to a new device because its type changed. History, channel labels and critical keys stay with the old device. |

## Fingerprints

An alert is identified by a fingerprint built from its kind and the kind's declared parameters. Raising the same condition again updates the existing alert instead of creating a new one.

1. The kind must exist. A parameter that is not declared for it is rejected, and so is a required parameter that is absent, null or blank. An optional parameter (`subject` of `plugin.issue`, `pluginInstanceId` of `egress.denied`) that is absent, null or `""` counts as the empty string. Any other value, whitespace included, is kept.
2. A value that is exactly a GUID in `D` or `N` form, in any letter case, becomes a lowercase `D` form. Other GUID spellings (braces, parentheses, padding, a `0x` form) are left alone. `pluginInstanceId` must be a GUID, otherwise the fingerprint is refused.
3. The parameter named `host` is lowercased.
4. Each declared parameter becomes a field `name=value`, ordered by name. Empty optional ones appear as `name=`. In the name and value, `%` becomes `%25` and then `|` becomes `%7C`.
5. The canonical text is the kind code followed by the fields, joined with `|`. A kind without parameters is just its code. For example: `plugin.issue|code=stuck|pluginInstanceId=aabbccdd-…|subject=`.
6. The fingerprint is the lowercase hexadecimal SHA-256 of the UTF-8 bytes of the canonical text.

## Raising, clearing and suppressing

- The attention epoch moves only when the alert did not need attention and now does. A re-raise that is silenced, or a snooze expiring on an alert that already needs attention, does not move it.
- A condition's count is the number of occurrences: it grows when a resolved condition is raised again, not on repeated raises. An event's count grows by the number of raises it merged.
- The two checks of the [health pass](#the-health-pass) that raise the alerts of [replica status reports](#replica-status-reports) and of [cluster and workload conditions](#cluster-and-workload-conditions) raise a standing alert again only when its message or its metadata changed. For these alerts `lastSeenAtUtc` is therefore the time of the last change, not of the last check: an open alert with an old time still stands.
- A resolved alert ignores acknowledgement. Clearing an event resolves it only when its acknowledgement covers the current occurrence and severity.
- Snoozing or silencing again keeps the higher level of the existing suppression of the same mode. An expired snooze counts as absent. A new snooze replaces the end time.
- All timestamps must be UTC.

## Storage

Alerts live in `core.alerts`, one row per fingerprint. Snoozes and silences live apart from the row in `core.alert_suppressions` (one of each per fingerprint), so retention never removes them. Per-user bubble state is in `core.alert_user_state` and `core.alert_user_dismissals`, which are removed with the user or the alert.

- Every write to one fingerprint (raise, clear, acknowledge, snooze, silence, removing either, snooze expiry, purge) runs in one transaction that takes an advisory lock on the fingerprint first. Replicas and operators never decide from data read before the lock.
- Raises of high-rate kinds (the events `egress.denied` and `tls.certificate_rejected`) are buffered per replica and flushed every ten seconds and at shutdown. The buffer merges raises of one fingerprint into the highest severity, the newest payload and the summed count. A crash loses the buffered increments, so a count is a lower bound, and a write whose commit outcome is unknown may count twice. A buffered raise that fails transiently is dropped after five writes. Every other raise is written at once.
- An unwritable raise (text over the column size, metadata that is not JSON, a non-UTC time, a severity the kind does not allow) throws to the producer.
- An explicit operation on a fingerprint first writes that fingerprint's buffered raises, so it is not overtaken by them. A transient failure of that write fails the operation. A permanent one (Postgres data and integrity errors) is logged and the buffered raise is dropped.
- A raise for a plugin instance that no longer exists is dropped.
- The [health pass](#the-health-pass) deletes expired snoozes within a minute of their end, and once an hour purges alerts that are not active and whose last raise and resolution both lie longer ago than `Alerts:Retention` (default 30 days).

## Delivery

An alert can be sent through the notification-sink plugin instances the operator selects. The raise decides, in the transaction that writes the alert, whether to enqueue a send. A separate sender on every replica delivers it. Notifications to a user travel through the same outbox and sender.

### What is sent

A raise is an edge when the alert is new, the occurrence is higher than before (a raise on a resolved alert), or the severity is higher than before. A re-raise of an open alert at the same or a lower severity is not an edge, so a condition raised by every poll and a repeated or merged event send nothing.

An edge is sent when the alert is open, no live snooze or silence covers its severity, the severity reaches the threshold and at least one sink is selected, and it was not already delivered. The alert records the highest severity enqueued for its occurrence (`delivered_occurrence`, `delivered_severity`):

- Error, then Warning, then Error again sends once.
- Error, then Critical sends twice.
- A resolved alert raised again is a new occurrence and sends again.

A raise that a suppression, the threshold or an empty sink list holds back leaves the record unset. Only a raise enqueues. Turning delivery on, lowering the threshold, lifting a snooze or silence, a snooze expiring, acknowledging and clearing send nothing, so an alert already standing (or suppressed when it was raised) is sent only if it later rises or starts a new occurrence.

A raise may name the alerts it continues. When one of them is open, was delivered for its current occurrence and is still at least at the delivered severity, the new alert is delivered only above what was already delivered. A workload's outage alert continues its `stuck` and `crashloop` alerts ([repairs](repairs.md#which-alert-an-issue-becomes)).

A raise marked "only while open" changes an open alert and does nothing to a resolved or missing one, so it never reopens an alert another writer has just cleared.

### Settings

The setting is the `alerts`/`delivery` row of `core.runtime_settings`: a threshold (`Warning`, `Error` or `Critical`) and up to 20 sink instance ids. When it is absent or invalid, delivery is off (threshold `Error`, no sinks). Deleting a plugin instance removes its id from the setting in the same transaction, so a deleted sink never fails a raise. A selection of nothing but deleted sinks sends nothing. Changing the settings writes the audit entry `alerts.delivery_changed` with the threshold and the sink ids.

### Outbox

Each raise that is sent writes one `Pending` row per selected sink into `core.alert_delivery_outbox`, holding the title, message, level, severity, sink instance id, alert id, fingerprint and occurrence. A notification to a user writes one row into `core.user_notifications` (user, title, message, level, the camera detection it is about) and, in the same transaction, one outbox row per known enabled notification sink, which names the notification instead of an alert. A row has exactly one of the two parents and expires 24 hours after it was written.

- The title is the kind's display name. For a raise made through the plugin issue registry (including the codes the host writes there, such as `plugin.secret_unreadable`, `workload.diagnostic` and `workload.rollback_failed`) it is "{instance display name}: {kind display name}", so plugin text is not mistaken for a host alert. The title is cut to 200 characters.
- The message is the alert message, cut so that a new line and the page path `/app/system/alerts` always fit within 4000 characters. The level is the severity in lower case, and `userId` is null.
- A `Pending` row of a lower severity for the same alert, occurrence and sink becomes `Superseded` and is completed at once.
- Rows are removed with the alert, the user notification or the sink's plugin instance. A unique index on (alert, occurrence, severity, sink) backs the delivery record, and one on (user notification, sink) keeps a notification to one row per sink.
- The title of a user notification is cut to 200 characters, its message to 4000 and its level to 16.

### Known sinks

A plugin instance is a known sink once a replica has seen it running as a notification sink; the instance row then keeps `is_notification_sink`. A user notification is queued for every known sink that is enabled, whether or not it is running at that moment. A sink that was installed but has never run gets no rows.

### Sender

Every replica runs the same sender. It looks for due rows every five seconds while a row is pending, and at once when the replica itself has just stored a user notification.

- A pass claims up to 20 due rows of each sink in id order for two minutes, and renews the claim for each row it reaches. A row another replica has claimed is passed over, so replicas share the work without an owner.
- Sinks are served in parallel and the rows of one sink one after the other. A sink that is slow or failing holds up only its own rows.
- Before sending an alert row, the sender checks it again. It marks the row `Skipped` when the alert is gone, the sink is no longer selected, or a live snooze or silence covers the row's severity. The row of a user notification is `Skipped` only when its sink is disabled.
- An alert that resolved after the raise is still sent, because the row records what was raised. A row superseded in the meantime is not sent.

A call to a sink has a 30-second limit. A sink succeeds only when every channel that applies took the notification. A per-user push channel does not apply to an alert, because alert deliveries name no user. If no channel applies, the call fails. A sink with several channels is retried as a whole when one of them fails.

- Success makes the row `Sent`.
- A replica takes only rows of the sinks it runs, so the row of a sink that is down waits without counting an attempt. A sink that stops between the claim and the send gives the row back for 30 seconds.
- A failure or a timeout reschedules the row after 30 seconds, 2 minutes, 10 minutes and 30 minutes, and every 30 minutes from then on. The exception type and a message cut to 2000 characters are kept in `last_error`.
- A row that has reached its expiry, 24 hours after it was written, becomes `Failed` with the last error, or with the note that no replica ran the sink.
- A user notification sent more than five minutes after it was written starts with its original time in the home's time zone, for example "(14:05) The door is open".
- Delivery is at least once. A crash after a send and before the result is written sends the row again once the claim expires. Rows of a sink go in id order within a pass, with no order promised beyond that.
- Once an hour, rows that are `Sent`, `Skipped`, `Superseded` or `Failed` are deleted seven days after they completed, and user notifications seven days after they were written.

Delivery failures are logged and shown in the Delivery box. No alert kind is raised for them.

## Plugin alerts

Plugins raise alerts through the plugin issue registry, which maps an issue code to a kind and its parameters (see [repairs](repairs.md#which-alert-an-issue-becomes)). Plugin issue identity, subject handling and `DocsUrl` validation are described in [Raise and clear](repairs.md#raise-and-clear). The host raises some codes through the same registry:

- `device.collapse_stuck`, one per collapse row. The write that reschedules or ends a row with five or more attempts stores an event, and the alert is judged from the row then. Its message shows the error of the last failed attempt.
- `device.report_rejected`, one per plugin source id, from the device event sink ([devices](devices.md)).
- `oauth.reauth_required` (Error) on an instance whose sign-in can no longer be refreshed: the provider answered `invalid_grant`, the stored sign-in cannot be decrypted, or it ran out and holds no refresh token. It clears when a token refresh succeeds or an options flow saves new tokens. A failed raise is retried at the next attempt to refresh.

## Device and automation alerts

### `device.dependencies_broken`

Derived from the device's open Error findings.

- Every write that changes which Error findings are open (a model event, saving an automation, scene or workflow) stores an event, as does every device removal. The host then reads the findings of these devices again. A failed delivery is repeated.
- It raises one alert per device, or clears it. The count is the number of affected objects. The detail lists up to 50 findings with object type, id and code.
- A retired device keeps its `device.replaced` findings, so the alert names the replacement. A device whose row is gone has no findings, so the alert clears.
- The [device follow-ups](automation-and-workflows.md#device-follow-ups) repeat the check for every device with an open Error finding or an active alert whenever they run, and a run whose write failed is tried again after a minute.

### `automation.disabled`

Raised when a switched-on automation stops running because it got a [hold](automation-and-workflows.md#switch-and-holds):
a device it uses changed or was removed, or the inputs of its workflow changed. The host writes an
`automation.disabled` audit row in the transaction of the hold and raises the alert from the stored event that follows
it. A hold on a switched-off automation raises nothing.

- The alert message is "Automation '{name}' is on hold: {reason}." The reason is the detail of each hold, joined with "; ". A hold without a detail uses a plain sentence ("a device it uses changed", "a device it uses was removed", "its workflow's inputs changed").
- A detail holds up to 1024 characters. For a device change it is the message of the oldest open Error finding that blocks the automation, directly or through its workflows, plus "(and N more)". It names the device and the missing capability or channel. For a removed device it names the device, and for an inputs change the changed parameters. The audit row keeps the stored reason constants and the details.
- When a further hold is placed, one of several is lifted or a detail changes, the text of the open alert follows. This delivers nothing again and writes no audit row.
- Switching the automation off, lifting its last hold or deleting it clears the alert. So do the [device follow-ups](automation-and-workflows.md#device-follow-ups) for an automation that is switched off or has no hold. The history stays in the `automation.disabled` and `automation.resumed` audit rows.
- Switching a held automation on raises no alert: nothing stopped.
- When the last hold of a switched-on automation is lifted, the host raises the Info event `automation.resumed`, marks it not active at once, and resolves the `automation.disabled` alert unless the automation is held again.

### `device.rehomed`

A Warning event for the device a source left. It is raised after a re-home or a return commits and is marked not active at once. One acknowledgement closes it.

- The message names the new device and says that telemetry history, channel labels and critical keys are not carried over.
- When the old device was retired, it adds that its utility meters and dashboard tiles still point at it.
- When both devices have the same name (the usual case), it says "another device of the same name".
- The subject is the device the source left. The fingerprint also holds the new device, and the fix link opens the new device.

### `device.kept_for_meters`

A Warning condition. A plugin reported the last source of a device as removed while a utility meter reads from it. The host keeps the device and the source, records the source offline and raises: "'{device}' was removed by its plugin and is kept, unavailable, because utility meters read from it: {meters}." The meter names are those at the removal.

- The fix is to point the meters at another device or delete them, then delete the device.
- The health check, every 30 seconds, clears the alert once the device is gone or one of its sources is back online, which a new report from its plugin causes.
- Re-pointing or deleting the meters does not clear it, because the device still has to be deleted.

### `device.safety_sensor_unreachable`

An Error condition, one for each smoke, carbon monoxide or gas sensor that has had no working source for 10 minutes. The text is "'{device}' ({room}) is unreachable, so it cannot warn you about {danger}.", without the parentheses for a device in no room.

- A source works while it is Online or Degraded. A sensor with several sources is unreachable only when every one of them is Offline.
- The wait is longer than the gaps Reeve causes itself, so a restart of a plugin or of a replica raises nothing. A plugin that stays down raises one alert for each of its safety sensors, next to its own alert.
- The wait is held in memory. When the replica that runs the [health pass](#the-health-pass) changes, or Reeve restarts, it starts again. An open alert stays open and is not sent again.
- The alert clears at the next pass after a source works again, or when the device is removed, retired or no longer a sensor of these types.
- A sensor whose plugin instances are all disabled raises nothing, and disabling them clears its alert.
- A rename or a move to another room changes the text of the open alert and sends nothing new.
- A sensor that only stops reporting while its source stays Online raises nothing.

### `device.exposure_changed`

A Warning event for a device the Matter bridge exposes. It is raised after the commit only when the change removed, re-identified or made read-only an endpoint: "'{device}' changed {n} Matter endpoints ({summary}); Home-app automations on them may stop working." `n` counts those three kinds.

- After a re-home or a collapse, the message ends by telling the user to re-add the device in Google Home or Apple Home.
- A collapse into an owner that was already exposed raises it for the owner when the collapse retires exposed devices.
- The fingerprint is the device id, so repeats raise the event again and count up.
- A passthrough change, a failover and a change on a device that is not exposed raise nothing.

### `workflow.scripting_switched_off`

A Warning event in the automations box. A replica raises it the first time it refuses to start a workflow whose version (or whose sub-workflow's current version) holds the C# script block while `Managed:Capabilities:CSharpScripting` is `false`.

- The subject is the workflow, so the alert is shown to the workflow's owner.
- It is raised once per workflow version and process, so a restart raises it again.
- It is marked not active as soon as it is raised. Acknowledging it resolves it.

### `workflow.script_plugin_missing`

A Warning condition in the plugins box, one for the installation. It is raised while C# scripting is on, no plugin of type `csharp-script` is installed, and the current version of at least one workflow holds the C# Script block. The message carries that count; starts of those workflows are refused with `script-plugin-missing`. It is counted again when the plugin is installed or removed, when a publish or delete changes a workflow with that block, and once at start, because the switch for C# scripting is set by the deployment.

- It clears once the plugin is installed, no such workflow is left, or scripting is switched off.
- It links to the plugin catalogue and is shown to holders of `integrations.manage`, who can follow the link.

### `workflow.called_run_policy`

A Warning condition in the automations box, one for the installation, raised while at least one workflow calls a workflow
that has an execution timeout or a retry policy of more than one attempt. The message carries the count and at most five
names, then "and N more". A workflow that calls a named one does not start either, and is not named. It is counted again when a workflow that has the policy or calls a workflow is published or deleted, and when a policy changes. It is raised again when the set or a shown name changes and clears when none is left. See
[the upgrade section](../operations/upgrading.md#workflows-that-call-a-workflow-with-its-own-run-policy).

### `helper.reference_unresolved`

A Warning condition in the automations box, one per expression helper with a reference that does not lead to a
device or helper. It is derived from the stored dependencies and the current devices and helpers, not from the helper's
evaluation state, when an expression is saved and when a device or helper it reads is removed or retired. It is raised
again when the set of names changes, and clears when none is left or the helper is deleted.

### Missing references

`automation.references_missing`, `scene.references_missing` and `dashboard.references_missing` are Warning conditions. There is one per automation, scene or shared dashboard that refers to something that was removed: a device or a helper, and for an automation also a scene, a workflow it calls or a geofence. A personal dashboard raises none, because its owner sees a banner. See [removed devices](../operations/troubleshooting.md#removed-devices).

- A save of the automation, scene or shared dashboard, a publish of a workflow and the removal of a device, helper, scene, workflow or geofence lead to a check of exactly the objects concerned. A switched-on automation that the removal of a device stops raises `automation.disabled` instead. An alert is written when it is absent or its count, object name or, for an automation, names of called workflows changed, and cleared when its object no longer has a missing reference or no longer exists.
- Removing a meter or a camera profile raises nothing: no automation, scene or dashboard refers to one by a check of these alerts.
- They are shown to holders of `automations.manage`, `scenes.manage` and `dashboards.manage` respectively.
- Automation alerts follow the automation owner rule. Scene alerts follow the scene's own read rule (hidden overrides and time windows), so a hidden scene's name never reaches System status.

### `automation.trigger_unarmed`

A Warning condition for each enabled automation with an enabled trigger that can never fire: its type does not exist, or
its schedule or configuration is invalid.

- The replica that runs the clock checks every enabled trigger when it starts, when an automation changes and when a schedule is due. It raises the alert at the first check that finds such a trigger.
- The message and metadata hold the count of such triggers and the reasons, for example that a trigger type does not exist.
- It clears once every trigger of the automation is valid, or the trigger or automation is removed or disabled.
- A sun trigger that waits for the home location raises `home.location_missing` instead.
- The alert is shown to holders of `automations.manage` under the owner rule and links to the automation.

### `automation.schedule_missed`

A Warning event: "Automation '{name}' did not run at {time}: Reeve was not available." It is raised when the newest
occurrence of a `Cron` or `Sun` trigger that did not run is more than 10 minutes old, and when the start of a due
occurrence fails or is not decided within 30 seconds.

- A gap raises one alert with the first missed time, not one for each occurrence. An every-minute schedule that runs again after a pause raises none.
- Nothing is run later. Start the automation by hand if it still matters.
- It stays listed until someone acknowledges it.
- The alert is shown to holders of `automations.manage` under the owner rule and links to the automation.

### `home.location_missing`

A Warning condition, one for the home. It is raised while the home has no location and at least one enabled automation has an enabled sun trigger. The message carries that count. It is counted again when the home gets or loses its location, when such an automation is saved, switched, held, resumed or deleted while there is none, and once at start, because a managed location is set by the deployment.

- It clears once the home has a location or no such trigger is left.
- It links to the home settings and is shown to holders of `automations.manage`. Setting the location needs `home.manage`.

The alerts of missing references, unresolved helper references, the home location, the C# Script plugin, called run policies and stuck collapses follow [business events](../architecture/cluster.md#business-events) stored by the write that changes them, so a failed delivery is repeated. A new name of a device, helper, scene, dashboard, automation or workflow is sent directly; if it is lost, the open alert keeps the old name until its next change. The [device follow-ups](automation-and-workflows.md#device-follow-ups) still check them all.

## Replica status reports

The status page and these alerts ask every active replica of the backend cluster for a report about itself and wait at most 4 seconds. The request goes from replica to replica, and nothing is stored. A report holds:

- the build version and start time
- the plugin instances that faulted on that replica (id, type, message), and the ones waiting for a secret
- each secret provider's health, and the number of unresolved secret references with the time of its scan
- the managed configuration it refused or holds for its next restart
- the groups of the configuration it failed to load at least twice in a row, and those that failed exactly once

It carries no secret value and no configuration, and reasons are cut to 300 characters. A plugin waiting for a secret is listed as waiting only, never also as faulted.

Six kinds are derived from these reports and from the lists of the pools' running replicas, not raised where the
problem happens: `plugin.load_fault`, `plugin.pool_not_connected`, `plugin.pool_degraded`, `secrets.provider_unhealthy`,
`secrets.references_unresolved` and `configuration.not_loaded`. There is one alert per plugin instance, per pool, per
provider and per group of the configuration, and one for unresolved references, with the count of the latest scan. The message names every replica that reports the condition and
joins distinct reasons. `plugin.pool_degraded` is the exception: it is judged from the list of the pool's running
replicas, and its text names the pool and the counts.

### Known and unknown

For each condition a report can show, a replica is in one of three states: known present (it lists it), known absent (it says it knows and lists nothing) or unknown. A report is evidence only for what it marks as known.

- Plugin faults are known once the replica's boot pass has checked its enabled plugin instances and the replica has read the state of their pools.
- A pool that is not connected is known with the plugin faults.
- Secret providers are known once every registered provider has been health-checked once.
- A group of the configuration is failing from its second failed load in a row. After exactly one it is unknown, as it is
  for a restarted replica that has not tried twice yet. Unknown holds only the alert of that group. An answer without the
  lists, as a build that does not report them gives, is unknown for every group.
- The unresolved reference count is unknown until a scan has completed. Startup and refresh scans cover every stored reference (plugin instances and workloads) and the deployment settings. A failed startup scan is retried every 30 seconds.
- A fault stays in the report while its retry runs and leaves it when an attempt ends without one, so a retry never looks like a recovery.

### When an alert clears

An alert is raised on known-present evidence from any live report. It is cleared only on positive evidence of absence, never on missing data.

- A fault, provider, pool or `configuration.not_loaded` alert clears when no live report lists it and every live report knows that condition. A
  pool alert clears at the first pass of the check after the pool is back (it connects), which runs every 30 seconds.
- The reference alert follows the most recent completed scan among the reports that know a count. It clears only when every live report knows its count and one shows zero from a scan newer than the moment the alert was raised.
- A `plugin.pool_degraded` alert depends on no report: it clears at the first pass in which every replica of the pool is active or the pool is no longer judged.
- Every clear, except that of `plugin.pool_degraded`, also needs an answer from every active replica. While one of them does not answer, open alerts stay open.
- A replica that stopped or was declared dead is not active and holds nothing. After a crash that takes about 30 seconds.

### The reconcile pass

Every 30 seconds the [health pass](#the-health-pass) reads the reports, raises each alert a report shows, unless it is already open with the same message and metadata, and clears the open alerts of the derived kinds that the rules above allow. A pass changes nothing when the fleet cannot be read, or while the replica it runs on has never loaded the `Alerts`
group of the configuration: while that lasts, `configuration.not_loaded` is neither raised nor cleared, also for that
group itself. The logs of that replica name the load error. When the pool facts cannot be read, the pass still raises and
clears `configuration.not_loaded` and leaves the other kinds as they are. A fault of a plugin instance that no longer exists raises nothing, and its open alert is closed once a clear is allowed. A raise or clear that throws is logged and retried on the next pass without blocking the others. A fault that returns after it resolved is a new occurrence of the same alert.

### Configuration alerts

`configuration.invalid` is derived from the reports too.

- A replica lists the managed features whose last change it refused. The alert is keyed by feature and replica. It is open while a report lists it, and resolves when the replica reports the section valid again or leaves the fleet.
- The message names the feature and the reason. It says that no part of the refused change is applied and the last valid configuration stays in force.
- The exception is the `oidc-local-login` rule, where the declared section is in force and only `DisableLocalLogin` is held back.

`configuration.pending` is raised for the two workload features by the one instance in the home that writes declared workload settings.

- It is raised as soon as a declaration cannot be written: the feature judges it unsafe now, a value is invalid, or a secret reference does not resolve.
- There is one alert per feature. The message names the feature and the reason, and never a secret value. A changed reason updates the open alert.
- It clears when the declaration is applied or no longer declared.

The same kind, keyed by feature and replica, also reports a declaration that a replica holds but applies only at its next restart. That is a `Managed:*` section that appeared after the start, or a changed or removed section that is read only at start (`Managed:Capabilities`). Each replica compares its configuration with the sections it registered at boot on every reload. The alert resolves once the report no longer lists it, which a restart does.

## Egress and certificate alerts

### `egress.denied`

The egress writer raises one `egress.denied` per coalesced row of a flush window, with the window's occurrence count as the increment.

- A raise or row that fails is logged and the rest of the window is still written.
- A denial with no host (a URL that did not parse) keeps its row under the host `(none)` and raises no alert.
- A host longer than the column is cut to 255 characters in the row. The alert keeps the full name.
- The fingerprint is the subsystem, the plugin instance (plugin denials of an instance only), the host and the port. For a plugin denial that names a plugin type and no instance (a type scope, the config flow of a new instance, the OAuth token exchange of a config flow) the subsystem is `plugin:` followed by the plugin type id, so there is one alert per plugin type, host and port. The host is lowercased, in punycode and without IPv6 brackets.
- The message gives the reason as a sentence, and the catalogue supplies the route to fix it.

An allowed call from the same subject to the same host and port clears the alert. The subjects that clear it are:

- the core clients: `core:oci`, `core:webhook`, `core:blueprints`, `core:resource-index`, `core:widgets`, `core:error-reporting`
- a plugin instance (subsystem `plugin` and the instance id, the fingerprint parameter `pluginInstanceId`), or a plugin type that has no instance to name (subsystem `plugin:<plugin type id>`, no `pluginInstanceId`); an allowed call of one never clears the alert of the other or of another type
- a workflow HTTP block or C# script: `core:workflow-http`, `core:script`

Each replica keeps the set of open denials and refreshes it from the active alerts every 30 seconds, so a denial raised on another replica, or acknowledged or purged elsewhere, is seen.

- A clear never deactivates an alert last seen after the call that triggered it.
- A clear that fails, or finds its queue full, is retried by the next allowed call. Queued clears are dropped on shutdown and found again at the next start.
- A success that lands before the denial was flushed clears nothing. The alert stays open until the next allowed call.

### `tls.certificate_rejected`

A refused certificate raises the alert with the subsystem, the host and the certificate's issuer.

The checked connections are:

- the guarded outbound handler (subsystems such as `core:oci`, `core:webhook` and `plugin:{type}:{instance id}`)
- the client of a plugin in a pool, which reports its verdicts to the backend
  (subsystem `plugin:{type}:{id}:pool`, so it never clears an alert the backend raised under `plugin:{type}:{id}`)
- every other HTTP client without a validation callback of its own (the subsystem is the client name)
- Vault secret providers (`secret-provider:{id}`)

The container that resolves startup secret references has no alert store, so there a rejection is only logged. The S3 client, MQTT, the gateway upgrade probe and workload containers are not covered.

The fingerprint has no port, so a host that serves a refused and an accepted certificate on different ports makes the alert flap.

A rejection records why: the TLS policy errors, the chain status flags, and the presented certificate's subject, issuer, validity dates and SHA-256 thumbprint.

- These are in the alert's metadata and in one structured warning log line, at most once a minute per subsystem and host.
- The policy errors, flags and validity form the reason in the message. The flags are those of the platform's chain, not of the extra chain the host builds from its own trust store.

The next accepted handshake of the same subsystem to the same host clears the rejection, whatever issuer it names.

- A success on any replica clears the alert for all replicas. A replica that still fails raises it again on its next failure.
- As for every event, the clear deactivates an unacknowledged alert, which stays listed until acknowledged.
- Each replica refreshes its set of open rejections every 30 seconds. The store refuses to clear an alert last seen after the handshake, so a raise still buffered on another replica, or clock skew, can outlive a newer success until the next one.
- A clear that fails or finds the queue full is retried on the next accepted handshake.

## The health pass

One replica at a time runs the health pass, and another one takes it over when that replica stops or dies. Every 30
seconds the pass runs its checks one after another. A check that fails is logged and tried again at its next run, and
the checks after it still run.

| Check | Every |
|---|---|
| [Replica status reports](#replica-status-reports) | 30 s |
| [Cluster and workload conditions](#cluster-and-workload-conditions) | 30 s |
| Failed workloads | 30 s |
| Devices kept for meters | 30 s |
| [Unreachable safety sensors](#devicesafety_sensor_unreachable) | 30 s |
| Expired snoozes | 1 min |
| Old alerts | 1 h |
| Gateway diagnostics of old sessions | 1 h |

A snooze therefore ends up to a minute after its time.

The checks take open alerts, workload rows, retained volumes and pools from
[the state in memory](../architecture/cluster.md#configuration-writes), so a check that finds nothing to do, or only
alerts that already stand unchanged, leaves the tables alone. The exceptions are the hourly purge, the read of the pools' cluster membership, the read of a
safety sensor whose sources changed since the last pass and, while a `device.kept_for_meters` alert is open, the read of
the kept devices.

## Cluster and workload conditions

The health pass reconciles `workload.volumes_awaiting_decision`. It is a Warning keyed by retained-volume id, raised for each detached volume that no workload instance claims. It clears when the volume is claimed or leaves the active list.

## API and access

All routes take the caller's access token, and the caller's permissions are the `permissions` claims every other policy reads.

### Who sees an alert

A caller needs the kind's view permission. A kind with a subject parameter is further filtered by the subject, in one SQL predicate that counts, pages and point reads all use, so a hidden alert is never counted, listed or fetched.

| Subject | Visible to |
| --- | --- |
| Device | Callers who may access the device (a token's scope narrows this further) |
| Automation | Its creator |
| Scene | Callers who can see the scene under the scene read's own rule (access overrides, time windows) |
| Workflow | The workflow's owner |

An automation or workflow alert with no eligible creator (the object is deleted, or its creator is disabled or lacks the view permission) is visible to every holder of the view permission, so it can be acknowledged and purged.

### Status

`GET /api/system/status` returns summaries only for the boxes the caller may view.

- Cluster state and replica logs need `home.manage`. Plugin, workload, gateway and build status need `integrations.view` or `integrations.manage`, and workload trusted CAs need `integrations.manage`. Key-ring posture and provider CA bundles need `secrets.bind`.
- The cluster box lists the active replicas of the backend cluster with their build. A replica that did not answer is named and makes the box need attention. The version box needs attention while the replicas run different builds.
- The automations, devices and egress boxes list up to ten alerts that need attention, each shaped like an item of `GET /api/alerts`, with `detail` left empty.
- `GET /api/system/replicas/{replicaId}/logs` asks the named active replica for a bounded tail of its log, and answers 404 `REPLICA_NOT_RUNNING` for any other id and 503 `REPLICA_NO_ANSWER` when it does not answer. While `Managed:Capabilities:DiagnosticLogs` is `false`, it answers `409 capability_switched_off`.

### Listing and acting

`GET /api/alerts` lists alerts, and `POST|DELETE /api/alerts/{id}/...` acts on one.

All filters are optional and evaluated in SQL, so `total` counts only the matching alerts. An unknown value, or a `minSeverity` above `maxSeverity`, is `400`.

| Filter | Meaning |
| --- | --- |
| `box`, `boxId` | The status area, or the single status box, that shows the kind. An unknown `boxId` is `400`. |
| `kind` | An alert kind code. |
| `minSeverity`, `maxSeverity` | Severity range. |
| `state` | The alert state. |
| `needsAttention` | Only alerts that need attention. |
| `suppressed`, `suppression` | `suppression` is `Snoozed` or `Silenced`: alerts that a snooze or silence of that mode currently covers. |
| `subjectType`, `subjectId` | A device, automation, scene or workflow. A scene or workflow without `subjectId` keeps every alert of that subject type. |
| `pluginInstanceId` | Alerts of one plugin instance. |
| `limit`, `offset` | Paging. `limit` is 1 to 500, default 100. |

The most severe alerts come first. Within a severity an open alert is ordered by `lastSeenAtUtc` and a resolved one by the time it was resolved, newest first.

The attention count and `criticalCount` (matching alerts at Critical) in the response cover everything the caller may see, not just the page.

Acknowledge, snooze (`1h`, `1d` or `7d`), silence, and removing a snooze or silence need the kind's act permission, which defaults to its view permission.

- An alert the caller cannot see is `404`, so existence does not leak. One they see but may not act on is `403`. Removing a suppression that is not set is `409`.
- Each successful action writes one audit entry (`alerts.acknowledged`, `alerts.snoozed`, `alerts.unsnoozed`, `alerts.silenced`, `alerts.unsilenced`) with the fingerprint, kind and severity.

### Delivery settings

`GET|PUT /api/alerts/delivery` need `home.manage` and answer `403` without it. The response carries the threshold, the selected sink ids, the selectable sinks with a running flag, and the time of the last `Failed` alert row. Selectable sinks are the [known sinks](#known-sinks) that are enabled, running or not, plus those already selected. A selected id whose instance no longer exists comes back with `removed` set and its id as the name, so it can be unticked.

`PUT` answers `400` for a threshold that is not one of the three names (digits and lists are refused), for more than 20 or duplicate ids, and for an id that is neither a known, enabled sink nor already selected. A sink that is restarting can be selected. An id the stored setting holds whose instance is gone is dropped from the save instead of refused. The status endpoint has a `delivery` box for `home.manage` holders.

### Bubble

The bubble is the pop-up that shows alerts raised since the user's last visit. Every sign-in moves the user's last sign-in time to the previous one and stamps the new time. The baseline is the previous sign-in on any device, so a second sign-in elsewhere moves it for every session of that user. A failure to record it is logged and never fails the sign-in.

`GET /api/alerts/bubble` returns what the caller may see, that needs attention and whose attention started after the previous sign-in (all of it for a user with no previous sign-in), minus the alerts the caller dismissed at their current attention epoch. `POST /api/alerts/{id}/bubble-dismiss` records that dismissal for the caller alone. It is idempotent, needs only view access to the alert, and is `404` for an alert the caller cannot see.

### Real-time updates

A commit that changes what a viewer sees of an alert (state, severity, occurrence count, acknowledgement, suppression, resolution) is told as [`changed`](signalr.md#what-changed) of the kind `Alert`. A repeated raise that only moves the time the alert was last seen tells nothing.

- The message carries no ids and goes to every holder of the view permission of any alert kind. Who may see which alert is decided by the read that follows.
- Purging an old inactive alert is told like any other removal.

## Web interface

Alerts appear on the System status page and in the navigation bell.

- Alert lists are read again when alerts changed and after a reconnect ([client rules](signalr.md#client-rules)).
- An alert row offers Acknowledge, Snooze for 1 hour, 1 day or 7 days, and Silence forever when the viewer may act, with Unsnooze and Unsilence while the alert carries that suppression. A failed action is shown on the row. The docs link shows a plugin's `docsUrl` only when it is https.
- An alert with a repair flow the viewer may act on opens the repair dialog.
- The finding list for a device or an object (`GET api/devices/{id}/model-findings`) is read again when findings changed (`changed` of the kind `DeviceFinding`). Each entry reads `<owner name>: <message>` under a heading naming the severity and the owner's kind, and links to the editor of the device, automation, scene, workflow or baby-monitor profile it names. An owner that no longer exists has no name and no link. Both findings endpoints need `devices.view`.
- A held automation lists every hold.

### System status page

The page is visible to the holder of any box's view permission. It reads `GET api/system/status` every minute and when alerts changed. A viewer without a permission of a tab is sent back to the Overview.

The Overview tab lists the alerts that need attention, worst first, and one line per box.

The Alerts tab maps its filters onto the `GET api/alerts` filters, one server query per view, so the page and its total agree. Information is `maxSeverity=Info`, and Snoozed and Silenced use `suppression`. An alert that is both snoozed and silenced is listed under both. A suppression that no longer covers the alert (it rose above the level, or the snooze ended and awaits the sweep) drops it from that view, while the row still shows the `Snoozed` or `Silenced` tag. The filter and area are kept in the address (`?filter=`, `?box=`).

The Cluster tab (`home.manage`) shows an Alerts card for the `cluster` and `delivery` boxes above the replicas, even when the replicas cannot be read. Each replica is a list item, not a table, so nothing clips on a phone. Every row carries the replica's build and start time, or "Did not answer". Restart (`POST api/system/replicas/{id}/restart`) is offered for every replica, behind a confirmation. The server's refusal is shown as it came and the list reloads. A replica's logs load when its box opens and on Refresh only. While the replicas run different builds, a line says that an upgrade is under way.

The Plugins & workloads, Automations & devices and Security tabs draw the boxes they own with the same problem-first ordering as the Overview. A tab that has an alert area carries the count of its alerts that need attention. A failed status request shows a banner with Retry. A failed alert, automation or findings request shows a load failure beside what it was to show, never an empty line.

The status detail names each workload by its plugin instance (`pluginInstanceId`, `displayName`). The Plugins box includes the update count.

A failed rollback (`workload.rollback_failed`) and the other workload diagnostics (`workload.diagnostic`) are listed under workloads. No box lists or counts an alert another box owns.

The Automations box lists `automation.disabled` alerts with each hold under the sentence: its reason, its cause and what to repair. The Devices box lists `device.dependencies_broken` alerts with the device's Error findings linked to their editors and its Warnings as a count. It lists `device.safety_sensor_unreachable`, `device.exposure_changed`, `device.rehomed` and `device.kept_for_meters` as plain alert rows.

### Boxes and counting

Every counted alert has a box, named by its kind in the catalogue. A badge and the boxes under it cannot name different alerts.

- A box that does not already ask for attention does so while an alert filed under it needs attention. A viewer who may see the kind may see the box, which is how `home.manage` opens the Certificates box for `tls.certificate_rejected`.
- A box in `Unavailable` keeps its own state and fact and still shows the alerts filed under it.
- Every box in `Attention` or `Unavailable` shows its alerts above its body, with a link to the area's alerts, so the certificate list stays under the alert. A new kind needs only a box in the catalogue.
- A line of a box that stands for a kind (a replica, a provider, a plugin fault, a secret wait, the unresolved secret
  references, the detached volumes awaiting a decision) is marked with the worst severity and a link to Alerts, and the
  alert is left out of the rows. An alert no line on screen claims, such as `plugin.pool_not_connected`, is shown as a
  row.

### Bubble and banner

The bell reads `GET api/alerts/bubble` and dismisses through `POST api/alerts/{id}/bubble-dismiss` (this user only). "Dismiss forever" is the ordinary silence, after a confirmation.

The Delivery settings box is on the Alerts tab for holders of `home.manage` and nowhere else, and makes no request without that permission. Its one-line fact reads "Off" or "{n} sinks, from {severity}", with the time of the last failure after a failed row. It opens into a severity select, a check box per sink (a selected sink that is not running is marked) and Save. A selected sink whose plugin instance was deleted is listed as "Removed notification sink" with its id, ticked. It can be unticked, which drops it on Save, but not ticked again, and the fact does not count it. A load error shows Retry, not "Off".

The critical banner shows the open Critical alerts in the Advanced interface. In Basic it is one line linking to System status, with no detail. It publishes its height as `--reeve-banner-height`, so the fixed app bar, drawer and bell sit below it.

### Where findings appear

| Place | What it shows |
|---|---|
| Device view | The "Model findings" section lists every open finding on the device. For `devices.manage` it also shows the device's `device.dependencies_broken` alert above the findings. The section is drawn only when a finding or alert exists or the findings failed to load. |
| Automations (advanced) | The card badge shows the open Error count (`modelFindingCount`) and Warning count (`modelWarningCount`). A held automation lists every hold as a plain sentence ("On hold because …") with its cause, whether its switch is on or off. The edit form adds what to repair while the automation is held, and the finding list while it has any finding. |
| Scenes (advanced) | The card badge and the edit form show the same two counts. |
| Workflow editor | The overlay groups the saved workflow's findings by the block their reference names. The block name is a button, so the canvas opens from the keyboard too. A block deleted since the last save is listed but not clickable. The block library shows no per-block marker. |

The basic (resident) automation and scene views show no findings.
