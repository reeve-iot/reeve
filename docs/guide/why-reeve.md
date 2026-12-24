# Why Reeve

A smart home should be pleasant for everybody who lives in it, and easy to look after for the person who set it up. These
are the reasons to let Reeve run yours.

## One machine is enough

A mini PC, a home server or a Raspberry Pi 4 or 5 with Docker is all it takes, and 1 GB of free memory is the minimum.
You type a few commands to [install Reeve](install-docker.md) and do the rest in the browser. Everything you set up is
kept in a PostgreSQL database. The scripts that come with Reeve can save it to a file [every night](backup.md), and your
usual backup tool takes it from there.

## Automations you can still read next year

An automation is a drawing, so you see at a glance what the hall light does and why. Reeve keeps your earlier versions,
so you can compare two of them or go back. If something went wrong on Thursday evening, open that run and go through it
step by step. You can also decide beforehand what happens when a step fails, and let a failed run try again by itself.

## The right access for everybody

You give rights down to a single device and to certain hours of the day. The children, your parents and the person who
waters the plants each see the part of the house that concerns them. Sign-in can be protected with a passkey or a code
from your phone, or you use the sign-in service you already run. A log shows who changed what and when, and you can
export it.

## Your devices, together

Zigbee next to Matter, Bluetooth next to ESPHome, and Tasmota or Shelly over MQTT beside them: in Reeve a lamp is a
lamp, and an automation can mix them freely. If two [plugins](plugins.md) report the same device, you can join them into
one, and Reeve uses the other source when the first one drops out.

## Energy in real money

Kilowatt-hours are hard to picture, so Reeve works out the cost. Enter the tariff from your bill, with cheaper hours at
night if you have them, and you get electricity, gas, water, sewage and heat in your own currency. Fixed and variable
costs are shown apart. See [energy](energy.md).

## It belongs to you

Reeve is open source under the MIT licence. You can read how it works, change it, and keep the version you have for as
long as you like. And if you own something that has no plugin yet, you can write one in C#, Rust, C or another compiled
language.

## Room to grow

You can start on one machine and move to a Kubernetes cluster later. Reeve then has a copy on several machines, all
working side by side, so you can take one down for repairs and the automations keep running. A Helm chart, metrics and
Grafana dashboards come with it. See [several machines](several-machines.md).

## Start

- [What you need](what-you-need.md)
- [Install with Docker](install-docker.md) or [on Kubernetes](install-kubernetes.md)
- [Coming from Home Assistant](coming-from-home-assistant.md)
- [What Reeve does, area by area](../reference/requirements.md)
