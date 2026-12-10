using System.Formats.Tar;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;

namespace Backdafuckup.VSphere.Tests;

/// <summary>The OVA of the proxy appliance (spec 2026-12-10-1653, Task 5): descriptor, manifest and disk as vCenter reads them.</summary>
public sealed class VSphereOvfTests : IDisposable
{
    private static readonly XNamespace Ovf = "http://schemas.dmtf.org/ovf/envelope/1";
    private static readonly XNamespace Rasd = "http://schemas.dmtf.org/wbem/wscim/1/cim-schema/2/CIM_ResourceAllocationSettingData";
    private static readonly XNamespace Vmw = "http://www.vmware.com/schema/ovf";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "bdfu-ovf-" + Guid.NewGuid().ToString("N")[..8]);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public VSphereOvfTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static OvfAppliance Appliance() => new(
        "bdfu-proxy-appliance", "Backup proxy & appliance", "appl-20261209-2687-3f17092", "debian11_64Guest", 2, 2048, 8L << 30,
        [new OvfProperty("bdfu.installCommand", "Install command", "The Linux install command of the proxy from the console.")]);

    [Fact]
    public async Task The_ova_holds_descriptor_manifest_and_disk_in_this_order_with_matching_sums_and_sizes()
    {
        var vmdk = Path.Combine(_root, "disk.vmdk");
        var content = RandomNumberGenerator.GetBytes(70_000);
        await File.WriteAllBytesAsync(vmdk, content, Ct);
        var ova = Path.Combine(_root, "appliance.ova");

        await VSphereOvf.WriteOvaAsync(vmdk, Appliance(), ova, Ct);

        var entries = new List<(string Name, TarEntryFormat Format, byte[] Data)>();
        await using (var stream = File.OpenRead(ova))
        {
            var reader = new TarReader(stream);
            while (await reader.GetNextEntryAsync(copyData: true, Ct) is { } entry)
            {
                using var data = new MemoryStream();
                await entry.DataStream!.CopyToAsync(data, Ct);
                entries.Add((entry.Name, entry.Format, data.ToArray()));
            }
        }

        Assert.Equal(["bdfu-proxy-appliance.ovf", "bdfu-proxy-appliance.mf", "bdfu-proxy-appliance-disk1.vmdk"], entries.Select(e => e.Name));
        Assert.All(entries, e => Assert.Equal(TarEntryFormat.Ustar, e.Format));
        Assert.Equal(content, entries[2].Data);
        Assert.Equal(
            $"SHA256(bdfu-proxy-appliance.ovf)= {Convert.ToHexStringLower(SHA256.HashData(entries[0].Data))}\n" +
            $"SHA256(bdfu-proxy-appliance-disk1.vmdk)= {Convert.ToHexStringLower(SHA256.HashData(content))}\n",
            Encoding.ASCII.GetString(entries[1].Data));

        // No byte order mark; the file reference names the disk with its size.
        Assert.Equal((byte)'<', entries[0].Data[0]);
        var descriptor = XDocument.Parse(Encoding.UTF8.GetString(entries[0].Data));
        var file = descriptor.Root!.Element(Ovf + "References")!.Element(Ovf + "File")!;
        Assert.Equal(("bdfu-proxy-appliance-disk1.vmdk", "70000"), (file.Attribute(Ovf + "href")!.Value, file.Attribute(Ovf + "size")!.Value));
    }

    [Fact]
    public void The_descriptor_declares_the_proxy_hardware_the_disk_and_the_install_command_property()
    {
        var descriptor = XDocument.Parse(Encoding.UTF8.GetString(VSphereOvf.Descriptor(Appliance(), "d.vmdk", 1234)));
        var root = descriptor.Root!;
        Assert.Equal(Ovf + "Envelope", root.Name);

        var disk = root.Element(Ovf + "DiskSection")!.Element(Ovf + "Disk")!;
        Assert.Equal((8L << 30).ToString(System.Globalization.CultureInfo.InvariantCulture), disk.Attribute(Ovf + "capacity")!.Value);
        Assert.EndsWith("#streamOptimized", disk.Attribute(Ovf + "format")!.Value, StringComparison.Ordinal);
        Assert.Equal("file1", disk.Attribute(Ovf + "fileRef")!.Value);

        var system = root.Element(Ovf + "VirtualSystem")!;
        Assert.Equal("debian11_64Guest", system.Element(Ovf + "OperatingSystemSection")!.Attribute(Vmw + "osType")!.Value);
        var product = system.Element(Ovf + "ProductSection")!;
        Assert.Equal("Backup proxy & appliance", product.Element(Ovf + "Product")!.Value);
        var property = Assert.Single(product.Elements(Ovf + "Property"));
        Assert.Equal(("bdfu.installCommand", "true"), (property.Attribute(Ovf + "key")!.Value, property.Attribute(Ovf + "userConfigurable")!.Value));

        // Properties reach the guest only through the guestinfo transport.
        var hardware = system.Element(Ovf + "VirtualHardwareSection")!;
        Assert.Equal("com.vmware.guestInfo", hardware.Attribute(Ovf + "transport")!.Value);
        var items = hardware.Elements(Ovf + "Item").ToList();
        string Value(XElement item, string name) => item.Element(Rasd + name)?.Value ?? string.Empty;
        XElement Of(string type) => items.Single(i => Value(i, "ResourceType") == type);
        Assert.Equal("2", Value(Of("3"), "VirtualQuantity"));
        Assert.Equal("2048", Value(Of("4"), "VirtualQuantity"));
        Assert.Equal("VirtualSCSI", Value(Of("6"), "ResourceSubType"));
        Assert.Equal(("ovf:/disk/vmdisk1", Value(Of("6"), "InstanceID")), (Value(Of("17"), "HostResource"), Value(Of("17"), "Parent")));
        Assert.Equal(("VmxNet3", VSphereOvf.NetworkName), (Value(Of("10"), "ResourceSubType"), Value(Of("10"), "Connection")));
        Assert.Contains(hardware.Elements(Vmw + "ExtraConfig"), c => c.Attribute(Vmw + "key")!.Value == "disk.EnableUUID" && c.Attribute(Vmw + "value")!.Value == "TRUE");

        // CIM wants the RASD elements of an item in alphabetical order; instance ids are unique.
        Assert.All(items, i =>
        {
            var names = i.Elements().Select(e => e.Name.LocalName).ToList();
            Assert.Equal(names.Order(StringComparer.Ordinal), names);
        });
        Assert.Equal(items.Count, items.Select(i => Value(i, "InstanceID")).Distinct().Count());
    }
}
