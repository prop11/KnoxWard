using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Windows;
using System.Windows.Interop;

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
        // Gives KnoxWard its own taskbar button and icon, not .NET's
        _ = SetCurrentProcessExplicitAppUserModelID("KnoxWard.ModManager");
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
        BringForward(window);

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
                    BringForward(window);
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

    // The launcher starts minimised to keep the console out of sight, and Windows opens the first window the same way.
    // Only the program in front may hand over the front, so this borrows its input queue.
    private static void BringForward(Window window)
    {
        if (window.WindowState == WindowState.Minimized)
            window.WindowState = WindowState.Normal;
        var handle = new WindowInteropHelper(window).Handle;
        var front = GetWindowThreadProcessId(GetForegroundWindow(), IntPtr.Zero);
        var own = GetCurrentThreadId();
        var joined = front != 0 && front != own && AttachThreadInput(own, front, true);
        SetForegroundWindow(handle);
        if (joined)
            AttachThreadInput(own, front, false);
        window.Activate();
    }

    [DllImport("kernel32.dll")]
    private static extern bool FreeConsole();
    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SetCurrentProcessExplicitAppUserModelID(string id);
    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, IntPtr process);
    [DllImport("user32.dll")]
    private static extern bool AttachThreadInput(uint from, uint to, bool attach);
    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr window);
}
