# First steps

Reeve is running. In about ten minutes you will have your own account, plugins switched on and your first device in a
room.

## 1. Sign in

1. Open the panel and sign in as `admin` with the password from the installation.
2. Choose your own password.
3. Answer the short questions: time zone, language, currency, where your home is and the name of a first room. Reeve needs
   the location only to know when the sun rises and sets, and who is home.
4. When it asks how you would like to start, choose **Start empty**. The other choices need plugins, which you turn on
   next.

## 2. Turn plugins on

Plugins connect your devices. They run in a **plugin pool**, a container of their own next to Reeve. If a plugin breaks,
Reeve itself keeps running. You create the pool once.

1. At the bottom of the menu, switch from **Basic** to **Advanced**. Basic shows what a household needs every day,
   Advanced shows everything.
2. Open **Extensions > Plugins** and go to the **Pools** tab.
3. Choose **Deploy pool**. Give it any id and name, for example `main` and `Main`, and keep the other settings. Choose
   **Review deployment**, then **Deploy the pool**.
4. Wait until it shows **Connected**. This takes up to a minute.
5. Choose **Make default**.

## 3. Look around in a demo home

This step is optional. If you want to see Reeve with something in it before you connect your own devices, open
**System > Home settings** and choose **Seed demo content**. You get nine rooms with simulated lights, sensors, scenes and
automations to play with. If Reeve answers that the index does not list the plugin, wait a few minutes and try again: after
the first start it is still loading the list of plugins.

## 4. Add your first device

Zigbee2MQTT is the example here. Every plugin works the same way.

1. Open **Extensions > Plugins** and go to the **Marketplace** tab. After the first start it takes a few minutes to fill.
2. Find **Zigbee2MQTT** and choose **Install**. Reeve shows what the plugin wants to be allowed to do. Read it, then
   confirm.
3. Go to the **Installed** tab, then **Available plugins**, and choose **Add instance** on the plugin. Enter the address
   of your MQTT broker. Use its address on your network, for example `192.168.1.20`. `localhost` does not work, because
   the plugin runs in a container.
4. Your devices appear under **Home control > Logical devices**. Open one, choose **More actions**, then **Change
   room**, and it shows up in that room on the **Start** page.

## Next

- [Devices and rooms](devices-and-rooms.md)
- [Your first automation](automations.md)
- [Give the rest of the household an account](people-and-access.md)
