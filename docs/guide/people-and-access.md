# People and access

Give everybody in the house their own account, and decide what each person may see and control. You can go down to a
single device and to certain hours.

At the bottom of the menu, switch from **Basic** to **Advanced** first.

## Add somebody

1. Open **Access > Users & roles** and choose **Add user**.
2. Enter a user name, a display name and a password. It needs at least eight characters, and three of these four: small
   letters, capital letters, digits, symbols.
3. Under **Initial roles**, choose a role. A role is a set of rights with a name.
4. Choose **Create user**.

| Role | Good for | Can do |
|---|---|---|
| Family Member | Partner, older children | Control devices, run scenes, see dashboards and the map |
| Power User | Somebody who likes to tinker | The same, and build automations and dashboards |
| Read-only Viewer | A screen on the wall | Look, but not switch |
| Guest | Visitors | See and control devices, no scenes and no dashboards |
| Administrator | You | Everything |

If none of them fits, make your own on the **Roles** tab with **Create role**.

## Keep one device from somebody

1. Open **Access > Users & roles** and open the person.
2. Under **Device access overrides**, find the device, for example the garage door.
3. Choose **Hidden**, and the person no longer sees it. Choose **View only**, and they see it but cannot switch it.
   **Role default** goes back to what the role says.

You cannot change your own access there.

## Allow a device only at certain times

A child may switch the games console between 16:00 and 19:00:

1. On the same page, choose the clock next to the device.
2. Choose a day, a start and an end, and choose **Add**. Repeat for the other days.
3. Choose **Save**.

Outside these hours the person does not see the device. The times follow the time zone of your home. If the end is
earlier than the start, the window runs past midnight.

## Give a guest access to one door

1. Create an account with the role **Guest**.
2. Under **Device access overrides**, set every device except the door to **Hidden**.
3. Add time windows to the door if the guest should come in only on certain days.

> **Note:** Reeve has no setting for "nothing but this door". A guest sees every device that you have not hidden, also
> one that you add next month. Hide new devices for the guest, or set the account to **Disabled** between visits.

## Protect an account with a second step

With a second step, a stolen password alone is not enough. Everybody turns it on for their own account, under
**Access > Security**. Administrators should.

**With a code from an app**, such as Aegis or Google Authenticator:

1. On the **Authenticator app** tab, choose **Enroll 2FA** and scan the picture with the app.
2. Choose **Next: verify code** and enter the code.
3. Store the ten backup codes outside your phone. Each of them works once if the phone is lost.

**With a passkey or a security key**, choose **Add security key** on the **Security keys** tab. In Reeve a passkey comes
after the password. It does not replace it.

Passkeys work only if you open Reeve through a domain name with HTTPS, and Reeve has to know that name:
[HTTPS with a reverse proxy](remote-access.md#https-with-a-reverse-proxy).

If somebody loses both the phone and the codes, an administrator opens the account and chooses **Clear 2FA**.

## Single sign-on

If you already run Authentik, Authelia or something similar, the household can sign in to Reeve with it. This is called
single sign-on (OpenID Connect). If you do not have such a server, skip this.

1. In `.env`, set the address of your Reeve and run `docker compose up -d`:

   ```bash
   AUTHENTICATION__OIDC__CALLBACKBASEURL=https://reeve.example.com
   ```

   If the sign-in server has an address in your home network, also add
   `AUTHENTICATION__OIDC__ALLOWPRIVATEMETADATA=true`.
2. In your sign-in server, create an application for Reeve with the redirect address
   `https://reeve.example.com/oidc/callback`.
3. In Reeve, open **Integrations > OIDC**, choose **Add provider** and copy the values from your sign-in server.
4. Switch on **Enable OIDC sign-in** and choose **Save OIDC settings**.
5. Connect the accounts that already exist: open the person under **Users & roles** and choose **Link**.

Keep the sign-in with a password until your own account works through the new way. If you use **Disable standard login**
too early, you lock yourself out.

## Next

- [Security](security.md): what else is worth doing
- [The phone app](phone-app.md)
- [Accounts and sign-in in detail](../architecture/security/authentication.md), in the technical docs
