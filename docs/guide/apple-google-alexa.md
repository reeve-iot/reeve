# Apple Home, Google Home, Alexa and Home Assistant

You can use the devices from Reeve in another app, or switch them by voice. Reeve does this with Matter, a common
language for smart home devices. The apps reach Reeve inside your home network, so there's no cloud account to create
for Reeve. What you say to a speaker goes to the company that makes it.

The part that speaks Matter is the **Matter bridge**, a helper container. To the other app it looks like a hub with your
devices behind it.

The bridge brings Reeve's devices into the other app. If you have Matter devices that you want to add **to** Reeve,
install the Matter [plugin](plugins.md) for them.

## What you need

- Reeve on Linux. The bridge uses the network of the machine directly.
- Phone, speaker and Reeve in the same network, because a guest Wi-Fi or a separate network for smart devices often
  blocks the search.
- IPv6 switched on in your router. You need it only inside the house.
- If the machine has a firewall, UDP ports 5540 and 5353 allowed there. Keep them inside your network and don't forward
  them to the internet.
- For voice: an Echo with Matter, a Google Nest speaker or display, or an Apple TV or HomePod.

## 1. Turn the bridge on

1. Switch the menu to **Advanced** and open **Integrations > Matter bridge**.
2. On the **Overview** tab, choose **Review deployment**, read what the container may do, and choose **Deploy the
   bridge**.
3. Tick **Enable Matter bridge** and choose **Save bridge settings**.

## 2. Choose whose rights it has

Everybody who uses the paired app acts in Reeve as one account, and at first this is the main administrator. It's safer
to give the bridge an account of its own.

[Create an account](people-and-access.md#add-somebody), for example `voice`, and hide everything there that nobody should
open by voice, such as the front door. Then choose this account on the **Setup help** tab under **Bridge identity**, and
choose **Save bridge identity**.

## 3. Choose the devices

On the **Devices** tab, switch on **Expose** for each device that you want to see in the other app. You can give it
another name there, which helps with voice: "lamp" is easier to say than "Hall lamp IKEA 2".

Lights, plugs, switches, blinds, locks, fans, thermostats and sensors work in all four apps. TVs, sirens and alarm
systems offer the most in Home Assistant, while the other apps show only a part of their controls. Washing machines,
dryers and dishwashers can be passed on too, and how much you see of them depends on the app.

## 4. Pair the app

On the **Ecosystems** tab, choose **Add an ecosystem**. Reeve shows a QR code and a number, which work for 15 minutes.
You need a new code for each app.

**Apple Home**

1. Choose **Add Accessory** and scan the code.
2. Apple shows a note that the accessory is not certified. Choose **Add Anyway**.

**Alexa**

1. Make sure that you have an Echo that supports Matter. Alexa connects through it.
2. Open **Devices**, tap the plus sign and choose **Add Device > Other > Matter**.
3. Scan the code.

Alexa accepts about 50 devices from one bridge, so expose the ones you'll want to ask for.

**Home Assistant**

1. Open **Settings > Devices & services > Add integration** and choose **Matter**.
2. Scan the code or enter the number.

**Google Home**

Google asks you to register the bridge under your own account before you pair it. It's free, and you do it once:

1. In the [Google Home Developer Console](https://console.home.google.com/), create a project and add a Matter
   integration.
2. Enter vendor ID `0xFFF1` and product ID `0x8001`.
3. In the Google Home app, sign in with the same Google account, tap the plus sign and choose **Set up device > Matter
   device**. Scan the code.

You can keep several apps paired at the same time. **Unpair** on the same tab removes one again.

## If it does not work

- **The app finds nothing.** Usually the network is the reason: another Wi-Fi, "client isolation" in the router, or no
  IPv6.
- **The code has expired.** Choose **Re-open pairing window**.
- **A new device is missing.** Check that it is switched on under **Devices** and that the account of the bridge may see
  it. Then choose **Resync**.

> **Note:** The pairings are kept in the data of the bridge. If you delete it, you have to pair every app again. So if you
> remove the bridge and may want it back, leave **Also delete its data** unticked.

## Next

- [Everything about the Matter bridge](../operations/matter-bridge.md), in the technical docs
