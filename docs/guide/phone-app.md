# The phone app

Control the house from an Android phone, with widgets, notifications and "who is home". There is no app for the iPhone.
There, open Reeve in the browser.

The app is for everyday use. You still build automations, dashboards and rooms in the browser.

## What you need

- Android 8 or newer.
- Reeve under an address with HTTPS. The app refuses anything else. [Reach Reeve from your phone](remote-access.md)
  shows how to get there.

## Install and sign in

You download the app from the project's page on GitHub.

1. On the phone, open the [list of releases](https://github.com/reeve-iot/reeve/releases) and download the file that
   ends in `.apk`. Take the same version as your Reeve.
2. Open the file. Android asks whether you want to allow installation from the browser. Allow it.
3. Start Reeve and enter the address of your server, for example `https://reeve.example.com`.
4. Sign in with your own account. If you have none yet, see [people and access](people-and-access.md#add-somebody).

For an update, download the newer file and install it over the old one.

## Add a new device from the phone

On the **Devices** tab, tap **+ Add device**. This is for Matter devices: the phone finds the new device over Bluetooth
and passes it on to Reeve. You need the **Matter** plugin, Google Play services on the phone, and an account that may
add devices. An administrator may.

Zigbee devices are paired in Zigbee2MQTT.

## Widgets and shortcuts

- **Two widgets** for the home screen: your favourites, and who is home. They show the state. A tap opens the app.
- **Quick Settings**: up to three scenes as tiles in the panel that you pull down from the top. Choose them in the app
  under **Settings > Quick Settings scenes**.
- **Device controls**: on phones that have this panel, you can switch your devices there without opening the app.

You choose favourites with the star on a device.

## Notifications

An automation can send you a message with the **Send Notification** block, for example when the washing machine is done.
Normally it arrives while the app is open. To get it at any time, switch on **Settings > Notify me when the app is
closed**.

The app then stays connected to your home, shows a permanent notice and uses more battery. The messages do not travel
through Google. The phone has to reach your Reeve, so away from home it needs the VPN or your public address.

If that is too much for the battery, let the workflow send the message through the [ntfy
plugin](alerts.md#get-alerts-on-your-phone) instead. The app does not receive warnings about Reeve itself. For those you
also need a plugin.

## Location and "who is home"

1. In the app, switch on **Settings > Share my location**.
2. When Android asks, choose **Allow all the time**. Otherwise Reeve does not notice when you leave.
3. In the browser, switch to **Advanced**, open **Home control > Geofences** and choose **New geofence**. Draw a circle
   around your home.

An [automation](automations.md) can then start when somebody arrives or leaves. The location goes only to your own
Reeve. Everybody decides for themselves whether to share it.

## Baby monitor

A camera in the nursery can wake you when the baby cries. The camera has to report sounds or motion, for example
[through Frigate](cameras.md#3-react-to-what-a-camera-sees). The alarm rings even if the phone is silent.

> **Note:** This does not replace a baby monitor you rely on for safety. It needs the camera, Reeve, your Wi-Fi and the
> phone, and each of them can fail.

The baby monitor is off until you turn it on. With Docker, in the folder `reeve/deploy`:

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
