# Reference

These pages describe each part of Reeve in detail: what it does, how it is modelled, and which settings, endpoints and
rules belong to it. [What Reeve does](requirements.md) is a good first read, because it tours the whole product and links
to the rest.

To deploy and run Reeve see [operations](../operations/README.md), and to build or extend it see
[development](../development/README.md). The rules a change to the code must not break are in
[architecture constraints](../architecture/constraints.md).

## The product

| Page | Covers |
|---|---|
| [requirements.md](requirements.md) | What Reeve does, area by area |
| [signalr.md](signalr.md) | Real-time hubs and the events they carry |
| [workloads.md](workloads.md) | Workload deployments, secret parameters, references and rollouts |
| [observability.md](observability.md) | Metrics, traces and logs the backend emits |

## Devices

| Page | Covers |
|---|---|
| [devices.md](devices.md) | Logical devices, sources, capabilities and the command surface |
| [discovery.md](discovery.md) | Network discovery and the plugin matcher catalogue |
| [repairs.md](repairs.md) | The issue registry surfaced to the operator |
| [alerts.md](alerts.md) | Alert kinds, fingerprints and lifecycle |

## Applications

| Page | Covers |
|---|---|
| [baby-monitor.md](baby-monitor.md) | The baby monitor: turning it on, profiles, sessions, alarms and the phone |
| [mobile.md](mobile.md) | The Android companion app: screens, sessions, surfaces and failure modes |

## Automation and content

| Page | Covers |
|---|---|
| [automation-and-workflows.md](automation-and-workflows.md) | The workflow engine, triggers, blocks, wait blocks, webhooks and the debugger |
| [expressions.md](expressions.md) | The expression language and its evaluation rules |
| [helpers.md](helpers.md) | Persistent automation state primitives |
| [blueprints.md](blueprints.md) | Reusable workflow blueprints and their manifests |
| [custom-widgets.md](custom-widgets.md) | The widget registry, sandbox, runtime, data binding and gallery |
| [utility-resources.md](utility-resources.md) | Consumption metering and tariff estimation |

## Plugins

| Page | Covers |
|---|---|
| [plugins.md](plugins.md) | The plugin model: lanes, trust, isolation, permissions, config host tokens, lifecycle, cluster behaviour |
| [plugin-installs.md](plugin-installs.md) | Install, update and uninstall: the phases, every refusal and what to do, the artifact store, auto-update |
| [plugin-distribution.md](plugin-distribution.md) | Packaging, the index, signing, install and update |
| [adapter-microservice-pattern.md](adapter-microservice-pattern.md) | Sidecar adapters and the session plane they speak |

## Integrations

| Page | Covers |
|---|---|
| [integrations.md](integrations.md) | The catalogue, operator guides, and advice that applies to every protocol |
| [matter-vendor-clusters.md](matter-vendor-clusters.md) | Manufacturer clusters: what Reeve reads from them, what invoking a command takes, and when to reach for one |
| [cast-plugin.md](cast-plugin.md) | Google Cast |
| [esphome.md](esphome.md) | ESPHome over its native protocol |

## Sidecars

Separate containers beside the backend, each with its own page here and, where an operator runs it, its own
operator guide.

| Page | Covers |
|---|---|
| [matter-bridge.md](matter-bridge.md) | The Matter bridge: exposing Reeve's devices to Apple Home, Google Home, Alexa and Home Assistant as one Matter node. Running it: [operator guide](../operations/matter-bridge.md) |
| [matter-controller.md](matter-controller.md) | The Matter controller: commissioning Matter and Thread devices into Reeve's own fabric, through a host-network sidecar and companion plugin |
| [media-plane.md](media-plane.md) | The shared camera media plane (MediaMTX with the go2rtc remux). Running it: [operator guide](../operations/media-plane.md) |
