# Words used in Reeve

The words you meet in the panel and in this guide, from A to Z. If you know a thing by its Home Assistant name, you'll
find that here too.

**Advanced and Basic**: the two menus of the panel. You switch between them at the bottom of the menu. Basic holds what a
household needs every day, Advanced shows everything.

**Alert**: something Reeve wants you to look at, such as a plugin that does not start. See [alerts](alerts.md).

**Automation**: says when something happens, such as "motion in the hall" or "every day at 7:00", and which workflow
then runs. See [automations](automations.md).

**Backend**: the main part of Reeve. It knows your devices, runs automations and checks who may do what.

**Blueprint**: a ready-made workflow. You only fill in your own devices. See [scenes and helpers](scenes-and-helpers.md).

**Device**: one real thing in your home. If two plugins report the same lamp, Reeve can show it as one device.

**Expression**: a small formula in a field of an automation, for example "temperature minus 2". In Home Assistant:
template.

**Frontend**: the web page you see in the browser, also called the panel.

**Helper**: a value of your own that automations can read and change, such as a "guests are here" switch.

**Matter bridge**: the part that shows Reeve's devices to Apple Home, Google Home, Alexa and Home Assistant. See
[Apple, Google and Alexa](apple-google-alexa.md).

**Media plane**: a helper container that fetches the live picture of a camera and passes it on to everybody who watches.
See [cameras](cameras.md).

**Permission**: something an account or a plugin is allowed to do.

**Plugin**: connects Reeve to a kind of device or a service. In Home Assistant: integration. See [plugins](plugins.md).

**Plugin instance**: one configured use of a plugin, for example Zigbee2MQTT with the broker on the ground floor.

**Plugin pool**: the container that your plugins run in, apart from the rest of Reeve. You create one in the
[first steps](first-steps.md), and one is enough for most homes.

**Replica**: one running copy of Reeve or of a plugin pool. With several copies on several machines, your home keeps
running when one fails. See [several machines](several-machines.md).

**Role**: a set of permissions with a name, given to a person. See [people and access](people-and-access.md).

**Room**: where a device is. In Home Assistant: area.

**Scene**: several devices set to chosen states at once, such as "Movie night". See [scenes and
helpers](scenes-and-helpers.md).

**Trigger**: what starts an automation: a change of a device, a time, sunset, somebody coming home.

**Workflow**: what happens when an automation starts, drawn as blocks with lines between them. In Home Assistant: the
actions of an automation, or a script. See [automations](automations.md).
