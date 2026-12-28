# What is Reeve?

Reeve is home automation that runs on your own hardware. You install it on a small computer at home, connect your lights,
radiators, blinds, locks, sensors and cameras, and from then on they work together, whoever made them.

You don't sign up for anything and there's no subscription, and the house keeps going when the internet is down.

## What it is like to use

On most days you hardly open Reeve. The hall light comes on when somebody walks in and goes off five minutes later, and
the porch light follows the sunset. When you do want something, your rooms, favourite devices and scenes are in the
browser and in the [Android app](phone-app.md). One tap on "Movie night" dims the living room and closes the blinds.

Everybody at home signs in with their own account, and you choose what each of them can see and switch. A teenager can
have the lights and the music in their own room, and the neighbour who feeds the cat can open the front door between six
and seven in the evening. See [people and access](people-and-access.md).

When you want the house to do something new, you draw it. An [automation](automations.md) is a few blocks joined by
lines, and Reeve points out a wrong connection while you are still drawing. For the simple ones, such as "this lamp at
sunset", a short wizard asks three questions and does the drawing for you.

If you tell Reeve your tariff, the [energy](energy.md) page also shows what the electricity, gas and water cost, and
which devices use the most.

## What you can connect

Devices reach Reeve through **plugins**, which you pick from a marketplace in the panel, the web page where you run your
home. There are plugins for Zigbee, Z-Wave, Matter, Thread, Bluetooth and ESPHome, for cameras, TVs and speakers, and
for brands such as Philips Hue, Shelly, Sonoff, TP-Link, WLED and WiZ. Tasmota and others that announce themselves over
MQTT work too. The [list of plugins](plugins.md#which-plugins-there-are) has them all.

It also works the other way round: Reeve can show its devices to [Apple Home, Google Home and
Alexa](apple-google-alexa.md) over your own network, so you can keep using the app or the speaker you like.

## Where it runs

A mini PC in a cupboard will do, as long as it runs Linux and Docker. If you have a Kubernetes cluster, Reeve can [share
the work between several machines](several-machines.md) and keep going when one of them fails.

You can look around before you connect anything: Reeve can set up a demo home with simulated devices in nine rooms. The
[first steps](first-steps.md#3-look-around-in-a-demo-home) show how.

## Next

- [Why Reeve](why-reeve.md)
- [What you need](what-you-need.md)
- [Install with Docker](install-docker.md)
- [Coming from Home Assistant](coming-from-home-assistant.md)
