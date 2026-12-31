# Baby monitor

The baby monitor turns a household camera into an alarm a parent's phone rings for. An operator configures a
**profile** (one monitored room: a camera, what it reacts to, and who may use it); a member's phone runs a
**session** on it; the backend evaluates sound detections and camera motion into **episodes** and tells every
phone with a live session. This page states the model and its rules. Endpoints, bounds, the episode transition
tables and the phone obligations are in [the baby monitor reference](../reference/baby-monitor.md);
the camera side (motion gate, media paths) is in [camera-media.md](camera-media.md).

## Building blocks

| Part | Where it runs | What it holds |
|---|---|---|
| Profiles | PostgreSQL, edited under `babymonitor.manage` | camera, sound classes, motion and quiet timings, members |
| Sound ingest | every replica, on the local device-event feed and on `camera.listening` reports | nothing; it finds the camera's profiles in the [configuration held in memory](cluster.md#configuration-writes) and calls their rooms |
| Room | one grain per profile (`BabyMonitorProfileGrain`, logic in `BabyMonitorRoom`), on any replica | in memory: sessions, recent detections, camera health, the last sign of listening; in grain storage: the open episode and the recent events |
| Picture probe | called by the room, in the background | snapshot or negotiation checks of a camera with a live session |
| Delivery | the room, over SignalR (`babyMonitor` on `DeviceUpdatesHub`, relayed between replicas over the bus) | messages to a per-user group |
| Phone runtime | the Android companion (`Reeve.Mobile.Core/BabyMonitor/`, Android pieces behind ports) | ringing, notifications, the per-profile episode memory, readiness |

A sound takes one path: the camera's plugin reports it to the replica that runs the plugin, that replica calls the
profile's grain, the grain decides at once and sends the message to the members' connections. Nothing on the path
waits for a tick, a queue or a database write.

## The server decides; the phone presents

### The backend decides what is an alarm

The backend evaluates detections and owns episode state; the phone presents the resulting state and messages.
Phone-side evaluation could not coordinate replicas or continue reliably across reconnects. The episode machine is
a pure function of state, rules, inputs, the time and a supplied episode id; it reads no clock and does no I/O, and
it is total: every state and input pair has one row.

### One grain holds one room

The cluster runs at most one activation of a profile's grain, so sessions, detections and the episode need no shared
store and no claims, and every call sees the result of the one before. The logic is a plain class with a time
provider, and the grain only adds activation, the timer and storage. The grain evaluates once per second while the
profile has a live session or an open episode, and for one session lifetime after it was activated. After that the timer
stops and a sound does nothing, because nobody watches the room.

The time after activation matters when a replica is lost: the grain starts on another replica with the next sound or
heartbeat, before the phones have opened their sessions again, and a sound in that gap still rings.

### Reads never hold up a sound

Motion, camera availability and the picture are read in the background, and the next tick takes the answer. A slow
database or plugin therefore delays only its own reading. The profile comes from the
[configuration held in memory](cluster.md#configuration-writes): each tick, sound and session start takes it as the
replica has it, with the names of its active members and without a retired camera. On a replica that has not loaded it
since its start the grain cannot start, the call fails, and the phone tries again.

### The message leaves before the state is stored

The episode with its acknowledgement and the last 20 recent events are written when an episode starts, rings, is
acknowledged or ends, and once a minute while it goes on. The write follows the messages, and a failed write is logged
while the room goes on from memory: an alarm that waits for a database is worse than an alarm that is forgotten by the
next activation. A new activation continues from what was stored, so an acknowledged episode does not ring again, and an
episode that went quiet in the meantime ends at once. Sessions, recent detections and camera health are not stored; phones
open their sessions again and health is observed again.

### Liveness is the time of the last evaluation

Every answer carries the time the room was last evaluated, and every call evaluates it. The phone judges liveness from
that value and from whether it gets an answer at all. A message's `SentAtUtc` is the evaluation that produced it, which the
phone uses to order messages and heartbeat answers that arrive on different connections. Times come from the clock of the
replica that holds the grain, so the replicas' clocks have to be synchronised.

A message lost to a failed or slow send is not repeated. It reaches the phone through the `State` of its next heartbeat.

## Who receives what

### Baby monitor endpoints and messages are cookie-only

The session, heartbeat, delete, state, acknowledge and test-alert endpoints, `profiles/mine`, and the per-user SignalR
group serve cookie-authenticated connections only; a personal-access-token hub connection never joins the group. A
token's device scope cannot be re-checked when the room sends.

### An alarm goes to every active member

The room sends to all active members of the profile, in parallel and with two seconds for each, and does not check their
access to the camera while sending: a check that hangs could silence an alarm. Access is checked when a session starts and at
every heartbeat, and a heartbeat without access ends the session. A phone without a session for the profile ignores its
messages, so a member who loses access hears nothing after the next heartbeat. The check reads the configuration held in
memory; on a replica that has not loaded it yet, the heartbeat renews the session.

### Only a newly added member must be active

Membership is checked as the profile is saved only for users being added: an existing member later disabled keeps
their place, and their use is refused by the access check (an inactive user counts as not a member there), not by
membership.

### A test alarm reaches one user

A test alarm has a cooldown of 30 seconds per session, kept with the session. It reaches only the requesting session's own
user and never touches episode state.

### A phone that stops monitoring is not reported to the household

A session that lapses without a `DELETE` is dropped silently: no message and no recent event. The other phone keeps monitoring, and waking the other parent to say the first one stopped
helps nobody. A phone that dies reports it on itself, quietly, through its dead-man switch.

### The baby monitor is turned on by a deployment option, not a household setting

`BabyMonitor:Enabled` (env `BabyMonitor__Enabled`), off by default and read once at start-up, lives in
`BabyMonitorOptions` beside the monitor's other settings. No web or phone control changes it; clients learn it from
`ClientFeatureFlags.BabyMonitor` on `/api/auth/me`, so `ClientFeatureFlags` carries only deployment facts. Whether a
deployment offers a baby monitor is the operator's decision, made once. Turning it on or off is a rollout: phones with
running sessions see the replicas restart and are told once that the operator turned it off. Profiles survive the
option being off. `UpdateHomeSettingsRequest.BabyMonitorEnabled` is read-only: a value that differs from the option is
refused.

## Where the room's inputs come from

### Motion is the camera's counted stretch at the motion gate

The room asks the camera's motion grain once per tick, only when the profile reacts to motion: a counted stretch is
motion; a masked stretch (a pan-tilt-zoom move) or no stretch is no motion. Motion does not require the camera to be
available, because a counted stretch already proves that a source vouches for it. A stretch outlives the movement by the
reporter's off-delay plus 4 to 6 seconds, so a new profile's default minimum motion duration is 25 seconds, about 15 seconds
of real movement. When the motion grain does not answer, motion is unknown and the sound rule goes on. The gate is described
in [camera-media.md](camera-media.md#motion).

### A report that somebody listens is also a repeated sound

A detector reports a sound when it begins. A child who cries for minutes would be one detection, and a detector that died
would look like a quiet room. A plugin that listens to a camera therefore contributes the device event `camera.listening`
every few seconds while its detector works, and names the sound class it hears at that moment, if any. The room takes every
report as proof that somebody listens, and a report with a monitored class also as a detection without a confidence. The same
class within two seconds counts once, so a detection and the report next to it are not two.

`camera.listening` is accepted only for a camera, is never published to the device-event feed and is not stored: it is a
sign of life, and an automation or a history would drown in it.

### Nobody listening is a fault

A profile with sound classes needs a report at least every 20 seconds. Without one the room lists `not-listening` like any
other camera fault. The count starts at the activation and at the first session, so a restart does not report it at once. A
profile that reacts to motion only has nothing to listen for and never lists it. A silent microphone in front of a working
detector is still not noticed.

## Camera health

### The picture is probed in the background

The picture is checked once per `PictureProbeIntervalSeconds` while the profile has a live session. A snapshot or
negotiation check can take up to 10 seconds, which is why it runs beside the tick. Each probe step runs on the thread pool and
is cut at its budget even when the callee blocks or ignores its token; the callee's slot stays taken until it really ends, so
at most one such call per camera and step is outstanding. A verdict belongs to the route it was probed on and is dropped when
the camera changed its source meanwhile.

### The probe asks the replica that holds the room

The probe asks the plugin and media path of that replica; for a plugin the question goes to the instance in its pool.
A false answer from `CanNegotiateAsync`, a throw or a timeout is no observation: a camera without a snapshot is healthy when
`CanNegotiateAsync` answers true, and a WebRTC-only camera never raises `no-picture` and is judged by its availability alone.
A WebRTC-only camera whose stream died while it still reports itself online goes unnoticed until it reports offline. Treating
a false answer as `no-picture` would ring falsely whenever the plugin cannot negotiate for a camera that is healthy.

### A plugin that is not running is a fault after a warm-up

A replica holds every enabled instance, running or as a remote object of the instance in its pool, so an enabled plugin that
is not running is still starting or broken. The probe gives
no verdict for it until `PictureProbeWarmupSeconds` (180) have passed since the replica started or the plugin was last
re-enabled, and `Failing` after that. The warm-up keeps a rollout from posting a notice
to every parent, and a crashed plugin that never reports its own health is otherwise silent. A camera whose plugin stays
down is listed 60 seconds after the warm-up ends.

### The picture probe asks a cold plane path again instead of waiting longer

When the probe is served by the media plane's remux, it repeats the snapshot request one `SnapshotTimeoutSeconds` apart
until the deployed plane's `readTimeout` + 2 seconds (16 by default) have passed, and reports `Failing` only if none gave a picture. go2rtc
waits 5 seconds for an RTSP DESCRIBE, which is not configurable, while an on-demand source such as a Matter camera takes 6
to 14 seconds to start; the plane keeps starting the source after go2rtc gives up, so the next request meets a warm path.
Holding the path open for the probe would keep the camera's encoder allocated all day for a check every 30 seconds. A plane
camera that is really down is reported up to 16 seconds after the probe starts, and the viewer-facing snapshot still uses one
attempt.

### A plugin call that never returns keeps that camera's picture check failing

The slot of a probe call belongs to the camera and the step, not to the loaded plugin, so a call that never returns keeps
that camera's picture check failing until the backend restarts, even across a plugin reload. The phone shows it as a
`no-picture` status, and rings once if it lasts five minutes. Restart the backend to clear it.

### A fault is raised after 60 seconds and cleared after 30, and needs positive evidence to clear

A signal is raised when it has read `Failing` for `HealthFailingSeconds` (60) and clears after `Ok` for half of
that. A gap with no observation, or time moving backwards, ends both runs, while a raised signal stays raised across a
gap: a room that cannot see the camera keeps a raised reason. Without a live session health is not judged. The detailed rule table is in the
[reference](../reference/baby-monitor.md#camera-health).

### Camera health never opens, extends or ends an episode

An offline camera reports no activity, and the camera-fault notice already tells the parents that the monitor cannot see,
so an episode open when the camera goes offline may end `quiet` while the notice stands. The episode and camera-health
machines stay independent.

### A cleared camera fault sends nothing

When a fault clears, the reason leaves `State.Health` and the phone withdraws its notice and turns the status green at its
next heartbeat. Camera faults reach the phone only through `State.Health`, never as a message, so a fault can stay shown for
up to one heartbeat interval after recovery.

### Disabling the camera's plugin is a camera fault

A camera is operator-stopped when the instance row of its active source is disabled or missing; with no active source (an
offline source is never active), when no source belongs to an enabled instance row. Its availability then counts as
failing, so the phone shows `camera-offline` like for any other fault. While the plugin is off the room is blind, and a phone
that said "watching" would mislead the parents. The picture of such a camera is not probed.

### A retired camera is treated as deleted

A camera retired by a device-type change is refused when a profile is saved and ignored by the room. Sessions stop as
for a deleted camera (`ended(profile-changed)`, heartbeat 403), and the profile shows `device.replaced` to managers and keeps
the retired device from retention until another camera is chosen. The replacement is by definition a device of another
type, and a baby monitor needs a camera; re-pointing the profile at it, or clearing the camera silently at purge, would lose
the profile's meaning without a trace.

## Ringing

### A failure is one quiet notice, and rings once after five minutes

The phone rings for a new episode, for the test alarm and once for monitoring that stays broken. A failure first gives
one ordinary notification that follows silent mode and Do Not Disturb, never loops and is never full-screen, plus a
status on the session screen. The failures are losing the server for 60 seconds, the dead-man switch, a stale evaluation,
and a camera offline or without a picture or not heard; a reminder after acknowledgement and the 12-hour "still
on" notice are quiet too. Most failures at night pass by themselves, and a monitor that cries wolf gets switched off. A
failure that lasts five minutes, whatever its cause and even if the cause changes, plays the chime once for at most 20
seconds with the full-screen alarm, because a sleeping parent does not see a quiet notice. It rings again only after
ten minutes without a failure, one ring covers every room that is broken at that moment, a detection in any room
replaces it, and each phone can turn it off. No server message says "ring" or "quiet": `alert` rings, `reminder` is
quiet, and camera faults come only through `State.Health`.

### An episode rings once on each phone, and OK acts on the phone where it is pressed

A phone rings for the first alert it hears of an episode. The server re-alerts an unacknowledged episode every five minutes,
and the phone turns a later alert into one quiet notice. The phone remembers, per profile, the last episode it rang for,
across reconnects, app restarts and reboots; a phone that joined mid-episode or was off at the first alert rings once. The
alarm offers one action, OK, on the notification, the full-screen alarm and the session tile: it stops the ring and removes
the alarm notification on that phone only, and sends the acknowledge call best effort, so the server records who answered
and stops its re-alerts. Another phone's acknowledgement does not stop a ring that has started here, and an episode
acknowledged before this phone rang for it does not ring. Parents together know which of them is getting up.

### A recurring problem chimes once

The problem notification sounds only the first time a given problem appears for a profile. The same problem coming back is
posted silently until the profile has had no problem for ten minutes or its session is started again. Ten minutes covers a
link flapping just past the 60-second bound and still lets a separate failure later in the night sound; a new kind of
problem sounds while an earlier one is latched.

### The alarm plays at a per-phone level the system volume only caps

Each phone sets its own alarm level, 0 to 100 % (25 % after install), and every ring, the preview and the test alarm play at
it from the first second. *p* % sounds as the system alarm volume would at *p* % of the alarm stream's range; below the
stream's lowest non-zero step the gain keeps falling along the same decibel line, and 0 % makes no sound. The player scales
its own gain against the alarm stream's current volume and decibel curve and never writes the system alarm volume, so a
process killed mid-ring leaves no system state behind and ringer mode and Do Not Disturb treat the ring as before. A player
can only attenuate, so the system alarm volume is a ceiling: below the level a ring plays at the system volume, and the
readiness volume light turns amber.

## The Android runtime

The Android pieces live in `Platforms/Android/BabyMonitor/` behind ports; the user-facing behaviour is in
[the mobile reference](../reference/mobile.md#baby-monitor).

Clock and wake lock. The runtime uses `SystemClock.elapsedRealtime` as its monotonic clock, because the .NET one
stops in deep sleep. It holds a partial wake lock with no timeout, released when the last profile stops or the
process dies, because .NET timers stall when the CPU suspends.

Dead-man switch. An exact alarm, re-armed on every contact. If the process dies, it fires a receiver that only posts
a quiet notice. It needs `SCHEDULE_EXACT_ALARM` on API 31 and later, which the user
grants from the readiness check.

Reboot. A reboot ends every session silently, so the boot receiver posts one notice and clears the persisted running
set. It touches no network.

Player. One looping player on the alarm stream, which sounds through a silenced ringer. Calls run on the main looper
and a later call supersedes an earlier one. Audio focus is requested only with a sound. The system alarm volume is the
ceiling and is never written.

Full-screen alarm. An activity built in code without MAUI, so it appears in a fresh process.

Channels. Three notification channels. The alert channel is versioned, because Android applies Do Not Disturb bypass
only to a channel created while policy access exists, and a channel's settings cannot change afterwards. Readiness
deletes and re-versions a pre-policy channel, never while an alarm notification is showing, since the delete would
take it down and nothing re-posts it. The alert channel makes no sound of its own (the player is the sound), and
importance High is what allows heads-up and the full-screen intent. Below API 28 alarms always pass the priority
filter.

Readiness. Readiness lights never block Start, and each fixable red or amber item opens the right system screen.

Automation notifications. They use three fixed channels, because Android freezes a channel's importance at creation.
Their intents use `AddFlags` (`SetFlags` would drop `NewTask`), their ids skip the baby monitor's reserved ids, and the
counter restarts with the process.

## When a replica stops or is lost

- The replica that holds the room stops in an orderly way: the next call starts the room elsewhere, usually within a second.
- The replica is lost: the cluster needs some seconds to notice, and sounds in that time are lost unless the detector repeats
  them. A cry that goes on is heard again with the next `camera.listening` report.
- Detections before the restart are not remembered, so a rule of several detections starts counting again.
- An alarm whose state was not stored before the loss is a new episode afterwards and rings again.
- While the database is away, a room that is running goes on and one that has to start cannot.
