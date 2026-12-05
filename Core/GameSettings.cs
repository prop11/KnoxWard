using System.Security.Cryptography;

namespace PzMods;

/// <summary>
/// Brings the player's own settings into a profile, along with what mods saved: presets, outfits, character builds.
/// The strict sandbox only gets the listed settings, since its mods have no business reading each other's files.
/// </summary>
internal static class GameSettings
{
    private static readonly string[] Files =
    [
        "options.ini", "Lua/keysB42.ini", "Lua/ModOptions.ini", "Lua/layout.ini", "Lua/entityLayout.ini", "Lua/emote.ini",
        "Lua/screenresolution.ini", "Lua/MPOptim_Settings.ini", "Lua/MPOptim_CustomPresets.ini", "Lua/pzo_config.json"
    ];
    private static readonly string[] Folders = ["joypads", "InputBindings", "Sandbox Presets", "PZOE"];
    private static readonly string[] ModFolders = ["Lua", "mod_storage"];
    private const long LargestModFile = 20_000_000;

    /// <summary>
    /// Copies what is new or has changed in the normal game since the last launch of this profile. Anything else stays
    /// as the profile left it, so settings changed while playing here are kept. A mod's file that was changed here is
    /// never replaced, because it can hold presets made here.
    /// </summary>
    internal static void Import(string home, string cache, string record, bool strict)
    {
        var settings = Files.Concat(Folders.SelectMany(folder => List(home, folder))).ToArray();
        var modFiles = strict ? [] : ModFiles(home).Except(settings, StringComparer.OrdinalIgnoreCase).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var seen = Disk.Read(record, new Dictionary<string, string>());
        var changed = false;
        foreach (var name in settings.Concat(modFiles))
        {
            var source = Path.Combine(home, name);
            if (!File.Exists(source))
                continue;
            try
            {
                var content = File.ReadAllBytes(source);
                var digest = Convert.ToHexStringLower(SHA256.HashData(content));
                var target = Path.Combine(cache, name);
                if (seen.GetValueOrDefault(name) == digest && File.Exists(target))
                    continue;
                if (modFiles.Contains(name) && File.Exists(target) && Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(target))) is var here && here != digest)
                {
                    if (seen.TryGetValue(name, out var brought) && here != brought)
                        continue;
                    // Made by an earlier KnoxWard, which left these files out. The player's real one wins, and this one is kept.
                    if (brought is null)
                        Write(Path.GetDirectoryName(record)!, Path.Combine(Path.GetDirectoryName(record)!, "replaced", name), File.ReadAllBytes(target));
                }
                Write(cache, target, content);
                seen[name] = digest;
                changed = true;
            }
            // The normal game may be open and holding a file; the profile keeps what it has
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        if (changed)
            Disk.Write(record, seen);
    }

    // PZO's own status files belong to one run of the game, and host.ini to the normal game's server
    private static IEnumerable<string> ModFiles(string home) => ModFolders.Select(folder => new DirectoryInfo(Path.Combine(home, folder))).Where(folder => folder.Exists)
        .SelectMany(folder => folder.EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }))
        .Where(file => file.Length <= LargestModFile && file.Name != "host.ini" && !file.Name.StartsWith("pzo_", StringComparison.Ordinal)
            && !file.Extension.Equals(".log", StringComparison.OrdinalIgnoreCase))
        .Select(file => Path.GetRelativePath(home, file.FullName).Replace('\\', '/')).ToArray();

    private static IEnumerable<string> List(string home, string folder)
    {
        var root = Path.Combine(home, folder);
        return Directory.Exists(root) ? Directory.EnumerateFiles(root).Select(path => folder + "/" + Path.GetFileName(path)).ToArray() : [];
    }

    private static void Write(string cache, string target, byte[] content)
    {
        // Sandboxed mods can write in here, so a planted link must not lead this copy out of the profile
        for (var folder = Path.GetDirectoryName(target)!; folder.Length >= cache.Length; folder = Path.GetDirectoryName(folder)!)
            if (Directory.Exists(folder))
                PackageFiles.RejectLink(folder, File.GetAttributes(folder));
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var temporary = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temporary, content);
            File.Move(temporary, target, true);
        }
        finally { File.Delete(temporary); }
    }
}
