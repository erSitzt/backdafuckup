namespace Backdafuckup.Server.Security;

/// <summary>
/// The minimum role of every endpoint of the console's API, by method and route pattern: the inventory of spec
/// 2026-11-22-2200 (section 2), in one place to review. <see cref="RoleEndpointDataSource"/> gives each endpoint its
/// policy from here; one that is not listed falls to the fallback policy (administrators only), and a test fails for it.
/// Machine endpoints (agents, proxies, movers, cluster and tape agents) check their own keys and are not listed.
/// </summary>
public static class EndpointRoles
{
    /// <summary>The endpoint needs no sign-in (setup, sign-in); it must allow anonymous access itself.</summary>
    public const string Anonymous = "Anonymous";

    /// <summary>"METHOD /route/pattern" to policy (or <see cref="Anonymous"/>).</summary>
    public static IReadOnlyDictionary<string, string> Policies { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        // about
        ["GET /api/about"] = Security.Policies.SignedIn,
        ["GET /api/about/third-party"] = Security.Policies.SignedIn,
        ["GET /api/about/update"] = Security.Policies.SignedIn,
        ["POST /api/about/update/check"] = Security.Policies.Administer,
        // ad
        ["GET /api/ad/explores"] = Security.Policies.ScopedRestore,
        ["POST /api/ad/explores"] = Security.Policies.ScopedRestore, // opens a directory backup
        ["DELETE /api/ad/explores/{id:guid}"] = Security.Policies.ScopedRestore,
        ["GET /api/ad/explores/{id:guid}"] = Security.Policies.ScopedRestore,
        ["POST /api/ad/explores/{id:guid}/authoritative"] = Security.Policies.Administer, // stops AD DS and exchanges the DC's database
        ["POST /api/ad/explores/{id:guid}/authoritative/check"] = Security.Policies.Administer,
        ["GET /api/ad/explores/{id:guid}/dns/zones"] = Security.Policies.ScopedRestore, // DNS zones of a directory backup
        ["GET /api/ad/explores/{id:guid}/dns/zones/{guid:guid}"] = Security.Policies.ScopedRestore, // a DNS zone's settings
        ["POST /api/ad/explores/{id:guid}/dns/zones/{guid:guid}/names"] = Security.Policies.ScopedRestore, // a DNS zone's names and records
        ["GET /api/ad/explores/{id:guid}/gpos"] = Security.Policies.ScopedRestore, // group policies with links and WMI filters
        ["GET /api/ad/explores/{id:guid}/sites"] = Security.Policies.ScopedRestore, // sites, subnets and site links of the configuration partition
        ["GET /api/ad/explores/{id:guid}/objects/{guid:guid}"] = Security.Policies.ScopedRestore, // directory object attributes
        ["POST /api/ad/explores/{id:guid}/restore"] = Security.Policies.ScopedRestore,
        ["POST /api/ad/explores/{id:guid}/restore/plan"] = Security.Policies.ScopedRestore,
        ["POST /api/ad/explores/{id:guid}/search"] = Security.Policies.ScopedRestore, // directory search
        ["GET /api/ad/explores/{id:guid}/tree"] = Security.Policies.ScopedRestore, // directory tree
        ["GET /api/ad/restore-points/{id:guid}/targets"] = Security.Policies.ScopedRestore,
        // agents
        ["GET /api/agents"] = Security.Policies.ScopedRead,
        ["POST /api/agents/install"] = Security.Policies.Administer,
        ["GET /api/agents/package"] = Security.Policies.Administer, // setup package contains the enrollment secret
        ["GET /api/agents/settings"] = Security.Policies.Administer, // returns the agent enrollment secret
        ["PUT /api/agents/settings"] = Security.Policies.Administer,
        ["POST /api/agents/settings/renew-secret"] = Security.Policies.Administer,
        ["DELETE /api/agents/{id:guid}"] = Security.Policies.Administer,
        ["POST /api/agents/{id:guid}/test"] = Security.Policies.Operate,
        ["POST /api/agents/{id:guid}/restart"] = Security.Policies.Administer, // ends the agent for its service to start it again
        // auth
        ["POST /api/auth/login"] = Anonymous,
        ["POST /api/auth/logout"] = Security.Policies.SignedIn,
        ["GET /api/auth/me"] = Security.Policies.SignedIn,
        ["GET /api/auth/scope"] = Security.Policies.SignedIn, // the caller's own roles on object groups
        // computers
        ["GET /api/computers"] = Security.Policies.ReadOnly,
        ["POST /api/computers"] = Security.Policies.Administer,
        ["GET /api/computers/connection"] = Security.Policies.ReadOnly,
        // connections
        ["GET /api/connections"] = Security.Policies.ScopedRead,
        ["POST /api/connections"] = Security.Policies.Administer,
        ["POST /api/connections/probe"] = Security.Policies.Administer,
        ["GET /api/connections/usage-queries"] = Security.Policies.ReadOnly,
        ["DELETE /api/connections/{id:guid}"] = Security.Policies.Administer,
        ["GET /api/connections/{id:guid}"] = Security.Policies.ReadOnly,
        ["POST /api/connections/{id:guid}/agent"] = Security.Policies.Administer,
        ["PUT /api/connections/{id:guid}/account"] = Security.Policies.Administer,
        ["GET /api/connections/{id:guid}/inventory"] = Security.Policies.ScopedRead,
        ["PUT /api/connections/{id:guid}/platforms"] = Security.Policies.Administer,
        ["GET /api/connections/{id:guid}/vms/{nativeId}/disks"] = Security.Policies.Administer, // for the job editor: reads the platform live
        ["POST /api/connections/{id:guid}/rescan"] = Security.Policies.Operate,
        ["GET /api/connections/{id:guid}/managed-proxies"] = Security.Policies.Administer,
        ["PUT /api/connections/{id:guid}/managed-proxies"] = Security.Policies.Administer,
        ["POST /api/connections/{id:guid}/managed-proxies/test"] = Security.Policies.Administer,
        ["DELETE /api/connections/{id:guid}/managed-proxies/{proxyId:guid}"] = Security.Policies.Administer,
        ["GET /api/managed-proxies/image"] = Security.Policies.Administer,
        ["POST /api/managed-proxies/image/download"] = Security.Policies.Administer,
        ["PUT /api/managed-proxies/image"] = Security.Policies.Administer,
        ["DELETE /api/connections/{id:guid}/usage-source"] = Security.Policies.Administer,
        ["PUT /api/connections/{id:guid}/usage-source"] = Security.Policies.Administer,
        ["POST /api/connections/{id:guid}/usage-source/test"] = Security.Policies.Administer,
        // credentials
        ["GET /api/credentials"] = Security.Policies.ScopedRead,
        ["POST /api/credentials"] = Security.Policies.Administer,
        ["GET /api/credentials/linux"] = Security.Policies.ReadOnly,
        ["POST /api/credentials/linux"] = Security.Policies.Administer,
        ["DELETE /api/credentials/linux/{id:guid}"] = Security.Policies.Administer,
        ["GET /api/credentials/sql"] = Security.Policies.ScopedRead,
        ["POST /api/credentials/sql"] = Security.Policies.Administer,
        ["DELETE /api/credentials/sql/{id:guid}"] = Security.Policies.Administer,
        ["DELETE /api/credentials/{id:guid}"] = Security.Policies.Administer,
        // dashboard
        ["GET /api/dashboard"] = Security.Policies.ReadOnly,
        // file-restore
        ["GET /api/file-restore/downloads/{token}"] = Security.Policies.ScopedRestore, // zip of files from a restore point
        ["GET /api/file-restore/mounts"] = Security.Policies.ScopedRestore,
        ["POST /api/file-restore/mounts"] = Security.Policies.ScopedRestore, // opens a restore point for browsing
        ["DELETE /api/file-restore/mounts/{id:guid}"] = Security.Policies.ScopedRestore,
        ["GET /api/file-restore/mounts/{id:guid}"] = Security.Policies.ScopedRestore,
        ["GET /api/file-restore/mounts/{id:guid}/changes"] = Security.Policies.ScopedRestore, // names of the files changed since the previous restore point
        ["POST /api/file-restore/mounts/{id:guid}/downloads"] = Security.Policies.ScopedRestore, // zip of files from a restore point
        ["GET /api/file-restore/mounts/{id:guid}/entries"] = Security.Policies.ScopedRestore, // file and folder names of a guest
        ["GET /api/file-restore/mounts/{id:guid}/file"] = Security.Policies.ScopedRestore, // file content from a restore point
        ["GET /api/file-restore/mounts/{id:guid}/sql"] = Security.Policies.ScopedRestore,
        ["POST /api/file-restore/mounts/{id:guid}/sql/downloads"] = Security.Policies.ScopedRestore, // database files from a restore point
        ["POST /api/file-restore/restores"] = Security.Policies.ScopedRestore,
        // help: the manual and the console's context help (no data of the installation)
        ["GET /api/help/bundle"] = Security.Policies.SignedIn,
        ["GET /api/help/chapters/{slug}"] = Security.Policies.SignedIn,
        ["GET /api/help/getting-started"] = Security.Policies.Administer, // the first steps of the installation
        ["GET /api/help/images/{name}"] = Security.Policies.SignedIn, // the manual's example screens
        ["PUT /api/help/getting-started"] = Security.Policies.Administer,
        ["GET /api/help/search"] = Security.Policies.SignedIn,
        ["GET /api/help/tour"] = Security.Policies.SignedIn, // the caller's own tour flag
        ["PUT /api/help/tour"] = Security.Policies.SignedIn, // the caller's own tour flag
        ["GET /api/help/language"] = Security.Policies.SignedIn, // the caller's own manual language
        ["PUT /api/help/language"] = Security.Policies.SignedIn, // the caller's own manual language
        // home
        ["GET /api/home"] = Security.Policies.ReadOnly, // the home screen's cards (every VM and job; roles on groups only get their own pages)
        ["DELETE /api/home/layout"] = Security.Policies.SignedIn, // the caller's own home screen
        ["GET /api/home/layout"] = Security.Policies.SignedIn, // the caller's own home screen
        ["PUT /api/home/layout"] = Security.Policies.SignedIn, // the caller's own home screen
        ["PUT /api/home/layout/default"] = Security.Policies.Administer,
        // instant-recoveries
        ["GET /api/instant-recoveries"] = Security.Policies.ScopedRead,
        ["POST /api/instant-recoveries"] = Security.Policies.ScopedRestore,
        ["GET /api/instant-recoveries/host"] = Security.Policies.ScopedRead,
        ["GET /api/instant-recoveries/server"] = Security.Policies.ScopedRead,
        ["GET /api/instant-recoveries/{sessionId:guid}"] = Security.Policies.ScopedRead,
        ["POST /api/instant-recoveries/{sessionId:guid}/migrate"] = Security.Policies.ScopedRestore,
        ["POST /api/instant-recoveries/{sessionId:guid}/stop"] = Security.Policies.ScopedRestore,
        // jobs
        ["GET /api/jobs"] = Security.Policies.ScopedRead,
        ["POST /api/jobs"] = Security.Policies.Administer,
        ["DELETE /api/jobs/{id:guid}"] = Security.Policies.Administer,
        ["GET /api/jobs/{id:guid}"] = Security.Policies.ScopedRead,
        ["PUT /api/jobs/{id:guid}"] = Security.Policies.Administer,
        ["POST /api/jobs/{id:guid}/enabled/{enabled:bool}"] = Security.Policies.ScopedOperate,
        ["POST /api/jobs/{id:guid}/run"] = Security.Policies.ScopedOperate,
        // keys (the shared key list of tape pools and encrypted repositories, spec 2026-12-09-2316)
        ["GET /api/keys"] = Security.Policies.ReadOnly,
        ["POST /api/keys"] = Security.Policies.Administer,
        ["DELETE /api/keys/{id:guid}"] = Security.Policies.Administer,
        ["POST /api/keys/{id:guid}/file"] = Security.Policies.Administer, // the key file, once
        ["GET /api/keys/wanted"] = Security.Policies.ReadOnly,
        // kubernetes
        ["POST /api/kubernetes/cluster-restores"] = Security.Policies.Restore,
        ["GET /api/kubernetes/cluster-runs/{sessionId:guid}"] = Security.Policies.ReadOnly,
        ["GET /api/kubernetes/mover"] = Security.Policies.ReadOnly,
        ["PUT /api/kubernetes/mover"] = Security.Policies.Administer,
        ["POST /api/kubernetes/mover/push"] = Security.Policies.Administer,
        ["GET /api/kubernetes/platforms"] = Security.Policies.ReadOnly,
        ["GET /api/kubernetes/setup.yaml"] = Security.Policies.Administer, // manifest with the cluster agent token
        // proxies
        ["GET /api/proxies"] = Security.Policies.ReadOnly,
        ["POST /api/proxies"] = Security.Policies.Administer,
        ["GET /api/proxies/package"] = Security.Policies.Administer,
        ["GET /api/proxies/package/{name}"] = Security.Policies.Administer,
        ["DELETE /api/proxies/{id:guid}"] = Security.Policies.Administer,
        ["PUT /api/proxies/{id:guid}/tape"] = Security.Policies.Administer, // lets the proxy serve its machine's tape devices
        ["POST /api/proxies/{id:guid}/renew"] = Security.Policies.Administer,
        ["POST /api/proxies/{id:guid}/restart"] = Security.Policies.Administer, // ends the agent for its service to start it again
        ["PUT /api/proxies/{id:guid}/repository-disks"] = Security.Policies.Administer, // lets the proxy partition and format LUNs
        ["PUT /api/proxies/{id:guid}/automatic"] = Security.Policies.Administer, // which proxies jobs pick automatically
        ["POST /api/proxies/{id:guid}/tape/iscsi/discover"] = Security.Policies.Administer,
        ["POST /api/proxies/{id:guid}/tape/iscsi/connect"] = Security.Policies.Administer, // logs the proxy in to targets, also at boot
        ["POST /api/proxies/{id:guid}/tape/iscsi/disconnect"] = Security.Policies.Administer,
        ["GET /api/proxies/{id:guid}/repository-disks"] = Security.Policies.Administer,
        ["POST /api/proxies/{id:guid}/repository-disks/scan"] = Security.Policies.Administer, // logs the proxy in to a target
        ["POST /api/proxies/{id:guid}/repository-disks"] = Security.Policies.Administer, // partitions, formats and mounts a LUN
        ["POST /api/proxies/{id:guid}/repository-disks/{name}/remove"] = Security.Policies.Administer, // unmounts and forgets a repository disk
        // repositories
        ["GET /api/repositories"] = Security.Policies.ScopedRead,
        ["POST /api/repositories"] = Security.Policies.Administer,
        ["POST /api/repositories/object-store/probe"] = Security.Policies.Administer, // tries keys against a bucket
        ["PUT /api/repositories/{id:guid}/object-store"] = Security.Policies.Administer,
        ["DELETE /api/repositories/{id:guid}"] = Security.Policies.Administer,
        ["GET /api/repositories/{id:guid}/chains"] = Security.Policies.ReadOnly,
        ["GET /api/repositories/{id:guid}/contents"] = Security.Policies.ReadOnly,
        ["POST /api/repositories/{id:guid}/delete-backups"] = Security.Policies.Administer, // deletes restore points, like DELETE /api/restore-points/{id}
        ["POST /api/repositories/{id:guid}/delete-backups/preview"] = Security.Policies.Administer,
        ["DELETE /api/repositories/{id:guid}/evacuate"] = Security.Policies.Administer,
        ["POST /api/repositories/{id:guid}/evacuate"] = Security.Policies.Administer,
        ["PUT /api/repositories/{id:guid}/extent"] = Security.Policies.Administer,
        ["POST /api/repositories/{id:guid}/extents"] = Security.Policies.Administer,
        ["POST /api/repositories/{id:guid}/gc"] = Security.Policies.Administer,
        ["POST /api/repositories/{id:guid}/object-store/rollback"] = Security.Policies.Administer, // changes the bucket
        ["POST /api/repositories/{id:guid}/moves"] = Security.Policies.Administer,
        ["POST /api/repositories/{id:guid}/packs"] = Security.Policies.Administer,
        ["POST /api/repositories/{id:guid}/rebalance/plan"] = Security.Policies.Administer,
        ["POST /api/repositories/{id:guid}/rescan"] = Security.Policies.Operate,
        ["PUT /api/repositories/{id:guid}/settings"] = Security.Policies.Administer,
        // restore-points
        ["GET /api/restore-points"] = Security.Policies.ScopedRead,
        ["GET /api/restore-points/vms"] = Security.Policies.ScopedRead,
        ["DELETE /api/restore-points/{id:guid}"] = Security.Policies.Administer,
        ["GET /api/restore-points/{id:guid}"] = Security.Policies.ScopedRead,
        ["GET /api/restore-points/{id:guid}/kubernetes"] = Security.Policies.ReadOnly,
        ["GET /api/restore-points/{id:guid}/kubernetes/compare"] = Security.Policies.Restore, // backed-up vs live objects, Secrets included
        ["GET /api/restore-points/{id:guid}/kubernetes/object"] = Security.Policies.Restore, // object as backed up, Secrets included
        ["POST /api/restore-points/{id:guid}/kubernetes/restore-plan"] = Security.Policies.Restore,
        ["POST /api/restore-points/{id:guid}/verify"] = Security.Policies.ScopedOperate,
        // restores
        ["POST /api/restores"] = Security.Policies.ScopedRestore,
        // sessions
        ["GET /api/sessions"] = Security.Policies.ScopedRead,
        ["GET /api/sessions/{id:guid}"] = Security.Policies.ScopedRead,
        ["GET /api/sessions/{id:guid}/log"] = Security.Policies.ScopedRead,
        ["POST /api/sessions/{id:guid}/stop"] = Security.Policies.SqlPublish, // a SQL publisher its own publishes and exports, a restore operator restore kinds (the handler checks); Operator any
        ["GET /api/sessions/{id:guid}/throughput"] = Security.Policies.ScopedRead,
        ["GET /api/sessions/{id:guid}/data-path"] = Security.Policies.ScopedRead,
        // settings
        ["GET /api/settings/data-path"] = Security.Policies.ReadOnly,
        ["PUT /api/settings/data-path"] = Security.Policies.Administer,
        ["GET /api/settings/updates"] = Security.Policies.ReadOnly,
        ["PUT /api/settings/updates"] = Security.Policies.Administer,
        ["GET /api/settings/key-ring"] = Security.Policies.Administer,
        ["POST /api/settings/key-ring/export"] = Security.Policies.Administer, // the key ring, encrypted with the caller's passphrase
        // setup
        ["POST /api/setup"] = Anonymous,
        ["GET /api/setup/status"] = Anonymous,
        // sql
        ["GET /api/sql/backup-days/{sessionId:guid}"] = Security.Policies.ReadOnly,
        ["GET /api/sql/backup-runs/{id:guid}/lines"] = Security.Policies.ReadOnly,
        ["GET /api/sql/backup-sets/downloads/{token}"] = Security.Policies.SqlPublish, // downloads database backups
        ["POST /api/sql/backup-sets/{id:guid}/link"] = Security.Policies.SqlPublish, // download link for a backup set
        ["GET /api/sql/databases"] = Security.Policies.ScopedRead,
        ["GET /api/sql/databases/{id:guid}"] = Security.Policies.ScopedRead,
        ["GET /api/sql/databases/{id:guid}/plan"] = Security.Policies.ScopedRead,
        ["POST /api/sql/exports"] = Security.Policies.SqlPublish, // database backup files out of the repository
        ["GET /api/sql/exports/downloads/{token}"] = Security.Policies.SqlPublish, // downloads database backups
        ["GET /api/sql/exports/{sessionId:guid}"] = Security.Policies.SqlPublish,
        ["POST /api/sql/exports/{sessionId:guid}/link"] = Security.Policies.SqlPublish, // download link for exported backups
        ["POST /api/sql/inventory"] = Security.Policies.SqlPublish, // a SQL publisher: VMs of its groups, their allowed instances only
        ["GET /api/sql/publish-targets"] = Security.Policies.ScopedRead,
        ["POST /api/sql/publishes"] = Security.Policies.SqlPublish,
        ["POST /api/sql/restores"] = Security.Policies.ScopedRestore,
        ["GET /api/sql/schedules"] = Security.Policies.ReadOnly,
        // ssh-host-keys
        ["GET /api/ssh-host-keys"] = Security.Policies.ReadOnly,
        ["DELETE /api/ssh-host-keys/{id:guid}"] = Security.Policies.Administer,
        // storage-systems
        ["GET /api/storage-systems"] = Security.Policies.ReadOnly,
        ["GET /api/storage-systems/types"] = Security.Policies.ReadOnly,
        ["POST /api/storage-systems"] = Security.Policies.Administer,
        ["POST /api/storage-systems/probe"] = Security.Policies.Administer,
        ["DELETE /api/storage-systems/{id:guid}"] = Security.Policies.Administer,
        ["PUT /api/storage-systems/{id:guid}"] = Security.Policies.Administer,
        ["GET /api/storage-systems/{id:guid}/leftovers"] = Security.Policies.ReadOnly,
        ["PUT /api/storage-systems/{id:guid}/options"] = Security.Policies.Administer,
        ["GET /api/storage-systems/{id:guid}/proxy-access"] = Security.Policies.ReadOnly,
        ["POST /api/storage-systems/{id:guid}/proxy-access/hosts"] = Security.Policies.Administer,
        ["POST /api/storage-systems/{id:guid}/proxy-access/plan"] = Security.Policies.Administer,
        ["POST /api/storage-systems/{id:guid}/readers/{reader}/reset"] = Security.Policies.Administer,
        ["POST /api/storage-systems/{id:guid}/test"] = Security.Policies.Operate,
        ["GET /api/storage-systems/{id:guid}/volumes"] = Security.Policies.ReadOnly,
        ["POST /api/storage-systems/{id:guid}/volumes/refresh"] = Security.Policies.Operate,
        ["PUT /api/storage-systems/{id:guid}/volumes/{volumeId:guid}"] = Security.Policies.Administer,
        // backup copy jobs (global roles, like tape jobs)
        ["GET /api/copy-jobs"] = Security.Policies.ReadOnly,
        ["POST /api/copy-jobs"] = Security.Policies.Administer,
        ["PUT /api/copy-jobs/{id:guid}"] = Security.Policies.Administer,
        ["DELETE /api/copy-jobs/{id:guid}"] = Security.Policies.Administer,
        ["POST /api/copy-jobs/{id:guid}/run"] = Security.Policies.Operate,

        // tape
        ["GET /api/tape/agents"] = Security.Policies.ReadOnly,
        ["POST /api/tape/agents"] = Security.Policies.Administer,
        ["DELETE /api/tape/agents/{id:guid}"] = Security.Policies.Administer,
        ["POST /api/tape/agents/{id:guid}/token"] = Security.Policies.Administer, // new tape agent token
        ["GET /api/tape/copies"] = Security.Policies.ReadOnly,
        ["POST /api/tape/copies/{id:guid}/restore"] = Security.Policies.Restore,
        ["GET /api/tape/copies/{id:guid}/restore-point"] = Security.Policies.ReadOnly,
        ["POST /api/tape/copies/{id:guid}/restore-vm"] = Security.Policies.Restore,
        ["GET /api/tape/hosts"] = Security.Policies.ReadOnly,
        ["POST /api/tape/hosts/{host}/scan"] = Security.Policies.Operate,
        ["GET /api/tape/jobs"] = Security.Policies.ReadOnly,
        ["POST /api/tape/jobs"] = Security.Policies.Administer,
        ["DELETE /api/tape/jobs/{id:guid}"] = Security.Policies.Administer,
        ["PUT /api/tape/jobs/{id:guid}"] = Security.Policies.Administer,
        ["POST /api/tape/jobs/{id:guid}/run"] = Security.Policies.Operate,
        ["GET /api/tape/keys"] = Security.Policies.ReadOnly,
        ["POST /api/tape/keys"] = Security.Policies.Administer,
        ["DELETE /api/tape/keys/{id:guid}"] = Security.Policies.Administer,
        ["POST /api/tape/keys/{id:guid}/file"] = Security.Policies.Administer,
        ["GET /api/tape/libraries"] = Security.Policies.ReadOnly,
        ["POST /api/tape/libraries"] = Security.Policies.Administer,
        ["DELETE /api/tape/libraries/{id:guid}"] = Security.Policies.Administer,
        ["GET /api/tape/libraries/{id:guid}"] = Security.Policies.ReadOnly,
        ["PUT /api/tape/libraries/{id:guid}"] = Security.Policies.Administer,
        ["POST /api/tape/libraries/{id:guid}/actions"] = Security.Policies.Operate,
        ["GET /api/tape/libraries/{id:guid}/elements"] = Security.Policies.ReadOnly,
        ["POST /api/tape/libraries/{id:guid}/inventory"] = Security.Policies.Operate,
        ["GET /api/tape/media"] = Security.Policies.ReadOnly,
        ["POST /api/tape/media/{id:guid}/state"] = Security.Policies.Operate,
        ["GET /api/tape/pools"] = Security.Policies.ReadOnly,
        ["POST /api/tape/pools"] = Security.Policies.Administer,
        ["DELETE /api/tape/pools/{id:guid}"] = Security.Policies.Administer,
        ["PUT /api/tape/pools/{id:guid}"] = Security.Policies.Administer,
        ["POST /api/tape/pools/{id:guid}/new-set"] = Security.Policies.Operate,
        ["GET /api/tape/requests"] = Security.Policies.ReadOnly,
        ["GET /api/tape/sets"] = Security.Policies.ReadOnly,
        // sign-in sources (phase E)
        ["GET /api/auth/sources"] = Anonymous,
        ["GET /api/auth/oidc/start"] = Anonymous,
        ["GET /api/sign-in-sources/oidc"] = Security.Policies.Administer,
        ["PUT /api/sign-in-sources/oidc"] = Security.Policies.Administer,
        ["POST /api/sign-in-sources/oidc/test"] = Security.Policies.Administer,
        ["GET /api/sign-in-sources/ad"] = Security.Policies.Administer,
        ["PUT /api/sign-in-sources/ad"] = Security.Policies.Administer,
        ["POST /api/sign-in-sources/ad/test"] = Security.Policies.Administer,

        // audit (phase C)
        ["GET /api/audit"] = Security.Policies.Administer,
        ["GET /api/audit/export.csv"] = Security.Policies.Administer,

        // users (phase B)
        ["GET /api/users"] = Security.Policies.Administer,
        ["POST /api/users"] = Security.Policies.Administer,
        ["PUT /api/users/{id:guid}/role"] = Security.Policies.Administer,
        ["POST /api/users/{id:guid}/password"] = Security.Policies.Administer,
        ["POST /api/users/{id:guid}/lock"] = Security.Policies.Administer,
        ["POST /api/users/{id:guid}/unlock"] = Security.Policies.Administer,
        ["DELETE /api/users/{id:guid}"] = Security.Policies.Administer,
        ["PUT /api/users/{id:guid}/scoped-roles"] = Security.Policies.Administer,

        // object groups (spec 2026-11-23-1344)
        ["GET /api/object-groups"] = Security.Policies.Administer,
        ["POST /api/object-groups"] = Security.Policies.Administer,
        ["POST /api/object-groups/preview"] = Security.Policies.Administer,
        ["GET /api/object-groups/candidates"] = Security.Policies.Administer,
        ["PUT /api/object-groups/{id:guid}"] = Security.Policies.Administer,
        ["DELETE /api/object-groups/{id:guid}"] = Security.Policies.Administer,
        ["GET /api/object-groups/{id:guid}/objects"] = Security.Policies.Administer,
        ["POST /api/auth/password"] = Security.Policies.SignedIn, // the signed-in local user's own password

        // tokens
        ["GET /api/tokens"] = Security.Policies.SignedIn, // the caller's own tokens
        ["POST /api/tokens"] = Security.Policies.SignedIn, // the caller's own tokens
        ["DELETE /api/tokens/{tokenId:guid}"] = Security.Policies.SignedIn, // the caller's own tokens
    };

    /// <summary>The key of an endpoint: its method and route pattern, without a trailing slash.</summary>
    public static string Key(string method, string pattern) =>
        $"{method} {(pattern.Length > 1 ? pattern.TrimEnd('/') : pattern)}";
}
