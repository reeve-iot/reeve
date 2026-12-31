# Energy

See what the house uses at this moment, which devices use the most, and what it costs. If you have plugs that measure
power, you already have the first part.

## What you get without setup

Open **Energy**. You see **Current draw**, **Used today** and **Top consumers**. The numbers come from every device that
reports power or energy, such as measuring plugs. A sentence under the numbers says what was added up.

To see the whole house, connect a sensor at the main meter or in the fuse box, for example through ESPHome or
Zigbee2MQTT.

## Add your main meter

A meter in Reeve gives a name and a purpose to one reading of a device.

1. Switch the menu to **Advanced** and open **Energy > Utility meters**.
2. Choose **Add meter** and call it, for example, `Whole house`.
3. As **Utility type** choose **Electricity**. Gas, water, heat and sewage work the same way.
4. Choose the device and, as **Source property**, the reading that keeps counting up, usually in kWh.
5. Check the unit.
6. Turn on **Measures the whole supply**, which only an electricity meter has, and save.

The mark tells Reeve that this meter already counts everything behind it. **Energy**, the Start page, the Utilities
widget and the Android app then show what this meter reads. A garage or another building with a supply of its own gets
a meter with the same mark, and the two are added up.

While no meter is marked, Reeve adds up every device that measures electricity and calls the result approximate. A main
meter that is not marked is then counted on top of the plugs it already includes.

Do not mark a meter that measures only one device, such as the washing machine: the home would show that device alone.

## Put the plugs behind it

If the washing machine has a measuring plug, the main meter counts its electricity as well. Tell Reeve which is behind
which:

1. Add a meter for the plug.
2. As **Parent meter** choose `Whole house`, and save.

Reeve then knows the total and the share of the washing machine. Whatever is left over comes from everything without a
meter of its own. When the main meter gives no reading, the meters behind it are counted instead, and Reeve says that
the result is incomplete.

## See what it costs

A tariff plan turns kilowatt-hours into money. This example has a price for each kWh and a monthly fee.

1. Open **Energy > Tariff plans** and choose **Create plan**. Enter a name, **Electricity**, your currency and the day
   on which your billing month starts. As calculation mode, keep **Simple components**.
2. On the **Variables** tab, choose **Add variable** twice:

   | Name | Kind | What to enter |
   |---|---|---|
   | `usage` | **Measured usage** | The meter `Whole house` |
   | `price` | **Fixed value** | The price of one kWh with tax, for example `0.30` |

3. On the **Configuration** tab, choose **Add component** and the type **Per unit used**. Pick `usage` and `price`.
4. Add another component of the type **Fixed per month** for the fee.
5. Go to **Preview & test**, choose a period and then **Calculate from recorded usage**. Compare the result with one of
   your bills.

### A cheaper price at night

Make `price` a **Time-of-day value** instead of a fixed one. Choose **Manage rules**, then **Add rule**, and enter the
days, the hours and the price. Day 1 is Sunday. The variable's **Default value** counts in all other hours. When two
rules cover the same hour, the one with the higher priority counts. In the plan, use the component **Per unit used, by
time of day**.

## Put it on a dashboard

Add the **Utilities** widget to a [dashboard](dashboards.md). Choose your **Tariff plan** and, as **Display mode**,
whether you want to see use, cost or both. It can also compare with the last period and estimate where this one will
end.

## Next

- [Dashboards](dashboards.md)
- [Meters and tariffs in detail](../reference/utility-resources.md), in the technical docs
