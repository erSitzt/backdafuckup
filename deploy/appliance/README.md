# Proxy appliance

A backup proxy VM image based on Debian. backdafuckup is not affiliated with or endorsed by the Debian project.

It is the Debian cloud image that managed proxy VMs use (the build `ManagedProxyImages.Pinned` names), with:

- **open-vm-tools**: the vCenter sees the guest's addresses and can shut it down, and the OVF properties of a VM
  deployed from the OVA reach the guest.
- **unattended-upgrades**, as in the cloud image.
- **`bdfu-ovf-enroll.service`**: at the first start of a VM deployed by hand from the OVA, it runs the proxy's install
  command from the OVF property `bdfu.installCommand` and turns SSH off. In a managed proxy VM it does nothing; the
  seed CD enrolls it, as with the cloud image.

The agent is not in the image: the install command downloads the agent of the backup server it enrolls with, so the
proxy always runs the server's version.

The appliance is prepared, not yet part of releases, and the console does not offer it; the setting below selects it.

## Build

On Linux with `curl`, `xz`, GNU `tar`, `qemu-img`, util-linux, the .NET SDK and `sudo` (the customizing step mounts the
disk through a loop device and installs packages in a chroot, from the Debian mirrors):

```bash
deploy/appliance/build.sh --out appliance-out
# with a Debian cloud image downloaded already:
deploy/appliance/build.sh --image debian-13-genericcloud-amd64-20261209-2687.tar.xz --out appliance-out
```

It checks the Debian image against the pinned SHA-512 and writes:

| File | Use |
|---|---|
| `bdfu-proxy-appliance-<version>.tar.xz` | The disk for managed proxy VMs, in the form of the Debian image. |
| `bdfu-proxy-appliance-<version>.ova` | For deploying a proxy by hand in the vCenter (8 GiB disk, `--disk-gb` changes it). |
| `SHA512SUMS` | The checksums of both. |
| `image-settings.json` | The settings that make the backup server use the `.tar.xz`. |

The workflow `appliance` builds the same as an artifact: run it by hand under **Actions**; on `main` it runs when this
folder changes.

## Use it for managed proxy VMs

1. Copy `bdfu-proxy-appliance-<version>.tar.xz` into the image folder of the backup server: the console names it under
   **Sources → Virtualization**, at the vCenter's **Managed proxy VMs**. Or upload it with
   `PUT /api/managed-proxies/image`.
2. Add the section `ManagedProxies:Image` from `image-settings.json` to the server's `appsettings.json` and restart the
   server. Settings that cannot work stop the start, naming the setting.
3. The console shows the image as *from the server's settings*. The next deployment makes a template of it per
   datastore; proxy VMs that run are kept, templates of the former image are removed.

Without the section the server uses the pinned Debian cloud image again.

## Deploy a proxy by hand from the OVA

1. In the console, **Backup Proxies → Add proxy**, and copy the Linux install command.
2. In the vCenter, **Deploy OVF Template** with the OVA; map *VM Network* to a port group with DHCP from which the
   backup server is reachable; paste the install command into **Install command**.
3. Power on the VM. It enrolls within a few minutes (it tries again for 10 minutes while the server is not reachable)
   and appears under **Backup Proxies**.

The OVA has no properties for a static address: use DHCP, or managed proxy VMs.

## Licenses

The image consists of Debian packages under their own licenses, each in `/usr/share/doc/<package>/copyright` in the
image; the sources of these versions are at snapshot.debian.org. The files in this folder are under the license of this
repository.
