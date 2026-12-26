using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using DataService.Core.Authentication;
using DataService.Core.Diagnostics;
using DataService.Core.Events;
using DataService.Core.FileSystem;
using DataService.Infrastructure.Certificates;
using DataService.Protocols.Abstractions;
using WatsonWebserver;
using WatsonWebserver.Core;
using WatsonWebserver.Core.Settings;
using WHttpMethod = WatsonWebserver.Core.HttpMethod;

namespace DataService.Protocols.Http;

public sealed class HttpFileServerAdapter : TcpListenerAdapter
{
    private readonly IAuthenticationPolicy _authenticationPolicy;
    private readonly ICertificateManager? _certificateManager;
    private readonly CertificateSettings? _certificateSettings;
    private readonly bool _useTls;
    private Webserver? _server;
    private X509Certificate2? _certificate;

    public HttpFileServerAdapter(
        ProtocolKind protocol,
        ITransferEventBus eventBus,
        IAuthenticationPolicy? authenticationPolicy = null,
        ICertificateManager? certificateManager = null,
        CertificateSettings? certificateSettings = null)
        : base(protocol, eventBus)
    {
        if (protocol is not (ProtocolKind.Http or ProtocolKind.Https))
        {
            throw new ArgumentException("Only HTTP and HTTPS are supported.", nameof(protocol));
        }

        _authenticationPolicy = authenticationPolicy ?? new AcceptAnyAuthenticationPolicy();
        _certificateManager = certificateManager;
        _certificateSettings = certificateSettings;
        _useTls = protocol == ProtocolKind.Https;
        Capabilities = new ProtocolCapabilities(
            SupportsDownload: true,
            SupportsUpload: false,
            SupportsListing: true,
            SupportsAuthentication: true,
            UsesEncryption: _useTls);
    }

    public override ProtocolCapabilities Capabilities { get; }

    protected override async Task StartListenerAsync(
        ProtocolConfiguration configuration, CancellationToken cancellationToken)
    {
        var settings = new WebserverSettings(configuration.BindAddress, configuration.Port, _useTls);
        if (_useTls)
        {
            if (_certificateManager is null || _certificateSettings is null)
            {
                throw new InvalidOperationException("HTTPS requires a certificate manager and certificate settings.");
            }

            _certificate = await _certificateManager.GetOrCreateAsync(
                CertificatePurpose.Https, _certificateSettings, cancellationToken);
            settings.Ssl = new SslSettings { Enable = true, SslCertificate = _certificate };
        }

        var resolver = new RootPathResolver(configuration.RootPath);
        var server = new Webserver(settings, context => HandleRequestAsync(context, resolver));
        _server = server;
        // Watson.Start returns after binding. Linking the caller's startup token
        // to the running server can bypass Watson's socket teardown on stop.
        await Task.Run(() => server.Start(), cancellationToken);
        if (!server.IsListening)
        {
            throw new InvalidOperationException("HTTP listener did not start.");
        }
    }

    protected override async Task StopListenerAsync(
        ProtocolConfiguration configuration, CancellationToken cancellationToken)
    {
        using var certificate = _certificate;
        _certificate = null;
        using (var server = _server)
        {
            _server = null;
            if (server?.IsListening != true)
            {
                return;
            }
            server.Stop();
        }

        // Finish teardown even if the caller cancels after Stop has closed the socket.
        await WaitUntilPortReleasedAsync(new IPEndPoint(IPAddress.Parse(configuration.BindAddress), configuration.Port));
    }

    private static async Task WaitUntilPortReleasedAsync(IPEndPoint endpoint)
    {
        var started = Stopwatch.GetTimestamp();
        while (true)
        {
            try
            {
                using var probe = new TcpListener(endpoint.Address, endpoint.Port);
                probe.Start();
                probe.Stop();
                return;
            }
            catch (SocketException)
            {
                if (Stopwatch.GetElapsedTime(started) > TimeSpan.FromSeconds(5))
                {
                    // Give up quietly; the next start reports the port conflict itself.
                    return;
                }

                await Task.Delay(25);
            }
        }
    }

    private async Task HandleRequestAsync(HttpContextBase context, RootPathResolver resolver)
    {
        var started = Stopwatch.GetTimestamp();
        var method = context.Request.Method;
        var path = context.Request.Url.RawWithoutQuery;
        var byteCount = 0L;
        var sent = false;
        var result = TransferResult.Success;
        string? relativePath = null;
        string? fullPath = null;
        string? failureMessage = null;
        IoErrorCategory? ioError = null;

        try
        {
            if (_authenticationPolicy.RequiresCredentials && !IsAuthorized(context))
            {
                context.Response.StatusCode = 401;
                context.Response.Headers.Add("WWW-Authenticate", "Basic realm=\"ProtoHydra\", charset=\"UTF-8\"");
                result = TransferResult.Rejected;
                failureMessage = "Authentication required.";
                await context.Response.Send("Unauthorized", context.Token);
                return;
            }

            if (method is not (WHttpMethod.GET or WHttpMethod.HEAD))
            {
                context.Response.StatusCode = 405;
                context.Response.Headers.Add("Allow", "GET, HEAD");
                result = TransferResult.Rejected;
                await context.Response.Send("Method Not Allowed", context.Token);
                return;
            }

            ResolvedPath resolved;
            try
            {
                resolved = resolver.ResolveClientPath(path);
                relativePath = resolved.RelativePath;
                fullPath = resolved.FullPath;
            }
            catch (PathResolutionException)
            {
                context.Response.StatusCode = 403;
                result = TransferResult.Rejected;
                await context.Response.Send("Forbidden", context.Token);
                return;
            }

            if (Directory.Exists(resolved.FullPath))
            {
                var html = BuildDirectoryListing(resolved, context.Token);
                context.Response.ContentType = "text/html; charset=utf-8";
                byteCount = Encoding.UTF8.GetByteCount(html);
                if (method == WHttpMethod.HEAD)
                {
                    sent = await context.Response.Send(byteCount, context.Token);
                    byteCount = 0;
                    return;
                }

                sent = await context.Response.Send(html, context.Token);
                return;
            }

            if (!File.Exists(resolved.FullPath))
            {
                context.Response.StatusCode = 404;
                result = TransferResult.Failed;
                await context.Response.Send("Not Found", context.Token);
                return;
            }

            (sent, byteCount) = await SendFileAsync(context, resolved.FullPath, method, context.Token);
            if (context.Response.StatusCode == 416)
            {
                result = TransferResult.Rejected;
                failureMessage = "Requested byte range is not satisfiable.";
            }
        }
        catch (OperationCanceledException)
        {
            result = TransferResult.Cancelled;
            failureMessage = "Request cancelled.";
            byteCount = 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            result = TransferResult.Failed;
            byteCount = 0;
            ioError = IoErrorClassifier.Classify(ex, fullPath);
            failureMessage = IoErrorClassifier.BuildMessage(ex, fullPath);
            try
            {
                context.Response.StatusCode = 500;
                await context.Response.Send("Internal Server Error", context.Token);
            }
            catch (Exception)
            {
                // Response already started; the connection ends with the broken transfer.
            }
        }
        finally
        {
            // Watson can signal a disconnected client with a false return value.
            // The advertised length is not a measurement of a partial transfer.
            if (!sent && result == TransferResult.Success)
            {
                result = context.Token.IsCancellationRequested ? TransferResult.Cancelled : TransferResult.Failed;
                failureMessage = "Response transfer interrupted.";
                byteCount = 0;
            }

            var eventKind = result switch
            {
                TransferResult.Rejected => TransferEventKind.RequestRejected,
                TransferResult.Failed or TransferResult.Cancelled => TransferEventKind.DownloadFailed,
                _ when method == WHttpMethod.HEAD => TransferEventKind.CommandReceived,
                _ => TransferEventKind.DownloadCompleted
            };
            var statusCode = context.Response.StatusCode.ToString(CultureInfo.InvariantCulture);
            EventBus.TryPublish(new TransferEvent(
                DateTimeOffset.UtcNow,
                Protocol,
                eventKind,
                TryParseAddress(context.Request.Source.IpAddress),
                TryGetBasicUsername(context.Request.Authorization),
                method.ToString(),
                relativePath,
                TransferDirection.Download,
                byteCount,
                Stopwatch.GetElapsedTime(started),
                result,
                failureMessage is null ? statusCode : $"{statusCode} {failureMessage}",
                context.Guid.ToString("N"),
                ioError));
        }
    }

    private static async Task<(bool Sent, long Bytes)> SendFileAsync(
        HttpContextBase context,
        string fullPath,
        WHttpMethod method,
        CancellationToken cancellationToken)
    {
        // Open before sending any headers so permission/stub/device failures can
        // still be answered with a clean HTTP error status.
        var file = new FileInfo(fullPath);
        await using var stream = method == WHttpMethod.HEAD ? null : new FileStream(
            fullPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            // Watson already copies in 64 KiB blocks. Avoid a second large buffer
            // for every open download, especially small files and range requests.
            bufferSize: 1,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        var fileLength = stream?.Length ?? file.Length;

        // Range only applies to GET. Without validator support, conservatively
        // send the full representation for If-Range instead of mixing versions.
        var rangeHeader = method == WHttpMethod.GET && context.Request.Headers["If-Range"] is null
            ? context.Request.Headers["Range"]
            : null;
        var range = ResolveRange(rangeHeader, fileLength);

        context.Response.ContentType = ResolveMimeType(file.Extension);
        context.Response.Headers.Add("Accept-Ranges", "bytes");
        context.Response.Headers.Add("Last-Modified", file.LastWriteTimeUtc.ToString("R", CultureInfo.InvariantCulture));
        if (range is null)
        {
            context.Response.StatusCode = 416;
            context.Response.Headers.Add("Content-Range", $"bytes */{fileLength}");
            return (await context.Response.Send(0, cancellationToken), 0);
        }

        var contentLength = range.Length;

        if (range.IsPartial)
        {
            context.Response.StatusCode = 206;
            context.Response.Headers.Add(
                "Content-Range",
                $"bytes {range.Start}-{range.End}/{fileLength}");
        }

        if (method == WHttpMethod.HEAD)
        {
            return (await context.Response.Send(contentLength, cancellationToken), 0);
        }

        stream!.Position = range.Start;
        return (await context.Response.Send(contentLength, stream, cancellationToken), contentLength);
    }

    private static string BuildDirectoryListing(ResolvedPath resolved, CancellationToken cancellationToken)
    {
        var builder = new StringBuilder();
        // Root-relative links also work when the request URL has no trailing '/'.
        var directoryUrl = DirectoryUrl(resolved.RelativePath);
        builder.AppendLine("<!doctype html><html><head><meta charset=\"utf-8\"><title>Index</title></head><body>");
        builder.AppendLine("<h1>Index</h1><table><tr><th>Name</th><th>Size</th><th>Modified</th></tr>");

        if (!string.IsNullOrEmpty(resolved.RelativePath))
        {
            var separator = resolved.RelativePath.LastIndexOf('/');
            var parent = separator < 0 ? string.Empty : resolved.RelativePath[..separator];
            builder.Append("<tr><td><a href=\"").Append(DirectoryUrl(parent))
                .AppendLine("\">..</a></td><td></td><td></td></tr>");
        }

        // DirectoryInfo retains the metadata returned by enumeration. Reopening
        // each path for its length and timestamp is expensive on network shares.
        var entries = new DirectoryInfo(resolved.FullPath).EnumerateFileSystemInfos("*", new EnumerationOptions
        {
            AttributesToSkip = FileAttributes.ReparsePoint,
            IgnoreInaccessible = false
        });
        foreach (var entry in entries.OrderBy(item => item is FileInfo)
                     .ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var suffix = entry is DirectoryInfo ? "/" : "";
                var size = entry is FileInfo file ? file.Length.ToString(CultureInfo.InvariantCulture) : "";
                var modified = entry.LastWriteTimeUtc.ToString("u", CultureInfo.InvariantCulture);
                builder.Append("<tr><td><a href=\"").Append(directoryUrl)
                    .Append(Uri.EscapeDataString(entry.Name)).Append(suffix).Append("\">")
                    .Append(WebUtility.HtmlEncode(entry.Name)).Append(suffix)
                    .Append("</a></td><td>").Append(size).Append("</td><td>").Append(modified)
                    .AppendLine("</td></tr>");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Skip an unreadable entry without losing the rest of the listing.
            }
        }

        builder.AppendLine("</table></body></html>");
        return builder.ToString();
    }

    private static string DirectoryUrl(string relativePath)
        => relativePath.Length == 0
            ? "/"
            : "/" + string.Join('/', relativePath.Split('/').Select(Uri.EscapeDataString)) + "/";

    private static string ResolveMimeType(string extension)
        => extension.ToLowerInvariant() switch
        {
            ".html" or ".htm" => "text/html; charset=utf-8",
            ".txt" or ".log" => "text/plain; charset=utf-8",
            ".json" => "application/json",
            ".css" => "text/css",
            ".js" => "text/javascript",
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".gif" => "image/gif",
            ".svg" => "image/svg+xml",
            ".iso" or ".img" => "application/octet-stream",
            _ => "application/octet-stream"
        };

    private static ByteRange? ResolveRange(string? rangeHeader, long fileLength)
    {
        // Use the framework's HTTP header parser. Multipart ranges are optional;
        // ignore them (and malformed headers) and serve the full file.
        if (!RangeHeaderValue.TryParse(rangeHeader, out var header)
            || !string.Equals(header.Unit, "bytes", StringComparison.OrdinalIgnoreCase)
            || header.Ranges.Count != 1)
        {
            return new ByteRange(0, Math.Max(0, fileLength - 1), fileLength, IsPartial: false);
        }

        var requested = header.Ranges.Single();
        if (fileLength == 0 || requested.From >= fileLength
            || (requested.From is null && requested.To == 0))
        {
            return null;
        }

        var start = requested.From ?? Math.Max(0, fileLength - requested.To!.Value);
        var end = requested.From is null ? fileLength - 1 : Math.Min(requested.To ?? fileLength - 1, fileLength - 1);
        return new ByteRange(start, end, end - start + 1, IsPartial: true);
    }

    private static IPAddress? TryParseAddress(string? value)
        => IPAddress.TryParse(value, out var address) ? address : null;

    private static string? TryGetBasicUsername(AuthorizationDetails authorization)
        => string.IsNullOrWhiteSpace(authorization.Username) ? null : authorization.Username;

    private bool IsAuthorized(HttpContextBase context)
    {
        var authorization = context.Request.Authorization;
        return _authenticationPolicy
            .AuthenticatePassword(authorization.Username, authorization.Password)
            .Accepted;
    }

    private sealed record ByteRange(long Start, long End, long Length, bool IsPartial);
}
