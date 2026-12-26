using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using DataService.Core.Events;
using DataService.Infrastructure.Certificates;
using DataService.Protocols.Abstractions;
using DataService.Protocols.Ftp;
using DataService.Protocols.Http;

namespace DataService.IntegrationTests;

public sealed class HttpTransferTests : IDisposable
{
    private readonly string _work = Path.Combine(AppContext.BaseDirectory, "test-work", Guid.NewGuid().ToString("N"));
    private readonly TransferEventBus _bus = new();
    private readonly ProtocolConfiguration _configuration;
    private readonly CertificateSettings _certificates;

    public HttpTransferTests()
    {
        var root = Directory.CreateDirectory(Path.Combine(_work, "root"));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        _configuration = new("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port, root.FullName, true);
        _certificates = new CertificateSettings(Path.Combine(_work, "certificates"));
    }

    [Theory]
    [InlineData(ProtocolKind.Http)]
    [InlineData(ProtocolKind.Https)]
    public async Task ParallelRanges_StreamCorrectSectionsAndLogTheirLengths(ProtocolKind protocol)
    {
        const int partSize = 2 * 1024 * 1024 + 17;
        const int parts = 4;
        var directory = Directory.CreateDirectory(Path.Combine(_configuration.RootPath, "firmware images"));
        var path = Path.Combine(directory.FullName, "boot.img");
        var expected = new byte[parts][];
        await using (var file = File.Create(path))
        {
            var random = new Random(42);
            var buffer = new byte[32 * 1024];
            for (var i = 0; i < parts; i++)
            {
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                for (var remaining = partSize; remaining > 0; remaining -= buffer.Length)
                {
                    var count = Math.Min(remaining, buffer.Length);
                    random.NextBytes(buffer);
                    hash.AppendData(buffer, 0, count);
                    await file.WriteAsync(buffer.AsMemory(0, count));
                }
                expected[i] = hash.GetHashAndReset();
            }
        }

        var adapter = CreateAdapter(protocol);
        using var client = CreateClient(protocol);
        await adapter.StartAsync(_configuration, CancellationToken.None);
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await Task.WhenAll(Enumerable.Range(0, parts).Select(async i =>
            {
                var start = i * partSize;
                var end = start + partSize - 1;
                using var request = new HttpRequestMessage(HttpMethod.Get, "firmware%20images/boot.img");
                request.Headers.Range = new RangeHeaderValue(start, end);
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                Assert.Equal(HttpStatusCode.PartialContent, response.StatusCode);
                Assert.Equal("application/octet-stream", response.Content.Headers.ContentType?.MediaType);
                Assert.Equal(partSize, response.Content.Headers.ContentLength);
                Assert.Equal($"bytes {start}-{end}/{partSize * parts}", response.Content.Headers.ContentRange?.ToString());
                await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
                Assert.Equal(expected[i], await SHA256.HashDataAsync(stream, timeout.Token));
            }));

            var ids = new HashSet<string>();
            for (var i = 0; i < parts; i++)
            {
                var item = await ReadRequestResultAsync(timeout.Token);
                Assert.Equal(TransferEventKind.DownloadCompleted, item.EventKind);
                Assert.Equal(protocol, item.Protocol);
                Assert.Equal("firmware images/boot.img", item.RelativePath);
                Assert.Equal(partSize, item.ByteCount);
                Assert.True(ids.Add(Assert.IsType<string>(item.CorrelationId)));
            }
        }
        finally
        {
            await adapter.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task PortConflict_LeavesFirstListenerUsableAndAllowsRetryAfterStop()
    {
        await File.WriteAllTextAsync(Path.Combine(_configuration.RootPath, "probe.txt"), "ok");
        var http = CreateAdapter(ProtocolKind.Http);
        var ftp = new FtpFileServerAdapter(_bus);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var client = CreateClient(ProtocolKind.Http);
        try
        {
            await Task.WhenAll(http.StartAsync(_configuration, timeout.Token), http.StartAsync(_configuration, timeout.Token));
            await Assert.ThrowsAsync<InvalidOperationException>(() => ftp.StartAsync(_configuration, timeout.Token));
            Assert.Equal(ProtocolRuntimeState.Faulted, ftp.State);
            Assert.Equal("ok", await client.GetStringAsync("probe.txt", timeout.Token));

            await Task.WhenAll(http.StopAsync(timeout.Token), http.StopAsync(timeout.Token));
            await ftp.StartAsync(_configuration, timeout.Token);
            Assert.Equal(ProtocolRuntimeState.Running, ftp.State);
            await Assert.ThrowsAsync<InvalidOperationException>(() => http.StartAsync(_configuration, timeout.Token));
            Assert.Equal(ProtocolRuntimeState.Faulted, http.State);
            await ftp.StopAsync(timeout.Token);
            await http.StartAsync(_configuration, timeout.Token);
            Assert.Equal("ok", await client.GetStringAsync("probe.txt", timeout.Token));
        }
        finally
        {
            await Task.WhenAll(http.StopAsync(CancellationToken.None), ftp.StopAsync(CancellationToken.None));
        }
    }

    [Fact]
    public async Task DirectoryListing_PreservesOrderingAndEscapingAndMatchesHeadLength()
    {
        Directory.CreateDirectory(Path.Combine(_configuration.RootPath, "z dir"));
        await File.WriteAllTextAsync(Path.Combine(_configuration.RootPath, "z.bin"), "last");
        await File.WriteAllTextAsync(Path.Combine(_configuration.RootPath, "A & Ω.img"), "first");
        var adapter = CreateAdapter(ProtocolKind.Http);
        using var client = CreateClient(ProtocolKind.Http);
        await adapter.StartAsync(_configuration, CancellationToken.None);
        try
        {
            using var listing = await client.GetAsync("/");
            var html = await listing.Content.ReadAsStringAsync();
            var folder = html.IndexOf("href=\"/z%20dir/\"", StringComparison.Ordinal);
            var file = html.IndexOf("href=\"/A%20%26%20%CE%A9.img\"", StringComparison.Ordinal);
            var last = html.IndexOf("href=\"/z.bin\"", StringComparison.Ordinal);
            Assert.True(folder >= 0 && folder < file && file < last, html);
            Assert.Contains("A &amp; Ω.img</a></td><td>5</td>", html);
            using var head = new HttpRequestMessage(HttpMethod.Head, "/");
            using var response = await client.SendAsync(head);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal((await listing.Content.ReadAsByteArrayAsync()).LongLength, response.Content.Headers.ContentLength);
            Assert.Equal("first", await client.GetStringAsync("/A%20%26%20%CE%A9.img"));
        }
        finally
        {
            await adapter.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task DisconnectDuringDownload_DoesNotReportFullDownloadOrInterruptNextRequest()
    {
        var path = Path.Combine(_configuration.RootPath, "large.iso");
        using (var file = File.Create(path))
        {
            file.SetLength(64L * 1024 * 1024);
        }
        await File.WriteAllTextAsync(Path.Combine(_configuration.RootPath, "next.txt"), "still running");

        var adapter = CreateAdapter(ProtocolKind.Http);
        await adapter.StartAsync(_configuration, CancellationToken.None);
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            using (var client = new HttpClient(new SocketsHttpHandler { MaxResponseDrainSize = 0 }))
            using (var response = await client.GetAsync($"http://127.0.0.1:{_configuration.Port}/large.iso",
                HttpCompletionOption.ResponseHeadersRead, timeout.Token))
            {
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
                await stream.ReadExactlyAsync(new byte[1024], timeout.Token);
            }

            var item = await ReadRequestResultAsync(timeout.Token);
            Assert.Equal(TransferEventKind.DownloadFailed, item.EventKind);
            Assert.NotEqual(TransferResult.Success, item.Result);
            Assert.NotEqual(64L * 1024 * 1024, item.ByteCount);
            using var next = CreateClient(ProtocolKind.Http);
            Assert.Equal("still running", await next.GetStringAsync("next.txt", timeout.Token));
        }
        finally
        {
            await adapter.StopAsync(CancellationToken.None);
        }
    }

    private HttpFileServerAdapter CreateAdapter(ProtocolKind protocol)
        => new(protocol, _bus, certificateManager: new CertificateManager(), certificateSettings: _certificates);

    private HttpClient CreateClient(ProtocolKind protocol)
        => new(new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator
        })
        {
            BaseAddress = new Uri($"{protocol}://127.0.0.1:{_configuration.Port}/"),
            Timeout = TimeSpan.FromSeconds(15)
        };

    private async Task<TransferEvent> ReadRequestResultAsync(CancellationToken token)
    {
        while (true)
        {
            var item = await _bus.Reader.ReadAsync(token);
            if (item.EventKind is TransferEventKind.DownloadCompleted or TransferEventKind.DownloadFailed)
            {
                return item;
            }
        }
    }

    public void Dispose() => Directory.Delete(_work, recursive: true);
}
