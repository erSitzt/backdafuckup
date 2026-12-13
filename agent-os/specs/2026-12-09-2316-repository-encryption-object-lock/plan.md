# Plan: Repository encryption at rest and S3 Object Lock

## Context

Repositories store everything in clear today.
- **On S3:** the bucket holds byte for byte what a folder repository holds:
  - chunk contents;
  - unkeyed SHA-256 chunk ids, which let anyone confirm known content;
  - plaintext manifests with VM names;
  - object names like `restore-points/<computer>/<timestamp>_<id>/`.

  The console marks these repositories "unencrypted at the provider".
- **Local and proxy disks:** a stolen disk gives everything away.
- **Deletion:** nothing protects a repository against deletion with stolen credentials, for example by ransomware.

The roadmap names the next step: "Encryption and immutability at rest (own spec): for all repositories". The S3 spec 2026-11-27-0924 left room for it: the BDCK flag bit 0 "encrypted", the pack header flags, and write-once objects. The tape code already has the crypto to reuse: `src/Backdafuckup.Tape/Crypto/TapeKeys.cs`, with Argon2id, HKDF, AES-256-GCM, fingerprint and key file.

## Decisions (user, 2026-12-09)

- **Encryption for every repository kind:** server folders, proxy disks (Linux/Windows), S3 held by the server or a proxy, and scale-out. It is chosen when a repository is created.
  - Existing repositories stay unencrypted.
  - Their data moves with a copy job into a new encrypted repository; nothing is converted in place.
- **Keys like tape keys:**
  - named keys with a fingerprint, derived from a passphrase with Argon2id;
  - the key file is offered once;
  - **one shared key list** for tape and repositories;
  - a new server opens an encrypted repository with the key file or the passphrase.
- **What the provider and a thief see:** only sizes and counts. Contents, chunk ids, manifests and indexes are encrypted or keyed, and object and file names are opaque.
- **S3 Object Lock is part of this spec:**
  - the mode is chosen per repository, Compliance or Governance, with Compliance as the default;
  - each repository has its own immutability period in days. A restore point cannot be deleted for that long, and retention deletes it only afterwards.
- **Out of scope:** hardened Linux repositories (immutable files that the proxy itself refuses to delete) get their own spec later.

## Design

### Keys
- `TapeKeyEntity` becomes the shared key list.
  - The API is `/api/keys`; `/api/tape/keys` stays as an alias.
  - In the console it moves to **Settings → Keys**. The tape and repository forms link there.
- Reused from `TapeKeys`:
  - KEK derivation, fingerprint and key file;
  - `ProtectedKek` via `CredentialProtector`, which the key ring export already covers.
- A key cannot be deleted while a pool, a kept set, a repository or an extent uses it.
- "Add existing key by passphrase" also tries the KDF parameters of probed or opened repositories, not only those of tape labels.
- **Key hierarchy:**
  - master key = `HKDF(KEK, salt = repositoryId, "bdfu-repo-v1")`;
  - five subkeys from the master key via HKDF-Expand: id, data, file, name and check.
- **Where the keys travel:**
  - Proxies get the **master key only, never the KEK**, as `RepositoryKeyArgs` in `OpenArgs`/`CreateArgs`. Its `ToString` hides the key.
  - Agents get no key. They keep sending plain SHA-256 ids and plaintext BDCK records over TLS.

### Format of an encrypted repository (FormatVersion 3)
- **`repo.json`** stays readable and holds:
  - `features: ["encryption-v1", "object-lock-v1"]`, whichever apply;
  - `encryption {algorithm, fingerprint, kdf, memoryKiB, iterations, parallelism, salt, check}`, where `check` is an HMAC of the descriptor under the check key. It catches a wrong key and a tampered `repo.json`.
- **Version rule:** v3 for **either** feature, so old servers and proxies refuse such a repository. Unencrypted repositories stay v2: the default `CurrentFormatVersion` is **not** bumped. Checks of the form `== PackFormatVersion` become "is packed".
- **Keyed ids:** `HMAC(idKey, sha256)`, used only in pack record prefixes, pack trailers and index segments.
  - Inside the process everything stays plain. `StorageId()` is applied once, at the entry points of `LocalDirectoryRepository`.
  - Internals follow that one id kind consistently: stripes, `_protected`, GC marks, `TryReuseChunk`, `PlanRead`, verify and salvage.
  - GC deduplicates its marks before keying them.
- **Records:**
  - The stored BDCK keeps flag bit 0 set, with payload = AES-256-GCM.
  - The key is per chunk: `HKDF-Expand(dataKey, keyedId)`.
  - The nonce is a random 96-bit value. A deterministic nonce would be unsafe, because the same id can come with different compressed payloads.
  - The additional data is keyed id ‖ header.
  - Repack copies records verbatim through a new raw read path. The header check is split in two: incoming records must have flags 0; stored records may have bit 0 only in encrypted repositories.
  - `PackFormat.Salvage` gets a validator.
- **Files (new BDEF format):** manifests, BDIX, tree and SQL indexes, and blobs.
  - Each file has a random salt, and its key is HKDF of the file key with that salt.
  - The file is sealed in 4 MiB segments with AES-GCM, so it stays streamable.
  - The additional data binds the area, folder, logical name, segment number and a last-segment flag.
  - BDIX files keep **plain ids** inside the encrypted file, so copy, tape and chain moves keep working.
- **Integrity:** the manifest's `Sha256` values stay, computed over the logical plaintext.
- **Index segments:**
  - a MAC under the file key;
  - if a segment is damaged or tampered with, it is rebuilt from the pack trailers (already possible today).
- **Opaque names:**
  - the folder is `restore-points/<h[0..2]>/<h>/` with `h = HMAC(nameKey, "rp" ‖ rpId)`, and SQL backups follow the same pattern;
  - file names are `HMAC(nameKey, h ‖ logicalName)`;
  - `SyncObjectsAsync`, `RemoveLeftoversAsync`, `CheckObject` and the import map through the decrypted manifest.
- **Packs only:** encrypted repositories have no loose `chunks/` (they are named by plain id).
- **S3 cache:** the cache mirrors the encrypted bytes.

### Exchange form (between repositories and processes)
- **Files** leave and enter a repository in today's v2 form: plaintext manifest, zstd BDIX with plain ids, `.zst` blobs and logical names. `Transfer.cs`/`Sql.cs` decrypt on export and encrypt on import.
- **Records** go out as plaintext BDCK.
- **Unchanged as a result:**
  - copies in both directions (plain ↔ encrypted);
  - tape;
  - copy-push between proxies;
  - scale-out chain moves;
  - old proxies as sources.
- **Warnings:**
  - copying from an encrypted repository to an unencrypted target;
  - a tape job from an encrypted source into an unencrypted pool.
- **Plaintext caches stay out of scope and are documented:** the tape-restore cache, instant recovery and file-level restore.

### Server and proxies
- **Data:** `BackupRepositoryEntity.EncryptionKeyId` (foreign key, restrict) and `EncryptionFingerprint`, plus a migration.
- **Creating:** the create endpoints (local, proxy disk, S3 on the server or a proxy) take a key, with the S3 form pre-selecting encryption.
- **Opening:** `EngineInfrastructure.OpenAsync` derives the master key.
- **Proxies:**
  - capability `repository-encryption-v1`, checked on **create and on open** (today an existing proxy-held S3 repository opens without a check);
  - after create or open, the descriptor must match what was asked;
  - new `RepoOp.Describe`, which reads `repo.json` without opening it, for imports on a proxy.
- **Typed errors:** `RepositoryKeyRequiredException(fingerprint, kdf, repoId)` and `RepositoryKeyMismatchException`. The repository shows "key needed: F353-…" and offers to add the key.
- **Scale-out:** one key on the scale-out repository. Every extent derives its own master key. Mixing encrypted and unencrypted extents is refused.

### S3 Object Lock
- **Probe:** the probe requires a bucket with Object Lock and versioning enabled. It refuses:
  - a **bucket default retention**;
  - clock skew to the S3 `Date` header above 5 minutes.
- **Settings:** `ObjectStoreSettings.ObjectLockMode` and `ImmutableDays` (1–3650).
  - Compliance must be confirmed explicitly.
  - Proxies need capability `repository-object-lock-v1`.
- **What gets locked:**
  - packs: `now + N + G`, with G = 7 days, so that each pack is extended only about once a week;
  - restore-point files, SQL files and the manifest: `commit + N + G`;
  - `repo.json`: extended like a pack.
- **What stays unlocked:** index segments and `owner.json`.
  - Their old versions are deleted by version id.
  - The lease heartbeat therefore leaves no 1,440 versions a day behind.
- **Retention ledger:** pack → (version id, lock-until), kept as an unlocked object `index/retention` with a local copy.
  - Retention calls always name a version id (from the PUT response).
  - Without it, an attacker's overwrite would get locked instead.
- **Commit:**
  1. After `SealForCommitAsync`, walk the restore point's final indexes and trees. This includes CBT ranges taken over unchanged.
  2. Collect the set of packs they use.
  3. Extend every pack whose lock ends before `commit + N`.
  4. Only then put the manifest. A failed extension fails the commit.
  5. GC deletes only under `_retentionLock`, after checking the lock-until again.
- **GC:**
  - it repacks only packs whose lock has expired;
  - it deletes by version id after expiry;
  - it purges only versions the repository recorded itself, never all noncurrent versions.
- **Deleting restore points:**
  - The manifest and the database get `ImmutableUntilUtc`.
  - Retention postpones a restore point until then. A manual delete is answered with 409 "immutable until …".
  - Removing the repository is guarded.
  - The storage layer refuses such deletes itself.
- **Attack detection:** with a lock, open never cleans up leftovers. If manifests the catalog knows are missing, the repository raises an alarm, points to recovery and does not drop them from the database.
- **Recovery:** `ObjectStoreRollback(T)` runs with the repository offline. For each key it:
  - deletes newer versions and delete markers where that is allowed;
  - otherwise copies the good locked version back as current;
  - then rebuilds the index segments.

  It comes with an admin action and an endpoint.
- **New `IObjectStore` operations:**
  - lock and version-id variants of Put/PutFile (including multipart);
  - Head returning version and lock;
  - `GetLockConfiguration` and `GetVersioning`;
  - `ExtendRetention(key, versionId, until, mode)`;
  - `ListVersions`, `DeleteVersion` and `CopyVersion`.

  They are implemented in `S3ObjectStore` (AWSSDK.S3 4.0 has them all) and in `FakeObjectStore`, which gains versions, delete markers and lock enforcement with a `TimeProvider`.
- **Probe object:** `.bdfu-probe-*` is deleted by version id. "Empty" is judged with ListVersions.

### Console and manual
- **Settings → Keys:** the shared list, plus the warning when a key's key file has not been downloaded yet.
- **Repository forms (all kinds):** "Encryption: none / key …" with "New key…".
- **S3 form:** an Object Lock block (on/off, mode, days) and the probe result showing lock, versioning, default retention and clock.
- **Lists:** chips "encrypted (F353-…)" and "immutable 30 days (compliance)". The chip "unencrypted at the provider" stays on plain S3 repositories.
- **Restore points:** "immutable until …" in the list and in delete dialogs.
- **Manual (EN + DE, `translated-from`):**
  - the S3 chapter (encryption, Object Lock, preparing the bucket, recovery);
  - repositories (encryption for all kinds);
  - keys (a shared section; the tape chapter points there);
  - server (key ring);
  - copy jobs and tape (warnings).
- **Field hints and page help** follow `console/help-and-hints`.

## Tasks

### Task 1: Save spec documentation
Create `agent-os/specs/2026-12-09-2316-repository-encryption-object-lock/` with:
- `plan.md`, `shape.md`;
- `standards.md`: `console/help-and-hints`, `docs/manual-style`, project rules;
- `references.md`:
  - `TapeKeys.cs`, `TapeCatalogService.cs`;
  - `LocalDirectoryRepository*.cs`, `PackStore.cs`, `PackFormat.cs`, `ChunkCodec.cs`;
  - `ObjectStoreBackend.cs`, `S3ObjectStore.cs`, `RepositoryHost.cs`/`RemoteProtocol.cs`;
  - `EngineInfrastructure.cs`;
  - spec 2026-11-27-0924.

Roadmap entry "in progress". Commit.

### Task 2: P0, preparation without behavior change
- `StorageId()` at the entry points of `LocalDirectoryRepository`.
- Split the header check.
- Raw read path in `PackStore`; validator for `PackFormat.Salvage`.
- One function for logical → physical file names and folder names; enumerate through the manifest.
- "is packed" instead of `== PackFormatVersion` (`LocalDirectoryRepository.cs:164,169,195`, `ObjectStoreRepository.cs:70`, `RepositoryVolumes.cs:35`).
- The full suite stays green.

### Task 3: P1, crypto primitives
- `src/Backdafuckup.Storage/Crypto/`: `RepositoryKeys`, `RecordCipher`, `FileCipher` (BDEF).
- Descriptor fields in `Core/Repository/Manifest.cs`.
- Tests:
  - known-answer vectors;
  - bit flips in header, nonce, ciphertext, tag and additional data are caught;
  - BDEF truncation and swaps are caught;
  - a wrong key is caught by the check;
  - zero id stays zero;
  - Argon2 is kept out of hot tests.

### Task 4: P2, encrypted `LocalDirectoryRepository`
- Records, BDEF files, opaque names, packs only.
- Export and import in the exchange form.
- GC and verify on keyed ids.
- Tests:
  - encrypted subclasses of the contract and pack tests;
  - a **"thief scan"** over every byte under the root (VM name, disk key, known chunk contents, plain SHA-256 ids, `yyyyMMddT`);
  - copier round trip plain → encrypted → plain;
  - tape transfer;
  - repack leaves the ciphertext byte for byte identical;
  - salvage;
  - `ManifestCompatibilityTests` for v2.

### Task 5: P3, keys on the server, local and proxy-disk repositories
- Shared key list (`/api/keys`, Settings → Keys, delete guard, passphrase via repository descriptors).
- Entity fields and migration; create and open with a key.
- Proxy: `RepositoryKeyArgs`, `RepoOp.Describe`, capability check on create and open.
- Copy and tape warnings; console forms and chips.
- Tests:
  - API integration: encrypted local repository → backup → restore; key deletion blocked; a fresh database imports by key file **and** by passphrase; a missing key gives a clear state;
  - Storage: encrypted `RemoteRepositoryContractTests`, and an old proxy refused on create and open.
- Manual EN/DE.

### Task 6: P4, encrypted S3 and scale-out
- `ObjectStoreRepository` accepts v3; naming in Sync, Leftovers and CheckObject; probe returns the encryption block; import on a proxy via Describe.
- Scale-out key and extents.
- Tests:
  - encrypted `ObjectStoreRepositoryContractTests`/`S3RepositoryContractTests` (Fake, RustFS container);
  - a **"provider scan"** over the fake keys and bytes;
  - scale-out with two encrypted extents (one on a proxy), chain move → restore, a different key refused.
- Manual.

### Task 7: P5, Object Lock primitives
- New `IObjectStore` operations in `S3ObjectStore` and `FakeObjectStore`; `S3TestServer` with a lock bucket.
- Tests:
  - lock PUT;
  - DELETE without a version → marker;
  - deleting a locked version → refused;
  - extend allowed, shorten refused (Compliance);
  - Governance without bypass refused;
  - If-None-Match on a versioned bucket;
  - checksums with `WHEN_REQUIRED`.

### Task 8: P6, Object Lock in the repository
- Settings, probe checks, capability.
- Lock writes, retention ledger, commit-time extension.
- GC, retention, manual delete and removal all respect the lock; no cleanup at open; the alarm.
- Version cleanup for `owner.json` and segments.
- Console (S3 block, chips, delete dialogs) and manual.
- Tests (Fake + `FakeTimeProvider`):
  - an immutable point cannot be deleted;
  - an unreferenced locked pack is kept and deleted after expiry;
  - a CBT incremental extends the old base pack;
  - GC racing with a commit;
  - an attacker deletes or overwrites objects → the data survives;
  - `owner.json` versions are purged.

### Task 9: P7, recovery, lab and wrap-up
- `ObjectStoreRollback(T)` with endpoint and console action, plus tests.
- **Lab runbook rows S6 ff.**
  - **RustFS** (supports Object Lock since 1.0; test PutObjectRetention) **and SILO** (lock only at bucket creation).
  - **Bucket and access:** a lock bucket, and an access key **without** `BypassGovernanceRetention`, `PutBucketObjectLockConfiguration` or `PutBucketVersioning`.
  - **Encrypted repositories:**
    - encrypted with lock, on the server and on the test proxy;
    - an encrypted local repository and a proxy disk;
    - a copy plain → encrypted (the migration path);
    - a tape job from an encrypted repository.
  - **Bucket inspection:** look at the bucket with `rc`/`mc ls --versions` (only sizes and opaque names).
  - **Attack and recovery:** an attack by deleting and overwriting, then rollback.
  - **Lock expiry:** N = 1 day to test expiry.
  - **Throwaway server:** import by key file and by passphrase, then a full verify.
  - **Old proxy:** refused.
- A real provider only with your OK.
- Full suite, scan for internal names, commit, push, deploy when idle, CI check (including Windows). Memory, roadmap "done".

## Verification
- **Unit and contract tests** per phase:
  - crypto vectors and tampering;
  - encrypted contracts (local, remote, fake S3, RustFS container);
  - thief and provider scans;
  - lock semantics with `FakeTimeProvider`.
- **API integration tests:** keys, import by key file and passphrase, retention and delete under lock, refusal of old proxies.
- **Full suite** via `scripts/test.sh`; CI green on Linux, Windows and the integration tests.
- **Live:** the lab runbook (Task 9), especially:
  - the bucket shows neither names nor plaintext;
  - an attack cannot remove a locked restore point;
  - rollback brings everything back;
  - a new server reads everything with only the passphrase.

## Implementation notes

Where the code differs from the design above, and why.

- **P0–P2 (2026-12-09):**
  - **BDEF files are sealed whole** (one AES-GCM message per file), not in 4 MiB segments. Manifests, indexes and blobs are
    read whole anyway, so segments would add format without a reader that streams. A later format can add segments under
    a new BDEF version.
  - **Object directory names** are the object id encrypted with the name key (one AES block, `<n[..2]>/<n>`), not an
    HMAC: the repository maps a directory back to its id without reading the manifest (open, leftovers, recovery).
  - **`manifest.json` and `manifest.deleted` keep their names** inside the opaque directory; every other file name is
    `HMAC(nameKey, id ‖ name)`. The names say only that a directory is a restore point, which its place says anyway.
  - **No separate raw read path:** repack and moves already copy stored records as they are, so a sealed record moves
    byte for byte (tested).
  - **No MAC on index segments yet:** a segment maps keyed ids to places in packs; a changed segment points at records
    whose sealed bytes then fail to open, which the read path reports as damaged. To revisit with Object Lock (P6).
  - **Ids:** inside the repository only keyed ids are used for packs (prefixes, trailers, segments, stripes, protection,
    GC marks). BDIX, trees and SQL indexes keep plain ids inside their encrypted files.
- **P3 (2026-12-10):**
  - **No `RepoOp.Describe`:** a create that finds an encrypted repository at its location (on the server or on a proxy)
    answers with `RepositoryKeyRequiredException`, which carries the descriptor's encryption block across the remote
    protocol. The server looks the key up by fingerprint and creates again with it; without one it answers 409 with the
    fingerprint. One round trip less, and no operation that reads a repository without opening it.
  - **Wanted keys live in memory:** the KDF parameters of repositories that asked for a key are kept by the running
    server only (bounded and checked for plausibility, as `repo.json` is untrusted). After a restart, adding the
    repository again asks again.
  - **A catalogued repository without its key** (catalog restored without keys) is offline with "key needed"; once the
    key is added, the next open finds it by fingerprint and records it.
  - **The key list** keeps its table and DTO names (`TapeKeyEntity`, `TapeKeyDto`); only the API and the console moved.
  - **Scale-out extents** are not key-aware yet: that is P4.
- **P4 (2026-12-10):**
  - **S3 needed no code of its own:** the object store mirrors the local layout, so the opaque names and sealed files
    of P2 are what the provider gets; sync, leftovers and checks already work on the opaque directory names. P4 adds
    the tests: a provider scan over every object of a fake bucket (and a new cache that opens only with the key), the
    repository contract on RustFS encrypted, and the API path against RustFS (create, import by fingerprint, refusal
    without the key, the key file brings it back).
  - **Scale-out:** the scale-out repository takes the key of the repository it was made from; every new extent is
    created with that key (a master key per extent), on the server or on a proxy. A directory holding a repository
    without encryption or with another key is refused (409), as is an agent without `repository-encryption-v1`.
- **P5 (2026-12-10):**
  - **A second interface:** `IVersionedObjectStore : IObjectStore` holds the version and lock operations, so a store
    without versions stays as it was. Versions are named by id everywhere; a bucket without versioning answers "null".
  - **Lock refusals differ by service:** AWS answers 403 AccessDenied, services of the S3 API family 400 InvalidRequest
    "Object is WORM protected"; both become `ObjectLockedException`.
  - **The service's clock** comes from the Date header of a HEAD on the endpoint.
  - Tested on the fake store (with a fake clock), RustFS and SILO: lock PUT, delete marker, refused delete by id,
    retention only grows, Governance without the bypass permission, expiry, If-None-Match on a versioned bucket, a
    multipart upload locked, a bucket without Object Lock.
- **P6 (2026-12-10):**
  - **Lock lengths:** packs and `repo.json` are locked for N + G (G = 7 days), so a pack is extended about once a
    week. Restore-point and SQL files and the manifest are locked exactly N days from the commit, without G: retention
    can delete them the moment the console says "immutable until".
  - **Commit:** the walk over the restore point's chunks (including blocks taken over unchanged) finds their packs
    through the pack index and extends what ends too early, under the repository's GC gate, before the manifest goes up.
    The manifest carries `ImmutableUntilUtc`; the catalog copies it.
  - **The retention ledger** (`index/retention`, unlocked) maps each locked key to its version id and lock end. When it
    is missing or damaged it is rebuilt from `ListVersions("packs/")` (the oldest version of a key); the lock end of a
    rebuilt entry is read with one HEAD when it is needed. Old versions of the ledger are deleted after each save.
  - **Clock margin:** a lock counts as ended only five minutes after its end, against skew between the server and the
    service.
  - **GC** keeps a locked pack (its dead bytes count as unused) and deletes an expired one by its recorded version id,
    after checking the lock again under the gate.
  - **Removal of a repository** only forgets catalog rows; its data stays in the bucket, so it needs no guard.
  - **No index-segment MAC:** segments stay unlocked and are rebuilt from pack trailers; a tampered segment leads to
    records that fail to open, as in P2. Recovery (P7) rebuilds them.
  - **The alarm** is computed when the repository opens (Available restore points the catalog knows that the bucket's
    listing lacks) and kept in memory; the repository list shows it as its error. It points to "Roll back" (P7).
  - **Proxies:** `repository-object-lock-v1` is checked on create and on open, like encryption.
  - The proxy's repository connection treats any failure while it stops as the end (a test host aborts a connection
    half-way with an exception of its own; this made a proxy test flaky).
- **P7 (2026-12-10):**
  - **Rollback** (`ObjectStoreRollback`) works key by key on the listing of versions: the version current at the chosen
    time becomes current again (newer versions and delete markers deleted by id, or the old version copied back with its
    lock over a newer locked one); keys made later are deleted, or hidden behind a delete marker when locked. The index
    (segments and ledger) is dropped and rebuilt from the pack trailers on the next open; the lease is left alone. It
    refuses a bucket without versioning or Object Lock (there a "version" is the object itself) and a time in the future.
  - **A preview** runs the same walk with one HEAD per newer version to tell locked ones, and changes nothing. The
    console enables *Roll back* only after a preview of the same time.
  - **On a proxy** the proxy runs it (`RepoOp.RollbackObjectStore`, part of `repository-object-lock-v1`, which was not
    released before), as only the proxy may reach the bucket. The server closes the repository for it like for
    maintenance (refused while it is in use) and drops the local cache; the next open checks the catalog again.
  - **Known limit:** after a copy-back over a locked version, the rebuilt ledger records the oldest version of that
    pack, so garbage collection later deletes that one and leaves the copy as a leftover; only an attacker who locks
    their own overwrites causes it.
  - **Lab runbook rows S13–S25** (S6–S12 belong to the scale-out section).
- **Lab (2026-12-10), S13–S23 passed; S19 waits for the lock day, S24 not run live (covered by tests); S25 (S13 and S14
  on SILO) passed 2026-12-13.**
  Found and fixed on the way:
  - **The bucket test** asked for the compliance confirmation before anything was created (`ae9f391`).
  - **The lease** of an encrypted repository named the backup server's machine; it now names "an installation of
    backdafuckup" with the first 8 hex digits of its id (`a362da9`).
  - **An attack that deletes or overwrites `repo.json`** left the repository with "repo.json is missing", the test with
    "holds other objects", and new keys could not be saved. `ObjectStoreRepository.FindHiddenAsync` finds the newest
    readable earlier version of `repo.json`; the open throws `RepositoryTamperedException` (it crosses the proxy
    connection with its repository id and time), which becomes the repository's alarm; the test reports "Attacked";
    the settings can be saved for that very repository; nothing new is created over it (`2970c81`). The time it names
    is when `repo.json` changed: the attack may have begun earlier, so the message and the manual say "at the latest".
