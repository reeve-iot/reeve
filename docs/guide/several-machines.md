# Run Reeve on several machines

Reeve can run on several machines at once. They share the work, and if one of them dies, the others carry on with your
automations. On Kubernetes you choose how many copies run. Most homes do well with a single machine, so come back to
this page when you want more than that.

## What a replica is

A **replica** is one more running copy of Reeve. All replicas share one database, so they know the same devices,
automations and people. They work at the same time: it does not matter which one your phone reaches, and there is no
"main" copy that you have to switch over by hand.

## When you might want it

- You already run a Kubernetes cluster at home with two or more machines.
- Reeve looks after things that should keep going while you're on holiday, such as the heating or the locks.
- You want to restart or repair a machine without the house noticing.

## When one machine is enough

With one machine, Docker is all you need. A good [backup](backup.md) and a spare mini PC bring you back after a short
restore.

## What happens when a machine dies

| Part of the home | What you notice |
|---|---|
| The panel and the app | They connect again to another replica. You stay signed in |
| A command sent at that moment | It may be lost. Look at the lamp before you tap again |
| Automations that react to a sensor | They go on, on another replica |
| Automations with a time | Another replica takes over after about a minute. What was due in between still runs, if it is at most ten minutes late |
| Plugins | Those on the dead machine start again on another one |

## What it needs

Extra copies of Reeve are the first step, but Reeve relies on a few other parts as well. For the house to carry on
without one machine, you need more than one of each:

- **Machines**, in one Kubernetes cluster. Three is the usual minimum for the cluster itself to survive.
- **The database.** The one from the [quick installation](install-kubernetes.md) runs once. If its machine dies, Reeve
  waits for it. A second copy that takes over is described in [PostgreSQL with a
  standby](../operations/deployment.md#postgresql-with-a-standby-cloudnativepg).
- **The plugin pool**, the container that your plugins run in. Its card under **Extensions > Plugins > Pools** has a
  button **Replicas** (switch the menu to **Advanced**). With 2, plugins move to the other copy quickly. With 1,
  Kubernetes has to start the pool again elsewhere, which can take several minutes.
- **The way in.** Your phone needs an address that still works when one machine is gone.

Give some thought to where Zigbee lives. The stick is plugged into one machine, Zigbee2MQTT runs once, and so do most
MQTT brokers at home. Put them on the machine you trust most, because the Zigbee lamps wait for it if it goes down.

## How to turn it on

On Kubernetes, set the number of copies and update Reeve. For the quick installation:

```bash
helm upgrade reeve oci://ghcr.io/reeve-iot/charts/reeve --version 1.6.0 --namespace reeve \
  -f https://raw.githubusercontent.com/reeve-iot/reeve/v1.6.0/deploy/helm/quickstart/values.yaml \
  --set replicaCount=2
```

Then check that the copies really are on different machines:

```bash
kubectl -n reeve get pods -o wide
```

The column `NODE` shows the machine. Keep the setting for later updates, best in a values file of your own.

In the panel, **System > System status > Cluster** lists every replica. To see it work, switch one machine off while you
are at home, and use the house for ten minutes.

## Docker Compose or Kubernetes

Several machines means Kubernetes, and on one machine Compose gives you the same Reeve. The file
`docker-compose.multi.yml` that you may find in the folder starts three copies on the same machine and is a test setup
for developers.

## Next

- [Install on Kubernetes](install-kubernetes.md)
- [Running multiple replicas](../operations/running-multiple-replicas.md), in the technical docs
