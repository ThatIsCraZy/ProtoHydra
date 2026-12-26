using System.Net;
using System.Net.Sockets;
using DataService.Core.Events;

namespace DataService.Protocols.Abstractions;

/// <summary>Lifecycle for frontends that each own a dedicated TCP listener.</summary>
public abstract class TcpListenerAdapter(ProtocolKind protocol, ITransferEventBus eventBus) : IProtocolAdapter
{
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private ProtocolConfiguration? _runningConfiguration;

    protected ITransferEventBus EventBus { get; } = eventBus;
    public ProtocolKind Protocol { get; } = protocol;
    public abstract ProtocolCapabilities Capabilities { get; }
    public ProtocolRuntimeState State { get; private set; } = ProtocolRuntimeState.Stopped;
    public string? UnavailableReason => null;

    public virtual Task<ProtocolValidationResult> ValidateAsync(
        ProtocolConfiguration configuration, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!Directory.Exists(configuration.RootPath))
        {
            return Task.FromResult(ProtocolValidationResult.Failure("Root folder does not exist."));
        }

        if (!IPAddress.TryParse(configuration.BindAddress, out var address))
        {
            return Task.FromResult(ProtocolValidationResult.Failure("Bind address is invalid."));
        }

        if (configuration.Port is < IPEndPoint.MinPort or > IPEndPoint.MaxPort)
        {
            return Task.FromResult(ProtocolValidationResult.Failure("Port is outside the valid TCP port range."));
        }

        try
        {
            using var listener = new TcpListener(address, configuration.Port);
            listener.Start();
        }
        catch (SocketException ex)
        {
            return Task.FromResult(ProtocolValidationResult.Failure($"Port is not available: {ex.Message}"));
        }

        return Task.FromResult(ProtocolValidationResult.Success);
    }

    public async Task StartAsync(ProtocolConfiguration configuration, CancellationToken cancellationToken)
    {
        // A stop requested during certificate generation must wait for the outcome
        // of this start. Never publish Running after a successful StopAsync.
        await _lifecycle.WaitAsync(cancellationToken);
        try
        {
            if (State == ProtocolRuntimeState.Running)
            {
                return;
            }

            State = ProtocolRuntimeState.Starting;
            Publish(TransferEventKind.ListenerStarting, configuration, TransferResult.Success);
            var validation = await ValidateAsync(configuration, cancellationToken);
            if (!validation.IsValid)
            {
                throw new InvalidOperationException(validation.Message);
            }

            await StartListenerAsync(configuration, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            _runningConfiguration = configuration;
            State = ProtocolRuntimeState.Running;
            Publish(TransferEventKind.ListenerStarted, configuration, TransferResult.Success);
        }
        catch (Exception error)
        {
            // An interrupted start may already own a certificate, host or socket.
            // Cleanup must run independently of the cancelled startup token.
            try
            {
                await StopListenerAsync(configuration, CancellationToken.None);
            }
            catch (Exception cleanupError)
            {
                Fault(configuration);
                throw new AggregateException(error, cleanupError);
            }

            if (error is OperationCanceledException && cancellationToken.IsCancellationRequested)
            {
                State = ProtocolRuntimeState.Stopped;
                Publish(TransferEventKind.ListenerStopped, configuration, TransferResult.Cancelled);
            }
            else
            {
                Fault(configuration);
            }
            throw;
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await _lifecycle.WaitAsync(cancellationToken);
        try
        {
            if (_runningConfiguration is not { } configuration)
            {
                State = ProtocolRuntimeState.Stopped;
                return;
            }

            State = ProtocolRuntimeState.Stopping;
            Publish(TransferEventKind.ListenerStopping, configuration, TransferResult.Success);
            try
            {
                await StopListenerAsync(configuration, cancellationToken);
            }
            catch
            {
                Fault(configuration);
                throw;
            }
            finally
            {
                _runningConfiguration = null;
            }

            State = ProtocolRuntimeState.Stopped;
            Publish(TransferEventKind.ListenerStopped, configuration, TransferResult.Success);
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    protected abstract Task StartListenerAsync(ProtocolConfiguration configuration, CancellationToken cancellationToken);

    // Must also release resources after a partially completed start.
    protected abstract Task StopListenerAsync(ProtocolConfiguration configuration, CancellationToken cancellationToken);

    private void Fault(ProtocolConfiguration configuration)
    {
        State = ProtocolRuntimeState.Faulted;
        Publish(TransferEventKind.ListenerFaulted, configuration, TransferResult.Failed);
    }

    private void Publish(TransferEventKind kind, ProtocolConfiguration configuration, TransferResult result)
        => EventBus.TryPublish(new TransferEvent(
            DateTimeOffset.UtcNow, Protocol, kind, null, null, null, null, null, null, null,
            result, $"{configuration.BindAddress}:{configuration.Port}", null));
}
