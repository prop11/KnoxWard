using Avalonia.Platform.Storage;
using Avalonia.Input.Platform;

namespace PzMods.Desktop;

// What KnoxWard learns from a game session, and sharing a profile's mod list
public partial class MainWindow
{
    /// <summary>Why a mod may not work: the wrong game build, errors last session, or conflicts with other mods.</summary>
    private void RenderNotes(LibraryEntry entry)
    {
        var notes = new List<string>();
        string? title = null, kind = null;
        if (GameBuild.Problem(entry.Mod, library.State.GameBuild) is { } build)
        {
            title ??= "Won't load on your game build";
            kind ??= "Wrong game build";
            notes.Add(build);
        }
        if (Profile.Errors.FirstOrDefault(error => error.Key == entry.Mod.Key) is { } errors)
        {
            title ??= "Errors in your last session";
            kind ??= "Had errors";
            notes.Add($"Caused {errors.Count} {(errors.Count == 1 ? "error" : "errors")} last time you played {Profile.Name}: {errors.Sample}");
        }
        var mine = clashes.Where(conflict => !conflict.Decided && (conflict.Winner == entry.Mod.Key || conflict.Loser == entry.Mod.Key)).ToArray();
        if (mine.Length != 0)
        {
            string Other(Conflict conflict) => ModName(conflict.Winner == entry.Mod.Key ? conflict.Loser : conflict.Winner);
            var others = mine.Select(Other).Distinct().ToArray();
            kind ??= "Conflict";
            title ??= others.Length == 1 ? $"Conflicts with {others[0]}" : $"Conflicts with {others.Length} mods";
            notes.AddRange(mine.Take(3).Select(conflict => others.Length == 1 ? conflict.Reason : $"With {Other(conflict)}: {conflict.Reason}"));
            if (mine.Length > 3)
                notes.Add($"And {mine.Length - 3} more: see Conflicts.");
        }
        NoteCard.IsVisible = title is not null;
        NoteTitle.Text = title;
        if (kind is not null)
        {
            var look = StatusLook.Of(kind);
            NoteCard.Background = Paint(look.Brush + "Surface");
            NoteTitle.Foreground = Paint(look.Brush);
            NoteGlyph.Text = look.Glyph;
        }
        NoteText.Text = string.Join("\n\n", notes);
    }

    /// <summary>
    /// After the game closes: which mods caused errors, and the game's build. The errors window only opens when a
    /// mod is new to the list, so the same noisy mod doesn't ask every time.
    /// </summary>
    private async Task ReadSession(LaunchPlan plan)
    {
        if (fixture || library.State.Profiles.FirstOrDefault(profile => profile.Id == plan.ProfileId) is not { } profile)
            return;
        var log = Path.Combine(plan.Cache, "console.txt");
        var mods = LoadOrder.Current(library, profile).Select(entry => entry.Mod).ToArray();
        var (errors, build) = await Task.Run(() => (GameLog.Errors(log, mods), GameBuild.FromLog(log)));
        if (build is not null)
            library.State.GameBuild = Discovery.Build = build;
        var before = profile.Errors.Select(error => error.Key).ToHashSet();
        profile.Errors = [.. errors];
        library.Save();
        RefreshInPlace();
        if (errors.Count == 0)
        {
            Status.Text = "The game has closed. No mod errors this session.";
            return;
        }
        Status.Text = $"The game has closed. {errors.Count} {(errors.Count == 1 ? "mod" : "mods")} caused errors, most from {errors[0].Name} ({errors[0].Count}).";
        if (working || errors.All(error => before.Contains(error.Key)))
            return;
        var window = new ErrorsWindow(this, profile, errors);
        await window.ShowDialog<bool>(this);
        foreach (var key in window.TurnOff)
            profile.Enabled.Remove(key);
        if (window.TurnOff.Count == 0)
            return;
        library.Save();
        RefreshInPlace();
        Status.Text = $"Turned off {window.TurnOff.Count} {(window.TurnOff.Count == 1 ? "mod" : "mods")} in {profile.Name}.";
    }

    private async Task ShareModList(Profile profile, string action)
    {
        var text = "";
        switch (action)
        {
            case "copy":
                if (Clipboard is { } target)
                    await target.SetTextAsync(LoadOrder.Export(library, profile));
                Status.Text = $"Copied {profile.Name}'s mod list. It can also go straight into a server's settings.";
                return;
            case "save":
                var save = await StorageProvider.SaveFilePickerAsync(new() { Title = "Save mod list", SuggestedFileName = $"{profile.Name} mods.txt", DefaultExtension = "txt" });
                if (save?.TryGetLocalPath() is not { } path)
                    return;
                await File.WriteAllTextAsync(path, LoadOrder.Export(library, profile));
                Status.Text = $"Saved {profile.Name}'s mod list.";
                return;
            case "file":
                var open = await StorageProvider.OpenFilePickerAsync(new()
                {
                    Title = "Import a mod list",
                    FileTypeFilter = [new("Mod lists and server settings") { Patterns = ["*.txt", "*.ini"] }, new("All files") { Patterns = ["*"] }]
                });
                if (open.FirstOrDefault()?.TryGetLocalPath() is not { } source)
                    return;
                text = await File.ReadAllTextAsync(source);
                break;
            case "clipboard":
                text = Clipboard is { } clipboard ? await clipboard.TryGetTextAsync() ?? "" : "";
                break;
        }
        var (ids, items) = LoadOrder.Parse(text);
        if (ids.Length == 0)
        {
            Status.Text = "No mod list found. Copy a KnoxWard list, or the Mods= line of a server's settings.";
            return;
        }
        var installed = library.State.Entries.Values.Where(entry => !entry.Missing).ToArray();
        var known = installed.Select(entry => entry.Mod.ModId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var missingIds = ids.Where(id => !known.Contains(id)).ToArray();
        var missingItems = items.Where(item => !installed.Any(entry => entry.Mod.WorkshopId == item)).ToArray();
        if (!await EditDialog.Confirm(this, "Import this mod list?", $"{profile.Name} gets these {ids.Length} mods, in this order. This replaces its current mod list."
                + (missingIds.Length == 0 ? "" : $"\n\n{missingIds.Length} of them aren't installed: {string.Join(", ", missingIds.Take(8))}{(missingIds.Length > 8 ? " and more" : "")}."), "Import"))
            return;
        var (added, leftOut) = LoadOrder.UseList(library, profile, ids);
        RefreshInPlace();
        Status.Text = $"{profile.Name} now has {added} mods from the list." + (leftOut == 0 ? "" : $" {leftOut} could not be added yet.");
        if (missingItems.Length != 0 && await EditDialog.Confirm(this, "Subscribe to the missing mods?",
                $"{missingItems.Length} Workshop {(missingItems.Length == 1 ? "item" : "items")} in the list {(missingItems.Length == 1 ? "isn't" : "aren't")} installed. Open {(missingItems.Length > 10 ? "the first 10" : "their")} Workshop pages? After subscribing, press Find new mods and import the list again.",
                "Open pages", no: "Not now"))
            foreach (var item in missingItems.Take(10))
                Workshop(item);
    }
}
