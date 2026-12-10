using System.Formats.Tar;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Backdafuckup.Core.Hypervisor;
using Backdafuckup.Server.Hosting;
using Backdafuckup.Server.Proxies;
using DiscUtils.Iso9660;

namespace Backdafuckup.Server.Tests;

/// <summary>
/// What a managed proxy VM starts from (spec 2026-12-10-1653): the disk out of the cloud image's tar (old GNU sparse
/// entries included), the NoCloud seed CD that cloud-init finds by its label, and the checks of the settings.
/// </summary>
public sealed class ManagedProxyImageTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_plain_entry_is_read_after_other_entries_and_a_missing_one_is_named()
    {
        var content = RandomNumberGenerator.GetBytes(70_000);
        using var tar = new MemoryStream();
        await using (var writer = new TarWriter(tar, TarEntryFormat.Ustar, leaveOpen: true))
        {
            await writer.WriteEntryAsync(new UstarTarEntry(TarEntryType.RegularFile, "readme.txt") { DataStream = new MemoryStream(new byte[1000]) }, Ct);
            await writer.WriteEntryAsync(new UstarTarEntry(TarEntryType.RegularFile, "./disk.raw") { DataStream = new MemoryStream(content) }, Ct);
        }

        tar.Position = 0;
        var (length, stream) = await TarFileReader.OpenAsync(tar, "disk.raw", Ct);
        Assert.Equal(content.Length, length);
        Assert.Equal(content, await ReadAllAsync(stream));

        tar.Position = 0;
        var missing = await Assert.ThrowsAsync<FileNotFoundException>(() => TarFileReader.OpenAsync(tar, "other.raw", Ct));
        Assert.Contains("other.raw", missing.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_old_gnu_sparse_entry_with_an_extension_block_reads_as_the_whole_disk_with_its_holes()
    {
        // Seven data regions: four in the header, three in one extension block, and GNU tar's closing empty region.
        const long real = 10L << 20;
        var regions = new (long Offset, int Length)[] { (0, 4096), (1 << 20, 512), (2 << 20, 8192), (3 << 20, 1000), (5 << 20, 4096), (7 << 20, 512), ((10 << 20) - 4096, 4096), (real, 0) };
        var data = regions.Select(r => RandomNumberGenerator.GetBytes(r.Length)).ToList();
        var stored = regions.Sum(r => (long)r.Length);

        using var tar = new MemoryStream();
        tar.Write(Header("disk.raw", 'S', stored, h =>
        {
            for (var i = 0; i < 4; i++)
            {
                Octal(h, 386 + (i * 24), 12, regions[i].Offset);
                Octal(h, 386 + (i * 24) + 12, 12, regions[i].Length);
            }

            h[482] = 1;
            Base256(h, 483, 12, real); // a large value as GNU writes it: binary
        }));
        var extension = new byte[512];
        for (var i = 4; i < regions.Length; i++)
        {
            Octal(extension, (i - 4) * 24, 12, regions[i].Offset);
            Octal(extension, ((i - 4) * 24) + 12, 12, regions[i].Length);
        }

        tar.Write(extension);
        foreach (var part in data)
        {
            tar.Write(part);
        }

        tar.Write(new byte[(512 - (stored % 512)) % 512]);
        tar.Write(new byte[1024]);
        tar.Position = 0;

        var (length, stream) = await TarFileReader.OpenAsync(tar, "disk.raw", Ct);
        Assert.Equal(real, length);
        var expected = new byte[real];
        for (var i = 0; i < regions.Length; i++)
        {
            data[i].CopyTo(expected, regions[i].Offset);
        }

        var read = await ReadAllAsync(stream);
        Assert.True(expected.AsSpan().SequenceEqual(read));
    }

    [Fact]
    public async Task A_damaged_header_and_a_sparse_map_beyond_the_disk_are_refused()
    {
        var header = Header("disk.raw", '0', 10);
        header[0] ^= 0x01;
        using var damaged = new MemoryStream([.. header, .. new byte[1024]]);
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => TarFileReader.OpenAsync(damaged, "disk.raw", Ct));
        Assert.Contains("checksum", error.Message, StringComparison.Ordinal);

        using var beyond = new MemoryStream([.. Header("disk.raw", 'S', 512, h =>
        {
            Octal(h, 386, 12, 4096);
            Octal(h, 398, 12, 512);
            Octal(h, 483, 12, 1024);
        }), .. new byte[512], .. new byte[1024]]);
        error = await Assert.ThrowsAsync<InvalidDataException>(() => TarFileReader.OpenAsync(beyond, "disk.raw", Ct));
        Assert.Contains("does not fit its sizes", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_download_from_the_console_runs_in_the_background_and_keeps_only_the_pinned_build()
    {
        var root = Path.Combine(Path.GetTempPath(), "bdfu-mp-image-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var content = await TarOfAsync(RandomNumberGenerator.GetBytes(1 << 20));
            using var gate = new SemaphoreSlim(0);
            var handler = new SlowImage(content, gate);
            var images = new ManagedProxyImages(new ServerPaths(root, root, root), new Clients(handler), new Lifetime(),
                Microsoft.Extensions.Logging.Abstractions.NullLogger<ManagedProxyImages>.Instance)
            {
                Release = new ManagedProxyImageRelease("test-1", "image.tar", new Uri("https://cloud.example/image.tar"), Convert.ToHexStringLower(SHA512.HashData(content)), "disk.raw"),
            };

            // Started: it runs while the request returns; a second start does not download twice.
            var started = images.StartDownload();
            Assert.True(started.Downloading);
            Assert.False(started.Present);
            Assert.True(images.StartDownload().Downloading);
            gate.Release(int.MaxValue);
            await WaitAsync(() => !images.State().Downloading);
            var done = images.State();
            Assert.Equal((true, (long?)content.Length, (long?)(1 << 20), (string?)null), (done.Present, done.Bytes, done.DiskBytes, done.Problem));
            Assert.Equal(1, handler.Requests);

            // Another build's checksum: not kept, and the problem is shown.
            File.Delete(Path.Combine(images.Directory, "image.tar"));
            images.Release = images.Release with { FileName = "other.tar", Sha512 = new string('0', 128) };
            images.StartDownload();
            await WaitAsync(() => !images.State().Downloading);
            var refused = images.State();
            Assert.False(refused.Present);
            Assert.Contains("not the pinned", refused.Problem, StringComparison.Ordinal);
            Assert.Empty(Directory.GetFiles(images.Directory));

            // The pinned checksum, but no tar inside: shown as well.
            var garbage = RandomNumberGenerator.GetBytes(4096);
            var images2 = new ManagedProxyImages(new ServerPaths(root, root, root), new Clients(new SlowImage(garbage, gate)), new Lifetime(),
                Microsoft.Extensions.Logging.Abstractions.NullLogger<ManagedProxyImages>.Instance)
            {
                Release = new ManagedProxyImageRelease("test-2", "garbage.tar", new Uri("https://cloud.example/garbage.tar"), Convert.ToHexStringLower(SHA512.HashData(garbage)), "disk.raw"),
            };
            images2.StartDownload();
            await WaitAsync(() => !images2.State().Downloading);
            Assert.NotNull(images2.State().Problem);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task An_image_from_the_settings_replaces_the_pinned_one_and_without_an_address_is_copied_or_uploaded()
    {
        var root = Path.Combine(Path.GetTempPath(), "bdfu-mp-image-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var content = await TarOfAsync(RandomNumberGenerator.GetBytes(1 << 20));
            var settings = new ManagedProxyImageOptions
            {
                Version = "appl-20261209-2687-3f17092",
                FileName = "bdfu-proxy-appliance-appl-20261209-2687-3f17092.tar.xz",
                Sha512 = Convert.ToHexString(SHA512.HashData(content)),
            };
            Assert.Null(settings.Problem());
            using var gate = new SemaphoreSlim(int.MaxValue);
            var handler = new SlowImage(content, gate);
            var images = new ManagedProxyImages(new ServerPaths(root, root, root), new Clients(handler), new Lifetime(),
                Microsoft.Extensions.Logging.Abstractions.NullLogger<ManagedProxyImages>.Instance, Microsoft.Extensions.Options.Options.Create(settings));

            var state = images.State();
            Assert.Equal(("appl-20261209-2687-3f17092", true, (Uri?)null), (state.Version, state.FromSettings, state.Url));
            Assert.Equal(settings.Sha512.ToLowerInvariant(), state.Sha512);

            // No address: the download names the folder and the upload, and asks nobody on the internet.
            images.StartDownload();
            await WaitAsync(() => !images.State().Downloading);
            Assert.Contains($"copy it into {images.Directory}", images.State().Problem, StringComparison.Ordinal);
            Assert.Equal(0, handler.Requests);

            // The upload with its SHA-512 is taken (the tar is plain here; the server reads .tar and .tar.xz alike).
            images.Release = images.Release with { FileName = "appliance.tar" };
            var uploaded = await images.UploadAsync(new MemoryStream(content), Ct);
            Assert.Equal((true, (long?)(1 << 20)), (uploaded.Present, uploaded.DiskBytes));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData("Appliance-1", "a.tar.xz", "Version")]
    [InlineData("appl-1", "../a.tar.xz", "FileName")]
    [InlineData("appl-1", "a.zip", "FileName")]
    [InlineData("appl-1", "a.tar", "Sha512")]
    [InlineData("appl-1", "a.tar", "Url")]
    public void Image_settings_that_cannot_work_stop_the_start_naming_the_setting(string version, string fileName, string wrong)
    {
        var settings = new ManagedProxyImageOptions
        {
            Version = version,
            FileName = fileName,
            Sha512 = wrong == "Sha512" ? "abc" : new string('a', 128),
            Url = wrong == "Url" ? "http://images.corp.example/a.tar" : null,
        };

        var result = new ManagedProxyImageOptions.Validator().Validate(null, settings);

        Assert.True(result.Failed);
        Assert.Contains($"ManagedProxies:Image:{wrong}", result.FailureMessage, StringComparison.Ordinal);
        Assert.Null(settings.Release());
        Assert.True(new ManagedProxyImageOptions.Validator().Validate(null, new ManagedProxyImageOptions()).Succeeded);
    }

    /// <summary>The appliance is built from the Debian build the server pins; deploy/appliance/build.sh names it once more.</summary>
    [Fact]
    public void The_appliance_build_starts_from_the_pinned_debian_build()
    {
        // Without carriage returns: a checkout with CRLF line ends would end every value in one.
        var script = File.ReadAllText(Path.Combine(RepositoryRoot(), "deploy", "appliance", "build.sh")).Replace("\r", string.Empty, StringComparison.Ordinal);
        string Value(string name) => System.Text.RegularExpressions.Regex.Match(script, $"^{name}=(\\S+)$", System.Text.RegularExpressions.RegexOptions.Multiline).Groups[1].Value;
        var build = Value("debian_build");
        var file = Value("debian_file").Replace("${debian_build}", build, StringComparison.Ordinal);
        var url = Value("debian_url").Replace("${debian_build}", build, StringComparison.Ordinal).Replace("${debian_file}", file, StringComparison.Ordinal);

        Assert.Equal(ManagedProxyImages.Pinned.Version, "debian13-" + build);
        Assert.Equal(ManagedProxyImages.Pinned.FileName, file);
        Assert.Equal(ManagedProxyImages.Pinned.Url!.AbsoluteUri, url);
        Assert.Equal(ManagedProxyImages.Pinned.Sha512, Value("debian_sha512"));
    }

    private static string RepositoryRoot()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (folder is not null && !File.Exists(Path.Combine(folder.FullName, "backdafuckup.slnx")))
        {
            folder = folder.Parent;
        }

        return folder?.FullName ?? throw new InvalidOperationException("The repository root (backdafuckup.slnx) is not above " + AppContext.BaseDirectory);
    }

    [Fact]
    public void Numbers_are_octal_text_or_binary()
    {
        var block = new byte[24];
        Octal(block, 0, 12, 0x1234_5678);
        Base256(block, 12, 12, 3L << 33);
        Assert.Equal(0x1234_5678, TarFileReader.Number(block, 0, 12));
        Assert.Equal(3L << 33, TarFileReader.Number(block, 12, 12));
    }

    /// <summary>
    /// The real Debian image against the disk GNU tar unpacks from it. Set BDFU_DEBIAN_IMAGE to the downloaded .tar.xz
    /// and BDFU_DEBIAN_DISK to the disk.raw that <c>tar -xSf</c> made from it.
    /// </summary>
    [Fact]
    public async Task The_real_debian_cloud_image_reads_as_gnu_tar_unpacks_it()
    {
        var image = Environment.GetEnvironmentVariable("BDFU_DEBIAN_IMAGE");
        var disk = Environment.GetEnvironmentVariable("BDFU_DEBIAN_DISK");
        Assert.SkipUnless(File.Exists(image) && File.Exists(disk), "Needs BDFU_DEBIAN_IMAGE (the .tar.xz) and BDFU_DEBIAN_DISK (its unpacked disk.raw).");

        var (stream, length) = await ManagedProxyImages.OpenDiskAsync(image!, ManagedProxyImages.Pinned, Ct);
        await using (stream)
        {
            Assert.Equal(new FileInfo(disk!).Length, length);
            var read = await SHA256.HashDataAsync(stream, Ct);
            await using var raw = File.OpenRead(disk!);
            Assert.Equal(Convert.ToHexString(await SHA256.HashDataAsync(raw, Ct)), Convert.ToHexString(read));
        }
    }

    [Fact]
    public void The_seed_cd_carries_the_label_cloud_init_looks_for_in_both_descriptors_and_its_three_files()
    {
        var config = new ManagedProxyConfig(true, ManagedProxyLifecycle.Kept, [], NtpServers: ["ntp.corp.example"]);
        var proxyId = Guid.Parse("0f4c2a7e-5b1d-4c3e-9a8f-6d2e1b0c9a71");
        var iso = ManagedProxySeed.Build(proxyId, "bdfu-proxy-0c9a71", "curl -sSL https://backup.corp.example/x | sudo bash", config,
            new ManagedProxyNetwork(false, ["192.0.2.50/24"], "192.0.2.1", ["192.0.2.53"], ["corp.example"]), "192.0.2.50/24");

        // Primary: ASCII padded with spaces; Joliet: UCS-2 padded with UCS-2 spaces (blkid reads both).
        Assert.Equal("CIDATA" + new string(' ', 26), Encoding.ASCII.GetString(iso, (16 * 2048) + 40, 32));
        Assert.Equal("CIDATA" + new string(' ', 10), Encoding.BigEndianUnicode.GetString(iso, (17 * 2048) + 40, 32));
        Assert.Equal("%/E", Encoding.ASCII.GetString(iso, (17 * 2048) + 88, 3));

        using var reader = new CDReader(new MemoryStream(iso), joliet: true);
        Assert.Equal("CIDATA", reader.VolumeLabel);
        Assert.Equal(["meta-data", "network-config", "user-data"], reader.GetFiles("").Select(f => f.TrimStart('\\', '/')).Order(StringComparer.Ordinal));

        var meta = JsonDocument.Parse(Read(reader, "meta-data")).RootElement;
        Assert.Equal(("bdfu-0f4c2a7e5b1d4c3e9a8f6d2e1b0c9a71", "bdfu-proxy-0c9a71"), (meta.GetProperty("instance-id").GetString(), meta.GetProperty("local-hostname").GetString()));

        var network = JsonDocument.Parse(Read(reader, "network-config")).RootElement;
        Assert.Equal(2, network.GetProperty("version").GetInt32());
        var nic = network.GetProperty("ethernets").GetProperty("nic0");
        Assert.Equal("en*", nic.GetProperty("match").GetProperty("name").GetString());
        Assert.False(nic.GetProperty("dhcp4").GetBoolean());
        Assert.Equal("192.0.2.50/24", nic.GetProperty("addresses")[0].GetString());
        Assert.Equal("192.0.2.1", nic.GetProperty("routes")[0].GetProperty("via").GetString());
        Assert.Equal(("192.0.2.53", "corp.example"), (nic.GetProperty("nameservers").GetProperty("addresses")[0].GetString(), nic.GetProperty("nameservers").GetProperty("search")[0].GetString()));

        // Without a key: no extra user, SSH switched off before the install command runs; no password login at all.
        var user = UserData(Read(reader, "user-data"));
        Assert.Equal(["default"], user.GetProperty("users").EnumerateArray().Select(u => u.GetString()));
        Assert.False(user.GetProperty("ssh_pwauth").GetBoolean());
        Assert.Equal(["systemctl disable --now ssh.service ssh.socket 2>/dev/null || true", "curl -sSL https://backup.corp.example/x | sudo bash"],
            user.GetProperty("runcmd").EnumerateArray().Select(c => c.GetString()));
        Assert.Contains("Unattended-Upgrade \"1\"", user.GetProperty("write_files")[0].GetProperty("content").GetString(), StringComparison.Ordinal);
        Assert.Equal("ntp.corp.example", user.GetProperty("ntp").GetProperty("servers")[0].GetString());
    }

    [Fact]
    public void An_ssh_key_gets_its_own_user_with_a_locked_password_and_ssh_stays_on()
    {
        var config = new ManagedProxyConfig(true, ManagedProxyLifecycle.Kept, [], SshKeys: ["  ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIFake admin@corp.example  "]);
        var user = UserData(ManagedProxySeed.UserData("bdfu-proxy-1", "install", config));
        var admin = user.GetProperty("users")[1];
        Assert.Equal(ManagedProxySeed.SshUser, admin.GetProperty("name").GetString());
        Assert.True(admin.GetProperty("lock_passwd").GetBoolean());
        Assert.Equal("ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIFake admin@corp.example", admin.GetProperty("ssh_authorized_keys")[0].GetString());
        Assert.Equal(["install"], user.GetProperty("runcmd").EnumerateArray().Select(c => c.GetString()));

        // DHCP needs nothing else.
        var dhcp = JsonDocument.Parse(ManagedProxySeed.NetworkConfig(new ManagedProxyNetwork(true), null)).RootElement.GetProperty("ethernets").GetProperty("nic0");
        Assert.True(dhcp.GetProperty("dhcp4").GetBoolean());
        Assert.False(dhcp.TryGetProperty("addresses", out _));
    }

    [Fact]
    public void Settings_name_what_is_wrong()
    {
        var placement = new ManagedProxyPlacement("domain-c7", "datastore-11", "network-13", new ManagedProxyNetwork(true), "group-v3", "resgroup-8");
        Assert.Empty(new ManagedProxyConfig(true, ManagedProxyLifecycle.PerRun, [placement]).Problems());

        var problems = new ManagedProxyConfig(true, ManagedProxyLifecycle.Kept, [placement, placement], Cpus: 0, MemoryMb: 512, DiskGb: 4, GraceMinutes: -1, NamePrefix: "bad prefix",
            NtpServers: ["ntp .corp"], SshKeys: ["ssh-rsa AAAA\nsecond line"]).Problems();
        Assert.Contains("vCPUs must be 1 to 16.", problems);
        Assert.Contains("Memory must be 1024 to 65536 MB.", problems);
        Assert.Contains("The disk must be 6 to 256 GB.", problems);
        Assert.Contains("The grace time must be 0 to 10080 minutes.", problems);
        Assert.Contains("The name prefix needs 1 to 40 letters, digits, '-' or '_'.", problems);
        Assert.Contains("NTP server 'ntp .corp' is no host name or address.", problems);
        Assert.Contains(problems, p => p.StartsWith("An SSH key must be one line", StringComparison.Ordinal));
        Assert.Contains("Cluster domain-c7 has more than one placement.", problems);
        Assert.Contains("Add a placement for at least one cluster.", new ManagedProxyConfig(true, ManagedProxyLifecycle.Kept, []).Problems());

        var network = new ManagedProxyNetwork(false, ["192.0.2.50", "192.0.2.51/24"], "gateway", ["192.0.2.999"]).Problems();
        Assert.Contains("'192.0.2.50' is no address with a prefix (192.0.2.20/24).", network);
        Assert.Contains("The gateway 'gateway' is no IP address.", network);
        Assert.Contains("The DNS server '192.0.2.999' is no IP address.", network);
        Assert.Contains("A static network needs at least one address.", new ManagedProxyNetwork(false).Problems());
    }

    private static async Task<byte[]> TarOfAsync(byte[] disk)
    {
        using var tar = new MemoryStream();
        await using (var writer = new TarWriter(tar, TarEntryFormat.Ustar, leaveOpen: true))
        {
            await writer.WriteEntryAsync(new UstarTarEntry(TarEntryType.RegularFile, "disk.raw") { DataStream = new MemoryStream(disk) }, Ct);
        }

        return tar.ToArray();
    }

    private static async Task WaitAsync(Func<bool> condition)
    {
        for (var i = 0; i < 200 && !condition(); i++)
        {
            await Task.Delay(25, Ct);
        }

        Assert.True(condition());
    }

    /// <summary>Serves the image in pieces, the first only after the test let it go.</summary>
    private sealed class SlowImage(byte[] content, SemaphoreSlim gate) : HttpMessageHandler
    {
        private int _requests;

        public int Requests => _requests;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _requests);
            await gate.WaitAsync(cancellationToken);
            gate.Release();
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new ByteArrayContent(content) };
        }
    }

    private sealed class Clients(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class Lifetime : Microsoft.Extensions.Hosting.IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => CancellationToken.None;

        public CancellationToken ApplicationStopping => CancellationToken.None;

        public CancellationToken ApplicationStopped => CancellationToken.None;

        public void StopApplication()
        {
        }
    }

    private static JsonElement UserData(string text)
    {
        Assert.StartsWith("#cloud-config\n", text, StringComparison.Ordinal);
        return JsonDocument.Parse(text["#cloud-config\n".Length..]).RootElement;
    }

    private static string Read(CDReader reader, string name)
    {
        using var file = reader.OpenFile(name, FileMode.Open);
        using var text = new StreamReader(file, Encoding.UTF8);
        return text.ReadToEnd();
    }

    private static async Task<byte[]> ReadAllAsync(Stream stream)
    {
        await using (stream)
        {
            using var copy = new MemoryStream();
            await stream.CopyToAsync(copy, Ct);
            return copy.ToArray();
        }
    }

    /// <summary>An old GNU tar header (magic "ustar  "), its checksum computed last.</summary>
    private static byte[] Header(string name, char type, long size, Action<byte[]>? fill = null)
    {
        var h = new byte[512];
        Encoding.ASCII.GetBytes(name).CopyTo(h, 0);
        Octal(h, 100, 8, Convert.ToInt32("644", 8));
        Octal(h, 108, 8, 0);
        Octal(h, 116, 8, 0);
        Octal(h, 124, 12, size);
        Octal(h, 136, 12, 0);
        h[156] = (byte)type;
        Encoding.ASCII.GetBytes("ustar  \0").CopyTo(h, 257);
        fill?.Invoke(h);
        Encoding.ASCII.GetBytes("        ").CopyTo(h, 148);
        var sum = h.Sum(b => (int)b);
        Encoding.ASCII.GetBytes(Convert.ToString(sum, 8).PadLeft(6, '0') + "\0 ").CopyTo(h, 148);
        return h;
    }

    private static void Octal(byte[] block, int offset, int length, long value) =>
        Encoding.ASCII.GetBytes(Convert.ToString(value, 8).PadLeft(length - 1, '0') + "\0").CopyTo(block, offset);

    private static void Base256(byte[] block, int offset, int length, long value)
    {
        Array.Clear(block, offset, length);
        for (var i = length - 1; i > 0 && value > 0; i--, value >>= 8)
        {
            block[offset + i] = (byte)(value & 0xFF);
        }

        block[offset] = 0x80;
    }
}
