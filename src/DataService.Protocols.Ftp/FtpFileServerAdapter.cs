using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using DataService.Core.Authentication;
using DataService.Core.Configuration;
using DataService.Core.Events;
using DataService.Infrastructure.Certificates;
using DataService.Protocols.Abstractions;
using FubarDev.FtpServer;
using FubarDev.FtpServer.AccountManagement;
using FubarDev.FtpServer.AccountManagement.Directories.SingleRootWithoutHome;
using FubarDev.FtpServer.FileSystem;
using FubarDev.FtpServer.FileSystem.DotNet;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace DataService.Protocols.Ftp;

public sealed class FtpFileServerAdapter : TcpListenerAdapter
{
    private readonly IAuthenticationPolicy _authenticationPolicy;
    private readonly ICertificateManager? _certificateManager;
    private readonly CertificateSettings? _certificateSettings;
    private readonly bool _useTls;
    private X509Certificate2? _certificate;
    private IHost? _host;
    private IFtpServerHost? _ftpServerHost;

    public FtpFileServerAdapter(ITransferEventBus eventBus, IAuthenticationPolicy? authenticationPolicy = null)
        : this(ProtocolKind.Ftp, eventBus, authenticationPolicy)
    {
    }

    public FtpFileServerAdapter(
        ProtocolKind protocol,
        ITransferEventBus eventBus,
        IAuthenticationPolicy? authenticationPolicy = null,
        ICertificateManager? certificateManager = null,
        CertificateSettings? certificateSettings = null)
        : base(protocol, eventBus)
    {
        if (protocol is not (ProtocolKind.Ftp or ProtocolKind.Ftps))
        {
            throw new ArgumentException("Only FTP and FTPS are supported.", nameof(protocol));
        }

        _authenticationPolicy = authenticationPolicy ?? new AcceptAnyAuthenticationPolicy();
        _certificateManager = certificateManager;
        _certificateSettings = certificateSettings;
        _useTls = protocol == ProtocolKind.Ftps;
        Capabilities = new ProtocolCapabilities(
            SupportsDownload: true,
            SupportsUpload: true,
            SupportsListing: true,
            SupportsAuthentication: true,
            UsesEncryption: _useTls);
    }

    public override ProtocolCapabilities Capabilities { get; }

    public override Task<ProtocolValidationResult> ValidateAsync(
        ProtocolConfiguration configuration, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!FtpPassivePortRange.TryParse(configuration.FtpPassivePortRange, out _))
        {
            return Task.FromResult(ProtocolValidationResult.Failure(
                "FTP passive port range must be min-max within 1024-65535."));
        }

        return base.ValidateAsync(configuration, cancellationToken);
    }

    protected override async Task StartListenerAsync(
        ProtocolConfiguration configuration, CancellationToken cancellationToken)
    {
        var rootPath = Path.GetFullPath(configuration.RootPath);
        FtpPassivePortRange.TryParse(configuration.FtpPassivePortRange, out var passivePorts);
        var certificate = _useTls
            ? await GetCertificateAsync(cancellationToken).ConfigureAwait(false)
            : null;
        _certificate = certificate;

        _host = Host.CreateDefaultBuilder()
            .ConfigureLogging(logging => logging.ClearProviders())
            .ConfigureServices(services =>
            {
                services.AddSingleton(new FtpInstrumentationContext(EventBus, Protocol, rootPath));
                services.AddSingleton(_authenticationPolicy);
                services.AddSingleton<PolicyFtpMembershipProvider>();
                services.AddSingleton<IMembershipProvider>(provider =>
                    provider.GetRequiredService<PolicyFtpMembershipProvider>());
                services.AddSingleton<IMembershipProviderAsync>(provider =>
                    provider.GetRequiredService<PolicyFtpMembershipProvider>());
                services.Configure<FtpServerOptions>(options =>
                {
                    options.ServerAddress = configuration.BindAddress;
                    options.Port = configuration.Port;
                });
                services.Configure<SimplePasvOptions>(options =>
                {
                    options.PasvMinPort = passivePorts.MinPort;
                    options.PasvMaxPort = passivePorts.MaxPort;
                });
                services.Configure<DotNetFileSystemOptions>(options =>
                {
                    options.RootPath = rootPath;
                    options.AllowNonEmptyDirectoryDelete = false;
                    options.FlushAfterWrite = true;
                });
                if (certificate is not null)
                {
                    services.Configure<AuthTlsOptions>(options =>
                    {
                        options.ServerCertificate = certificate;
                        options.ImplicitFtps = configuration.Port == 990;
                    });
                }

                services.AddFtpServer(builder => builder
                    .UseDotNetFileSystem()
                    .UseSingleRoot(options => options.RootPath = "/"));
                services.AddSingleton<IFileSystemClassFactory, InstrumentedFtpFileSystemFactory>();
            })
            .Build();

        await _host.StartAsync(cancellationToken);
        var ftpServer = _host.Services.GetRequiredService<IFtpServerHost>();
        await ftpServer.StartAsync(cancellationToken);
        _ftpServerHost = ftpServer;
        await WaitUntilListeningAsync(configuration, cancellationToken);
    }

    private static async Task WaitUntilListeningAsync(
        ProtocolConfiguration configuration,
        CancellationToken cancellationToken)
    {
        var probeAddress = GetLocalProbeAddress(configuration.BindAddress);
        var started = Stopwatch.GetTimestamp();
        while (Stopwatch.GetElapsedTime(started) <= TimeSpan.FromSeconds(5))
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                using var client = new TcpClient();
                await client.ConnectAsync(
                    probeAddress,
                    configuration.Port,
                    cancellationToken);
                return;
            }
            catch (SocketException)
            {
                await Task.Delay(25, cancellationToken);
            }
        }

        throw new TimeoutException("FTP listener did not start within 5 seconds.");
    }

    private static IPAddress GetLocalProbeAddress(string bindAddress)
    {
        var address = IPAddress.Parse(bindAddress);
        if (IPAddress.Any.Equals(address))
        {
            return IPAddress.Loopback;
        }

        if (IPAddress.IPv6Any.Equals(address))
        {
            return IPAddress.IPv6Loopback;
        }

        return address;
    }

    protected override async Task StopListenerAsync(
        ProtocolConfiguration configuration, CancellationToken cancellationToken)
    {
        using var certificate = _certificate;
        using var host = _host;
        var ftpServer = _ftpServerHost;
        _certificate = null;
        _host = null;
        _ftpServerHost = null;

        try
        {
            if (ftpServer is not null)
            {
                await ftpServer.StopAsync(cancellationToken);
            }
        }
        finally
        {
            if (host is not null)
            {
                await host.StopAsync(cancellationToken);
            }
        }
    }

    private Task<X509Certificate2> GetCertificateAsync(
        CancellationToken cancellationToken)
    {
        if (_certificateManager is null || _certificateSettings is null)
        {
            throw new InvalidOperationException("FTPS requires a certificate manager and certificate settings.");
        }

        return _certificateManager.GetOrCreateAsync(
            CertificatePurpose.Ftps,
            _certificateSettings,
            cancellationToken);
    }
}
