using Avalonia.Media;

namespace PzMods.Desktop;

/// <summary>Windows has Segoe. Elsewhere, Microsoft's free Selawik has the same letter widths, and the icon font uses the same codes.</summary>
public static class Fonts
{
    public static FontFamily Text { get; } = new(OperatingSystem.IsWindows() ? "Segoe UI Variable Text, Segoe UI" : "avares://KnoxWard/Assets#KnoxWard Text");
    public static FontFamily Icons { get; } = new(OperatingSystem.IsWindows() ? "Segoe MDL2 Assets" : "avares://KnoxWard/Assets#KnoxWard Icons");
}
