# What you need

Reeve needs one computer that stays on day and night. Docker is the simplest thing to run it with, and Kubernetes works
too.

## The machine

| | |
|---|---|
| Computer | A mini PC, a home server, a NAS that runs Docker, or a Raspberry Pi 4 or 5 |
| Processor | 64-bit. On a PC, anything made after about 2013 |
| Memory | At least 1 GB free for Reeve and its database |
| Disk | An SSD. The history of your devices takes most of the space |
| System | Linux, 64-bit. A Raspberry Pi needs the 64-bit version of its system |
| Software | Docker with the Compose plugin, or a Kubernetes cluster |

On a Raspberry Pi, connect an SSD and keep Reeve on that. A database writes all day, and an SD card wears out quickly
under it.

## For your devices

What you need depends on what you own. If you already run a smart home, most of it is probably there.

| You have | You also need |
|---|---|
| Zigbee devices | A Zigbee stick with [Zigbee2MQTT](https://www.zigbee2mqtt.io/) and an MQTT broker such as Mosquitto. The **Zigbee (ZHA)** plugin runs a stick with a Silicon Labs or Texas Instruments chip itself and needs neither |
| Z-Wave switches, locks, thermostats, sensors and meters | A Z-Wave USB stick in the machine |
| HomeKit accessories on Wi-Fi or Ethernet | The setup code of the accessory, which must not be paired with another app |
| Philips Hue lamps | A Hue Bridge, the square one or the Pro |
| Shelly, Broadlink, WLED, WiZ, BleBox, HomeWizard, FRITZ!Box, TVs, Sonos | Nothing else. A few want something switched on in their own app first, which the page of the plugin tells you |
| Sonoff and Meross | The key of the device, which the page of the plugin tells you how to get. A Sonoff device in DIY mode needs none |
| TP-Link Kasa and Tapo | The TP-Link account they were set up with. Kasa devices that ask for a login also need **Third-Party Compatibility** switched on in the app; older ones with older firmware need neither |
| Tuya Wi-Fi devices, sold under many brands and used with the Tuya Smart or Smart Life app | The id and the local key of each device, which the page of the plugin tells you how to get |
| Home Connect, LG ThinQ and Roborock appliances | The account of the maker. Home Connect also needs an application that you register in its developer portal, and LG ThinQ an access token and the API key from LG's documentation |
| Tasmota and others that speak MQTT | An MQTT broker |
| ESPHome devices | Nothing else |
| Matter devices | IPv6 on your home network; for Matter over Thread also a Thread border router |
| Bluetooth sensors | A Bluetooth adapter in the machine, or an ESPHome device that works as a Bluetooth proxy |
| Cameras | ONVIF or an RTSP stream, switched on in the camera |

If you already have an MQTT broker, Reeve connects to that one. One is enough for all your devices.

## For your phone

- Any current browser, on any phone or computer.
- For the [Android app](phone-app.md), Android 8 or newer.
- At home, the browser needs only the address of the machine. The app and passkeys use a domain name with HTTPS. [Reach
  Reeve from your phone](remote-access.md) shows how to set up both.

## Next

- [Install with Docker](install-docker.md), the shortest way
- [Install on Kubernetes](install-kubernetes.md), if you already have a cluster
- [All requirements in detail](../operations/requirements.md), in the technical docs
