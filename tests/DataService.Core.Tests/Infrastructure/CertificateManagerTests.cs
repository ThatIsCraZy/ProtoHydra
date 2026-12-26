using DataService.Infrastructure.Certificates;

namespace DataService.Core.Tests.Infrastructure;

public sealed class CertificateManagerTests : IDisposable
{
    private readonly string _certificateDirectory;

    public CertificateManagerTests()
    {
        _certificateDirectory = Path.Combine(AppContext.BaseDirectory, "test-work", Guid.NewGuid().ToString("N"));
    }

    [Fact]
    public async Task ConcurrentFirstUse_ReturnsSameCertificateAndLeavesOnlyTheCompletePfx()
    {
        var settings = new CertificateSettings(_certificateDirectory);
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requests = Enumerable.Range(0, 3).Select(async _ =>
        {
            await start.Task;
            using var certificate = await new CertificateManager().GetOrCreateAsync(
                CertificatePurpose.Https, settings, CancellationToken.None);
            Assert.True(certificate.HasPrivateKey);
            return certificate.Thumbprint;
        }).ToArray();

        start.SetResult();
        var thumbprints = await Task.WhenAll(requests);
        using var persisted = await new CertificateManager().GetOrCreateAsync(
            CertificatePurpose.Https, settings, CancellationToken.None);
        Assert.All(thumbprints, thumbprint => Assert.Equal(persisted.Thumbprint, thumbprint));
        Assert.Equal(Path.Combine(_certificateDirectory, "https.pfx"), Assert.Single(Directory.GetFiles(_certificateDirectory)));
    }

    [Fact]
    public async Task CancelledRequest_DoesNotCreateCertificateOrTemporaryFile()
    {
        var settings = new CertificateSettings(_certificateDirectory);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new CertificateManager().GetOrCreateAsync(CertificatePurpose.Ftps, settings, new CancellationToken(true)));
        Assert.False(Directory.Exists(_certificateDirectory) && Directory.EnumerateFiles(_certificateDirectory).Any());
    }

    [Fact]
    public async Task GetOrCreateAsync_PersistsAndReusesCertificate()
    {
        var manager = new CertificateManager();
        var settings = new CertificateSettings(_certificateDirectory);

        using var first = await manager.GetOrCreateAsync(CertificatePurpose.Https, settings, CancellationToken.None);
        using var second = await manager.GetOrCreateAsync(CertificatePurpose.Https, settings, CancellationToken.None);

        Assert.True(first.HasPrivateKey);
        Assert.Equal(first.Thumbprint, second.Thumbprint);
        Assert.True(File.Exists(Path.Combine(_certificateDirectory, "https.pfx")));
    }

    public void Dispose()
    {
        if (Directory.Exists(_certificateDirectory))
        {
            Directory.Delete(_certificateDirectory, recursive: true);
        }
    }
}

