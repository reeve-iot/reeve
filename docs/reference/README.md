# Reference

What each part of the product is, the model it uses, its surface, and the rules and traps that come with it. For the
rules a change must not break see [architecture constraints](../architecture/constraints.md); for deploying and running the product see
[operations](../operations/README.md); for building and extending it see [development](../development/README.md).

## The product

| Page | Covers |
|---|---|
| [requirements.md](requirements.md) | The capability surface, area by area |
| [when-to-choose.md](when-to-choose.md) | When Reeve fits a deployment and when it does not |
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
| [baby-monitor.md](baby-monitor.md) | The baby monitor: household switch, profiles, sessions, the evaluator and the phone |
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
| [plugin-installs.md](plugin-installs.md) | Registration, install and update states, the artifact store and recovery |
| [plugin-distribution.md](plugin-distribution.md) | Packaging, the index, signing, install and update |
| [adapter-microservice-pattern.md](adapter-microservice-pattern.md) | Sidecar adapters and the session plane they speak |

## Integrations

| Page | Covers |
|---|---|
| [integrations.md](integrations.md) | The catalogue, operator guides, and the traps that cut across protocols |
| [matter-vendor-clusters.md](matter-vendor-clusters.md) | Manufacturer clusters: what the stack can read, what it cannot invoke, and when to reach for one |
| [mqtt-integrations.md](mqtt-integrations.md) | Broker rules, Zigbee2MQTT and Home Assistant MQTT discovery |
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
