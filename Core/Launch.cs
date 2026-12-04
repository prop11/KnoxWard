using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace PzMods;

public sealed record LaunchPlan(string Installation, string Image, string Cache, string Code, string Executable,
    IReadOnlyList<string> Arguments, bool Internet, string ProfileId);

public static partial class GameLaunch
{
    public static LaunchPlan Prepare(Library library, Profile profile, IEnumerable<Revision> versions)
    {
        var installation = library.State.Game ?? throw new InvalidOperationException("Choose a Project Zomboid installation first.");
        var jar = Path.Combine(installation, "projectzomboid.jar");
        var java = Path.Combine(installation, "jre64", "bin", "javaw.exe");
        if (!File.Exists(jar) || !File.Exists(java))
            throw new InvalidDataException("The selected game is missing its game JAR or bundled Windows Java.");

        var revisions = versions.ToArray();
        var buddy = revisions.SingleOrDefault(version => version.Mod.ModId.Equals(Discovery.BuddyId, StringComparison.OrdinalIgnoreCase));
        CheckBuddyCompatibility(buddy, revisions, library);
        var file = new FileInfo(jar);
        var fingerprint = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{jar}|{file.Length}|{file.LastWriteTimeUtc.Ticks}")))[..24];
        var image = Path.Combine(library.Root, "game-images", fingerprint);
        var root = library.ProfileFolder(profile);
        var cache = Path.Combine(root, "game");
        var code = Path.Combine(root, "code", Guid.NewGuid().ToString("N"));
        var config = Path.Combine(cache, "zombiebuddy", "config.json");
        var current = File.Exists(config) ? JsonNode.Parse(File.ReadAllText(config)) as JsonObject : null;
        current ??= new JsonObject();
        current.Remove("preload_mods");
        Disk.WriteText(config, current.ToJsonString());
        Directory.CreateDirectory(code);

        var stage = Path.Combine(root, "workshop-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stage);
        var agents = new List<string>();
        var libraries = new List<string>();
        try
        {
            foreach (var revision in revisions)
            {
                var mod = revision.Mod;
                var snapshot = library.Snapshot(revision);
                var folder = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(mod.Key)))[..24];
                if (mod.WorkshopId is not null && !Discovery.IsItem(mod.WorkshopId))
                    throw new InvalidDataException($"Invalid Workshop ID for {mod.Name}.");
                var staged = mod.Package
                    ? Path.Combine(stage, mod.WorkshopId ?? "local", "Contents", "mods", folder)
                    : Path.Combine(code, revision.Digest);
                PackageFiles.Copy(snapshot, staged);
                if (PackageFiles.Digest(staged) != revision.Digest)
                    throw new InvalidDataException($"{mod.Name} changed while it was staged.");
                if (mod.WorkshopId is not null)
                    Disk.WriteText(Path.Combine(stage, mod.WorkshopId, "workshop.txt"), $"version=1\nid={mod.WorkshopId}\n");
                if (mod.Kind == ModKind.Agent)
                    agents.Add(Path.Combine(staged, Path.GetFileName(mod.Source)));
                if (mod.Kind == ModKind.Library)
                    libraries.Add(Path.Combine(staged, Path.GetFileName(mod.Source)));
                if (buddy == revision)
                {
                    var path = Path.Combine(code, "ZombieBuddy.jar");
                    var runtime = Path.Combine(staged, "libs", "ZombieBuddy.jar");
                    File.Copy(runtime, path, true);
                    agents.Insert(0, path);
                }
            }

            RejectOverrides(jar, libraries);
            var workshops = Path.Combine(cache, "Workshop");
            var previous = stage + "-previous";
            if (Directory.Exists(workshops))
                Directory.Move(workshops, previous);
            try { Directory.Move(stage, workshops); }
            catch
            {
                if (Directory.Exists(previous))
                    Directory.Move(previous, workshops);
                throw;
            }
            if (Directory.Exists(previous))
                Directory.Delete(previous, true);
        }
        catch
        {
            if (Directory.Exists(stage))
                Directory.Delete(stage, true);
            if (Directory.Exists(code))
                Directory.Delete(code, true);
            throw;
        }

        var mods = Path.Combine(cache, "mods");
        var defaultFile = Path.Combine(mods, "default.txt");
        var existing = File.Exists(defaultFile) ? File.ReadAllText(defaultFile) : "";
        var maps = MapsBlock().Match(existing);
        var active = string.Concat(revisions.Where(revision => revision.Mod.Package).Select(revision => $"    mod = {revision.Mod.ModId},\n"));
        Disk.WriteText(defaultFile, $"VERSION = 1,\n\nmods\n{{\n{active}}}\n\nmaps\n{{{(maps.Success ? maps.Groups[1].Value : "\n")}}}\n");
        Disk.WriteText(Path.Combine(mods, "reset-mods-42_00.txt"), "KnoxWard configured the initial Build 42 mod list.\n");

        foreach (var path in new[] { image, cache, code }.Concat(agents).Concat(libraries))
            if (path.IndexOfAny([';', '=']) >= 0)
                throw new InvalidDataException($"Paths used by the Java launcher cannot contain semicolons or equals signs: {path}");
        string[] args = ["-Xmx4g", "-Dzomboid.steam=0", "-Dzomboid.znetlog=1", "--enable-native-access=ALL-UNNAMED",
            "--add-exports=java.base/jdk.internal.misc=ALL-UNNAMED",
            $"-Djava.library.path={image};{Path.Combine(image, "win64")};{Path.Combine(image, "natives")}",
            $"-Duser.home={cache}", $"-Dpzmanager.zb.config_dir={Path.GetDirectoryName(config)}"];
        args = [.. args, .. agents.Select(path => $"-javaagent:{path}" + (path == Path.Combine(code, "ZombieBuddy.jar")
            ? "=prop_prefix=pzmanager.zb,policy=prompt" : "")), "-cp",
            string.Join(';', libraries.Prepend(Path.Combine(image, "projectzomboid.jar"))), "zombie.gameStates.MainScreenState",
            $"-cachedir={cache}", "-modfolders", "workshop", "-nosteam"];
        return new(installation, image, cache, code, Path.Combine(image, "jre64", "bin", "javaw.exe"), args, profile.Internet, profile.Id);
    }

    public static void StageGame(LaunchPlan plan, Action<string> progress)
    {
        if (File.Exists(Path.Combine(plan.Image, ".complete")))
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

    [GeneratedRegex(@"(?ms)^maps\s*\{([^{}]*)\}")]
    private static partial Regex MapsBlock();
    [GeneratedRegex(@"^META-INF/versions/\d+/")]
    private static partial Regex MultiRelease();
}
