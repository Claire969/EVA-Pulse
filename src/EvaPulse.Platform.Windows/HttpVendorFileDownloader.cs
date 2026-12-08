using System;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using EvaPulse.Core.AccessPoints;

namespace EvaPulse.Platform.Windows;

/// <summary>
/// Native asynchronous HTTPS download of the IEEE listings (no PowerShell, no ExecutionPolicy change, no admin rights).
/// A plain GET with a User-Agent (the IEEE server rejects requests without one); the system proxy is used.
/// Nothing about the user's network — no MAC address, no BSSID — is sent.
/// </summary>
public sealed class HttpVendorFileDownloader : IVendorFileDownloader
{
    /// <summary>Upper bound for one listing (the largest is about 5 MB): protects against an unexpected endless response.</summary>
    public const long MaximumBytes = 64L * 1024 * 1024;

    private const string UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) EVA-Pulse-vendor-initialization";

    private readonly HttpMessageHandler? _handler;
    private readonly TimeSpan _timeout;

    public HttpVendorFileDownloader()
        : this(null, TimeSpan.FromSeconds(120))
    {
    }

    internal HttpVendorFileDownloader(HttpMessageHandler? handler, TimeSpan timeout)
    {
        _handler = handler;
        _timeout = timeout;
    }

    public async Task DownloadAsync(Uri source, string destinationPath, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);
        if (source.Scheme != Uri.UriSchemeHttps)
        {
            throw new InvalidOperationException("Only HTTPS downloads are allowed.");
        }

        using var client = _handler is null ? new HttpClient() : new HttpClient(_handler, disposeHandler: false);
        client.Timeout = _timeout;
        client.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);

        using var response = await client.GetAsync(source, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength is > MaximumBytes)
        {
            throw new InvalidOperationException("The server announced an unexpectedly large file.");
        }

        await using var input = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using var output = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
        var buffer = new byte[81920];
        long total = 0;
        int read;
        while ((read = await input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            total += read;
            if (total > MaximumBytes)
            {
                throw new InvalidOperationException("The downloaded file is unexpectedly large.");
            }

            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
        }

        await output.FlushAsync(cancellationToken).ConfigureAwait(false);
    }
}
