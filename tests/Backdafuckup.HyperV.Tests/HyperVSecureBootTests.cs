using Backdafuckup.Core.HyperV;
using Backdafuckup.Core.Hypervisor;
using Backdafuckup.Core.Operations;

namespace Backdafuckup.HyperV.Tests;

/// <summary>The Secure Boot fallback on Hyper-V (spec 2026-12-14-1553, E): the host's template and the boot manager decide.</summary>
public sealed class HyperVSecureBootTests
{
    private static readonly RestoreBootManager Needs2023 = new("disk0", @"\EFI\Microsoft\Boot\bootmgfw.efi", new BootManagerSignature(BootManagerSigner.WindowsUefiCa2023, "Microsoft Windows"));

    private static readonly HyperVVmDefinition Definition = new("app05", @"D:\VMs\app05", 2, 2, 2L << 30, true, "1734c6e8-3154-4dda-ba5f-a874cc483422", [], [], false, null);

    [Theory]
    [InlineData("10.0.26100", true)]
    [InlineData("10.0.26200", true)]
    [InlineData("10.0.20348", false)]
    [InlineData("10.0.17763", false)]
    [InlineData("10.0", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Templates_of_windows_server_2025_and_later_hold_the_2023_ca(string? osVersion, bool holds) =>
        Assert.Equal(holds, HyperVSecureBoot.TemplateHoldsWindowsUefiCa2023(osVersion));

    [Fact]
    public void Secure_boot_goes_off_only_for_a_2023_boot_manager_of_a_generation_2_vm_on_an_older_host()
    {
        var log = new ListLog();
        var older = Host("10.0.20348");
        Assert.False(HyperVSecureBoot.Apply(Definition, older, Needs2023, log).SecureBoot);
        Assert.Contains(log.Lines, l => l.StartsWith("Warning: app05 gets Secure Boot off", StringComparison.Ordinal));

        Assert.True(HyperVSecureBoot.Apply(Definition, Host("10.0.26100"), Needs2023, log).SecureBoot);
        Assert.True(HyperVSecureBoot.Apply(Definition, older, null, log).SecureBoot);
        Assert.True(HyperVSecureBoot.Apply(Definition, older, Needs2023 with { Signature = new BootManagerSignature(BootManagerSigner.WindowsProductionPca2011, null) }, log).SecureBoot);
        Assert.False(HyperVSecureBoot.Apply(Definition with { SecureBoot = false }, older, Needs2023, log).SecureBoot);
        Assert.Equal(1, log.Lines.Count(l => l.Contains("gets Secure Boot off", StringComparison.Ordinal)));
    }

    private static HyperVHostFacts Host(string osVersion) => new("HV01", "hv01.lab.example", osVersion, null);

    private sealed class ListLog : IOperationLog
    {
        public List<string> Lines { get; } = [];

        public void Write(LogSeverity severity, string message, string? key = null) => Lines.Add($"{severity}: {message}");
    }
}
