# Media plane

The media plane is an optional media server that all cameras share: they publish into it and every viewer reads from it,
so a browser needs one reachable port instead of a route to each camera's workload. It is a Reeve
[application](../architecture/applications.md) of the type `media-plane`: Reeve deploys it through its workload
provider, generates its credentials and finds it on its own.

Cameras play without it too, over the transport their plugin gives them. Once the plane is deployed, the cameras whose
plugin declares a plane ingest go through it, and the others stay as they are.

How the plane works inside, and every parameter, port and backend setting in one place, is in
[the media plane reference](../reference/media-plane.md).

## What it runs

One image, `ghcr.io/reeve-iot/reeve-media-plane` (built from `services/media-plane/`), runs MediaMTX and the go2rtc
remux in one container under `tini`. MediaMTX carries WebRTC; the remux reads MediaMTX over RTSP on the container's
loopback and serves progressive fMP4 and a JPEG still, the transports the mobile app and a browser without a working
peer connection use. When either process ends, the container ends, and the provider restarts it.

The container runs as a non-root user (`security.runAsUser`, default 1000) with a read-only root filesystem and two
in-memory scratch directories, `/tmp` and `/config`. Its health follows the container's state (health mode
`container`). It requests 100m CPU and 128 MiB and is limited to 2 CPUs and 1 GiB. The image of a deployed plane is
the `media-plane` product image of the running Reeve version; pin it by digest as described in
[workloads configuration](workloads-configuration.md#settings).

An installation runs one plane, which serves all its cameras. It is a single workload with one replica, so every
session is held in the memory of one server.

## Deploying it

The page is **Integrations, Media Plane, Overview** (`/app/admin/media-plane`), which `cameras.media.view` opens; the
deployment card is shown only to a user with `integrations.manage`, and anyone else reads there whether the plane is
deployed. While the plane is not deployed, the card opens with its settings. **Review deployment** shows what the plane needs from the host, and **Deploy the
media plane** deploys exactly that; it needs `integrations.manage` and `workloads.approve`. Deploying, stopping,
starting, updating and removing it also need the `workload-operations` switch on. A deployment that asks for
a GPU, the host network or an operator network also needs the `privileged-install` switch on. Once it is deployed, the
same card stops, starts, updates and removes it and edits its settings; a change that needs more than the plane was
deployed with asks for `workloads.approve` again. The Cameras and Transcoding tabs say "The media plane is not deployed"
and link to Overview until it runs.

The same steps are available from the API: `POST api/applications/types/media-plane/preview`, then
`POST api/applications/types/media-plane/deploy` with the requirements fingerprint the preview returned. Its
parameters are edited with `PUT api/workloads/{id}/parameters` on its workload.

Reeve runs it on Docker or on Kubernetes. On Compose it can be deployed only with the Docker workloads overlay
(`docker-compose.docker-workloads.yml`): the backend needs the Docker provider to run it and the `reeve-workloads`
network, which the plane joins as a workload, to reach it ([the Docker socket](deployment.md#the-docker-socket)).

Reeve checks the parameters on the preview, on the deploy and on every parameter edit, and refuses a value it cannot
use with an error that names the parameter: a host that is not bare, a STUN list that is not `stun:` URLs, and a
timeout outside its range. The parameters, their defaults and their ranges are in
[the reference](../reference/media-plane.md#parameters).

**A parameter change is a restart.** Every setting reaches the plane as an environment variable read at start, so
saving one applies the workload again and replaces the container, which ends every live session. Adding and removing
camera paths, which the backend does per viewer, costs nothing.

**Updating.** The plane keeps the manifest it was deployed with. When a Reeve upgrade ships another version of the
`media-plane` manifest, the card offers **Review the update**, as for the Matter bridge
([updating the bridge](matter-bridge.md#updating-the-bridge)); see [applications](../architecture/applications.md#updating)
for the refusals. Its image follows the running Reeve version without an update.

**Removing it.** **Remove the media plane** tears its workload down, and every viewer falls back to the camera plugins.
Ticking the option to forget its password and ingest secret removes them too
([credentials](#credentials)); a later deployment then gets new ones.

## How the backend finds it

Every replica of the backend reads the deployed `media-plane` workload every 10 seconds. While the application is
enabled and its workload is not being torn down, the replica addresses the plane by the workload's object name on the
fixed ports below: on Docker the name of its container, on the workloads network the backend shares; on Kubernetes its
Service, as `<name>.<namespace>.svc` when the Kubernetes provider names a namespace and as the bare name, in the
backend's own namespace, when it does not. A plane in a cluster the backend's pod cannot resolve names in, such as a
remote one, is not reached at all. The replica reads `readTimeout` and `encoder` from the workload's parameters.
Stopping or removing the application makes every replica treat the plane as absent
within the same interval, and the backend logs `The media plane is now reached at <host>` whenever the address
changes. Nothing about the plane's address, account or password is configured on the backend.

## Ports

| Port | Protocol | Reached by | Purpose |
|---|---|---|---|
| 8189 | UDP and TCP | Viewers and cameras | Media. Every session multiplexes onto this one port, so a firewall names it once whatever the number of cameras and viewers. TCP is the last rung for a network that blocks UDP, and ICE picks it on its own |
| 8889 | TCP | The backend only | WHIP and WHEP signalling |
| 9997 | TCP | The backend only | MediaMTX's control API, where the backend registers camera paths |
| 1984 | TCP | The backend only | The remux's API, behind the same account and password as the control API, serving only the routes the backend uses |
| 8554, 8654 | TCP | Nothing outside the container | RTSP on `127.0.0.1`: MediaMTX's listener, read by the remux, and the remux's own, which a transcoding source publishes back through |

Only 8189 is marked external, so only 8189 can be published outside. The backend reaches the other three on the
provider's own network.

## Publishing the media port

**The number viewers reach must be 8189.** MediaMTX announces its own port to viewers. A port that something rewrites
on the way answers the signalling normally, announces candidates and then carries nothing, with no error on either
side. Check the forward on your router yourself, because Reeve cannot see a rule that maps 8189 to another number.

The reserved parameter `network.externalService` publishes it:

| Value | Docker | Kubernetes | Manual |
|---|---|---|---|
| `none` (default) | Not published | Not published | Not published |
| `host` | 8189 over UDP and TCP on every host interface, at the same number | Falls back: not published, and the deployment reports it | Falls back |
| `loadBalancer` | Falls back: not published, and the deployment reports it | A second Service, `<workload>-external`, of type `LoadBalancer`, holding only 8189 over UDP and TCP | Falls back |
| `nodePort` | Falls back | A second Service, `<workload>-external`, of type `NodePort`, holding only 8189 over UDP and TCP | Falls back |

A value the provider does not support does not refuse the deployment: the plane runs without the published port, and
the workload panel and the preflight report the fallback (`feature-degraded:network.externalService` or
`feature-degraded:network.hostPort`).

With `loadBalancer`, three more parameters shape the Service: `network.loadBalancerIP` (a fixed address, passed as
`spec.loadBalancerIP`, which some implementations ignore in favour of an annotation), `network.externalTrafficPolicy`
(`Cluster` or `Local`) and `network.serviceAnnotations` (`key=value` pairs separated by commas, so a value cannot hold a
comma). A `LoadBalancer` Service needs a load balancer in the cluster, such as a cloud controller, MetalLB or k3s
ServiceLB; without one its address stays pending. A choice that does not use one of these values leaves it out, so
switching back to `none` needs no cleanup, and the next apply deletes the `-external` Service.

With `nodePort`, Kubernetes allocates the port on the nodes from its NodePort range (30000 to 32767 by default), so it
is not 8189. Viewers reach the plane through it only behind a forwarder of your own that takes 8189 and sends it to
that node port; otherwise use `loadBalancer`.

**The viewer's address survives only with `externalTrafficPolicy: Local`.** Left unset, the cluster's default
(`Cluster`) applies: any node may receive the media and forwards it with its own address as the source, which works
everywhere. `Local` makes a node without the plane drop the traffic, so it is safe only where the load balancer sends
it to the plane's node alone:

- cloud load balancers, MetalLB (layer 2 and BGP) and Cilium's L2 announcements from 1.20.2 pick the node by where the
  plane runs;
- kube-vip does so only with per-service election (`svc_election`); without it the address sits on its leader;
- Cilium's L2 announcements before 1.20.2 and ServiceLB in k3s publish nodes regardless of where the plane runs; a
  viewer that reaches another node gets no media, or arrives without the address `Local` keeps, so leave the policy
  unset there.

Two alternatives publish nothing through a Service:

- **The host network** (`network.mode` = `hostNetwork`). The plane's ports open on the node's or host's own
  interfaces, the control, signalling and remux ports included, so a host firewall of your own has to keep 8889, 9997
  and 1984 to the backend. It needs the `privileged-install` switch. Use it on Kubernetes only: a Docker container on
  the host network has no name on the workloads network, so the backend cannot reach it; on Docker publish with
  `network.externalService` = `host` instead.
- **An operator network for the cameras' segment** (`camerasNetwork`). The plane gets a second interface on a network
  you made: a Multus NetworkAttachmentDefinition in the workloads namespace on Kubernetes (typically macvlan on the
  nodes' camera VLAN), an existing network on Docker. It dials cameras from there, and viewers on that segment reach
  it there; the provider's own network stays beside it, so the backend reaches it as before. The plane announces the
  addresses of all its interfaces. An attachment that does not exist parks the plane rather than run it on another
  network ([network posture](deployment.md#network-posture-for-a-workload)). It needs the `privileged-install` switch.
  To attach it, set `network.mode` to `operatorNetwork` and pick the network in the `camerasNetwork` slot; the slot alone
  names the attachment. A `camerasNetwork` filled under any other network mode is not applied, and the workload panel and
  the preflight report the degradation.

## The addresses the plane announces

`lanHost` and `publicHost` are the names or addresses viewers dial, each a bare host: no scheme, port or path, such as
`cameras.example.org` or `192.0.2.10`. `lanHost` is the address a viewer on the local network dials, normally the
load balancer's or the host's; `publicHost` is the name from outside, worth setting only once the media port is
forwarded. Both are announced when both are set, the viewer picks the one it can reach, and a name is resolved per
session, so a dynamic DNS name follows the address.

**Set `lanHost` in every setup.** With both hosts empty and no STUN server, the plane announces only its own
interfaces' addresses, inside Kubernetes the pod's and on Docker the container's, which viewers normally cannot reach,
and every negotiation ends on the browser's ICE deadline. STUN gives viewers outside the home an address but none on the
local network.

Changing an announced address restarts the plane and ends every session on it.

## Viewers outside the home

Viewers on the local network need none of this. To reach viewers outside the home, choose one of three setups.

| Setup | What you configure | What it costs | Viewers outside the home |
|---|---|---|---|
| **Public port** | `publicHost`, the router's forward of 8189, a DNS record naming the home | An inbound port and a record carrying the home's address | Connect through the forward |
| **STUN** | `stunUrls` on the plane and the viewer STUN list on the backend; no `publicHost`, no forward | Nothing inbound | Connect where both networks allow hole punching; the rest get fMP4 |
| **Both** | The public port plus the plane's `stunUrls`; the viewer STUN list stays empty (see the source-NAT note below) | Both costs | Connect through the forward |

With STUN, a viewer whose network cannot be punched through, or that blocks outbound UDP, falls back to fMP4. A camera
with no fMP4 rung then shows its snapshot or "unavailable". Where such cameras matter to viewers outside the home,
keep the public port, alone or beside STUN.

`stunUrls` is a comma-separated list, each entry `stun:<host or IP>[:<port>]`, for example
`stun:stun.cloudflare.com:3478,stun:stun.l.google.com:19302`. The plane's answer waits for the servers up to
`stunGatherTimeout` (default 2 s, 1 to 6 s). Reeve refuses anything but plain `stun:` entries, so no credential reaches
the plane or a browser.

The browser's list is a backend setting, `Cameras:MediaPlane:ViewerStunUrls`: `cameras.viewerStunUrls` in the chart,
`CAMERAS_VIEWER_STUN_URL_0` and `_1` in Compose's `.env`. It never inherits `stunUrls`, so a plane-only list leaves
viewers with no ICE servers and no candidate trickle. The STUN setup needs both lists: without the viewer list and no
forward, every viewer outside the home falls back to fMP4. The backend reads it at start, so changing it restarts the
backend.

- **Use two servers from different providers.** The plane's answer waits for all of them, up to the gather timeout, so
  one dead server costs the timeout and not the address. That wait also reaches viewers on the local network.
- **A default-deny network policy needs two rules for the plane.** Let the plane's pod send UDP to the internet and
  receive on 8189.
- **Behind a node's source NAT, STUN can fail for some viewers.** When the node maps the pod's traffic differently per
  destination, the port STUN learned for the plane is not the port its packets to the viewer use, and a viewer behind
  a port-restricted NAT falls back to fMP4. Where the public port is forwarded through a node's source NAT (DSR), a
  viewer STUN list beside `publicHost` makes the plane check viewers from the node's address rather than the forwarded
  one and remote viewers fall back to fMP4, so keep the viewer list empty while `publicHost` is announced.

**Moving from the public port to STUN.** Stopping after step 1 leaves the "both" setup.

1. **Add the plane's STUN.** Set `stunUrls` to two servers and save. The plane restarts once and the public port keeps
   working.
2. **Stop announcing the public name and turn on viewer STUN.** Clear `publicHost` and set the viewer STUN list, then
   confirm from an outside network that live view plays over WebRTC. To roll back, set `publicHost` again and clear the
   viewer list.
3. **Remove the router's forward** of 8189. To roll back, forward it again and set `publicHost`.
4. **Delete the DNS record**, last.

`lanHost`, and a published 8189 on a LAN address, stay in the STUN setup: they give LAN viewers a host pair.

## Cameras the plane cannot dial

A Matter camera has no address anything can pull; it negotiates. The plane pulls such a camera from the backend, which
negotiates with the device on its behalf, with a per-camera credential derived from the plane's ingest secret. The
backend serves this only when it knows its own address, `Cameras:MediaPlane:IngestAddress`: the chart sets it to the
pod's own IP, because a negotiation lives on the replica that answered and its teardown has to find it there (the
camera's path stays on the replica that registered it while that replica runs, whichever replica a viewer reaches:
[replicas share one path](../architecture/camera-webrtc-signalling.md#replicas-share-one-path-per-camera)), and the
Compose files set it to the backend service: `http://backend:8080/` in the base file, `http://reeve-backend:8080/`
(the backend's alias on the `reeve-workloads` network) with the Docker workloads overlay. The multi-replica overlay
sets `http://backend2:8080/` and `http://backend3:8080/` for its other replicas, but it mounts no Docker socket on
them ([running multiple replicas](running-multiple-replicas.md)), so a multi-replica Compose install cannot deploy the
plane. A backend without it
registers no such camera, and the camera keeps the transport it had.

It opens one more path: the plane reaches the backend's port 8080, in the direction the backend's own calls to the
plane do not cover. A denied hop is not an error anywhere (the registration succeeds, the pull never connects, the
tile stays dark), so a network policy of your own must name it.

`readTimeout` (default 14 s, 10 to 16 s) is the deadline that route works against, and the only number in the plane's
ladder an operator sets. The plane uses it three times (read timeout, WebRTC handshake timeout, on-demand source start
timeout), which together cut an unanswered pull at exactly this value. The backend reads it from the deployed plane and
derives both of its own deadlines: its wait for the plane's verdict is this plus two seconds, its ingest negotiation
budget this less two, so the three cannot be set apart. The default serves a camera with no route to the internet that
waits about ten seconds for its own STUN lookup before it answers. It is global, so it lengthens every other read the
plane does.

The upper bound is the browser's. Every step is nested inside one viewer's click, which the frontend gives twenty
seconds; above sixteen the backend would still be waiting for the plane after the viewer has given up. An on-demand
path is dialled exactly once per reader arrival and cut at `readTimeout`, so a failed attempt does not warm the path for
the next click. A camera that answers later than the ingest budget is refused with `camera did not answer: Timeout`;
raise `readTimeout` by the camera's delay plus a few seconds, within the range.

`trackGatherTimeout` (default 20 s, at least 10 s) is the publisher's first-frame budget, not a viewer's: MediaMTX's
own 2 s does not suit a camera that must allocate an encoder first.

## Hardware transcoding

A camera already sending H.264 is repackaged; only a stream the viewers cannot decode is re-encoded, by the remux. With
`encoder` `none` (the default) re-encodes run in software, on the plane's CPU limit: one 1080p20 encode is about one
core. `encoder` `vaapi` (Intel and AMD) asks for the GPU, and the GPU reaches the container one of two ways:

| Provider | Parameter | What Reeve does | Consent |
|---|---|---|---|
| Docker | `gpu`, the render node such as `/dev/dri/renderD128` | Passes the device to the container (`--device`) and adds the render group Reeve's node inventory saw for it. No privileged mode | The device and its group |
| Kubernetes, preferred | `gpuResource`, a device plugin's extended resource such as `gpu.intel.com/i915` | Requests one of it as a limit; the scheduler places the plane on a node whose device plugin advertises it, and the plugin mounts the device. No `hostPath`, no privileged mode | One device from the cluster's device plugin |
| Kubernetes, fallback | `gpu` | Passes the node's device through, which needs privileged mode on Kubernetes | The device, its group and privileged mode |

Each of them needs the `privileged-install` switch. `gpuResource` is Kubernetes only: Docker and Manual request
nothing for it and report the fallback (`feature-degraded:privileges.deviceResources`). On Kubernetes the cluster needs
that vendor's device plugin; without it the pod stays `Pending` because no node offers the resource.

On Docker, when the node inventory has not seen the device, the preflight warns and the plane runs without the render
group: encodes then fall back to software. Hardware encoding is for Intel and AMD GPUs. Reeve does not pass an NVIDIA
card through (`--gpus`), so keep `encoder` at `none` there.

With `vaapi`, the plane uses the device named in `gpu`, or else the first `/dev/dri/renderD*` in the container. With no
render device at all, or with a `gpu` that is not a character device in the container, it starts with software
encoding and logs `media-plane: MEDIA_PLANE_ENCODER is vaapi but … so the remux encodes in software`: give it the
GPU. Integrations, Media Plane, Transcoding shows which
encoders the remux could actually reach.

## Credentials

Reeve generates the plane's password and the backend-ingest secret at the first deployment and keeps them in its
database (integration setting `mediaPlane/credentials`), protected by ASP.NET Data Protection with the purpose
`Reeve.MediaPlane.Credentials.v1`. The plane's account is `reeve`; Reeve hands its password to the container as a
provisioned credential, the variable `MTX_AUTHINTERNALUSERS_0_PASS`. The same account and password guard the remux's
API. Nothing is supplied by the operator, and no setting of the backend names them. Back up the Data Protection key ring
with the database ([backup and restore](backup-and-restore.md)).

Removing the application with its data forgets both, and a new deployment gets new ones. A removal that keeps the data
keeps them.

If this installation's Data Protection keys cannot read them, for example after restoring the database without its key
ring, the backend says so: the plane's credentials cannot be read with this installation's data protection keys. Remove
the media plane with its data in Integrations, Media Plane and deploy it again.

## Switching transports off

WebRTC, fMP4 and transcoding can each be switched off for the whole household at Integrations, Media Plane: all three
on Overview, and transcoding again on the Transcoding tab beside the probe it governs. They are a household setting
stored by Reeve, they need no restart, and they can only **narrow** the deployment: each rung serves on the deployment
AND the switch, so a switch stored on for a part the plane does not provide stays inert. A rung the deployment
silenced reads as switched on and disabled, with the reason beside it. Changing them takes `cameras.media.manage`;
reading the page takes `cameras.media.view`. Each change is audited with all three booleans.

Each replica reads them from the configuration it holds in memory, so a change is in force at once on the replica that
saved it and within moments on the others. A switch unregisters nothing: the plane paths and remux streams already registered stay.
What a switch releases is the cameras: with both live rungs off, nothing reads a plane path, and the path sweep, every five
minutes, patches each held-open path back to on demand, which drops the plane's pull. That happens per path and only once
nothing is reading it, so a viewer already watching keeps their stream to its end
([the sweep](../reference/media-plane.md#the-sweep)).

## Backend settings

`Cameras:MediaPlane` keeps only what belongs to a backend replica rather than to the plane: the viewer STUN list, the
replica's own ingest address and three tuning values. They are listed in
[the reference](../reference/media-plane.md#backend-settings), together with the settings the backend refuses at
start. Every one of them is read at start, so changing one is a backend restart. That costs the sessions in flight and
nothing else: a viewer reconnects and the camera's path is registered again on its next negotiation.

## Troubleshooting

| Symptom | Cause | What to do |
|---|---|---|
| Cameras and Transcoding say "The media plane is not deployed" | No `media-plane` application, it is stopped, or its workload is being torn down | Deploy or start it on Overview. Viewers use the camera plugins meanwhile |
| Live view negotiates and then shows nothing, with no error anywhere | Viewers cannot reach 8189 at the announced address: it is not published, the announced host is the container's own, or something rewrites the port | Set `network.externalService` for the provider, name the address viewers dial in `lanHost` (and `publicHost`), and check that every hop keeps 8189 |
| The deployment reports `feature-degraded:network.externalService` or `feature-degraded:network.hostPort` | The chosen exposure is not one the provider has (`host` on Kubernetes, `loadBalancer` or `nodePort` on Docker, anything on Manual) | Choose the value for the provider in [publishing the media port](#publishing-the-media-port) |
| The `-external` Service has no address | The cluster has no load balancer implementation | Install one (MetalLB, a cloud controller, ServiceLB), or use the host network or an operator network |
| The plane's container keeps ending with exit code 64 | The entrypoint refused its settings; its last log line starts with `media-plane:` and says which, such as a timeout that is not a whole number of seconds or a password Reeve did not generate | Correct the parameter it names, or deploy the plane from Reeve |
| The plane's container keeps restarting and logs `media-plane: MediaMTX ended (status N), so the plane stops.` or the same for go2rtc | One of the two processes stopped, so the plane stopped with it | Read the lines before it in the workload's log for the process's own reason |
| The backend says the plane's credentials cannot be read with this installation's data protection keys | The key ring that protected them is not this installation's | Remove the media plane with its data and deploy it again |
| A camera says its transports were switched off | Someone turned the plane's WebRTC or fMP4 rung off for the whole household, or the plane does not provide that rung | Integrations, Media Plane, Overview. The switch that is off is named there; a rung the deployment silenced reads as on and disabled, with the reason under it. Changing one takes `cameras.media.manage` |
| The Health row on Overview says the control API is unreachable while the plane runs | The backend cannot reach the plane by its workload name on 9997, typically a network policy that leaves out the hop. A plane that refuses the backend's credential reads the same way | Allow the backend to reach the plane on 9997, 8889 and 1984. The counters are zeros because nothing answered, not because nobody watches |
| The GPU was configured and nothing changed | The remux reached no accelerator and falls back to software without failing | Integrations, Media Plane, Transcoding, and compare the configured encoder with the probe. On Docker check the preflight for the render group; on Kubernetes check that the pod is scheduled with the `gpuResource`. The probe is held rather than polled, so re-take it with **Probe again** after a change |
| A camera keeps its old transport and the backend logs `The media plane keeps refusing … not asking again for …` | The plane answered 400 to the registration and still does not hold the path, so it rejected the body itself. The line just before it, `The media plane refused POST v3/config/paths/add/… : <reason>`, carries the plane's own reason with the camera's address and password taken out | Fix what the reason names. The same registration is asked again after the pause (30 s, doubling to 15 min). A 401, 404 or 5xx never pauses anything. A corrected address or credential is asked at once, and restarting the backend clears every pause |
| A Matter camera stays dark through the plane while other cameras play | The backend has no `IngestAddress`, or a network policy stops the plane reaching the backend's port 8080 | Set the ingest address for the deployment, and allow the hop |
| With STUN and no public port, viewers outside the home fall back to fMP4 | Their network is not one hole punching can cross (a symmetric or port-restricted NAT, or UDP blocked), a default-deny network policy stops the plane's UDP egress or its replies on 8189, or the node's source NAT maps the pod's traffic per destination | Let the plane send UDP to the internet and receive on 8189. Where the cause is a NAT, keep or add the public port, which carries what STUN cannot |

## See also

- [Media plane reference](../reference/media-plane.md): how the plane works, and every parameter and setting.
- [Applications](../architecture/applications.md): deploying, updating and removing an application.
- [Deployment](deployment.md#network-policy): the hops a network policy of your own has to keep.
- [Troubleshooting](troubleshooting.md#cameras): camera symptoms outside the plane.
