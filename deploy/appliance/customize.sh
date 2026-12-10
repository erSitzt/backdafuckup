#!/usr/bin/env bash
# Turns the disk of the Debian cloud image into the proxy appliance, in place: open-vm-tools (VMware Tools: the
# vCenter sees the guest's addresses and can shut it down; the OVF properties reach the guest), unattended-upgrades and
# the first-start service that enrolls an appliance deployed by hand. Called by build.sh; needs root (loop device,
# mount, chroot) and network access to the Debian mirrors.
#   customize.sh <disk.raw> <version>
set -euo pipefail

if [[ $# -ne 2 ]]; then
    echo "Usage: customize.sh <disk.raw> <version>" >&2
    exit 2
fi

if [[ $EUID -ne 0 ]]; then
    echo "customize.sh needs root (loop device, mount, chroot)." >&2
    exit 1
fi

disk=$1
version=$2
here=$(cd "$(dirname "$0")" && pwd)

# Partition 1 is the root file system of the Debian cloud images (14 BIOS boot, 15 EFI). An offset loop device needs
# no partition device nodes, which a container does not get.
read -r start sectors < <(partx --noheadings --output START,SECTORS --nr 1 "$disk")
root=$(mktemp -d)
loop=$(losetup --find --show --offset $((start * 512)) --sizelimit $((sectors * 512)) "$disk")
cleanup() {
    for m in run sys proc dev; do
        mountpoint -q "$root/$m" && umount -l "$root/$m"
    done
    mountpoint -q "$root" && umount "$root"
    losetup -d "$loop" 2>/dev/null || true
    rmdir "$root"
}
trap cleanup EXIT

mount "$loop" "$root"
if [[ ! -f "$root/etc/debian_version" ]]; then
    echo "Partition 1 of $disk holds no Debian root file system." >&2
    exit 1
fi

echo "Customizing Debian $(cat "$root/etc/debian_version") in $disk as appliance $version."
mount --bind /dev "$root/dev"
mount -t proc proc "$root/proc"
mount -t sysfs sysfs "$root/sys"
mount -t tmpfs tmpfs "$root/run"

# The image's resolv.conf points into /run (systemd-resolved); the build host's resolver serves the chroot meanwhile.
mv "$root/etc/resolv.conf" "$root/etc/resolv.conf.appliance"
cp /etc/resolv.conf "$root/etc/resolv.conf"
# No service starts inside the chroot.
printf '#!/bin/sh\nexit 101\n' > "$root/usr/sbin/policy-rc.d"
chmod 0755 "$root/usr/sbin/policy-rc.d"

chroot "$root" env DEBIAN_FRONTEND=noninteractive apt-get update -q
chroot "$root" env DEBIAN_FRONTEND=noninteractive apt-get install -y -q --no-install-recommends open-vm-tools unattended-upgrades
chroot "$root" apt-get clean
rm -rf "$root"/var/lib/apt/lists/*

install -m 0755 "$here/files/bdfu-ovf-enroll" "$root/usr/local/sbin/bdfu-ovf-enroll"
install -m 0644 "$here/files/bdfu-ovf-enroll.service" "$root/etc/systemd/system/bdfu-ovf-enroll.service"
chroot "$root" systemctl enable bdfu-ovf-enroll.service open-vm-tools.service
printf '%s\n' "$version" > "$root/etc/backdafuckup-appliance"

rm -f "$root/usr/sbin/policy-rc.d"
rm "$root/etc/resolv.conf"
mv "$root/etc/resolv.conf.appliance" "$root/etc/resolv.conf"
# Every VM made from it gets its own machine id at its first start.
if [[ -s "$root/etc/machine-id" ]]; then
    : > "$root/etc/machine-id"
fi

for m in run sys proc dev; do
    umount -l "$root/$m"
done

# Freed blocks become holes in disk.raw again, so the archive stays small.
fstrim "$root" || echo "fstrim failed; the archive is larger, nothing else changes." >&2
echo "Appliance $version: $(du -h --apparent-size "$disk" | cut -f1) disk, $(du -h "$disk" | cut -f1) allocated."
