using System.Formats.Tar;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace Backdafuckup.VSphere;

/// <summary>A user-configurable OVF property: the vCenter's deploy wizard asks for it, the guest reads it from <c>guestinfo.ovfEnv</c>.</summary>
public sealed record OvfProperty(string Key, string Label, string Description);

/// <summary>A virtual machine with one disk (streamOptimized VMDK), one VMXNET3 card and a paravirtual SCSI controller.</summary>
/// <param name="DiskCapacityBytes">The disk's size in the VM, at least the VMDK's own capacity.</param>
public sealed record OvfAppliance(
    string Name,
    string Product,
    string Version,
    string GuestId,
    int Cpus,
    int MemoryMb,
    long DiskCapacityBytes,
    IReadOnlyList<OvfProperty> Properties);

/// <summary>
/// Writes an OVA for deploying a VM by hand in vCenter: the OVF 1.0 descriptor (DMTF DSP0243), its manifest of SHA-256
/// sums and the disk, in this order in a ustar archive (DSP0243 section 5.3). Properties travel through the
/// <c>com.vmware.guestInfo</c> transport, so the guest reads them with VMware Tools.
/// </summary>
public static class VSphereOvf
{
    private static readonly XNamespace Ovf = "http://schemas.dmtf.org/ovf/envelope/1";
    private static readonly XNamespace Rasd = "http://schemas.dmtf.org/wbem/wscim/1/cim-schema/2/CIM_ResourceAllocationSettingData";
    private static readonly XNamespace Vssd = "http://schemas.dmtf.org/wbem/wscim/1/cim-schema/2/CIM_VirtualSystemSettingData";
    private static readonly XNamespace Vmw = "http://www.vmware.com/schema/ovf";
    private static readonly XNamespace Xsi = "http://www.w3.org/2001/XMLSchema-instance";

    /// <summary>The network name in the descriptor; the deploy wizard maps it to a port group.</summary>
    public const string NetworkName = "VM Network";

    /// <summary>The OVA of <paramref name="appliance"/> with the disk <paramref name="vmdkPath"/> (streamOptimized).</summary>
    public static async Task WriteOvaAsync(string vmdkPath, OvfAppliance appliance, string ovaPath, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(appliance);
        var disk = $"{appliance.Name}-disk1.vmdk";
        var vmdkBytes = new FileInfo(vmdkPath).Length;
        var descriptor = Descriptor(appliance, disk, vmdkBytes);
        byte[] vmdkHash;
        var vmdk = new FileStream(vmdkPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, useAsync: true);
        await using (vmdk.ConfigureAwait(false))
        {
            vmdkHash = await SHA256.HashDataAsync(vmdk, cancellationToken).ConfigureAwait(false);
        }

        var manifest = Manifest([($"{appliance.Name}.ovf", SHA256.HashData(descriptor)), (disk, vmdkHash)]);
        var output = new FileStream(ovaPath, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20, useAsync: true);
        await using (output.ConfigureAwait(false))
        {
            var tar = new TarWriter(output, TarEntryFormat.Ustar, leaveOpen: true);
            await using (tar.ConfigureAwait(false))
            {
                await AddAsync(tar, $"{appliance.Name}.ovf", new MemoryStream(descriptor), cancellationToken).ConfigureAwait(false);
                await AddAsync(tar, $"{appliance.Name}.mf", new MemoryStream(manifest), cancellationToken).ConfigureAwait(false);
                var source = new FileStream(vmdkPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, useAsync: true);
                await using (source.ConfigureAwait(false))
                {
                    await AddAsync(tar, disk, source, cancellationToken).ConfigureAwait(false);
                }
            }
        }
    }

    /// <summary>The OVF descriptor, UTF-8 without a byte order mark.</summary>
    public static byte[] Descriptor(OvfAppliance appliance, string diskFileName, long diskFileBytes)
    {
        ArgumentNullException.ThrowIfNull(appliance);
        var items = new List<XElement>
        {
            Item(1, 3, $"{appliance.Cpus} virtual CPU(s)", ("AllocationUnits", "hertz * 10^6"), ("Description", "Number of virtual CPUs"),
                ("VirtualQuantity", Number(appliance.Cpus))),
            Item(2, 4, $"{appliance.MemoryMb} MB of memory", ("AllocationUnits", "byte * 2^20"), ("Description", "Memory size"),
                ("VirtualQuantity", Number(appliance.MemoryMb))),
            Item(3, 6, "SCSI controller 0", ("Address", "0"), ("Description", "SCSI controller"), ("ResourceSubType", "VirtualSCSI")),
            Item(4, 17, "Hard disk 1", ("AddressOnParent", "0"), ("HostResource", "ovf:/disk/vmdisk1"), ("Parent", "3")),
            Item(5, 10, "Network adapter 1", ("AddressOnParent", "7"), ("AutomaticAllocation", "true"), ("Connection", NetworkName),
                ("Description", "VMXNET3 ethernet adapter"), ("ResourceSubType", "VmxNet3")),
        };
        var envelope = new XElement(Ovf + "Envelope",
            new XAttribute(XNamespace.Xmlns + "ovf", Ovf),
            new XAttribute(XNamespace.Xmlns + "rasd", Rasd),
            new XAttribute(XNamespace.Xmlns + "vssd", Vssd),
            new XAttribute(XNamespace.Xmlns + "vmw", Vmw),
            new XAttribute(XNamespace.Xmlns + "xsi", Xsi),
            new XElement(Ovf + "References",
                new XElement(Ovf + "File", new XAttribute(Ovf + "href", diskFileName), new XAttribute(Ovf + "id", "file1"), new XAttribute(Ovf + "size", Number(diskFileBytes)))),
            new XElement(Ovf + "DiskSection",
                new XElement(Ovf + "Info", "Virtual disk information"),
                new XElement(Ovf + "Disk",
                    new XAttribute(Ovf + "capacity", Number(appliance.DiskCapacityBytes)),
                    new XAttribute(Ovf + "capacityAllocationUnits", "byte"),
                    new XAttribute(Ovf + "diskId", "vmdisk1"),
                    new XAttribute(Ovf + "fileRef", "file1"),
                    new XAttribute(Ovf + "format", "http://www.vmware.com/interfaces/specifications/vmdk.html#streamOptimized"))),
            new XElement(Ovf + "NetworkSection",
                new XElement(Ovf + "Info", "The logical networks"),
                new XElement(Ovf + "Network", new XAttribute(Ovf + "name", NetworkName),
                    new XElement(Ovf + "Description", "The network through which the VM reaches the backup server"))),
            new XElement(Ovf + "VirtualSystem", new XAttribute(Ovf + "id", appliance.Name),
                new XElement(Ovf + "Info", "A virtual machine"),
                new XElement(Ovf + "Name", appliance.Name),
                new XElement(Ovf + "OperatingSystemSection", new XAttribute(Ovf + "id", "96"), new XAttribute(Vmw + "osType", appliance.GuestId),
                    new XElement(Ovf + "Info", "The kind of installed guest operating system")),
                new XElement(Ovf + "ProductSection",
                    new XElement(Ovf + "Info", "Information about the installed software"),
                    new XElement(Ovf + "Product", appliance.Product),
                    new XElement(Ovf + "Version", appliance.Version),
                    appliance.Properties.Select(p => new XElement(Ovf + "Property",
                        new XAttribute(Ovf + "key", p.Key),
                        new XAttribute(Ovf + "type", "string"),
                        new XAttribute(Ovf + "userConfigurable", "true"),
                        new XAttribute(Ovf + "value", string.Empty),
                        new XElement(Ovf + "Label", p.Label),
                        new XElement(Ovf + "Description", p.Description)))),
                new XElement(Ovf + "VirtualHardwareSection", new XAttribute(Ovf + "transport", "com.vmware.guestInfo"),
                    new XElement(Ovf + "Info", "Virtual hardware requirements"),
                    new XElement(Ovf + "System",
                        new XElement(Vssd + "ElementName", "Virtual Hardware Family"),
                        new XElement(Vssd + "InstanceID", "0"),
                        new XElement(Vssd + "VirtualSystemIdentifier", appliance.Name),
                        new XElement(Vssd + "VirtualSystemType", "vmx-13")),
                    items,
                    Config("disk.EnableUUID", "TRUE"))));
        using var stream = new MemoryStream();
        using (var writer = XmlWriter.Create(stream, new XmlWriterSettings { Encoding = new UTF8Encoding(false), Indent = true }))
        {
            new XDocument(new XDeclaration("1.0", "UTF-8", null), envelope).Save(writer);
        }

        return stream.ToArray();
    }

    /// <summary>The manifest: one <c>SHA256(file)= hex</c> line per file, as vCenter checks it.</summary>
    public static byte[] Manifest(IEnumerable<(string FileName, byte[] Sha256)> files) =>
        Encoding.ASCII.GetBytes(string.Concat(files.Select(f => $"SHA256({f.FileName})= {Convert.ToHexStringLower(f.Sha256)}\n")));

    /// <summary>A RASD item; CIM requires its elements in alphabetical order, so they are sorted here.</summary>
    private static XElement Item(int instanceId, int resourceType, string elementName, params (string Name, string Value)[] values) =>
        new(Ovf + "Item",
            values.Append(("ElementName", elementName)).Append(("InstanceID", Number(instanceId))).Append(("ResourceType", Number(resourceType)))
                .OrderBy(v => v.Item1, StringComparer.Ordinal)
                .Select(v => new XElement(Rasd + v.Item1, v.Item2)));

    private static XElement Config(string key, string value) =>
        new(Vmw + "ExtraConfig", new XAttribute(Ovf + "required", "false"), new XAttribute(Vmw + "key", key), new XAttribute(Vmw + "value", value));

    private static string Number(long value) => value.ToString(CultureInfo.InvariantCulture);

    private static async Task AddAsync(TarWriter tar, string name, Stream content, CancellationToken cancellationToken)
    {
        var entry = new UstarTarEntry(TarEntryType.RegularFile, name) { DataStream = content, ModificationTime = DateTimeOffset.UnixEpoch, Mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead };
        await tar.WriteEntryAsync(entry, cancellationToken).ConfigureAwait(false);
    }
}
