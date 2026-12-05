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
    private IReadOnlyDictionary<string, string[]> missing = new Dictionary<string, string[]>();
    private bool importing;
    private LibraryFilter filter;
    private bool working;
    private bool closing;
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
        };
        Closing += (_, args) =>
        {
            if (working)
            {
                args.Cancel = closing = true;
                activeScan?.Cancel();
                CancelButton.IsEnabled = false;
                Status.Text = "Closing...";
            }
            else if (running is { HasExited: false })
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
    private void FilterLua(object sender, RoutedEventArgs e) => ApplyFilter(LibraryFilter.Lua);
    private void FilterReview(object sender, RoutedEventArgs e) => ApplyFilter(LibraryFilter.Review);

    private void ApplyFilter(LibraryFilter next)
    {
        filter = next;
        Refresh();
    }

    private bool NeedsReview(LibraryEntry entry) => entry.Current?.Decision == VersionDecision.Pending || entry.Issue is not null
        || missing.ContainsKey(entry.Mod.Key);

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

    private void CancelScan(object sender, RoutedEventArgs e)
    {
        activeScan?.Cancel();
        CancelButton.IsEnabled = false;
        Status.Text = "Stopping the scan...";
    }

    private void RenderPause()
    {
        PauseLabel.Text = library.State.ScansPaused ? "Resume scans" : "Pause scans";
        PauseIcon.Text = library.State.ScansPaused ? "\uE768" : "\uE769";
    }

    private void Refresh(string? keep = null)
    {
        keep ??= Current?.Mod.Key;
        missing = library.MissingDependencies();
        var search = Search.Text.Trim();
        Placeholder.Visibility = search.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        var view = library.State.Entries.Values.Where(entry => !importing || !Profile.Enabled.ContainsKey(entry.Mod.Key))
            .Where(entry => importing || filter switch
            {
                LibraryFilter.Java => entry.Mod.Kind != ModKind.Game,
                LibraryFilter.Lua => entry.Mod.Kind == ModKind.Game,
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
        SandboxPolicy.Text = !Profile.Strict ? "Steam on  /  only Java mods you allow are loaded"
            : Profile.Internet ? "Strict sandbox  /  outbound Internet allowed" : "Strict sandbox  /  network blocked";
        Heading.Text = importing ? "Import mods" : "Mod library";
        Summary.Text = importing ? $"{view.Length} available  /  {selected.Count} selected" : $"{view.Length} shown  /  {Profile.Enabled.Count} enabled";
        ImportActions.Visibility = JarButton.Visibility = importing ? Visibility.Visible : Visibility.Collapsed;
        LibraryFilters.Visibility = importing ? Visibility.Collapsed : Visibility.Visible;
        BulkButton.IsEnabled = selected.Count != 0;
        RenderPause();
        OptimiserButton.Visibility = fixture || (library.State.Game is { } game && (!Discovery.HasOptimiserEngine(game) || library.Optimiser is null))
            ? Visibility.Visible : Visibility.Collapsed;
        LibraryView.Tag = importing ? null : "Active";
        ImportView.Tag = importing ? "Active" : null;
        AllMods.Tag = filter == LibraryFilter.All ? "Active" : null;
        JavaMods.Tag = filter == LibraryFilter.Java ? "Active" : null;
        LuaMods.Tag = filter == LibraryFilter.Lua ? "Active" : null;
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
        var needs = entry is null ? null : missing.GetValueOrDefault(entry.Mod.Key);
        ToggleButton.IsEnabled = enabled || needs is null;
        MissingCard.Visibility = needs is not null ? Visibility.Visible : Visibility.Collapsed;
        MissingText.Text = needs is null ? "" : $"Install {string.Join(" and ", needs)} to use this mod, then press Scan for new mods.";
        DependencyButton.Visibility = entry?.Mod.Requires.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        DependencyButton.Content = needs is null ? "Resolve dependencies" : "Find in Workshop";
        var allowed = revision?.Decision == VersionDecision.Approved;
        var refused = revision?.Decision == VersionDecision.Denied;
        var issue = entry?.Issue;
        ReviewActions.Visibility = revision is not null && issue is null ? Visibility.Visible : Visibility.Collapsed;
        RetryButton.Visibility = ReportButton.Visibility = issue is not null ? Visibility.Visible : Visibility.Collapsed;
        RetryButton.IsEnabled = !working;
        ReviewTitle.Text = issue is null ? "What this mod can do" : "Why it's blocked";
        ReviewTitle.Foreground = (Brush)FindResource(issue is null ? "Ink" : "Danger");
        BypassButton.Content = issue is null ? "Allow without antivirus" : "Allow anyway";
        ApproveButton.IsEnabled = allowed || ((currentScan || revision?.AntivirusSkipped == true) && entry?.Issue is null);
        ApproveButton.Tag = allowed ? "Yes" : null;
        ApproveButton.Content = allowed ? "Allowed" : "Allow";
        DenyButton.Tag = refused ? "No" : null;
        DenyButton.Content = refused ? "Won't load" : "Don't load";
        BypassButton.Visibility = entry is { Missing: false } && !library.SkipsScan(entry) && (entry.Issue is not null || (!currentScan && revision?.AntivirusSkipped != true))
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
            AccessReport.Text = ScanIssue.Explain(entry.Issue);
        else if (revision is not null)
        {
            var access = revision.Findings.Length == 0 ? "No access patterns detected."
                : Inspection.Describe(revision.Findings);
            var scanStatus = revision.AntivirusSkipped ? "Antivirus skipped by user" : currentScan ? $"{revision.Scanner} passed" : $"Needs {library.ScannerName} scan";
            AccessReport.Text = $"Version {revision.Digest[..12]}\n{scanStatus}   |   {Decision(revision)}\n\n{access}";
            AccessReport.ToolTip = string.Join("\n", revision.Findings.Select(finding => $"{finding.Access}: {finding.Location}").Distinct().Take(20));
        }
        else
            AccessReport.Text = library.SkipsScan(entry) ? "Only Lua and game files, so it isn't scanned. You can change this in Settings." : "Scan pending";
    }

    private static string Decision(Revision revision) => revision.Decision switch
    {
        VersionDecision.Approved => "Allowed",
        VersionDecision.Denied => "Won't load",
        _ => "Needs your decision"
    };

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

    private void AddSelected(object sender, RoutedEventArgs e)
    {
        if (working || selected.Count == 0)
            return;
        var chosen = selected.Select(key => library.State.Entries[key]).ToArray();
        selected.Clear();
        importing = false;
        Enable(chosen);
    }

    private void EnableShown(object sender, RoutedEventArgs e)
    {
        if (!working)
            Enable(Mods.Items.OfType<ModRow>().Select(row => row.Entry));
    }

    private void Enable(IEnumerable<LibraryEntry> entries)
    {
        var (added, leftOut) = library.EnableAll(Profile, entries);
        Refresh();
        Status.Text = $"Enabled {added} {(added == 1 ? "mod" : "mods")} in {Profile.Name}."
            + (leftOut == 0 ? "" : $" {leftOut} left out: a second copy of another mod, or something they need is missing.");
    }

    private void DisableShown(object sender, RoutedEventArgs e)
    {
        if (working)
            return;
        var count = Mods.Items.OfType<ModRow>().Count(row => Profile.Enabled.Remove(row.Entry.Mod.Key));
        library.Save();
        Refresh();
        Status.Text = $"Disabled {count} {(count == 1 ? "mod" : "mods")} in {Profile.Name}.";
    }

    private void ToggleMod(object sender, RoutedEventArgs e)
    {
        if (working || Current is not { } entry || (missing.ContainsKey(entry.Mod.Key) && !Profile.Enabled.ContainsKey(entry.Mod.Key)))
            return;
        var enabled = !Profile.Enabled.Remove(entry.Mod.Key);
        if (enabled)
            Profile.Enabled[entry.Mod.Key] = null;
        library.Save();
        Refresh(entry.Mod.Key);
        if (enabled)
            Status.Text = $"{entry.Mod.Name} enabled in {Profile.Name}.";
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

    private async void InstallOptimiser(object sender, RoutedEventArgs e)
    {
        if (working || fixture || library.State.Game is not { } game)
            return;
        var profile = Profile;
        if (!Discovery.HasOptimiserEngine(game) && !EditDialog.Confirm(this, "Install PZO?",
                "Project Zomboid Optimiser makes the game run faster. This downloads the latest version and sets it up for the normal game too.\n\n"
                + "Your current launch settings are backed up first. Close Project Zomboid before you continue.", "Install PZO"))
            return;
        await Work(async (progress, token) =>
        {
            if (!Discovery.HasOptimiserEngine(game))
                await OptimiserSetup.Install(game, progress, token);
            library.Import(Discovery.Find(game));
            if (library.Optimiser is not { } mod)
            {
                Workshop(Discovery.OptimiserItem);
                return "One step left: subscribe to PZO in Steam. When the download finishes, press Scan for new mods and enable it.";
            }
            library.EnableAll(profile, [mod]);
            if (!library.State.ScansPaused && library.OptimiserEngine is { } engine && library.NeedsScan(engine))
            {
                await library.PrepareScanner(progress, token);
                await library.Refresh(engine, progress, token);
            }
            return $"PZO is installed and enabled in {profile.Name}.";
        }, canScan: true);
    }

    private void SetupBuddy(object sender, RoutedEventArgs e)
    {
        if (working || fixture)
            return;
        var entry = library.State.Entries.GetValueOrDefault($"steam:{Discovery.BuddyItem}:{Discovery.BuddyId}");
        if (entry is null || entry.Missing)
        {
            Workshop(Discovery.BuddyItem);
            Status.Text = "Subscribe to ZombieBuddy in Steam. When the download finishes, press Scan for new mods.";
            return;
        }
        Profile.Enabled.TryAdd(entry.Mod.Key, null);
        library.Save();
        importing = false;
        Search.Clear();
        Refresh(entry.Mod.Key);
        Status.Text = "ZombieBuddy added. It needs your permission before it loads.";
    }

    private async void ScanNewMods(object sender, RoutedEventArgs e)
    {
        if (importing && Discovery.IsItem(Search.Text.Trim()) && !Mods.Items.OfType<ModRow>().Any())
            Workshop(Search.Text.Trim());
        else
            await ScanLibrary(retry: true);
    }

    // Only mods without a result get scanned. Play checks the files of every enabled mod again before it starts.
    private async Task ScanLibrary(bool retry = false)
    {
        if (fixture)
            return;
        await Work(async (progress, token) =>
        {
            library.UpdateReports(token);
            progress("Detecting installed and subscribed mods");
            library.Import(Discovery.Find(library.State.Game));
            await Dispatcher.InvokeAsync(() => Refresh());
            if (library.State.ScansPaused)
                return $"{library.State.Entries.Count} mods detected. Antivirus scans are paused.";
            var required = library.State.Profiles.SelectMany(profile => profile.Enabled.Keys).ToHashSet();
            foreach (var profile in library.State.Profiles)
            {
                try { required.UnionWith(library.Resolve(profile).Select(entry => entry.Mod.Key)); }
                catch (Exception error) when (error is MissingDependencyException or InvalidDataException) { }
            }
            var fresh = library.State.Entries.Values.Where(entry => library.NeedsScan(entry, retry)
                && (entry.Mod.Kind != ModKind.Game || required.Contains(entry.Mod.Key)))
                .OrderByDescending(entry => required.Contains(entry.Mod.Key)).ToArray();
            if (fresh.Length != 0)
                await library.PrepareScanner(progress, token);
            foreach (var entry in fresh)
            {
                token.ThrowIfCancellationRequested();
                try { await library.Refresh(entry, progress, token); }
                catch (Exception error) when (error is IOException or InvalidDataException or InvalidOperationException or UnauthorizedAccessException
                                                    or System.ComponentModel.Win32Exception) { }
            }
            var pending = library.State.Entries.Values.Count(entry => entry.Current?.Decision == VersionDecision.Pending && entry.Issue is null);
            var blocked = library.State.Entries.Values.Count(entry => entry.Issue is not null);
            return $"{library.State.Entries.Count} mods detected  /  {pending} awaiting review  /  {blocked} scan issues";
        }, canScan: true);
    }

    private void Review(bool approve)
    {
        if (working || Current is not { Current: { } revision } entry
            || revision.Decision == (approve ? VersionDecision.Approved : VersionDecision.Denied))
            return;
        if (approve)
        {
            if (!AskPermission(entry, revision, "Cancel"))
                return;
        }
        library.Decide(entry, revision, approve);
        Refresh(entry.Mod.Key);
        Status.Text = approve ? "Allowed. Updates to this mod will ask again." : "This version won't load.";
    }

    private bool AskPermission(LibraryEntry entry, Revision revision, string no)
    {
        var wants = revision.Findings.Length == 0 ? "No file, internet or program access was found in it." : "It can:\n\n" + Inspection.Describe(revision.Findings);
        return EditDialog.Confirm(this, $"Allow {entry.Mod.Name}?",
            $"{wants}\n\nOnce allowed, the mod isn't limited to this list. Places it works out while running can't be shown here, but the KnoxWard menu in the game logs what it uses.",
            "Allow", confirmByDefault: false, no: no);
    }

    private void ApproveVersion(object sender, RoutedEventArgs e) => Review(true);
    private void DenyVersion(object sender, RoutedEventArgs e) => Review(false);

    private async void ScanAgain(object sender, RoutedEventArgs e)
    {
        if (working || fixture || Current is not { } entry)
            return;
        await Work(async (progress, token) =>
        {
            await library.PrepareScanner(progress, token);
            try { await library.Refresh(entry, progress, token); }
            // The details panel explains what went wrong
            catch (InvalidDataException) when (entry.Issue is not null) { return $"{entry.Mod.Name} is still blocked."; }
            return $"{entry.Mod.Name} passed its scan.";
        }, canScan: true);
    }

    private void ShowReport(object sender, RoutedEventArgs e)
    {
        if (Current is { Issue: { } issue } entry)
            EditDialog.Confirm(this, $"Scan report: {entry.Mod.Name}", issue, "Close", cancel: false);
    }

    private async void AllowUnscanned(object sender, RoutedEventArgs e)
    {
        if (working || fixture || Current is not { } entry)
            return;
        await Work(async (progress, _) =>
        {
            var digest = library.SourceDigest(entry);
            var risk = entry.Issue is { } issue ? "\n\n" + ScanIssue.Explain(issue) : "";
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

    private void ResolveDependencies(object sender, RoutedEventArgs e)
    {
        if (working || Current is not { } entry)
            return;
        if (missing.GetValueOrDefault(entry.Mod.Key) is { } needs)
        {
            OfferDependency(new(entry.Mod.Name, needs[0]));
            return;
        }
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
            Refresh();
            Status.Text = $"{required.Length} dependencies ready for review.";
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
        if (settings.Rescan)
            await ScanLibrary();
    }

    private async void PlayGame(object sender, RoutedEventArgs e)
    {
        if (fixture || working || running is { HasExited: false })
            return;
        var profile = Profile;
        await Work(async (progress, token) =>
        {
            Selection choice;
            while (true)
            {
                choice = await library.Verify(profile, progress, token, allowNewScans: !library.State.ScansPaused);
                var undecided = choice.Skipped.Where(item => item.Review is not null).ToArray();
                if (undecided.Length == 0)
                    break;
                await Dispatcher.InvokeAsync(() =>
                {
                    foreach (var item in undecided)
                        library.Decide(item.Entry, item.Review!, AskPermission(item.Entry, item.Review!, "Don't load"));
                });
            }
            var failed = choice.Skipped.Where(item => !item.Refused).Select(item => $"{item.Entry.Mod.Name}\n{ScanIssue.Explain(item.Reason)}").ToArray();
            if (failed.Length != 0 && !await Dispatcher.InvokeAsync(() => EditDialog.Confirm(this, "Some mods can't load",
                    string.Join("\n\n", failed), "Play without them")))
                return "Launch cancelled.";
            var plan = GameLaunch.Prepare(library, profile, choice.Versions);
            GameLaunch.StageGame(plan, progress);
            token.ThrowIfCancellationRequested();
            running?.Dispose();
            running = GameLaunch.Start(plan);
            return $"{profile.Name} is running" + (choice.Skipped.Count == 0 ? "." : $" without {string.Join(", ", choice.Skipped.Select(item => item.Entry.Mod.Name))}.");
        }, canScan: true);
    }

    private async Task Work(Func<Action<string>, CancellationToken, Task<string>> operation, bool canScan = false)
    {
        if (working)
            return;
        working = true;
        using var cancellation = canScan ? new CancellationTokenSource() : null;
        activeScan = cancellation;
        Profiles.IsEnabled = Play.IsEnabled = false;
        BypassButton.IsEnabled = RetryButton.IsEnabled = false;
        Busy.Visibility = Visibility.Visible;
        CancelButton.Visibility = canScan ? Visibility.Visible : Visibility.Collapsed;
        CancelButton.IsEnabled = true;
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
            EditDialog.Confirm(this, "Profile needs attention", error.Message, "OK", cancel: false);
        }
        finally
        {
            working = false;
            activeScan = null;
            Profiles.IsEnabled = Play.IsEnabled = true;
            Busy.Visibility = CancelButton.Visibility = Visibility.Collapsed;
            Refresh();
            if (closing)
            {
                closing = false;
                Close();
            }
            else if (resumeRequested)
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
            new("fixture-map", "Knox County map pack", "fixture", "KnoxMap", "12345", ModKind.Game, [], LuaOnly: true),
            new("fixture-patch", "Boots patch", "fixture", "BootsPatch", "12346", ModKind.Game, ["BootsExpanded"], LuaOnly: true)];
        foreach (var mod in mods)
            library.State.Entries[mod.Key] = new() { Mod = mod };
        var runtime = library.State.Entries["fixture-buddy"];
        runtime.Latest = new string('a', 64);
        runtime.Revisions[runtime.Latest] = new(runtime.Mod, runtime.Latest, DateTimeOffset.UtcNow, "Fixture", [], VersionDecision.Approved, library.ScannerName);
        var example = library.State.Entries["fixture-limbs"];
        example.Latest = new string('b', 64);
        example.Revisions[example.Latest] = new(example.Mod, example.Latest, DateTimeOffset.UtcNow, "Fixture",
            [new Finding("Read or write files", "Example.jar", "<Zomboid>/Lua/limbs.json"), new Finding("Read or write files", "Example.jar", ".../config.txt"),
                new Finding("Use the internet", "Example.jar", "example.com")], Scanner: library.ScannerName);
    }

    private void VerifyFixture(string capture)
    {
        try
        {
            Search.Text = "ZombieBuddy";
            UpdateLayout();
            var typed = (ScrollViewer)Search.Template.FindName("PART_ContentHost", Search);
            if (typed.ViewportHeight < typed.ExtentHeight)
                throw new InvalidOperationException("The search text does not fit its box.");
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
            if (!Mods.Items.OfType<ModRow>().Select(row => row.Entry.Mod.Key).Order().SequenceEqual(["fixture-limbs", "fixture-patch"]))
                throw new InvalidOperationException("Needs review did not filter the library.");
            ApplyFilter(LibraryFilter.Java);
            if (Mods.Items.Count != 4)
                throw new InvalidOperationException("The Java filter included a non-Java mod.");
            ApplyFilter(LibraryFilter.Lua);
            if (!Mods.Items.OfType<ModRow>().Select(row => row.Entry.Mod.Key).Order().SequenceEqual(["fixture-map", "fixture-patch"]))
                throw new InvalidOperationException("The Lua filter included a Java mod.");
            EnableShown(this, new RoutedEventArgs());
            if (!Profile.Enabled.ContainsKey("fixture-map") || Profile.Enabled.Count != 1)
                throw new InvalidOperationException("Enable all ignored the filter or a missing dependency.");
            if (Mods.Items.OfType<ModRow>().Single(row => row.Entry.Mod.Key == "fixture-map").Status != "Enabled")
                throw new InvalidOperationException("A Lua mod is waiting for a scan it doesn't need.");
            DisableShown(this, new RoutedEventArgs());
            ApplyFilter(LibraryFilter.All);
            Mods.SelectedItem = Mods.Items.OfType<ModRow>().Single(row => row.Entry.Mod.Key == "fixture-patch");
            ToggleMod(this, new RoutedEventArgs());
            if (ToggleButton.IsEnabled || Profile.Enabled.Count != 0)
                throw new InvalidOperationException("A mod with a missing dependency could be enabled.");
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

    private enum LibraryFilter { All, Java, Lua, Review }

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
        private bool Incomplete => Entry.Issue is null && window.missing.ContainsKey(Entry.Mod.Key);
        public Visibility WarningVisibility => Incomplete ? Visibility.Visible : Visibility.Collapsed;
        public string Status => Incomplete ? "Missing dependency" : window.Profile.Enabled.GetValueOrDefault(Entry.Mod.Key) is not null ? "Pinned"
            : Entry.Missing ? "Source missing" : Entry.Issue is not null ? "Scan blocked"
            : window.library.SkipsScan(Entry) ? window.Profile.Enabled.ContainsKey(Entry.Mod.Key) ? "Enabled" : "Detected"
            : Entry.Current is { AntivirusSkipped: true, Decision: VersionDecision.Approved } ? "Allowed unscanned"
            : Entry.Current is { AntivirusSkipped: false } current && current.Scanner != window.library.ScannerName ? "Scan pending"
            : Entry.Current?.Decision switch
            {
                VersionDecision.Denied => "Won't load",
                VersionDecision.Pending => "Needs decision",
                VersionDecision.Approved => window.Profile.Enabled.ContainsKey(Entry.Mod.Key) ? "Enabled" : "Allowed",
                _ => window.Profile.Enabled.ContainsKey(Entry.Mod.Key) ? "Scan pending" : "Detected"
            };
        public Brush StatusBrush => Resource(Status switch
        {
            "Scan blocked" or "Won't load" or "Source missing" => "Danger",
            "Missing dependency" or "Needs decision" or "Scan pending" or "Allowed unscanned" => "Attention",
            "Enabled" or "Allowed" or "Pinned" => "Positive",
            _ => "Muted"
        });
        public Brush StatusBackground => Resource(Status switch
        {
            "Scan blocked" or "Won't load" or "Source missing" => "DangerSurface",
            "Missing dependency" or "Needs decision" or "Scan pending" or "Allowed unscanned" => "AttentionSurface",
            "Enabled" or "Allowed" or "Pinned" => "PositiveSurface",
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
