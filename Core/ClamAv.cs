using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PzMods;

public sealed partial class ClamAv(string root, string? bundleFolder = null, string? scannerPath = null, string? databasePath = null) : IAntivirus
{
    private const string ReleaseEndpoint = "https://api.github.com/repos/Cisco-Talos/clamav/releases/latest";
    private const string ReleaseOrigin = "https://github.com/Cisco-Talos/clamav/releases/download/";
    private static readonly string Scanner = OperatingSystem.IsWindows() ? "clamscan.exe" : "clamscan";
    private static readonly string Updater = OperatingSystem.IsWindows() ? "freshclam.exe" : "freshclam";
    internal static readonly HttpClient Http = CreateClient();
    private readonly SemaphoreSlim setupLock = new(1, 1);
    private readonly string bundled = bundleFolder ?? Path.Combine(AppContext.BaseDirectory, "third-party", "ClamAV");
    private readonly string database = databasePath ?? Path.Combine(root, "database");
    private string? readyScanner;
    private DateTimeOffset nextCheck;
    private DateTimeOffset retrySetup;
    private string? setupError;

    public string Name => "ClamAV";

    public async Task Prepare(Action<string> progress, CancellationToken cancellationToken = default)
    {
        await setupLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var now = DateTimeOffset.UtcNow;
            if (readyScanner is not null && nextCheck > now)
                return;
            if (setupError is not null && retrySetup > now)
                throw new InvalidOperationException(setupError);
            if (scannerPath is not null || OperatingSystem.IsMacOS())
            {
                readyScanner = scannerPath ?? FindNativeScanner();
                nextCheck = now.AddHours(12);
                return;
            }

            Directory.CreateDirectory(root);
            var manifestFile = Path.Combine(root, "installation.json");
            var installed = Disk.Read<InstalledRelease?>(manifestFile, null);
            var current = GetInstalledScanner(installed);
            var bundledRelease = Disk.Read<ClamRelease?>(Path.Combine(bundled, "release.json"), null);
            if (bundledRelease is not null && (current is null || IsNewer(bundledRelease.Version, installed!.Version)))
            {
                ValidateRelease(bundledRelease);
                installed = await Install(bundledRelease, Path.Combine(bundled, bundledRelease.Archive), progress, cancellationToken).ConfigureAwait(false);
                Disk.Write(manifestFile, installed);
                current = GetInstalledScanner(installed);
            }

            var checkedRelease = Disk.Read(Path.Combine(root, "last-release-check.json"), DateTimeOffset.MinValue);
            if (current is null || checkedRelease.AddDays(1) < now)
            {
                try
                {
                    progress("Checking the official ClamAV release");
                    var latest = await Latest(cancellationToken).ConfigureAwait(false);
                    if (current is null || IsNewer(latest.Version, installed!.Version))
                    {
                        progress($"Downloading ClamAV {latest.Version}");
                        var download = Path.Combine(root, "download-" + Guid.NewGuid().ToString("N") + Path.GetExtension(latest.Archive));
                        try
                        {
                            await Download(latest, download, cancellationToken).ConfigureAwait(false);
                            installed = await Install(latest, download, progress, cancellationToken).ConfigureAwait(false);
                            Disk.Write(manifestFile, installed);
                            current = GetInstalledScanner(installed);
                        }
                        finally { File.Delete(download); }
                    }
                    Disk.Write(Path.Combine(root, "last-release-check.json"), now);
                }
                catch (HttpRequestException) when (current is not null)
                {
                    progress($"Using installed ClamAV {installed!.Version}. The release server is unavailable.");
                }
            }
            if (current is null || installed is null)
                throw new InvalidOperationException("ClamAV portable could not be installed.");
            await UpdateDefinitions(current, installed.Version, progress, cancellationToken).ConfigureAwait(false);
            readyScanner = current;
            nextCheck = now.AddHours(12);
            setupError = null;
        }
        catch (Exception error) when (error is IOException or HttpRequestException or InvalidDataException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            setupError = $"ClamAV setup needs attention: {error.Message}";
            retrySetup = DateTimeOffset.UtcNow.AddMinutes(5);
            throw new InvalidOperationException(setupError, error);
        }
        finally { setupLock.Release(); }
    }

    public async Task<string> Scan(string directory, CancellationToken cancellationToken = default)
    {
        await Prepare(_ => { }, cancellationToken).ConfigureAwait(false);
        List<string> options = ["--recursive=yes", "--scan-archive=yes", "--alert-encrypted=yes", "--alert-exceeds-max=yes", "--infected",
            // The stock limits stop at 100 MB, which large mods go past once unpacked
            "--max-filesize=2000M", "--max-scansize=4000M", "--max-scantime=600000"];
        if (!OperatingSystem.IsMacOS() || databasePath is not null)
            options.Add($"--database={database}");
        options.Add(Path.GetFullPath(directory));
        var report = await Run(readyScanner!, options, TimeSpan.FromMinutes(15), cancellationToken).ConfigureAwait(false);
        if (report.ExitCode == 1)
            throw new InvalidDataException($"ClamAV flagged this package.\n{report.Output}");
        if (report.ExitCode != 0 || !Regex.IsMatch(report.Output, @"(?m)^Scanned files:\s*[1-9][0-9]*\s*$"))
            throw new InvalidDataException($"ClamAV could not complete this package scan (exit {report.ExitCode}).\n{report.Output}");
        return report.Output;
    }

    private async Task UpdateDefinitions(string scanner, string version, Action<string> progress, CancellationToken cancellationToken)
    {
        var timestamp = Path.Combine(root, "definitions-checked.json");
        var lastUpdate = Disk.Read(timestamp, DateTimeOffset.MinValue);
        if (HasDefinitions() && lastUpdate.AddHours(12) > DateTimeOffset.UtcNow)
            return;
        Directory.CreateDirectory(database);
        var config = Path.Combine(root, "freshclam.conf");
        Disk.WriteText(config, "DatabaseMirror database.clamav.net\nTestDatabases yes\nConnectTimeout 15\nReceiveTimeout 90\n");
        progress($"Updating ClamAV {version} malware definitions");
        var updater = Path.Combine(Path.GetDirectoryName(scanner)!, Updater);
        var report = await Run(updater, [$"--config-file={config}", $"--datadir={database}"], TimeSpan.FromMinutes(8), cancellationToken).ConfigureAwait(false);
        if (report.ExitCode == 0 && HasDefinitions())
        {
            Disk.Write(timestamp, DateTimeOffset.UtcNow);
            return;
        }
        if (HasDefinitions())
        {
            progress("ClamAV definitions could not be refreshed. Using the installed database.");
            return;
        }
        throw new InvalidDataException($"FreshClam could not obtain the malware definitions.\n{report.Output}");
    }

    private bool HasDefinitions() => new[] { "main", "daily" }.All(name =>
        File.Exists(Path.Combine(database, name + ".cvd")) || File.Exists(Path.Combine(database, name + ".cld")));

    private string? GetInstalledScanner(InstalledRelease? installed)
    {
        if (installed is null || !Version.TryParse(installed.Version, out _))
            return null;
        var folder = Path.Combine(root, "engine-" + installed.Version);
        var scanner = Path.GetFullPath(Path.Combine(folder, installed.Scanner));
        return Under(folder, scanner) && File.Exists(scanner)
            && File.Exists(Path.Combine(Path.GetDirectoryName(scanner)!, Updater)) ? scanner : null;
    }

    private async Task<InstalledRelease> Install(ClamRelease release, string archive, Action<string> progress, CancellationToken cancellationToken)
    {
        progress($"Verifying ClamAV {release.Version}");
        await using (var input = File.OpenRead(archive))
        {
            if (input.Length != release.Bytes || !Convert.ToHexString(await SHA256.HashDataAsync(input, cancellationToken).ConfigureAwait(false))
                    .Equals(release.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The ClamAV package does not match its upstream SHA-256 and size.");
        }
        var target = Path.Combine(root, "engine-" + release.Version);
        var incoming = Path.Combine(root, "incoming-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(incoming);
        try
        {
            progress($"Installing ClamAV {release.Version}");
            if (archive.EndsWith(".deb", StringComparison.Ordinal))
                ExtractLinux(archive, incoming, cancellationToken);
            else
                await ExtractWindows(archive, incoming, cancellationToken).ConfigureAwait(false);
            var scanner = Directory.EnumerateFiles(incoming, Scanner, SearchOption.AllDirectories)
                .SingleOrDefault(path => File.Exists(Path.Combine(Path.GetDirectoryName(path)!, Updater)))
                ?? throw new InvalidDataException("The ClamAV release does not contain both the scanner and its updater.");
            var relative = Path.GetRelativePath(incoming, scanner);
            if (Directory.Exists(target))
                Directory.Move(target, target + "-old-" + Guid.NewGuid().ToString("N"));
            for (var attempt = 0; ; attempt++)
            {
                try { Directory.Move(incoming, target); break; }
                catch (IOException) when (attempt < 16 && !Directory.Exists(target))
                {
                    await Task.Delay(250, cancellationToken).ConfigureAwait(false);
                }
            }
            var status = await Run(Path.Combine(target, relative), ["--version"], TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
            if (status.ExitCode != 0 || !status.Output.StartsWith("ClamAV " + release.Version, StringComparison.Ordinal))
                throw new InvalidDataException($"The installed scanner did not identify itself as ClamAV {release.Version}.\n{status.Output}");
            return new(release.Version, relative);
        }
        finally
        {
            if (Directory.Exists(incoming))
                Directory.Delete(incoming, true);
        }
    }

    private static async Task ExtractWindows(string archive, string incoming, CancellationToken cancellationToken)
    {
        using var zip = ZipFile.OpenRead(archive);
        long expanded = 0;
        foreach (var entry in zip.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if ((expanded += entry.Length) > 3L * 1024 * 1024 * 1024)
                throw new InvalidDataException("The ClamAV archive exceeds the installation size limit.");
            var path = Path.GetFullPath(Path.Combine(incoming, entry.FullName));
            if (!Under(incoming, path))
                throw new InvalidDataException("The ClamAV archive contains a file outside its installation folder.");
            if (entry.Name.Length == 0)
            {
                Directory.CreateDirectory(path);
                continue;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await using var source = entry.Open();
            await using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
            await source.CopyToAsync(output, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Takes the scanner, its libraries and certificates out of the Debian package, so it needs no installing and works on any distribution.</summary>
    internal static void ExtractLinux(string archive, string incoming, CancellationToken cancellationToken)
    {
        using var file = File.OpenRead(archive);
        // A .deb is an ar archive: a magic line, then members with a 60 byte header each, padded to even lengths
        file.Position = 8;
        var header = new byte[60];
        var links = new Dictionary<string, string>(StringComparer.Ordinal);
        while (file.ReadAtLeast(header, header.Length, throwOnEndOfStream: false) == header.Length)
        {
            var name = Encoding.ASCII.GetString(header, 0, 16).TrimEnd(' ', '/');
            var size = long.Parse(Encoding.ASCII.GetString(header, 48, 10), System.Globalization.CultureInfo.InvariantCulture);
            if (name != "data.tar.gz")
            {
                file.Position += size + (size & 1);
                continue;
            }
            using var tar = new TarReader(new GZipStream(file, CompressionMode.Decompress));
            while (tar.GetNextEntry() is { } entry)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (LinuxFile().Match(entry.Name) is not { Success: true } match)
                    continue;
                var target = Path.Combine(incoming, match.Groups[1].Value);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                if (entry.EntryType == TarEntryType.SymbolicLink)
                    links[target] = Path.Combine(Path.GetDirectoryName(target)!, Path.GetFileName(entry.LinkName));
                else if (entry.DataStream is { } content)
                {
                    using (var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write))
                        content.CopyTo(output);
                    if (!OperatingSystem.IsWindows())
                        File.SetUnixFileMode(target, entry.Mode);
                }
            }
            // Programs look for a library by its short name
            foreach (var (link, first) in links)
            {
                var source = first;
                while (links.TryGetValue(source, out var next))
                    source = next;
                File.Copy(source, link);
            }
            return;
        }
        throw new InvalidDataException("The ClamAV package has no program files.");
    }

    [GeneratedRegex(@"^\./usr/local/((?:bin/(?:clamscan|freshclam)|lib/lib\w+\.so\.\d+(?:\.\d+\.\d+)?|etc/certs/\w+\.crt))$")]
    private static partial Regex LinuxFile();

    private static async Task<ClamRelease> Latest(CancellationToken cancellationToken)
    {
        using var response = await Http.GetAsync(ReleaseEndpoint, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var input = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var metadata = await JsonDocument.ParseAsync(input, cancellationToken: cancellationToken).ConfigureAwait(false);
        var release = metadata.RootElement;
        var tag = release.GetProperty("tag_name").GetString() ?? "";
        var version = tag.StartsWith("clamav-", StringComparison.Ordinal) ? tag[7..] : "";
        var name = ArchiveName(version);
        foreach (var asset in release.GetProperty("assets").EnumerateArray())
        {
            if (asset.GetProperty("name").GetString() != name)
                continue;
            var checksum = asset.GetProperty("digest").GetString() ?? "";
            var download = asset.GetProperty("browser_download_url").GetString();
            if (!checksum.StartsWith("sha256:", StringComparison.Ordinal) || download != $"{ReleaseOrigin}{tag}/{name}")
                throw new InvalidDataException("The upstream ClamAV release does not have a verified portable asset URL and SHA-256.");
            var latest = new ClamRelease(version, name, checksum[7..], asset.GetProperty("size").GetInt64());
            ValidateRelease(latest);
            return latest;
        }
        throw new InvalidDataException("The latest official ClamAV release has no Windows portable archive for this architecture.");
    }

    private static async Task Download(ClamRelease release, string destination, CancellationToken cancellationToken)
    {
        using var response = await Http.GetAsync($"{ReleaseOrigin}clamav-{release.Version}/{release.Archive}",
            HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var input = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write);
        var buffer = new byte[256 * 1024];
        long length = 0;
        int count;
        while ((count = await input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            if ((length += count) > release.Bytes)
                throw new InvalidDataException("The ClamAV download is larger than the official release asset.");
            await output.WriteAsync(buffer.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
        }
    }

    private static void ValidateRelease(ClamRelease release)
    {
        if (!Version.TryParse(release.Version, out _) || release.Archive != ArchiveName(release.Version)
            || release.Sha256.Length != 64 || !release.Sha256.All(Uri.IsHexDigit) || release.Bytes is <= 0 or > 1_000_000_000)
            throw new InvalidDataException("Invalid ClamAV portable release metadata.");
    }

    private static string ArchiveName(string version) => OperatingSystem.IsLinux()
        ? $"clamav-{version}.linux.{(RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "aarch64" : "x86_64")}.deb"
        : $"clamav-{version}.win.{RuntimeInformation.ProcessArchitecture switch
    {
        Architecture.Arm64 => "arm64",
        Architecture.X64 => "x64",
        Architecture.X86 => "win32",
        _ => throw new PlatformNotSupportedException("No ClamAV portable package for this Windows architecture.")
    }}.zip";

    private static string FindNativeScanner()
    {
        var locations = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Concat(["/opt/homebrew/bin", "/usr/local/clamav/bin", "/usr/local/bin", "/usr/bin"]);
        return locations.Where(Path.IsPathFullyQualified).Select(location => Path.Combine(location, "clamscan")).FirstOrDefault(File.Exists)
            ?? throw new InvalidOperationException("ClamAV was not found. Install clamscan through your platform package manager.");
    }

    internal static async Task<CommandReport> Run(string executable, IEnumerable<string> arguments, TimeSpan timeout, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var process = new Process { StartInfo = new(executable) { UseShellExecute = false, CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(executable)!, RedirectStandardOutput = true, RedirectStandardError = true } };
        process.StartInfo.Environment["LC_ALL"] = "C";
        // The Linux package expects to be in /usr/local
        var package = Path.GetDirectoryName(Path.GetDirectoryName(executable)) ?? "";
        if (File.Exists(Path.Combine(package, "etc", "certs", "clamav.crt")))
        {
            process.StartInfo.Environment["LD_LIBRARY_PATH"] = Path.Combine(package, "lib");
            process.StartInfo.Environment["CVD_CERTS_DIR"] = Path.Combine(package, "etc", "certs");
        }
        foreach (var argument in arguments)
            process.StartInfo.ArgumentList.Add(argument);
        process.Start();
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(timeout);
        try { await process.WaitForExitAsync(limit.Token).ConfigureAwait(false); }
        catch (OperationCanceledException)
        {
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) when (process.HasExited) { }
            }
            await process.WaitForExitAsync().ConfigureAwait(false);
            await Task.WhenAll(stdout, stderr).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            throw new IOException($"{Path.GetFileName(executable)} timed out.");
        }
        return new(process.ExitCode, ((await stdout.ConfigureAwait(false)) + "\n" + (await stderr.ConfigureAwait(false))).Trim());
    }

    private static bool Under(string folder, string path) => path.StartsWith(Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)) + Path.DirectorySeparatorChar,
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static bool IsNewer(string left, string right) => Version.TryParse(left, out var a) && Version.TryParse(right, out var b) && a > b;

    private static HttpClient CreateClient()
    {
        var http = new HttpClient { Timeout = TimeSpan.FromMinutes(6) };
        http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("KnoxWard", "1.0"));
        return http;
    }

    private sealed record ClamRelease(string Version, string Archive, string Sha256, long Bytes);
    private sealed record InstalledRelease(string Version, string Scanner);
    internal sealed record CommandReport(int ExitCode, string Output);
}
