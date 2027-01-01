# Automations

An automation does something for you when something happens. This page builds two: the porch light comes on at sunset, and
the hall light comes on when somebody walks in and goes off five minutes later.

In Reeve an automation has two parts:

- **Triggers** say when it starts: a motion sensor, a time, sunset, a button.
- The **workflow** says what happens. You draw it with blocks and lines. For simple cases a wizard does it for you.

To build automations, switch from **Basic** to **Advanced** at the bottom of the menu. In Basic you can switch them on
and off.

## One thing happens, one device reacts

For "when this, do that" you don't need to draw anything. A wizard takes you through it in three short steps. Here is the
porch light at sunset.

Reeve works out when the sun sets where you live from the location you gave it during setup. If you skipped that
question, open **System > Home settings** and fill in **Latitude** and **Longitude** first.

1. Open **Automations** and choose **New automation > Simple (wizard)**.
2. **General**: call it `Porch light on`.
3. **When (trigger)**: as **Trigger type** choose **Sunrise / Sunset**, and as **Sun event** choose **Sunset**.
4. **Then (action)**: choose the porch light, the capability **Is on** (a capability is one thing a device can do or
   measure), and the value **On**.
5. Choose **Finish**.

Do the same again for `Porch light off`, with **Sunrise** and **Off**.

## Several steps in a row

The hall light has to come on, wait, and go off. That is a workflow, and you draw it.

### Draw what happens

1. Open **Home control > Workflows**, choose **New workflow**, call it `Hall light for five minutes` and choose
   **Create**. The drawing area opens.
2. From the **Block Palette** on the left, add three blocks with a click each: **Set Property** (in the group
   **Devices**), **Wait For Duration** (in **Control Flow**) and another **Set Property**. The red bar below the
   drawing area counts what is still to do, and a click on it opens the list. The count goes down with every step, and
   the bar is gone at the end.
3. Connect them in this order: drag a line from **Workflow Input** to the first **Set Property**, from there to
   **Wait For Duration**, and from there to the second **Set Property**. Lines go from a circle on the right side of a
   block to a circle on the left side of the next one. A window called **Map Variables** opens each time. Choose
   **Cancel** for now: the line stays.
4. Click the first **Set Property**. As **Target (device)** choose the hall light, as **Target (property)** choose
   **Is on**.
5. In the same panel, as **Value**, choose **On**.
6. Click **Wait For Duration** and enter `300000` as **Duration (ms)**. That is five minutes in milliseconds.
7. Set up the second **Set Property** like the first, but as **Value** choose **Off**.
8. Open **Workflow parameters**, the cog in the toolbar, and go to the **Concurrency** tab. Set **Mode** to **Restart**
   and choose **Done**. If somebody walks through again, the five minutes start over. With the standard setting,
   **Single**, new motion is ignored while the light is on.
9. Choose **Save and publish workflow**, the first button in the toolbar.

You can name a block: click it and fill in **Block name**, for example `Hall light off`. The name then stands on the
block and shows when you open a run to see how each block went, which helps when a workflow has several blocks of one
kind.

> **Note:** An automation always runs the version you published last. You can save a draft at any time, and the house
> carries on as before until you publish it.

### Say when it starts

1. Open **Automations** and choose **New automation > Advanced (form)**.
2. Call it `Hall light` and choose the **Workflow** you just made.
3. Choose **Add trigger** and the type **State Change Trigger**. Pick the motion sensor, the capability **Motion
   detected**, and **True** as **To state**.
4. Choose **Create automation**.

Walk through the hall. The light comes on, and goes off five minutes later. Reeve counts from the moment the sensor
reports new motion, so if you tend to linger there, set a longer time.

## Only when it is dark

Add a second trigger to the hall light and select **Run only when all of them hold at the same time**. What to choose
depends on your sensor:

- **The sensor measures brightness.** Add a **State Change Trigger** with the same sensor and the capability
  **Illuminance**. Set **Comparison** to **is below (<)** and the value to `10`, then adjust it.
- **The sensor reports motion only.** Let the porch light from the first example tell you, since it's on from sunset to
  sunrise: add a **State Change Trigger** with the porch light, **Is on** and **True**.

## See whether it ran

The history button on an automation lists its runs. Open one to see how each block went, and which one failed if any did.

If an automation stays quiet, check that it is switched on, that it is not on hold and that the workflow is published.
A hold names what to repair, and the automation starts by itself afterwards. The owner of the automation needs access
to the device too, because an automation can do only what the person who owns it can do.

## Next

- [Scenes and helpers](scenes-and-helpers.md): several devices at once, and switches of your own
- [Every trigger and block](../reference/automation-and-workflows.md), in the technical docs
