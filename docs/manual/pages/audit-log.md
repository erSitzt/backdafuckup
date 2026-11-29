---
routes: [/administration/audit]
manual: users-and-roles#the-audit-log
---
# Audit Log

Who did what, when, from where, and whether it worked: sign-ins, changes, restores, downloads and refused requests.

## Administrator
- **Time**, **User**, **Action**, **Result** and **Search** narrow the list. An action can be given by its start, such
  as `auth` or `jobs.run`.
- Select a row to see its request, the client's address, the target and the session.
- **Export CSV** downloads the events of the current filter.
- Events are kept for a year. Nobody can change or delete them.
