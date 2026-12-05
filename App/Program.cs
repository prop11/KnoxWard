using Avalonia;

namespace PzMods.Desktop;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args) => args switch
    {
        [SelfUpdate.Option, ..] => SelfUpdate.Run(args[1..]),
        [WorkshopUpdates.Option, ..] => WorkshopUpdates.Run(args[1..]),
        _ => AppBuilder.Configure<App>().UsePlatformDetect().StartWithClassicDesktopLifetime(args)
    };
}
