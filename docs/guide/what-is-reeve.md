# What is Reeve?

Reeve is home automation that runs on your own hardware. It brings your lights, heating, blinds, locks, sensors and
cameras into one place, lets them work together, and lets you decide who in the house may use what.

You need no account with us, there is no subscription, and your home keeps working when the internet is down.

## What it is like to use

- **Everyday control** happens in the browser or in the Android app: rooms, favourites, scenes, energy.
- **Automations** are drawn, not written. You connect blocks on a canvas, and Reeve tells you about a wrong connection
  while you draw it. See [automations](automations.md).
- **Plugins** connect your devices. You pick them from a marketplace in the panel. See [plugins](plugins.md).
- **Everybody has their own account.** A child can switch their own lamp and nothing else, and a cleaner can open the
  front door on Tuesday mornings. See [people and access](people-and-access.md).

## A good match

Reeve suits you if:

- You already run a few things at home in Docker or Kubernetes.
- Your devices speak Zigbee (through Zigbee2MQTT), Matter, Bluetooth or ESPHome, or announce themselves over MQTT, as
  Tasmota and Shelly do.
- Several people live in the house and should not all have the same access.
- You want automations that you can still read next year, with a history of every change.
- You want to know what electricity, gas and water really cost you on your own tariff.

## Good to know before you start

- Look at [which plugins there are](plugins.md#which-plugins-there-are) and check that your devices are covered.
- Reeve needs a machine with Docker or Kubernetes. There is no ready-made image for a memory card.
- Automations are drawn in the panel, not written in YAML files.
- The app is for Android. On an iPhone you use the panel in the browser.

## Next

- [What you need](what-you-need.md)
- [Install with Docker](install-docker.md)
- [Coming from Home Assistant](coming-from-home-assistant.md)
