using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;

namespace PzMods;

/// <summary>
/// Replaces KnoxWard with a newer version. Its own files are in use while it runs, so the new version does the replacing
/// from where it was unpacked, once the old one has closed.
/// </summary>
public static class SelfUpdate
{
    public const string Option = "--install";
    private const string Program = "KnoxWard";

    /// <summary>The folder KnoxWard was extracted to, or null if this copy isn't one that can be replaced.</summary>
    public static string? Root
    {
        get
        {
            var folder = new DirectoryInfo(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory));
            var root = OperatingSystem.IsWindows() ? folder.Parent : folder;
            return root is not null && File.Exists(Path.Combine(root.FullName, OperatingSystem.IsWindows() ? "KnoxWard.cmd" : Program))
                && File.Exists(Path.Combine(folder.FullName, "guard", "KnoxWardGuard.jar")) && Writable(root.FullName) ? root.FullName : null;
        }
    }

    /// <summary>How to start the copy of KnoxWard in a folder. Windows runs it with the .NET that comes with it.</summary>
    public static ProcessStartInfo Command(string root, params string[] arguments)
    {
        var libs = Path.Combine(root, "libs");
        var info = OperatingSystem.IsWindows() ? new ProcessStartInfo(Path.Combine(libs, "runtime", "dotnet.exe"), [Path.Combine(libs, "KnoxWard.dll"), .. arguments])
            : new ProcessStartInfo(Path.Combine(root, Program), arguments);
        info.UseShellExecute = false;
        info.CreateNoWindow = true;
        info.WorkingDirectory = root;
        return info;
    }

    /// <summary>Downloads a version and unpacks it, ready to install. Returns where it is.</summary>
    public static async Task<string> Download(NewVersion version, string data, Action<int> progress, CancellationToken cancellationToken = default)
    {
        var folder = Path.Combine(data, "update");
        var ready = Path.Combine(folder, version.Version);
        if (Directory.Exists(ready))
            return ready;
        Clean(data);
        Directory.CreateDirectory(folder);
        var package = Path.Combine(folder, version.File);
        try
        {
            using (var response = await ClamAv.Http.GetAsync(version.Download, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false))
            {
                response.EnsureSuccessStatusCode();
                await using var input = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                await using var output = File.Create(package);
                var buffer = new byte[128 * 1024];
                long received = 0;
                for (int count, shown = -1; (count = await input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0;)
                {
                    if ((received += count) > version.Size)
                        throw new InvalidDataException("The update is larger than it should be.");
                    await output.WriteAsync(buffer.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
                    if ((int)(received * 100 / version.Size) is var percent && percent != shown)
                        progress(shown = percent);
                }
            }
            await using (var file = File.OpenRead(package))
                if (file.Length != version.Size || !Convert.ToHexString(await SHA256.HashDataAsync(file, cancellationToken).ConfigureAwait(false))
                        .Equals(version.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("The update was damaged on the way.");

            var unpacking = ready + "-unpacking";
            Directory.CreateDirectory(unpacking);
            if (OperatingSystem.IsWindows())
                ZipFile.ExtractToDirectory(package, unpacking);
            else
            {
                await using var compressed = new GZipStream(File.OpenRead(package), CompressionMode.Decompress);
                await TarFile.ExtractToDirectoryAsync(compressed, unpacking, overwriteFiles: false, cancellationToken).ConfigureAwait(false);
            }
            // The Linux archive has everything in a folder of its own
            var inner = Path.Combine(unpacking, Program);
            var content = Directory.Exists(inner) ? inner : unpacking;
            if (!File.Exists(Command(content).FileName))
                throw new InvalidDataException("The update is incomplete.");
            Directory.Move(content, ready);
            return ready;
        }
        finally { File.Delete(package); }
    }

    /// <summary>Starts the new version, which waits for this one to close and then takes its place.</summary>
    public static void Begin(string ready, string root, bool restart)
        => Process.Start(Command(ready, Option, root, Environment.ProcessId.ToString(), restart ? "restart" : "close"))?.Dispose();

    /// <summary>The new version's side of it: the folder to replace, the process to wait for, and whether to open afterwards.</summary>
    public static int Run(string[] arguments)
    {
        if (arguments is not [var root, var id, var after] || !int.TryParse(id, out var process))
            return 2;
        try
        {
            using var old = Process.GetProcessById(process);
            if (!old.WaitForExit(60_000))
                return 3;
        }
        catch (ArgumentException) { }
        var source = OperatingSystem.IsWindows() ? Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory))! : Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
        var replaced = true;
        try { Replace(source, root); }
        // The old version was put back, so open that
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { replaced = false; }
        if (after == "restart")
            Process.Start(Command(root))?.Dispose();
        return replaced ? 0 : 1;
    }

    /// <summary>Puts the new files in place, or leaves everything as it was.</summary>
    public static void Replace(string source, string root)
    {
        const string suffix = ".old";
        var moved = new List<string>();
        try
        {
            foreach (var item in Directory.EnumerateFileSystemEntries(source))
            {
                var target = Path.Combine(root, Path.GetFileName(item));
                Remove(target + suffix);
                if (Path.Exists(target))
                    Retry(() => Directory.Move(target, target + suffix));
                moved.Add(target);
                Copy(item, target);
            }
        }
        catch
        {
            foreach (var target in moved)
            {
                Remove(target);
                if (Path.Exists(target + suffix))
                    Directory.Move(target + suffix, target);
            }
            throw;
        }
        foreach (var target in moved)
        {
            // Nothing uses these any more, so leftovers do no harm
            try { Remove(target + suffix); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>Removes what an earlier update left behind.</summary>
    public static void Clean(string data)
    {
        try
        {
            // Moved first, so an update that is still in use stays whole instead of losing half its files
            var former = Path.Combine(data, "update");
            if (Directory.Exists(former))
                Directory.Move(former, Path.Combine(data, "old-update-" + Guid.NewGuid().ToString("N")));
            foreach (var folder in Directory.Exists(data) ? Directory.GetDirectories(data, "old-update-*") : [])
                Remove(folder);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private static void Copy(string source, string target)
    {
        // Keeps the permission to run on Linux
        if (File.Exists(source))
        {
            File.Copy(source, target);
            return;
        }
        Directory.CreateDirectory(target);
        foreach (var item in Directory.EnumerateFileSystemEntries(source))
            Copy(item, Path.Combine(target, Path.GetFileName(item)));
    }

    private static void Remove(string path)
    {
        if (Directory.Exists(path))
            Directory.Delete(path, true);
        else
            File.Delete(path);
    }

    // Antivirus and indexing can hold a file for a moment after a program closes
    private static void Retry(Action action)
    {
        for (var attempt = 0; ; attempt++)
        {
            try { action(); return; }
            catch (Exception error) when (attempt < 40 && error is IOException or UnauthorizedAccessException) { Thread.Sleep(250); }
        }
    }

    private static bool Writable(string folder)
    {
        var test = Path.Combine(folder, $".knoxward-{Environment.ProcessId}");
        try
        {
            File.WriteAllText(test, "");
            File.Delete(test);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }
}
