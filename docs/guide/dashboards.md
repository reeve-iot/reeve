# Dashboards

A dashboard is a page that you arrange yourself, for example for the tablet in the kitchen. There's no hurry to build
one, because **Start** already shows your rooms and devices from the first day.

## Start or a dashboard?

| | Start | Dashboard |
|---|---|---|
| Who builds it | Reeve, from your rooms | You |
| What it shows | Rooms, devices and scenes | What you choose, also charts, weather, a map and cameras |
| Good for | Everyday use | A wall tablet, one topic, an overview for yourself |

To change what appears on Start, see [devices and rooms](devices-and-rooms.md#choose-what-people-see-on-start).

## Make your first dashboard

You can use dashboards from both menus. To build or change one, switch to **Advanced**.

1. Open **Dashboard**.
2. If you have none yet, choose **Create a dashboard from my rooms**. Reeve fills it with your rooms, and you change it
   from there. To begin with an empty page, choose the plus sign, enter a name and choose **Create**.
3. Choose **Edit dashboard**.
4. The page consists of boxes. Divide one with **Split vertically** or **Split horizontally** until the layout fits.
5. In an empty box, choose **Add widget** and pick what goes there.
6. Choose **Save**, then **Exit**.

If you have several dashboards, each one is a tab at the top. Drag the tabs into the order you want.

## What you can put on it

| Widget | Shows |
|---|---|
| Device widgets | One device with its controls |
| Room summary | The most important things in one room |
| Scene | A button that runs a scene |
| Camera | The picture of a camera |
| Historical chart | How a value changed over time |
| Utilities | Use and cost of electricity, gas or water, see [energy](energy.md) |
| Helper | A switch or number of your own, see [helpers](scenes-and-helpers.md#helpers) |
| Weather, Clock, Map | What the name says |
| Text, Image, Link | A note for the family, a picture, a way to another page |

More widgets are under **Extensions > Widgets**, on the **Gallery** tab, such as **Light group**, **Covers & blinds**
and **Safety board**. After you install one, you choose which devices it gets, and it can reach only those.

## What the room summary says about safety

The **Safety** tile covers the leak, freeze, smoke, CO, gas and tamper sensors of the room:

| It says | It means |
|---|---|
| All clear | Every safety sensor answers and none has detected anything |
| 1 sensor unavailable | Nothing is detected, but that sensor is offline, has gone quiet or never reported. Check its battery and its plugin |
| Alarm | A sensor has detected something. It stays when that sensor stops answering, until the list of devices is read again |

The card of a single sensor follows the same rule. It says **Unknown** instead of **Dry**, **Clear** or **Closed** when
the sensor does not answer, and keeps showing a leak or gas that was detected. Once the page has read an offline sensor
again, its card is empty or says that there are no readings.

Reeve [warns you](alerts.md) when a smoke, carbon monoxide or gas detector has been unreachable for 10 minutes. A
detector whose battery died can still count as answering, because by default Reeve does not watch how long these have
been quiet: some report only when they alarm. If yours reports several times a day, enter 86400 (one day, in seconds)
as the freshness window on the device's page, and it counts as not answering after a day without a report. A smaller
number also marks it "Not reporting" that much sooner after each report. The dashboard shows that, but Reeve sends no
warning about it. Test detectors by hand as their maker advises.

## Share a dashboard with the household

A new dashboard is yours alone until you share it. Open it, choose **Edit dashboard** and then **Publish**. The others
find it under **Browse shared dashboards** and choose **Pin to my tabs**.

Sharing a dashboard doesn't hand out any rights: everybody sees and controls only the devices they have
[access](people-and-access.md) to. Take turns when you edit a shared one. If two people do it at the same time, the last
save replaces the other one.

## A tablet on the wall

1. Give the tablet an account of its own, so that your administrator rights stay with you. See [people and
   access](people-and-access.md#add-somebody).
2. Share your dashboard, sign in on the tablet with that account and pin the dashboard.
3. Leave the menu in **Basic**, so that nobody changes the layout by accident.

Think for a moment about what the account may control, because everybody who walks past the tablet can do the same. A
lock or an alarm is often better left out.

## Next

- [Scenes and helpers](scenes-and-helpers.md)
- [Energy](energy.md)
