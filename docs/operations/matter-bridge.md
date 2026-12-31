# Matter bridge

The Matter bridge brings Reeve's devices to Apple Home, Google Home, Amazon Alexa and Home Assistant, and to
their voice assistants when you have the [hub](#hub-requirements) they need. You commission the bridge once
per ecosystem, and from then on the ecosystem controls the devices over your LAN. That takes no Reeve cloud, no
OAuth fulfilment for each vendor and no public HTTPS endpoint.

The bridge can expose 22 of Reeve's 25 canonical device types, and a Coordinator as well when you opt it in.
EvCharger and Unknown stay in Reeve, and an appliance is exposed when it is a washer, dryer or dishwasher.
You decide what is exported: a device is bridged only when it is marked exported on the Devices tab, and a
scene only when it is marked exported in the Scenes section of the same page.

The bridge is the controller-facing side. The inbound Matter adapter is the other direction, joining
other people's Matter devices to Reeve; see [Matter controller](../reference/matter-controller.md). How the
bridge works inside is in [the Matter bridge reference](../reference/matter-bridge.md).

## How it fits together

```text
+-----------+   exposure, state  (WebSocket       +------------------+   Matter over IP (UDP/TCP 5540, mDNS 5353, IPv6)
|  Reeve    | --------------------------------->  |  matter-bridge   | <---- Apple Home, Google Home,
|  backend  |   workload gateway session)         |  sidecar         |       Amazon Alexa, Home Assistant
|           | <---------------------------------  |  (matter.js      |       (each ecosystem is its own fabric)
+-----------+   commands, scene activations       |   ServerNode)    |
                                                  +------------------+
```

- **The sidecar** is a Node.js service built on matter.js (`services/matter-bridge/`, published as the
  `matter-bridge` image). It is one Matter node: root endpoint 0, one Aggregator endpoint and one Bridged
  Node endpoint per exposed device. It re-exposes Reeve devices as Matter cluster attributes and forwards
  Matter-originated commands back as canonical intents. It holds no database client; it talks to the
  backend only over the workload gateway's WebSocket session, never over the MQTT broker.
- **The backend integration** owns the configuration, the exposure feed, the live-state feed, inbound
  command routing, commissioning and fabric control, and the single-owner link across replicas.

Each ecosystem joins as its own fabric. The fabric and credential state lives on a writable volume at
`/data/matter-bridge`; **losing that volume means re-commissioning every ecosystem**.

## Requirements

- An account with the `integrations.manage` permission. `integrations.view` shows the bridge read-only, without the
  pairing code and QR payload.
- The `matter-pairing` switch on to change the bridge's configuration or identity, open a commissioning window, remove a
  fabric or rotate the code, and the `workload-operations` switch on to deploy, stop, start, update or remove the bridge
  ([capability switches](managed-configuration.md#capability-switches)).
- The bridge deployed as a Reeve application ([Deploying it](#deploying-it)) on a LAN-reachable host; an installation runs
  one.
- **IPv6 on the LAN segment** and **mDNS on one layer-2 segment** between the bridge and every controller.
  Matter over IP needs a usable non-loopback IPv6 address on the interface the bridge advertises
  (link-local with a scope id counts). The sidecar checks this at start and exits non-zero without one.
- Per ecosystem, the hub needed for remote access and voice (see [Hub requirements](#hub-requirements)).
  Control on the same network needs only the controller app.

The published image is available for linux/amd64 and linux/arm64, runs `node dist/main.js` as the non-root
`node` user and has a read-only root filesystem with a writable `/tmp`.

## Deploying it

The bridge is a Reeve [application](../architecture/applications.md): the backend deploys it through its workload
provider (Docker, Kubernetes or Manual), the same way it runs a plugin's workloads. One installation runs at most one
bridge.

While it is not deployed, **Admin, Matter Bridge, Overview** opens with its settings. **Review deployment** shows
what the bridge needs from the host, and **Deploy the bridge** deploys exactly that; it needs `workloads.approve`.
The bridge uses the host network, so the deploy also needs the `privileged-install` switch on. Once it is deployed,
the same card stops, starts and removes it and edits its settings; a change that needs more than the bridge was
deployed with asks for `workloads.approve` again. The other Matter Bridge tabs say when it is not deployed.

The same steps are available from the API: `POST api/applications/types/matter-bridge/preview`, then
`POST api/applications/types/matter-bridge/deploy` with the requirements fingerprint the preview returned. Its
settings are edited with `PUT api/workloads/{id}/parameters` on its workload.

The bridge commissions over IP and multicast name resolution, so it needs no Bluetooth adapter and no device mounts.
What it does need is an identity on the controllers' own LAN segment: multicast plus a usable IPv6 address on the
advertised interface. That is why it runs on the host network, or on an operator network named in `lanNetwork`.

The backend fills in the gateway URL, the workload token and the spec hash; nothing has to be provisioned by hand. The
parameters are:

| Parameter | Default | What it is |
|---|---|---|
| `security.runAsUser`, `security.fsGroup` | `2000` | The user the bridge runs as and the group that owns its fabric volume. Required, and yours to choose |
| `security.readOnlyRootFilesystem` | `true` | Keeps the root filesystem read-only; `/tmp` is a 64 MiB in-memory scratch directory |
| `lanNetwork` | unset | An operator network to attach the bridge to instead of the host network. Set `network.mode` to `operatorNetwork` and pick the network here; filled under any other network mode it is not applied, and the workload panel and the preflight report the degradation |
| `networkInterface` | unset | The LAN interface to advertise on. Set it on a multi-homed host; unset, the bridge picks one, which may be the wrong one there |
| `deviceName` | `Reeve Bridge` | The name controllers show |
| `vendorId`, `productId` | `0xFFF1`, `0x8001` | The attestation identity; see [production attestation](#production-attestation) |
| `mediaPort` | `5541` | The UDP port of camera media |
| `healthPort` | `8090` | The TCP port of the health endpoint. On the host network it must be free on the host, where the backend may hold 8080 and 8081 |
| `backendUrl` | unset | The backend's HTTP origin, no trailing slash. Needed only for camera media: without it the camera media path refuses and everything else works |
| `logLevel` | `notice` | `debug`, `info`, `notice`, `warn` or `error` |
| `logFormat` | `plain` | `plain` or `ansi` |

The fabric and credential state lives on the workload's `fabric` volume at `/data/matter-bridge`, which is also
`HOME`. Removing the application keeps the volume unless `purgeData=true` is given. The image is the
`matter-bridge` product image of the running Reeve version; pin it by digest as described in
[workloads configuration](workloads-configuration.md#settings).

### Deploying the bridge again with its pairings

When the volume of a removed bridge is still kept, the settings on the Overview tab ask what to do with it.
**Restore previous data** runs the new bridge on that volume, so the controllers stay paired. **Start fresh** gives it
a new, empty volume and every controller has to be paired again; the old volume stays kept. The choice exists only
while the bridge is not deployed. After **Start fresh**, remove the bridge and deploy it again to restore the old
volume.

With several kept volumes, each shows its name and since when it is kept, which is when its bridge was removed or
adopted. Pick the one from the bridge your controllers were paired with.

The volume is offered once the removed bridge's workload is torn down. A failed restore never creates an empty volume:

- When Reeve cannot take the volume, for example because it was purged meanwhile or belongs to another workload provider,
  the bridge is not deployed.
- When the volume was deleted outside Reeve, the bridge is deployed and its workload fails with a message that names the
  volume. Remove the bridge and deploy it with **Start fresh**.

The API takes the choice as the parameter `existingClaim.fabric`, with the `resourceName` that
`GET api/workloads/retained-volumes?pluginTypeId=matter-bridge` lists, in both the preview and the deploy.

### Updating the bridge

The bridge keeps the deployment manifest it was deployed with: its parameters, environment, ports and requirements.
Its image follows the running Reeve version (see above). When a Reeve upgrade ships another version of the manifest,
the deployment card says so and offers **Review the update**. The review shows the settings of the new version, filled
in with the ones the bridge runs with, and then what the new version needs; **Update** consents to that and starts the
update. Reeve applies the new version, waits for the bridge to report healthy, and goes back to the previous version
when it does not. **Watch** shows the update's progress and stays open until you close it, so the outcome of an update
that ends meanwhile is still shown. Until the new version is committed, **Abandon update** stops the update and
restores the previous version. Past that point the previous version cannot be restored: the button is gone, and
only when the update then stalls does **End without rollback** appear, which ends it and leaves the bridge on the
new version. The bridge is neither stopped nor removed while the update runs. The fabric volume is kept
throughout, so the controllers stay paired. A Reeve upgrade that ships the manifest unchanged offers no update.

From the API: `POST api/applications/{id}/update/preview`, then `POST api/applications/{id}/update` with the
requirements fingerprint the preview returned. See [applications](../architecture/applications.md#updating) for the
refusals.

Every other variable of the container, with its default, is in
[the Matter bridge container](#the-matter-bridge-container).

### Ports

| Port | Protocol | Purpose |
|---|---|---|
| 5540 | UDP | Matter operational and commissioning traffic. Alexa requires 5540 |
| 5540 | TCP | The same port over TCP. Required for cameras: WebRTC signalling is a large-payload command that matter.js serves only over TCP. A UDP-only firewall rule commissions and then answers every play button with `InvalidTransportType` |
| 5353 | UDP | mDNS multicast |
| media port (`mediaPort`, 5541) | UDP | Camera media. Every concurrent WebRTC session multiplexes onto this one port, so the firewall rule does not grow with viewers. An ephemeral port fails behind a firewall |
| health port (`healthPort`, 8090) | TCP | The health endpoint. On the host network it is a port of the host, so it stays off the backend's 8080 and 8081 |

Never forward 5540 to the internet.

### Production attestation

The bridge ships the matter.js test attestation chain (vendor id `0xFFF1`). Production material is all or
nothing: `MATTER_VENDOR_ID`, `MATTER_PRODUCT_ID`, `MATTER_DAC_PEM`, `MATTER_PAI_PEM`, `MATTER_CD_DER` and
the DAC private key, changed together and correctly. A partial set falls back to the test chain with a
logged warning. Controllers pin a fabric's vendor identity, so changing it makes every ecosystem
re-commission.

Deployed as a Reeve application, the bridge always runs the test chain, because the application's parameters carry
none of that material. The bridge itself reads the material from those variables, with the DAC key in
`MATTER_DAC_KEY_FILE` or `MATTER_DAC_KEY`, never both. It waits up to 30 seconds for a missing key file and then
refuses to start; an empty file is refused at once.

## Setting it up

### Step 1. Enable the bridge

Open **Admin, Matter Bridge, Overview**, tick **Enable Matter bridge** and fill in the configuration:

| Field | Required | What to enter |
|---|---|---|
| Instance ID | yes | `matter-bridge-1` by default. A label for the bridge in the backend's logs. The sidecar's session is bound to the installation's single bridge integration, not to this label (see [Stricter separation](#stricter-separation)) |
| Vendor ID, Product ID | read only | The Matter attestation identity as the bridge last reported it. It comes from the application's parameters **Vendor ID** (`vendorId`) and **Product ID** (`productId`), written with the `0x` prefix, such as `0xFFF2`: change them under **Admin, Matter Bridge, Overview**, in **Settings** on the **Deployment** card, and choose **Save parameters**. Before the bridge is deployed, the same two fields are among its deployment settings |
| Expose Coordinators by default | no | Off by default. A Coordinator device can also be opted in on the Devices tab |

Save. The **Bridge health** card shows the sidecar link only; a deployed bridge that has never been
commissioned is healthy, awaiting commissioning. The integration status on that card (and in
`GET api/integrations`) of an enabled bridge is `ConfiguredNotChecked`, shown as Configured (not checked),
with no last-successful-check time, because saving the settings does not contact the bridge; a disabled
bridge is Not configured. On a multi-replica backend, saved settings and identity
changes apply on the replica holding the Matter link when that replica has reloaded
them, and at the latest at its 30-second configuration pass.

The page shows two panels. **Readiness checks** are what the backend evaluates, and a fail there gates
discovery: the bridge has an identity to act as, and some backend replica holds the single-owner link.
The **Deployment checklist** lists host and network requirements you verify on the bridge host (IPv6, one
LAN-reachable host, firewall, VLAN and mDNS, fabric backup); these are guidance and never a backend fail,
because a probe from the backend pod reads the wrong network namespace. The sidecar enforces IPv6 on its
own host. The health view asks whether any replica owns the link; an unanswered question is not shown as
"nobody owns the link".

### Step 2. Pick the bridge identity

Open **Admin, Matter Bridge, Setup help, Bridge identity** and choose which account the bridge acts as.
The bridge projects the devices visible to that identity (intersected with the exported flag and the
eligible device types) and runs every inbound Matter command and scene activation as that identity. It
defaults to the primary administrator: the built-in administrator, else the oldest active user. Enabling
the bridge without an identity is refused. A change of identity changes nothing about the bridge's health;
the audit trail records it.

Read the security consequence shown on that screen before you commission; see
[Security model](#security-model-one-identity-every-fabric).

### Step 3. Choose what to expose

Open **Admin, Matter Bridge, Devices**. The list shows every device visible to the bridge identity that is
of an eligible type; toggle **Expose** per device. A Coordinator carries a Coordinator chip and is opted in
per device. After a change, **Resync** re-publishes the exposure snapshot to the sidecar. On a multi-replica
backend the request runs on the replica holding the link; with no live link it fails with a 400. Paired
controllers pick up additions and removals on their own; some ecosystems need a manual "look for new
devices" in their app.

### Step 4. Commission each ecosystem

Open **Admin, Matter Bridge, Ecosystems** and press **Add an ecosystem** to open a commissioning window. The
page shows a QR code, an 11-digit manual pairing code and a countdown (900 s by default). Each window mints
a fresh single-use code; **Rotate code** generates a new one and **Re-open pairing window** opens another
after one expires. Opening and rotating answer only once the bridge reports the new window, so the code
shown always comes from the bridge; the codes are visible only while the window is open.

**Home Assistant.** Settings, Devices and Services, Add Integration, Matter; scan the QR or paste the code.
Commissioning is silent, with no uncertified warning. Home Assistant is its own hub.

**Apple Home.** Home app, Add Accessory, scan the QR. Apple flags an uncertified accessory because of the
test vendor id; tap **Add Anyway** once. Assign rooms. Remote access and Siri need an Apple TV or HomePod.
Apple uses two fabric slots.

**Amazon Alexa.** Alexa app, Devices, +, Add Device, Other, Matter; scan the QR or enter the code. Without a
Matter-capable Echo, Alexa cannot commission the bridge: the Echo is the controller. Alexa takes about 50
bridged devices per bridge.

**Google Home.** Google commissions a test-vendor bridge only when its vendor and product ids are
registered in a free Google Home Developer Console project:

1. In the [Google Home Developer Console](https://console.home.google.com/) create or open a project.
2. Add a Matter integration and register vendor id `0xFFF1` and product id `0x8001`, the defaults of the
   application. If the console assigns another test vendor id, change the application parameter **Vendor ID**
   (`vendorId`): **Admin, Matter Bridge, Overview**, **Settings** on the **Deployment** card, **Save parameters**.
   Write it with the `0x` prefix, such as `0xFFF2`. Changing it means pairing every ecosystem again, so do it before
   pairing the others.
   Once the bridge is running again, the Overview tab shows the number it reports.
3. Commission with a Google account that is a member of that project; test vendor ids are limited to a
   few accounts.
4. Google Home app, +, Set up device, Matter device, scan the QR.
5. Remote access and voice need a Nest hub or speaker.

With certified production attestation the uncertified prompts disappear and the console step is not
needed.

## Hub requirements

| Ecosystem | Hub for remote access and voice | Fabric slots |
|---|---|---|
| Home Assistant | Home Assistant itself (its Matter server) | 1 |
| Apple Home | Apple TV or HomePod | 2 |
| Amazon Alexa | A Matter-capable Echo | 1 |
| Google Home | A Nest hub or speaker | 1 |

The node accepts 254 fabrics (`MATTER_BRIDGE_SUPPORTED_FABRICS`), so all four ecosystems coexist with room
to spare. The limits that matter are per ecosystem: Apple's two slots and Alexa's device count. Fabric
ecosystems are named from the root vendor id when it is known.

## What each device type becomes

Every exposed device becomes a Bridged Node with the clusters its type maps to. Presence and
controllability come from the device's capability descriptor: a capability that is not controllable is
exposed read-only, never dropped. Fields Matter cannot carry ride a manufacturer-specific "Reeve Raw"
cluster that Home Assistant can read and the other ecosystems ignore; see
[Matter vendor clusters](../reference/matter-vendor-clusters.md).

| Reeve device type | Matter rendering | Apple, Google, Alexa | Home Assistant |
|---|---|---|---|
| Switch | Mounted On/Off Control (0x010F) with On/Off Plug-in Unit (0x010A) per gang, shown as a wall switch; per device: On/Off Light or On/Off Plug-in Unit | Google: full. Apple and Alexa show an outlet | full |
| Outlet | On/Off Plug-in Unit (0x010A) per gang; per device: On/Off Light or Mounted On/Off Control | full | full |
| Light | On/Off, brightness, colour and colour temperature | full | full |
| Lock | Door Lock (lock, unlock; on a lock that can pull the latch, Unlock also pulls it and Unbolt only unlocks; jammed reads not fully locked plus an alarm) | full | full |
| Cover | Window Covering (position percent, and tilt percent for a cover with tilt) | full | full |
| Fan | Fan Control (on/off and speed percent) | full | full |
| Climate | Thermostat and temperature | full | full |
| Sensor | Measurement clusters, read-only | full | full |
| SmokeCoDetector, GasDetector | Boolean-state alarm sensor | alarm sensor only | full |
| MediaPlayer | Speaker subset (on/off and volume); transport, title and artist on the raw cluster | on/off and volume only, or nothing | full transport |
| AirPurifier | Matter Air Purifier (on/off, fan mode and speed percent, oscillation, direction, preset) with HEPA and activated carbon filter monitoring (remaining life, change indication, reset) when the purifier reports them, plus a separate sensor endpoint for its readings | controller-dependent | controller-dependent |
| Chime | Matter Chime (installed sounds, selected sound, enabled); PlayChimeSound sets the requested sound (when `chime.sound` is controllable) and then plays it through `chime.command`; an index outside the installed sounds is refused, and a chime without a controllable sound plays its current sound | controller-dependent | controller-dependent |
| Appliance (washer, dryer, dishwasher) | Laundry Washer, Laundry Dryer or Dishwasher with Operational State (start, pause, resume, stop as the appliance declares them, the time left as the countdown), its programmes as modes and its power switch; ovens, cooktops, microwaves and refrigerators are not exposed | controller-dependent | controller-dependent |
| Siren | A switch | a switch, not a siren panel | usable |
| AlarmControlPanel | Arm and disarm through ModeSelect, a triggered Boolean-state, PIN on the raw cluster | sensor only, not a panel | usable |
| Vacuum | RVC run and clean modes, operational state, battery, ServiceArea rooms; `locate` rides Identify | core works; mode names depend on the controller | full |
| Valve, WaterHeater, Humidifier | Core open/close, power, setpoint | core works, extras only in Home Assistant | full |
| SceneController buttons | Momentary Generic Switch; a press triggers the Reeve automation; dial rotation is not forwarded | works | works |
| Reeve scenes | Momentary Generic Switch; a press activates the scene. Only scenes marked exported, and only while enabled | works | works |
| Coordinator | Diagnostic, opt-in per device | minimal | diagnostic |
| Camera | Matter `camera` with WebRTC with the bridge's media module enabled (`REEVE_BACKEND_URL` set), else `snapshot-camera`; state on the raw cluster | see [Cameras](#cameras) | see [Cameras](#cameras) |

Switch, Light, Outlet, Lock, Cover, Fan, Climate and Sensor work in full in every ecosystem of the table.
MediaPlayer, Siren and AlarmControlPanel offer the most in Home Assistant and the part listed above in the
others. If a device behaves differently from this table, or a controller crashes on the raw cluster, please
report it as a bug.

### Switches and outlets

Reeve cannot tell what a switch or an outlet drives. Google Home shows an On/Off Plug-in Unit as an outlet
and merges every On/Off Light in a room into the room's lights, so a wall switch bridged as a light
disappears into them. A Switch therefore defaults to **Wall switch** and an Outlet to a plug; the
controller-only On/Off Light Switch type (0x0103) is never used. If a switch drives a lamp or an appliance,
or an outlet drives a lamp, set the device's export type to **Light**, **Plug** or **Wall switch** on the
Devices tab (stored per device; clearing it restores the default). The default applies only to a device
with no export type set.

The export type is **Auto** by default. Auto exports the kind last applied from the device's **Shows as**
setting: Light as On/Off Light, Outlet (a Switch only) as On/Off Plug-in Unit; a device nobody applied
anything to is a wall switch (Switch) or a plug (Outlet). **Resync** on the Devices page applies Shows as to
every Auto device and rebuilds, and choosing Auto for one device applies it for that device. Changing Shows
as alone does nothing in Matter; the row says "Shows as changed, Resync to export as ..." while one is
waiting. Light, Plug and Wall switch override Auto. Both actions need `integrations.manage`.

**Wall switch** (valid for a Switch and an Outlet) bridges each gang as Mounted On/Off Control (0x010F,
Matter 1.4), the type for a load controller fixed in the wall, and lists On/Off Plug-in Unit beside it, so a
controller that does not know 0x010F still recognises a plug. Google Home shows it as a switch tile that is
not merged with the room's lights, and on/off works. Apple Home does not support 0x010F and Alexa does not
document it, so those two show an outlet. SmartThings maps it to a switch. Check the result in your
controller before relying on it.

**Changing how a gang appears in Google Home.** A changed export type rebuilds the gang's endpoints under
the same endpoint ids, but Google reads a device's type once, when it first sees the endpoint, and keeps it,
whatever the bridge's ConfigurationVersion says. To make Google show the new type, recreate the gang:

1. Set the export type on the Devices tab, or clear it to take the default.
2. Turn **Expose** off and press **Resync**. This erases the gang's endpoint storage.
3. Turn **Expose** on and press **Resync** again. The gang comes back with a new endpoint number, which
   Google treats as a new device.
4. Set the device up again in Google Home.

Recreating the gang loses its room, its name and the routines, favourites and groups that reference it.
Expect the same in any controller that matches on the endpoint. Do it only for a gang that needs it.

A cover that gains or loses tilt keeps its endpoint number. If a controller keeps showing the old controls
for it, recreate the device with the same steps.

Switch and Outlet indicator modes are not exported; they stay in Reeve.

### Scenes

The Scenes section of the Devices tab lists every scene with an export toggle. A scene is bridged only when
it is enabled and marked exported, and the default is not exported. Disabling an exported scene closes its
endpoint and keeps its Matter identity until it is enabled again; un-marking or deleting it erases the
endpoint. The bridge answers the controller as soon as it forwards the activation, before the scene runs, so the
controller shows success even when none of the scene's actions reached a device (every target offline, timed out or
refused). The backend logs such an activation as a warning naming the skip reasons.

An activation runs as the bridge identity, like every inbound command: the identity must be allowed to see the
scene, the command log of each device names it as the sender, and each action reaches only the devices the identity
may control (unless the scene itself is marked to bypass executor permissions). A scene the identity cannot see is refused.

### Vacuums

**Cleaning modes are named by the controller.** Every mode carries its label and semantic tags (`Vacuum`,
`Mop`, `VacuumThenMop`, intensity), which controllers that read tags use to label the modes. Google Home
discards the label and shows the headings `Rvc_run_mode` and `Rvc_clean_mode` with the options numbered
`0`, `1`, `2`; start, stop, docking and battery work, and nothing the bridge sends changes the naming. When
the source integration forwards them (the Matter plugin does), the modes carry the vacuum's own tags and
numbers; otherwise the bridge infers the tags from the mode name and numbers the modes by position.

**Rooms are a real ServiceArea cluster.** The rooms a vacuum reports become Matter areas, so "clean the
kitchen" works from any controller that supports the cluster. The area id a controller stores is the
vacuum's own id when the source integration forwards a usable one for every room, so it matches the vendor
app. Otherwise (a room's id missing, not a plain unsigned number in range, repeated, or given differently by
the two room lists) the whole list uses an id derived from each room's name, never its position: adding,
removing or reordering a room upstream keeps every other room's id. The fallback is logged as
`bridge.vendor_ids_unusable`. Re-mapping the home in the vendor app can change the vendor's ids, and every
stored controller selection then needs picking again. Two rooms with the same name collapse into one area,
because Matter requires distinct descriptions. Floor maps are not modelled.

**An area shows the name an administrator gave it.** A name set on the vacuum's control
(`PUT /api/devices/{id}/area-labels`) becomes the area's name in the controller; an area with no name
keeps its token. Only the shown name follows the label: the area id and the mapping of a controller's
selection stay on the token, so renaming never repoints a stored selection or automation. A name equal to
another area's shown name is dropped for every area that would share it, and so is a name over 128 bytes.
A change reaches the bridge like an exposure change, and a changed name rebuilds the
vacuum's endpoint under the same endpoint number. While the vacuum is offline the bridge keeps its stored
shape and applies new names when it is back. A label for an area the device does not report is ignored.

If Apple Home misbehaves after you expose a vacuum, un-expose the vacuum on the Devices tab. A robot vacuum
that shares a bridge with other devices can be the cause.

### Media players

A KeypadInput `SendKey` for Play, Pause, Stop, Forward (next) or Backward (previous) publishes the matching
`mediaplayer.command`, as the MediaPlayback commands do. Any other key, and any of those when the player
does not declare that token or its command is not controllable, is answered `UnsupportedKey`.
`SelectInput` switches `mediaplayer.source` and is refused with `UNSUPPORTED_ACCESS` when the source is not
controllable. `ShowInputStatus` and `HideInputStatus` are answered `UNSUPPORTED_COMMAND`: Reeve has no
on-screen input overlay.

### Cameras

A camera is exposed on the strength of its transport, not its capabilities: a camera that declares no
controllable capability, such as a plain RTSP one, gets the same endpoint as one with pan, tilt and
two-way talk, and simply carries nothing on the raw cluster. `CaptureSnapshot` is implemented on both
shapes and answered with a frame pulled through Reeve's own camera proxy, so no picture leaves your network
by another route.

With the bridge's media module enabled (`REEVE_BACKEND_URL` set), the bridge composes the full
Matter `camera` type with WebRTC signalling; without it, `snapshot-camera`, a still tile that works. The
choice is automatic. Live video needs `REEVE_BACKEND_URL` and TCP on port 5540. The bridge closes a WebRTC
session when the camera stream ends, the peer or video track closes, or negotiation or ICE stays
disconnected for 30 seconds; a brief ICE disconnect recovers without ending the session.

What you see depends on the controller. SmartThings supports Matter cameras; Google Home shows a bridged
camera as a tile with no controls, and an app that does not understand a camera endpoint ignores it. Try live
view with one camera in your own controller before you rely on it.

## Security model: one identity, every fabric

A Matter fabric carries no user signal, only a fabric index, so the bridge acts as one fixed identity.
**Every commissioned fabric can actuate every device that is visible to the bridge identity and exposed.**
There is no per-fabric or per-user separation: anyone who can commission an ecosystem onto the bridge
(anyone holding the code while a window is open) controls the whole exposed set, as the bridge identity.

What you control:

- Pairing windows are closed by default. They open only on **Add an ecosystem** and mint a single-use code
  that expires (900 s by default). Removing a fabric and **Rotate code** rotate the credential.
- Keep the bridge on a trusted LAN; never forward 5540, UDP or TCP, to the internet.
- Scope what the bridge identity can see (roles and permissions) and which devices are exposed.

### Stricter separation

One Reeve installation runs one Matter bridge: the bridge integration has a fixed id and the bridge application
can be deployed once. Inside one installation, separate
groups of devices through what the bridge identity may see and which devices are exposed. For real
separation between groups of devices or controllers, run a separate Reeve installation, each with its own
bridge, bridge identity and exposed set.

## How commands behave across replicas

The bridge link runs on the replica the bridge is connected to. Commissioning, rotation and fabric removal run there;
another replica asks it, and never answers 200 for something that was not confirmed. The answers mean:

| Answer | Meaning |
|---|---|
| 200 | The bridge reported the result. For a window, the response carries the new code |
| 400 | The bridge is not connected, or the replica that held its connection has stopped. Nothing was sent. Check that the integration is enabled and the bridge's container runs; it reconnects by itself, then retry |
| 503 | This replica does not know yet where the bridge is connected, and nothing was sent. Retry; nothing can apply twice |
| 504 | No confirmation came back in time; the action may or may not have applied. For a window, the page hides the code: press the button again and use only a code from an answer that succeeded. For an unpair, the Ecosystems tab reloads; if the fabric is still listed, unpair again |

When the replica that holds the connection stops, the bridge connects to another one and the link starts there. A
command a controller sends in between is lost; the bridge never resends it. The readiness list names the replica the
bridge is connected to.

| Area | Effect behind round-robin |
|---|---|
| Matter bridge state | The link sends the exposed devices with their current state when it starts, when the bridge connects, when the connection to the cluster bus returns, and 25 s after the last send, which bounds a state frame lost on the last hop. The other replicas publish the state changes of exposed devices |
| Matter button presses | A press of an exposed device seen by a replica the bridge is not connected to is published to the one it is connected to. It is lost while the bridge is connecting to another replica and when the two replicas cannot reach each other. `reeve_matter_bridge_button_presses_total{outcome}` counts the outcomes |

## Settings reference

### Bridge settings

| Setting | Default | Effect |
|---|---|---|
| Bridge port | `5540` | Operational and commissioning traffic, over **both UDP and TCP**. At least one ecosystem requires this exact port. TCP carries live camera video signalling; without it cameras pair and never play |
| Bridge storage path | volume mount | Must be deployment-stable. A fresh identifier each boot is a fresh, uncommissioned node |
| `exposeCoordinators` | `false` | Coordinators are opt-in; the unknown device type is never exposed |
| Commissioning window | 900 seconds | Each window mints a fresh single-use code; windows are closed at rest |
| Media ticket lifetime | about 2 minutes | Minted per view for the Matter bridge, revocable only by expiry |
| Media UDP port | `5541` | All media sessions multiplex onto this one pinned port, so the ports a firewall must name do not grow with viewers |

The bridge's own environment is in [the Matter bridge container](#the-matter-bridge-container).

### The Matter bridge container

The bridge (`services/matter-bridge`) reads its configuration from the environment at start and validates it there; a
bad value stops the start.

| Variable | Default | Effect |
|---|---|---|
| `REEVE_GATEWAY_URL` | none, required | The workload gateway URL. The bridge's instance id is its last path segment |
| `REEVE_WORKLOAD_TOKEN`, `REEVE_WORKLOAD_TOKEN_FILE` | none, required | The bridge's token, as a value or a file |
| `REEVE_BACKEND_URL` | unset | The backend's HTTP(S) origin, validated at boot. Without it cameras fall back to snapshots |
| `REEVE_SPEC_HASH` | empty | See [the workload gateway](workloads-configuration.md#the-workload-gateway) |
| `REEVE_APP_VERSION` | the release version the image was built with (`0.0.0-dev` in a local build) | The version the bridge reports |
| `MATTER_BRIDGE_UNIQUE_ID` | `reeve-bridge` | Keys all node state. Changing it is a new node |
| `MATTER_BRIDGE_DEVICE_NAME` | `Reeve Bridge` | Name ecosystems show |
| `MATTER_BRIDGE_NETWORK_INTERFACE` | unset | Limits mDNS to one interface. Set it on a multi-homed host; unset, the bridge picks one, which may be the wrong one there. A name that matches no interface fails the boot |
| `MATTER_BRIDGE_PORT` | `5540` | Matter port, UDP and TCP. Alexa requires 5540 |
| `MATTER_BRIDGE_MEDIA_PORT` | `5541` | The one UDP port all camera media is multiplexed on, announced as a single host candidate |
| `MATTER_BRIDGE_VENDOR_ID`, `MATTER_BRIDGE_PRODUCT_ID` | `0xFFF1`, `0x8000` (the application sets `0x8001`) | Test vendor and product ids, used with test attestation. Register the product id the bridge actually runs with, `0x8001` as an application |
| `MATTER_BRIDGE_STORAGE_PATH` | `/data/matter-bridge` | Fabric storage; must survive restarts |
| `MATTER_BRIDGE_HEALTH_PORT` | `8080` (the application sets its `healthPort`, `8090`) | Health endpoint |
| `MATTER_BRIDGE_SUPPORTED_FABRICS` | `254` | Fabrics the node accepts |
| `MATTER_VENDOR_ID`, `MATTER_PRODUCT_ID`, `MATTER_DAC_PEM`, `MATTER_PAI_PEM`, `MATTER_CD_DER`, `MATTER_DAC_KEY` or `MATTER_DAC_KEY_FILE` | unset | Production attestation. All or nothing: a partial set falls back to the test vendor id |

## Troubleshooting

**Controllers cannot find the bridge, or commissioning never starts.** Matter discovery is mDNS over IPv6.
Check, in order:

- **IPv6 on the bridge host's LAN interface** (`ip -6 addr`). Without a usable non-loopback IPv6 the sidecar
  exits non-zero and crash-loops, and readiness stays NotReady. This is the most common cause.
- **mDNS reaches the controller.** The bridge host and every controller hub share one layer-2 segment. Across
  VLANs or subnets, configure an mDNS reflector and allow UDP 5540 across, or move them onto one segment.
- **Wi-Fi client or AP isolation is off** for the bridge host and the controllers, or use wired links.
- **The host firewall allows inbound UDP 5540 and 5353 from the LAN** (firewalld, ufw, nftables).
- **TCP 5540 is open too, if you expose cameras.** Commissioning and control work over UDP alone; live
  video does not.

**The Readiness checks panel shows failures.** Resolve every fail before commissioning; controllers do not
discover the bridge until they pass. Deployment checklist items are guidance the backend cannot probe.

**Uncertified accessory prompt.** Expected with the test vendor id. Tap **Add Anyway** on Apple.

**Google Home refuses to commission.** Register the ids shown on Overview in a Google Home Developer Console
project and commission with that account ([Step 4](#step-4-commission-each-ecosystem)).

**Fabric limit reached.** Apple uses two slots and Alexa takes about 50 devices. Remove an unused fabric on
the Ecosystems tab (**Unpair**).

**A device is greyed out in the controller.** The bridge maps Reeve availability to the Matter `reachable`
flag, so a device Reeve sees as unreachable or silent greys out and recovers when Reeve sees it again. A device
turned off on the Devices tab, or deleted, is removed from the bridge.

**A device is exposed in Reeve but appears in no controller.** The bridge builds no endpoint for a device it
cannot map, and readiness, the endpoint gauge and the Devices tab stay healthy. Read the counter:

```text
matter_bridge_devices_without_endpoints
```

It should read 0. An exported appliance the bridge does not expose raises it: an oven, cooktop, microwave or
refrigerator, or an appliance that declares more than one class, which also logs
`bridge.appliance_class_not_bridged`. Turn export off for such a device. If another device raises it,
please report that as a bug. The sidecar log names the device and the reason in the same event,
`bridge.expose_skipped_unmapped_type` or `bridge.expose_skipped_no_clusters`. A failed endpoint build never
fails the boot.

**The bridge container restarts with `bridge.endpoint_build_stuck` in its log.** Building one device's endpoint
did not finish within 60 s. The bridge drops that device from its own store and exits, so the workload restarts
it and rebuilds the other exposed devices; the event names the device. Reeve offers the device again with its
next snapshot. If the same device keeps doing it, turn off its Expose setting and report it.

**A device appears as new in Google Home or Apple Home after Reeve merged or re-typed it.** A device that
Reeve collapses from several devices, or re-homes onto a device of another type, keeps the old device's
Expose setting but gets new endpoint numbers, so the Home apps treat it as a new accessory. Reeve raises a
`device.exposure_changed` alert. Re-assign the room, name and routines in the Home app and delete the stale
accessory; see [Device model changes](troubleshooting.md#device-model-changes).

**Devices missing after a redeploy.** The fabric state lives on the `/data/matter-bridge` volume. If the
bridge was removed and deployed with **Start fresh**, [deploy it again with the kept
volume](#deploying-the-bridge-again-with-its-pairings). If the volume was lost, every ecosystem must be
re-commissioned. Back the volume up with a snapshot or an archive; see [Backup and restore](backup-and-restore.md#fabric-and-credential-volumes).

**The pod exits with code 78.** `MATTER_BRIDGE_NETWORK_INTERFACE` names no interface and no address the host
holds.

More symptoms, with their cause and what to do:

| Symptom | Cause | What to do |
|---|---|---|
| Controllers never find the Matter bridge | No usable non-loopback IPv6 on the bridge host's LAN interface | Enable IPv6. Until then the sidecar exits non-zero and is started again. This is the single most common cause |
| Controllers on another network segment never find the bridge | Multicast name resolution does not cross subnets | Put the bridge host and every controller hub on one layer-2 segment, or run a multicast reflector and allow the Matter port across |
| Commissioning starts and then stalls | The node's own firewall blocks the inbound Matter or multicast ports, or wireless client isolation is on | Open both ports from the LAN, or use wired. Cluster network policy does not apply to a host-network pod |
| The bridge announces on the wrong interface on a multi-homed host | No network interface named | Name the LAN interface or an address it holds. A value naming neither fails the boot with a configuration exit code rather than being ignored |
| An "uncertified accessory" prompt appears | The shipped test attestation identity | Accept it once. It disappears only after certification |
| One ecosystem refuses to commission at all | It requires the test vendor and product identifiers to be registered in a free developer project, and test identifiers are limited to a few accounts | Register them and commission with that same account |
| A device is greyed out in the controller | Reeve considers it unreachable or silent, which maps to the reachable flag | It recovers when Reeve sees the device again. An un-exposed or deleted device is removed from the bridge entirely, not marked unreachable |
| Every ecosystem must be re-paired after a redeploy | The fabric and credential volume was lost | Restore the volume from a snapshot or an archive, which is the only way to get the pairings back. Without one, commission each ecosystem again |
| Fabric slots are exhausted | Per-ecosystem limits, not the node's: one ecosystem consumes two slots, another caps at roughly fifty bridged devices | Unpair an unused fabric. The node itself accepts 254 fabrics, so raising its number changes nothing |
| A commissioning code stops working | Each pairing window mints a fresh single-use code with a bounded lifetime, and windows are closed at rest | Re-open the window or rotate the code |
| The bridge logs `bridge.stale_peer_pruned` at start after an ecosystem was removed | The fabric volume still held a controller entry for a fabric that does not exist any more | Nothing: the bridge deletes entries for missing fabrics before it starts, logging each one at warn, so a stale entry never stops the start. Nothing needs editing on the volume |
| The bridge log warns that a SmokeCoAlarm endpoint violates its device type, naming PowerSource | The detector reports no battery, and Matter's smoke alarm type asks for a power source | Nothing to do: the bridge reports a power source only when the detector does |
| Removing the last ecosystem reset the bridge | The node decommissions and rotates its stored passcode and discriminator | Expected. Open a new pairing window for a fresh code; a code captured earlier does not work any more |
| The bridge reports healthy with zero fabrics | A freshly deployed bridge is awaiting commissioning, not degraded | Only a bridge that *was* commissioned and now has zero fabrics is degraded |
| New devices appear in one ecosystem but not another after a re-sync | Already-paired controllers pick up additions and removals automatically, but some refresh only on an explicit "look for new devices" | Trigger it in that ecosystem's own app |
| Media controls, sirens or alarm panels work in one ecosystem and not the others | Each ecosystem renders the bridged device types in its own way ([what each device type becomes](#what-each-device-type-becomes)) | Compare with the table. If the device behaves differently, or a controller crashes on the raw cluster, please report it |
