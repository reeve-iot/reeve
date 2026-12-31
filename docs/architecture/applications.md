# Applications

An application is a workload group that Reeve itself ships and deploys, apart from any plugin. Its type is built
into the Reeve build: the manifest is embedded in the backend and parsed with the same grammar and the same `reeve`
extension rules as a plugin's ([workloads](workloads.md#the-manifest)). The types are the Matter bridge, the
plugin pool and the media plane.

An application stands on its own beside the plugins. It has its own table (`core.workload_applications`), its own
consent, its own enforcement and its own API. A plugin never owns an application's workloads. The one application
that runs plugin code is a plugin pool, whose process runs the plugin types placed in it; it is still deployed,
consented and updated as an application, and no plugin owns it.

## Types

Each type has an id, a display name, its manifest and a version, which is the version of the running Reeve build.
A type marked single may be deployed once per installation; the Matter bridge is one, because the installation has
one Matter bridge integration, and so is the media plane, whose sessions live in one server's memory.

| Type | Single | What it runs |
| --- | --- | --- |
| `matter-bridge` | yes | the [Matter bridge](../operations/matter-bridge.md) sidecar |
| `plugin-pool` | no | a [plugin pool](../operations/plugin-pools.md), the process that runs plugin types |
| `media-plane` | yes | the [camera media plane](../operations/media-plane.md): MediaMTX and the go2rtc remux in one container |

A plugin type whose id equals an application type id gets no instance: creating one is refused with `409` and the
error code `invalid`. Both share the workload group id space, and the id names the application.

## Deploying

The API lives under `api/applications`. Reading needs `integrations.view` or `integrations.manage`; previews and
every write need `integrations.manage`. A plugin pool is deployed, deleted and updated
through `api/plugins/pools` only ([plugin pools](#plugin-pools)); the routes below answer it in the list, preview it,
and start and stop it, and refuse to deploy, update or remove it with `409 invalid`.

Deploying, updating, starting, stopping and removing an application need the `workload-operations` switch; starting and
stopping a plugin pool, and updating the pools, need `plugin-install` instead
([capability switches](../operations/managed-configuration.md#capability-switches)). The update the host starts on its
own needs neither. Previews and reads need no switch.

| Request | What it does |
| --- | --- |
| `GET types` | the types this build can deploy |
| `GET`, `GET {id}` | the deployed applications, each with its workload rows |
| `POST types/{typeId}/preview` | the consent preview for the parameters given, rendered for the effective provider unless one is named and showing the image `Workloads:ProductImages` resolves, its requirements fingerprint, and whether the deploy needs a privileged install |
| `POST types/{typeId}/deploy` | deploys it; needs `workloads.approve` and the fingerprint the preview returned |
| `POST {id}/update/preview` | what [updating](#updating) it to the type's version in this build would require with the values given, which default to the ones it runs with |
| `POST {id}/update` | starts the update; needs `workloads.approve` and the fingerprint the update preview returned |
| `PUT {id}/enabled` | starts or stops it |
| `DELETE {id}?purgeData=` | tears its workloads down, keeping their volumes unless `purgeData` is true; when a workload could not be marked for teardown the application stays and the request ends in `409 busy`, to be repeated |

An application's types and deployed applications carry their deployment manifest (`deploymentJson`): a type at the
running build's version, a deployed application at the version its workload group runs. A client renders the
parameter form from it. The `version` of a deployed application is that of the manifest its workload group runs; when
that manifest is the one this build ships, it is this build's version, whichever build recorded it. A deployed
application also carries `availableVersion`, the type's version in this build when its workload group runs another
version with a different manifest, and `updateIntentId`, the workload update it is running.

An application's parameters are edited on its workloads with `PUT api/workloads/{id}/parameters`, under the same
rules as a plugin workload's ([workloads](workloads.md#parameters)). The edit is judged against the consent recorded
on the application, and an approved edit that needs more records it there.

A deploy is refused, and writes nothing, when:

| Refusal | Status and error code | What to do |
| --- | --- | --- |
| the requirements differ from the ones the preview returned | `409 requirements_changed` | preview again and review |
| the requirements widen into a privileged install while the `privileged-install` switch is off | refused by the switch | turn the switch on, or change the parameters |
| a workload provider switch is pending | `409 held` | deploy after the switch |
| a single type is deployed already, or another deploy of it recorded its owner first | `409 invalid` | change or remove the deployed one |
| a removed application of the same single type still has workloads being torn down | `409 busy` | deploy again once they are gone |
| a `media-plane` parameter the plane cannot use (a host that is not bare, a STUN list that is not `stun:` URLs, a timeout out of range); the preview is refused the same way | `409 invalid`, naming the parameter | correct the parameter |
| the library refuses the materialization | `409 invalid`, with the library's reason | correct the parameters |

The consent is derived from the manifest, the parameters and the effective provider, as for a plugin
([the consented profile](workloads.md#the-consented-profile)), and recorded on the application. A deploy also
records the manifest it deployed in `core.workload_application_releases`, keyed by type and version; a version
recorded already keeps its record. A single type's
owner is recorded in a transaction that holds a per-type advisory lock and checks again that none is recorded, so of
two simultaneous deploys one is refused before it creates a workload. A deploy records the owner first, then creates
the workloads and stores each workload's share of the parameters before the reconciler first applies it. When the
workloads are refused or a step fails, the owner is removed again; workloads that exist already then have no owner, and the
[orphaned-workload sweep](../operations/troubleshooting.md#workload-rows-without-a-plugin-instance) removes them. When
the replica dies in between, the application is listed without workloads: remove it and deploy it again.

## Updating

An application keeps the manifest it was deployed with until the operator updates it. When the running build has
another version of the type whose manifest differs from the recorded one, the application lists it as
`availableVersion`, and an update moves the application's
workload group to it through the workload library's update walk, as a plugin update does: it applies each workload's
new spec, waits for the health gate and goes back to the previous version when a workload does not become healthy.
Nothing updates an application unattended, except the plugin pools when their update widens nothing
([plugin pools](#plugin-pools)). An application's image follows the running build without an update (see
[images](#images)).

The update preview renders the consent of the new manifest for the values the application runs with, overridden by
the ones given, on the provider its workloads are bound to. The update request is the operator's consent to it: for
each workload whose recorded consent does not cover what the new version requires, the recorded consent is joined
with the new requirement, so its devices, privileges and other requirements cover the running version and the new
one, and a rolled-back update stays covered by them. Operator networks are not joined: the networks recorded for each
workload the new version declares are the ones its new values attach it to, and they stay recorded after a rollback.
The joined consent is recorded before the update starts. When
no update has started, whether the library refused it or its start failed, the consent the application had is put
back, unless an update that another request started runs or another change recorded a consent since; the recorded consent is
then kept. A version recorded already keeps its record
in `core.workload_application_releases`, and the build's version is recorded before the update starts.

One update of an application runs at a time: the workload library admits it. An application is neither updated again,
started, stopped nor removed while an update of it runs: the request ends in `409 busy`. No lock is held across the
other changes. Of two simultaneous ones the last write stands, and a change to an application removed meanwhile is
refused.

The update is a workload update: `api/workloads/updates` reads its progress by the application's id and abandons it,
which needs `workloads.approve` and the `workload-operations` switch, or `plugin-install` for a plugin pool. The host stage of
the walk passes at once for an application, which loads no plugin code into the backend; like that stage for a plugin, it is the
update's point of no return.

An update is refused, and starts nothing, when:

| Refusal | Status and error code | What to do |
| --- | --- | --- |
| this build has no type of the application | `409 invalid` | run a build that has the type, or remove the application |
| the application runs the build's version already, or a version whose recorded manifest is the build's, or its workload group records no version | `409 invalid` | nothing to update; with no version recorded, remove the application and deploy it again |
| what the new version requires of a workload conflicts with its recorded consent (kind, network mode, node-local state, group or volumes) | `409 invalid` | remove the application and deploy it again |
| the application is stopped | `409 invalid` | start it, then update it |
| a workload provider switch is pending | `409 held` | update after the switch |
| the requirements differ from the ones the update preview returned, or changed while the update was staged | `409 requirements_changed` | preview again and review |
| the update needs a privilege beyond the baseline that the recorded consent does not cover while the `privileged-install` switch is off | refused by the switch | turn the switch on, or change the parameters |
| an update of the application is running | `409 busy` | wait for it to finish, or abandon it |
| the library refuses the update | `409 invalid`, with the library's reason | correct the parameters |

## Enforcement

At boot Reeve judges every application on its own pass, after the plugins. It judges one application again
when it is started or stopped and after an update of it ends:

- a stopped application is suspended;
- an application whose type this build does not have is suspended; remove it, or run a build that has the type;
- an application whose workloads now need more than its recorded consent covers is suspended; remove it and deploy
  it again to consent to what it needs;
- otherwise it is resumed. When the requirements of none of its workloads could be read, nothing is resumed and a warning
  names the application; see the workloads' diagnostics and start it again.

An application in the middle of an update is left alone. When an application cannot be judged because of an
error, it keeps the state it had, an error in the log names it, and the other applications are judged as usual; the
server starts. After an update the judgement is tried again until it succeeds, for at most an hour. After a failure at
boot the application is not judged again until it is started or stopped, updated, or Reeve restarts, and one that was
running runs on until then. The boot pass never adopts an application's group as a plugin module, and the orphan sweep
counts an application as the owner of its workload rows.

## Manifests across versions

The manifest of the running build's version comes from the build. An earlier version comes from the manifest
recorded when it was deployed. A version with no record is absent, and a recorded manifest this build refuses is
unreadable, which fails closed like a refused plugin manifest.

A deployed application keeps the manifest it was deployed with until it is [updated](#updating); its image follows
the running build, see below.

## Images

An application's manifest names its image by `image.component`, which `Workloads:ProductImages` maps to a
concrete image ([workloads configuration](../operations/workloads-configuration.md#settings)). Reeve fills in the
entries of its own types when the configuration leaves them out: `Ref` defaults to
`ghcr.io/reeve-iot/reeve-matter-bridge` for `matter-bridge`, `ghcr.io/reeve-iot/reeve-plugin-pool` for
`plugin-pool` and `ghcr.io/reeve-iot/reeve-media-plane` for `media-plane` and, with no `Digest`, `Tag` to the running Reeve version. A tag alone renders as it is; set `Digest` to pin the image. A pool should run the backend's own build,
because calls between two builds may fail, so an override of `plugin-pool` names an image built from the same source as
the backend.

## The gateway session

An application's workload connects to the [workload gateway](workloads.md#the-gateway-session) with the token Reeve
issues for its workload row, like any other workload. Its frames are not device frames: the ingestion pipeline
treats no application workload as a device source. The Matter bridge's session is recognized by its row being
the live `matter-bridge` workload of the deployed `matter-bridge` application and goes to the bridge integration. A row
of the type with no owner is not the bridge. Each replica remembers the bridge's row and looks it up again when a
frame comes from another row of the type or a command finds no session for it, so the remembered row stays the bridge
on that replica while it is torn down, until its session ends; the integration keeps its own fixed id for
the devices and media it owns, independent of the row.

## Plugin pools

A pool row of `plugin_pools` names its application (`ApplicationId`), and the type `plugin-pool` declares one workload,
`plugin-pool`, which runs the pool process ([the pool's settings](../operations/plugin-pools.md#settings-of-the-pool)).
Reeve adds two things a manifest cannot say: the variable `REEVE_POOL_ID`, the pool's id, which the host sets on the
pool's workload, and the provisioned credential `pool-token`, which the workload credential port reads from the pool
row's copy of the token protected with Data Protection and hands to the workload as `REEVE_POOL_TOKEN`. A workload of
the type whose pool row is gone is not started, with a text that says to remove the application.

A provisioned credential alone reaches a container's environment only on Docker; Kubernetes keeps it in the instance
Secret, and an artifact renders only the workload's env. So the host also sets each credential it provisions to the
pool and to the media plane as an env entry of its own: a secret reference that carries the credential's id under the
credential's name. Docker writes the value into the container's environment, Kubernetes reads it into the pod from the
instance Secret, the `env`, `compose` and `helm-values` artifacts inline it when it is revealed, and the `kubernetes`
artifact refers to the Secret its one-liner creates.

`POST api/plugins/pools` writes the pool row with a new application id and then deploys the application through the
same deploy as above, with the same preview, consent and refusals; a refused deploy removes the row again. Deleting the
pool tears the application down and then removes the row. A new token restarts the pool's workload, so the provider
creates it again with the token; with the Manual provider the operator applies the artifact again. A new token is
refused while the pools are being updated. A deploy whose pool row was deleted meanwhile is refused.

A pool's image follows the backend without an update: the default of the product image `plugin-pool` is tagged with
the running Reeve version, computed again at every reconcile. An update is needed only when the built-in manifest of
`plugin-pool` differs between builds, and the pools are updated together. The workload group keeps one installed
version per type, so the update of the type `plugin-pool` is one cohort of every pool's application, never one pool on
its own.

The [plugin upkeep](../reference/plugin-installs.md#the-plugin-upkeep) (one replica) checks every minute. It does
nothing while the active replicas run different builds, so a replica of the older build never moves the pools back. A pool
without workloads is left out of the update. With no
update of the pools running, when every pool is enabled, its consent is in order and it has a requirements
fingerprint, and nothing widens a pool's consent or needs a privileged install, it starts the cohort as the system
administrator user; otherwise the update waits for a review.

| Request | Answer |
| --- | --- |
| `GET api/plugins/pools/update` (`integrations.manage`) | 200 with the preview (`fromVersion`, `toVersion`, `deploymentJson`, `automatic`, and `pools`, each with `applicationId`, `name`, `enabled`, `lastUpdateFailed`, `consent`, `requirementsFingerprint`, `widensConsent` and `requiresPrivilegedInstall`); 204 when there is nothing to update |
| `POST api/plugins/pools/update` (also `workloads.approve`) with `{ pools: [{ applicationId, requirementsFingerprint }] }` | 202 with the `cohortId`; 400 when a pool is named twice; 409 when a pool was deployed or removed since the review, a pool is stopped (named), a workload provider switch is pending, or a fingerprint does not match. A widening into a privileged install needs the `privileged-install` switch |

The generic `POST {id}/update` and `POST {id}/update/preview` refuse a pool. A new pool joins the deployed pools at
their installed version while the manifest is the same; when it changed, deploying a pool is refused until the pools
are updated ([updating the pools](../operations/plugin-pools.md#updating-the-pools)).

## The media plane

The type `media-plane` declares one workload, `media-plane`, which runs MediaMTX and the go2rtc remux
([the media plane reference](../reference/media-plane.md#the-application)). Reeve adds what a manifest cannot say:

- The provisioned credential `media-plane-password`, which the workload credential port reads from the plane's
  credentials and hands to the workload as `MTX_AUTHINTERNALUSERS_0_PASS`, an env entry the host sets as a secret
  reference that carries it ([as for a pool](#plugin-pools)). Reeve generates the password and the
  ingest secret on first use and keeps them in `integration.integration_settings` (`mediaPlane`, `credentials`), protected
  with Data Protection ([credentials](../reference/media-plane.md#credentials)). Removing the application with
  `purgeData=true` deletes them.
- Its parameter rules. The deploy preview, the deploy and `PUT api/workloads/{id}/parameters` refuse a `lanHost` or
  `publicHost` that is not a bare host, a `stunUrls` entry that is not `stun:<host or IP>[:<port>]`, and a
  `readTimeout`, `trackGatherTimeout` or `stunGatherTimeout` that is not whole seconds in its range, with a message that
  names the parameter. A parameter edit is answered `400`.
- Its location. Every replica reads the deployed `media-plane` workload every 10 seconds and, while the application is
  enabled and the workload is not `Terminating`, addresses the plane by the workload's object name on fixed ports and
  reads `readTimeout` and `encoder` from its parameters
  ([how the backend finds the plane](../reference/media-plane.md#how-the-backend-finds-the-plane)).
