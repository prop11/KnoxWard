using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Windows;

namespace PzMods.Windows;

public partial class App : Application
{
    private Mutex? instance;
    private CancellationTokenSource? listener;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        // dotnet.exe is a console program, so it brings a console window along
        FreeConsole();
        var sandboxRequest = e.Args.Contains("--steam-launch", StringComparer.Ordinal);
        var fixture = e.Args.Contains("--offline-smoke", StringComparer.Ordinal);
        var user = WindowsIdentity.GetCurrent().User?.Value ?? Environment.UserName;
        var pipe = "KnoxWard." + user;
        if (!fixture)
        {
            instance = new Mutex(true, @"Local\" + pipe, out var first);
            if (!first)
            {
                try
                {
                    using var connection = new NamedPipeClientStream(".", pipe, PipeDirection.Out, PipeOptions.CurrentUserOnly);
                    await connection.ConnectAsync(2500);
                    connection.WriteByte(sandboxRequest ? (byte)1 : (byte)0);
                }
                catch (IOException) { }
                catch (TimeoutException) { }
                Shutdown();
                return;
            }
        }

        var data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "KnoxWard");
        if (fixture)
            data = Path.Combine(Path.GetTempPath(), "knoxward-ui-" + Guid.NewGuid().ToString("N"));
        var window = new MainWindow(new Library(data, new ClamAv(Path.Combine(data, "clamav"))), fixture);
        MainWindow = window;
        window.Show();
        if (fixture)
            return;

        if (sandboxRequest)
            window.RequestSteamLaunch();
        listener = new CancellationTokenSource();
        await Listen(pipe, window, listener.Token);
    }

    private async Task Listen(string pipe, MainWindow window, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                using var connection = new NamedPipeServerStream(pipe, PipeDirection.In, 1, PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await connection.WaitForConnectionAsync(token);
                var bytes = new byte[1];
                if (await connection.ReadAsync(bytes, token) == 1)
                {
                    window.WindowState = WindowState.Normal;
                    window.Activate();
                    if (bytes[0] == 1)
                        window.RequestSteamLaunch();
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
            catch (IOException) { }
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        listener?.Cancel();
        listener?.Dispose();
        instance?.Dispose();
        base.OnExit(e);
    }

    [DllImport("kernel32.dll")]
    private static extern bool FreeConsole();
}
