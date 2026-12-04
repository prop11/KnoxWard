using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace PzMods;

public sealed record Finding(string Access, string Location, string Evidence);

public static class Inspection
{
    private const long MaxEntry = 128 * 1024 * 1024;
    private const long MaxExpanded = 768 * 1024 * 1024;

    public static IReadOnlyList<Finding> Inspect(string root, CancellationToken cancellationToken = default)
    {
        var findings = new Dictionary<string, Finding>();
        var expanded = 0L;
        foreach (var file in PackageFiles.List(root))
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var stream = File.OpenRead(file.Path);
            InspectStream(stream, file.Relative, 0);
        }
        return findings.Values.OrderBy(finding => finding.Access).ToArray();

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
                Consider("Files", "java/io/File", "java/nio/file/Files", "java/io/FileInputStream", "java/io/FileOutputStream");
                Consider("Network", "java/net/Socket", "java/net/ServerSocket", "java/net/http/HttpClient", "java/net/HttpURLConnection", "java/net/URLConnection");
                Consider("Process creation", "java/lang/ProcessBuilder");
                if (constants.Contains("java/lang/Runtime") && constants.Contains("exec"))
                    Add("Process creation", location, "Runtime.exec");
                if (constants.Contains("java/lang/System") && (constants.Contains("loadLibrary") || constants.Contains("load")))
                    Add("Native code", location, "System.load / loadLibrary");
                Consider("Environment variables", "getenv");
                if (!findings.ContainsKey("Referenced host"))
                {
                    var host = constants.Where(value => value.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                        .Select(value => Uri.TryCreate(value, UriKind.Absolute, out var uri) ? uri : null)
                        .FirstOrDefault(uri => uri?.Scheme is "http" or "https" && !string.IsNullOrWhiteSpace(uri.Host));
                    if (host is not null)
                        Add("Referenced host", location, host.IdnHost);
                }
                if (!findings.ContainsKey("Referenced path"))
                {
                    var path = constants.FirstOrDefault(value => value.Length is > 3 and <= 240 && char.IsAsciiLetter(value[0])
                        && value[1] == ':' && value[2] is '\\' or '/' && !value.Any(char.IsControl));
                    if (path is not null)
                        Add("Referenced path", location, path);
                }
                return;

                void Consider(string access, params string[] patterns)
                {
                    var match = patterns.FirstOrDefault(constants.Contains);
                    if (match is not null)
                        Add(access, location, match);
                }
            }
            if ((magic[0] == 'M' && magic[1] == 'Z') || BinaryPrimitives.ReadUInt32BigEndian(magic) == 0x7F454C46)
                Add("Native code", location, "Native executable or library header");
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
