using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace PzMods;

public sealed record LaunchPlan(string Installation, string Image, string Cache, string Code, string Executable,
    IReadOnlyList<string> Arguments, bool Internet, string ProfileId, bool Strict = true);

public static partial class GameLaunch
{
    /// <summary>
    /// Normally the game runs from its own folder with Steam on. A strict profile gets a private copy of the game for the Windows sandbox.
    /// </summary>
    public static LaunchPlan Prepare(Library library, Profile profile, IEnumerable<Revision> versions, string? home = null, string? guard = null)
    {
        var installation = library.State.Game ?? throw new InvalidOperationException("Choose a Project Zomboid installation first.");
        var jar = Path.Combine(installation, "projectzomboid.jar");
        var java = Discovery.Java;
        if (!File.Exists(jar) || !File.Exists(Path.Combine(installation, java)))
            throw new InvalidDataException("The selected game is missing its game JAR or bundled Java.");

        var revisions = versions.ToArray();
        var buddy = revisions.SingleOrDefault(version => version.Mod.ModId.Equals(Discovery.BuddyId, StringComparison.OrdinalIgnoreCase));
        CheckBuddyCompatibility(buddy, revisions, library);
        if (revisions.Count(version => Discovery.IsOptimiserEngine(version.Mod)) > 1)
            throw new InvalidDataException("This profile has two copies of the Project Zomboid Optimiser engine. Enable just one.");
        var file = new FileInfo(jar);
        var fingerprint = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{jar}|{file.Length}|{file.LastWriteTimeUtc.Ticks}")))[..24];
        var image = profile.Strict ? Path.Combine(library.Root, "game-images", fingerprint) : installation;
        var root = library.ProfileFolder(profile);
        var cache = Path.Combine(root, "game");
        ProfileSaves.Apply(library, profile, home);
        GameSettings.Import(home ?? Discovery.UserZomboid, cache, Path.Combine(root, "imported-settings.json"), profile.Strict);
        var buddyFolder = Path.Combine(cache, "zombiebuddy");
        WriteBuddyRules(library, buddyFolder);
        if (revisions.Any(revision => Discovery.IsOptimiserEngine(revision.Mod)))
            WriteOptimiserRules(library, Path.Combine(cache, "Lua", "pzo_config.json"));
        var shared = Path.Combine(cache, "knoxward");
        Disk.WriteText(Path.Combine(shared, "mods.txt"), string.Concat(revisions.SelectMany(revision =>
            library.JarHashes(revision).Select(hash => $"{hash}\t{revision.Mod.Name}\n"))));

        File.Delete(CloseRequest(cache));
        RemoveOldCode(Path.Combine(root, "code"));
        var code = Path.Combine(root, "code", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(code);
        var agents = new List<string>();
        var libraries = new List<string>();
        string? optimiser = null;
        StageMods(library, profile, revisions, cache, Path.Combine(root, "staged-mods.json"));
        ShowLocalMods(library, profile, revisions, Path.Combine(cache, "mods"));
        foreach (var revision in revisions)
        {
            var mod = revision.Mod;
            if (buddy == revision)
            {
                var path = Path.Combine(code, "ZombieBuddy.jar");
                File.Copy(Path.Combine(library.Snapshot(revision), "libs", "ZombieBuddy.jar"), path);
                agents.Insert(0, $"{path}=prop_prefix=pzmanager.zb,policy=deny-new");
            }
            if (mod.Package)
                continue;
            var folder = Path.Combine(code, revision.Digest);
            PackageFiles.Copy(library.Snapshot(revision), folder);
            if (PackageFiles.Digest(folder) != revision.Digest)
                throw new InvalidDataException($"{mod.Name} changed while it was staged.");
            var archive = Path.Combine(folder, Path.GetFileName(mod.Source));
            if (Discovery.IsOptimiserEngine(mod))
                optimiser = archive;
            else if (mod.Kind == ModKind.Agent)
                agents.Add(archive);
            else
                libraries.Add(archive);
        }
        RejectOverrides(jar, optimiser is null ? libraries : [.. libraries, optimiser]);

        // First, so it sees everything the other agents do
        guard ??= Path.Combine(AppContext.BaseDirectory, "guard");
        if (File.Exists(Path.Combine(guard, "KnoxWardGuard.jar")))
        {
            foreach (var name in new[] { "KnoxWardGuard.jar", "KnoxWardBoot.jar" })
                File.Copy(Path.Combine(guard, name), Path.Combine(code, name));
            agents.Insert(0, $"{Path.Combine(code, "KnoxWardGuard.jar")}={shared}");
        }

        // On Windows PZO loads its own agent
        if (optimiser is not null && !OperatingSystem.IsWindows())
            agents.Add(optimiser);

        var defaultFile = Path.Combine(cache, "mods", "default.txt");
        var existing = File.Exists(defaultFile) ? File.ReadAllText(defaultFile) : "";
        var maps = MapsBlock().Match(existing);
        var active = string.Concat(revisions.Where(revision => revision.Mod.Package).Select(revision => $"    mod = {revision.Mod.ModId},\n"));
        Disk.WriteText(defaultFile, $"VERSION = 1,\n\nmods\n{{\n{active}}}\n\nmaps\n{{{(maps.Success ? maps.Groups[1].Value : "\n")}}}\n");
        LoadOrder.ApplyToSaves(profile, cache, revisions.Where(revision => revision.Mod.Package).Select(revision => revision.Mod.ModId));
        Disk.WriteText(Path.Combine(cache, "mods", "reset-mods-42_00.txt"), "KnoxWard configured the initial Build 42 mod list.\n");

        // PZO starts the game from its own main class and loads its agent from there, as in a normal install
        string[] classPath = [.. optimiser is null ? [] : new[] { optimiser }, Path.Combine(image, "projectzomboid.jar"), .. libraries];
        var main = optimiser is null ? "zombie.gameStates.MainScreenState" : "com.pzoptimizer.PZOEntrypoint";
        foreach (var path in classPath.Append(image).Append(cache).Append(code))
            if (path.IndexOfAny([Path.PathSeparator, '=']) >= 0)
                throw new InvalidDataException($"Paths used by the Java launcher cannot contain '{Path.PathSeparator}' or '=': {path}");
        var natives = new[] { "win64", "linux64", "natives" }.Select(name => Path.Combine(image, name)).Append(image);
        string[] args = ["-Xmx4g", .. JvmTuning(installation), .. optimiser is null ? [] : new[] { "-XX:+EnableDynamicAgentLoading", "-Dpzo.managed=true" },
            $"-Dzomboid.steam={(profile.Strict ? 0 : 1)}", "-Dzomboid.znetlog=1", "--enable-native-access=ALL-UNNAMED",
            "--add-exports=java.base/jdk.internal.misc=ALL-UNNAMED", $"-Djava.library.path={string.Join(Path.PathSeparator, natives)}",
            .. profile.Strict ? new[] { $"-Duser.home={cache}" } : [], $"-Dpzmanager.zb.config_dir={buddyFolder}",
            .. agents.Select(agent => "-javaagent:" + agent), "-cp", string.Join(Path.PathSeparator, classPath), main, $"-cachedir={cache}",
            // Without Steam the game only looks for mods in its mods folder
            .. profile.Strict ? new[] { "-modfolders", "mods", "-nosteam" } : []];
        return new(installation, image, cache, code, Path.Combine(image, java), args, profile.Internet, profile.Id, profile.Strict);
    }

    /// <summary>Asks the game to quit the way its own menu does, which saves first.</summary>
    public static void RequestClose(LaunchPlan plan) => Disk.WriteText(CloseRequest(plan.Cache), "");

    private static string CloseRequest(string cache) => Path.Combine(cache, "knoxward", "close");

    public static Process Start(LaunchPlan plan)
    {
        if (plan.Strict)
            return OperatingSystem.IsWindows() ? Sandbox.Start(plan)
                : throw new InvalidOperationException("The strict sandbox needs Windows. Turn it off in Settings for this profile.");
        if (Process.GetProcessesByName(OperatingSystem.IsMacOS() ? "steam_osx" : "steam").Length == 0)
            throw new InvalidOperationException("Steam isn't running. Start Steam, then press Play again.");
        var info = new ProcessStartInfo(plan.Executable) { UseShellExecute = false, WorkingDirectory = plan.Image };
        foreach (var argument in plan.Arguments)
            info.ArgumentList.Add(argument);
        info.Environment["SteamAppId"] = info.Environment["SteamGameId"] = Discovery.AppId;
        if (OperatingSystem.IsLinux())
        {
            // As in the game's own start script
            var native = new[] { "linux64", "natives", ".", Path.Combine("jre64", "lib") }.Select(name => Path.GetFullPath(Path.Combine(plan.Image, name)));
            info.Environment["LD_LIBRARY_PATH"] = string.Join(':', [.. native, .. Existing("LD_LIBRARY_PATH")]);
            // On Wayland a borderless window can't cover the taskbar, so the game uses X11, which Wayland desktops also run
            if (Existing("DISPLAY").Length != 0)
                info.Environment["XDG_SESSION_TYPE"] = "x11";
            info.Environment["LD_PRELOAD"] = string.Join(':', [.. Existing("LD_PRELOAD"), "libjsig.so"]);
        }
        foreach (var name in new[] { "_JAVA_OPTIONS", "JAVA_TOOL_OPTIONS", "JDK_JAVA_OPTIONS" })
            info.Environment.Remove(name);
        return Process.Start(info) ?? throw new IOException("Project Zomboid could not be started.");

        static string[] Existing(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? [value] : [];
    }

    /// <summary>
    /// With Steam on, the game reads Workshop mods from Steam's own folder, so only local mods and pinned versions are copied.
    /// The record keeps KnoxWard from deleting anything it didn't put there.
    /// </summary>
    private static void StageMods(Library library, Profile profile, Revision[] revisions, string cache, string record)
    {
        foreach (var former in Disk.Read(record, Array.Empty<string>()))
            if (Directory.Exists(Path.Combine(cache, former)))
                Directory.Delete(Path.Combine(cache, former), true);
        var copies = revisions.Where(revision => revision.Mod.Package
            && (profile.Strict || revision.Mod.WorkshopId is null || profile.Enabled.GetValueOrDefault(revision.Mod.Key) is not null)).ToArray();
        var parent = profile.Strict ? "mods" : "Workshop";
        var folders = copies.Select(revision => Path.Combine(parent, profile.Strict ? Folder(revision.Mod) : Item(revision.Mod))).Distinct().ToArray();
        Directory.CreateDirectory(Path.Combine(cache, parent));
        PackageFiles.RejectLink(Path.Combine(cache, parent), File.GetAttributes(Path.Combine(cache, parent)));
        if (folders.FirstOrDefault(folder => Directory.Exists(Path.Combine(cache, folder))) is { } taken)
            throw new InvalidDataException($"This profile already has a folder KnoxWard needs: {Path.Combine(cache, taken)}");
        Disk.Write(record, folders);
        foreach (var revision in copies)
        {
            var mod = revision.Mod;
            if (mod.WorkshopId is not null && !Discovery.IsItem(mod.WorkshopId))
                throw new InvalidDataException($"Invalid Workshop ID for {mod.Name}.");
            var target = profile.Strict ? Path.Combine(cache, parent, Folder(mod))
                : Path.Combine(cache, parent, Item(mod), "Contents", "mods", Folder(mod));
            PackageFiles.Copy(library.Files(revision), target);
            if (!revision.InPlace && PackageFiles.Digest(target) != revision.Digest)
                throw new InvalidDataException($"{mod.Name} changed while it was staged.");
            if (!profile.Strict && mod.WorkshopId is not null)
                Disk.WriteText(Path.Combine(cache, parent, Item(mod), "workshop.txt"), $"version=1\nid={mod.WorkshopId}\n");
        }

        static string Item(Mod mod) => "knoxward-" + (mod.WorkshopId ?? "local");
        // Some mods look for their own files by mod ID, so the folder keeps it
        static string Folder(Mod mod) => FolderName().IsMatch(mod.ModId) ? mod.ModId
            : Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(mod.Key)))[..24];
    }

    // ZombieBuddy loads the Java files listed here and refuses every other one, including what a server adds
    private static void WriteBuddyRules(Library library, string folder)
    {
        var config = Path.Combine(folder, "config.json");
        var current = File.Exists(config) ? JsonNode.Parse(File.ReadAllText(config)) as JsonObject : null;
        current ??= new JsonObject();
        current.Remove("preload_mods");
        current.Remove("trusted_authors");
        Disk.WriteText(config, current.ToJsonString());

        var mods = new JsonArray();
        var allowed = library.State.Entries.Values.SelectMany(entry => entry.Revisions.Values)
            .Where(revision => revision.Mod.Package && revision.Decision == VersionDecision.Approved);
        foreach (var revision in allowed)
            foreach (var hash in library.JarHashes(revision))
            {
                var row = new JsonObject { ["id"] = revision.Mod.ModId, ["jar_hash"] = hash, ["decision"] = true };
                if (long.TryParse(revision.Mod.WorkshopId, out var item))
                    row["workshop_id"] = item;
                mods.Add((JsonNode)row);
            }
        Disk.WriteText(Path.Combine(folder, "mod_approvals.json"), new JsonObject { ["formatVersion"] = 2, ["mods"] = mods }.ToJsonString());
    }

    /// <summary>PZO loads some mods' Java itself and asks about each file. It gets the answers given here, so it neither asks again nor goes by older ones.</summary>
    private static void WriteOptimiserRules(Library library, string file)
    {
        JsonObject settings;
        try { settings = File.Exists(file) ? JsonNode.Parse(File.ReadAllText(file)) as JsonObject ?? [] : []; }
        catch (JsonException) { settings = []; }
        var allowed = Hashes(VersionDecision.Approved);
        settings["approved_java_mods"] = string.Join(',', allowed);
        settings["blocked_java_mods"] = string.Join(',', Hashes(VersionDecision.Denied).Except(allowed));
        Disk.WriteText(file, settings.ToJsonString(new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));

        string[] Hashes(VersionDecision decision) => library.State.Entries.Values.SelectMany(entry => entry.Revisions.Values)
            .Where(revision => revision.Mod.Package && revision.Decision == decision).SelectMany(library.JarHashes).Distinct().ToArray();
    }

    /// <summary>
    /// When a save loads, the game takes every mod it can't find out of the save's list for good. The player's local mods
    /// are only in the normal game's folder, so the ones this profile doesn't use are linked to stay findable. They're last
    /// in line, so they never replace a mod that is in use.
    /// </summary>
    private static void ShowLocalMods(Library library, Profile profile, Revision[] revisions, string folder)
    {
        RemoveLinks(folder);
        Directory.CreateDirectory(folder);
        if (profile.Strict)
            return;
        var known = revisions.Select(revision => revision.Mod.ModId).Concat(library.State.Entries.Values.Where(entry => entry.Mod.WorkshopId is not null && !entry.Missing)
            .Select(entry => entry.Mod.ModId)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in library.State.Entries.Values.Where(entry => entry.Mod.Package && entry.Mod.WorkshopId is null && Directory.Exists(entry.Mod.Source)))
        {
            var link = Path.Combine(folder, "local-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(entry.Mod.Key)))[..16]);
            if (known.Add(entry.Mod.ModId))
                ProfileSaves.Link(link, entry.Mod.Source);
        }
    }

    /// <summary>Takes out the links to the player's own mods. Only the links go, never what they lead to.</summary>
    internal static void RemoveLinks(string folder)
    {
        if (Directory.Exists(folder))
            foreach (var link in new DirectoryInfo(folder).EnumerateDirectories().Where(item => item.LinkTarget is not null).ToArray())
                link.Delete(recursive: false);
    }

    private static void RemoveOldCode(string folder)
    {
        if (!Directory.Exists(folder))
            return;
        foreach (var former in Directory.EnumerateDirectories(folder))
        {
            try { Directory.Delete(former, true); }
            // Still in use by a running game
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    public static void StageGame(LaunchPlan plan, Action<string> progress)
    {
        if (!plan.Strict || File.Exists(Path.Combine(plan.Image, ".complete")))
            return;
        progress("Preparing a private copy of the game for the Windows sandbox. The first copy can take several minutes.");
        var temporary = plan.Image + "-incoming-" + Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(temporary);
        try
        {
            foreach (var name in new[] { "media", "jre64", "natives", "win64", "license" })
            {
                var source = Path.Combine(plan.Installation, name);
                if (Directory.Exists(source))
                    PackageFiles.Copy(source, Path.Combine(temporary, name));
            }
            foreach (var name in new[] { "projectzomboid.jar", "steam_api64.dll", "ZNetJNI64.dll", "ZNetNoSteam64.dll", "PZPopMan64.dll",
                "PZPathFind64.dll", "PZBullet64.dll", "PZClipper64.dll", "RakNet64.dll", "Lighting64.dll", "bink2w64.dll", "bink64.dll",
                "fmod.dll", "fmodintegration64.dll", "imgui-java64.dll", "jnidispatch.dll", "sqlitejdbc.dll", "stdlib.lbc", "stdlib.lua" })
            {
                var source = Path.Combine(plan.Installation, name);
                if (File.Exists(source))
                {
                    PackageFiles.RejectLink(source, File.GetAttributes(source));
                    File.Copy(source, Path.Combine(temporary, name));
                }
            }
            Disk.WriteText(Path.Combine(temporary, ".complete"), "Complete\n");
            Directory.Move(temporary, plan.Image);
        }
        finally
        {
            if (Directory.Exists(temporary))
                Directory.Delete(temporary, true);
        }
    }

    private static void CheckBuddyCompatibility(Revision? buddy, Revision[] revisions, Library library)
    {
        if (buddy is null)
            return;
        using var archive = ZipFile.OpenRead(Path.Combine(library.Snapshot(buddy), "libs", "ZombieBuddy.jar"));
        var value = Discovery.Manifest(archive).GetValueOrDefault("Implementation-Version");
        if (!Version.TryParse(value, out var version))
            return;
        foreach (var mod in revisions.Select(revision => revision.Mod))
        {
            if (Version.TryParse(mod.MinBuddy, out var minimum) && version < minimum
                || Version.TryParse(mod.MaxBuddy, out var maximum) && version > maximum)
                throw new InvalidDataException($"{mod.Name} needs ZombieBuddy {mod.MinBuddy ?? "any"} to {mod.MaxBuddy ?? "latest"}. Found {version}.");
        }
    }

    // Memory and garbage collector settings from the game's own launch file. Anything that names a file or a command stays out.
    private static IEnumerable<string> JvmTuning(string installation)
    {
        var path = new[] { installation, Path.Combine(installation, "..") }.Select(folder => Path.Combine(folder, "ProjectZomboid64.json"))
            .FirstOrDefault(File.Exists) ?? "";
        try
        {
            var settings = File.Exists(path) ? JsonNode.Parse(File.ReadAllText(path)) as JsonObject : null;
            return settings?["vmArgs"] is not JsonArray list ? [] : [.. list.Where(value => value?.GetValueKind() == JsonValueKind.String)
                .Select(value => value!.GetValue<string>()).Where(value => TuningOption().IsMatch(value))];
        }
        catch (JsonException) { return []; }
    }

    private static void RejectOverrides(string game, List<string> libraries)
    {
        if (libraries.Count == 0)
            return;
        using var stock = ZipFile.OpenRead(game);
        var classes = stock.Entries.Select(entry => entry.FullName).Where(name => name.EndsWith(".class", StringComparison.Ordinal)).ToHashSet();
        foreach (var path in libraries)
        {
            using var archive = ZipFile.OpenRead(path);
            foreach (var name in archive.Entries.Select(entry => MultiRelease().Replace(entry.FullName, "")))
                if (name != "module-info.class" && classes.Contains(name))
                    throw new InvalidDataException($"{Path.GetFileName(path)} replaces a game class and needs a version-specific adapter.");
        }
    }

    [GeneratedRegex(@"^(?:-Xm[sx]\d+[kKmMgG]?|-XX:[+-]\w+|-XX:\w+=\d+[kKmMgG]?|-XX:ShenandoahGCMode=\w+)$")]
    private static partial Regex TuningOption();
    [GeneratedRegex(@"^(?!(?:con|prn|aux|nul|com\d|lpt\d)$)[A-Za-z0-9_-]{1,64}$", RegexOptions.IgnoreCase)]
    private static partial Regex FolderName();
    [GeneratedRegex(@"(?ms)^maps\s*\{([^{}]*)\}")]
    private static partial Regex MapsBlock();
    [GeneratedRegex(@"^META-INF/versions/\d+/")]
    private static partial Regex MultiRelease();
}
