using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using DataService.Core.Events;
using DataService.Infrastructure.Certificates;
using DataService.Protocols.Abstractions;
using DataService.Protocols.Ftp;
using DataService.Protocols.Http;
using FluentFTP;

namespace DataService.IntegrationTests;

public sealed class TlsListenerTests : IDisposable
{
    private readonly string _work = Path.Combine(AppContext.BaseDirectory, "test-work", Guid.NewGuid().ToString("N"));
    private readonly ProtocolConfiguration _configuration;

    public TlsListenerTests()
    {
        var root = Directory.CreateDirectory(Path.Combine(_work, "root"));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        _configuration = new("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port, root.FullName, true);
    }

    [Theory]
    [InlineData(ProtocolKind.Https)]
    [InlineData(ProtocolKind.Ftps)]
    public async Task StopDuringStart_ReleasesPortAndRestartsWithPersistedCertificate(ProtocolKind protocol)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var manager = new DelayedCertificateManager();
        var adapter = CreateAdapter(protocol, manager);
        try
        {
            var start = adapter.StartAsync(_configuration, timeout.Token);
            await manager.Entered.Task.WaitAsync(timeout.Token);
            var stop = adapter.StopAsync(timeout.Token);
            manager.Release.SetResult();
            await Task.WhenAll(start, stop).WaitAsync(timeout.Token);
            Assert.Equal(ProtocolRuntimeState.Stopped, adapter.State);
            Assert.True((await adapter.ValidateAsync(_configuration, timeout.Token)).IsValid);
        }
        finally
        {
            await adapter.StopAsync(CancellationToken.None);
        }

        var restarted = CreateAdapter(protocol, new CertificateManager());
        await File.WriteAllTextAsync(Path.Combine(_configuration.RootPath, "probe.txt"), "ok", timeout.Token);
        await restarted.StartAsync(_configuration, timeout.Token);
        try
        {
            Assert.NotNull(manager.Thumbprint);
            if (protocol == ProtocolKind.Https)
            {
                using var client = new HttpClient(new HttpClientHandler
                {
                    ServerCertificateCustomValidationCallback = (_, certificate, _, _) =>
                        certificate?.Thumbprint == manager.Thumbprint
                });
                Assert.Equal("ok", await client.GetStringAsync($"https://127.0.0.1:{_configuration.Port}/probe.txt", timeout.Token));
            }
            else
            {
                await using var client = new AsyncFtpClient("127.0.0.1", "test", "test", _configuration.Port,
                    new FtpConfig { EncryptionMode = FtpEncryptionMode.Explicit });
                client.ValidateCertificate += (_, args) => args.Accept = args.Certificate?.GetCertHashString() == manager.Thumbprint;
                await client.Connect(timeout.Token);
                Assert.Equal("ok"u8.ToArray(), await client.DownloadBytes("/probe.txt", timeout.Token));
            }
        }
        finally
        {
            await restarted.StopAsync(CancellationToken.None);
        }
    }

    [Theory]
    [InlineData(ProtocolKind.Https)]
    [InlineData(ProtocolKind.Ftps)]
    public async Task CancelDuringStart_LeavesNoListener(ProtocolKind protocol)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var manager = new DelayedCertificateManager();
        var adapter = CreateAdapter(protocol, manager);
        var start = adapter.StartAsync(_configuration, timeout.Token);
        await manager.Entered.Task.WaitAsync(timeout.Token);
        await timeout.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => start);
        Assert.Equal(ProtocolRuntimeState.Stopped, adapter.State);
        Assert.True((await adapter.ValidateAsync(_configuration, CancellationToken.None)).IsValid);
    }

    private IProtocolAdapter CreateAdapter(ProtocolKind protocol, ICertificateManager manager)
    {
        var settings = new CertificateSettings(Path.Combine(_work, "certificates"));
        var bus = new TransferEventBus();
        return protocol == ProtocolKind.Https
            ? new HttpFileServerAdapter(protocol, bus, certificateManager: manager, certificateSettings: settings)
            : new FtpFileServerAdapter(protocol, bus, certificateManager: manager, certificateSettings: settings);
    }

    // Pause just before certificate generation to overlap start and stop deterministically.
    private sealed class DelayedCertificateManager : ICertificateManager
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string? Thumbprint { get; private set; }

        public async Task<X509Certificate2> GetOrCreateAsync(
            CertificatePurpose purpose, CertificateSettings settings, CancellationToken cancellationToken)
        {
            Entered.SetResult();
            await Release.Task.WaitAsync(cancellationToken);
            var certificate = await new CertificateManager().GetOrCreateAsync(purpose, settings, cancellationToken);
            Thumbprint = certificate.Thumbprint;
            return certificate;
        }
    }

    public void Dispose() => Directory.Delete(_work, recursive: true);
}
