# Why Reeve

Reeve is home automation that runs on your own hardware. It brings your devices into one place, lets them work together,
and gives everybody in the house the access that suits them.

## One machine is enough

A mini PC, a home server or a Raspberry Pi 4 or 5 with Docker runs a whole house. 1 GB of free
memory is the minimum. A few commands install Reeve, and the
rest happens in the browser. You can start in a furnished demo home with simulated devices and look around before you
connect anything. See [install with Docker](install-docker.md).

## What you get

- **Automations you can read.** You draw them by connecting blocks. Reeve checks every connection while you draw, keeps
  every version, and shows step by step what a run did. A block that fails can be retried or caught, so one slow device
  does not stop the evening.
- **The right access for everybody.** Give each person their own account, down to a single device and certain hours of
  the day. Protect sign-in with a passkey or a code from your phone, or use the sign-in service you already have.
- **Your devices together.** Zigbee, Matter, Thread, Bluetooth, ESPHome, cameras, TVs and speakers, and everything that
  announces itself over MQTT, such as Tasmota and Shelly. See [the plugins](plugins.md#which-plugins-there-are).
- **Your home in the apps you know.** Reeve can show its devices to Apple Home, Google Home and Alexa over your own
  network.
- **Energy in real money.** Electricity, gas, water, sewage and heat, on your own tariff, with fixed and variable costs
  apart.
- **A record of what happened.** Who changed what, and when, with an export.
- **Private.** No account with us and no subscription. Your home keeps working when the internet is down.
- **Open source.** MIT-licensed. Write the plugin you miss in C#, Rust, C or another compiled language.

## It grows with you

You use the same Reeve on one machine and on several. When you want a home that carries on after a machine fails, run it on
Kubernetes with more replicas: they share the work, and when one stops, the others take over. The Helm chart, metrics,
traces and Grafana dashboards are ready for it. See [several machines](several-machines.md).

## Start

- [What you need](what-you-need.md)
- [Install with Docker](install-docker.md) or [on Kubernetes](install-kubernetes.md)
- [Coming from Home Assistant](coming-from-home-assistant.md)
- [What Reeve does, area by area](../reference/requirements.md)
