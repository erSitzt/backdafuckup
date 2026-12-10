using Backdafuckup.Core.Hypervisor;
using Backdafuckup.Core.Operations;

namespace Backdafuckup.VSphere;

/// <summary>Managed proxy VMs of this vCenter (<see cref="VSphereManagedProxies"/>).</summary>
internal sealed partial class VSphereHypervisorSession : IManagedProxyPlatform
{
    private VSphereManagedProxies? _managedProxies;

    private VSphereManagedProxies ManagedProxies => _managedProxies ??= new VSphereManagedProxies(this);

    public Task<IReadOnlyList<string>> CheckManagedProxiesAsync(ManagedProxyConfig config, CancellationToken cancellationToken) =>
        ManagedProxies.CheckAsync(config, cancellationToken);

    public Task<ManagedProxyVm> DeployManagedProxyAsync(ManagedProxyDeployment deployment, IManagedProxyImage image, IOperationLog log, CancellationToken cancellationToken) =>
        ManagedProxies.DeployAsync(deployment, image, log, cancellationToken);

    public Task FinishManagedProxyAsync(ManagedProxyVm vm, IOperationLog log, CancellationToken cancellationToken) =>
        ManagedProxies.FinishAsync(vm, log, cancellationToken);

    public Task RemoveManagedProxySeedAsync(Guid proxyId, IOperationLog log, CancellationToken cancellationToken) =>
        ManagedProxies.RemoveSeedAsync(proxyId, log, cancellationToken);

    public Task RemoveManagedProxyAsync(string vmId, Guid proxyId, IOperationLog log, CancellationToken cancellationToken) =>
        ManagedProxies.RemoveAsync(vmId, proxyId, log, cancellationToken);

    public Task<IReadOnlyList<ManagedProxyVmInfo>> FindManagedProxiesAsync(CancellationToken cancellationToken) =>
        ManagedProxies.FindAsync(cancellationToken);
}
