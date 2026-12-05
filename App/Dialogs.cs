using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;

namespace PzMods.Desktop;

internal class EditDialog : Window
{
    private readonly StackPanel panel = new();
    private readonly StackPanel actions = new() { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };

    internal EditDialog(Window owner, string title, string prompt)
    {
        Title = title;
        Icon = owner.Icon;
        ShowInTaskbar = false;
        Width = 479;
        MaxHeight = Math.Clamp(owner.Bounds.Height, 420, 690);
        CanResize = false;
        SizeToContent = SizeToContent.Height;
        FontFamily = owner.FontFamily;
        FontSize = 14;
        TextOptions.SetTextRenderingMode(this, TextRenderingMode.Antialias);
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = (IBrush)this.FindResource("Surface")!;
        Foreground = (IBrush)this.FindResource("Ink")!;
        var layout = new DockPanel { Margin = new Thickness(20) };
        DockPanel.SetDock(actions, Dock.Bottom);
        layout.Children.Add(actions);
        layout.Children.Add(new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        Content = layout;
        Add(new TextBlock { Text = title, FontSize = 23, FontWeight = FontWeight.Bold });
        if (prompt.Length != 0)
            Add(new TextBlock { Text = prompt, TextWrapping = TextWrapping.Wrap });
    }

    internal void Add(Control element)
    {
        element.Margin = new Thickness(0, 0, 0, 12);
        panel.Children.Add(element);
    }

    protected void Buttons(string yes, bool cancel, bool confirmByDefault = true, string no = "Cancel")
    {
        if (cancel)
        {
            var refuse = new Button { Content = no, IsCancel = true, IsDefault = !confirmByDefault, Margin = new Thickness(0, 0, 8, 0) };
            refuse.Click += (_, _) => Close(false);
            actions.Children.Add(refuse);
        }
        var okay = new Button { Content = yes, IsDefault = confirmByDefault, Classes = { "Primary" } };
        okay.Click += (_, _) => Close(true);
        actions.Children.Add(okay);
    }

    internal static Task<bool> Confirm(Window owner, string title, string prompt, string action, bool cancel = true, bool confirmByDefault = true,
        string no = "Cancel")
    {
        var dialog = new EditDialog(owner, title, prompt);
        dialog.Buttons(action, cancel, confirmByDefault, no);
        return dialog.ShowDialog<bool>(owner);
    }

    internal static async Task<string?> Ask(Window owner, string title, string prompt)
    {
        var dialog = new EditDialog(owner, title, prompt);
        var input = new TextBox { MaxLength = 60 };
        dialog.Add(input);
        dialog.Buttons("Create profile", true);
        dialog.Opened += (_, _) => input.Focus();
        return await dialog.ShowDialog<bool>(owner) ? input.Text : null;
    }
}

internal sealed class SavesWindow : EditDialog
{
    private readonly RadioButton share;
    private readonly StackPanel list = new();
    public bool Share => share.IsChecked == true;
    public SaveGame[] Chosen => Share ? [] : list.Children.OfType<CheckBox>().Where(box => box.IsChecked == true).Select(box => (SaveGame)box.Tag!).ToArray();

    /// <summary>Without cancel, the first time a profile is asked about saves, which needs an answer.</summary>
    internal SavesWindow(Window owner, Profile profile, IReadOnlyList<SaveGame> saves, bool cancel = false)
        : base(owner, $"Saves for {profile.Name}", "")
    {
        var separate = new RadioButton { Content = "Keep this profile's saves separate", FontWeight = FontWeight.SemiBold, IsChecked = profile.ShareSaves != true || profile.Strict };
        Add(separate);
        var copy = new StackPanel { Margin = new Thickness(25, 0, 0, 0) };
        copy.Children.Add(new TextBlock { Text = "Tick the saves to copy in. The originals stay as they are.", Classes = { "Quiet" }, TextWrapping = TextWrapping.Wrap });
        foreach (var save in saves)
            list.Children.Add(new CheckBox
            {
                Tag = save, Margin = new Thickness(0, 4, 0, 4), IsChecked = profile.ShareSaves is null && save == saves[0],
                Content = new TextBlock { Text = $"{save.Name}   {save.Mode}, {save.Played:d MMM yyyy}", TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 360 }
            });
        copy.Children.Add(new ScrollViewer { Content = list, MaxHeight = 190, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new Thickness(0, 7, 0, 7) });
        var all = new Button { Content = "Select all", HorizontalAlignment = HorizontalAlignment.Left };
        all.Click += (_, _) =>
        {
            foreach (var box in list.Children.OfType<CheckBox>())
                box.IsChecked = true;
        };
        copy.Children.Add(all);
        var holder = new ContentControl { Content = copy, Focusable = false };
        Add(holder);

        share = new RadioButton { Content = "Share saves with the normal game", FontWeight = FontWeight.SemiBold, IsChecked = !separate.IsChecked, IsEnabled = !profile.Strict };
        Add(share);
        Add(new TextBlock
        {
            Text = profile.Strict ? "Not available in the strict sandbox." : "Every profile that shares sees the same saves, including hosted games. Playing one with different mods can break it.",
            Classes = { "Quiet" }, TextWrapping = TextWrapping.Wrap, Padding = new Thickness(25, 0, 0, 0)
        });
        Update();
        separate.IsCheckedChanged += (_, _) => Update();
        Buttons(cancel ? "Save" : "Continue", cancel);

        void Update() => holder.IsVisible = !Share && saves.Count != 0;
    }
}

internal sealed class ConflictsWindow : EditDialog
{
    /// <summary>What the player picked for which conflict: keep, swap, off:key or fine. The window closes so the list can be redone.</summary>
    public (Conflict Conflict, string Action)? Choice { get; private set; }

    internal ConflictsWindow(Window owner, Library library, IReadOnlyList<Conflict> conflicts)
        : base(owner, "Conflicts", "Mods that change the same things. The one that loads later wins, except where it says otherwise.")
    {
        string Name(string key) => library.State.Entries.GetValueOrDefault(key)?.Mod.Name ?? key;
        Section("Needs a look", conflicts.Where(conflict => conflict.Fixable && !conflict.Decided));
        Section("Load order can't fix these", conflicts.Where(conflict => !conflict.Fixable && !conflict.Decided));
        Section("Sorted out", conflicts.Where(conflict => conflict.Decided));
        Buttons("Done", cancel: false);

        void Section(string title, IEnumerable<Conflict> items)
        {
            var list = items.ToArray();
            if (list.Length == 0)
                return;
            Add(new TextBlock { Text = $"{title}  ({list.Length})", FontWeight = FontWeight.SemiBold, FontSize = 16 });
            foreach (var conflict in list)
            {
                var card = new StackPanel { Spacing = 3 };
                card.Children.Add(new TextBlock
                {
                    Text = conflict.Kind == ConflictKind.Incompatible ? $"{Name(conflict.Loser)} and {Name(conflict.Winner)}" : $"{Name(conflict.Winner)} wins over {Name(conflict.Loser)}",
                    FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap
                });
                card.Children.Add(new TextBlock { Text = conflict.Reason, TextWrapping = TextWrapping.Wrap });
                if (conflict.Items.Length != 0)
                    card.Children.Add(new TextBlock
                    {
                        Text = string.Join("\n", conflict.Items.Take(4)) + (conflict.Items.Length > 4 ? $"\nand {conflict.Items.Length - 4} more" : ""),
                        Classes = { "Quiet" }, FontSize = 12, TextWrapping = TextWrapping.Wrap
                    });
                var actions = new WrapPanel { Margin = new Thickness(0, 5, 0, 0) };
                if (conflict.Fixable)
                {
                    Action(actions, conflict, "keep", $"Keep {Name(conflict.Winner)} winning", "Autosort keeps this from now on");
                    Action(actions, conflict, "swap", $"Let {Name(conflict.Loser)} win", "Moves it later, and Autosort keeps that");
                }
                if (conflict.Kind == ConflictKind.Incompatible && !conflict.Decided)
                    foreach (var key in new[] { conflict.Loser, conflict.Winner })
                        Action(actions, conflict, "off:" + key, $"Turn off {Name(key)}", "Takes it out of this profile");
                if (!conflict.Decided)
                    Action(actions, conflict, "fine", "It's fine", "Moves this to Sorted out");
                if (actions.Children.Count != 0)
                    card.Children.Add(actions);
                Add(new Border { Child = card, Background = (IBrush)this.FindResource("Raised")!, CornerRadius = new CornerRadius(8), Padding = new Thickness(11, 9) });
            }
        }

        void Action(WrapPanel panel, Conflict conflict, string action, string label, string tip)
        {
            var button = new Button { Content = label, FontSize = 12, Padding = new Thickness(9, 3), Margin = new Thickness(0, 0, 6, 4) };
            ToolTip.SetTip(button, tip);
            button.Click += (_, _) =>
            {
                Choice = (conflict, action);
                Close(true);
            };
            panel.Children.Add(button);
        }
    }
}

/// <summary>The mods that caused errors in the last game session, each with a way to turn it off.</summary>
internal sealed class ErrorsWindow : EditDialog
{
    public List<string> TurnOff { get; } = [];

    internal ErrorsWindow(Window owner, Profile profile, IReadOnlyList<ModErrors> errors)
        : base(owner, "Errors in your last session", $"These mods caused errors while {profile.Name} was running. A few errors can be harmless, but a mod with many is often what broke something.")
    {
        foreach (var error in errors.Take(12))
        {
            var card = new StackPanel { Spacing = 3 };
            card.Children.Add(new TextBlock { Text = $"{error.Name}  ({error.Count} {(error.Count == 1 ? "error" : "errors")})", FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap });
            card.Children.Add(new TextBlock { Text = error.Sample, Classes = { "Quiet" }, FontSize = 12, TextWrapping = TextWrapping.Wrap });
            var off = new CheckBox { Content = "Turn it off in this profile", FontSize = 12 };
            off.Click += (_, _) =>
            {
                if (off.IsChecked == true)
                    TurnOff.Add(error.Key);
                else
                    TurnOff.Remove(error.Key);
            };
            card.Children.Add(off);
            Add(new Border { Child = card, Background = (IBrush)this.FindResource("Raised")!, CornerRadius = new CornerRadius(8), Padding = new Thickness(11, 9) });
        }
        if (errors.Count > 12)
            Add(new TextBlock { Text = $"And {errors.Count - 12} more mods with fewer errors.", Classes = { "Quiet" } });
        Add(new TextBlock { Text = "The full log is console.txt in the profile folder.", Classes = { "Quiet" }, FontSize = 12 });
        Buttons("Done", cancel: false);
    }
}

/// <summary>Two mods from one Workshop item that look like versions of the same mod. Picks which to keep on.</summary>
internal sealed class VersionsWindow : EditDialog
{
    public string? Keep { get; private set; }

    internal VersionsWindow(Window owner, Mod first, Mod second)
        : base(owner, "Two versions of one mod?", $"{first.Name} and {second.Name} come from the same Workshop item and change the same things. Mods like this usually come in versions, such as an original and an extended one, and only one should be on.")
    {
        foreach (var mod in new[] { first, second })
        {
            var use = new Button { Content = $"Use {mod.Name}", HorizontalAlignment = HorizontalAlignment.Stretch };
            use.Click += (_, _) =>
            {
                Keep = mod.Key;
                Close(true);
            };
            Add(use);
        }
        // Not the highlighted choice: both on is what usually breaks
        var both = new Button { Content = "Keep both on", HorizontalAlignment = HorizontalAlignment.Right, IsCancel = true };
        both.Click += (_, _) => Close(false);
        Add(both);
    }
}

internal sealed class ProfileWindow : EditDialog
{
    public bool ChooseSaves { get; private set; }
    /// <summary>copy, save, file or clipboard: what to do with the mod list once the window is closed.</summary>
    public string? ModList { get; private set; }

    internal ProfileWindow(Window owner, Library library, Profile profile)
        : base(owner, $"{profile.Name} settings", "")
    {
        Add(new TextBlock { Text = "Saves", FontWeight = FontWeight.SemiBold });
        var own = ProfileSaves.CountOwn(library, profile);
        var current = new TextBlock { TextWrapping = TextWrapping.Wrap };
        Add(current);
        var saves = new Button { Content = "Change saves" };
        saves.Click += (_, _) =>
        {
            ChooseSaves = true;
            Close();
        };
        Add(saves);

        Add(new TextBlock { Text = "Share the mod list", FontWeight = FontWeight.SemiBold });
        Add(new TextBlock { Text = "The list uses the Mods= and WorkshopItems= lines of a server's settings, so it can go straight into a server too. Importing reads those, or a KnoxWard list.", TextWrapping = TextWrapping.Wrap });
        var share = new WrapPanel();
        foreach (var (label, action) in new[] { ("Copy list", "copy"), ("Save to file", "save"), ("Import from file", "file"), ("Import from clipboard", "clipboard") })
        {
            var button = new Button { Content = label, Margin = new Thickness(0, 0, 6, 6) };
            button.Click += (_, _) =>
            {
                ModList = action;
                Close();
            };
            share.Children.Add(button);
        }
        Add(share);

        var rules = LoadOrder.RulesOf(profile).ToList();
        if (rules.Count != 0)
        {
            Add(new TextBlock { Text = "Your load order rules", FontWeight = FontWeight.SemiBold });
            var list = new StackPanel { Spacing = 4 };
            foreach (var (later, earlier) in rules)
            {
                var row = new DockPanel();
                var remove = new Button { Content = "Remove", FontSize = 12, Padding = new Thickness(9, 2) };
                DockPanel.SetDock(remove, Dock.Right);
                remove.Click += (_, _) =>
                {
                    profile.Rules.Remove($"{later}|{earlier}");
                    library.Save();
                    list.Children.Remove(row);
                };
                row.Children.Add(remove);
                row.Children.Add(new TextBlock { Text = $"{Name(later)} loads after {Name(earlier)}", TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) });
                list.Children.Add(row);
            }
            Add(list);
        }
        if (profile.Ignored.Count != 0)
        {
            var forget = new Button { Content = $"Show {profile.Ignored.Count} conflicts marked as fine again" };
            forget.Click += (_, _) =>
            {
                profile.Ignored.Clear();
                library.Save();
                forget.IsVisible = false;
            };
            Add(forget);
        }

        if (OperatingSystem.IsWindows())
        {
            Add(new TextBlock { Text = "Strict sandbox", FontWeight = FontWeight.SemiBold });
            Add(new TextBlock { Text = "Runs a private copy of the game that can't reach your other files. Steam and multiplayer don't work in it, so it is for single-player.", TextWrapping = TextWrapping.Wrap });
            var strict = new CheckBox { Content = "Use the strict sandbox", IsChecked = profile.Strict };
            Add(strict);
            var network = new CheckBox { Content = "Allow outbound Internet in the sandbox", IsChecked = profile.Internet, IsEnabled = profile.Strict };
            strict.Click += (_, _) =>
            {
                profile.Strict = network.IsEnabled = strict.IsChecked == true;
                library.Save();
                Describe();
            };
            network.Click += async (_, _) =>
            {
                if (network.IsChecked == true && !await Confirm(this, "Allow outbound Internet?", "Every enabled mod in this profile will be able to make outbound Internet connections.", "Allow Internet"))
                    network.IsChecked = false;
                profile.Internet = network.IsChecked == true;
                library.Save();
            };
            Add(network);
        }
        Describe();
        var close = new Button { Content = "Done", Classes = { "Primary" }, IsDefault = true, IsCancel = true };
        close.Click += (_, _) => Close();
        Add(close);

        string Name(string key) => library.State.Entries.GetValueOrDefault(key)?.Mod.Name ?? "a mod that is no longer installed";

        // The strict sandbox can't reach the normal saves, so sharing waits until it is off
        void Describe() => current.Text = profile.ShareSaves == true && profile.Strict ? "Shares the normal game's saves, but not while the strict sandbox is on."
            : profile.ShareSaves == true ? "Uses the normal game's saves."
            : own == 0 ? "Has its own saves, none yet." : $"Has its own saves: {own}.";
    }
}

internal sealed class SettingsWindow : EditDialog
{
    public bool Rescan { get; private set; }
    public NewVersion? Update { get; private set; }
    public bool AppMenuChanged { get; private set; }

    internal SettingsWindow(Window owner, Library library, Profile profile, Func<Task<NewVersion?>> checkForUpdate)
        : base(owner, "Installation settings", "")
    {
        var game = new TextBlock { Text = library.State.Game ?? "No game installation detected", TextWrapping = TextWrapping.Wrap };
        Add(game);
        var choose = new Button { Content = "Choose game folder" };
        choose.Click += async (_, _) =>
        {
            var picked = await StorageProvider.OpenFolderPickerAsync(new() { Title = "Project Zomboid installation" });
            if (picked.FirstOrDefault()?.TryGetLocalPath() is not { } folder)
                return;
            if (Discovery.ReadGame(folder) is not { } found)
            {
                game.Text = "Choose the folder that holds projectzomboid.jar and the game's own Java.";
                return;
            }
            library.State.Game = found;
            library.Save();
            game.Text = found;
            Rescan = true;
        };
        Add(choose);

        var skipLua = new CheckBox { Content = "Don't scan mods that only contain Lua and game files", IsChecked = library.State.SkipLuaMods };
        skipLua.Click += (_, _) =>
        {
            library.State.SkipLuaMods = skipLua.IsChecked == true;
            library.Save();
            Rescan |= !library.State.SkipLuaMods;
        };
        Add(skipLua);
        if (library.State.Removed.Count != 0)
        {
            var restore = new Button { Content = $"Show removed mods ({library.State.Removed.Count})" };
            ToolTip.SetTip(restore, "Mods you removed from the library come back on the next Find new mods");
            restore.Click += (_, _) =>
            {
                library.Restore();
                restore.Content = "Removed mods come back on the next Find new mods";
                restore.IsEnabled = false;
                Rescan = true;
            };
            Add(restore);
        }

        Add(new TextBlock { Text = "Saves and the strict sandbox are set per profile, with the gear next to its name.", Classes = { "Quiet" }, TextWrapping = TextWrapping.Wrap });

        Add(new TextBlock { Text = "Steam Play shortcut", FontWeight = FontWeight.SemiBold });
        var steamStatus = new TextBlock { Text = SteamStatus(), TextWrapping = TextWrapping.Wrap };
        Add(steamStatus);
        var enableSteam = new Button { Content = "Use this profile and copy Steam option" };
        enableSteam.Click += async (_, _) =>
        {
            if (Environment.ProcessPath is not { } host)
                return;
            library.State.SteamProfile = profile.Id;
            library.Save();
            var app = Path.Combine(AppContext.BaseDirectory, "KnoxWard.dll");
            // The Linux build is one program, with no separate KnoxWard.dll
            var start = File.Exists(app) ? $"\"{host}\" \"{app}\"" : $"\"{host}\"";
            if (Clipboard is { } clipboard)
                await clipboard.SetTextAsync(start + " --steam-launch %command%");
            steamStatus.Text = "Copied. Paste into Steam > Project Zomboid > Properties > Launch Options.";
        };
        Add(enableSteam);
        var clear = new Button { Content = "Disable Steam shortcut" };
        clear.Click += (_, _) =>
        {
            library.State.SteamProfile = null;
            library.Save();
            steamStatus.Text = "Shortcut disabled. Remove the copied option in Steam to restore stock Play.";
        };
        Add(clear);
        var menu = new CheckBox { Content = OperatingSystem.IsWindows() ? "Show KnoxWard in Windows search and the Start menu" : "Show KnoxWard in the app menu and search", IsChecked = library.State.InAppMenu };
        menu.Click += (_, _) =>
        {
            library.State.InAppMenu = menu.IsChecked == true;
            library.Save();
            AppMenuChanged = true;
        };
        Add(menu);
        var automatic = new CheckBox { Content = "Update KnoxWard automatically", IsChecked = library.State.AutoUpdate };
        automatic.Click += (_, _) =>
        {
            library.State.AutoUpdate = automatic.IsChecked == true;
            library.Save();
        };
        Add(automatic);
        var version = new TextBlock { Text = $"KnoxWard {MainWindow.VersionText}", VerticalAlignment = VerticalAlignment.Center };
        var check = new Button { Content = "Check for updates" };
        check.Click += async (_, _) =>
        {
            check.IsEnabled = false;
            version.Text = "Checking...";
            try
            {
                Update = await checkForUpdate();
                version.Text = Update is null ? $"KnoxWard {MainWindow.VersionText} is the latest version." : $"KnoxWard {Update.Version} is out. See the sidebar.";
            }
            catch (Exception error) when (error is HttpRequestException or OperationCanceledException) { version.Text = "GitHub could not be reached."; }
            check.IsEnabled = true;
        };
        DockPanel.SetDock(check, Dock.Right);
        Add(new DockPanel { Children = { check, version } });
        var close = new Button { Content = "Done", Classes = { "Primary" }, IsDefault = true };
        close.Click += (_, _) => Close();
        Add(close);

        string SteamStatus() => library.State.SteamProfile is { } id
            ? $"Linked to {library.State.Profiles.FirstOrDefault(item => item.Id == id)?.Name ?? "a profile"}." : "Disabled";
    }
}
