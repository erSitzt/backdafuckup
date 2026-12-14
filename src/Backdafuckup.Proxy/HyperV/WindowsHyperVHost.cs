using System.ComponentModel;
using System.Globalization;
using System.Net;
using System.Runtime.InteropServices;
using System.Text.Json;
using Backdafuckup.Core.HyperV;
using Backdafuckup.Proxy.Windows;

namespace Backdafuckup.Proxy.HyperV;

/// <summary>
/// The Hyper-V host this agent runs on (spec 2026-12-13-2014), through Windows PowerShell 5.1: the Hyper-V cmdlets for
/// the inventory and new VMs, WMI <c>root\virtualization\v2</c> for recovery checkpoints and reference points (the calls
/// spikes H1, H3 and H5 ran), <c>root\MSCluster</c> for cluster facts; virtdisk.dll for change tracking.
/// </summary>
/// <param name="log">The agent's log (what the module installed or could not read).</param>
public sealed class WindowsHyperVHost(PowerShellRunner powershell, IVirtualDiskApi virtualDisks, Action<string> log) : IHyperVHost
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    private int _prepared;
    private readonly Lock _initiatorLock = new();
    private Initiator? _initiator;
    private DateTime _initiatorRead;

    /// <summary>Waits for a WMI method's job (return value 4096) and throws with its error text when it fails.</summary>
    internal const string Prelude = """
        $ns = 'root\virtualization\v2'
        function Wait-WmiJob($out, [string]$what) {
            if ($out.ReturnValue -eq 0) { return $null }
            if ($out.ReturnValue -ne 4096) { throw "$what on $env:COMPUTERNAME returned $($out.ReturnValue)" }
            $job = [wmi]$out.Job
            while ($job.JobState -in 2, 3, 4) { Start-Sleep -Milliseconds 250; $job = [wmi]$out.Job }
            if ($job.JobState -ne 7) { throw "$what on $env:COMPUTERNAME failed: $($job.ErrorDescription) (job state $($job.JobState), error $($job.ErrorCode))" }
            return $job
        }
        function Find-Recovery([string]$id) {
            Get-WmiObject -Namespace $ns -Class Msvm_VirtualSystemSettingData -Filter "VirtualSystemType='Microsoft:Hyper-V:Snapshot:Recovery'" |
                Where-Object { $_.InstanceID -eq $id } | Select-Object -First 1
        }

        """;

    /// <summary>Installs the PowerShell modules the module uses when the role was installed without them (no restart needed).</summary>
    internal const string PrepareScript = """
        $done = @()
        if (-not (Get-Module -ListAvailable -Name Hyper-V)) { Install-WindowsFeature Hyper-V-PowerShell | Out-Null; $done += 'Hyper-V-PowerShell' }
        $clustered = $false
        try { $null = Get-CimInstance -Namespace root\MSCluster -ClassName MSCluster_Cluster -ErrorAction Stop; $clustered = $true } catch { }
        if ($clustered -and -not (Get-Module -ListAvailable -Name FailoverClusters)) { Install-WindowsFeature RSAT-Clustering-PowerShell | Out-Null; $done += 'RSAT-Clustering-PowerShell' }
        $done -join ', '
        """;

    internal const string FactsScript = """
        $ip = [System.Net.NetworkInformation.IPGlobalProperties]::GetIPGlobalProperties()
        $fqdn = if ($ip.DomainName) { "$($ip.HostName).$($ip.DomainName)" } else { $ip.HostName }
        $c = $null
        try { $c = Get-CimInstance -Namespace root\MSCluster -ClassName MSCluster_Cluster -ErrorAction Stop } catch { }
        $cluster = $null
        if ($c) {
            $nodes = @(Get-CimInstance -Namespace root\MSCluster -ClassName MSCluster_Node | ForEach-Object { $_.Name })
            $csv = @(Get-CimInstance Win32_Volume | Where-Object { $_.FileSystem -like 'CSVFS*' } | ForEach-Object {
                $p = $_.Name.TrimEnd('\')
                @{ Name = $(if ($_.Label) { $_.Label } else { Split-Path $p -Leaf }); Path = $p; SizeBytes = [long]$_.Capacity; FreeBytes = [long]$_.FreeSpace }
            })
            $cfqdn = if ($c.Fqdn) { $c.Fqdn } elseif ($ip.DomainName) { "$($c.Name).$($ip.DomainName)" } else { $c.Name }
            $cluster = @{ Name = $c.Name; Fqdn = $cfqdn; Nodes = $nodes; SharedVolumes = $csv }
        }
        $volumes = @(Get-CimInstance Win32_Volume | Where-Object { $_.DriveType -eq 3 -and $_.DriveLetter -and $_.FileSystem -in 'NTFS', 'ReFS' } | ForEach-Object {
            @{ Name = [string]$_.DriveLetter; Path = [string]$_.Name; SizeBytes = [long]$_.Capacity; FreeBytes = [long]$_.FreeSpace }
        })
        $switches = @(Get-VMSwitch -ErrorAction SilentlyContinue | ForEach-Object { $_.Name })
        ConvertTo-Json -Depth 6 -Compress -InputObject @{ ComputerName = $env:COMPUTERNAME; Fqdn = $fqdn; OsVersion = (Get-CimInstance Win32_OperatingSystem).Version; Cluster = $cluster; Volumes = $volumes; Switches = $switches }
        """;

    internal const string VmsScript = """
        Import-Module Hyper-V
        $owners = @{}
        try {
            Get-CimInstance -Namespace root\MSCluster -ClassName MSCluster_Resource -Filter "Type='Virtual Machine'" -ErrorAction Stop | ForEach-Object {
                $g = Get-CimAssociatedInstance -InputObject $_ -ResultClassName MSCluster_ResourceGroup
                $n = if ($g) { Get-CimAssociatedInstance -InputObject $g -ResultClassName MSCluster_Node } else { $null }
                if ($n) { $owners[([string]$_.PrivateProperties.VmID).ToUpperInvariant()] = $n.Name }
            }
        } catch { }
        $guid = [guid]::Empty
        $list = if (-not $VmId) { @(Get-VM) } elseif ([guid]::TryParse($VmId, [ref]$guid)) { @(Get-VM -Id $guid -ErrorAction SilentlyContinue) } else { @() }
        $vms = @($list | ForEach-Object {
            $vm = $_
            $id = $vm.Id.ToString().ToUpperInvariant()
            $vssd = Get-WmiObject -Namespace $ns -Class Msvm_VirtualSystemSettingData -Filter "VirtualSystemIdentifier='$id' AND VirtualSystemType='Microsoft:Hyper-V:System:Realized'"
            $vss = Get-WmiObject -Namespace $ns -Class Msvm_VssComponent -Filter "SystemName='$id'"
            $fw = if ($vm.Generation -eq 2) { Get-VMFirmware -VM $vm } else { $null }
            $disks = @(Get-VMHardDiskDrive -VM $vm | ForEach-Object {
                $kind = 'passthrough'; $size = [long]0; $diskId = $null; $p = $null; $ls = 512; $ps = 4096
                if ($null -eq $_.DiskNumber -and $_.Path) {
                    $p = $_.Path
                    $vhd = Get-VHD -Path $p -ErrorAction SilentlyContinue
                    if ($vhd) { $kind = ([string]$vhd.VhdFormat).ToLowerInvariant(); $size = [long]$vhd.Size; $diskId = [string]$vhd.DiskIdentifier; $ls = [int]$vhd.LogicalSectorSize; $ps = [int]$vhd.PhysicalSectorSize } else { $kind = 'missing' }
                }
                @{ Key = "$(([string]$_.ControllerType).ToLowerInvariant())$($_.ControllerNumber):$($_.ControllerLocation)"; ControllerType = [string]$_.ControllerType
                   Controller = [int]$_.ControllerNumber; Location = [int]$_.ControllerLocation; Kind = $kind; Path = $p; VirtualSize = $size; DiskId = $diskId; LogicalSectorSize = $ls; PhysicalSectorSize = $ps }
            })
            # The guest knows an adapter by the first of its VirtualSystemIdentifiers (its VMBus device id).
            $ports = if ($vssd) { @($vssd.GetRelated('Msvm_SyntheticEthernetPortSettingData')) + @($vssd.GetRelated('Msvm_EmulatedEthernetPortSettingData')) } else { @() }
            $nics = @(Get-VMNetworkAdapter -VM $vm | ForEach-Object {
                $adapter = $_
                $v = Get-VMNetworkAdapterVlan -VMNetworkAdapter $adapter
                $port = $ports | Where-Object { $_.InstanceID -eq $adapter.Id } | Select-Object -First 1
                $device = if ($port -and $port.VirtualSystemIdentifiers) { ([string]@($port.VirtualSystemIdentifiers)[0]).Trim('{', '}').ToLowerInvariant() } else { $null }
                @{ Name = $adapter.Name; Mac = $adapter.MacAddress; SwitchName = $adapter.SwitchName; VlanId = $(if ([string]$v.OperationMode -eq 'Access') { [int]$v.AccessVlanId } else { $null })
                   Addresses = @($adapter.IPAddresses); DeviceId = $device }
            })
            @{ Id = $id; Name = $vm.Name; State = [string]$vm.State; Generation = [int]$vm.Generation; ConfigurationVersion = [string]$vm.Version
               ProcessorCount = [int]$vm.ProcessorCount; MemoryBytes = [long]$vm.MemoryStartup; DynamicMemory = [bool]$vm.DynamicMemoryEnabled
               MemoryMinimumBytes = [long]$vm.MemoryMinimum; MemoryMaximumBytes = [long]$vm.MemoryMaximum
               SecureBoot = $(if ($fw) { [string]$fw.SecureBoot -eq 'On' } else { $false }); SecureBootTemplateId = $(if ($fw -and $fw.SecureBootTemplateId) { [string]$fw.SecureBootTemplateId } else { $null })
               BiosGuid = $(if ($vssd -and $vssd.BIOSGUID) { ([string]$vssd.BIOSGUID).Trim('{', '}').ToUpperInvariant() } else { $null })
               ConfigurationPath = $vm.ConfigurationLocation; Clustered = [bool]$vm.IsClustered; OwnerNode = $owners[$id]
               VssIntegration = [bool]($vss -and $vss.EnabledState -eq 2 -and @($vss.OperationalStatus) -contains 2); Disks = $disks; Nics = $nics; Notes = $vm.Notes }
        })
        ConvertTo-Json -Depth 8 -Compress -InputObject $vms
        """;

    /// <summary>
    /// A recovery checkpoint (type 32768, copy backup); level 1 refused gives level 2 with the refusal as warning. The
    /// frozen files are the parents of the files the VM writes to afterwards; a mismatch removes the checkpoint again.
    /// </summary>
    internal const string CheckpointScript = """
        Import-Module Hyper-V
        $vm = Get-WmiObject -Namespace $ns -Class Msvm_ComputerSystem -Filter "Name='$VmId'"
        if (-not $vm) { throw "No VM $VmId on $env:COMPUTERNAME." }
        $svc = Get-WmiObject -Namespace $ns -Class Msvm_VirtualSystemSnapshotService
        function Snap([int]$level) {
            $ssd = ([wmiclass]"\\.\${ns}:Msvm_VirtualSystemSnapshotSettingData").CreateInstance()
            $ssd.ConsistencyLevel = $level; $ssd.IgnoreNonSnapshottableDisks = $true; $ssd.GuestBackupType = 2
            $in = $svc.GetMethodParameters('CreateSnapshot'); $in.AffectedSystem = $vm.__PATH; $in.SnapshotSettings = $ssd.GetText(2); $in.SnapshotType = 32768
            $out = $svc.InvokeMethod('CreateSnapshot', $in, $null); $job = Wait-WmiJob $out "Recovery checkpoint of $($vm.ElementName)"
            if ($out.ResultingSnapshot) { [wmi]$out.ResultingSnapshot } else { $job.GetRelated('Msvm_VirtualSystemSettingData') | Select-Object -First 1 }
        }
        $warning = $null
        try { $snap = Snap $Level } catch { if ($Level -ne 1) { throw }; $warning = $_.Exception.Message; $Level = 2; $snap = Snap 2 }
        $named = $false
        try {
            $snap.ElementName = $Name
            $vsms = Get-WmiObject -Namespace $ns -Class Msvm_VirtualSystemManagementService
            Wait-WmiJob ($vsms.ModifySystemSettings($snap.GetText(2))) 'Naming the checkpoint' | Out-Null; $named = $true
        } catch { }
        $frozen = @($snap.GetRelated('Msvm_StorageAllocationSettingData') | Where-Object { $_.ResourceType -eq 31 } | ForEach-Object { $_.HostResource[0] })
        $disks = @(Get-VMHardDiskDrive -VM (Get-VM -Id $VmId) | Where-Object { $null -eq $_.DiskNumber -and $_.Path } | ForEach-Object {
            $parent = (Get-VHD -Path $_.Path).ParentPath
            if ($parent -and $frozen -contains $parent) {
                $chain = @(); $p = $parent
                while ($p) { $chain += $p; $p = (Get-VHD -Path $p).ParentPath }
                $top = Get-VHD -Path $parent
                @{ Key = "$(([string]$_.ControllerType).ToLowerInvariant())$($_.ControllerNumber):$($_.ControllerLocation)"; Chain = $chain; VirtualSize = [long]$top.Size; DiskId = [string]$top.DiskIdentifier }
            }
        })
        if ($disks.Count -ne $frozen.Count) {
            Wait-WmiJob ($svc.DestroySnapshot($snap.__PATH)) 'Removing the checkpoint' | Out-Null
            throw "The checkpoint of $($vm.ElementName) froze $($frozen -join ', '), but only $($disks.Count) of them are the parents of the VM's disks now; it was removed again."
        }
        ConvertTo-Json -Depth 6 -Compress -InputObject @{ SnapshotId = $snap.InstanceID; Consistency = $Level; Warning = $warning; Named = $named; Disks = $disks }
        """;

    internal const string ConvertScript = """
        $svc = Get-WmiObject -Namespace $ns -Class Msvm_VirtualSystemSnapshotService
        $snap = Find-Recovery $SnapshotId
        if (-not $snap) { throw "No recovery checkpoint $SnapshotId on $env:COMPUTERNAME." }
        $in = $svc.GetMethodParameters('ConvertToReferencePoint'); $in.AffectedSnapshot = $snap.__PATH
        $out = $svc.InvokeMethod('ConvertToReferencePoint', $in, $null); $job = Wait-WmiJob $out 'ConvertToReferencePoint'
        $rp = if ($out.ResultingReferencePoint) { [wmi]$out.ResultingReferencePoint } else { $job.GetRelated('Msvm_VirtualSystemReferencePoint') | Select-Object -First 1 }
        ConvertTo-Json -Compress -InputObject @{ Id = $rp.InstanceID; RctIds = @($rp.ResilientChangeTrackingIdentifiers) }
        """;

    internal const string DestroySnapshotScript = """
        $snap = Find-Recovery $SnapshotId
        if ($snap) {
            $svc = Get-WmiObject -Namespace $ns -Class Msvm_VirtualSystemSnapshotService
            Wait-WmiJob ($svc.DestroySnapshot($snap.__PATH)) 'Removing the recovery checkpoint' | Out-Null
        }
        """;

    internal const string DestroyReferencePointScript = """
        $rp = Get-WmiObject -Namespace $ns -Class Msvm_VirtualSystemReferencePoint | Where-Object { $_.InstanceID -eq $ReferencePointId } | Select-Object -First 1
        if ($rp) {
            $svc = Get-WmiObject -Namespace $ns -Class Msvm_VirtualSystemReferencePointService
            $in = $svc.GetMethodParameters('DestroyReferencePoint'); $in.AffectedReferencePoint = $rp.__PATH
            Wait-WmiJob ($svc.InvokeMethod('DestroyReferencePoint', $in, $null)) 'DestroyReferencePoint' | Out-Null
        }
        """;

    internal const string ArtifactsScript = """
        function When($value) { if ($value) { [Management.ManagementDateTimeConverter]::ToDateTime($value).ToUniversalTime().ToString('o') } else { $null } }
        $list = @(Get-WmiObject -Namespace $ns -Class Msvm_VirtualSystemSettingData -Filter "VirtualSystemType='Microsoft:Hyper-V:Snapshot:Recovery'" | ForEach-Object {
            @{ Kind = 'snapshot'; Id = $_.InstanceID; VmId = ([string]$_.VirtualSystemIdentifier).ToUpperInvariant(); Name = $_.ElementName; Created = (When $_.CreationTime) }
        })
        $list += @(Get-WmiObject -Namespace $ns -Class Msvm_VirtualSystemReferencePoint | ForEach-Object {
            $vm = $_.GetRelated('Msvm_ComputerSystem') | Select-Object -First 1
            $vmId = if ($vm) { [string]$vm.Name } else { ([string]@($_.VirtualDiskIdentifiers)[0]) -replace '^Microsoft:([^\\]+)\\.*$', '$1' }
            @{ Kind = 'reference-point'; Id = $_.InstanceID; VmId = $vmId.ToUpperInvariant(); Name = $_.ElementName; Created = (When $_.CreationTime); RctIds = @($_.ResilientChangeTrackingIdentifiers) }
        })
        ConvertTo-Json -Depth 4 -Compress -InputObject $list
        """;

    /// <summary>A new VM from the definition (JSON in <c>$Definition</c>); removed again if a step fails.</summary>
    internal const string DefineScript = """
        Import-Module Hyper-V
        $d = ConvertFrom-Json $Definition
        $imported = $false
        $warnings = @()
        $vm = New-VM -Name $d.Name -Path $d.Path -Generation $d.Generation -MemoryStartupBytes ([long]$d.MemoryBytes) -NoVHD
        try {

        """ + ConfigureScript + """
        } catch {

        """ + UndoScript + """
        }
        foreach ($w in $warnings) { 'warning: ' + $w }
        $vm.Id.ToString().ToUpperInvariant()
        """;

    /// <summary>
    /// Sets up <c>$vm</c> (new, or <c>$imported</c> from a checkpoint's files) as the definition <c>$d</c> says: processors,
    /// memory, BIOS GUID, Secure Boot, disks, network adapters, first boot device, notes, cluster role; what Hyper-V or the
    /// cluster warned about goes into <c>$warnings</c>. An imported VM keeps its Secure Boot template: setting one would
    /// replace the keys in the UEFI variables it brought along.
    /// </summary>
    internal const string ConfigureScript = """
            Set-VMProcessor -VM $vm -Count $d.ProcessorCount
            if ($imported) { Set-VMMemory -VM $vm -DynamicMemoryEnabled $false -StartupBytes ([long]$d.MemoryBytes) }
            if ($d.DynamicMemory) {
                $memory = @{ VM = $vm; DynamicMemoryEnabled = $true }
                if ($d.MemoryMinimumBytes) { $memory.MinimumBytes = [long]$d.MemoryMinimumBytes }
                if ($d.MemoryMaximumBytes) { $memory.MaximumBytes = [long]$d.MemoryMaximumBytes }
                Set-VMMemory @memory
            }
            Get-VMNetworkAdapter -VM $vm | Remove-VMNetworkAdapter
            # An imported VM would keep the backed-up VM's BIOS GUID: a copy gets a new one, as New-VM gives it.
            $bios = if ($d.BiosGuid) { $d.BiosGuid } elseif ($imported) { [guid]::NewGuid().ToString().ToUpperInvariant() } else { $null }
            if ($bios) {
                $vssd = Get-WmiObject -Namespace $ns -Class Msvm_VirtualSystemSettingData -Filter "VirtualSystemIdentifier='$($vm.Id)' AND VirtualSystemType='Microsoft:Hyper-V:System:Realized'"
                $vssd.BIOSGUID = "{$bios}"
                $vsms = Get-WmiObject -Namespace $ns -Class Msvm_VirtualSystemManagementService
                Wait-WmiJob ($vsms.ModifySystemSettings($vssd.GetText(2))) 'Setting the BIOS GUID' | Out-Null
            }
            if ($d.Generation -eq 2) {
                if (-not $d.SecureBoot) { Set-VMFirmware -VM $vm -EnableSecureBoot Off }
                elseif ($imported) { }
                elseif ($d.SecureBootTemplateId) { Set-VMFirmware -VM $vm -EnableSecureBoot On -SecureBootTemplateId $d.SecureBootTemplateId }
                else { Set-VMFirmware -VM $vm -EnableSecureBoot On }
            }
            foreach ($k in @($d.Disks)) {
                if ($k.ControllerType -eq 'SCSI') { while (@(Get-VMScsiController -VM $vm).Count -le $k.Controller) { Add-VMScsiController -VM $vm } }
                if ($null -ne $k.DiskNumber) { Add-VMHardDiskDrive -VM $vm -ControllerType $k.ControllerType -ControllerNumber $k.Controller -ControllerLocation $k.Location -DiskNumber $k.DiskNumber }
                else { Add-VMHardDiskDrive -VM $vm -ControllerType $k.ControllerType -ControllerNumber $k.Controller -ControllerLocation $k.Location -Path $k.Path }
            }
            foreach ($n in @($d.Nics)) {
                if ($n.DeviceId) {
                    # Its device id can only be given when the adapter is added (Add-VMNetworkAdapter makes a new one): the guest then
                    # finds its adapter again, with its settings such as a static IP address.
                    $port = Get-WmiObject -Namespace $ns -Class Msvm_SyntheticEthernetPortSettingData -Filter "InstanceID LIKE '%Default'" | Select-Object -First 1
                    $port.ElementName = $n.Name
                    $port.VirtualSystemIdentifiers = @("{$($n.DeviceId)}")
                    $realized = Get-WmiObject -Namespace $ns -Class Msvm_VirtualSystemSettingData -Filter "VirtualSystemIdentifier='$($vm.Id)' AND VirtualSystemType='Microsoft:Hyper-V:System:Realized'"
                    $vsms = Get-WmiObject -Namespace $ns -Class Msvm_VirtualSystemManagementService
                    $out = $vsms.AddResourceSettings($realized.__PATH, @($port.GetText(2)))
                    Wait-WmiJob $out "Adding network adapter $($n.Name)" | Out-Null
                    $added = [wmi]([string]@($out.ResultingResourceSettings)[0])
                    $a = Get-VMNetworkAdapter -VM $vm | Where-Object { $_.Id -eq $added.InstanceID } | Select-Object -First 1
                    if ($n.SwitchName -and $d.ConnectNics) { Connect-VMNetworkAdapter -VMNetworkAdapter $a -SwitchName $n.SwitchName }
                } else {
                    $a = if ($n.SwitchName -and $d.ConnectNics) { Add-VMNetworkAdapter -VM $vm -Name $n.Name -SwitchName $n.SwitchName -Passthru } else { Add-VMNetworkAdapter -VM $vm -Name $n.Name -Passthru }
                }
                if ($n.Mac) { Set-VMNetworkAdapter -VMNetworkAdapter $a -StaticMacAddress $n.Mac }
                if ($n.VlanId) { Set-VMNetworkAdapterVlan -VMNetworkAdapter $a -Access -VlanId $n.VlanId }
            }
            if ($d.Generation -eq 2) {
                $first = Get-VMHardDiskDrive -VM $vm | Sort-Object ControllerNumber, ControllerLocation | Select-Object -First 1
                if ($first) { Set-VMFirmware -VM $vm -FirstBootDevice $first }
            }
            if ($d.Notes) { Set-VM -VM $vm -Notes $d.Notes }
            if ($d.Clustered) {
                $roleWarnings = @()
                Add-ClusterVirtualMachineRole -VMId $vm.Id -WarningVariable +roleWarnings -WarningAction SilentlyContinue | Out-Null
                foreach ($w in $roleWarnings) { $warnings += ([string]$w -replace '\s+', ' ') }
            }

        """;

    /// <summary>After a failed <see cref="ConfigureScript"/>: removes the VM's cluster role, if added already, and the VM, then rethrows.</summary>
    internal const string UndoScript = """
            if ($d.Clustered) {
                # The role of this VM, if it was added already: removing the role leaves the VM, which is removed next.
                Get-ClusterResource -ErrorAction SilentlyContinue | Where-Object { $_.ResourceType -eq 'Virtual Machine' -and ($_ | Get-ClusterParameter -Name VmID -ErrorAction SilentlyContinue).Value -eq $vm.Id.ToString() } |
                    ForEach-Object { Remove-ClusterGroup -Name $_.OwnerGroup.Name -RemoveResources -Force -ErrorAction SilentlyContinue }
            }
            Remove-VM -VM $vm -Force -ErrorAction SilentlyContinue
            throw

        """;

    /// <summary>
    /// Where a recovery checkpoint keeps the VM's guest state (spike H6): <c>Snapshots\&lt;checkpoint id&gt;.vmcx</c> below
    /// the checkpoint's or the VM's folders, the <c>.vmgs</c> the checkpoint names (else the one beside it) and the
    /// <c>.vmrs</c> beside it; whether the VM has a vTPM. Nothing is opened here.
    /// </summary>
    internal const string GuestStateScript = """
        Import-Module Hyper-V
        $snap = Find-Recovery $SnapshotId
        if (-not $snap) { throw "No recovery checkpoint $SnapshotId on $env:COMPUTERNAME." }
        $id = ([string]$snap.InstanceID) -replace '^Microsoft:', ''
        $vm = Get-VM -Id ([string]$snap.VirtualSystemIdentifier) -ErrorAction SilentlyContinue
        $name = if ($vm) { $vm.Name } else { [string]$snap.VirtualSystemIdentifier }
        function Here([string]$root, [string]$file) {
            if (-not $file) { return $null }
            if (-not [IO.Path]::IsPathRooted($file)) { if (-not $root) { return $null }; $file = Join-Path $root $file }
            if (Test-Path -LiteralPath $file -PathType Leaf) { return $file }
            return $null
        }
        $roots = @($snap.ConfigurationDataRoot, $snap.SnapshotDataRoot, $(if ($vm) { $vm.SnapshotFileLocation }), $(if ($vm) { $vm.ConfigurationLocation })) | Where-Object { $_ } | Select-Object -Unique
        $config = $null
        foreach ($r in $roots) { foreach ($f in @($snap.ConfigurationFile, "Snapshots\$id.vmcx")) { if (-not $config) { $config = Here $r $f } } }
        if (-not $config) { throw "The recovery checkpoint $id of $name on $env:COMPUTERNAME has no configuration file: Snapshots\$id.vmcx is in none of $($roots -join ', ')." }
        $base = $config.Substring(0, $config.Length - 5)
        $state = Here $snap.GuestStateDataRoot $snap.GuestStateFile
        if (-not $state) { $state = Here $null "$base.vmgs" }
        if (-not $state) { throw "The recovery checkpoint $id of $name on $env:COMPUTERNAME has no guest state file (.vmgs) beside $config." }
        $runtime = Here $null "$base.vmrs"
        $security = $snap.GetRelated('Msvm_SecuritySettingData') | Select-Object -First 1
        $tpm = if ($security) { [bool]$security.TpmEnabled } elseif ($vm) { [bool](Get-VMSecurity -VM $vm).TpmEnabled } else { $false }
        ConvertTo-Json -Compress -InputObject @{ Configuration = $config; GuestState = $state; RuntimeState = $runtime; Tpm = $tpm }
        """;

    /// <summary>
    /// Before the guest state file of a new VM is replaced: the VM is off, generation 2 and has no checkpoints; with
    /// <c>$NewKeyProtector</c> it gets a new local key protector first. Answers the path of its guest state file.
    /// </summary>
    internal const string GuestStateTargetScript = """
        Import-Module Hyper-V
        $vm = Get-VM -Id $VmId -ErrorAction SilentlyContinue
        if (-not $vm) { throw "No VM $VmId on $env:COMPUTERNAME." }
        if ([string]$vm.State -ne 'Off') { throw "$($vm.Name) is $($vm.State); its guest state file is replaced only before its first start, while it is off." }
        if ($vm.Generation -ne 2) { throw "$($vm.Name) is a generation $($vm.Generation) VM; only generation 2 VMs have UEFI variables." }
        if (@(Get-VMSnapshot -VM $vm).Count -gt 0) { throw "$($vm.Name) has checkpoints; the guest state file is replaced only in a VM a restore has just created." }
        $vssd = Get-WmiObject -Namespace $ns -Class Msvm_VirtualSystemSettingData -Filter "VirtualSystemIdentifier='$($vm.Id)' AND VirtualSystemType='Microsoft:Hyper-V:System:Realized'"
        $file = $null
        if ($vssd -and $vssd.GuestStateFile) {
            $file = if ([IO.Path]::IsPathRooted([string]$vssd.GuestStateFile)) { [string]$vssd.GuestStateFile } else { Join-Path $vssd.GuestStateDataRoot $vssd.GuestStateFile }
        }
        if (-not ($file -and (Test-Path -LiteralPath $file -PathType Leaf))) { $file = Join-Path $vm.ConfigurationLocation "Virtual Machines\$($vm.Id.ToString().ToUpperInvariant()).vmgs" }
        if (-not (Test-Path -LiteralPath $file -PathType Leaf)) { throw "$($vm.Name) on $env:COMPUTERNAME has no guest state file (.vmgs) to replace (looked for $file)." }
        if ($NewKeyProtector) { Set-VMKeyProtector -VM $vm -NewLocalKeyProtector }
        $file
        """;

    /// <summary>After the guest state file of a VM with a new key protector was replaced: its vTPM.</summary>
    internal const string EnableTpmScript = """
        Import-Module Hyper-V
        $vm = Get-VM -Id $VmId -ErrorAction SilentlyContinue
        if (-not $vm) { throw "No VM $VmId on $env:COMPUTERNAME." }
        Enable-VMTPM -VM $vm
        """;

    /// <summary>
    /// A VM from a recovery checkpoint's staged files (<c>$Configuration</c>, spike H6). Compare-VM plans a copy with a new
    /// id; the backup's disks, network adapters and DVD drives are taken out of the plan (the restore attaches the disks it
    /// wrote, and a checkpoint's disk may still be a running VM's). A test copy without disks starts first: only a start
    /// shows whether this host can unwrap the key protector (it holds the original's guardian); refused, the answer is the
    /// refusal and no VM is created. Then the VM is imported into <c>$d.Path</c>, renamed and set up as the definition says.
    /// </summary>
    internal const string ImportScript = """
        Import-Module Hyper-V
        $d = ConvertFrom-Json $Definition
        function Plan([string]$folder) {
            $r = Compare-VM -Path $Configuration -Copy -GenerateNewId -VirtualMachinePath $folder -SnapshotFilePath $folder -SmartPagingFilePath $folder -VhdDestinationPath $folder
            Get-VMHardDiskDrive -VM $r.VM | Remove-VMHardDiskDrive
            Get-VMDvdDrive -VM $r.VM | Remove-VMDvdDrive
            Get-VMNetworkAdapter -VM $r.VM | Remove-VMNetworkAdapter
            $r = Compare-VM -CompatibilityReport $r
            $left = @($r.Incompatibilities)
            if ($left.Count -gt 0) { throw ("The backed-up configuration cannot be imported on $($env:COMPUTERNAME): " + (($left | ForEach-Object { "$($_.Message) ($($_.MessageId))" }) -join '; ')) }
            $r
        }
        $probeFolder = Join-Path (Split-Path (Split-Path $Configuration)) 'key-protector-test'
        $probe = $null
        $refused = $null
        $startFailed = $null
        try {
            $r = Plan $probeFolder
            Set-VMMemory -VM $r.VM -DynamicMemoryEnabled $false -StartupBytes 512MB
            $probe = Import-VM -CompatibilityReport $r
            Rename-VM -VM $probe -NewName "$($d.Name) (key protector test)"
            # Only a key protector that does not unwrap refuses the import; another failure (too little memory) checks nothing.
            try { Start-VM -VM $probe } catch {
                $message = ([string]$_.Exception.Message -replace '\s+', ' ').Trim()
                if ($message -match 'key protector|unwrap|guardian') { $refused = $message } else { $startFailed = $message }
            }
        } finally {
            if ($probe) {
                Stop-VM -VM $probe -TurnOff -Force -ErrorAction SilentlyContinue
                Remove-VM -VM $probe -Force -ErrorAction SilentlyContinue
            }
            Remove-Item -LiteralPath $probeFolder -Recurse -Force -ErrorAction SilentlyContinue
        }
        if ($refused) {
            ConvertTo-Json -Compress -InputObject @{ Refused = $refused }
        } else {
            $imported = $true
            $warnings = @()
            $vm = Import-VM -CompatibilityReport (Plan $d.Path)
            try {
                Rename-VM -VM $vm -NewName $d.Name

        """ + ConfigureScript + """
            } catch {

        """ + UndoScript + """
            }
            ConvertTo-Json -Compress -InputObject @{ VmId = $vm.Id.ToString().ToUpperInvariant(); Warnings = @($warnings); TestStartFailed = $startFailed }
        }
        """;

    internal const string SetStateScript = """
        Import-Module Hyper-V
        $vm = Get-VM -Id $VmId -ErrorAction SilentlyContinue
        # Gone already: done (exit 0, since the failed Get-VM would make the script's exit code 1).
        if (-not $vm) { if ($State -in 'remove', 'delete') { exit 0 }; throw "No VM $VmId on $env:COMPUTERNAME." }
        function Unregister {
            if ($vm.IsClustered) {
                Get-ClusterResource | Where-Object { $_.ResourceType -eq 'Virtual Machine' -and (Get-ClusterParameter -InputObject $_ -Name VmID).Value -eq $vm.Id.ToString() } |
                    ForEach-Object { Remove-ClusterGroup -Name $_.OwnerGroup.Name -RemoveResources -Force }
            }
            if ([string]$vm.State -ne 'Off') { Stop-VM -VM $vm -TurnOff -Force }
        }
        switch ($State) {
            'start' { Start-VM -VM $vm }
            'shutdown' { Stop-VM -VM $vm -Force }
            'turn-off' { Stop-VM -VM $vm -TurnOff -Force }
            'remove' { Unregister; Remove-VM -VM $vm -Force }
            'delete' {
                Unregister
                # Checkpoints are merged into the disks first, so that the files left are the VM's own (no parent shared with another VM).
                Get-VMSnapshot -VM $vm | Remove-VMSnapshot -IncludeAllChildSnapshots
                for ($i = 0; $i -lt 3600 -and @(Get-VMHardDiskDrive -VM $vm | Where-Object { $_.Path -like '*.avhd*' }).Count -gt 0; $i++) { Start-Sleep -Seconds 2 }
                $files = @(Get-VMHardDiskDrive -VM $vm | Where-Object { $null -eq $_.DiskNumber -and $_.Path } | ForEach-Object { $_.Path })
                if (@($files | Where-Object { $_ -like '*.avhd*' }).Count -gt 0) { throw "The checkpoints of $($vm.Name) are still being merged; it was not deleted." }
                Remove-VM -VM $vm -Force
                foreach ($f in $files) { foreach ($x in @($f, "$f.rct", "$f.mrt")) { if (Test-Path -LiteralPath $x) { Remove-Item -LiteralPath $x -Force } } }
            }
            default { throw "unknown state $State" }
        }
        """;

    /// <summary>Renames the VM, and its cluster role with it (best effort).</summary>
    internal const string RenameScript = """
        Import-Module Hyper-V
        $vm = Get-VM -Id $VmId -ErrorAction SilentlyContinue
        if (-not $vm) { throw "No VM $VmId on $env:COMPUTERNAME." }
        Rename-VM -VM $vm -NewName $Name
        if ($vm.IsClustered) {
            try {
                Get-ClusterResource | Where-Object { $_.ResourceType -eq 'Virtual Machine' -and (Get-ClusterParameter -InputObject $_ -Name VmID).Value -eq $vm.Id.ToString() } |
                    ForEach-Object { $_.OwnerGroup.Name = $Name }
            } catch { }
        }
        """;

    /// <summary>
    /// The safety checkpoint of a quick rollback: a standard checkpoint of a VM that is off. Its frozen files are the parents
    /// of the files the VM uses afterwards, which the rollback writes into; a mismatch removes it again.
    /// </summary>
    internal const string SafetyCheckpointScript = """
        Import-Module Hyper-V
        $vm = Get-VM -Id $VmId -ErrorAction SilentlyContinue
        if (-not $vm) { throw "No VM $VmId on $env:COMPUTERNAME." }
        if ([string]$vm.State -ne 'Off') { throw "$($vm.Name) is $($vm.State): the safety checkpoint is taken only when it is off." }
        $snap = Checkpoint-VM -VM $vm -SnapshotName $Name -Passthru
        $frozen = @($snap.HardDrives | Where-Object { $_.Path } | ForEach-Object { $_.Path })
        $disks = @(Get-VMHardDiskDrive -VM $vm | Where-Object { $null -eq $_.DiskNumber -and $_.Path } | ForEach-Object {
            $current = $_.Path
            $parent = (Get-VHD -Path $current).ParentPath
            if ($parent -and $frozen -contains $parent) {
                $chain = @(); $p = $parent
                while ($p) { $chain += $p; $p = (Get-VHD -Path $p).ParentPath }
                $top = Get-VHD -Path $parent
                @{ Key = "$(([string]$_.ControllerType).ToLowerInvariant())$($_.ControllerNumber):$($_.ControllerLocation)"; Chain = $chain; VirtualSize = [long]$top.Size
                   DiskId = [string]$top.DiskIdentifier; Current = $current }
            }
        })
        if ($disks.Count -ne $frozen.Count) {
            Remove-VMSnapshot -VMSnapshot $snap
            throw "The safety checkpoint of $($vm.Name) froze $($frozen -join ', '), but only $($disks.Count) of them are the parents of the VM's disks now; it was removed again."
        }
        ConvertTo-Json -Depth 6 -Compress -InputObject @{ SnapshotId = $snap.Id.ToString(); Consistency = 2; Warning = $null; Named = $true; Disks = $disks }
        """;

    /// <summary>
    /// Applies (<c>$Apply</c>) and removes a checkpoint of a VM, or only removes it, and waits up to an hour for the merge of
    /// the files written after it; answers "pending" when it still runs.
    /// </summary>
    internal const string EndCheckpointScript = """
        Import-Module Hyper-V
        $vm = Get-VM -Id $VmId -ErrorAction SilentlyContinue
        if (-not $vm) { throw "No VM $VmId on $env:COMPUTERNAME." }
        $snap = Get-VMSnapshot -VM $vm | Where-Object { $_.Id.ToString() -eq $SnapshotId } | Select-Object -First 1
        if (-not $snap) { if ($Apply) { throw "$($vm.Name) has no checkpoint $SnapshotId (any more)." }; return 'done' }
        if ($Apply) {
            if ([string]$vm.State -ne 'Off') { Stop-VM -VM $vm -TurnOff -Force }
            Restore-VMSnapshot -VMSnapshot $snap -Confirm:$false
        }
        $after = @(Get-VMHardDiskDrive -VM $vm | Where-Object { $null -eq $_.DiskNumber -and $_.Path } | ForEach-Object { $_.Path })
        Remove-VMSnapshot -VMSnapshot $snap
        $watch = [Diagnostics.Stopwatch]::StartNew()
        while ($watch.Elapsed.TotalSeconds -lt 3600) {
            $now = @(Get-VMHardDiskDrive -VM $vm | Where-Object { $null -eq $_.DiskNumber -and $_.Path } | ForEach-Object { $_.Path })
            if (@($after | Where-Object { $now -contains $_ -or (Test-Path -LiteralPath $_) }).Count -eq 0) { return 'done' }
            Start-Sleep -Seconds 1
        }
        'pending'
        """;

    /// <summary>Refuses unless the VM is off and the file is one of its disks: a write-capable open of a disk a running VM uses stopped the lab host (spike H1).</summary>
    internal const string OffDiskScript = """
        Import-Module Hyper-V
        $vm = Get-VM -Id $VmId -ErrorAction SilentlyContinue
        if (-not $vm) { throw "No VM $VmId on $env:COMPUTERNAME." }
        if ([string]$vm.State -ne 'Off') { throw "$($vm.Name) is $($vm.State); the change tracking of its disks is reset only while it is off." }
        if (-not (@(Get-VMHardDiskDrive -VM $vm | ForEach-Object { $_.Path }) -contains $Path)) { throw "$Path is not a disk file of $($vm.Name)." }
        """;

    /// <summary>Instant recovery: the host's initiator logs in to the agent's loopback target and the disks are found and taken offline.</summary>
    internal const string AttachInstantScript = """
        $s = Get-Service MSiSCSI
        if ($s.StartType -eq 'Disabled') { throw "The Microsoft iSCSI Initiator Service (MSiSCSI) is disabled on $env:COMPUTERNAME; instant recovery needs it (start type Manual is enough)." }
        if ($s.Status -ne 'Running') { Start-Service MSiSCSI }
        $t = Get-IscsiTarget -ErrorAction SilentlyContinue | Where-Object NodeAddress -eq $Target
        if (-not ($t -and $t.IsConnected)) {
            New-IscsiTargetPortal -TargetPortalAddress 127.0.0.1 -TargetPortalPortNumber $Port | Out-Null
            Connect-IscsiTarget -NodeAddress $Target -TargetPortalAddress 127.0.0.1 -TargetPortalPortNumber $Port -IsPersistent $false | Out-Null
        }
        $numbers = @()
        foreach ($serial in @(ConvertFrom-Json $Serials)) {
            $disk = $null
            for ($i = 0; $i -lt 30 -and -not $disk; $i++) {
                Update-HostStorageCache
                $disk = Get-Disk | Where-Object { $_.SerialNumber -and $_.SerialNumber.Trim() -eq $serial } | Select-Object -First 1
                if (-not $disk) { Start-Sleep -Seconds 2 }
            }
            if (-not $disk) {
                throw ("The instant disk $serial did not arrive on $env:COMPUTERNAME within 60 seconds after the login to 127.0.0.1:$Port. Disks: " +
                    ((Get-Disk | ForEach-Object { '' + $_.Number + ': ' + $_.FriendlyName + ' (' + $_.SerialNumber + ')' }) -join '; '))
            }
            if (-not $disk.IsOffline) { Set-Disk -Number $disk.Number -IsOffline $true }
            $numbers += [int]$disk.Number
        }
        ConvertTo-Json -Compress -InputObject @($numbers)
        """;

    /// <summary>Instant recovery: the initiator logs out of the agent's target and forgets its portal.</summary>
    internal const string DetachInstantScript = """
        if ((Get-Service MSiSCSI).Status -ne 'Running') { exit 0 }
        $errors = @()
        foreach ($s in @(Get-IscsiSession -ErrorAction SilentlyContinue | Where-Object TargetNodeAddress -eq $Target)) {
            try { Disconnect-IscsiTarget -SessionIdentifier $s.SessionIdentifier -Confirm:$false } catch { $errors += $_.Exception.Message }
        }
        function Portal { Get-IscsiTargetPortal -ErrorAction SilentlyContinue | Where-Object { $_.TargetPortalAddress -eq '127.0.0.1' -and $_.TargetPortalPortNumber -eq $Port } }
        if (Portal) {
            $out = iscsicli RemoveTargetPortal 127.0.0.1 $Port 2>&1
            if ($LASTEXITCODE -ne 0) { $errors += "iscsicli RemoveTargetPortal 127.0.0.1 $($Port): $(($out | Out-String).Trim())" }
        }
        # A session that broke and was replaced by a new login can refuse its logout; it is fine once none is left.
        $left = @(Get-IscsiSession -ErrorAction SilentlyContinue | Where-Object TargetNodeAddress -eq $Target).Count
        if ($left -gt 0 -or (Portal)) {
            throw ("Logging out of $Target on $env:COMPUTERNAME failed ($left session(s) left, portal 127.0.0.1:$Port " + $(if (Portal) { 'still there' } else { 'removed' }) + "): " + ($errors -join '; '))
        }
        exit 0
        """;

    /// <summary>
    /// The end of an instant recovery's move: each pass-through disk of the VM (off) is replaced by its VHDX file on the
    /// same slot; if a step fails, the pass-through disks are put back. Then the first boot device, and the cluster role.
    /// </summary>
    internal const string SwapScript = """
        Import-Module Hyper-V
        $vm = Get-VM -Id $VmId -ErrorAction SilentlyContinue
        if (-not $vm) { throw "No VM $VmId on $env:COMPUTERNAME." }
        if ([string]$vm.State -ne 'Off') { throw "$($vm.Name) is $($vm.State); its disks are switched only while it is off." }
        $done = @()
        try {
            foreach ($w in @(ConvertFrom-Json $Swaps)) {
                $drive = Get-VMHardDiskDrive -VM $vm | Where-Object { $_.DiskNumber -eq $w.DiskNumber } | Select-Object -First 1
                if (-not $drive) { throw "$($vm.Name) has no pass-through disk $($w.DiskNumber)." }
                $slot = @{ ControllerType = $drive.ControllerType; ControllerNumber = $drive.ControllerNumber; ControllerLocation = $drive.ControllerLocation }
                Remove-VMHardDiskDrive -VMHardDiskDrive $drive
                Add-VMHardDiskDrive -VM $vm @slot -Path $w.Path
                $done += @{ Slot = $slot; DiskNumber = [int]$w.DiskNumber }
            }
        } catch {
            foreach ($d in $done) {
                $slot = $d.Slot
                Get-VMHardDiskDrive -VM $vm @slot | Remove-VMHardDiskDrive -ErrorAction SilentlyContinue
                Add-VMHardDiskDrive -VM $vm @slot -DiskNumber $d.DiskNumber -ErrorAction SilentlyContinue
            }
            throw
        }
        if ($vm.Generation -eq 2) {
            $first = Get-VMHardDiskDrive -VM $vm | Sort-Object ControllerNumber, ControllerLocation | Select-Object -First 1
            if ($first) { Set-VMFirmware -VM $vm -FirstBootDevice $first }
        }
        # Its configuration leaves the instant recovery's folder for the folder of its files (on a cluster: a place every node reaches).
        if ($Folder -and ([string]$vm.ConfigurationLocation).TrimEnd('\') -ne $Folder.TrimEnd('\')) {
            try { Move-VMStorage -VM $vm -VirtualMachinePath $Folder -SnapshotFilePath $Folder -SmartPagingFilePath $Folder -ErrorAction Stop }
            catch { "warning: the VM runs from its files, but its configuration stays in $($vm.ConfigurationLocation): " + ([string]$_.Exception.Message -replace '\s+', ' ') + " Move it with Move-VMStorage." }
        }
        if ($Clustered) {
            $roleWarnings = @()
            try {
                Add-ClusterVirtualMachineRole -VMId $vm.Id -WarningVariable +roleWarnings -WarningAction SilentlyContinue | Out-Null
                foreach ($w in $roleWarnings) { 'warning: ' + ([string]$w -replace '\s+', ' ') }
            } catch { 'warning: the VM runs from its files, but it did not become a role of the cluster: ' + ([string]$_.Exception.Message -replace '\s+', ' ') }
        }
        'done'
        """;

    public async Task<HyperVHostFacts> FactsAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref _prepared, 1) == 0)
        {
            try
            {
                var installed = await RunAsync(PrepareScript, cancellationToken).ConfigureAwait(false);
                if (installed.Length > 0)
                {
                    log($"Hyper-V: installed {installed} (the role was installed without its PowerShell module).");
                }
            }
            catch (InvalidOperationException ex)
            {
                log($"Hyper-V: the PowerShell modules are missing and could not be installed: {ex.Message}");
            }
        }

        return Parse<HyperVHostFacts>(await RunAsync(FactsScript, cancellationToken).ConfigureAwait(false));
    }

    public async Task<IReadOnlyList<HyperVVm>> VmsAsync(string? vmId, CancellationToken cancellationToken)
    {
        var filter = $"$VmId = {(vmId is null ? "$null" : PowerShell.Quote(vmId))}\n";
        var vms = Parse<List<HyperVVm>>(await RunAsync(Prelude + filter + VmsScript, cancellationToken).ConfigureAwait(false));
        return [.. vms.Select(v => v with
        {
            Id = v.Id.ToUpperInvariant(),
            State = v.State.ToLowerInvariant() is "running" or "off" or "saved" or "paused" ? v.State.ToLowerInvariant() : "other",
            Disks = [.. v.Disks.Select(d => d with { DiskId = NormalizeGuid(d.DiskId) })],
        })];
    }

    public async Task<HyperVCheckpoint> CheckpointAsync(string vmId, int consistency, string name, CancellationToken cancellationToken)
    {
        var script = Prelude + $"$VmId = {PowerShell.Quote(vmId)}; $Level = {consistency}; $Name = {PowerShell.Quote(name)}\n" + CheckpointScript;
        var reply = Parse<CheckpointReply>(await RunAsync(script, cancellationToken).ConfigureAwait(false));
        if (!reply.Named)
        {
            log($"Hyper-V: the recovery checkpoint {reply.SnapshotId} of VM {vmId} keeps the name Hyper-V gave it.");
        }

        var disks = new List<HyperVFrozenDisk>();
        foreach (var disk in reply.Disks)
        {
            var (tracking, rctId) = Tracking(disk.Chain[0]);
            disks.Add(new HyperVFrozenDisk(disk.Key, disk.Chain, disk.VirtualSize, NormalizeGuid(disk.DiskId) ?? string.Empty, tracking, rctId));
        }

        return new HyperVCheckpoint(reply.SnapshotId, reply.Consistency, reply.Warning, disks);
    }

    public Task<HyperVChanges> QueryChangesAsync(string path, string rctId, long length, CancellationToken cancellationToken) =>
        Task.Run(() => virtualDisks.QueryChanges(path, rctId, length), cancellationToken);

    public async Task<HyperVReferencePoint> ConvertToReferencePointAsync(string snapshotId, CancellationToken cancellationToken) =>
        Parse<HyperVReferencePoint>(await RunAsync(Prelude + $"$SnapshotId = {PowerShell.Quote(snapshotId)}\n" + ConvertScript, cancellationToken).ConfigureAwait(false));

    public Task DestroySnapshotAsync(string snapshotId, CancellationToken cancellationToken) =>
        RunAsync(Prelude + $"$SnapshotId = {PowerShell.Quote(snapshotId)}\n" + DestroySnapshotScript, cancellationToken);

    public Task DestroyReferencePointAsync(string referencePointId, CancellationToken cancellationToken) =>
        RunAsync(Prelude + $"$ReferencePointId = {PowerShell.Quote(referencePointId)}\n" + DestroyReferencePointScript, cancellationToken);

    public async Task<IReadOnlyList<HyperVArtifact>> ArtifactsAsync(CancellationToken cancellationToken) =>
        Parse<List<HyperVArtifact>>(await RunAsync(Prelude + ArtifactsScript, cancellationToken).ConfigureAwait(false));

    public async Task<(string Id, IReadOnlyList<string> Warnings)> DefineVmAsync(HyperVVmDefinition definition, CancellationToken cancellationToken)
    {
        var script = Prelude + $"$Definition = {PowerShell.Quote(JsonSerializer.Serialize(definition))}\n" + DefineScript;
        // The id is the script's last line; cmdlets such as Add-ClusterVirtualMachineRole may write warnings around it.
        var lines = await RunLinesAsync(script, cancellationToken).ConfigureAwait(false);
        var id = lines.LastOrDefault(l => Guid.TryParse(l, out _))
            ?? throw new InvalidDataException($"New-VM on this host answered \"{string.Join(" ", lines)}\" instead of the new VM's id.");
        return (id, [.. lines.Where(l => l.StartsWith("warning: ", StringComparison.Ordinal)).Select(l => l["warning: ".Length..])]);
    }

    public Task SetStateAsync(string vmId, string state, CancellationToken cancellationToken) =>
        RunAsync($"$VmId = {PowerShell.Quote(vmId)}; $State = {PowerShell.Quote(state)}\n" + SetStateScript, cancellationToken);

    public Task RenameVmAsync(string vmId, string name, CancellationToken cancellationToken) =>
        RunAsync($"$VmId = {PowerShell.Quote(vmId)}; $Name = {PowerShell.Quote(name)}\n" + RenameScript, cancellationToken);

    public async Task<HyperVCheckpoint> SafetyCheckpointAsync(string vmId, string name, CancellationToken cancellationToken)
    {
        var reply = Parse<CheckpointReply>(await RunAsync($"$VmId = {PowerShell.Quote(vmId)}; $Name = {PowerShell.Quote(name)}\n" + SafetyCheckpointScript, cancellationToken)
            .ConfigureAwait(false));
        return new HyperVCheckpoint(reply.SnapshotId, reply.Consistency, null,
            [.. reply.Disks.Select(d => new HyperVFrozenDisk(d.Key, d.Chain, d.VirtualSize, NormalizeGuid(d.DiskId) ?? string.Empty, false, null) { Current = d.Current })]);
    }

    public Task ApplyCheckpointAsync(string vmId, string snapshotId, CancellationToken cancellationToken) =>
        RunAsync($"$VmId = {PowerShell.Quote(vmId)}; $SnapshotId = {PowerShell.Quote(snapshotId)}; $Apply = $true\n" + EndCheckpointScript, cancellationToken);

    public async Task<bool> RemoveCheckpointAsync(string vmId, string snapshotId, CancellationToken cancellationToken) =>
        (await RunAsync($"$VmId = {PowerShell.Quote(vmId)}; $SnapshotId = {PowerShell.Quote(snapshotId)}; $Apply = $false\n" + EndCheckpointScript, cancellationToken)
            .ConfigureAwait(false)).Trim() == "pending";

    public async Task ResetTrackingAsync(string vmId, string path, CancellationToken cancellationToken)
    {
        await RunAsync($"$VmId = {PowerShell.Quote(vmId)}; $Path = {PowerShell.Quote(path)}\n" + OffDiskScript, cancellationToken).ConfigureAwait(false);
        var id = await Task.Run(() => virtualDisks.ResetTracking(path), cancellationToken).ConfigureAwait(false);
        log($"Hyper-V: change tracking of {path} reset; its RCT id is now {id}.");
    }

    public bool AuthorizeInstant(IPEndPoint initiator, string initiatorName, int port)
    {
        if (port <= 0 || !IPAddress.IsLoopback(initiator.Address))
        {
            return false;
        }

        var pid = TcpOwner.Pid(initiator, port);
        if (pid <= 0)
        {
            log($"Hyper-V: the iSCSI login from {initiator} to 127.0.0.1:{port} was refused: its connection's process was not found.");
            return false;
        }

        var known = _initiator;
        if (known is null || (known.Pid != pid && pid != SystemProcess) || !string.Equals(known.Name, initiatorName, StringComparison.OrdinalIgnoreCase))
        {
            // The initiator service may have restarted (new process) since it was last looked up.
            known = LookUpInitiator();
        }

        if (known is null || !string.Equals(known.Name, initiatorName, StringComparison.OrdinalIgnoreCase))
        {
            log($"Hyper-V: the iSCSI login of {initiatorName} from {initiator} to 127.0.0.1:{port} was refused: " +
                (known is null ? "the iSCSI initiator of this host could not be looked up." : $"this host's iSCSI initiator is {known.Name}."));
            return false;
        }

        if (pid == known.Pid)
        {
            return true;
        }

        // When a session's connection breaks (the agent restarted), the initiator's driver logs in again from the kernel:
        // that connection belongs to the System process. Only that driver speaks iSCSI from there.
        if (pid == SystemProcess)
        {
            log($"Hyper-V: the iSCSI initiator of this host logs in again to 127.0.0.1:{port} (a session reconnecting).");
            return true;
        }

        log($"Hyper-V: the iSCSI login of {initiatorName} from {initiator} to 127.0.0.1:{port} was refused: it came from process {pid}, " +
            $"not from the iSCSI initiator service (process {known.Pid}) or its driver.");
        return false;
    }

    /// <summary>The process that owns connections made by drivers in the kernel.</summary>
    private const int SystemProcess = 4;

    private sealed record Initiator(int Pid, string Name);

    private Initiator? LookUpInitiator()
    {
        lock (_initiatorLock)
        {
            if (_initiator is { } fresh && DateTime.UtcNow - _initiatorRead < TimeSpan.FromSeconds(5))
            {
                return fresh;
            }

            var clock = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                var lines = RunLinesAsync(
                    "(Get-CimInstance Win32_Service -Filter \"Name='MSiSCSI'\").ProcessId\n" +
                    "$n = (Get-InitiatorPort -ErrorAction SilentlyContinue | Where-Object ConnectionType -eq 'iSCSI' | Select-Object -First 1).NodeAddress\n" +
                    "if (-not $n) { $n = (Get-CimInstance -Namespace root\\wmi -ClassName MSiSCSIInitiator_MethodClass).iSCSINodeName }; $n",
                    CancellationToken.None).GetAwaiter().GetResult();
                _initiatorRead = DateTime.UtcNow;
                _initiator = lines.Count >= 2 && int.TryParse(lines[0], NumberStyles.None, CultureInfo.InvariantCulture, out var pid) && pid > 0 ? new Initiator(pid, lines[1]) : null;
                if (clock.Elapsed > TimeSpan.FromSeconds(2))
                {
                    log($"Hyper-V: looking up this host's iSCSI initiator for a login took {clock.Elapsed.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture)} s.");
                }
            }
            catch (InvalidOperationException ex)
            {
                log($"Hyper-V: the iSCSI initiator of this host could not be looked up ({ex.Message}); instant recovery logins are refused until it can.");
                _initiator = null;
            }

            return _initiator;
        }
    }

    public async Task<IReadOnlyList<int>> AttachInstantAsync(int port, string targetName, IReadOnlyList<string> serials, CancellationToken cancellationToken)
    {
        // With an unsafe SAN policy the disks would come online on the host, which could mount the guest's volumes.
        var policy = await WindowsSanCheck.PolicyAsync(powershell, cancellationToken).ConfigureAwait(false);
        if (!WindowsSanCheck.SafePolicies.Contains(policy, StringComparer.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"The SAN policy of {Environment.MachineName} is {policy ?? "unknown"}: the instant disks would come online on the host, which could mount the guest's volumes. " +
                "Instant recovery needs Offline Shared (the default of Windows Server): Set-StorageSetting -NewDiskPolicy OfflineShared.");
        }

        LookUpInitiator();
        var script = $"$Port = {port}; $Target = {PowerShell.Quote(targetName)}; $Serials = {PowerShell.Quote(JsonSerializer.Serialize(serials))}\n" + AttachInstantScript;
        var numbers = Parse<List<int>>(await RunAsync(script, cancellationToken).ConfigureAwait(false));
        if (numbers.Count != serials.Count)
        {
            throw new InvalidDataException($"The host found {numbers.Count} of the {serials.Count} instant disks.");
        }

        log($"Hyper-V: instant disks {string.Join(", ", serials)} are disks {string.Join(", ", numbers)} of this host (offline), from 127.0.0.1:{port}.");
        return numbers;
    }

    public Task DetachInstantAsync(int port, string targetName, CancellationToken cancellationToken) =>
        RunAsync($"$Port = {port}; $Target = {PowerShell.Quote(targetName)}\n" + DetachInstantScript, cancellationToken);

    public async Task<IReadOnlyList<string>> SwapToVhdxAsync(
        string vmId, IReadOnlyList<(int DiskNumber, string Path)> disks, bool clustered, string configurationFolder, CancellationToken cancellationToken)
    {
        var swaps = JsonSerializer.Serialize(disks.Select(d => new { d.DiskNumber, d.Path }));
        var lines = await RunLinesAsync(
            $"$VmId = {PowerShell.Quote(vmId)}; $Swaps = {PowerShell.Quote(swaps)}; $Clustered = {(clustered ? "$true" : "$false")}; $Folder = {PowerShell.Quote(configurationFolder)}\n" +
            SwapScript, cancellationToken).ConfigureAwait(false);
        return [.. lines.Where(l => l.StartsWith("warning: ", StringComparison.Ordinal)).Select(l => l["warning: ".Length..])];
    }

    public async Task<HyperVGuestState> GuestStateAsync(string snapshotId, CancellationToken cancellationToken) =>
        Parse<HyperVGuestState>(await RunAsync(Prelude + $"$SnapshotId = {PowerShell.Quote(snapshotId)}\n" + GuestStateScript, cancellationToken).ConfigureAwait(false));

    public async Task RestoreGuestStateAsync(string vmId, string stagedFile, bool newKeyProtector, CancellationToken cancellationToken)
    {
        var content = await File.ReadAllBytesAsync(stagedFile, cancellationToken).ConfigureAwait(false);
        var target = await RunAsync(
            Prelude + $"$VmId = {PowerShell.Quote(vmId)}; $NewKeyProtector = {(newKeyProtector ? "$true" : "$false")}\n" + GuestStateTargetScript, cancellationToken).ConfigureAwait(false);
        if (!Path.IsPathFullyQualified(target) || !target.EndsWith(".vmgs", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException($"The host named \"{target}\" as the guest state file of VM {vmId}.");
        }

        // In place: the file keeps the permissions Hyper-V gave it (the VM's own account).
        await GuestStateFileIo.ReplaceContentAsync(target, content, cancellationToken).ConfigureAwait(false);
        log($"Hyper-V: the guest state file {target} of VM {vmId} replaced with {stagedFile} ({content.Length} bytes){(newKeyProtector ? " after a new local key protector" : string.Empty)}.");
        if (newKeyProtector)
        {
            await RunAsync($"$VmId = {PowerShell.Quote(vmId)}\n" + EnableTpmScript, cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task<HyperVImported> ImportVmAsync(string stagedConfiguration, HyperVVmDefinition definition, CancellationToken cancellationToken)
    {
        var script = Prelude + $"$Configuration = {PowerShell.Quote(stagedConfiguration)}; $Definition = {PowerShell.Quote(JsonSerializer.Serialize(definition))}\n" + ImportScript;
        var reply = Parse<ImportReply>(await RunAsync(script, cancellationToken).ConfigureAwait(false));
        if (reply.Refused is { Length: > 0 } refused)
        {
            log($"Hyper-V: {definition.Name} was not imported from {stagedConfiguration}: its test copy did not start on this host ({refused}).");
            return new HyperVImported(null, [], refused);
        }

        var id = reply.VmId is { } vm && Guid.TryParse(vm, out _) ? vm : throw new InvalidDataException($"Import-VM on this host answered no VM id for {definition.Name}.");
        return new HyperVImported(id, reply.Warnings ?? [], TestStartFailed: reply.TestStartFailed is { Length: > 0 } failed ? failed : null);
    }

    /// <summary>The process that owns the client end of a loopback TCP connection (IPv4).</summary>
    private static class TcpOwner
    {
        private const int AfInet = 2;
        private const int TcpTableOwnerPidAll = 5;

        public static int Pid(IPEndPoint client, int serverPort)
        {
            if (!OperatingSystem.IsWindows())
            {
                return -1;
            }

            var size = 0;
            _ = GetExtendedTcpTable(IntPtr.Zero, ref size, false, AfInet, TcpTableOwnerPidAll, 0);
            for (var attempt = 0; attempt < 3; attempt++)
            {
                var buffer = Marshal.AllocHGlobal(size);
                try
                {
                    var result = GetExtendedTcpTable(buffer, ref size, false, AfInet, TcpTableOwnerPidAll, 0);
                    if (result == 122)
                    {
                        // ERROR_INSUFFICIENT_BUFFER: the table grew meanwhile; size holds the new size.
                        continue;
                    }

                    if (result != 0)
                    {
                        return -1;
                    }

                    var count = Marshal.ReadInt32(buffer);
                    for (var i = 0; i < count; i++)
                    {
                        // MIB_TCPROW_OWNER_PID: state, local address, local port, remote address, remote port, pid.
                        var row = IntPtr.Add(buffer, 4 + i * 24);
                        if (Port(Marshal.ReadInt32(row, 8)) == client.Port && Port(Marshal.ReadInt32(row, 16)) == serverPort)
                        {
                            return Marshal.ReadInt32(row, 20);
                        }
                    }

                    return -1;
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }
            }

            return -1;
        }

        private static int Port(int raw) => ((raw & 0xFF) << 8) | ((raw >> 8) & 0xFF);

        [DllImport("iphlpapi.dll", SetLastError = true)]
        private static extern uint GetExtendedTcpTable(IntPtr table, ref int size, [MarshalAs(UnmanagedType.Bool)] bool order, int af, int tableClass, uint reserved);
    }

    /// <summary>The RCT state of a frozen file; a disk without change tracking (configuration version below 6.2) is read in full each time.</summary>
    private (bool Tracking, string? RctId) Tracking(string path)
    {
        try
        {
            return virtualDisks.TrackingState(path);
        }
        catch (Win32Exception ex)
        {
            log($"Hyper-V: no change tracking state for {path} ({ex.Message}); this disk is read in full.");
            return (false, null);
        }
    }

    /// <summary>Runs a script; its last line is the answer. A failure throws with the script's error text.</summary>
    private async Task<string> RunAsync(string script, CancellationToken cancellationToken) =>
        (await RunLinesAsync(script, cancellationToken).ConfigureAwait(false)) is { Count: > 0 } lines ? lines[^1] : string.Empty;

    /// <summary>The lines the script wrote (without PowerShell's stderr part, which is logged).</summary>
    private async Task<IReadOnlyList<string>> RunLinesAsync(string script, CancellationToken cancellationToken)
    {
        var (code, output) = await powershell(script, cancellationToken).ConfigureAwait(false);
        if (code != 0)
        {
            throw new InvalidOperationException(output.Trim().Length > 0 ? output.Trim() : $"PowerShell ended with exit code {code}");
        }

        // The answer is the last line the script wrote; what PowerShell wrote to stderr (warnings and other records in
        // its CLIXML wrapping) follows the output and is only logged.
        var (answer, stderr) = SplitClixml(output);
        if (stderr.Length > 0)
        {
            log($"Hyper-V script wrote to stderr: {(stderr.Length > 2000 ? stderr[..2000] + "…" : stderr)}");
        }

        return answer.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    /// <summary>The script's own output, and PowerShell's CLIXML stderr part (empty when there is none).</summary>
    internal static (string Output, string Stderr) SplitClixml(string output)
    {
        var start = output.IndexOf("#< CLIXML", StringComparison.Ordinal);
        return start < 0 ? (output, string.Empty) : (output[..start], output[start..].Trim());
    }

    private static T Parse<T>(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<T>(json, Json) ?? throw new InvalidDataException("The host answered null.");
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"The host's answer is not what the Hyper-V module expects ({ex.Message}): {(json.Length > 300 ? json[..300] + "…" : json)}", ex);
        }
    }

    private static string? NormalizeGuid(string? value) => Guid.TryParse(value, out var guid) ? guid.ToString("D") : value;

    private sealed record CheckpointReply(string SnapshotId, int Consistency, string? Warning, bool Named, List<FrozenReply> Disks);

    private sealed record FrozenReply(string Key, List<string> Chain, long VirtualSize, string? DiskId, string? Current = null);

    private sealed record ImportReply(string? VmId, List<string>? Warnings, string? Refused, string? TestStartFailed = null);
}
