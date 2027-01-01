# Troubleshooting

Find your problem by what you see. The commands are for Docker and run in the folder `reeve/deploy`. Menu paths need the
**Advanced** menu, which you switch on at the bottom of the menu.

Two places answer most questions:

- **System > System status** in the panel lists what Reeve itself has noticed.
- `docker compose ps` shows whether the containers run, and `docker compose logs --tail 50 backend` shows why not.

## The panel does not open right after installation

1. Give it a moment. The first start can take up to five minutes on a slow machine.
2. Run `docker compose ps`. All three containers should be `healthy`.
3. If the backend is not, or restarts again and again, run `docker compose logs --tail 50 backend` and find the last
   line that begins with `[start]`. It names the problem.
4. A message about the CPU means that the processor is too old for Reeve. See [what you need](what-you-need.md).

## The panel opens on the server but not on my phone

Reeve answers only on its own machine until you allow more. Set `FRONTEND_BIND` as described in [reach Reeve from your
phone](remote-access.md#a-browser-at-home). If it is set, check the machine's firewall.

## The Android app does not connect

The app needs an address that starts with `https://`. An address such as `http://192.168.1.20:5173` works only in a
browser. Set up [HTTPS with a reverse proxy](remote-access.md#https-with-a-reverse-proxy).

With a certificate you made yourself, install its root certificate on the phone.

## I cannot install plugins, or the marketplace is empty

- **Empty marketplace.** It fills a few minutes after the first start, and Reeve needs internet access for it.
- **Install is greyed out.** Plugins need a pool first, the container that they run in. Open **Extensions > Plugins >
  Pools**, deploy a pool as in the [first steps](first-steps.md#2-turn-plugins-on), wait for **Connected** and choose
  **Make default**.

## The plugin pool does not connect

1. Open **Extensions > Plugins > Pools**. Choose **Start**, or **Stop** and then **Start**.
2. If that does not help, open the pool by its name. The page shows the reason and the log.
3. If Reeve cannot reach Docker, run `./scripts/setup.sh` and then `docker compose up -d`.

## Zigbee2MQTT or another MQTT plugin does not connect

1. Check the broker's address in the instance. It must be the address on your network, such as `192.168.1.20`.
   `localhost` means the plugin's own container.
2. Check the user name and password.
3. Check that the broker accepts connections from other machines. A fresh Mosquitto accepts only its own.

## My device is not found

- **ESPHome, Chromecast and others that are found over the network.** Enter the device's address in the settings of
  the plugin instance, and Reeve connects to it directly. With Docker this is the usual way, because the announcements of
  such devices stay on your home network, outside the containers.
- **It is found but not in the list.** Open **Home control > Logical devices > Discovered** and switch from **Matched**
  to **All**.
- **It is in the device list but not on the Start page.** Start leaves out hubs, routers and devices it does not
  recognise.

## A device does not react

1. Look at the device in Reeve. If it is offline, check the plugin first, under **Extensions > Plugins > Installed**.
2. If the plugin is not **Healthy**, open the menu on the instance and choose **Reload**.
3. Try the device in Zigbee2MQTT or its own app. If it does not react there either, look at the device itself: its
   battery, its power or how far it is from the nearest Zigbee device.

## An automation does not run

1. Look at **System > System status > Automations & devices**. Reeve lists automations that it put on hold or that can
   never start.
2. Check that the automation is switched on and not on hold, and that its workflow is published. A draft never runs.
3. If it starts at sunrise or sunset, set the location of your home in **System > Home settings**.
4. If it runs at the wrong hour, check **Time zone** on the same page.
5. Open its history. If it ran, you see which step failed.

## "Too many failed sign-in attempts from this address"

Five wrong passwords came from your address. Wait 15 minutes. If the whole household is blocked at once, Reeve sees
everybody under the address of your reverse proxy. Set `FORWARDEDHEADERS__FORWARDLIMIT` as described in [HTTPS with a
reverse proxy](remote-access.md#https-with-a-reverse-proxy).

## Passkeys do not work

They need HTTPS and the right name in `.env`. Check that the two `AUTHENTICATION__WEBAUTHN__` lines match the address in
your browser exactly.

## Somebody forgot their password

An administrator sets a new one under **Access > Users & roles**. The first account, `admin`, is protected, so other
people cannot change it. If its password is lost, delete it in the database:

```bash
docker compose exec timescaledb psql -U reeve -d reeve -c \
  'DELETE FROM auth.local_credentials WHERE "UserId" IN (SELECT "Id" FROM auth.users WHERE "IsBuiltInAdministrator");'
docker compose restart backend
cat secrets/bootstrap-admin-password
```

Then sign in as `admin` with the password that the last command shows.

## Still stuck?

The [technical troubleshooting page](../operations/troubleshooting.md) has many more symptoms. You can also open an
[issue on GitHub](https://github.com/reeve-iot/reeve/issues). Remove addresses and names from the log first.
