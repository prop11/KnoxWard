using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PzMods;
using PzMods.Desktop;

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
    foreach (var (size, width, height) in new[] { ("full", 1360, 821), ("compact", 1034, 646) })
    {
        (window.Width, window.Height) = (width, height);
        profile.Enabled.Clear();
        Click("Import mods");
        Run(window, profile, library, size);
    }
    var saves = Enumerable.Range(1, 9).Select(day => new SaveGame($"2026-11-{30 - day:00}_18-08-05", "Sandbox", data, new DateTime(2026, 12, 5).AddDays(-day))).ToArray();
    Save(new SavesWindow(window, profile, saves), "saves");
    Save(new SettingsWindow(window, library, profile), "settings");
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
        window.ReviewMods.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Require(Shown().SequenceEqual(["fixture-limbs", "fixture-patch"]), "Needs review did not filter the library.");
        Click("Java");
        Require(Shown().Length == 4, "The Java filter included a non-Java mod.");
        Click("Lua");
        Require(Shown().SequenceEqual(["fixture-map", "fixture-patch"]), "The Lua filter included a Java mod.");
        Click("Enable all");
        Require(profile.Enabled.Keys.SequenceEqual(["fixture-map"]), "Enable all ignored the filter or a missing dependency.");
        Require(window.Mods.Items.OfType<MainWindow.ModRow>().Single(row => row.Entry.Mod.Key == "fixture-map").Status == "Enabled", "A Lua mod is waiting for a scan it doesn't need.");
        Click("Disable all");
        Click("All mods");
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
        Click("Pause or resume antivirus scans");
        Require(library.State.ScansPaused && window.PauseLabel.Text == "Resume scans", "Pause did not stop the queue.");
        Click("Pause or resume antivirus scans");
        Require(!library.State.ScansPaused && window.PauseLabel.Text == "Pause scans", "Resume did not reopen the queue.");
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
