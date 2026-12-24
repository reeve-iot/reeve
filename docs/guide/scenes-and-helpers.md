# Scenes, helpers and blueprints

Once your devices are in, you'll soon tire of switching them one by one, and a scene sets several at once. You'll also
find helpers here, which are your own switches and numbers, and blueprints, workflows that somebody has already drawn.

## Scenes

"Movie night" dims the living room, turns off the hall and closes the blinds with one tap. The easiest way to make a
scene is to set the room as you like it and let Reeve write it down.

1. Set the lights and blinds the way you want them.
2. Open **Scenes** and choose **New scene**.
3. Give it a name and an icon.
4. Choose **Capture**, tick the devices that belong to the scene, and choose **Capture state**.
5. Look through the list. Remove what does not belong, or use **Add action** to add a device by hand.
6. Choose **Create scene**.

To run it, choose **Activate** on the scene. You also find it on **Start** and in the [phone app](phone-app.md), and you
can put it on a [dashboard](dashboards.md). In a workflow, use the **Activate Scene** block.

When the film is over, a second scene such as "Lights normal" brings the room back. And if one lamp happens to be
unplugged, the scene still sets everything else and tells you which device didn't answer.

A scene can also be run by somebody who may not control its devices directly, for example a child or a guest. Switch on
**Bypass executor permissions** for that, but leave it off for scenes that open a door.

## Helpers

A helper is a value of your own. Use one when your automations should know something that no sensor can measure: that
you're on holiday, that guests are staying, or how warm you like it at night.

Here is a holiday switch:

1. Switch the menu to **Advanced**, open **Automations** and go to the **Helpers** tab.
2. Choose **Create helper**.
3. As the type choose **Boolean**, which means on or off.
4. As **Name (slug)** enter `holiday`. Use small letters, digits and underscores, and choose it with care: this name is
   permanent.
5. As **Display name** enter `Holiday`, and save.

Then put the switch where the household can reach it: add the **Helper · Boolean** widget to a
[dashboard](dashboards.md).

To make an [automation](automations.md) react to it, add a **State Change Trigger** and set **Observe** to **Helper**.
With **Run only when all of them hold at the same time**, the switch becomes a condition: every evening at sunset, but
only while Holiday is on.

| Type | For example |
|---|---|
| Boolean | Guests are here |
| Number | The temperature you want at night |
| Counter | Feeds of the baby today, one tap each |
| DateTime | When you last changed the water filter |
| ExpressionDerived | A value that Reeve calculates from others, such as the average of two sensors |

The last one needs a small formula. The [expression reference](../reference/expressions.md) in the technical docs
explains how to write it.

## Blueprints

A blueprint is a ready-made workflow. You choose your devices, and Reeve draws the rest.

1. Switch the menu to **Advanced** and open **Extensions > Blueprints**.
2. On the **Marketplace** tab, choose a blueprint and open **View details**.
3. Choose **Install**, give the workflow a name and pick your devices.
4. Choose **Go to workflow** to see the result.

The blueprint takes care of what happens. To say when, create an [automation](automations.md) that runs your new
workflow.

The marketplace has seven blueprints from the Reeve project, such as **Turn a light on** and **Set thermostat
temperature**. They're small, which makes them a good way to see how a workflow is built.

## Next

- [Dashboards](dashboards.md): put scenes and helpers on a page
- [Helpers in detail](../reference/helpers.md) and [blueprints in detail](../reference/blueprints.md), in the technical
  docs
