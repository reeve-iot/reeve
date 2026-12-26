# Update Reeve

An update takes a few minutes, and your settings and history stay as they are. Reeve is down for that time, so pick a
moment when nobody needs it. Always go in this order: read, back up, update, check.

## 1. Read what changes

Open [what is new](https://reeve-iot.dev/changelog/) and read every version between yours and the new one. The line
**When you upgrade** names what you have to do yourself; the steps are in the [upgrade
notes](../operations/upgrading.md). **System > System status** shows the version you run (switch the menu to
**Advanced** to find it).

## 2. Back up

Make a [backup](backup.md) and copy it to another machine. With it you can return to the version you had. It is the only
way back, because an older Reeve does not start with a database that a newer one has changed.

## 3. Update

### Docker

In the folder `reeve/deploy`, with the new version in place of `v1.7.0`:

```bash
git fetch --depth 1 origin tag v1.7.0
git checkout v1.7.0
docker compose pull
docker compose up -d --wait
```

The last command returns when Reeve is ready. Your `.env` and your passwords are not touched. If your `.env` has a line
`REEVE_VERSION`, delete it, or you stay on that version.

If Watchtower or a similar tool updates your containers, leave Reeve out of it. It would skip the changelog and the
backup.

### Kubernetes

For an installation made as in [Install on Kubernetes](install-kubernetes.md), with the new version in both places:

```bash
helm upgrade reeve oci://ghcr.io/reeve-iot/charts/reeve --version 1.7.0 --namespace reeve \
  -f https://raw.githubusercontent.com/reeve-iot/reeve/v1.7.0/deploy/helm/quickstart/values.yaml
kubectl -n reeve rollout status deployment/reeve-backend
```

If you have a values file of your own, use it here too, with a second `-f`.

## 4. Check

1. Open the panel and sign in.
2. Go to **Extensions > Plugins > Pools**. The plugin pool, the container your plugins run in, moves to the new version
   by itself. Until it shows **Connected**, your devices can be unavailable.
3. If the page says **Review the pools' update**, read it and confirm.
4. Look at **System > System status**. **Overview** lists anything that needs attention.
5. Switch a lamp on.

Plugins have versions of their own. See [update a plugin](plugins.md#update-a-plugin).

## If it does not start

Look at the reason first:

```bash
docker compose logs --tail 50 backend
```

The last line that begins with `[start]` says what is wrong. If there is no such line yet, give it a few minutes: a slow
machine needs time to bring the database up to date.

To go back to the old version with Docker:

1. `docker compose stop backend`
2. `git checkout` the old version, for example `git checkout v1.6.1`
3. `docker compose up -d --wait timescaledb`
4. [Restore the backup](backup.md#restore-on-the-same-machine) that you made in step 2.

That takes Reeve back to the moment of the backup, and anything that happened after it is lost.

## Next

- [Troubleshooting](troubleshooting.md)
- [Upgrading](../operations/upgrading.md), in the technical docs
