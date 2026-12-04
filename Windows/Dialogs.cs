using Microsoft.Win32;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace PzMods.Windows;

internal class EditDialog : Window
{
    private readonly StackPanel panel = new();
    private readonly StackPanel actions = new() { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };

    internal EditDialog(Window owner, string title, string prompt)
    {
        Owner = owner;
        Title = title;
        Width = 495;
        MaxHeight = 660;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.Height;
        FontFamily = owner.FontFamily;
        FontSize = 14;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = (Brush)FindResource("Surface");
        Foreground = (Brush)FindResource("Ink");
        var layout = new DockPanel { Margin = new Thickness(20) };
        DockPanel.SetDock(actions, Dock.Bottom);
        layout.Children.Add(actions);
        layout.Children.Add(new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        Content = layout;
        Add(new TextBlock { Text = title, FontSize = 23, FontWeight = FontWeights.Bold });
        if (prompt.Length != 0)
            Add(new TextBlock { Text = prompt, TextWrapping = TextWrapping.Wrap });
    }

    internal void Add(FrameworkElement element)
    {
        element.Margin = new Thickness(0, 0, 0, 12);
        panel.Children.Add(element);
    }

    private void Buttons(string yes, bool cancel, bool confirmByDefault = true)
    {
        if (cancel)
            actions.Children.Add(new Button { Content = "Cancel", IsCancel = true, IsDefault = !confirmByDefault, Margin = new Thickness(0, 0, 8, 0) });
        var okay = new Button { Content = yes, IsDefault = confirmByDefault, Style = (Style)FindResource("Primary") };
        okay.Click += (_, _) => DialogResult = true;
        actions.Children.Add(okay);
    }

    internal static bool Confirm(Window owner, string title, string prompt, string action, bool cancel = true, bool confirmByDefault = true)
    {
        var dialog = new EditDialog(owner, title, prompt);
        dialog.Buttons(action, cancel, confirmByDefault);
        return dialog.ShowDialog() == true;
    }

    internal static string? Ask(Window owner, string title, string prompt)
    {
        var dialog = new EditDialog(owner, title, prompt);
        var input = new TextBox { MaxLength = 60 };
        dialog.Add(input);
        dialog.Buttons("Create profile", true);
        dialog.Loaded += (_, _) => input.Focus();
        return dialog.ShowDialog() == true ? input.Text : null;
    }
}

internal sealed class SettingsWindow : EditDialog
{
    public bool GameChanged { get; private set; }

    internal SettingsWindow(Window owner, Library library, Profile profile)
        : base(owner, "Installation settings", "")
    {
        var game = new TextBlock { Text = library.State.Game ?? "No game installation detected", TextWrapping = TextWrapping.Wrap };
        Add(game);
        var choose = new Button { Content = "Choose game folder" };
        choose.Click += (_, _) =>
        {
            var dialog = new OpenFolderDialog { Title = "Project Zomboid installation" };
            if (dialog.ShowDialog(this) != true)
                return;
            if (!File.Exists(Path.Combine(dialog.FolderName, "projectzomboid.jar")) ||
                !File.Exists(Path.Combine(dialog.FolderName, "jre64", "bin", "javaw.exe")))
            {
                game.Text = "Choose a folder containing the game JAR and bundled Windows Java.";
                return;
            }
            library.State.Game = dialog.FolderName;
            library.Save();
            game.Text = dialog.FolderName;
            GameChanged = true;
        };
        Add(choose);

        Add(new TextBlock { Text = $"Sandbox access for {profile.Name}", FontWeight = FontWeights.SemiBold });
        Add(new TextBlock { Text = "Every mod in this profile shares the game's sandbox permissions. Mods can read the private game image and write to the profile's private game data.", TextWrapping = TextWrapping.Wrap });
        var network = new CheckBox { Content = "Allow outbound Internet for this profile", IsChecked = profile.Internet };
        network.Click += (_, _) =>
        {
            if (network.IsChecked == true && !Confirm(this, "Allow outbound Internet?", "Every enabled mod in this profile will be able to make outbound Internet connections.", "Allow Internet"))
                network.IsChecked = false;
            profile.Internet = network.IsChecked == true;
            library.Save();
        };
        Add(network);

        Add(new TextBlock { Text = "Steam Play shortcut", FontWeight = FontWeights.SemiBold });
        var steamStatus = new TextBlock { Text = SteamStatus(), TextWrapping = TextWrapping.Wrap };
        Add(steamStatus);
        var enableSteam = new Button { Content = "Use this profile and copy Steam option" };
        enableSteam.Click += (_, _) =>
        {
            if (Environment.ProcessPath is not { } host)
                return;
            library.State.SteamProfile = profile.Id;
            library.Save();
            var app = Path.Combine(AppContext.BaseDirectory, "KnoxWard.dll");
            Clipboard.SetText($"\"{host}\" \"{app}\" --steam-launch %command%");
            steamStatus.Text = "Copied. Paste into Steam > Project Zomboid > Properties > Launch Options. The isolated game starts in offline mode.";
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
        var close = new Button { Content = "Done", Style = (Style)FindResource("Primary"), IsDefault = true };
        close.Click += (_, _) => Close();
        Add(close);

        string SteamStatus() => library.State.SteamProfile is { } id
            ? $"Linked to {library.State.Profiles.FirstOrDefault(item => item.Id == id)?.Name ?? "a profile"}." : "Disabled";
    }
}
