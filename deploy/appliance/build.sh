#!/usr/bin/env bash
# Builds the backup proxy appliance, based on Debian (not affiliated with the Debian project), from the Debian cloud
# image that managed proxy VMs use:
#   <out>/bdfu-proxy-appliance-<version>.tar.xz  the disk for managed proxy VMs (setting ManagedProxies:Image)
#   <out>/bdfu-proxy-appliance-<version>.ova     for deploying a proxy by hand in vCenter
#   <out>/SHA512SUMS, <out>/image-settings.json  the settings that make the server use the .tar.xz
# Needs curl, xz, GNU tar, qemu-img, util-linux, the .NET SDK, and root for customize.sh (through sudo unless root).
#   deploy/appliance/build.sh [--image <debian-…tar.xz>] [--out <folder>] [--version <version>] [--disk-gb <size>]
set -euo pipefail

# The Debian build of ManagedProxyImages.Pinned (a test keeps them equal).
debian_build=20261209-2687
debian_file=debian-13-genericcloud-amd64-${debian_build}.tar.xz
debian_url=https://cloud.debian.org/images/cloud/trixie/${debian_build}/${debian_file}
debian_sha512=241ebb6ed49df07ea170c385ffe28ccc0f1a0e383bf53ce9ebbfdd95bf996c07a7c45cb1704cd9144438ffae01be766da05eb6c8595b9da1a8922d021cab16e5

here=$(cd "$(dirname "$0")" && pwd)
image=
out=$PWD/appliance-out
version=appl-${debian_build}-$(git -C "$here" rev-parse --short=7 HEAD 2>/dev/null || date -u +%Y%m%d%H%M)
disk_gb=8
while [[ $# -gt 0 ]]; do
    case $1 in
        --image) image=$2; shift 2 ;;
        --out) out=$2; shift 2 ;;
        --version) version=$2; shift 2 ;;
        --disk-gb) disk_gb=$2; shift 2 ;;
        *) echo "Unknown option $1. Usage: build.sh [--image <debian-…tar.xz>] [--out <folder>] [--version <version>] [--disk-gb <size>]" >&2; exit 2 ;;
    esac
done

# The version goes into template names in the vCenter (the server checks the same).
if [[ ! $version =~ ^[a-z0-9][a-z0-9.-]{0,39}$ ]]; then
    echo "Version '$version': lower-case letters, digits, '.' and '-', at most 40 characters." >&2
    exit 2
fi

if [[ ! $disk_gb =~ ^[0-9]+$ ]] || (( disk_gb < 4 )); then
    echo "Disk size '$disk_gb' GiB: a whole number, at least 4." >&2
    exit 2
fi

sudo=
[[ $EUID -eq 0 ]] || sudo=sudo
name=bdfu-proxy-appliance-$version
mkdir -p "$out"
out=$(cd "$out" && pwd)
work=$(mktemp -d "$out/.work.XXXXXX")
trap 'rm -rf "$work"' EXIT

if [[ -z $image ]]; then
    image=$work/$debian_file
    echo "Downloading $debian_url"
    curl -fL --retry 3 -o "$image" "$debian_url"
fi

if [[ $(sha512sum "$image" | cut -d' ' -f1) != "$debian_sha512" ]]; then
    echo "$image is not Debian cloud build $debian_build: its SHA-512 differs from the pinned one." >&2
    exit 1
fi

echo "Debian cloud build $debian_build checked (SHA-512); extracting disk.raw."
tar -xJf "$image" -C "$work" disk.raw
$sudo "$here/customize.sh" "$work/disk.raw" "$version"

# The disk for managed proxy VMs, in the format of the Debian image (GNU tar with sparse entries, xz).
echo "Packing $name.tar.xz"
tar --format=gnu --sparse -C "$work" -cf - disk.raw | xz -T0 -6 > "$out/$name.tar.xz"

# The OVA's disk is as large as the VM's disk (the OVF declares the same capacity); cloud-init grows the file system.
echo "Writing $name.ova"
truncate -s "${disk_gb}G" "$work/disk.raw"
qemu-img convert -f raw -O vmdk -o subformat=streamOptimized "$work/disk.raw" "$work/disk.vmdk"
"${DOTNET:-dotnet}" run --file "$here/ova.cs" -- "$work/disk.vmdk" "$version" "$disk_gb" "$out/$name.ova"

(cd "$out" && sha512sum "$name.tar.xz" "$name.ova" > SHA512SUMS)
sha512=$(sha512sum "$out/$name.tar.xz" | cut -d' ' -f1)
cat > "$out/image-settings.json" <<JSON
{
  "ManagedProxies": {
    "Image": {
      "Version": "$version",
      "FileName": "$name.tar.xz",
      "Sha512": "$sha512"
    }
  }
}
JSON
echo "Done: $out/$name.tar.xz, $out/$name.ova. Settings for the server: $out/image-settings.json"
