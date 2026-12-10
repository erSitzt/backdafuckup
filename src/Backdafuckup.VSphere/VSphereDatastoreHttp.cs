using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography.X509Certificates;
using Backdafuckup.Core.Tls;
using Backdafuckup.VSphere.Vim;

namespace Backdafuckup.VSphere;

/// <summary>
/// Writes files to a datastore over the public datastore HTTP interface of an ESXi host (<c>/folder</c>), authenticated
/// with a generic service ticket from vCenter (one per request: a ticket serves a single request) and checked against the
/// host certificate vCenter reports. Only new files: the host refuses the disks of running VMs (spike S1, 2026-12-10).
/// </summary>
internal static class VSphereDatastoreHttp
{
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
