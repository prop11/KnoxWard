using System.Text.RegularExpressions;

namespace PzMods;

/// <summary>Errors one mod caused in a game session. Sample is the first error message, to show what went wrong.</summary>
public sealed record ModErrors(string Key, string Name, int Count, string Sample);

/// <summary>
/// Reads the game's console.txt after a session. Each Lua stack trace names the mod of every frame, as in
/// "Lua((MOD:Some Mod)).function(file.lua:7)", so the first mod frame is the mod the error came from.
/// </summary>
public static partial class GameLog
{
    public static IReadOnlyList<ModErrors> Errors(string file, IEnumerable<Mod> loaded)
    {
        if (!File.Exists(file))
            return [];
        var byName = loaded.Where(mod => mod.Package).GroupBy(mod => mod.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
        var counts = new Dictionary<string, (Mod Mod, int Count, string Sample)>();
        string[] lines;
        try
        {
            using var reader = new StreamReader(new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
            lines = reader.ReadToEnd().Split('\n');
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return []; }
        for (var i = 0; i < lines.Length; i++)
        {
            if (!lines[i].StartsWith("STACK TRACE", StringComparison.Ordinal))
                continue;
            Mod? culprit = null;
            var j = i + 1;
            for (; j < lines.Length && (lines[j].StartsWith('\t') || lines[j].StartsWith("---", StringComparison.Ordinal)); j++)
                if (culprit is null && Frame().Match(lines[j]) is { Success: true } frame)
                    culprit = byName.GetValueOrDefault(frame.Groups[1].Value.Trim());
            if (culprit is null)
                continue;
            var sample = Sample(lines, j);
            counts[culprit.Key] = counts.TryGetValue(culprit.Key, out var seen) ? (culprit, seen.Count + 1, seen.Sample) : (culprit, 1, sample);
            i = j - 1;
        }
        return [.. counts.Values.OrderByDescending(item => item.Count).Select(item => new ModErrors(item.Mod.Key, item.Mod.Name, item.Count, item.Sample))];
    }

    // The error itself follows the trace: an ERROR line, then often the exception on the next line
    private static string Sample(string[] lines, int from)
    {
        for (var k = from; k < Math.Min(lines.Length, from + 4); k++)
        {
            var line = lines[k].Trim();
            if (line.Contains("Exception", StringComparison.Ordinal) && !line.EndsWith("Exception thrown", StringComparison.Ordinal))
                return Shorten(line);
            if (line.StartsWith("ERROR:", StringComparison.Ordinal) && line.IndexOf("> ", StringComparison.Ordinal) is var at and > 0
                && !line.EndsWith("Exception thrown", StringComparison.Ordinal))
                return Shorten(line[(at + 2)..]);
        }
        return "See console.txt in the profile folder for the full error.";
    }

    private static string Shorten(string text) => text.Length <= 220 ? text : text[..217] + "...";

    [GeneratedRegex(@"^\s*Lua\(\(MOD:(.+?)\)\)\.")]
    private static partial Regex Frame();
}
