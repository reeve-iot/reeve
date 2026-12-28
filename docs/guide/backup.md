# Backup and restore

Reeve fits into the backup you already have. Its data is in a PostgreSQL database, and it comes with scripts that save
the database to an ordinary file, check that file and restore it. Your usual tool, such as restic or a NAS job, takes it
from there.

This page sets up a nightly backup and tests it, which takes about ten minutes. Do it as soon as your home runs on Reeve.

## What to back up

| What | Where | Why |
|---|---|---|
| The database | Made by the script below | Everything you see in the panel: devices, rooms, automations, people, history, and the installed plugins with their settings |
| `.env` | `reeve/deploy/.env` | Your settings, such as the address |
| The secrets directory | `reeve/deploy/secrets/` | The passwords that Reeve made during installation |
| Plugin data on disk | Docker volumes whose name starts with `reeve-` | Pairings of Matter and Bluetooth devices and the device list of **Zigbee (ZHA)**, if you use those plugins or the Matter bridge |

With **Zigbee (ZHA)**, also keep a copy of the network key you entered. The network itself is in the stick.

Zigbee2MQTT and your MQTT broker are programs of their own. Back up their folders too, so that you don't have to pair
your Zigbee devices again.

The database also holds the key that protects the passwords stored in it, for example the one for your MQTT broker. So
whoever has the backup can read them. Keep it as safe as the passwords themselves.

## Back up with Docker

Run this in the folder `reeve/deploy`:

```bash
./scripts/backup-db.sh
tar czf backups/settings.tar.gz .env secrets
```

The first command writes a file such as `backups/reeve-20261223-030000.sql.gz`. Reeve keeps running meanwhile. The
second one packs the settings and passwords.

If you use Matter, Bluetooth or **Zigbee (ZHA)**, save their volumes as well:

```bash
for v in $(docker volume ls -q --filter name=reeve-); do
  docker run --rm -v "$v:/data:ro" -v "$PWD/backups:/backup" busybox:1.38.0 \
    tar czf "/backup/$v.tar.gz" -C /data .
done
```

Copy the folder `backups` to another machine. A backup on the same disk is lost together with that disk.

## Every night

Open the list of scheduled jobs with `crontab -e` and add this line. Change the path if Reeve is somewhere else:

```text
0 3 * * * cd ~/reeve/deploy && ./scripts/backup-db.sh && find backups -name '*.sql.gz' -mtime +14 -delete
```

It makes a backup at three in the morning and deletes those older than two weeks. Let the tool that backs up your other
things copy the folder to another machine afterwards.

## Test it

Try the backup once while everything is fine. This command restores the file into a temporary database, looks inside and
deletes that database again. Your running Reeve is not touched:

```bash
./scripts/verify-backup.sh --input backups/reeve-20261223-030000.sql.gz
```

It should end with **VERIFICATION PASSED**. Do this once now, and then every month or so.

## Restore on the same machine

This replaces everything in Reeve with the state of the backup.

```bash
docker compose stop backend
./scripts/restore-db.sh --input backups/reeve-20261223-030000.sql.gz
docker compose up -d --wait
```

Then open **Extensions > Plugins > Pools** (switch the menu to **Advanced** to find it) and choose **Stop** and then
**Start** on each plugin pool, the container that your plugins run in. It has to connect again after a restore.

## Restore on a new machine

The same steps move Reeve to new hardware.

1. Install Docker and get the **same version** of Reeve that made the backup:

   ```bash
   git clone --depth 1 --branch v1.7.4 https://github.com/reeve-iot/reeve.git
   cd reeve/deploy
   ```

2. Copy your folder `backups` into `reeve/deploy` and unpack the settings:

   ```bash
   tar xzf backups/settings.tar.gz
   ```

3. Open `.env`, delete the lines that start with `DOCKER_GID` and `DOCKER_SOCKET`, and correct `FRONTEND_BIND` if the
   address is different. The first two describe the old machine, and the next command writes them again.
4. Prepare the machine and start only the database:

   ```bash
   ./scripts/setup.sh
   docker compose up -d --wait timescaledb
   ```

5. Restore and start Reeve:

   ```bash
   ./scripts/restore-db.sh --input backups/reeve-20261223-030000.sql.gz
   docker compose up -d --wait
   ```

6. Sign in with your usual password and switch a lamp on.

If you lost the settings file, leave out steps 2 and 3. `setup.sh` then makes new passwords for the database, and your
people still sign in with their own. Passkeys work only under the same domain name as before.

Volumes with pairings need extra care on a new machine. See [backup and
restore](../operations/backup-and-restore.md#fabric-and-credential-volumes) in the technical docs before you start the
plugins that use them.

## On Kubernetes

The scripts on this page are for Docker. On Kubernetes, add Reeve to the backup you have for the cluster: include the
volume of the database in the tool you already use, or run the database with
[CloudNativePG](../operations/deployment.md#postgresql-with-a-standby-cloudnativepg), which can make backups by itself.
Save the secret `reeve-secrets` too.

## Next

- [Update Reeve](updating.md)
- [Backup and restore in detail](../operations/backup-and-restore.md), in the technical docs
