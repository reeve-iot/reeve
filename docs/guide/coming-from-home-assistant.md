# Coming from Home Assistant

You already know how a smart home works, so you'll find your way quickly. This page shows how to bring your devices to
Reeve, and what the things you know are called here.

## Bring your devices

[Install Reeve](install-docker.md), take the [first steps](first-steps.md), then connect what you have:

- **Zigbee2MQTT.** Install the **Zigbee2MQTT** plugin and enter the address of the broker you already have. Your devices
  appear by themselves and stay paired as they are.
- **ZHA.** The **Zigbee (ZHA)** plugin runs a Zigbee stick with a Silicon Labs or Texas Instruments chip, without MQTT.
  It starts a network of its own, so you pair your devices again. The [page of the plugin](https://github.com/reeve-iot/reeve-plugin-zha/blob/main/docs/operations/README.md#the-network-key)
  says what to do with a stick that already runs a network.
- **ESPHome.** Install the **ESPHome** plugin. Your devices keep their firmware.
- **Philips Hue, Shelly, Sonoff, TP-Link Kasa and Tapo, Tuya, Meross, Broadlink, WLED, WiZ, BleBox, HomeWizard,
  FRITZ!Box, Synology.** Each has a plugin of its own that talks to the device over your home network. [What you
  need](what-you-need.md#for-your-devices) says which of them ask for a key or an account.
- **TVs, speakers and receivers.** Android TV, Apple TV, LG, Samsung, Google Cast, Sonos, and Denon and Marantz have
  plugins too.
- **HomeKit accessories on Wi-Fi or Ethernet.** Install the **HomeKit Device** plugin, and remove the accessory from its
  other controller first, because it accepts one pairing. You need its setup code.
- **Appliances and vacuums.** **Home Connect**, **LG ThinQ** and **Roborock** use the account you already have with the
  maker.
- **Tasmota and others** that announce themselves over MQTT. Install the **Home Assistant MQTT Discovery** plugin.
- **Cameras and Frigate.** Add each camera with the **ONVIF Camera** or the **RTSP Camera** plugin. Reolink and UniFi
  Protect have plugins of their own. If you run Frigate, the **Frigate detections** plugin brings what it recognises to
  that camera. [Cameras](cameras.md) shows the steps for RTSP and Frigate.
- **Midea air conditioners and a UPS on a NUT server.** Install the **Midea Air Conditioner** or the **NUT UPS** plugin.
  Both talk to the device over your home network.
- **Matter.** Install the **Matter** plugin, then [add the devices with the Android
  app](phone-app.md#add-a-new-device-from-the-phone).

You draw your [automations](automations.md) and put your [dashboards](dashboards.md) together in Reeve, and there's no
hurry: both systems can share the same broker while you move, one room at a time. Switch an automation off in the old
place before you switch it on in the new one, so that only one of them reacts and the light doesn't flicker.

## Bring devices over MQTT

MQTT is a way in for many other devices. If Home Assistant already controls a device, let it announce the device to
Reeve:

1. In Home Assistant, install [MQTT Discovery Statestream](https://github.com/RogerSelwyn/mqtt_discoverystream_ha), a
   community integration.
2. In its settings, set `discovery_topic` to a name of its own, for example `reeve`, and `publish_attributes` to `true`.
   Set the topic of `local_status` to `homeassistant`.
3. In Reeve, install **Home Assistant MQTT Discovery**, add an instance and enter the same name, `reeve`, as the discovery
   prefix.

## The words

| In Home Assistant | In Reeve | Good to know |
|---|---|---|
| Integration | Plugin | Installed from the marketplace in the panel, and runs in a container apart from Reeve itself |
| Config entry | Plugin instance | One configured use of a plugin, such as one broker |
| Add-on | A container of your own | Run Zigbee2MQTT or Mosquitto in Docker, next to Reeve |
| Device with many entities | Device | One lamp is one device with all its functions |
| Area | Room | One room for each device |
| Automation | Automation | It says when to start, and names the workflow that then runs |
| Script, or the actions of an automation | Workflow | You draw it with blocks and lines. Several automations can use the same one |
| Scene | Scene | Set the room as you like it, and Reeve captures it |
| Helper | Helper | A switch, a number, a counter, a date or a calculated value |
| Blueprint | Blueprint | A ready-made workflow in Reeve's own format. You fill in your devices |
| Template (Jinja) | Expression | A small language for values, in the fields of a block |
| Dashboard and cards | Dashboard and widgets | Built in the panel |
| Recorder | History | Kept in the database |
| Person and user | User | Permissions go down to one device and one time of day |
| Companion app | Reeve app | For Android 8 or newer. On an iPhone, open Reeve in the browser |

## Next

- [First steps](first-steps.md)
- [Your first automation](automations.md)
- [Words used in Reeve](words.md)
