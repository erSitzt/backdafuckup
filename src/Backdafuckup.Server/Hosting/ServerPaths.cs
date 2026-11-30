namespace Backdafuckup.Server.Hosting;

/// <summary>
/// Well-known directories of a backdafuckup server installation.
/// Linux: /etc/backdafuckup (config), /var/lib/backdafuckup (data), /var/log/backdafuckup (logs).
/// Windows: %ProgramData%\backdafuckup for all three.
/// Development: ./.data below the content root.
/// Override with the configuration keys Paths:ConfigDirectory / Paths:DataDirectory / Paths:LogDirectory
/// (environment variables BDFU_Paths__DataDirectory etc.).
/// </summary>
public sealed record ServerPaths(string ConfigDirectory, string DataDirectory, string LogDirectory)
{
    public string KeyRingDirectory => Path.Combine(DataDirectory, "keys");

    public string CertificatePath => Path.Combine(DataDirectory, "server-certificate.pfx");

    public string SetupTokenPath => Path.Combine(DataDirectory, "setup-token");

    /// <summary>The local caches of repositories on object storage (one directory per repository).</summary>
    public string ObjectStoreCacheDirectory => Path.Combine(DataDirectory, "object-stores");

    /// <summary>This installation's id (made once): it holds the leases of repositories on object storage.</summary>
    public string InstallationIdPath => Path.Combine(DataDirectory, "installation-id");

    /// <param name="create">Create the data and log directories.</param>
    public static ServerPaths Resolve(IConfiguration configuration, IHostEnvironment environment, bool create = true)
    {
        string configDir, dataDir, logDir;

        if (environment.IsDevelopment())
        {
            var root = Path.Combine(Directory.GetCurrentDirectory(), ".data");
            configDir = root;
            dataDir = root;
            logDir = Path.Combine(root, "logs");
        }
        else if (OperatingSystem.IsWindows())
        {
            var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "backdafuckup");
            configDir = root;
            dataDir = root;
            logDir = Path.Combine(root, "logs");
        }
        else
        {
            configDir = "/etc/backdafuckup";
            dataDir = "/var/lib/backdafuckup";
            logDir = "/var/log/backdafuckup";
        }

        var paths = new ServerPaths(
            configuration["Paths:ConfigDirectory"] ?? configDir,
            configuration["Paths:DataDirectory"] ?? dataDir,
            configuration["Paths:LogDirectory"] ?? logDir);

        if (create)
        {
            Directory.CreateDirectory(paths.DataDirectory);
            Directory.CreateDirectory(paths.LogDirectory);
        }

        return paths;
    }
}

public static class ServerConfigurationExtensions
{
    /// <summary>The prefix of the server's own environment variables (BDFU_ConnectionStrings__Catalog).</summary>
    public const string EnvironmentPrefix = "BDFU_";

    /// <summary>
    /// The server's directories and configuration, in this order: the environment (BDFU_* variables too, so that
    /// BDFU_Paths__ConfigDirectory says where the configuration file is), then &lt;config dir&gt;/appsettings.json, which may
    /// set the data and log directories, and the BDFU_* variables again on top of it.
    /// </summary>
    public static ServerPaths AddServerConfiguration(this IConfigurationManager configuration, IHostEnvironment environment, string prefix = EnvironmentPrefix)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        configuration.AddEnvironmentVariables(prefix);
        var config = ServerPaths.Resolve(configuration, environment, create: false).ConfigDirectory;
        configuration.AddJsonFile(Path.Combine(config, "appsettings.json"), optional: true, reloadOnChange: false);
        configuration.AddEnvironmentVariables(prefix);
        return ServerPaths.Resolve(configuration, environment) with { ConfigDirectory = config };
    }
}
