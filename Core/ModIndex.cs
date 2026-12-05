using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace PzMods;

/// <summary>A top-level Lua definition. Wraps means the mod keeps the old one and calls it.</summary>
public sealed record LuaDefinition(string Name, string File, bool Wraps);

/// <summary>A script block such as "item Base.Axe", and the file it is in.</summary>
public sealed record ScriptDefinition(string Id, string File);

/// <summary>What a mod puts in the game: its files by the path the game sees, and what its Lua and scripts define.</summary>
public sealed record ModIndex(string Stamp, Dictionary<string, IndexedFile> Files, LuaDefinition[] Lua, ScriptDefinition[] Scripts);

public sealed record IndexedFile(string Path, long Size);

/// <summary>
/// Reads each mod once per version and keeps the result on disk, so Autosort only reads mods that changed.
/// The game resolves a mod's files from its common folder, then its newest 42 folder, the later one winning.
/// </summary>
public static partial class ModIndexes
{
    private const int Version = 1;
    private static readonly ConcurrentDictionary<string, ModIndex> Checked = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>After mods were found again or updated, each one is listed again the next time it's needed.</summary>
    public static void Forget() => Checked.Clear();

    /// <summary>The indexes this session already has. Autosort runs on these without touching the disk.</summary>
    public static ModIndex? Known(Mod mod) => Checked.GetValueOrDefault(mod.Key);

    public static bool AllKnown(IEnumerable<Mod> mods) => mods.All(mod => !mod.Package || Checked.ContainsKey(mod.Key));

    /// <summary>Indexes the mods on all cores. Only mods whose files changed are read again.</summary>
    public static void Build(string cache, IReadOnlyList<Mod> mods, Action<string> progress, CancellationToken token)
    {
        var todo = mods.Where(mod => mod.Package && !Checked.ContainsKey(mod.Key) && Directory.Exists(mod.Source)).ToArray();
        var done = 0;
        Directory.CreateDirectory(cache);
        Parallel.ForEach(todo, new ParallelOptions { CancellationToken = token, MaxDegreeOfParallelism = Environment.ProcessorCount }, mod =>
        {
            try { Checked[mod.Key] = Read(cache, mod); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            var count = Interlocked.Increment(ref done);
            if (count % 10 == 0 || count == todo.Length)
                progress($"Checking what your mods change  ({count} of {todo.Length})");
        });
    }

    /// <summary>Removes what was saved for mods that are no longer installed.</summary>
    public static void Prune(string cache, IEnumerable<Mod> installed)
    {
        if (!Directory.Exists(cache))
            return;
        var keep = installed.Select(Store).Select(Path.GetFileName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var file in Directory.EnumerateFiles(cache, "*.json").Where(file => !keep.Contains(Path.GetFileName(file))).ToArray())
        {
            try { File.Delete(file); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }

        string Store(Mod mod) => Path.Combine(cache, Name(mod));
    }

    private static string Name(Mod mod) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(mod.Key)))[..24] + ".json";

    internal static ModIndex Read(string cache, Mod mod)
    {
        var files = List(mod.Source, out var stamp);
        var store = Path.Combine(cache, Name(mod));
        ModIndex? saved = null;
        try { saved = Disk.Read<ModIndex?>(store, null); }
        catch (System.Text.Json.JsonException) { }
        if (saved is not null && saved.Stamp == stamp)
            return saved with { Files = files };
        var lua = new List<LuaDefinition>();
        var scripts = new List<ScriptDefinition>();
        foreach (var (relative, file) in files)
        {
            // Big generated files are data tables, not definitions worth comparing
            if (file.Size > 4 << 20)
                continue;
            if (relative.StartsWith("media/lua/", StringComparison.Ordinal) && relative.EndsWith(".lua", StringComparison.Ordinal))
                lua.AddRange(ReadLua(File.ReadAllText(file.Path), relative));
            else if (relative.StartsWith("media/scripts/", StringComparison.Ordinal) && relative.EndsWith(".txt", StringComparison.Ordinal))
                scripts.AddRange(ReadScript(File.ReadAllText(file.Path), relative));
        }
        var index = new ModIndex(stamp, files, [.. lua], [.. scripts]);
        Disk.Write(store, index with { Files = [] });
        return index;
    }

    /// <summary>The mod's files under media, by lowercase path. The stamp changes whenever a file is added, removed or changed.</summary>
    internal static Dictionary<string, IndexedFile> List(string source, out string stamp)
    {
        var roots = Discovery.ContentFolders(source);
        var files = new Dictionary<string, IndexedFile>(StringComparer.Ordinal);
        var hash = new StringBuilder($"{Version}");
        foreach (var root in roots)
        {
            var media = Path.Combine(root, "media");
            if (!Directory.Exists(media))
                continue;
            foreach (var file in new DirectoryInfo(media).EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true }))
            {
                var relative = Path.GetRelativePath(root, file.FullName).Replace('\\', '/').ToLowerInvariant();
                files[relative] = new(file.FullName, file.Length);
                hash.Append(relative).Append('|').Append(file.Length).Append('|').Append(file.LastWriteTimeUtc.Ticks).Append('\n');
            }
        }
        stamp = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(hash.ToString())))[..32];
        return files;
    }

    /// <summary>
    /// Only lines at the start of a line count, which is where mods define what others can see. A name whose old
    /// value the same file saves first is a wrap: both mods keep working whichever loads last.
    /// </summary>
    internal static IEnumerable<LuaDefinition> ReadLua(string text, string file)
    {
        var locals = new HashSet<string>(StringComparer.Ordinal);
        var saved = new HashSet<string>(StringComparer.Ordinal);
        var defined = new List<string>();
        foreach (var line in text.Split('\n'))
        {
            if (line.Length == 0 || char.IsWhiteSpace(line[0]) || line.StartsWith("--", StringComparison.Ordinal))
                continue;
            foreach (Match old in Saved().Matches(line))
                saved.Add(old.Groups[1].Value.Replace(':', '.'));
            if (LocalName().Match(line) is { Success: true } local)
            {
                locals.Add(local.Groups[1].Value);
                continue;
            }
            var match = FunctionLine().Match(line);
            if (!match.Success)
                match = AssignedFunction().Match(line);
            if (match.Success)
                defined.Add(match.Groups[1].Value.Replace(':', '.'));
        }
        return defined.Where(name => !locals.Contains(name.Split('.')[0])).Distinct()
            .Select(name => new LuaDefinition(name, file, saved.Contains(name)));
    }

    /// <summary>Blocks directly inside a module, such as item, craftRecipe or vehicle, named by module.</summary>
    internal static IEnumerable<ScriptDefinition> ReadScript(string text, string file)
    {
        text = Comments().Replace(text, " ");
        var depth = 0;
        string? module = null;
        var result = new List<ScriptDefinition>();
        var start = 0;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c != '{' && c != '}')
                continue;
            if (c == '{')
            {
                var head = text[start..i].Trim();
                var last = head.LastIndexOfAny(['\n', ',', ';', '}']);
                head = (last < 0 ? head : head[(last + 1)..]).Trim();
                var words = head.Split((char[])[' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
                if (depth == 0 && words is ["module", var name, ..])
                    module = name;
                else if (depth == 1 && module is not null && words.Length >= 2 && !words[0].Equals("imports", StringComparison.OrdinalIgnoreCase))
                    result.Add(new($"{words[0].ToLowerInvariant()} {module}.{words[1]}", file));
                depth++;
            }
            else
            {
                depth = Math.Max(0, depth - 1);
                if (depth == 0)
                    module = null;
            }
            start = i + 1;
        }
        return result.DistinctBy(item => item.Id);
    }

    [GeneratedRegex(@"^function\s+([A-Za-z_]\w*(?:[.:][A-Za-z_]\w*)*)\s*\(")]
    private static partial Regex FunctionLine();
    [GeneratedRegex(@"^([A-Za-z_]\w*(?:\.[A-Za-z_]\w*)+)\s*=\s*function\b")]
    private static partial Regex AssignedFunction();
    [GeneratedRegex(@"^local\s+(?:function\s+)?([A-Za-z_]\w*)")]
    private static partial Regex LocalName();
    [GeneratedRegex(@"=\s*([A-Za-z_]\w*(?:[.:][A-Za-z_]\w*)+)\s*(?:;|--|$)")]
    private static partial Regex Saved();
    [GeneratedRegex(@"/\*.*?\*/|//[^\n]*", RegexOptions.Singleline)]
    private static partial Regex Comments();
}
