using Avalonia.Controls;
using Avalonia.Controls.Templates;

namespace PzMods.Desktop;

/// <summary>
/// How each status badge looks. Every status has its own colour and icon so they can be told apart at a glance;
/// Rank puts the ones that stop a mod working first when sorting by status. Glyphs are Segoe MDL2 code points, and
/// KnoxWardIcons.ttf has a matching icon at each one for Linux. Problem marks the ones the summary strip counts.
/// </summary>
internal sealed record StatusLook(int Rank, string Brush, string Glyph, string Tip, bool Problem = false)
{
    private static readonly Dictionary<string, StatusLook> Looks = new()
    {
        ["Scan blocked"] = new(0, "StatusScanBlocked", "", "KnoxWard couldn't scan it, so it won't load. Select it to see why.", true),
        ["Source missing"] = new(1, "StatusSourceMissing", "", "Its files are gone from disk, so it can't load.", true),
        ["Won't load"] = new(2, "StatusWontLoad", "", "You chose not to allow this version, so it won't load."),
        ["Wrong game build"] = new(3, "StatusWrongBuild", "", "Made for a different game build than yours.", true),
        ["Had errors"] = new(4, "StatusHadErrors", "", "Caused errors last time you played this profile.", true),
        ["Conflict"] = new(5, "StatusConflict", "", "Changes the same things as another mod.", true),
        ["Missing dependency"] = new(6, "StatusMissingDep", "", "Needs a mod you don't have.", true),
        ["Needed by"] = new(7, "StatusNeededBy", "", "Off, but a mod that's on needs it.", true),
        ["Needs decision"] = new(8, "StatusNeedsDecision", "", "A new version is waiting for you to allow it.", true),
        ["Virus scan pending"] = new(9, "StatusScanPending", "", "Waiting for a virus scan.", true),
        ["Allowed unscanned"] = new(10, "StatusUnscanned", "", "You allowed it without a virus scan."),
        ["Pinned"] = new(11, "StatusPinned", "", "On, and kept at the version you picked."),
        ["Enabled"] = new(12, "StatusEnabled", "", "On in this profile."),
        ["Allowed"] = new(13, "StatusAllowed", "", "Allowed, but off in this profile."),
        ["Detected"] = new(14, "StatusDetected", "", "Found, but off in this profile."),
    };

    internal static IEnumerable<string> Kinds => Looks.Keys;

    internal static StatusLook Of(string kind) => Looks[kind];

    /// <summary>What a summary chip says for this many mods with the status.</summary>
    internal static string Chip(string kind, int count) => kind switch
    {
        "Scan blocked" => $"{count} blocked",
        "Source missing" => $"{count} with files missing",
        "Wrong game build" => $"{count} for another build",
        "Had errors" => $"{count} had errors",
        "Conflict" => $"{count} conflicting",
        "Missing dependency" => $"{count} missing a dependency",
        "Needed by" => $"{count} needed but off",
        "Needs decision" => count == 1 ? "1 needs a decision" : $"{count} need a decision",
        "Virus scan pending" => $"{count} waiting for a scan",
        _ => $"{count} {kind.ToLowerInvariant()}"
    };

    /// <summary>The name a status goes by in the legend, where there is no count to put in.</summary>
    internal static string Label(string kind) => kind switch
    {
        "Conflict" => "Conflicts with N mods",
        "Needed by" => "Needed by N mods",
        _ => kind
    };
}

/// <summary>A heading between groups in the mod list.</summary>
internal sealed record GroupHeader(string Title, int Count)
{
    public bool IsMod => false;
    public string Text => $"{Title.ToUpperInvariant()}  ({Count})";
}

/// <summary>Mod rows and group headings share the list, each with its own template.</summary>
internal sealed class RowTemplates : IDataTemplate
{
    public IDataTemplate? Mod { get; set; }
    public IDataTemplate? Group { get; set; }

    public Control? Build(object? param) => (param is GroupHeader ? Group : Mod)?.Build(param);

    public bool Match(object? data) => true;
}
