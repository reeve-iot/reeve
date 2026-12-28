# The phone app

With the Android app you control the house from your phone, and you get widgets, notifications and "who is home". On an
iPhone, open Reeve in the browser.

The app is made for everyday use. Setting things up, such as rooms, dashboards and automations, happens in the browser,
where there's more space for it.

## What you need

- Android 8 or newer.
- Reeve under an address with HTTPS, which the app always uses. [Reach Reeve from your phone](remote-access.md) shows how
  to get there.

## Install and sign in

You download the app from the project's page on GitHub.

1. On the phone, open the [list of releases](https://github.com/reeve-iot/reeve/releases) and download the file that
   ends in `.apk`. Take the same version as your Reeve.
2. Open the file. Android asks whether the browser may install apps. Allow it.
3. Start Reeve and enter the address of your server, for example `https://reeve.example.com`.
   On Android 17, allow Reeve to find nearby devices when the phone asks. It needs this to reach a server at home.
4. Sign in with your own account. If you have none yet, see [people and access](people-and-access.md#add-somebody).

For an update, download the newer file and install it over the old one.

## Add a new device from the phone

Matter devices can be added straight from the phone. On the **Devices** tab, tap **+ Add device**. The phone finds the
new device over Bluetooth and passes it on to Reeve. You need the **Matter** plugin, Google Play services on the phone,
and an account that may add devices, such as an administrator's.

You pair Zigbee devices in Zigbee2MQTT, or with **Add a Zigbee device** of the **Zigbee (ZHA)** plugin, and they turn up
in the app too.

## Widgets and shortcuts

- **Two widgets** for the home screen show your favourites and who is home. A tap opens the app.
- The **Quick Settings** panel, the one you pull down from the top, has room for up to three scenes. Choose them in the
  app under **Settings > Quick Settings scenes**.
- If your phone has the **Device controls** panel, you can switch your devices there without opening the app.

To make a device a favourite, tap the star on it.

## Notifications

An automation can send you a message with the **Send Notification** block, for example when the washing machine is done.
It arrives while the app is open. To get it at any time, switch on **Settings > Notify me when the app is closed**.

The app then keeps its own connection to your home, so the messages come straight from your Reeve and don't travel
through Google. You see a permanent notice while it's connected, and it uses some more battery. Away from home, the phone
needs the VPN or your public address to reach Reeve.

If you'd rather save the battery, let the workflow send the message through the [ntfy
plugin](alerts.md#get-alerts-on-your-phone). The same plugin can bring you warnings about Reeve itself, which are sent
through plugins and not through the app.

## Location and "who is home"

1. In the app, switch on **Settings > Share my location**.
2. Read what Reeve does with the location and tap **Share location**. When Android asks, choose the precise location and
   **While using the app**. Reeve also notices when you leave with the phone in your pocket: a permanent notification
   shows that sharing is on.
3. In the browser, switch to **Advanced**, open **Home control > Geofences** and choose **New geofence**. Draw a circle
   around your home.

An [automation](automations.md) can then start when somebody arrives or leaves. The location goes only to your own Reeve,
and everybody decides for themselves whether to share it.

## Baby monitor

A camera in the nursery can wake you when the baby cries. The camera has to report sounds or motion, for example
[through Frigate](cameras.md#3-react-to-what-a-camera-sees). The alarm rings even if the phone is silent.

> **Note:** Use this as an extra, not in place of a baby monitor you rely on for safety. It needs the camera, Reeve, your
> Wi-Fi and the phone all to be working, and any of them can fail.

The baby monitor has to be switched on once. With Docker, do this in the folder `reeve/deploy`:

1. Create the file `docker-compose.override.yml`:

   ```yaml
   services:
     backend:
       environment:
         BabyMonitor__Enabled: "true"
   ```

2. In `.env`, add `:docker-compose.override.yml` to the end of the line that starts with `COMPOSE_FILE`.
3. Run `docker compose up -d`.
4. In the browser, open **Home control > Baby monitor** and choose **New profile**. Pick the camera, the sounds and the
   people who may use it.
5. Start it on the phone, on the **Home** tab. Tap **Check readiness** and try it once before the first night.

All settings are in the technical docs: [baby monitor](../reference/baby-monitor.md).

## Other useful settings

- **Unlock with fingerprint** asks when you open the app, and again after five minutes away.
- **Auto-preview cameras** loads camera pictures without a tap.
