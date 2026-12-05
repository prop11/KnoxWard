using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace PzMods.Desktop;

// The load order view: drag a mod to where it should load, or let Autosort do it
public partial class MainWindow
{
    private bool ordering;
    private (Profile Profile, List<string> Order)? undo;
    private string? dragged;
    private Point grabbed, pointer;
    private bool dragging;
    private readonly DispatcherTimer edgeScroll = new() { Interval = TimeSpan.FromMilliseconds(30) };
    private IReadOnlyList<Conflict> clashes = [];
    private string? clashSignature;
    private Task? indexing;

    private string IndexCache => Path.Combine(library.Root, "index");
    private Mod[] OrderedMods => [.. LoadOrder.Current(library, Profile).Select(entry => entry.Mod)];

    // Reads what enabled mods change while nothing else is going on, so Autosort doesn't have to wait
    private void StartIndexing()
    {
        if (fixture || indexing is { IsCompleted: false })
            return;
        var mods = library.State.Profiles.SelectMany(profile => LoadOrder.Current(library, profile)).Select(entry => entry.Mod).DistinctBy(mod => mod.Key).ToArray();
        var installed = library.State.Entries.Values.Where(entry => !entry.Missing).Select(entry => entry.Mod).ToArray();
        indexing = Task.Run(() =>
        {
            ModIndexes.Build(IndexCache, mods, _ => { }, CancellationToken.None);
            ModIndexes.Prune(IndexCache, installed);
        }).ContinueWith(_ => Dispatcher.UIThread.Post(() =>
        {
            if (!importing && !working)
                RefreshInPlace();
        }));
    }

    // Only from what is already read, so it never waits on the disk
    // The library view shows them too, so mods that shouldn't be on together stand out before the game starts.
    // Refresh runs on every key typed in search, so the answer is kept until the mod list changes.
    private void UpdateClashes()
    {
        var mods = importing ? [] : OrderedMods;
        var known = mods.Length != 0 && ModIndexes.AllKnown(mods);
        var signature = $"{known}|{Profile.Id}|{string.Join('|', mods.Select(mod => mod.Key))}|{string.Join('|', Profile.Ignored.Order())}|{string.Join('|', Profile.Rules)}";
        if (signature != clashSignature)
        {
            clashes = known ? LoadOrder.Check(library, Profile) : [];
            clashSignature = signature;
        }
        var look = clashes.Count(conflict => !conflict.Decided);
        ConflictsButton.IsVisible = clashes.Count != 0;
        ConflictsButton.Content = look == 0 ? $"Conflicts ({clashes.Count})" : $"Conflicts ({look} to look at)";
        // Out of load order, only what the order can't fix: two versions of a mod, or mods that say they clash
        var serious = clashes.Count(conflict => !conflict.Decided && !conflict.Fixable);
        LibraryConflictsButton.IsVisible = !ordering && !importing && serious != 0;
        LibraryConflictsButton.Content = $"Conflicts ({serious})";
    }

    // Each choice redoes the list, so the window reopens on what is left
    private async void ShowConflicts(object? sender, RoutedEventArgs e)
    {
        while (!working && clashes.Count != 0)
        {
            var window = new ConflictsWindow(this, library, clashes);
            await window.ShowDialog<bool>(this);
            if (window.Choice is not var (conflict, action))
                return;
            string Name(string key) => library.State.Entries.GetValueOrDefault(key)?.Mod.Name ?? key;
            var former = Profile.Order.ToList();
            switch (action)
            {
                case "keep":
                    LoadOrder.AddRule(library, Profile, conflict.Winner, conflict.Loser);
                    Status.Text = $"{Name(conflict.Winner)} keeps winning over {Name(conflict.Loser)}, and Autosort keeps it that way.";
                    break;
                case "swap":
                    LoadOrder.AddRule(library, Profile, conflict.Loser, conflict.Winner);
                    LoadOrder.Move(library, Profile, conflict.Winner, conflict.Loser);
                    undo = (Profile, former);
                    Status.Text = $"{Name(conflict.Loser)} now loads later and wins over {Name(conflict.Winner)}.";
                    break;
                case var off when off.StartsWith("off:", StringComparison.Ordinal):
                    Profile.Enabled.Remove(off[4..]);
                    library.Save();
                    Status.Text = $"Turned off {Name(off[4..])}.";
                    break;
                default:
                    Profile.Ignored.Add(conflict.Id);
                    library.Save();
                    Status.Text = "Marked as fine.";
                    break;
            }
            RefreshInPlace();
        }
    }

    private void SetUpOrdering()
    {
        Mods.AddHandler(PointerPressedEvent, Grab, RoutingStrategies.Tunnel);
        Mods.AddHandler(PointerMovedEvent, Drag, RoutingStrategies.Tunnel);
        Mods.AddHandler(PointerReleasedEvent, Drop, RoutingStrategies.Tunnel);
        Mods.PointerCaptureLost += (_, _) => EndDrag();
        Mods.AddHandler(KeyDownEvent, OrderKey, RoutingStrategies.Tunnel);
        edgeScroll.Tick += (_, _) => ScrollAtEdge();
    }

    private void ShowOrder(object? sender, RoutedEventArgs e)
    {
        importing = false;
        ordering = true;
        undo = null;
        Refresh();
    }

    private async void Autosort(object? sender, RoutedEventArgs e)
    {
        if (working)
            return;
        // The first time only: later sorts use what was already read
        if (!fixture && !ModIndexes.AllKnown(OrderedMods))
        {
            var mods = OrderedMods;
            var finished = false;
            await Work(async (progress, token) =>
            {
                await Task.Yield();
                progress("Checking what your mods change. Only the first sort, or after mod updates, takes this long.");
                ModIndexes.Build(IndexCache, mods, progress, token);
                finished = true;
                return "";
            }, canScan: true, job: "check");
            if (!finished)
                return;
        }
        var former = Profile.Order.ToList();
        var result = LoadOrder.Sort(library, Profile);
        if (result.Moved)
            undo = (Profile, former);
        Refresh();
        var look = result.Conflicts.Count(conflict => !conflict.Decided);
        var reasons = result.Reasons.Count switch
        {
            0 => "",
            1 => $" {result.Reasons[0]}.",
            _ => $" {result.Reasons[0]}, and {result.Reasons.Count - 1} more moves for conflicts."
        };
        Status.Text = (result.Moved ? "Sorted." + reasons : "The load order is already sorted.")
            + (look == 0 ? "" : $" {look} {(look == 1 ? "conflict needs" : "conflicts need")} a look: see Conflicts.");
    }

    private void UndoOrder(object? sender, RoutedEventArgs e)
    {
        if (working || undo is not { } last)
            return;
        last.Profile.Order = last.Order;
        library.Save();
        undo = null;
        RefreshInPlace();
        Status.Text = "Put back the previous load order.";
    }

    private void MoveMod(string key, string? before)
    {
        if (working)
            return;
        var former = Profile.Order.ToList();
        var start = LoadOrder.Current(library, Profile).Select(entry => entry.Mod.Key).ToArray();
        var asPlaced = LoadOrder.Move(library, Profile, key, before);
        if (!start.SequenceEqual(LoadOrder.Current(library, Profile).Select(entry => entry.Mod.Key)))
            undo = (Profile, former);
        RefreshInPlace(key);
        Status.Text = asPlaced ? "" : "Adjusted so that mods load after the ones they need.";
    }

    // Replacing the rows would jump back to the top of the list
    private void RefreshInPlace(string? keep = null)
    {
        var offset = Mods.Scroll?.Offset ?? default;
        Refresh(keep);
        Mods.UpdateLayout();
        if (Mods.Scroll is { } scroll)
            scroll.Offset = offset;
    }

    private void Grab(object? sender, PointerPressedEventArgs e)
    {
        if (!ordering || working || !e.GetCurrentPoint(Mods).Properties.IsLeftButtonPressed
            || (e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true)?.DataContext is not ModRow row)
            return;
        dragged = row.Entry.Mod.Key;
        grabbed = e.GetPosition(Mods);
    }

    private void Drag(object? sender, PointerEventArgs e)
    {
        if (dragged is null)
            return;
        pointer = e.GetPosition(Mods);
        if (!dragging)
        {
            if (Math.Abs(pointer.Y - grabbed.Y) < 6)
                return;
            dragging = true;
            Mods.SelectedItem = Mods.Items.OfType<ModRow>().FirstOrDefault(row => row.Entry.Mod.Key == dragged);
            e.Pointer.Capture(Mods);
            edgeScroll.Start();
        }
        DropLine.Margin = new Thickness(6, Target().Line - 1, 14, 0);
        DropLine.IsVisible = true;
        e.Handled = true;
    }

    private void Drop(object? sender, PointerReleasedEventArgs e)
    {
        var key = dragged;
        var moved = dragging;
        var before = moved ? Target().Before : null;
        EndDrag();
        e.Pointer.Capture(null);
        if (!moved || key is null)
            return;
        e.Handled = true;
        MoveMod(key, before);
    }

    private void EndDrag()
    {
        dragged = null;
        dragging = DropLine.IsVisible = false;
        edgeScroll.Stop();
    }

    /// <summary>The mod the dragged one would go in front of, and where to draw the line. None means the end of the list.</summary>
    private (string? Before, double Line) Target()
    {
        var line = 0.0;
        foreach (var (item, top) in Mods.GetRealizedContainers().Select(item => (item, top: item.TranslatePoint(default, Mods)?.Y ?? 0)).OrderBy(pair => pair.top))
        {
            if (pointer.Y < top + item.Bounds.Height / 2)
                return ((item.DataContext as ModRow)?.Entry.Mod.Key, Math.Max(top, 1));
            line = top + item.Bounds.Height;
        }
        // Below the last row of a search result is still above the mods it hides
        var last = Mods.Items.OfType<ModRow>().LastOrDefault()?.Entry.Mod.Key;
        var after = LoadOrder.Current(library, Profile).Select(entry => entry.Mod.Key).SkipWhile(key => key != last).Skip(1).FirstOrDefault(key => key != dragged);
        return (after, Math.Min(line, Mods.Bounds.Height - 1));
    }

    private void ScrollAtEdge()
    {
        const double edge = 34, step = 16;
        var by = pointer.Y < edge ? -step : pointer.Y > Mods.Bounds.Height - edge ? step : 0;
        if (by == 0 || Mods.Scroll is not { } scroll)
            return;
        scroll.Offset = scroll.Offset.WithY(Math.Clamp(scroll.Offset.Y + by, 0, Math.Max(0, scroll.Extent.Height - scroll.Viewport.Height)));
        Mods.UpdateLayout();
        DropLine.Margin = new Thickness(6, Target().Line - 1, 14, 0);
    }

    private void OrderKey(object? sender, KeyEventArgs e)
    {
        if (dragging && e.Key == Key.Escape)
            EndDrag();
        else if (ordering && e.KeyModifiers == KeyModifiers.Alt && e.Key is Key.Up or Key.Down && Current is { } entry)
        {
            var order = LoadOrder.Current(library, Profile).Select(item => item.Mod.Key).ToList();
            var place = order.IndexOf(entry.Mod.Key) + (e.Key == Key.Up ? -1 : 2);
            if (place >= 0 && place <= order.Count)
                MoveMod(entry.Mod.Key, place == order.Count ? null : order[place]);
        }
        else
            return;
        e.Handled = true;
    }
}
