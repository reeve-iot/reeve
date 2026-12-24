# What you need

One small computer that is always on, with Docker or Kubernetes on it. That is enough for a whole house.

## The machine

| | |
|---|---|
| Computer | A mini PC, a home server, a NAS that runs Docker, or a Raspberry Pi 4 or 5 |
| Processor | 64-bit. On a PC, anything made after about 2013 |
| Memory | 4 GB in the machine is comfortable. Reeve with its database and plugins is limited to about 2.5 GB |
| Disk | An SSD. The history of your devices takes most of the space |
| System | Linux, 64-bit. A Raspberry Pi needs the 64-bit version of its system |
| Software | Docker with the Compose plugin, or a Kubernetes cluster |

An SD card wears out quickly under a database. On a Raspberry Pi, use an SSD.

## For your devices

What you need depends on what you own. If you use Home Assistant, you probably have it already.

| You have | You also need |
|---|---|
| Zigbee devices | A Zigbee stick with [Zigbee2MQTT](https://www.zigbee2mqtt.io/) and an MQTT broker such as Mosquitto |
| ESPHome devices | Nothing else |
| Matter devices | IPv6 on your home network; for Matter over Thread also a Thread border router |
| Bluetooth sensors | A Bluetooth adapter in the machine, or an ESPHome device that works as a Bluetooth proxy |
| Cameras | Cameras with an RTSP stream |

Reeve does not include an MQTT broker. It connects to the one you run.

## For your phone

- Any current browser, on any phone or computer.
- The Android app needs Android 8 or newer.
- To use Reeve from other devices in the house you need its address on your network, and for passkeys a domain name with
  HTTPS. See [reach Reeve from your phone](remote-access.md).

## Next

- [Install with Docker](install-docker.md), the shortest way
- [Install on Kubernetes](install-kubernetes.md), if you already have a cluster
- [All requirements in detail](../operations/requirements.md), in the technical docs
