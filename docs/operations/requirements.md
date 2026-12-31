# Requirements

What a Reeve installation needs from the machines, the network and the clients. How to install it is in
[Deployment](deployment.md).

## Components

| Component | Required | Notes |
|---|---|---|
| Backend | yes | The whole application. Stateless; any number of replicas behind a balancer, see [Running multiple replicas](running-multiple-replicas.md) |
| Frontend | yes | Static single-page application served by nginx, which also proxies `/api/` and `/hubs/` to the backend |
| PostgreSQL 18 or newer with TimescaleDB | yes | The only persistent store |
| MQTT broker | only for MQTT integrations | Zigbee2MQTT and the other MQTT plugins, which connect to the broker named in their configuration. Any MQTT 3.1.1 or 5 broker works, so you can keep the one you run. The host itself and sidecar workloads never use one |
| Matter bridge sidecar | optional | Exposes Reeve devices to Apple, Google, Alexa and Home Assistant; see [Matter bridge](matter-bridge.md) |
| Camera media plane (MediaMTX and go2rtc) | optional | One shared media server for cameras and viewers, deployed by Reeve as an application on Docker or Kubernetes; see [the camera media plane](media-plane.md) |
| Workload sidecars | per plugin | Plugin-declared containers run under the Kubernetes, Docker or manual provider |
| Plugin pool | for plugins | A container that runs plugin types apart from the backend; Reeve deploys it; see [plugin pools](plugin-pools.md) |

Everything around these components can be what you already run: your OpenID Connect provider beside Reeve's own accounts,
your reverse proxy for TLS, your metrics and tracing stack ([Observability](observability.md)) and your PostgreSQL backup
([Backup and restore](backup-and-restore.md)).

## Platform

- **Images.** The published images (`ghcr.io/reeve-iot/reeve-backend`, `reeve-frontend`, `reeve-matter-bridge` and `reeve-media-plane`) are multi-architecture images for linux/amd64 and linux/arm64. The backend image is built on Microsoft's
  `aspnet:11.0` image, whose userland is Ubuntu 26.04 LTS (glibc 2.43, OpenSSL 3.5); an image you derive from it
  installs Ubuntu 26.04 packages. The machine's own distribution does not matter to the containers.
- **Kernel.** Linux 6.12 or later with Landlock is recommended on the machines that run plugin pools, because it is what
  keeps [native plugins](plugin-pools.md#native-plugins-in-a-pool) from the files and processes of the pool and of each
  other. They run without it, and the pool logs a Warning.
- **One architecture for backend and pools.** A native plugin is installed for the platform of the backend, so in a
  Kubernetes cluster with amd64 and arm64 nodes keep the backend and the pools on one of them.
- **Docker Compose.** Linux with Docker Engine and the Compose plugin, and `openssl` for the setup script. Reeve
  runs pools and plugin containers through the daemon's socket, which `setup.sh` sets up; rootless Docker works too. See [The Docker socket](deployment.md#the-docker-socket). Podman works best-effort through its
  Docker-compatible socket.
- **Kubernetes.** Kubernetes 1.30 or newer (the chart's `kubeVersion`) and Helm 3.8 or newer. The backend pod's `preStop` hook is the
  native sleep action, which needs 1.30. Optional pieces the chart can use: an ingress
  controller (the chart's annotations target ingress-nginx), the External Secrets Operator, the Prometheus
  Operator for the ServiceMonitor, Multus for network attachments, and a PostgreSQL operator such as CloudNativePG. Workload user namespaces need Kubernetes 1.33 or newer and a
  runtime that supports them (idmap mounts for tmpfs need Linux 6.3 or newer). A workload with a pinned
  `security.appArmorProfile` runs only on nodes that have AppArmor enabled and the profile loaded.
- **Building from source.** The .NET 11 SDK and Node.js 26; see
  [Getting started](../development/getting-started.md).

## Processor

The backend runs on .NET 11, which needs a 64-bit processor: any arm64 one, or an x64 one at x86-64-v2 or above. The
backend image is published ReadyToRun: the host and the framework ship precompiled for the .NET 11 ReadyToRun target, and
a processor below that target runs the same image by compiling that code just in time instead. Every feature works there
as well. Only the boot and the first requests take longer, and steady running is the same.

| Processor | Runs Reeve | Start-up |
|---|---|---|
| x64 at x86-64-v3 (x86-64-v2 plus AVX, AVX2, BMI1, BMI2, F16C, FMA, LZCNT and MOVBE) | yes | Precompiled code is used |
| x64 at x86-64-v2 (CX16, POPCNT, SSE3, SSSE3, SSE4.1 and SSE4.2) without the x86-64-v3 set | yes | Slower: the host and framework code is compiled just in time |
| x64 below x86-64-v2 (no SSE4.2 or POPCNT) | **no** | The .NET runtime refuses to start, printing that the CPU is missing baseline instruction sets |
| arm64 with LSE atomics (Armv8.1 and newer) | yes | Precompiled code is used |
| arm64 without LSE (Armv8.0) | yes | Slower, as for x86-64-v2 |
| 32-bit (x86, armv7), including a 32-bit system on a 64-bit processor | **no** | No image is published for it |

A processor's name or family does not tell its level. Check the machine itself:

- **x64.** On a system with glibc 2.33 or newer, `ld.so --help` (or `/lib64/ld-linux-x86-64.so.2 --help`)
  ends with the levels the processor supports, marked `supported`. Without that, run it in the backend's
  base image: `docker run --rm --entrypoint ld.so mcr.microsoft.com/dotnet/aspnet:11.0 --help`.
  `x86-64-v3 (supported, searched)` means precompiled code; only `x86-64-v2` means the slower start; neither
  means Reeve does not run. The flags behind them are in `/proc/cpuinfo`: `sse4_2` and `popcnt` for the
  minimum, `avx2`, `bmi2`, `fma`, `f16c`, `movbe` and `abm` (LZCNT) for the precompiled code.
- **arm64.** `grep -m1 Features /proc/cpuinfo` lists `atomics` when the processor has LSE.

Docker and Kubernetes pull the image that matches the node's architecture. The backend image for arm64 is
compiled for arm64; see [Image builds](../development/image-builds.md#readytorun). On a slow machine that compiles
its start-up just in time, raise `Hosting:StartupTimeoutSeconds` (300 s) if the start runs into it and ends with exit code
75; see [first start, start and stop](configuration.md#first-start-start-and-stop).

## Sizing

The minimum is 1 GB of free memory, for one replica each of the backend, the database, the frontend and the plugin pool.
Each further replica adds its own.

The limits of the Compose stack are ceilings, not what it uses:

| Service | Memory limit |
|---|---|
| Backend | 1 GiB |
| PostgreSQL | 512 MiB (`shared_buffers=128MB`, `max_connections=100`) |
| Frontend | 64 MiB |
| Matter bridge | 512 MiB |
| Media plane (MediaMTX and the go2rtc remux in one container) | 1 GiB limit, 128 MiB requested |

A plugin that runs a container of its own, such as Matter, adds that container and its limit.

In one measurement of a small home on Compose, over two hours of steady use, the backend held 580 to 650 MB, PostgreSQL
130 to 160 MB and a plugin pool with one active plugin 160 to 180 MB.

The chart requests 250m CPU and 512 MiB for each backend replica, limited to 1 CPU and 1 GiB. Plugins run in a
[pool](plugin-pools.md), a workload of its own that requests 100m CPU and 256 MiB and is limited to 2 CPU and 1 GiB
([its settings](plugin-pools.md#settings-of-the-pool)), so one backend replica and a pool of one replica request 350m
CPU and 768 MiB between them. Each replica of a pool has these requests and limits of its own; an install or update
holds its new artifact beside what is already resident. Raise the pool's resources in its workload's settings with the
number of plugins. In one measurement of a pool with 17 plugin types installed and 15 instances running, none of them
attached to a real device, the pool process held about 160 MiB, flat over two hours, and the container's memory, which
is what the limit counts, was between 434 and 552 MiB in the samples, about half of the chart's 1 GiB limit; the
measured stack set no limit. Devices and their traffic add to that, so leave some room above these figures. Disk use is
dominated by telemetry history and its retention; see [History and retention](configuration.md#history-and-retention).

### Device reports a replica takes

A report is one state update of one device. The current state of a device is held in memory and stored within 250 ms,
together with that of other devices, so a report costs no statement of its own for it. The history of values that
changed is stored once a second, together for all devices. Measured with 100 devices, a local PostgreSQL and the chart's limits of
1 CPU and 1 GiB for each replica:

| Load | Reports per second at most | Processor at 200 reports per second |
|---|---|---|
| Reports with a changed value | 7100 | 10% |
| Reports that repeat the value | 15900 | 8% |
| Camera detections | 9200 | 18% |
| Changed values, one workflow run waiting on each device | 6200 | 39% |
| Changed values, one expression helper without a debounce on each device | 6600 | 12% |
| Changed values, every other report fires a trigger whose automation starts no run | 6500 | 12% |
| Changed values, two replicas, all devices held by the one that does not receive the reports | 4500 | 25% on the receiving replica, 23% on the other |

The processor shares include the background work of the backend, about 5% once it has settled. The shares for camera
detections, for waiting runs and for two replicas were taken in the first minutes after the start, when the backend
still does other work, so they are upper bounds. The others are those of a settled backend. Without a helper and a
trigger, the median time from a report to its push at 200 reports per second was 11 to 19 ms, and nothing was dropped.
The rows come from two series of measurements with different load generators, so small differences between them mean
little. These are short runs on a fast x64 machine with PostgreSQL on processors of its own, so expect less on a small
board.

Runs that wait on the same device add up. Each report wakes every run that waits on the reported property, also when the
value is the same. A wake that does not end the wait is three statements and about 1 ms of the database's processor time,
so fifty runs waiting on a device that reports once a second are 150 statements per second. An evaluation of an expression
helper that reads only devices takes their states from memory and asks PostgreSQL for a device's description only when
the replica's copy changed or is older than two minutes. A value or status that changed is stored with those of other
helpers within 250 ms; a debounce longer than the time between two reports lowers the number of evaluations.

A state-change trigger that fires sends PostgreSQL one statement, which looks for runs that wait for it. When the other
conditions of the automation are not met, that is all, apart from the description of a device that a condition reads,
when the replica's copy changed or is older than two minutes. A fire that starts a run costs far more, about 50
statements for a workflow of one block.

Watching for silent devices costs no statement for a report. It reads the report times with one statement when it starts
and loads the devices it has not seen yet; after a restart a silent device that no replica holds is read once more.

### Less memory for the backend

Two settings of the .NET runtime lower what the backend holds. Reeve leaves both at the defaults
of ASP.NET Core, which favour throughput, because the better choice depends on the machine:

| Variable | Effect |
|---|---|
| `DOTNET_gcServer=0` | Uses the workstation garbage collector. It has an effect from two processors up: with one, as under the chart's default limit of 1 CPU, .NET uses it anyway. The Compose stack sets no processor limit, so there it counts |
| `DOTNET_TieredPGO=0` | Leaves out the profile-guided recompilation of hot code. It has an effect on any number of processors |

Measured on a new installation of 1.7.4 without plugins, as memory the system cannot take back:

| Processors | Setting | Idle | Peak under API requests | Processor time per request |
|---|---|---|---|---|
| 4 | none | 242 MB | 341 MB | 2.46 ms |
| 4 | both | 207 MB | 242 MB | 2.52 ms |
| 1 | none | 247 MB | not measured | not measured |
| 1 | `DOTNET_TieredPGO=0` | 224 MB | not measured | not measured |

These are single short runs on a fast x64 machine with an empty database. A home with many devices may pay more
processor time for the smaller footprint, so compare both on your own machine.

On Helm:

```yaml
backend:
  extraEnv:
    - name: DOTNET_gcServer
      value: "0"
    - name: DOTNET_TieredPGO
      value: "0"
```

On Compose, in an override file of your own that you pass last with `-f`, on every backend service:

```yaml
services:
  backend:
    environment:
      DOTNET_gcServer: "0"
      DOTNET_TieredPGO: "0"
```

A change restarts the backend. The variables reach the backend only; a plugin pool keeps its own environment.

## Database

- PostgreSQL 18 or newer with the TimescaleDB extension.
- TimescaleDB Community edition, not an `-oss` image: Reeve uses compression, retention policies and continuous
  aggregates, which come under the Timescale License. Self-hosting under that license is free, including commercially.
  Reeve itself is MIT-licensed.
- The application's role needs `CREATE` on its database: the backend keeps the cluster store (which replicas of the
  backend and of the plugin pools are running, and what they save for themselves) in the
  schema `cluster` of the application database, installs and replaces its tables itself, and needs no backup for it. It
  can live in another database instead (`ConnectionStrings:ClusterStore`), which needs no TimescaleDB. See
  [the cluster store](deployment.md#the-cluster-store).
- `transaction_timeout` and `statement_timeout` at 0 for the application role, the database and the server:
  a timeout cuts a long migration or the upload of a large object.
- With a standby, asynchronous replication, or synchronous replication that prefers availability; see
  [PostgreSQL with a standby](deployment.md#postgresql-with-a-standby-cloudnativepg).
- Enough `max_connections` for every replica's pools; see [Database](configuration.md#database).
- Over TLS, `ssl_groups` listing the hybrid group first, for example
  `ssl_groups = 'X25519MLKEM768:X25519:prime256v1'` on a server built with OpenSSL 3.5 or newer. PostgreSQL 18's
  default list is classical only, so the backend, which offers the hybrid, otherwise agrees on X25519.

## Network

- **One origin.** Browsers reach the frontend, which proxies the API; the backend is not published on its
  own. A reverse proxy in front must pass WebSocket upgrades on `/hubs` and `/ws/workloads`, keep read
  timeouts above the 25-second workload heartbeat, and must not compress the API or hub paths; see
  [Ingress](deployment.md#ingress).
- **A hybrid key exchange at your TLS edge.** The edge should offer X25519MLKEM768 (X25519 combined with ML-KEM-768),
  so that recorded traffic stays unreadable to a future quantum computer; current Chrome, Firefox and Safari offer it.
  nginx built with OpenSSL 3.5 or newer does by default, and so do Traefik and Caddy built with Go 1.24 or newer, unless
  their group or curve list is set by hand. The backend's own outbound TLS already offers it; see
  [key exchange](../architecture/security/network-egress.md#key-exchange).
- **HTTPS and a domain for passkeys.** The WebAuthn relying-party id is a registrable domain or
  `localhost`, never an IP address, and browsers allow passkeys only in a secure context. Passkeys in the
  Android app also need `/.well-known/assetlinks.json` served as JSON; see
  [Passkeys on the Android app](deployment.md#passkeys-on-the-android-app).
- **Matter bridge.** IPv6 and mDNS on the LAN segment shared with the controllers, host networking or a LAN
  attachment, and UDP 5540, TCP 5540 and UDP 5353 open from the LAN.
- **Media plane.** Port 8189, UDP and TCP, reachable from viewers at that same number: published on the Docker host or
  through a `LoadBalancer` Service, or reached on the host network or an operator network. Hardware transcoding needs
  a VA-API render device on Docker, or a GPU device plugin on Kubernetes.
- **Hardware integrations.** Radios and Bluetooth live on labelled nodes or the Docker host, with the host
  prerequisites (Bluetooth daemon, tun module, stable serial links, unfiltered multicast) in place; see
  [Node preparation](deployment.md#node-preparation).

## Clients

- **Web.** A current desktop or mobile browser.
- **Android app.** Android 8.0 (API 26) or newer, with Google Play services: passkeys need its credential
  provider, and Matter and Thread onboarding use its Home and Thread network services.
  - Quick Settings tiles work on every supported version. From Android 13 the app can also offer to add one for you.
  - Location reporting needs precise location "While using the app". It goes on in the background after you leave
    the app, with a permanent notification.
  - On Android 17 and newer the app needs the "Nearby devices" permission to reach a server on the local network.
  - The baby monitor needs full-screen notifications, exact alarms, exemption from battery optimisation and
    access to Do Not Disturb, which the app requests when the feature is enabled.
  - Matter commissioning from the phone needs the Bluetooth scan and connect permissions (and fine location
    for the scan).
  - Camera and baby-monitor pages start media only after a tap, because the Android WebView requires a user
    gesture. By default each backend replica serves three viewers of a camera at once
    (`Cameras:Media:MaxViewersPerCamera`).
  - The supported build for a phone is the signed Release APK attached to each GitHub Release.

The mobile app is described in [Mobile](../reference/mobile.md).
