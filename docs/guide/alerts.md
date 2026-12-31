# Alerts

Reeve keeps an eye on itself. When a plugin can't connect, or an automation has lost its sensor, it tells you. This page
shows where you see that and how to get it on your phone.

Alerts are about Reeve itself. For a message about the house, such as "the washing machine is done", build an
[automation](automations.md).

## What Reeve warns about

| Alert about | For example |
|---|---|
| Plugins | Zigbee2MQTT does not start, or the plugin pool (the container your plugins run in) is not connected |
| Automations | The hall light automation uses a sensor you removed, or a schedule was missed because Reeve was off |
| Scenes and dashboards | "Good night" contains a lamp that no longer exists |
| Devices | A smoke or gas detector has been unreachable for 10 minutes, or a device lost a function that an automation uses |
| Connections | A plugin was refused a connection, or a certificate is not trusted |
| Reeve's own work | A job in the background has been failing for more than an hour |

An alert is an **Info**, a **Warning**, an **Error** or **Critical**. Most of them go away by themselves once the
problem is fixed. You see an alert only if your role lets you do something about it, so the rest of the household is left
in peace.

## Where you see them

- **The bell** shows what is new since you last signed in.
- **System > System status** shows everything. Switch the menu to **Advanced** to find it. **Overview** lists what needs
  attention, and **Alerts** has the full list, the solved ones included.

## Deal with an alert

Read the text, then choose **Fix** if the alert offers it: it opens the right page. The menu next to an alert has more:

- **Acknowledge**: you have seen it.
- **Snooze 1 hour**, **1 day** or **7 days**: you will do it at the weekend.
- **Silence forever**: you never want to hear about this one again.

## Get alerts on your phone

These alerts reach your phone through a messaging plugin, and you choose the service. The example here is
[ntfy](https://ntfy.sh), a free app for Android and iPhone.

1. Install the ntfy app on your phone and subscribe to a topic. Invent a name that nobody can guess, for example
   `reeve-k7w2-hx94`. On the public server, anybody who knows the name can read the messages.
2. In Reeve, [install the plugin](plugins.md#install-a-plugin) **ntfy** and add an instance. Enter the same **Topic**
   and leave **Server URL** empty, unless you run your own server.
3. Untick **Forward system alerts**. The next steps do this job better, and with both you would get every alert twice.
4. Save. Reeve sends a silent test message.
5. Open **System > System status > Alerts** and open **Delivery** at the top.
6. Under **Send through**, tick your ntfy instance.
7. Set **Send alerts from** to **Error**. Choose **Warning** if you want to hear about smaller things too.
8. Choose **Save**.

From then on, a new alert is sent once, and again only if it gets worse. Alerts that were already there are not sent. If
ntfy cannot be reached, Reeve keeps trying for 24 hours.

For email, or a webhook to another program, install the plugin **Notifications** and tick it in the same place. For
Discord, install **Discord Webhook**. It sends every warning and error by itself, so you won't find it under
**Delivery**.

## What to watch from outside

A monitor on another machine, such as Uptime Kuma, rounds this off. Let it check the address of the panel, and you'll
also hear about a power cut or a machine that has stopped. It helps with the plugin pool too: ntfy runs in the pool, so
an alert about the pool itself arrives once the pool is back.

Your nightly backup is a scheduled job of the machine, outside Reeve's alerts. Look now and then whether last night's
file is there, and [test it](backup.md#test-it).

To hear about new versions of Reeve, watch the [releases on GitHub](https://github.com/reeve-iot/reeve/releases).

## Next

- [Troubleshooting](troubleshooting.md)
- [Every alert and what to do about it](../reference/alerts.md#alert-kinds), in the technical docs
