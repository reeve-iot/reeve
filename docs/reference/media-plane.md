# Media plane

An installation may deploy one shared media server for the whole installation, the `media-plane`
[application](../architecture/applications.md). A plugin tells Reeve where the server may pull one of its cameras from,
either an address the server can dial or a negotiation the host holds. The plugin does nothing else: the host
registers the path over the plane's control API, posts the viewer's offer to the plane and relays the answer back.

Until the application is deployed, a camera keeps the transport its plugin gives it. Deploying it, publishing it and
the GPU are in the [media plane operator guide](../operations/media-plane.md).

## The application

The type `media-plane` is single per installation and declares one workload, `media-plane`, of kind `service` with
health mode `container`. Its image is the product image `media-plane`, which defaults to
`ghcr.io/reeve-iot/reeve-media-plane` at the running Reeve version
([images](../architecture/applications.md#images)). The image is built from `services/media-plane/`: MediaMTX and
go2rtc in one container, started under `tini` by an entrypoint that ends the container when either process ends. It
runs as user 1000 by default, with a read-only root filesystem and in-memory scratch directories `/tmp` (64 MiB) and
`/config` (16 MiB), where the entrypoint writes the remux's configuration. It requests 100m CPU and 128 MiB and is
limited to 2000m and 1 GiB.

### Parameters

Reeve checks `lanHost`, `publicHost`, `stunUrls`, `readTimeout`, `trackGatherTimeout` and `stunGatherTimeout` on the
deploy preview, the deploy and every parameter edit, and refuses an invalid value with a message naming the parameter.
An empty value is not checked and leaves the default.

| Parameter | Default | Variable | Rule and effect |
|---|---|---|---|
| `security.runAsUser` | `1000` | | Required. The numeric user the plane runs as |
| `security.readOnlyRootFilesystem` | `true` | | Keeps the root filesystem read-only |
| `camerasNetwork` | unset | | An operator network attached beside the provider's own, on which cameras and viewers reach the plane. Applied only when `network.mode` is `operatorNetwork`; the slot alone names the attachment |
| `lanHost` | unset | `MEDIA_PLANE_LAN_HOST` | A bare host name or IP address on the local network, announced to viewers. No scheme, port or path |
| `publicHost` | unset | `MEDIA_PLANE_PUBLIC_HOST` | A bare host name or IP address outside the local network, announced to viewers, under the same rule |
| `stunUrls` | unset | `MEDIA_PLANE_STUN_URLS` | Comma-separated, no spaces, each `stun:<host or IP>[:<port>]`. The STUN servers the plane learns its public address from |
| `stunGatherTimeout` | `2` | `MEDIA_PLANE_STUN_GATHER_TIMEOUT_SECONDS` | Whole seconds, 1 to 6. How long the plane's answer waits for STUN; used only with `stunUrls` |
| `trackGatherTimeout` | `20` | `MEDIA_PLANE_TRACK_GATHER_TIMEOUT_SECONDS` | Whole seconds, at least 10. A publishing camera's first-frame budget |
| `readTimeout` | `14` | `MEDIA_PLANE_READ_TIMEOUT_SECONDS` | Whole seconds, 10 to 16. The plane's read, handshake and on-demand start timeouts; the backend derives its own deadlines from it ([timeouts](#timeouts)) |
| `encoder` | `none` | `MEDIA_PLANE_ENCODER` | `none` (software re-encodes) or `vaapi` |
| `gpu` | unset | `MEDIA_PLANE_RENDER_DEVICE` | A host render device such as `/dev/dri/renderD128`, passed to the container with its render group found automatically |
| `gpuResource` | unset | | A device plugin's extended resource such as `gpu.intel.com/i915`; Kubernetes requests one |
| `logLevel` | `info` | `MEDIA_PLANE_LOG_LEVEL` | `error`, `warn`, `info` or `debug` |

The workload also has the reserved parameters of the workload library: `network.mode`, and, because 8189 is marked
external, `network.externalService` (`none`, `host`, `nodePort`, `loadBalancer`) with `network.loadBalancerIP`,
`network.externalTrafficPolicy` and `network.serviceAnnotations`
([publishing the media port](../operations/media-plane.md#publishing-the-media-port)).

The entrypoint turns the variables into MediaMTX's own: `readTimeout` into `MTX_READTIMEOUT`,
`MTX_WEBRTCHANDSHAKETIMEOUT` and `MTX_PATHDEFAULTS_SOURCEONDEMANDSTARTTIMEOUT`; `trackGatherTimeout` into
`MTX_WEBRTCTRACKGATHERTIMEOUT`; `lanHost` and `publicHost` into `MTX_WEBRTCADDITIONALHOSTS`; each `stunUrls` entry
into `MTX_WEBRTCICESERVERS2_<n>_URL` and `stunGatherTimeout` into `MTX_WEBRTCSTUNGATHERTIMEOUT`; `logLevel` into
`MTX_LOGLEVEL`. It refuses a timeout that is not a whole number of seconds, an `encoder` other than `none` or `vaapi`,
an unwritable `/config`, and an empty password or one with a character outside base64url, each with a line starting
`media-plane:` and exit code 64. `vaapi` with no render device in the container, or a `gpu` that is not a character
device there, starts with software encoding and logs why.

### Ports

| Name | Port | Protocol | External | Reached by |
|---|---|---|---|---|
| `media-udp` | 8189 | UDP | yes | Viewers and cameras |
| `media-tcp` | 8189 | TCP | yes | Viewers and cameras |
| `signalling` | 8889 | TCP | no | The backend: WHIP and WHEP |
| `control` | 9997 | TCP | no | The backend: MediaMTX's control API |
| `remux` | 1984 | TCP | no | The backend: go2rtc's API |

MediaMTX's RTSP listener is `127.0.0.1:8554` and go2rtc's is `127.0.0.1:8654`; neither is a declared port. go2rtc's
WebRTC, SRTP and HLS servers are off.

### The configuration in the image

`services/media-plane/mediamtx.yml` is the plane's configuration, read-only in the image; the variables above
override the keys they name.

| Key | Value | Why |
|---|---|---|
| `api`, `apiAddress` | on, `:9997` | The control API the backend registers paths through |
| `rtsp`, `rtspAddress`, `rtspTransports` | on, `127.0.0.1:8554`, `tcp` | Read only by the remux in the same container |
| `rtmp`, `hls`, `srt`, `moq`, `playback`, `metrics` | off | Not used |
| `webrtc`, `webrtcAddress` | on, `:8889` | WHIP and WHEP, reached by the backend only |
| `webrtcLocalUDPAddress`, `webrtcLocalTCPAddress` | `:8189` | One multiplexed media port over UDP and TCP |
| `webrtcIPsFromInterfaces` | `yes` | Announce the container's own addresses |
| `webrtcAdditionalHosts` | `[]` | Replaced by `lanHost` and `publicHost` |
| `webrtcTrackGatherTimeout` | `20s` | Replaced by `trackGatherTimeout` |
| `readTimeout`, `webrtcHandshakeTimeout`, `pathDefaults.sourceOnDemandStartTimeout` | `14s` | Replaced by `readTimeout` |
| `authInternalUsers` | `reeve` with publish, read and API, its password from `MTX_AUTHINTERNALUSERS_0_PASS`; `any` from `127.0.0.1/32` read-only | The backend's account, and the remux's read access |
| `paths` | `{}` | The backend registers paths at runtime |

The entrypoint writes the remux's `/config/go2rtc.yaml` at every start, readable only by the plane's user: the API on
`:1984` behind the account `reeve` and the plane's password, asked of loopback callers too, and serving only
`/api/streams`, `/api/frame.jpeg`, `/api/stream.mp4` and `/api/ffmpeg/hardware`; RTSP on `127.0.0.1:8654`; WebRTC,
SRTP and HLS off; and, with `encoder` `vaapi`, one `ffmpeg` entry `h264/vaapi` naming the render device. It has no
`streams` key. The backend sends the account with every remux call, and the camera proxy sends it with every snapshot
and fMP4 read through the remux.

When MediaMTX or go2rtc ends, for any reason and with any status, the entrypoint stops the other and the container
ends with a non-zero status, so the provider restarts the whole plane.

## Credentials

Reeve generates two values of 32 random bytes each, base64url-encoded, the first time it needs them (the first
deployment, or the first lookup of a deployed plane): the plane's password and the ingest secret. It stores them in
`integration.integration_settings` under the integration `mediaPlane` and the key `credentials`, each protected by ASP.NET
Data Protection with the purpose `Reeve.MediaPlane.Credentials.v1`. The plane's workload declares the provisioned
credential `media-plane-password`, which the workload credential port resolves from that row and the provider sets as
`MTX_AUTHINTERNALUSERS_0_PASS`. The backend authenticates as `reeve` with the same password.

Removing the application with `purgeData=true` deletes the row, and the next deployment generates new values. A
stored value this installation's key ring cannot unprotect fails with a message that says to remove the media plane
with its data and deploy it again.

## How the backend finds the plane

A replica looks the plane up when it starts and again after a change of the deployments or of the workload settings
([configuration writes](../architecture/cluster.md#configuration-writes)). It reads the `media-plane` application; when the application is
enabled and its `media-plane` workload row exists and is not `Terminating`, the replica addresses the plane by the
workload's object name, qualified as `<name>.<namespace>.svc` on Kubernetes when the provider names a namespace:
`http://<name>:9997/` for control, `http://<name>:8889/` for signalling, `http://<name>:1984/`
for the remux, and `rtsp://127.0.0.1:8554/` as the address the remux reads from. It takes `readTimeout` and `encoder`
from the workload's resolved parameters. Otherwise the plane is absent and every camera keeps the transport its plugin
gives it. A failed lookup keeps the last location, logs a warning and is repeated with growing pauses.

## Backend settings

What is left in `Cameras:MediaPlane` belongs to a backend replica, not to the plane. Every setting is read at start.
As environment variables they are `Cameras__MediaPlane__<Setting>`.

| Setting | Default | Effect |
|---|---|---|
| `ViewerStunUrls__<n>` | none | The STUN servers a viewer's browser is given, so a viewer outside the home can learn its own public address. The chart sets them from `cameras.viewerStunUrls`, Compose from `CAMERAS_VIEWER_STUN_URL_0` and `_1`. Each entry must be exactly `stun:host` or `stun:host:port`: an entry that is not is dropped with a warning at start naming its index and never its value, and the valid ones stay. An empty entry is skipped without a warning. With no valid entry no servers are sent, viewer candidates are not forwarded and nothing is recorded |
| `IngestAddress` | none | Where the plane reaches **this replica** to pull a camera it cannot dial. The chart sets the pod's own address, because a negotiation lives on the replica that answered and is ended there; Compose sets the backend service. A replica that serves ingest carries it in its [status report](alerts.md#replica-status-reports), and another replica leaves a camera path pulled from a running replica's address alone ([replicas share one path](../architecture/camera-webrtc-signalling.md#replicas-share-one-path-per-camera)). Without it the replica serves no ingest, and a camera with no address of its own keeps the transport it had |
| `PathReadyWait` | `00:00:04` | How long a viewer waits for a held-open camera path to start carrying its camera before the URL is handed out. Zero turns the wait off. Above 8 seconds it is refused at start |
| `IngestCandidateGrace` | `00:00:00.750` | How long to keep collecting candidates after the answer, for a camera that never says it has sent its last; the plane takes none later |
| `IngestCapacity` | `32` | How many cameras one replica holds negotiations for at once. Each is an encoder on a device, so a plane that stops tearing them down costs one camera rather than every camera; a camera already held may always renegotiate, which replaces its session rather than adding one |

### Refused settings

The backend refuses to start while any of these is set, with one message naming each that is: they are not read,
because Reeve deploys the plane and finds its address, password and settings itself. Remove them, start again and
deploy the media plane in Integrations, Media Plane.

| Setting | Where it comes from |
|---|---|
| `Enabled` | The plane is used while its application is deployed and enabled |
| `ControlAddress`, `SignallingAddress`, `RemuxAddress`, `RtspAddress` | Derived from the workload's name and the fixed ports |
| `Username`, `Password`, `Password_FILE`, `Password_REF` | The account is `reeve`; Reeve generates the password |
| `IngestSecret`, `IngestSecret_FILE`, `IngestSecret_REF` | Reeve generates the ingest secret |
| `PlaneReadTimeout`, `IngestBudget`, `WhepWait` | `readTimeout` on the application; the two budgets are derived from it |
| `EncoderHardware` | `encoder` on the application |

## Access and topology

The plane's control, signalling and remux APIs are reachable only on the provider's own network, where the backend
calls them, and the viewer is never told the plane exists. The control API accepts arbitrary source addresses, so a
plugin that could reach it could point a camera at anything. It hides the user part of a camera's address when read
(`rtsp://<redacted>:<redacted>@host/path`), and gives back credentials a plugin put in the path or the query. The API
sits behind the `reeve` account only the backend holds and, where you add one, behind a network policy naming the
backend's pods. A plugin workload on the same network could still dial the plane's name, and the account is what stops
it.

UDP and TCP media share one port number, so the ports a firewall must name do not grow with cameras or viewers. The
port viewers reach must equal the port the plane listens on: a rewritten external port leaves every session in ICE
checking with no error on either side. The `-external` Service the Kubernetes provider renders therefore publishes 8189
on 8189.

The plane runs as exactly one replica, because sessions live in its memory and a second replica would answer half
the checks for sessions it does not hold; Reeve refuses a `workload.replicas` other than `1`. Changing an announced address restarts the plane and terminates every
session. Adding and removing camera paths costs nothing.

## When a camera uses the plane

A camera is served by the plane when its plugin declares a plane ingest. The plugin decides, because only it knows
whether its own peering is reachable, and its own workload is the fallback. A plugin that declares no ingest never
reaches the plane. The plane reads the camera once and fans that pull out to the browser, the phone and the Matter
bridge. This matters because the reference hardware allocates one encoder, so a second reader of the device would
get a black tile.

Every case in which the plane has no answer falls back to the transport the camera already had: no plane deployed,
no ingest declared, a plane or remux that would not take the camera. A plugin cannot see whether a plane is
deployed, which is why the choice lives in the host. When any hop refuses, Reeve offers no origin at all rather than
a URL that would fail. That covers a plane that will not take the registration and a remux that will not take the
stream or stops answering. The surfaces that list transports read a declared path as a camera that streams, so a
failing URL must never be offered.

Calls to the plane and the remux return a result instead of throwing, and an unanswered question is distinct from
zero. Viewer and reader counts are null when unanswered, so an unreachable plane does not look like an unwatched
plane. A failed read leaves the camera on the transport it had. The control and remux clients have a finite
timeout, so a hung plane costs a camera its registration and never ties up a request thread. The remux timeout is
one step above the plane's read timeout.

Only the replica holding a camera's plugin declares its plane ingest and registers the path. Every replica reads what
was registered, because every replica finds the same plane. A replica with no ingest address of its own does not
register a camera the plane cannot dial, because it would point the plane at a backend that cannot negotiate.

### Registration happens when a viewer asks for transports

For a plane-backed camera, resolving the origin in `stream-info` creates the plane path and the remux stream. That
is three round trips on the provider's network, paid only by cameras whose plugin declares a plane ingest. Registering
first keeps the answer honest, since advertising a path and registering it later would advertise a transport that
fails on first use. Nothing is dialled by registration: on-demand paths and the remux wait for a consumer, so no
encoder is allocated until a viewer arrives.

A preview without video asks for a still every second. For the still route (`GET /api/devices/{id}/camera/snapshot`) a
replica therefore remembers a resolved plane origin for one minute, in memory, so that only the first still of a minute
asks the plugin, the plane and the remux. The viewer's rights and the camera's privacy are checked for every still. The
origin is forgotten when a still does not arrive whole or is empty, which is how the remux answers for a stream whose
plane path is gone (200 with no body), and does not count once the plugin instance was started again
or the plane's settings or switches changed. After a restart of the plane, the first still of a camera that was
remembered fails and the next one registers it again. Every other route resolves the camera each time, and an origin
the plugin itself gave is never remembered, because nothing promises that it can be used twice.

## Timeouts

The plane's `readTimeout` parameter defaults to 14 seconds, and the other waits derive from it. The backend reads it
from the deployed workload: its ingest budget (12 s) and WHEP wait (16 s) sit one step of 2 seconds either side of it.
The plane's own `readTimeout`, `webrtcHandshakeTimeout` and `pathDefaults.sourceOnDemandStartTimeout` are set from the
same value by the entrypoint. A change restarts the plane and applies to every path it holds.

The default is 14 seconds because a Matter camera with no route to the internet waits about ten seconds on its
built-in STUN server before it answers with host candidates only, and a home camera without internet is an ordinary
configuration. Reeve refuses a value outside 10 s to 16 s so the longest wait stays inside the viewer's 20-second
window. The full budget table is in
[camera WebRTC signalling](../architecture/camera-webrtc-signalling.md#the-third-path-a-camera-the-media-plane-pulls).

The per-path `sourceOnDemandStartTimeout` defaults to 10 s in MediaMTX and ends a waiting viewer and the source
with it, whatever `readTimeout` is. That is why it is set from the same value. These settings stay at their
defaults: `sourceOnDemandCloseAfter` (which runs only after the last reader leaves), the per-path
`whepHandshakeTimeout`, `whepSTUNGatherTimeout` and `whepTrackGatherTimeout`, and the global `writeTimeout`.
`trackGatherTimeout` and `stunGatherTimeout` are parameters of their own, and the backend's `PathReadyWait` and
`IngestCandidateGrace` are separate settings.

`trackGatherTimeout` is not part of this chain. It is the time a publisher has to produce a first frame, and raising it
does not change what a viewer waits.

A plane that stays quiet past the viewer's window is not recovered: the socket closes and the request is cancelled.
An installation with no plane never reaches any of this.

## STUN

With `stunUrls` the plane gathers a server-reflexive address from public STUN servers, bounded by
`stunGatherTimeout` (2 s), and puts it in its answer. Only `stun:` entries are accepted, and the plane never holds a
credential. The gather wait applies to every answer, LAN viewers included. Ingest is unaffected, because the plane's
WHEP client takes its ICE servers from the target.

The viewer-side list is the separate backend setting `Cameras:MediaPlane:ViewerStunUrls`. Plane STUN does not
enable viewer STUN. Operators choose STUN, a public port, or both; see
[viewers outside the home](../operations/media-plane.md#viewers-outside-the-home).

## The ingest credential

For a camera the plane cannot dial, the plane pulls from the backend over WHEP. It presents a credential derived per
camera path from the ingest secret Reeve generated ([credentials](#credentials)), and the backend compares it in
constant time. Any replica can compute it, a leaked credential opens that one camera only, and a replica without an
`IngestAddress` serves no ingest. Matter media tickets work the same way; see
[Matter bridge cameras](matter-bridge.md#cameras).

## The fMP4 transport and the remux

A camera that the plane pulls and no workload proxies has exactly one transport on its own, WebRTC, which is all a
Matter camera negotiates. A browser that cannot reach the plane over UDP or ICE-TCP would show a dark tile, and so
would the phone, whose picture is a `WebView` on the same preview and has no WebRTC stack. The fMP4 transport covers
those viewers.

### The remux

go2rtc runs in the plane's own container and reads the plane over RTSP on loopback. The RTSP listener is bound to
loopback and is published by no port. The backend registers the camera's plane path on the remux over its API port and
gets back an origin naming `/api/stream.mp4` and `/api/frame.jpeg` under it. The plane and the remux start, restart and
stop together.

The remux reads anonymously and its source carries no credential. The plane authenticates RTSP against the same
account as its control API, and go2rtc keeps every registered source verbatim in a stream table its API serves back,
so a source that named the plane's password would show it there. The plane instead has one anonymous reader limited to
`127.0.0.1/32` and to `read`, which only a process in its own container can be. go2rtc holds the password only to guard
its own API, and `/api/config`, which would return it, is not among the routes it serves.

### Passing through or re-encoding

Before registering a camera on the remux, the backend reads the plane's runtime path endpoint (`v3/paths/get/<path>`,
whose `tracks2` carries codec, profile and resolution). The configuration endpoint cannot answer this, because a path
can be configured and carry nothing. A camera sending H.264 is passed through untouched. Only a camera whose codec
the consumers cannot decode is re-encoded, and only to H.264, because H.265 out of the remux is `hvc1`, which Chrome
and Firefox do not play through MSE. If transcoding is off and the camera cannot be repackaged as it is, the fMP4
transport is not offered.

The plane describes only a path something is reading, and the backend resolves before anyone reads, so on a cold
camera the plane says nothing. The backend therefore remembers each camera's last seen codec, per replica, in
memory. A live answer always replaces the remembered one, and the memory is used only when the plane is silent.
The first viewer of a camera a replica has never seen gets a pass-through, and a restart forgets everything.

### Hardware encoding

With `encoder` `none`, the backend still re-encodes a camera the consumers cannot decode, in software on the plane's
CPU budget. Hardware is requested only when the deployed plane's `encoder` is `vaapi`, which is also what makes the
entrypoint write go2rtc's `h264/vaapi` entry, so the two cannot disagree: go2rtc accepts a source naming a device its
configuration has no `ffmpeg:` entry for, and a mismatch would publish a URL whose ffmpeg fails for every reader.

The entry names the device (`-init_hw_device vaapi=va:<path> -filter_hw_device va -c:v h264_vaapi`), because go2rtc's
own `#hardware` flags insert `hwupload` without a device reference and ffmpeg refuses them. An `ffmpeg:` source
publishes back through go2rtc's own RTSP listener, which is why that listener is on `127.0.0.1:8654`, a port that
differs from the plane's in the same network namespace.

How the device reaches the container is the provider's: on Docker the `gpu` device with its render group, on
Kubernetes one `gpuResource` from a device plugin or, failing that, the `gpu` device with privileged mode, because the
runtime's device cgroup denies an unprivileged pod a device it did not allocate (`EPERM`, which ffmpeg reports as
`No VA display found`, the same message as having no device). A device the container cannot open looks the same at
runtime as having no card: a healthy plane that encodes in software. The Transcoding tab's encoder probe tells them
apart ([operator switches](#operator-switches)).

### go2rtc behaviour to know

What follows holds for the go2rtc in the image.

- It writes every registered stream back into the config file it loaded. A read-only file would therefore answer 400
  to a registration it has already applied, which is why its configuration lives in the `/config` scratch directory,
  and the backend reads the stream table back instead of trusting the status code. A restart starts with no streams,
  and the backend registers one per camera when a viewer asks.
- Seeding `streams` as an empty flow mapping breaks its YAML writer, and every write then fails with
  `yaml: line N: did not find expected key`. The configuration carries no such key.
- It asks callers outside loopback for `api.username` and `api.password`, and loopback callers too once
  `api.local_auth` is on. The entrypoint sets all three, so every caller presents the plane's account. The API dials any
  address an authenticated caller names, so keep its port on the provider's own network as well
  ([access and topology](#access-and-topology)).

A deleted camera leaves its remux stream behind. The plane path sweep does not reach the remux's table. The leftover
entry has an idle producer that dials nothing and is cleared by a restart, because the configuration lives in a
scratch directory. The growth is bounded by the number of cameras an installation has ever had.

## Plane paths

### Naming

A camera's plane path name is a prefix plus a hash of the plugin's source id, so a restart addresses the same paths
and arbitrary device ids become safe path segments. Names cannot be reversed, so the backend builds its directory
forward from every source. The prefix marks a path as this backend's, so the sweep never touches the plane's own
`all_others` or an operator's hand-written paths. Two devices that produce the same name share one path, and the
last writer wins.

### Readiness and the hold

An on-demand path is dialled when a viewer arrives and dropped when the last one leaves. With the image's MediaMTX it
answers `ready: false` with `tracks2: []` whether the camera is fine or unreachable, `readyTime` is forgotten when
the last reader goes, and `online` is true even for an address nothing answers on. It carries no liveness.

A path the plane dials itself (`rtsp`/`rtsps`) is held open (`sourceOnDemand: false`), and its `ready` is then
accurate with nobody watching. That costs nothing new for an RTSP camera whose plugin workload already holds it
around the clock. A camera the host negotiates for stays on demand, because the reference hardware allocates one
encoder and holding it would spend the camera's only stream on nobody. The wanted hold can be computed by every
replica: a path is held open when the plane dials the camera itself and either live transport is on. The sweeping
replica reads the kind from the path's source scheme (`rtsp`/`rtsps` against `whep`/`wheps`) and nothing else from
that field, which carries the camera's address.

A held path dials its camera the moment it is created, and MediaMTX answers a reader that arrives first with "no
stream is available on path", where an on-demand path would hold that reader. So registration, and a replica's
read of a path another replica registered, return for a held path only once the runtime endpoint says `ready`, for
at most `PathReadyWait` (default 4 s, at most 8 s). A path that does not come up is handed over as it is, and that
replica does not wait for it again for 30 seconds unless it adds the path anew. A camera that is down therefore costs
one wait per replica rather than one per snapshot frame. On-demand paths are not waited for. Routes that resolve an
origin without reading the plane (`stream-info`, the slot probe, event media links) pay the wait too, once per
cooldown per replica for a camera that is down.

A `sourceOnDemand` patch answers 200 but makes the server reload and close the path in both directions, and
deleting and re-adding the path is no better. The sweep therefore patches only a path that reports no reader, with
the reader count re-read for that path immediately before the patch. A plane that does not answer reads as unknown,
never idle. A window of one round trip remains, because the API has no compare-and-set, and losing it costs one
viewer a reconnect. Registration never changes the hold, or the second viewer of a path would cut the first.

### The sweep

A path is registered when a viewer first opens that camera, and nothing in deleting a camera, removing a plugin
instance or re-keying a device source reaches the plane. The sweep closes that: it reads every path the plane holds,
works out which ones this backend would register for the device sources that still exist, and deletes the rest. It
is the maintenance step `media-paths`, which runs once in the home, and a plane that is not deployed is never asked
anything.

It runs every five minutes, which is also how long a switch change can wait for it. While it has something
outstanding (a path it had to skip because a viewer was reading it, or a plane that did not say whether one is) it
runs once a minute, since nothing signals a reader leaving. The sweep
reads the plane before the cameras, so a camera that appears in between owns any path it finds. A database read
failure abandons the sweep.

### Changed credentials

The plane hides the user name and password it holds, so a replica cannot read whether they are still the camera's. It remembers a
fingerprint of the credentials it sent, in memory. When the plane holds the camera's address and the replica does not
know the credentials, as after a restart, or knows others, it sends the full address once with a `PATCH` and remembers
it. The server leaves a path whose address did not change alone, so its viewers notice nothing; a changed password
makes it dial the camera again. That is one request per camera and replica after a restart. A `PATCH` the plane did not
take is sent again by the next viewer. A changed host or path of the address deletes the path and adds it anew.

### Refused registrations

Every viewer resolves the camera again, so the host reads a path before adding it (adding a held path is refused
with 400). A 400 for a path the plane still does not hold afterwards is a verdict on that body, and the same body
is not sent again for 30 seconds, doubling per pause up to 15 minutes. A changed address or credential is a
different body and is sent at once. A path the plane holds is not refused this way: its new credentials go out as
described above. A 401, 404, 429, 5xx or no answer concerns the channel and pauses nothing. The
pause lives in replica memory, so a restart clears it.

## Operator switches

Integrations, Media Plane has switches for WebRTC, fMP4 and transcoding, plus Force re-encoding. They narrow what
the deployed plane provides for the whole household, and they are not a second place to deploy from.

The effective setting is the deployment AND the switch, so a switch can only narrow what the deployment provides.
Every serving path (the WebRTC opener, the fMP4 origin resolver, its transcoding branch and the transport-obstacle
reporter) uses the effective value. Only the operator page also shows the stored value beside the deployment. A
transport the plane does not provide is never treated as available.

The write endpoint stores the three booleans as given and refuses nothing. Validating against the deployment, which
each replica reads on its own every ten seconds, would give different verdicts on different replicas. A transport
stored as on for a part the plane does not provide has no effect until it does. Saving returns the recomputed status,
showing what the deployment narrowed the request to.

A switch stops the next viewer and never the current one. `stream-info` stops advertising the transport and
`webrtc.ws` answers 404 for a camera the plane was carrying, while open sessions run to their end. A switch deletes
no plane path and no remux stream, so turning a transport back on serves the next viewer without a restart. The
sweep releases the camera behind each path once neither live transport reads it.

Force re-encoding depends on transcoding: it is effective only when transcoding is also on, because forcing alone
would drop the transport for cameras that were fine. Where every camera sends H.264 the re-encode branch is never
taken, so without Force re-encoding a bound card cannot be told from a broken one. The page states the cost (one
encode per camera) before the switch moves.

Every media-plane administration call checks `cameras.media.view` before contacting the plane, so an unauthorised
caller cannot probe it. Changing a switch takes `cameras.media.manage`. Status probes the plane and the remux
concurrently, so a down plane costs one connect timeout. A refresh re-probes, and opening the page alone never
does. The remux's encoder probe doubles as its reachability check and reads a cache that keeps the last real answer
for five minutes, so a page load never runs ffmpeg per codec and accelerator in the plane, and a briefly
unreachable remux does not pin "no encoder". Once the plane is deployed, the status names
`Cameras:MediaPlane:IngestAddress` as a missing setting on a replica that has none. While the plane is not deployed, the Cameras and Transcoding tabs say so
and link to Overview, where it is deployed.

## See also

- [Media plane operator guide](../operations/media-plane.md): deploying it, publishing it, reaching it from outside
  the home and the GPU.
- [Applications](../architecture/applications.md): the application model the plane is deployed with.
- [Camera media](../architecture/camera-media.md): the camera media proxy, viewer slots and the transports.
- [Camera WebRTC signalling](../architecture/camera-webrtc-signalling.md): the negotiation the host relays,
  including the case where the plane is the viewer's peer.
- [Matter bridge](matter-bridge.md#cameras): the bridge reads a camera the plane carries through the backend's
  media endpoint, like any other viewer. Which Matter camera type it composes does not depend on the plane.
