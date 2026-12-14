---
audience: [administrator]
group: administration
order: 40
---
# Users, roles and sign-in

This chapter is for administrators. It explains who may sign in to the console and what each user may do: local users
and their roles, object groups and roles on them, SQL publishers, sign-in through Active Directory or an identity
provider, and the audit log.

You need the Administrator role. **Users & Roles**, **Audit Log** and **Settings** under **Administration** are shown to
administrators only.

## How roles work

Every user has one role. Each role includes the rights of the roles above it in this table:

| Role | May |
|---|---|
| **Read-only** | See jobs, sessions and their logs, restore points, the inventory, the infrastructure, the SQL Server and tape catalogs and instant recoveries. No secrets and no restored data: no browsing or downloading of files, no directory or Kubernetes objects. |
| **Restore operator** | Every kind of restore: entire VMs, namespaces and clusters, computers as VMs, files, SQL Server databases (restore, publish, export), Active Directory objects, from tape, instant recovery. Stop restore sessions. |
| **Operator** | Run things: start and pause jobs and tape jobs, stop any session, verify restore points, rescan and test, tape library actions. |
| **Administrator** | Change things: jobs, sources, repositories, credentials, proxies, agents, storage systems, tape setup, settings, users, the shared home layout. Delete restore points. See secrets such as the agents' enrollment secret and the Kubernetes setup manifest. |

- **The server checks every request.** The console greys out what a user's role does not allow and names the role it
  needs. A refused API call names the role it needs as well.
- **API tokens** act with their user's current role: a Read-only user's token reads, but cannot run a job.
- **A role on an object group** adds a role for some VMs, computers and SQL Server instances only. See
  [Object groups](#object-groups).
- **None (roles on groups only)** is a user without a role of their own, who has roles on object groups only.

What each role sees in the console is described for every reader in [What your role can do](your-role.md).

## Manage users

Open **Administration → Users & Roles**. The list shows each user with their **Role**, their roles **On groups**, how
they sign in (**Signs in**: local password, Active Directory or identity provider) and their **Last sign-in**. Your own
row is marked **you**; a user who cannot sign in is marked **locked**.

![Users & Roles: local users with their roles and roles on object groups](images/users.png)

Users of Active Directory or an identity provider appear here after their first sign-in. You do not add them by hand.

### Add a local user

1. Open **Administration → Users & Roles**.
2. Select **Add user**.
3. Enter a **User name** and, if you like, a **Display name**.
4. Enter a **Password**. At least 12 characters.
5. Choose the **Role**.
6. Select **Add**.

Tell the user their password. They change it on their own account page (see
[Change your own password](#change-your-own-password)).

### Change a user's role

Choose the new role in the user's **Role** column. The user's API tokens act with the new role at once; their open
console sessions follow within a minute.

> [!NOTE]
> Users of Active Directory or an identity provider get their role again at every sign-in, from their groups or the
> provider's claim. Change their group membership there instead.

### Set a new password

For a local user only:

1. Open the user's menu (**⋮**) and select **Set a new password**.
2. The console shows a new password. Select **Set it**.
3. Tell the user the new password.

The user's other sign-ins end. A new password also ends a lockout after failed sign-ins.

### Lock, unlock or delete a user

Open the user's menu (**⋮**):

- **Lock**: the user cannot sign in, and their console sessions and API tokens stop working. Use it also to keep an
  Active Directory or identity provider user out: they have no password here, and a deleted one would be created again
  at their next sign-in.
- **Unlock**: the user can sign in again. This also ends a lockout after failed sign-ins.
- **Delete**: deletes the user and their API tokens.

You cannot lock or delete yourself.

A local user who enters a wrong password five times is locked for 15 minutes. **Set a new password** or **Unlock** ends
that at once.

### The last local administrator

The last local user with the Administrator role who can sign in cannot get another role, be locked or be deleted. It is
the way in when the directory or the identity provider is down. Make another local user an administrator first.

> [!TIP]
> Keep one local administrator even when everybody signs in through Active Directory or an identity provider, and keep
> its password in a safe place.

### When every administrator is lost

On the server host, run `reset-admin` with a user name. It creates that local user or resets it, unlocks it and makes it
an Administrator. It prints the new password once and ends. It needs the server's configuration, so run it on the
server host as the service's user or as an administrator.

Linux:

```bash
sudo -u backdafuckup /opt/backdafuckup/backdafuckup reset-admin admin
```

Windows, in a PowerShell started as administrator:

```powershell
& "$env:ProgramFiles\backdafuckup\backdafuckup.exe" reset-admin admin
```

The audit log records it. The name of an Active Directory or identity provider user is refused; choose another name.

### Change your own password

1. Select your name in the top bar. The page **Your Account** opens.
2. Enter your **Current password**.
3. Enter the **New password** and the **New password again**. At least 12 characters.
4. Select **Change password**.

Your other sign-ins end; this one goes on. Users of Active Directory or an identity provider change their password
there.

### Choose the manual's language

The manual, the help of each page and the guided tour are also in German. The console itself stays in English.

1. Select your name in the top bar. The page **Your Account** opens.
2. Under **Manual language**, choose **Deutsch** or **English**.

The help switches at once. The choice is stored with your user, so it applies on every device you sign in on.

## Object groups

An object group is a set of VMs, computers and SQL Server instances. A role on a group holds on these objects only. For
example, a team restores the VMs of its own application and nothing else, or developers publish databases onto their
test instances.

### Create an object group

1. Open **Administration → Users & Roles**. The groups are under **Object groups**, below the users.
2. Select **New group**.
3. Enter a **Name** and, if you like, a **Description**.
4. Under **Chosen by hand**, type a name into **Find a VM or computer to add** and select a match to add it.
5. To limit a member to one SQL Server instance, enter the instance in **Only this SQL instance**.
6. Under **Rules**, select **Add a rule** and choose the **Rule** (see below).
7. Select **Preview**. The console rescans the connections and lists what the group holds now, and why.
8. Select **Save**.

| Rule | Matches |
|---|---|
| **Name matches** | VMs and computers whose name matches a pattern with `*` and `?`, ignoring case, for example `dev-sql-*`. |
| **XCP-ng tag** | XCP-ng VMs with this tag, as Xen Orchestra shows it. |
| **vSphere folder** | vSphere VMs in this folder and its subfolders, as a path such as `Datacenter/vm/dev`. |
| **Every VM of a connection** | Every VM of one pool, vCenter or Hyper-V connection. |
| **Every computer** | Every physical computer. |

- **An object is in the group** when a member names it or a rule matches it. Rules match the inventory as the
  **Sources** pages show it. A VM tagged a moment ago counts: a check that does not find a VM rescans first.
- **A member for one SQL Server instance** counts for SQL publishing only. For the other roles, a VM counts when it is a
  member without an instance, or when a rule matches it.
- **A VM restored over its original** stays in the groups of the VM it replaced.
- **Change** a group with its pencil button. **Delete** is refused while a user, a directory group or an identity
  provider value has a role on it.

### Give a role on a group

1. In the user list, open the user's menu (**⋮**) and select **Give a role on a group**. You need at least one object
   group.
2. Choose the **Role**: **Read-only**, **Restore operator**, **Operator** or **SQL publisher**.
3. Choose the **Group**.
4. Select **Give**.

The role shows as a chip under **On groups**. Close the chip to take the role away. The user's open console sessions
follow within a minute.

Roles that come from an Active Directory group or the identity provider carry its name on the chip and cannot be taken
away here: change the group membership in the directory, or the assignment at the provider. The Administrator role is
given only for everything, never on a group.

### What a role on a group allows

A role on a group adds to the user's own role. A Read-only user with Restore operator on the group web-vms sees
everything and restores the VMs of web-vms.

A user without a role of their own sees only the group's objects: their restore points, the jobs that hold one of them,
the sessions of those jobs and of restores of them, their instant recoveries and their SQL Server databases, and the
pools and vCenters they are in as restore targets. **Home** and the infrastructure pages are for users with a role of
their own.

| Role on a group | Allows, on the group's VMs and computers |
|---|---|
| **Read-only** | Seeing them. |
| **Restore operator** | Restoring a VM over itself or as a new VM into the pool or vCenter it was backed up from; restoring its files back into it through its agent, or downloading them (not onto a share and not over SSH); restoring and publishing its SQL Server databases; restoring Active Directory objects when both the backed-up and the live domain controller are in the user's groups; instant recovery in its own pool or vCenter. Stopping restores of these VMs. |
| **Operator** | All of the above. Running, pausing and resuming a job and stopping its backups, if every VM and computer of the job is in the user's groups. Verifying restore points. |
| **SQL publisher** | Publishing and exporting SQL Server databases onto the group's instances. See [SQL publishers](#sql-publishers). |

These need a role of one's own, not one on a group: restoring a computer as a VM (it goes into a pool of one's choice),
Kubernetes, restores from tape, and every change to the setup. Jobs are changed by administrators.

## SQL publishers

SQL publisher is a role on object groups, for example for developers. A SQL publisher publishes SQL Server databases
from restore points as new databases onto the instances of their groups, and nothing else changes.

- **May:** publish a database from any restore point, as a new database, onto an instance of their groups; unpublish
  their own publishes; export a database as a .bak file and download their own exports and the full backups of the
  catalog.
- **May not:** restore over a database (a publish never overwrites one), publish onto an instance outside their groups,
  stop other users' sessions, or browse the files of a restore point.
- **Sees**, without a role of their own: the SQL Server area only. The menu shows **SQL Server**, **API Tokens**,
  **Help** and **About**, and the console opens on the SQL Server databases. With a role of their own, they see what
  that role sees.

Restore operators and Operators on a group can publish onto the group's instances too. Every publish, export and
download is in the audit log. How a publisher works is in [Publishing SQL Server databases](sql-publishing.md).

To set up one SQL publisher:

1. [Create an object group](#create-an-object-group) with the VMs or the single SQL Server instances the publisher may
   publish onto.
2. [Add a local user](#add-a-local-user) with the role **None (roles on groups only)**, or keep the role the user has.
3. [Give a role on a group](#give-a-role-on-a-group): **SQL publisher** on that group.

### Set up SQL publishing for many developers

Give the role through the identity provider or Active Directory. Then nobody has to be set up by hand: a developer gets
the role at their first sign-in, and loses it when they leave the group.

- **Identity provider:** for example an Entra ID app role `backdafuckup.SqlPublisher`, assigned to the developers'
  group. Under **Administration → Settings**, tab **Identity provider sign-in**, select **Add a value** under **Roles on
  object groups**: the **Claim value** `backdafuckup.SqlPublisher`, the **Role** **SQL publisher**, **On group** your
  developers' group.
- **Active Directory:** under **Administration → Settings**, tab **Active Directory sign-in**, select **Add a directory
  group** under **Roles on object groups**: the **Directory group (DN)**, the **Role** **SQL publisher** and **On group**.

Such a value or directory group alone is enough to sign in, without a role of one's own. At each sign-in the user gets
the roles their values or groups give and loses the ones they no longer have; roles an administrator gave stay as they
are.

## Sign-in through Active Directory

Directory accounts sign in on the normal sign-in page with their Windows password, as `user`, `user@domain` or
`DOMAIN\user`. A name that is a local user's still signs in locally. The server asks a domain controller to check the
password; it stores no password. The user is created at the first sign-in and gets their role again at every sign-in,
from their groups.

You need:

- domain controllers that the backup server reaches over LDAPS (TCP 636) or StartTLS (TCP 389), with certificates the
  server trusts (see [The domain controllers' certificates](#the-domain-controllers-certificates));
- one group in the directory for each role you want to give this way;
- a lookup account, recommended: a Windows credential under **Administration → Credentials** that may read the
  directory.

To set it up:

1. Open **Administration → Settings** and the tab **Active Directory sign-in**.
2. Enter the **Domain**, for example `corp.example.com`.
3. Enter the **Domain controllers**, for example `dc1.corp.example.com, dc2.corp.example.com`. Empty: the domain
   name. Each is a host name, or host:port.
4. Choose the **Encryption**: **LDAPS (636)** or **StartTLS (389)**.
5. Enter a **Base DN** if users and groups should be searched below one place only.
6. Choose the **Lookup account**.
7. Enter the distinguished name of a group in each role's field, from **Group for Read-only (DN)** to **Group for
   Administrator (DN)**, for example `CN=bdfu-operators,OU=Groups,DC=corp,DC=example,DC=com`. Leave a field empty if the
   directory should not give that role.
8. To give roles on object groups, select **Add a directory group** under **Roles on object groups**.
9. Under **Test**, enter a **Test user** and its **Password**, and select **Test**. Without a test user, the
   lookup account is used. The result has a line for each domain controller and shows each one's certificate.
10. Turn the switch **On** and select **Save**.

How the role is chosen:

- **Nested groups count**, and the highest role wins.
- **A user in none of the groups** is refused, with "not in any backdafuckup group of the directory". So is a disabled,
  locked or expired account; the sign-in page shows the reason.
- **A directory group with a role on an object group** alone is enough to sign in.

**The lookup account** re-reads every directory user every 15 minutes. A user who is gone from the directory, disabled,
or in none of the groups any more loses their roles at once: their console session ends within a minute, and their API
tokens act with no role. Each change is in the audit log. Without a lookup account, directory users get no API tokens,
and their console session ends 12 hours after the sign-in.

**Failed sign-ins:** the domain controllers are tried in the order given, 5 seconds each; when none answers, the sign-in
says why for each. A wrong password is never tried at a second domain controller. After more than ten failed sign-ins
for one user name within 15 minutes, that name has to wait. The directory's own lockout applies as well. The limit per
client address is in the [configuration reference](configuration.md#sign-in-and-api-tokens).

### The domain controllers' certificates

The server checks a domain controller's certificate itself, the same way on Linux and Windows. It trusts the certificate
when its issuer is in the backup server's trust store and its name fits the domain controller's name as you entered it,
or when you pinned its key.

- **With an enterprise CA**, the domain controllers have suitable certificates already.
- **Without one**, a domain controller uses a certificate for LDAPS only if it has the Server Authentication purpose,
  the domain controller's fully qualified name, and an issuer the domain controller itself trusts (a self-signed one
  must also be in its *Trusted Root* store). Restart the AD DS service after adding it.
- **To pin a key:** select **Test**. Compare the SHA-256 shown for the certificate with the key on the domain
  controller, then select **Pin this key (after checking it on the DC)** and **Save**. On the domain controller,
  `certutil -store My` shows its certificates; from another machine, this prints the same SHA-256:

  ```bash
  openssl s_client -connect dc1.corp.example.com:636 </dev/null | openssl x509 -pubkey -noout | openssl pkey -pubin -outform der | sha256sum
  ```

## Sign-in through an identity provider

The console can let users sign in through an OpenID Connect provider such as Entra ID or Keycloak. The sign-in page then
shows **Sign in with …** with the name you give. The provider checks the user, with its own multi-factor authentication,
and sends them back to the console. The user is created at the first sign-in and gets their role again at every sign-in,
from a claim of the provider. Such users have no password here; lock them in the user list to keep them out.

To set it up:

1. Open **Administration → Settings** and the tab **Identity provider sign-in**. Note the callback URL it shows, for
   example `https://backup01.example.com:9555/signin-oidc`.
2. Register the console at your provider with that callback URL (see [Entra ID](#entra-id) and
   [Keycloak](#keycloak)).
3. Enter the **Button text: Sign in with …**, for example `Entra ID`.
4. Enter the **Authority**, the **Client id** and the **Client secret**. A stored secret is
   kept when you leave the field empty.
5. Enter the **Role claim**: `roles` for Entra ID app roles, `groups` or `roles` for Keycloak.
6. Enter a **User name claim** if the user name should come from another claim than the default.
7. Enter the claim value for each role, from **Value for Read-only** to **Value for Administrator**. Leave a field empty
   if the provider should not give that role.
8. To give roles on object groups, select **Add a value** under **Roles on object groups**.
9. Select **Test**. The server fetches the provider's discovery document and checks that its issuer is the authority.
   Only providers with HTTPS are accepted.
10. Turn the switch **On** and select **Save**.

A changed setting takes effect at the next sign-in. With several matching values, the highest role counts. A user with
none of the values cannot sign in this way, and the sign-in page says why.

API tokens of identity provider users act with the role of their last sign-in. They stop working after 30 days without
a sign-in to the console, and work again after one (see the
[configuration reference](configuration.md#sign-in-and-api-tokens)).

### Entra ID

1. Register an application (single tenant), platform *Web*, with the callback URL as redirect URI.
2. Create a client secret for it.
3. Add four app roles, for example `backdafuckup.ReadOnly`, `backdafuckup.RestoreOperator`, `backdafuckup.Operator` and
   `backdafuckup.Administrator`, and one for each role on a group you want to give this way, for example
   `backdafuckup.SqlPublisher`.
4. Assign users or groups to the app roles under *Enterprise applications*.
5. In the console, enter the authority as the field's example shows it, with your tenant id, then the application
   (client) id, the secret, the role claim `roles` and the app role values.

With *Assignment required* on, Entra ID itself stops users without an assignment (error AADSTS50105). Use app roles
rather than the `groups` claim: Entra ID leaves that claim out for users in more than 200 groups.

### Keycloak

1. Create a confidential client with the standard flow and the callback URL as redirect URI.
2. Add a *Group Membership* mapper (claim `groups`, full group path off), or put client roles into a `roles` claim.
3. In the console, enter the authority `https://keycloak.example.com/realms/<realm>`, the client id, its secret and the
   role claim.

## The audit log

**Administration → Audit Log** shows who did what, when, from where, and whether it worked.

**What is recorded:**

- every sign-in, also failed ones with the reason (unknown user, wrong password, locked out), never the password;
- the setup and every use of `reset-admin`;
- every request that changes something: jobs, sources, repositories, credentials (their names only), users and roles,
  restores of every kind, instant recoveries, job runs, stopped sessions, deletes;
- every request that hands out restored data or a secret: file and database downloads, directory and Kubernetes
  objects, the agent setup package and enrollment secret, the Kubernetes setup manifest;
- every refused request, with the role it needed;
- an API token's first use in each hour.

Each event has its time, the user and their role, how they came (console, API token or the command line), an action
such as `jobs.run` or `auth.sign-in`, the target, and the result: **succeeded**, **failed** or **denied**. Request
contents are never recorded.

To find events:

1. Choose the **Time**: **Last 24 hours**, **Last 7 days**, **Last 30 days** or **All**.
2. Narrow it by **User**, **Action** (the start of an action, such as `auth` or `jobs.run`), **Result**, or **Search**
   (target, route, address).
3. Press Enter or select **Search**. The newest events come first.
4. Select a row to see its details: the **Request**, where it came **From**, the **Target id**, the **Session** and the
   **Detail**.

**Export CSV** downloads the events of the current filter.

- **Retention:** events are kept for 365 days, then deleted (see the
  [configuration reference](configuration.md#audit-log)). Nothing in the console or the API changes or deletes an
  event.
- **Log collectors:** each event is also a line of JSON in the file `audit-<date>.json` next to the server log
  (`/var/log/backdafuckup/` on Linux, `%ProgramData%\backdafuckup\logs\` on Windows). Point a log collector at it; for
  Loki, for example with the labels `app="backdafuckup"` and `stream="audit"`.
