# Plugins

A plugin connects Reeve to one kind of thing: a Hue Bridge, Zigbee2MQTT, a Chromecast, an ntfy topic. Home Assistant calls
this an integration. Below you'll see how to install one and set it up, how to update it later, and what to look at
before you trust it.

Everything here is in the full menu. At the bottom of the menu, switch from **Basic** to **Advanced** first.

## The three words you need

- **Plugin**: the software, installed once.
- **Instance**: one configured use of it. With two MQTT brokers you have one Zigbee2MQTT plugin and two instances.
- **Plugin pool**: the container that your plugins run in. Reeve starts it for you, next to its own containers. If a
  plugin crashes, the pool restarts and Reeve itself keeps running. One pool is enough for most homes.

You need a pool before you can install anything. The [first steps](first-steps.md) show how to create it.

## Which plugins there are

| For | Plugins |
|---|---|
| Zigbee | Zigbee2MQTT, Zigbee (ZHA) |
| Matter and Thread | Matter |
| Z-Wave | Z-Wave (zwave-js) |
| Bluetooth | Bluetooth LE |
| HomeKit accessories | HomeKit Device |
| ESPHome | ESPHome |
| Lamps and LED strips | Philips Hue, WiZ, WLED |
| Switches, plugs, dimmers and blinds | Shelly, Sonoff, BleBox, Meross, TP-Link Kasa, TP-Link Tapo, Tuya |
| Infrared and radio remotes | Broadlink |
| Heating and the smart home of a FRITZ!Box | FRITZ!SmartHome |
| Air conditioning | Midea Air Conditioner |
| Household appliances | Home Connect (Bosch, Siemens, Neff, Gaggenau), LG ThinQ |
| Robot vacuums | Roborock |
| 3D printers | Bambu Lab |
| Electricity, gas and water meters | HomeWizard |
| TVs, speakers and receivers | Android TV and Google TV, Apple TV, LG webOS TV, Samsung Smart TV, Google Cast, Sonos, Denon and Marantz, DLNA |
| Cameras and doorbells | ONVIF Camera, RTSP Camera, Reolink, UniFi Protect, Frigate detections |
| Network, storage and power supply | UniFi, Synology NAS, NUT UPS |
| Tasmota and others that announce themselves over MQTT | Home Assistant MQTT Discovery |
| Messages to you | ntfy, Discord Webhook, Notifications (webhook and email) |

The lamps, switches, meters, TVs and cameras in this list are reached directly over your home network, without the
maker's cloud. Home Connect and LG ThinQ work through the cloud of the maker. Roborock needs a Roborock account and its
cloud, although most vacuums are controlled over the home network. The **Marketplace** tab shows the current list, and a
plugin's own page says which models it works with. A device without a plugin of its own can often join over MQTT: see
how to [bring devices over
MQTT](coming-from-home-assistant.md#bring-devices-over-mqtt).

## Plugins that need Python

BleBox, FRITZ!SmartHome, HomeWizard, LG webOS TV, Philips Hue, Roborock, Shelly, Synology NAS, WiZ and WLED are written
in Python, with the same device libraries that Home Assistant uses. They run in a pool that has Python. The pool
downloads it by itself, and you only choose it once:

- **A new pool.** Under **Advanced settings**, set **Python** to **Recommended**.
- **A pool you already have.** Open **Extensions > Plugins > Pools** and choose the pool, then **Settings**. Set
  **Python** to **Recommended** and choose **Save parameters**. The pool restarts, and your devices are unavailable for a
  moment.

## Install a plugin

1. Open **Extensions > Plugins** and go to the **Marketplace** tab.
2. Choose the plugin, then **Install**.
3. Read what it asks for: permissions, the kinds of device it may touch and the addresses it may connect to. Untick what
   you don't want to give. What is marked **required** has to stay.
4. Confirm. Some plugins, such as Bluetooth LE, also need a container of their own. Reeve then shows what that container
   may do on your machine and asks for your consent.

## Set it up

Some plugins ask for their settings while you install them. For the others:

1. Go to the **Installed** tab, then **Available plugins**, and choose **Add instance** on the plugin.
2. Enter the settings, for example the address of your MQTT broker. Use the address on your network, such as
   `192.168.1.20`, and not `localhost`, because the plugin runs in a container.
3. Save. Under **Instances** the plugin should show **Healthy** after a moment.

To change something later, choose **Edit** or **Edit configuration** on the instance.

> **Note:** Deleting an instance also deletes its devices and their history. To pause a plugin, switch the instance off
> instead.

## Update a plugin

Open the plugin in the **Marketplace**. When there is a newer version, a button offers the update. Devices of that
plugin are unavailable for a few seconds while it restarts.

To let Reeve do it, set **Auto-update** on the same page:

- **Follow patch** takes small fixes, for example 1.6.0 to 1.6.1.
- **Follow minor** also takes new features, for example 1.6 to 1.7.

If an automatic update wants more rights, or is signed by somebody else, Reeve asks you first. The update waits on this
page until you choose **Approve** or **Reject**.

You can go back, too: the list under **Versions** lets you install an older one.

## Remove a plugin

Delete its instances first, then open the plugin in the **Marketplace** and choose **Uninstall**.

## Before you trust a plugin

A plugin is a program that runs in your home network, so what counts is who made it. The permissions show what it asks
for. They guide an honest plugin and cannot hold back a dishonest one, which is why the author matters most.

- **Verified** means that the plugin comes unchanged from a publisher whose key Reeve or you trust. The plugins of the
  Reeve project are signed. The mark vouches for who made it and says nothing about what the plugin does.
- **Unsigned plugin install** is the warning for a plugin whose origin Reeve cannot check. Continue only if you know
  where it comes from.
- Plugins from other people are added as a source on the **Repositories** tab. Ask yourself whether you would run
  another program by that person on this machine.
- Be careful with a plugin that asks for more than its job needs, such as a lamp plugin that wants to control locks.

## Next

- [Security](security.md): what a plugin can and cannot reach
- [Troubleshooting](troubleshooting.md): when a plugin does not start
- [Plugin pools](../operations/plugin-pools.md), in the technical docs
