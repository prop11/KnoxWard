using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using System.Diagnostics;

namespace PzMods.Desktop;

public partial class MainWindow : Window
{
    public static readonly StyledProperty<double> TypeColumnWidthProperty = AvaloniaProperty.Register<MainWindow, double>(nameof(TypeColumnWidth), 111);

    public double TypeColumnWidth
    {
        get => GetValue(TypeColumnWidthProperty);
        private set => SetValue(TypeColumnWidthProperty, value);
    }

    public static readonly StyledProperty<bool> SeveralProfilesProperty = AvaloniaProperty.Register<MainWindow, bool>(nameof(SeveralProfiles));

    public bool SeveralProfiles
    {
        get => GetValue(SeveralProfilesProperty);
        private set => SetValue(SeveralProfilesProperty, value);
    }

    private readonly Library library;
    private readonly bool fixture;
    private readonly HashSet<string> selected = new(StringComparer.OrdinalIgnoreCase);
    private IReadOnlyDictionary<string, string[]> missing = new Dictionary<string, string[]>();
    // Mods that are off but would load anyway because an enabled mod needs them -> names of those mods
    private Dictionary<string, List<string>> neededBy = [];
    private bool importing;
    private LibraryFilter filter;
    // The status the summary strip is showing, when filter is Problem
    private string? problem;
    private bool working;
    private bool closing;
    private CancellationTokenSource? activeScan;
    private bool resumeRequested;
    private bool steamPending;
    private Process? running;
    private LaunchPlan? playing;
    private DateTime? askedToClose;
    private bool Open => running is { HasExited: false };
    private LibraryEntry? Current => (Mods.SelectedItem as ModRow)?.Entry;
    private Profile Profile => (Profiles.SelectedItem as Profile) ?? library.State.Profiles[0];

    public MainWindow(Library library, bool fixture)
    {
        this.library = library;
        this.fixture = fixture;
        InitializeComponent();
        SizeChanged += (_, args) =>
        {
            TypeColumnWidth = args.NewSize.Width < 1164 ? 0 : 111;
            Panes.ColumnDefinitions[1].Width = new GridLength(args.NewSize.Width < 1164 ? 270 : 290);
            // A short window needs the room for the mods
            var low = args.NewSize.Height < 700;
            Banner.Height = low ? 94 : 154;
            BannerTop.IsVisible = !low;
            Classes.Set("Low", low);
            Logo.Margin = new Thickness(8, 0, 0, low ? 14 : 33);
            BannerText.Margin = low ? new Thickness(25, 6, 23, 9) : new Thickness(25, 19, 23, 19);
        };
        if (Screens.Primary is { } primary)
            Fit(primary.WorkingArea.Size.ToSize(primary.Scaling));
        Opened += (_, _) =>
        {
            if (WindowState != WindowState.Normal || Screens.ScreenFromWindow(this) is not { } screen)
                return;
            Fit(screen.WorkingArea.Size.ToSize(screen.Scaling));
            // The title bar has to be within reach
            if (Position.Y < screen.WorkingArea.Y || Position.X < screen.WorkingArea.X)
                Position = new PixelPoint(Math.Max(Position.X, screen.WorkingArea.X), Math.Max(Position.Y, screen.WorkingArea.Y));
        };
        KeyDown += (_, args) =>
        {
            if (args.Key == Key.F11)
            {
                WindowState = WindowState == WindowState.FullScreen ? WindowState.Normal : WindowState.FullScreen;
                args.Handled = true;
            }
            if (args.Key == Key.F && args.KeyModifiers == KeyModifiers.Control)
            {
                Search.Focus();
                Search.SelectAll();
                args.Handled = true;
            }
        };
        SetUpOrdering();
        LegendButton.Flyout = new Flyout { Content = Legend(), Placement = PlacementMode.BottomEdgeAlignedRight };
        RefreshProfiles(library.State.SelectedProfile);
        Loaded += async (_, _) =>
        {
            if (fixture)
                return;
            _ = CheckForUpdate();
            _ = CountModUpdates();
            await AskAboutSaves(Profile);
            await ScanLibrary();
        };
        // The new version takes over once this one is gone
        Closed += (_, _) =>
        {
            if (ready is not null && SelfUpdate.Root is { } root)
                SelfUpdate.Begin(ready, root, restart);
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
            else if (Open)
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
        if (IsVisible && !working)
            RunSteamRequest();
    }

    private void RunSteamRequest()
    {
        steamPending = false;
        if (Open)
        {
            Status.Text = "The game is already open.";
            return;
        }
        Profiles.SelectedItem = library.State.Profiles.FirstOrDefault(profile => profile.Id == library.State.SteamProfile);
        if (Profiles.SelectedItem is not null)
            PlayGame(this, new RoutedEventArgs());
    }

    /// <summary>Laptops and scaled displays can have less room than the usual size, and a window's edges and title bar must stay on the screen.</summary>
    internal void Fit(Size screen)
    {
        const double edges = 18, titleBar = 42;
        var (width, height) = (screen.Width - edges, screen.Height - titleBar);
        (MinWidth, MinHeight) = (Math.Min(MinWidth, width), Math.Min(MinHeight, height));
        (Width, Height) = (Math.Min(Width, width), Math.Min(Height, height));
    }

    private string SearchText => Search.Text?.Trim() ?? "";
    internal IBrush Paint(string name) => (IBrush)this.FindResource(name)!;

    internal string ModName(string key) => library.State.Entries.GetValueOrDefault(key)?.Mod.Name ?? key;

    internal void RefreshProfiles(string? select)
    {
        SeveralProfiles = library.State.Profiles.Count > 1;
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
        importing = ordering = false;
        Refresh();
    }

    private void ShowImport(object sender, RoutedEventArgs e)
    {
        ordering = false;
        importing = true;
        Refresh();
    }

    private void FilterAll(object sender, RoutedEventArgs e) => ApplyFilter(LibraryFilter.All);
    private void FilterJava(object sender, RoutedEventArgs e) => ApplyFilter(LibraryFilter.Java);
    private void FilterLua(object sender, RoutedEventArgs e) => ApplyFilter(LibraryFilter.Lua);

    private void ApplyFilter(LibraryFilter next, string? kind = null)
    {
        (filter, problem) = (next, kind);
        Refresh();
    }

    private async void TogglePause(object sender, RoutedEventArgs e)
    {
        library.State.ScansPaused = !library.State.ScansPaused;
        if (library.State.ScansPaused)
        {
            resumeRequested = false;
            activeScan?.Cancel();
            Status.Text = activeScan is null ? "Virus scans paused." : "Stopping the virus scan...";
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
        Status.Text = "Stopping...";
    }

    private void RenderPause()
    {
        PauseLabel.Text = library.State.ScansPaused ? "Resume virus scans" : "Pause virus scans";
        PauseIcon.Text = library.State.ScansPaused ? "\uE768" : "\uE769";
    }

    private void Refresh(string? keep = null)
    {
        keep ??= Current?.Mod.Key;
        missing = library.MissingDependencies();
        neededBy = [];
        foreach (var (key, off) in library.NeedsOffMods(Profile))
            foreach (var item in off)
                (neededBy.TryGetValue(item, out var names) ? names : neededBy[item] = []).Add(library.State.Entries[key].Mod.Name);
        var search = SearchText;
        Placeholder.IsVisible = search.Length == 0;
        var order = ordering ? LoadOrder.Current(library, Profile) : [];
        UpdateClashes();
        var problems = RenderProblems();
        if (filter == LibraryFilter.Problem && !problems.Contains(problem!))
            (filter, problem) = (LibraryFilter.All, null);
        IEnumerable<ModRow> view = (ordering ? (IEnumerable<LibraryEntry>)order : library.State.Entries.Values).Where(entry => !importing || !Profile.Enabled.ContainsKey(entry.Mod.Key))
            .Where(entry => importing || ordering || filter switch
            {
                LibraryFilter.Java => entry.Mod.Kind != ModKind.Game,
                LibraryFilter.Lua => entry.Mod.Kind == ModKind.Game,
                _ => true
            })
            .Where(entry => search.Length == 0 || entry.Mod.Name.Contains(search, StringComparison.OrdinalIgnoreCase)
                || (entry.Mod.WorkshopId?.Contains(search, StringComparison.Ordinal) ?? false)
                || entry.Mod.ModId.Contains(search, StringComparison.OrdinalIgnoreCase))
            .Select(entry => new ModRow(this, entry))
            .Where(row => importing || ordering || filter != LibraryFilter.Problem || (row.NeedsAttention && row.Kind == problem));
        view = ordering ? view : Sorted(view, Profile.Sort);
        var rows = view.ToArray();
        if (ordering)
        {
            var places = order.Select((entry, place) => (entry.Mod.Key, place)).ToDictionary(item => item.Key, item => item.place + 1);
            foreach (var row in rows)
                row.Position = places[row.Entry.Mod.Key];
        }
        Mods.ItemsSource = !ordering && !importing && Profile.Sort == ModSort.EnabledFirst && filter != LibraryFilter.Problem ? Grouped(rows) : rows;
        if (keep is not null)
            Mods.SelectedItem = rows.FirstOrDefault(row => row.Entry.Mod.Key == keep);
        ProfileName.Text = Profile.Name;
        SandboxPolicy.Text = !Profile.Strict ? "Steam on  /  only Java mods you allow are loaded"
            : Profile.Internet ? "Strict sandbox  /  outbound Internet allowed" : "Strict sandbox  /  network blocked";
        Heading.Text = importing ? "Import mods" : ordering ? "Load order" : "Mod library";
        Summary.Text = ordering ? $"{order.Count} mods  /  drag to change the order" : importing ? $"{rows.Length} available  /  {selected.Count} selected" : $"{rows.Length} shown  /  {Profile.Enabled.Count} enabled";
        ImportActions.IsVisible = JarButton.IsVisible = importing;
        LibraryFilters.IsVisible = !importing && !ordering;
        OrderActions.IsVisible = ordering;
        SortBox.IsVisible = !ordering;
        if (SortBox.SelectedIndex != (int)Profile.Sort)
            SortBox.SelectedIndex = (int)Profile.Sort;
        var gone = library.State.Entries.Values.Count(entry => entry.Missing);
        RemoveMissingButton.IsVisible = !ordering && !importing && gone != 0;
        RemoveMissingButton.Content = $"Remove missing ({gone})";
        UndoButton.IsVisible = undo?.Profile == Profile;
        BulkButton.IsEnabled = selected.Count != 0;
        RenderPause();
        OptimiserButton.IsVisible = fixture || (library.State.Game is { } game && (!Discovery.HasOptimiserEngine(game) || library.Optimiser is null));
        LibraryView.Tag = importing || ordering ? null : "Active";
        OrderView.Tag = ordering ? "Active" : null;
        ImportView.Tag = importing ? "Active" : null;
        AllMods.Tag = filter == LibraryFilter.All ? "Active" : null;
        JavaMods.Tag = filter == LibraryFilter.Java ? "Active" : null;
        LuaMods.Tag = filter == LibraryFilter.Lua ? "Active" : null;
        EmptyLibrary.IsVisible = rows.Length == 0;
        EmptyLibrary.Text = search.Length != 0 ? "No mods match this search" : filter == LibraryFilter.Problem ? "Nothing left to sort out here" : importing ? "No mods to import" : ordering ? "Enable some mods first" : "No mods in this view";
        RenderDetails();
    }

    private void ChangeMod(object sender, SelectionChangedEventArgs e) => RenderDetails();

    /// <summary>Mods that need a look first, then the ones that are on, then the rest, each under a heading.</summary>
    private static object[] Grouped(ModRow[] rows)
    {
        var groups = new[]
        {
            ("Needs attention", rows.Where(row => row.NeedsAttention).ToArray()),
            ("On", rows.Where(row => !row.NeedsAttention && row.Enabled).ToArray()),
            ("Off", rows.Where(row => !row.NeedsAttention && !row.Enabled).ToArray())
        };
        return [.. groups.Where(group => group.Item2.Length != 0).SelectMany(group => group.Item2.Prepend<object>(new GroupHeader(group.Item1, group.Item2.Length)))];
    }

    /// <summary>
    /// One chip per kind of problem in the whole library, whatever the search or filter, so nothing hides behind
    /// them. A chip shows only those mods; pressing it again shows everything. Returns the kinds it showed.
    /// </summary>
    private HashSet<string> RenderProblems()
    {
        var counts = importing || ordering ? [] : library.State.Entries.Values.Select(entry => new ModRow(this, entry)).Where(row => row.NeedsAttention)
            .GroupBy(row => row.Kind).OrderBy(group => StatusLook.Of(group.Key).Rank).Select(group => (Kind: group.Key, Count: group.Count())).ToArray();
        ProblemStrip.Children.Clear();
        foreach (var (kind, count) in counts)
        {
            var look = StatusLook.Of(kind);
            var active = filter == LibraryFilter.Problem && problem == kind;
            var chip = new Button
            {
                Content = new StackPanel
                {
                    Orientation = Avalonia.Layout.Orientation.Horizontal,
                    Children =
                    {
                        new TextBlock { Text = look.Glyph, Classes = { "IconText" }, FontSize = 12, Foreground = Paint(look.Brush), Margin = new Thickness(0, 0, 6, 0) },
                        new TextBlock { Text = StatusLook.Chip(kind, count), Foreground = Paint(look.Brush), FontSize = 12.5, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center }
                    }
                },
                Background = Paint(look.Brush + "Surface"),
                BorderBrush = active ? Paint(look.Brush) : Paint(look.Brush + "Surface"),
                Padding = new Thickness(10, 5), Margin = new Thickness(0, 0, 6, 4),
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left
            };
            ToolTip.SetTip(chip, active ? "Show every mod again" : $"Show only these. {look.Tip}");
            Avalonia.Automation.AutomationProperties.SetName(chip, StatusLook.Chip(kind, count));
            chip.Click += (_, _) => ApplyFilter(active ? LibraryFilter.All : LibraryFilter.Problem, active ? null : kind);
            ProblemStrip.Children.Add(chip);
        }
        ProblemStrip.IsVisible = counts.Length != 0;
        return [.. counts.Select(item => item.Kind)];
    }

    /// <summary>Every status with its badge and what it means, for the button next to the Status heading.</summary>
    private Control Legend()
    {
        var list = new StackPanel { Spacing = 7, Margin = new Thickness(4), MaxWidth = 430 };
        list.Children.Add(new TextBlock { Text = "What the statuses mean", FontWeight = FontWeight.Bold, Margin = new Thickness(0, 0, 0, 3) });
        foreach (var kind in StatusLook.Kinds.OrderBy(kind => StatusLook.Of(kind).Rank))
        {
            var look = StatusLook.Of(kind);
            var badge = new Border
            {
                Background = Paint(look.Brush + "Surface"), CornerRadius = new CornerRadius(9), Padding = new Thickness(8, 3), Width = 176, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
                Child = new StackPanel
                {
                    Orientation = Avalonia.Layout.Orientation.Horizontal,
                    Children =
                    {
                        new TextBlock { Text = look.Glyph, Classes = { "IconText" }, FontSize = 12, Foreground = Paint(look.Brush), Margin = new Thickness(0, 0, 5, 0) },
                        new TextBlock { Text = StatusLook.Label(kind), Foreground = Paint(look.Brush), FontWeight = FontWeight.SemiBold, FontSize = 11.5, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center }
                    }
                }
            };
            var line = new DockPanel();
            DockPanel.SetDock(badge, Dock.Left);
            line.Children.Add(badge);
            line.Children.Add(new TextBlock { Text = look.Tip, TextWrapping = TextWrapping.Wrap, FontSize = 12, Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center });
            list.Children.Add(line);
        }
        return list;
    }

    private void RenderDetails()
    {
        if (ToggleButton is null)
            return;
        var entry = Current;
        var enabled = entry is not null && Profile.Enabled.ContainsKey(entry.Mod.Key);
        var revision = entry?.Current;
        var currentScan = revision is not null && revision.Scanner == library.ScannerName;
        var kind = entry is null ? null : new ModRow(this, entry).Kind;
        ToggleButton.IsVisible = entry is not null && !importing;
        ToggleButton.Content = enabled ? "Disable in profile" : "Enable in profile";
        var needs = entry is null ? null : missing.GetValueOrDefault(entry.Mod.Key);
        ToggleButton.IsEnabled = enabled || needs is null;
        // The button that deals with the mod's problem stands out, the rest stay plain
        ToggleButton.Classes.Set("Primary", kind == "Needed by" || (enabled && kind is "Had errors" or "Wrong game build"));
        MissingCard.IsVisible = needs is not null;
        MissingText.Text = needs is null ? "" : $"Install {string.Join(" and ", needs)} to use this mod, then press Find new mods.";
        DependencyButton.IsVisible = needs is not null;
        DependencyButton.Classes.Set("Primary", needs is not null);
        ResolveItem.IsVisible = needs is null && entry?.Mod.Requires.Length > 0;
        FixButton.IsVisible = entry is not null && !importing && kind is "Conflict" or "Source missing";
        FixButton.Content = kind == "Conflict" ? "Sort out conflicts" : "Remove from library";
        FixButton.IsEnabled = !working;
        var allowed = revision?.Decision == VersionDecision.Approved;
        var refused = revision?.Decision == VersionDecision.Denied;
        var issue = entry?.Issue;
        ReviewActions.IsVisible = revision is not null && issue is null;
        RetryButton.IsVisible = ReportItem.IsVisible = issue is not null;
        RetryButton.IsEnabled = !working;
        ReviewTitle.Text = issue is null ? "What this mod can do" : "Why it's blocked";
        ReviewTitle.Foreground = Paint(issue is null ? "Ink" : "Danger");
        BypassButton.Content = issue is null ? "Allow without antivirus" : "Allow anyway";
        ApproveButton.IsEnabled = allowed || ((currentScan || revision?.AntivirusSkipped == true) && entry?.Issue is null);
        ApproveButton.Tag = allowed ? "Yes" : null;
        ApproveButton.Content = allowed ? "Allowed" : "Allow";
        DenyButton.Tag = refused ? "No" : null;
        DenyButton.Content = refused ? "Won't load" : "Don't load";
        BypassButton.IsVisible = entry is { Missing: false } && !library.SkipsScan(entry) && (entry.Issue is not null || (!currentScan && revision?.AntivirusSkipped != true));
        BypassButton.IsEnabled = !working;
        RollbackItem.IsVisible = entry is not null && PreviousApproved(entry) is not null;
        LatestItem.IsVisible = entry is not null && Profile.Enabled.GetValueOrDefault(entry.Mod.Key) is not null;
        WorkshopItem.IsVisible = entry?.Mod.WorkshopId is not null;
        FolderItem.IsVisible = entry is { Missing: false };
        RemoveItem.IsVisible = entry is not null && !importing && !ordering && kind != "Source missing";
        RemoveItem.IsEnabled = !working;
        MoreButton.IsVisible = new[] { ReportItem, ResolveItem, RollbackItem, LatestItem, WorkshopItem, FolderItem, RemoveItem }.Any(item => item.IsVisible);
        if (entry is null)
        {
            DetailsTitle.Text = "No mod selected";
            DetailsBody.Text = "";
            DetailsIcon.Background = Paint("BlueSurface");
            DetailsGlyph.Foreground = Paint("Blue");
            DetailsGlyph.Text = "\uE946";
            ReviewCard.IsVisible = NoteCard.IsVisible = false;
            return;
        }
        var row = new ModRow(this, entry);
        DetailsIcon.Background = row.KindBackground;
        DetailsGlyph.Foreground = row.KindColor;
        DetailsGlyph.Text = row.KindGlyph;
        ReviewCard.IsVisible = true;
        ToolTip.SetTip(AccessReport, null);
        DetailsTitle.Text = entry.Mod.Name;
        var details = entry.Mod.WorkshopId is null ? new List<string> { "Local files", entry.Mod.Source } : [entry.Mod.Origin];
        if (entry.Added is { } added)
            details.Add($"In your library since {added.LocalDateTime:d MMM yyyy}");
        if (entry.Mod.Requires.Length > 0)
            details.Add("Requires " + string.Join(", ", entry.Mod.Requires));
        if (entry.Mod.MinBuild is not null || entry.Mod.MaxBuild is not null)
            details.Add($"Game builds {entry.Mod.MinBuild ?? "any"} to {entry.Mod.MaxBuild ?? "latest"}");
        if (Profile.Enabled.GetValueOrDefault(entry.Mod.Key) is { } pin)
            details.Add($"Pinned to {pin[..12]}");
        if (!Profile.Enabled.ContainsKey(entry.Mod.Key) && neededBy.GetValueOrDefault(entry.Mod.Key) is { } by)
            details.Add($"Off, but {string.Join(", ", by.Order())} {(by.Count == 1 ? "needs" : "need")} it. Play asks what to do.");
        DetailsBody.Text = string.Join("\n", details);
        RenderNotes(entry);
        if (entry.Issue is not null)
            AccessReport.Text = ScanIssue.Explain(entry.Issue);
        else if (revision is not null)
        {
            var access = revision.Findings.Length == 0 ? "No access patterns detected."
                : Inspection.Describe(revision.Findings);
            var scanStatus = revision.AntivirusSkipped ? "Antivirus skipped by user" : currentScan ? $"{revision.Scanner} passed" : $"Needs {library.ScannerName} scan";
            AccessReport.Text = $"Version {revision.Digest[..12]}\n{scanStatus}   |   {Decision(revision)}\n\n{access}";
            ToolTip.SetTip(AccessReport, revision.Findings.Length == 0 ? null : string.Join("\n", revision.Findings.Select(finding => $"{finding.Access}: {finding.Location}").Distinct().Take(20)));
        }
        else
            AccessReport.Text = library.SkipsScan(entry) ? "Only Lua and game files, so it isn't virus scanned. You can change this in Settings." : "Virus scan pending";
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

    private async void MatchNormalGame(object sender, RoutedEventArgs e)
    {
        if (working)
            return;
        var count = LoadOrder.NormalGame().Count;
        if (count == 0)
        {
            Status.Text = "The normal game has no mods turned on.";
            return;
        }
        if (!await EditDialog.Confirm(this, "Match the normal game?", $"{Profile.Name} gets the {count} mods that are on in the normal game, in the same load order. This replaces the profile's current mod list.", "Match"))
            return;
        var (added, leftOut) = LoadOrder.UseNormalGame(library, Profile);
        selected.Clear();
        importing = ordering = false;
        Refresh();
        Status.Text = $"{Profile.Name} now has the normal game's {added} mods and load order." + (leftOut == 0 ? "" : $" {leftOut} could not be found, or need something that is missing.");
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
        var chosen = selected.Select(key => library.State.Entries[key]).ToArray();
        selected.Clear();
        importing = ordering = false;
        await Enable(chosen);
    }

    private async void EnableShown(object sender, RoutedEventArgs e)
    {
        if (!working)
            await Enable(Mods.Items.OfType<ModRow>().Select(row => row.Entry).ToArray());
    }

    private async Task Enable(IReadOnlyList<LibraryEntry> entries)
    {
        var (wanted, note) = await PickVersions(entries);
        var (added, leftOut) = library.EnableAll(Profile, wanted);
        Refresh();
        StartIndexing();
        Status.Text = $"Enabled {added} {(added == 1 ? "mod" : "mods")} in {Profile.Name}."
            + (leftOut == 0 ? "" : $" {leftOut} left out: a second copy of another mod, or something they need is missing.") + note;
    }

    /// <summary>
    /// When mods being turned on look like versions of one mod, such as an original and an extended edition from
    /// the same Workshop item, asks which one to use. Leaves out the other.
    /// </summary>
    private async Task<(IReadOnlyList<LibraryEntry> Wanted, string Note)> PickVersions(IReadOnlyList<LibraryEntry> entries)
    {
        var adding = entries.Where(entry => entry.Mod.Package && entry.Mod.WorkshopId is not null && !Profile.Enabled.ContainsKey(entry.Mod.Key)).Select(entry => entry.Mod.Key).ToHashSet();
        if (fixture || adding.Count == 0)
            return (entries, "");
        var pool = OrderedMods.Concat(entries.Select(entry => entry.Mod)).Where(mod => mod.Package && mod.WorkshopId is not null).DistinctBy(mod => mod.Key).ToArray();
        var pairs = pool.GroupBy(mod => mod.WorkshopId).Where(group => group.Count() > 1)
            .SelectMany(group => group.SelectMany((first, i) => group.Skip(i + 1).Select(second => (First: first, Second: second))))
            .Where(pair => adding.Contains(pair.First.Key) || adding.Contains(pair.Second.Key)).ToArray();
        if (pairs.Length == 0)
            return (entries, "");
        var read = pairs.SelectMany(pair => new[] { pair.First, pair.Second }).DistinctBy(mod => mod.Key).ToArray();
        await Task.Run(() => ModIndexes.Build(IndexCache, read, _ => { }, CancellationToken.None));
        var versions = pairs.Where(pair => Conflicts.LookLikeVersions(pair.First, pair.Second, ModIndexes.Known)).ToArray();
        if (versions.Length == 0)
            return (entries, "");
        if (versions.Length > 3)
            return (entries, " Some of these come in several versions that shouldn't be on together: see Conflicts in Load order.");
        var dropped = new HashSet<string>();
        foreach (var (first, second) in versions)
        {
            if (dropped.Contains(first.Key) || dropped.Contains(second.Key))
                continue;
            var choice = new VersionsWindow(this, first, second);
            await choice.ShowDialog<bool>(this);
            if (choice.Keep is { } keep)
                dropped.Add(keep == first.Key ? second.Key : first.Key);
        }
        foreach (var key in dropped.Where(Profile.Enabled.ContainsKey))
            Profile.Enabled.Remove(key);
        return ([.. entries.Where(entry => !dropped.Contains(entry.Mod.Key))], dropped.Count == 0 ? "" : $" Left out {dropped.Count} other {(dropped.Count == 1 ? "version" : "versions")}.");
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

    private async void ToggleMod(object sender, RoutedEventArgs e)
    {
        if (working || Current is not { } entry || (missing.ContainsKey(entry.Mod.Key) && !Profile.Enabled.ContainsKey(entry.Mod.Key)))
            return;
        if (!Profile.Enabled.ContainsKey(entry.Mod.Key) && (await PickVersions([entry])).Wanted.Count == 0)
        {
            Refresh(entry.Mod.Key);
            Status.Text = "Kept the other version.";
            return;
        }
        // The game loads one mod per ID, so turning on another copy, such as a local test build, swaps it in
        var copies = entry.Mod.Package && !Profile.Enabled.ContainsKey(entry.Mod.Key)
            ? Profile.Enabled.Keys.Select(key => library.State.Entries.GetValueOrDefault(key)).OfType<LibraryEntry>()
                .Where(other => other.Mod.Package && other.Mod.Key != entry.Mod.Key && other.Mod.ModId.Equals(entry.Mod.ModId, StringComparison.OrdinalIgnoreCase)).ToArray()
            : [];
        if (copies.Length != 0 && !fixture && !await EditDialog.Confirm(this, "Use this copy?",
                $"Another copy of {entry.Mod.Name} is on:\n{string.Join("\n", copies.Select(copy => "- " + copy.Mod.Origin))}\n\nUse this one instead?\n- {entry.Mod.Origin}", "Use this copy"))
            return;
        // Turning off a mod that another enabled mod needs would still load it, so those go off with it
        var dependents = Profile.Enabled.ContainsKey(entry.Mod.Key) ? library.EnabledDependents(Profile, entry.Mod.Key) : [];
        if (dependents.Length != 0)
        {
            var names = dependents.Select(key => library.State.Entries[key].Mod.Name).Order().ToArray();
            if (!fixture && !await EditDialog.Confirm(this, "Other mods need this one",
                    $"{string.Join("\n", names.Take(10))}{(names.Length > 10 ? $"\nand {names.Length - 10} more" : "")}\n\n"
                    + $"{(names.Length == 1 ? "needs" : "need")} {entry.Mod.Name}. Turning it off turns {(names.Length == 1 ? "that one" : "those")} off too.",
                    names.Length == 1 ? "Turn both off" : "Turn them all off"))
            {
                Refresh(entry.Mod.Key);
                Status.Text = $"Kept {entry.Mod.Name} on.";
                return;
            }
            foreach (var key in dependents)
                Profile.Enabled.Remove(key);
        }
        foreach (var copy in copies)
            Profile.Enabled.Remove(copy.Mod.Key);
        var enabled = !Profile.Enabled.Remove(entry.Mod.Key);
        if (enabled)
            Profile.Enabled[entry.Mod.Key] = null;
        library.Save();
        Refresh(entry.Mod.Key);
        if (enabled)
            StartIndexing();
        if (!enabled)
            Status.Text = dependents.Length == 0 ? $"{entry.Mod.Name} disabled in {Profile.Name}."
                : $"{entry.Mod.Name} and {dependents.Length} {(dependents.Length == 1 ? "mod that needs it" : "mods that need it")} disabled in {Profile.Name}.";
        if (enabled)
            Status.Text = copies.Length != 0 ? $"Now using {entry.Mod.Origin} for {entry.Mod.Name} in {Profile.Name}."
                : $"{entry.Mod.Name} enabled in {Profile.Name}."
                + (IncompatibleWith(entry) is { } other ? $" It says it doesn't work with {other.Mod.Name}, which is on." : "");
    }

    private async void ImportJar(object sender, RoutedEventArgs e)
    {
        if (working)
            return;
        var files = (await StorageProvider.OpenFilePickerAsync(new()
        {
            Title = "Import Java archives", AllowMultiple = true, FileTypeFilter = [new("Java archives (*.jar)") { Patterns = ["*.jar"] }]
        })).Select(file => file.TryGetLocalPath()).OfType<string>().ToArray();
        if (files.Length == 0 || working)
            return;
        await Work(async (progress, token) =>
        {
            var entries = files.Select(Discovery.ReadJar).ToArray();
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
        if (!Discovery.HasOptimiserEngine(game) && !await EditDialog.Confirm(this, "Install PZO?",
                "Project Zomboid Optimiser makes the game run faster. This downloads the latest version and sets it up for the normal game too.\n\n"
                + "Your current launch settings are backed up first. Close Project Zomboid before you continue.", "Install PZO"))
            return;
        await Work(async (progress, token) =>
        {
            if (!Discovery.HasOptimiserEngine(game))
                await OptimiserSetup.Install(game, progress, token);
            library.Import(Discovery.Find(game));
            ModIndexes.Forget();
            if (library.Optimiser is not { } mod)
            {
                Workshop(Discovery.OptimiserItem);
                return "One step left: subscribe to PZO in Steam. When the download finishes, press Find new mods and enable it.";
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
            Status.Text = "Subscribe to ZombieBuddy in Steam. When the download finishes, press Find new mods.";
            return;
        }
        Profile.Enabled.TryAdd(entry.Mod.Key, null);
        library.Save();
        importing = ordering = false;
        Search.Clear();
        Refresh(entry.Mod.Key);
        Status.Text = "ZombieBuddy added. It needs your permission before it loads.";
    }

    private async void ScanNewMods(object sender, RoutedEventArgs e)
    {
        if (importing && Discovery.IsItem(SearchText) && !Mods.Items.OfType<ModRow>().Any())
            Workshop(SearchText);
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
            progress("Step 1 of 2: Finding mods. Looking through your Workshop subscriptions and mod folders...");
            library.State.GameBuild = GameBuild.Latest(library.Root) ?? library.State.GameBuild;
            Discovery.Build = library.State.GameBuild;
            var discovered = Discovery.Find(library.State.Game);
            library.Import(discovered);
            ModIndexes.Forget();
            var old = discovered.OldMods ?? [];
            var brought = old.Count == 0 ? "" : $"{old.Count} {(old.Count == 1 ? "mod is" : "mods are")} only for Build 41 and won't load: {string.Join(", ", old.Take(3))}{(old.Count > 3 ? " and more" : "")}.  ";
            if (!library.State.Started)
            {
                library.State.Started = true;
                if (library.State.Profiles is [{ Enabled.Count: 0 } first] && LoadOrder.UseNormalGame(library, first) is { Added: > 0 } result)
                    brought = $"Enabled the {result.Added} mods you use in the normal game.  ";
                library.Save();
            }
            await Dispatcher.UIThread.InvokeAsync(() => Refresh());
            if (library.State.ScansPaused)
                return $"{brought}Found {library.State.Entries.Count} mods. Virus scans are paused.";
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
            {
                await Dispatcher.UIThread.InvokeAsync(() => CancelButton.Content = "Stop virus scan");
                await library.PrepareScanner(text => progress($"Step 2 of 2: Virus scan. {text}"), token);
            }
            var done = 0;
            foreach (var entry in fresh)
            {
                token.ThrowIfCancellationRequested();
                var place = $"Step 2 of 2: Virus scan, {++done} of {fresh.Length}. ";
                var reached = done - 1;
                Dispatcher.UIThread.Post(() => (Busy.IsIndeterminate, Busy.Maximum, Busy.Value) = (false, fresh.Length, reached));
                try { await library.Refresh(entry, text => progress(place + text), token); }
                catch (Exception error) when (error is IOException or InvalidDataException or InvalidOperationException or UnauthorizedAccessException
                                                    or System.ComponentModel.Win32Exception) { }
            }
            var pending = library.State.Entries.Values.Count(entry => entry.Current?.Decision == VersionDecision.Pending && entry.Issue is null);
            var blocked = library.State.Entries.Values.Count(entry => entry.Issue is not null);
            return $"{brought}Found {library.State.Entries.Count} mods" + (fresh.Length == 0 ? ", none new to virus scan" : $", virus scanned {fresh.Length}")
                + $"  /  {pending} awaiting your review  /  {blocked} virus scan problems";
        }, canScan: true);
        StartIndexing();
    }

    private async Task Review(bool approve)
    {
        if (working || Current is not { Current: { } revision } entry
            || revision.Decision == (approve ? VersionDecision.Approved : VersionDecision.Denied))
            return;
        if (approve)
        {
            if (!await AskPermission(entry, revision, "Cancel"))
                return;
        }
        library.Decide(entry, revision, approve);
        Refresh(entry.Mod.Key);
        Status.Text = approve ? "Allowed. Updates to this mod will ask again." : "This version won't load.";
    }

    private async Task<bool> AskPermission(LibraryEntry entry, Revision revision, string no)
    {
        var wants = revision.Findings.Length == 0 ? "No file, internet or program access was found in it." : "It can:\n\n" + Inspection.Describe(revision.Findings);
        return await EditDialog.Confirm(this, $"Allow {entry.Mod.Name}?",
            $"{wants}\n\nOnce allowed, the mod isn't limited to this list. Places it works out while running can't be shown here, but the KnoxWard menu in the game logs what it uses.",
            "Allow", confirmByDefault: false, no: no);
    }

    private async void ApproveVersion(object sender, RoutedEventArgs e) => await Review(true);
    private async void DenyVersion(object sender, RoutedEventArgs e) => await Review(false);

    private async void ScanAgain(object sender, RoutedEventArgs e)
    {
        if (working || fixture || Current is not { } entry)
            return;
        await Work(async (progress, token) =>
        {
            await library.PrepareScanner(text => progress($"Virus scan. {text}"), token);
            try { await library.Refresh(entry, text => progress($"Virus scan. {text}"), token); }
            // The details panel explains what went wrong
            catch (InvalidDataException) when (entry.Issue is not null) { return $"{entry.Mod.Name} is still blocked."; }
            return $"{entry.Mod.Name} passed its virus scan.";
        }, canScan: true);
    }

    private async void ShowReport(object sender, RoutedEventArgs e)
    {
        if (Current is { Issue: { } issue } entry)
            await EditDialog.Confirm(this, $"Scan report: {entry.Mod.Name}", issue, "Close", cancel: false);
    }

    private async void AllowUnscanned(object sender, RoutedEventArgs e)
    {
        if (working || fixture || Current is not { } entry)
            return;
        await Work(async (progress, _) =>
        {
            var digest = library.SourceDigest(entry);
            var risk = entry.Issue is { } issue ? "\n\n" + ScanIssue.Explain(issue) : "";
            var approved = await Dispatcher.UIThread.InvokeAsync(() => EditDialog.Confirm(this, "Allow without antivirus?",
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
        if (missing.GetValueOrDefault(entry.Mod.Key) is { } needs)
        {
            await OfferDependency(new(entry.Mod.Name, needs[0]));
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
        catch (MissingDependencyException error) { await OfferDependency(error); }
        catch (InvalidDataException error) { Status.Text = error.Message; }
    }

    private async Task OfferDependency(MissingDependencyException error)
    {
        Status.Text = error.Message;
        if (fixture || !await EditDialog.Confirm(this, "Missing dependency", error.Message, "Find in Workshop"))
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

    private void OpenSelectedFolder(object sender, RoutedEventArgs e)
    {
        if (Current is { Missing: false } entry)
            OpenUri(Directory.Exists(entry.Mod.Source) ? entry.Mod.Source : Path.GetDirectoryName(entry.Mod.Source)!);
    }

    private void FixProblem(object sender, RoutedEventArgs e)
    {
        if (Current is not { } entry)
            return;
        if (new ModRow(this, entry).Kind == "Conflict")
            ShowConflicts(sender, e);
        else
            RemoveSelected(sender, e);
    }

    private async void RemoveSelected(object sender, RoutedEventArgs e)
    {
        if (working || Current is not { } entry)
            return;
        var used = library.State.Profiles.Count(profile => profile.Enabled.ContainsKey(entry.Mod.Key));
        if (!fixture && !await EditDialog.Confirm(this, $"Remove {entry.Mod.Name}?",
                (used == 0 ? "" : $"It's on in {used} {(used == 1 ? "profile" : "profiles")}, and comes out of {(used == 1 ? "it" : "them")}. ")
                + (entry.Missing ? "Its files are already gone, so KnoxWard just forgets it."
                    : "Its files stay where they are, and Find new mods won't bring it back. To get it back, use Show removed mods in Settings."),
                "Remove"))
            return;
        library.Remove([entry]);
        Refresh();
        Status.Text = $"Removed {entry.Mod.Name} from the library.";
    }

    private async void RemoveMissing(object sender, RoutedEventArgs e)
    {
        var gone = library.State.Entries.Values.Where(entry => entry.Missing).ToArray();
        if (working || gone.Length == 0)
            return;
        if (!fixture && !await EditDialog.Confirm(this, "Remove missing mods?",
                $"{gone.Length} {(gone.Length == 1 ? "mod's files are" : "mods' files are")} gone, such as {string.Join(", ", gone.Take(3).Select(entry => entry.Mod.Name))}. "
                + "KnoxWard forgets them and takes them out of every profile. If you install one again, it shows up as new.", "Remove"))
            return;
        var count = library.Remove(gone);
        Refresh();
        Status.Text = $"Removed {count} missing {(count == 1 ? "mod" : "mods")}.";
    }

    private void ChangeSort(object? sender, SelectionChangedEventArgs e)
    {
        if (Mods is null || SortBox.SelectedIndex < 0 || (ModSort)SortBox.SelectedIndex == Profile.Sort)
            return;
        Profile.Sort = (ModSort)SortBox.SelectedIndex;
        library.Save();
        Refresh();
    }

    private static IEnumerable<ModRow> Sorted(IEnumerable<ModRow> rows, ModSort sort)
    {
        var byName = StringComparer.OrdinalIgnoreCase;
        return sort switch
        {
            ModSort.Name => rows.OrderBy(row => row.Name, byName),
            ModSort.NameDescending => rows.OrderByDescending(row => row.Name, byName),
            ModSort.Newest => rows.OrderByDescending(row => row.Entry.Added ?? DateTimeOffset.MinValue).ThenBy(row => row.Name, byName),
            ModSort.Oldest => rows.OrderBy(row => row.Entry.Added ?? DateTimeOffset.MaxValue).ThenBy(row => row.Name, byName),
            ModSort.Type => rows.OrderBy(row => row.Type, byName).ThenBy(row => row.Name, byName),
            ModSort.Status => rows.OrderBy(row => row.StatusRank).ThenBy(row => row.Name, byName),
            _ => rows.OrderByDescending(row => row.Enabled).ThenBy(row => row.Name, byName)
        };
    }

    /// <summary>An enabled mod that this one, or the other one, says it doesn't work with.</summary>
    private LibraryEntry? IncompatibleWith(LibraryEntry entry) => Profile.Enabled.Keys.Select(key => library.State.Entries.GetValueOrDefault(key)).OfType<LibraryEntry>()
        .FirstOrDefault(other => other.Mod.Key != entry.Mod.Key
            && ((entry.Mod.Incompatible ?? []).Contains(other.Mod.ModId, StringComparer.OrdinalIgnoreCase)
                || (other.Mod.Incompatible ?? []).Contains(entry.Mod.ModId, StringComparer.OrdinalIgnoreCase)));

    // Once per profile, and only if there is anything to bring in
    private async Task AskAboutSaves(Profile profile)
    {
        if (!fixture && profile.ShareSaves is null && ProfileSaves.Find() is { Count: > 0 } saves)
            await ChooseSaves(profile, saves);
    }

    private async Task ChooseSaves(Profile profile, IReadOnlyList<SaveGame> saves, bool cancel = false)
    {
        if (working)
            return;
        if (Open)
        {
            Status.Text = "Close the game before changing its saves.";
            return;
        }
        var window = new SavesWindow(this, profile, saves, cancel);
        // A Steam launch that arrives now waits for the answer
        working = true;
        bool accepted;
        try { accepted = await window.ShowDialog<bool>(this); }
        finally { working = false; }
        profile.ShareSaves = accepted ? window.Share : profile.ShareSaves ?? false;
        library.Save();
        if (!accepted)
            return;
        var chosen = window.Chosen;
        await Work(async (progress, token) =>
        {
            await Task.Yield();
            if (profile.ShareSaves == true)
            {
                ProfileSaves.Apply(library, profile);
                return $"{profile.Name} now uses the normal game's saves.";
            }
            var copied = ProfileSaves.Import(library, profile, chosen, progress, token);
            return copied == 0 ? $"{profile.Name} has its own saves." : $"Copied {copied} {(copied == 1 ? "save" : "saves")} into {profile.Name}.";
        }, canScan: true, job: "copy");
    }

    private async void NewProfile(object sender, RoutedEventArgs e)
    {
        if (working)
            return;
        var name = await EditDialog.Ask(this, "New profile", "Profile name");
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
        await AskAboutSaves(added);
    }

    private async void ShowProfileSettings(object sender, RoutedEventArgs e)
    {
        if (working || (sender as Control)?.DataContext is not Profile profile)
            return;
        var settings = new ProfileWindow(this, library, profile);
        await settings.ShowDialog(this);
        Refresh();
        if (settings.ChooseSaves)
            await ChooseSaves(profile, ProfileSaves.Find(), cancel: true);
        if (settings.ModList is { } action)
            await ShareModList(profile, action);
    }

    private async void DeleteProfile(object sender, RoutedEventArgs e)
    {
        if (working || (sender as Control)?.DataContext is not Profile profile)
            return;
        if (Open)
        {
            Status.Text = "Close the game before deleting a profile.";
            return;
        }
        var saves = ProfileSaves.CountOwn(library, profile);
        if (!await EditDialog.Confirm(this, $"Delete {profile.Name}?", $"Its mod list is removed. Its settings{(saves == 0 ? "" : saves == 1 ? " and 1 save" : $" and {saves} saves")} move to the {Trash.Name}. "
                + "Your mods and the normal game's saves stay.", "Delete profile", confirmByDefault: false))
            return;
        await Work(async (_, _) =>
        {
            await Task.Yield();
            library.Delete(profile);
            await Dispatcher.UIThread.InvokeAsync(() => RefreshProfiles(null));
            return $"Deleted {profile.Name}.";
        });
    }

    private void OpenProfile(object sender, RoutedEventArgs e)
    {
        var folder = library.ProfileFolder(Profile);
        Directory.CreateDirectory(folder);
        OpenUri(folder);
    }

    private static readonly Version Own = typeof(MainWindow).Assembly.GetName().Version!;
    internal static string VersionText => Own.ToString(3);
    private NewVersion? update;
    private string? ready;
    private bool fetching, restart;

    // Being offline is no reason to bother anyone
    private async Task CheckForUpdate()
    {
        try { OfferUpdate(await Updates.Check(Own)); }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException) { }
        if (library.State.AutoUpdate)
            await FetchUpdate();
    }

    private async Task FetchUpdate()
    {
        if (fetching || ready is not null || update is not { Installable: true } found || SelfUpdate.Root is null)
            return;
        fetching = true;
        try
        {
            ready = await Task.Run(() => SelfUpdate.Download(found, library.Root, percent => Dispatcher.UIThread.Post(() =>
            {
                if (fetching)
                    UpdateLabel.Text = $"Updating  {percent}%";
            })));
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException or IOException or InvalidDataException or UnauthorizedAccessException) { }
        fetching = false;
        UpdateLabel.Text = ready is null ? $"Update to {found.Version}" : "Restart to update";
    }

    internal void OfferUpdate(NewVersion? found)
    {
        update = found;
        UpdateButton.IsVisible = found is not null;
        UpdateLabel.Text = $"Update to {found?.Version}";
    }

    private async void ShowUpdate(object sender, RoutedEventArgs e)
    {
        if (update is not { } found || fetching)
            return;
        if (ready is null)
        {
            await FetchUpdate();
            if (ready is not null)
                return;
        }
        else if (Open)
        {
            Status.Text = "Close the game first. KnoxWard also updates by itself when you close it.";
            return;
        }
        else
        {
            restart = true;
            Close();
            return;
        }
        if (await EditDialog.Confirm(this, $"KnoxWard {found.Version} is out", $"You have {VersionText}, and it can't update itself here. "
                + "The download page shows what's new. Close KnoxWard, delete the files in its folder, then extract the new version there. Your profiles and saves are kept.", "Open download page", no: "Later")
            && !fixture)
            OpenUri(found.Page);
    }

    private async Task CountModUpdates()
    {
        try { ShowModUpdates((await Task.Run(() => WorkshopUpdates.Find())).Count); }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException or IOException or UnauthorizedAccessException or System.Text.Json.JsonException
            or KeyNotFoundException) { }
    }

    internal void ShowModUpdates(int count)
    {
        ModUpdatesLabel.Text = count == 0 ? "Mod updates" : $"Mod updates ({count})";
        if (count == 0)
            ModUpdatesLabel.ClearValue(TextBlock.ForegroundProperty);
        else
            ModUpdatesLabel.Foreground = Paint("Accent");
    }

    private async void UpdateMods(object sender, RoutedEventArgs e)
    {
        if (working || fixture)
            return;
        if (Open)
        {
            Status.Text = "Close the game before updating mods.";
            return;
        }
        await Work(async (progress, token) =>
        {
            progress("Checking your Workshop mods for updates");
            IReadOnlyList<string> items;
            try { items = await WorkshopUpdates.Find(token); }
            catch (Exception error) when (error is HttpRequestException or System.Text.Json.JsonException or KeyNotFoundException) { return "Steam could not be reached to check for updates."; }
            await Dispatcher.UIThread.InvokeAsync(() => ShowModUpdates(items.Count));
            if (items.Count == 0)
                return "Your Workshop mods are up to date.";
            var names = items.Select(item => library.State.Entries.Values.FirstOrDefault(entry => entry.Mod.WorkshopId == item)?.Mod.Name ?? $"Workshop item {item}").ToArray();
            var list = string.Join("\n", names.Take(12)) + (names.Length > 12 ? $"\nand {names.Length - 12} more" : "");
            if (library.State.Game is not { } game || !await Dispatcher.UIThread.InvokeAsync(() => EditDialog.Confirm(this, items.Count == 1 ? "1 mod has an update" : $"{items.Count} mods have updates",
                    list + "\n\nSteam downloads them and shows you as playing Project Zomboid meanwhile. Java mods ask for permission again after an update.", "Update")))
                return "No mods were updated.";
            var failed = await WorkshopUpdates.Update(game, items, progress, token);
            library.Import(Discovery.Find(game));
            ModIndexes.Forget();
            await Dispatcher.UIThread.InvokeAsync(() => ShowModUpdates(failed.Count));
            return failed.Count == 0 ? $"Updated {items.Count} {(items.Count == 1 ? "mod" : "mods")}." : $"Updated {items.Count - failed.Count} of {items.Count} mods. Steam could not update the rest.";
        }, canScan: true, job: "update");
    }

    private async void ShowSettings(object sender, RoutedEventArgs e)
    {
        if (working)
            return;
        var settings = new SettingsWindow(this, library, Profile, () => Updates.Check(Own));
        await settings.ShowDialog(this);
        if (settings.Update is not null && ready is null && !fetching)
        {
            OfferUpdate(settings.Update);
            _ = FetchUpdate();
        }
        if (settings.AppMenuChanged)
            AppMenu.Apply(library.State.InAppMenu, library.Root);
        Refresh();
        if (settings.Rescan)
            await ScanLibrary();
    }

    private async void PlayGame(object sender, RoutedEventArgs e)
    {
        if (working)
            return;
        if (Open)
        {
            await CloseGame();
            return;
        }
        if (fixture)
            return;
        var profile = Profile;
        await AskAboutSaves(profile);
        var leaveOut = await AskAboutOffMods(profile);
        await Work(async (progress, token) =>
        {
            Selection choice;
            while (true)
            {
                choice = await library.Verify(profile, text => progress($"Checking mods before launch. {text}"), token,
                    allowNewScans: !library.State.ScansPaused, leaveOut: leaveOut);
                var undecided = choice.Skipped.Where(item => item.Review is not null).ToArray();
                if (undecided.Length == 0)
                    break;
                await Dispatcher.UIThread.InvokeAsync(async () =>
                {
                    foreach (var item in undecided)
                        library.Decide(item.Entry, item.Review!, await AskPermission(item.Entry, item.Review!, "Don't load"));
                });
            }
            var failed = choice.Skipped.Where(item => !item.Refused).Select(item => $"{item.Entry.Mod.Name}\n{ScanIssue.Explain(item.Reason)}").ToArray();
            if (failed.Length != 0 && !await Dispatcher.UIThread.InvokeAsync(() => EditDialog.Confirm(this, "Some mods can't load",
                    string.Join("\n\n", failed), "Play without them")))
                return "Launch cancelled.";
            var plan = GameLaunch.Prepare(library, profile, choice.Versions);
            GameLaunch.StageGame(plan, progress);
            var loading = choice.Versions.Select(version => version.Mod).ToArray();
            if (LoadOrder.LastSave(plan.Cache, loading) is { Missing.Length: > 0 } save && $"{save.Name}|{string.Join(',', save.Missing.Order())}" is var offer && profile.NotAdded != offer)
            {
                var names = save.Missing.Select(id => loading.First(mod => mod.ModId == id).Name).ToArray();
                var shared = profile.ShareSaves == true ? " The normal game uses this save too." : "";
                if (await Dispatcher.UIThread.InvokeAsync(() => EditDialog.Confirm(this, "Add mods to your save?", $"Saves keep their own mod list, and your last one doesn't use {names.Length} of this profile's mods:\n\n"
                        + string.Join("\n", names.Take(10)) + (names.Length > 10 ? $"\nand {names.Length - 10} more" : "") + $"\n\n{save.Name}{(shared.Length == 0 ? "" : "." + shared)}", "Add to save", no: "Not now")))
                    LoadOrder.AddToSave(profile, plan.Cache, save.File, save.Missing, loading.Where(mod => mod.Package).Select(mod => mod.ModId));
                else
                {
                    profile.NotAdded = offer;
                    library.Save();
                }
            }
            token.ThrowIfCancellationRequested();
            var game = GameLaunch.Start(plan);
            await Dispatcher.UIThread.InvokeAsync(() => Watch(game, plan));
            var without = choice.Skipped.Select(item => item.Entry.Mod.Name).Concat(leaveOut.Select(key => library.State.Entries[key].Mod.Name)).ToArray();
            return $"{profile.Name} is running" + (without.Length == 0 ? "." : $" without {string.Join(", ", without)}.");
        }, canScan: true);
    }

    // An enabled mod that needs a mod that's off would load it anyway; the player picks which way it goes
    private async Task<IReadOnlyCollection<string>> AskAboutOffMods(Profile profile)
    {
        var needs = library.NeedsOffMods(profile);
        if (needs.Count == 0)
            return [];
        string Name(string key) => library.State.Entries.GetValueOrDefault(key)?.Mod.Name ?? key;
        var off = needs.Values.SelectMany(keys => keys).Distinct().ToArray();
        var lines = needs.Select(pair => $"{Name(pair.Key)} needs {string.Join(", ", pair.Value.Select(Name))}").Order().ToArray();
        var prompt = $"{(off.Length == 1 ? "A mod that is" : "Mods that are")} off in {profile.Name} {(off.Length == 1 ? "is" : "are")} needed by mods that are on:\n\n"
            + string.Join("\n", lines.Take(10)) + (lines.Length > 10 ? $"\nand {lines.Length - 10} more" : "")
            + $"\n\nTurn {(off.Length == 1 ? "it" : "them")} on, or play without the mods that need {(off.Length == 1 ? "it" : "them")}.";
        if (await EditDialog.Confirm(this, "Needed mods are off", prompt, off.Length == 1 ? "Turn it on" : "Turn them on", no: "Play without those"))
        {
            foreach (var key in off)
                profile.Enabled.TryAdd(key, null);
            library.Save();
            Refresh();
            return [];
        }
        return needs.Keys.ToArray();
    }

    internal void Watch(Process game, LaunchPlan? plan)
    {
        running?.Dispose();
        running = game;
        playing = plan;
        askedToClose = null;
        game.EnableRaisingEvents = true;
        game.Exited += (_, _) => Dispatcher.UIThread.Post(() =>
        {
            if (running != game)
                return;
            RenderPlay();
            Status.Text = "The game has closed.";
            if (plan is not null)
                _ = ReadSession(plan);
        });
        RenderPlay();
    }

    private void RenderPlay()
    {
        PlayLabel.Text = Open ? "Close game" : "Play";
        PlayIcon.Text = Open ? "\uE711" : "\uE768";
    }

    private async Task CloseGame()
    {
        // Saving a big world takes a while, so only offer this when it has had time
        if (askedToClose < DateTime.UtcNow.AddSeconds(-30))
        {
            if (await EditDialog.Confirm(this, "The game is still open", "It may still be saving. If it has stopped responding you can force it to close, but anything since the last save is lost.",
                    "Force close", confirmByDefault: false, no: "Keep waiting") && Open)
                running!.Kill(entireProcessTree: true);
            return;
        }
        if (askedToClose is null && !await EditDialog.Confirm(this, "Close the game?", "It saves first, as when you quit from its own menu.", "Close game"))
            return;
        if (!Open || playing is null)
            return;
        askedToClose ??= DateTime.UtcNow;
        GameLaunch.RequestClose(playing);
        Status.Text = "Saving and closing the game...";
    }

    private async Task Work(Func<Action<string>, CancellationToken, Task<string>> operation, bool canScan = false, string job = "scan")
    {
        if (working)
            return;
        working = true;
        using var cancellation = canScan ? new CancellationTokenSource() : null;
        activeScan = cancellation;
        Profiles.IsEnabled = Play.IsEnabled = false;
        BypassButton.IsEnabled = RetryButton.IsEnabled = false;
        Busy.IsVisible = true;
        CancelButton.IsVisible = canScan;
        CancelButton.IsEnabled = true;
        CancelButton.Content = job == "scan" ? "Cancel" : $"Cancel {job}";
        try
        {
            var token = cancellation?.Token ?? CancellationToken.None;
            Status.Text = await Task.Run(() => operation(text => Dispatcher.UIThread.Post(() =>
            {
                if (!token.IsCancellationRequested)
                    Status.Text = text;
            }), token));
        }
        catch (MissingDependencyException error) { await OfferDependency(error); }
        catch (OperationCanceledException) when (cancellation?.IsCancellationRequested == true)
        {
            Status.Text = job switch
            {
                "scan" => "Stopped. Mods already virus scanned keep their results.",
                "copy" => "Copy stopped. Saves already copied are kept.",
                "check" => "Stopped. Autosort carries on from here next time.",
                _ => "Update stopped."
            };
        }
        catch (Exception error) when (error is IOException or InvalidDataException or InvalidOperationException or UnauthorizedAccessException
                                            or ScanPausedException or OperationCanceledException or System.ComponentModel.Win32Exception or System.Runtime.InteropServices.COMException)
        {
            Status.Text = error.Message.ReplaceLineEndings(" ");
            await EditDialog.Confirm(this, "Profile needs attention", error.Message, "OK", cancel: false);
        }
        finally
        {
            working = false;
            activeScan = null;
            Profiles.IsEnabled = Play.IsEnabled = true;
            Busy.IsVisible = CancelButton.IsVisible = false;
            Busy.IsIndeterminate = true;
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

    private enum LibraryFilter { All, Java, Lua, Problem }

    internal sealed class ModRow(MainWindow window, LibraryEntry entry)
    {
        public LibraryEntry Entry { get; } = entry;
        public string Name => Entry.Mod.Name;
        public string Origin => Entry.Mod.Origin;
        public string Folder => Entry.Mod.Source;
        public string Type => Entry.Mod.Kind switch { ModKind.Game => "Game mod", ModKind.Agent => "Java agent", ModKind.Library => "Java library", _ => "ZombieBuddy" };
        public bool Selectable => window.importing;
        public bool Enabled => window.Profile.Enabled.ContainsKey(Entry.Mod.Key);
        public bool Movable => window.ordering;
        public int Position { get; set; }
        public string KindGlyph => Entry.Mod.Kind switch { ModKind.Game => "\uE7FC", ModKind.Agent => "\uE945", ModKind.Library => "\uE8F1", _ => "\uE7B8" };
        public IBrush KindColor => Resource(Entry.Mod.Kind switch { ModKind.Game => "Positive", ModKind.Agent => "Lavender", _ => "Blue" });
        public IBrush KindBackground => Resource(Entry.Mod.Kind switch { ModKind.Game => "PositiveSurface", ModKind.Agent => "LavenderSurface", _ => "BlueSurface" });
        public bool Incomplete => Entry.Issue is null && window.missing.ContainsKey(Entry.Mod.Key);
        /// <summary>The other mods this one has a conflict with that the list should flag, the same ones the badge counts.</summary>
        public string[] Rivals => [.. window.clashes
            .Where(conflict => !conflict.Decided && (window.ordering || !conflict.Fixable) && (conflict.Loser == Entry.Mod.Key || conflict.Winner == Entry.Mod.Key))
            .Select(conflict => conflict.Winner == Entry.Mod.Key ? conflict.Loser : conflict.Winner).Distinct()];
        public bool IsMod => true;
        internal string Kind => GameBuild.Problem(Entry.Mod, window.library.State.GameBuild) is not null ? "Wrong game build"
            : window.Profile.Enabled.ContainsKey(Entry.Mod.Key) && window.Profile.Errors.Any(error => error.Key == Entry.Mod.Key) && !window.ordering ? "Had errors"
            : Rivals.Length != 0 ? "Conflict"
            : Incomplete ? "Missing dependency"
            : !Enabled && window.neededBy.ContainsKey(Entry.Mod.Key) ? "Needed by"
            : window.Profile.Enabled.GetValueOrDefault(Entry.Mod.Key) is not null ? "Pinned"
            : Entry.Missing ? "Source missing" : Entry.Issue is not null ? "Scan blocked"
            : window.library.SkipsScan(Entry) ? window.Profile.Enabled.ContainsKey(Entry.Mod.Key) ? "Enabled" : "Detected"
            : Entry.Current is { AntivirusSkipped: true, Decision: VersionDecision.Approved } ? "Allowed unscanned"
            : Entry.Current is { AntivirusSkipped: false } current && current.Scanner != window.library.ScannerName ? "Virus scan pending"
            : Entry.Current?.Decision switch
            {
                VersionDecision.Denied => "Won't load",
                VersionDecision.Pending => "Needs decision",
                VersionDecision.Approved => window.Profile.Enabled.ContainsKey(Entry.Mod.Key) ? "Enabled" : "Allowed",
                _ => window.Profile.Enabled.ContainsKey(Entry.Mod.Key) ? "Virus scan pending" : "Detected"
            };
        private StatusLook Look => StatusLook.Of(Kind);
        public string Status => Kind switch
        {
            "Conflict" => $"Conflicts with {Count(Rivals.Length)}",
            "Needed by" => $"Needed by {Count(window.neededBy[Entry.Mod.Key].Count)}",
            var kind => kind
        };
        public string StatusTip => Kind switch
        {
            "Conflict" => $"Conflicts with {string.Join(", ", Rivals.Select(window.ModName))}. Select it to see why.",
            "Needed by" => $"Off, but {string.Join(", ", window.neededBy[Entry.Mod.Key])} {(window.neededBy[Entry.Mod.Key].Count == 1 ? "needs" : "need")} it.",
            _ => Look.Tip
        };
        public int StatusRank => Look.Rank;
        /// <summary>
        /// A problem that matters for this profile: anything wrong with a mod that is on, a mod that will load anyway,
        /// or something only the player can sort out. What's wrong with a mod that stays off can wait.
        /// </summary>
        public bool NeedsAttention => Look.Problem && (Enabled || Kind is "Needed by" or "Needs decision" or "Scan blocked" or "Missing dependency");
        public string StatusGlyph => Look.Glyph;
        public IBrush StatusBrush => Resource(Look.Brush);
        public IBrush StatusBackground => Resource(Look.Brush + "Surface");

        private static string Count(int count) => $"{count} {(count == 1 ? "mod" : "mods")}";

        private IBrush Resource(string name) => window.Paint(name);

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
