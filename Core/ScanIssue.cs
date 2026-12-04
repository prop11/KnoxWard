using System.Text.RegularExpressions;

namespace PzMods;

/// <summary>Turns a failed scan's raw report into what happened and what the player can do about it.</summary>
public static partial class ScanIssue
{
    public static string Explain(string issue)
    {
        var found = Detection().Matches(issue).Select(match => (File: Short(match.Groups[1].Value), Name: match.Groups[2].Value)).ToArray();
        var viruses = found.Where(item => !Unscannable(item.Name)).ToArray();
        if (viruses.Length != 0)
            return string.Join("\n", viruses.Select(item => $"ClamAV reports {item.Name} in {item.File}."))
                + (viruses.All(item => item.Name.StartsWith("Heuristics.", StringComparison.Ordinal) || item.Name.StartsWith("PUA.", StringComparison.Ordinal))
                    ? "\n\nThis is a guess from how the file looks, so it can be a false alarm." : "")
                + "\n\nOnly allow this mod if you're sure it is safe. Its author can tell you whether the report is a known false alarm.";
        if (found.Length != 0)
            return string.Join("\n", found.Select(item => item.Name.Contains("Encrypted", StringComparison.Ordinal)
                    ? $"{item.File} is password protected, so ClamAV can't look inside it."
                    : $"{item.File} is too big or too deeply packed for ClamAV to scan completely."))
                + "\n\nNo virus was found in what it could scan. Scan again, or allow the mod if you trust it.";
        if (issue.Contains("timed out", StringComparison.Ordinal))
            return "The scan took too long and was stopped. Scan again when the PC is less busy, or allow the mod if you trust it.";
        return issue.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault("The scan failed without saying why.")
            + "\n\nScan again, or allow the mod if you trust it.";
    }

    private static bool Unscannable(string name) => name.StartsWith("Heuristics.Limits.Exceeded", StringComparison.Ordinal)
        || name.StartsWith("Heuristics.Encrypted", StringComparison.Ordinal);

    // The report names the copy that was scanned, which means nothing to the player
    private static string Short(string path)
    {
        var parts = path.Replace('\\', '/').Split("/files/", 2);
        return parts[^1];
    }

    [GeneratedRegex(@"(?m)^(.+): (\S+) FOUND\s*$")]
    private static partial Regex Detection();
}
