using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography.X509Certificates;
using Backdafuckup.Core.Tls;
using Backdafuckup.VSphere.Vim;

namespace Backdafuckup.VSphere;

/// <summary>
/// Reads and writes files of a datastore over the public datastore HTTP interface of an ESXi host (<c>/folder</c>),
/// authenticated with a generic service ticket from vCenter (one per request: a ticket serves a single request) and checked
/// against the host certificate vCenter reports. Writes only new files or the files of a VM that is not registered: the
/// host refuses the disks of running VMs (spike S1, 2026-12-10). An encrypted VM's files read as they are stored, as
/// ciphertext (spike V2, 2026-12-14).
/// </summary>
internal static class VSphereDatastoreHttp
{
    /// <summary>
    /// Downloads <c>[datastore] path</c> through <paramref name="host"/>, at most <paramref name="maxBytes"/> bytes. Every
    /// failure is an <see cref="IOException"/> whose message names the host, the datastore and the path.
    /// </summary>
    public static async Task<byte[]> GetAsync(
        VSphereHypervisorSession session, ManagedObjectReference host, string datastoreName, string path, long maxBytes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(host);
        var vim = session.Vim;
        string hostName;
        string pin;
        try
        {
            (hostName, pin) = await HostAsync(vim, host, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidOperationException or VimFaultException or System.Security.Cryptography.CryptographicException or ArgumentException)
        {
            throw new IOException($"Reading [{datastoreName}] {path} through ESXi host {host.Value} is not possible: {ex.Message}", ex);
        }

        var source = Url(hostName, datastoreName, path);
        string ticket;
        try
        {
            ticket = await TicketAsync(vim, source, "httpGet", cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is VimFaultException or InvalidDataException)
        {
            throw new IOException($"vCenter {vim.Endpoint} gave no ticket to read [{datastoreName}] {path} through ESXi host {hostName}: {ex.Message}", ex);
        }

        using var http = new HttpClient(session.Provider.CreateHostHandler(session.Settings, pin), disposeHandler: true) { Timeout = TimeSpan.FromMinutes(5) };
        using var request = new HttpRequestMessage(HttpMethod.Get, source);
        request.Headers.Add("Cookie", $"vmware_cgi_ticket={ticket}");
        try
        {
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                throw new IOException($"ESXi host {hostName}:443 refused to read [{datastoreName}] {path}: HTTP {(int)response.StatusCode} {text.Trim()}".TrimEnd());
            }

            if (response.Content.Headers.ContentLength is { } announced && announced > maxBytes)
            {
                throw new IOException($"[{datastoreName}] {path} on ESXi host {hostName} has {announced} bytes, more than the {maxBytes} expected of it.");
            }

            var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            await using (stream.ConfigureAwait(false))
            {
                using var content = new MemoryStream();
                var buffer = new byte[81920];
                int read;
                while ((read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                {
                    if (content.Length + read > maxBytes)
                    {
                        throw new IOException($"[{datastoreName}] {path} on ESXi host {hostName} has more than the {maxBytes} bytes expected of it.");
                    }

                    content.Write(buffer, 0, read);
                }

                return content.ToArray();
            }
        }
        catch (HttpRequestException ex)
        {
            throw new IOException($"Reading [{datastoreName}] {path} through ESXi host {hostName}:443 failed: {ex.Message} " +
                                  "(the backup server needs HTTPS access to the ESXi hosts for this).", ex);
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new IOException($"Reading [{datastoreName}] {path} through ESXi host {hostName}:443 timed out after 5 minutes.", ex);
        }
    }

    /// <summary>Uploads <paramref name="content"/> (<paramref name="length"/> bytes) to <c>[datastore] path</c> through <paramref name="host"/>.</summary>
    public static async Task PutAsync(
        VSphereHypervisorSession session, ManagedObjectReference host, string datastoreName, string path, Stream content, long length, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(content);
        var vim = session.Vim;
        var (hostName, pin) = await HostAsync(vim, host, cancellationToken).ConfigureAwait(false);
        var target = Url(hostName, datastoreName, path);
        var ticket = await TicketAsync(vim, target, "httpPut", cancellationToken).ConfigureAwait(false);
        using var http = new HttpClient(session.Provider.CreateHostHandler(session.Settings, pin), disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
        using var request = new HttpRequestMessage(HttpMethod.Put, target);
        request.Headers.Add("Cookie", $"vmware_cgi_ticket={ticket}");
        request.Content = new StreamContent(content, 1 << 20);
        request.Content.Headers.ContentLength = length;
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            throw new IOException($"Uploading [{datastoreName}] {path} through ESXi host {hostName}:443 failed: {ex.Message} " +
                                  "(the backup server needs HTTPS access to the ESXi hosts for this).", ex);
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                throw new IOException($"ESXi host {hostName}:443 refused the upload of [{datastoreName}] {path}: HTTP {(int)response.StatusCode} {text.Trim()}");
            }
        }
    }

    /// <summary>The host's <c>/folder</c> URL of a datastore file; on a host the datacenter is always <c>ha-datacenter</c>.</summary>
    internal static Uri Url(string hostName, string datastoreName, string path) =>
        new($"https://{hostName}/folder/{string.Join('/', path.Split('/').Select(Uri.EscapeDataString))}" +
            $"?dcPath=ha-datacenter&dsName={Uri.EscapeDataString(datastoreName)}");

    /// <summary>A generic service ticket for one request (<c>SessionManager.AcquireGenericServiceTicket</c>).</summary>
    internal static async Task<string> TicketAsync(VimSession vim, Uri url, string method, CancellationToken cancellationToken)
    {
        var result = await vim.InvokeAsync("AcquireGenericServiceTicket", vim.Content.SessionManager, cancellationToken,
            VimXml.Typed("spec", "SessionManagerHttpServiceRequestSpec", VimXml.E("method", method), VimXml.E("url", url.AbsoluteUri))).ConfigureAwait(false);
        return result?.Str("id") ?? throw new InvalidDataException($"vCenter {vim.Endpoint} gave no service ticket for {url.Host}.");
    }

    /// <summary>The host's name in vCenter and the SPKI pin of the certificate vCenter reports for it.</summary>
    internal static async Task<(string Name, string Pin)> HostAsync(VimSession vim, ManagedObjectReference host, CancellationToken cancellationToken)
    {
        var row = (await vim.RetrievePropertiesAsync([host], ["name", "config.certificate"], cancellationToken).ConfigureAwait(false)).FirstOrDefault();
        var name = row?.Str("name") ?? throw new InvalidOperationException($"ESXi host {host.Value} does not exist in vCenter {vim.Endpoint}.");
        var pem = row["config.certificate"]?.Bytes()
                  ?? throw new InvalidOperationException($"vCenter {vim.Endpoint} reports no certificate for ESXi host {name}, so an upload to it cannot be checked.");
        using var certificate = X509Certificate2.CreateFromPem(System.Text.Encoding.ASCII.GetString(pem));
        return (name, CertificatePinning.SpkiSha256(certificate));
    }

    /// <summary>The descriptor of a monolithic flat disk next to an uploaded raw image (PVSCSI disks say "lsilogic").</summary>
    internal static string FlatDescriptor(string flatFile, long capacityBytes) =>
        VSphereVmdkDescriptor.Create(flatFile, capacityBytes, "lsilogic", "vmx-13", VSphereVmdkDescriptor.Uuid());

    internal static string Size(long bytes) => (bytes / (1024.0 * 1024 * 1024)).ToString("0.0", CultureInfo.InvariantCulture) + " GiB";
}
