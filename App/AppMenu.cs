using Avalonia.Platform;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Runtime.Versioning;

namespace PzMods.Desktop;

/// <summary>Puts KnoxWard in the Start menu, or the app menu on Linux, which is where the desktop's search bar looks.</summary>
internal static class AppMenu
{
    internal const string Id = "KnoxWard.ModManager";

    private static string Entry => OperatingSystem.IsWindows() ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "KnoxWard.lnk")
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "applications", "knoxward.desktop");

    /// <summary>Also corrects the entry when KnoxWard was moved. Copies that aren't installed anywhere leave it alone.</summary>
    internal static void Apply(bool show, string data)
    {
        try
        {
            if (!show)
                File.Delete(Entry);
            else if (SelfUpdate.Root is { } root)
                Create(Entry, root, data);
        }
        // Being searchable isn't worth an error message
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or COMException) { }
    }

    internal static void Create(string entry, string root, string data)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(entry)!);
        Directory.CreateDirectory(data);
        var icon = Path.Combine(data, OperatingSystem.IsWindows() ? "KnoxWard.ico" : "KnoxWard.png");
        using (var source = AssetLoader.Open(new Uri("avares://KnoxWard/Assets/" + Path.GetFileName(icon))))
        using (var target = File.Create(icon))
            source.CopyTo(target);
        var command = SelfUpdate.Command(root);
        if (OperatingSystem.IsWindows())
            CreateShortcut(entry, command.FileName, $"\"{command.ArgumentList[0]}\"", root, icon);
        else
            File.WriteAllText(entry, $"[Desktop Entry]\nType=Application\nName=KnoxWard\nComment=Mod manager for Project Zomboid\nExec={Quote(command.FileName)}\nIcon={icon}\n"
                + "Categories=Game;\nKeywords=Project Zomboid;PZ;mods;\nStartupWMClass=KnoxWard\nTerminal=false\n");
    }

    // The rules for Exec in a desktop entry: quoted, with these escaped, and the whole value escaped once more
    private static string Quote(string path)
    {
        var quoted = string.Concat(path.Select(letter => letter is '"' or '`' or '$' or '\\' ? "\\" + letter : letter == '%' ? "%%" : letter.ToString()));
        return $"\"{quoted}\"".Replace("\\", "\\\\");
    }

    [SupportedOSPlatform("windows")]
    private static void CreateShortcut(string entry, string program, string arguments, string folder, string icon)
    {
        // dotnet.exe brings a console window, which stays out of sight when minimised
        const int minimised = 7;
        var link = (IShellLink)new ShellLink();
        link.SetPath(program);
        link.SetArguments(arguments);
        link.SetWorkingDirectory(folder);
        link.SetDescription("Mod manager for Project Zomboid");
        link.SetIconLocation(icon, 0);
        link.SetShowCmd(minimised);
        // Matches the running window, so a pinned shortcut and the window share one taskbar button
        var key = new PropertyKey { Format = new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"), Id = 5 };
        var value = new PropertyValue { Type = 31, Text = Marshal.StringToCoTaskMemUni(Id) };
        try
        {
            var properties = (IPropertyStore)link;
            properties.SetValue(ref key, ref value);
            properties.Commit();
        }
        finally { Marshal.FreeCoTaskMem(value.Text); }
        ((IPersistFile)link).Save(entry, true);
    }

    [ComImport, Guid("00021401-0000-0000-C000-000000000046")]
    private class ShellLink;

    [ComImport, Guid("000214F9-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellLink
    {
        void GetPath(IntPtr path, int length, IntPtr data, uint flags);
        void GetIDList(out IntPtr list);
        void SetIDList(IntPtr list);
        void GetDescription(IntPtr text, int length);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string text);
        void GetWorkingDirectory(IntPtr folder, int length);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string folder);
        void GetArguments(IntPtr arguments, int length);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string arguments);
        void GetHotkey(out short key);
        void SetHotkey(short key);
        void GetShowCmd(out int command);
        void SetShowCmd(int command);
        void GetIconLocation(IntPtr path, int length, out int index);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string path, int index);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string path, uint reserved);
        void Resolve(IntPtr window, uint flags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string path);
    }

    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        void GetCount(out uint count);
        void GetAt(uint index, out PropertyKey key);
        void GetValue(ref PropertyKey key, out PropertyValue value);
        void SetValue(ref PropertyKey key, ref PropertyValue value);
        void Commit();
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct PropertyKey
    {
        public Guid Format;
        public uint Id;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropertyValue
    {
        public ushort Type;
        public ushort Reserved1, Reserved2, Reserved3;
        public IntPtr Text;
        public IntPtr Reserved4;
    }
}
