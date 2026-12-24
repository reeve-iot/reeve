# Reach Reeve from your phone

Right after installation, you can open Reeve only on the machine it runs on. Let's start with the other phones and
computers at home, and then look at how to reach it when you're out.

| You want | You need |
|---|---|
| The panel in a browser at home | One line in `.env` |
| The Android app, or passkeys | A domain name with HTTPS |
| Access from outside | A VPN, or a reverse proxy that is open to the internet |

The steps are for Docker, in the folder `reeve/deploy`. On Kubernetes you use an Ingress:
[Ingress](../operations/deployment.md#ingress) in the technical docs.

## A browser at home

1. Add this line to `.env`, with the address of the machine that runs Reeve:

   ```bash
   FRONTEND_BIND=192.168.1.20
   ```

2. Run `docker compose up -d`.
3. Open `http://192.168.1.20:5173` on your phone.

Give the machine a fixed address in your router, so that the page stays where your phone expects it. Keep port 5173
inside your home network and don't forward it to the internet: without HTTPS, passwords travel in the clear.

## HTTPS with a reverse proxy

The Android app connects only over HTTPS, and browsers offer passkeys only there too (`localhost` is the exception). For
that you need a domain name, for example `reeve.example.com`, and a reverse proxy with a certificate. If you already have
one for other services, use it for Reeve as well.

1. Point the proxy at port 5173. With [Caddy](https://caddyserver.com/) on the same machine this is the whole
   configuration:

   ```text
   reeve.example.com {
       reverse_proxy 127.0.0.1:5173
   }
   ```

   If the proxy runs in a container or on another machine, use the address from `FRONTEND_BIND` instead of `127.0.0.1`.
2. In other proxies, switch on **WebSocket** support. The panel needs it to update by itself.
3. In `.env`, change `FORWARDEDHEADERS__FORWARDLIMIT` and add the two lines for passkeys:

   ```bash
   FORWARDEDHEADERS__FORWARDLIMIT=2
   AUTHENTICATION__WEBAUTHN__RPID=reeve.example.com
   AUTHENTICATION__WEBAUTHN__ORIGIN=https://reeve.example.com
   ```

4. Run `docker compose up -d` and open `https://reeve.example.com`.

The first line tells Reeve that there is one proxy in front of it. Without it, everybody seems to come from the same
address, and one person's wrong passwords block the whole household for 15 minutes.

Pick a name you'll want to keep. A passkey belongs to the name it was made for, so if you change it later, everybody has
to add their passkeys again.

If you use single sign-on (OpenID Connect), also set `AUTHENTICATION__OIDC__CALLBACKBASEURL=https://reeve.example.com`.

## Away from home

**With a VPN.** WireGuard or Tailscale on the phone brings you into your home network, and Reeve stays invisible to
everybody else. This is the safer choice, and the one to take if you're not sure. The app needs HTTPS here as well, and
you can get a certificate without opening a port if your proxy proves the domain through DNS (the "DNS challenge").

**With a public address.** Forward port 443 of your router to the reverse proxy, never to Reeve itself. Anybody can then
see the sign-in page, so first [turn on a second factor](security.md#sensible-steps) for every administrator.

Either way you connect to your own Reeve. There is no Reeve cloud in between, so nothing of your home passes through us.

> **Note:** For passkeys in the Android app, Android has to check a file on your address from the internet. If
> your address works only inside the VPN, sign in to the app with your password.

## A certificate of your own

If your proxy uses its own certificate authority, install its root certificate on the phone. In the Android settings,
search for "CA certificate". The app needs it to connect.

## Next

- [The phone app](phone-app.md)
- [Security](security.md)
- [All settings for proxies](../operations/configuration.md#forwarded-headers-and-the-counted-client-address), in the
  technical docs
