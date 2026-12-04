using Microsoft.Win32;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace PzMods.Windows;

public partial class MainWindow : Window
{
    public static readonly DependencyProperty TypeColumnWidthProperty = DependencyProperty.Register(
        nameof(TypeColumnWidth), typeof(GridLength), typeof(MainWindow), new PropertyMetadata(new GridLength(111)));

    public GridLength TypeColumnWidth
    {
        get => (GridLength)GetValue(TypeColumnWidthProperty);
        private set => SetValue(TypeColumnWidthProperty, value);
    }

    private readonly Library library;
    private readonly bool fixture;
    private readonly HashSet<string> selected = new(StringComparer.OrdinalIgnoreCase);
    private readonly DispatcherTimer updates = new() { Interval = TimeSpan.FromMinutes(2) };
    private bool importing;
    private LibraryFilter filter;
    private bool working;
    private CancellationTokenSource? activeScan;
    private bool resumeRequested;
    private bool steamPending;
    private Process? running;
    private LibraryEntry? Current => (Mods.SelectedItem as ModRow)?.Entry;
    private Profile Profile => (Profiles.SelectedItem as Profile) ?? library.State.Profiles[0];

    public MainWindow(Library library, bool fixture)
    {
        this.library = library;
        this.fixture = fixture;
        InitializeComponent();
        SizeChanged += (_, args) => TypeColumnWidth = new GridLength(args.NewSize.Width < 1180 ? 0 : 111);
        SourceInitialized += (_, _) =>
        {
            var dark = 1;
            _ = DwmSetWindowAttribute(new WindowInteropHelper(this).Handle, 20, ref dark, sizeof(int));
        };
        PreviewKeyDown += (_, args) =>
        {
            if (args.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
            {
                Search.Focus();
                Search.SelectAll();
                args.Handled = true;
            }
        };
        if (fixture)
        {
            SeedFixture();
            if (Environment.GetEnvironmentVariable("KNOXWARD_UI_COMPACT") == "1")
            {
                Width = MinWidth;
                Height = MinHeight;
            }
        }
        RefreshProfiles(library.State.SelectedProfile);
        Loaded += async (_, _) =>
        {
            if (fixture)
            {
                ShowImport(this, new RoutedEventArgs());
                if (Environment.GetEnvironmentVariable("KNOXWARD_UI_CAPTURE") is { Length: > 0 } capture)
                    _ = Dispatcher.BeginInvoke(() => VerifyFixture(capture), DispatcherPriority.ApplicationIdle);
                return;
            }
            await ScanLibrary();
            updates.Start();
        };
        updates.Tick += async (_, _) => await ScanLibrary(quiet: true);
        Closing += (_, args) =>
        {
            if (working || running is { HasExited: false })
            {
                args.Cancel = true;
                WindowState = WindowState.Minimized;
            }
        };
    }

    public void RequestSteamLaunch()
    {
        if (fixture || library.State.SteamProfile is null)
        {
            Status.Text = "Choose a Steam profile in Installation settings before using Steam Play.";
            return;
        }
        steamPending = true;
        if (IsLoaded && !working)
            RunSteamRequest();
    }

    private void RunSteamRequest()
    {
        steamPending = false;
        Profiles.SelectedItem = library.State.Profiles.FirstOrDefault(profile => profile.Id == library.State.SteamProfile);
        if (Profiles.SelectedItem is not null)
            PlayGame(this, new RoutedEventArgs());
    }

    private void RefreshProfiles(string? select)
    {
        Profiles.ItemsSource = library.State.Profiles.ToArray();
        Profiles.SelectedItem = library.State.Profiles.FirstOrDefault(profile => profile.Id == select) ?? library.State.Profiles[0];
        Refresh();
    }

    private void ChangeProfile(object sender, SelectionChangedEventArgs e)
    {
        if (Profiles.SelectedItem is not Profile profile || Mods is null)
            return;
        library.State.SelectedProfile = profile.Id;
        library.Save();
        selected.Clear();
        Refresh();
    }

    private void SearchChanged(object sender, TextChangedEventArgs e)
    {
        if (Mods is not null)
            Refresh();
    }

    private void ShowLibrary(object sender, RoutedEventArgs e)
    {
        importing = false;
        Refresh();
    }

    private void ShowImport(object sender, RoutedEventArgs e)
    {
        importing = true;
        Refresh();
    }

    private void FilterAll(object sender, RoutedEventArgs e) => ApplyFilter(LibraryFilter.All);
    private void FilterJava(object sender, RoutedEventArgs e) => ApplyFilter(LibraryFilter.Java);
    private void FilterReview(object sender, RoutedEventArgs e) => ApplyFilter(LibraryFilter.Review);

    private void ApplyFilter(LibraryFilter next)
    {
        filter = next;
        Refresh();
    }

    private static bool NeedsReview(LibraryEntry entry) => entry.Current?.Decision == VersionDecision.Pending || entry.Issue is not null;

    private async void TogglePause(object sender, RoutedEventArgs e)
    {
        library.State.ScansPaused = !library.State.ScansPaused;
        if (library.State.ScansPaused)
        {
            resumeRequested = false;
            activeScan?.Cancel();
            Status.Text = activeScan is null ? "Antivirus scans paused." : "Stopping the active scan...";
        }
        else if (working)
            resumeRequested = true;
        library.Save();
        RenderPause();
        if (!library.State.ScansPaused && !working)
            await ScanLibrary();
    }

    private void RenderPause()
    {
        PauseLabel.Text = library.State.ScansPaused ? "Resume scans" : "Pause scans";
        PauseIcon.Text = library.State.ScansPaused ? "\uE768" : "\uE769";
    }

    private void Refresh(string? keep = null)
    {
        keep ??= Current?.Mod.Key;
        var search = Search.Text.Trim();
        Placeholder.Visibility = search.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        var view = library.State.Entries.Values.Where(entry => !importing || !Profile.Enabled.ContainsKey(entry.Mod.Key))
            .Where(entry => importing || filter switch
            {
                LibraryFilter.Java => entry.Mod.Kind != ModKind.Game,
                LibraryFilter.Review => NeedsReview(entry),
                _ => true
            })
            .Where(entry => search.Length == 0 || entry.Mod.Name.Contains(search, StringComparison.OrdinalIgnoreCase)
                || (entry.Mod.WorkshopId?.Contains(search, StringComparison.Ordinal) ?? false)
                || entry.Mod.ModId.Contains(search, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(entry => Profile.Enabled.ContainsKey(entry.Mod.Key))
            .ThenBy(entry => entry.Mod.Name, StringComparer.OrdinalIgnoreCase)
            .Select(entry => new ModRow(this, entry)).ToArray();
        Mods.ItemsSource = view;
        if (keep is not null)
            Mods.SelectedItem = view.FirstOrDefault(row => row.Entry.Mod.Key == keep);
        ProfileName.Text = Profile.Name;
        SandboxPolicy.Text = Profile.Internet ? "Windows sandbox  /  outbound Internet allowed" : "Windows sandbox  /  network blocked";
        Heading.Text = importing ? "Import mods" : "Mod library";
        Summary.Text = importing ? $"{view.Length} available  /  {selected.Count} selected" : $"{view.Length} shown  /  {Profile.Enabled.Count} enabled";
        ImportActions.Visibility = JarButton.Visibility = importing ? Visibility.Visible : Visibility.Collapsed;
        LibraryFilters.Visibility = importing ? Visibility.Collapsed : Visibility.Visible;
        BulkButton.IsEnabled = selected.Count != 0;
        ScanLabel.Text = importing ? "Find mods" : "Check updates";
        RenderPause();
        LibraryView.Tag = importing ? null : "Active";
        ImportView.Tag = importing ? "Active" : null;
        AllMods.Tag = filter == LibraryFilter.All ? "Active" : null;
        JavaMods.Tag = filter == LibraryFilter.Java ? "Active" : null;
        ReviewMods.Tag = filter == LibraryFilter.Review ? "Active" : null;
        var needsReview = library.State.Entries.Values.Count(NeedsReview);
        ReviewMods.Content = needsReview == 0 ? "Needs review" : $"Needs review ({needsReview})";
        EmptyLibrary.Visibility = view.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyLibrary.Text = search.Length != 0 ? "No mods match this search" : importing ? "No mods to import" : "No mods in this view";
        RenderDetails();
    }

    private void ChangeMod(object sender, SelectionChangedEventArgs e) => RenderDetails();

    private void RenderDetails()
    {
        if (ToggleButton is null)
            return;
        var entry = Current;
        var enabled = entry is not null && Profile.Enabled.ContainsKey(entry.Mod.Key);
        var revision = entry?.Current;
        var currentScan = revision is not null && revision.Scanner == library.ScannerName;
        ToggleButton.Visibility = entry is not null && !importing ? Visibility.Visible : Visibility.Collapsed;
        ToggleButton.Content = enabled ? "Disable in profile" : "Enable in profile";
        DependencyButton.Visibility = entry?.Mod.Requires.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        ApproveButton.Visibility = revision is not null && (currentScan || revision.AntivirusSkipped)
            && entry?.Issue is null && revision.Decision != VersionDecision.Approved ? Visibility.Visible : Visibility.Collapsed;
        DenyButton.Visibility = revision is not null && revision.Decision != VersionDecision.Denied ? Visibility.Visible : Visibility.Collapsed;
        ReviewActions.Visibility = ApproveButton.Visibility == Visibility.Visible || DenyButton.Visibility == Visibility.Visible ? Visibility.Visible : Visibility.Collapsed;
        BypassButton.Visibility = entry is { Missing: false } && (entry.Issue is not null || (!currentScan && revision?.AntivirusSkipped != true))
            ? Visibility.Visible : Visibility.Collapsed;
        BypassButton.IsEnabled = !working;
        RollbackButton.Visibility = entry is not null && PreviousApproved(entry) is not null ? Visibility.Visible : Visibility.Collapsed;
        LatestButton.Visibility = entry is not null && Profile.Enabled.GetValueOrDefault(entry.Mod.Key) is not null ? Visibility.Visible : Visibility.Collapsed;
        WorkshopButton.Visibility = entry?.Mod.WorkshopId is not null ? Visibility.Visible : Visibility.Collapsed;
        if (entry is null)
        {
            DetailsTitle.Text = "No mod selected";
            DetailsBody.Text = "";
            DetailsIcon.Background = (Brush)FindResource("BlueSurface");
            DetailsGlyph.Foreground = (Brush)FindResource("Blue");
            DetailsGlyph.Text = "\uE946";
            ReviewCard.Visibility = Visibility.Collapsed;
            return;
        }
        var row = new ModRow(this, entry);
        DetailsIcon.Background = row.KindBackground;
        DetailsGlyph.Foreground = row.KindColor;
        DetailsGlyph.Text = row.KindGlyph;
        ReviewCard.Visibility = Visibility.Visible;
        AccessReport.ToolTip = null;
        DetailsTitle.Text = entry.Mod.Name;
        var details = new List<string> { entry.Mod.Origin + (entry.Mod.WorkshopId is null ? "" : $" #{entry.Mod.WorkshopId}") };
        if (entry.Mod.Requires.Length > 0)
            details.Add("Requires " + string.Join(", ", entry.Mod.Requires));
        if (entry.Mod.MinBuild is not null || entry.Mod.MaxBuild is not null)
            details.Add($"Game builds {entry.Mod.MinBuild ?? "any"} to {entry.Mod.MaxBuild ?? "latest"}");
        if (Profile.Enabled.GetValueOrDefault(entry.Mod.Key) is { } pin)
            details.Add($"Pinned to {pin[..12]}");
        DetailsBody.Text = string.Join("\n", details);
        if (entry.Issue is not null)
            AccessReport.Text = entry.Issue;
        else if (revision is not null)
        {
            var access = revision.Findings.Length == 0 ? "No access patterns detected."
                : string.Join("\n", revision.Findings.Select(finding => $"{finding.Access}   {finding.Evidence}"));
            var scanStatus = revision.AntivirusSkipped ? "Antivirus skipped by user" : currentScan ? $"{revision.Scanner} passed" : $"Needs {library.ScannerName} scan";
            AccessReport.Text = $"Version {revision.Digest[..12]}\n{scanStatus}   |   {revision.Decision}\n\n{access}";
            AccessReport.ToolTip = string.Join("\n", revision.Findings.Select(finding => $"{finding.Access}: {finding.Location}"));
        }
        else
            AccessReport.Text = "Scan pending";
    }

    private void SelectAll(object sender, RoutedEventArgs e)
    {
        foreach (var row in Mods.Items.OfType<ModRow>())
            selected.Add(row.Entry.Mod.Key);
        Refresh();
    }

    private void ClearSelection(object sender, RoutedEventArgs e)
    {
        selected.Clear();
        Refresh();
    }

    private async void AddSelected(object sender, RoutedEventArgs e)
    {
        if (working || selected.Count == 0)
            return;
        foreach (var key in selected)
            Profile.Enabled.TryAdd(key, null);
        var count = selected.Count;
        selected.Clear();
        library.Save();
        importing = false;
        Refresh();
        await ScanLibrary(completion: $"Added {count} mods to {Profile.Name}.");
    }

    private async void ToggleMod(object sender, RoutedEventArgs e)
    {
        if (working || Current is not { } entry)
            return;
        var enabled = !Profile.Enabled.Remove(entry.Mod.Key);
        if (enabled)
            Profile.Enabled[entry.Mod.Key] = null;
        library.Save();
        Refresh(entry.Mod.Key);
        if (enabled)
            await ScanLibrary(completion: $"{entry.Mod.Name} enabled in {Profile.Name}.");
    }

    private async void ImportJar(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Filter = "Java archives (*.jar)|*.jar", Multiselect = true, Title = "Import Java archives" };
        if (working || dialog.ShowDialog(this) != true)
            return;
        await Work(async (progress, token) =>
        {
            var entries = dialog.FileNames.Select(Discovery.ReadJar).ToArray();
            library.Import(new(library.State.Game, entries));
            if (library.State.ScansPaused)
                return $"Imported {entries.Length} Java archives. Antivirus scans are paused.";
            await library.PrepareScanner(progress, token);
            foreach (var entry in entries)
                await library.Refresh(library.State.Entries[entry.Key], progress, token);
            return $"Imported {entries.Length} Java archives. Review each version before enabling it.";
        }, canScan: true);
    }

    private async void SetupBuddy(object sender, RoutedEventArgs e)
    {
        if (working || fixture)
            return;
        var entry = library.State.Entries.GetValueOrDefault($"steam:{Discovery.BuddyItem}:{Discovery.BuddyId}");
        if (entry is null || entry.Missing)
        {
            Workshop(Discovery.BuddyItem);
            Status.Text = "Subscribe to ZombieBuddy in Steam. KnoxWard will detect it when the download finishes.";
            return;
        }
        Profile.Enabled.TryAdd(entry.Mod.Key, null);
        library.Save();
        importing = false;
        Search.Clear();
        Refresh(entry.Mod.Key);
        await ScanLibrary(completion: "ZombieBuddy configured. Review the downloaded runtime to allow it in this profile.");
    }

    private async void CheckUpdates(object sender, RoutedEventArgs e)
    {
        if (importing && Discovery.IsItem(Search.Text.Trim()) && !Mods.Items.OfType<ModRow>().Any())
            Workshop(Search.Text.Trim());
        else
            await ScanLibrary();
    }

    private async Task ScanLibrary(bool quiet = false, string? completion = null)
    {
        if (fixture || (quiet && library.State.ScansPaused))
            return;
        await Work(async (progress, token) =>
        {
            progress("Detecting installed and subscribed mods");
            library.Import(Discovery.Find(library.State.Game));
            await Dispatcher.InvokeAsync(() => Refresh());
            if (library.State.ScansPaused)
                return completion ?? $"{library.State.Entries.Count} mods detected. Antivirus scans are paused.";
            await library.PrepareScanner(progress, token);
            var required = library.State.Profiles.SelectMany(profile => profile.Enabled.Keys).ToHashSet();
            foreach (var profile in library.State.Profiles)
            {
                try { required.UnionWith(library.Resolve(profile).Select(entry => entry.Mod.Key)); }
                catch (Exception error) when (error is MissingDependencyException or InvalidDataException) { }
            }
            var checkedEntries = library.State.Entries.Values.Where(entry => !entry.Missing && (entry.Mod.Kind != ModKind.Game || required.Contains(entry.Mod.Key)));
            foreach (var entry in checkedEntries.OrderByDescending(entry => required.Contains(entry.Mod.Key)))
            {
                token.ThrowIfCancellationRequested();
                try { await library.Refresh(entry, progress, token); }
                catch (Exception error) when (error is IOException or InvalidDataException or InvalidOperationException or UnauthorizedAccessException
                                                    or System.ComponentModel.Win32Exception) { }
            }
            var pending = library.State.Entries.Values.Count(entry => entry.Current?.Decision == VersionDecision.Pending && entry.Issue is null);
            var blocked = library.State.Entries.Values.Count(entry => entry.Issue is not null);
            return completion ?? $"{library.State.Entries.Count} mods detected  /  {pending} awaiting review  /  {blocked} scan issues";
        }, quiet, canScan: true);
    }

    private void Review(bool approve)
    {
        if (working || Current is not { Current: { } revision } entry)
            return;
        if (approve)
        {
            var findings = revision.Findings.Length == 0 ? "No access patterns detected."
                : string.Join("\n", revision.Findings.Select(finding => $"{finding.Access}: {finding.Evidence}\n{finding.Location}"));
            var consent = EditDialog.Confirm(this, "Approve mod version",
                $"{entry.Mod.Name}   {revision.Digest[..12]}\n\n{findings}\n\nThe sandbox grants access to private game data. Internet access is set per profile and shared by its mods.", "Approve version");
            if (!consent)
                return;
        }
        library.Decide(entry, revision, approve);
        Refresh(entry.Mod.Key);
        Status.Text = approve ? "Version approved. Future updates require their own review." : "Version denied. It cannot launch in a managed profile.";
    }

    private void ApproveVersion(object sender, RoutedEventArgs e) => Review(true);
    private void DenyVersion(object sender, RoutedEventArgs e) => Review(false);

    private async void AllowUnscanned(object sender, RoutedEventArgs e)
    {
        if (working || fixture || Current is not { } entry)
            return;
        await Work(async (progress, _) =>
        {
            var digest = library.SourceDigest(entry);
            var risk = entry.Issue is not null ? "\n\nThis package has a scan issue or detection. Continuing overrides that scan result." : "";
            var approved = await Dispatcher.InvokeAsync(() => EditDialog.Confirm(this, "Allow without antivirus?",
                $"{entry.Mod.Name}   {digest[..12]}\n\nAn unscanned mod may contain malware or tamper with your profile. Only continue if you trust this exact version.{risk}\n\nThe exception is recorded for this version only.",
                "Allow unscanned version", confirmByDefault: false));
            if (!approved)
                return "Antivirus exception cancelled.";
            await library.AllowWithoutScan(entry, digest, progress);
            return $"{entry.Mod.Name} was allowed without antivirus for this version only.";
        });
    }

    private static Revision? PreviousApproved(LibraryEntry entry) => entry.Revisions.Values
        .Where(revision => revision.Digest != entry.Latest && revision.Decision == VersionDecision.Approved)
        .OrderByDescending(revision => revision.CheckedAt).FirstOrDefault();

    private void Rollback(object sender, RoutedEventArgs e)
    {
        if (working || Current is not { } entry || PreviousApproved(entry) is not { } version)
            return;
        Profile.Enabled[entry.Mod.Key] = version.Digest;
        library.Save();
        Refresh(entry.Mod.Key);
        Status.Text = $"{entry.Mod.Name} pinned to {version.Digest[..12]} in {Profile.Name}.";
    }

    private void FollowUpdates(object sender, RoutedEventArgs e)
    {
        if (working || Current is not { } entry)
            return;
        Profile.Enabled[entry.Mod.Key] = null;
        library.Save();
        Refresh(entry.Mod.Key);
    }

    private async void ResolveDependencies(object sender, RoutedEventArgs e)
    {
        if (working || Current is not { } entry)
            return;
        var trial = new Profile();
        trial.Enabled[entry.Mod.Key] = Profile.Enabled.GetValueOrDefault(entry.Mod.Key);
        foreach (var key in Profile.Enabled.Keys)
        {
            var mod = library.State.Entries.GetValueOrDefault(key)?.Mod;
            if (mod is not null && entry.Mod.Requires.Contains(mod.ModId, StringComparer.OrdinalIgnoreCase))
                trial.Enabled.TryAdd(key, Profile.Enabled[key]);
        }
        try
        {
            var required = library.Resolve(trial).Where(dependency => dependency.Mod.Key != entry.Mod.Key).ToArray();
            foreach (var dependency in required)
                Profile.Enabled.TryAdd(dependency.Mod.Key, null);
            library.Save();
            await ScanLibrary(completion: $"{required.Length} dependencies ready for review.");
        }
        catch (MissingDependencyException error) { OfferDependency(error); }
        catch (InvalidDataException error) { Status.Text = error.Message; }
    }

    private void OfferDependency(MissingDependencyException error)
    {
        Status.Text = error.Message;
        if (fixture || !EditDialog.Confirm(this, "Missing dependency", error.Message, "Find in Workshop"))
            return;
        if (error.Dependency.Equals(Discovery.BuddyId, StringComparison.OrdinalIgnoreCase))
            Workshop(Discovery.BuddyItem);
        else
            OpenUri($"https://steamcommunity.com/workshop/browse/?appid=108600&searchtext={Uri.EscapeDataString(error.Dependency)}");
    }

    private static void Workshop(string item) => OpenUri($"steam://url/CommunityFilePage/{item}");
    private static void OpenUri(string link) => Process.Start(new ProcessStartInfo(link) { UseShellExecute = true });

    private void OpenSelectedWorkshop(object sender, RoutedEventArgs e)
    {
        if (Current?.Mod.WorkshopId is { } item)
            Workshop(item);
    }

    private void NewProfile(object sender, RoutedEventArgs e)
    {
        if (working)
            return;
        var name = EditDialog.Ask(this, "New profile", "Profile name");
        if (string.IsNullOrWhiteSpace(name))
            return;
        name = name.Trim();
        if (library.State.Profiles.Any(profile => profile.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
        {
            Status.Text = "A profile with that name already exists.";
            return;
        }
        var added = new Profile { Name = name };
        library.State.Profiles.Add(added);
        library.Save();
        RefreshProfiles(added.Id);
    }

    private void OpenProfile(object sender, RoutedEventArgs e)
    {
        var folder = library.ProfileFolder(Profile);
        Directory.CreateDirectory(folder);
        OpenUri(folder);
    }

    private async void ShowSettings(object sender, RoutedEventArgs e)
    {
        if (working)
            return;
        var settings = new SettingsWindow(this, library, Profile);
        settings.ShowDialog();
        Refresh();
        if (settings.GameChanged)
            await ScanLibrary();
    }

    private async void PlayGame(object sender, RoutedEventArgs e)
    {
        if (fixture || working || running is { HasExited: false })
            return;
        var profile = Profile;
        await Work(async (progress, token) =>
        {
            var versions = await library.Verify(profile, progress, token, allowNewScans: !library.State.ScansPaused);
            var plan = GameLaunch.Prepare(library, profile, versions);
            GameLaunch.StageGame(plan, progress);
            token.ThrowIfCancellationRequested();
            running?.Dispose();
            running = Sandbox.Start(plan);
            return $"{profile.Name} is running in a Windows AppContainer.";
        }, canScan: true);
    }

    private async Task Work(Func<Action<string>, CancellationToken, Task<string>> operation, bool quiet = false, bool canScan = false)
    {
        if (working)
            return;
        working = true;
        using var cancellation = canScan ? new CancellationTokenSource() : null;
        activeScan = cancellation;
        Profiles.IsEnabled = Play.IsEnabled = false;
        BypassButton.IsEnabled = false;
        Busy.Visibility = Visibility.Visible;
        try
        {
            var token = cancellation?.Token ?? CancellationToken.None;
            Status.Text = await Task.Run(() => operation(text => Dispatcher.BeginInvoke(() =>
            {
                if (!token.IsCancellationRequested)
                    Status.Text = text;
            }), token));
        }
        catch (MissingDependencyException error) { OfferDependency(error); }
        catch (OperationCanceledException) when (cancellation?.IsCancellationRequested == true)
        {
            Status.Text = "Scan stopped. Completed results are kept.";
        }
        catch (Exception error) when (error is IOException or InvalidDataException or InvalidOperationException or UnauthorizedAccessException
                                            or ScanPausedException or OperationCanceledException or System.ComponentModel.Win32Exception or System.Runtime.InteropServices.COMException)
        {
            Status.Text = error.Message.ReplaceLineEndings(" ");
            if (!quiet)
                EditDialog.Confirm(this, "Profile needs attention", error.Message, "OK", cancel: false);
        }
        finally
        {
            working = false;
            activeScan = null;
            Profiles.IsEnabled = Play.IsEnabled = true;
            Busy.Visibility = Visibility.Collapsed;
            Refresh();
            if (resumeRequested)
            {
                resumeRequested = false;
                await ScanLibrary();
            }
            else if (steamPending)
                RunSteamRequest();
        }
    }

    private void SeedFixture()
    {
        Mod[] mods = [new("fixture-buddy", "ZombieBuddy", "fixture", "ZombieBuddy", "3619862853", ModKind.ZombieBuddy, []),
            new("fixture-limbs", "Project Real Limbs", "fixture", "RealLimbs", "3827957976", ModKind.ZombieBuddy, ["ZombieBuddy"], "42.21"),
            new("fixture-view", "Viewpoint", "fixture", "Viewpoint", "3809306528", ModKind.ZombieBuddy, ["ZombieBuddy"], "42.22", "42.22"),
            new("fixture-agent", "Frame diagnostics", "fixture.jar", "", null, ModKind.Agent, []),
            new("fixture-map", "Knox County map pack", "fixture", "KnoxMap", "12345", ModKind.Game, [])];
        foreach (var mod in mods)
            library.State.Entries[mod.Key] = new() { Mod = mod };
        var runtime = library.State.Entries["fixture-buddy"];
        runtime.Latest = new string('a', 64);
        runtime.Revisions[runtime.Latest] = new(runtime.Mod, runtime.Latest, DateTimeOffset.UtcNow, "Fixture", [], VersionDecision.Approved, library.ScannerName);
        var example = library.State.Entries["fixture-limbs"];
        example.Latest = new string('b', 64);
        example.Revisions[example.Latest] = new(example.Mod, example.Latest, DateTimeOffset.UtcNow, "Fixture",
            [new Finding("Files", "Example.jar", "java/nio/file/Files")], Scanner: library.ScannerName);
    }

    private void VerifyFixture(string capture)
    {
        try
        {
            Search.Text = "ZombieBuddy";
            SelectAll(this, new RoutedEventArgs());
            if (selected.Count != 1 || !selected.Contains("fixture-buddy"))
                throw new InvalidOperationException("Select All did not respect the active search.");
            ClearSelection(this, new RoutedEventArgs());
            Search.Clear();
            SelectAll(this, new RoutedEventArgs());
            if (selected.Count != library.State.Entries.Count)
                throw new InvalidOperationException("Select All did not select the full unfiltered library.");
            Mods.SelectedItem = Mods.Items.OfType<ModRow>().Single(row => row.Entry.Mod.Key == "fixture-limbs");
            Capture(capture);
            ApplyFilter(LibraryFilter.Review);
            ShowLibrary(this, new RoutedEventArgs());
            if (Mods.Items.Count != 1 || (Mods.Items[0] as ModRow)?.Entry.Mod.Key != "fixture-limbs")
                throw new InvalidOperationException("Needs review did not filter the library.");
            ApplyFilter(LibraryFilter.Java);
            if (Mods.Items.Count != 4)
                throw new InvalidOperationException("The Java filter included a non-Java mod.");
            ApplyFilter(LibraryFilter.All);
            if (Environment.GetEnvironmentVariable("KNOXWARD_UI_LIBRARY_CAPTURE") is { Length: > 0 } libraryCapture)
                Capture(libraryCapture);
            ShowImport(this, new RoutedEventArgs());
            ClearSelection(this, new RoutedEventArgs());
            Search.Text = "Frame diagnostics";
            SelectAll(this, new RoutedEventArgs());
            AddSelected(this, new RoutedEventArgs());
            if (importing || !Profile.Enabled.ContainsKey("fixture-agent") || Profile.Enabled.Count != 1)
                throw new InvalidOperationException("Add to profile did not apply the selected import.");
            TogglePause(this, new RoutedEventArgs());
            if (!library.State.ScansPaused || PauseLabel.Text != "Resume scans")
                throw new InvalidOperationException("Pause did not stop the queue.");
            TogglePause(this, new RoutedEventArgs());
            if (library.State.ScansPaused || PauseLabel.Text != "Pause scans")
                throw new InvalidOperationException("Resume did not reopen the queue.");
            Application.Current.Shutdown();
        }
        catch (Exception error)
        {
            File.WriteAllText(capture + ".error", error.ToString());
            Application.Current.Shutdown(1);
        }
    }

    private void Capture(string path)
    {
        UpdateLayout();
        var client = (FrameworkElement)Content;
        var bitmap = new RenderTargetBitmap((int)client.ActualWidth, (int)client.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(client);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(path);
        encoder.Save(stream);
    }

    private enum LibraryFilter { All, Java, Review }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int bytes);

    private sealed class ModRow(MainWindow window, LibraryEntry entry)
    {
        public LibraryEntry Entry { get; } = entry;
        public string Name => Entry.Mod.Name;
        public string Origin => Entry.Mod.Origin + (Entry.Mod.WorkshopId is null ? "" : $"  #{Entry.Mod.WorkshopId}");
        public string Type => Entry.Mod.Kind switch { ModKind.Game => "Game mod", ModKind.Agent => "Java agent", ModKind.Library => "Java library", _ => "ZombieBuddy" };
        public Visibility SelectionVisibility => window.importing ? Visibility.Visible : Visibility.Collapsed;
        public string KindGlyph => Entry.Mod.Kind switch { ModKind.Game => "\uE7FC", ModKind.Agent => "\uE945", ModKind.Library => "\uE8F1", _ => "\uE7B8" };
        public Brush KindColor => Resource(Entry.Mod.Kind switch { ModKind.Game => "Positive", ModKind.Agent => "Lavender", _ => "Blue" });
        public Brush KindBackground => Resource(Entry.Mod.Kind switch { ModKind.Game => "PositiveSurface", ModKind.Agent => "LavenderSurface", _ => "BlueSurface" });
        public string Status => window.Profile.Enabled.GetValueOrDefault(Entry.Mod.Key) is not null ? "Pinned"
            : Entry.Missing ? "Source missing" : Entry.Issue is not null ? "Scan blocked"
            : Entry.Current is { AntivirusSkipped: true, Decision: VersionDecision.Approved } ? "Allowed unscanned"
            : Entry.Current is { AntivirusSkipped: false } current && current.Scanner != window.library.ScannerName ? "Scan pending"
            : Entry.Current?.Decision switch
            {
                VersionDecision.Denied => "Denied",
                VersionDecision.Pending => "Review needed",
                VersionDecision.Approved => window.Profile.Enabled.ContainsKey(Entry.Mod.Key) ? "Enabled" : "Approved",
                _ => window.Profile.Enabled.ContainsKey(Entry.Mod.Key) ? "Scan pending" : "Detected"
            };
        public Brush StatusBrush => Resource(Status switch
        {
            "Scan blocked" or "Denied" or "Source missing" => "Danger",
            "Review needed" or "Scan pending" or "Allowed unscanned" => "Attention",
            "Enabled" or "Approved" or "Pinned" => "Positive",
            _ => "Muted"
        });
        public Brush StatusBackground => Resource(Status switch
        {
            "Scan blocked" or "Denied" or "Source missing" => "DangerSurface",
            "Review needed" or "Scan pending" or "Allowed unscanned" => "AttentionSurface",
            "Enabled" or "Approved" or "Pinned" => "PositiveSurface",
            _ => "Raised"
        });

        private Brush Resource(string name) => (Brush)window.FindResource(name);

        public bool Marked
        {
            get => window.selected.Contains(Entry.Mod.Key);
            set
            {
                if (value) window.selected.Add(Entry.Mod.Key);
                else window.selected.Remove(Entry.Mod.Key);
                window.Summary.Text = $"{window.Mods.Items.Count} available  /  {window.selected.Count} selected";
                window.BulkButton.IsEnabled = window.selected.Count != 0;
            }
        }
    }
}
