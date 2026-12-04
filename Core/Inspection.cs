using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace PzMods;

public sealed record Finding(string Access, string Location, string Evidence);

public static class Inspection
{
    private const long MaxEntry = 128 * 1024 * 1024;
    private const long MaxExpanded = 768 * 1024 * 1024;
    private const int MaxPlaces = 60;
    // Goes up when a report can show more, so saved reports get redone
    internal const int Report = 2;
    private const string Files = "Read or write files", Network = "Use the internet", Programs = "Start other programs",
        Native = "Run native code", Settings = "Read environment variables", Code = "Change game or Java code";
    private static readonly string[] NativeCalls = ["java/lang/System.load", "java/lang/System.loadLibrary", "java/lang/Runtime.load", "java/lang/Runtime.loadLibrary"];
    // Names of XML features that only look like web addresses
    private static readonly string[] NotSites = ["w3.org", "apache.org", "xml.org", "xmlconstants", "java.sun.com"];

    /// <summary>The report as the player reads it: what the mod can do, and where.</summary>
    public static string Describe(IEnumerable<Finding> findings, int places = 8)
    {
        var groups = findings.GroupBy(finding => finding.Access).Select(group =>
        {
            var known = group.Select(finding => finding.Evidence).Where(place => place.Length != 0).ToArray();
            return group.Key + (known.Length == 0 ? group.Key is Files or Network ? "\n    location unknown" : "" : string.Concat(known.Take(places).Select(place => "\n    " + place)))
                + (known.Length > places ? $"\n    and {known.Length - places} more" : "");
        });
        return string.Join("\n", groups);
    }

    public static IReadOnlyList<Finding> Inspect(string root, CancellationToken cancellationToken = default)
    {
        var findings = new Dictionary<string, Finding>();
        var paths = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        var hosts = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        var expanded = 0L;
        foreach (var file in PackageFiles.List(root))
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var stream = File.OpenRead(file.Path);
            InspectStream(stream, file.Relative, 0);
        }
        return findings.Values.OrderBy(finding => finding.Access).SelectMany(finding => finding.Access switch
        {
            Files when paths.Count != 0 => paths.OrderBy(Vague).Take(MaxPlaces).Select(place => finding with { Evidence = place }),
            Network when hosts.Count != 0 => hosts.Take(MaxPlaces).Select(place => finding with { Evidence = place }),
            _ => [finding]
        }).ToArray();

        // Places that name a real folder come first
        static int Vague(string place) => place.StartsWith('<') || place.Contains(':') || place.StartsWith('/') ? 0 : place.StartsWith("...", StringComparison.Ordinal) ? 2 : 1;

        void Add(string access, string location, string evidence) => findings.TryAdd(access, new(access, location, evidence));

        void InspectStream(Stream stream, string location, int depth)
        {
            Span<byte> magic = stackalloc byte[4];
            if (stream.Length < magic.Length)
                return;
            stream.ReadExactly(magic);
            stream.Position = 0;
            if (BinaryPrimitives.ReadUInt32BigEndian(magic) == 0xCAFEBABE)
            {
                var constants = JavaStrings(stream);
                Consider(Files, "java/io/File", "java/nio/file/Files", "java/io/FileInputStream", "java/io/FileOutputStream");
                Consider(Network, "java/net/Socket", "java/net/ServerSocket", "java/net/http/HttpClient", "java/net/HttpURLConnection", "java/net/URLConnection");
                foreach (var value in constants)
                    if (value.StartsWith("http", StringComparison.OrdinalIgnoreCase) && Uri.TryCreate(value, UriKind.Absolute, out var uri)
                        && (uri.Scheme is "http" or "https") && uri.Host.Contains('.') && !NotSites.Any(uri.Host.EndsWith))
                        hosts.Add(uri.IdnHost);
                HashSet<string> calls;
                try
                {
                    var content = new byte[stream.Length];
                    stream.Position = 0;
                    stream.ReadExactly(content);
                    var places = new ClassPlaces(content);
                    paths.UnionWith(places.Files);
                    hosts.UnionWith(places.Network);
                    calls = places.Calls;
                }
                // Java won't run a class that is cut short
                catch (Exception error) when (error is IndexOutOfRangeException or ArgumentException or OverflowException) { calls = []; }
                if (constants.Contains("java/lang/ProcessBuilder") || calls.Contains("java/lang/Runtime.exec"))
                    Add(Programs, location, "");
                if (calls.Overlaps(NativeCalls))
                    Add(Native, location, "");
                if (calls.Contains("java/lang/System.getenv"))
                    Add(Settings, location, "");
                if (constants.Contains("java/lang/instrument/Instrumentation") || constants.Contains("sun/misc/Unsafe")
                    || calls.Any(call => call.EndsWith(".defineClass", StringComparison.Ordinal)))
                    Add(Code, location, "");
                return;

                void Consider(string access, params string[] patterns)
                {
                    var match = patterns.FirstOrDefault(constants.Contains);
                    if (match is not null)
                        Add(access, location, "");
                }
            }
            if ((magic[0] == 'M' && magic[1] == 'Z') || BinaryPrimitives.ReadUInt32BigEndian(magic) == 0x7F454C46)
                Add(Native, location, location[(location.LastIndexOfAny(['/', '\\']) + 1)..]);
            if (magic[0] != 'P' || magic[1] != 'K' || magic[2] != 3 || magic[3] != 4)
                return;
            if (depth >= 4)
                throw new InvalidDataException($"Archive nesting is too deep to inspect: {location}");
            using var zip = new ZipArchive(stream, ZipArchiveMode.Read, true);
            if (Discovery.Manifest(zip).ContainsKey("Class-Path"))
                throw new InvalidDataException($"{location} declares an external manifest Class-Path. Import a self-contained JAR.");
            foreach (var entry in zip.Entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (entry.Length < 4)
                    continue;
                using var input = entry.Open();
                input.ReadExactly(magic);
                if (BinaryPrimitives.ReadUInt32BigEndian(magic) != 0xCAFEBABE
                    && BinaryPrimitives.ReadUInt32BigEndian(magic) != 0x7F454C46
                    && !(magic[0] == 'M' && magic[1] == 'Z')
                    && !(magic[0] == 'P' && magic[1] == 'K' && magic[2] == 3 && magic[3] == 4))
                    continue;
                if (entry.Length > MaxEntry || (expanded += entry.Length) > MaxExpanded)
                    throw new InvalidDataException($"Archive inspection size limit reached: {location}/{entry.FullName}");
                var data = new byte[(int)entry.Length];
                magic.CopyTo(data);
                input.ReadExactly(data.AsSpan(magic.Length));
                if (input.ReadByte() != -1)
                    throw new InvalidDataException($"Archive size mismatch: {entry.FullName}");
                using var bytes = new MemoryStream(data, writable: false);
                InspectStream(bytes, $"{location}!/{entry.FullName}", depth + 1);
            }
        }
    }

    private static HashSet<string> JavaStrings(Stream stream)
    {
        using var input = new BinaryReader(stream, Encoding.UTF8, true);
        if (stream.Length < 10)
            throw new InvalidDataException("Truncated Java class.");
        stream.Position = 8;
        Span<byte> integer = stackalloc byte[2];
        var count = ReadUShort(input, integer);
        var strings = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 1; index < count; index++)
        {
            var tag = input.ReadByte();
            if (tag == 1)
            {
                var length = ReadUShort(input, integer);
                var value = input.ReadBytes(length);
                if (value.Length != length)
                    throw new InvalidDataException("Truncated Java constant pool string.");
                strings.Add(Encoding.UTF8.GetString(value));
                continue;
            }
            var size = tag switch
            {
                3 or 4 or 9 or 10 or 11 or 12 or 17 or 18 => 4,
                5 or 6 => 8,
                7 or 8 or 16 or 19 or 20 => 2,
                15 => 3,
                _ => throw new InvalidDataException($"Unknown Java constant pool tag {tag}.")
            };
            if (stream.Length - stream.Position < size)
                throw new InvalidDataException("Truncated Java constant pool entry.");
            stream.Position += size;
            if (tag is 5 or 6)
                index++;
        }
        return strings;
    }

    private static ushort ReadUShort(BinaryReader input, Span<byte> buffer)
    {
        input.BaseStream.ReadExactly(buffer);
        return BinaryPrimitives.ReadUInt16BigEndian(buffer);
    }
}

public interface IAntivirus
{
    string Name { get; }
    Task Prepare(Action<string> progress, CancellationToken cancellationToken = default) => Task.CompletedTask;
    Task<string> Scan(string directory, CancellationToken cancellationToken = default);
}
