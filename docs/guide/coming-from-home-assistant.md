# Coming from Home Assistant

You know how a smart home works, so you will find your way quickly. This page shows how to bring your devices to Reeve, and
what the things you know are called here.

## Bring your devices

[Install Reeve](install-docker.md), take the [first steps](first-steps.md), then connect what you have:

- **Zigbee2MQTT.** Install the **Zigbee2MQTT** plugin and enter the address of the broker you already have. Your devices
  appear by themselves. Nothing has to be paired again.
- **ESPHome.** Install the **ESPHome** plugin. Your devices keep their firmware.
- **Tasmota, Shelly and others** that announce themselves over MQTT. Install the **Home Assistant MQTT Discovery** plugin.
- **Matter.** Install the **Matter** plugin.

You build automations and dashboards again in Reeve. There is no importer. While you move, switch an automation off in the
old place before you switch it on in the new one. Otherwise both react and the light flickers.

## Bring devices over MQTT

A device that has no plugin of its own can reach Reeve through MQTT. If Home Assistant already controls it, let Home
Assistant announce it:

1. In Home Assistant, install [MQTT Discovery Statestream](https://github.com/RogerSelwyn/mqtt_discoverystream_ha), a
   community integration.
2. In its settings, set `discovery_topic` to a name of its own, for example `reeve`, and `publish_attributes` to `true`.
   Set the topic of `local_status` to `homeassistant`.
3. In Reeve, install **Home Assistant MQTT Discovery**, add an instance and enter the same name, `reeve`, as the discovery
   prefix.

## The words

| In Home Assistant | In Reeve | Good to know |
|---|---|---|
| Integration | Plugin | Installed from the marketplace in the panel. Runs apart from Reeve itself |
| Config entry | Plugin instance | One configured use of a plugin, such as one broker |
| Add-on | A container of your own | Run Zigbee2MQTT or Mosquitto in Docker, next to Reeve |
| Device with many entities | Device | One lamp is one device with all its functions |
| Area | Room | |
| Automation | Automation | It says when to start, and names the workflow that then runs |
| Script, or the actions of an automation | Workflow | You draw it with blocks and lines. Several automations can use the same one |
| Scene | Scene | |
| Helper | Helper | |
| Blueprint | Blueprint | A ready-made workflow. The format is Reeve's own |
| Template (Jinja) | Expression | A small language for values, in the fields of a block |
| Dashboard and cards | Dashboard and widgets | Built in the panel |
| Recorder | History | Kept in the database |
| Person and user | User | Permissions go down to one device and one time of day |
| Companion app | Reeve app | Android only |

## Next

- [First steps](first-steps.md)
- [Your first automation](automations.md)
- [Words used in Reeve](words.md)
