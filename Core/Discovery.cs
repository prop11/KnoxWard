using Microsoft.Win32;
using System.IO.Compression;
using System.Runtime.Versioning;
using System.Text.RegularExpressions;

namespace PzMods;

public enum ModKind { Game, ZombieBuddy, Agent, Library }

public sealed record Mod(string Key, string Name, string Source, string ModId, string? WorkshopId,
    ModKind Kind, string[] Requires, string? MinBuild = null, string? MaxBuild = null,
    string? MinBuddy = null, string? MaxBuddy = null, bool LuaOnly = false,
    string[]? LoadAfter = null, string[]? LoadBefore = null, ModRole Role = ModRole.Other, string[]? Incompatible = null)
{
    public bool Package => Kind is ModKind.Game or ModKind.ZombieBuddy;
    public string Origin => WorkshopId is null ? $"Local files: {Discovery.Place(Source)}" : $"Steam Workshop #{WorkshopId}";
}

/// <summary>OldMods are mods with only a Build 41 layout, which Build 42 doesn't list at all.</summary>
public sealed record DiscoveryResult(string? Game, IReadOnlyList<Mod> Mods, IReadOnlyList<string>? OldMods = null);

public static class Discovery
{
    public const string AppId = "108600";
    public const string BuddyItem = "3619862853";
    public const string BuddyId = "ZombieBuddy";
    public const string OptimiserItem = "3787481250";
    public const string OptimiserId = "MPOptimizer";
    private const string OptimiserJar = "PZOptimEngine.jar";
    private static readonly HashSet<string> CodeFiles = new([".jar", ".class", ".zip", ".7z", ".rar", ".exe", ".dll", ".so", ".dylib", ".jnilib",
        ".bat", ".cmd", ".com", ".scr", ".msi", ".ps1", ".vbs", ".lnk", ".sh", ".command"], StringComparer.OrdinalIgnoreCase);
    public static readonly string UserZomboid = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Zomboid");
    /// <summary>The installed game's build, once a game log has named it. Version folders newer than it are skipped, as the game does.</summary>
    public static string? Build { get; set; }

    /// <summary>
    /// Where a local mod lives, short enough for a list row. Copies of one mod often share a name, so this is what
    /// tells them apart. Under the Zomboid folder it starts there, and a Workshop upload folder drops its
    /// Contents\mods part: Zomboid\Workshop\MP_Optim > MPOptimiser.
    /// </summary>
    public static string Place(string source, string? home = null)
    {
        home = Path.GetFullPath(home ?? UserZomboid);
        var path = Path.GetFullPath(source);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (path.StartsWith(home + Path.DirectorySeparatorChar, comparison))
            path = Path.Combine(Path.GetFileName(home), Path.GetRelativePath(home, path));
        var contents = $"{Path.DirectorySeparatorChar}Contents{Path.DirectorySeparatorChar}mods{Path.DirectorySeparatorChar}";
        var cut = path.IndexOf(contents, comparison);
        return cut < 0 ? path : $"{path[..cut]} > {path[(cut + contents.Length)..]}";
    }

    public static DiscoveryResult Find(string? game = null, string? home = null, IReadOnlyList<string>? libraries = null)
    {
        home ??= UserZomboid;
        libraries ??= SteamLibraries();
        game ??= FindGame(libraries);
        var mods = new Dictionary<string, Mod>(StringComparer.OrdinalIgnoreCase);
        var old = new List<string>();
        foreach (var library in libraries)
        {
            var content = Path.Combine(library, "steamapps", "workshop", "content", AppId);
            foreach (var item in Directories(content).Where(path => IsItem(Path.GetFileName(path))))
                Collect(Path.Combine(item, "mods"), Path.GetFileName(item));
        }
        Collect(Path.Combine(home, "mods"));
        foreach (var item in Directories(Path.Combine(home, "Workshop")))
            Collect(Path.Combine(item, "Contents", "mods"));
        if (game is not null)
        {
            Collect(Path.Combine(game, "mods"));
            if (HasOptimiserEngine(game))
            {
                try { mods.TryAdd(OptimiserKey(game), ReadJar(Path.Combine(game, OptimiserJar)) with { Name = "Project Zomboid Optimiser engine" }); }
                catch (InvalidDataException) { }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
        return new(game, mods.Values.OrderBy(mod => mod.Name, StringComparer.OrdinalIgnoreCase).ToArray(), old.Distinct().Order().ToArray());

        void Collect(string root, string? item = null)
        {
            foreach (var folder in Directories(root))
            {
                if (Path.GetFileName(folder).Equals("examplemod", StringComparison.OrdinalIgnoreCase))
                    continue;
                try
                {
                    var mod = ReadPackage(folder, item);
                    if (mod is not null)
                        mods.TryAdd(mod.Key, mod);
                    else if (File.Exists(Path.Combine(folder, "mod.info")))
                        old.Add(ReadInfo(Path.Combine(folder, "mod.info")).GetValueOrDefault("name", Path.GetFileName(folder)));
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            if (item is null && Directory.Exists(root))
                foreach (var jar in Directory.EnumerateFiles(root, "*.jar"))
                {
                    try
                    {
                        var mod = ReadJar(jar);
                        mods.TryAdd(mod.Key, mod);
                    }
                    catch (InvalidDataException) { }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
        }
    }

    public static Mod? ReadPackage(string folder, string? workshopId = null)
    {
        var files = InfoFiles(folder).Select(ReadInfo).ToArray();
        var info = files.FirstOrDefault(data => data.TryGetValue("id", out var id) && ValidId(id));
        if (info is null)
            return null;
        var id = info["id"];
        var usesJava = files.Any(data => data.Any(pair => JarField(pair.Key) && pair.Value.Length != 0));
        // The game reads the newest version folder's mod.info, or the common one if that has none. Older ones can name mods that were since replaced.
        var read = VersionFolders(folder).Take(1).Append(Path.Combine(folder, "common"))
            .Select(path => Path.Combine(path, "mod.info")).FirstOrDefault(File.Exists);
        var rules = read is null ? [] : ReadInfo(read);
        var requires = List("require").ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (usesJava && !id.Equals(BuddyId, StringComparison.OrdinalIgnoreCase))
            requires.Add(BuddyId);
        var root = Path.GetFullPath(folder);
        var key = workshopId is null ? $"local:{root}" : $"steam:{workshopId}:{id}";
        return new(key, info.GetValueOrDefault("name", id), root, id, workshopId,
            usesJava ? ModKind.ZombieBuddy : ModKind.Game, [.. requires], info.GetValueOrDefault("versionMin"),
            info.GetValueOrDefault("versionMax"), info.GetValueOrDefault("ZBVersionMin"), info.GetValueOrDefault("ZBVersionMax"),
            !usesJava && HasNoCode(root), List("loadModAfter"), List("loadModBefore"), Role(root, rules), List("incompatible"));

        string[] List(string name) => [.. rules.GetValueOrDefault(name, "").Split(',').Select(value => value.Trim().TrimStart('\\')).Where(value => value.Length != 0)];
    }

    /// <summary>Goes by the files, since a mod can carry Java for another mod to load without saying so in its mod.info.</summary>
    internal static bool HasNoCode(string folder) => new DirectoryInfo(folder)
        .EnumerateFileSystemInfos("*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 })
        .All(item => !CodeFiles.Contains(item.Extension) && (item.Attributes & FileAttributes.ReparsePoint) == 0);

    private static ModRole Role(string root, Dictionary<string, string> rules)
    {
        var media = Directories(root).Select(folder => Path.Combine(folder, "media")).Where(Directory.Exists).ToArray();
        if (rules.ContainsKey("tiledef") || media.Any(folder => Directories(Path.Combine(folder, "maps")).Any()))
            return ModRole.World;
        // Nothing but media/lua/shared/Translate, which is also how the game recognises one
        return media.Length != 0 && media.All(folder => Only(folder, "lua") && Only(Path.Combine(folder, "lua"), "shared") && Only(Path.Combine(folder, "lua", "shared"), "Translate"))
            ? ModRole.Translation : ModRole.Other;

        static bool Only(string folder, string name) => Directory.EnumerateFileSystemEntries(folder).ToArray() is [var single]
            && Path.GetFileName(single).Equals(name, StringComparison.OrdinalIgnoreCase);
    }

    public static Mod ReadJar(string path)
    {
        path = Path.GetFullPath(path);
        if (!Path.GetExtension(path).Equals(".jar", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Choose a Java archive with the .jar extension.");
        using var zip = ZipFile.OpenRead(path);
        var manifest = Manifest(zip);
        return new($"jar:{path}", Path.GetFileNameWithoutExtension(path), path, "", null,
            manifest.ContainsKey("Premain-Class") ? ModKind.Agent : ModKind.Library, []);
    }

    // PZO's installer puts its engine next to the game, outside the Workshop mod
    internal static string OptimiserKey(string game) => $"jar:{Path.GetFullPath(Path.Combine(game, OptimiserJar))}";
    public static bool HasOptimiserEngine(string game) => File.Exists(Path.Combine(game, OptimiserJar));
    internal static bool IsOptimiserEngine(Mod mod) => mod.Kind == ModKind.Agent
        && Path.GetFileName(mod.Source).Equals(OptimiserJar, StringComparison.OrdinalIgnoreCase);

    internal static IEnumerable<string> InfoFiles(string root) => VersionFolders(root)
        .Prepend(Path.Combine(root, "common")).Select(path => Path.Combine(path, "mod.info")).Where(File.Exists);

    /// <summary>The folders the game takes a mod's files from, in the order it reads them: common, then the newest 42 folder.</summary>
    public static string[] ContentFolders(string root)
    {
        string[] folders = [.. new[] { Path.Combine(root, "common") }.Where(Directory.Exists).Concat(VersionFolders(root).Take(1))];
        return folders.Length == 0 ? [root] : folders;
    }

    // The game only counts major and minor in a folder name
    private static IEnumerable<string> VersionFolders(string root) => Directories(root)
        .Where(path => Regex.IsMatch(Path.GetFileName(path), @"^42(?:\.\d+){0,2}$") && (GameBuild.Parse(Build) is not { } game || FolderBuild(path) <= game))
        .OrderByDescending(FolderBuild);

    private static int FolderBuild(string path) => Path.GetFileName(path).Split('.') is var parts && parts.Length >= 2
        ? int.Parse(parts[0]) * 1_000_000 + Math.Min(999, int.Parse(parts[1])) * 1000 : int.Parse(parts[0]) * 1_000_000;

    internal static Dictionary<string, string> ReadInfo(string path)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in File.ReadLines(path))
        {
            var split = line.IndexOf('=');
            if (split > 0)
                result[line[..split].Trim()] = line[(split + 1)..].Trim();
        }
        return result;
    }

    internal static bool JarField(string name) => Regex.IsMatch(name, @"^javaJarFile\d*$", RegexOptions.IgnoreCase);
    internal static bool ValidId(string value) => Regex.IsMatch(value, @"^[^\s,{}=\\/]+$");
    public static bool IsItem(string value) => Regex.IsMatch(value, @"^[0-9]{1,20}$");

    internal static Dictionary<string, string> Manifest(ZipArchive zip)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var entry = zip.GetEntry("META-INF/MANIFEST.MF");
        if (entry is null)
            return result;
        // Signed archives can have a large per-file section. Only load the bounded main section.
        using var content = new BufferedStream(entry.Open());
        using var header = new MemoryStream();
        var lineBytes = 0;
        while (content.ReadByte() is var value && value != -1)
        {
            header.WriteByte((byte)value);
            if (value == '\n')
            {
                if (lineBytes == 0)
                    break;
                lineBytes = 0;
            }
            else if (value != '\r')
                lineBytes++;
            if (header.Length > 1_048_576)
                throw new InvalidDataException("The JAR main manifest section is too large.");
        }
        header.Position = 0;
        using var reader = new StreamReader(header);
        string? key = null;
        while (reader.ReadLine() is { Length: > 0 } line)
        {
            if (line[0] == ' ' && key is not null)
                result[key] += line[1..];
            else if (line.IndexOf(':') is var split && split > 0)
            {
                key = line[..split];
                if (!result.TryAdd(key, line[(split + 1)..].TrimStart()))
                    throw new InvalidDataException($"Duplicate manifest attribute: {key}");
            }
        }
        return result;
    }

    internal static string[] SteamLibraries() => (OperatingSystem.IsWindows() ? [WindowsSteam()] : LinuxSteam()).SelectMany(root =>
    {
        var vdf = Path.Combine(root, "steamapps", "libraryfolders.vdf");
        var paths = File.Exists(vdf) ? Regex.Matches(File.ReadAllText(vdf), "\"path\"\\s+\"([^\"\\r\\n]+)\"")
            .Select(match => match.Groups[1].Value.Replace("\\\\", "\\")) : [];
        return paths.Prepend(root);
    }).Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal).ToArray();

    [SupportedOSPlatform("windows")]
    private static string WindowsSteam()
    {
        using var key = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam");
        return key?.GetValue("SteamPath") as string ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Steam");
    }

    // The usual package, Flatpak and Snap. Several of these are links to the same folder.
    private static IEnumerable<string> LinuxSteam() => new[] { ".local/share/Steam", ".steam/steam", ".steam/root",
            ".var/app/com.valvesoftware.Steam/.local/share/Steam", "snap/steam/common/.local/share/Steam" }
        .Select(path => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), path)).Where(Directory.Exists)
        .Select(path => Directory.ResolveLinkTarget(path, returnFinalTarget: true)?.FullName ?? path);

    internal static readonly string Java = Path.Combine("jre64", "bin", OperatingSystem.IsWindows() ? "javaw.exe" : "java");

    /// <summary>The folder with the game's own files, which the Linux version keeps one level further down.</summary>
    public static string? ReadGame(string folder) => new[] { folder, Path.Combine(folder, "projectzomboid") }
        .FirstOrDefault(path => File.Exists(Path.Combine(path, "projectzomboid.jar")) && File.Exists(Path.Combine(path, Java)));

    private static string? FindGame(IEnumerable<string> libraries)
    {
        foreach (var library in libraries)
        {
            var apps = Path.Combine(library, "steamapps");
            var manifest = Path.Combine(apps, $"appmanifest_{AppId}.acf");
            if (!File.Exists(manifest))
                continue;
            var match = Regex.Match(File.ReadAllText(manifest), "\"installdir\"\\s+\"([^\"\\\\/]+)\"");
            if (match.Success && ReadGame(Path.Combine(apps, "common", match.Groups[1].Value)) is { } game)
                return game;
        }
        return null;
    }

    private static IEnumerable<string> Directories(string path) => Directory.Exists(path) ? Directory.EnumerateDirectories(path) : [];
}
