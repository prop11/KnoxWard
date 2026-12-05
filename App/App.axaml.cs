using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace PzMods.Desktop;

public partial class App : Application
{
    private Mutex? instance;
    private readonly CancellationTokenSource listener = new();

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override async void OnFrameworkInitializationCompleted()
    {
        base.OnFrameworkInitializationCompleted();
        if (ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop)
            return;
        if (OperatingSystem.IsWindows())
        {
            // dotnet.exe is a console program, so it brings a console window along
            FreeConsole();
            // Gives KnoxWard its own taskbar button and icon, not .NET's
            _ = SetCurrentProcessExplicitAppUserModelID(AppMenu.Id);
        }
        var steamRequest = desktop.Args?.Contains("--steam-launch", StringComparer.Ordinal) == true;
        var pipe = "KnoxWard." + Environment.UserName;
        instance = new Mutex(true, @"Local\" + pipe, out var first);
        if (!first)
        {
            try
            {
                using var connection = new NamedPipeClientStream(".", pipe, PipeDirection.Out, PipeOptions.CurrentUserOnly);
                await connection.ConnectAsync(2500);
                connection.WriteByte(steamRequest ? (byte)1 : (byte)0);
            }
            catch (IOException) { }
            catch (TimeoutException) { }
            desktop.Shutdown();
            return;
        }

        var data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.Create), "KnoxWard");
        var library = new Library(data, new ClamAv(Path.Combine(data, "clamav")));
        var window = new MainWindow(library, fixture: false);
        desktop.MainWindow = window;
        desktop.ShutdownMode = ShutdownMode.OnMainWindowClose;
        desktop.Exit += (_, _) =>
        {
            listener.Cancel();
            instance.Dispose();
        };
        window.Show();
        BringForward(window);
        SelfUpdate.Clean(data);
        AppMenu.Apply(library.State.InAppMenu, data);
        if (steamRequest)
            window.RequestSteamLaunch();
        await Listen(pipe, window, listener.Token);
    }

    private static async Task Listen(string pipe, MainWindow window, CancellationToken token)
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

    // The Windows launcher starts minimised to keep the console out of sight, and Windows opens the first window the same way
    private static void BringForward(Window window)
    {
        if (window.WindowState == WindowState.Minimized)
            window.WindowState = WindowState.Normal;
        if (OperatingSystem.IsWindows() && window.TryGetPlatformHandle() is { } platform)
            TakeFront(platform.Handle);
        window.Activate();
    }

    // Only the program in front may hand over the front, so this borrows its input queue
    [SupportedOSPlatform("windows")]
    private static void TakeFront(IntPtr handle)
    {
        const int restore = 9;
        if (IsIconic(handle))
            ShowWindow(handle, restore);
        var front = GetWindowThreadProcessId(GetForegroundWindow(), IntPtr.Zero);
        var own = GetCurrentThreadId();
        var joined = front != 0 && front != own && AttachThreadInput(own, front, true);
        SetForegroundWindow(handle);
        if (joined)
            AttachThreadInput(own, front, false);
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
    private static extern bool IsIconic(IntPtr window);
    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr window, int command);
    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, IntPtr process);
    [DllImport("user32.dll")]
    private static extern bool AttachThreadInput(uint from, uint to, bool attach);
    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr window);
}
