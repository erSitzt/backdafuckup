---
routes: [/administration/settings]
manual: settings#active-directory-sign-in
---
# Settings

Settings of the whole server: sign-in through Active Directory or an identity provider, and the data path numbers of
sessions.

## Administrator
- **Active Directory sign-in**: the domain, its domain controllers and one group per role. **Test** it before you turn
  it **On** and **Save**.
- **Identity provider sign-in**: register the callback URL it shows at your provider, then enter the authority, the
  client and one claim value per role.
- **Roles on object groups** on both tabs gives a directory group or a claim value a role on an object group, for
  example SQL publisher for developers.
- On **Sessions**, **Recorded** switches the data path numbers of new sessions on or off.
