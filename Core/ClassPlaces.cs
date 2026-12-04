using System.Buffers.Binary;
using System.Text;
using System.Text.RegularExpressions;

namespace PzMods;

/// <summary>
/// Finds the file paths and hosts written into a Java class, by following the text each method passes to calls such as
/// new File(...) or Path.resolve(...). What a mod works out while running shows up as * or not at all.
/// </summary>
internal sealed partial class ClassPlaces
{
    private static readonly HashSet<string> Builders =
    [
        "java/io/File.<init>", "java/nio/file/Path.of", "java/nio/file/Paths.get", "java/nio/file/Path.resolve", "java/nio/file/Path.resolveSibling",
        "java/io/FileInputStream.<init>", "java/io/FileOutputStream.<init>", "java/io/FileReader.<init>", "java/io/FileWriter.<init>",
        "java/io/RandomAccessFile.<init>", "java/io/PrintWriter.<init>"
    ];
    private static readonly HashSet<string> Hosts = ["java/net/InetSocketAddress.<init>", "java/net/Socket.<init>", "java/net/InetAddress.getByName"];
    // Game calls that stand for a known folder
    private static readonly Dictionary<string, string> Folders = new()
    {
        ["getCacheDir"] = "<Zomboid>", ["getCacheDirSub"] = "<Zomboid>", ["getLuaCacheDir"] = "<Zomboid>/Lua", ["getSaveDir"] = "<Zomboid>/Saves",
        ["getCurrentSaveDir"] = "<current save>", ["getFileNameInCurrentSave"] = "<current save>"
    };

    private readonly byte[] data;
    private readonly int[] pool;
    private readonly List<string> pending = [];
    private bool built;
    private byte[][] recipes = [];

    internal SortedSet<string> Files { get; } = new(StringComparer.OrdinalIgnoreCase);
    internal SortedSet<string> Network { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Every method the class can call, as owner.name.</summary>
    internal HashSet<string> Calls { get; } = [];

    internal ClassPlaces(byte[] content)
    {
        data = content;
        pool = new int[Short(8)];
        var at = 10;
        for (var index = 1; index < pool.Length; index++)
        {
            pool[index] = at;
            var tag = data[at];
            at += tag switch
            {
                1 => 3 + Short(at + 1),
                5 or 6 => 9,
                7 or 8 or 16 or 19 or 20 => 3,
                15 => 4,
                _ => 5
            };
            if (tag is 5 or 6)
                index++;
        }
        foreach (var entry in pool)
            if (entry != 0 && data[entry] is 10 or 11)
                Calls.Add(Text(Short(pool[Short(entry + 1)] + 1)) + "." + Text(Short(pool[Short(entry + 3)] + 1)));
        at += 6;
        at += 2 + 2 * Short(at);
        var code = new List<(int Start, int Length)>();
        Members(null);
        Members(code);
        for (var count = Attributes(ref at); count > 0; count--)
        {
            if (Text(Short(at)) == "BootstrapMethods")
                ReadRecipes(at + 6);
            at += 6 + Int(at + 2);
        }
        foreach (var (start, length) in code)
            Scan(start, length);

        void Members(List<(int, int)>? found)
        {
            var members = Short(at);
            at += 2;
            for (; members > 0; members--)
            {
                at += 6;
                for (var count = Attributes(ref at); count > 0; count--)
                {
                    if (found is not null && Text(Short(at)) == "Code")
                        found.Add((at + 14, Int(at + 10)));
                    at += 6 + Int(at + 2);
                }
            }
        }
    }

    private int Attributes(ref int at)
    {
        var count = Short(at);
        at += 2;
        return count;
    }

    private void ReadRecipes(int at)
    {
        recipes = new byte[Short(at)][];
        at += 2;
        for (var index = 0; index < recipes.Length; index++)
        {
            var arguments = Short(at + 2);
            recipes[index] = data[(at + 4)..(at + 4 + 2 * arguments)];
            at += 4 + 2 * arguments;
        }
    }

    private void Scan(int start, int length)
    {
        pending.Clear();
        built = false;
        for (var at = start; at < start + length;)
        {
            var op = data[at];
            switch (op)
            {
                case 0x12: Constant(data[at + 1]); break;
                case 0x13: Constant(Short(at + 1)); break;
                case 0xb6 or 0xb7 or 0xb8 or 0xb9: Call(Short(at + 1)); break;
                case 0xba: Concatenate(Short(at + 1)); break;
                // Stores, pops, jumps and returns: whatever was being put together is finished
                case >= 0x36 and <= 0x4e or 0x57 or 0x58 or >= 0x99 and <= 0xb1 or 0xb3 or 0xb5 or 0xbf or >= 0xc6 and <= 0xc8: Finish(); break;
            }
            at += Size(op, at, start);
        }
        Finish();
    }

    private int Size(byte op, int at, int start)
    {
        switch (op)
        {
            case 0xaa or 0xab:
                var table = at + 1;
                while ((table - start) % 4 != 0)
                    table++;
                return (op == 0xaa ? table + 12 + 4 * (Int(table + 8) - Int(table + 4) + 1) : table + 8 + 8 * Int(table + 4)) - at;
            case 0xc4:
                return data[at + 1] == 0x84 ? 6 : 4;
            case 0x10 or 0x12 or >= 0x15 and <= 0x19 or >= 0x36 and <= 0x3a or 0xa9 or 0xbc:
                return 2;
            case 0x11 or 0x13 or 0x14 or 0x84 or >= 0x99 and <= 0xa8 or >= 0xb2 and <= 0xb8 or 0xbb or 0xbd or 0xc0 or 0xc1 or 0xc6 or 0xc7:
                return 3;
            case 0xc5:
                return 4;
            case 0xb9 or 0xba or 0xc8 or 0xc9:
                return 5;
            default:
                return 1;
        }
    }

    private void Constant(int index)
    {
        if (data[pool[index]] == 8)
            pending.Add(Text(Short(pool[index] + 1)));
    }

    private void Concatenate(int index)
    {
        var bootstrap = Short(pool[index] + 1);
        var arguments = bootstrap < recipes.Length ? recipes[bootstrap] : [];
        if (arguments.Length < 2)
            return;
        var recipe = pool[BinaryPrimitives.ReadUInt16BigEndian(arguments)];
        if (data[recipe] == 8)
            pending.Add(Text(Short(recipe + 1)).Replace('\u0001', '*'));
    }

    private void Call(int index)
    {
        var reference = pool[index];
        var owner = Text(Short(pool[Short(reference + 1)] + 1));
        var signature = pool[Short(reference + 3)];
        var name = Text(Short(signature + 1));
        var descriptor = Text(Short(signature + 3));
        var call = owner + "." + name;
        if (Builders.Contains(call))
        {
            if (pending.Count == 0)
                return;
            // The folder came from somewhere else
            var open = !built && (descriptor.StartsWith("(Ljava/io/File;L", StringComparison.Ordinal) || name.StartsWith("resolve", StringComparison.Ordinal)
                || descriptor.StartsWith("(Ljava/lang/String;Ljava/lang/String;)", StringComparison.Ordinal) && pending.Count == 1);
            var place = string.Join('/', pending.Select(part => part.Replace('\\', '/').TrimEnd('/')));
            pending.Clear();
            pending.Add(open && !place.StartsWith('<') ? ".../" + place.TrimStart('/') : place);
            built = true;
        }
        else if (Hosts.Contains(call) && pending.Count != 0)
        {
            Network.Add(pending[^1]);
            pending.Clear();
        }
        else if (owner.StartsWith("zombie/", StringComparison.Ordinal) && Folders.TryGetValue(name, out var folder))
            pending.Insert(Math.Max(0, pending.Count - (descriptor.StartsWith("()", StringComparison.Ordinal) ? 0 : 1)), folder);
        else if (call is "java/lang/System.getProperty" or "java/lang/System.getenv" && pending.Count != 0)
            pending[^1] = pending[^1] switch
            {
                "user.home" or "USERPROFILE" or "HOME" => "<your user folder>",
                "java.io.tmpdir" or "TEMP" or "TMP" => "<temp folder>",
                "user.dir" => "<game folder>",
                "APPDATA" or "LOCALAPPDATA" => "<your app data>",
                _ => "*"
            };
        else if (!owner.StartsWith("java/lang/String", StringComparison.Ordinal) && !owner.StartsWith("java/io/File", StringComparison.Ordinal)
            && !owner.StartsWith("java/nio/file/Path", StringComparison.Ordinal))
            Finish();
    }

    private void Finish()
    {
        if (built && pending.Count != 0)
        {
            var place = Repeated().Replace(string.Join('/', pending), "$1");
            // "*.tmp" on its own says nothing
            if (place.Length is > 1 and <= 200 && !place.Any(char.IsControl)
                && place.Split('/').Any(part => part.StartsWith('<') || Name().IsMatch(part)))
                Files.Add(place);
        }
        pending.Clear();
        built = false;
    }

    [GeneratedRegex(@"([*/])\1+")]
    private static partial Regex Repeated();
    [GeneratedRegex(@"^[^.]*[A-Za-z]{3}")]
    private static partial Regex Name();

    private string Text(int index) => Encoding.UTF8.GetString(data, pool[index] + 3, Short(pool[index] + 1));
    private int Short(int at) => BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(at));
    private int Int(int at) => BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(at));
}
