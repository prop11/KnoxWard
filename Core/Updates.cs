using System.Text.Json;

namespace PzMods;

public sealed record NewVersion(string Version, string Page);

/// <summary>Looks for a newer KnoxWard on GitHub. Nothing is downloaded and nothing about the player is sent.</summary>
public static class Updates
{
    private const string Latest = "https://api.github.com/repos/prop11/KnoxWard/releases/latest";
    private const string Pages = "https://github.com/prop11/KnoxWard/releases/";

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
            return Version.TryParse(json.RootElement.GetProperty("tag_name").GetString()?.TrimStart('v'), out var latest) && page.StartsWith(Pages, StringComparison.Ordinal)
                && latest > new Version(current.Major, current.Minor, Math.Max(current.Build, 0)) ? new(latest.ToString(), page) : null;
        }
        catch (Exception error) when (error is JsonException or KeyNotFoundException or InvalidOperationException) { return null; }
    }
}
