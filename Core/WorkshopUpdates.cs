using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PzMods;

/// <summary>
/// Finds Workshop mods with a newer version and has Steam download it. Steam only updates mods by itself when it starts
/// the game, which can leave them behind.
/// </summary>
public static partial class WorkshopUpdates
{
    public const string Option = "--update-mods";
    private const string Details = "https://api.steampowered.com/ISteamRemoteStorage/GetPublishedFileDetails/v1/";

    /// <summary>The Workshop items that have an update. Only item numbers are sent to Steam.</summary>
    public static async Task<IReadOnlyList<string>> Find(CancellationToken cancellationToken = default)
    {
        var installed = Discovery.SteamLibraries().Select(library => Path.Combine(library, "steamapps", "workshop", $"appworkshop_{Discovery.AppId}.acf"))
            .Where(File.Exists).SelectMany(file => Installed(File.ReadAllText(file))).DistinctBy(item => item.Id).ToArray();
        var outdated = new List<string>();
        foreach (var group in installed.Chunk(100))
        {
            var fields = group.Select((item, place) => KeyValuePair.Create($"publishedfileids[{place}]", item.Id)).Prepend(new("itemcount", group.Length.ToString()));
            using var response = await ClamAv.Http.PostAsync(Details, new FormUrlEncodedContent(fields), cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            outdated.AddRange(Outdated(await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false), group));
        }
        return outdated;
    }

    public sealed record Item(string Id, long Updated, string Manifest);

    /// <summary>Steam's own list of what it has installed.</summary>
    public static IReadOnlyList<Item> Installed(string list)
    {
        var start = list.IndexOf("\"WorkshopItemsInstalled\"", StringComparison.Ordinal);
        var end = list.IndexOf("\"WorkshopItemDetails\"", StringComparison.Ordinal);
        return start < 0 ? [] : InstalledItem().Matches(end < start ? list[start..] : list[start..end])
            .Select(match => new Item(match.Groups[1].Value, long.Parse(match.Groups[2].Value), match.Groups[3].Value)).ToArray();
    }

    /// <summary>Both have to differ: a new description changes the date, and game branches can have their own files.</summary>
    public static IEnumerable<string> Outdated(string response, IEnumerable<Item> installed)
    {
        var items = installed.ToDictionary(item => item.Id);
        using var json = JsonDocument.Parse(response);
        var found = new List<string>();
        foreach (var details in json.RootElement.GetProperty("response").GetProperty("publishedfiledetails").EnumerateArray())
            if (details.TryGetProperty("time_updated", out var updated) && details.TryGetProperty("hcontent_file", out var manifest)
                && items.GetValueOrDefault(details.GetProperty("publishedfileid").GetString() ?? "") is { } item
                && updated.GetInt64() > item.Updated && manifest.GetString() != item.Manifest)
                found.Add(item.Id);
        return found;
    }

    /// <summary>Has Steam download these items. Steam ties this to a running program, so it happens in one that ends afterwards. Returns the items that failed.</summary>
    public static async Task<IReadOnlyList<string>> Update(string game, IReadOnlyCollection<string> items, Action<string> progress, CancellationToken cancellationToken)
    {
        var info = SelfUpdate.Root is { } root ? SelfUpdate.Command(root, [Option, game, .. items])
            : new ProcessStartInfo(Environment.ProcessPath!, [.. File.Exists(Path.Combine(AppContext.BaseDirectory, "KnoxWard.dll"))
                ? new[] { Path.Combine(AppContext.BaseDirectory, "KnoxWard.dll") } : [], Option, game, .. items]) { UseShellExecute = false, CreateNoWindow = true };
        info.RedirectStandardOutput = true;
        info.Environment["SteamAppId"] = info.Environment["SteamGameId"] = Discovery.AppId;
        using var process = Process.Start(info) ?? throw new IOException("The mod updater could not be started.");
        var left = items.ToHashSet();
        var problem = "";
        try
        {
            while (await process.StandardOutput.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
            {
                if (line.StartsWith("done ", StringComparison.Ordinal))
                    left.Remove(line[5..]);
                else if (line.StartsWith("problem ", StringComparison.Ordinal))
                    problem = line[8..];
                progress($"Steam is updating your mods  ({items.Count - left.Count} of {items.Count})");
            }
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        return problem.Length != 0 ? throw new IOException(problem) : [.. left];
    }

    /// <summary>The program that talks to Steam, through the library that comes with the game.</summary>
    public static int Run(string[] arguments)
    {
        if (arguments is not [var game, .. var items])
            return 2;
        try
        {
            var name = OperatingSystem.IsWindows() ? "steam_api64.dll" : "libsteam_api.so";
            var file = new[] { "", "linux64", "natives", "..", Path.Combine("..", "linux64") }.Select(folder => Path.Combine(game, folder, name)).FirstOrDefault(File.Exists)
                ?? throw new IOException("The game's Steam library was not found.");
            using var steam = new Steam(file);
            if (items.Length != 0)
                steam.Update([.. items.Select(ulong.Parse)]);
            return 0;
        }
        catch (Exception error) when (error is IOException or DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            Console.WriteLine("problem " + error.Message.ReplaceLineEndings(" "));
            return 1;
        }
    }

    private sealed class Steam(string file) : IDisposable
    {
        private const int DownloadResult = 3406, Success = 1;
        private readonly IntPtr library = NativeLibrary.Load(file);
        private bool open;

        private T Call<T>(string name) where T : Delegate => Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(library, "SteamAPI_" + name));

        internal void Update(IReadOnlyCollection<ulong> items)
        {
            // Its name has the version of the game's Steam library in it
            var workshop = Enumerable.Range(10, 40).Reverse().Select(version => $"SteamAPI_SteamUGC_v{version:000}")
                .Select(name => NativeLibrary.TryGetExport(library, name, out var address) ? address : IntPtr.Zero).FirstOrDefault(address => address != IntPtr.Zero);
            if (workshop == IntPtr.Zero)
                throw new EntryPointNotFoundException("This version of the game can't update mods from here. Start it once from Steam instead.");
            var download = Call<Download>("ISteamUGC_DownloadItem");
            var run = Call<Pipe>("ManualDispatch_RunFrame");
            var next = Call<Next>("ManualDispatch_GetNextCallback");
            var free = Call<Pipe>("ManualDispatch_FreeLastCallback");

            var reason = new byte[1024];
            if (Call<Init>("InitFlat")(reason) != 0)
                throw new IOException("Steam isn't running, or isn't signed in. " + Encoding.UTF8.GetString(reason).TrimEnd('\0'));
            open = true;
            Call<Action0>("ManualDispatch_Init")();
            var pipe = Call<GetPipe>("GetHSteamPipe")();
            var self = Marshal.GetDelegateForFunctionPointer<GetInterface>(workshop)();
            var left = items.Where(item => download(self, item, 1)  != 0).ToHashSet();
            for (var limit = Stopwatch.StartNew(); left.Count != 0 && limit.Elapsed < TimeSpan.FromMinutes(30);)
            {
                run(pipe);
                while (next(pipe, out var message) != 0)
                {
                    if (message.Kind == DownloadResult)
                    {
                        // Steam packs its messages to 4 bytes everywhere but Windows
                        var offset = OperatingSystem.IsWindows() ? 8 : 4;
                        var item = (ulong)Marshal.ReadInt64(message.Data, offset);
                        if (left.Remove(item) && Marshal.ReadInt32(message.Data, offset + 8) == Success)
                            Console.WriteLine($"done {item}");
                    }
                    free(pipe);
                }
                Thread.Sleep(100);
            }
        }

        public void Dispose()
        {
            if (open)
                Call<Action0>("Shutdown")();
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Message
        {
            public int User;
            public int Kind;
            public IntPtr Data;
            public int Size;
        }

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int Init(byte[] reason);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void Action0();
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int GetPipe();
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void Pipe(int pipe);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate byte Next(int pipe, out Message message);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr GetInterface();
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate byte Download(IntPtr self, ulong item, byte first);
    }

    [GeneratedRegex("\"(\\d+)\"\\s*\\{\\s*\"size\"\\s*\"\\d+\"\\s*\"timeupdated\"\\s*\"(\\d+)\"\\s*\"manifest\"\\s*\"(-?\\d+)\"")]
    private static partial Regex InstalledItem();
}
