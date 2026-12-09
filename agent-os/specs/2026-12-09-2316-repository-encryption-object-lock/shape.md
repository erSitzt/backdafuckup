# Repository Encryption and S3 Object Lock — Shaping Notes

## Scope

Encryption at rest for every repository kind, and immutability for S3 repositories through S3 Object Lock. A provider,
or a thief of a disk, sees only how many objects of which size exist; credentials stolen by ransomware cannot delete a
restore point before its immutability ends. Follow-up of the S3 spec 2026-11-27-0924, which named encryption and
immutability as the next spec and left room for them in the formats.

## Decisions

- **Asked for** by the user on 2026-12-09 ("und dann bitte s3 mit encryption").
- **All repository kinds** (user, 2026-12-09): folders on the server, disks and folders on Linux and Windows proxies,
  S3 held by the server or a proxy, scale-out. Encryption is chosen when a repository is created.
- **Existing repositories** (user, 2026-12-09): stay as they are; their data moves with a copy job into a new
  encrypted repository. No conversion in place.
- **Keys like tape keys** (user, 2026-12-09): named keys with a fingerprint, derived from a passphrase (Argon2id),
  the key file offered once, one shared key list for tape and repositories. A new server opens an encrypted
  repository with the key file or the passphrase, so the KDF parameters are stored with the repository.
- **What stays visible** (user, 2026-12-09): only sizes and counts. Contents, chunk ids, manifests and indexes are
  encrypted or keyed; object and file names are opaque (no machine names, no timestamps).
- **Object Lock in this spec** (user, 2026-12-09), with the mode selectable per repository (Compliance or Governance,
  Compliance by default) and an own immutability period in days per repository; retention deletes a restore point
  only after it.
- **Hardened local repositories** (immutable files on Linux proxies) are a later spec (user, 2026-12-09).
- **A review of the first draft** (2026-12-09) changed it in these points: disk indexes keep plain chunk ids inside
  the encrypted file (copies, tape and chain moves need them); files and records leave a repository in today's form
  (the exchange form), so every transfer path stays unchanged; repack keeps copying records verbatim through a raw
  read path; a repository with Object Lock never cleans up at open, because a deleted manifest under a lock is only a
  delete marker and may be an attack; retention calls always name a version id; bucket default retention is refused.

## Context

- **Visuals:** none.
- **References:** tape encryption (`TapeKeys`, the key list, the passphrase path through tape labels), the storage
  layer (`LocalDirectoryRepository`, `PackStore`, `ChunkCodec`), the S3 layer (`ObjectStoreBackend`, `S3ObjectStore`),
  the proxy repository protocol (`RepositoryHost`, `RemoteProtocol`), see references.md.
- **Product alignment:** roadmap item "Encryption and immutability at rest (own spec): for all repositories". The
  console's "unencrypted at the provider" chip stays for plain S3 repositories.
- **Lab:** RustFS 1.0.6 on the lab VTL VM (Object Lock since 1.0) and SILO (lock only when the bucket is created).

## Standards Applied

- console/help-and-hints — the key list, the encryption and lock fields, chips and warnings in the console.
- docs/manual-style — the S3, repository, key, copy-job and tape chapters, in English and German.
- Project rules — placeholders only, no vendor names, no code from commercial products, secrets never logged, tests
  niced.
