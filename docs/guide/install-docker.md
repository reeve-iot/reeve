# Install with Docker

You need a Linux machine with Docker, four commands and about five minutes. Your usual user is fine, as long as it may
use Docker.

## 1. Start Reeve

```bash
git clone --depth 1 --branch v1.7.1 https://github.com/reeve-iot/reeve.git
cd reeve/deploy
./scripts/setup.sh
docker compose up -d --wait
```

`setup.sh` creates the settings file `.env` and generates the passwords. The last command downloads Reeve, starts it and
returns when it is ready.

## 2. Read the password

```bash
cat secrets/bootstrap-admin-password
```

This is the first password of the user `admin`. You change it when you sign in.

## 3. Open the panel

On the same machine, open <http://localhost:5173>.

A fresh Reeve is private: it answers only on the machine it runs on, until you open it to the rest of the house. To do
that, add this line to `.env`, with the address of the machine:

```bash
FRONTEND_BIND=192.168.1.20
```

Then run `docker compose up -d` and open `http://192.168.1.20:5173` on any computer or phone at home. For the Android
app, for passkeys and for access from outside, see [reach Reeve from your phone](remote-access.md).

## What is running now

| Container | What it does |
|---|---|
| Frontend | The web page you open |
| Backend | Reeve itself: devices, automations, people |
| TimescaleDB | The database, with your settings and the history of your devices |

Plugins, the parts that connect your devices, run in a separate container. Reeve starts it for you in the [first
steps](first-steps.md), and for that it may use Docker on this machine. Take two minutes to read [what that means for
security](security.md#the-docker-socket).

## If something goes wrong

- **The last command ends with an error.** `docker compose ps` shows which container is not healthy, and
  `docker compose logs backend` says why.
- **"Port is already allocated".** Something else uses the port. Set `FRONTEND_PORT=5180`, or another free number, in
  `.env` and run the last command again. `BACKEND_PORT` and `POSTGRES_PORT` work the same way.
- **"Permission denied" from Docker.** Your user may not use Docker. Follow Docker's own
  [steps after installation](https://docs.docker.com/engine/install/linux-postinstall/).

More is in [troubleshooting](troubleshooting.md).

## Next

- [First steps](first-steps.md): turn plugins on and add your first device
- [Backup](backup.md): ten minutes, best done before you rely on Reeve
