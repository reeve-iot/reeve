# Reeve

**You own the home. Reeve runs it.**

Reeve is home automation that lives on your own hardware. Every light, lock and sensor in one place, automations you can
read at a glance, and the right access for everyone under your roof. One small machine with Docker is enough.

[See what it looks like](https://reeve-iot.dev) · [Install it](https://reeve-iot.dev/docs/guide/install-docker/) ·
[Read the guide](https://reeve-iot.dev/docs/)

A reeve was the medieval estate manager: the trusted operator who ran a manor day to day, kept the records and looked
after the rules. This Reeve does the same for your home, quietly enough that most days you'll forget it's there.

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
<td><strong>Dashboard</strong>: every room with its climate, safety and health at a glance, device controls and scene shortcuts.</td>
<td><strong>Workflow editor</strong>: an automation is a drawing. An If / Else block opens each branch on a canvas of its own.</td>
</tr>
<tr>
<td valign="top"><img src="./docs/assets/screenshots/04-energy-tracking.png" alt="Energy page showing the current draw and the top consumers" width="100%"/></td>
<td align="center" valign="top"><img src="./docs/assets/screenshots/03-mobile-app.png" alt="Android companion app home screen: a summary of lights, inside temperature, power and doors, scene shortcuts and favourite devices with their state" width="50%"/></td>
</tr>
<tr>
<td><strong>Energy</strong>: what the home draws at the moment, and which devices draw the most.</td>
<td><strong>Android app</strong>: the state of the home, your scenes and your favourite devices on the first screen.</td>
</tr>
</table>

## Why Reeve

A mini PC, a home server or a Raspberry Pi 4 or 5 with Docker runs a whole house, from 1 GB of free memory. A few
commands install Reeve and the rest happens in the browser, where you can look around in a demo home before you connect
anything of your own.

- You build an automation by joining blocks with lines. Reeve checks it as you go and keeps the earlier versions, in case
  you want to go back.
- Everybody signs in with their own account and sees what you've given them, down to one device at certain hours of the
  day.
- Zigbee, Z-Wave, Matter, Thread, Bluetooth, ESPHome, cameras, TVs and speakers work together with Philips Hue, Shelly,
  Sonoff, TP-Link, WLED, WiZ and other brands. Tasmota and other devices that use Home Assistant's MQTT discovery join
  them.
- Put in the prices from your contract, and Reeve shows what you spend on electricity, gas, water and heat.

Reeve is free and open source, and there's nothing to sign up for. It runs at home, so it keeps going when the internet
is down. If you have a few machines in a Kubernetes cluster, run it on several of them, and one can fail without taking
the automations with it.

More in [why Reeve](docs/guide/why-reeve.md).

## What it does

A closer look, in technical terms.

**Devices.** There are 25 canonical device types with a closed vocabulary of capabilities, and every integration
translates its vendor's names into it, so a lamp is a lamp wherever it comes from. When several integrations report the
same physical device, Reeve can treat them as one logical device, watch the health of each source and fail over between
them.

**Automation.** The visual editor has typed ports, sub-canvases, versioning with a diff, an expression language on block
inputs, error policies per node with try/catch/finally, four concurrency modes, waits that survive a restart, and a C#
scripting block for administrators. A run can start from a state change, a schedule, the sun, a device event, an inbound
webhook, a geofence or something a camera saw.

**Scenes, helpers and blueprints.** A scene sets several devices at once. A helper is a value of your own that
automations can use: a boolean, a number, a counter, a date or a derived expression. A blueprint is a workflow template
to share, with typed inputs that are filled in at installation.

**Access and identity.** Role-based permissions come from a closed catalogue of codes. On top of them you can hide a
device from one person, make it view-only, or allow it at certain times in the household's time zone. People sign in
with a local password or through one or more OpenID Connect providers, with TOTP or WebAuthn as the second factor.
Access tokens can be revoked, and never reach further than their ceiling, their scope and their owner's permissions.

**Cameras.** A camera is a device like any other, under the same access control. Its video reaches the browser through
the backend, or over WebRTC through the optional media plane that Reeve deploys from its panel, and the camera itself is
never exposed to the browser. Recordings are made and kept by the recorder you choose; Reeve passes the picture on and
stores no video.

**Your home in other apps.** A local Matter bridge shows Reeve's devices to Apple Home, Google Home, Alexa, Home
Assistant and any other Matter controller over your own network, with no cloud account to create for Reeve.

**Protocols and brands.** Zigbee, Z-Wave, Matter, Thread, Bluetooth Low Energy, ESPHome, HomeKit accessories, Home
Assistant MQTT discovery, ONVIF, Cast, DLNA, UniFi, Philips Hue, Shelly, Sonoff, TP-Link Kasa and Tapo, Tuya, Meross,
WLED, WiZ, Android TV, Apple TV, Samsung and LG TVs, Sonos, Home Connect, Roborock, FRITZ!Box, Synology and notification
services (webhook, email and push) are all connected by plugins. The [list](docs/guide/plugins.md#which-plugins-there-are)
has them all.

**Energy.** Consumption and cost for electricity, gas, water, sewage and heat, with tariffs written as formulas, prices
that follow the time of day, and fixed costs apart from variable ones.

**Mobile.** The Android app brings Device Controls, Quick Settings tiles for scenes, home-screen widgets, push
notifications and presence, which each person switches on for themselves.

**Operations.** The Helm chart runs any number of backend replicas. They share the work, updates reach every client in
real time whichever replica it is connected to, and when a replica stops, another takes over its part. Plugin workloads
can run as DaemonSets next to the hardware they need. Prometheus metrics, OpenTelemetry traces and Grafana dashboards
are ready for the monitoring you already run.

Full detail: [what Reeve does](docs/reference/requirements.md).

## Running it

### Docker Compose

On a Linux machine with Docker and the Compose plugin:

```bash
git clone --depth 1 --branch v1.7.4 https://github.com/reeve-iot/reeve.git
cd reeve/deploy
./scripts/setup.sh
docker compose up -d --wait
```

1. Open <http://localhost:5173> and sign in as `admin` with the password from
   `deploy/secrets/bootstrap-admin-password`, then set your own. A short wizard asks for the time zone, the language
   and the currency.
2. Switch the menu from **Basic** to **Advanced**, open **Extensions > Plugins > Pools** and choose **Deploy pool**. Give
   it an id and a name (`main` and `Main`, for example) and keep the settings it offers. The pool shows **Connected**
   within a minute.
3. Choose **Make default** on the pool.
4. Install plugins from the **Marketplace** tab on the same page. It fills within a few minutes of the first start.

Reeve runs plugins as containers on the machine's own Docker, and `setup.sh` gives it the Docker socket for that. That
access is powerful: whoever controls Reeve can control the machine, so give administrator rights only to people you
trust. With rootless Docker, neither Reeve nor its plugins have root on the machine. See [the Docker
socket](docs/operations/deployment.md#the-docker-socket), and [reaching Reeve from other
devices](docs/operations/deployment.md#reaching-it-from-other-devices).

To look around in a furnished home first, choose **Seed demo content** in **System > Home settings** once the pool is the
default: it adds rooms, simulated devices, scenes and workflows.

### Kubernetes

On a cluster with a default StorageClass:

```bash
BASE=https://raw.githubusercontent.com/reeve-iot/reeve/v1.7.4/deploy/helm/quickstart

kubectl create namespace reeve
kubectl -n reeve create secret generic reeve-secrets \
  --from-literal=database-password="$(openssl rand -hex 32)" \
  --from-literal=jwt-signing-key="$(openssl rand -hex 64)" \
  --from-literal=oidc-state-signing-key="$(openssl rand -hex 48)" \
  --from-literal=bootstrap-admin-password="$(openssl rand -hex 16)"
kubectl -n reeve apply -f $BASE/database.yaml
helm install reeve oci://ghcr.io/reeve-iot/charts/reeve --version 1.7.4 \
  --namespace reeve -f $BASE/values.yaml
```

Then wait for the backend, read the administrator's password and open the application on <http://localhost:5173>:

```bash
kubectl -n reeve rollout status deployment/reeve-backend
kubectl -n reeve get secret reeve-secrets -o jsonpath='{.data.bootstrap-admin-password}' | base64 -d; echo
kubectl -n reeve port-forward service/reeve-frontend 5173:80
```

Deploy a pool, make it the default and install plugins, as above. For an Ingress, a database with a standby and more
replicas, see the [chart README](deploy/helm/reeve/README.md) and the [operator guide](docs/operations/README.md). For
GitOps, see the [Argo CD `Application` template](docs/operations/deployment.md#argo-cd).

### Images

| Image | Contents |
|---|---|
| `ghcr.io/reeve-iot/reeve-backend` | The backend |
| `ghcr.io/reeve-iot/reeve-frontend` | The web application behind nginx |
| `ghcr.io/reeve-iot/reeve-plugin-pool` | The plugin pool, the process that runs plugins |
| `ghcr.io/reeve-iot/reeve-matter-bridge` | The optional Matter bridge |
| `ghcr.io/reeve-iot/reeve-media-plane` | The optional camera media plane: MediaMTX and the go2rtc remux |

Tags are `1.7.4`, `1.7`, `1` and `latest`; a prerelease image gets only its own tag, such as `1.6.0-rc.1`. Images are
published for linux/amd64 and linux/arm64. The Android companion is an APK attached to each [GitHub
release](https://github.com/reeve-iot/reeve/releases).

### Backup

Reeve fits into the backup you already have: its data is in PostgreSQL, so you can keep the PostgreSQL tools you know,
and [backup and restore](docs/operations/backup-and-restore.md#restoring) has the steps for a restore with them. For
Docker Compose, the scripts in `deploy/scripts` make a backup, check that it can be restored, and restore it, also on
new hardware. The guide sets up a [nightly backup](docs/guide/backup.md) in about ten minutes and lists what to save
beside the database: the settings, the secrets and the pairings of Matter and Bluetooth devices. Every option is in
[backup and restore](docs/operations/backup-and-restore.md).

## Writing a plugin

Every integration is a plugin, and you can write one for whatever Reeve should talk to next. The [contribution
kit](docs/development/plugin-contribution-kit.md) takes you from the template to a published release.

Each plugin lives in a repository of its own, outside this one, and is compiled against the SDK packages on
[nuget.org](https://www.nuget.org/packages/Reeve.PluginAbstractions). The SDK repository,
[reeve-iot/reeve-sdk](https://github.com/reeve-iot/reeve-sdk), holds the packages, the `reeve-plugindev` tool, the
template, the test kit and a minimal example plugin, and documents the
[tool](https://github.com/reeve-iot/reeve-sdk/blob/main/docs/plugin-dev-cli.md) and the [test
kit](https://github.com/reeve-iot/reeve-sdk/blob/main/docs/plugin-testkit.md). A plugin names the SDK it was built on
(`minSdkVersion`), and the backend refuses one built on an SDK it does not provide ([the
declaration](docs/development/plugin-authoring.md#the-declaration) and
[compatibility](docs/development/plugin-authoring.md#compatibility-is-enforced)). The official plugins are the
`reeve-iot/reeve-plugin-*` repositories and the plugins in
[reeve-common-plugins](https://github.com/reeve-iot/reeve-common-plugins) and
[reeve-python-plugins](https://github.com/reeve-iot/reeve-python-plugins), and the official plugin index is
[reeve-iot/reeve-index](https://github.com/reeve-iot/reeve-index).

A plugin declares what it needs (permissions, device types, outbound hosts) and the operator grants it. Read [plugin
trust](docs/architecture/security/plugin-trust.md) before you publish: a plugin is trusted code that runs in its pool
without a sandbox, so tell the people who install yours exactly what it does.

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
  Infra -. loads .-> Plugins[Plugins<br/>own repos, versioned SDK]
  Plugins <-.-> MQ[(Your MQTT broker,<br/>for MQTT integrations)]
  Infra <-. session plane .-> Sidecars[Adapter + bridge sidecars]
```

Dependencies flow inwards. Vendor-specific names stay in the plugins, the data flow of a workflow is strongly typed, and
real-time updates go over SignalR. MQTT integrations connect to the broker you already run. The backend is clustered, so
you scale it by adding replicas. See the [architecture](docs/architecture/README.md) and its
[constraints](docs/architecture/constraints.md).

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

Integration tests run against real containerised TimescaleDB, and an unfiltered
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
| [Questions and fixes](docs/faq.md) | Common questions, and what to do about a specific error |
| [Development](docs/development/README.md) | Building, testing, plugin authoring, CLI, test kit |
| [Security](SECURITY.md), [security architecture](docs/architecture/security/authentication.md) | Posture, trust model, reporting |
| [Changelog](CHANGELOG.md) | Released versions |

## Platforms and licence

Official images are published for linux/amd64 and linux/arm64. The mobile
companion is Android.

Reeve is MIT-licensed. Its database is TimescaleDB Community edition, which is free to self-host, also commercially. Use
that edition and not `-oss`: Reeve relies on its compression, retention policies and continuous aggregates.

Product names and trademarks belong to their owners. Reeve is not affiliated with or certified by them.

[Contributing](CONTRIBUTING.md) · [Code of conduct](CODE_OF_CONDUCT.md) · [Security policy](SECURITY.md)

MIT, see [LICENSE](LICENSE). Bundled third-party works are listed in [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
Inspired by [Home Assistant](https://www.home-assistant.io/), which made home automation accessible to everyone, and
built on .NET, React, PostgreSQL and TimescaleDB.
