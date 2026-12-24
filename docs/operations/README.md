# Operating Reeve

Everything an administrator needs to install Reeve, set it up, keep it running and move it to the next version. How it is
built, and why, is in [Architecture](../architecture/README.md).

| Situation | Page |
|---|---|
| Checking what the machines, network and phones need | [Requirements](requirements.md) |
| Standing up an installation on Compose or Kubernetes | [Deployment](deployment.md) |
| Deciding what to set; what an option, env var or Helm value means; what its default does | [Configuration](configuration.md) |
| Installing and tuning the Helm chart: database, secrets, ingress, shutdown timings | [Helm chart settings](helm-values.md) |
| Declaring settings in files instead of the admin panel, and switching operations off | [Managed configuration](managed-configuration.md) |
| Workload gateway and orchestrator settings | [Workloads configuration](workloads-configuration.md) |
| Moving stored credentials to Vault or OpenBao | [Secrets](secrets.md) |
| Running more than one backend replica | [Running multiple replicas](running-multiple-replicas.md) |
| Exposing devices to Apple, Google, Alexa or Home Assistant | [Matter bridge](matter-bridge.md) |
| Running plugin types in a container of their own, apart from the backend | [Plugin pools](plugin-pools.md) |
| Running the shared camera media plane, and reaching cameras from outside the home | [Media plane](media-plane.md) |
| Protecting the data and getting it back | [Backup and restore](backup-and-restore.md) |
| Moving to a new version, or rolling one back | [Upgrading](upgrading.md), [Changelog](../../CHANGELOG.md) |
| Metrics, traces, logs, alert thresholds | [Observability](observability.md) |
| Finding the cause of an error, and the fix | [Troubleshooting](troubleshooting.md), [FAQ](../faq.md) |

## The moving parts

| Component | Role | What depends on it |
|---|---|---|
| Backend | The whole application. Stateless; scales horizontally | All of Reeve |
| Frontend | Static single-page application served by nginx, which proxies the API | The browser client |
| PostgreSQL with TimescaleDB | The only persistent store: devices, users, automations, integration metadata, the audit trail, all time-series history | All of Reeve. This is what you back up |
| MQTT broker | Only MQTT plugins (Zigbee2MQTT, Home Assistant MQTT discovery, Frigate detections, the discovery host). Sidecar workloads never use it | Those integrations |
| Workloads | Plugin-declared sidecar containers under the Kubernetes, Docker or manual provider | The integrations that need a pinned radio or a heavy runtime |
| [Matter bridge](matter-bridge.md) | Optional sidecar exposing Reeve devices over Matter | Control from the ecosystems. Back up its fabric volume |
| [Camera media plane](media-plane.md) | Optional shared media server for cameras and viewers, deployed by Reeve as an application | Live view through the plane |
| [Plugin pool](plugin-pools.md) | Optional container that runs plugin types apart from the backend | The plugins assigned to it |

Reeve works with the tooling you already run: Prometheus and OpenTelemetry for metrics and traces, any OpenID Connect
provider for sign-in, your reverse proxy or Ingress for TLS, and PostgreSQL tools for backup.

## Standing operator rules

- **Schedule a PostgreSQL backup, monitor the job and test the restore.** Let the scheduler or the monitoring you already
  run tell you when a backup did not happen. The scripts are in [Backup and restore](backup-and-restore.md).
- **Move an installation with a database backup.** Restore the backup on the
  new host, as in [Moving an installation to new hardware](backup-and-restore.md#moving-an-installation-to-new-hardware).
- **Take a backup and render the chart before every upgrade**, and read [Upgrading](upgrading.md) for
  whether the release rolls or needs a full stop.
- **Grant `workloads.approve` as if it were node root.** It approves privileged containers, device
  passthrough and host paths.
- **Know what the Docker socket grants.** On Compose the backend holds the machine's Docker socket, so Reeve can run
  plugins. Whoever controls the backend controls that Docker. Use rootless Docker, or the Manual provider, where that is
  too much. See [The Docker socket](deployment.md#the-docker-socket).
- **Install a plugin only from a publisher you would trust to run any program on the host.** A plugin is trusted code
  and does not run in a sandbox: the only limits on it are the ones you set with a network policy and an egress
  firewall. See [Plugin trust](../architecture/security/plugin-trust.md).
- **Alert on `/health/details`, not on readiness.** Readiness says that the replica has started and serves; PostgreSQL and the read replica never fail it.
