using System.Diagnostics;

namespace PzMods;

public sealed record SaveGame(string Name, string Mode, string Folder, DateTime Played);

/// <summary>
/// A profile either has saves of its own or uses the normal game's. Sharing puts a folder link in the profile, and the
/// profile's own saves wait outside the game's folder until it is turned off.
/// </summary>
public static class ProfileSaves
{
    // Hosted games keep their world in Saves, and their settings and players in the other two
    private static readonly string[] Shared = ["Saves", "Server", "db"];
    private const string Latest = "latestSave.ini";

    /// <summary>The single-player saves of the normal game, last played first.</summary>
    public static IReadOnlyList<SaveGame> Find(string? home = null)
    {
        var root = new DirectoryInfo(Path.Combine(home ?? Discovery.UserZomboid, "Saves"));
        return !root.Exists ? [] : root.EnumerateDirectories().Where(mode => mode.Name != "Multiplayer")
            .SelectMany(mode => mode.EnumerateDirectories().Select(save => new SaveGame(save.Name, mode.Name, save.FullName,
                new[] { save.LastWriteTime, File.GetLastWriteTime(Path.Combine(save.FullName, "players.db")) }.Max())))
            .OrderByDescending(save => save.Played).ToArray();
    }

    /// <summary>How many single-player saves only this profile has.</summary>
    public static int CountOwn(Library library, Profile profile)
    {
        var root = library.ProfileFolder(profile);
        return new[] { Path.Combine(root, "game", "Saves"), Path.Combine(root, "own-saves", "Saves") }.Select(path => new DirectoryInfo(path))
            .Where(folder => folder.Exists && folder.LinkTarget is null).SelectMany(folder => folder.EnumerateDirectories())
            .Where(mode => mode.Name != "Multiplayer").Sum(mode => mode.EnumerateDirectories().Count());
    }

    /// <summary>Makes the profile's folder match its setting. The game must not be running from it.</summary>
    public static void Apply(Library library, Profile profile, string? home = null)
    {
        home ??= Discovery.UserZomboid;
        var root = library.ProfileFolder(profile);
        var cache = Path.Combine(root, "game");
        // The strict sandbox can't reach the normal saves
        var share = profile.ShareSaves == true && !profile.Strict;
        foreach (var name in Shared)
        {
            var folder = new DirectoryInfo(Path.Combine(cache, name));
            var own = Path.Combine(root, "own-saves", name);
            var target = Path.Combine(home, name);
            // Only removes the link, never what it leads to. A second set of saves is only real if it has something in it.
            if (folder.Exists && (folder.LinkTarget is not null ? !share || folder.LinkTarget != target
                    : Directory.Exists(own) && !folder.EnumerateFileSystemInfos().Any()))
            {
                folder.Delete(recursive: false);
                folder.Refresh();
            }
            if (share && folder.LinkTarget is null)
            {
                if (folder.Exists)
                {
                    if (Directory.Exists(own))
                        throw new IOException($"This profile has two sets of its own saves. Merge or move one of them first:\n{folder.FullName}\n{own}");
                    Directory.CreateDirectory(Path.GetDirectoryName(own)!);
                    folder.MoveTo(own);
                }
                Directory.CreateDirectory(cache);
                Directory.CreateDirectory(target);
                Link(Path.Combine(cache, name), target);
            }
            else if (!share && !folder.Exists && Directory.Exists(own))
                Directory.Move(own, folder.FullName);
        }
        if (share)
            CopyLatest(home, cache);
    }

    /// <summary>Copies saves into the profile. One it already has is left alone.</summary>
    public static int Import(Library library, Profile profile, IReadOnlyList<SaveGame> saves, Action<string> progress,
        CancellationToken cancellationToken = default, string? home = null)
    {
        Apply(library, profile, home);
        var cache = Path.Combine(library.ProfileFolder(profile), "game");
        var copied = 0;
        foreach (var save in saves)
        {
            var target = Path.Combine(cache, "Saves", save.Mode, save.Name);
            if (Directory.Exists(target))
                continue;
            progress($"Copying {save.Name}  ({copied + 1} of {saves.Count})");
            // Outside the saves folder, so the game never lists half a save
            var partial = Path.Combine(library.ProfileFolder(profile), "copying-" + Guid.NewGuid().ToString("N"));
            try
            {
                PackageFiles.Copy(save.Folder, partial, cancellationToken);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                Directory.Move(partial, target);
                copied++;
            }
            finally
            {
                if (Directory.Exists(partial))
                    Directory.Delete(partial, true);
            }
        }
        CopyLatest(home ?? Discovery.UserZomboid, cache);
        return copied;
    }

    // What the game's Continue button opens: a name, then a mode
    private static void CopyLatest(string home, string cache)
    {
        var source = Path.Combine(home, Latest);
        var target = Path.Combine(cache, Latest);
        if (!File.Exists(source) || (File.Exists(target) && File.GetLastWriteTimeUtc(target) >= File.GetLastWriteTimeUtc(source)))
            return;
        var lines = File.ReadAllLines(source);
        if (lines.Length >= 2 && Directory.Exists(Path.Combine(cache, "Saves", lines[1].Trim(), lines[0].Trim())))
            File.Copy(source, target, true);
    }

    internal static void Link(string link, string target)
    {
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateSymbolicLink(link, target);
            return;
        }
        // .NET can only make symbolic links, and those need administrator rights. The paths go in as variables so cmd never parses them.
        var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/d /c mklink /J \"%KNOXWARD_LINK%\" \"%KNOXWARD_TARGET%\"")
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        info.Environment["KNOXWARD_LINK"] = link;
        info.Environment["KNOXWARD_TARGET"] = target;
        using var process = Process.Start(info)!;
        var error = process.StandardError.ReadToEndAsync();
        process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0 || new DirectoryInfo(link).LinkTarget is null)
            throw new IOException($"The normal saves could not be linked to this profile. {error.Result.Trim()}");
    }
}
