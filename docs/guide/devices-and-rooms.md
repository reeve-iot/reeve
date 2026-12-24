# Devices and rooms

Devices appear by themselves once a [plugin](plugins.md) is connected. What's left for you is to put them in rooms and
give them names you'll recognise. And if the same lamp turns up twice, you can merge the two.

Most of this is in the full menu, so switch from **Basic** to **Advanced** at the bottom of the menu first.

## Create your rooms

1. Open **Home control > Household**.
2. Enter a **Room name**, for example `Hall`, and choose **Add room**.
3. Repeat for the other rooms. You can rename and reorder them on the same page.

If you delete a room, its devices stay. They just have no room until you give them a new one.

## Put a device in a room and name it

1. Open **Home control > Logical devices** and choose the device.
2. Open **More actions**, then **Change room**, and pick the room.
3. In the same menu, choose **Rename** and give it a name that everybody in the house understands, such as `Hall lamp`.

Until you rename a device, it carries the name that the plugin reports. Once you've given it your own name, that name
stays, whatever the plugin reports later.

## Two lists: logical and physical devices

A **physical device** is what one plugin sees. A **logical device** is the thing in your home, and it is what you use in
rooms, scenes and automations. For most devices the two are the same.

They differ when two plugins report the same thing, for example a plug that arrives through Zigbee2MQTT and also through
Matter. Reeve shows it twice until you merge the two.

## Merge a device that shows up twice

Reeve looks for likely pairs and leaves the decision to you.

1. Open **Home control > Logical devices** and go to the **Merge suggestions** tab.
2. Find the pair. Choose **Merge into this one** on the device you want to keep, or **Dismiss** if they are different
   things.

If there is no suggestion, open the device you want to keep, go to its **Sources** tab and choose **Merge with another
device**. Both have to be of the same type.

After that you have one device with two connections, and if one of them fails, Reeve uses the other.

> **Note:** A merge cannot be undone, so decide first which of the two to keep. It's best to keep the one you've already
> set up, because the other one disappears together with its history and the access rights you set on it. If a workflow
> used that other device, open it and publish it again.

If you merged the wrong two, choose **Detach** on the **Sources** tab. The connection becomes a new device, but the old
history and settings do not come back.

## Choose what people see on Start

**Start** is the first page of the Basic menu. Reeve fills it with your rooms and their devices, and you can change how
each device looks there:

1. Open the device and go to the **Settings** tab.
2. Under **Basic tile**, set what you need:
   - **Show on Start**: **Hidden** removes things nobody has to see.
   - **Shows as**: a switch or a plug that feeds a lamp can appear as a light.
   - **Quick action**: what the button on the tile does.
3. Choose **Save**. The change applies to the whole household.

If a room shows a strange temperature, a boiler or an outdoor sensor may be part of the average. On its **Settings**
tab, switch on **Do not include in the average temperature**.

## When a device does not answer

| It says | It means |
|---|---|
| Online | Everything is fine |
| Not reporting | A sensor has been silent for more than 30 minutes. Often normal for a door sensor, otherwise check the battery |
| Offline | The plugin can't reach the device. Check its power, then the plugin |

**More actions > Remove device** deletes a device for good. If it is still paired with the plugin, it can come back, so
remove it there first, for example in Zigbee2MQTT.

## Devices that Reeve found by itself

The **Discovered** tab lists things on your network that are still waiting for a plugin, so it's a good hint about which
one to add next. Don't worry if the list is empty. Plenty of devices never announce themselves on the network.

## Next

- [Your first automation](automations.md)
- [Scenes and helpers](scenes-and-helpers.md)
- [Devices in detail](../reference/devices.md), in the technical docs
