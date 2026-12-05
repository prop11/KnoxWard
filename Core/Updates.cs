using System.Runtime.InteropServices;
using System.Text.Json;

namespace PzMods;

public sealed record NewVersion(string Version, string Page, string File = "", string Download = "", long Size = 0, string Sha256 = "")
{
    /// <summary>False if the release has no verified download for this computer, so the page is all there is.</summary>
    public bool Installable => Size > 0 && Sha256.Length == 64;
}

/// <summary>Looks for a newer KnoxWard on GitHub. Nothing about the player is sent.</summary>
public static class Updates
{
    private const string Latest = "https://api.github.com/repos/prop11/KnoxWard/releases/latest";
    private const string Releases = "https://github.com/prop11/KnoxWard/releases/";

    public static string Package => OperatingSystem.IsWindows() ? "KnoxWard-Windows-x64.zip" : "KnoxWard-Linux-x64.tar.gz";

    /// <summary>Null when this is the latest version. Throws HttpRequestException or TaskCanceledException when GitHub can't be reached.</summary>
    public static async Task<NewVersion?> Check(Version current)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        return Read(await ClamAv.Http.GetStringAsync(Latest, limit.Token).ConfigureAwait(false), current);
    }

    public static NewVersion? Read(string release, Version current)
    {
        try
        {
            using var json = JsonDocument.Parse(release);
            var page = json.RootElement.GetProperty("html_url").GetString() ?? "";
            if (!Version.TryParse(json.RootElement.GetProperty("tag_name").GetString()?.TrimStart('v'), out var latest) || !page.StartsWith(Releases, StringComparison.Ordinal)
                || latest <= new Version(current.Major, current.Minor, Math.Max(current.Build, 0)))
                return null;
            var found = new NewVersion(latest.ToString(), page);
            if (RuntimeInformation.ProcessArchitecture != Architecture.X64 || !json.RootElement.TryGetProperty("assets", out var assets))
                return found;
            foreach (var asset in assets.EnumerateArray())
            {
                var digest = asset.TryGetProperty("digest", out var value) ? value.GetString() ?? "" : "";
                var download = asset.GetProperty("browser_download_url").GetString() ?? "";
                if (asset.GetProperty("name").GetString() == Package && download.StartsWith(Releases + "download/", StringComparison.Ordinal) && digest.StartsWith("sha256:", StringComparison.Ordinal))
                    return found with { File = Package, Download = download, Size = asset.GetProperty("size").GetInt64(), Sha256 = digest[7..] };
            }
            return found;
        }
        catch (Exception error) when (error is JsonException or KeyNotFoundException or InvalidOperationException) { return null; }
    }
}
