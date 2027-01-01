# Custom widgets

A custom widget is a static browser bundle that renders on the dashboard inside a sandboxed iframe and talks to the
host only by message passing. This page covers the sandbox, the manifest, the SDK, distribution, and the gallery that
browses and installs them.

## The sandbox is the entire trust boundary

```
sandbox="allow-scripts"          — allow-same-origin is deliberately withheld
sandbox allow-scripts; default-src 'none'; script-src 'self' <bundle hashes>; style-src 'unsafe-inline'; connect-src 'self'
```

The iframe attribute and the runtime page's own `sandbox` directive say the same thing, so the runtime URL opened
outside its frame (a new tab, a link) still runs in an opaque origin, without the user's session. The SDK needs
nothing more: its runtime script says hello to its parent with `postMessage` and hands it one end of a message channel, and
the configuration and everything after it go through that port.

Widgets are not plugins. A plugin is an assembly or a program that runs in a pool with no runtime sandbox, which is
why plugins are signed and trusted per publisher. A widget is contained by the browser, so widgets have no per-widget
trust badges, certification tiers or signing.

| Rule | Detail |
|---|---|
| A widget never receives the user's token | All host communication is message passing. |
| A widget may only touch devices explicitly bound to it in the dashboard configuration | The host checks every action, subscription and history query against those bindings. |
| The sandbox is never relaxed for preview | Preview mounts the production runtime with a flag, using the identical sandbox attribute and policy. |
| The installed runtime policy never permits inline script | |

Repositories carry a trust level (trusted, shown as `Verified` in the API, community or local). It only drives the
warning shown at install and is not a security control. The sandbox is. A repository a resource index creates is trusted when that index is the official one
(the host's built-in official index URL) and community otherwise; each sync of the index sets it again. A repository an
administrator added before an index listed it keeps the trust level the administrator chose.

## Manifest

```json
{
  "id": "energy-flow", "version": "2.1.0", "displayName": "Energy Flow",
  "description": "Visualises energy flows between sources, batteries and loads.",
  "category": "Energy", "tags": ["energy", "solar"], "author": "<author>",
  "minSdkVersion": "1.20.0", "screenshots": ["screenshots/overview.png"],
  "changelogUrl": "CHANGELOG.md", "entry": "dist/energy-flow.js",
  "configSchema": { "type": "object", "properties": {
    "title": { "type": "string", "default": "My Light" },
    "refreshInterval": { "type": "number", "minimum": 10, "default": 60 } } },
  "dataBindings": [{ "name": "mainDevice", "type": "Device", "required": true }],
  "capabilities": ["realtime", "action-execute"]
}
```

`id`, `version` and `displayName` are required; everything else is optional. `category` accepts any string — unlisted
ones group under "Other". `minSdkVersion` picks the [SDK](#sdk) API and is described below. `minBackendVersion`, for a
widget without it, drives a compatibility chip in the gallery. `screenshots` are relative paths inside the bundle; the
first is the card thumbnail.

### The SDK version a widget needs

`minSdkVersion` is the lowest Reeve SDK version the widget needs. A Reeve runs the widget when the SDK it provides
(`sdkVersion` in the system status) has the same major and is at least that version
([the rule plugins follow](../architecture/plugins.md#a-plugins-floor-names-the-sdk-and-one-rule-judges-it)). It is
never compared with the Reeve version.

- A manifest that declares `minSdkVersion` beside `minBackendVersion`, `maxBackendVersion`, `compatibility` or
  `builds`, or whose `minSdkVersion` is not a semantic version, is invalid. The repository sync fails and says why.
- A widget without `minSdkVersion` is not judged by this rule; `minBackendVersion` only drives the gallery's chip and
  filter.
- Install and update refuse a widget whose `minSdkVersion` is not met, before anything is stored, with 409 and
  `sdk_too_old` or `sdk_major_mismatch`. The message names both versions and says whether to upgrade Reeve or to ask
  the publisher for a release built for this SDK major. Such a release is not offered as an update. The gallery still
  lists the widget, marked as not compatible, with the reason.
- An installed widget whose `minSdkVersion` is no longer met (after a downgrade of Reeve, or on a new SDK major) is
  kept. `GET /api/widgets/installed/{installationId}/compatibility` reports it, as do the installed list and the
  choices.
- `Repositories:CompatibilityEnforcement=Warn` admits a widget refused as `sdk_too_old`, as it does a plugin. The
  verdict still carries the reason. A major mismatch and an invalid manifest are refused in both modes.
- On a dashboard, a widget that is refused shows the reason and the message instead of its frame.
- A Reeve that does not read `minSdkVersion` installs the widget and provides no `window.reeve`. Check for it and say
  that the widget needs a newer Reeve.

The host generates the configuration form from `configSchema` (JSON Schema draft 7). Custom formats render dedicated
pickers: `device-id`, `room-id`, `color`, `duration`. Each `dataBindings` entry renders a picker filtered by the
capabilities it requires.

A manifest is capped at 100 entries, and every bundle file, screenshots included, at one mebibyte. The checksum
covers all declared bundle bytes in declaration order. A mismatch marks the entry tampered and blocks install.

## SDK

The runtime page loads `/widget-sdk.js` before the bundle's scripts. The manifest decides which API a widget gets:

- Without `minSdkVersion`, the widget gets version 1, `window.ReeveWidgetSDK`. It keeps working.
- With `minSdkVersion`, it gets version 2, `window.reeve`. `window.ReeveWidgetSDK` does not answer there, and the
  manifest's `capabilities` are enforced.

A widget that uses `window.ReeveWidgetSDK` must therefore not add `minSdkVersion`.

### Version 2: `window.reeve`

The npm package `@reeve-iot/widget-sdk` holds the types of this API and a mock of it for tests. It is published with the
Reeve SDK from version 1.20.0 on, and its [README](https://github.com/reeve-iot/reeve-sdk/tree/main/node/widget-sdk#readme)
describes the full API. Put the version of the package you build against into `minSdkVersion`.

```js
const widget = await window.reeve.connect()
widget.watch({ kind: 'device', id: widget.config.mainDevice }, (snapshot) => {
  document.body.textContent = snapshot.status === 'ready' ? snapshot.value.name : snapshot.status
})
```

`connect()` resolves to the widget's API. `config` is the configuration, bindings merged in.

| Call | Capability | Behaviour |
|---|---|---|
| `watch(ref, listener)` | `realtime` | `ref` is `{ kind: 'device', id }`. The listener gets a snapshot: `loading`, `ready` with `value` and `stale`, `missing`, or `failed` with `message`. `stale` means that live updates are interrupted. A new snapshot follows when the view or `stale` changes. Returns a function that stops the watch. |
| `act(command)` | `action-execute` | `{ kind: 'deviceCommand', deviceId, values }`, with canonical controllable capability keys in `values`. Resolves with nothing once the command is sent; the new value arrives through `watch`. A critical command waits for the resident to confirm it, and rejects if declined. |
| `query(question)` | `history-query` | `{ kind: 'history', deviceId, key?, range? }`. Resolves to `{ fromUtc, toUtc, telemetry[], stateEvents[] }`. A member it does not know, or a `range.limit` that is not a positive whole number, is refused. |
| `log(level, message)` | none | Sends a line to the browser console. `level` is `debug`, `info`, `warn` or `error`. |

A call whose capability the manifest does not declare, or whose device is not bound, is refused: `act` and `query`
reject with an `Error`, and `watch` delivers `failed`.

The value of a watched device is its `id`, `name`, `roomId`, `roomName`, `type`, `availability` (`Online`, `Offline` or
`Unknown`), `silent`, `canControl`, `capabilities` and `values`.

- `silent` marks a sensor, or a smoke, carbon monoxide or gas detector, that has stopped reporting
  ([health and freshness](devices.md#health-and-freshness)). Do not show its readings as current.
- `canControl` says whether the viewer may control the device. A command from a viewer who may not is refused.
- `values` holds the canonical values by capability key. A capability without a value is not there.
- While a device is offline `values` may be empty: a page that was already open keeps the last ones until the next
  read. `capabilities` still says what the device can do, and is empty only if
  the device never declared any.

For light and dark, Reeve sets `color-scheme` on the widget's `<html>` to `light` or `dark`, before `connect()` resolves
and when the resident switches the theme. Use `light-dark()` or system colours, and do not set `color-scheme` yourself.

### Moving a widget from version 1 to version 2

In the manifest, add `minSdkVersion` (1.20.0 or newer), remove `minBackendVersion`, `maxBackendVersion`,
`compatibility` and `builds`, and list under `capabilities` everything the widget uses. Then change the calls:

| Version 1 | Version 2 |
|---|---|
| `onConfig(cb)` | `(await window.reeve.connect()).config`. A changed configuration reloads the widget. |
| `subscribe(id, key, cb)` | `watch({ kind: 'device', id }, cb)`, then read `snapshot.value.values[key]` once `status` is `ready`. A raw state value and a set of tokens are not in `values`. |
| `callAction(id, key, params)` | `act({ kind: 'deviceCommand', deviceId: id, values })`. `values` is the property map, `{ [key]: params }` for a scalar, or `{ [key]: true }` for a bare actuation. |
| `queryHistory(id, key, range)` | `query({ kind: 'history', deviceId: id, key, range })` |
| `log(level, message)` | `log(level, message)` |

Failed calls reject with an `Error` instead of a text.

### `window.ReeveWidgetSDK`

| Call | Behaviour |
|---|---|
| `onConfig(cb)` | Receive the configuration, bindings merged in. `cb` is called after `onConfig` returns, never inside it. A second call replaces the callback and delivers again. |
| `subscribe(deviceId, capability, cb)` | `cb` receives the current value, then the value again whenever the device reports something new, whether or not this value changed. A later callback for the same device and capability receives the last value at once. |
| `callAction(deviceId, action, params)` | Write to a bound device. Resolves with the command response. A write to a critical capability waits for the resident to confirm it in the host; declined, it rejects and nothing is sent. |
| `queryHistory(deviceId, capability, range)` | Historical telemetry; without a `capability`, of every metric of the device. `range` is an optional `{ fromUtc?, toUtc?, limit? }` window; other members and a limit that is not a positive whole number are ignored. Resolves to `{ deviceId, fromUtc, toUtc, telemetry[], stateEvents[] }`. |
| `log(level, message)` | Send a line to the host console. |

A call made before the host has answered waits for the answer. `callAction` and `queryHistory` reject with a text, not an
`Error`; only a widget that declares `minSdkVersion` and calls them gets an `Error`.

The value of a subscription is the canonical value of the capability, or, for a device that has none under that name, the
raw state value. A capability without a value is `undefined`. A device that is not bound, was removed or cannot be read
delivers nothing.

Every action key must be a real canonical controllable capability key. It becomes the property key on the write, and
the backend rejects anything else. `params` is either an object (the full property map, which is how composite writes
are expressed), a scalar (the value for `action`) or omitted (a bare actuation). A literal `action` property is never
sent on the wire.

### Reload and navigation

The host reloads a widget when its configuration or a binding changes. The widget starts again with the new values and
subscribes afresh. A widget page that reloads itself does the same. A frame that goes to another page loses its
subscriptions, and that page receives nothing unless it loads the SDK. A command that waits for confirmation when the
widget goes away stays in the dialog and is sent if confirmed; no widget receives the answer.

### Placeholder data

The preview in the gallery and the preview in the widget configuration dialog answer the widget from made-up data, so an
author can check the layout without hardware. Values and history are placeholders, `callAction` resolves with
`{ success: true }`, and nothing is read from or sent to a device. The gallery preview configures the widget with the
`default` values of `configSchema` and one placeholder device for each device binding. The dialog preview uses the
configuration being edited, so a device has to be bound there to answer. In version 2, `watch` delivers an online
placeholder device with every canonical capability, and `act` resolves without sending anything. The capability and
binding checks apply as on the dashboard.

## Distribution

A widget repository ships through exactly one of two channels.

| Provider | Layout | Integrity |
|---|---|---|
| `Oci` | Bundle files as a tar layer; the manifest lives in the registry config blob. Reference is `<registry>/<repo>:<tag>`. | The layer digest. No separate signature. |
| `Release` | A hosted-Git release whose assets include a tar bundle plus the manifest asset `reeve-widget.json` (the file name the sync requires). The newest release syncs. | The asset checksum. |

Widgets come only from repositories, so each one has a known source and version. A custom widget on a dashboard always
points at an installation, and a stored widget that names none renders as not set up.

A repository may reference a stored credential for a private source. The token is encrypted at rest, never returned by
any API, attachable only to a repository on the credential's own host and port (the GitHub hosts count as one), and sent only to requests that belong to that
repository; a redirect that leaves it drops the header.

On sync the bundle is pulled, extracted in memory with path-traversal and decompressed-size guards, and materialised
into object storage. On install the bundle files, the manifest and the bundle list are copied into the installation, and the installed
runtime and its configuration form are served from that copy, so a later sync of the repository never changes a widget
that is already installed. Install copies only the files the release's bundle list names. A source carries one widget, so
when a sync finds a different widget id there, the repository's cache drops the widget it served before: the gallery
stops offering it, and its installations keep running their own copy.

**Update** (`POST /api/widgets/installed/{installationId}/update`, the Update button on the Installed page once an
update check found one) rewrites the installation with the release the repository lists now, the same way install
copies it, and deletes the installation's files that release no longer lists. The installation keeps its id, so every
dashboard that uses the widget shows the new release with no change to the dashboard. It is refused with 409
`widget.update.not-listed` when the repository's last sync did not find the widget (the installed release stays), and with 409
`widget.update.up-to-date` when the installation already runs the listed release. An update that fails part way can
leave files of both releases; run it again.

An installation belongs to the household. Its manifest, runtime and bundle files are served to every signed-in user,
so a widget on a shared dashboard renders for each viewer. Browsing, previewing, installing, uninstalling, updating
and update checks need the `widgets.install` permission, and whoever holds it sees, update-checks, updates and
uninstalls every installation, not only the ones they made. A dashboard editor (`dashboards.edit`) reads the
installed widgets to place them without that permission. What a widget reaches is still decided per viewer: the host
acts with the viewer's own session, so a bound device that viewer may not see gives the widget nothing.

## Withdrawn versions

A `yanked` entry of the index that owns a widget repository withdraws the version it names, or every version when it
names none. An entry that names a source (an OCI `ref` or a release `repo`) applies to the repository at that address;
a tag inside the `ref` does not narrow it. An entry without one applies to the repository the index created under the
entry's id, not to a repository an administrator added before. A widget of the same id from another repository is not
affected.

- A withdrawn version is never offered as an update, neither in the gallery, the catalog and the installed page nor by
  the update endpoints.
- Installing it, or updating to it by hand, asks for confirmation in the browser. The server does not refuse it.
- An installation that runs it keeps working and is labelled Yanked.

Reeve keeps only the newest version of a widget and records no mark on a version: once the index entry names another
version, the earlier one is no longer labelled.

## Removing a repository

An installed widget is never removed with its repository.

- A repository with an installation cannot be deleted. `DELETE /api/widgets/repositories/{id}` answers 409 and names
  the installed widgets; uninstall them first.
- When a resource index stops listing a repository it created (the entry is removed, names another address, is invalid
  or names a host that is not allowed), or the index itself is removed, a repository with an installation stays as a
  repository of your own, and one without is removed.
  An installation keeps getting updates only from the old address; to follow the new one, install from the new
  repository, choose it on the dashboards and uninstall the old one.
- A `yanked` entry may omit its source. The repository the index created for that widget stays with the index.
- A repository an administrator added before an index listed it always stays. So does a kept repository the index
  lists again: from then on it counts as added by an administrator, and keeps its trust level.

## Gallery

The gallery reads the synced repository cache, not installations, so an operator sees every widget from every synced
repository including ones not yet installed. Install counts are computed at query time from the live installation
table. All gallery pages and endpoints require the `widgets.install` permission.

| Route | Purpose |
|---|---|
| `/app/widgets/gallery` | Paged card gallery with search, category, repository and compatibility filters |
| `/app/widgets/gallery/:repositoryId/:widgetId` | Screenshots, compatibility, manifest, preview, install |
| `/app/widgets/installed` | The household's installed widgets with per-row uninstall, update check and update |

| Method | Path |
|---|---|
| GET | `/api/widgets/gallery` and `/api/widgets/gallery/{repoId}/{widgetId}` |
| POST / DELETE | `/api/widgets/gallery/{repoId}/{widgetId}/preview` and `/api/widgets/gallery/preview/{sessionId}` |
| POST | `/api/widgets/gallery/{repoId}/{widgetId}/install` |
| GET | `/api/widgets/installed` |
| DELETE | `/api/widgets/installed/{installationId}` (permission `widgets.install`) |
| POST | `/api/widgets/installed/{installationId}/check-updates` and `/api/widgets/installed/{installationId}/update` |

Read by a dashboard editor (`dashboards.edit`) to place an installed widget: `GET /api/widgets/installed/choices`, each
installation's id, repository, widget id, display name (from the installation's own manifest copy) and installed version.

Served to every signed-in user, for rendering an installed widget:

| Method | Path |
|---|---|
| GET | `/api/widgets/installed/{installationId}/manifest` and `/api/widgets/installed/{installationId}/compatibility` |
| GET | `/api/widgets/installed/{installationId}/runtime.html` and `/api/widgets/installed/{installationId}/files/{fileName}` |

Preview sessions live encrypted in PostgreSQL (`auth.one_time_tokens`). No installation row is written, and the
iframe's file requests are served by whichever replica they reach, only to the user who started the preview. A session
ends when the preview is closed or its lifetime is over, and starting a later one removes expired rows.

Audit events are `widget.installed`, `widget.updated` (with the versions before and after) and `widget.uninstalled`. Browsing the gallery, previewing and checking for updates write no row.

```json
{ "Widgets": { "GalleryPageSize": 30, "PreviewSessionTtlMinutes": 15 } }
```

The values shown are the defaults. `GalleryPageSize` accepts 1 to 200 and `PreviewSessionTtlMinutes` 1 to 120.

## Troubleshooting

| Symptom | Cause and fix |
|---|---|
| A widget write is rejected by the backend | The action key is not a real canonical controllable capability key. |
| `window.reeve.connect()` rejects with `Declare "minSdkVersion" in the manifest` | The widget is a version 1 widget. Add `minSdkVersion`, or use `window.ReeveWidgetSDK`. |
| A call is refused with `Capability not declared` | Add the named capability to the manifest's `capabilities`. |
| A subscription never delivers, or a call is rejected with `Access denied` | The device is not among the widget's dashboard data bindings. The host checks every call. |
| Install or update answers `sdk_too_old` or `sdk_major_mismatch` | The widget needs an SDK version this Reeve does not provide. The message says whether to upgrade Reeve or to ask the publisher. |
| A widget cannot be installed and is marked tampered | The bundle bytes do not match the declared checksum, which covers all declared files in declaration order. |
| A screenshot never appears | It exceeded the per-file size limit at sync time, or the path is not relative to the bundle. |

The credential header of a repository is sent only to the repository's own host and, for a GitHub repository, the GitHub hosts. A repository on plain http never receives it, and a credential cannot be attached to one.
