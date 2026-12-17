---
audience: [administrator]
group: administration
order: 12
---
# S3 repositories

A repository can be a folder of a bucket on S3-compatible object storage: AWS S3, a provider on the internet (Hetzner,
IONOS, Wasabi, Backblaze B2 and others) as a second fire compartment, or a service of your own (RustFS, Ceph, the S3
service of a NAS). It is a full [repository](glossary.md#repository): backup jobs write into it, copy jobs copy into and
out of it, and restores, verify, cleanups and tape jobs read from it directly.

This chapter is for administrators. You need the Administrator role, a bucket and an access key for it.

> [!WARNING]
> Choose a key under **Encryption** when you add the repository: then the provider sees only the sizes and the number of
> its objects (see [Encryption](repositories.md#encryption)). Without encryption the data lies in the bucket as it is, and
> only TLS protects it on the way; the console marks such a repository as **unencrypted at the provider**.

## Before you start

- The bucket exists. backdafuckup never creates or deletes a bucket. It works only below the folder you give it. A
  folder that holds other objects is refused; use an empty folder, or the folder of an existing backdafuckup repository.
- The access key may list, read, write and delete objects in that folder, and list and abort multipart uploads.
  Without the right to list them, uploads cut off by a failure stay in the bucket and the repository's maintenance log
  says so; a lifecycle rule of the bucket that aborts incomplete multipart uploads removes them then.
- The endpoint is reached over HTTPS from the backup server, or from the backup proxy that holds the repository.
  Its certificate is trusted by the system's certificate authorities, or you pin its key (a service with its own
  certificate).
- Local space for a cache. The server (or the proxy) keeps a cache of the repository's index and metadata on its own
  disk: about 32 bytes per MiB of every disk of every restore point. Everything in it can be rebuilt from the bucket.
- The provider's minimum storage time, if it bills one (for example 90 days): you enter it when you add the
  repository, so that backdafuckup does not rewrite data earlier than that.
- For [immutable restore points](#object-lock): a bucket made with S3 Object Lock. It can only be turned on when the
  bucket is made.

## Settings for common providers

| Service | Endpoint | Bucket in the path | Checksums only where S3 requires them | Notes |
|---|---|---|---|---|
| AWS S3 | `https://s3.<region>.amazonaws.com` | off or on | off or on | |
| RustFS, Ceph and other services of your own | the service's HTTPS address | on | on | With its own certificate: pin its key. |
| Hetzner, IONOS, Wasabi, Backblaze B2 | the provider's regional endpoint | on | on | Minimum storage time: see the provider (Wasabi: 90 days). |

Services without regions accept any region; keep `us-east-1`.

## Add an S3 repository

1. Open **Backup Infrastructure → Repositories** and select **Add repository**.
2. Choose **S3-compatible object storage**.
3. **Name:** a name for the repository.
4. **On:** **this backup server** talks to the bucket. Or choose a backup proxy, for example one in a DMZ with internet
   access when the backup server has none. Only proxies that can hold S3 repositories are listed. The proxy gets the keys
   from the server over its encrypted connection and keeps them in memory only.
5. **Endpoint (https)**, **Region**, **Bucket** and **Folder in the bucket**, for example `backups/site1`.
6. **Access key** and **Secret key**. The secret is stored encrypted and never shown again.
7. **Bucket in the path** and **Checksums only where S3 requires them**: set them as in
   the table above. Both are on by default.
8. **Space it may use (GiB)**: a quota. The console shows the free space against it, and the metrics
   use it. Without it the console shows "no limit".
9. **Repack packs only after (days)**: the provider's minimum storage time, or 0.
10. **Repack a pack from (% unused)**: from which share of unused data a partly used pack file is rewritten (20 to 100,
    50 by default). Each rewrite downloads and uploads the data again.
11. Set **Block size**, **Compression level** and **Pack file size** as for a directory (see
    [Block size, compression and pack size](repositories.md#block-size-compression-and-pack-size)).
12. **Encryption:** a key of the [key list](keys.md). The form chooses the first key; **None** stores the data
    unencrypted at the provider.
13. **Immutable restore points (S3 Object Lock):** optional, see [Immutable restore points](#object-lock). Choose
    **Lock mode** and **Immutable for (days)**. For compliance mode, tick the confirmation.
14. Select **Test** and read the result (see below).
15. Select **Add**.

When a proxy holds the repository, **Test** still runs from the backup server. If the server cannot reach the endpoint,
the test fails; add the repository anyway: the proxy checks the bucket again when it creates or opens the repository.

### What the test finds

**Test** reads the endpoint's certificate and looks into the folder:

| Result | What happens |
|---|---|
| The folder is empty | A new repository is created there. |
| The folder holds a repository | It is added, and its restore points are imported. |
| The folder holds other objects | It is refused. Choose another folder. |
| The folder holds an attacked repository | Its `repo.json` was deleted or overwritten while an earlier version is kept. Nothing is created or added there: [roll the repository back](#roll-back). |
| The certificate is not trusted | Check the certificate the result shows, then select **Pin this key**. This turns on **Trust a pinned certificate key** and fills in **SHA-256 of the certificate's public key**. |
| Another installation uses the repository | Tick **Take it over from …** only if that installation no longer uses it. |
| S3 Object Lock | A line shows whether the bucket has Object Lock and versioning, its default retention, and how far the clocks of the server and the service differ. With **Immutable restore points** on, the result also says why they are not possible in this bucket. |
| The endpoint is unreachable, or access is denied | The message names the cause: address, certificate or keys. |

Each backdafuckup installation renews a lease on its S3 repositories every minute. A repository whose lease is younger
than ten minutes is refused unless you take it over on purpose. Two installations must never write into the same
repository.

## Immutable restore points (S3 Object Lock) {#object-lock}

With S3 Object Lock nobody can delete or overwrite a restore point for a number of days after it is made: not
ransomware, not someone with the repository's access key, and in compliance mode not the provider's administrators
either. You choose it when you add the repository; it cannot be turned on, off or changed later.

**Prepare the bucket:**

- Make a new bucket with **Object Lock** at the provider. Object Lock also turns on versioning.
- Set **no default retention** on the bucket. backdafuckup locks what it writes itself; the bucket test refuses a
  bucket with a default retention.
- Give the access key no permission to bypass governance retention and none to change the bucket's Object Lock or
  versioning settings. Then even the key cannot remove what is locked.
- Keep the clock of the backup server (or proxy) right, for example with NTP. The lock times come from its clock; the
  bucket test refuses a difference of more than five minutes.

**Lock mode:**

| Mode | Who can delete a restore point before its time |
|---|---|
| Compliance (default) | Nobody, not even the provider's administrators. The time cannot be shortened. |
| Governance | Only a user with the permission to bypass governance retention. |

**Immutable for (days):** 1 to 3650. Choose at least as many days as the job keeps restore points, plus the time you
need to notice an attack.

**What happens then:**

- Each restore point and SQL Server backup is locked from its end for the days you chose. The list of restore points
  shows **immutable until …**, and **Delete restore point** is greyed out until then.
- Retention removes a restore point only after its time. Until then the job log says that it is kept.
- The data a restore point uses is locked at least as long. backdafuckup extends these locks about once a week, so
  pack files stay up to a week longer than the restore points that use them. Plan the bucket's space for that.
- The repository list shows **immutable *n* days (*mode*)** in the **Protection** column.

**When restore points disappear:** if restore points the console knows are gone from the bucket when the repository
is opened, someone deleted them outside backdafuckup. The repository row shows an error about it, and the restore
points stay in the console. Their locked versions are still in the bucket. Change the repository's access key at once,
then [roll the repository back](#roll-back).

If the repository's `repo.json` was deleted or overwritten as well, the repository does not open. Its row says that it
looks attacked and when `repo.json` was changed, on the service's clock. The attack may have begun earlier: roll it back
to a time before it, and check in the preview how many restore points come back.

## Roll back after an attack {#roll-back}

Someone with the repository's access key can hide objects behind delete markers, overwrite them with new versions, and
add objects of their own. The locked versions stay. **Roll back** makes the bucket folder look as it did at a time you
choose:

- Each object's version of that time becomes the current one again. Newer versions and delete markers are deleted.
  Where a newer version is locked, the version of that time is copied back over it.
- Objects written after that time are deleted, or hidden where they are locked.
- The index is rebuilt from the pack files when the repository opens next.

You need the Administrator role.

1. Change the repository's access key at the provider, then enter the new one under **Object storage settings…**. This
   works while the repository is attacked as well.
2. Open the repository's menu (**⋮**) and select **Roll back…**.
3. **Back to (local time):** a time after the last backup you want to keep and before the deletions.
4. Select **Preview** and read what would come back and what would be removed.
5. Select **Roll back** and confirm.

Run it when nothing uses the repository: it is refused while a job, a restore or a cleanup uses it, and the repository
stays closed until it ends. On a proxy, the proxy runs the rollback. Backups written after the chosen time are removed
as well, unless they are locked; choose the time with care.

## Change the settings of an S3 repository

Use this for new keys, a new name of the endpoint, another certificate trust, the quota or the repacking rules, or when
the repository's data was moved to another endpoint or bucket.

1. Open the repository's menu (**⋮**) and select **Object storage settings…**.
2. Change what you need. Leave **Secret key** empty to keep the stored secret.
3. Select **Test**, then **Save**.

Endpoint, bucket and folder must hold this very repository. It is opened again with the new settings. When a proxy holds
the repository, the new settings are kept only if the proxy can open the repository with them. Immutable restore points
stay as they were when the repository was added.

## What to expect from object storage

- Backups collect new data in pack files on the disk of the server (or of the proxy that holds the repository) and
  upload each pack when it is full. A restore point is complete once its last part is uploaded.
- Restores of whole VMs read large parts of a pack per request. Browsing files and instant recovery read piece by
  piece. Over the internet both are slower than from a directory.
- **Verify all data** downloads everything it checks. Some providers bill that as outgoing traffic.
- Cleanups delete pack files that nothing uses any more right away. A pack that is still partly used is rewritten only
  from the share of unused data you set, and only once it is older than the minimum storage time. At most 64 GiB are
  rewritten per run; the rest follows in later runs.

## Remove an S3 repository

Removing an S3 repository from the console keeps its data in the bucket. Adding the same folder again imports it with
its restore points. The steps are the same as for any repository:
[Remove a repository from the console](repositories.md#remove-a-repository-from-the-console).
