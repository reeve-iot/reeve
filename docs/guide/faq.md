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

## Can I import my Home Assistant setup?

No. Devices appear by themselves once a plugin is connected, but you build automations and dashboards again. See [coming from Home
Assistant](coming-from-home-assistant.md).

## Which devices work?

Zigbee through Zigbee2MQTT, Matter, Bluetooth, ESPHome, cameras with an RTSP stream, and everything that announces
itself over MQTT, as Tasmota and Shelly do. See [which plugins there are](plugins.md#which-plugins-there-are).

## Is there Z-Wave?

There is no Z-Wave plugin in the marketplace. Z-Wave devices can reach Reeve [through
MQTT](coming-from-home-assistant.md#bring-devices-over-mqtt).

## How many devices can it handle?

Reeve sets no limit. We have no tested number to give you either. What grows with many devices is mainly the database,
so use an SSD.

## Does it run on a Raspberry Pi?

On a Raspberry Pi 4 or 5 with a 64-bit system, yes. Take one with at least 4 GB of memory and an SSD instead of a memory
card. The Pi 4 starts Reeve more slowly than a PC does. There is no ready-made image: you install Docker first. See
[what you need](what-you-need.md).

## Is there an app for the iPhone?

No. On an iPhone you use the panel in the browser, and you can put it on the home screen. The [app](phone-app.md) is for
Android 8 and newer. You download it from the [releases on GitHub](https://github.com/reeve-iot/reeve/releases).

## Can I use my voice?

Reeve has no voice assistant of its own. It can show its devices to Google Home, Apple Home and Alexa on your home
network, and you speak to those. See [Apple, Google and Alexa](apple-google-alexa.md).

## Does it send notifications to my phone?

Messages from your automations reach the Android app. To get them while the app is closed, switch on **Notify me when
the app is closed** in its settings. Warnings about Reeve itself go through a service such as ntfy or email: see
[alerts](alerts.md).

## Do I have to write YAML or code?

No. You draw automations and build dashboards in the panel.

## Can I give a guest or a child their own access?

Yes, down to a single device and certain hours of the day. See [people and access](people-and-access.md).

## Does Reeve record my cameras?

No. It shows live pictures and can react to motion. For recordings use Frigate or another recorder next to it. See
[cameras](cameras.md).

## Do I need Kubernetes?

No. Docker on one machine is enough. Kubernetes is only worth it if Reeve should [survive the loss of a
machine](several-machines.md).

## What is not there yet?

- Most brands. The list of plugins is short.
- An iPhone app.
- A voice assistant of its own.
- A backup button. You [set up a backup](backup.md) yourself.
- Access from outside without a VPN or a proxy of your own.
- A ready-made image for a memory card.
