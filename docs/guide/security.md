# Security

What Reeve protects from the start, where it has to trust you or a plugin, and what is worth doing in the first week.

## What is protected from the start

- **Nothing is open.** After installation the panel answers only on the machine itself. You decide when [other devices
  may reach it](remote-access.md).
- **Everybody signs in.** The panel shows nothing of your home without an account. The first password is random, and you
  have to change it.
- **Guessing is slow.** After five wrong passwords, the address they came from is blocked for 15 minutes.
- **People see only what you allow.** You decide for each person which devices they see and which they may switch. See
  [people and access](people-and-access.md).
- **Stored passwords are encrypted.** That includes the ones you type into plugins. The key is in the same database, so
  keep [backups](backup.md) as safe as passwords.
- **Changes are recorded.** **System > Audit log** shows who changed what, for one year.
- **No root.** Reeve and the container that your plugins run in work as ordinary users.

## The Docker socket

Your plugins run in a container of their own, the plugin pool, and Reeve starts it for you. To be able to do that, Reeve
has access to Docker on your machine, through the so-called Docker socket. Portainer and Watchtower work the same way.

Whoever controls Docker controls the machine. So if somebody broke into Reeve itself, they could take over the whole
machine. The plugins do not get this access.

If that is too much for you, choose one of these:

- **Rootless Docker.** Docker then runs as an ordinary user, and so does everything it starts. `setup.sh` recognises it.
  Plugins that need hardware, such as a Bluetooth adapter, are limited there.
- **A virtual machine only for Reeve.** Then there is nothing else on it to take over.
- **Kubernetes.** Reeve gets rights in its own namespace and no Docker socket.
- **No access at all.** Reeve then shows you what to start, and you start the containers yourself. It is described in
  [the Docker socket](../operations/deployment.md#the-docker-socket) in the technical docs.

## What a plugin can do

A plugin is a program from somebody else in your home network.

| It cannot | It can |
|---|---|
| Read Reeve's files or open its database directly | Reach other devices in your home network |
| Use Docker on your machine | See the data of other plugins in the same pool |
| Get new permissions in an update without asking you | Do harm if its author wants to |

The permissions you confirm during installation keep an honest plugin within its limits. They do not stop a dishonest
one. So the real protection is to [install plugins only from people you trust](plugins.md#before-you-trust-a-plugin).

The plugin **C# Script** lets an administrator run their own program code in automations. Install it only if you need
it.

## Sensible steps

1. **Turn on a second factor** for every administrator. Switch the menu to **Advanced**, open **Access > Security** and
   set up an app under **Authenticator app** or a key under **Security keys**. Keep the backup codes somewhere outside
   Reeve.
2. **Give everybody their own account**, with no more rights than they need. Do not share the administrator's password.
3. **Use a VPN** to reach Reeve from outside. If you open it to the internet, do it only [through
   HTTPS](remote-access.md).
4. **Forward a port of your router only to the reverse proxy**, never to Reeve itself.
5. **Set up a [backup](backup.md)** and keep a copy on another machine.
6. **Update Reeve and the system of the machine** regularly. See [update Reeve](updating.md).
7. **Look at Access > Network egress** after you install a new plugin. The **Blocked** tab shows where it tried to
   connect without being allowed to.

## If you suspect something

- Change the password of the account, and switch the account off if you do not need it.
- Look in **System > Audit log** at what it did.
- Uninstall a plugin you do not trust, and choose **Stop** and then **Start** on its pool, so that nothing of it is left
  running. Then change the passwords that you had typed into it.

Found a security problem in Reeve? Please report it privately, as [the security policy](../../SECURITY.md) describes.

## Next

- [People and access](people-and-access.md)
- [Plugin trust](../architecture/security/plugin-trust.md) and [known
  limitations](../architecture/security/known-limitations.md), in the technical docs
