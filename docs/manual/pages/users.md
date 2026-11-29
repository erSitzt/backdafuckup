---
routes: [/administration/users]
manual: users-and-roles#manage-users
---
# Users & Roles

Who signs in and with which role, the roles they have on object groups, and the object groups themselves.

## Administrator
- **Add user** creates a local user with a password and a role. Users of Active Directory or an identity provider
  appear here after their first sign-in.
- The **Role** column changes a user's role. The user's menu (**⋮**) has **Give a role on a group**,
  **Set a new password**, **Lock** and **Delete**.
- Under **Object groups**, **New group** collects VMs, computers and SQL Server instances by hand or by rules;
  **Preview** shows what the group holds now.
- The last local administrator cannot lose its role or be locked. If every administrator is lost, run
  `backdafuckup reset-admin <name>` on the server host.
