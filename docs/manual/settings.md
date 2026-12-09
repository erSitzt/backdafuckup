---
audience: [administrator]
group: administration
order: 50
---
# Settings

**Administration → Settings** holds settings of the whole server that you change in the console: sign-in through Active
Directory, sign-in through an identity provider, the data path numbers of sessions, the export of the server's key
ring, the keys of tape pools and repositories, and the check for new versions. You need the Administrator role.

The users themselves, their roles and the object groups are on **Users & Roles** (see
[Users, roles and sign-in](users-and-roles.md)). Settings that the server reads when it starts, such as ports, limits
and the NFS server for instant recovery, are in its configuration file (see the
[configuration reference](configuration.md)).

## Active Directory sign-in

The tab **Active Directory sign-in** lets accounts of your domain sign in with their Windows password, and gives them
their roles from directory groups. The tab says **(on)** while this sign-in is on.

It holds the **Domain**, the **Domain controllers**, the **Encryption**, a **Base DN**, a
**Lookup account**, one group for each role, the directory groups that give **Roles on object groups**, the
pinned keys of domain controllers, and a **Test** of all of it.

The steps are in [Sign-in through Active Directory](users-and-roles.md#sign-in-through-active-directory).

## Identity provider sign-in

The tab **Identity provider sign-in** adds a **Sign in with …** button to the sign-in page for an OpenID Connect provider
such as Entra ID or Keycloak, and gives the users their roles from a claim. The tab says **(on)** while this sign-in is
on.

It shows the callback URL to register at the provider, and holds the button text, the **Authority**, the
**Client id** and **Client secret**, the **Role claim**, one claim value for each role, the values that
give **Roles on object groups**, and a **Test**.

The steps are in [Sign-in through an identity provider](users-and-roles.md#sign-in-through-an-identity-provider).

## Data path numbers

A session shows the way its data takes: the sources it reads, the backup proxies, this server, the repositories, buckets
and tape drives, with the bytes and the average throughput of every hop and the network interfaces it uses. The numbers
come from counters the sessions keep anyway. One update every 30 seconds covers all running sessions, and it is sent
only to consoles that have the session open.

To switch the numbers off:

1. Open **Administration → Settings** and the tab **Sessions**.
2. Turn off **Recorded** under **Data path numbers**.

Sessions that start from then on show their path without numbers: nothing is counted, timed, looked up or sent for them.
The tab says **(data path off)** while the numbers are off. Turn **Recorded**
on again to record them for new sessions.

The cost of the updates is a metric of its own (see [Monitoring with Prometheus](monitoring.md)).

## Key ring

The tab **Key ring** exports the server's key ring into a file encrypted with a passphrase, and shows whether the last
export still holds every key. See [Export the key ring](server.md#export-the-key-ring).

## Keys

The tab **Keys** holds the keys that encrypt tape pools and repositories: create a key, download its key file once, and
add the key of another server. See [Keys](keys.md).

## Updates

A release build of the server looks for new versions: two minutes after its start and then every 6 hours, it asks
GitHub for the newest release of the repository `erSitzt/backdafuckup`. The request carries nothing but the program's
name and goes through the server's proxy settings. Prereleases are left out.

When a newer version is published, administrators see **Version … available** in the top bar, and **About** shows it to
every user, with its release notes and a link to download it. The server never installs anything itself: a restart
interrupts running sessions, so you update when it suits you (see [Update the server](server.md#update-the-server)).

The tab **Updates** holds the settings:
- **Look for new versions on GitHub** switches the check on or off. The tab says **(off)** while it is off.
- **Repository (owner/name)** is the GitHub repository to ask, for example a fork of your own. **Save** stores it.
- Below them: the last check and what it found, and **Check now**.

**Check now**, here or on **About**, asks at once, also when the check is off. A server built from the source code is a
development build: it does not look on its own, and it offers no update. When GitHub cannot be reached, **About** says
why and keeps the release it found before. If a proxy inspects HTTPS in your network, the server's computer needs that
proxy's root certificate among its trusted root certificates; otherwise the check reports an untrusted certificate.

## Other settings

Some settings of the whole server are on the pages they belong to:

| Setting | Where |
|---|---|
| The address under which guest agents, backup proxies, tape agents and mover pods reach the server | **Backup Infrastructure → Guest Agents**, **Settings** |
| The registry and the mover image for Kubernetes clusters | **Sources → Kubernetes Clusters**, **Mover image** |
| Accounts the server uses in VMs and for SQL Server | **Administration → Credentials** |
| The home layout of every user who has none of their own | **Home**, **Customize**, **Default for everyone (users who have no layout of their own)** |
| Your own password | Your name in the top bar, **Your Account** |
| Ports, the server's certificate, limits of parallel sessions, the NFS server for instant recovery | The configuration file (see the [configuration reference](configuration.md)) |
