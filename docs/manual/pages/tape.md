---
routes: [/infrastructure/tape]
manual: tape
---
# Tape

Tape libraries and standalone drives with their cartridges, the media pools and keys, tape jobs, the copies on tape and
the tape agents.

## Restore operator
- On **On tape**, **Bring back…** reads a copy into a repository as a restore point of its own.
- **Restore VM…** restores a VM straight from tape, through a cache on the backup server.

## Operator
- **Inventory** reads where every cartridge is. Select a cartridge to load it into a drive (**Load into** and the
  drive's name), **Unload** it or **Export to a mail slot**; **Import** shows when cartridges wait in the mail slots.
- On **Media**, a cartridge's menu reads its label or marks it free or damaged.
- **Run now** on **Tape jobs** starts a tape job.

## Administrator
- **Add library** scans this server, a tape agent or a backup proxy for changers and drives.
- **Media pools** holds the pools. Their keys are under **Administration → Settings**, tab **Keys**; download each key
  file there and keep it apart from the tapes.
- **Add tape job** copies restore points of backup jobs into a pool. **Tape agents** adds Linux hosts whose libraries
  the server cannot reach itself.
