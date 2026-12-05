using System.Security.Cryptography;

namespace PzMods;

/// <summary>
/// Brings the player's own game settings into a profile. Only these files are copied: the rest of the Zomboid folder
/// holds saves, which ProfileSaves looks after, and other mods' data, which sandboxed mods have no business reading.
/// </summary>
internal static class GameSettings
{
    private static readonly string[] Files =
    [
        "options.ini", "Lua/keysB42.ini", "Lua/ModOptions.ini", "Lua/layout.ini", "Lua/entityLayout.ini", "Lua/emote.ini",
        "Lua/screenresolution.ini", "Lua/MPOptim_Settings.ini", "Lua/MPOptim_CustomPresets.ini", "Lua/pzo_config.json"
    ];
    private static readonly string[] Folders = ["joypads", "InputBindings", "Sandbox Presets", "PZOE"];

    /// <summary>
    /// Copies what is new or has changed in the normal game since the last launch of this profile. Anything else stays
    /// as the profile left it, so settings changed while playing here are kept.
    /// </summary>
    internal static void Import(string home, string cache, string record)
    {
        var seen = Disk.Read(record, new Dictionary<string, string>());
        var changed = false;
        foreach (var name in Files.Concat(Folders.SelectMany(folder => List(home, folder))))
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
