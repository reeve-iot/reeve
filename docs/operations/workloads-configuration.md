# Workloads configuration

Plugin pools, [applications](../architecture/applications.md) such as the Matter bridge, and the adapters some plugins
bring along run in containers or pods of their own. Reeve calls them workloads. On Docker and Kubernetes it deploys and
updates them for you; with the Manual provider it writes the files and you run them. This page lists the settings behind
that, and the defaults suit a stock deployment.

How workloads work is explained in [workloads](../architecture/workloads.md), and the rest of the settings are in
[configuration](configuration.md).

## Settings

| Setting | Default | Effect |
|---|---|---|
| `Workloads:DefaultStorageClassName` | unset | The StorageClass the Kubernetes provider uses by default. Read only while the workload settings have never been saved. Ignored while `Managed:WorkloadProviders` is set, and reported as `configuration.invalid`. The host still starts |
| `Workloads:Gateway:*` | | The workload gateway. See [the workload gateway](#the-workload-gateway) |
| `Workloads:GatewayEndpoint:*` | | The address Kubernetes and Docker adapters dial. See [the gateway endpoint](#the-gateway-endpoint) |
| `Workloads:OrphanSweep:Enabled` | `true` | The background step `workload-orphans`, which removes workloads that no plugin instance and no application owns |
| `Workloads:OrphanSweep:Interval` | `00:05:00` | How often it runs. Must be longer than zero, or the start is refused |
| `Workloads:OrphanSweep:MaxOrphansPerPass` | `5` | Most workloads it removes in one pass. When more have no owner, it removes none |
| `Workloads:ProductImages:Components:<component>:Ref`, `Tag`, `Digest` | `matter-bridge`: `Ref` `ghcr.io/reeve-iot/reeve-matter-bridge`; `plugin-pool`: `Ref` `ghcr.io/reeve-iot/reeve-plugin-pool`; `media-plane`: `Ref` `ghcr.io/reeve-iot/reeve-media-plane`; for each `Tag` the running Reeve version | The image an application's `image.component` runs. A `plugin-pool` override should name the backend's own build: a pool of another build is served, calls between the builds may fail, and an alert names the pool after 10 minutes. `Ref` carries no tag, so a registry mirror applies to it. With `Digest` the render pins by digest; a tag alone renders as it is. A component with no entry fails closed at render |
| `Workloads:Reconciler:*`, `Workloads:UpdateWalk:*`, `Workloads:UpdateHistory:*`, `Workloads:Repairs:*` | | See [reconciler and repair thresholds](#reconciler-and-repair-thresholds) |

Node-local workload state lives under `/var/lib/reeve/workloads/{pluginTypeId}/{workloadId}`. The provider fixes this root. It is not a setting.

## The workload gateway

`Workloads:Gateway` needs no configuration for a stock deployment. A value out of range stops the start.

| Setting | Default | Range | Effect |
|---|---|---|---|
| `HelloTimeoutSeconds` | `10` | 1-120 | How long a new connection may take to send its hello |
| `ServerPingSeconds` | `25` | 1-60 | How often the gateway pings a session. At every second ping it also checks that the session's token is still valid |
| `HandshakeRateLimitPermits` | `20` | 1-10000 | Handshakes one source may attempt per window |
| `HandshakeRateLimitWindowSeconds` | `60` | 1-3600 | The window |
| `ReauthWindowSeconds` | `300` | 30-86400 | A session this close to its token's expiry is sent one reauth frame |
| `CommandTimeoutSeconds` | `30` | 1-300 | How long a command sent from another replica waits for its response before it times out. |
| `RecentHandshakeFailureWindowHours` | `24` | 1-8760 | How long a failed handshake counts as recent on System status and in the gateway-status endpoint. Older failures are not counted or listed |

### Sidecar environment

Every sidecar reads these variables:

| Variable | Default | Effect |
|---|---|---|
| `REEVE_GATEWAY_URL` | required | `wss://<host>/ws/workloads/{instanceId}`. The instance id in the path is the session identity |
| `REEVE_WORKLOAD_TOKEN` | required | The per-instance bearer. Sent in the `Authorization` header only, never in a query string |
| `REEVE_SPEC_HASH` | empty | Echoed in the handshake so an update can be certified against the rollout it produced. Empty skips the check |

The manifest's `health.heartbeatSeconds` defaults to `30` and is part of the spec hash. A session is dead when no
frame has arrived for more than three times this value, and never sooner than 90 s. A workload that declares
`privileges.callsBackendRest` also reads `BackendBaseUrl`, the backend's REST address.

### Tokens and approval

- Workload tokens are stored hashed, carry no permission codes and are never logged.
- Rotating a token revokes the old value at once and closes any live session on it. When the replica that holds the session misses the message, the session closes at its next token check, within about 50 s, or later while the database is away.
- A Docker or Kubernetes workload is re-applied with a fresh token on its next permitted apply, with no operator action. The token the rotation returns stays valid, but that workload does not use it.
- A manual workload, or one handed over to manual management, keeps the revoked token until its artifact is rendered and applied again.
- Parameter edits, token rotation and workload commands are refused while an update is in flight on that instance.

The `workloads.approve` permission covers privileged approvals, provider settings, force adoption, revealing or rotating a
token, and the dangerous global toggles. **Granting it is roughly granting node-root authority.** Without it, every escalating
change and every return of a live credential fails.

## The gateway endpoint

| Setting | Default | Effect |
|---|---|---|
| `Workloads:GatewayEndpoint:BackendServiceName` | `reeve-backend` | The backend Service a Kubernetes adapter pod dials when the Kubernetes gateway URL is blank: `ws://<name>.<namespace>.svc.cluster.local`, port 80. The Helm chart sets it to its own Service (`<fullname>-backend`). Set it yourself only outside the chart. On Docker it is the backend's container hostname |
| `Workloads:GatewayEndpoint:BackendNamespace` | unset | Pins the namespace in that URL. Unset, the backend reads its own pod's namespace. Adapters in a remote cluster cannot resolve in-cluster DNS, so they need a gateway URL |
| `Workloads:GatewayEndpoint:DefaultNamespace` | `reeve` | Used only when the pod's namespace cannot be read and the Kubernetes settings name none |
| `Workloads:GatewayEndpoint:BackendPort` | `8080` | Docker only: `ws://<BackendServiceName>:<port>`, the address of a workload on the Docker network |
| `Workloads:GatewayEndpoint:BackendPublishedPort` | unset | Docker only: the port the backend is published on, on the machine's loopback. A workload on the host network dials `ws://127.0.0.1:<port>`. The overlay `docker-compose.docker-workloads.yml` sets it to `BACKEND_PORT`. Unset, such a workload gets the same address as the others |
| `Workloads:GatewayEndpoint:BackendServicePort` | `80` | Kubernetes only: the Service port in that URL. The URL carries `:<port>` only when it is not 80. The chart does not set it, so a chart `service.backend.port` other than 80 needs this key or a gateway URL |

This section is validated on first use, not at start.

## The orchestrator settings

The workload settings under Integrations, Workloads are three records. Each is saved on its own, with its own Save
button. A save leaves unsaved edits in the other sections alone.

The reconciliation pause has no Save button. Ticking it asks for confirmation, because a pause stops installs,
updates and drift repair for every workload. Unticking resumes at once.

Every save route needs `workloads.approve` and answers with the whole settings document, secrets masked.

| Method | Path | What it does |
|---|---|---|
| `GET` | `/api/integrations/workload-orchestrator` | Returns `workloadProviders`, `workloadOrchestrator` and `reconciliationPaused`. Needs `integrations.view` or `integrations.manage`; `workloadProviders` and `workloadOrchestrator` are present only with `integrations.manage` or `workloads.approve` |
| `PUT` | `/api/integrations/workload-orchestrator/providers/{provider}` | Replaces one provider's entry, gateway URL included. The body is the bare entry. A provider that is not compiled into the build answers `400` |
| `PUT` | `/api/integrations/workload-orchestrator/selection` | Replaces the selected provider and the registry mirrors |
| `PUT` | `/api/integrations/workload-orchestrator/reconciliation-paused` | `{ "paused": true }` or `false`, the global pause |
| `GET` | `/api/integrations/workload-orchestrator/gateway` | Returns `{ dockerGatewayUrl, kubernetesGatewayUrl, manualExternalGatewayUrl }`, read-only. Needs `integrations.manage` |

### Saving a provider entry

An entry is a replace.

- A key you leave out takes its default.
- A secret you omit, or send as the mask `***`, keeps its stored value. An explicit `null` clears it.
- A gateway URL you omit is kept. A gateway URL sent as `null` is cleared.
- An entry with no fields means the provider's defaults, apart from the secrets it keeps.
- The panel's form sends every key it shows, so a `bearer` registry auth scheme survives a save. A credential row with a blank token is never posted. Retyping a kubeconfig replaces the stored secret.
- A connection test that reaches the cluster but cannot list nodes is a warning, not a failure.

Entry and selection saves are judged before they are written, and a refusal writes nothing. A save is applied at once or refused.

| Refusal | Status | When |
|---|---|---|
| `provider_switch_blocked` | 409 | The selection moves to another provider while instances still run on the current one. The body lists them |
| `provider_in_use` | 409 | An entry is relocated or dropped while instances or retained volumes are bound to it. The body lists the entries with their instances and volumes |
| unavailable | 400 | The selection names a provider that is not compiled into this build |

Every compiled-in provider counts as configured. An entry with no fields means its defaults.

Relocating means changing where workloads run: the namespace, connection mode or API server of a Kubernetes entry, or the socket of a Docker one. The Manual entry has no placement.

- Relocating an entry that nothing uses is saved, the active provider's included.
- An instance in any state, a terminating one too, or a retained volume bound to the entry blocks the relocation. Uninstall the instances with data retention, purge or restore the retained volumes the refusal lists, then save again.
- The active provider's entry cannot be dropped while it is selected.
- Rotating a credential that resolves to the same server, and editing a network name, volume prefix or gateway URL, are not relocations. A kubeconfig that points at another API server is.

The pause is state, not configuration, so you can pause while another section is refused. A stored secret left unprotected
stops every save, the pause included.

### The gateway URLs

The three addresses a sidecar dials are keys of the provider entries: `gatewayUrl` on the Docker and Kubernetes entries
and `externalGatewayUrl` on the Manual one. Set them with the entry on the provider form.

A value is stored as written and the save validates nothing. An address that cannot work is reported where it is used:

- The install preflight of a Docker or Manual workload reports it as a failed check.
- The provider form's connection test reports it in its result.
- Rendering a Manual workload's artifacts answers `400`.

A Docker gateway URL applies to every Docker workload, those on the host network included. Leave it blank and each gets
the address that works on its network ([the gateway endpoint](#the-gateway-endpoint)).

The Kubernetes entry is used as written. See [workloads](../architecture/workloads.md).

## Managed workload settings

The deployment can declare the provider entries and the selection in two separate sections. Reeve writes them into the
ordinary workload settings ([declared workload settings](managed-configuration.md#declared-workload-settings)). Declare
either, both or neither. A feature that is not declared is edited in the panel, and the other feature's declaration is
judged against it.

| Section | Holds |
|---|---|
| `Managed:WorkloadProviders` | The provider entries (Docker, Kubernetes, Manual) |
| `Managed:WorkloadOrchestrator` | The selected provider and the registry mirrors |

While a feature is managed, its panel section is read-only and its write routes answer `409 feature_managed`. The
reconciliation pause is never declared. It stays a database write and is always allowed.

### Providers

A provider is configured exactly when its key is declared with at least one setting. An empty object (`"Manual": {}`) is
refused as a shape error naming the provider. To declare a provider with no real setting, use an empty value:
`"ExternalGatewayUrl": ""` for `Manual`, `"SocketUri": ""` for `Docker` or `"ConnectionMode": "inCluster"` for
`Kubernetes`. A provider that is not declared cannot be selected. Only `Docker`, `Kubernetes` and `Manual` can be declared.

| Key | Fields |
|---|---|
| `Docker` | `SocketUri`, `NetworkName`, `GatewayUrl`, `RegistryCredentials` (a list of `HostPattern`, `Username`, `Token` and `AuthType`, `basic` or `bearer`) |
| `Kubernetes` | `Namespace`, `ConnectionMode` (`inCluster` or `remoteKubeconfig`), `Kubeconfig`, `KubeconfigContext`, `DefaultStorageClassName`, `ImagePullSecretName`, `AllowUnsupportedOverrides`, `GatewayUrl` |
| `Manual` | `ExternalGatewayUrl` |

### Selection

| Key | Default | Effect |
|---|---|---|
| `Provider` | required | `docker`, `kubernetes` or `manual`. There is no automatic detection, and an empty value is refused |
| `Mirrors` | empty | A list of `MatchRegistry` and `MirrorRegistry` |

A declaration with the key `AllowUnpinnedImages` is refused with a message that names it, and the stored settings stay in force until you delete the key.

```json
{
  "Managed": {
    "WorkloadProviders": {
      "Kubernetes": {
        "ConnectionMode": "remoteKubeconfig",
        "Kubeconfig_FILE": "/run/secrets/kubeconfig",
        "Namespace": "reeve-workloads"
      },
      "Manual": {
        "ExternalGatewayUrl": ""
      }
    },
    "WorkloadOrchestrator": {
      "Provider": "kubernetes"
    }
  }
}
```

### Secrets

The secrets are `Kubernetes:Kubeconfig` and each `Docker:RegistryCredentials:<n>:Token`, in the forms `X`, `X_FILE` and
`X_REF`. A reference or a file is recommended.

- Every form is resolved and stored encrypted in the workload settings, so a removed declaration leaves working secrets.
- A value rotated under the same reference or file is written by a later pass, without a restart.
- A file or reference for a kubeconfig must hold the whole kubeconfig, self-contained.

### Errors and waiting declarations

A declaration never stops the boot. One that is invalid or judged unsafe is not written: the stored settings stay in
force, `configuration.pending` is raised with one of the codes below, and the declaration is tried again every 60
seconds.

When several codes apply, the first in the table is reported. A configuration error comes before the instances and volumes
that would also hold the declaration, because removing them cannot help while the configuration is wrong. The reason names the instances, volumes or entries involved and never a secret value.

| Code | The declaration waits because |
|---|---|
| `declaration_invalid` | The declaration cannot be read (an unknown key, a missing `Provider`, a value out of range), a reference or file does not resolve, or a value fails the provider's own content check, for example a kubeconfig that does not parse or has no usable context |
| `target_not_configured` | The selection names a provider the stored list does not configure |
| `provider_switch_blocked` | The selection moves to another provider while instances still run on the current one |
| `provider_in_use` | A provider is dropped while it is the active provider, or dropped or relocated while instances or retained volumes are bound to it. A provider counts as configured whether or not it has an entry, so leaving out the active provider is held even when it never had settings |

### Changing providers

Each feature is judged against the other as it is stored: the providers list against the stored selection, and the selection against the stored list.

A commit that drops the active provider's entry and in the same commit switches to an entry that is not yet stored waits on both
features. Add the new entry first and let it be written. After that:

- One commit that switches the selection and drops the old entry is written in two steps: the selection first, then the list, because nothing runs on the old provider any more.
- Switching the selection in one commit and dropping the old entry in a later one works as well.

The old entry stays in the list until nothing runs on it.

### Pending provider switch

While the selection is managed and the declared `Provider` differs from the provider in force, the host holds a pending
switch. This includes the first managed start of an installation that auto-detected.

These answer `409 provider_switch_pending`. The body names `declaredTarget`, `activeProvider` and the pending reason when there is one:

- the install or update of a plugin that declares workloads
- the restore of a workload from a retained volume
- adoption of a container or pod, forced or not

The consent for a workload waits and is retried. It is not reported as a failure. Everything else keeps working: purging
or marking a retained volume handled, orphans, relocation, the per-instance commands (start, stop, restart, reinstall,
uninstall), the reconciliation pause, the provider test and the gateway status. So the instances that block the switch can be removed.

### What the API shows

`GET /api/integrations/workload-orchestrator` carries a `managed` object while either feature is managed. It holds:

| Member | Meaning |
|---|---|
| a state per feature | `pending`, set while the declaration is not written: the code, the reason and since when |
| `configuredProviders` | The providers the written declaration configures, null before it was first written |
| `switchPending` | Whether a provider switch is pending |
| `secrets` | The declared secrets by form: `inline`, `file`, `reference` |

When only the providers list is managed, `PUT .../selection` answers `400 provider_not_declared` for a provider that the
list does not declare. The panel's Automatic choice stays selectable. When only the selection is managed, `PUT .../providers/{provider}`
is judged against it and answers `409 provider_in_use` for a drop of the active provider, or a drop or relocation that
instances or retained volumes stand on. Either write saves only its own part of the rows.

### Consent

Declaring the orchestrator settings is the operator's consent to them. Consent for an individual workload is never
declared. It stays an approval in the panel. When a declaration widens what a workload may do, that workload is suspended
until it is approved there, like any update that escalates.

To remove a section, restart without it. The settings stay as declared and become editable
([handing the workload settings back](managed-configuration.md#handing-the-workload-settings-back)). See
[upgrading](upgrading.md#rolling-a-release-back) for rolling back while a workload feature is managed.

## Reconciler and repair thresholds

The workload libraries read these keys. The name of each says its unit, and the environment variable form is
`Workloads__<Section>__<Key>`.

| Setting | Default | Effect |
|---|---|---|
| `Workloads:Reconciler:StatusResyncSeconds` | `300` | Interval of the full status and drift pass that runs next to the watch events. A change of a container whose event is lost is noticed after at most this long. A deploy or removal that failed, for example because the registry did not answer, is tried again by the same pass. 1 to 3600. |
| `Workloads:Reconciler:DeployStalledAfterSeconds` | `600` | A workload that is still not ready this long after its deploy started is reported `Degraded` with the engine's reason. The full pass checks it, so the report can come up to `StatusResyncSeconds` later. |
| `Workloads:UpdateWalk:IdleFallbackSeconds` | `600` | How often the engine looks for an open update when nothing told it of one. Starting an update wakes it at once. 1 to 3600. |
| `Workloads:UpdateHistory:RetentionDays` | `90` | Finished updates older than this are deleted with their steps. The newest update of each workload and unfinished updates are kept. 1 to 3650. |
| `Workloads:UpdateHistory:SweepIntervalHours` | `24` | How often they are deleted. 1 to 168. |
| `Workloads:Repairs:StuckWarningAfterSeconds` | `900` | A workload left `Degraded`, `Failed` or `Unknown` this long raises the `workload.<id>.stuck` repair, as a Warning, and as an Error for `Failed`. |
| `Workloads:Repairs:CrashLoopWindowSeconds` | `900` | A restart count that has not risen for this long clears the `crashloop` repair. |
