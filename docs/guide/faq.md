# Questions and answers

What people ask first.

## What does it cost?

Nothing. Reeve has no subscription and no paid version.

## What is the licence?

MIT, for Reeve itself. You may use it, change it and pass it on. The database it uses, TimescaleDB, comes under a
licence of its own that is free for running it yourself.

## Does it need the cloud or an account?

No. Reeve runs on your machine, and the accounts in it are your own.

## Does it work without internet?

Yes. Automations, the panel and all devices that work locally go on. You need the internet for the plugin marketplace,
for updates and for the background of the map. Services that live on the internet, such as the public ntfy server, are
away too.

From outside your home you need a connection to it. See [reach Reeve from your phone](remote-access.md).

## How do I move from Home Assistant?

Connect the plugin, and your devices appear by themselves, without pairing them again. Automations and dashboards you build
new in Reeve. See [coming from Home Assistant](coming-from-home-assistant.md).

## Which devices work?

Zigbee through Zigbee2MQTT, Matter, Bluetooth, ESPHome, cameras with an RTSP stream, and everything that announces
itself over MQTT, as Tasmota and Shelly do. See [which plugins there are](plugins.md#which-plugins-there-are).

## Can I use Z-Wave devices?

Yes, when another program announces them over MQTT. See [bring devices over
MQTT](coming-from-home-assistant.md#bring-devices-over-mqtt).

## How many devices can it handle?

Reeve sets no limit. What grows with many devices is mainly the database, so use an SSD.

## Does it run on a Raspberry Pi?

Yes, on a Raspberry Pi 4 or 5 with a 64-bit system. Reeve needs at least 1 GB of free memory. Use an SSD instead
of a memory card. You install Docker first, and then Reeve. See [what you need](what-you-need.md).

## Does it work on my phone?

Yes. The panel works in the browser of any phone, and you can put it on the home screen. That is how you use Reeve on
an iPhone. For Android 8 and newer there is also an [app](phone-app.md). You download it from the [releases on GitHub](https://github.com/reeve-iot/reeve/releases).

## Can I use my voice?

Yes, through the assistant you already have. Reeve can show its devices to Google Home, Apple Home and Alexa on your home
network, and you speak to those. See [Apple, Google and Alexa](apple-google-alexa.md).

## Does it send notifications to my phone?

Messages from your automations reach the Android app. To get them while the app is closed, switch on **Notify me when
the app is closed** in its settings. Warnings about Reeve itself go through a service such as ntfy or email: see
[alerts](alerts.md).

## Do I have to write YAML or code?

No. You draw automations and build dashboards in the panel.

## Can I give a guest or a child their own access?

Yes, down to a single device and certain hours of the day. See [people and access](people-and-access.md).

## Can I see my cameras?

Yes, live, and automations can react to motion. Frigate or another recorder next to Reeve keeps the recordings. See
[cameras](cameras.md).

## Do I need Kubernetes?

No. Docker on one machine is enough. With Kubernetes, Reeve can also [carry on when a machine
fails](several-machines.md).

## How do I back it up?

With Docker, a script saves your devices, automations, people and history while Reeve keeps running, and one more line makes
it run every night. The settings and passwords go into a second file. See [backup and
restore](backup.md).
