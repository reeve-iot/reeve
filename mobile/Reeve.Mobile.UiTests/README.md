# Reeve.Mobile.UiTests — on-device Android UI tests

Appium/UiAutomator2 tests that drive the **shipped** Android app on a real device or emulator. They are the
mobile half of the release end-to-end tests ([Testing](../../docs/development/e2e-testing.md)).

Without a device, an Appium server and an APK, every test **skips** with a reason naming what is missing.
`dotnet test` on a laptop with nothing attached is green and silent.

## Prerequisites

```bash
npm install -g appium && appium driver install uiautomator2
```

(If a global npm install is not available, `npm install appium && npx appium driver install uiautomator2` in a
scratch directory works the same — the tests only need a server listening on `REEVE_APPIUM_URL`.)

Start the server in its own terminal:

```bash
appium
```

## The APK must be a Release build

Use the Release APK attached to the GitHub Release, not a Debug build. Two reasons:

- **A MAUI Debug build does not compile XAML.** A Debug run cannot prove what ships. (Forcing it locally:
  `-p:MauiXamlInflator=XamlC`.)
- **Release trimming can remove XAML type converters**, which leaves an app that renders no icons. Only a trimmed
  build exercises that.

For a physical Pixel, the local build additionally needs `-p:EmbedAssembliesIntoApk=true`.

## Running

```bash
REEVE_APK_PATH=$PWD/mobile/Reeve.Mobile/bin/Release/net11.0-android/publish/dev.reeve_iot.mobile-Signed.apk \
REEVE_DEVICE_UDID=$(adb devices | awk 'NR==2{print $1}') \
REEVE_MOBILE_USERNAME=mobile-e2e REEVE_MOBILE_PASSWORD='...' \
dotnet test mobile/Reeve.Mobile.UiTests
```

| variable | required | meaning |
|---|---|---|
| `REEVE_APK_PATH` | yes | Path to the APK under test. |
| `REEVE_MOBILE_USERNAME` / `REEVE_MOBILE_PASSWORD` | yes | The account the harness signs in with. |
| `REEVE_DEVICE_UDID` | only with >1 device | adb serial. `adb devices` lists them. |
| `REEVE_MOBILE_SERVER_URL` | no | Defaults to `http://127.0.0.1:5000`. |
| `REEVE_APPIUM_URL` | no | Defaults to `http://127.0.0.1:4723/`. |
| `REEVE_MOBILE_PACKAGE` | no | Defaults to `dev.reeve_iot.mobile`. |

A Pixel paired over Wi-Fi shows up as `adb-<serial>-<suffix>._adb-tls-connect._tcp`; pass that whole string as
the udid.

### Sign-in, and why the account must be purpose-made

Nothing is testable until the app is signed in: `ShellRoot` — the tab bar and every page behind it — is
collapsed while unauthenticated, so an un-signed-in session finds no tab at all.

Use a dedicated account, **not** the bootstrap admin. The bootstrap login is forced through a password change
on first use, which rotates the credential out from under the next run. Create one once:

```bash
curl -b <admin-cookie-jar> -X POST http://127.0.0.1:5000/api/admin/users -H 'content-type: application/json' \
  -d '{"userName":"mobile-e2e","displayName":"Mobile E2E","email":"mobile-e2e@e2e.local","status":"Active","password":"...","roleIds":["<role>"]}'
```

### Reaching the backend from the phone

The app has no default server. The tests sign in to the URL in `REEVE_MOBILE_SERVER_URL`, `http://127.0.0.1:5000`
when it is unset. On the phone that address is the phone itself, so the harness runs `adb reverse tcp:<port>
tcp:<port>` for the URL's port, which makes the host's backend reachable over the same adb channel the phone is
already driven by. A physical phone with no such route fails the login with a bare "Connection failure".

Do not bind the test backend to the LAN instead: that exposes a stack with a wide-open `/api/test/reset` to the
whole network.

### The device must be unlocked

A session against a locked phone is created **successfully** and then fails every lookup with
`NoSuchElementException`, which is indistinguishable from an app whose UI never rendered. The fixture refuses
up front instead. It does not unlock: that takes the owner's passcode. `adb shell svc power stayon true` keeps
the screen awake for the run.

## What is asserted, and why it is asserted that way

- **A tap must SELECT, not merely land.** Each tab test clicks the target and then asserts the selection pill.
  The tab targets are bare `Grid`s with a `TapGestureRecognizer`, and on Android a view with no background is
  not hit-testable across its full bounds — a click-only test would pass on exactly the layout that is broken
  for a thumb.
- **Touch targets are measured, not declared.** `MinimumHeightRequest` is a request; a declared 48 dp target
  has shipped as 52×32. The size test reads rendered bounds and converts with the device's own density.
- **The screenshot is authoritative** for anything visual. A `uiautomator` dump races MAUI animations and a
  failed dump serves a stale tree that reads exactly like a broken feature. Never take a dump after a `sleep`
  — always after an explicit "element visible" wait.
- **`sendevent` is blocked by SELinux.** All input goes through Appium.

## Element ids — use `MobileBy.Id`, not `AccessibilityId`

**MAUI projects `AutomationId` to Android's `resource-id`, not to `content-desc`.** A control declared
`AutomationId="TabHome"` appears in the tree as `resource-id="dev.reeve_iot.mobile:id/TabHome"` and has **no**
content-description at all — so `MobileBy.AccessibilityId("TabHome")` matches nothing, and fails with a bare
`NoSuchElementException` that looks exactly like a control which does not exist. Every locator here uses
`MobileBy.Id`.

When a lookup does fail, the harness prints the ids and text actually on screen. That distinguishes the four
cases that otherwise share one message: wrong locator, wrong screen, still animating, phone re-locked.

Declared ids: `LoginServerUrl`, `LoginUserName`, `LoginPassword`, `LoginSubmit`
(`mobile/Reeve.Mobile/Pages/LoginPage.xaml`); `TabHome`/`TabHomePill`, `TabDevices`/`TabDevicesPill`,
`TabMap`/`TabMapPill`, `TabSettings`/`TabSettingsPill` (`mobile/Reeve.Mobile/ShellHostPage.xaml`).

A selection pill is `IsVisible="False"` until its tab is selected, and an invisible MAUI view is **not in the
Android tree at all** — so assert on the pill's presence after a poll, never with an immediate `FindElement`.
