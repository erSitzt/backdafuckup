---
audience: [administrator]
group: administration
order: 16
---
# Keys

One list of keys encrypts both [tape pools](tape.md#encryption-and-keys) and
[encrypted repositories](repositories.md#encryption). It is under **Administration → Settings**, tab **Keys**. You need
the Administrator role to change it.

## What a key protects

A key comes from a passphrase, which is never stored. The server keeps only the key derived from it, protected by its
[key ring](server.md#export-the-key-ring), and shows its fingerprint, for example `3F2A-91C0-7B11-02DE`.

- Every tape set and every repository gets a key of its own, derived from the key and the set's or the repository's id.
- A backup proxy that holds an encrypted repository gets only that repository's key, never the key itself, and keeps it
  in memory only.
- Agents on computers and in Kubernetes clusters get no key: the server or the proxy encrypts what they send.

> [!WARNING]
> Without the passphrase or the key file, nothing encrypted with the key can be read, not even by backdafuckup. Keep
> both safe, apart from the server, the tapes and the repositories.

## Create a key

1. Open **Administration → Settings**, tab **Keys**, and choose **New key**.
2. Enter a **Key name**, and the passphrase (at least 12 characters) under **Passphrase** and again under **Again**.
3. Select **Create key**. Deriving the key takes a few seconds.
4. Select **Key file (once)** and keep the file apart from the server. The console offers it only once, and warns
   while the file of a key was not downloaded.

## Add an existing key

Tapes or repositories of another server, or after a lost database, need their key again. Choose
**Existing key (tapes or repositories of another server, or after a lost database)** and enter a **Key name**. Then:

- paste the key file's content, or
- enter the passphrase. The server must know how the key was made: from the labels of tapes read here (with
  **Read its label** or a catalog rebuild), or from an encrypted repository that you tried to add here. Such a
  repository is refused with the fingerprint of the key it needs, and the tab lists that fingerprint until the key is
  added.

Select **Add key**. Then add the repository again, or rebuild the tape catalog.

## Remove a key

A key cannot be removed while a pool, a kept set or a repository uses it. The list shows what uses each key.
