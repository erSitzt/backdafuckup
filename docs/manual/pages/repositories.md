---
routes: [/infrastructure/repositories]
manual: repositories#add-a-directory-repository
---
# Repositories

Where the backups are stored: directories on the backup server or on backup proxies, S3 buckets and scale-out
repositories, with their space and restore points.

## Everyone
- The filter buttons show one kind of repository; **Needs attention** shows those that are offline, 80 % full or more,
  in maintenance, or still store one file per chunk.
- **Space** shows the free space of each repository's volume, or its quota on S3.
- **Protection** of an S3 repository shows whether its data is encrypted, and **immutable *n* days** when its restore
  points are kept with S3 Object Lock.

## Operator
- **Import restore points missing in the catalog** in a repository's menu (**⋮**) adds restore points that are in the
  repository but not in the console, for example after the database was restored.

## Administrator
- **Add repository** adds a directory of this server or of a backup proxy, or a folder of an S3 bucket. A directory that
  already holds a repository is imported with its restore points. **Encryption** encrypts a new repository with a key
  of **Administration → Settings**, tab **Keys**.
- **Add extent (makes it a scale-out repository)…** spreads a repository over several volumes.
- **Remove unreferenced data now** frees the space of deleted restore points at once.
- **Roll back…** of an S3 repository with immutable restore points brings its bucket folder back to how it was at a
  time you choose, after objects were deleted or overwritten outside backdafuckup. **Preview** first.
- **Remove from the console (data is kept)** forgets a repository; add the same path again to import it.
