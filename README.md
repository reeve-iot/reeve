# Reeve

**Home automation built like a backend service.**

Reeve is a self-hosted platform for running a home: devices, automations, scenes, dashboards and the
people who use them. It is built the way you would build a system at work — typed contracts, real
access control, audited administration, multi-replica deployment, tests against real infrastructure.

Documentation and the product overview: [reeve-iot.dev](https://reeve-iot.dev).

A reeve was the medieval estate manager: the trusted operator who ran a manor day to day, kept the
records and enforced the rules. That is the role this software plays — you should not notice it when
it is working.

[![License: MIT](https://img.shields.io/badge/license-MIT-1B4332.svg)](LICENSE)
[![.NET 11](https://img.shields.io/badge/.NET-11-1B4332.svg)](https://dotnet.microsoft.com/)
[![Node 26](https://img.shields.io/badge/Node.js-26-1B4332.svg)](https://nodejs.org/)
[![Contributions welcome](https://img.shields.io/badge/contributions-welcome-brightgreen.svg)](CONTRIBUTING.md)

## Screenshots

<table>
<tr>
<td><img src="./docs/assets/screenshots/01-dashboard.png" alt="Dashboard with room cards showing climate, safety and health summaries, device controls and scene shortcuts" width="100%"/></td>
<td><img src="./docs/assets/screenshots/02-workflow-editor.png" alt="Workflow editor with the block palette and a graph of typed blocks ending in an If / Else block" width="100%"/></td>
</tr>
<tr>
<td><strong>Dashboard</strong> — rooms with live climate, safety and health summaries, device controls and scene shortcuts.</td>
<td><strong>Workflow editor</strong> — typed node graph; an If / Else block opens its branches as sub-canvases.</td>
</tr>
<tr>
<td valign="top"><img src="./docs/assets/screenshots/04-energy-tracking.png" alt="Energy page showing the current draw and the top consumers" width="100%"/></td>
<td align="center" valign="top"><img src="./docs/assets/screenshots/03-mobile-app.png" alt="Android companion app home screen: a summary of lights, inside temperature, power and doors, scene shortcuts and favourite devices with their state" width="50%"/></td>
</tr>
<tr>
<td><strong>Energy</strong> — what the home draws now and which devices draw the most.</td>
<td><strong>Mobile companion</strong> — the Android app's home screen: a home summary, scenes and favourite devices.</td>
</tr>
</table>

## What it does

**Devices.** Twenty-three canonical device types with a closed capability vocabulary. One physical
device can be reported by several integrations at once as a single logical device, with configurable
failover between sources and per-source health. Every integration translates its vendor vocabulary
into the canonical model — no vendor field name reaches core code.

**Automation.** A node-based visual editor with typed ports, sub-canvases, versioning and diff, an
expression language on block inputs, per-node error policies and try/catch/finally, four concurrency
modes, durable wait blocks, and a C# scripting block for administrators. Triggers cover state change,
schedule, sun, device events, inbound webhooks and geofences.

**Scenes, helpers and blueprints.** Scenes apply a set of device states as one unit. Helpers hold
persistent automation state — booleans, numbers, counters, derived expressions — without pretending to
be devices. Blueprints are shareable workflow templates with typed install-time inputs.

**Access and identity.** Role-based permissions over a closed catalogue of codes, per-user hidden or
view-only device overrides, and per-device time windows in the household time zone. Local passwords,
OpenID Connect across multiple providers, TOTP and WebAuthn second factors, and revocable access
tokens bounded by a ceiling, a scope and their owner's permissions.

**Cameras.** First-class devices. Video reaches the browser through the backend under the same access
control as everything else, or for WebRTC through the optional media plane Reeve deploys from its panel, so a camera is never
exposed to the browser. Managed and external recorder postures both work; Reeve itself stores no video.

**Exposing your home.** A local Matter bridge publishes Reeve devices to Apple Home, Google Home,
Alexa, Home Assistant and any other Matter controller over the LAN — no cloud account, no vendor
partnership.

**Protocols.** Zigbee, Matter, Thread, Bluetooth Low Energy, ESPHome, Home Assistant MQTT
discovery, Cast, DLNA, UniFi and notification services (webhook, email and push) — all through plugins.

**Energy.** Consumption and cost for electricity, gas, water, sewage and heat, with formula-driven
tariffs, scheduled coefficients and a fixed-versus-variable cost split.

**Mobile.** An Android companion with Device Controls, Quick Settings scene tiles, home-screen widgets,
push notifications and consent-gated presence reporting.

**Operations.** Helm chart with multi-replica backends, plugin workloads that can run as DaemonSets for
hardware-bound adapters, lease-based unit ownership in PostgreSQL, Redis-backed real-time fan-out, Prometheus
metrics, OpenTelemetry traces and importable Grafana dashboards.

Full detail: [what Reeve does](docs/reference/requirements.md).

## Is Reeve for you?

Reeve suits a home or small organisation that has outgrown single-box, single-admin automation: several people need
different levels of access, automations want types and error handling, and "it broke and nobody knows why" is not
acceptable. It goes deep rather than wide. The investment is in architecture, access control and operations (typed
visual workflows, a permission-based access model with per-user and per-device overrides and time windows, OIDC, TOTP
and WebAuthn, an audit trail, a Helm chart with multi-replica backends, OpenTelemetry) and in a curated plugin set
(Zigbee2MQTT, ESPHome, Bluetooth LE, Home Assistant MQTT discovery, Cast, the Matter bridge) instead of
integration count.

It fits when you run many devices, several people need different access, you already have an identity provider, you
want automations you can read and test, and you deploy like production. It does not fit when you want the simplest
possible single-box setup, raw integration breadth is your first criterion, or you prefer YAML-only configuration.
There is no automated importer from other platforms: migration is a manual rebuild, best done incrementally beside a
parallel instance. More in [when to choose Reeve](docs/reference/when-to-choose.md).

## Running it

### Docker Compose

Requirements: Linux with Docker and the Compose plugin, and `openssl` for the secrets script. The host needs no .NET
SDK or Node.js.

```bash
git clone https://github.com/reeve-iot/reeve.git
cd reeve/deploy
cp .env.example .env
./scripts/bootstrap-secrets.sh
docker compose up -d
```

The script creates the missing files under `deploy/secrets/`, in a directory only its owner can enter, and never
replaces an existing file. The directory is ignored by git. The stack brings up TimescaleDB, Redis, the backend and the
production frontend build on <http://localhost:5173>, which proxies the API to the backend. It starts no plugin pool: to
run native plugins, add `deploy/docker-compose.docker-workloads.yml` and deploy a pool in Settings > Plugins > Pools
([plugin pools](docs/operations/plugin-pools.md)). The default services bind their ports to
loopback, and the backend itself listens on `BACKEND_PORT` (8080). The Swagger UI is served only by a backend running in the Development environment, not by this
stack.

Open <http://localhost:5173> and sign in as `admin` with the password the script wrote to
`deploy/secrets/bootstrap-admin-password`. Reeve asks you to change it at the first sign-in.

The default stack does not give the backend the host's Docker socket, so plugin sidecars run on the manual provider:
Reeve renders them and you run them. To let Reeve run them on this machine's Docker, add
`docker-compose.docker-workloads.yml` and set `DOCKER_GID`. That hands the backend, and every native plugin in it,
root on the host. See [the Docker socket](docs/operations/deployment.md#the-docker-socket).

### Demo

To start with a seeded household (rooms, virtual devices, scenes and a library of workflows), use the demo settings
and the Docker workloads overlay, because the demo's virtual devices run as a Docker workload:

```bash
cd deploy
cp demo.env.example .env
echo "DOCKER_GID=$(stat -c '%g' /var/run/docker.sock)" >> .env
./scripts/bootstrap-secrets.sh
docker compose -f docker-compose.yml -f docker-compose.docker-workloads.yml up -d
```

The overlay hands the backend the host's Docker socket, which is root on the host, so run the demo on a machine you can
spare. The demo has no shared or published password: sign in as described above. The virtual-devices plugin image and the plugin index it comes from are published separately from this repository.

### Kubernetes

The Helm chart is published as an OCI artifact. It needs a PostgreSQL 18 database with TimescaleDB (the chart deploys
none) and either its built-in Redis or your own:

```bash
helm install reeve oci://ghcr.io/reeve-iot/charts/reeve \
  --version 1.4.2 \
  --namespace reeve --create-namespace \
  -f values.yaml
```

The [chart README](deploy/helm/reeve/README.md) walks through creating the database, the secrets and a values file.
For GitOps, see the [Argo CD `Application` template](docs/operations/deployment.md#argo-cd); for production
topologies, see the [operator guide](docs/operations/README.md).

### Images

| Image | Contents |
|---|---|
| `ghcr.io/reeve-iot/reeve-backend` | The backend |
| `ghcr.io/reeve-iot/reeve-frontend` | The web application behind nginx |
| `ghcr.io/reeve-iot/reeve-plugin-pool` | The plugin pool, the process that runs native plugins |
| `ghcr.io/reeve-iot/reeve-matter-bridge` | The optional Matter bridge |
| `ghcr.io/reeve-iot/reeve-media-plane` | The optional camera media plane: MediaMTX and the go2rtc remux |

Tags are `1.4.2`, `1.4`, `1` and `latest`; a prerelease image gets only its own tag, such as `1.5.0-rc.1`. Images are published for linux/amd64 and linux/arm64. The Android
companion is an APK attached to each [GitHub release](https://github.com/reeve-iot/reeve/releases).

### Backup

Backup is delegated to infrastructure: use the same PostgreSQL-native tooling as for any other production database.
There is no in-application backup action, and moving an installation to new hardware is a database backup restored
on the new host. See [backup and restore](docs/operations/backup-and-restore.md).

## Writing a plugin

Every integration is a plugin, and every plugin lives in a repository outside this one, compiled against the SDK packages on
[nuget.org](https://www.nuget.org/packages/Reeve.PluginAbstractions). There is no plugin source in this tree. The
[contribution kit](docs/development/plugin-contribution-kit.md) walks from template to published release. The SDK
repository, [reeve-iot/reeve-sdk](https://github.com/reeve-iot/reeve-sdk), holds the packages, the `reeve-plugindev`
tool, the template, the test kit and a minimal example plugin, and documents the
[tool](https://github.com/reeve-iot/reeve-sdk/blob/main/docs/plugin-dev-cli.md) and the
[test kit](https://github.com/reeve-iot/reeve-sdk/blob/main/docs/plugin-testkit.md). A plugin names the SDK it was
built on (`minSdkVersion`), and the backend refuses one built on an SDK it does not provide
([the declaration](docs/development/plugin-authoring.md#the-declaration) and
[compatibility](docs/development/plugin-authoring.md#compatibility-is-enforced)). The official plugins are the
`reeve-iot/reeve-plugin-*` repositories and the native plugins in
[reeve-common-plugins](https://github.com/reeve-iot/reeve-common-plugins), and the official plugin index is
[reeve-iot/reeve-index](https://github.com/reeve-iot/reeve-index).

A plugin declares what it needs (permissions, device types, outbound hosts) and the operator grants it. Before
publishing, read [plugin trust](docs/architecture/security/plugin-trust.md): a native plugin is trusted code that
runs as the backend's operating-system user, and operators are entitled to know what they are consenting to.

## How it is built

```mermaid
flowchart LR
  Web[React SPA] --> Api
  Mobile[Android companion] --> Api
  subgraph Backend [ASP.NET Core]
    Api[Api<br/>controllers, real-time hubs] --> App[Application<br/>use cases, interfaces]
    App --> Domain[Domain<br/>entities, permissions]
    Api --> Infra[Infrastructure<br/>EF Core, auth,<br/>plugin host, workflow engine]
    Infra --> Domain
  end
  Infra --> TS[(TimescaleDB)]
  Infra --> Redis[(Redis)]
  Infra -. loads .-> Plugins[Plugins<br/>own repos, versioned SDK]
  Plugins <-.-> MQ[(Your MQTT broker,<br/>for MQTT integrations)]
  Infra <-. session plane .-> Sidecars[Adapter + bridge sidecars]
```

Dependencies flow inwards. Nothing vendor-specific reaches the core, workflow data flow is strongly typed, and
real-time updates go over SignalR. Reeve ships no MQTT broker: MQTT integrations connect to one you run. The backend is
stateless behind a Redis backplane, so replicas scale horizontally. See the
[architecture](docs/architecture/README.md) and its [constraints](docs/architecture/constraints.md).

## Developing

Building from source needs the .NET 11 SDK and Node.js 26.

```bash
dotnet build Reeve.slnx
dotnet test Reeve.slnx --filter "FullyQualifiedName!~IntegrationTests"

cd frontend
npm ci
VITE_DEV_PROXY_TARGET=http://127.0.0.1:8080 npm run dev   # Vite dev server against the Compose backend
npm run build && npm run lint && npm run typecheck && npm test
```

Integration tests run against real containerised TimescaleDB and Redis, and an unfiltered
`dotnet test Reeve.slnx` runs them too. End-to-end tests drive a real stack with Playwright. A dev container is
included. Read [CONTRIBUTING.md](CONTRIBUTING.md) before your first change and
[docs/development/](docs/development/README.md) for the contributor guides.

## Documentation

The full index is [docs/README.md](docs/README.md).

| | |
|---|---|
| [Architecture](docs/architecture/README.md) | Purpose, building blocks, runtime model, rules and invariants |
| [Reference](docs/reference/README.md) | What Reeve does, module by module |
| [Operations](docs/operations/README.md) | Install, configuration, upgrades, backup, troubleshooting |
| [FAQ](docs/faq.md) | Known problems and common questions |
| [Development](docs/development/README.md) | Building, testing, plugin authoring, CLI, test kit |
| [Security](SECURITY.md), [security architecture](docs/architecture/security/authentication.md) | Posture, trust model, reporting |
| [Changelog](CHANGELOG.md) | Released versions |

## Platforms and licence

Official images are published for linux/amd64 and linux/arm64. The mobile
companion is Android.

Reeve is MIT-licensed but needs TimescaleDB Community edition: it uses compression, retention policies and continuous
aggregates, which are Timescale License features, so the Apache-2.0-only `-oss` edition is not enough. Self-hosting
under the Timescale License is free, including commercially.

Product names and trademarks belong to their owners. Reeve is not affiliated with or certified by them.

[Contributing](CONTRIBUTING.md) · [Code of conduct](CODE_OF_CONDUCT.md) · [Security policy](SECURITY.md)

MIT, see [LICENSE](LICENSE). Bundled third-party works are listed in [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
Inspired by [Home Assistant](https://www.home-assistant.io/), which made home automation accessible to everyone, and
built on .NET, React, PostgreSQL and TimescaleDB.
