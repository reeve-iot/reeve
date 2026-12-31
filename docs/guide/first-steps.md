# First steps

Now that Reeve is running, give it about ten minutes. You'll change the password and switch plugins on, and by the end
your first device will be sitting in its room.

## 1. Sign in

1. Open the panel and sign in as `admin` with the password from the installation.
2. Choose your own password.
3. Answer the short questions: time zone, language, currency, where your home is and the name of a first room. The
   location is optional. It is there for automations that follow the sun or notice who is home, and you can add it later.
4. When it asks how you would like to start, choose **Start empty**. The other choices need plugins, which you turn on
   next.

## 2. Turn plugins on

Plugins connect your devices. They run in a **plugin pool**, a container of their own next to Reeve, so Reeve itself
keeps running if a plugin crashes. You create the pool once.

1. At the bottom of the menu, switch from **Basic** to **Advanced**. Basic shows what a household needs every day,
   Advanced shows everything.
2. Open **Extensions > Plugins** and go to the **Pools** tab.
3. Choose **Deploy pool** and give it any name, for example `Main`. Open **Advanced settings** and set **Python** to
   **Recommended**, because some plugins, such as Philips Hue and Shelly, [need it](plugins.md#plugins-that-need-python).
   Keep the other settings. Choose **Review deployment**, then **Deploy the pool**.
4. Wait until it shows **Connected**. This takes up to a minute.
5. Choose **Make default**.

## 3. Look around in a demo home

If you'd like to see Reeve with something in it before you connect your own devices, open **System > Home settings** and
choose **Seed demo content**. You get nine rooms with simulated lights, sensors, scenes and automations to play with.

The demo home uses a plugin from the marketplace, and that list fills in the first few minutes after the start. If Reeve
says that the index does not list the plugin, the list is still loading: try again a little later.

The demo home has a meter, **Demo house meter**, that counts as the whole supply. To remove the demo again, delete this
meter first, under **Energy > Utility meters** in the Advanced view, and then the demo plugin.

## 4. Add your first device

Zigbee2MQTT is the example here. Every plugin works the same way.

1. Open **Extensions > Plugins** and go to the **Marketplace** tab. It fills within a few minutes of the first start.
2. Find **Zigbee2MQTT** and choose **Install**. Reeve shows what the plugin wants to be allowed to do. Read it, then
   confirm.
3. Go to the **Installed** tab, then **Available plugins**, and choose **Add instance** on the plugin. An instance is one
   configured use of a plugin. Enter the address your MQTT broker has on your network, for example `192.168.1.20`. The
   plugin runs in a container, so `localhost` would not find the broker.
4. Your devices appear under **Home control > Logical devices**. Open one, choose **More actions**, then **Change
   room**, and it shows up in that room on the **Start** page.

## Next

- [Devices and rooms](devices-and-rooms.md)
- [Your first automation](automations.md)
- [Give the rest of the household an account](people-and-access.md)
