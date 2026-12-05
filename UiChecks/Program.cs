using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.LogicalTree;
using Avalonia.VisualTree;
using PzMods;
using PzMods.Desktop;
using System.Diagnostics;

// Runs the window without a screen: nothing opens, and no game or scanner can start.
// Give a folder to also save what each view looks like.
var pictures = args.FirstOrDefault();
AppBuilder.Configure<App>().UseSkia().UseHarfBuzz().UseHeadless(new() { UseHeadlessDrawing = false }).SetupWithoutStarting();
var data = Directory.CreateTempSubdirectory("knoxward-ui-").FullName;
try
{
    var library = new Library(data, new ClamAv(Path.Combine(data, "clamav")));
    Seed(library);
    var window = new MainWindow(library, fixture: true);
    window.Show();
    var profile = library.State.Profiles[0];
    Point at = default;
    foreach (var (size, width, height) in new[] { ("full", 1360, 821), ("compact", 1034, 646) })
    {
        (window.Width, window.Height) = (width, height);
        profile.Enabled.Clear();
        Click("Import mods");
        Run(window, profile, library, size);
    }
    var entry = Path.Combine(data, OperatingSystem.IsWindows() ? "KnoxWard.lnk" : "knoxward.desktop");
    AppMenu.Create(entry, Path.Combine(data, "My games"), data);
    Require(new FileInfo(entry).Length > 100 && Directory.GetFiles(data, "KnoxWard.*").Any(file => new FileInfo(file).Length > 10_000), "KnoxWard could not be added to the app menu.");
    if (pictures is not null)
        File.Copy(entry, Path.Combine(pictures, Path.GetFileName(entry)), true);
    window.ShowModUpdates(3);
    Require(window.ModUpdatesLabel.Text == "Mod updates (3)", "The number of mod updates isn't shown.");
    Require(!window.UpdateButton.IsVisible, "An update was offered when there is none.");
    window.OfferUpdate(new("9.9.9", ""));
    Click("Update KnoxWard");
    Save(window.OwnedWindows.Single(), "update", show: false);
    Answer("Later");
    Save(window, "update-offered", show: false);
    Require(!window.GetVisualDescendants().OfType<Button>().Any(item => item.IsEffectivelyVisible && Avalonia.Automation.AutomationProperties.GetName(item) == "Delete profile"),
        "The only profile could be deleted.");
    Click("Profile settings");
    Save(window.OwnedWindows.Single(), "profile-settings", show: false);
    Answer("Done");
    library.State.Profiles.Add(new Profile { Name = "Vehicles only, summer", ShareSaves = false });
    library.State.SelectedProfile = library.State.Profiles[1].Id;
    window.RefreshProfiles(library.State.Profiles[1].Id);
    Save(window, "profiles", show: false);
    Click("Delete profile");
    Save(window.OwnedWindows.Single(), "delete", show: false);
    Answer("Cancel");
    Require(library.State.Profiles.Count == 2, "Cancelling deleted the profile.");
    Click("Delete profile");
    Answer("Delete profile");
    for (var i = 0; i < 100 && (library.State.Profiles.Count != 1 || !window.Play.IsEnabled); i++)
    {
        Thread.Sleep(20);
        Dispatcher.UIThread.RunJobs();
    }
    Require(library.State.Profiles.Single() == profile && window.ProfileName.Text == "Default", "The profile was not deleted.");
    var start = OperatingSystem.IsWindows() ? new ProcessStartInfo("ping", "-n 60 127.0.0.1") : new ProcessStartInfo("sleep", "60");
    (start.UseShellExecute, start.CreateNoWindow, start.RedirectStandardOutput) = (false, true, true);
    using (var game = Process.Start(start)!)
    {
        var plan = new LaunchPlan("", "", data, "", "", [], false, profile.Id);
        window.Watch(game, plan);
        Require(window.PlayLabel.Text == "Close game", "The button doesn't show that the game is open.");
        Click("Play");
        Save(window.OwnedWindows.Single(), "close", show: false);
        Answer("Close game");
        Require(File.Exists(Path.Combine(data, "knoxward", "close")), "The game was not asked to close.");
        game.Kill();
        game.WaitForExit();
        for (var i = 0; i < 100 && window.PlayLabel.Text != "Play"; i++)
        {
            Thread.Sleep(50);
            Dispatcher.UIThread.RunJobs();
        }
        Require(window.PlayLabel.Text == "Play", "The button still says the game is open.");
    }
    // A 1366 x 768 laptop with Windows scaling at 125%
    (window.Width, window.Height) = (1360, 821);
    window.Fit(new(1093, 576));
    Dispatcher.UIThread.RunJobs();
    Require(window.Bounds.Width <= 1093 && window.Bounds.Height <= 540 && window.CanResize, "The window is bigger than the screen.");
    Save(window, "laptop", show: false);
    Require(window.Profiles.Bounds.Height > 40 && window.Mods.Bounds.Height > 150, "A small window leaves no room for the lists.");
    (window.MinWidth, window.MinHeight, window.Width, window.Height) = (1034, 646, 1360, 821);
    Dispatcher.UIThread.RunJobs();
    var saves = Enumerable.Range(1, 9).Select(day => new SaveGame($"2026-11-{30 - day:00}_18-08-05", "Sandbox", data, new DateTime(2026, 12, 5).AddDays(-day))).ToArray();
    Save(new SavesWindow(window, profile, saves), "saves");
    var changing = new SavesWindow(window, profile, saves, cancel: true);
    Save(changing, "saves-change");
    Require(changing.GetVisualDescendants().OfType<Button>().Any(item => Equals(item.Content, "Cancel")), "Changing saves later can't be cancelled.");
    Save(new SettingsWindow(window, library, profile, () => Task.FromResult<NewVersion?>(null)), "settings");
    Conflict[] sample = [
        new(ConflictKind.Files, "fixture-patch", "fixture-map", ["media/maps/knox/0_0.lotheader", "media/textures/road.png"], "Boots patch replaces 2 files of Knox County map pack. No clear patch here, so your order stays and Boots patch wins. Drag to change it.", true, false),
        new(ConflictKind.Incompatible, "fixture-view", "fixture-limbs", ["item Base.Pistol"], "Project Real Limbs and Viewpoint come from the same Workshop item and change the same things, so they may be two versions of one mod. If its Workshop page says to pick one, keep only that one on.", false, false),
        new(ConflictKind.Lua, "fixture-limbs", "fixture-buddy", ["ISHotbar.refresh"], "Project Real Limbs and ZombieBuddy both change ISHotbar.refresh in Lua, and the one that loads later wins. Project Real Limbs builds on ISHotbar.refresh instead of replacing it, so it goes after ZombieBuddy to keep both.", true, true)];
    Save(new ErrorsWindow(window, profile, [new("fixture-limbs", "Project Real Limbs", 34, "java.lang.RuntimeException: attempted index: limb of non-table: null"),
        new("fixture-map", "Knox County map pack", 2, "Object tried to call nil in LoadGridsquare")]), "errors");
    var buddy = library.State.Entries["fixture-buddy"].Mod;
    Save(new VersionsWindow(window, buddy, buddy with { Key = "fixture-buddy-extended", Name = "ZombieBuddy Extended" }), "versions");
    profile.Rules.Add("fixture-limbs|fixture-buddy");
    Save(new ProfileWindow(window, library, profile), "profile-rules");
    var conflictsView = new ConflictsWindow(window, library, sample);
    Save(conflictsView, "conflicts");
    Require(conflictsView.GetVisualDescendants().OfType<TextBlock>().Any(text => text.Text == "Needs a look  (1)")
        && conflictsView.GetVisualDescendants().OfType<TextBlock>().Any(text => text.Text == "Load order can't fix these  (1)"), "Conflicts are not grouped.");
    var looks = StatusLook.Kinds.Select(StatusLook.Of).ToArray();
    Require(looks.Select(look => ((ISolidColorBrush)window.Paint(look.Brush)).Color).Distinct().Count() == looks.Length
        && looks.Select(look => ((ISolidColorBrush)window.Paint(look.Brush + "Surface")).Color).Distinct().Count() == looks.Length
        && looks.Select(look => look.Glyph).Distinct().Count() == looks.Length && looks.Select(look => look.Rank).Distinct().Count() == looks.Length,
        "Two statuses share a colour, an icon or a place in the sort.");
    var icons = new Avalonia.Media.Typeface(new FontFamily("avares://KnoxWard/Assets#KnoxWard Icons")).GlyphTypeface;
    Require(looks.All(look => icons.CharacterToGlyphMap.ContainsGlyph(look.Glyph[0])), "A status icon is missing from the Linux icon font.");
    Require(window.LegendButton.Flyout is Flyout { Content: Control legend } && legend.GetLogicalDescendants().OfType<TextBlock>().Count(text => looks.Any(look => look.Tip == text.Text)) == looks.Length,
        "The status legend doesn't explain every status.");
    Console.WriteLine("PASS window, filters, selection, enable all, missing dependencies, pause and dialogs");

    void Click(string name)
    {
        var button = window.GetVisualDescendants().OfType<Button>().Single(item => item.IsEffectivelyVisible
            && (Equals(item.Content, name) || Avalonia.Automation.AutomationProperties.GetName(item) == name));
        Require(button.IsEffectivelyEnabled, $"{name} can't be pressed.");
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
    }

    void Answer(string name)
    {
        window.OwnedWindows.Single().GetVisualDescendants().OfType<Button>().Single(item => Equals(item.Content, name)).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
        Require(window.OwnedWindows.Count == 0, "A dialog stayed open.");
    }

    string[] Shown()
    {
        Dispatcher.UIThread.RunJobs();
        return [.. window.Mods.Items.OfType<MainWindow.ModRow>().Select(row => row.Entry.Mod.Key).Order()];
    }

    // Typing reaches the list a moment later
    void Select(string key)
    {
        Dispatcher.UIThread.RunJobs();
        window.Mods.SelectedItem = window.Mods.Items.OfType<MainWindow.ModRow>().Single(row => row.Entry.Mod.Key == key);
    }

    void Type(string text)
    {
        window.Search.Text = text;
        Dispatcher.UIThread.RunJobs();
    }

    bool Loading(params string[] keys)
    {
        Dispatcher.UIThread.RunJobs();
        return window.Mods.Items.OfType<MainWindow.ModRow>().Select(row => row.Entry.Mod.Key).SequenceEqual(keys)
            && LoadOrder.Current(library, profile).Select(entry => entry.Mod.Key).SequenceEqual(keys);
    }

    // Drops a mod just above another one, with the mouse
    void Drag(string key, string above, bool released = true)
    {
        Dispatcher.UIThread.RunJobs();
        window.MouseDown(Place(key, 0.5), MouseButton.Left);
        window.MouseMove(Place(key, 0.8));
        window.MouseMove(Place(above, 0.2));
        Dispatcher.UIThread.RunJobs();
        if (released)
            Release();

        Point Place(string mod, double down)
        {
            var item = window.Mods.GetRealizedContainers().Single(item => (item.DataContext as MainWindow.ModRow)?.Entry.Mod.Key == mod);
            return at = item.TranslatePoint(new(120, item.Bounds.Height * down), window)!.Value;
        }
    }

    void Release()
    {
        window.MouseUp(at, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
    }

    void Run(MainWindow window, Profile profile, Library library, string size)
    {
        Type("ZombieBuddy");
        Require(Shown().SequenceEqual(["fixture-buddy"]), "Search did not narrow the list.");
        var typed = window.Search.GetVisualDescendants().OfType<TextPresenter>().Single();
        Require(typed.Bounds.Height >= 16 && typed.GetVisualAncestors().OfType<ScrollViewer>().First().Bounds.Height >= typed.Bounds.Height, "The search text does not fit its box.");
        Save(window, "search-" + size);
        Click("Select all");
        Require(window.Summary.Text!.EndsWith("1 selected", StringComparison.Ordinal), "Select all did not respect the search.");
        Click("Clear");
        Type("");
        Select("fixture-limbs");
        Click("Select all");
        Select("fixture-limbs");
        Save(window, "import-" + size);
        Click("Clear");
        var limbs = library.State.Entries["fixture-limbs"];
        Click("Allow this version");
        Save(window.OwnedWindows.Single(), "permission", show: false);
        Answer("Cancel");
        Require(limbs.Current!.Decision == VersionDecision.Pending, "Cancelling allowed the mod.");
        Click("Allow this version");
        Answer("Allow");
        Require(limbs.Current!.Decision == VersionDecision.Approved && window.ApproveButton.Content is "Allowed", "Allowing a mod did not work.");
        library.Decide(limbs, limbs.Current!, approve: false);
        limbs.Revisions[limbs.Latest!] = limbs.Current! with { Decision = VersionDecision.Pending };
        Click("Library");
        Require(window.Mods.Items.OfType<GroupHeader>().Select(header => header.Title).SequenceEqual(["Needs attention", "Off"])
            && window.Mods.Items.OfType<object>().Skip(1).Take(2).OfType<MainWindow.ModRow>().All(row => row.NeedsAttention),
            "The library isn't grouped with the mods that need a look first.");
        Save(window, "grouped-" + size);
        Click("1 needs a decision");
        Require(Shown().SequenceEqual(["fixture-limbs"]) && !window.Mods.Items.OfType<GroupHeader>().Any(), "A summary chip did not show only its mods.");
        Click("1 missing a dependency");
        Require(Shown().SequenceEqual(["fixture-patch"]), "Another summary chip did not switch the list.");
        Select("fixture-patch");
        Require(window.DependencyButton.IsEffectivelyVisible && window.DependencyButton.Classes.Contains("Primary") && !window.FixButton.IsVisible,
            "A mod missing a dependency doesn't lead with finding it.");
        Save(window, "chip-" + size);
        Click("1 missing a dependency");
        Require(Shown().Length == 6, "Pressing a chip again did not show every mod.");
        Click("Java");
        Require(Shown().Length == 4, "The Java filter included a non-Java mod.");
        Click("Lua");
        Require(Shown().SequenceEqual(["fixture-map", "fixture-patch"]), "The Lua filter included a Java mod.");
        Click("Enable all");
        Require(profile.Enabled.Keys.SequenceEqual(["fixture-map"]), "Enable all ignored the filter or a missing dependency.");
        Require(window.Mods.Items.OfType<MainWindow.ModRow>().Single(row => row.Entry.Mod.Key == "fixture-map").Status == "Enabled", "A Lua mod is waiting for a scan it doesn't need.");
        Click("Disable all");
        Click("All mods");
        window.SortBox.SelectedIndex = (int)ModSort.NameDescending;
        Dispatcher.UIThread.RunJobs();
        Require(profile.Sort == ModSort.NameDescending && window.Mods.Items.OfType<MainWindow.ModRow>().Select(row => row.Entry.Mod.Key).SequenceEqual(["fixture-buddy", "fixture-view", "fixture-limbs", "fixture-map", "fixture-agent", "fixture-patch"]),
            "Sorting by name didn't reorder the library, or wasn't kept for the profile.");
        window.SortBox.SelectedIndex = (int)ModSort.EnabledFirst;
        Dispatcher.UIThread.RunJobs();
        Select("fixture-patch");
        Dispatcher.UIThread.RunJobs();
        Require(!window.ToggleButton.IsEnabled, "A mod with a missing dependency could be enabled.");
        Save(window, "library-" + size);
        Click("Import mods");
        Type("Frame diagnostics");
        Click("Select all");
        Click("Add to profile");
        Require(window.Heading.Text == "Mod library" && profile.Enabled.Keys.SequenceEqual(["fixture-agent"]), "Add to profile did not apply the selected import.");
        Type("");
        foreach (var key in new[] { "fixture-view", "fixture-buddy", "fixture-map", "fixture-limbs" })
            profile.Enabled[key] = null;
        profile.Order = ["fixture-buddy", "fixture-view", "fixture-limbs", "fixture-map"];
        Click("Load order");
        Require(Loading("fixture-buddy", "fixture-view", "fixture-limbs", "fixture-map"), "The load order isn't shown as it is.");
        Drag("fixture-map", "fixture-view", released: false);
        Require(window.DropLine.IsVisible, "Nothing shows where the mod will go.");
        Save(window, "order-" + size, show: false);
        Release();
        Require(Loading("fixture-buddy", "fixture-map", "fixture-view", "fixture-limbs") && !window.DropLine.IsVisible, "Dragging did not move the mod.");
        Drag("fixture-limbs", "fixture-buddy");
        Require(Loading("fixture-buddy", "fixture-limbs", "fixture-map", "fixture-view"), "A mod was put in front of one it needs.");
        Click("Undo");
        Require(Loading("fixture-buddy", "fixture-map", "fixture-view", "fixture-limbs"), "Undo did not put the order back.");
        profile.Order = ["fixture-view", "fixture-map", "fixture-buddy", "fixture-limbs"];
        Click("Autosort");
        Require(Loading("fixture-buddy", "fixture-view", "fixture-map", "fixture-limbs"), "Autosort did not put the framework first.");
        Click("Library");
        Select("fixture-buddy");
        Dispatcher.UIThread.RunJobs();
        window.ToggleButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
        Require(profile.Enabled.Keys.Order().SequenceEqual(["fixture-agent", "fixture-map"]), "Turning off a mod left the mods that need it on, so it would still load.");
        profile.Enabled["fixture-limbs"] = null;
        Click("Library");
        Require(window.Mods.Items.OfType<MainWindow.ModRow>().Single(row => row.Entry.Mod.Key == "fixture-buddy").Status == "Needed by 1 mod"
            && window.DetailsBody.Text!.Contains("Project Real Limbs needs it", StringComparison.Ordinal),
            "A mod that is off but will load for another mod looks off.");
        Save(window, "needed-by-" + size);
        // Conflicts are only ever between mods that are on. Refresh first so the next one keeps the conflict set here.
        profile.Enabled["fixture-view"] = null;
        Click("Library");
        window.clashes = [new(ConflictKind.Incompatible, "fixture-view", "fixture-limbs", [], "Project Real Limbs says it doesn't work with Viewpoint. Load order can't fix that: turn one of them off.", false, false)];
        Click("Library");
        Select("fixture-view");
        Dispatcher.UIThread.RunJobs();
        var viewRow = window.Mods.Items.OfType<MainWindow.ModRow>().Single(row => row.Entry.Mod.Key == "fixture-view");
        Require(viewRow.Status == "Conflicts with 1 mod" && viewRow.StatusTip.Contains("Project Real Limbs", StringComparison.Ordinal)
            && window.NoteTitle.Text == "Conflicts with Project Real Limbs" && window.NoteText.Text!.Contains("Viewpoint", StringComparison.Ordinal),
            "A conflict doesn't say which mod it is with.");
        Require(window.FixButton.IsEffectivelyVisible && Equals(window.FixButton.Content, "Sort out conflicts")
            && window.GetVisualDescendants().OfType<Button>().Any(button => button.IsEffectivelyVisible && Avalonia.Automation.AutomationProperties.GetName(button) == "2 conflicting"),
            "A conflicting mod has no way to sort it out, or the summary doesn't count it.");
        Save(window, "conflict-" + size);
        SavePopup(window.MoreButton.Flyout!, window.MoreButton, window.FolderItem, "more-" + size);
        SavePopup(window.LegendButton.Flyout!, window.LegendButton, (Control)((Flyout)window.LegendButton.Flyout!).Content!, "legend-" + size);
        window.clashes = [];
        profile.Enabled.Remove("fixture-limbs");
        profile.Enabled.Remove("fixture-view");
        Click("Pause or resume virus scans");
        Require(library.State.ScansPaused && window.PauseLabel.Text == "Resume virus scans", "Pause did not stop the queue.");
        Click("Pause or resume virus scans");
        Require(!library.State.ScansPaused && window.PauseLabel.Text == "Pause virus scans", "Resume did not reopen the queue.");
    }
}
finally { Directory.Delete(data, true); }

void Save(Window view, string name, bool show = true)
{
    if (show)
        view.Show();
    Dispatcher.UIThread.RunJobs();
    var frame = view.CaptureRenderedFrame() ?? throw new InvalidOperationException($"{name} was not drawn.");
    if (pictures is not null)
        frame.Save(Path.Combine(pictures, name + ".png"), new PngBitmapEncoderOptions());
}

// Popups are their own top level, so they are drawn and saved apart from the window
void SavePopup(FlyoutBase flyout, Control target, Control inside, string name)
{
    flyout.ShowAt(target);
    Dispatcher.UIThread.RunJobs();
    var frame = TopLevel.GetTopLevel(inside)?.CaptureRenderedFrame();
    Require(frame is not null, $"{name} did not open.");
    if (pictures is not null)
        frame!.Save(Path.Combine(pictures, name + ".png"), new PngBitmapEncoderOptions());
    flyout.Hide();
    Dispatcher.UIThread.RunJobs();
}

static void Require(bool value, string detail)
{
    if (!value)
        throw new InvalidOperationException(detail);
}

static void Seed(Library library)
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
