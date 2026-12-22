# Operating Reeve

The guide for whoever deploys Reeve, runs it and repairs it. What Reeve is and why it is built this way is
in [Architecture](../architecture/README.md).

| Situation | Page |
|---|---|
| Checking what the machines, network and phones need | [Requirements](requirements.md) |
| Standing up an installation on Compose or Kubernetes | [Deployment](deployment.md) |
| Deciding what to set; what an option, env var or Helm value means; what its default does | [Configuration](configuration.md) |
| Installing and tuning the Helm chart: database, Redis, secrets, ingress, shutdown timings | [Helm chart settings](helm-values.md) |
| Declaring settings in files instead of the admin panel, and switching operations off | [Managed configuration](managed-configuration.md) |
| Workload gateway, orchestrator and plugin roll settings | [Workloads configuration](workloads-configuration.md) |
| Moving stored credentials to Vault or OpenBao | [Secrets](secrets.md) |
| Running more than one backend replica | [Running multiple replicas](running-multiple-replicas.md) |
| Exposing devices to Apple, Google, Alexa or Home Assistant | [Matter bridge](matter-bridge.md) |
| Running plugin types in a container of their own, apart from the backend | [Plugin pools](plugin-pools.md) |
| Running the shared camera media plane, and reaching cameras from outside the home | [Media plane](media-plane.md) |
| Protecting the data and getting it back | [Backup and restore](backup-and-restore.md) |
| Moving to a new version, or rolling one back | [Upgrading](upgrading.md), [Changelog](../../CHANGELOG.md) |
| Metrics, traces, logs, alert thresholds | [Observability](observability.md) |
| Something is broken | [Troubleshooting](troubleshooting.md), [FAQ](../faq.md) |

## The moving parts

| Component | Role | Losing it costs |
|---|---|---|
| Backend | The whole application. Stateless; scales horizontally | Everything, until it restarts |
| Frontend | Static single-page application served by nginx, which proxies the API | The browser client |
| PostgreSQL with TimescaleDB | The only persistent store: devices, users, automations, integration metadata, the audit trail, all time-series history | Everything. This is the backup surface |
| Redis | Sign-in challenges, cache, queues, cross-replica coordination | A restart; a sign-in in progress starts again. No data |
| MQTT broker | Only MQTT plugins (Zigbee2MQTT, Home Assistant MQTT discovery, Frigate detections, the discovery host). Sidecar workloads never use it | Those integrations, until it returns |
| Workloads | Plugin-declared sidecar containers under the Kubernetes, Docker or manual provider | The integrations that need a pinned radio or a heavy runtime |
| [Matter bridge](matter-bridge.md) | Optional sidecar exposing Reeve devices over Matter | Ecosystem control; its fabric volume is backup-worthy |
| [Camera media plane](media-plane.md) | Optional shared media server for cameras and viewers, deployed by Reeve as an application | Live view through the plane, until it restarts |
| [Plugin pool](plugin-pools.md) | Optional container that runs plugin types apart from the backend | The plugins assigned to it, until it connects again |

Reeve exports observability and delegates backup; it bundles neither. There is no in-app backup button, no
bundled Prometheus, no bundled identity provider and no bundled TLS terminator. Bring your own, or use the
tooling you already run.

## Standing operator rules

- **Back up PostgreSQL yourself, and test the restore.** Nothing in the product does it for you, and nothing
  warns you that it has not happened.
- **Move an installation with a database backup.** There is no in-app transfer; restore the backup on the
  new host, as in [Moving an installation to new hardware](backup-and-restore.md#moving-an-installation-to-new-hardware).
- **Take a backup and render the chart before every upgrade**, and read [Upgrading](upgrading.md) for
  whether the release rolls or needs a full stop.
- **Grant `workloads.approve` as if it were node root.** It approves privileged containers, device
  passthrough and host paths.
- **Add the Docker workloads overlay only if you run workload sidecars on Docker.** The base Compose stack
  holds no Docker socket; `docker-compose.docker-workloads.yml` mounts it, which gives the backend, and every
  native plugin in it, root on the host. See [The Docker socket](deployment.md#the-docker-socket).
- **Install a native plugin only from a publisher you would trust to run any program on the host.** Nothing
  sandboxes a native plugin; network policy and an egress firewall are the only containment. See
  [Plugin trust](../architecture/security/plugin-trust.md).
- **Alert on `/health/details`, not on readiness.** Readiness covers PostgreSQL, safe mode and the replica's cluster state; Redis and the read replica never fail it.
