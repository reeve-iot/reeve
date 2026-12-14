# Applications

An application is a workload group that Reeve itself ships and deploys, apart from any plugin. Its type is built
into the Reeve build: the manifest is embedded in the backend and parsed with the same grammar and the same `reeve`
extension rules as a plugin's ([workloads](workloads.md#the-manifest)). The Matter bridge is the first type.

Applications and plugins do not mix. An application has its own table (`core.workload_applications`), its own
consent, its own enforcement and its own API. A plugin never owns an application's workloads, and an application
never runs plugin code.

## Types

Each type has an id, a display name, its manifest and a version, which is the version of the running Reeve build.
A type marked single may be deployed once per installation; the Matter bridge is one, because the installation has
one Matter bridge integration.

| Type | Single | What it runs |
| --- | --- | --- |
| `matter-bridge` | yes | the [Matter bridge](../operations/matter-bridge.md) sidecar |

A plugin type whose id equals an application type id gets no instance: creating one is refused with `409` and the
error code `invalid`. Both share the workload group id space, and the id names the application.

## Deploying

The API lives under `api/applications` and needs `integrations.manage`.

| Request | What it does |
| --- | --- |
| `GET types` | the types this build can deploy |
| `GET`, `GET {id}` | the deployed applications, each with its workload rows |
| `POST types/{typeId}/preview` | the consent preview for the parameters given, rendered for the effective provider unless one is named and showing the image `Workloads:ProductImages` resolves, its requirements fingerprint, and whether the deploy needs a privileged install |
| `POST types/{typeId}/deploy` | deploys it; needs `workloads.approve` and the fingerprint the preview returned |
| `PUT {id}/enabled` | starts or stops it |
| `DELETE {id}?purgeData=` | tears its workloads down, keeping their volumes unless `purgeData` is true; when a workload could not be marked for teardown the application stays and the request ends in `409 busy`, to be repeated |

An application's types and deployed applications carry their deployment manifest (`deploymentJson`): a type at the
running build's version, a deployed application at the version its workload group runs. A client renders the
parameter form from it.

An application's parameters are edited on its workloads with `PUT api/workloads/{id}/parameters`, under the same
rules as a plugin workload's ([workloads](workloads.md#parameters)). The edit is judged against the consent recorded
on the application, and an approved edit that needs more records it there.

A deploy is refused, and writes nothing, when:

| Refusal | Status and error code | What to do |
| --- | --- | --- |
| the requirements differ from the ones the preview returned | `409 requirements_changed` | preview again and review |
| the requirements widen into a privileged install while the `privileged-install` switch is off | refused by the switch | turn the switch on, or change the parameters |
| a workload provider switch is pending | `409 held` | deploy after the switch |
| a single type is deployed already, including one recorded while this deploy materialized | `409 invalid` | change or remove the deployed one. The refused deploy's workloads have no owner; the [orphaned-workload sweep](../operations/troubleshooting.md#workload-rows-without-a-plugin-instance) removes them unless it is disabled or refuses its pass |
| another deploy of the same single type is in progress | `409 busy` | try again once it finishes |
| a removed application of the same single type still has workloads being torn down | `409 busy` | deploy again once they are gone |
| the library refuses the materialization | `409 invalid`, with the library's reason | correct the parameters |

The consent is derived from the manifest, the parameters and the effective provider, as for a plugin
([the consented profile](workloads.md#the-consented-profile)), and recorded on the application. A deploy also
records the manifest it deployed in `core.workload_application_releases`, keyed by type and version; a version
recorded already keeps its record. A single type's
owner is recorded in a transaction that holds a per-type advisory lock and checks again that none is recorded, so
two deploys never both record one, even when the cluster lock held across the deploy expires. A deploy validates the
application before it materializes anything, and stores each workload's share of the parameters before the reconciler
first applies it and before it records the owner. A deploy whose parameters could not be stored records no
application; its workloads have no owner and the orphaned-workload sweep removes them.

## Enforcement

At boot, and whenever an application is started or stopped, Reeve judges every application on its own pass,
after the plugins:

- a stopped application is suspended;
- an application whose type this build does not have is suspended; remove it, or run a build that has the type;
- an application whose workloads now need more than its recorded consent covers is suspended; remove it and deploy
  it again to consent to what it needs;
- otherwise it is resumed. When the requirements of none of its workloads could be read, nothing is resumed and a warning
  names the application; see the workloads' diagnostics and start it again.

An application in the middle of an update is left alone. The boot pass never adopts an application's group as a
plugin module, and the orphan sweep counts an application as the owner of its workload rows.

## Manifests across versions

The manifest of the running build's version comes from the build. An earlier version comes from the manifest
recorded when it was deployed. A version with no record is absent, and a recorded manifest this build refuses is
unreadable, which fails closed like a refused plugin manifest.

A deployed application keeps the manifest it was deployed with. Moving it to the manifest of a newer Reeve build is
not available yet; its image still follows the running build, see below.

## Images

An application's manifest names its image by `image.component`, which `Workloads:ProductImages` maps to a
concrete image ([workloads configuration](../operations/workloads-configuration.md#settings)). Reeve fills in the Matter bridge's entry when the
configuration leaves it out: `Ref` defaults to `ghcr.io/reeve-iot/reeve-matter-bridge` and, with no `Digest`,
`Tag` to the running Reeve version. A tag alone renders only with `allowUnpinnedImages`; set `Digest` to pin it.

## The gateway session

An application's workload connects to the [workload gateway](workloads.md#the-gateway-session) with the token Reeve
issues for its workload row, like any other workload. Its frames are not device frames: the ingestion pipeline
treats no application workload as a device source. The Matter bridge's session is recognized by its row being
the live `matter-bridge` workload of the deployed `matter-bridge` application and goes to the bridge integration. A row
of the type with no owner is not the bridge. Each replica remembers the bridge's row and looks it up again when a
frame comes from another row of the type or a command finds no session for it, so the remembered row stays the bridge
on that replica while it is torn down, until its session ends; the integration keeps its own fixed id for
the devices and media it owns, independent of the row.
