using System.Text.RegularExpressions;

namespace PzMods;

/// <summary>What a mod adds, as far as its place in the load order goes.</summary>
public enum ModRole { Other, World, Translation }

/// <summary>
/// The order the enabled mods load in. When two mods change the same thing, the later one wins. The game always loads
/// what a mod requires before it, so every order here does too.
/// </summary>
public static partial class LoadOrder
{
    /// <summary>The player's order, with newly enabled mods at the end.</summary>
    public static IReadOnlyList<LibraryEntry> Current(Library library, Profile profile) => profile.Order.Where(profile.Enabled.ContainsKey)
        .Concat(profile.Enabled.Keys).Distinct().Select(key => library.State.Entries.GetValueOrDefault(key)).OfType<LibraryEntry>()
        .Where(entry => entry.Mod.Package).ToArray();

    /// <summary>Puts a mod in front of another, or last. Returns false if the mods needing each other led to a different place.</summary>
    public static bool Move(Library library, Profile profile, string key, string? before)
    {
        var order = Current(library, profile).Select(entry => entry.Mod.Key).ToList();
        if (key == before || !order.Remove(key))
            return true;
        var place = before is null ? -1 : order.IndexOf(before);
        order.Insert(place < 0 ? order.Count : place, key);
        var settled = Settle(order.Select(item => library.State.Entries[item].Mod).ToArray());
        profile.Order = [.. settled.Select(mod => mod.Key)];
        library.Save();
        return settled.Select(mod => mod.Key).SequenceEqual(order);
    }

    /// <summary>
    /// Frameworks first, then maps and tiles, other mods, mods that change those, and translations last. Within a group
    /// the player's order stays. The rules mods set themselves come before all of that.
    /// </summary>
    public static bool Sort(Library library, Profile profile)
    {
        var mods = Current(library, profile).Select(entry => entry.Mod).ToArray();
        var place = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < mods.Length; i++)
            place.TryAdd(mods[i].ModId, i);
        var first = mods.Select(_ => new HashSet<int>()).ToArray();
        for (var i = 0; i < mods.Length; i++)
        {
            foreach (var id in mods[i].Requires.Concat(mods[i].LoadAfter ?? []))
                if (place.TryGetValue(id, out var other) && other != i)
                    first[i].Add(other);
            foreach (var id in mods[i].LoadBefore ?? [])
                if (place.TryGetValue(id, out var other) && other != i)
                    first[other].Add(i);
        }

        // Whatever has to load before a mod belongs at least as early as that mod
        var groups = Groups(library, mods);
        for (var changed = true; changed;)
        {
            changed = false;
            for (var i = 0; i < mods.Length; i++)
                foreach (var other in first[i].Where(other => groups[other] > groups[i]))
                {
                    groups[other] = groups[i];
                    changed = true;
                }
        }

        var left = Enumerable.Range(0, mods.Length).OrderBy(i => groups[i]).ToList();
        var sorted = new List<Mod>();
        while (left.Count != 0)
        {
            var next = left.FindIndex(i => !first[i].Overlaps(left));
            // Mods that each want to be first can't all be
            next = Math.Max(next, 0);
            sorted.Add(mods[left[next]]);
            left.RemoveAt(next);
        }
        var order = Settle(sorted).Select(mod => mod.Key).ToList();
        var moved = !order.SequenceEqual(mods.Select(mod => mod.Key));
        profile.Order = order;
        library.Save();
        return moved;
    }

    private static int[] Groups(Library library, Mod[] mods)
    {
        // Needed by a mod from somewhere else, not just by its own extras
        var installed = library.State.Entries.Values.Where(entry => !entry.Missing).Select(entry => entry.Mod).ToArray();
        var frameworks = mods.Where(mod => installed.Any(other => other.Requires.Contains(mod.ModId, StringComparer.OrdinalIgnoreCase)
            && (other.WorkshopId is null || other.WorkshopId != mod.WorkshopId))).Select(mod => mod.ModId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return mods.Select(mod => mod.Role == ModRole.Translation ? 4 : frameworks.Contains(mod.ModId) ? 0 : mod.Role == ModRole.World ? 1
            : mod.Requires.Any(id => !frameworks.Contains(id)) ? 3 : 2).ToArray();
    }

    // As the game does it: what a mod requires moves to just before it
    private static List<Mod> Settle(IReadOnlyList<Mod> mods)
    {
        var byId = mods.DistinctBy(mod => mod.ModId, StringComparer.OrdinalIgnoreCase).ToDictionary(mod => mod.ModId, StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<Mod>();
        foreach (var mod in mods)
            Add(mod);
        return result;

        void Add(Mod mod)
        {
            if (!seen.Add(mod.Key))
                return;
            foreach (var id in mod.Requires)
                if (byId.TryGetValue(id, out var needed))
                    Add(needed);
            result.Add(mod);
        }
    }

    /// <summary>The mods that are on in the normal game, by ID and in its load order.</summary>
    public static IReadOnlyList<string> NormalGame(string? home = null)
    {
        var file = Path.Combine(home ?? Discovery.UserZomboid, "mods", "default.txt");
        return File.Exists(file) ? ModLine().Matches(File.ReadAllText(file)).Select(match => match.Groups[2].Value.TrimStart('\\')).Distinct(StringComparer.OrdinalIgnoreCase).ToArray() : [];
    }

    /// <summary>Gives the profile the normal game's mods and load order. Returns how many it has now, and how many could not come along.</summary>
    public static (int Added, int LeftOut) UseNormalGame(Library library, Profile profile, string? home = null)
    {
        var ids = NormalGame(home);
        var available = library.State.Entries.Values.Where(entry => !entry.Missing && entry.Mod.Package).OrderByDescending(entry => entry.Mod.WorkshopId is not null)
            .DistinctBy(entry => entry.Mod.ModId, StringComparer.OrdinalIgnoreCase).ToDictionary(entry => entry.Mod.ModId, StringComparer.OrdinalIgnoreCase);
        var entries = ids.Select(id => available.GetValueOrDefault(id)).OfType<LibraryEntry>().ToArray();
        profile.Enabled.Clear();
        library.EnableAll(profile, entries);
        profile.Order = [.. Settle(entries.Select(entry => entry.Mod).Where(mod => profile.Enabled.ContainsKey(mod.Key)).ToArray()).Select(mod => mod.Key)];
        library.Save();
        return (profile.Enabled.Count, ids.Count - profile.Enabled.Count);
    }

    /// <summary>
    /// A save keeps its own mod list and the game loads that one, so the order has to reach it. Which mods it uses stays
    /// as it is. Saves shared with the normal game are left alone.
    /// </summary>
    internal static void ApplyToSaves(Profile profile, string cache, IEnumerable<string> order)
    {
        var saves = new DirectoryInfo(Path.Combine(cache, "Saves"));
        if (profile.Order.Count == 0 || !saves.Exists || saves.LinkTarget is not null)
            return;
        var rank = order.Distinct(StringComparer.OrdinalIgnoreCase).Select((id, place) => (id, place)).ToDictionary(item => item.id, item => item.place, StringComparer.OrdinalIgnoreCase);
        foreach (var file in saves.EnumerateDirectories().Where(mode => mode.Name != "Multiplayer")
            .SelectMany(mode => mode.EnumerateDirectories()).Select(save => Path.Combine(save.FullName, "mods.txt")).Where(File.Exists))
        {
            var text = File.ReadAllText(file);
            var sorted = new Queue<string>(ModLine().Matches(text).Select(match => match.Groups[2].Value).Where(rank.ContainsKey).OrderBy(id => rank[id]));
            var changed = ModLine().Replace(text, match => rank.ContainsKey(match.Groups[2].Value) ? match.Groups[1].Value + sorted.Dequeue() : match.Value);
            if (changed != text)
                Disk.WriteText(file, changed);
        }
    }

    /// <summary>The save the game's Continue button opens, and which of these mods it doesn't use.</summary>
    public static (string Name, string File, string[] Missing)? LastSave(string cache, IEnumerable<Mod> mods)
    {
        var latest = Path.Combine(cache, "latestSave.ini");
        if (!File.Exists(latest) || File.ReadAllLines(latest) is not [var name, var mode, ..])
            return null;
        var file = Path.Combine(cache, "Saves", mode.Trim(), name.Trim(), "mods.txt");
        if (!File.Exists(file))
            return null;
        var used = ModLine().Matches(File.ReadAllText(file)).Select(match => match.Groups[2].Value.TrimStart('\\')).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return (name.Trim(), file, [.. mods.Where(mod => mod.Package && !used.Contains(mod.ModId)).Select(mod => mod.ModId)]);
    }

    /// <summary>Turns mods on in a save. None are ever taken out, since that can delete what they added to the world.</summary>
    public static void AddToSave(Profile profile, string cache, string file, IEnumerable<string> ids, IEnumerable<string> order)
    {
        var text = File.ReadAllText(file);
        var block = ModsBlock().Match(text);
        if (!block.Success)
            throw new IOException($"The save's mod list could not be read.\n{file}");
        var end = block.Index + block.Length;
        Disk.WriteText(file, text[..end] + string.Concat(ids.Select(id => $"    mod = {id},\n")) + text[end..]);
        ApplyToSaves(profile, cache, order);
    }

    // Everything in the mods list up to its closing bracket
    [GeneratedRegex(@"(?m)^mods\s*\{[^}]*?(?=^\s*\})")]
    private static partial Regex ModsBlock();
    [GeneratedRegex(@"(?m)^(\s*mod\s*=\s*)([^,\r\n]*[^,\s])")]
    private static partial Regex ModLine();
}
