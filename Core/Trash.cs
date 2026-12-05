using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace PzMods;

/// <summary>Deletes a folder the way the desktop does, so it can be put back.</summary>
public static class Trash
{
    public static string Name => OperatingSystem.IsWindows() ? "Recycle Bin" : "Trash";

    internal static void Move(string folder)
    {
        if (OperatingSystem.IsWindows())
            Recycle(folder);
        else
            MoveToTrash(folder, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Trash"));
        if (Directory.Exists(folder))
            throw new IOException($"The folder could not be moved to the {Name}. Close anything that uses it and try again.\n{folder}");
    }

    // The freedesktop.org layout, which every Linux file manager reads
    internal static void MoveToTrash(string folder, string trash)
    {
        var name = $"{Path.GetFileName(folder)}-{DateTime.Now:yyyyMMdd-HHmmss}";
        Directory.CreateDirectory(Path.Combine(trash, "files"));
        Disk.WriteText(Path.Combine(trash, "info", name + ".trashinfo"),
            $"[Trash Info]\nPath={string.Join('/', folder.Split(Path.DirectorySeparatorChar).Select(Uri.EscapeDataString))}\nDeletionDate={DateTime.Now:yyyy-MM-ddTHH:mm:ss}\n");
        Directory.Move(folder, Path.Combine(trash, "files", name));
    }

    [SupportedOSPlatform("windows")]
    private static void Recycle(string folder)
    {
        const uint delete = 3;
        // Undo allowed, no questions, but do warn before deleting something too big for the Recycle Bin
        const ushort flags = 0x0040 | 0x0010 | 0x0004 | 0x4000;
        var operation = new FileOperation { Function = delete, From = folder + "\0", Flags = flags };
        if (SHFileOperation(ref operation) != 0 || operation.Aborted)
            throw new IOException($"The folder could not be moved to the {Name}. Close anything that uses it and try again.\n{folder}");
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct FileOperation
    {
        public IntPtr Window;
        public uint Function;
        public string From;
        public string? To;
        public ushort Flags;
        [MarshalAs(UnmanagedType.Bool)] public bool Aborted;
        public IntPtr Mappings;
        public string? Title;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, EntryPoint = "SHFileOperationW")]
    private static extern int SHFileOperation(ref FileOperation operation);
}
