# Questions and answers

What people ask first.

## What does it cost?

Nothing. Reeve is free and open source, without a subscription or a paid version.

## What is the licence?

MIT, for Reeve itself. You may use it, change it and pass it on. The database it uses, TimescaleDB, comes under a
licence of its own that is free for running it yourself.

## Does it need the cloud or an account?

No. Reeve runs on your machine, and the accounts in it are your own.

## Does it work without internet?

Yes. The panel, your automations and all devices that work locally carry on. You need the internet only for what lives
there: the plugin marketplace, updates, maps and address search (from OpenStreetMap), the weather widget (from
Open-Meteo) and services such as the public ntfy server.

To use Reeve while you're out, see [reach Reeve from your phone](remote-access.md).

## How do I move from Home Assistant?

Start with the devices. Connect Zigbee2MQTT, for example, and your Zigbee devices appear by themselves, without pairing
them again. Then build your automations and dashboards new in the panel, one at a time if you like. See [coming from Home
Assistant](coming-from-home-assistant.md).

## Which devices work?

Zigbee through Zigbee2MQTT or directly, Z-Wave, Matter, Bluetooth, ESPHome, HomeKit accessories on Wi-Fi or Ethernet,
cameras with ONVIF or an RTSP stream, and brands such as Philips Hue, Shelly, Sonoff, TP-Link, Tuya, WLED, WiZ, Sonos, Samsung,
FRITZ!Box and LG. Devices that announce themselves over MQTT, as Tasmota does, work too. See [which plugins there
are](plugins.md#which-plugins-there-are).

## Can I use Z-Wave devices?

Yes, with the **Z-Wave (zwave-js)** plugin and a Z-Wave USB stick on the machine that runs Reeve. The plugin controls
switches, door locks and thermostats, and reads sensors and meters. If another program already runs your Z-Wave network,
its devices can join over MQTT instead. See [bring devices over
MQTT](coming-from-home-assistant.md#bring-devices-over-mqtt).

## How many devices can it handle?

Reeve sets no limit. With many devices it's mainly the database that grows, so give it an SSD.

## Does it run on a Raspberry Pi?

Yes, on a Raspberry Pi 4 or 5 with a 64-bit system and at least 1 GB of free memory. Use an SSD instead of a memory card.
You install Docker first, and then Reeve. See [what you need](what-you-need.md).

## Does it work on my phone?

Yes. The panel works in the browser of any phone, and you can put it on the home screen. That is how you use Reeve on
an iPhone. For Android 8 and newer there is also an [app](phone-app.md), which you download from the [releases on
GitHub](https://github.com/reeve-iot/reeve/releases).

## Can I use my voice?

Yes, through the assistant you already have. Reeve can show its devices to Google Home, Apple Home and Alexa on your home
network, and you speak to those. See [Apple, Google and Alexa](apple-google-alexa.md).

## Does it send notifications to my phone?

Messages from your automations reach the Android app. To get them while the app is closed, switch on **Notify me when
the app is closed** in its settings. Warnings about Reeve itself go through a service such as ntfy or email: see
[alerts](alerts.md).

## Do I have to write code?

No. You draw automations and build dashboards in the panel. The few things that are set outside it, such as the address
of your Reeve, are short snippets that you copy from this guide.

## Can I give a guest or a child their own access?

Yes. Create an account for them, then choose which devices they can use and, if you like, at what times. [People and
access](people-and-access.md) has the steps.

## Can I see my cameras?

Yes, live, and automations can react to motion. For recordings you choose the recorder, for example Frigate, and run it
next to Reeve. See [cameras](cameras.md).

## Do I need Kubernetes?

No. Docker on one machine is enough. With Kubernetes, Reeve can also [carry on when a machine
fails](several-machines.md).

## How do I back it up?

With Docker, you run one script. It saves your devices, automations, people and history to a file, and Reeve keeps
running meanwhile. One more line makes it run every night. The settings and passwords go into a second file, and your
usual tool copies both away. See [backup and restore](backup.md).
