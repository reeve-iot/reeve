# The web frontend

The frontend lives in `frontend/`. It is a React 19 and TypeScript (strict) single-page app built with Vite. It uses MUI for components, TanStack Query for the server cache, Zustand for local UI state, SignalR for realtime and Zod for response validation. Residents, operators and administrators all use it.

## Layout

| Path | Holds |
| --- | --- |
| `src/features/<slice>/` | Domain-sliced feature modules (`admin`, `auth`, `automations`, `blueprints`, `dashboard`, `devices`, `home`, `plugins`, `scenes`, `workloads` and others). A slice owns its pages, components, hooks and copy. |
| `src/lib/` | Cross-cutting code: the axios instance, the query client, the query-key factory, brand tokens and theme, shared formatters. |
| `src/contracts/` | TypeScript mirrors of the backend DTOs, mostly generated from the C# contract types, and Zod-validated. |
| `src/app/` | Providers, router, lazy route wrappers. |
| `src/test/` | Request-mock server, the shared render helper, fixtures. |
| `e2e/` | The browser suite. See [e2e-testing.md](e2e-testing.md). |

## Two view modes

One application serves two audiences through a `basic | advanced` mode. Basic is the default. It trims the sidebar to household destinations and replaces the technical device inventory with a room-grouped Start screen and a per-device drawer. Advanced is the full operator surface. The design is described in [clients](../architecture/clients.md#basic-and-advanced).

- The mode toggle renders only for a user whose permission-filtered navigation holds an Advanced-only item with a non-empty required-permission set the user holds, or who holds one of the few in-page Advanced capabilities that have no navigation item. Everyone else gets no control. Add an Advanced destination to the navigation config and the toggle follows.
- Mode is presentation only. No authorization decision keys off it.
- Read the clamped effective mode from the composition hook, never the raw store. The raw stored mode survives a sign-out on a shared tablet.
- `canUseAdvanced` is derived from the navigation config (items flagged `advancedOnly`, with permissions and the deployment-capability flag). Feed it the unfiltered navigation. A mode-filtered navigation hides the very items it looks for.
- `basicHidden` hides a navigation item in Basic and is the only flag the mode filter reads. `advancedOnly` only feeds the toggle gate.
- Hiding a navigation item never hides its route. A Basic-only route carries its own `ModeRoute` guard, consulted when the mode switches. Only a switch made while standing on a now-hidden destination redirects, with history replacement.
- Basic device detail is overlay state on Start, not a route. Opening it must not navigate. A dismissal other than Back pops the pushed history entry.
- The first paint reads a per-device localStorage cache, then reconciles with the server value once, unless the user already chose a mode. Drop the cached mode on session teardown.
- A surface that holds unsaved work registers a switch guard. The first refusal stops the chain. A guard that throws counts as consent.

### Navigation items

A navigation item is visible when the user holds at least one of its `requiredPermissions` and, if it has `requiredFeature`, the backend reports that feature enabled in `CurrentUser.features`.

- List both the view and the manage permission when either should reach the item.
- The Matter Bridge page and the workload-plane documentation page are not feature-gated. The Matter Bridge page is where the bridge is deployed, and `features.matterBridge` is true only once its application exists.
- Groups are keyed by label. Reuse the label to join an existing group. A group left with no items is dropped.
- Route-to-tab matching takes the longest matching prefix. Start matches by equality.

## Product rules for resident surfaces

These rules apply to every surface designed for Basic.

### What may not appear

- A Basic surface never renders a device id, source id, plugin or protocol name, freshness token, raw or unmapped properties, metadata editing or the device's room (the section heading names it).
- This includes attribute values: an id in an accessible name, a `title`, or an `id`/`htmlFor` pair.
- A surface may decide from a signal it keeps off screen. It must not print it.
- Every user-visible string is English. Resident-copy modules are checked by a test for non-English literals.

### History charts

This covers device pages, the Basic drawer and the dashboard chart widget.

- Never plot radio diagnostics (link quality, signal strength, noise ratio) on a resident chart. Never name a resident series after its raw identifier. Battery, energy, power, current and mains voltage stay.
- Basic also hides pan, tilt, the voltage of a device that reports a battery level, and any reading without a unit. Advanced keeps every series.
- Draw one small chart (about 100 px) per unit. Charts of a card share one time axis: the requested window, round local-time ticks, labels under the last chart only, hover linked across them.
- Fit the y axis to the data on round ticks (1, 2, 2.5 or 5 times a power of ten, at most four intervals). Do not force it to zero.
- Order charts as the tiles are (group, then reading rank) and name series as the tiles do (CO₂, PM2.5, VOC).
- A series joins the first chart of its unit in which every member keeps at least a fifth of the combined range. The dashboard widget never splits, because its series are grouped by its author.
- Draw a cumulative energy counter (any Wh or kWh series) as use between readings, in kWh once a step reaches 1000 Wh. A reset counts the new reading. No step is a gap: a long silence is drawn at the reading that ends it.
- Follow the chart response. A `step` series is drawn as steps, with the value carried in from before the window as the first point. A series with `heldUntilUtc` is drawn flat to that instant. One without is not extended.
- The carried-in value has no time of its own. No sentence, tooltip or last value states one.
- A step series ends in a dot, as does a held tail that stops well short of the window end.
- Basic opens on the first chart and puts the rest behind "More readings". It never states a count of withheld readings. A chart of unheld single readings is stated as a sentence. Advanced shows every chart and its ten-series caption.

### Availability and staleness

- Unavailability has one representation: the label "Unavailable" on a dimmed tile with the quick action disabled. Never use a freshness token.
- The verdict is "unavailable" for any of: no canonical state, no declared capability, Offline or Orphaned availability, or the server's `silent` flag. Online and Unknown availability are reachable.
- `silent` is true only for a sensor or presence reporter, or a smoke, carbon monoxide or gas detector with its own window, whose last state report is older than 24 h by default. A device that reports on change is healthy however quiet.
- The client ages nothing and Basic never reads the freshness label. The server pushes a change of `silent`, and a push can set it to true or false; the list takes it also from a message older than what it holds.
- A Basic surface that shows availability re-reads the device list every five minutes while mounted, as a safety net for a push that did not arrive. It uses `basicDeviceListQueryOptions`. Pushes do not write the list query, so its plain `refetchInterval` runs in a busy home too. The list stays fresh for the same five minutes; a command marks it stale.
- The room widget uses the same verdict for Climate, Presence, Safety and Health, and re-reads the list in the same rhythm.
- A safety verdict (the room widget's Safety tile, the smoke and gas controls) has three states. A detected hazard wins, also from a sensor that has stopped answering. It is clear only when every safety sensor is available and has a value for each hazard it declares. Anything else is never green. The smoke and gas controls give no verdict for an available detector that declares no detection.
- A sensor card applies the same three states to each security reading (leak, gas, freeze, tamper, contact, motion, occupancy, presence, vibration). A detected one stays, a clear one of a sensor that does not answer reads "Unknown" in a neutral colour, and so does one without a value. Measurements and the battery flag keep their last value. The server sends the descriptor but no state of a device whose every source is offline, and after the next read such a device is shown with no readings, a detected hazard included. The card never repeats the "Unavailable" label, which the drawer prints above it.
- The device list, the device detail and the state messages carry `silent`, and the entry keeps it. Physical source responses carry no such flag, so the source page and the list of sources judge by availability and state only. The page adds its freshness warning, the list its "Not reporting" status.
- A descriptor says what a device can do, not whether it can be done now. Pickers, editors and tile settings offer an offline device by its descriptor. A sensor that never declared one counts as unavailable in a room that has a Safety or Presence tile, and so does an unreachable smoke, CO or gas detector whatever it declares.
- The room widget's quick actions leave unreachable devices out, and offer nothing when none is left.
- The control panel of a logical device disables every control of an unreachable device and keeps its last values. With no values either, as after a reload, it draws no device control at all, so that nothing shows a guessed "Off", number or position. It says "Unavailable" instead, unless the surface around it already says so: the drawer, the room card, the device list card. A camera keeps its picture, a scene controller its last presses, a presence reporter its map. The Home tile ignores the descriptor of such a device.
- The drawer's unavailability copy names no cause.
- The Start heading greets by the household time zone, or the browser's while it is unread: morning from 05:00, afternoon from 12:00, evening from 18:00, night from 22:00. It re-reads the clock every minute.

### The Basic drawer

- It is 480 px wide (full width on a phone) and sits above the phone app bar.
- The header names the device once, with its room read-only beneath.
- Configuration (power-on behaviour, child lock, indicator, backlight, calibration) collapses into one "Settings" disclosure after the cards. It is dimmed with the controls when the device is unavailable.
- A sensor shows up to three readings, then battery and voltage as one meta line, never link quality. An outlet shows power, energy and voltage in one row.

### Phone navigation and list filters

- Below 600 px, Basic navigates from a bottom bar: Start, Scenes, Automations and Energy where the user may see them, and "More", which opens the sidebar. Advanced and wider windows keep the sidebar.
- The bar sits below the sidebar, the Basic drawer and every dialog in the stacking order.
- A page reserves the bar's height plus the device's bottom inset through the `--reeve-bottom-nav-height` CSS variable (0 without the bar). A page sized to the viewport subtracts it.
- Page-level toasts sit beneath drawers, dialogs and menus. A toast that belongs to a dialog stays above it.
- A page-level toast that must be seen before it hides itself passes `autoHideDuration={null}` while `useCoveredByOverlay` says an overlay covers it, so its time starts again when the overlay closes. Never ignore the `timeout` close instead: MUI does not report it again by itself, so the toast can stay indefinitely.
- On a phone, list filters show one search field and a Filters button (badged with the filter count) that opens a bottom sheet. From 600 px the search and filters share one card.

### When a control may be offered

- A tile's inline quick action is an unambiguous power toggle or a ranged number. Never "the first controllable toggle": descriptors declare test mode, mute, away mode, child lock and strobe as controllable.
- A controllable number with no declared min and max gets no inline control. Only the step may be absent.
- A device with several controllable power gangs and an automatic quick action gets one switch that drives them together. It is on while any gang is on, and a tap sets every gang to the opposite. A household `none`, or a chosen gang the device lost, draws no switch. The drawer holds the per-gang control. Never split a device into several tiles.
- A non-favourite's star shows on hover and keyboard focus only, and not where nothing hovers. A favourite's star always shows. The drawer's star is the touch path.
- A control whose own reading is null is disabled and named by its capability, not by an action that asserts the current position. Null is unknown, never off. A level control is exempt.
- A control's accessible name states its action and the device name.

### One formatter, one verdict

Human state, units, rounding, locale grouping, capability ordering, cover wording, the unavailability verdict and the on/off words live in shared modules that both modes import. Never restate a value domain, unit spelling, on/off word, failure message or availability verdict in a second module.

#### Numbers

Send every displayed number through the shared number formatter (`lib/formatNumber.ts`).

- The unit sets the digits: degrees, percent, hPa and ppm are whole. °C and mains V take one decimal. kWh and A take two. Trailing zeros are trimmed.
- Some units keep more digits below a threshold: V under 10 shows two decimals, W and lx under 10 one decimal, A under 1 three.
- Halves round away from zero for both signs. Wh switches to kWh after rounding.
- A non-breaking space precedes a symbol ("53 %", "22,6 °C"). A bare degree sign takes none. Separators follow the browser locale and symbols stay English.
- Tiles, controls, slider labels and chart axes and tooltips use it. Raw JSON diagnostics show values verbatim. Costs, coordinates, byte sizes and the weather widget format their own.
- Utility-widget shares, changes and coverage are ratios with one decimal. A change that rounds to 0 is unsigned and neutral. A first period with no previous cost shows no change.

#### Typed decimals

Send a decimal typed by a user through the shared decimal field (`components/DecimalField.tsx`).

- The field shows a number with the browser locale's decimal mark and no grouping. It reads an optional sign, digits and at most one "." or ",", so "1.1" and "1,1" are both 1.1.
- Exponents and grouping show an error. So does text the locale would read as a thousands group ("1,500" in English, "1.500" in German).
- The host holds `number | null`. An empty field gives `null`, unreadable text gives `NaN`. A host whose setting travels as text converts a finite number at its edge.
- `min`, `max` and `step` are checked as typed. A whole-number step refuses fractions.
- A decimal field must sit inside the decimal guard. Its host disables save, Next or commit while the guard reports a blocked field.
- Do not use `type="number"` for decimals. Whole-number fields (counts, seconds, priorities) keep it.
- The geofence form keeps plain text fields with its own schema.

#### Enum labels

Send a closed enum token shown to a user through `lib/enumLabel.ts`. It has a table of known values and otherwise splits snake, camel or SCREAMING case into a sentence-cased phrase. A name that a device or driver supplies (a light effect, a media source) stays as supplied.

#### Command log rows

A row says what happened ("Channel 1 turned on", "Brightness set to 30 %"), using the device descriptor for channel names and units. It prints no JSON. When `requestedBy` is set, the time line says who sent the command ("by Alice"). A caller with `devices.manage` can open the payload ("Show payload").

#### Timestamps

Send a displayed instant through `lib/formatDate.ts`, or the `Timestamp` component where the text must stay current.

- The text is English in the viewer's time zone. Under 24 hours it is relative ("just now", "2 min ago", "3 hr ago"). Otherwise it reads "Oct 26, 18:02", with the year when it is not the current one.
- Variants: `absolute` (never relative: a future instant such as an expiry, a tooltip), `precise` (year and seconds: audit log, state timeline, logs), and the compact `time`, `timeSeconds`, `day`, `date` and `trace` for chart axes, log lines and calendar days.
- The `Timestamp` component renders a `<time>` element with the precise form as its title.
- Use `absolute` for text built into a string or embedded in a sentence ("since …") and for a value that lies ahead. A future stamp reads "just now" in `auto`.

#### Fallback names and renaming

Where a device gives no name, the screen says so in English from `lib/fallbackNames.ts`.

- A channel that is blank or the bare "State" reads "Channel N" by position. A vacuum area known only by its numeric id reads "Unnamed area" (numbered when several). A name the device supplies is never replaced.
- A caller with `devices.manage` sees a pencil beside the device name and each channel name of a full control. The pencil is the page's only rename control.
- The pencil renames the layer the page shows. On a logical page it renames the device's own name and per-channel label. On the physical page it renames the source's name and channel names (`PUT /api/devices/sources/{id}/channel-names`). The physical page says so beside the pencil and links to the logical device.
- A vacuum's areas get the same pencil on Advanced pages. The Basic drawer has one "Edit names" action instead.
- Area names are stored per logical device (`GET`/`PUT /api/devices/{id}/area-labels`). Every surface that turns an area token into text uses those labels.

#### Other shared rules

- Energy readings convert by the unit each row declares. Skip a row whose unit is absent or unrecognised.
- The capability that leads a state line comes from the shared treatment registry's group order (environment, air quality, power, security, device), never from descriptor order.

### The home screen

- Coordinators and presence devices are hidden. An unrecognised device type is shown.
- Non-actionable devices (thermometers, contact sensors, buttons) and unavailable devices stay visible.
- A favourite is a pin, not a move. A favourited in-room device appears in Favourites and in its room, rendered from the same summary object.
- At most 60 tiles mount. A section past the budget shows its heading and a one-tap reveal with the section's full device count.
- Room order comes from the household's room list. If that read fails (it needs a permission a resident may not hold), fall back to the device list's order.
- Devices with no room, or a room with no readable name, go to a trailing "Other" section.
- A failed favourites read renders an alert with in-place retry.
- A favourite star is disabled until the preferences have loaded, because without them it cannot tell whether a click adds or removes.
- While any favourites write is in flight, every star disables. Its accessible name does not change, and there is no spinner or optimistic label.
- Scope an empty-state message to the window the data covers. A 24-hour query cannot say "Nothing has changed yet".

### Dialogs, failures and media

- Resident failure copy is data on the mutation (`meta.residentFacingError`), not an error handler. A failed command reports through the app-wide snackbar.
- Never add `onError` only to roll back an optimistic write, because it opts the mutation out of the net. Roll back in `onSettled`.
- A surface holding unsaved work registers a mode-switch guard.
- The onboarding wizard is not closed by Escape or backdrop click. Only its step actions close it. Skip is offered from the second step on.
- Destructive actions use the shared confirmation dialog, not a native browser confirm.
- A command that writes a critical capability goes through `features/devices/critical`. See [critical commands](#critical-commands-need-confirmation).
- Show an error inside the dialog that produced it.
- A camera stream of any type (snapshot, motion JPEG, adaptive) falls back to an icon on load failure or a missing URL.

## Page header

`components/PageHeader` is the h1 of the screens that use it: a title equal to the page's navigation label, a one-line subtitle and the primary action on the right (below the title on a phone). While one is mounted the shell's visually hidden h1 steps aside. A back link sits above the title on the left and is never the primary action.

The device detail pages, the login and privacy-policy pages, the home view, trusted keys and OIDC keep their own header.

## Data layer

- Send all API traffic through the shared axios instance. Importing axios directly bypasses the credential and 401 interceptors. External hosts use the external-fetch helper, which carries no credentials.
- Parse responses through Zod schemas. Do not use `any` or an untyped cast.
- Take query keys from the shared factory. A key whose data somebody else can change says so where it is built: `changedBy(key, ...marks)` (`lib/changedBy.ts`). A mark is a `ChangeKind`, or `{ kind, id }` for a key that shows one object. See [Real-time updates](#real-time-updates).
- Read one device through `deviceQueryOptions` (`features/devices/joinedDeviceRead.ts`). Reads asked for in the same tick go out as one `GET /api/devices/bulk`. A device the answer leaves out counts as removed.

### One entry per device

- The cache holds one entry per device, `['typed-devices', id]` (`features/devices/deviceStore.ts`). The list query `['typed-devices']` holds only ids, and its read fills the entries. Entries live until the session ends; a list read drops those it no longer names unless a screen watches them.
- What only the single read knows is the entry's `details` (raw state, capability rows, unmapped properties, recent commands, freshness windows). An entry filled by the list has none, and `deviceQueryOptions` counts it as stale, so a screen shows the list's data at once and reads the rest. A reader that needs only the core uses `deviceCoreQueryOptions`, which causes no read while an entry exists. A version 1 custom widget waits for `details`.
- The list can be a moment behind the single read and the pushes. When an entry of the same `sourceId` has a later `capturedAtUtc` than the list item, the fill keeps the entry's reading (values, times, freshness, `silent`) and takes the rest from the list.
- `lastEvent` and `lastRotation` come only from the list and from events; a single read keeps them.
- Every write goes through `patchDevice(client, id, update)`. It applies the update now and once more after each read of that device under way, so no read is cancelled. An update has to give the same result when applied twice.
- A screen reads the list through `useDevices()` (`features/devices/deviceTable.ts`), which rebuilds its array only when a listed entry or the list changed. The widget host reads the same table.

### The device list

- After a command or scene, mark the list stale without refetching. A change of membership (an access edit, new devices) is read when `changed` announces it.
- A push that arrives while the device or the list is being read survives that read.
- The list is read in its lean view (`view=lean`): no `capabilities` rows, an empty `unmappedProperties`, no null members. A mirrored member the list can omit is `.nullish()` or `.nullable().default(null)`.
- A reader that needs capability rows or raw properties queries that device's detail and shows a disabled control that keeps the saved value while it loads ([devices](../reference/devices.md#the-list-and-the-detail)).
- A capability-filtered picker matches on the descriptor only.

### The widget host

`features/widget-sdk` is the seam between a dashboard widget and the server: `host/` holds one watcher per reference, answers questions and performs actions, `react/` gives widgets `useWatch`, `useQuestion`, `useAct` and `DevicePanel`, `frame/` serves a sandboxed widget over a message port, `runtime/` is the script inside that frame, and `contract/` holds the types; `contract/frame.ts` holds the ones a widget author sees. The device, helper, scene, room, chart, statistics, utility, map, clock and camera widgets read and act only through it; the host, not the widget, decides who may change a helper and writes a helper value optimistically.

- Lint keeps `features/dashboard/widgets` off TanStack Query, `lib/api`, `lib/queryKeys`, `lib/fetchExternal`, the shared device readers and command modules, and the SignalR modules (a type may still be imported from a `use*RealtimeSync` module). A reader the host does not serve is a hook of its own feature: `features/weather/useWeather.ts` for the forecast, `features/widgets/useCustomWidgetManifest.ts` for an installed widget's manifest. Settings forms in `features/dashboard/configuration` read as pages do.
- Lint also fixes the import direction: `contract` ← `host` ← `react` ← dashboard widgets, and `contract` ← `frame`. No layer imports from `features/dashboard`. `runtime` imports its own files and only types from `contract` and `frame/messages`.
- A watched reference is live state; a question is a read of what is asked, such as a history chart or usage figures. `useQuestion(null)` asks nothing. The cache key is the content of the question, so widgets that ask the same share the answer and the refresh. The host decides when an answer has to be read again: a `usage` answer with `historyPending` is repeated every 5 s, after 24 answers every 60 s, and no more once the history is ready or no widget asks. A `refreshMs` given to `useQuestion` replaces that interval. A time window is given as a number of hours and the host takes the instants when it reads. Where another page reads the same thing (home, tariffs, geofences, latest positions, users), the question uses that page's key.
- `useWatch(null)` stays `loading` and asks for nothing. A device or helper that turns `missing` is reported to the widget's slot, which shows the removed notice; a caller that only adds detail to a device it did not name, such as the expanded card of a room, passes `reportRemoved: false`. A helper is `missing` when the helper list does not have it.
- A `deviceCommands` action asks one confirmation for all its critical devices and then sends every command. The `onSuccess` given to `act` also runs when the widget is gone by the time the answer arrives.
- A watcher of an ended session gets no more updates, so `useWatch` subscribes again when the signed-in user changes.

### Widget definitions

Each widget type has one record in `features/dashboard/definitions/widgetDefinitions.ts`: the component that draws it, its settings form, its picker tile with the widget a pick creates (`picker: null` for the device widget, which is added from the device list), whether its saved settings still name a removed target, the sentence of the removed notice and, optionally, who sees it outside edit mode. The slot, the picker and the configuration dialog read the record, and they hold no list of types. The order of the record is the order of the tiles.

To add a widget type:

1. Add it to `WidgetType`, its interface to the `Widget` union in `features/dashboard/types.ts`, and its schema to `contracts/dashboardApi.ts`.
2. Write the component under `features/dashboard/widgets/` and the settings form under `features/dashboard/configuration/`. A form takes `draft`, `onChange` and `removedDeviceIds`, and reads what it offers itself.
3. Add the record. The type check fails until every type has one.
4. A type that names devices also has to be read by the backend's `DashboardDefinitionDeviceReferenceReader`, which is where the removed targets come from.

### Cache timings

The query client uses a 30 s stale time and a 60 s collection time.

### Forms that start from a query

A form or dialog that copies an answer into its own state reads it with `useSeedQuery` (`lib/useSeedQuery.ts`). An entry that nothing marked as changed seeds the form at once; a marked one is read again first, and a failed read shows the error with "Try again". After that, later reads neither replace what is typed nor close the form.

A save closes the gap until `changed` arrives: where the response has the shape of the read, write it into the cache; otherwise mark that one entry with `markForSeeding`.

A page that already shows an answer keeps it when a later read fails, and shows the error beside it with "Try again" (`components/ReadAgainError.tsx`).

Dashboards carry no version, so the last save wins. "Edit dashboard" is off while the layout is being read again, and a rename sends the layout as read after the last change.

A write whose only effect is announced by nobody reads its own list again.

### Preferences and favourites

- The preferences `PUT` merges custom properties by top-level key. A writer sends only its own key and no favourites. A failed view-mode write keeps the change optimistic and is sent again when the preferences load.
- A star adds or removes its own device and never sends the list. Every preferences writer, view-mode persistence and onboarding dismissal included, takes the shared mutation key and serialisation scope.
- A writer puts only the part it changed from the answer into the cache, so an answer does not undo a later optimistic change of another writer.
- A favourite control blocks (guard plus scope). A preference writer serialises only.
- Do not narrow the server-side favourites read. It must mirror what is stored.

### The workflow editor

`@reeve-iot/workflow-*` carries no network code. Anything the editor needs from the API arrives through a seam implemented over the shared axios instance. See [automation and workflows](../reference/automation-and-workflows.md#the-editor-is-a-library).

### Capabilities and channels

- Capability presence comes from the descriptor, not from a non-null value. A null model means the device has no canonical surface.
- Channel membership for pickers and controls comes from the descriptor's `channels`. Canonical state supplies current values only.
- A picker scoped to one device shows the resolved channel label. A cross-device picker may add the device name.

## Session and teardown

Auth state is in memory only, with no token in local or session storage. The session is a server-side HttpOnly, SameSite cookie.

One teardown function declines every waiting critical confirmation and clears the query cache, the view-mode cache and store, the dashboard draft, the workflow-editor canvas and the hidden presence-device set. It runs on sign-out, on any 401, when the user leaves the waiting page for the sign-in, and on an identity swap through the identity-provider callback.

- Any new session-scoped singleton joins that function. Drop the storage cache before re-seeding a store from it.
- Optimistic writers snapshot the session generation when they start and do not touch the cache once it has moved on. Ending the session moves it.
- Mark a request that re-verifies a credential inside an authenticated session (password, step-up code, passkey) as a credential recheck. Its 401 is then a verdict on the credential, not on the session.
- Only a 401 ends a session. On any other failure the bootstrap keeps asking through `createRestartLoop`, and the route guards show the waiting page (`SessionPending`) at the address that was asked for.

## Real-time updates

The application has one connection for data, to the device hub, built by `features/realtime/useDataHub.ts`. Device values, helper values, notifications and [what changed](../reference/signalr.md#what-changed) are handlers on it. See [signalr.md](../reference/signalr.md).

- Every hub that has to stay up reconnects with `IMMEDIATE_RECONNECT` and, when that attempt fails, through `createRestartLoop` (every 5 to 6 s, at once on `online`, without end). Do not write a second loop.
- Every query of helpers spreads `helperQueryOptions`. Without it an older read can bring an old value back over a pushed one.
- `realtimeConnectionStore` holds whether the device hub is connected and until when the screen was up to date. `ConnectionLine` in the shell reads it.
- The client probes the session endpoint before every restart and when a reconnect begins, so an expired session is torn down. It skips the probe before the first connection.
- It invokes no hub method. The connection receives every device its user may see, and a push is applied only to what the cache holds.

### What changed

- `features/realtime/followChanges.ts` collects `changed` messages for 100 ms and invalidates the queries whose marks match: those on screen are read, the others become stale. A mark with an id matches its own id, or a message without ids. A query that is being read is not cancelled: the read ends, and the query is read once more.
- The declaration is optional. A key without one is not refreshed by changes, only by the rule below. Declare from what the endpoint reads, including the names and counts of other objects in the answer.
- A key extended by spreading loses its declaration, so the builder in `queryKeys.ts` takes every part of the key.
- A change of `Access` that concerns the signed-in user (their id, or no ids) reads `me` again and invalidates everything. A change of `User` with their id reads `me` again.
- After a reconnect, a restart following a drop, and `changesMissed`, one rule covers all data: at a random moment within five seconds `me` is read again, everything becomes stale and what is on screen is read once.
- A detail page shows the error of a failed re-read instead of the data it holds, so a deleted object reads as not found.
- No page reads our own data at intervals, and no write lists the queries it affects. An interval is for what changes by itself and is announced by nobody: containers, positions, running work, a clock, live counts, something outside Reeve.
- While the connection is down nothing is announced, so one rule in `lib/queryClient.ts` invalidates every query after each successful mutation.

### Device values

- `deviceStateChanged` patches the typed caches and the physical caches of the active source. `deviceSourceStateChanged`, sent for any other source, patches only that source's physical caches, ordered by the source's own capture time. Both patch, per source, the Last seen of the logical device detail (a source that is not Online refetches it). Paged logical lists show no timestamp and are not patched.
- Definitions (type, descriptor, names, sources, room) are not pushed as data. They are read again after a change of `Device` or `DeviceSource`.
- The first connection reads the cached device details and the helpers read before it again.
- After a reconnect or a restart the hub raises the window event `reeve:realtime-reconnected`.
- Notifications are the exception. `features/notifications` asks `GET /api/notifications` for the newest 50 after the last one it knows, on load and after each reconnect or restart (`reeve:realtime-reconnected`). The first visit only stores the starting point. That point moves only with a successful answer, is kept per user in localStorage and is cleared by Sign out. A frame with an id counts as seen. A failed request, or a 404 from an older server, waits for the next reconnect.

## Theming

Both palettes live in one brand-token module. The theme is built with CSS variables and a `data-theme` selector and defaults to light. A shell toggle flips the scheme. Pass an explicit default mode, because the component library's own default follows the OS.

- With CSS variables on, `theme.palette.*` is frozen to the light values. Read `theme.vars.palette.*` or `sx` tokens for anything that must switch scheme.
- Status values go through the shared status pill or tone helper, never a raw colour string.
- Radii, spacing, elevation, widths and colour roles beyond the palette are named in [design-tokens.md](design-tokens.md) and exposed as `theme.reeve`. Use those names.
- Breakpoints: single column below 600 px, two-column forms from 600 px, the login side panel from 900 px, the permanent drawer from 1280 px.

## Build and code rules

- A `.tsx` file under `src` exports only components (the fast-refresh lint rule is an error, and lint allows no warnings). Constants, pure helpers and shared copy live in sibling `.ts` modules.
- Lint is type-aware under `src` (not in tests): `@typescript-eslint/no-floating-promises` is an error. Await the promise, end it with a `.catch` that handles the failure, or mark a deliberate fire-and-forget with `void` where the caller handles errors elsewhere. Calls to `invalidateQueries` and to react-router's `navigate` may float; nothing else is allow-listed.
- Build and typecheck run a project-references build. A bare no-emit typecheck skips project references.
- Routes are code-split. Heavy pages are lazy wrappers that also export only components. The build puts the component library, SignalR, charts, maps, video and the code editor into named vendor chunks under a 500 kB warning limit. A new heavy dependency needs a chunk entry.
- A store selector returns a value that is stable between renders. Do not build a fresh array or object inside it (`state.user?.permissions ?? []`). Read permissions through the permission hooks.
- Use the `sx` prop or component props. Do not write custom CSS classes. Import components individually, not from the barrel.
- Render user-authored markdown through the allowlist sanitizer. Raw-HTML injection is only for hard-coded application CSS and never receives user content.
- The content security policy forbids inline scripts. Inline styles stay allowed for the CSS-in-JS runtime.
- nginx drops every inherited `add_header` in a location that declares one of its own. Repeat each security header in such a location.
- Each security header is a server-level `add_header` over a `map $uri` that is empty for `/api/`, `/hubs/` and `/ws/`, so proxied responses keep the backend's headers. Keep both halves when you edit the nginx configuration.

## Maps

Maps use Leaflet through `src/lib/map`, a small binding. Do not use react-leaflet. Each component owns one Leaflet object: it creates it on first render, adds it on mount, keeps it in step with the props below and removes it on unmount.

- `MapContainer` reads `center`, `zoom`, `bounds`, `boundsOptions`, `className` and the Leaflet map options once, at creation. Move the view afterwards through `useMap()`.
- A child's effect cleanup must not call into the map, which is removed first. Leaflet's `removeLayer` and `off` are safe.
- A Suspense boundary that hides the map keeps it. An `<Activity>` that hides it removes it, and showing it again builds a new map from the initial props.
- An `icon`, `opacity` or `zIndex` that goes back to undefined keeps its last value, and a key left out of a later `pathOptions` keeps its last style.

| Component | Behaviour |
|---|---|
| `Marker` | Follows `position`, `icon` and `draggable`. A new `icon` object resets dragging and ends a drag in progress, so keep icons stable across renders. |
| `Circle`, `CircleMarker` | Follow `center`, `radius` (metres for a circle, pixels for a circle marker) and `pathOptions`. |
| `Polyline` | Follows `positions` and `pathOptions`. `className` applies only at creation. |
| `TileLayer` | Switches `url`, `opacity` and `zIndex` in place. A new `attribution` replaces the layer. |
| `Popup`, `Tooltip` | Bind to the enclosing layer and render children into the overlay through a portal. Options are read once, `content` is not accepted, and outside a layer they throw. |
| Layer `eventHandlers` | Bound before the layer joins the map and unbound before it leaves. `add` fires for the first mount. `remove` does not fire when the layer unmounts alone, but does when the whole map unmounts. |
| `useMapEvents` | Binds while mounted and rebinds when the handler object changes. |

### Sizing and assets

Leaflet measures its container once. A map mounted in a zero-sized container, or one whose container changes size (drawer animation, hidden tab, accordion, window resize, orientation change), stays grey or keeps its first size until `invalidateSize()` is called.

- Use `MapAutoSizer` for any map that can mount inside a Drawer, Dialog, Collapse, Accordion or tab panel, or with a fluid height. The geofence editor map has one fixed grid mount site and does not need it.
- Vite hashes the marker image filenames. Pass an explicit marker icon to every `<Marker>`.
- A map with no point to centre on shows a world view, not (0,0).
- The map re-frames when the set of points changes, not on each coordinate or radius tweak. It pans to a draft centre only when that moves off-screen.

### Presence and geofence maps

- Location fixes arrive every 60 seconds, so the map polls no faster. The all-devices fixes route returns an array and the single `me` fix does not, so they never share a query key.
- Key markers and visibility by presence device, not by user id. A location route can be scoped to one reporter (the unlabelled reporter travels as a fixed sentinel, never an empty string).
- Per-device visibility is a local browser or handset choice and is never synced. An unknown device is visible. The set is dropped on principal change. With one reporter the filter is hidden unless that device is already hidden.
- Reading needs `geofences.view` (or `locations.view` or `home.manage` for the route). Changing needs `geofences.manage`. A read-only mount omits every affordance that would answer 403.

## Custom widgets

Third-party widgets run as sandboxed iframes without same-origin. They use message passing only, never receive a token, and touch only devices named in their dashboard data bindings. Do not widen the sandbox or pass credentials to a frame. See [custom-widgets.md](../reference/custom-widgets.md).

### The frame

`WidgetFrame` (`features/widget-sdk/frame`) draws the iframe for the dashboard, the dialog preview and the gallery preview. Its `sandbox` is exactly `allow-scripts`; never add `allow-same-origin` or another token. It takes a `FrameHost`: `frameHostOf` over the widget host for a dashboard, the mock host of `mockHost.ts` for a preview, whose placeholder device has every capability of the canonical catalogue with a made-up value (`placeholder.ts`). The host object keeps its identity while the frame lives, because a new one remounts the frame, and so does a change of the signed-in user, the source, the manifest's capabilities, the bound devices or the configuration. A change of Reeve's theme does not.

`/widget-sdk.js` is `features/widget-sdk/runtime` bundled alone into one classic script by `frontend/widget-runtime.ts`, both in a build and by the dev server. It ships neither React nor Zod.

1. The script creates a `MessageChannel`, keeps one end and posts `reeve:hello` with the other to its parent. The target origin is `location.origin`, the origin of the runtime page's address, which is the application's: the runtime page is served from the same origin as the application, although the sandboxed document's own origin is opaque.
2. One listener for the page finds the session by `event.source`. It takes a hello only when `event.origin` is `"null"`, so the sender is still sandboxed without `allow-same-origin`, and exactly one port came with it. Anything else is ignored.
3. The first message the session posts on that port is `reeve:welcome` with the API version the manifest asks for and the configuration, and for version 2 the theme. The runtime is connected once it has it.
4. Everything else goes through the port: `watch`, `stop`, `act`, `query`, `log` and `height`, and from the host the answers and, for version 2, `theme`.

Nothing is posted to `*`, and the configuration never goes through `window.postMessage`. The runtime has no window message listener.

### Theme

In a sandboxed frame `prefers-color-scheme` follows the operating system, not the theme chosen in Reeve. A version 2 frame is therefore told the theme, always as `light` or `dark`; where Reeve follows the system, the resolved one is sent.

- The welcome carries `theme`, and each later change is one `theme` message on the same port. The runtime sets `color-scheme` on the `<html>` of the widget, before `connect()` resolves and at each change. The widget API has no member for it.
- The session gives the iframe element the same `color-scheme`, because a browser paints an opaque canvas behind a frame whose scheme differs from that of its element. A widget without a background of its own so shows the card behind it. Until the welcome, and after the frame went to another page, the element is `light`, as a page that sets no scheme is.
- A version 1 frame gets none of this.

### Session states

| State | Hello from its window | Iframe `load` | Message on the port | Unmount, new configuration or ended login |
|---|---|---|---|---|
| waiting | open | waiting | none exists | closed |
| open, not loaded | end the old port and its watches, open again | open, loaded | served | closed |
| open, loaded | the same | the frame went to another page: end port and watches, waiting | served | closed |
| closed | ignored | ignored | ignored, a late answer is dropped | closed |

Ending the login declines every waiting confirmation, so such a command is not sent. A command that waits when the widget is unmounted or its configuration changes stays in the dialog and is still sent after "Send"; only its reply is dropped.

### Security rules

- The API version is read from the manifest only, never from the frame: a manifest with `minSdkVersion` gets version 2 (`window.reeve`), one without it version 1 (`ReeveWidgetSDK`). The browser does not compare the version it names.
- Whether a widget runs on this Reeve is the server's verdict (`sdkCompatibility`); `widgetSdkRefusal` (`features/widgets/widgetSdk.ts`) turns it into the words every surface shows. `CustomWidgetRunner` asks `GET .../compatibility` only for a manifest with `minSdkVersion`, and creates no frame until the answer is in. A verdict that cannot be read is treated like a manifest that cannot be read.
- Messages are parsed with strict Zod schemas. Only a device watch, a history query, a command by value, a log line and a height can be expressed.
- Each message is checked in this order: schema, capability (version 2: `realtime`, `action-execute`, `history-query`), bound device, then the widget host with the viewer's own rights and the confirmation of critical commands. Version 1 watches a key and version 2 a device; the other form is refused as malformed.
- The bound devices are the GUID values of the manifest's `Device` and `DeviceList` bindings, compared exactly.
- A view sent to a version 2 frame is `DeviceView` of `contract/frame.ts` and nothing more: no device model, descriptor or source. A version 2 history answer is cut to `HistoryAnswer` and a version 2 command answers nothing; version 1 receives the REST bodies. A log line's text is an argument, never the format.
- A frame watches only what the widget asks for; nothing is read ahead for a bound device.

### Bindings and catalogue

- Bindings live in `widget.dataBindings`, separate from `widget.config`, and are merged with bindings winning.
- Widget binding matching widens by unit only, from the canonical catalogue, because an outlet publishes power under a different key than a standalone meter. A key the catalogue does not declare, or declares without a unit, matches exactly.
- Widgets use the canonical command path only. A non-canonical key answers 400 and is rejected before dispatch.
- For version 1 the runtime reduces a history `range` to valid window fields and a positive whole limit; a malformed one falls back to the default window. A version 2 question with a malformed `range` is refused.
- A device whose critical flags cannot be read is treated as all-critical.
- The backend proxies a device camera tile and does not expose its workload.
- The gallery preview mounts the production runtime page with the same sandbox. The "preview" badge is a CSS overlay.
- Join an installed widget to its catalogue entry on (`repositoryId`, `widgetId`).

## Wire contracts and the API client

### Backend version skew

The Zod mirrors of backend contracts parse when the frontend is deployed ahead of its backend.

- Fields the backend may lack are optional or defaulted.
- An unrecognised enum string degrades to a neutral rendering. Health, freshness and availability stay plain strings.
- Do not use a default that invents a fact. A "why is the list empty" reason has no default.
- Some mirrored enums must list every backend member, because one unknown value rejects a whole list page.
- Objects that cross into plain typed code are not `.passthrough()`.
- Where the server always writes nulls, a missing key is drift and fails closed.

### Generated mirrors

`backend/contracts-codegen` generates the mirrors from the C# contract types. Each area registers its root types in `backend/contracts-codegen/Areas/`.
It also writes `alertRoutes.ts`, the fix route of every alert kind, which a test matches against the router.

```bash
dotnet run --project backend/contracts-codegen -- generate   # writes <area>.ts, primitives.ts and alertRoutes.ts in frontend/src/contracts/generated/
dotnet run --project backend/contracts-codegen -- check      # CI: fails when a committed file differs
```

- Never edit a generated file.
- Member names, nullability and conditional omission follow the types as the host serialises them. A response object is a plain `z.object`, so an unknown key is stripped.
- A request schema carries the DataAnnotations bounds of its C# type.
- A type belongs to the area that registers it as a root, and so does every type reached only through it. A type
  reached from the roots of two areas belongs to the first of them by name, and the other imports it. Areas that would
  import each other fail the generator.
- Tolerances are per-member overrides in the area file, each with its reason: `Optional`, `LooseEnum`, `Default` and `DefaultEmpty`.
- A schema the frontend narrows (a C# string the UI keys on as an enum, a check across members) lives in the area's hand-written module, which extends the generated schema and says why.

### Whole-body PUTs

Several settings endpoints replace the whole document: workload provider entries and selection, parameter sets, preference lists. Mirror every field of the stored document and send a closed literal with all of them, or a save erases the rest.

- A parameter posted as the `***` mask keeps the stored secret.
- The automation trigger list follows the same shape. Omitting it leaves triggers alone. Sending it replaces the set (matched by id, omitted ones deleted). The edit form always sends it.
- Baby-monitor settings carry an optimistic version. A newer save makes the PUT answer 409.

### Reads after writes

With several replicas, a GET right after a PUT can hit a replica that has not seen the write.

- A write does not read again: the `changed` message does. When the person needs the result in the same moment (a list that loses or gains a row, a page that is opened next, a form that is seeded again), write the answer of the server into the cache (`setQueryData`, `patchDevice` for devices).
- Write a SignalR device push into the cache again after any in-flight fetch of the same entry settles, so a stale read cannot overwrite it.

### Critical commands need confirmation

A capability flagged critical asks the resident to confirm the exact (device, capability, value) before a command is sent, on web and mobile. A slider confirms once, on release.

- When the critical flags cannot be read, every value is treated as critical.
- Identical pending requests join. Others queue. With no mounted host a request is declined, and so is every waiting one when the session ends. The widget host sends no device command for a session that ended while the command waited.
- A decline is not a failure. Nothing is sent, the error net stays silent and controls roll back their optimistic echo.
- The sender derives the critical items, and one confirmation host beside the router asks for them. `DevicePanel` gives `DeviceControlPanel` a `commandTarget` that sends through the widget host, which then is the sender: the panel derives nothing of its own, so the question is asked once, and against every capability of the device, also one the widget hides. Raw property writes are not confirmed. A decline is an error the global mutation net ignores, and every control draft resets to the reported value.
- Critical flags live on the logical device. A source's descriptor never carries them.

### Step-up

- `stepUpToken` is required on protected calls. The purpose is bound into the token.
- The binding verifier is mandatory. A blank one is refused.
- Every step-up failure is the same 401.
- The password answer has its own route, because rate limiting is per endpoint.
- The provider answer carries no provider id. The provider callback is a POST.

### Mutation error net

The query client has a global mutation error net, built by a factory (a test client made with a bare `new QueryClient` has none).

- A mutation with its own `onError` owns its error UX and silences the net.
- Supply resident wording through the mutation `meta`: copy per `errorCode` (matched first), copy per HTTP status, and a fallback for rejections with no status. A `meta` with no usable message counts as absent.
- The backend's detail is operator wording, for diagnostics only.
- Branch on the machine-readable `errorCode` from the ProblemDetails extensions, or on `status`. Never match message text.

## Plugins in the admin UI

### Signing keys

A repository's pinned ML-DSA-65 key (base64, 2604 characters) enables signature verification. Null means verification is impossible. A key advertised by a resource index is only a candidate until the operator pins it.

| State | Meaning |
|---|---|
| `NotConfigured` | No key |
| `Proposed` | An index offered a key |
| `Pinned` | The operator pinned the key |
| `RotationProposed` | An index offers a different key. Never applied automatically |

- The key fingerprint is SHA-256 over the raw 32 key bytes. The operator compares it with the publisher.
- The global trusted-key list is global: an active entry verifies releases in any repository, though a repository's own key wins for it. Trust for an already-trusted proposed key lands in the global list.
- Revoked entries stay listed.
- Repositories materialised from an index are read-only.

### Install and update

A first install makes two calls: the install (grant and consent), then a create-instance call with name, enabled switch and config. A failure of the second is reported as "installed, instance not created", never as a failed install.

An update targets an existing instance:

- Re-send the instance's display name and enabled state. Omitting the name renames the live instance.
- Omit `config` until the operator edits a field. Prefill only declared parameter names.
- The update consent lists only what the new version requests and the installed version did not (permissions, device types, hosts). The installed version's requests come from `GET api/plugins/types/{id}/permissions`.
- A new optional ask starts unticked. A required ask that is not granted is ticked and locked. The grant sent is the grants the operator holds, plus the ticked asks, limited to what the new version requests. An optional permission the operator declined stays declined and is named as "not granted".

Other rules:

- A plugin whose manifest has a `deployment` section with workloads goes through the consent wizard and sends the workload-consent acknowledgement. A deep link is navigation, never consent.
- A 409 `requires_confirmation` opens the anomaly dialog (changed signing key, dropped signature, changed DLL name). The retry carries the same grant plus the acknowledged codes.
- An install, update or removal is one operation per plugin type (`GET api/plugins/operations`). `usePluginOperations`
  reads it, and a change of the plugin type reads it again. The plugin's page and the plugin list show its phase or its
  failure, and install, update and uninstall of that plugin are disabled while it runs.
- Which Python a version needs, which pools do not fit and why comes from the backend as texts (`python` of a release,
  `python` and `pythonRefusal` of a pool's type). Show them; do not compare versions in the panel. `usePoolPlacement`
  takes the unfit pools out of the choice.
- "Installed but outside this backend's version range" and "the backend refused the artifact" are persistent. Never show
  them with restart prompts.
- The fleet verdict is the same from every replica. Name a replica only when its own report decided it.

### Plugin-supplied content

- Plugin diagnostics views dispatch a descriptor to a fixed renderer set (Markdown, key/value, allowlist-gated iframe). Unknown kinds render "view unavailable".
- Markdown is sanitised (`rehype-sanitize`). Marketplace descriptions use a text-only renderer. Repair hints are sanitised Markdown.
- Link only a plugin-supplied https `docsUrl`.
- The diagnostics iframe uses `sandbox=""`, never `allow-scripts` or `allow-same-origin`.
- An OAuth config-flow popup posts `{code, state}` back. Forward it only when the message origin equals the page origin.

## Sign-in, step-up and secrets

### Challenge binding

A login or step-up challenge is bound to the browser that began it by a verifier the client mints.

- Read the verifier only from this origin's storage, never from a query parameter, hash, route prop or postMessage.
- Mint it before the request that creates the challenge. It outlives the challenge TTL as a relative age.
- Keep a step-up verifier in memory only.
- With storage blocked the password path works and OIDC fails closed.
- `verify` returns one `expired_challenge` for several causes. The client tells expiry apart by the clock and never renders the server detail.
- A step-up proof is single-use and may cost a backup code. Keep it across a failed attempt and drop it only on the `step_up_required` detail.
- Mount the ceremony dialog only while it runs.
- Offer the fallback password pair only when the server lists it for an account with no second factor.
- State that survives the IdP round trip lives in sessionStorage. It is consumed on a match and dropped at sign-out.

### Recovery codes and credential secrets

Backup codes exist in plaintext only in the response that mints them.

- Put them straight into a sheet that backdrop click and Escape cannot dismiss and whose Done needs an acknowledgement. Never send them to a snackbar, the console or the React Query cache.
- One shared sheet serves first-passkey enrolment and regeneration.
- The clipboard API is undefined outside a secure context (plain-http LAN installs are supported), so report a copy failure.
- A raw API token is cleared on dismiss. S3 secret keys are write-only.
- A plugin pool's token is never shown: Reeve generates it and hands it to the pool's workload, so no answer of the
  pool API carries one and the Pools tab has no token field. New token on a pool's card asks for confirmation and
  answers no body.
- The list's `requiredProcesses` has no control on a plugin pool's card.
- The low-codes interstitial offers "Later".
- Setting a first password drops every session including the current one, and unlinking an identity revokes the target's sessions. The UI says so first.

### Network egress

Unblocking a `BlockedPrivateIp` address needs an explicit confirmation. Plugin-grant and other not-fixable reasons never reach that dialog (the buttons are disabled with a hint). An unknown reason is treated as not fixable. Show rejections (400, 409, 404) inline.

## Managed features and capability switches

A managed feature's controls sit inside the managed section and use the managed text field, checkbox and switch. Inside it a text field is read-only (the value stays legible and copyable) and a checkbox or switch is disabled. Do not use a native `fieldset disabled`.

- Home settings: when the deployment manages them the page shows the notice, makes the time zone, coordinates and radius read-only, locks the map and hides Save. The demo content action stays. The onboarding wizard drops its home step and completes with the server's suggestions.
- Egress allowlist: when managed the page shows the managed-feature notice, hides Add, Edit note and Delete, disables the enable switches and Unblock, and closes open dialogs. The list stays visible.
- A write answered with 409 `feature_managed` makes the HTTP client reload `me` once.
- The system status Overview lists managed features and the last configuration error.

### C# scripting

The `me` flags carry `cSharpScripting` (absent means on). When the deployment turned it off (`Managed:Capabilities:CSharpScripting`), the capability reads as off and:

- The workflow palette locks the script block with a reason naming the deployment and the setting.
- The workflow list calls `GET /api/workflows/script-holders` and marks each named workflow *Scripting off*, with a tooltip saying whether the published version, the draft or both hold the block. It warns when that request fails.
- The editor shows a banner while the published version or the canvas holds a script block, in any sub-canvas.
- The canvas and node panel draw the stored block as the library's placeholder.
- A publish or rollback marks the list and script holders stale.
- The blueprint install dialog explains the refusal and disables Install for a blueprint whose template holds a C# script node.

### Capability switches in general

Read a switched-off capability (`Managed:Capabilities`) through the capability hook, keyed by the member of the `me` flags. It answers `true` unless the flags say `false`. `contracts/capabilitySwitches.ts` lists each switch with its capability name and its system-status label, and requires one entry per member of the generated `SystemCapabilities`.

A page whose write controls depend on a switched-off capability keeps its data visible, disables or hides those controls and shows the "Switched off by the deployment" notice. A 409 `capability_switched_off` for a switch the flags still show on makes the HTTP client reload `me` once.

## Cameras

A camera picture is a ladder of three rungs: a negotiated WebRTC session, a live WebSocket stream (fragmented MP4 into a source buffer at the live edge), then snapshots.

- Each live rung holds a viewer slot while mounted. Tiles and thumbnails take one still, never a live rung, and stay a placeholder until the viewer asks. A stream or snapshot dials the camera and wakes a battery or cloud one.
- A negotiation that never played drops quietly to the rung below. One that played and lost its path is redialled first.
- Failure reasons are `silent` (a deadline passed, one more attempt), `stated` (a verdict) and `dropped`. Only a playing element clears the escalation.
- Recovery backs off and probes the progressive route with a HEAD request. A retry waits less, because the first attempt starts the on-demand pull.
- The camera embed route sits outside `RequireAuth` on purpose.

## Workflow editor, blueprints and scenes

### Workflow editor

Automations run the published version. Draft edits take effect on publish.

- A 503 save stored the draft with its publish owed. It is retried once after `Retry-After`, resending the original body. A create or import that answered 503 is never re-sent.
- Node ids must be identifiers an expression can name. The library's UUID default contains `-`, which `${previous.<id>.Value}` cannot hold.
- The expression preview runs outside any workflow. The server compile decides node-output reads.
- Opening a sub-canvas whose container the catalogue does not know is refused.
- The simple wizard wires input, action and output. A workflow that fails to publish is removed so no automation binds to it.

### Blueprints

A community blueprint's scripts run only when the operator ticks the approval for that specific install, update, repair or rollback. The decision is never remembered.

- On a `403` `script_approval_required` (a script that only the chosen input values bring in) the dialog shows the checkbox with the script nodes the server names and resends once it is ticked.
- The install dialog's scripting-switch check looks only for real `CSharpScript` nodes, in any casing of the template's keys.
- A rollback dialog cannot know a snapshot's scripts, so a community repository always shows the approval box.
- The input picker resolves the chosen device's typed detail. A binding saved with a vendor key stays selected.

### Scenes

Scene actions are canonical (kind-tagged envelopes with a `key`). A device's `state` is raw vendor data. The preview unwraps current and target to plain scalars before comparing, and a canonical key never resolves against raw state.

- Compare sets (a vacuum's areas) by key, not rendered text.
- An empty set is a target (the vacuum cleans every room), not "Not set".
- An unknown current or target counts as a change. Only two resolved, equal values are a no-op. An action whose device was removed is skipped on activation. Remove it in the editor.
- A device without a descriptor offers a vendor `allowedValues` select or free-text JSON. Stored values that are not JSON are tolerated.
- A stored value no longer advertised keeps its chip and is named stale.
- "Scene activated" appears only when every action ran. Skips are counted per action for operators and per device for residents.
- Disabled scenes are listed in Basic and cannot be activated.
- The action editor's device picker keys options by device id and shows device type and room under the name, because the endpoints of one Matter node share the node's name. Any picker over devices keys by id, never by label.

## Basic Start screen

### Tiles and optimistic commands

A Start tile commands a device through one canonical command and echoes the result into the shared typed-device list cache (the same query key as the Advanced list).

- Every command takes an increasing id. A favourited in-room device renders twice, each tile with its own mutation writing one cache entry, so only the tile that issued the latest command retires the local echo.
- Rollback restores a snapshot of the one commanded device's entry, never the whole array.
- The confirmation read is scoped to the one device and routed through the detail key, so a second tap cancels it. A push never loses to a read.
- The quick action is inert when the device is unreachable, its reading is unknown, the user lacks permission or the device type has no canonical command surface.
- A multi-gang device gets an inline control only while the quick action is automatic. An unreported capability is named by the capability, never "Turn on".
- A critical value is confirmed before any command is sent.

### State line

- A tile speaks only its category's headline list (readings, detections, state tokens), never a setting such as pan, volume or a countdown.
- The lead word is the state word, else the device's first reported state enum, else a cover's motion and openness.
- Household overrides add readings after the lead in the chosen order. A chosen key the device no longer declares leaves its slot empty.
- A toggle counts as device state by capability name whatever its controllability.
- A thermostat is credited with work only when it reports a running state. Otherwise the line shows mode, the setpoint (or range) for that mode, then the room.
- Unavailable devices are left out of the summary strip. Devices the household excludes from the average temperature are left out of the average.
- Button and scene tiles show the newest press from the list's `lastEvent`. Events expire, so no press is not a claim that there never was one.

### Mounting, favourites and drawer history

- Only Favourites reads the preferences list. Room sections take no favourites input.
- A failed preferences read shows a warning with retry. The app default is `retry: 1` with no refetch on focus.

## System status

The system status page is a catalogue of boxes in a fixed order. A box with a problem sorts first and opens expanded.

- Each alert is filed under one box and shown above its body when the box asks for attention or cannot be read. A box's own line may claim an alert only while that line is on screen. Otherwise the alert is a row.
- A failed request is an error with retry, not an empty state. A box that could not load adds "status incomplete" to its line. A failed read of the plugin list says so.
- The server sends each box only to a viewer who may see it.
- The Cluster tab shows one card per running replica and reads the status every 10 s while it is open. A failed refresh keeps the last cards on screen; the status line above says that the read failed.
- A replica that did not answer still has its card, with Logs and Restart. One replica is one card, without wording about others.
- Logs are read when they are opened on a card and on Refresh, never on a timer. The log buffer is per replica, so a log request names the replica.
- A log or restart request answers `REPLICA_NOT_RUNNING` (404) when no running replica has the id and `REPLICA_NO_ANSWER` (503) when the replica did not answer in time. The restart acknowledgement and error stay above the cards, because the card may be gone.
- A faulted or unhealthy plugin instance shows the pool supervisor's state (`supervisorState`) in a chip beside its health. The state is absent for an instance no supervisor drives, and the labels live in `supervisorStates.ts`. The set is closed and equals the backend's `SupervisorState`; an unknown value shows as sent.

## Utility meters

Unit rules in the meter form mirror the backend. Offer only properties that can meter the chosen utility.

- Instantaneous power integrates watts into kWh and accepts two unit spellings. A volume utility (water, gas) is not offered the instantaneous-power kind, but an already-saved meter keeps it listed.
- `watt_hour` and `kWh` are convertible (a factor of 1000), so only the source property's own unit reveals a scale mismatch. The form warns on a convertible-but-wrong-quantity pairing and offers one spelling per quantity, smallest scale first. `m³` is folded on typed input.
- The UI derives the unsupported-conversion warning from the saved row.
- In a tariff, an absent variable is a hard evaluation error, so a no-constant resolves to 0.
- A measured-usage variable's mapping is no mapping (every meter in scope), one meter id, or text naming no meter (which resolves to no meter).

## Workloads in the admin UI

### Gated and fail-closed actions

Permission checks are mirrored client-side only to avoid dead clicks (disable and explain). The server enforces them.

- `workloads.approve` gates revealing a manual-mode token, widening a host or device path, the provider test, force-adopt, retained-volume purge, execute-relocate, and the update escape.
- `integrations.manage` gates observe-only and the lifecycle commands. Pages over plugins, pools, workloads and the Matter bridge open with `useCanViewIntegrations` (`integrations.view` or `integrations.manage`), offer actions only with `useCanManageIntegrations`, and send no request a viewer is refused.
- Consent and preflight steps fail closed. Loading, error, a blocked preview or no provider never advances. The preview fetch has no silent retry.
- The install path re-derives the privilege profile and refuses an unacknowledged privileged deployment. A transient failure of a disclosure panel must not strand the operator on the last step.
- Render privileges from backend severity tokens with Reeve-authored copy. Author prose is length-capped, quoted, attributed and kept apart from privilege lines.
- An unknown severity renders quiet, not red. An unknown privilege token or network mode renders as raw text.

### Parameters

The parameter screens parse the raw manifest JSON: the install wizard (one form for the whole deployment) and the edit form (one workload instance). There is no typed frontend mirror of the manifest.

Keep these closed vocabularies set-equal to the backend or schema: parameter widget kinds (an unknown manifest type folds to `text`), `deviceKind` (unknown folds to null, meaning no filter) and the unavailable-reason tokens.

- Reserved parameters such as `network.mode` never appear in a manifest. The server projects their descriptors and only `renderable` ones render. `applicableModes` is server-computed.
- A same-named author declaration wins for default and hint only. `required` is forced false.
- A device slot with `maxCount > 1` binds indexed keys only. The form must not write the declared key. `maxCount` is clamped, because N mounts at one `mountPath` are rejected by Kubernetes.
- The install-time-only `existingClaim.*` family is filtered out of the edit form.
- A node-selector change is a relocation. The edit form deflects to Relocate.
- Seeding happens once per target and only for absent keys. Stored values win over descriptor defaults.

### Install wizard

The wizard is a stepper only for plugins whose manifest has a `deployment` section.

- Parameters come before Prerequisites, because the preflight is a function of the resolved parameters (device path, nodeSelector, storageClass). The preflight query is keyed on them, and Re-run re-checks the live cluster. Error-severity checks block. Warning and info do not.
- The deployment provider is the single global effective provider. Only that card carries the live probe. There is no per-install "Select".
- Retained volumes are chosen per retained-volume row id. The wizard snapshots `{volumeId, resourceName}` at selection. Only one `existingClaim.{volumeId}` binding can survive, so rows sharing a volumeId conflict.
- Kubernetes storage classes and node-attributed device inventory are discovered only on the Kubernetes provider. An empty or failed discovery degrades to free text and never blocks. Values the probe did not list stay selectable.
- An update with an unchanged network posture does not re-ask consent. Editing the network mode asks again.

### Network attachments

A workload's network attachments are an ordered, comma-separated list. Endpoints connect in that order and the spec hash depends on the order, so the control is an ordered chip list, not a multi-select.

- Enumeration is scoped server-side. Every degraded case answers 200 with an empty list and a reason.
- Only the manual provider accepts free text, under the strict rule. Other providers enumerate or are disabled with a reason.
- Reeve judges an attachment by name and existence only. Every listed name is selectable and the picker shows names only.
- In a mode with no attachments the control is hidden, not disabled.

### Update flow

The update flow has a consent mode and an observe-only progress-watch mode.

- Phase progress is read again when `changed` announces a change of the workload. A rolling-back phase marks no happy-path phase done.
- Reject advances the baseline without installing. Close only hides the dialog, and the banner returns on the next read.
- A diff that adds a new required parameter cannot be approved in place. Abandoning restores the previous version and marks the update failed. A settled intent has nothing to abandon, and a mid-swap intent cannot be abandoned (the server returns 409).
- A certified N+1 is never rolled back. The dialog explains that one phase with no escape.
- Added workloads that require approval are privileged additions, and escalations are itemised in red. The protocol-floor row (envelope to the backend) and the pair-contract row (payload dialect to the sidecar) stay separate.
- The preview carries no author changelog, only backend-derived notes. When there are none the dialog says so.
- The banner prefers the parked state over in-progress. A not-parked answer is 204 (the client returns null, `retry: false`). Approve and reject address the plugin type, not the instance.
- Adopting changed resource declarations is opt-in.

### Status

A change of `Workload` reads the workload queries again.

- The aggregate health shows the worst non-suspended state and "any suspended" as separate chips. Suspended sorts below every ranked state. Instances sort worst-first, with `workloadId` as tie-breaker.
- For a manual-mode workload the only connection signal is what the gateway observed. The copy-paste probe carries a `<REEVE_WORKLOAD_TOKEN>` placeholder, never the real token.
- The log section shows the REST tail. The live tail uses SignalR only after the viewer turns on Follow live, only for the current container of a provider-backed workload. It keeps a bounded buffer and renders a restart marker as a divider. After a reconnect it opens the stream again and replaces the shown lines with the resent tail. When the live view ends for good, it turns Follow live off, says so and keeps the lines.
- Volume `unknown` renders as indeterminate, never "stable". A missing claim stays missing for observe-only, suspended or externally managed workloads. The volumes panel is hidden when the provider has no live status (docker, manual).

## Tests

- The unit suite runs with worker isolation off: one window, one module registry and one set of module-scoped stores per worker. Global mocks are plain functions, not spies.
- Web storage does not reset between tests. Clear it before re-seeding a store that reads from it.
- Charts do not render headlessly. Keep labelling and series-selection decisions in pure modules.
- Drive user interaction through the shared `setupUser()` helper (`src/test/userEvent.ts`), which works under a fake clock. Reach a control that stays disabled until its query loads through `findEnabled()`.
- A wait the code under test schedules (a backoff, a Retry-After, a poll) runs on fake timers. Prove "nothing happened" by advancing the fake clock past the deadline.
- Select options render into portals inside hidden trees, so role queries miss them. Query the DOM directly. Set textarea values containing curly or square brackets with a change event, because user-event reads them as keyboard modifiers.
- `findBy*` and `waitFor` time out after 5000 ms. The shared render helper also waits for the lazy route chunk, which is not the page: a page behind a data query still shows its spinner when `renderApp` returns.
- A test file that renders a route warms it up once in `beforeAll` with `warmUpRoute(options, ready)` from `src/test/render.tsx`, so that no test pays the cold render of the page inside its 5000 ms wait. Put the `beforeAll` at the top of the file, not inside a later `describe`, so that it runs before any test and does not depend on state an earlier test left behind. The warm-up serves the data that makes the page render its data-driven content, a populated list even where the file's first test serves an empty one, waits for that content (for a page behind a data query not its spinner, its static title or subtitle, or any other element that renders without data; the shell only where the shell is the page under test) for at most 240 s, then cleans up. Each warm-up has its own `beforeAll`, so that its wait sits inside that hook's 300 s timeout. A warm-up that stops at the route chunk leaves the first test to pay the cold render of the content, which fails on a loaded machine. The one file that renders a route without a warm-up is `src/test/renderApp.test.tsx`, which tests the helper's own wait for the cold route chunk and would prove nothing on a warm one.

## What a user may see, and what to do

| What the screen shows | Cause | What to do |
| --- | --- | --- |
| A working light or blind shows "Unavailable" | Its last reading is over 24 hours old, its source is not Online, or it lost its source binding | Check the integration on the operator surface. The control returns as soon as it reports again |
| A device is missing from the home screen but present in the inventory | It is a coordinator or a presence device, both hidden by design | Use the operator inventory or the location map |
| A room shows only a heading and a reveal button | The household exceeded the tile mount budget | Tap it. Nothing is lost |
| A tile has no on/off control although the device is controllable | Its Basic tile quick action is `none` or names a gang the device lacks, only one gang is controllable, or its only controllable number declares no range | Open the drawer, where the full control lives |
| A device opens with "no controls to show" | Its type has no dedicated control, and the resident surface has no raw property writing | Operate it from Advanced |
| The Basic/Advanced toggle is not visible | The account holds no permission-gated Advanced-only destination and no in-page Advanced capability | It is not a setting. It needs a permission grant |
| A favourite star is greyed out | Preferences have not loaded, or another favourites, view-mode or dismissal write is in flight | Wait and retry |
| A star was tapped and nothing happened | A second write raced it inside one frame and the handler dropped it | Tap again |
| "The device is not responding" | A timeout or gateway failure. The command may or may not have been applied | The wording does not claim it was not |
| The app returns to the login page mid-session | A 401 tore down the session and every cached query | Sign in again. Nothing local is corrupt |
| Every visible tile refetches after a network blip | The realtime connection reconnected and re-validated the visible devices | Expected |
| Realtime updates stop app-wide behind a load balancer | The route to `/hubs` drops the WebSocket upgrade, and the client opens the socket directly with no long-polling fallback | Forward `Upgrade` and `Connection` on `/hubs`, as the shipped nginx does. No session affinity is needed |
| The camera tile shows a crossed-out camera icon | The stream URL is missing or failed to load | Check the source URL. A spinner there is the picture still connecting |
| A dashboard widget shows a warning strip such as "Device removed" or "Bound device removed" | The dashboard's list read reports the device or helper the widget names as deleted, or the widget's own read answers 404 with `device.not-found`, or the helper list no longer has the widget's helper. A 403 or any other failure stays a load error | Edit the dashboard and use the strip's Remove widget, or reconfigure the widget. The banner above the dashboard counts what it lost, see [removed devices](../operations/troubleshooting.md#removed-devices) |
| A dashboard tile says "This widget could not be shown." | That widget threw while rendering. Each widget has its own error boundary | Reconfigure or remove the widget. The browser console has the error |
| A page says "Something went wrong" with a Reload button, inside the navigation | The page threw while rendering, or a code chunk failed to load again within 30 seconds of the automatic reload | Reload. The navigation and other pages are unaffected |
| The whole screen says "Something went wrong" with a Reload button and no navigation | The sign-in, OIDC callback, camera embed or privacy page threw, or the app layout did | Reload. The browser console has the error |
| A room widget says "This room was deleted." | The room it names is no longer in the household's room list | Edit the dashboard and remove the widget or pick another room |
| A room widget says "This widget is not set up yet." | It was added while the household had no rooms | Edit the dashboard and pick a room |
| A camera card on a device list shows no picture | Cards are collapsed by default and make no media request | Press Show preview |
| A camera tile on Start, or the picture in the Basic drawer or a dashboard widget, is a placeholder | Those surfaces make no media request until asked | Press Show live. The Advanced device page starts live |
