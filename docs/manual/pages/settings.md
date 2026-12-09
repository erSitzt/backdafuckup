---
routes: [/administration/settings]
manual: settings#active-directory-sign-in
---
# Settings

Settings of the whole server: sign-in through Active Directory or an identity provider, the data path numbers of
sessions, the export of the key ring, the keys of tape pools and repositories, and the check for new versions.

## Administrator
- **Active Directory sign-in**: the domain, its domain controllers and one group per role. **Test** it before you turn
  it **On** and **Save**.
- **Identity provider sign-in**: register the callback URL it shows at your provider, then enter the authority, the
  client and one claim value per role.
- **Roles on object groups** on both tabs gives a directory group or a claim value a role on an object group, for
  example SQL publisher for developers.
- On **Sessions**, **Recorded** switches the data path numbers of new sessions on or off.
- On **Key ring**, **Export** saves the key ring as a file encrypted with your passphrase. Export again when the tab
  says the last export lacks a key.
- On **Keys**, **Create key** makes a key from a passphrase; download its file with **Key file (once)** and keep it apart
  from the server. **Existing key** adds the key of tapes or repositories of another server.
- On **Updates**, **Look for new versions on GitHub** switches the check for new versions on or off; **Repository**
  names the GitHub repository it asks.
