using System.IO.Compression;
using System.Text.RegularExpressions;

namespace PzMods;

/// <summary>Installs PZO with its own setup, so it can be updated and removed like any other PZO install.</summary>
public static partial class OptimiserSetup
{
    private const string Package = "https://github.com/prop11/PZO-Launcher/releases/latest/download/PZO-Setup.zip";

    public static async Task Install(string game, Action<string> progress, CancellationToken cancellationToken = default, string? home = null)
    {
        var folder = Directory.CreateTempSubdirectory("KnoxWard-PZO-").FullName;
        try
        {
            progress("Downloading PZO");
            try
            {
                using var package = new MemoryStream(await ClamAv.Http.GetByteArrayAsync(Package, cancellationToken).ConfigureAwait(false));
                ZipFile.ExtractToDirectory(package, folder);
            }
            catch (HttpRequestException error) { throw new IOException($"PZO could not be downloaded. Check your connection and try again. {error.Message}", error); }

            progress("Installing PZO");
            var powershell = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
            // Windows blocks every script by default. Not cancellable, so it can't stop halfway through the game's files.
            var report = await ClamAv.Run(powershell, ["-NoLogo", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "RemoteSigned",
                "-File", Path.Combine(folder, "pzo_windows_setup.ps1"), "-Game", game, "-UserData", home ?? Discovery.UserZomboid,
                "-Action", "install", "-Latest", "-Yes"], TimeSpan.FromMinutes(10), CancellationToken.None).ConfigureAwait(false);
            if (report.ExitCode != 0 || !Discovery.HasOptimiserEngine(game))
                throw new IOException("PZO was not installed. " + Reason(report.Output));
        }
        finally { Directory.Delete(folder, true); }
    }

    // PowerShell wraps its errors at a fixed width, even inside words
    private static string Reason(string output)
    {
        var text = output.ReplaceLineEndings("");
        return Failure().Match(text) is { Success: true } match ? match.Groups[1].Value : output;
    }

    [GeneratedRegex(@"\.ps1 : (.+?)\s+\+ CategoryInfo")]
    private static partial Regex Failure();
}
