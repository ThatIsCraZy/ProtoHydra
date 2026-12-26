using System.Net;
using System.Net.Sockets;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using DataService.App.ViewModels;
using DataService.App.Views;
using DataService.Core.Authentication;
using DataService.Core.Configuration;
using DataService.Core.Diagnostics;
using DataService.Core.Events;
using DataService.Infrastructure.Firewall;
using DataService.Infrastructure.Serial;
using DataService.Protocols.Http;
using Xunit;

namespace DataService.Gui.Tests;

public sealed class LiveLogTests
{
    [WindowsFact]
    public async Task BurstThenDownload_BoundsVisibleRowsAndKeepsLogResponsive()
    {
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                // Use the real window and dispatcher without starting the production host.
                AppBuilder.Configure<Application>().UsePlatformDetect().SetupWithoutStarting();
                Application.Current!.Styles.Add(new Avalonia.Themes.Fluent.FluentTheme());
                using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                Dispatcher.UIThread.Post(async () =>
                {
                    try
                    {
                        await ExerciseWindowAsync(lifetime.Token);
                        completed.TrySetResult();
                    }
                    catch (Exception ex)
                    {
                        completed.TrySetException(ex);
                    }
                    finally
                    {
                        lifetime.Cancel();
                    }
                });
                Dispatcher.UIThread.MainLoop(lifetime.Token);
                completed.TrySetException(new TimeoutException("Live log did not process the test events."));
            }
            catch (Exception ex)
            {
                completed.TrySetException(ex);
            }
        }) { IsBackground = true };
        if (OperatingSystem.IsWindows())
        {
            thread.SetApartmentState(ApartmentState.STA);
        }
        thread.Start();
        await completed.Task.WaitAsync(TimeSpan.FromSeconds(45));
    }

    private static async Task ExerciseWindowAsync(CancellationToken token)
    {
        var root = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "test-work", Guid.NewGuid().ToString("N")));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        var configuration = new AppConfiguration
        {
            RootPath = root.FullName,
            Protocols = new ProtocolSettings { Http = new ProtocolEndpointSettings { BindAddress = "127.0.0.1", Port = port } }
        };
        var bus = new TransferEventBus();
        var platform = new TestPlatform();
        using var firewall = new WindowsTemporaryFirewallRuleService();
        using var viewModel = new MainViewModel(
            configuration, bus, new RuntimeAuthenticationPolicy(new AcceptAnyAuthenticationPolicy()),
            new AuthenticationSettingsStore(Path.Combine(root.FullName, "auth.json")), platform,
            firewall, new IoErrorLog(),
            new SerialConsoleViewModel(platform, new SerialConsoleSession(),
                new SerialConsoleSettingsStore(Path.Combine(root.FullName, "serial.json"))),
            [new HttpFileServerAdapter(ProtocolKind.Http, bus)]);
        var window = new MainWindow
        {
            DataContext = viewModel, ShowInTaskbar = false, ShowActivated = false, Opacity = 0,
            Position = new PixelPoint(-10000, -10000)
        };
        try
        {
            window.Show();
            var sample = new TransferEvent(DateTimeOffset.Now, ProtocolKind.Http, TransferEventKind.DownloadCompleted,
                IPAddress.Loopback, null, "GET", null, TransferDirection.Download, 33, TimeSpan.Zero,
                TransferResult.Success, "200", null);
            for (var i = 0; i < 1500; i++)
            {
                bus.TryPublish(sample with { RelativePath = $"file-{i}" });
            }

            var log = viewModel.LiveLog;
            await WaitForAsync(() => log.FirstOrDefault()?.Path == "file-1499", token);
            Assert.Equal(1000, log.Count);
            Assert.Equal("file-500", log[^1].Path);
            var items = window.GetVisualDescendants().OfType<ItemsControl>().Single(c => c.ItemsSource == log);
            await WaitForAsync(() => items.GetRealizedContainers().Any(), token);
            Assert.InRange(items.GetRealizedContainers().Count(), 1, 100);
            await WaitForAsync(() => items.GetRealizedContainers().Any(c => c.DataContext == log[0]), token);
            items.GetVisualAncestors().OfType<ScrollViewer>().First().ScrollToEnd();
            await WaitForAsync(() => items.GetRealizedContainers().Any(c => c.DataContext == log[^1]), token);

            viewModel.ToggleLogPauseCommand.Execute(null);
            bus.TryPublish(sample with { RelativePath = "denied", IoError = IoErrorCategory.AccessDenied });
            await WaitForAsync(() => viewModel.HasIoErrors, token);
            Assert.Equal("file-1499", log[0].Path);
            Assert.Single(viewModel.IoErrorEntries);
            viewModel.ClearLogCommand.Execute(null);
            Assert.Empty(log);
            viewModel.ToggleLogPauseCommand.Execute(null);

            await File.WriteAllTextAsync(Path.Combine(root.FullName, "probe.txt"), "ok", token);
            var http = viewModel.Frontends.Single(f => f.Protocol == ProtocolKind.Http);
            await http.StartCommand.ExecuteAsync(null);
            Assert.True(http.IsRunning, http.Detail);
            using var client = new HttpClient();
            Assert.Equal("ok", await client.GetStringAsync($"http://127.0.0.1:{port}/probe.txt", token));
            await WaitForAsync(() => log.FirstOrDefault()?.Path == "probe.txt", token);
            Assert.Equal("DownloadCompleted", log[0].Event);
            Assert.Equal("2", log[0].Bytes);
            await http.StopCommand.ExecuteAsync(null);
            await WaitForAsync(() => log.FirstOrDefault()?.Event == "ListenerStopped", token);
            Assert.False(http.IsRunning);
        }
        finally
        {
            await viewModel.ShutdownAsync(CancellationToken.None);
            window.Close();
            root.Delete(recursive: true);
        }
    }

    private static async Task WaitForAsync(Func<bool> ready, CancellationToken token)
    {
        while (!ready())
        {
            await Task.Delay(10, token);
        }
    }

    private sealed class TestPlatform : ISerialPortEnumerator, IFirewallStatusService
    {
        public Task<IReadOnlyList<SerialPortDescriptor>> ListAsync(CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<SerialPortDescriptor>>([]);

        public Task<FirewallStatusSnapshot> CheckAsync(
            string executablePath, IReadOnlyCollection<FirewallPortProbe> ports, CancellationToken cancellationToken)
            => Task.FromResult(FirewallStatusSnapshot.Unavailable("Test"));
    }

    private sealed class WindowsFactAttribute : FactAttribute
    {
        public WindowsFactAttribute()
        {
            if (!OperatingSystem.IsWindows())
            {
                Skip = "The desktop smoke test requires Windows.";
            }
        }
    }
}
