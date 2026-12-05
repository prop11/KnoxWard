using System.Text.RegularExpressions;

namespace PzMods;

/// <summary>
/// The game's build, as its own log reports it, and whether a mod will load on it. The game skips a mod outside its
/// versionMin and versionMax without saying so, along with every mod that needs it.
/// </summary>
public static partial class GameBuild
{
    /// <summary>As the game counts it: major, minor and patch in one number. A missing patch counts as fill.</summary>
    public static int? Parse(string? text, int fill = 0)
    {
        var match = text is null ? null : VersionText().Match(text.Trim());
        if (match is not { Success: true })
            return null;
        var patch = match.Groups[3].Success ? int.Parse(match.Groups[3].Value) : fill;
        return int.Parse(match.Groups[1].Value) * 1_000_000 + Math.Min(999, int.Parse(match.Groups[2].Success ? match.Groups[2].Value : "0")) * 1000 + Math.Min(999, patch);
    }

    /// <summary>The build named in the newest game log, from the normal game or any profile.</summary>
    public static string? Latest(string libraryRoot, string? home = null)
    {
        var logs = new[] { Path.Combine(home ?? Discovery.UserZomboid, "console.txt") }
            .Concat(Directory.Exists(Path.Combine(libraryRoot, "profiles"))
                ? Directory.EnumerateDirectories(Path.Combine(libraryRoot, "profiles")).Select(folder => Path.Combine(folder, "game", "console.txt")) : [])
            .Where(File.Exists).OrderByDescending(File.GetLastWriteTimeUtc);
        return logs.Select(FromLog).FirstOrDefault(version => version is not null);
    }

    /// <summary>The version line sits near the top of the log, so only the start is read.</summary>
    public static string? FromLog(string file)
    {
        try
        {
            using var reader = new StreamReader(new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
            for (var i = 0; i < 400 && reader.ReadLine() is { } line; i++)
                if (LogVersion().Match(line) is { Success: true } match)
                    return match.Groups[1].Value;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        return null;
    }

    /// <summary>Null when the build isn't known yet or the mod fits it. Otherwise why the game will skip the mod.</summary>
    public static string? Problem(Mod mod, string? build)
    {
        if (Parse(build) is not { } game)
            return null;
        if (Parse(mod.MinBuild) is { } min && min > game)
            return $"Needs game build {mod.MinBuild} or newer. You have {build}, so the game skips it.";
        if (Parse(mod.MaxBuild, 999) is { } max && max < game)
            return $"Only works up to game build {mod.MaxBuild}. You have {build}, so the game skips it.";
        return null;
    }

    [GeneratedRegex(@"^(\d+)(?:\.(\d+))?(?:\.(\d+))?")]
    private static partial Regex VersionText();
    [GeneratedRegex(@"> version=(\d+\.\d+(?:\.\d+)?\S*)")]
    private static partial Regex LogVersion();
}
