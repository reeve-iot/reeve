# Apple Home, Google Home, Alexa and Home Assistant

Use the devices from Reeve in another app, or switch them by voice. Reeve does this with Matter, a common language for
smart home devices. The apps reach Reeve inside your home network, and you need no Reeve account in a cloud. What you
say to a speaker still goes to the company that makes it.

The part that speaks Matter is the **Matter bridge**, a helper container. To the other app it looks like a hub with your
devices behind it.

It works in one direction: from Reeve to the other app. If you want to connect Matter devices **to** Reeve, install the
Matter [plugin](plugins.md) instead.

## What you need

- Reeve on Linux. The bridge uses the network of the machine directly.
- Phone, speaker and Reeve in the same network. A guest Wi-Fi or a separate network for smart devices often blocks the
  search.
- IPv6 switched on in your router. It is enough inside the house.
- If the machine has a firewall, allow UDP ports 5540 and 5353. Do not forward them to the internet.
- For voice: an Echo with Matter, a Google Nest speaker or display, or an Apple TV or HomePod.

## 1. Turn the bridge on

1. Switch the menu to **Advanced** and open **Integrations > Matter bridge**.
2. On the **Overview** tab, choose **Review deployment**, read what the container may do, and choose **Deploy the
   bridge**.
3. Tick **Enable Matter bridge** and choose **Save bridge settings**.

## 2. Choose whose rights it has

Everybody who uses the paired app acts in Reeve as one account. At first this is the main administrator.

It is safer to [create an account](people-and-access.md#add-somebody) for it, for example `voice`, and to hide
everything there that nobody should open by voice, such as the front door. Then choose this account on the **Setup
help** tab under **Bridge identity**, and choose **Save bridge identity**.

## 3. Choose the devices

On the **Devices** tab, switch on **Expose** for each device that you want to see in the other app. You can give it
another name there, which helps with voice: "lamp" is easier to say than "Hall lamp IKEA 2".

Lights, plugs, switches, blinds, locks, fans, thermostats and sensors work in all four apps. TVs, sirens and alarm
systems mostly appear only in Home Assistant. Ovens, hobs, microwaves and fridges are not passed on.

## 4. Pair the app

On the **Ecosystems** tab, choose **Add an ecosystem**. Reeve shows a QR code and a number. They are valid for 15
minutes. Every app needs a code of its own.

**Apple Home**

1. Choose **Add Accessory** and scan the code.
2. Apple warns that the accessory is not certified. Choose **Add Anyway**.

**Alexa**

1. Open **Devices**, tap the plus sign and choose **Add Device > Other > Matter**.
2. Scan the code. Without an Echo that supports Matter, this does not work.

Alexa accepts about 50 devices from one bridge.

**Home Assistant**

1. Open **Settings > Devices & services > Add integration** and choose **Matter**.
2. Scan the code or enter the number.

**Google Home**

Google accepts bridges without certification only from people who have registered them. This is free and has to be done
once:

1. In the [Google Home Developer Console](https://console.home.google.com/), create a project and add a Matter
   integration.
2. Enter vendor ID `0xFFF1` and product ID `0x8001`.
3. In the Google Home app, sign in with the same Google account, tap the plus sign and choose **Set up device > Matter
   device**. Scan the code.

You can pair several apps at the same time. **Unpair** on the same tab removes one again.

## If it does not work

- **The app finds nothing.** Usually the network is the reason: another Wi-Fi, "client isolation" in the router, or no
  IPv6.
- **The code has expired.** Choose **Re-open pairing window**.
- **A new device is missing.** Check that it is switched on under **Devices** and that the account of the bridge may see
  it. Then choose **Resync**.

> **Note:** If you delete the data of the bridge, you have to pair every app again. When you remove the bridge, leave
> **Also delete its data** unticked if you want to come back.

## Next

- [Everything about the Matter bridge](../operations/matter-bridge.md), in the technical docs
