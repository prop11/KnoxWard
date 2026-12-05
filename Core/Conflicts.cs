using System.Collections.Concurrent;
using System.Text.RegularExpressions;

namespace PzMods;

public enum ConflictKind { Files, Lua, Script, Incompatible }

/// <summary>
/// Two mods that change the same thing. Winner and Loser are mod keys. Fixable means the load order decides who wins;
/// Decided means KnoxWard had a reason to pick the winner, rather than keeping the player's order.
/// </summary>
public sealed record Conflict(ConflictKind Kind, string Winner, string Loser, string[] Items, string Reason, bool Fixable, bool Decided)
{
    /// <summary>The same whichever mod wins, so marking it as fine survives a reorder.</summary>
    public string Id => $"{Kind}|{(string.CompareOrdinal(Winner, Loser) < 0 ? Winner + "|" + Loser : Loser + "|" + Winner)}";
}

/// <summary>A mod that has to load after another one, and why. Rule means the mods said so themselves.</summary>
public sealed record OrderHint(int After, int Before, string Reason, bool Rule = false);

/// <summary>
/// Finds what enabled mods change in common, the way the game resolves it. A later mod's file replaces an earlier
/// one's at the same path, and Lua runs mod by mod, so for those the order picks the winner. Scripts are read
/// sorted by file path across all mods, so a clash between differently named script files can't be fixed by order.
/// </summary>
public static partial class Conflicts
{
    // Read from every mod's own folder by the game, so the same path in two mods replaces nothing
    private static readonly string[] OwnFolders = ["media/lua/shared/translate/", "media/translate/"];
    private static readonly HashSet<string> OwnFiles = new(["media/sandbox-options.txt", "media/fileguidtable.xml", "media/registries.lua"], StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<(string, string), bool> SameContent = new();
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<ModIndex, string[]> Counted = new();
    // Blocks that change gameplay. Models, entities and UI skins are often shared on purpose and only add noise.
    private static readonly HashSet<string> Gameplay = new(["item", "craftrecipe", "recipe", "fixing", "evolvedrecipe", "vehicle"], StringComparer.OrdinalIgnoreCase);

    internal sealed class Pair
    {
        public List<string> Files { get; } = [];
        public List<string> Lua { get; } = [];
        public bool WrapsFirst, WrapsSecond, ReplacesFirst, ReplacesSecond;
        public List<string> Scripts { get; } = [];
        public string? ScriptWinner;
    }

    internal static Dictionary<(int, int), Pair> Find(Mod[] mods, Func<Mod, ModIndex?> index)
    {
        var pairs = new Dictionary<(int, int), Pair>();
        Pair At(int a, int b) => pairs.TryGetValue((a, b), out var pair) ? pair : pairs[(a, b)] = new();
        // The game loads one mod per ID, so a second copy of the same mod clashes with nothing
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var indexes = mods.Select(mod => seen.Add(mod.ModId) ? index(mod) : null).ToArray();

        var owners = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        for (var i = 0; i < mods.Length; i++)
            foreach (var path in indexes[i] is { } own ? Paths(own) : [])
                (owners.TryGetValue(path, out var list) ? list : owners[path] = []).Add(i);
        foreach (var (path, list) in owners.Where(item => item.Value.Count > 1))
            for (var x = 0; x < list.Count; x++)
                for (var y = x + 1; y < list.Count; y++)
                    if (!Same(indexes[list[x]]!.Files[path], indexes[list[y]]!.Files[path]))
                        At(list[x], list[y]).Files.Add(path);

        // A Lua file replaced by another mod's never runs, so only definitions in different files can clash
        var names = new Dictionary<string, List<(int Mod, LuaDefinition Definition)>>(StringComparer.Ordinal);
        for (var i = 0; i < mods.Length; i++)
            foreach (var definition in indexes[i]?.Lua ?? [])
                (names.TryGetValue(definition.Name, out var list) ? list : names[definition.Name] = []).Add((i, definition));
        foreach (var (name, list) in names.Where(item => item.Value.Select(entry => entry.Mod).Distinct().Count() > 1))
        {
            var byMod = list.GroupBy(entry => entry.Mod).Select(group => (Mod: group.Key, Wraps: group.Any(entry => entry.Definition.Wraps),
                Files: group.Select(entry => entry.Definition.File).ToHashSet())).ToArray();
            for (var x = 0; x < byMod.Length; x++)
                for (var y = x + 1; y < byMod.Length; y++)
                {
                    var (first, second) = byMod[x].Mod < byMod[y].Mod ? (byMod[x], byMod[y]) : (byMod[y], byMod[x]);
                    // Two wraps both run; two copies of the same file are already a file clash
                    if ((first.Wraps && second.Wraps) || first.Files.SetEquals(second.Files))
                        continue;
                    var pair = At(first.Mod, second.Mod);
                    pair.Lua.Add(name);
                    pair.WrapsFirst |= first.Wraps;
                    pair.WrapsSecond |= second.Wraps;
                    pair.ReplacesFirst |= !first.Wraps;
                    pair.ReplacesSecond |= !second.Wraps;
                }
        }

        var blocks = new Dictionary<string, List<(int Mod, string File)>>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < mods.Length; i++)
            foreach (var script in (indexes[i]?.Scripts ?? []).Where(script => Gameplay.Contains(script.Id[..script.Id.IndexOf(' ')])))
                (blocks.TryGetValue(script.Id, out var list) ? list : blocks[script.Id] = []).Add((i, script.File));
        foreach (var (id, list) in blocks.Where(item => item.Value.Select(entry => entry.Mod).Distinct().Count() > 1))
            for (var x = 0; x < list.Count; x++)
                for (var y = x + 1; y < list.Count; y++)
                {
                    // A mod that needs another one changes its items on purpose
                    if (list[x].Mod == list[y].Mod || list[x].File == list[y].File || Needs(mods[list[x].Mod], mods[list[y].Mod]) || Needs(mods[list[y].Mod], mods[list[x].Mod]))
                        continue;
                    var (first, second) = list[x].Mod < list[y].Mod ? (list[x], list[y]) : (list[y], list[x]);
                    var pair = At(first.Mod, second.Mod);
                    pair.Scripts.Add(id);
                    pair.ScriptWinner ??= mods[ScriptOrder(first.File, second.File) > 0 ? first.Mod : second.Mod].Key;
                }
        return pairs;
    }

    /// <summary>Which mod of a clashing pair should load later, when there is a good reason to say. Patches go after what they patch.</summary>
    internal static OrderHint? Hint(Mod[] mods, Func<Mod, ModIndex?> index, int a, int b, Pair pair)
    {
        if (pair.Lua.Count != 0 && pair.WrapsFirst != pair.WrapsSecond && (pair.WrapsFirst ? pair.ReplacesSecond : pair.ReplacesFirst))
        {
            var (wrapper, other) = pair.WrapsFirst ? (a, b) : (b, a);
            return new(wrapper, other, $"{mods[wrapper].Name} builds on {Shorten(pair.Lua)} instead of replacing it, so it goes after {mods[other].Name} to keep both");
        }
        if (Named(mods[a], mods[b]) != Named(mods[b], mods[a]))
        {
            var (patch, other) = Named(mods[a], mods[b]) ? (a, b) : (b, a);
            return new(patch, other, $"{mods[patch].Name} looks like a patch for {mods[other].Name}");
        }
        if (pair.Files.Count != 0 && index(mods[a]) is { } first && index(mods[b]) is { } second)
        {
            double share(ModIndex mod) => (double)pair.Files.Count / Math.Max(1, Paths(mod).Length);
            var (shareA, shareB) = (share(first), share(second));
            if (shareA >= 0.3 && shareA >= 3 * shareB)
                return new(a, b, $"{mods[a].Name} replaces {Count(pair.Files.Count, "file")} of {mods[b].Name}, so it's an add-on for it");
            if (shareB >= 0.3 && shareB >= 3 * shareA)
                return new(b, a, $"{mods[b].Name} replaces {Count(pair.Files.Count, "file")} of {mods[a].Name}, so it's an add-on for it");
        }
        return null;
    }

    /// <summary>
    /// Every clash among the mods, with who wins in this order. A reason the order goes against says what Autosort
    /// would change.
    /// </summary>
    internal static List<Conflict> Describe(Mod[] mods, Dictionary<(int, int), Pair> pairs, IReadOnlyList<string> order, IReadOnlyList<OrderHint> reasons, ISet<string>? ignored = null)
    {
        var result = Raw(mods, pairs, order, reasons);
        var rank = order.Select((key, i) => (key, i)).ToDictionary(item => item.key, item => item.i);
        // What the player marked as fine counts as sorted out
        return [.. result.Select(conflict => ignored?.Contains(conflict.Id) == true && !conflict.Decided ? conflict with { Decided = true, Reason = conflict.Reason + " You marked this as fine." } : conflict)
            .OrderBy(conflict => conflict.Decided).ThenBy(conflict => conflict.Fixable).ThenBy(conflict => rank.GetValueOrDefault(conflict.Loser))];
    }

    private static List<Conflict> Raw(Mod[] mods, Dictionary<(int, int), Pair> pairs, IReadOnlyList<string> order, IReadOnlyList<OrderHint> reasons)
    {
        var place = order.Select((key, i) => (key, i)).ToDictionary(item => item.key, item => item.i);
        var result = new List<Conflict>();
        foreach (var ((a, b), pair) in pairs)
        {
            var (early, late) = place[mods[a].Key] < place[mods[b].Key] ? (a, b) : (b, a);
            var hint = reasons.FirstOrDefault(item => (item.After, item.Before) == (late, early) || (item.After, item.Before) == (early, late));
            var why = hint is null ? null : hint.After == late ? hint.Reason + "." : $"Autosort would change this: {hint.Reason}.";
            var kept = $"No clear patch here, so your order stays and {mods[late].Name} wins. Drag to change it.";
            if (pair.Files.Count != 0)
                result.Add(new(ConflictKind.Files, mods[late].Key, mods[early].Key, [.. pair.Files.Order()],
                    $"{mods[late].Name} replaces {Count(pair.Files.Count, "file")} of {mods[early].Name}. " + (why ?? kept), true, hint?.After == late));
            if (pair.Lua.Count != 0)
                result.Add(new(ConflictKind.Lua, mods[late].Key, mods[early].Key, [.. pair.Lua.Order()],
                    $"{mods[late].Name} and {mods[early].Name} both change {Shorten(pair.Lua)} in Lua, and the one that loads later wins. " + (why ?? kept), true, hint?.After == late));
            if (pair.Scripts.Count != 0)
            {
                var winner = pair.ScriptWinner!;
                var loser = winner == mods[a].Key ? mods[b] : mods[a];
                var name = mods[place[winner]].Name;
                result.Add(new(ConflictKind.Script, winner, loser.Key, [.. pair.Scripts.Order()],
                    $"{name} and {loser.Name} both define {Shorten(pair.Scripts)}. The game reads script files by name, not load order, so {name}'s values win where they differ whatever the order.",
                    false, false));
            }
        }
        var told = new HashSet<(string, string)>();
        bool Once(Mod one, Mod two) => told.Add(string.CompareOrdinal(one.Key, two.Key) < 0 ? (one.Key, two.Key) : (two.Key, one.Key));
        for (var i = 0; i < mods.Length; i++)
            foreach (var id in mods[i].Incompatible ?? [])
                if (mods.FirstOrDefault(mod => mod.ModId.Equals(id, StringComparison.OrdinalIgnoreCase)) is { } other && other.Key != mods[i].Key && Once(mods[i], other))
                    result.Add(new(ConflictKind.Incompatible, other.Key, mods[i].Key, [],
                        $"{mods[i].Name} says it doesn't work with {other.Name}. Load order can't fix that: turn one of them off.", false, false));
        foreach (var ((a, b), pair) in pairs)
            if (Versions(mods[a], mods[b], pair) && Once(mods[a], mods[b]))
            {
                var (early, late) = place[mods[a].Key] < place[mods[b].Key] ? (a, b) : (b, a);
                result.Add(new(ConflictKind.Incompatible, mods[late].Key, mods[early].Key, [.. pair.Files.Concat(pair.Lua).Concat(pair.Scripts).Order()],
                    $"{mods[a].Name} and {mods[b].Name} come from the same Workshop item and change the same things, so they may be two versions of one mod. If its Workshop page says to pick one, keep only that one on.",
                    false, false));
            }
        // The game loads one mod per ID, the first in the list
        foreach (var copies in mods.GroupBy(mod => mod.ModId, StringComparer.OrdinalIgnoreCase).Where(group => group.Count() > 1))
        {
            var (kept, extra) = (copies.First(), copies.Skip(1).ToArray());
            foreach (var other in extra)
                result.Add(new(ConflictKind.Incompatible, kept.Key, other.Key, [],
                    $"{kept.Name} is enabled twice ({kept.Origin} and {other.Origin}). The game only loads the first one in the list, so turn the other off.", false, false));
        }
        return result;
    }

    /// <summary>Whether two mods look like versions of one mod, such as an original and an extended edition, so only one should be on.</summary>
    public static bool LookLikeVersions(Mod a, Mod b, Func<Mod, ModIndex?> index) =>
        a.WorkshopId is not null && a.WorkshopId == b.WorkshopId && Find([a, b], index).GetValueOrDefault((0, 1)) is { } pair && Versions(a, b, pair);

    // Authors often ship an original and an extended version in one Workshop item without saying they clash.
    // There a name that contains the other's means another version; only a word like addon or patch means an add-on.
    private static bool Versions(Mod a, Mod b, Pair pair) => a.WorkshopId is { } item && item == b.WorkshopId && !a.ModId.Equals(b.ModId, StringComparison.OrdinalIgnoreCase)
        && !Needs(a, b) && !Needs(b, a) && !PatchWord().IsMatch(a.Name.ToLowerInvariant()) && !PatchWord().IsMatch(b.Name.ToLowerInvariant())
        && pair.Files.Count + pair.Lua.Count + pair.Scripts.Count >= 2;

    private static string[] Paths(ModIndex index) => Counted.GetValue(index, own => [.. own.Files.Keys.Where(Counts)]);

    private static bool Counts(string path) => !OwnFiles.Contains(path) && !OwnFolders.Any(path.StartsWith)
        && !Path.GetFileName(path).StartsWith("placeholder", StringComparison.Ordinal);

    private static bool Needs(Mod mod, Mod other) => mod.Requires.Concat(mod.LoadAfter ?? []).Contains(other.ModId, StringComparer.OrdinalIgnoreCase)
        || (other.LoadBefore ?? []).Contains(mod.ModId, StringComparer.OrdinalIgnoreCase);

    // Mods often ship the same small file as another, unchanged, which replaces nothing. Same-size images are
    // nearly always different pictures, and comparing big files would make the first sort slow.
    private static bool Same(IndexedFile a, IndexedFile b)
    {
        if (a.Size != b.Size || a.Size > 64 << 10 || a.Path.EndsWith(".png", StringComparison.OrdinalIgnoreCase) || a.Path.EndsWith(".dds", StringComparison.OrdinalIgnoreCase))
            return false;
        return SameContent.GetOrAdd((a.Path, b.Path), _ =>
        {
            try { return File.ReadAllBytes(a.Path).AsSpan().SequenceEqual(File.ReadAllBytes(b.Path)); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
        });
    }

    // As the game sorts script files: templates first, then by path
    private static int ScriptOrder(string a, string b)
    {
        var (templateA, templateB) = (Path.GetFileName(a).StartsWith("template_", StringComparison.Ordinal), Path.GetFileName(b).StartsWith("template_", StringComparison.Ordinal));
        return templateA != templateB ? (templateA ? -1 : 1) : string.CompareOrdinal(a, b);
    }

    /// <summary>A patch says so in its name, or names the mod it is for.</summary>
    private static bool Named(Mod patch, Mod other)
    {
        var name = patch.Name.ToLowerInvariant();
        var target = other.Name.ToLowerInvariant();
        if (target.Length >= 4 && name.Length > target.Length && name.Contains(target, StringComparison.Ordinal))
            return true;
        if (other.ModId.Length >= 4 && Words().Split(name).Contains(other.ModId.ToLowerInvariant()))
            return true;
        return PatchWord().IsMatch(name) && !PatchWord().IsMatch(target);
    }

    private static string Count(int count, string what) => count == 1 ? $"1 {what}" : $"{count} {what}s";

    private static string Shorten(IReadOnlyCollection<string> items) => items.Count switch
    {
        1 => items.First(),
        2 => string.Join(" and ", items.Order()),
        _ => $"{items.Order().First()} and {items.Count - 1} more"
    };

    [GeneratedRegex(@"\b(patch|patches|compat|compatibility|fix|fixes|tweak|tweaks|addon|add-on|integration|bridge)\b")]
    private static partial Regex PatchWord();
    [GeneratedRegex(@"[^a-z0-9_]+")]
    private static partial Regex Words();
}
