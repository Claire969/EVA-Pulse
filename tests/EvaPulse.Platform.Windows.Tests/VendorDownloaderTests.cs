using System.Net;
using System.Text;

namespace EvaPulse.Platform.Windows.Tests;

/// <summary>Phase 6.1 final: native HTTPS download of the IEEE listings (simulated server).</summary>
public sealed class VendorDownloaderTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "evapulse-vendors-" + Guid.NewGuid().ToString("N"));

    public VendorDownloaderTests() => Directory.CreateDirectory(_folder);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_folder, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(respond(request));
        }
    }

    private static readonly Uri Oui = new("https://standards-oui.ieee.org/oui/oui.csv");

    [Fact]
    public async Task Writes_the_response_to_the_destination_file()
    {
        const string body = "Registry,Assignment,Organization Name,Organization Address\r\nMA-L,001122,Ruckus Wireless,Somewhere\r\n";
        using var handler = new Handler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8) });
        var path = Path.Combine(_folder, "oui.csv.download");

        await new HttpVendorFileDownloader(handler, TimeSpan.FromSeconds(5)).DownloadAsync(Oui, path, CancellationToken.None);

        Assert.Equal(body, await File.ReadAllTextAsync(path));
    }

    [Fact]
    public async Task Sends_a_plain_get_with_a_user_agent_and_nothing_else()
    {
        using var handler = new Handler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("x") });

        await new HttpVendorFileDownloader(handler, TimeSpan.FromSeconds(5)).DownloadAsync(Oui, Path.Combine(_folder, "a"), CancellationToken.None);

        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal(Oui, request.RequestUri);
        Assert.Null(request.Content);
        Assert.Contains("EVA-Pulse", request.Headers.UserAgent.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Http_errors_are_thrown_for_the_store_to_report()
    {
        using var handler = new Handler(_ => new HttpResponseMessage(HttpStatusCode.Forbidden));

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() =>
            new HttpVendorFileDownloader(handler, TimeSpan.FromSeconds(5)).DownloadAsync(Oui, Path.Combine(_folder, "b"), CancellationToken.None));

        Assert.Equal(HttpStatusCode.Forbidden, ex.StatusCode);
    }

    [Fact]
    public async Task Plain_http_is_refused()
    {
        using var handler = new Handler(_ => new HttpResponseMessage(HttpStatusCode.OK));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new HttpVendorFileDownloader(handler, TimeSpan.FromSeconds(5)).DownloadAsync(new Uri("http://standards-oui.ieee.org/oui/oui.csv"),
                Path.Combine(_folder, "c"), CancellationToken.None));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Announced_oversized_response_is_refused()
    {
        using var handler = new Handler(_ =>
        {
            var content = new ByteArrayContent([1, 2, 3]);
            content.Headers.ContentLength = HttpVendorFileDownloader.MaximumBytes + 1;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        });

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new HttpVendorFileDownloader(handler, TimeSpan.FromSeconds(5)).DownloadAsync(Oui, Path.Combine(_folder, "d"), CancellationToken.None));
    }
}
