# Changelog

All notable changes to Reeve are documented in this file. The format follows [Keep a
Changelog](https://keepachangelog.com/en/1.1.0/) and the project adheres to [Semantic
Versioning](https://semver.org/spec/v2.0.0.html). The SDK a Reeve provides is what a plugin manifest's SDK floor is
checked against.

## [Unreleased]

Added:

- **What somebody else changes shows at once.** The web application updates names, rooms, scenes, dashboards,
  automations, permissions, plugin status and the like without a reload. The Android app does the same for devices,
  rooms, scenes and favourites, and closes the sheet of a removed device; for that the server must be on 1.8.0 or
  later, so update it first. An older Android app now shows a changed device name, channel name or critical action
  only at its next read of the device list, up to 15 minutes later, and the values of a source that took over from
  another at that read or with the source's next report.
- **A new API for custom widgets.** A widget whose manifest names `minSdkVersion` gets `window.reeve`, with live device
  views, commands, history and the theme, and is held to the `capabilities` it declares. Its types and a test mock are
  the npm package `@reeve-iot/widget-sdk`. Widgets without `minSdkVersion` keep the earlier API
  ([custom widgets](docs/reference/custom-widgets.md#sdk)).
- **A helper expression can read a device or a helper by its id.** Such a reference survives a rename and a second device
  of the same name, follows a merge, and reaches a device whose name cannot be written
  ([names and ids](docs/reference/helpers.md#names-and-ids)).
- **The helper editor picks values by name.** *Insert value* and the typing suggestions cover
  devices that share a name, names that cannot be written, and helpers of devices. They write the id, and the field shows
  the current name in its place ([the expression editor](docs/reference/helpers.md#the-expression-editor)).
- **An alert when a smoke, carbon monoxide or gas sensor is unreachable.** After 10 minutes without a working source it
  names the sensor and its room, and it resolves when the sensor answers again. It is not raised for a plugin you
  disabled.
- **Blocks can be named.** A name you give a block in the workflow editor stands for its type on the canvas, in
  findings, in the debugger, in the version comparison and in the run history, where the type stays next to it. An
  earlier Reeve does not read a workflow with a named block, so going back to one, or importing such a workflow there,
  does not work.
- **A helper that lost a device or a helper it reads raises an alert.** A renamed, duplicated, merged or removed device
  left the helper at its last value with nothing but "Not updating" on its own screen
  ([references that cannot be found](docs/reference/helpers.md#references-that-cannot-be-found)).
- **Workload volumes can be restored after the database was replaced.** On Kubernetes, adopting the workload of an earlier
  installation keeps its volumes, and an install of the same plugin or a deployment of the same application offers to
  restore them. It works for volumes this release or a later one has applied; for others, [copy the
  data](docs/operations/backup-and-restore.md#workload-volumes-survived-the-database-did-not).
- **The Matter bridge can be deployed again with its pairings.** When the volume of a removed bridge is still kept, its
  deployment asks whether to [restore it](docs/operations/matter-bridge.md#deploying-the-bridge-again-with-its-pairings).
- **Deleting a scene, a workflow or a geofence shows what stops working.** The dialog lists your automations and
  workflows that use it, also through a workflow they call, and for a scene the dashboards with a tile for it.
- **An alert when part of Reeve cannot follow up on an operation.** It names the event, the part and the last error, and
  clears once the event is handled ([alerts](docs/reference/alerts.md)).

Changed:

- **Saving something as it already is changes nothing.** An automation, a trigger, a switch, a scene, a utility meter or
  a baby monitor profile saved without a change is not written, adds no audit entry and keeps the time of its last change.
- **Alerts change together with what causes them.** An alert about a finding, a stopped automation or a missing reference
  appears and clears after the save, publish or removal behind it, and an open alert shows the new name after a rename.
- **A new workflow version stops or resumes automations at once.** This holds for publishing, importing and rolling back.
  If the automations that use the workflow cannot be checked, the version is not published.
- **A blueprint update, repair or rollback stops automations whose inputs no longer fit**, as a publish does. If the
  workflow was published while it was being applied, Reeve says that it changed, and you try again.
- **A save that cannot be checked fails.** When Reeve cannot check the devices that an automation, a scene, a utility
  meter, a baby monitor profile or a channel label refers to, nothing is saved. Before, it was saved and the failure only
  logged.
- **Expressions store ids.** Saving a helper or a workflow turns a typed device or helper name into its id, so renaming
  a device no longer stops an expression, and the editor shows the current name. The upgrade converts the stored helper
  expressions. A name that fits no device or several devices is not converted: Reeve raises an alert, and you edit the
  expression ([names and ids](docs/reference/helpers.md#names-and-ids)). A workflow export names standalone helpers, so
  it still imports into another home. Stored workflows are not converted: a workflow that names
  `${helper.<device>.<helper>}` does not start until you open it and save and publish it
  ([upgrading](docs/operations/upgrading.md#workflows-that-read-a-helper-of-a-device-by-name)).
- **A device shows one state everywhere.** The web application keeps one copy of each device, so a tile, a list, a widget
  and the device page cannot disagree.
- **The admin hub is gone from the API.** `/hubs/admin` and the messages `logicalDeviceChanged`, `logicalDeviceRemoved`,
  `physicalDeviceRemoved`, `logicalDeviceActiveSourceChanged`, `deviceModelFindingsChanged`, `AlertsChanged` and
  `WorkloadStatusChanged` no longer exist; [`changed`](docs/reference/signalr.md#what-changed) on the device hub replaces
  them.
- **Dashboards cost the server less.** A dashboard reads its devices together instead of one by one, and the server
  answers that, and the page of a device, from memory instead of the database.
- **Custom widgets run on the same foundation as the built-in ones.** Installed widgets work as before. A browser tab
  left open over the upgrade shows an empty custom widget until it is reloaded. The preview of a custom widget now
  answers from made-up data and never controls a device ([custom widgets](docs/reference/custom-widgets.md)).
- **A custom widget can state the Reeve SDK it needs.** Reeve does not install, update to or run one it cannot, and says
  why in the gallery, on the installed page and on the dashboard
  ([the SDK version a widget needs](docs/reference/custom-widgets.md#the-sdk-version-a-widget-needs)).
- **Signing out cancels a command that waits for your confirmation.** Before, the question stayed on the sign-in page.
- **Consumption is stored hour by hour.** Utility pages add up these amounts instead of working them out from telemetry
  each time, so a closed period keeps its total after its raw readings are deleted, unless the meter's device, property,
  unit or kind is changed. An hour closes ten minutes after it ends and does not change otherwise, and a silence of a
  power meter's device counts at its last value only for up to two days ([stored
  hours](docs/reference/utility-resources.md#stored-hours)). That limit applies while hours are being closed: in history
  filled from telemetry (at the upgrade, or after a meter's source, unit or kind changed) a value holds until the next
  reading, however long the silence, and if Reeve itself was off, the last value counts for that time. Changing a
  meter's source loses the old source's use since the last closed hour, normally at most about seventy minutes.
  **Right after the upgrade** the meters' history is added up in the background: until then pages say so and the home's
  use has no figure. The part older than raw telemetry is an estimate. The upgrade has a database migration, for which
  every replica has to be stopped.
- **Your switch of an automation is now kept apart from the holds Reeve places.** Only you switch an automation on or
  off. When a device it uses changes or is removed, or the inputs of its workflow change, Reeve puts a
  [hold](docs/reference/automation-and-workflows.md#switch-and-holds) on it instead, one for each reason. **A switched-on
  automation starts by itself once nothing holds it**, also right after you save the repair or rename it, and after a
  removed device or changed inputs, which never started again by themselves before. Switch off the ones that must not.
  Switching during a hold is accepted; the API no longer answers `409` `automation.blocked.device-model`. The API adds
  `isSwitchedOn` and `holds`, and `isEnabled` still says whether the automation runs now. In the web app the switch shows
  your choice, each hold is listed beside it, and nothing has to be enabled after a repair.
  **Right after the upgrade**, automations whose cause has already ended start. Review the list of switched-off
  automations: an earlier release switched some of them off itself and they cannot be told apart. The upgrade has a
  database migration, for which every replica has to be stopped.
- **If you use the Utilities widget, it can show another number after the upgrade.** This happens when one meter for
  everything has no other meter set behind it, when only some of your devices have a meter, or when a second meter, such
  as one for a garage, stands beside the house meter. A home with no meters at all saw "No data available." and now sees
  the sum of every device.
  - If a meter measures everything, such as the house meter or a garage meter: switch the menu to Advanced, open
    **Energy > Utility meters**, edit it and turn on **Measures the whole supply**.
  - If your meters measure only single devices: mark none. The widget now counts every device.
  - The upgrade marks an electricity meter for you only if it has no parent meter, is included in calculations and has
    another electricity meter behind it.

  The widget, the Energy page, the Start page, the tariff preview and the Android app now count the same way: the marked
  meters, or, while none is marked, every device that measures electricity, which they call approximate. A main meter
  that is not marked is then counted on top of its plugs. The upgrade adds this setting: a database migration, for which
  every replica has to be stopped.
- **The Energy page says what it counted.** A sentence under the figures names the marked meters, or says that the
  result is incomplete or approximate, and while no meter is marked it advises marking one. The server now decides what
  to add up, for the browser and the Android app alike. An app of this release shows no power figure on an older server.
- **Used today keeps counting by the marked meter outside your access window.** Before, the main meter and the plugs
  behind it were added up together then.
- **Creating automations needs a token without a device filter.** A personal access token limited to some devices can
  still run them, but gets 403 when it creates, changes, imports, switches on or debugs automations, workflows or
  helpers, or installs a blueprint.
- **The baby monitor checks access and the camera from memory.** The access check of a listening phone and the camera
  check of a watched room no longer query the database, and a database outage no longer skips the access check.
- **Control of devices and scenes is no longer in the audit log.** Commands are under Recent commands of the device,
  which now names who sent each one to people who may see the audit log or manage users, and to everyone on their own.
  A scene and a command cost the database less. A backend that is killed loses up to the last second of the command log.
- **The values a finished automation run worked with are removed after a day.** Its parameters, trigger data and working
  values are dropped from the stored run; the run, its version, how it ended and its history stay.
  [`Workflow:ExecutionHistory:ValueRetentionDays`](docs/operations/configuration.md#automation-run-history) sets the
  number of days. The first cleanup after the upgrade does this for older runs too, and it cannot be undone.
- **Reading devices costs the database less.** The check whether a plugin with a container still has its connection no
  longer queries the database at each device list or device page.
- **The blocked-egress log keeps one row an hour for a refusal that repeats.** The row counts the repeats, so a plugin
  or an automation that keeps retrying a blocked connection no longer fills the log. For an automation the row names the
  latest run that was refused.
- **The upgrade deletes the recorded steps of all earlier runs.** The runs and their log entries stay, without steps. Take
  a backup first if the steps matter.
- **Telemetry takes much less disk space.** Telemetry older than 14 days is compressed and a redundant index is
  removed. After the upgrade the database compresses the existing history in the background, and its disk use drops.
- **A replica takes many times more device reports.** The current state of a device and the workflow runs that wait on
  it are held in memory, and states are stored together within 250 ms. In a measurement with 100 devices and one
  processor a replica took about 7100 changed values per second instead of 530, and at 200 per second the median time
  from a report to its push fell from about 45 to 16 ms.
  [Sizing](docs/operations/requirements.md#device-reports-a-replica-takes) has the figures. A replica that dies loses
  up to the last 250 ms of changes, or everything since the database stopped answering, until the next report of the
  device.
- **A plugin repository sync no longer rewrites the releases that did not change.**
- **Known devices that report themselves again cost the database nothing.** A plugin that announces its devices again,
  for example after it reconnects, cost about 15 statements for each unchanged device. Now an announcement that repeats
  the last one is skipped. The first one after a start of the backend, and one after any change of the device, is still
  checked in full.
- **A device that repeats its state writes less.** Once a minute Reeve stores that the device was heard. It now updates
  one small row for that instead of the whole state with its documents. The upgrade moves the times into a new table: a
  database migration, for which every replica has to be stopped.
- **Replicas send each other less.** With more than one replica, a live update goes only to the replicas a client is
  connected to, the state of a device is kept on the replica its reports arrive at, and a Matter bridge connected to
  another replica is sent only the devices it exposes. With one replica nothing changes.
- **Live updates carry a device's values only.** Its definition (capabilities, channel names and critical flags) is sent
  apart when it changes. The Android app of an earlier release, and a browser tab left open over the upgrade until it
  is reloaded, go on working, but see a changed definition, for example a capability newly marked critical, only when
  they read the device again. If you read the live updates yourself, see the [SignalR reference](docs/reference/signalr.md).
- **Device history is stored once a second.** The readings and state changes of all plugins are held in memory and stored
  together, instead of in a transaction for each group of reports, so charts are up to a second behind. States,
  automations and live updates no longer wait until it is stored. A replica that dies loses up to the last second of
  history, or everything since the database stopped answering. When the database is away for so long that 50,000 rows
  wait, new history is dropped with a warning.
- **Helpers change faster and cost the database less.** The value of a helper is held in memory, announced at once and
  stored within 250 ms. Setting or incrementing one takes about a third of the time it took, and an evaluation no
  longer reads or writes the helper's row itself. A replica that dies loses up to the last 250 ms of helper values,
  those set by hand included, or everything since the database stopped answering; a workflow run that set one goes on.
- **The backend needs less memory to hand plugin files to a pool.** It no longer holds a plugin's whole artifact in memory
  while it unpacks it. Two settings that lower its memory further on a small machine are described under
  [sizing](docs/operations/requirements.md#less-memory-for-the-backend).
- **A changed secret file needs a restart.** The file of `Plugins:GitHubToken` is read when Reeve starts, as those of the
  database password and the signing key already were. The secret files of declared workload settings are still read again.
- **Managed configuration files are read every 30 seconds** instead of every second, so an edit can take that long to apply.
- **Sending plugin files to a pool allocates less memory.**
- **A tap in the Android Device Controls panel no longer waits for the whole device list.** The app sends the command at
  once and afterwards reads only the device it was sent to.
- **Every workload with a volume restarts once after the upgrade**, on Kubernetes and on Docker. On the Manual provider,
  one with an adapter session has to be rendered and redeployed
  ([upgrading](docs/operations/upgrading.md#the-workloads-library-is-1180)).
- **Adopting a workload of another installation removes it.** It was relabelled and kept running before, without an instance
  that could use it. A workload you deployed yourself keeps running, as before.
- **Reeve SDK 1.19.0.** The host provides SDK 1.19.0, so a plugin whose manifest requires it installs.
- **Wait For Template reacts to a change instead of looking every few seconds.** A run waiting on helpers goes on when one
  of them changes. One whose expression reads the time is still looked at every 5 seconds. Between the start and the end of
  a wait the run writes nothing to the database ([wait blocks](docs/reference/automation-and-workflows.md#wait-blocks)).
  The setting `Workflow:WaitPollIntervalSeconds` and the block field `PollIntervalSecondsOverride` are gone: remove the
  setting; workflows, exports and blueprints that carry the field still load and run, and the value is ignored.
  **Unfinished runs of workflows with this block end with `run_image_program_mismatch` at the upgrade**; start them again.
  The upgrade has a database migration, for which every replica has to be stopped
  ([upgrading](docs/operations/upgrading.md#wait-for-template-and-runs-without-a-place)).
- **A trigger that fires takes fewer database statements.** With more than one replica, an automation that you switch off
  or change on one replica can still start on another for a moment, until that one has loaded the change. A webhook secret
  you replace stays valid there for as long.
- **A workflow starts and runs with fewer database statements and commits.** A run that does not wait writes no reminder
  of its own, a run is stored and given its place in one step, a run that was just started is not read back, and the
  result of a block is stored together with the start of the next one. A start that waits for the outcome, by hand or from
  a script, gets it from memory, unless the run holds more than 64 KiB when it ends. With more than one replica, another
  one can for a moment still start a workflow that you just switched off, or the version before the one you just
  published, until it has loaded the change. A start that could not be stored answers 503 with `workflow_start_not_stored` and may be
  repeated. A run that an earlier release stored without deciding its place is decided when this release starts.
- **A trigger that fires no longer checks for removed devices.** An automation that uses a removed device is stopped
  when the device is removed and when something that refers to devices changes. A trigger that fires before that may start a run,
  which fails at the block that uses the device if it reaches it.
- **A connected Matter bridge no longer reads the database every 25 seconds.** The picture of the home it is sent comes
  from memory. A device that is moved to another room or stops answering, and a room that is renamed, reach the
  ecosystem at once.
- **An idle home sends the database far fewer statements.** A home with two replicas and a plugin pool sent about
  900 a minute with nothing to do; a home with three now sends about 105, and almost all of them are how the replicas and
  pools notice each other.
  The periodic checks work from what a replica holds in memory, work starts when there is some, and a connection is no
  longer cleared each time it is used again. What you may notice:
  - An upgrade with a migration right after a replica crashed waits up to two minutes instead of about 30 seconds.
  - A change made directly in the database, past Reeve, is seen with the next change made through Reeve or after a
    restart.
  - The alerts about devices, missing references and sun triggers, and the stop of automations that use a removed device,
    follow a change within seconds instead of being checked every minute.
  - The containers of plugins and applications are checked in full every 5 minutes instead of every minute, next to the
    events of Docker and Kubernetes, which still act at once. A container that stops while its event is lost is noticed
    up to 5 minutes later, a deploy that hangs is reported after 10 to 15 minutes, and a deploy or removal that failed is
    tried again after up to 5 minutes. `Workloads:Reconciler:StatusResyncSeconds` sets the interval.
  - A device command that got no outcome, because the replica that sent it died, reads as timed out after up to about an
    hour instead of 6 minutes. Alerts past their retention are removed once an hour.
  - A replica that alone loses the database is taken out of the cluster after two to two and a half minutes instead of
    about 30 seconds. A pool with a single process that crashed and returns at a new address is back after about a minute.
- **Discovered devices cost the database nothing while nothing changes.** Every scan read and wrote each unknown device in
  the network, and a scan of 50 took 101 to 201 statements. The list is now held in memory and stored only when a device
  appears, changes, is dismissed or is gone. The limit `Discovery:MaxCandidates` holds at once instead of once a day, a
  device that is present keeps its place in a full list, and a dismissed device stays dismissed until it has been away
  for a day.
- **A change to a baby monitor profile applies at once.** The profiles are held in memory instead of being read from the
  database every 10 seconds, so a new profile, camera or sound class counts from the next sound on.
  `BabyMonitor:CameraIndexRefreshSeconds` is no longer read; remove it.
- **Old workload tokens are deleted.** Tokens that were revoked or expired more than 90 days ago are deleted once a day,
  and the API no longer lists them. The audit log still shows when a token was issued, rotated or revoked.
- **Old workload updates are deleted.** Finished updates older than 90 days are deleted once a day with their steps. The
  newest update of each workload stays.
  [`Workloads:UpdateHistory:RetentionDays`](docs/operations/workloads-configuration.md#reconciler-and-repair-thresholds)
  sets the number of days. The first cleanup after the upgrade deletes the existing ones, and it cannot be undone.
- **Camera pictures and device commands read the database less.** A picture of a camera a replica already knows no
  longer reads the device, a command reads a few columns instead of its stored states, and a "set property" block reads
  the device once instead of twice.
- **A plugin update changes nothing until it is committed.** An update of a plugin with containers keeps the new version,
  its permissions and its consent apart from the installed ones until the new containers are healthy, and one that fails
  or is abandoned leaves them as they were
  ([the states of an install and an update](docs/reference/plugin-installs.md#the-states-of-an-install-and-an-update)).
  Changes of a plugin type's permissions and consent are now refused with 409 while it is being installed or updated.
  The upgrade has a database migration, for which every replica has to be stopped. An update that is running during the
  upgrade is carried over. A plugin type that had installation records from two repositories keeps the newest one.

Fixed:

- **A new plugin instance keeps the values you give for its containers.** The instance, its settings, its containers and
  the values are stored together. A value that is not accepted refuses the creation, and nothing starts on the author's
  defaults after a crash ([values](docs/architecture/workloads.md#values-are-stored-with-what-they-belong-to)).
- **An update that brings a plugin its first containers is installed with your values or not at all.** A value that is
  not accepted now refuses the update instead of leaving containers on the defaults.
- **An application or a plugin pool is deployed whole or not at all.** A crash during a deploy no longer leaves an
  application without containers or containers that start on the defaults.
- **The hidden placeholder of a secret is no longer stored as the secret.** Adding a trigger that still holds the
  placeholder is refused; enter the secret again.
- **A plugin repository that GitHub or GitLab does not find is no longer asked for every five minutes.** The waits
  between its syncs grow up to six hours, as after every other failure, and a sync by hand says that the host did not find the
  repository. Its answer is now 422 `repository_not_on_host` in place of 404 `repository_not_found`.
- **An offline device keeps what it can do.** It can still be picked in automations, scenes, blueprints, widget
  settings and tile settings, and the room widget knows what an offline sensor watches. It still shows as unavailable
  and takes no command ([devices](docs/reference/devices.md)). It no longer shows an invented "Off" or temperature
  after a reload, and the room widget's quick actions leave it out.
- **A plugin with containers no longer pretends to switch its repository.** An update from another repository ran the
  containers of the old one. While a plugin has containers, installing it from another repository, whatever the version,
  is now refused with `container_source_differs`: delete the plugin's instances, uninstall it and install it
  from the other repository.
- **The Android favourites widget keeps your favourites when the server cannot be reached.** It asked to sign in, or
  said "No favourites yet", although you were signed in. It now shows the favourites it last read, muted and with the time
  of that read, and says "Can't reach Reeve" when nothing is saved. A sign-out still clears it
  ([Android system surfaces](docs/reference/mobile.md#android-system-surfaces)).
- **A withdrawn widget or blueprint version is no longer offered as an update.** When a resource index marks a version
  as yanked, Reeve asks for confirmation before it installs that version, and labels an installation that runs it. A
  widget or blueprint of the same name from another repository is not affected.
- **Deleting a workflow also deletes its stored on/off state.** The upgrade removes the states that earlier deletions
  left in the database.
- **A combined smoke and carbon monoxide detector no longer reads "Clear" while carbon monoxide is detected.** A
  detection now leads on the tile, never beside the word "Normal", and a critical alarm state raises the alarm on the
  device's card and in the room's safety summary.
- **The phone shows the readings you chose for a tile**, on tiles, favourites and the favourites widget, not only in the
  browser.
- **A media player has its power switch on the browser tile**, as on the phone.
- **The Basic tile settings no longer offer per-channel values that could not be saved**, such as the brightness of one
  channel.
- **The phone no longer shows a scene controller as unavailable** when it has never reported a state, as the browser does.
- **Installed widgets survive changes to their source.** Refreshing or removing a resource index no longer uninstalls
  widgets, and a widget repository with installed widgets can no longer be deleted.
- **A gateway token is not rotated during an update on any route.** The admin route
  `POST api/admin/workloads/instances/{instanceId}/tokens/rotate` answers 409 with the id of the update, as rotating
  from the workload page does.
- **A taken name is no longer a server error.** Renaming a scene or a role to a name that is in use, or importing a
  bundle with a scene whose name is in use, answers 409 and says so. Other requests that collide with a unique value
  or with related data answer 409 instead of 500, and the server log names the database constraint.
- **One application whose consent cannot be checked no longer stops the server from starting.** The others are still
  checked, that application stays as it was and an error in the log names it. Applications are now also checked after
  an update of theirs, so one stopped just as its update started is stopped once the update ends.
- **A device that has gone silent is unreachable in Matter apps.** A sensor, or a detector with its own freshness
  window, that had not reported for a day still looked fine in Apple Home, Google Home and the others. This includes a
  healthy sensor that reports only on change, such as a door contact, when it was quiet that long. Deploy the bridge of
  this release for it. An open browser page and the Android app now grey it out too, without being reloaded.
  Silence counts from the last reported value, so a sensor can be grey while its "last seen" is recent.
- **The coverage of a main meter counts three levels of meters once.** A plug behind a sub-distribution meter was added
  to it again. A sub-meter without a reading, or left out of calculations, is replaced by the meters behind it.
- **A car charger's energy is counted once on the Energy page.** A charger that reports both the session and its total
  energy was added twice to Used today.
- **A browser no longer deletes favourites added on another device.** Changing the view mode, dismissing the next
  steps or clicking a star in a tab opened earlier replaced the stored favourites and settings with that tab's copy.
  A star now adds or removes only its own device, and `PUT /api/users/me/preferences` merges custom properties by key
  and leaves the favourites alone when the request has none ([user preferences](docs/architecture/data.md#user-preferences)).
  The Android app adds and removes single devices too. It needs a server of this release or a later one to change
  favourites, and says so on an older one ([mobile app](docs/reference/mobile.md#device-sheets)).
- **A workload parameter edit is stored completely or not at all.** The parameters, the network attachment pin and the
  consent are one transaction. Before, a consent that could not be stored still answered success, and Reeve later held
  back the whole plugin or application. Now the edit is refused with an error and nothing changes.
- **An open screen shows the new value of a helper.** The Helpers page, the linked helpers of a device and helper widgets
  kept the old value until the page was read again. They now change as the value or its evaluation status changes, at
  most once a second per helper, and read again after a reconnect.
- **A live update and a read of a device agree on whether it is stale.** A device that reported a reading with an old
  timestamp of its own was pushed as stale and shown as fresh after a reload. Both now follow the time Reeve last heard
  it.
- **A device change that arrives while the Android app loads its device list is no longer lost.** Home, Devices, the
  controls panel, shortcuts and the favourites widget now share one list, so the app also asks the server for it less
  often.
- **The alert `configuration.not_loaded` stays while any replica cannot load the group.** A replica that loaded it closed
  the alert of one that could not, which kept working with old settings, for `Access` with old rights. The alert now
  names the replicas, can take 30 seconds longer to appear, and closes once every replica has answered and none has the
  trouble.
- **Rolling a blueprint back now changes the installed workflow.** It used to add a second workflow and leave the
  installation and its running workflow on the newer version. A rollback now rewrites the workflow of one installation,
  overwriting changes made to it by hand, and asks for input values that the chosen version needs. If you rolled a
  blueprint back before, check your workflows for that second copy and which version the installed one runs: nothing is
  repaired automatically. An API client that rolls back a blueprint installed more than once must send
  `installationId`.
- **The event log records that a repair closed an issue.** A finished repair resolved the issue without a
  `repairs.issue.cleared` entry; the entry now names the person who ran the repair.
- **A plugin update no longer says it failed while its containers are still being updated.** An error after the update
  of the containers had started closed the operation as failed, and nothing corrected it. The operation now stays open
  and ends with the real result. When the new version runs and only the last step failed, it says so.
- **A device with two sources no longer shows the values of its backup source.** A report of a backup source changes
  only that source. A browser tab opened before the upgrade shows new values of a backup source only after a reload.
- **A meter on power no longer bills energy that nobody used.** Power is stored only when it changes, but the meter
  drew a straight line from one reading to the next, so a plug that idled for hours and then switched on was billed far
  too much, and a steady load too little or nothing. A reading now holds until the next one, and the last one until now,
  or until the last report of an offline device. **Totals, costs and budgets of the last 90 days change with the
  upgrade**; older periods are still read from hourly averages. When a device fell silent and came back, its last value
  is counted for the whole silence ([the meter rules](docs/reference/utility-resources.md#meters)).
- **Devices such as DLNA renderers no longer flicker offline.** A request that asked to close its connection could be
  followed by another on the same connection, which the device had already closed.
- **A workload with a volume group can write its new volume on Docker.** When the image already had a directory at the
  path, the workload was denied access to the empty volume and restarted in a loop, as the Matter bridge did with its
  suggested user and group. One that is already in the loop recovers when the upgrade applies it again.
- **A burst of commands to plugins no longer loses some of them.** When more than 64 commands reached the plugins of one
  pool at the same moment, for example when many automations started at sunset, the rest were refused and nobody repeated
  them. They now wait for their turn, and one slow plugin no longer takes the places of the others. At most 48 commands of
  a replica run in a pool at once, 16 of them for one plugin instance, and a command still fails when it is not done
  30 seconds after it was given. Workflow blocks of plugins wait in the same way: at most 16 blocks of one plugin and 32
  of all plugins of a pool run at once for a replica, and the wait counts toward the timeout of the node. The backend and
  the plugin pools have to run this release for a home with more than one replica to have the full effect.
- **Many commands at once to a plugin with its own workload no longer block its state reports.** With about 60 or more at
  the same moment, for example to Z-Wave or Matter devices, the commands and the reports waited for each other, and some
  commands failed after 10 to 30 seconds although the devices carried them out. The backend and the plugin pools have to
  run this release.
- **Blinds with tilt work in Matter apps.** A cover that can tilt always looked fully open. It now shows its position and
  its tilt, and the tilt can be set from the app. If an app keeps showing the old controls, [recreate the
  device](docs/operations/matter-bridge.md#switches-and-outlets). A blind without tilt, and a CO or gas detector that
  reports only a general alarm state, could also miss updates and no longer do.
- **A camera that gives an empty picture is reported as unavailable.** The snapshot request answered with success and no
  picture, and now answers 503 as for any other camera that does not respond.
- **Deleting a workload's data on Docker also deletes a volume it had restored.** The volume stayed on the disk and was
  not listed any more. One that an earlier release left behind stays until you delete it by hand.
- **A long refusal of a command is kept.** A plugin's reason of more than 500 characters no longer loses the command's
  outcome: the command is recorded as failed with the start of the reason.
- **A device with a very long name is no longer left out.** A name of more than 200 characters from a plugin is shortened
  instead of stopping the device from appearing or updating, and a source can still be detached from such a device.
- **A webhook id sent to the API as a number or another value that is not text is refused.** It was saved without the
  check that no other user holds the id.
- **Deleted users and merged devices leave nothing behind.** Deleting a user now deletes their personal dashboards, and
  merging two devices removes the merge suggestions of the device that is merged away. The upgrade removes such
  leftovers that already exist.
- **Deleting a device is announced only to those who could see it.** The live message with the id of the deleted device
  also reached signed-in users the device was hidden from.
- **One device that does not answer no longer holds up the whole Matter bridge.** Commands to other devices, scenes,
  camera pictures and pairing messages waited up to 30 seconds for each such device. Every device now has a queue of its
  own, and a command the controller has already reported as failed no longer runs late. The bridge's "Command timeout"
  field, which had no effect, is gone.
- **A cost with a time-of-day rate no longer warns about hours that are still to come.** When a rate changed later in the
  day, the Utilities widget said that the sensor reported nothing, or reported infrequently, although the meter worked.
  The costs are the same.
- **A plugin starts without a long wait after its type moved to another pool.** A replica that had not read the move yet
  could refuse the new pool, and the instance then started 30 seconds or more later.
- **A change reported while a plugin starts no longer gets lost.** When a plugin with an adapter (Zigbee2MQTT, Z-Wave,
  Bluetooth, virtual devices) started, was updated or moved to another pool process, a report of that moment, such as an
  alarm of a leak sensor, could start no automation and leave no trace in the history. It now arrives a few seconds late.
  A value that changes and changes back within those seconds is still not seen.
- **The last states a plugin reports before it stops reach automations and helpers.** They were stored, but could be left
  unannounced.
- **A camera preview made of still pictures asks far less of the media plane.** Every picture, one a second, asked the
  plugin and sent the media plane three to four requests to prepare it. That now happens once a minute per camera.
- **A changed camera password reaches the media plane after a restart of the backend.** The media plane kept the old
  password and the camera had no picture until the media plane was restarted.
- **A camera that stops in the middle of a picture no longer holds the request.** The time limit of a snapshot, a
  detection's still and its clip now covers the whole picture. Such a camera could also hold every other request of
  the Matter bridge for minutes.
- **A safety sensor that stopped answering no longer reads as safe.** The Safety tile of the room summary said
  `All clear` for a leak, smoke or gas sensor that was offline, silent or had never reported. It now says, for example,
  `1 sensor unavailable`, so a dashboard that was green can stop being green
  ([what the tile says](docs/guide/dashboards.md#what-the-room-summary-says-about-safety)). The cards of smoke and gas
  detectors say `Unknown` instead of `Safe`, and a sensor card says `Unknown` instead of a green `Dry`, `Clear` or
  `Closed`. A detected leak or gas stays on the card, for an offline sensor until the page reads it again. The room's
  presence, temperature and humidity ignore sensors that do not answer, and its Health tile no longer asks for attention
  because a healthy sensor has been quiet for half an hour. An open page now notices that a sensor went silent also while
  other devices keep reporting.
- **A smoke, carbon monoxide or gas detector can be watched for silence.** Give the device a freshness window on its
  page, and it shows as unavailable after a day without a report. Without a window it is never judged by silence.
- **A helper follows a report that arrives late.** When a device reported a state more than two minutes old, for example
  after its plugin had lost the connection, the device showed the new value and the helpers computed from it kept the old
  one until the next report. They now follow at once. Such a change starts no automation, on the device or on the helper.
- **A sticky device keeps its backup source.** The device returned to its first source as soon as that worked again,
  unless someone had opened the device meanwhile. It now stays on the backup until that fails.
- **Helpers and waiting workflow runs notice a change of the active source.** When another source of a device took over,
  a helper kept the old source's value until the next report, and a waiting run could miss the new one.
- **An automation says when its scene, called workflow or geofence was removed.** It looked healthy, but its runs failed,
  did not start or were never triggered. The automation now names what is gone, and System status shows the same alert
  as for a removed helper.
- **The Vendor ID, Product ID and Fabric label on the Matter bridge page never took effect.** They were saved, but the
  bridge did not receive them. The fields are gone, and the page shows the Vendor ID and Product ID the bridge reports.
  If you typed a number there, for example for Google Home, set **Vendor ID** and **Product ID** under **Admin, Matter
  Bridge, Overview**, in **Settings** on the **Deployment** card
  ([how](docs/operations/matter-bridge.md#step-4-commission-each-ecosystem)). Changing it means pairing every ecosystem
  again, so do it before pairing the others. Reload a browser tab opened before the upgrade to use the page.
- **An automation also says when something is missing in a workflow that its workflow calls.** A removed scene, helper
  or called workflow there showed up only when a run failed. The alert stays on the automation and names the called
  workflow. A removed device in a called workflow is still not reported ahead of time.
- **A blueprint rollback can be approved when the server asks for it.** If the blueprint had left the catalogue or its
  details did not load, the dialog only showed the refusal. It now offers the script approval.
- **Move to room works in the mobile app.** The room list opens in front of the device sheet, and the sheet, Home,
  Devices, the widgets and the controls panel show the new room. The list opened behind the sheet, a move could leave a
  tab blank until the app restarted, and the old room stayed until a refresh. A device just paired also appears once you
  choose its room. The lists and sign-out question of a Settings screen opened from a Quick Settings tile also open in
  front of it.

Upgrading from 1.7.4:

- **A full stop.** This release has a database migration: stop every replica and start the fleet on this release
  ([the full stop](docs/operations/upgrading.md#the-full-stop)). On Helm, set `backend.strategy` back to `Recreate` first
  if you changed it.
- **The recorded steps of all runs made before the upgrade are deleted.** A run still in progress shows only the steps
  recorded afterwards. [Back up the database](docs/operations/backup-and-restore.md) first if you need them.
- **The values of finished runs are removed** by the first cleanup, for every run that finished more than a day ago. To
  keep them longer, set `Workflow:ExecutionHistory:ValueRetentionDays` before the new release starts.
- **Automations that Reeve had stopped start by themselves once the cause is gone**, some right after the upgrade. Then
  open the automations list: switch off those marked *On hold* that must not start, and switch on those an earlier
  release left switched off that should run
  ([switch and holds](docs/reference/automation-and-workflows.md#switch-and-holds)).

## [1.8.0-alpha.6] - 2027-01-01

The sixth early prerelease of 1.8.0, for testing. It is not meant for production: what it introduces can still change
before 1.8.0.

- This build carries what the [Unreleased section at its tag](https://github.com/reeve-iot/reeve/blob/v1.8.0-alpha.6/CHANGELOG.md#unreleased)
  lists. It has two database migrations since 1.8.0-alpha.5, so every replica has to be stopped for the upgrade.
- New since 1.8.0-alpha.5: your switch of an automation is kept apart from the holds Reeve places, home electricity is
  counted in one place, helpers can read a device by its id, a device that has gone silent shows without a reload, and a
  backend needs less memory to recognise changes of the configuration.

## [1.8.0-alpha.5] - 2026-12-31

The fifth early prerelease of 1.8.0, for testing. It is not meant for production: what it introduces can still change
before 1.8.0.

- This build carries what the [Unreleased section at its tag](https://github.com/reeve-iot/reeve/blob/v1.8.0-alpha.5/CHANGELOG.md#unreleased)
  lists. It has no database migration of its own since 1.8.0-alpha.4; an upgrade from an earlier release still needs every
  replica stopped.
- New since 1.8.0-alpha.4: replicas send each other less, live updates carry a device's values only and its definition
  apart, and a plugin repository sync no longer rewrites the releases that did not change.

## [1.8.0-alpha.4] - 2026-12-31

The fourth early prerelease of 1.8.0, for testing. It is not meant for production: what it introduces can still change
before 1.8.0.

- This build carries what the [Unreleased section at its tag](https://github.com/reeve-iot/reeve/blob/v1.8.0-alpha.4/CHANGELOG.md#unreleased)
  lists. It has a database migration, also from 1.8.0-alpha.3, so every replica has to be stopped for the upgrade. Going
  back means restoring the backup taken before it.
- New since 1.8.0-alpha.3: devices that report without a change cost the database far less, device history and the
  command log are stored once a second, and a workflow start that waits for its outcome gets it from memory.
- Control of devices and scenes is no longer in the audit log. Commands, with who sent them, are under Recent commands of
  the device.
- Fixed since 1.8.0-alpha.3: blinds with tilt in Matter apps, many commands at once to a plugin with its own workload,
  empty camera pictures, and the blocked-egress log of automations that keep retrying.

## [1.8.0-alpha.3] - 2026-12-30

The third early prerelease of 1.8.0, for testing. It is not meant for production: what it introduces can still change
before 1.8.0.

- This build carries what the [Unreleased section at its tag](https://github.com/reeve-iot/reeve/blob/v1.8.0-alpha.3/CHANGELOG.md#unreleased)
  lists. It has no database migration of its own since 1.8.0-alpha.2; an upgrade from an earlier release still needs every
  replica stopped.
- New since 1.8.0-alpha.2: devices, alerts, phone locations, access tokens and the Matter bridge cause far fewer
  database statements when nothing changed, a slow device no longer holds up the whole Matter bridge, and a burst of
  commands to plugins waits instead of being refused.
- A meter that counts energy from power readings holds the last value, so its totals of the last 90 days can change after
  the upgrade.

## [1.8.0-alpha.2] - 2026-12-30

The second early prerelease of 1.8.0, for testing. It is not meant for production: what it introduces can still change
before 1.8.0.

- This build carries what the [Unreleased section at its tag](https://github.com/reeve-iot/reeve/blob/v1.8.0-alpha.2/CHANGELOG.md#unreleased)
  lists. It has database migrations, also from 1.8.0-alpha.1, so every replica has to be stopped for the upgrade. Going
  back means restoring the backup taken before it.
- The upgrade deletes the recorded steps of the earlier automation runs, and the values of the runs that finished more
  than a day ago are removed after it.
- New since 1.8.0-alpha.1: an idle home asks the database for far less, the values of helpers and the definitions of
  triggers and workflows are read from memory, and a workflow starts in one step with ReeveWorkflow 3.2.0. The host
  provides Reeve SDK 1.18.0.

## [1.8.0-alpha.1] - 2026-12-29

An early prerelease of 1.8.0, for testing. It is not meant for production: what it introduces can still change before
1.8.0.

- This build carries what the [Unreleased section at its tag](https://github.com/reeve-iot/reeve/blob/v1.8.0-alpha.1/CHANGELOG.md#unreleased)
  lists. It has a database migration, so every replica has to be stopped for the upgrade. Going back to 1.7.4 means
  restoring the backup taken before it.
- The current state of the devices is held in memory
  ([device reports a replica takes](docs/operations/requirements.md#device-reports-a-replica-takes)).

## [1.7.4] - 2026-12-28

Added:

- **A plugin is told before its instance is deleted.** It can then release what it set up outside Reeve, such as a
  pairing or a sign-in, and the delete dialog says what that is. The delete waits up to 15 seconds for the plugin. The
  page says when the plugin could not do it, or cannot be told because it is not running.

Changed:

- **Reeve SDK 1.17.2.** The host provides SDK 1.17.2, so a plugin whose manifest requires it installs.

Upgrading from 1.7.3:

- **No full stop.** This release has no database migration, so the replicas may be replaced
  [one at a time](docs/operations/upgrading.md#upgrading-one-replica-at-a-time). Until every replica and every plugin pool
  runs this release, install no plugin version that needs SDK 1.17.2, turn off the automatic update of plugins, and delete
  no plugin instance: a replica of 1.7.3 refuses such a version, which stops its instances, and does not tell the plugin
  of a delete.

## [1.7.3] - 2026-12-28

Added:

- **An Adjust Property block.** It raises or lowers a number, such as a light's brightness, by a step and keeps it
  within its range. Adjustments made in quick succession add up, even before the device has reported the first one.
- **An Adjust Hue block.** It turns a light's colour around the colour wheel by a number of degrees.
- **Dials on remotes.** A plugin can report that a dial was turned, with the number of steps, positive for clockwise. A
  device-event trigger has a Rotate event type and a `steps` payload field, and the device page, the tile and the event
  history show which way and how far. A scene controller can also report the dial last used. A device-event trigger
  without an event type also fires on rotation.

Changed:

- **Reeve SDK 1.17.1.** The host provides SDK 1.17.1, so a plugin whose manifest requires it installs.

Upgrading from 1.7.2:

- **A full stop.** This release has a database migration: stop every replica and start the fleet on this release
  ([the full stop](docs/operations/upgrading.md#the-full-stop)).

Fixed:

- **Deleting several plugin instances at once no longer fails with a conflict.** A delete could collide in the database
  with recording the instance's devices as offline or with a health report of a shared device, answer 409 and leave the
  instance to be deleted again. Merging, detaching and regrouping devices had the same collision.
- **An instance shows why its workload is still deploying.** The reason was only visible once the workload had failed.
- **A workload frame for a plugin instance that is not running is logged as a warning again**, not as an error.
- **A dial rotation is not a button press.** The Matter bridge does not forward one, and a remote does not show it as its
  last press.
- **A replica that loses the database no longer disturbs the others.** After a replica joined or left, new plugin
  instances could fail to show as running on every replica until the cut-off one was back. The others now take it out of
  the cluster after about 30 seconds.
- **The light sheet in the Android app scrolls as a whole.** Brightness is a horizontal slider instead of a large block
  that filled half the screen and stayed in place, so the other controls fit under it.
- **Setting the home location no longer reports missed sun triggers.** Automations on sunrise or sunset were reported as
  not run for a day on which the home had no location yet.
- **A pod the cluster refuses to create is reported with its reason.** With Pod Security, an exceeded quota or a
  rejecting admission webhook, a Kubernetes Deployment workload stayed deploying until it stalled. It is now `Degraded`
  with "Kubernetes refused to create the pod: …" and recovers by itself once the cluster accepts the pod. The chart
  grants the permission this needs. Without the chart, grant the backend's service account `list` on `replicasets`
  (`apps`) in the workload namespace; without it the message names the missing permission.

## [1.7.2] - 2026-12-27

Added:

- **A capability switch.** `MatterPairing` turns off changing the Matter bridge's configuration and identity,
  opening a commissioning window, removing a fabric and rotating the pairing code.
- **`Audit:LogSensitiveData`.** Set it to `false` to write audit entries without the source address, the user name
  typed at sign-in, and the subject and email address from the identity provider. It is on by default.

Changed:

- **Reeve SDK 1.16.0.** The host provides SDK 1.16.0, so a plugin whose manifest requires it installs.
- **`PluginInstall` also refuses every change of a plugin pool**, a new token and deleting a pool included, and
  renewing a plugin's workload consent.
- **`WorkloadOperations` also refuses restart, redeploy, scan, pause and resume of a workload**, marking a retained
  volume handled, and deploying, updating, starting, stopping and removing an application.

Fixed:

- **Cancel works while a plugin's setup waits.** It was off until the plugin answered, which took minutes when the
  plugin waited for somebody at the device. The same applies to a repair.
- **The media plane starts on a Docker installation.** It stopped at once, saying that `/config` is not writable.
- **Demo content works with managed indexes.** An installation that had stored the official index before
  `Managed:Indexes` declared it could fail with "Resource index was not found".
- **A restart during the first load of a plugin index no longer leaves it half loaded.** The next sync of the index
  also syncs its repositories that were never synced.

Upgrading:

- **An installation with `PluginInstall` or `WorkloadOperations` off loses those operations.** To run one, turn the
  switch on and restart.

## [1.7.1] - 2026-12-26

Fixed:

- **Deleting a plugin instance finishes when you leave the page.** Leaving it while the plugin was still stopping ended
  the delete half-way, and the instance stayed disabled until you deleted it again.
- **The plugin cards fit a phone.** The labels covered the name and squeezed the description.
- **A Docker installation runs the images of its own release.** The Compose files of 1.7.0 name the images of 1.6.1.

Upgrading:

- **A Docker installation of 1.7.0 still runs 1.6.1**, unless you set `REEVE_VERSION` yourself. Upgrade it like an
  installation of 1.6.1: with a [full stop](docs/operations/upgrading.md#the-full-stop).

## [1.7.0] - 2026-12-26

Added:

- **A plugin pool can run plugins written in Python.** The pool's settings have a new choice, Python: the
  recommended version, the latest one, or one from 3.12 to 3.15. The pool downloads its newest patch from `github.com`
  when it starts
  ([Python plugins in a pool](docs/operations/plugin-pools.md#python-plugins-in-a-pool)). A plugin that needs another
  Python than the pool has is refused with what to choose, and its automatic update waits until the pool has it. The
  version list, the pool choice of the install dialog and the Pools tab show which Python is needed and which pools fit.

Changed:

- **The Android app asks before it shares your location.** After you sign in it explains what the location is used for,
  and sharing stays off until you agree. If you never changed the switch, the app asks once after the update. It no
  longer needs the "Allow all the time" permission.
- **The baby monitor asks for permission to set exact alarms.** Open **Check readiness** after the update and allow it,
  or a stopped monitor may not be reported on time.
- **A helper's debounce counts for all replicas together.** Every expression helper is evaluated in one place of the
  installation, one evaluation at a time.

Removed:

- **The metrics `reeve_helper_evaluation_dropped_total` and `reeve_helper_evaluation_queue_depth`.** Remove them from
  your dashboards and alerts.

Fixed:

- **The setup of a plugin with steps starts with what is known.** A discovered device brings its address into the first
  step, and Edit configuration shows the saved values there. Passwords stay empty.
- **Back in the setup of a plugin keeps what you entered.** The step before came back empty. Only passwords have to be
  typed again.
- **mDNS discovery finds the devices of every installed plugin.** It looked only for the service types in
  `Discovery:Mdns:ServiceTypes`, and now also for those the plugins name.
- **A native plugin keeps its connection between the steps of its setup.** The steps ran in any replica of the pool, and
  the plugin's process ended after 30 seconds, so a device showed a new pairing code when the first one was entered late.
- **The failure of a plugin in Rust or C reads as its message.** The general code `FAILED` no longer stands before it; a
  code that says more still does.
- **The Android app reaches a server on the home network on Android 17.** It asks for the "Nearby devices" permission
  that Android 17 requires, and the sign-in names the permission when it is missing.
- **Settings in the Android app open without an error for everyone.** A user who may not add devices got "You do not have
  permission to perform this action".
- **The first-run wizard says when the plugin list is loading for the first time.** It kept saying that the pool was not
  running, although it was.
- **Deploying the first plugin pool asks only for a name.** The other settings have suggested values under **Advanced
  settings**, and the button to the next step is always in view.
- **Workflow problems and the debugger name blocks as you see them**, for example "Compare (2 of 3)", not by an internal
  id, and ask you to choose a property or a helper while one is missing.
- **A long loop of device commands in a workflow no longer slows down as it runs.** Every command sent without a wait in
  between made the next one cost more time and memory until the run ended.
- **Cookies are marked `Secure` behind an HTTPS proxy on Compose.** The frontend replaced the proxy's
  `X-Forwarded-Proto` with `http`. Afterwards a browser that signed in over HTTPS cannot sign in over plain HTTP on the
  same host name; use the HTTPS address, or the IP address on the local network.
- **A session renewed by a WebSocket behind Traefik keeps its `Secure` cookie.** Traefik sends `X-Forwarded-Proto: wss`
  for a WebSocket, and the backend did not count it as HTTPS.

Upgrading from 1.6.1:

- **A full stop.** This release has a database migration: stop every replica and start the fleet on this release
  ([the full stop](docs/operations/upgrading.md#the-full-stop)).

## [1.7.0-alpha.1] - 2026-12-25

An early prerelease of 1.7.0, for testing. It is not meant for production: what it introduces can still change before
1.7.0.

- This build carries what the [Unreleased section at its tag](https://github.com/reeve-iot/reeve/blob/v1.7.0-alpha.1/CHANGELOG.md#unreleased)
  lists. It has a database migration, so every replica has to be stopped for the upgrade.
- A plugin pool can run plugins written in Python
  ([Python plugins in a pool](docs/operations/plugin-pools.md#python-plugins-in-a-pool)).

## [1.6.1] - 2026-12-24

Fixed:

- **The first-run wizard helps when no plugin pool exists.** It offered demo devices that could not start. It now deploys
  the first pool and makes it the default, and says when a pool is not running yet.
- **Adding a line to a saved multi-line secret no longer destroys it.** The field shows that the saved value is hidden and
  that new text replaces all of it, and a value that mixes `***` with other text is refused.
- **Stopping a plugin pool asks first** and names the plugins that stop with it. A stopped pool raises one alert that says
  so, instead of several about missing replicas and failed plugins.
- **The debugger says when its session is lost**, for example after a restart of Reeve. It kept showing a paused run whose
  buttons did nothing.
- **An open workflow has its own address**, so a reload keeps it open and the browser's Back leaves the editor.
- **The question about unsaved changes no longer flickers or loses its buttons** while the workflow editor redraws.
- **`${value}` and `${item}` are no longer shown as an error** in an expression of a block that provides them.
- **The value of Set Property is chosen in the block's own panel.** It was hidden in the window behind the connection
  line. Workflows you already have keep working.
- **The predicate of Wait For Property and Filter opens in Expression mode**, the only one in which it can be valid.
- **Searching for a block opens the groups with matches.**
- **The settings panel of a block is wide enough** for its "Connection" tab and no longer scrolls sideways.
- **The workflow editor lists each problem once and no longer covers the blocks with them.** A bar below the drawing area
  counts the problems, and a click opens the list.
- **Plain words when you choose a property** instead of texts such as "T is Number".

## [1.6.0] - 2026-12-24

Added:

- **A shorter installation.** `deploy/scripts/setup.sh` prepares a Compose install, rootless Docker included, and
  `deploy/helm/quickstart/` holds a database and a values file for Kubernetes
  ([deployment](docs/operations/deployment.md)).
- **One replica can be restarted by itself.** `POST /api/system/replicas/{id}/restart` with `{"confirm": true}`.
- **Administrators can keep password sign-in while single sign-on is in use.**
  `Authentication:Oidc:AdministratorPasswordSignIn` is off by default and read at start. Under Compose set
  `AUTHENTICATION__OIDC__ADMINISTRATORPASSWORDSIGNIN` in `.env`.
- **Plugins in Rust, C and other compiled languages.** A plugin can be a Linux program instead of a .NET assembly. You
  install, update and configure it like any other. It runs in a process of its own in the pool, so a crash ends that
  plugin only, and Reeve starts it again and shows why it ended. The version list shows the platforms it is built for and
  offers no install when yours is missing. It cannot deploy workloads, and the ports it opens are not limited, the same
  as for a .NET plugin ([native plugins in a pool](docs/operations/plugin-pools.md#native-plugins-in-a-pool)).
- **For plugin authors: a C interface and a Rust crate.** `reeve.h` and the crate `reeve-plugin` come with the SDK, and
  `reeve-plugindev pack` builds a release for `linux-x64` and `linux-arm64`
  ([native plugins](docs/development/plugin-authoring.md#native-plugins)).
- **Reeve SDK 1.14.1.** The host provides SDK 1.14.1, so a plugin whose manifest requires it installs.
- **Breakpoints in the workflow editor.** Right-click a block, before a debug run or during one
  ([debugger](docs/reference/automation-and-workflows.md#debugger)).
- **The page of a run shows its end** without a reload.
- **A page for one plugin pool.** The name of a pool on the Pools tab opens its page: its replicas and their state, which
  instances run on each with their health and fault, how often a start failed and when the next try is due, the pool's
  open alerts, its actions, its deployment and its log, which for a pool with several replicas is that of the replica
  chosen on the page. The pool alerts lead there
  ([the page of one pool](docs/operations/plugin-pools.md#the-page-of-one-pool)).
- **The web app and the phone show the notifications missed while they were offline**, at most the newest 50.
- **The phone rings once when the baby monitor has been broken for 5 minutes.** A switch on the phone turns it off.
- **The Cluster tab of System status lists the background work**: each step with its last success, its next run and its
  last error. A step that fails for more than an hour raises the alert `background.step_failing`
  ([background steps](docs/operations/running-multiple-replicas.md#background-steps)).
- **A discovery scan asks every running plugin that finds devices**, on whichever replica the scan runs.
- **Webhook calls are deleted after 90 days.**
- **The plugin pages show a running install, update or uninstall**, with its step, and why the last one failed
  ([one operation per install](docs/reference/plugin-installs.md#one-operation-per-install)).
- **The web app and the phone stay signed in while Reeve restarts.** They reconnect by themselves and say since when the
  screen is out of date.
- **A role change at the identity provider takes effect after about five minutes**, on every replica. A session whose
  refresh token the provider refuses ends at once.
- **A plugin instance keeps running when a backend replica stops or dies.** It is no longer tied to the replica that
  started it: every replica reaches it, and its own calls go to a replica that is up. The connections and uploads the
  lost replica was serving end with it.
- **A pool keeps device reports while no backend answers**: the newest state, availability and description of each
  device, up to 2,000 reports for each instance, sent once a backend is back. Momentary events, such as a button press,
  are not kept.
- **The two pool alerts name the instances that were starting when the pool was last seen**, so you know which one to
  disable when a plugin ends its pool.
- **A schedule that did not run says so.** The alert `automation.schedule_missed` names the automation and the first
  missed time when a `Cron` or `Sun` trigger could not start within 10 minutes of its due time. An occurrence missed by
  less runs late, once ([schedules](docs/reference/automation-and-workflows.md#schedules-and-missed-occurrences)).
- **Spread plugins evenly over a pool's replicas.** A button on the card of a pool with more than one active replica
  moves running plugins until the replicas' counts differ by at most one; each moved plugin restarts once
  ([spreading the plugins](docs/operations/plugin-pools.md#spreading-the-plugins-over-the-replicas)).
- **`backend.environment` sets the backend's ASP.NET Core environment in the Helm chart.** The default stays `Production`
  ([Helm chart values](docs/operations/configuration.md#helm-chart-values)).
- **The alert `configuration.not_loaded`** names a part of the configuration that a replica cannot load from the
  database. The replica works on with the last state it loaded and tries again every 5 seconds.

Changed:

- **A new run driver executes every workflow run**, whether a trigger, a webhook, a schedule, a script, the execute
  endpoint or the debugger starts it. Waits survive a restart. A wait may sit inside a loop, branch or try/catch.
- **A start is refused as a whole** when a workflow it calls is switched off, has unresolved import references, has its
  own execution timeout or retry policy, or its owner may not script. A workflow without blocks is refused too (`400` on
  the execute endpoint).
- **A workflow without a block is not published.** Publish and rollback answer 400, and a save, create or import keeps it
  as a draft with the finding `workflow-has-no-blocks`.
- **Finished runs from before the new run driver leave the administrators' run list** and stay in the history of their
  workflow.
- **The checkpoint policy of a workflow is gone.** Files that carry it still import.
- **Time in the queue counts toward a workflow's execution timeout.**
- **A stopping replica starts no further block.** Its runs move to another replica or wait for the next start. A run that
  a restart interrupted waits up to 2 minutes for the plugins before its next block.
- **A script or execute call that waits when its replica stops ends with `child_outcome_lost`** while the run goes on. A
  cancelled script no longer cancels the run it started, and a superseded run is reported as cancelled.
- **The history shows a block's inputs when the block finishes, and the live view does not show the blocks of a called
  workflow.** `reeve_active_workflows` no longer counts parked runs.
- **Debug sessions live in memory** for 24 hours, with the newest 50 snapshots, and are lost with their replica. A run
  whose replica stops goes on without its debugger, past its breakpoints, and commands devices. Any replica answers a
  command, and a second execute of a session is refused with `409`.
- **A failed run is logged**, with its node and error; a cancelled or timed-out one too, at Information.
- **The alert `ClusterWorkflowWakesLost` is gone**, and so are the metrics `reeve_workflow_suspensions_total`,
  `reeve_workflow_suspension_duration_seconds`, `reeve_workflow_suspension_wakes_total`,
  `reeve_workflow_recovery_claimed_rows` and `reeve_workflow_recovery_endings_total`.
- **Automations no longer depend on one replica that holds the triggers.** Reports, phone locations and webhook calls are
  evaluated on the replica that receives them, and one clock runs the schedules and moves to another replica when its own
  stops ([when a replica dies](docs/operations/running-multiple-replicas.md#automations-when-a-replica-dies)).
- **Schedules go on within a minute when the replica that runs them stops while others stay.** An occurrence that falls
  due in between runs late. Periodic clean-ups and refreshes, the work on containers and the closing of an interrupted
  plugin install can wait up to a minute then, too.
- **The minimum interval of a camera trigger holds across a restart.** It is stored in PostgreSQL.
- **A saved setting takes effect at once on the replica that took it, and on the others within moments.** A save no
  longer waits for the other replicas and is no longer refused because one of them is behind.
- **Declared workload settings are written into the ordinary workload settings.** Changed values apply without a restart,
  and a declaration that cannot be applied raises `configuration.pending` at once
  ([managed workload settings](docs/operations/workloads-configuration.md#managed-workload-settings)).
- **Each counter increment is stored and announced by itself.** An automation sees every value of a counter, and an
  increment is no longer lost when its replica stops. The increment endpoint and the block "Increment Helper" answer with
  the new value, so a workflow that added the delta to the answer must stop doing so.

Removed:

- **`DeviceModel:LeaseDuration`, `DeviceModel:LeaseRenewalInterval` and `DeviceModel:ErrorBackoff`.** The background
  steps `device-model-jobs` and `device-redescribe` apply the changes of device models and need none of them. A value
  that is still set has no effect.

Fixed:

- **A plugin no longer stays down for up to 30 seconds after its pool replica died.** In rare cases the remaining
  replica left it to the next check of the backend instead of starting it at once.
- **Workloads on the host network connect on a Compose install.** The Matter bridge and the adapters of the Matter and
  Bluetooth plugins were given an address that exists only inside the Docker network. With the Docker gateway URL blank
  they now dial the backend's published port. An install that keeps its own copy of `docker-compose.docker-workloads.yml`
  has to add `Workloads__GatewayEndpoint__BackendPublishedPort: ${BACKEND_PORT:-8080}` to the backend's environment.
- **The history of a run shows the calls of the HTTP Request block again**, which 1.6.0-rc.1 left out: one log entry for
  each call, now also for a call that timed out or was cancelled
  ([the detail of a run](docs/reference/automation-and-workflows.md)).
- **A killed backend is back sooner on Compose.** A container in two networks advertised one or the other address after a
  restart, and with the other one it waited about 50 seconds for its own former entry in the cluster. It now always
  advertises the lowest of its IPv4 addresses.
- **A backend no longer ignores a plugin pool for up to 30 seconds after connecting to it.** In rare cases a replica
  missed its own connection, and assigning a plugin type to the pool was refused because the replica was not registered.
- **A plugin moved to another pool no longer runs twice for a moment.** A replica whose view of the old pool was
  missing or old could start the plugin in the new pool while the old copy still ran.
- **A restart or an update no longer cuts off a plugin block that is about to finish.** A replica that stops waits up to
  20 seconds for its running blocks before it closes what they use, such as its connection to a plugin pool. A block that
  takes longer is cancelled and runs again on another replica only if it is idempotent; otherwise it fails.
- **The "Demo content ready" message no longer stays on screen indefinitely.** When a dialog or a drawer was open as its
  time ran out, it could stay and cover the buttons beneath it. Its time now starts again when the overlay closes.
- **Device states no longer stand still after a node drops out of the network.** When the answer to a plugin's report was
  lost, the reports of that plugin instance could wait for up to 30 minutes.
- **The first state change after a restart starts its automation**, and a state-change trigger on one channel of a device
  sees every reported change.
- **A plugin install into a folder that cannot be written is refused by name.** An install or update from a repository
  answers 409 `plugin_directory_not_writable`, naming the temporary directory it needs, where it answered a bare 500
  or a 403.
- **A replica that is gone delays a request by 2 s at most.** The Compose balancer, the frontend and the chart's Ingress
  skip a backend that does not accept a connection in that time. The Compose balancer sends a GET once more when its
  replica left while the request waited.
- **`docker compose up --wait` waits for the backend.** The Compose backend has a health check.
- **A replica that lost the database for a while keeps working.** It still sends commands and notifications to plugins, an
  expression helper no longer keeps an old value afterwards, and automations go on once the database answers.
- **A database outage no longer disconnects open clients.**
- **One failing device no longer stops a scene.** Commands, scenes and location reports finish even if the client
  disconnects, and answer 504 after 30 seconds.
- **A replica that loses its power or its network is dropped after about 10 seconds**, in the backend and in a pool. It
  stayed a member for minutes, and plugins that were reached through it did not answer.
- **The live view of a run no longer mixes in other runs of the same workflow.** Every run lit the blocks of whichever
  run was open.
- **A refused rollback of a workflow is no longer reported as done.** The version stays as it was, the copy is kept as a
  draft, and the editor says why it was not published.
- **A plugin that crashes its pool during its start is held back.** The pool counts the start attempt that ended its
  process, so the delay between attempts grows up to 15 minutes, where a pool of one replica started the plugin again
  without a delay of its own after every crash
  ([known limitations](docs/architecture/security/known-limitations.md#pool-replicas)).
- **Follow live survives a lost connection.** When the backend replica that served the log stops, the live log resumes
  by itself after reconnecting. When it cannot, the switch turns off and the page says so.
- **The card of a plugin pool, Matter bridge or media plane shows the version of the running Reeve build** when the
  build ships the same manifest as the one deployed, instead of the version it was deployed or last updated with.
- **"Previous container" no longer reports a restart that never happened.** Without a previous container the page says
  that the lines are the log of the current one, and a long current log no longer hides the previous one.

Upgrading from 1.5.x:

- **A full stop.** No older build serves beside this release: stop every replica and start the fleet on this release
  ([the full stop](docs/operations/upgrading.md#the-full-stop)). Do the same when you come from a 1.6.0 prerelease.
- The images carry the tags `1.6.0`, `1.6` and `1`, and `latest` moves to 1.6.0.
- **The Compose stack runs the published images.** `docker compose build` no longer builds a release: check the release out
  and run `docker compose pull` ([Compose](docs/operations/upgrading.md#compose)).
- **If you declare `Managed:WorkloadProviders` or `Managed:WorkloadOrchestrator`, act before this upgrade**
  ([steps](docs/operations/upgrading.md#declared-workload-settings-become-ordinary-settings)).
- **Allow for up to 4 more database connections per replica**, which load the configuration. Lists on configuration
  screens read the primary database instead of the read replica.
- **Gone with the configuration change log:** the command `--cluster-skip`, the routes `/api/admin/cluster/skips`, the
  setting `Authorization:Cache:AccessContextTtl`, the error codes `replica_fenced`, `replica_behind`, `write_refused`,
  `write_unconfirmed` and `managed_settings_not_served`, and the fields `appliedSnapshots`, `declaredSha`,
  `declarationError`, `active` and `notServedReason` of the system status and the workload state.
- **Stop every replica before this upgrade.** From this release a migration needs every replica stopped; a release
  without one may replace the replicas one at a time. A build that has to migrate waits up to 2 minutes for the others to
  stop, then exits and names them. An older build does not start on a newer database: going back is a restore.
- **Breaking: plugins no longer add trigger types.** An automation that uses one stays stored, does not fire and raises
  `automation.trigger_unarmed`. List these automations before the upgrade and choose another trigger, usually
  `DeviceEvent` or `StateChange` on a device of the plugin.
- **A webhook answers 202 once its start is decided, and 503 with `Retry-After: 5` when it could not be.** On 503 the
  caller has to call again. A caller that gives up early and calls again can start two runs.
- **Schedules start fresh with this upgrade.** An occurrence that was due while the replicas were stopped for it does not
  run.
- **The settings `Automations:TriggerRuns:*` and `Workflow:Engine:FireDedupWindowSeconds` are gone.** The metrics `reeve_trigger_runs_unordered_total` and
  `reeve_window_claim_errors_total` are gone too, and so is the reason `notification_queue_full` of
  `reeve_trigger_runs_dropped_total`.
- **Safe mode, the start-up watchdog and the build window are gone**, with:
  - the flags `--safe-mode`, `--cluster-floor`, `--roll-from-for-testing` and `--migrate-only`, and the Docker build
    argument `REEVE_ROLL_FROM`;
  - the settings `Bootstrap:MaxStartupSeconds`, `Bootstrap:AutoEngageThreshold`, `Bootstrap:WatchdogEnabled`,
    `Database:Startup:RunMigrationsOnStartup` and the whole section `Coordination`;
  - the routes `/api/admin/recovery/*` and `DELETE /api/system/replicas/{id}`, and `safeMode` and `safeModeReason` in
    `/health/details`;
  - the alerts `cluster.safe_mode`, `cluster.replica_id_conflict`, `cluster.boot_failing` and `cluster.start_refused`;
  - the refusals `host_builds_mixed`, `host_membership_unconfirmed` and `storage_mixed_fleet`.
- **A failed start exits with code 75** and gives its reason in the last `[start]` line of the log. Code 76 is gone; 78
  stays for a refused managed configuration. `/health/ready` stays 200 while PostgreSQL is down, and
  `Hosting:ShutdownTimeoutSeconds` defaults to 45.
- **A backend has 45 s to stop instead of about 200 s.** Compose then kills it at 55 s, Kubernetes at 60 s.
  A longer request, such as a very large upload, is cut off. Raise `backend.shutdown.timeoutSeconds` and
  `gracePeriodSeconds` together when your plugins need longer; the chart checks only that the pod outlives the stop.
- **The chart runs the backend as one Deployment that migrates the database itself.** An upgrade stops every backend pod
  before the new ones start; `backend.strategy: RollingUpdate` replaces them one by one, for a release without a
  migration. The chart refuses `persistence.plugins`, `databaseMigration`, `cluster.fullStopUpgrade` and
  `cluster.rollingUpdate`. An installation with one plugin volume per replica scales its StatefulSet to 0 first and
  deletes the volume claims afterwards
  ([steps](docs/operations/upgrading.md#the-chart-runs-the-backend-as-one-deployment)).
- **Reeve needs no Redis.** PostgreSQL is the only service it needs. Remove the `redis` and `cluster.ask` blocks from your
  Helm values before the upgrade, because the chart refuses them. Under Compose, start once with `--remove-orphans`
  ([what to remove and what you may delete](docs/operations/upgrading.md#reeve-needs-no-redis)).
- **The replicas have one membership, that of the backend cluster.** The settings `Cluster:*` and `ClusterMutex:*` are no
  longer read, and the route `/api/admin/cluster/status`, the metrics `reeve_cluster_*` other than `reeve_cluster_bus_*`
  and the alerts on them are gone. Remove the `cluster` block from your Helm values before the upgrade, because the chart
  refuses it, and import the shipped dashboard and alert rules again
  ([steps](docs/operations/upgrading.md#the-replicas-have-one-membership)). Reeve no longer checks `statement_timeout`,
  `transaction_timeout` and the replication settings of PostgreSQL.
- **The cache of plugins moves from Redis to PostgreSQL.** Plugins start with an empty cache once. The values are stored
  unencrypted and are part of a database backup. A key longer than about 2,500 bytes is refused.
- **The cache of plugins is empty after a database crash, a power cut or a failover.** Redis kept it on disk. A plugin
  fetches or computes its values again, and an action guarded by a marker in the cache, such as "already sent", may
  happen twice.
- **The viewer limit of a camera counts per replica.** Three replicas admit three times as many viewers.
- **Each replica remembers the last telemetry value itself.** After a restart the first reading of every series is stored
  even when it repeats the last one, so a utility meter that sums deltas can count one twice. The settings
  `TelemetryIngest:CopyDedupWindow` and `TelemetryIngest:CopyClaimCommitWindow`, the metric
  `reeve_telemetry_dedup_store_failures_total` and the alert `ClusterTelemetryDedupStoreFailing` are gone.
- **An execution timeout or a retry policy on a workflow that another workflow calls is refused.** Set the
  timeout and the retry on the call node instead. A save that sets them on a called workflow, or a publish that adds a
  call to a workflow that has them, is refused with `subworkflow-callee-run-policy`. A workflow already in this state no
  longer starts; the alert `workflow.called_run_policy` names it
  ([steps](docs/operations/upgrading.md#workflows-that-call-a-workflow-with-its-own-run-policy)).
- **Runs of the old engine do not go on.** Stop every replica, back up, then start one; there is no way back but the
  backup. A run left unfinished ends `Cancelled` with `cancelled-by-upgrade`, so let the runs of old waits finish first
  ([runs in progress](docs/operations/upgrading.md#runs-in-progress-at-the-upgrade)).
- **Reload open browser tabs** after the upgrade: an older tab cannot save a workflow.
- **Settings that are no longer read:** `Debug:SnapshotRetentionDays`, `Workflow:Engine:ResumeIntervalSeconds`,
  `ResumeMaxBatch`, `CancellationPollSeconds`, `AuditTransitions`, `DurableSleepParkWhenAtLeastSeconds`, and
  `Workflow:JournalReconcileIntervalSeconds`, `JournalReconcileGraceMinutes` and `JournalReconcileMaxBatch`. The chart
  refuses `automations.durableSleep`: remove that block from your values.
- **Plugins.** A plugin whose block uses `ISubCanvasExecutor` is refused at load with `preflight_host_type_missing`,
  which names the type.
- **A `WaitForTrigger` or `WaitTemplate` with a timeout of zero or less no longer compiles.** Such a workflow, which used
  to fail when the node ran, is refused at publish and at start with `wait-bound-required`. Write a
  timeout above zero on the node, then publish and start the workflow again
  ([wait blocks](docs/reference/automation-and-workflows.md#wait-blocks)).
- **Notifications are stored before they are sent.** A notification step in an automation succeeds once the message is
  stored, so its error branch no longer runs for a failed channel. A failed delivery is retried for 24 hours.
- **Update the Frigate events plugin right after the backend**, to a release that reports `camera.listening`. That release
  needs this backend, so it cannot be installed earlier. Until it runs, baby-monitor profiles with sound classes show that
  nobody listens, and phones ring once for it after 5 minutes. For fast sound alarms set Frigate's `max_not_heard` to 3
  to 5 seconds.
- **A baby-monitor alarm that is open during the upgrade is lost.** A camera whose plugin is disabled now shows as
  offline in the baby monitor.
- **The jobs `alert-delivery`, `alert-maintenance`, `cluster-workload-alert` and `replica-status-alert` are gone** from
  the Cluster tab, and `BabyMonitor:EvaluatorTickMilliseconds` and `BabyMonitor:ProfileRefreshSeconds` are no longer read.
- **Finish every open plugin update before this upgrade.** Look for open ones with `GET /api/workloads/updates` and
  retry or give up a halted one on the old release: this one has no Retry or Give up. The migration drops the tables
  behind them.
- **Installed plugins live only in the database and object storage.** Every replica offers what the installation
  records name, and a plugin update no longer moves from replica to replica. A plugin that shows "Install the plugin
  again" has an old record without its artifact and needs one install. The plugin volume holds nothing that is needed
  and can be deleted. The backend needs a writable temporary directory, which the chart mounts.
- **No plugin install needs a restart any more.** An install that meets another one of the same type answers 409
  `install_in_progress` at once. An update that its plugin pool does not answer changes nothing and answers 503
  `install_pool_not_answering`; one the pool refuses answers 422 with the pool's own code
  ([why an install is refused](docs/reference/plugin-installs.md#why-an-install-is-refused)).
- **Gone with the old plugin update:**
  - the settings `Plugins:CustomPluginsDirectory`, `Plugins:InstallLockWaitSeconds`,
    `Plugins:RetentionLockWaitSeconds`, `Plugins:TypeCatchUpTimeout`, `Plugins:TypeCatchUpRetryDelay`,
    `Plugins:TypeCatchUpRetryMaxDelay` and the section `Workloads:PluginRoll`; `Plugins:PluginsDirectory` is empty
    by default and only for development builds;
  - the calls to read, retry and give up a plugin roll, and `GET /api/plugins/types/{id}/replica-outcomes`;
  - the response fields `pendingAssemblySha256`, `updateAvailable`, `requiresRestart`, `restartReason`, `buildKnown` and
    `pendingSha`, and `assemblyPath` of an install;
  - the alert `plugin.roll_incomplete`, and the jobs `plugin-grant-restore`, `trusted-keys-revalidation`,
    `plugin-artifact-store` and `plugin-pool-follower`.
- **An application deploy that is cut off leaves an application without workloads.** Remove it and deploy again. The
  automatic update of the plugin pools waits until all replicas run one build.
- **Everyone signs in once more.** Sessions are stored in PostgreSQL. A sign-in, step-up, plugin sign-in, widget preview
  or dialog that is open during the upgrade is started again, and a two-factor reset link issued before it stops working.
- **A crash of the database or a failover to a standby ends open sign-ins, step-ups, plugin sign-ins and widget previews**
  and voids two-factor reset links. Sessions stay.
- **A configuration, options, action or repair dialog ends with the replica that holds it** and is started again. The error
  codes `FLOW_OWNER_BUSY` and `FLOW_OWNER_NO_ANSWER` and the limit of open dialogs per user are gone.
- **Rate limits count per replica**, so several replicas together allow more. `RateLimiting:Concurrency:QueueLimit`
  defaults to 200 instead of 0: a request above the concurrency limit waits instead of being refused.
- **Device command endpoints no longer read `Idempotency-Key`.**
- **Check the roles claim of your identity provider.** Roles are read again about every five minutes, so a mistyped claim
  takes the roles from signed-in users within minutes. The provider sees up to one refresh per active session in five minutes.
- **Settings renamed:** `Redis:SessionLifetimeDays` is `Sessions:LifetimeDays`, and `Redis:SessionSlideIntervalMinutes` is
  `Sessions:SlideIntervalMinutes`. The old names are not read.
- **Settings no longer read:** `RateLimiting:KeyPrefix`, `Widgets:MaxPreviewSessionsPerUser`,
  `AdminPermissionRevalidation:Interval`, `:RecheckGrace` and `:CheckTimeout`, and `ConfigFlow:MaxConcurrentPerUser`,
  `:ReconciliationIntervalSeconds`, `:ExpiryBackstopSeconds` and `:SweepBatchSize`.
- **A command to an adapter is sent once and stored nowhere.** It fails at once when the replica that holds the adapter's
  session stops, and the adapter may still have carried it out. A migration drops `integration.workload_commands`, and
  the settings `CommandPollIntervalMilliseconds`, `PresenceSweepSeconds`, `CompletedCommandRetentionHours`,
  `InstallEvacuationTimeoutSeconds` and `InstallFenceMaxHoldSeconds` under `Workloads:Gateway` are no longer read.
- **Adapter frames are no longer replicated between replicas.** Gone are the settings `Workloads:ObservationReplication:*`,
  the chart values `workloads.observationReplication.*`,
  the health check `observation-replication`, the metrics `reeve_workload_observation*` and the Replication badge on the
  device page. A plugin that implements `IAdapterObservationConsumer` or `IAdapterObservationCheckpointSource` still
  loads, and the host never calls those members.
- **A plugin's devices go offline after 90 s without an adapter session**, where it took 180 s. The time is not
  configurable.
- **A plugin reload no longer closes or refuses adapter sessions.** The adapters reconnect once after the instance has
  started. A revoked adapter token closes its session within about 50 s, or later while the database is away.
- **The Matter bridge is served by the replica it is connected to.** The job `matter-bridge-link` is gone. A pairing
  action answers 400 when the bridge is not connected, 503 while it is not known where it is connected and 504 without a
  confirmation. `reeve_matter_bridge_button_presses_total` reports only `delivered`, `deduplicated`, `send_failed` and
  `forwarded`.
- **With the Docker workload provider, either every backend replica reaches the same Docker socket or only one replica
  runs.** Reeve does not check this.
- **Periodic work runs once in the home, as background steps.** A daily step has no fixed hour any more. These settings
  are no longer read: `Plugins:SyncIntervalHours`, `Blueprints:SyncIntervalHours`, `Widgets:SyncIntervalHours`,
  `Repositories:IndexSyncIntervalHours`, `Blueprints:ValidationHourOfDay`, `Onboarding:Session:SweepIntervalSeconds`,
  `Plugins:OAuth:MaxTransientRefreshFailures`, `Plugins:OAuth:MinSecondsBetweenRefreshAttempts` and
  `Database:ObjectStoragePool:MaxSize`. Repositories are synced 6 hours after a success and sooner after a failure.
- **`Workloads:OrphanSweep:Interval` must be longer than zero**, or the start is refused. To switch the sweep off, set
  `Workloads:OrphanSweep:Enabled` to `false`.
- **A plugin's sign-in is renewed when the plugin asks for its token**, and once a week when nobody does.
- **`POST /api/discovery/scan` and `POST /api/secrets/references/refresh` answer when the work is done**, and name the
  reason when it failed.
- **A switch of the object storage copies only after every replica has confirmed that it refuses writes.** A replica that
  does not answer fails the switch. An interrupted copy starts again from the beginning. A switch that is open during the
  upgrade may end as failed; start it again. Wait a minute after a switch before you purge the old storage.
- **The tables `telemetry.integration_events` and `core.object_storage_migration_objects` are dropped.**

- **A pool that runs fewer replicas than configured raises an alert.** `plugin.pool_degraded` (Warning) says "Pool
  'garage' runs 1 of 3 replicas." once the pool has had fewer active silos than its replica count for 2 minutes, and
  clears at the first check in which every replica is active. A pool whose required process count is 0 raises
  neither this alert nor `plugin.pool_not_connected`
  ([plugin pools](docs/operations/plugin-pools.md#when-fewer-replicas-run-than-configured)).

- **A backend connects to a pool of another build.** A replica's pool client connects to every active silo of the pool
  whatever its build, so a rolling update no longer leaves a type unavailable on a replica whose build differs from the
  pool's. There is no version negotiation: a call between two builds may fail and is repeated by the next ensure or by
  the caller, and a type's describe that fails while the pool runs a build other than the replica's is not kept as a refusal. A pool that has had a silo of another build than the replica's for more than 10 minutes raises the pool
  alert (the client stays connected, so the instances stay healthy) with the text "Pool 'garage' runs build X beside this replica's build Y for more than 10 minutes", which clears
  when the builds agree; finish the rollout or remove the replica of the old build. The `build_mismatch` text of the
  pool alert is gone
  ([plugin pools](docs/operations/plugin-pools.md#updating-the-pools)).

- **A pool's supervisor and the backend react at once when a replica dies.** The supervisor starts the instances of a
  silo that the membership shows Dead, and a backend replica registers its host observer again and asks for an ensure
  when the pool's membership shows a silo gone, so failover no longer waits for the 30 s ensure
  ([plugin pools](docs/operations/plugin-pools.md#when-a-replica-dies)).

- **Instances move with a graceful stop of a pool replica.** The plugin instances and the host registry of a pool
  process that stops gracefully move to a surviving replica with their build and drain, and the stopping
  replica waits up to 13 s for the moves before it announces its stop. The pool process's
  exit bound is now 25 s, so a workload's termination grace period must be longer (Kubernetes' default of 30 s is).
  The pool silo runs Orleans' distributed grain directory, so a stopping silo does not end the activations of the others
  ([plugin pools](docs/operations/plugin-pools.md#stopping-a-replica)).

- **A pool has a replica count and a health port.** `PATCH api/plugins/pools/{id}` and the deploy request take
  `replicas` from 1 to 20 (1 for every existing pool), passed to the pool's workload as `workload.replicas`; changing it
  needs `workloads.approve`. A count above 1 is refused with `pool_replicas_unsupported` on Docker; Kubernetes and the
  `kubernetes` and `helm-values` artifacts of the Manual provider run it (its Compose artifact renders one replica).
  The pool list answers `replicas` and `activeReplicas`. The pool process requires `REEVE_POOL_HEALTH_PORT` and serves
  `GET /healthz` there (200 while its silo is active, 503 otherwise), which the provider uses as a readiness probe on
  Kubernetes and in the `kubernetes` and `helm-values` artifacts, with no liveness probe. The `plugin-pool` workload
  sets the variable, probes the endpoint for readiness and keeps its plugin files in a disk scratch directory instead of
  the `files` volume, so every pool is updated to the new manifest and its old `files` volume is left for you to delete.
  `REEVE_POOL_READY_FILE` is removed
  ([upgrading](docs/operations/upgrading.md#plugin-pools-have-a-replica-count-and-a-health-port)).

- **Plugin pools run on Orleans, and this release is a full stop.** It sets `ReeveRollFrom` to 1.6.0, its own core.
  Each pool is an Orleans cluster of its own: a pool process is a silo, a plugin instance is a grain, and every backend
  replica is a client of every pool's cluster, so any replica calls any instance directly and no replica hosts a pool.
  Stop every replica of the previous release and start the fleet on this one: no build older than this release serves
  beside it, and a pool of the previous build has no silo, so the clients find no gateway of it ("finds no active
  gateway of pool") until its workload runs the new image
  ([the full stop](docs/operations/upgrading.md#the-full-stop),
  [plugin pools on Orleans](docs/operations/upgrading.md#each-plugin-pool-is-a-cluster-of-its-own)).
  - **The pools' cluster store is the schema `cluster`.** The backend creates the schema in the application database
    and installs the store into it when it starts, so a default install sets nothing and
    needs no second database; the application's role needs `CREATE` on the database, which its owner
    has. `ConnectionStrings:ClusterStore` is an optional setting that names another database for the store (the schema is
    still `cluster`), with a password of its own that `ClusterStore:Password` takes from a secret source. The store needs no
    backup: the backup script leaves the schema out, and after a restore the schema `cluster` has to be dropped when a
    dump or another database brings an old one back. A later release that changes the Microsoft.Orleans package or the
    store revision drops the schema, with whatever was made to depend on it (views, foreign keys), and installs it again, and is a full stop: a
    build that meets the old store while other replicas run refuses to start. The Compose stacks and the chart need no
    setting for the default. The
    application keeps no table of its own in `cluster`; `postgresql.clusterStore.database` selects a database of its own on Helm
    ([the cluster store](docs/operations/deployment.md#the-cluster-store)).
  - **Every backend replica is a silo of the backend cluster.** The replicas form one Orleans cluster of their own
    (`backend`), which stores its membership and reminders in the schema `cluster`, so the store revision is 2 and a
    store of the earlier revision is dropped and installed again at this full stop. Each replica listens on
    `BackendCluster:SiloPort` (11111) and advertises the first IPv4 address of its host that is neither loopback nor link-local, or
    `BackendCluster:AdvertisedAddress`; the replicas must reach each other's port 11111 (the chart opens it as the
    container port `silo` and sets the pod address, `backend.silo.port`; Compose needs nothing). The silo starts after
    the host has started, never in safe mode, and a replica whose silo is down answers `/health/details` degraded
    (`backend-silo`) and serves what does not need it. The silo runs Orleans' distributed grain directory, so a replica
    that stops during a roll ends only the grains of its own silo and the replicas that stay keep theirs
    ([the backend cluster](docs/architecture/cluster.md#the-backend-cluster)). The silo's stop, up to 30 s, is part of
    the shutdown budget.
  - **A pool needs two ports.** `Reeve.PluginHost` requires `REEVE_POOL_SILO_PORT` and `REEVE_POOL_GATEWAY_PORT` and
    ends with exit code 2 without them. The `plugin-pool` workload sets them (11111 and 30000) and exposes both ports,
    so a pool Reeve deploys needs nothing more. Both ports speak mTLS with certificates the backend issues for the
    pool's token. The backend has to reach the gateway port of every pool process and the processes of one pool each
    other's two ports. A Manual pool is applied again from its revealed artifact, and a pool that runs outside the
    backend's network sets `REEVE_POOL_ADVERTISED_ADDRESS` (and, for a published port,
    `REEVE_POOL_ADVERTISED_SILO_PORT` and `REEVE_POOL_ADVERTISED_GATEWAY_PORT`)
    ([the pool's silo and its ports](docs/operations/plugin-pools.md#the-pools-ports)).
  - **A pool holds no session with a replica.** `/ws/pools/{pool id}`, its handshake, heartbeat and grace period, the
    pool host and the forwards between replicas (`plugin.pool-forward`, `plugin.pool-type-forward`,
    `plugin.pool-callback`) are gone, and so are `Plugins:Pools:HeartbeatSeconds`, the metric
    `reeve_pool_restarts_total` and the alert `PluginPoolRestarting`. A pool presents its token on every call to
    `/api/pool-cluster/`. Remove `/ws/pools` from an Ingress of your own and `Plugins:Pools:HeartbeatSeconds` from your
    settings (the backend refuses to start while it is set), and drop a dashboard or rule that reads
    `reeve_pool_restarts_total`. The pool list no longer names a replica or a host, and an instance no longer carries a
    move refusal ([plugin pools](docs/operations/plugin-pools.md)).
  - **A token rotation and a delete.** The old token is answered 401 at once, every replica refuses the certificate of a
    silo that still runs on it, and the old process ends with exit code 5 and sends nothing more to the backend. A
    delete refuses first (a pool that holds types, a busy pool), then revokes the token, marks the pool's membership
    dead, withdraws the clients on every replica, deletes the membership rows, purges the stored state, tears the
    workload down and removes the row, so a pool created again under the same id starts empty. The whole delete is
    bound by 53 s; when it does not finish it answers `409 pool_delete_timed_out`, and
    the silos of a pool that keep changing their rows answer `409 pool_cluster_busy`. Delete the pool again in both
    cases.
  - **A pooled plugin's device state feeds are served by the pool.** The queue and the handler of a feed subscription
    run in the pool, and every backend replica sends the states it ingests straight to the instance's grain, so a slow
    handler holds no place of the instance's calls from the backend. Each backend sends every state it ingests to each
    running pooled instance whose type its own grant lets read that device, and the pool drops what no handler wants, so
    a handler subscribed at any time gets the next state. An instance holds as many handlers as it subscribes, and
    `Subscribe` makes no call and cannot time out
    ([the state feed of a pooled plugin](docs/operations/running-multiple-replicas.md#the-state-feed-of-a-pooled-plugin)).
  - **A pooled plugin's connection lease is granted by the pool.** `TryAcquireAsync` of a pooled instance makes no call:
    it grants the lease while the instance runs and answers `null` only for a resource the instance already holds, and a
    holder member runs the plugin's own method when the instance holds the resource and throws
    `PluginHolderUnavailableException` (`NoHolder`) otherwise. The backend holds no `plugin-conn` mutex for a pooled
    instance ([a pooled plugin's connection
    lease](docs/architecture/plugins.md#a-pooled-plugins-connection-lease-is-answered-in-the-pool)). A type that moves
    to another pool starts its instances there only after the pool it left reports them stopped, or is lost everywhere
    ([the move of a type](docs/architecture/plugins.md#a-type-moved-to-another-pool-waits-for-the-copy-it-left)).
  - **Limits of this model.** A long backend outage freezes a pool's membership, an instance can briefly run twice
    during a membership change, and a revoked pool ends on its next call
    ([known limitations](docs/architecture/security/known-limitations.md#pool-replicas)).

- **Reeve SDK 1.12.0.** The host provides SDK 1.12.0, so a plugin whose manifest requires it installs. SDK 1.11.0 adds
  the `EvCharger` device type, members on channels and several new members of existing types; SDK 1.12.0 removes the
  WebAssembly loader from the SDK.
- **EV chargers.** An `EvCharger` device reports the charger's state, a charging switch, the charge current limit, the
  circuit capacity, the energy and duration of the session, power, lifetime energy, a mode, a fault and the state of
  charge of the vehicle. A charger declares only the members it has. A scene captures the charging switch and the mode. The Matter
  bridge does not expose it.
- **Channel members.** A channel of a switch, outlet or appliance can carry members beside its power switch, each with
  the range its channel declares: an outlet channel's `brightness`, and an appliance cabinet's or cooking zone's
  `targetTemperature`, `currentTemperature`, `temperatureLevel` and `isOn`. A cabinet that declares no `isOn` has none.
  A command is checked against the channel's own range, an automation can trigger on a member, a scene captures the
  members that can be set, and a change of a member's range is reported like any other change of the descriptor.
- **New members.** A `Camera` can have a `light` with a `lightBrightness`, a `WaterHeater` a `boost` with its
  `boostDuration` (a boost is one command: on only with the duration, the duration only with boost on; a scene
  captures neither), and a `MediaPlayer` an `isOn` power switch.
- **Reeve SDK 1.10.0.** SDK 1.10.0 added the `AirPurifier` device type.
- **The app always runs as a cluster, and `Coordination:Clustered` and `Workloads:PluginRoll:FleetSize` are removed.**
  A single replica runs the Matter live-state relay, observation replication (on unless
  `Workloads:ObservationReplication:Enabled` is `false`) and the replica-id conflict check, as every replica of a fleet
  does. A single replica now also drops a repeated identical Matter button press inside the 10 s dedup window. The
  `fleet_size_unset` refusal, the `plugin-roll-fleet` and `coordination` health checks and the Docker refusal
  at boot (exit code 75) are gone, and a plugin pool may not run more than one replica on a provider without the
  workloads library's replicas feature, such as Docker. The chart drops `coordination.clustered` and
  `workloads.pluginRoll.fleetSize`. The Compose files drop
  `COORDINATION_CLUSTERED` and `WORKLOADS_PLUGINROLL_FLEETSIZE`. A leftover `Coordination:Clustered` or
  `Workloads:PluginRoll:FleetSize` in your configuration is no longer read and does no harm; remove it when convenient
  ([running multiple replicas](docs/operations/running-multiple-replicas.md),
  [upgrading](docs/operations/upgrading.md#the-app-always-runs-as-a-cluster)).
- **A replica that stopped cleanly stops being expected 5 minutes after its lease ended.** Alert clears and the
  missing-replica count recover within minutes after a scale-down or a pod replacement, instead of waiting for
  `Coordination:MissingReplicaWindow`. A crashed replica stays expected until the window ends, and a fenced one until its
  id joins again ([alerts](docs/reference/alerts.md)).
- **Air purifiers.** An `AirPurifier` device reports its fan, air readings, air quality and the life left and change
  indication of its HEPA and activated carbon filters, and takes the write-only verbs `reset_hepa_filter` and
  `reset_carbon_filter`. The web application shows its fan controls, readings and filters with a reset for each filter,
  and the mobile companion shows its power and air quality on the tile. A scene does not capture the verbs. The Matter
  bridge exposes it as a Matter Air Purifier with filter monitoring and a sensor endpoint for its readings.
- **Workloads library 1.15.0: providers degrade instead of refusing.** Docker mounts a disk scratch directory without a
  size bound and runs a `scan-per-node` workload as one run-once container per scan; Kubernetes applies a pod without an
  `unsupportedPodPatch` the installation does not allow or that would grant more than the spec, and fills small CPU and
  memory defaults a namespace `ResourceQuota` requires. Each is reported as a degradation, not a refusal. The workload
  panel and the install wizard show a degradation that costs nothing that matters (weight `none` or `performance`) as a
  blue note that needs no action, and one that loses function or isolation as an amber warning; none blocks an install
  ([three providers, one manifest](docs/architecture/workloads.md#three-providers-one-manifest)). The Kubernetes
  provider also reads `limitranges` in the workload namespace: the Helm chart's workloads Role grants `get` and `list`
  on it, and an installation that manages the Role itself adds it
  ([enabling the workload provider](docs/operations/deployment.md#enabling-the-workload-provider),
  [upgrading](docs/operations/upgrading.md#the-workloads-library-is-1150)).
- **A camera the plane pulls from the backend keeps one path across replicas.** Each replica registered the path at
  its own pod address, so a viewer whose requests reached two replicas made them delete and re-add it in turn, closing
  the live source each time, and a Matter camera's image never settled. A replica now leaves the path on the running
  replica that registered it, known from a new `media-plane` cluster status section that advertises each replica's
  ingest address, and takes it over only when that replica drains, stops or restarts at another address
  ([replicas share one path](docs/architecture/camera-webrtc-signalling.md#replicas-share-one-path-per-camera)).

## [1.6.0-rc.3] - 2026-12-24

A release candidate of 1.6.0, for testing and for plugin authors who rebuild a plugin before 1.6.0. It is not meant for
production.

- This build carries what the [Unreleased section at its tag](https://github.com/reeve-iot/reeve/blob/v1.6.0-rc.3/CHANGELOG.md#unreleased)
  lists. Its Upgrading part has steps to take before the upgrade, and every replica has to be stopped for it, also when
  it comes from an earlier release candidate.
- New since 1.6.0-rc.2: plugins written in Rust, C and other compiled languages install and run
  ([native plugins in a pool](docs/operations/plugin-pools.md#native-plugins-in-a-pool)).
- New since 1.6.0-rc.2: schedules go on within a minute when the replica that runs them stops, and each counter
  increment is stored by itself. The increment endpoint and the block "Increment Helper" now answer with the new value,
  so a workflow that added the delta to the answer must stop doing so.
- Fixed since 1.6.0-rc.2: on Compose, a workload on the host network, such as the Matter adapter, reaches the backend.
- A plugin's `minSdkVersion` is compared with the SDK this build provides, 1.14.1. A widget's `minBackendVersion` is
  compared with the application version: a prerelease sorts below its release, so this build does not meet `1.6.0`. A
  widget to be tested on this build declares `1.6.0-rc.3` or lower.
- The images carry only the tag `1.6.0-rc.3`, and `latest` stays on 1.5.1. Use this prerelease on a test installation.

## [1.6.0-rc.2] - 2026-12-24

A release candidate of 1.6.0, for testing and for plugin authors who rebuild a plugin before 1.6.0. It is not meant for
production.

- This build carries what the [Unreleased section at its tag](https://github.com/reeve-iot/reeve/blob/v1.6.0-rc.2/CHANGELOG.md#unreleased)
  lists. Its Upgrading part has steps to take before the upgrade, and every replica has to be stopped for it, also when
  it comes from 1.6.0-rc.1.
- New since 1.6.0-rc.1: the replicas have one membership, that of the backend cluster, and the chart refuses a `cluster`
  block ([steps](docs/operations/upgrading.md#the-replicas-have-one-membership)).
- Fixed since 1.6.0-rc.1: the history of a run shows the calls of the HTTP Request block again.
- Fixed since 1.6.0-rc.1: a killed backend on Compose no longer waits about 50 seconds for its own former entry in the
  cluster.
- A plugin's `minSdkVersion` is compared with the SDK this build provides, 1.14.1. A widget's `minBackendVersion` is
  compared with the application version: a prerelease sorts below its release, so this build does not meet `1.6.0`. A
  widget to be tested on this build declares `1.6.0-rc.2` or lower.
- The images carry only the tag `1.6.0-rc.2`, and `latest` stays on 1.5.1. Use this prerelease on a test installation.

## [1.6.0-rc.1] - 2026-12-24

A release candidate of 1.6.0, for testing and for plugin authors who rebuild a plugin before 1.6.0. It is not meant for
production.

- This build carries what the [Unreleased section at its tag](https://github.com/reeve-iot/reeve/blob/v1.6.0-rc.1/CHANGELOG.md#unreleased)
  lists. Its Upgrading part has steps to take before the upgrade, and every replica has to be stopped for it.
- New since 1.6.0-alpha.7: Reeve runs on ReeveWorkflow 2.0.0, and the previous workflow engine is gone. The upgrade ends
  the runs that engine left unfinished ([upgrading](docs/operations/upgrading.md#runs-in-progress-at-the-upgrade)).
- New since 1.6.0-alpha.7: Reeve needs no Redis, and the chart refuses a `redis` block.
- Fixed since 1.6.0-alpha.7: a replica that stops lets its running blocks finish for up to 20 seconds, so a planned
  restart no longer fails a run inside a plugin's block.
- A plugin's `minSdkVersion` is compared with the SDK this build provides, 1.14.1. A widget's `minBackendVersion` is
  compared with the application version: a prerelease sorts below its release, so this build does not meet `1.6.0`. A
  widget to be tested on this build declares `1.6.0-rc.1` or lower.
- The images carry only the tag `1.6.0-rc.1`, and `latest` stays on 1.5.1. Use this prerelease on a test installation.

## [1.6.0-alpha.7] - 2026-12-23

An early prerelease of 1.6.0, for testing. It is not meant for production: what it introduces can still change before
1.6.0.

- This build carries what the [Unreleased section at its tag](https://github.com/reeve-iot/reeve/blob/v1.6.0-alpha.7/CHANGELOG.md#unreleased)
  lists. Its Upgrading part has steps to take before the upgrade, and every replica has to be stopped for it.
- New since 1.6.0-alpha.6: a new run driver executes every workflow run. A workflow run that is in progress at the
  upgrade does not go on ([upgrading](docs/operations/upgrading.md#runs-in-progress-at-the-upgrade)).
- New since 1.6.0-alpha.6: automations no longer depend on one replica that holds the triggers, and a plugin instance
  keeps running when a backend replica stops or dies.

## [1.6.0-alpha.6] - 2026-12-22

An early prerelease of 1.6.0, for testing. It is not meant for production: what it introduces can still change before
1.6.0.

- This build carries what the [Unreleased section at its tag](https://github.com/reeve-iot/reeve/blob/v1.6.0-alpha.6/CHANGELOG.md#unreleased)
  lists.
- New since 1.6.0-alpha.5: a plugin pool on Kubernetes can run several replicas. Instances move to another replica when
  one stops, start again there when one dies, and an alert names a pool that runs fewer replicas than configured. The
  pool process has a new manifest, so update every pool after the upgrade
  ([upgrading](docs/operations/upgrading.md#plugin-pools-have-a-replica-count-and-a-health-port)).
- Fixed since 1.6.0-alpha.5: a plugin install into a folder that cannot be written answered a bare 500 or a 403. It is
  now refused with the folder and the setting to change.

## [1.6.0-alpha.5] - 2026-12-21

An early prerelease of 1.6.0, for testing. It is not meant for production: what it introduces can still change before
1.6.0.

- This build carries what the [Unreleased section at its tag](https://github.com/reeve-iot/reeve/blob/v1.6.0-alpha.5/CHANGELOG.md#unreleased)
  lists.
- Fixed since 1.6.0-alpha.4: with more than one backend replica, the replicas took turns re-registering a camera's
  media-plane path at their own address, closing the live stream each time. The replicas now keep one path per camera.

## [1.6.0-alpha.4] - 2026-12-21

An early prerelease of 1.6.0, for testing. It is not meant for production: what it introduces can still change before
1.6.0.

- This build carries what the [Unreleased section at its tag](https://github.com/reeve-iot/reeve/blob/v1.6.0-alpha.4/CHANGELOG.md#unreleased)
  lists.
- Fixed since 1.6.0-alpha.3: when a pool restarted a plugin instance and took its new spec from another replica, the
  replica holding an adapter's session kept dropping every frame the adapter sent (camera answers, state reports,
  storage requests), so a Matter camera showed no image until that replica restarted. A replica now lets the frames
  through again once the pool reports the instance running.

## [1.6.0-alpha.3] - 2026-12-20

An early prerelease of 1.6.0, for testing. It is not meant for production: what it introduces can still change before
1.6.0.

- This build carries what the [Unreleased section at its tag](https://github.com/reeve-iot/reeve/blob/v1.6.0-alpha.3/CHANGELOG.md#unreleased)
  lists.

## [1.6.0-alpha.2] - 2026-12-20

An early prerelease of 1.6.0, for testing. It is not meant for production: what it introduces can still change before
1.6.0.

- This build carries what the [Unreleased section at its tag](https://github.com/reeve-iot/reeve/blob/v1.6.0-alpha.2/CHANGELOG.md#unreleased)
  lists.

## [1.6.0-alpha.1] - 2026-12-20

An early prerelease of 1.6.0, for testing. It is not meant for production: what it introduces can still change before
1.6.0.

- This build carries what the [Unreleased section at its tag](https://github.com/reeve-iot/reeve/blob/v1.6.0-alpha.1/CHANGELOG.md#unreleased)
  lists.

## [1.5.1] - 2026-12-17

Upgrading from 1.5.0:

- **A full stop.** `ReeveRollFrom` is 1.5.1, this release's own core, because the workloads library 1.11.0 changes the
  spec hash of every workload and the roll across 1.5.0 and 1.5.1 was not proven: stop every replica and start the fleet
  on this release ([the full stop](docs/operations/upgrading.md#the-full-stop)). With Helm, set
  `cluster.fullStopUpgrade: true` for this upgrade.
- Every workload (the plugin pools, the Matter bridge, the media plane and the adapters) restarts once on upgrade to gain
  the identity labels `reeve-iot.dev/workload` and `reeve-iot.dev/module`.
- A workload attached through a slot of `operatorNetwork` and an instance parked on 1.5.0 are covered in the
  [upgrading notes](docs/operations/upgrading.md#the-workloads-library-is-1110) (the slot and `operatorNetwork`, and the
  recovery of parked instances).

### Fixed

- **A workload attached through a network slot no longer parks.** With `network.mode` set to `operatorNetwork`, a
  deploy that fills only an attachment slot (the media plane's `camerasNetwork`, the Matter bridge's `lanNetwork`) is
  accepted, its network is pinned and consented under that name, and the parameter edit gate judges the same names. A
  slot filled under another network mode is still not applied and shows a degradation.
- A workload frame dropped because its pooled call was refused while the cluster changes is logged at Warning, not
  Error: the plugin instance no longer runs in the pool or the replica no longer hosts it (a plugin roll or an
  instance restart, recovered by the resync that follows), the replicas run different builds or did not take the call
  (a backend rolling upgrade, until the upgrade finishes; System status flags mixed builds), or the host replica is
  fenced (until it is readmitted). Observation delivery, checkpoint creation and restore follow the same rule, and
  every other failure still logs at Error.
- A plugin repository sync, and the signing-key revalidation, warn about a release signed before the SDK split
  (`signature_retired`) only when that release is installed, is the target of a pending update or is the newest the
  repository offers (the newest stable release, or the newest prerelease when there is no stable one). The other tags
  and version directories are logged at Debug, because there is nothing to act on.

### Changed

- **The workloads library is 1.11.0.** Every Kubernetes resource of a workload carries the labels
  `reeve-iot.dev/workload` and `reeve-iot.dev/module`, so a network policy can select a workload
  ([network policy](docs/operations/deployment.md#network-policy)). Every workload is applied again once on upgrade to
  gain them, so each restarts once.

## [1.5.0] - 2026-12-17

Upgrading from 1.4.x:

- **A full stop.** `ReeveRollFrom` is 1.5.0, this release's own core, so no 1.4 build serves beside it: stop every
  replica and start the fleet on this release ([the full stop](docs/operations/upgrading.md#the-full-stop)). Coming from
  a 1.5.0 prerelease is a full stop as well. The request of `plugin.pool-type-forward` changed: a forwarded block
  execution carries the run's owner, its execution and the script trigger chain, so that the backend that hosts a pool
  serves the script host to the run there.
- The images carry the tags `1.5.0`, `1.5` and `1`, and `latest` moves to 1.5.0.
- **Remove `Managed:WorkloadOrchestrator:AllowUnpinnedImages`.** The setting no longer exists. A declaration that
  still names it is refused with "AllowUnpinnedImages was removed in 1.5.0 and has no effect; delete the key", and the
  version already applied keeps serving until the key is deleted. The selection endpoint ignores an
  `allowUnpinnedImages` field, so dropping it from a script is optional
  ([upgrading](docs/operations/upgrading.md#the-workloads-library-is-1100)).
- **A pooled plugin's log lines are in the pool's own log.** The pool writes them to its output under the plugin's
  category (`Plugin.<plugin type id>.<subject id>`) instead of sending them to the backend, so read them in the log of
  the pool's workload, shown in the UI's workload logs (for a Manual pool, in the output of the container where you run
  it), and not in the backend's log. The lines of a trigger and of a block moved from `WorkflowTrigger.<plugin type id>`
  and `WorkflowBlock.<plugin type id>` to that category. The pool drops a line when its console queue is full. The backend's secret masking no
  longer applies to them: a plugin that logs a secret has a bug
  ([observability](docs/operations/observability.md#secret-masking)).
- **Install the C# Script plugin before you rely on scripts.** The backend no longer ships the C# Script block; a
  workflow that holds it does not start until the plugin `csharp-script` is installed from the plugin catalogue
  ([breaking changes for scripts](#breaking-changes-for-scripts),
  [upgrading](docs/operations/upgrading.md#the-c-script-block-is-a-plugin)).
- **The Matter bridge is a Reeve application.** The backend deploys it through its workload provider from
  `api/applications` ([applications](docs/architecture/applications.md), [Matter
  bridge](docs/operations/matter-bridge.md#deploying-it)), and recognizes its gateway session by the application's
  workload row. The chart no longer has `adapters.matterBridge` and refuses any `adapters` value, and Compose has no
  `matter-bridge` profile and no bridge secret overlays: stop the old bridge, deploy the application and move the old
  fabric volume's contents onto its `fabric` volume, or commission the ecosystems again, which a bridge that ran with
  a production attestation identity must do
  ([upgrading](docs/operations/upgrading.md#the-matter-bridge-is-a-reeve-application)).
  `MatterBridge:WorkloadToken` and `Features:MatterBridge` are no longer read: a seeded workload token no longer
  exists, and the clients show the bridge as deployed while its application exists. The application runs the test
  attestation chain only, and its `healthPort` parameter (8090) keeps the health endpoint off the backend's ports on
  the host network.
- **Plugin pools are Reeve applications.** Reeve deploys each pool as an application of the built-in type
  `plugin-pool` through its workload provider, from Settings > Plugins > Pools (`POST api/plugins/pools` after
  `POST api/applications/types/plugin-pool/preview`), and generates its `rpt_` token, which it keeps as a hash and a
  copy protected with Data Protection and hands to the pool's workload; the panel never shows it, so back up the key
  ring with the database. A new token restarts the pool with it, and deleting a pool tears its workload down. A pool's
  image is tagged with the backend's version at every reconcile, so the pools follow an upgrade without an update. When
  the built-in `plugin-pool` manifest changes, Reeve updates every pool together as one cohort, on its own (the cluster
  unit `plugin-pool-follower`) when the update widens no consent or privilege and after a review in the Pools tab
  otherwise (`GET` and `POST api/plugins/pools/update`); until then a new pool's deploy is refused
  ([plugin pools](docs/operations/plugin-pools.md#updating-the-pools)). An update to a version whose last update did not
  complete is not started on its own again. A pool has only the parameters of the manifest: the chart's per-pool
  host network, node placement, tolerations, extra environment and resources are gone, and a native plugin that needs
  the node's network or hardware runs that part as a workload. The Compose overlay
  `docker-compose.plugin-pool.yml`, the chart's `pools` value and `Managed:Pools` are gone: the chart refuses `pools`,
  and the backend refuses to start while `Managed:Pools` is set. A pool created before this release has no workload and
  cannot connect, and its new token answers `pool_not_deployed`: deploy a pool, move the types to it and delete the old
  one ([upgrading](docs/operations/upgrading.md#plugin-pools-are-reeve-applications)). The pool image is
  `ghcr.io/reeve-iot/reeve-plugin-pool` at the Reeve version.
- **The media plane is a Reeve application.** Reeve deploys the camera media plane as the single application
  `media-plane` through its workload provider, from Integrations > Media Plane > Overview, and finds it on its own: every
  replica reads the deployed workload every 10 seconds and addresses it by the workload's name
  ([media plane](docs/operations/media-plane.md)). It generates the plane's password and ingest secret, keeps them
  protected with Data Protection and hands the password to the container as a provisioned credential, so back up the
  key ring with the database. The chart no longer has `cameras.mediaPlane`, its MediaMTX and remux templates or the
  plane's Secrets, and refuses a values file that still sets `cameras.mediaPlane` or a `backend.extraEnv` entry naming a
  refused setting; viewer STUN servers are `cameras.viewerStunUrls`. Compose has no `media-plane` or `media-remux`
  service, no profile, no `docker-compose.media-plane-secrets.yml` or `docker-compose.multi.profile-secrets.yml`, no
  `deploy/mediamtx/` and no `CAMERAS_MEDIA_PLANE_*` variables; viewer STUN servers are `CAMERAS_VIEWER_STUN_URL_0` and
  `_1`. The backend refuses to start while `Cameras:MediaPlane:Enabled`, `ControlAddress`, `SignallingAddress`,
  `RemuxAddress`, `RtspAddress`, `Username`, `Password`, `IngestSecret` (each also as `_FILE` or `_REF`), `PlaneReadTimeout`,
  `IngestBudget`, `WhepWait` or `EncoderHardware` is set, naming each. Until the application is deployed, cameras play
  through their plugins. Deploy it, carry the old values over as its parameters, publish port 8189 with
  `network.externalService` and point `lanHost`, `publicHost`, the router's forward and the firewall at the new
  address; the old plane's Secret and Services can then be deleted
  ([upgrading](docs/operations/upgrading.md#the-media-plane-is-a-reeve-application)).
- The workloads library is 1.9.0. A workload
  can publish the ports it marks external, as host ports on Docker or through a second NodePort or LoadBalancer
  Service on Kubernetes, and can ask Kubernetes for a device plugin's resource without running privileged; the media
  plane uses both. Kubernetes now deletes a Service of a workload that its current render no longer names. No
  workload is applied again after the upgrade. Every application refuses a `workload.replicas` other than `1`.
- The workloads library is 1.8.0 ([upgrading](docs/operations/upgrading.md#the-workloads-library-is-180)). A
  workload that asks for a feature its provider lacks deploys with a reported fallback instead of being refused: the
  workload panel lists each degradation, the preflight carries a non-blocking `feature-degraded:<feature>` check per
  degradation, and the orchestrator settings list each provider's feature support. Kubernetes renders `http` health
  as kubelet probes and reports a workload ready only once the applied revision has rolled out, so workloads under
  `http` health and per-node, config-map, pod-patch and `http` workloads on Docker are applied once after the
  upgrade. `http` health needs a path that starts with `/`. The library's `workload.replicas` parameter is not
  offered: the forms do not show it, and every workload runs one replica.
- The workloads library is 1.7.0. Every workload is applied once more after the upgrade: Docker containers are
  recreated, Kubernetes pods roll, and Manual workloads show an update to redeploy.
  - The user a workload container runs as is the operator's choice. A container with no `security.runAsUser` runs as
    the user its image names, which may be root. Docker no longer falls back to `65532:65532` or refuses an image with
    a named `USER`, and Kubernetes sets `runAsNonRoot` only together with a non-zero `security.runAsUser`. Set
    `security.runAsUser` (and `security.runAsGroup`, `security.fsGroup`) on a plugin's workload to keep it off root.
  - `security.readOnlyRootFilesystem` makes a workload's root filesystem read-only, and a manifest may declare
    bounded in-memory `scratch` directories for the places it writes.

### Breaking changes for plugins

- **Breaking:** a `Device` or `Room` input of a native plugin's workflow block, a device subtype's included, arrives in
  the pool as the SDK's `DeviceRef` or `RoomRef`, and a `Scene` input as a `Guid`, where the block got the id string
  before. A block that cast a `Device` or `Room` input to `string` or called `ToString()` on it reads `.Id` instead, and
  one that parsed a `Scene` input reads the `Guid` as it is. An id that is not in
  the canonical `D` form is refused.

### Breaking changes for scripts

- **Breaking:** the backend no longer ships the C# Script block. The block `CSharpScript` is provided by the native
  plugin C# Script (`csharp-script`), installed from the plugin catalogue. Until it is installed, a start of a workflow
  that holds the block, or calls one that does, is refused with the code `script-plugin-missing`, and the
  condition alert `workflow.script_plugin_missing` counts the workflows whose current version holds the block itself
  ([upgrading](docs/operations/upgrading.md#the-c-script-block-is-a-plugin)). A host block can no longer take the id,
  the id needs `workflows.scripting` whether or not the plugin is installed, and the demo content holds no script.
  While the block is not registered, a workflow import, a bundle import or a blueprint install that holds it is
  refused with `400` and the message "missing block types: CSharpScript", and a run parked ahead of the block that wakes
  then is abandoned.
- **Breaking:** a `Device` or `Room` input arrives as a `DeviceRef` or `RoomRef`, read through its typed `.Id`, and a
  `Scene` input as a `Guid`.
- **Breaking:** an output port declared without a type comes back as a JSON value.
- **Breaking:** the inputs and outputs of `Host.TriggerWorkflowAsync` cross as JSON values: a whole number as a `long`,
  any other number as a `double`, text, a date or an id as a `string`, a list or an object as a `JsonElement`.
- **Breaking:** a facade error, such as a device that does not exist, arrives as `HostCallFailedException`.
- **Breaking:** HTTP goes through the plugin's outbound egress: `CreateHttpClient` needs the plugin's `http.outbound`
  grant, `GuardEgress` has no effect, and the operator's egress configuration decides what a script reaches.
- **Breaking:** the `Reeve.Api.Contracts` types are not available to a script.
- **Breaking:** in a forwarded block execution, a workflow the script triggers is bounded by the forward's budget of
  five minutes.

### Added

- A native plugin's workflow block may declare dynamic ports: the node lists them with their types, and every input
  reaches the pool with its port type, a dynamic port's included. A node whose input and output share a name fails
  with `plugin-block-port-name-shared`.
- **C# scripts in a plugin pool.** A native plugin of type `csharp-script` may register the block `CSharpScript` when
  its block is privileged and C# scripting is on. Its scripts get the script host when the plugin holds
  `workflows.script-host`: every call acts as the workflow owner in the run's execution, `Time` reads the backend's
  clock, `TriggerWorkflowAsync` waits without a deadline of its own (an execution forwarded to the backend that hosts
  the pool ends with the forward's five-minute budget), and a block of the type in a workflow a script started fails
  with `plugin-block-nested-places-taken` when all 16 places of the type, or all 32 block places the types share, are
  taken. An execution forwarded to the
  backend that hosts the pool carries its run, so the script host serves it there as the same owner, and a workflow it
  triggers starts there ([plugins](docs/architecture/plugins.md#a-script-block-of-a-pooled-type-reaches-the-host-as-the-runs-owner)).
- **Applications.** Workload groups Reeve ships and deploys itself, apart from plugins, with their own consent, start
  and stop, removal that keeps the data by default, and boot-time enforcement. A type may be single per installation,
  and a plugin with an application type's id gets no instance ([applications](docs/architecture/applications.md)).
- **Deploying the Matter bridge from its tab.** While the bridge is not deployed, the Matter Bridge Overview tab offers
  its settings, a review of what it needs and the deploy. Once it is deployed, the same card stops, starts, removes and
  reconfigures it ([Matter bridge](docs/operations/matter-bridge.md#deploying-it)).
- **The media plane image.** `ghcr.io/reeve-iot/reeve-media-plane`, built from `services/media-plane/`, runs MediaMTX
  and the go2rtc remux in one container under `tini`, as a non-root user with a read-only root filesystem, and ends
  when either process ends. Its parameters set the announced hosts, STUN, the timeouts, the log level and VA-API
  encoding; Reeve refuses an invalid value on the preview, the deploy and a parameter edit, naming the parameter
  ([media plane reference](docs/reference/media-plane.md#parameters)).
- **Deploying the media plane from its tab.** While the plane is not deployed, Integrations > Media Plane > Overview
  offers its settings, a review of what it needs and the deploy; once it is deployed, the same card stops, starts,
  updates and removes it, and removing it with its data forgets its credentials. The Cameras and Transcoding tabs say
  when it is not deployed ([media plane](docs/operations/media-plane.md#deploying-it)).
- **Publishing the media port, and a GPU, per provider.** The plane's port 8189 is published with
  `network.externalService`: on every host interface with `host` on Docker, through a second `-external`
  `LoadBalancer` or `NodePort` Service on Kubernetes, falling back with a report on a provider that lacks the choice.
  A GPU reaches the plane as a device with its render group on Docker, and on Kubernetes as one resource of a device
  plugin (`gpuResource`) without privileged mode, or as a device with privileged mode
  ([publishing the media port](docs/operations/media-plane.md#publishing-the-media-port),
  [hardware transcoding](docs/operations/media-plane.md#hardware-transcoding)).
- **Updating an application.** An application keeps the manifest it was deployed with until the operator updates it.
  When a Reeve upgrade ships another version of its type, the Matter Bridge Overview card offers a review of the new
  version's settings and requirements and starts the update, which the workload update walk applies and rolls back
  when the bridge does not become healthy ([applications](docs/architecture/applications.md#updating), [Matter
  bridge](docs/operations/matter-bridge.md#updating-the-bridge)).
- **Reeve SDK 1.9.0.** The host provides SDK 1.9.0, so a plugin whose manifest requires it installs. SDK 1.7.0 adds the
  `Appliance` device type and the sensor energy price; SDK 1.8.0 adds the `workflows.script-host` permission code,
  which the host parses; SDK 1.9.0 seals a secret a plugin sends to its adapter with X-Wing, the hybrid post-quantum
  KEM that combines ML-KEM-768 with X25519, when the adapter is built against SDK 1.9.0 or later, and still with X25519
  to an adapter built against SDK 1.8 or earlier. A plugin seals with the SDK the host provides, and a host older than
  SDK 1.9.0 refuses the key of a newer adapter, so its secrets do not reach it; a plugin's host floor follows only its
  `Reeve.PluginAbstractions` version, so build a plugin and its adapter against the same SDK.
- **Appliances.** An `Appliance` device (a washer, dryer, dishwasher, oven, cooktop, microwave or refrigerator) reports
  its programme state, programme, phase, time left and error, and takes the write-only verbs `start`, `pause`,
  `resume` and `stop`. The web application shows it with the verbs its state accepts, its programme and power, and
  the mobile companion shows its state and time left on the tile. A scene does not capture the verbs. The Matter
  bridge exposes washers, dryers and dishwashers as their Matter device types with Operational State and programme
  modes.
- **Energy price.** A `Sensor` can report `sensor.energyPrice` per kilowatt-hour with its currency in
  `sensor.energyPriceCurrency`; tiles and controls show it as "0.273 /kWh".

### Changed

- A `SubWorkflow` node whose child timed out or was cancelled elsewhere fails in the parent: the node's error policy
  applies, and the parent fails like any run whose node failed unless the parent itself was cancelled (ReeveWorkflow
  1.5.0).
- The editor's cheat sheet lists the script environment's globals, imports and assemblies, which the SDK defines
  (`Reeve.PluginAbstractions.CSharpScriptEnvironment`). A `Device` or `Room` port value is the SDK's `DeviceRef` or
  `RoomRef`, which a script can name; its JSON form is still the id string, and an id that is not in the canonical `D`
  form is refused.
- On a clustered host, a call for a pool another replica hosts (a device command, a block, an alert, an assignment, a
  flow start) finds the host by the pool's host key in PostgreSQL instead of the status reports, so it reaches a pool
  that moved within the 2 to 4 s its key takes to follow, not one or two status intervals later, and a pool without a
  host answers `not_pool_host` after a 2 s wait instead of waiting for the reports to go stale. While PostgreSQL cannot be read
  such a call ends without running ([requests between replicas](docs/architecture/cluster.md#requests-between-replicas)).
- On a clustered host, the run of a trigger fire and a debug run start at the replica that hosts the pools of their
  pooled blocks, blocks of called workflows included, when another replica hosts all of them, so those blocks run
  without a forward per execution. A host that declines or does not take the start leaves the run where it was asked;
  each block call still goes to its pool's host by itself, so a type that moves while a run goes still completes
  (the run start).
- The media plane's read timeout and hardware encoder are parameters of the deployed plane, which every replica reads,
  instead of backend settings; `Cameras:MediaPlane` keeps only `ViewerStunUrls`, `IngestAddress`, `PathReadyWait`,
  `IngestCandidateGrace` and `IngestCapacity` ([backend settings](docs/reference/media-plane.md#backend-settings)).
  The chart sets `IngestAddress` to each backend pod's own address and the Compose files to the backend service, so a
  camera the plane cannot dial is served without a separate ingest switch.
- A script's `Host` call for a device, scene, workflow or helper that does not exist or that the owner may not use, for
  an offline device or for a command or value the host refuses raises `InvalidOperationException` or
  `ArgumentException` in the script and writes no log entry on the backend. It raised `HostCallFailedException`
  ([C# scripting](docs/reference/automation-and-workflows.md#c-scripting)).

### Removed

- **Breaking:** the allow-unpinned-images switch. The workloads library is 1.10.0
  ([upgrading](docs/operations/upgrading.md#the-workloads-library-is-1100)) and never refuses a product image for
  having no digest, so Reeve's own images (`plugin-pool`, `media-plane`, `matter-bridge`) always render at the running
  version's tag, and `Workloads:ProductImages:Components:<component>:Digest` still pins one
  ([workloads configuration](docs/operations/workloads-configuration.md#settings)). The `allowUnpinnedImages` field
  of `PUT /api/integrations/workload-orchestrator/selection` and its response, the setting's checkbox in the
  workload settings and its schema entry are gone. A stored `allowUnpinnedImages` value is ignored and not written again. A
  `Managed:WorkloadOrchestrator:AllowUnpinnedImages` key left in the configuration is refused as described under
  Upgrading, and an applied version that holds the key still loads and serves.
- **Breaking:** the WebAssembly plugin lane. A plugin is a native .NET plugin that runs in a plugin pool; a manifest
  without a `dllAssetName` is refused at install. The backend no longer bundles the Extism runtime, no longer reads
  `Plugins:RequireSignatureWasm` and no longer exports the `Reeve.Wasm` meter, the chart no longer sets
  `XDG_CACHE_HOME` on the backend, and the compilation sweep's report no longer has `wasmRegistered`.

### Fixed

- A workload frame dropped while its plugin pool restarts is logged at Warning, not Error: a dispatch or an observation
  call that failed because no replica hosts the pool or the pool is not connected is recovered by the resync after the
  pool returns, and every other failure still logs at Error.
- `POST /api/workflows/{id}/execute` answered 500, and the host logged an error, for a run cancelled while a block ran
  and for a run its own timeout stopped. A cancelled run now stops within one heartbeat and answers 499 while the
  request is open, a timed-out run answers 200 with an empty body like a failed run, and a trigger run that ended either
  way is logged at Information (ReeveWorkflow 1.5.0, `@reeve-iot/workflow-*` 1.5.0).
- A workload parameter form shows a manifest's integer and boolean defaults. It showed only text defaults, so an
  integer parameter started empty.
- A workflow expression's `${now}` and its fields read the backend's clock, in a run and in the expression preview,
  through ReeveWorkflow 1.4.0 (`@reeve-iot/workflow-*` 1.4.0 in the web app). They read the system clock, so the
  end-to-end test clock did not reach them.
- After the host of a plugin pool moved on a clustered backend, a workload session held by the former host had its
  device frames dropped and its devices stayed Offline. The former host now resolves the frames of the instance again
  when its own start ends not hosting the pool, and asks its sessions to reconnect when the new host starts the instance.
- A script that catches the failure of a `Host` call no longer leaves an error entry on the backend for it: the
  facades logged every caller's error as `host_failed` at Error. A device adapter that does not answer in time is
  logged at Warning, and an unexpected failure still at Error.
- The script documentation says how an output port is read: as its declared type, failing the node with
  `block-output-type-mismatch` when the value does not read as that type, and says that a script which ignores its
  `CancellationToken` keeps running in the pool after a timeout or a cancel until the pool restarts.
- **Publishing an application's ports.** The workloads library is 1.9.1. A workload's reserved parameters (`network.externalService`, `network.loadBalancerIP`, `network.externalTrafficPolicy`, `network.serviceAnnotations`, `nodeSelector`, the resource overrides and host ports) were dropped before they were stored, so a media plane deployed with `network.externalService` got no external Service. They are stored and applied now.
- `--cluster-skip list` no longer reads the skips of a draining member: it lists them from the freshest running member only.

## [1.5.0-rc.3] - 2026-12-17

The third prerelease of 1.5.0, for testing. It is not meant for production.

- This build carries what the [Unreleased section at its tag](https://github.com/reeve-iot/reeve/blob/v1.5.0-rc.3/CHANGELOG.md#unreleased)
  lists.
- A pooled plugin's log lines are written in the pool's own log, not the backend's, and the backend's secret masking no
  longer applies to them.
- The "Allow unpinned images" switch is gone: Reeve's application images follow the backend's version tag. A
  `Managed:WorkloadOrchestrator:AllowUnpinnedImages` key left in the configuration is refused; delete it.
- Against 1.5.0-rc.2 it removes the allow-unpinned-images switch (workloads library 1.10.0), writes a pooled plugin's
  log in the pool, logs a workload frame dropped while its plugin pool has no host at Warning instead of Error, and
  lists cluster skips only from running members.
- Everything the 1.5.0-rc.1 section below says holds for this build. Moving from 1.5.0-rc.2 to it is a full stop:
  `ReeveRollFrom` is 1.5.0 and a prerelease is built with an empty window, so a 1.5.0-rc.2 replica never runs beside
  this build. Stop every replica, then start them on this build.
- The images carry only the tag `1.5.0-rc.3`, and `latest` stays on 1.4.2.

## [1.5.0-rc.2] - 2026-12-17

The second prerelease of 1.5.0, for testing. It is not meant for production.

- This build carries what the [Unreleased section at its tag](https://github.com/reeve-iot/reeve/blob/v1.5.0-rc.2/CHANGELOG.md#unreleased)
  lists.
- Against 1.5.0-rc.1 it stores and applies a workload's port publishing parameters (workloads library 1.9.1), turns
  `AllowUnpinnedImages` on when nothing is configured, raises a script's `Host` caller errors without an error log,
  keeps a workload session's devices online after a plugin pool's host moves on a clustered backend, and answers a
  cancelled or timed-out workflow execute with 499 or 200 instead of 500 (ReeveWorkflow 1.5.0).
- Everything the 1.5.0-rc.1 section below says holds for this build. Moving from 1.5.0-rc.1 to it is a full stop:
  `ReeveRollFrom` is 1.5.0 and a prerelease is built with an empty window, so a 1.5.0-rc.1 replica never runs beside
  this build. Stop every replica, then start them on this build.
- The images carry only the tag `1.5.0-rc.2`, and `latest` stays on 1.4.2.

## [1.5.0-rc.1] - 2026-12-16

A prerelease for testing and for plugin authors who rebuild a plugin before 1.5.0. It is not meant for production: what
it introduces can still change before 1.5.0.

- This build carries what the [Unreleased section at its tag](https://github.com/reeve-iot/reeve/blob/v1.5.0-rc.1/CHANGELOG.md#unreleased)
  lists.
- **Breaking:** this release is a full stop. `ReeveRollFrom` is 1.5.0, so no older build runs beside it: stop the fleet
  and start it on this build.
- **Breaking:** the WebAssembly plugin lane is gone, and the C# Script block is the plugin `csharp-script`. Plugin pools,
  the Matter bridge and the media plane are Reeve applications deployed through the workload provider, and the chart
  refuses its old `pools`, `adapters` and `cameras.mediaPlane` values.
- A plugin's `minSdkVersion` is compared with the SDK this build provides, 1.9.0, not with the application version, so
  the prerelease label does not change it. A widget's `minBackendVersion` is compared with the application version: a
  prerelease sorts below its release, so this build does not meet a `minBackendVersion` of `1.5.0`. A widget to be
  tested on this build declares `1.5.0-rc.1` or lower.
- The images carry only the tag `1.5.0-rc.1`, and `latest` stays on 1.4.2. Use this prerelease on a test installation.

## [1.4.2] - 2026-12-15

Upgrading from 1.4.1:

- 1.4.2 runs beside 1.4.1: `ReeveRollFrom` is 1.4.1, so a rolling upgrade from 1.4.1 works. It carries no database
  migration.
- The images carry the tags `1.4.2`, `1.4` and `1`, and `latest` moves to 1.4.2.

### Fixed

- The mobile app's Devices tab has "+ Add device", which opens pairing. No screen of the app led to pairing, so a
  Matter device could be paired from the phone only through the launcher shortcut.

## [1.4.1] - 2026-12-15

Upgrading from 1.4.0:

- 1.4.1 runs beside 1.4.0: `ReeveRollFrom` is 1.4.0, so a rolling upgrade from 1.4.0 works. It carries no database
  migration.
- The images carry the tags `1.4.1`, `1.4` and `1`, and `latest` moves to 1.4.1.

### Fixed

- Creating, editing, enabling, disabling and deleting an automation, and adding, changing or removing its triggers,
  are audited as `automation.created`, `automation.updated`, `automation.enabled_changed`, `automation.deleted` and
  `automation.trigger.added`, `automation.trigger.updated`, `automation.trigger.removed`. They were not. A trigger
  entry names the trigger type and never its configuration, so a webhook secret does not reach the audit trail.
- Syncing a resource index by hand carries on when the operator leaves the page. It ran on the request, so leaving
  cancelled the child repository syncs and the marketplace kept showing stale versions. It now runs until it finishes,
  the ten-minute limit passes or the backend stops, as a plugin repository sync does. An audit entry for an action
  that was carried out is written even when the request that caused it was aborted, within a ten-second limit.
- Moving a plugin type to a pool that no replica reports is refused with `not_pool_host` and a text that says so and
  to check that the pool's host is running with its token and try again. When the replicas' reports cannot be read it
  says that whether the pool is connected cannot be told now and to try again shortly. The text talked of replicas twice
  and named no next step.
- A device command a plugin in a pool refuses reads "The command was not carried out: " and the plugin's message, where it
  began the message with the plugin's exception class name. The class name stays in the backend log. The status stays 502
  with `device.command.failed`, as a plugin's refusal is not told apart from other failures.
- Updating a plugin keeps an optional permission the operator declined declined. The update listed every requested
  permission that was not granted as new and ticked it, so clicking through granted it. Only what the new version asks
  for and the installed one did not is listed as new, an optional ask starts unticked, and a declined optional
  permission is named as staying off. Newly requested device types and hosts start unticked as well. A grant of all
  hosts or all device types covers every named host or type the new version requests: it is no new ask and the update
  keeps those entries granted. An update whose current grant could not be read is blocked with a retry, where it would
  have replaced the grant by the required permissions alone.
- The device pickers of the scene editor, the chart widget's series editor, the utility meter dialog and the audit log
  actor filter tell entries with the same name apart, and a filter lists only the matching ones. The scene editor's
  picker also shows each device's type and room. Same-named entries showed as repeated or wrong options, and picking
  one could select another device.
- Deleting or exporting a workflow that the server refuses shows the server's reason, such as a workflow a blueprint
  installed. The dialog closed without a word.
- A required field of a plugin form or a workload parameter shows one asterisk, not two.

## [1.4.0] - 2026-12-15

Upgrading from 1.3.0:

- The upgrade is a full stop: stop the fleet and start it on this release. `ReeveRollFrom` is 1.4.0, so no 1.3.0
  replica serves beside it. Coming from a 1.4.0 prerelease is a full stop as well.
- The images carry the tags `1.4.0`, `1.4` and `1`, and `latest` moves to 1.4.0.
- The heartbeat of a pool session moved from `Plugins:Pools:Default:HeartbeatSeconds` to
  `Plugins:Pools:HeartbeatSeconds` and now holds for every pool. The grace after a lost session (30 seconds with the
  default heartbeat) follows the setting. The old key is ignored, so a value set under it has no effect; see [plugin
  pools](docs/operations/configuration.md#plugin-pools).
- The host refuses to start when `ClusterMutex:TimeToLive` minus `Cluster:SafetyMargin` is not below
  the pool grace; with the default
  heartbeat and safety margin that is a time to live of 33 seconds or more. Raise `Plugins:Pools:HeartbeatSeconds` or
  lower `ClusterMutex:TimeToLive`. The refusal holds for every host.
- **The backend launches no pool process and speaks no pipes.** A pool is a process that dials the backend with a token,
  in every deployment: the chart's Deployment, the Compose service `plugin-pool`, and the developer's second command
  (`dotnet run --project backend/src/Reeve.PluginHost --launch-profile pool`, [getting
  started](docs/development/getting-started.md#running-the-backend-from-source)).
  - `Plugins:Pools:Default:Launch`, `HostPath`, `StartTimeout`, `RestartDelay`, `RestartDelayMax`, `StableAfter` and
    `ShutdownTimeout` are removed. A leftover one is ignored like any unknown key, `Launch=Child` included: the backend
    starts and launches nothing.
  - `Reeve.PluginHost` refuses every argument with exit code 2 and takes the connect settings only. The pipe entry and
    `PoolHostArguments` are gone: a tool that started the host with `--pool`, `--replica`, `--in` and `--out` has to
    start it with `REEVE_POOL_ID`, `REEVE_POOL_URL`, `REEVE_POOL_FILES_DIR` and a token instead. Exit code 3 does not
    occur.
  - The loopback egress listener is gone: the egress proxy has one listener, and a pool receives its address from
    `Plugins:Pools:EgressProxy`. `Port` may be 0 only when `ListenAddress` is a loopback address; any other address
    needs a port from 1 to 65535. Every pool loads its plugins from the files it fetches by digest, never from a path
    on the backend.
  - `reeve_pool_restarts_total` and the alert `PluginPoolRestarting` count only the lost sessions of pools that
    connect; there is no relaunch to count. The Error entries `Pool default replica … ended` and `Pool default could not
    be run.` and the Information entries `Pool default: <line>` are no longer written.
  - A dial of the pool id `default` is answered like a dial of any other id: 401 without a pool row that holds the
    token, never 404.
- **Webhook invocation history starts empty.** Each stored call of a webhook now carries the user whose trigger held the
  id when it arrived, and the history, the replay and the counters on the Webhooks page cover only that user's calls.
  The migration deletes every stored call that carries no owner, so after the upgrade every webhook shows no history and
  a count of 0. During a rolling upgrade a replica that is not yet upgraded still stores calls without an owner. They are
  never shown, and they stay until the id is claimed again or you delete them once the rollout is complete:
  `DELETE FROM automations.webhook_invocations WHERE "OwnerUserId" IS NULL;`.
- **A webhook id with leading or trailing whitespace is refused when a trigger is saved**, with the message "A webhook
  identifier cannot start or end with whitespace." and the form flags it. Triggers already stored with such an id keep
  firing under the id as stored, but saving such a trigger again is refused until the id is changed
  (the URL of the webhook changes with it).
- **Repository credential hosts are validated.** A new repository credential's host must be a host, a host and port,
  or an http(s) URL with no path, and it can be attached only to a repository or index on that host and port (the
  GitHub hosts count as one, and may also be attached to a repository on `ghcr.io`). Existing credentials keep working, and an existing attachment keeps working unless it falls under the plain-http rule in the next item. A stored host that does not
  parse blocks only a new attach, with `credential_host_unreadable`: store the token again as a new credential with a
  valid host and attach that one. Editing an index re-checks the attachment only when its credential or URL changes.
- **Blueprint sync stays on `Repositories:AllowedHosts`.** Every blueprint sync request and redirect hop must go to a
  host on that list, and a github.com or GitLab repository URL must be on it even with a raw-URL template. A
  repository whose raw-URL template host, or the host its downloads redirect to, is not on the list fails its next
  sync with an error naming that host and an entry in the egress block log; add the host to
  `Repositories:AllowedHosts`.
- **A repository token is sent to the GitHub hosts only for a repository on a GitHub host.** A blueprint or widget
  repository on another host (for example `https://git.home/acme/bp`) that uses a raw-URL template pointing at
  `raw.githubusercontent.com` used to send its token there. Its token now reaches only the repository's own host and
  port, so such a template is fetched without it and fails with a message that the token was withheld. If the files are
  private, serve them from the repository's own host. A credential can no longer be attached to a plain-http repository, and a repository
  already on plain http no longer receives its token. An index child on plain http silently loses the index credential
  when the index's enabled state changes (a sync reports it as a warning); serve the repository over https.
- **Private GitLab plugin repositories on a host without "gitlab" in its name work for the manifest and the asset
  download too.** The token goes only to the repository's own host, port and project, and no longer to the GitHub hosts
  when a release link points there.

- An install of the chart with its own `ingress.hosts[].paths` should add `/ws/pools` (path type `Prefix`) to them, so
  that the Ingress sends a plugin pool's connection straight to the backend. The chart's default paths and
  `values.example.yaml` list it, a copy of the paths in your values does not; without it the connection reaches the
  backend through the frontend's nginx, one hop more. [The chart settings](docs/operations/helm-values.md#plugin-pools)
  describe the pools the chart runs.
- **The chart runs the pools you list in `pools`, and plugins run only in a pool.** Each entry of `pools` is the id of
  a pool created in the panel and its token, and renders a Deployment `<fullname>-pool-<id>` of one replica with the
  `Recreate` strategy that connects to the backend Service as every pool does; the backend launches no pool, on
  one replica or on several. `pools` is empty by default and the chart then runs no pool. An install or update of a
  plugin is refused only while no pool exists in the panel, and a pool's plugins run only while a process runs that
  pool; the chart has no setting for the default pool, which the panel chooses.
  [The chart's plugin pools](docs/operations/helm-values.md#plugin-pools) have the rules; what changes for an install
  that runs plugins today:
  - Create the pool in Settings > Plugins > Pools, put its id and token in `pools` and run `helm upgrade`, then make it
    the default in the panel. The upgrade restarts the backend pods and creates one Deployment, and one Secret
    `<fullname>-pool-<id>-token` for an entry with a `token`, per entry. A pool requests 100m CPU and 256Mi of memory
    and has no memory limit unless its entry sets `resources`, and has a `/tmp` of its own capped at 1Gi.
  - A token from an `existingSecret` is read once at start: after a rotation, restart that pool's Deployment.
  - A network policy of your own has to admit the pods with the component `plugin-pool` to the backend pods on 8080 and
    on `backend.poolEgressProxy.port` (default 1080), because every native plugin runs in a pool pod; without that rule
    every native plugin reads as not connected.
  - The render is refused while `backend.extraEnv` holds a `Plugins__Pools__Default__*` or
    `Plugins__Pools__EgressProxy__*` name, which the chart owns or the backend refuses: set the proxy port with
    `backend.poolEgressProxy`.
  - A pool gets none of the backend's environment. What a child process received from it (`DOTNET_*`, `TZ`, `LANG`,
    `LC_ALL`, `SSL_CERT_FILE`, `SSL_CERT_DIR`, `HOME`, `TMPDIR`) reaches a pool only through the `extraEnv` of its entry.
  - Every backend pod listens for the pools' proxy on every address and advertises its own pod address, so the proxy is
    reachable at the pod's address also with no pool; the backend Service does not carry a proxy port. The proxy
    listens on `0.0.0.0` only, so a cluster whose pod addresses are IPv6 (IPv6-only, or dual-stack with IPv6 as the primary family) cannot reach it.
  - A clustered backend runs the same pools, and every entry takes `hostNetwork`, `nodeSelector`, `tolerations` and
    `affinity`; Pod Security `baseline` and `restricted` refuse `hostNetwork`, so the namespace of a pool with it must
    admit it.
  - A pool that is away is reported as ([plugin pools](docs/operations/plugin-pools.md#what-not-connected-means)): a
    start of a plugin type of a pool fails at once while the pool is away, a workflow block fails at once with the
    retryable `plugin-pool-lost`, the triggers of its types stay unarmed until it is back, the Pools tab says
    "Connected" and "Not connected", and after a backend start the alert and the health cause wait 50 seconds for it.
    The backend writes no `Pool default replica … ended` or `Pool default: <line>` for it: the pool's output is in the
    log of its own pod, and `PluginPoolRestarting` counts lost sessions.
- **Every plugin pool is created in the panel, and a native plugin runs only in the pool it is placed in.** The default
  Compose stack runs no pool: `docker-compose.yml` has no `default-pool` service and no `default-pool-token` secret, and
  the pool is the service `plugin-pool` of `docker-compose.plugin-pool.yml`. The backend reads no pool token from its
  configuration: the pool `default` is an ordinary id, the default pool is a switch of one pool in the panel, and a type
  keeps the pool it was placed in whatever pool is the default later. `deploy/docker-compose.default-pool.yml` is gone:
  take it out of `-f` and `COMPOSE_FILE`. With `docker-compose.multi.yml` set
  `REEVE_POOL_GATEWAY_URL=http://balancer:8080` in `deploy/.env`. The first roll with pools is the one between this
  release and the next, as this release is a full stop.
  [Upgrading](docs/operations/upgrading.md#plugin-pools-are-reeve-applications) has the steps:
  1. Remove `Plugins:Pools:Default:Token` (and `Plugins__Pools__Default__Token_FILE`) and
     `Plugins:Pools:Default:RequiredProcesses`; the start is refused while they are set.
  2. Start. The log lists the native plugin types that are not in a pool, in one Warning. They do not run.
  3. In Settings > Plugins > Pools create a pool, copy its token into the pool's Secret or `secrets/plugin-pool-token`,
     run it (Compose: `docker-compose.plugin-pool.yml`; chart: an entry of `pools`) and make it the default.
  4. Assign the listed types. Each one starts without a restart.
  5. With no pool, installing and updating plugins from a repository is refused (`no_plugin_pool`); with pools and no
     default, a native install names its pool (`install_pool_required`). `Managed:Pools` takes `Default: true` on one
     pool, a type that it no longer lists keeps its pool, and a declaration that drops a pool holding installed types or
     lists an installed WASM type refuses the start.
- `Workflow:ExecutionHistory:*` enforces the ranges [the configuration reference](docs/operations/configuration.md) lists
  for it: a value outside them (for example `RetentionDays: 0`) refuses the start where it was accepted unchecked. Fix
  such a value before upgrading.
- A plugin type id is lower case and compared exactly. Installing a release whose `pluginTypeId` has an upper-case
  letter is refused (`non_canonical_plugin_type_id`), the managed pool list refuses such a type, and the migration step
  refuses a database that holds one from an earlier install and names it; [upgrading](docs/operations/upgrading.md)
  says what to do. Every plugin Reeve publishes already declares a lower-case id.
- The frontend container runs without root, as the image's `nginx` user (uid 101) or, in the chart, as the
  `securityContext.runAsUser` of its values (65532 by default), and listens on port 8080 instead of 80. The chart and
  `deploy/docker-compose.yml` follow; the chart's frontend Service port is unchanged. Move anything that reaches the
  container's port 80 directly to 8080: a Compose override that publishes or probes it, a proxy that targets the
  container rather than the published port, a NetworkPolicy of your own that admits port 80 into the frontend pods,
  and a mounted `default.conf` or `default.conf.template` that listens on 80. A file you mount into the container (a
  template, `assetlinks.json`) must be readable by that user, not only by its owner. The chart needs a frontend image
  of this release or later; an older image behind it is unreachable.
- **The plugin SDK is its own repository, and this release is a full stop.** Reeve takes the SDK
  (`Reeve.PluginAbstractions`, `Reeve.PluginAuthoring`, `Reeve.Contracts`, the adapter protocol, packaging, deployment
  and observation libraries) as the 1.6.0 packages from [reeve-iot/reeve-sdk](https://github.com/reeve-iot/reeve-sdk),
  and provides that SDK version to plugins. `ReeveRollFrom` equals this release's own core, so no older build serves
  beside it: stop the fleet and start it on this release. Plugin manifests this release stores carry `minSdkVersion`,
  which an older build reads as an unknown field.
- **Plugins built before the SDK split are refused until you update them.** A manifest with no `minSdkVersion` is
  refused with `sdk_floor_missing`, and one signed with Ed25519 with `signature_retired`, at install, at load and on a
  replica that restores it, whatever `Plugins:RequireSignature` and `Repositories:CompatibilityEnforcement` say. The
  plugin stays installed with its installation record, grant and consent, its instances read `Faulted` and its devices
  Offline. Update it to a release built on SDK 1.4.0 or later and signed with ML-DSA-65: an auto-update subscription
  takes it on the next repository sync, and a held subscription is judged again on every sync. A plugin whose publisher
  has not released such a build stays refused. A host upgrade does not cure either refusal.
- **Plugin signatures are ML-DSA-65 only.** The host verifies a plugin signature with ML-DSA-65 over the
  `reeve-build-v2` or `reeve-file-v2` payload, which covers the manifest, and refuses `reeve-build-v1` payloads
  (`signature_invalid`). Trusted keys, repository pins, index publisher keys and the key a verdict names are now
  2604-character ML-DSA-65 keys: the settings and API fields `publicKeyEd25519` are named `publicKeyMlDsa65` (a resource
  index's publisher block uses the same name), and `Managed:TrustedKeys` entries must be ML-DSA-65 keys; replace yours
  in the change that deploys this release, while the fleet is stopped (the build before it refuses an ML-DSA-65 key and
  exits with 78, this one an Ed25519 key). The migration deletes the trusted keys an operator added through the API (an
  Ed25519 key can verify nothing), replaces the shipped official key, clears a repository's pin that is the old official
  key and keeps any other pin (a pin that is not an ML-DSA-65 key refuses every release of that repository until you
  replace it), clears index proposals and verifying keys, and sets every `Verified` verdict to `VerificationFailed`. A
  platform whose crypto provider has no ML-DSA (never the published images) refuses to start with
  `Plugins:RequireSignature` or `Plugins:RequireSignatureWasm` on, and records `ml_dsa_unsupported` otherwise.
  [Upgrading](docs/operations/upgrading.md#plugin-signatures-move-to-ml-dsa-65) has the details.
- **A build holding two paths with the same UTF-8 bytes is refused.** File names with invalid UTF-8 that decode to the
  same text were listed twice before; the build's file list now refuses them, and verification and the file list a pool
  fetches fail with the build named. Rename the files so that every path is valid Unicode.
- **Stored user scripts may stop compiling.** The scripts of workflows and automations get the SDK records
  (`Reeve.Contracts.Devices`, `.Scenes`, `.Household` and `.Automations`, which scripts import) in place of the REST
  types of the device, scene, room, home and workflow services. A script that names `TypedDeviceSummaryResponse`,
  `DeviceHistoryQuery`, `SceneResponse` or another of those types, or reads a member the records dropped
  (`BasicTilePreferences`, scene and room `Icon`, scene `Color`, room `SortOrder`), is edited to the record.
  [Upgrading](docs/operations/upgrading.md#the-plugin-sdk-comes-from-its-own-repository) names the replacements.
- **Breaking for chart users: the Helm chart no longer ships any NetworkPolicy.** `networkPolicy.enabled` and the other
  `networkPolicy.*` values are removed, and a render that still sets one is refused with a message saying so. An install
  that set `networkPolicy.enabled` loses the policies the chart rendered (the backend, the media plane, the built-in
  Redis and the plugin pools), so its pods are open to each other and outward until you add policies of your own.
  A policy has effect only where the cluster's network plugin enforces NetworkPolicy. [Network
  policy](docs/operations/deployment.md#network-policy) lists who dials whom on which port and gives examples to adapt.

### Breaking changes for plugins

- **Breaking:** a plugin names the SDK it needs. The manifest field `minSdkVersion` replaces `minBackendVersion` in a
  committed manifest and in every build of a released one, and a plugin carries no application version range: a manifest
  that declares `minSdkVersion` beside `minBackendVersion` or a `compatibility` block is invalid. A widget keeps its
  `minBackendVersion`, and a blueprint's `minPlatformVersion` is informational. The SDK, the `reeve-plugindev` tool, the
  plugin template and the test kit are released from the SDK repository; its changelog lists what changed for plugin
  authors.
- **Breaking:** the `Reeve.Contracts` package no longer carries the SPA and mobile DTOs, which are host-internal and now
  live in the unpublished `Reeve.Api.Contracts`, and no longer depends on `Reeve.Workloads.Abstractions`. The
  plugin-facing types are unchanged apart from the facade records scripts and plugins receive. A consumer outside a
  plugin that used the REST DTOs from the package has to define its own.
- **Breaking:** the plugin host no longer provides `Reeve.Workloads.Abstractions` or `Reeve.Pipeline` to plugins. A
  plugin that uses either must reference it itself and ship it.
- **Breaking:** in a plugin pool, every host service of a configuration-flow step ends when its `SubmitAsync` returns,
  the audit sink and logger included: a pooled config step has no instance behind it. Write the audit rows and logs of
  a config flow before the step returns; a later audit write throws `ObjectDisposedException` and a later log line is
  dropped.

### Added

- **Reeve SDK 1.6.0.** The host provides SDK 1.6.0, so a plugin whose manifest requires it installs. The SDK adds the
  `Chime` device type and the sensor readings `rainDetected` and `freezeDetected`.
- **Chimes.** A `Chime` device (`chime.command` with the token `play`, `chime.sound`, `chime.enabled`) plays a sound once
  on command and keeps no on/off state. The web application shows it with a Play button, a sound picker and an enabled
  switch, and the mobile companion shows it as "Ready" or "Disabled". A scene does not capture the play command. The
  Matter bridge exposes it as a Matter Chime.
- **Rain and freeze readings.** A `Sensor` can report `sensor.rainDetected` and `sensor.freezeDetected`. They show on
  tiles like a leak does ("Raining" and "Freezing"), a freeze raises the room's safety alarm and rain does not, and the
  Matter bridge exposes them as a Rain Sensor and a Water Freeze Detector.
- **Plugin pools.** A pool is a process that runs plugin types and connects to the backend with a token. On a clustered
  backend the replica that admits a pool's session hosts it, the pool's plugin instances run there, and what a person,
  an automation or another plugin does with a running instance reaches it from every replica (see the next entry). The
  start of a configuration, options, repair or action flow, a workflow block, an alert for a subscriber and the
  assignment of a type are relayed to the host. No pool is created or assigned on a cluster until every replica runs
  this build. The new Pools tab of the Plugins pages (`/app/admin/plugin-pools`) creates a pool and shows its token
  once, rotates and deletes it, lists the plugin types and instances of every pool and moves a type to another pool; a
  type's card shows a chip with its pool when it is not `default`, and the system status links an instance with the
  cause `Pool` to the tab for every pool. A pool runs exactly the backend's image and tag, and a pool of another build
  is refused. A pool's id is a DNS label: 1 to 63 lowercase letters, digits and hyphens, beginning and ending with a
  letter or digit. Creating a pool and moving a type need the capability `PluginInstall`; rotating a token and deleting
  a pool do not, so a deployment that switched it off can still revoke a leaked token. [Plugin
  pools](docs/operations/plugin-pools.md) describes it.
- **Calls for a plugin instance in a pool another replica hosts.** A replica that does not host a pool forwards to the host
  what is done with a running instance of it: device commands and resync, redescribe, the plugin's HTTP endpoint, views,
  navigation, the action list and the start and end of an action, diagnostics, onboarding, notification sinks and test
  notifications, a camera's media origin, plane ingest and live WebRTC viewing, the peer calls of other plugins, the refresh
  of a plugin's OAuth token (the owner of the refresh reads the client's refresh context from the host), the reload of
  an instance, which the host runs and audits once and answers with its own replica id, and the telemetry, discovery and
  data frames of an adapter session that another replica holds (each frame is one call to the host, in order within the
  session; a frame that cannot be forwarded is dropped, and a frame for a pool that no replica hosts is dropped with a
  warning that says so). A replica that holds an adapter session asks it to reconnect when its table first shows a new
  incarnation of the instance, so the plugin receives the snapshot again after a start. A replica names the instances of
  another replica's pool one or two status intervals after they started. A call that ran nothing is answered with the
  code `gone`, `not-host`, `host_fenced`, `not-admitted`, `build_mismatch`, `forward_not_taken` or `forward_too_large`
  (400 for a device command, a resync and a test notification, 409 for a reload, 503 for the plugin's endpoint, 413 for a
  request or answer that does not fit, and "not available" for a peer call); a forward that is not confirmed ends in a
  timeout and may have run. A forwarded call carries less than the same call at the host, because it travels inside the
  cluster relay's 1 MiB, and costs more time, so a caller's own time limit runs out earlier. The relay carries the OAuth
  client secret only inside its sealed envelope. A forwarded reload is waited for 90 seconds and finishes at the host even
  when the wait ends; the reload dialogue shows the host's loaded and pending build (or says it cannot read them) and
  confirms from the host's health, and the instance page shows an update for such an instance from the host's status
  report. The pool list answers 503 (`pool_hosts_unreadable`) while the replicas that host the pools cannot be read. Both
  ends have to run the same build, so a deployment that spans builds is a full stop for these calls.
- **Plugin pools as Deployments.** On Kubernetes the chart runs each pool of `pools` as a Deployment of its own,
  connecting to the backend, so that a plugin no longer shares the backend's container, files, `/proc`,
  memory limit, environment or ServiceAccount token. The pod mounts no ServiceAccount token. The container's own loop
  starts the pool process again after each exit. An entry sets `token` or `existingSecret`, and may set `extraEnv`,
  `resources` and the placement values; what a plugin shares with the backend is in
  [plugin trust](docs/architecture/security/plugin-trust.md#what-a-plugin-of-the-default-pool-shares-with-the-backend).
- **The plugin pool as a Compose service.** `deploy/docker-compose.plugin-pool.yml` runs a pool as the service
  `plugin-pool`, on the stack's default network, with the backend's egress proxy section and a stop order that ends the
  pool after the backend. `docker-compose.multi.yml` gives every backend its own egress address.
  [Plugin pools](docs/operations/plugin-pools.md#the-pool-of-the-compose-stack) describes it.
- **Egress for pools on a clustered backend.** A clustered backend takes `Plugins:Pools:EgressProxy`, and each replica
  advertises its own address, so a type with `http.outbound` runs in a pool on a cluster.
- **`REEVE_POOL_READY_FILE`.** A pool keeps this file, when the variable is set, while the backend holds
  its session: the pool deletes it at start, writes it when the handshake was accepted and removes it when the session
  ends. The backend never reads the file; [the variable](docs/operations/plugin-pools.md#settings-of-the-pool) says what
  it does not prove. The chart sets no ready file and gives no pool a probe.
- **Running a pool.** `deploy/docker-compose.plugin-pool.yml` adds one pool to the Compose stack, on the stack's
  default network, with `REEVE_POOL_ID` in `.env` and the token in
  `secrets/plugin-pool-token`; the chart's `pools` list runs one Deployment per pool; the frontend's nginx proxies
  `/ws/pools/` and the chart's Ingress sends `/ws/pools` to the backend; an operator's own reverse proxy has to pass
  WebSocket upgrades on `/ws/pools` ([requirements](docs/operations/requirements.md#network)). The panel's dialog
  gives the overlay's lines and a Compose file for another machine of the site. The pool host reads `REEVE_POOL_ID`,
  `REEVE_POOL_URL`, `REEVE_POOL_TOKEN` or `REEVE_POOL_TOKEN_FILE` and `REEVE_POOL_FILES_DIR`, which is required: a pool
  without it ends with exit code 2 and a text that names it. Its log lines start with a UTC time, and a dial the
  backend leaves unanswered for 10 seconds is retried. A container's restart policy has to restart it on every exit
  code (0 after a stop signal or a shutdown the backend asked for, 4 after a lost session).
- **`Managed:Pools`** declares the pools, their tokens and the types each runs, and the panel and the API stop writing
  them (`feature_managed`, 409). It is read once when the backend starts, so a change applies at the next restart and
  raises `configuration.pending`; a pool that is not declared is removed. A declaration that lists an installed WASM type
  refuses the start, naming the type. A clustered host applies a declaration as any other does.
- **Moving a type to a pool** (`PUT api/plugins/pools/{id}/types/{pluginTypeId}`) refuses before it changes anything
  with `pool_unknown`, `type_not_offered` (a type installed at a version this host does not offer, 409; its text names
  the installed version), `type_not_pooled`, `pool_not_connected`, `pool_in_grace` (the type's current pool lost its
  session less than 30 seconds ago with the default heartbeat), `egress_proxy_not_configured`, `verification_refused`,
  `pool_not_answering`, `assignment_changed`, `plugin_files_unreadable` and, on a clustered backend where no replica
  hosts the pool or its host is not known, `not_pool_host`.
  The instances reload in the new pool and load the installed version of the type; an instance whose move is refused
  before its old copy stops (the build refused by this host, by its manifest or by the pool's verification,
  `egress_proxy_not_configured`, or a target pool that is not connected, which the move retries until it connects)
  stays where it runs and the list of pools shows the reason of the last attempt, while
  one whose start fails in the new pool stays stopped with the failure as its health until the cause is removed.
  `GET api/plugins/pools` answers each pool's types and instances, and a plugin type answers `poolId`.
- **The pool's files.** A pool fetches the files of a plugin's build from the backend into its own directory and loads
  them from there. A file in that copy that the build does not list is refused with "The file '…' in this pool's copy of
  the plugin '…' is not one of the plugin's files; it was written there after the files were fetched. A pool runs a
  plugin only from the files of its build. If the plugin writes beside its assembly, use a release that does not. A
  restart of the pool fetches a clean copy." No plugin writes files beside its assembly, in any pool.
- The egress proxy serves the pools. The section `Plugins:Pools:EgressProxy` with `ListenAddress`, `Port` and
  `AdvertisedHost`, all three or none, starts its one listener, and a pool is told to dial the advertised host and the
  listen port. A partial or invalid section stops the backend at start with a message that names the key, as does a
  listener that cannot be bound; a clustered host takes the section on every replica, each advertising its own address;
  safe mode does not start the listener. The listener counts its pending handshakes per source address and throttles its
  refusing Warning ([the limits](docs/architecture/security/network-egress.md#limits), [the
  log](docs/architecture/security/network-egress.md#what-the-log-holds)).
  [Configuration](docs/operations/configuration.md#the-pool-processes) has the keys, and the port is to be reachable
  from the pools' network only. A plugin of a pool that holds `http.outbound` fails its start with
  `egress_proxy_not_configured` while the backend has no such section: the backend's log and the instance's health show
  its text and not the code. The same code refuses the assignment of such a type to the pool, the reload of an instance
  of it (which leaves the instance on its previous version, and the install reports no restart remedy and no badge) and
  a configuration, repair or action flow, which answers a retry with the text. A pool placed in the backend's own
  network namespace needs the section too, with a loopback `ListenAddress` and `AdvertisedHost`. The Compose files and
  the chart's `pools` set the section for their pools; a pool on another machine of the site is wired by the operator,
  and the hop between a pool and the proxy is not encrypted.
- A plugin's floor is compared with the Reeve SDK this host provides, not with the application version: a build with
  floor `M` runs on a host that provides SDK `H` when both have the same major and `H` is at least `M`. A refusal
  carries the code `sdk_too_old` (the host provides an older SDK in the same major), `sdk_major_mismatch` or
  `sdk_floor_missing`, and records whether a host upgrade cures it; an auto-update hold persists that, so a plugin
  built for a newer SDK major is released by an upgrade and one built for an older major is not.
  `Repositories:CompatibilityEnforcement=Warn` keeps its meaning for `sdk_too_old` only.
- A build whose floor is below, or in another major than, the SDK recorded in its signed `deps.json` is refused with
  `sdk_floor_below_build` once its signature verifies.
- The system status response carries `sdkVersion`, the status page shows it beside the application version, and the
  install dialog shows the plugin's minimum Reeve SDK beside the SDK this Reeve provides.
- **Pool picker, Default switch and unassigned types in the web application.** The install dialog of a native plugin
  has a pool picker with the default pool preselected; with no default pool the install button waits for a choice, and
  an update of a placed type shows its pool read-only. A WASM plugin shows no picker. With no pool at all the
  marketplace, the repository pages and the versions list say so and offer no install or update, while uninstalling
  stays available. The Pools tab marks the default pool with a chip and puts it first, makes any pool the default or
  clears it, and has New token and Delete on every pool; deleting the default asks for confirmation. A "Not assigned to
  a pool" section lists the native types that run nowhere, each with an Assign button. A type's card shows its pool, or
  a warning chip when it has none.

### Changed

- On a clustered backend the triggers of a pooled plugin are armed by the replica that holds the pool's session, and no
  longer by the replica that holds the `trigger-host` kind, which could not reach the pool and left them unarmed. They
  arm when the session of the pool is admitted, a restart of their type restarts them at that replica, and losing the
  `trigger-host` kind leaves them armed. A failure to arm one raises the new alert `automation.pooled_trigger_unarmed`,
  one per automation and pool, where `automation.trigger_unarmed` covers the leader-owned and feed-driven triggers. A
  pooled trigger that meets the not-pool-host refusal in a race is logged at Information and no longer waits for a
  replica of the pool. See the trigger
  lanes.
- The start of a configuration, options, repair or action flow of a plugin type whose pool another replica hosts is
  relayed to the replica that hosts the pool, which then owns the flow, where a replica that does not host the pool
  answered `not_pool_host` before. Where no host is known the start answers 503 `not_pool_host`, where the type-keyed
  starts answered 500. A host that took a start and did not answer gives 504 `FLOW_OWNER_NO_ANSWER`: the flow may have
  been started and holds one of the user's active flow slots until it expires (a repair flow ends by itself 15 minutes
  after its last use). A flow is not moved with its pool: its next step ends it with an error that says to start it
  again once another replica hosts the pool. The relay kinds `configflow.start` and `repairflow.start` are new and need
  no gate; a replica without their handler answers `NotTaken`. See flows of a pooled
  type.
- A workflow block of a plugin type whose pool another replica hosts runs at the host of the pool, where a replica that does
  not host the pool failed the node with `plugin-not-pool-host` before, and an alert for a subscriber of such a type is
  delivered to the subscriber at the host, where it was dropped with a warning. The execution is bounded by five
  minutes, carries inputs and outputs of what fits the replica relay (1 MiB sealed), and fails with a code of its own
  when the forward fails; a secret input of the block is revealed by the replica that runs the workflow, over the same
  relay, and the plaintext crosses it only sealed. The relay kind `plugin.pool-type-forward` is new and needs no gate; a
  replica without its handler answers `NotTaken`. An alert that more than one replica publishes is delivered once for each
  publishing replica, and alerts are not kept in order across replicas. See a block of a type whose pool another backend
  hosts and the type
  forward.
- The assignment of a type to a pool that another replica hosts is made by that host, under the acting user, where the
  replica that received the request answered `not_pool_host`. The forward codes that mean nothing ran answer 503 with
  their own code, and an end the host did not confirm answers 504 `assignment_unconfirmed`: it may have been assigned, so
  read the pool list before trying again. `capability_switched_off` is answered 409 for an assignment, as
  `feature_managed` is. A move made while another backend holds the grace of the type's current pool can run an
  instance in two processes for at most one grace. The relay operation `pool.assign` needs no gate: a replica of
  another build answers `build_mismatch`. See [moving a type](docs/architecture/plugins.md#moving-a-type).
- A device command whose forward to the host ended `forward_failed`, and so may have run, is recorded as timed out and
  answers 504, as an unconfirmed forward does, where it was recorded as failed.
- The reload dialog confirms a reload that another replica ran only from a health report that replica published after the
  reload ended. The reload answer carries `reloadCompletedAtUtc`, and a plugin instance carries `reportedAtUtc`, the
  time the replica named by `healthReplicaId` published its report; the filter assumes the replicas' clocks agree to well
  under a second.
- A setting that fails its range or required check is reported as `Redis:SessionLifetimeDays: The field
  SessionLifetimeDays must be between 1 and 365.` where it read `DataAnnotation validation failed for 'RedisOptions'
  members: 'SessionLifetimeDays' with the error: '...'.`; the rules and the wording of each rule are unchanged, and the
  message starts with the section so a setting is found by its key.
- The host binds configuration through the configuration-binding source generator instead of reflection, a step toward
  a NativeAOT host. Keys and defaults are unchanged. A managed declaration (`Managed:*`
  sections, workload providers and orchestrator) with a list element whose value does not fit its setting (for example
  an unknown `AuthType` of a registry credential) is refused where the element was silently dropped.
- The install and load reason `incompatible_host_version` is gone. A refusal by the floor carries one of the `sdk_*`
  codes of the Added section; an API client that matched the old reason matches these.
- The frontend image no longer runs as root. nginx keeps its PID file in `/tmp`, so the chart drops the `/var/run`
  volume of the frontend pod, and redirects carry a relative `Location`.
- On a host with `Coordination:Clustered` unset, and on a clustered host whose roster read fails, a pooled plugin
  instance whose pool is not connected now reads `Faulted` with the text "The pool '…' that runs this plugin is not
  connected.", followed by "Its last session ended at …." or "It has not connected since the backend started.", instead
  of a fault with the pool process's message. The system status carries the cause `Pool` and links the instance to the
  Pools tab, for every pool; the plugin page shows the status and the text only. After a backend start, a pool that has
  not connected since is reported only once the first-dial window has passed; until then the instance keeps its own
  report. A clustered host whose roster is read reads the pool from the replicas' reports and says "No replica hosts it
  now." when none does.
- The `pool_not_running` fault texts of a plugin start and of a type's verification name the pool by its id ("the pool
  'default'") instead of "the default pool", and the log line of a start reads "started in pool default". The texts of a
  type's verification say what ended it: "The plugin type '…' cannot be verified while the pool '…' is not connected:
  …", "… could not be verified: the pool '…' did not describe it within 30 s." and "… could not be verified: the pool
  '…' ended while the type was described or, before that, while its build was listed.".
- A pool keeps one context of a type per build: the pool host finds it by the entry assembly's hash and the digest of
  the build's files, so a context never serves another build and an update that leaves the entry's bytes unchanged loads
  the new files.
- An update whose start or reload met no pool, or whose pool's session ended during the call or whose verification
  overran, sets no *Requires restart* and no badge (the pool comes back without a restart of the backend, and the
  replica retries the start). A trigger whose pool is away logs one Information line per stretch and Debug after it.
- A rotation or a deletion of a pool sends the pool a shutdown request that carries the reason ("its token was
  rotated", "the pool was deleted"), and the pool ends with exit code 0 and one Information line that names it. The
  backend logs the restart of the pool's instances after such a close at Information, "Pool … was closed (…);
  restarting its … plugin instances.", where a lost session keeps the Warning "Pool … was lost; …".
- A native type that the pool refuses at its first use (for example, its build differs from the declaration, its
  assembly does not load or a host type it needs is missing) is refused with a text that ends with "Refused by the pool
  '…'.", naming the pool. The faulted instance's health, the type's registration occurrence and the failure of a block
  read it. The failure an operator reads ends with a sentence that says the verdict is kept until the type is installed
  again or the backend restarts, and that a restart of the pool does not clear it.
- A plugin instance that waits for its pool because the pool had no replica is started when the pool is published again,
  not only at the next recovery sweep. A publication of a pool inside the boot starts its waiting instances when the
  boot finishes.
- A start of a pooled plugin does not wait for the pool: with no live replica it fails at once with `pool_not_running`
  and the text "The plugin type '…' cannot start while the pool '…' is not connected (pool_not_running).".
- A pool that is not connected raises one alert, `plugin.pool_not_connected`, while at least one plugin instance waits
  for it; a pool no instance waits for raises nothing. The alert is titled "Plugin pool not available" and names the
  pool, the replicas that report it away, the time it was last available ("it has not been available since the backend
  started" for a pool that has not been available since then) and the number of waiting instances. Those instances raise
  no `plugin.load_fault` of their own; an instance with another fault keeps its own alert. The alert clears at the first
  pass after the pool is back. On a clustered backend a pool raises it while no replica hosts the pool, whether or not
  an instance waits, with "any replica" for the replicas; a pool's required process count of 0 (the column
  `plugin_pools.required_processes`, 1 by default, set on create, with `PATCH api/plugins/pools/{id}` and by
  `Managed:Pools`) raises none. A change of host whose gap spans a run of the alert job raises the alert until the new
  host reports.
- The refusal of an assignment to a pool that has no live session (`pool_not_connected`) and the Pools tab say "not
  connected" of every pool, and the tab says "Connected" while it is up. The System status page no longer marks an
  unhealthy line with the cause `Pool` with the `plugin.load_fault` alert of its instance: the alert is a row of its
  own, as the pool's alert is.
- While a pool is not connected, a type assigned to it stays quiet: the triggers of its types are not armed and the
  trigger sync logs one Information line per trigger for the stretch and no Error, a workflow block of such a type fails
  at once with the retryable `plugin-pool-lost`, and the opening of a type scope for such a pool fails at once. The
  starts of its instances record one occurrence for the stretch and not one per sweep. After a backend start, a pool
  that has not connected since is not reported (the health cause and `plugin.pool_not_connected`) until 50 seconds have
  passed since the backend started.
- A start that meets no pool logs one Information line per stretch, "Plugin instance … waits for the pool …, which is
  not connected.", whatever pass met the absent pool, and no Warning for it. A plugin grant convergence does not end the
  stretch. `reeve_plugin_errors_total` is recorded only for a start logged at Error, so a start that met no pool is
  never recorded and a start that was running when its pool ended is, as before; a dashboard that counted every retry of
  the default pool shows fewer. A publication whose replica is lost when the boot finishes starts nothing and logs
  nothing.
- The lines of the egress proxy that name a listener now name its end point: "The egress proxy on <end point> is
  refusing connections …" (every refusing line), "The egress proxy on <end point> stopped accepting connections", "The
  SOCKS5 server on <end point> failed to accept a connection and tries again." and "A SOCKS5 client presented
  credentials that match no running binding on <end point>; …". A log match on the old text of one of them misses it.
- The pool host's Warning for a plugin request that failed because the egress proxy could not be reached reads "Plugin
  HTTP <method> <host><path> failed (the egress proxy <host>:<port> cannot be reached: <error type>) after <n>ms
  (reported by the plugin process)". A connect or a TLS handshake that times out writes "… failed (timed out: the egress
  proxy <host>:<port> or the target did not answer) after <n>ms …", which cannot say which side did not answer. It is
  written only when the connect timeout ends the request; a plugin whose own request timeout is not longer than the
  connect timeout leaves no line, only its own timeout. Both lines are forwarded by the pool host and logged by the
  backend under the binding's category, at the level the instance's minimum log level admits, so they are read in the
  backend's log and not in the pool's own. Such a timeout reaches the plugin as an `OperationCanceledException` with an
  inner `TimeoutException`, not as an `HttpRequestException`.
- `reeve_pool_restarts_total` counts, for every pool, each session that ended without the backend's request, and the
  description of the rule `PluginPoolRestarting` says so; its expression is unchanged.
- The text of a flow call that reached its deadline ("The pool '…' did not answer the flow call within its deadline.")
  and the Warning for an alert that a pooled subscriber dropped because its pool published no replica name the pool.
- `Reeve.MatterBridge.Protocol` is no longer published to nuget.org. It is the host's wire contract with the Matter
  bridge sidecar, and no plugin references it.
- A pooled plugin on a clustered installation has one copy, and observation replication is off for it on every backend,
  the pool's host included: the host replicates no frames for its adapters and calls neither `ObserveAsync`,
  `OnObservationGapAsync` nor the checkpoint members. Its `IWorkloadObservationView` reads `Local` while any backend
  holds the adapter's session, and `GetSessionOwnershipAsync` answers `Local` instead of `Remote` in that case. An
  in-process plugin and an installation of one backend keep today's behaviour.
- The device-state and typed-state feeds of a pooled plugin on a clustered installation, carry the states every backend
  ingests, not only those of the backend that hosts its pool. Each backend publishes what it ingests on the new bus
  channel `pooled_feed_states` while the status report of another replica says that a pool holds a feed subscription
  (`feedSubscribed` on a hosted pool of the `reeve` status section), and the host feeds what it receives to these
  plugins' feeds only, never to feed-driven triggers or automations. The plain feed can deliver a state more than once
  and out of order, and a state published during a Redis interruption is lost until the source's next change. During a
  roll, a backend of an earlier build neither reports nor publishes, so the host misses the states that backend ingests
  until it runs this build; see [the state feed of a plugin with one
  copy](docs/operations/running-multiple-replicas.md#the-state-feed-of-a-plugin-with-one-copy). For such a plugin
  `IPluginHostServices.ReplicaId` is the id of the backend that hosts its pool and changes when the pool moves.

### Fixed

- Adding a blueprint, widget or resource index repository whose host is refused names the host and the list that
  refuses it: the egress allowlist (the panel, or `Managed:Egress`) or `Repositories:AllowedHosts`. A blueprint or
  widget repository said to use github.com or gitlab.com instead, and a resource index gave no reason.
- A repository credential whose host is refused says which forms a host takes instead of printing the pattern.
- A second reload of a plugin instance whose pool another replica hosts is refused with `reload_refused` while the first
  reload holds the instance stopped, where it answered `gone`.
- A user whose device access is revoked stops receiving realtime pushes for workload-fed devices without the adapter
  reconnecting, and a workload gateway frame sees configuration that changed after its socket opened. A frame that
  arrives while the replica does not serve ends the session, and the adapter reconnects.
- A plugin instance that starts after its adapter's session was evicted for missed heartbeats, while the socket stayed
  open, asks that socket to reconnect. It no longer waits up to a minute for the orphan check to close it before the
  plugin reports healthy.
- Removing a Matter fabric from the bridge closes the camera WebRTC sessions of that fabric and releases their streams,
  where the controller kept receiving video. A controller of that fabric that offers a new session while the fabric is
  leaving is refused with `UnsupportedAccess`, and viewers on other fabrics keep playing.
- A camera clip URL opened directly in a browser tab, such as a clip link an automation sent, plays again.
  The response's own Content-Security-Policy blocked the browser's video viewer.
- A plugin's peer-call handler receives the caller's real plugin type in `PeerCallContext.CallerPluginTypeId` where it
  received `unknown`: for calls made during a start, from a configuration or repair flow, a workflow block, an alert
  subscriber and a WebAssembly trigger.
- An action flow of a plugin in a pool keeps its audit sink, logger, issue registry, data protector and own-device event
  sink after the step returns, as the SDK promises, so a background run started by a step works there too. Pairing a
  device with the Matter plugin in a pool failed at once with `The host services of type:matter are disposed`. These
  are now the instance's, so the device events and issues of an action step in a pool reach the instance, where they
  were dropped.

## [1.4.0-rc.4] - 2026-12-14

The fourth prerelease of 1.4.0, for testing. It is not meant for production.

- This build carries what the [Unreleased section at its tag](https://github.com/reeve-iot/reeve/blob/v1.4.0-rc.4/CHANGELOG.md#unreleased)
  lists. Against 1.4.0-rc.3 a refused blueprint, widget or resource index repository names the host and the list that
  refuses it, and a refused repository credential host lists the forms a host takes.
- Everything the 1.4.0-rc.1 section below says holds for this build. Moving from 1.4.0-rc.3 to it is a full stop: stop
  the fleet and start it on this build.
- The images carry only the tag `1.4.0-rc.4`, and `latest` stays on 1.3.0.

## [1.4.0-rc.3] - 2026-12-14

The third prerelease of 1.4.0, for testing. It is not meant for production.

- This build carries what the [Unreleased section at its tag](https://github.com/reeve-iot/reeve/blob/v1.4.0-rc.3/CHANGELOG.md#unreleased)
  lists. Against 1.4.0-rc.2 it fixes a host that is stopped again after it was disposed: the publisher that forwards
  device state changes to plugin pools on other replicas failed that stop with `ObjectDisposedException`.
- Everything the 1.4.0-rc.1 section below says holds for this build. Moving from 1.4.0-rc.2 to it is a full stop: stop
  the fleet and start it on this build.
- The images carry only the tag `1.4.0-rc.3`, and `latest` stays on 1.3.0.

## [1.4.0-rc.2] - 2026-12-14

The second prerelease of 1.4.0, for testing. It is not meant for production.

- This build carries what the [Unreleased section at its tag](https://github.com/reeve-iot/reeve/blob/v1.4.0-rc.2/CHANGELOG.md#unreleased)
  lists. Against 1.4.0-rc.1 it fixes the action flows of a plugin in a pool, which broke pairing with the Matter plugin.
- Everything the 1.4.0-rc.1 section below says holds for this build. Moving from 1.4.0-rc.1 to it is a full stop: stop
  the fleet and start it on this build.
- The images carry only the tag `1.4.0-rc.2`, and `latest` stays on 1.3.0.

## [1.4.0-rc.1] - 2026-12-14

A prerelease for testing and for plugin authors who rebuild a plugin on the new SDK before 1.4.0. It is not meant for
production: what it introduces can still change before 1.4.0.

- This build carries what the [Unreleased section at its tag](https://github.com/reeve-iot/reeve/blob/v1.4.0-rc.1/CHANGELOG.md#unreleased)
  lists.
- **Breaking:** the backend launches no pool process. A native plugin runs only in a plugin pool, a `Reeve.PluginHost`
  process that dials the backend with a token; start one in every deployment, or no native plugin runs.
- **Breaking:** this release is a full stop. A prerelease sorts below its own core, so this build carries no
  `ReeveRollFrom` and starts only beside its own build: stop the fleet and start it on this build. It raises no version
  floor, so keep the replicas of the previous release scaled to zero. Moving from it to 1.4.0 is a full stop too.
- **Breaking:** plugin signatures are ML-DSA-65 only, and a plugin names the SDK it needs with `minSdkVersion`. A plugin
  with no `minSdkVersion` or an Ed25519 signature is refused until its publisher releases a build on the SDK.
- A plugin's `minSdkVersion` is compared with the SDK this build provides, 1.6.0, not with the application version, so
  the prerelease label does not change it. A widget's `minBackendVersion` is compared with the application version: a
  prerelease sorts below its release, so this build does not meet a `minBackendVersion` of `1.4.0`. A widget to be
  tested on this build declares `1.4.0-rc.1` or lower.
- The images carry only the tag `1.4.0-rc.1`, and `latest` stays on 1.3.0. Use this prerelease on a test installation.

## [1.3.0] - 2026-12-06

Upgrading from 1.2.0:

- The upgrade rolls replica by replica. `ReeveRollFrom` is 1.2.0 and the release adds no database migration. Going
  back to 1.2.0 rolls too.
- The host roll harness has not run for this window.
- **Plugins first:** before you upgrade the platform, update every native plugin to a release packed with
  Reeve.PluginDev 1.3.0 or later, which carries the `declared` section. A release built against SDK 1.2.0 installs on
  1.2.0 too. A plugin that has no such release yet does not hold the upgrade back: it stays installed, its instances
  faulted, until you update it.
- A plugin left behind has its type refused with `declaration_missing`, and every instance reads `Faulted` with "The
  plugin '<id>' <version> was packed without its declaration. Update it to a release packed with Reeve.PluginDev 1.3.0
  or later." Its grant, consent, files, workloads and devices stay; the devices read Offline, and the device list shows
  them without the plugin's name until the plugin is updated. Updating it is the whole repair.
- An auto-update that follows patch releases takes no release of a higher minor, so a plugin whose declared release
  raises the minor is updated by hand. An auto-update offers no release synced before the upgrade until a sync
  stores a manifest with the section for it.
- On 1.2.0, this query against the platform's database lists the installed native plugins whose manifest has no
  declaration:

  ```sql
  SELECT "PluginTypeId", "InstalledVersion" FROM integration.plugin_installations
  WHERE lower(trim(coalesce("ArtifactManifestJson"::jsonb ->> 'loader', 'native'))) <> 'wasm'
    AND ("ArtifactManifestJson" IS NULL OR NOT ("ArtifactManifestJson"::jsonb ? 'declared'));
  ```

- The backend has no way to add the section to an installed plugin; only its publisher can release one.
- The backend refuses to start when `ClusterMutex:TimeToLive` minus the cluster `SafetyMargin` minus
  `ClusterMutex:RenewInterval` is below 12 s (the defaults leave 17 s), when `Reeve.PluginHost.dll` is missing beside
  it, or when a `Plugins:Pools:Default` setting is out of range.
- During a roll a replica of 1.2.0 may still hold the unit kind `system-plugin-bootstrap`, which does nothing there.
- Remove dashboards and alerts built on `reeve_plugin_alc_unloading` or `reeve_plugin_alc_retained_total`. Pool
  relaunches are counted in `reeve_pool_restarts_total`, which the shipped rule `PluginPoolRestarting` reads. A native
  plugin's HTTP calls export no span, and the runtime metrics describe the backend process only.
- Plugins run in a second process in the backend's container and count against its memory limit
  ([sizing](docs/operations/requirements.md#sizing)).

### Breaking changes for plugins

- **Breaking:** a native plugin needs a manifest with a generated `declared` section: what the backend reads from the
  plugin's code (the factory and the workflow blocks, triggers and alert subscribers), under
  `declared.schemaVersion` 1. The records it holds are a published contract that grows only by members a reader can do
  without, and a section the backend cannot read is refused at install and update as `invalid_declaration` and skipped
  by the syncs. Every native plugin type runs in the default pool, and the backend registers it from that section at
  start (whether or not the pool process is up), at a hot install and when an instance starts, without loading its
  assembly. An install or update of a native release without the section is refused as `declaration_missing`, and a
  sync skips such a release. Update every native plugin to a release that carries the section before you upgrade the
  platform. Pack it with Reeve.PluginDev 1.3.0 or later and leave its SDK reference where it is: `pack` sets each
  build's `minBackendVersion` to the higher of the committed floor and the SDK version the build resolved, so a
  release built against SDK 1.2.0 installs on 1.2.0, which ignores the section, and on this release. Raise the SDK
  only when the plugin needs a member of this SDK; its users then upgrade the platform before they update the plugin.
  An assembly with no manifest beside it is not loaded; the backend logs an error naming the file and audits
  `plugin.load.rejected` with the reason `manifest_missing`. See
  [the declaration](docs/development/plugin-authoring.md#the-declaration),
  [upgrading](docs/operations/upgrading.md#before-you-start) and
  [troubleshooting](docs/operations/troubleshooting.md#a-plugin-type-the-backend-refuses).
- **Breaking:** a native plugin runs only in a pool process, a child of the backend. The backend loads no plugin
  assembly, holds no load context and waits for no unload, and a plugin's code shares nothing with the backend's
  process: its static state is shared with the other plugins of its pool and never with the backend, its working
  directory is the pool host's so a relative path resolves there, its environment holds only the allowlisted variables
  and every `DOTNET_` variable, and its machine name is the backend's. A plugin that relied on sharing any of these with
  the backend must stop. See [write as if the plugin ran in its own
  process](docs/development/plugin-authoring.md#write-as-if-the-plugin-ran-in-its-own-process).
- **Breaking (plugin SDK):** `IPluginFactory.IsSystem` and `IPluginFactory.DeploymentManifestJson` are gone from
  Reeve.PluginAbstractions, with the boot hook that granted, consented, created and deployed a flagged plugin on its
  own; the instance response has no `isSystem` and the plugins page shows no System badge. A plugin declares its
  workloads in the `deployment` member of its manifest. No released plugin set either member. A plugin built against
  an earlier SDK that declares them as ordinary members still loads, and they are ignored; one that implements either
  explicitly no longer loads and must delete the member. A release whose deployment uses `image.component` is refused
  at install and in the install preview, whatever its repository, with the text "image.component is not accepted; pin
  the image with image.ref and image.digest."
- **Breaking (plugin SDK):** `PluginPermissions.MqttOutbound` is gone from the plugin SDK, and an install or update
  whose manifest requests `mqtt.outbound` is refused with `invalid_manifest` as an unknown code. A release installed
  earlier still loads, and the code in its manifest and stored grant wires nothing, as it already did since 1.2.0. The
  official Zigbee2MQTT, Home Assistant MQTT discovery and Frigate detections releases from 1.2.0 request no MQTT code.
- **Breaking:** an install or update of a native release whose declaration names a trigger type id (compared ignoring
  case) or an alert subscriber name twice is refused whole as `invalid_declaration`, and the installed version, if any,
  stays; release 1.2.0 did not judge those parts at install. A workflow block that this host's workflow library refuses
  is refused as `block_declaration_refused`; the code is 1.2.0's, and the block is now judged from the manifest's
  declaration, which also refuses a block with a port that is both an input and an output. `reeve-plugindev pack` runs
  none of these checks, so a release packed with it can be refused here. See
  [troubleshooting](docs/operations/troubleshooting.md#a-plugin-type-the-backend-refuses).
- **Breaking:** a native plugin's host services cross the process boundary to the pool, with these limits:
  - The host facades its grant holds: device read, control and event contribution, scenes, settings, OAuth tokens and
    refresh context, the distributed cache, push devices, workload commands, observation and endpoint resolution, and
    peer calls in both directions. `TryGet<T>()` answers `null` exactly when the grant does not hold the facade, the
    checks run in the backend, and a refusal reaches the plugin as the exception type the SDK documents. A value or an
    answer larger than 1 MiB fails the call with an error that names the limit, and the pool answers
    `IOutputPluginLocator` itself. See [a pooled plugin's host
    services](docs/architecture/plugins.md#a-pooled-plugins-host-services).
  - `http.outbound`: the vended `IHttpEgress` client runs in the pool process, and every request goes through a SOCKS5
    proxy each replica runs on loopback. `IHostTlsTrust` is carried to every pooled instance whatever its grant. The
    proxy accepts only the credentials of a running instance, applies the instance's granted hosts and the operator's
    address rules at connect, and writes blocked-egress rows, `egress.denied` alerts and a log line per connection. A
    pooled plugin's own sockets do not pass the proxy. See
    [egress of a pooled plugin](docs/architecture/security/network-egress.md#egress-of-a-pooled-plugin).
  - `storage`: `IObjectStorageAccess` reads and writes objects larger than one call and lists keys of any length,
    through chunked calls with no new frame. A read loads the whole object into the backend's memory, so an object
    above about 2 GiB cannot be read. The read stream is forward-only, a stream, upload or listing left unused for 2
    minutes is closed, and an instance has at most 64 open handles, 4 of them uploads. See
    [the default pool process](docs/architecture/plugins.md#a-pooled-instances-handles-and-object-storage) and the
    [plugin authoring guide](docs/development/plugin-authoring.md#write-as-if-the-plugin-ran-in-its-own-process).
  - The device state feeds of `IDeviceReadAccess` (`devices.read`): a handler runs under a deadline of 30 s, an
    instance holds at most 8 subscriptions, an update larger than one frame is dropped, and a relaunched pool subscribes
    again from the instance's start. See
    [the device state feeds](docs/architecture/plugins.md#a-pooled-instances-device-state-feeds).
  - Connection leases through `IPluginConnectionOwnership` need no grant: the backend replica that runs the pool holds
    the mutex for the plugin, and `SendDeviceCommandToHolderAsync` and `TriggerResyncOnHolderAsync` reach the lease
    holder from the pool with a 45 s deadline. `TryAcquireAsync` throws until the instance has been created, and an
    instance holds at most 256 leases. A pool that does not acknowledge a lost lease within 2 s is killed and
    restarted, and the instances of a lost pool restart once its process has exited or after 5 s. See
    [a pooled plugin's connection lease](docs/architecture/plugins.md#a-pooled-plugins-connection-lease-is-answered-in-the-pool).
  - Configuration, options, repair and action flows, the menu (views and navigation entries), diagnostics and
    diagnostics view, source removal, discovery, onboarding and the HTTP endpoint are carried too. The answers of a flow
    step reach the plugin as text, a step id over 2048 characters is refused, and a submit whose pool ends answers "The
    plugin's process restarted. Submit this step again." without ending the flow. A discovery scan and an HTTP request
    end after 30 s, and the body of a request is at most 512 KiB. See [flows of a pooled
    type](docs/architecture/plugins.md#flows-of-a-pooled-type) and the [limits of a pooled
    instance](docs/development/plugin-authoring.md#limits-of-a-pooled-instance).
  - A camera plugin serves its media origin, its plane ingest and its WebRTC sessions from the pool. The origin and
    plane ingest reads end after 10 s. An instance has at most 48 WebRTC sessions, and the viewer of the 49th is told
    the camera is out of resources; `RaiseAsync` of a signal never waits, and a session with 256 signals waiting for its
    viewer drops the next ones. Every session ends when the pool process is lost, and each viewer receives one `End`
    signal with the reason `Unknown`. See [a pooled instance's WebRTC
    sessions](docs/architecture/plugins.md#a-pooled-instances-webrtc-sessions).
  - An adapter plugin receives adapter telemetry and data frames, observations, observation gaps and observation
    checkpoints. A frame the plugin does not finish in 30 s is dropped and the adapter session stays open. A data frame,
    like every other payload of a pool call, must fit one 1 MiB call once written as JSON. See [a pooled instance's
    adapter telemetry and data
    frames](docs/architecture/plugins.md#a-pooled-instances-adapter-telemetry-and-data-frames).
  - A plugin that implements `IPluginDrainable` hands its state over a reload. The capture ends at the host's 5 s
    budget and the restore after 30 s, and the state must fit one call of 1 MiB once encoded, about three quarters of a
    mebibyte; a larger state fails the capture and the reload goes on without it. The state lives in the backend only
    between the capture and the restore, so after the pool process is lost the instance starts without state. See [a
    pooled instance's drain state](docs/architecture/plugins.md#a-pooled-instances-drain-state).
  - The workflow blocks of a plugin type run in the pool and are registered from its manifest's declaration, at boot and
    at an install or update without a restart. A block is a new object for every attempt and sees no workflow type
    registry, at most 16 executions of one plugin type run at once, and the inputs and the outputs of one execution must
    fit one call of 1 MiB. A node whose pool is lost fails with the code `plugin-pool-lost` and goes through its retry
    and error policy. See [the workflow blocks of a pooled
    type](docs/architecture/plugins.md#the-workflow-blocks-of-a-pooled-type-are-registered-from-the-manifest).
  - The workflow triggers of a plugin type are armed in the pool. A trigger is unarmed while its pool is down, the
    events of that window start no automation, and the trigger sync arms it again, without an alert, when a replica is
    published. The first arm of a type on a new pool process opens the scope within the sync's 5 s start bound, which
    includes the verification of the type, and can exceed it, and is then tried again at the next pass. A fire made
    while the arm is stopping is dropped. A fire key over 2048 characters is refused, and a registration without an
    owner of a trigger type id that a pooled plugin type holds is refused with an error that names the id and the
    holder. See [the backend arms a pooled
    trigger](docs/architecture/plugins.md#the-backend-arms-a-pooled-trigger-in-a-type-scope).
  - The alert subscribers of a plugin type receive the alerts the backend raises. A subscriber has a queue of 64 alerts,
    and its pump waits up to 30 s for a pool replica to be published instead of dropping the alert at once, so the
    alerts raised while the pool starts or restarts reach it once the pool is back. An alert is delivered at most once:
    one that finds the queue full, waits 30 s for a replica, fails to open, activate or deliver, or is in flight when
    the pool ends is dropped with a Warning that names the issue code and never the message. See [the backend
    delivers an alert to a pooled
    subscriber](docs/architecture/plugins.md#the-backend-delivers-an-alert-to-a-pooled-subscriber-through-its-slot).
  - The block executions of all pooled types in a replica's pool hold at most 32 of its 48 call places, and the flow
    steps of all types at most 32, so long block executions of any number of types leave places to the calls of
    instances, to scope opens and closes and to trigger arms. Owners that wait on a full work start one call each, in
    the order in which they wait.
  - A dispose of an instance and a close of a scope end on one clock of 25 s. A dispose runs the stop, the plugin's
    `DisposeAsync`, the host services and the facades in that order; a close waits for the scope's calls, then disposes
    the owned objects and the host services. The clock ends the wait and never the work, and the answer names the step
    left behind. The pool's session end runs one 5 s budget over the scopes and the instances together, so
    `Plugins:Pools:Default:ShutdownTimeout` defaults to 15 s: the budget and the session's 5 s drain end before the
    backend kills the pool.

### Added

- The operator can pin an AppArmor profile on a plugin workload with the reserved `security.appArmorProfile`
  parameter (Reeve.Workloads 1.5.0), on Docker and Kubernetes. The workload then runs confined by that profile, which
  the operator loads on the host or node; Reeve never writes or loads one. A plugin's install guide says when its
  workload needs one, for example when the host's system bus mediates D-Bus. Pinning a profile or changing it needs
  consent again, and a manifest cannot give the parameter a default. On Kubernetes the field needs 1.30 or newer, and
  pre-flight warns on an older cluster. A plugin update that omits the parameter keeps the profile the instance's
  workloads stored, and the update wizard prefills it. The consent screen names the profile, and the
  `PrivilegedInstall` switch covers it as the widening code `appArmorProfile`.
- `reeve-plugindev declare` writes what a build declares into its manifest's `declared` section, and `reeve-plugindev
  validate` compares the section with the code (`declaration_mismatch`, `declaration_failed`); it reads the section as
  the install reads it: a section the install's reading of the manifest refuses is refused as `invalid_declaration`, and
  a built manifest (one that names `builds` or whose `sha256` is not the placeholder, as the manifest `pack` writes)
  without it as `declaration_missing`. A source manifest (the placeholder and no `builds`, wherever it lies, the build
  directory's copy included) without it passes with a note on standard error. The tool's reading of the section does not
  judge the parts as the install does: it passes a trigger type id or an alert subscriber name declared twice, and a
  block with a port that is both an input and an output or a shape the workflow library refuses, which the install
  refuses. See [the CLI
  reference](https://github.com/reeve-iot/reeve-sdk/blob/main/docs/plugin-dev-cli.md#declare-write-what-a-build-declares-into-its-manifest).
- `reeve-plugindev pack` loads every build with the plugin host's describer and writes the result as the manifest's
  `declared` section. It refuses a build that needs an assembly it does not ship and the plugin host does not provide
  (naming the assembly), an assembly that exports several plugin types, and frameworks that declare differently
  (naming both and the member path). `reeve-plugindev validate` loads the plugin in the tool's own process to compare
  the declaration unless `--metadata-only` is given, and only that flag runs no plugin code.
- A project generated from the plugin template pins `Reeve.PluginDev` in `.config/dotnet-tools.json` and declares itself
  on every build into the copy of `reeve-plugin.json` in the build output. A build without the restored tool fails
  with a message that names `dotnet tool restore`.
- Each backend replica starts a `Reeve.PluginHost` child process, the default pool, talks to it over two anonymous
  pipes and restarts it with a growing delay when it ends. Its relaunches are counted in `reeve_pool_restarts_total`.
  Every native plugin type runs in it, as the breaking changes above describe. The backend refuses to start when
  `Reeve.PluginHost.dll` is missing from its directory or a `Plugins:Pools:Default` setting is out of range; the image
  ships the file and the defaults need no configuration. See
  configuration.
- The meters a plugin names in `Reeve.Plugins.*` are collected from the pool that runs the plugin and exported by the
  backend under the same meter, instrument and tag names. The pool reports every five seconds, so a value reaches the
  exporters up to five seconds after the plugin records it, and the measurements of the last seconds before a pool
  stops are lost; a restart of the pool resets the plugin's counters. A pool collects at most 256 meters and 1024
  instruments, with bounded names, tag sets and series; what is over a limit is left out, never cut: an instrument is
  not collected and the pool warns, a measurement is counted in a warning of the backend's log. A plugin that ships its
  own copy of `System.Diagnostics.DiagnosticSource` is not collected. See [the meters of a
  plugin](docs/development/plugin-authoring.md#user-interface-diagnostics-and-telemetry) and [plugin
  meters](docs/operations/observability.md#plugin-meters).
- The alert rule `PluginPoolRestarting` in `deploy/observability/prometheus/alerts.yml` fires, as a warning, when
  `reeve_pool_restarts_total` rose by 3 or more in 15 minutes on one replica: the pool fails to start, or a plugin
  crashes or hangs it. See [what to alert on](docs/operations/observability.md#what-to-alert-on).

### Changed

- The message of `InvalidCameraMediaOriginException` no longer carries the declared origin's base address: "Media path
  '…' is not a rooted path within the declared origin." and "Media path '…' resolves outside the declared origin."
- The warnings about resolving an installed plugin's assembly, such as "Part 1: could not resolve DB-pinned installed
  version", are written under the log category `Reeve.Infrastructure.Plugins.InstalledAssemblyPaths` instead of
  `Reeve.Infrastructure.Plugins.PluginInstanceManager`.
- The 1 MiB manifest cap and its refusal `manifest_too_large`, which 1.2.0 applied to a manifest downloaded from GitHub
  or GitLab, now apply to every repository kind. An install or update refuses a manifest over it before it is parsed,
  the syncs skip such a release, the OCI client reads the config blob only up to the cap, and so does the client of a
  widget repository.
- `Plugins:CacheMaxEntries` also limits the cache of each open scope of a type, each with the full limit.
- A reload judges its target before it stops the running instance: the version floor at the target version, the
  manifest's selection of the build and the pool's verification of the build against the manifest's declaration. A
  start or a reload refused by the floor under `Enforce` carries a reason that starts with `incompatible_host_version`,
  and an install whose activation meets it answers that the host needs an upgrade, not that a restart is required. A
  refused reload leaves the instance running and answering, answers 409 with the refusal's reason and records the
  refusal at the target version. A refusal of the floor is audited as `plugin.compatibility.blocked` and of the
  verification as `plugin.load.rejected`. Under `Repositories:CompatibilityEnforcement = Warn` a reload above the
  plugin's floor runs, as a start does, and is audited as `plugin.compatibility.warned`. The metadata checks of the
  reload's former preflight (the manifest's capabilities against the code, the factory's type id against the manifest)
  run in `reeve-plugindev validate`. See [a reload judges its target before it stops the running
  instance](docs/architecture/plugins.md#a-reload-judges-its-target-before-it-stops-the-running-instance).
- A plugin build that uses a type of a host-shared assembly the host does not provide is refused with
  `preflight_host_type_missing` naming each type, as in 1.2.0, where the backend's pre-flight of a reload ran the check.
  The pool now runs it when it describes an assembly, which is the first use of a type on each pool process, and the
  install does not run it on any road, so such a build installs and its instances fault when they start; an update of a
  plugin with a workload halts its roll at the first turn instead. `reeve-plugindev validate`
  runs the same check before a build is installed. The check reads the build's type references, so a nested type of a
  host type that exists is not seen, nor is a member the host removed from a type that still exists, or a host type
  that only a second assembly of the artifact names; the runtime names each at first use. The pool names a file that
  cannot be loaded by its file name and an assembly by its simple name, never by a directory of the server.
- A hot install or update whose activation succeeded reads *Requires restart* only when the alert subscribers of the
  plugin answered after restart, also on a first install. The reason reads "Version X is registered, but some of its
  parts load only after a restart. (alert subscribers after restart: <reason>)" and names no kind of part that loads at
  boot, because the backend registers a native plugin's workflow blocks, triggers and alert subscribers from its
  declaration.
- The log category `Reeve.Infrastructure.Plugins.PluginLoader` is renamed
  `Reeve.Infrastructure.Plugins.InstalledPluginFiles`, with the class it names.
- An install or update of a native plugin can read *Rejected* with the refusal's text when the build is refused (it
  differs from its declaration, the assembly does not load, the manifest names no build). A native start or reload
  that fails can read no install outcome and stay the instance's health, as a WASM start does; before, it read
  *Requires restart*. A start or reload that finds the pool lost, or whose verification describe overran its budget,
  can read *Requires restart*. A reload the judgement refuses before the stop leaves the old copy running; when the
  judgement could not reach a pool, the old copy is stopped and the new copy's start verifies the build again, so a
  refusal then leaves no copy running. See [an install reports one blocked
  outcome](docs/architecture/plugins.md#an-install-reports-why-its-version-is-not-offered).
- A native plugin's calls through its vended HTTP client export no trace span and have no entry in the plugin call log:
  each call is a line of the binding's log that ends with "(reported by the plugin process)". The runtime metrics the
  backend exports describe the backend process, not plugin code, and the pool's memory is visible only as the
  container's.
- The pool's standard output and error, a plugin's `Console.WriteLine` included, are logged by the backend at
  Information as `Pool default: <line>`.
- `OAuthRefreshContext` and `OAuthClientTokenSet` print `***` for `ClientSecret`, `AccessToken` and a set
  `RefreshToken` in `ToString()`.

### Changed

- `PluginPermissionDeniedException` exposes the optional `detail` it was constructed with as `Detail`.

### Removed

- The `reeve_plugin_alc_unloading` and `reeve_plugin_alc_retained_total` instruments of the
  `Reeve.Infrastructure.Plugins` meter. The backend holds no load context and so no unload to count.
- The `plugin.preflight.failed` audit action and the 422 answer of the reload route with its
  `PreflightValidationFailure` body. A refused reload answers 409 with the refusal's reason.

### Fixed

- A plugin roll halted on a build the pool refuses says what Retry does (it acknowledges the refusal, and the roll can
  then end with the refused version pinned) and names Give up and then an install of the version the type had before.
  Its give-up text names the replicas and the codes that refused the build, and the give-up text of any other halt says
  which replicas report the new version and promises no move of the others. The three refusals that told an operator to
  wait for a running update to finish say what to do when its roll is halted, and that the update has to end after that.
- `CatchUpAsync` on a replica that does not own the instance waits until the plugin has applied the observations the
  owner had assigned. It compared the position the reader had read with the owner's high water, so it could answer
  while read frames were still queued for delivery, most likely when each delivery is slow, as a round trip to a plugin
  in a pool is. A frame the plugin threw on or that was skipped for a changed plugin load makes the answer incomplete,
  and so does a wait that ended at its timeout, a poll that failed, or a restore that left the plugin at a checkpoint
  before the owner's position. A handover whose plugin threw on a frame of its drain is reported incomplete; before, a
  failure among the last frames of the drain could leave the handover reported complete.
- A refused outbound connection of a subject that is no plugin instance raises its `egress.denied` alert. A workflow
  block or alert subscriber of a plugin type, the config flow of a new instance, a WASM trigger and the OAuth token
  exchange of a config flow were recorded against an id that is no row of
  `plugin_instances`, so the alert's insert violated its foreign key and the alert was lost. Their blocked-egress rows
  and alerts now name the plugin type and no instance, with one alert per plugin type, host and port, which the type's
  next allowed call to them clears.
- An observation that completes just as an idle session writer starts waiting is appended to the stream at once. Before,
  the writer could miss the wake-up and hold the observation until its next heartbeat, up to one heartbeat interval
  (1 s by default) later.
- A build without `-p:Version` stamps `Reeve.Adapters.Protocol` and the other adapter protocol libraries with the
  platform's version. Before, they were 1.0.0, and a plugin compiled against a newer protocol package could not bind its
  protocol assembly in such a build; the compose build, the end-to-end image and the plugin tool built from the
  repository were affected, a release build was not.
- `reeve-plugindev` writes the text of a failure to standard error before it exits, for every command. Before, it went
  through an asynchronous logger on standard output and was lost in about half of the runs on a loaded machine, so the
  tool exited 1 and said nothing. Log lines of every level are now on standard error too; the verdicts and reports a
  caller reads stay on standard output. A help request (`--help`, `-h` or `help` alone after a known command or after
  the first argument of `deploy` or `observe`) prints the usage and exits 0, where `validate --help` exited 1, and a
  missing required argument prints one line and the usage with no stack trace and exits 1.

## [1.3.0-alpha.1] - 2026-12-05

A prerelease for testing and for plugin authors who repack a native plugin before 1.3.0. It is not meant for
production: what it introduces can still change before 1.3.0.

- This build carries what the [Unreleased section at its tag](https://github.com/reeve-iot/reeve/blob/v1.3.0-alpha.1/CHANGELOG.md#unreleased)
  lists.
- **Breaking:** every native plugin type runs in the default pool, a `Reeve.PluginHost` process beside the backend,
  and the backend registers it from the `declared` section of its `reeve-plugin.json`. A native plugin without the
  section is refused. Repack a native plugin with `reeve-plugindev pack` from `Reeve.PluginDev` 1.3.0-alpha.1 against
  the SDK packages of the same version; see [the declaration](docs/development/plugin-authoring.md#the-declaration).
- A prerelease sorts below its release, so this build does not meet a `minBackendVersion` of `1.3.0`. A plugin to be
  tested on this build declares `1.3.0-alpha.1` or lower.
- `ReeveRollFrom` is 1.1.0, as in 1.2.0. The host roll harness has not run for this window; use this prerelease on a
  test installation.

## [1.2.0] - 2026-12-01

Upgrading from 1.1.0:

- The upgrade rolls replica by replica. `ReeveRollFrom` is 1.1.0 and the release adds no database migration. Going
  back to 1.1.0 rolls too.
- The host roll harness has not run for this window.
- **Plugins first:** before upgrading the host, update every plugin that uses the host's MQTT client (Zigbee2MQTT,
  Home Assistant MQTT discovery, Frigate detections) or `IPluginRoutes` to a release built against this SDK, and
  rebuild Python WebAssembly modules with this SDK. The new host refuses the older builds at start (see Removed). While
  the fleet is mixed, such a plugin keeps running only on the 1.1.0 replicas.
- **Compose:** the pinned TimescaleDB image moves from 2.32.1 to 2.32.2. After a backup, bring the extension to the
  image's version with `ALTER EXTENSION timescaledb UPDATE;`
  ([upgrading](docs/operations/upgrading.md)).

### Added

- Plugin workloads can declare the `SETUID` and `SETGID` capabilities together with `privileges.runAsRoot`
  (Reeve.Workloads 1.4.0). A workload that starts as root, for example to run `bluetoothd`, can then run its other
  processes as an unprivileged user. The consent screen lists each one with what the operator grants: the workload's
  root process can switch to any user or group ID, which without a user namespace are the node's own. Adding either
  in an update needs consent again. `schemas/deployment.schema.json`, and with it the plugin dev tool's deploy
  validation, refuses them without `runAsRoot: true`, as the parser does. A Kubernetes namespace that enforces the
  `restricted` Pod Security Standard refuses them; `baseline` allows them.
- Pre-flight refuses a plugin build that uses a type of a host-shared assembly the host does not provide, with
  `preflight_host_type_missing` naming each type, instead of letting it fail with a `TypeLoadException` at first use.

### Changed

- **Breaking for plugins:** a plugin workflow block must be an action block, with fixed input and output ports and one
  execution from inputs to outputs. A native or WASM block that declares sub-canvases, declared or dynamic outputs,
  generic ports, ports resolved through another workflow, suspension (`CanSuspend`) or an `Expression<T>` or
  scope-variable port is no longer registered: it is absent from the palette and from every run, and the replica logs
  why. The plugin's other blocks and types load as before. Inside a run a plugin block's sub-canvas executor and
  expression evaluator refuse. Branches, loops, Try/Catch, waits and sub-workflows stay built-in blocks.
- The WebAssembly plugin lane is documented as experimental: a release may extend it, change its ABI incompatibly or
  remove it.

### Removed

- The host has no MQTT client. `IMqttEgress` and the `Reeve.PluginAbstractions.Mqtt` namespace are gone from the
  plugin SDK, and `MqttExtensions` and `AdapterEnvelope` from `Reeve.Adapters.Protocol`, which no longer depends on
  MQTTnet. A plugin that talks to a broker opens its own connection. `mqtt.outbound` is still accepted in a manifest,
  with its host list, and grants nothing, so existing grants keep reading. Update Zigbee2MQTT, Home Assistant MQTT
  discovery and Frigate detections to the releases that carry their own client before upgrading the host: an older
  release is refused at start with `preflight_host_type_missing`.
- The WebAssembly lane has no MQTT. The `mqtt-subscriber` and `device-driver` kinds and the `mqtt-publish` import
  are gone from the WIT contract and from the Rust, Go and Python guest SDKs. The host refuses a module that reports
  either kind with `removed_kind`, and a module that imports `mqtt_publish` fails to load. Every Python module built
  with an earlier SDK imports it, so rebuild Python modules with this SDK. The ABI stays at 1.0.0, as the lane is
  experimental and a new major would stop every module from loading. A plugin that talks to a broker is a native
  plugin. A WASM `http-endpoint` can still report devices through `device-emit-*`.
- **Breaking (plugin SDK):** `IPluginRoutes`, `IPluginRouteBuilder` and `PluginRouteOptions` are gone from
  Reeve.PluginAbstractions, and the host no longer serves `api/plugin/{instanceId}/…`. A plugin serves HTTP through
  `IHttpEndpointPlugin` under `api/plugins/{pluginTypeId}/…` with the `http.endpoints` permission. A plugin built
  against an earlier SDK that implements `IPluginRoutes` is refused at start with `preflight_host_type_missing`.

### Fixed

- `Reeve.Adapters.Protocol`: an adapter published with NativeAOT or trimming can now send a `byte`, `sbyte`, `short`,
  `ushort`, `uint`, `ulong`, `Int128`, `UInt128` or `Half` in telemetry or discovered-device metadata. Before,
  publishing such a value threw `NotSupportedException`, so an adapter had to widen it to `int`, `long` or `double`
  first. Each is written as a plain JSON number that reads back to the same value, with or without reflection. The
  package remains `IsAotCompatible` and builds without trim or AOT warnings.
- The status report stops listing a plugin instance as faulted for a slow start ("The start has not completed after
  30 s.") as soon as that start ends. Before, the entry was cleared a moment later, so a report read in between still
  showed a start that had already finished.

## [1.1.0] - 2026-12-01

Upgrading from 1.0.1:

- The upgrade rolls replica by replica. `ReeveRollFrom` is 1.0.1, and neither the host nor the libraries it moves to
  (Reeve.Cluster 1.1.0, ReeveWorkflow 1.2.0, Reeve.Workloads 1.3.0, Reeve.EntityFrameworkCore.AdvisoryLocks 1.1.0)
  add a database migration.
- On a multi-replica fleet, roll it out with `Cluster:Redis:AcceptUnauthenticatedAsks=true`, because 1.0.1 does not
  sign the requests replicas send each other, then roll out again with the flag off (details below).
- The host roll harness has not run for this window.
- Going back to 1.0.1 also rolls while the version floor stays at 1.0.1. Turn `AcceptUnauthenticatedAsks` on again on
  the 1.1.0 replicas first, and expect every plugin workload to be re-applied once more, since 1.0.1 hashes its spec
  without the new security baseline.

- **Compose:** run `./scripts/bootstrap-secrets.sh` once before `docker compose up`. It adds `secrets/redis-password`,
  which Redis now requires; without the file Compose refuses to start the stack.
- **Helm:** the built-in Redis now has a password. With no `redis.builtin.passwordSource` the chart generates one and
  keeps it in `<fullname>-redis`; the first upgrade restarts Redis and the backend with it, so signed-in sessions survive
  but clients reconnect. Under `argocd.enabled` the render refuses until `redis.builtin.passwordSource` names a Secret
  created out of band (the message gives the commands). `redis.builtin.allowNoPassword: true` keeps the old behaviour.
- **Requests between replicas** are authenticated (Reeve.Cluster 1.1.0), and a serving host refuses to start without
  `Cluster:Redis:AskAuthenticationKey`, a secret of at least 32 bytes shared by every replica. Compose: run
  `./scripts/bootstrap-secrets.sh` again; it adds `secrets/cluster-ask-key`. Helm: the chart generates the key into
  `<fullname>-cluster-ask` unless `cluster.ask.keySource` names one; under `argocd.enabled` the render refuses until it
  does (the message gives the commands). On a running multi-replica fleet, roll this release out with
  `Cluster:Redis:AcceptUnauthenticatedAsks=true` (Compose `CLUSTER_ACCEPT_UNAUTHENTICATED_ASKS=true`, Helm
  `cluster.ask.acceptUnauthenticated=true`), because the previous release does not sign its requests; once every
  replica runs it, roll out again with the flag off. A single replica or a full stop needs only the key.
  `Cluster:Redis:AllowNoAskAuthenticationKey=true` (Helm `cluster.ask.allowNoKey`) keeps the relay unauthenticated.
  Rotating the key with `Cluster:Redis:AskAuthenticationPreviousKey` is described in
  [configuration](docs/operations/configuration.md#authenticating-requests-between-replicas).
- **Plugins:** a manifest whose deployment parameter declares a secret reference (`ref:`) or ciphertext (`enc:`) as its
  default is now refused as `invalid_manifest`.
- **Plugin workloads** (Reeve.Workloads 1.3.0): every workload is re-applied once after the upgrade, so Docker containers
  are recreated and Kubernetes pods roll. A Docker workload whose plugin did not get `runAsRoot` consent never runs as
  root: an image that runs as root starts as `65532:65532`, and an image whose `USER` is a name rather than a numeric UID
  is refused. Containers run with `no-new-privileges`. An air-gapped Docker host must load
  `busybox:1.37.0@sha256:a7dbc319b1438115a207e11930dc4bb3e643dcb3ec0bdd694bb36cd8fad289ec`, which now sets volume
  ownership for `fsGroup`.

### Fixed

- A replica that finishes the database initializer now releases the boot lock before it closes the lock's connection.
  The server dropped the lock only once the session's backend had exited, so a waiting replica could find it still
  held and wait another 2 s.
- The first-run wizard asks again every 5 s while the demo-content check says no, so the demo card enables once the
  simulator is healthy again instead of staying disabled until the step is reopened.
- The backend image build retries the apt steps of its runtime stage when a mirror fails for a moment.
- A workload observation delivery that was waiting behind a checkpoint restore can no longer reach the plugin after
  the restore. The restore released the delivery gate before it discarded the pending deliveries, so a delivery the
  restored state already held could land on top of it.

### Security

- A workload parameter default can no longer name a secret. The host resolved a `ref:` default from the operator's
  secret provider like an operator's own reference, so a plugin release could pick a secret (the host's JWT signing key,
  under the shipped provider overlay) and receive it in its container's environment. An automatic update that would
  change a workload's secret bindings is now refused instead of applied without the `secrets.bind` check.
- The helper expression preview, and creating or editing an expression-derived helper, refuse an expression that names a
  device hidden from its author. Holding `helpers.manage` no longer reads the live state of devices hidden from the user.
- Two users saving the same webhook id at the same moment can no longer both claim it: the claim is checked again under a
  cluster-wide lock inside the write's transaction.
- Requests replicas send each other over the Redis relay carry the time they were issued and open once per replica, so a
  sealed request captured from Redis (a device command, a fabric removal, a restart) cannot be replayed.
- Redis requires a password in the Compose stack and in the Helm chart's built-in Redis.
- Requests replicas send each other over the cluster library's `Ask` relay carry an HMAC-SHA256 under a key every
  replica shares (`Cluster:Redis:AskAuthenticationKey`). Before, anyone who could write to Redis could make a replica
  run any `Ask` handler and forge the answer or decline its caller returned; Reeve's own requests were sealed, but the
  library's outcomes and handler slots were not. A request that does not verify, is more than 30 s old or was seen
  before is ignored. The key is required by default: Compose and the chart supply one, and a host without it refuses
  to start unless `Cluster:Redis:AllowNoAskAuthenticationKey` is set.
- The web app and Matter bridge pods no longer mount the backend ServiceAccount's token, and the chart refuses to bind
  the workloads Role to the namespace's `default` ServiceAccount, which plugin workload pods run under.
- The shared libraries move to their audited releases: Reeve.EntityFrameworkCore.AdvisoryLocks 1.1.0, Reeve.Cluster
  1.1.0, Reeve.Workloads 1.3.0 and ReeveWorkflow 1.2.0 (with `@reeve-iot/workflow-*` 1.2.0 in the web app and
  `ReeveWorkflow.Abstractions` 1.2.0 in the plugin template). Among their fixes:
  - a parked workflow run checks the scripting permission again before it resumes;
  - expressions and node outputs are bounded in size;
  - a sub-workflow owned by another user can no longer be resolved by its id;
  - debug sessions are looked up per owner;
  - workload containers are hardened as described under Upgrading.
- A native plugin's signature now covers every file of its build: the entry assembly, its third-party assemblies,
  `.deps.json` and the native libraries of every runtime identifier. Before, only the entry assembly was signed, so
  whoever could publish to a plugin's repository could swap a dependency under a valid signature. A build that holds
  more than its entry and is signed over the entry alone now reads `Unsigned` (`signature_entry_only`); re-pack it with
  `reeve-plugindev pack` or sign the build directory with `tools/sign-plugin.sh`. A single-file build keeps verifying
  under its existing signature.
- `Plugins:RequireSignatureWasm` verifies a WASM module at registration against the installation's repository pin and
  the trusted, non-revoked keys. It used to trust a `publicKey` named in the module's own manifest, so a revoked key
  kept loading and a correctly signed module without that field was refused.
- Camera snapshots, event clips and streams pass on the upstream's Content-Type only when it is an image (snapshots)
  or video (clips and streams) type; anything else goes out as `application/octet-stream`. The responses carry a
  sandboxing Content-Security-Policy, so a camera or recorder that answers HTML or JavaScript cannot run script on the
  Reeve origin.
- A step-up through an identity provider no longer mints a token for an account that owns a second factor, unless that
  provider has `SkipTwoFactor` set and so stands in for the factor at sign-in too.
- A password sign-in on an account that still owes its bootstrap password rotation asks for the account's second factor
  first, and the new password is held to the password policy.
- Claiming a webhook id that no trigger holds deletes the invocation history recorded for its previous owner, so it is
  never listed or replayed by the next owner.
- Every GitHub Action in the workflows is pinned to a commit, and Renovate keeps the pins current. The Matter bridge
  image pins its Node base image by digest, installs `cmake-js` and `node-addon-api` from the lockfile and refuses a
  libdatachannel tag that does not resolve to its pinned commit.
- A plugin request to an IPv6 address literal, such as `http://[::1%251]/`, is now judged by its address on a host
  without IPv6. Before, the backend looked the literal up as a name, found nothing and refused it as unresolvable,
  even when the operator had allowlisted the address.

## [1.0.1] - 2026-11-29

Upgrading from 1.0.0:

- The upgrade rolls replica by replica. `ReeveRollFrom` is 1.0.0, and the release has no database migration.
- The host roll harness has not run for this window. Nothing since 1.0.0 changes the database schema, the messages
  between replicas or the bus channels.
- 1.0.0 serves only beside its own build. A 1.0.0 pod that restarts during the roll refuses to start (exit 76) until
  the roll replaces it.
- Going back to 1.0.0 is a [full stop](https://github.com/reeve-iot/reeve/blob/v1.0.1/docs/operations/upgrading.md#the-full-stop):
  stop every 1.0.1 replica before a 1.0.0 one starts. No restore is needed, because 1.0.1 leaves the version floor at
  1.0.0.
- A workload sidecar gets the reconnect fix below once it is rebuilt on `Reeve.Adapters.Protocol` 1.0.1 or
  `@reeve-iot/workload-client` 1.0.1.

### Added

- Images for linux/arm64 alongside linux/amd64 for the backend, the web app and the Matter bridge, and WebAssembly
  plugins on arm64.

### Changed

- A blueprint whose input default does not fit the input's selector is now refused, and the error names the input.
  A repository sync that meets one fails as a whole and keeps the repository's catalogue as it was, and installing,
  updating or repairing such a blueprint is refused. Before, it was accepted.

### Fixed

- Installing a blueprint with an input that has a default no longer puts the placeholder text, such as `{{input.on}}`,
  into the generated workflow. An input left unbound now takes its declared default, and a required on/off input without
  a default starts switched off so you can install straight away.
- A widget whose bundle files do not match the `checksum` in its manifest is now marked tampered at the next repository
  sync and cannot be installed or updated, as the documentation already said. Before, the checksum was required but
  never checked.
- A device history request for one metric now filters with a plain equality on the metric name, so PostgreSQL can
  use its index.
- A workload sidecar's reconnect backoff now starts again from the first step each time the backend starts, restarts,
  reloads or reconfigures its plugin instance. Before, a few restarts in quick succession pushed the reconnect delay of
  the session client in `Reeve.Adapters.Protocol` and `@reeve-iot/workload-client` up to 30 s, and the plugin's devices
  stayed offline that long. The backend now sends the session a CLOSE frame before it closes it for a reload, and the
  session client resets its backoff on a CLOSE frame. After a plain start the sidecar reconnects within half a second
  by default. After a restart or reload, the backend declines reconnects until the reload is done, and those declines
  climb the backoff again, but only for that one reload. A dropped connection or a refused handshake backs off as
  before, and a sidecar built on an older SDK keeps the old behaviour until it updates.

### Security

- WebAssembly plugins now run on Extism 1.41.0 with Wasmtime 49.0.2, in place of Extism 1.13.0 with Wasmtime 37,
  which has published vulnerabilities. The build downloads the runtime library from the Extism release and refuses
  it unless its SHA-256 matches the pinned one.
- Updated npm dependencies with published advisories in the web app, the Matter bridge and the Node workload client:
  `ws`, `vite`, `@babel/core` and `ip-address`.
- A line break in a value from a request, such as a route id, a request field or the request path, is written as `\r` or
  `\n` in the log, so it can no longer start a forged log line. The cluster library moves to Reeve.Cluster 1.0.2, which
  does the same for the keys a caller passes to it, and the workflow packages move to ReeveWorkflow 1.1.2, whose HTTP
  client no longer takes quadratic time on a base URL with many slashes.
- The Matter bridge and the Node workload client trim the trailing slashes of the backend URL in one pass; the regular
  expression they used took quadratic time on a URL with many slashes. A custom widget's log message can no longer
  steer the browser console's format string.

## [1.0.0] - 2026-11-28

First public release.

### Added

- The Reeve backend: an ASP.NET Core service with a canonical device model of twenty-one device types, logical devices
  that merge several integrations' views of one physical device, scenes, helpers, blueprints, energy tracking, an audit
  trail, role-based access with per-user and per-device overrides, local passwords, OpenID Connect, TOTP and WebAuthn,
  and revocable access tokens.
- A visual workflow editor with typed ports, sub-canvases, versioning, an expression language, error policies, durable
  wait blocks and a C# scripting block, with triggers for state changes, schedules, sun events, device events, inbound
  webhooks and geofences.
- The web application, a React single-page app served by nginx.
- The Android companion app with Device Controls, Quick Settings scene tiles, widgets, push notifications and
  consent-gated presence reporting, published as an APK on the GitHub release.
- The plugin system: native plugins loaded by the plugin host and plugins that run as workloads in their own sidecars,
  with declared permissions, device types and outbound hosts that the operator grants, signed releases, and plugin
  repositories and an index that operators can add.
- The plugin SDK as packages on nuget.org: Reeve.Contracts, Reeve.PluginAbstractions, Reeve.PluginAuthoring,
  Reeve.Discovery.Contracts, Reeve.Ble.Decoding, Reeve.Adapters.Protocol, Reeve.Adapters.Protocol.MockGateway and
  Reeve.MatterBridge.Protocol, together with the Reeve.PluginDev development tool, a plugin template and an example
  plugin.
- WASM plugin SDKs for Go, Python and Rust, the `@reeve-iot/workload-client` package on npm for Node.js workloads, and
  the WIT world published as an OCI artifact at `ghcr.io/reeve-iot/reeve-wit`.
  The WASM plugin ABI has its own version, `reeve:plugin@1.0.0`, which starts at 1.0.0; the host loads only ABI major 1.
- The Matter bridge, which publishes Reeve devices to Apple Home, Google Home, Alexa, Home Assistant and other Matter
  controllers over the local network.
- Camera support with video proxied through the backend and an optional WebRTC media plane.
- A Helm chart at `oci://ghcr.io/reeve-iot/charts/reeve` with multi-replica backends, plugin workloads that can run
  as DaemonSets for hardware-bound adapters, lease-based unit ownership in PostgreSQL, Redis-backed real-time fan-out,
  Prometheus metrics, OpenTelemetry traces and Grafana dashboards.
- A Docker Compose stack with a bootstrap script for secrets, a demo configuration with a seeded household, and an
  overlay for running workloads on the host's Docker.
- Container images `ghcr.io/reeve-iot/reeve-backend`, `ghcr.io/reeve-iot/reeve-frontend` and
  `ghcr.io/reeve-iot/reeve-matter-bridge` for linux/amd64.

[Unreleased]: https://github.com/reeve-iot/reeve/compare/v1.1.0...HEAD
[1.1.0]: https://github.com/reeve-iot/reeve/compare/v1.0.1...v1.1.0
[1.0.1]: https://github.com/reeve-iot/reeve/compare/v1.0.0...v1.0.1
[1.0.0]: https://github.com/reeve-iot/reeve/releases/tag/v1.0.0
