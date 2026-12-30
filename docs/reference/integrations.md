# Integrations

Every device integration is a [plugin](plugins.md). This page is the catalogue: what ships, where it
lives, and the rules that hold for every driver, whatever protocol it speaks.

## Where integrations live

Protocol integrations live in their own repositories under [github.com/reeve-iot](https://github.com/reeve-iot) and
release independently. They consume the published contract packages and, where they need a process outside the
backend, talk to it over the [workload session plane](adapter-microservice-pattern.md). Only the Matter bridge sidecar
and the shared sidecar wire protocol are part of this repository.

A change to the plugin SDK is therefore a contract change across repositories. Protocol details are documented in
the repository that owns the integration, and this repository describes the behaviour an operator sees.

## Secret provider administration

The Secrets destination groups the stored-value inventory and configured providers under deep-linkable
tabs. Provider metadata stays on the fast picker endpoint; a background check refreshes each provider's
health snapshot shortly after startup and every 60 seconds, with a 15-second timeout per provider. The
providers tab reads the last snapshot and safe connection details. Authentication files are represented by role or mount metadata,
never their contents. Health, renewal time, and unresolved-reference totals are local to the replica that
answered; the timestamps identify the health check and diagnostics scan when available.

## Catalogue

The table covers the official [plugin index](plugin-distribution.md#the-publisher-index) and the Matter bridge of this
repository. Besides the device integrations it lists the plugins that deliver messages or add a workflow block.

*Plugin only* names an integration that is a plugin with no sidecar. It runs in a plugin pool, like every plugin. One
*in Python* needs a pool [that has Python](../operations/plugin-pools.md#python-plugins-in-a-pool).

| Integration | Topology | Notes | Source |
|---|---|---|---|
| [Matter — controller](matter-controller.md) | Sidecar (host network) plus companion plugin | Reeve commissions and drives Matter and Thread devices. Thread border routers are the operator's. | [reeve-plugin-matter](https://github.com/reeve-iot/reeve-plugin-matter) |
| [Matter — bridge](matter-bridge.md) | Sidecar, in-tree | Exposes Reeve's own devices to Apple Home, Google Home, Alexa and Home Assistant over the LAN. | this repository, `services/matter-bridge` |
| [Zigbee2MQTT](https://github.com/reeve-iot/reeve-common-plugins/blob/main/docs/reference/zigbee2mqtt.md) | Plugin only | Zigbee devices through a Zigbee2MQTT bridge on an MQTT broker. | [reeve-common-plugins](https://github.com/reeve-iot/reeve-common-plugins) |
| [Zigbee (ZHA)](https://github.com/reeve-iot/reeve-plugin-zha) | Sidecar (coordinator-pinned on USB, or over the network) plus companion plugin | Zigbee devices through a Silicon Labs or Texas Instruments coordinator, without MQTT. | [reeve-plugin-zha](https://github.com/reeve-iot/reeve-plugin-zha) |
| [Home Assistant MQTT discovery](https://github.com/reeve-iot/reeve-common-plugins/blob/main/docs/reference/ha-mqtt-discovery.md) | Plugin only | Any device publishing the Home Assistant discovery envelope. | [reeve-common-plugins](https://github.com/reeve-iot/reeve-common-plugins) |
| [ESPHome](esphome.md) | Plugin only | ESPHome nodes over their protobuf API. | [reeve-common-plugins](https://github.com/reeve-iot/reeve-common-plugins) |
| [Google Cast](cast-plugin.md) | Plugin only | Chromecast, Nest speakers and displays, Cast-capable televisions. | [reeve-common-plugins](https://github.com/reeve-iot/reeve-common-plugins) |
| [Android TV and Google TV](https://github.com/reeve-iot/reeve-common-plugins/blob/main/docs/reference/androidtv-remote.md) | Plugin only | Android TV and Google TV, with the protocol of Google's remote control app. | [reeve-common-plugins](https://github.com/reeve-iot/reeve-common-plugins) |
| [Apple TV](https://github.com/reeve-iot/reeve-common-plugins/blob/main/docs/reference/apple-tv.md) | Plugin only | Apple TV over its Companion and AirPlay 2 protocols. | [reeve-common-plugins](https://github.com/reeve-iot/reeve-common-plugins) |
| [Samsung Smart TV](https://github.com/reeve-iot/reeve-common-plugins/blob/main/docs/reference/samsungtv.md) | Plugin only | Samsung televisions with Tizen from 2016 or later. | [reeve-common-plugins](https://github.com/reeve-iot/reeve-common-plugins) |
| [Sonos](https://github.com/reeve-iot/reeve-common-plugins/blob/main/docs/reference/sonos.md) | Plugin only | Sonos speakers over UPnP. | [reeve-common-plugins](https://github.com/reeve-iot/reeve-common-plugins) |
| [Denon and Marantz AV receivers](https://github.com/reeve-iot/reeve-common-plugins/blob/main/docs/reference/denonavr.md) | Plugin only | Network receivers with their zones, over HTTP and telnet. | [reeve-common-plugins](https://github.com/reeve-iot/reeve-common-plugins) |
| Bluetooth LE | Sidecar (radio-pinned) plus companion plugin | Active connections and passive advertisement decoding. | [reeve-plugin-bt](https://github.com/reeve-iot/reeve-plugin-bt) |
| [Z-Wave](https://github.com/reeve-iot/reeve-plugin-z-wave) | Sidecar (controller-pinned) plus companion plugin | Z-Wave switches, door locks, thermostats, sensors and meters through a USB controller, with zwave-js. | [reeve-plugin-z-wave](https://github.com/reeve-iot/reeve-plugin-z-wave) |
| [HomeKit Device](https://github.com/reeve-iot/reeve-common-plugins/blob/main/docs/reference/homekit-controller.md) | Plugin only | A HomeKit accessory or bridge on Wi-Fi or Ethernet, paired with Reeve instead of an Apple home hub. | [reeve-common-plugins](https://github.com/reeve-iot/reeve-common-plugins) |
| DLNA | Plugin only | Media renderers over UPnP. | [reeve-common-plugins](https://github.com/reeve-iot/reeve-common-plugins) |
| UniFi | Plugin only | Presence and client data from a network controller. | [reeve-common-plugins](https://github.com/reeve-iot/reeve-common-plugins) |
| [UniFi Protect](https://github.com/reeve-iot/reeve-common-plugins/blob/main/docs/reference/unifi-protect.md) | Plugin only | Cameras, doorbells, floodlights and sensors of a UniFi Protect console, through its integration API. | [reeve-common-plugins](https://github.com/reeve-iot/reeve-common-plugins) |
| [Midea Air Conditioner](https://github.com/reeve-iot/reeve-common-plugins/blob/main/docs/reference/midea-ac.md) | Plugin only | Midea air conditioners and their rebrands over the Midea LAN protocol V3. The vendor cloud only supplies the unit's local credentials and is never in the control path. | [reeve-common-plugins](https://github.com/reeve-iot/reeve-common-plugins) |
| [Home Connect](https://github.com/reeve-iot/reeve-common-plugins/blob/main/docs/reference/home-connect.md) | Plugin only | Appliances of a Home Connect account (Bosch, Siemens, Neff, Gaggenau) through the official cloud API. | [reeve-common-plugins](https://github.com/reeve-iot/reeve-common-plugins) |
| [LG ThinQ](https://github.com/reeve-iot/reeve-common-plugins/blob/main/docs/reference/lg-thinq.md) | Plugin only | LG appliances of a ThinQ account through LG's official ThinQ Connect cloud API. | [reeve-common-plugins](https://github.com/reeve-iot/reeve-common-plugins) |
| [Bambu Lab](https://github.com/reeve-iot/reeve-common-plugins/blob/main/docs/reference/bambu-lab.md) | Plugin only | Bambu Lab 3D printers over their local MQTT interface. | [reeve-common-plugins](https://github.com/reeve-iot/reeve-common-plugins) |
| [NUT UPS](https://github.com/reeve-iot/reeve-common-plugins/blob/main/docs/reference/nut.md) | Plugin only | Power, voltage, current, battery and status of a UPS, read from a NUT `upsd` server. Read-only. | [reeve-common-plugins](https://github.com/reeve-iot/reeve-common-plugins) |
| [RTSP Camera](https://github.com/reeve-iot/reeve-common-plugins/blob/main/docs/reference/rtsp-camera.md) | Plugin only | A camera by its RTSP address, pulled and served by the [media plane](../operations/media-plane.md). Pan and tilt over ONVIF. | [reeve-common-plugins](https://github.com/reeve-iot/reeve-common-plugins) |
| [ONVIF Camera](https://github.com/reeve-iot/reeve-common-plugins/blob/main/docs/reference/onvif.md) | Plugin only | A camera by its address: streams, events, pan, tilt, zoom and relays over ONVIF. The [media plane](../operations/media-plane.md) serves the picture. | [reeve-common-plugins](https://github.com/reeve-iot/reeve-common-plugins) |
| [Reolink](https://github.com/reeve-iot/reeve-common-plugins/blob/main/docs/reference/reolink.md) | Plugin only | Reolink cameras, doorbells and recorders over their local HTTP API. | [reeve-common-plugins](https://github.com/reeve-iot/reeve-common-plugins) |
| [Frigate detections](https://github.com/reeve-iot/reeve-common-plugins/blob/main/docs/reference/frigate-events.md) | Plugin only | Object detections, number plates, sounds and motion of a Frigate NVR, read over MQTT and reported onto a camera already in Reeve. It creates no device. | [reeve-common-plugins](https://github.com/reeve-iot/reeve-common-plugins) |
| [Sonoff](https://github.com/reeve-iot/reeve-plugin-sonoff) | Plugin only | Sonoff and other eWeLink switches, plugs and dimmers over the local network. | [reeve-plugin-sonoff](https://github.com/reeve-iot/reeve-plugin-sonoff) |
| [TP-Link Kasa](https://github.com/reeve-iot/reeve-plugin-kasa) | Plugin only | Kasa plugs, power strips, wall switches, dimmers, lights and hubs over the local network. | [reeve-plugin-kasa](https://github.com/reeve-iot/reeve-plugin-kasa) |
| [TP-Link Tapo](https://github.com/reeve-iot/reeve-plugin-tapo) | Plugin only | Tapo plugs, power strips, wall switches, lights and hubs with their devices over the local network. | [reeve-plugin-tapo](https://github.com/reeve-iot/reeve-plugin-tapo) |
| [Tuya](https://github.com/reeve-iot/reeve-plugin-tuya) | Plugin only | Tuya Wi-Fi plugs, switches, power strips and lights over the local network. | [reeve-plugin-tuya](https://github.com/reeve-iot/reeve-plugin-tuya) |
| [Meross](https://github.com/reeve-iot/reeve-common-plugins/blob/main/docs/reference/meross.md) | Plugin only | Meross plugs, switches, lights, garage doors, shutters, thermostats and hubs over their local HTTP interface. | [reeve-common-plugins](https://github.com/reeve-iot/reeve-common-plugins) |
| [Broadlink](https://github.com/reeve-iot/reeve-common-plugins/blob/main/docs/reference/broadlink.md) | Plugin only | Infrared and radio remotes, plugs, power strips and sensors over the Broadlink LAN protocol. | [reeve-common-plugins](https://github.com/reeve-iot/reeve-common-plugins) |
| [BleBox](https://github.com/reeve-iot/reeve-python-plugins/blob/main/plugins/blebox/README.md) | Plugin only, in Python | BleBox switches, covers, lights and sensors. | [reeve-python-plugins](https://github.com/reeve-iot/reeve-python-plugins) |
| [FRITZ!SmartHome](https://github.com/reeve-iot/reeve-python-plugins/blob/main/plugins/fritzbox/README.md) | Plugin only, in Python | The smart home devices, groups and routines of a FRITZ!Box. | [reeve-python-plugins](https://github.com/reeve-iot/reeve-python-plugins) |
| [HomeWizard](https://github.com/reeve-iot/reeve-python-plugins/blob/main/plugins/homewizard/README.md) | Plugin only, in Python | Energy, gas, water and battery meters and Energy Sockets. | [reeve-python-plugins](https://github.com/reeve-iot/reeve-python-plugins) |
| [LG webOS TV](https://github.com/reeve-iot/reeve-python-plugins/blob/main/plugins/webostv/README.md) | Plugin only, in Python | LG televisions with webOS. | [reeve-python-plugins](https://github.com/reeve-iot/reeve-python-plugins) |
| [Philips Hue](https://github.com/reeve-iot/reeve-python-plugins/blob/main/plugins/hue/README.md) | Plugin only, in Python | Lights, rooms, scenes, plugs, buttons and sensors of a Hue Bridge with API v2. | [reeve-python-plugins](https://github.com/reeve-iot/reeve-python-plugins) |
| [Roborock](https://github.com/reeve-iot/reeve-python-plugins/blob/main/plugins/roborock/README.md) | Plugin only, in Python | Robot vacuums, wet and dry vacuums, washing machines and dryers of a Roborock account, over the local network where the device allows it and through the Roborock cloud otherwise. | [reeve-python-plugins](https://github.com/reeve-iot/reeve-python-plugins) |
| [Shelly](https://github.com/reeve-iot/reeve-python-plugins/blob/main/plugins/shelly/README.md) | Plugin only, in Python | Relays, plugs, lights, covers, inputs, meters and sensors of generation 2 and later. | [reeve-python-plugins](https://github.com/reeve-iot/reeve-python-plugins) |
| [Synology NAS](https://github.com/reeve-iot/reeve-python-plugins/blob/main/plugins/synology-dsm/README.md) | Plugin only, in Python | Load, temperature, volumes, disks and updates of a NAS with DSM. | [reeve-python-plugins](https://github.com/reeve-iot/reeve-python-plugins) |
| [WiZ](https://github.com/reeve-iot/reeve-python-plugins/blob/main/plugins/wiz/README.md) | Plugin only, in Python | WiZ lights, plugs and fans. | [reeve-python-plugins](https://github.com/reeve-iot/reeve-python-plugins) |
| [WLED](https://github.com/reeve-iot/reeve-python-plugins/blob/main/plugins/wled/README.md) | Plugin only, in Python | LED strips and lamps with WLED 0.14 or later. | [reeve-python-plugins](https://github.com/reeve-iot/reeve-python-plugins) |
| Notifications | Plugin only | Email, webhook and mobile push delivery as workflow actions. | [reeve-common-plugins](https://github.com/reeve-iot/reeve-common-plugins) |
| [ntfy](https://github.com/reeve-iot/reeve-common-plugins/blob/main/docs/reference/ntfy.md) | Plugin only | Notifications and system alerts published to an ntfy topic, on ntfy.sh or a server of your own, with the `Ntfy.Publish` workflow block. | [reeve-common-plugins](https://github.com/reeve-iot/reeve-common-plugins) |
| [Discord Webhook](https://github.com/reeve-iot/reeve-common-plugins/blob/main/docs/reference/discord-webhook.md) | Plugin only | Messages of the `Discord.SendMessage` workflow block and system alerts, posted to a Discord channel through a webhook. | [reeve-common-plugins](https://github.com/reeve-iot/reeve-common-plugins) |
| [C# Script](https://github.com/reeve-iot/reeve-common-plugins/blob/main/docs/reference/csharp-script.md) | Plugin only | The `CSharpScript` [workflow block](automation-and-workflows.md#c-scripting), which runs a workflow's C# code. It has no instances. | [reeve-common-plugins](https://github.com/reeve-iot/reeve-common-plugins) |
| Virtual devices | Plugin only | Deterministic simulated devices for development and testing. | [reeve-plugin-virtual-devices](https://github.com/reeve-iot/reeve-plugin-virtual-devices) |
| Discovery host | Per-node workload | On-demand SSDP, USB, BLE and DHCP scanning. | [reeve-plugin-discovery-host](https://github.com/reeve-iot/reeve-plugin-discovery-host) |

Voice control goes through the [Matter bridge](matter-bridge.md). You choose which devices to expose, and Apple Home,
Google Home and Alexa reach them over your local network, with no per-vendor OAuth and no public HTTPS endpoint to set up.

## Operator guides

The Matter bridge has an operator guide of its own, which covers what it does, how to set it up and how to troubleshoot
it.

| Integration | Guide | Sidecar workload |
|---|---|---|
| Matter bridge: publish Reeve devices to Apple Home, Google Home, Alexa, Home Assistant and any other Matter controller | [matter-bridge.md](../operations/matter-bridge.md) | Yes, deployed as described in [deployment](../operations/deployment.md) |

Protocol integrations that need no hardware-bound sidecar are described in the pages linked from the catalogue. To write an integration of your
own, see [plugin authoring](../development/plugin-authoring.md).

## Choosing a topology

An integration ships as a sidecar only when it needs a radio pinned to a host (Thread and 802.15.4, a Bluetooth
stack over the host's device bus) or a heavy native runtime. The sidecar never touches the database. All
persistence flows through its companion plugin.

The split is about topology, not trust: the sidecar and its companion plugin are equally trusted, so a sidecar is not
a sandbox. A protocol that is just a network socket stays a plugin with no sidecar.

## Rules for every driver

These hold for any driver, regardless of protocol.

- Vendor payloads are not in canonical units. Voltage in millivolts, energy in the vendor's own
  scale, temperature in centi-degrees. The driver converts, the descriptor declares the unit, and no
  client ever converts. A value several orders of magnitude out of range does not merely display
  wrong — it can collapse the control's domain and change which control is rendered.
- A vendor's protocol response often carries fields the specific unit does not implement,
  returning empty or false rather than an error. Never derive a declared capability from a field's
  presence in the response schema.
- Presence and controllability come from the capability descriptor, never from whether a value is
  present. A non-controllable capability is exposed read-only and its command handler returns an
  explicit unsupported status — it never silently no-ops.
- A channel index in a canonical capability key is the raw vendor index, not an array position
  and not a display ordinal. Real multi-gang hardware commonly numbers from 1, so the zeroth element
  may not exist. Never derive it from a label or a UI ordinal.
- Vendor device identifiers can exceed 32-bit range — carry them as text, not integers.
- Command acknowledgement means "accepted", not "the device did it". Await-and-roll-back is
  correct only for discrete one-shot actuations. Continuous controls — level, colour, setpoints, fan
  percentage — must commit optimistically and be reconciled by the next state frame, or every
  intermediate step stalls on a round trip.
- Ingestion time is not observation time. Freshness must key off the source's own timestamp where
  the protocol supplies one, or a replayed state can fire an automation for something that happened
  hours ago.
- A push-based device socket needs its own liveness clock. A dead socket that never returns
  end-of-stream looks healthy forever. Declare it dead after a small multiple of the keepalive
  interval and reconnect with exponential backoff plus jitter.
- A health check that opens a TCP socket proves nothing about the protocol. Check the actual
  handshake — a real connect-and-acknowledge exchange — or the check passes against a port that will
  reject every message.
- Only non-secret resolved attributes may ride the reserved telemetry keys the canonical parser
  ignores. A key, token or bind key in clear on a frame is forbidden.
- Never log a setup passcode, pairing code, fabric private key or attestation private key at any
  layer. A commissioning code is a credential: publish it only on demand, on a dedicated non-retained
  channel, and discard it after rendering.
- Never trust a device-supplied descriptor (vendor, product, type) for authorization or identity —
  it is attacker-influenceable metadata. Use it for display and sanity checks only; authorise by
  principal and instance, and de-duplicate by the commissioned node identity.
- Every plugin must be able to run without an integration transport. The transport factory is
  strictly opt-in on the host-services surface, exactly like the guarded HTTP client, and an optional
  discovery or integration subsystem must degrade and keep retrying — it must never be able to abort
  host startup.

## Discovery across networks

The backend browses multicast DNS itself, because it only works from a process on the devices' layer-2 segment.
The other network-level providers run in a per-node discovery workload that scans on demand, once, to completion, and
then exits, so no privileged scanner stays resident on every node.

- mDNS multicast does not traverse a pod-network overlay, and mDNS-typed candidates are not
  accepted from a remote forwarder — the forwarded-candidate validator accepts only the SSDP, USB,
  BLE and DHCP types.
- On a VLAN where multicast does not propagate, protocol discovery finds nothing and reports no error.
  Plugins for such protocols therefore take a static host-and-port list. A controller-backed
  discovery source, which knows every client across every VLAN, is the other way to seed candidates
  where multicast cannot reach.
- Unicast discovery to a device's own address crosses subnet boundaries; broadcast discovery does
  not. Where a vendor protocol offers both, addressing the device directly is what makes it work
  across a routed LAN.
- Bluetooth devices using resolvable private addresses rotate their advertised address roughly
  every quarter hour, so each rotation is a new discovery candidate. Resolving them needs the
  bonding key, which only exists after pairing.

Candidates are ephemeral. They carry a time-to-live and are keyed by provider type plus a stable identifier.
Discovery metadata is allowlisted for privacy, and raw Bluetooth addresses are hashed rather than stored.

See [discovery](discovery.md) for the pipeline and
[the matcher reference](../development/plugin-authoring.md#discovery-matchers) for authoring.

## Replica-aware integrations

- Any plugin holding a long-lived per-device connection must take the connection-ownership lease
  before connecting, or a second process opens its own socket to the same device.
- A correlated request/response stream must never be sharded across replicas — the response has
  to return to the replica that issued the request. A stream that mixes a correlated response with
  ongoing events on one channel cannot be classified per channel; route by deserialised message type.
- A fleet-wide sweep, such as re-interviewing every stored node, runs only on the replica that owns the
  session, while individual commands stay available from every replica. If session locality cannot be
  determined, sweeping fails **open** (every replica sweeps, wastefully) rather than closed (nobody
  sweeps and devices never settle). Locality must follow the newest session, never a lingering local
  socket handle. A pooled plugin on a cluster has one copy, which the session counts as its own
  whenever any backend holds it, so that copy sweeps once.
- A synchronous command await is honest or absent: when the owning socket is not local, return
  "no session" rather than fabricating a client-side timeout for a delivery that never awaited a
  response.
- A pooled plugin on a cluster has one copy, and the telemetry, discovery and data frames of every
  adapter session reach it, whichever backend holds the session: the backend that holds it sends each frame to the instance
  in its pool. A frame that cannot be delivered is dropped and not retried, and the adapter's next snapshot re-asserts it.
- Locality-aware plugin APIs are added as default-implemented members on an existing facade —
  never as a new positional record parameter, which is binary-incompatible and kills every plugin
  built against the old constructor at load, and never as a new sub-facade interface, because each
  facade binds one permission code and that would force a manifest change and fresh operator consent
  for a pure query.

## What an operator will meet

| Symptom | Cause | Do |
|---|---|---|
| A command fails although the device carried it out | The replica that held the adapter's session stopped, or did not answer, before the response came back; a command is sent once and never repeated | Read the device's state, then send the command again if it is still needed |
| The same physical device appears twice | It is heard by two sources — two proxies, or a radio and a network proxy | Reconciled at the logical-device layer by attaching several single-writer sources to one device, never by de-duplicating on signal strength inside a driver |
| A device stops responding to typed commands after its identity changes | Some device identities are re-keyed on re-discovery, orphaning references | Prefer the stable protocol identifier the vendor supplies over anything derived from a name |
| A device reported by two integrations becomes uncontrollable after detaching one | The ownership reverse index must keep a set per logical device and drop the entry only when the last source detaches | If a device is unreachable by id while it still exists, this is the shape of it |
| A discovery candidate keeps coming back after dismissal | A candidate is keyed by provider type plus identifier, and dismissal hides that one candidate until it has been away for a day after its expiry | Expected for privacy-rotating addresses; stable identifiers dismiss once and stay dismissed |
| An integration that needs a broker cannot connect on a fresh install | The instance names no broker, or one that refuses its credentials. Reeve connects to the broker you run | Enter your broker and its credentials in the instance's settings; sidecars on the session plane need none and must not be given any |
