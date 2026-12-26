using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace DataService.Infrastructure.Certificates;

public sealed class CertificateManager : ICertificateManager
{
    private static readonly SemaphoreSlim CreationLock = new(1, 1);

    public Task<X509Certificate2> GetOrCreateAsync(
        CertificatePurpose purpose,
        CertificateSettings settings,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(settings.DirectoryPath))
        {
            throw new ArgumentException("Certificate directory is required.", nameof(settings));
        }

        // RSA generation, DNS resolution and importing a PFX are synchronous.
        // Keep them off the desktop dispatcher even on a first start.
        return Task.Run(() => LoadOrCreateAsync(purpose, settings, cancellationToken), cancellationToken);
    }

    private static async Task<X509Certificate2> LoadOrCreateAsync(
        CertificatePurpose purpose, CertificateSettings settings, CancellationToken cancellationToken)
    {
        var certificatePath = Path.Combine(settings.DirectoryPath, $"{purpose.ToString().ToLowerInvariant()}.pfx");

        if (!File.Exists(certificatePath))
        {
            await CreationLock.WaitAsync(cancellationToken);
            try
            {
                if (!File.Exists(certificatePath))
                {
                    Directory.CreateDirectory(settings.DirectoryPath);
                    await CreateCertificateAsync(purpose, certificatePath, cancellationToken);
                }
            }
            finally
            {
                CreationLock.Release();
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        return X509CertificateLoader.LoadPkcs12FromFile(
            certificatePath, (string?)null, X509KeyStorageFlags.Exportable);
    }

    private static async Task CreateCertificateAsync(
        CertificatePurpose purpose, string certificatePath, CancellationToken cancellationToken)
    {
        using var rsa = RSA.Create(3072);
        var request = new CertificateRequest(
            $"CN=ProtoHydra {purpose}",
            rsa,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);

        request.CertificateExtensions.Add(
            new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, critical: true));
        request.CertificateExtensions.Add(
            new X509EnhancedKeyUsageExtension(
                [new Oid("1.3.6.1.5.5.7.3.1")],
                critical: false));

        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName("localhost");
        san.AddDnsName(Environment.MachineName);
        foreach (var address in GetLocalAddresses())
        {
            san.AddIpAddress(address);
        }

        request.CertificateExtensions.Add(san.Build());

        using var created = request.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddMinutes(-5),
            DateTimeOffset.UtcNow.AddYears(5));
        cancellationToken.ThrowIfCancellationRequested();
        var temporaryPath = $"{certificatePath}.{Guid.NewGuid():N}.tmp";
        var pfx = created.Export(X509ContentType.Pfx);
        try
        {
            await File.WriteAllBytesAsync(temporaryPath, pfx, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                File.Move(temporaryPath, certificatePath, overwrite: false);
            }
            catch (IOException) when (File.Exists(certificatePath))
            {
                // Another process published its complete certificate first.
                // Both instances will load the winner from the final path.
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(pfx);
            File.Delete(temporaryPath);
        }
    }

    private static IEnumerable<IPAddress> GetLocalAddresses()
        => Dns.GetHostAddresses(Dns.GetHostName())
            .Where(address => address.AddressFamily is AddressFamily.InterNetwork or AddressFamily.InterNetworkV6);
}
