#:project ../../src/Backdafuckup.VSphere/Backdafuckup.VSphere.csproj

// Writes the OVA of the proxy appliance from its streamOptimized disk (made by build.sh):
//   dotnet run --file deploy/appliance/ova.cs -- <disk.vmdk> <version> <disk size in GiB> <output.ova>
using Backdafuckup.VSphere;

if (args.Length != 4 || !int.TryParse(args[2], out var gib) || gib < 4)
{
    Console.Error.WriteLine("Usage: dotnet run --file deploy/appliance/ova.cs -- <disk.vmdk> <version> <disk size in GiB, at least 4> <output.ova>");
    return 2;
}

// debian11_64Guest: the newest Debian guest id that vCenter 7 knows; vCenter 8 accepts it as well.
var appliance = new OvfAppliance(
    "bdfu-proxy-appliance",
    "backdafuckup backup proxy (based on Debian)",
    args[1],
    "debian11_64Guest",
    2,
    2048,
    (long)gib << 30,
    [
        new OvfProperty(
            "bdfu.installCommand",
            "Install command",
            "The Linux install command of a proxy from the console (Backup Proxies, Add proxy): the VM runs it once at its first start and enrolls."),
    ]);
await VSphereOvf.WriteOvaAsync(args[0], appliance, args[3], CancellationToken.None);
Console.WriteLine($"Wrote {args[3]} ({new FileInfo(args[3]).Length / 1048576.0:0} MiB).");
return 0;
