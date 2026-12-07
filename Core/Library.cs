using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace PzMods;

public sealed record PackageFile(string Relative, string Path);

internal static class PackageFiles
{
    internal static IEnumerable<PackageFile> List(string root)
    {
        var attributes = File.GetAttributes(root);
        RejectLink(root, attributes);
        if ((attributes & FileAttributes.Directory) == 0)
            return [new(Path.GetFileName(root), root)];
        return Walk(root).OrderBy(file => file.Relative, StringComparer.Ordinal);

        IEnumerable<PackageFile> Walk(string directory)
        {
            foreach (var path in Directory.EnumerateFileSystemEntries(directory))
            {
                var entry = File.GetAttributes(path);
                RejectLink(path, entry);
                if ((entry & FileAttributes.Directory) != 0)
                {
                    foreach (var child in Walk(path))
                        yield return child;
                }
                else
                    yield return new(Path.GetRelativePath(root, path), path);
            }
        }
    }

    internal static string Digest(string root, CancellationToken cancellationToken = default)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[128 * 1024];
        foreach (var file in List(root))
        {
            cancellationToken.ThrowIfCancellationRequested();
            hash.AppendData(Encoding.UTF8.GetBytes(file.Relative.Replace('\\', '/') + '\0'));
            using var stream = File.OpenRead(file.Path);
            using var fileHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            int count;
            while ((count = stream.Read(buffer)) != 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                fileHash.AppendData(buffer.AsSpan(0, count));
            }
            hash.AppendData(fileHash.GetHashAndReset());
        }
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    internal static void Copy(string source, string destination, CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(destination);
        foreach (var file in List(source))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var target = Path.Combine(destination, file.Relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            if (!cancellationToken.CanBeCanceled)
                File.Copy(file.Path, target, true);
            else
            {
                using var input = File.OpenRead(file.Path);
                using var output = File.Create(target);
                input.CopyToAsync(output, cancellationToken).GetAwaiter().GetResult();
            }
        }
    }

    internal static void RejectLink(string path, FileAttributes attributes)
    {
        if ((attributes & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException($"Package contains a link or junction: {path}");
    }
}

internal static class Disk
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    internal static T Read<T>(string path, T fallback) => File.Exists(path)
        ? JsonSerializer.Deserialize<T>(File.ReadAllText(path), Options) ?? fallback : fallback;

    internal static void Write<T>(string path, T value) => WriteText(path, JsonSerializer.Serialize(value, Options));

    internal static void WriteText(string path, string value)
    {
        var directory = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(directory);
        var temporary = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            File.WriteAllText(temporary, value);
            File.Move(temporary, path, true);
        }
        finally { File.Delete(temporary); }
    }
}

public enum VersionDecision { Pending, Approved, Denied }

public sealed record Revision(Mod Mod, string Digest, DateTimeOffset CheckedAt, string Antivirus, Finding[] Findings,
    VersionDecision Decision = VersionDecision.Pending, string? Scanner = null, bool AntivirusSkipped = false, int Report = 0, bool InPlace = false);

/// <summary>A mod that won't load this time. Review is set when the player hasn't decided about this version yet.</summary>
public sealed record SkippedMod(LibraryEntry Entry, string Reason, Revision? Review = null, bool Refused = false);

public sealed record Selection(IReadOnlyList<Revision> Versions, IReadOnlyList<SkippedMod> Skipped);

public sealed class LibraryEntry
{
    public required Mod Mod { get; set; }
    public string? Latest { get; set; }
    public string? Issue { get; set; }
    public bool Missing { get; set; }
    /// <summary>When the mod first showed up in the library.</summary>
    public DateTimeOffset? Added { get; set; }
    public ConcurrentDictionary<string, Revision> Revisions { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public Revision? Current => Latest is null ? null : Revisions.GetValueOrDefault(Latest);
}

public sealed class Profile
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "Default";
    public bool Strict { get; set; }
    /// <summary>Null until the player has been asked.</summary>
    public bool? ShareSaves { get; set; }
    public bool Internet { get; set; }
    public Dictionary<string, string?> Enabled { get; init; } = [];
    /// <summary>The save and mods the player chose not to add, so they aren't asked every time.</summary>
    public string? NotAdded { get; set; }
    /// <summary>The player's load order. Empty until they change it.</summary>
    public List<string> Order { get; set; } = [];
    /// <summary>Mods the player set to load after another, as "later|earlier" keys. Autosort keeps these.</summary>
    public List<string> Rules { get; set; } = [];
    /// <summary>Conflicts the player marked as fine, by Conflict.Id.</summary>
    public HashSet<string> Ignored { get; set; } = [];
    /// <summary>The mods that caused errors in the last game session, most first.</summary>
    public List<ModErrors> Errors { get; set; } = [];
    /// <summary>How the mod library is sorted for this profile.</summary>
    public ModSort Sort { get; set; }
}

public enum ModSort { EnabledFirst, Name, NameDescending, Newest, Oldest, Type, Status }

public sealed class LibraryState
{
    public string? Game { get; set; }
    public string? SteamProfile { get; set; }
    public string? SelectedProfile { get; set; }
    public bool ScansPaused { get; set; }
    public bool SkipLuaMods { get; set; } = true;
    public bool AutoUpdate { get; set; } = true;
    /// <summary>Whether the first profile was offered the normal game's mods.</summary>
    public bool Started { get; set; }
    public bool InAppMenu { get; set; } = true;
    /// <summary>The game build from the newest game log, such as 42.23.0.</summary>
    public string? GameBuild { get; set; }
    public List<Profile> Profiles { get; init; } = [new()];
    /// <summary>Mods the player removed while their files were still there, kept out of the library until restored.</summary>
    public HashSet<string> Removed { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public ConcurrentDictionary<string, LibraryEntry> Entries { get; init; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class Library(string root, IAntivirus scanner)
{
    public LibraryState State { get; } = Disk.Read(Path.Combine(root, "library.json"), new LibraryState());
    public string Root => root;
    public string ScannerName => scanner.Name;
    public Task PrepareScanner(Action<string> progress, CancellationToken cancellationToken = default) => scanner.Prepare(progress, cancellationToken);
    public string SourceDigest(LibraryEntry entry) => PackageFiles.Digest(entry.Mod.Source);
    public void Save() => Disk.Write(Path.Combine(root, "library.json"), State);
    public string ProfileFolder(Profile profile) => Path.Combine(root, "profiles", profile.Id);

    public void Import(DiscoveryResult discovery)
    {
        State.Game ??= discovery.Game;
        foreach (var mod in discovery.Mods)
        {
            if (State.Removed.Contains(mod.Key))
                continue;
            if (State.Entries.TryGetValue(mod.Key, out var entry))
                entry.Mod = mod;
            else
                State.Entries.TryAdd(mod.Key, new() { Mod = mod, Added = DateTimeOffset.Now });
        }
        foreach (var entry in State.Entries.Values)
        {
            entry.Missing = !File.Exists(entry.Mod.Source) && !Directory.Exists(entry.Mod.Source);
            // Entries from before Added existed get the age of their files, which is close enough for sorting
            entry.Added ??= Installed(entry.Mod.Source);
        }
        Save();
    }

    private static DateTimeOffset Installed(string source)
    {
        var info = Directory.Exists(source) ? new DirectoryInfo(source) : (FileSystemInfo)new FileInfo(source);
        return info.Exists ? new DateTimeOffset(info.CreationTimeUtc < info.LastWriteTimeUtc ? info.CreationTimeUtc : info.LastWriteTimeUtc) : DateTimeOffset.Now;
    }

    /// <summary>
    /// Takes mods out of the library and every profile, with KnoxWard's copies of them. Mod files still on disk are
    /// left alone and stay out of the library until <see cref="Restore"/>; mods whose files are gone are just forgotten.
    /// </summary>
    public int Remove(IEnumerable<LibraryEntry> entries)
    {
        var count = 0;
        foreach (var entry in entries.ToArray())
        {
            if (!State.Entries.TryRemove(entry.Mod.Key, out _))
                continue;
            count++;
            if (!entry.Missing)
                State.Removed.Add(entry.Mod.Key);
            foreach (var profile in State.Profiles)
            {
                profile.Enabled.Remove(entry.Mod.Key);
                profile.Order.Remove(entry.Mod.Key);
                profile.Rules.RemoveAll(rule => rule.Split('|').Contains(entry.Mod.Key));
            }
            try
            {
                if (Directory.Exists(Packages(entry.Mod.Key)))
                    Directory.Delete(Packages(entry.Mod.Key), true);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
        Save();
        return count;
    }

    /// <summary>Lets removed mods back in; the next Find new mods picks them up.</summary>
    public int Restore()
    {
        var count = State.Removed.Count;
        State.Removed.Clear();
        Save();
        return count;
    }

    /// <summary>Moves the profile's folder, saves included, to the Recycle Bin. The normal game's saves stay where they are.</summary>
    public void Delete(Profile profile, string? home = null)
    {
        if (State.Profiles.Count < 2)
            throw new InvalidOperationException("KnoxWard needs at least one profile.");
        if (Directory.Exists(ProfileFolder(profile)))
        {
            // Takes out the links to shared saves, so nothing can follow them
            profile.ShareSaves = false;
            ProfileSaves.Apply(this, profile, home);
            GameLaunch.RemoveLinks(Path.Combine(ProfileFolder(profile), "game", "mods"));
            Trash.Move(ProfileFolder(profile));
        }
        State.Profiles.Remove(profile);
        if (State.SteamProfile == profile.Id)
            State.SteamProfile = null;
        Save();
    }

    public void Decide(LibraryEntry entry, Revision revision, bool approve)
    {
        entry.Revisions[revision.Digest] = revision with { Decision = approve ? VersionDecision.Approved : VersionDecision.Denied };
        Save();
    }

    public string Snapshot(Revision revision)
    {
        if (revision.Digest.Length != 64 || !revision.Digest.All(Uri.IsHexDigit))
            throw new InvalidDataException("Invalid snapshot ID.");
        return Path.Combine(Packages(revision.Mod.Key), revision.Digest);
    }

    /// <summary>Where to copy a mod from: the checked copy, or its own folder when it isn't checked.</summary>
    internal string Files(Revision revision) => revision.InPlace ? revision.Mod.Source : Snapshot(revision);

    /// <summary>A mod with no code in it loads straight from its own folder, unless the player or an earlier scan blocked it.</summary>
    public bool SkipsScan(LibraryEntry entry) => State.SkipLuaMods && entry.Mod.LuaOnly && entry.Issue is null
        && entry.Current?.Decision != VersionDecision.Denied;

    public Task<Revision> Refresh(LibraryEntry entry, Action<string> progress, CancellationToken cancellationToken = default, bool allowNewScan = true)
        => RefreshCore(entry, progress, cancellationToken, allowNewScan, null);

    public Task<Revision> AllowWithoutScan(LibraryEntry entry, string confirmedDigest, Action<string> progress)
        => RefreshCore(entry, progress, CancellationToken.None, false, confirmedDigest);

    private async Task<Revision> RefreshCore(LibraryEntry entry, Action<string> progress, CancellationToken cancellationToken,
        bool allowNewScan, string? confirmedDigest)
    {
        var mod = entry.Mod;
        try
        {
            var digest = PackageFiles.Digest(mod.Source, cancellationToken);
            if (confirmedDigest is not null && digest != confirmedDigest)
                throw new IOException("The mod changed after the warning was shown. Review the new version first.");
            var previous = entry.Latest;
            entry.Latest = digest;
            entry.Missing = false;
            entry.Revisions.TryGetValue(digest, out var cached);
            if (confirmedDigest is null && digest == previous && cached is not null && HasCurrentResult(cached)
                && Directory.Exists(Snapshot(cached)) && PackageFiles.Digest(Snapshot(cached), cancellationToken) == digest)
            {
                entry.Issue = null;
                return cached;
            }
            if (!allowNewScan && confirmedDigest is null)
                throw new ScanPausedException($"{mod.Name} needs an antivirus scan. Resume scans or explicitly allow this version without one.");

            progress(confirmedDigest is null ? $"Scanning {mod.Name} with {scanner.Name}" : $"Checking the exact version of {mod.Name}");
            var packageRoot = Packages(mod.Key);
            var stage = Path.Combine(packageRoot, "incoming-" + Guid.NewGuid().ToString("N"));
            var payload = Path.Combine(stage, "files");
            try
            {
                PackageFiles.Copy(mod.Source, payload, cancellationToken);
                if (PackageFiles.Digest(payload, cancellationToken) != digest)
                    throw new IOException("The source changed while it was being copied. Try again after the update completes.");
                var report = confirmedDigest is null
                    ? await scanner.Scan(payload, cancellationToken).ConfigureAwait(false)
                    : "Antivirus scan skipped at the user's request.";
                var findings = Inspection.Inspect(payload, cancellationToken);
                ValidatePackage(mod, payload);
                if (PackageFiles.Digest(payload, cancellationToken) != digest)
                    throw new IOException("The package changed while it was being scanned.");
                cancellationToken.ThrowIfCancellationRequested();
                var decision = confirmedDigest is not null ? VersionDecision.Approved
                    : previous == digest && cached is not null ? cached.Decision
                    : mod.Kind == ModKind.Game && findings.Count == 0 ? VersionDecision.Approved : VersionDecision.Pending;
                var result = new Revision(mod, digest, DateTimeOffset.UtcNow, report, [.. findings],
                    decision, confirmedDigest is null ? scanner.Name : null, confirmedDigest is not null, Inspection.Report);
                var destination = Snapshot(result);
                if (Directory.Exists(destination))
                {
                    if (PackageFiles.Digest(destination) != digest)
                        Directory.Move(destination, Path.Combine(packageRoot, "invalid-" + Guid.NewGuid().ToString("N")));
                }
                if (!Directory.Exists(destination))
                    Directory.Move(payload, destination);
                entry.Revisions[digest] = result;
                entry.Issue = null;
                return result;
            }
            finally
            {
                if (Directory.Exists(stage))
                    Directory.Delete(stage, true);
            }
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException
                                            or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            entry.Missing = !File.Exists(mod.Source) && !Directory.Exists(mod.Source);
            entry.Issue = error.Message;
            throw;
        }
        finally { Save(); }
    }

    /// <summary>
    /// The PZO mod from the Workshop, or a local copy of it. The engine in the game folder is found separately.
    /// </summary>
    public LibraryEntry? Optimiser => State.Entries.Values.Where(entry => !entry.Missing
        && entry.Mod.ModId.Equals(Discovery.OptimiserId, StringComparison.OrdinalIgnoreCase))
        .OrderByDescending(entry => entry.Mod.WorkshopId is not null).FirstOrDefault();

    public LibraryEntry? OptimiserEngine => State.Game is null ? null : State.Entries.GetValueOrDefault(Discovery.OptimiserKey(State.Game));

    /// <summary>The mods that can't run, with the IDs of what isn't installed. Covers what their dependencies need too.</summary>
    public IReadOnlyDictionary<string, string[]> MissingDependencies()
    {
        var installed = State.Entries.Values.Where(entry => entry.Mod.Package && !entry.Missing)
            .ToLookup(entry => entry.Mod.ModId, entry => entry.Mod, StringComparer.OrdinalIgnoreCase);
        var result = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in State.Entries.Values.Where(entry => !entry.Missing))
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var missing = new List<string>();
            Follow(entry.Mod);
            if (missing.Count != 0)
                result[entry.Mod.Key] = [.. missing];

            void Follow(Mod mod)
            {
                foreach (var id in mod.Requires.Where(seen.Add))
                {
                    if (installed[id].FirstOrDefault() is { } dependency)
                        Follow(dependency);
                    else
                        missing.Add(id);
                }
            }
        }
        return result;
    }

    /// <summary>
    /// Enables these mods, except second copies of a mod and mods that can't find what they need: either would stop the profile from launching.
    /// </summary>
    public (int Added, int LeftOut) EnableAll(Profile profile, IEnumerable<LibraryEntry> entries)
    {
        var result = EnableAvailable(profile, entries);
        Save();
        return result;
    }

    internal (int Added, int LeftOut) EnableAvailable(Profile profile, IEnumerable<LibraryEntry> entries, Func<LibraryEntry, bool>? canUse = null)
    {
        var ids = profile.Enabled.Keys.Select(key => State.Entries.GetValueOrDefault(key)?.Mod).OfType<Mod>()
            .Where(mod => mod.Package).Select(mod => mod.ModId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var wanted = entries.Where(entry => !profile.Enabled.ContainsKey(entry.Mod.Key)).ToArray();
        var missing = MissingDependencies();
        var added = wanted.Where(entry => !entry.Missing && !missing.ContainsKey(entry.Mod.Key)).OrderByDescending(entry => entry.Mod.WorkshopId is not null)
            .Where(entry => !entry.Mod.Package || ids.Add(entry.Mod.ModId)).Select(entry => entry.Mod.Key).ToArray();
        foreach (var key in added)
            profile.Enabled[key] = null;
        var broken = added.Where(key =>
        {
            try
            {
                var required = Resolve(profile, [key]);
                return canUse is not null && !required.All(canUse);
            }
            catch (Exception error) when (error is MissingDependencyException or InvalidDataException) { return true; }
        }).ToArray();
        foreach (var key in broken)
            profile.Enabled.Remove(key);
        return (added.Length - broken.Length, wanted.Length - added.Length + broken.Length);
    }

    /// <summary>
    /// Enabled mods that would bring in a mod that is off in this profile, each with the keys of those mods. Resolve
    /// pulls in whatever a mod requires, so turning off a mod another one needs used to load it anyway. The PZO
    /// engine isn't counted: it always comes along with the PZO mod.
    /// </summary>
    public IReadOnlyDictionary<string, string[]> NeedsOffMods(Profile profile)
    {
        var result = new Dictionary<string, string[]>();
        foreach (var key in profile.Enabled.Keys)
        {
            if (!State.Entries.ContainsKey(key))
                continue;
            IReadOnlyList<LibraryEntry> needed;
            try { needed = Resolve(profile, [key]); }
            catch (Exception error) when (error is MissingDependencyException or InvalidDataException) { continue; }
            var off = needed.Where(entry => !profile.Enabled.ContainsKey(entry.Mod.Key) && !Discovery.IsOptimiserEngine(entry.Mod))
                .Select(entry => entry.Mod.Key).ToArray();
            if (off.Length != 0)
                result[key] = off;
        }
        return result;
    }

    /// <summary>The enabled mods that need this one, directly or through another mod.</summary>
    public string[] EnabledDependents(Profile profile, string key) => profile.Enabled.Keys.Where(other => other != key && State.Entries.ContainsKey(other))
        .Where(other =>
        {
            try { return Resolve(profile, [other]).Any(entry => entry.Mod.Key == key); }
            catch (Exception error) when (error is MissingDependencyException or InvalidDataException) { return false; }
        }).ToArray();

    public IReadOnlyList<LibraryEntry> Resolve(Profile profile, IEnumerable<string>? only = null)
    {
        var ordered = new List<LibraryEntry>();
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var visiting = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var byId = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var key in only ?? LoadOrder.Current(this, profile).Select(entry => entry.Mod.Key).Concat(profile.Enabled.Keys).Distinct())
            Add(State.Entries.GetValueOrDefault(key) ?? throw new InvalidDataException($"A profile entry is missing: {key}"));
        return ordered;

        void Add(LibraryEntry entry)
        {
            if (visited.Contains(entry.Mod.Key))
                return;
            if (!visiting.Add(entry.Mod.Key))
                throw new InvalidDataException($"Circular dependency at {entry.Mod.Name}.");
            var pin = profile.Enabled.GetValueOrDefault(entry.Mod.Key);
            var mod = pin is null ? entry.Mod : entry.Revisions.GetValueOrDefault(pin)?.Mod ?? entry.Mod;
            if (mod.Package && !byId.TryAdd(mod.ModId, mod.Key) && byId[mod.ModId] != mod.Key)
                throw new InvalidDataException($"Two copies of {mod.Name} are on:\n- {State.Entries.GetValueOrDefault(byId[mod.ModId])?.Mod.Origin ?? byId[mod.ModId]}\n- {mod.Origin}\nTurn one of them off.");
            foreach (var dependency in mod.Requires)
            {
                var candidates = State.Entries.Values.Where(candidate => candidate.Mod.Package
                    && candidate.Mod.ModId.Equals(dependency, StringComparison.OrdinalIgnoreCase)).ToArray();
                var enabled = candidates.Where(candidate => profile.Enabled.ContainsKey(candidate.Mod.Key)).ToArray();
                // With none of them on, the Workshop copy is the one people mean; local copies are for testing
                var installed = candidates.Where(candidate => !candidate.Missing).ToArray();
                var workshop = installed.Where(candidate => candidate.Mod.WorkshopId is not null).ToArray();
                var match = enabled.Length switch
                {
                    1 => enabled[0],
                    0 when installed.Length == 1 => installed[0],
                    0 when workshop.Length == 1 => workshop[0],
                    0 when installed.Length == 0 && candidates.Length == 1 => candidates[0],
                    _ => null
                };
                if (match is null && candidates.Length > 1)
                {
                    var copies = enabled.Length > 1 ? enabled : installed.Length > 1 ? installed : candidates;
                    throw new InvalidDataException($"{mod.Name} needs {dependency}, and {(enabled.Length > 1 ? $"{enabled.Length} copies of it are on" : $"there are {copies.Length} copies of it")}:\n"
                        + string.Join("\n", copies.Select(copy => "- " + copy.Mod.Origin))
                        + $"\n{(enabled.Length > 1 ? "Turn off all but the one you want." : "Turn on the one you want.")}");
                }
                if (match is null)
                    throw new MissingDependencyException(mod.Name, dependency);
                Add(match);
            }
            // The PZO mod is only half of it: its engine comes along when it's installed
            if (mod.ModId.Equals(Discovery.OptimiserId, StringComparison.OrdinalIgnoreCase) && State.Game is not null
                && !profile.Enabled.Keys.Any(key => State.Entries.GetValueOrDefault(key) is { } enabled && Discovery.IsOptimiserEngine(enabled.Mod))
                && State.Entries.GetValueOrDefault(Discovery.OptimiserKey(State.Game)) is { Missing: false } engine)
                Add(engine);
            visiting.Remove(entry.Mod.Key);
            visited.Add(entry.Mod.Key);
            ordered.Add(entry);
        }
    }

    /// <summary>The mods that may load. One that isn't allowed, or can't be checked, is left out along with whatever needs it.</summary>
    public async Task<Selection> Verify(Profile profile, Action<string> progress, CancellationToken cancellationToken = default,
        bool allowNewScans = true, IReadOnlyCollection<string>? leaveOut = null)
    {
        ApplyStops();
        var versions = new List<Revision>();
        var skipped = new List<SkippedMod>();
        var roots = leaveOut is { Count: > 0 }
            ? LoadOrder.Current(this, profile).Select(entry => entry.Mod.Key).Concat(profile.Enabled.Keys).Distinct().Where(key => !leaveOut.Contains(key)).ToArray()
            : null;
        foreach (var entry in Resolve(profile, roots))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var revision = await Check(profile, entry, progress, cancellationToken, allowNewScans).ConfigureAwait(false);
                var missing = skipped.FirstOrDefault(item => item.Entry.Mod.Package
                    && entry.Mod.Requires.Contains(item.Entry.Mod.ModId, StringComparer.OrdinalIgnoreCase));
                if (revision.Decision == VersionDecision.Denied)
                    skipped.Add(new(entry, "not allowed", Refused: true));
                else if (revision.Decision == VersionDecision.Pending)
                    skipped.Add(new(entry, "waiting for your decision", revision));
                else if (missing is not null)
                    skipped.Add(new(entry, $"needs {missing.Entry.Mod.Name}", Refused: missing.Refused));
                else
                    versions.Add(revision);
            }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException
                                              or InvalidOperationException or ScanPausedException or System.ComponentModel.Win32Exception)
            {
                skipped.Add(new(entry, error.Message));
            }
        }
        return new(versions, skipped);
    }

    private async Task<Revision> Check(Profile profile, LibraryEntry entry, Action<string> progress, CancellationToken cancellationToken, bool allowNewScans)
    {
        // An update can add code after the mods were listed
        if (profile.Enabled.GetValueOrDefault(entry.Mod.Key) is null && SkipsScan(entry) && Discovery.HasNoCode(entry.Mod.Source))
            return new(entry.Mod, new string('0', 64), DateTimeOffset.UtcNow, "Not scanned", [], VersionDecision.Approved, InPlace: true);
        if (profile.Enabled.GetValueOrDefault(entry.Mod.Key) is not { } pin)
            return await Refresh(entry, progress, cancellationToken, allowNewScans).ConfigureAwait(false);
        var revision = entry.Revisions.GetValueOrDefault(pin) ?? throw new InvalidDataException($"Pinned version is missing for {entry.Mod.Name}.");
        if (PackageFiles.Digest(Snapshot(revision), cancellationToken) != revision.Digest)
            throw new InvalidDataException($"The verified copy of {entry.Mod.Name} has changed.");
        if (HasCurrentResult(revision))
            return revision;
        if (!allowNewScans)
            throw new ScanPausedException($"The pinned version of {entry.Mod.Name} still needs a {scanner.Name} scan.");
        progress($"Scanning pinned version of {entry.Mod.Name} with {scanner.Name}");
        var report = await scanner.Scan(Snapshot(revision), cancellationToken).ConfigureAwait(false);
        if (PackageFiles.Digest(Snapshot(revision), cancellationToken) != revision.Digest)
            throw new InvalidDataException($"The pinned copy of {entry.Mod.Name} changed during its scan.");
        revision = revision with { Scanner = scanner.Name, Antivirus = report, CheckedAt = DateTimeOffset.UtcNow };
        entry.Revisions[pin] = revision;
        Save();
        return revision;
    }

    /// <summary>Every Java archive in a verified copy, by the hash the game side knows it by.</summary>
    public IEnumerable<string> JarHashes(Revision revision)
    {
        var snapshot = Snapshot(revision);
        if (!Directory.Exists(snapshot))
            yield break;
        foreach (var jar in Directory.EnumerateFiles(snapshot, "*.jar", SearchOption.AllDirectories))
        {
            using var stream = File.OpenRead(jar);
            yield return Convert.ToHexStringLower(SHA256.HashData(stream));
        }
    }

    // Mods the player stopped from the game's own menu
    private void ApplyStops()
    {
        foreach (var profile in State.Profiles)
        {
            var file = Path.Combine(ProfileFolder(profile), "game", "knoxward", "stopped.txt");
            if (!File.Exists(file))
                continue;
            var stopped = File.ReadAllLines(file).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in State.Entries.Values)
                foreach (var revision in entry.Revisions.Values.Where(item => item.Decision != VersionDecision.Denied))
                    if (JarHashes(revision).Any(stopped.Contains))
                        entry.Revisions[revision.Digest] = revision with { Decision = VersionDecision.Denied };
            Save();
            File.Delete(file);
        }
    }

    /// <summary>Redoes reports saved by an older KnoxWard from the verified copies. Decisions stay as they are.</summary>
    public void UpdateReports(CancellationToken cancellationToken = default)
    {
        var changed = false;
        foreach (var entry in State.Entries.Values)
            foreach (var revision in entry.Revisions.Values.Where(item => item.Report < Inspection.Report && Directory.Exists(Snapshot(item))))
            {
                var findings = revision.Findings;
                try { findings = [.. Inspection.Inspect(Snapshot(revision), cancellationToken)]; }
                catch (Exception error) when (error is IOException or InvalidDataException) { }
                entry.Revisions[revision.Digest] = revision with { Findings = findings, Report = Inspection.Report };
                changed = true;
            }
        if (changed)
            Save();
    }

    public bool NeedsScan(LibraryEntry entry, bool retry = false) => !entry.Missing && !SkipsScan(entry)
        && (entry.Issue is not null ? retry : entry.Current is null || !HasCurrentResult(entry.Current));

    private bool HasCurrentResult(Revision revision) => revision.AntivirusSkipped || revision.Scanner == scanner.Name;

    private string Packages(string key) => Path.Combine(root, "packages", Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key))));

    private static void ValidatePackage(Mod mod, string payload)
    {
        if (!mod.Package)
        {
            var staged = Discovery.ReadJar(Path.Combine(payload, Path.GetFileName(mod.Source)));
            if (staged.Kind != mod.Kind)
                throw new InvalidDataException("The update changed the loading method. Refresh the library before using it.");
            return;
        }
        var infos = Discovery.InfoFiles(payload).ToArray();
        if (infos.Length == 0)
            throw new InvalidDataException("The package contains no Build 42 mod.info.");
        foreach (var info in infos)
        {
            var data = Discovery.ReadInfo(info);
            if (data.GetValueOrDefault("id") != mod.ModId)
                throw new InvalidDataException("The package changed its mod ID or contains conflicting IDs.");
            var folder = Path.GetDirectoryName(info)!;
            foreach (var jar in data.Where(pair => Discovery.JarField(pair.Key) && pair.Value.Length != 0).Select(pair => pair.Value))
            {
                if (Path.IsPathRooted(jar) || jar.Contains(':'))
                    throw new InvalidDataException("The mod refers to a Java archive outside its package.");
                var dirs = Path.GetFileName(folder) == "common"
                    ? Directory.EnumerateDirectories(payload).Where(path => Path.GetFileName(path).StartsWith("42", StringComparison.Ordinal)).Prepend(folder) : [folder];
                var paths = dirs.Select(path => Path.GetFullPath(Path.Combine(path, jar))).ToArray();
                if (paths.Any(path => Path.GetRelativePath(payload, path).StartsWith("..", StringComparison.Ordinal)))
                    throw new InvalidDataException("The mod refers to a Java archive outside its package.");
                if (!paths.Any(File.Exists))
                    throw new InvalidDataException($"Required Java archive is missing: {jar}");
            }
        }
    }
}

public sealed class MissingDependencyException(string mod, string id) : Exception($"{mod} requires {id}, which is missing from the library.")
{
    public string Dependency { get; } = id;
}

public sealed class ScanPausedException(string message) : Exception(message);
