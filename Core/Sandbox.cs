using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;

namespace PzMods;

[SupportedOSPlatform("windows")]
public static class Sandbox
{
    private const uint ExtendedStartup = 0x00080000;
    private const uint UnicodeEnvironment = 0x00000400;
    private const uint Suspended = 0x00000004;
    private const uint NoWindow = 0x08000000;
    private const int AppContainerTokenInformation = 29;
    private const int AlreadyExists = unchecked((int)0x800700B7);
    private const int SecurityCapabilitiesAttribute = 0x00020009;

    public static Process Start(LaunchPlan plan)
    {
        var identity = "KnoxWard." + plan.ProfileId;
        var hr = CreateAppContainerProfile(identity, "KnoxWard isolated profile", "Project Zomboid isolated game process",
            IntPtr.Zero, 0, out var nativeSid);
        if (hr == AlreadyExists)
            hr = DeriveAppContainerSidFromAppContainerName(identity, out nativeSid);
        if (hr < 0)
            Marshal.ThrowExceptionForHR(hr);

        try
        {
            var sid = new SecurityIdentifier(nativeSid);
            Allow(plan.Image, sid, FileSystemRights.ReadAndExecute);
            Allow(plan.Code, sid, FileSystemRights.ReadAndExecute);
            Allow(plan.Cache, sid, FileSystemRights.Modify);
            SetLowIntegrity(plan.Cache);
            var mods = Path.Combine(plan.Cache, "mods");
            if (Directory.Exists(mods))
                foreach (var mod in Directory.EnumerateDirectories(mods))
                    Allow(mod, sid, FileSystemRights.ReadAndExecute, protect: true);
            var temp = Path.Combine(plan.Cache, "Temp");
            Directory.CreateDirectory(temp);
            return StartProtected(plan, nativeSid, temp);
        }
        finally { FreeSid(nativeSid); }
    }

    private static void Allow(string path, SecurityIdentifier sid, FileSystemRights rights, bool protect = false)
    {
        var folder = new DirectoryInfo(path);
        var security = folder.GetAccessControl();
        if (protect)
        {
            security.SetAccessRuleProtection(true, true);
            foreach (FileSystemAccessRule former in security.GetAccessRules(true, true, typeof(SecurityIdentifier)))
                if (former.IdentityReference.Equals(sid))
                    security.RemoveAccessRuleSpecific(former);
        }
        security.SetAccessRule(new FileSystemAccessRule(sid, rights,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        folder.SetAccessControl(security);
    }

    private static void SetLowIntegrity(string directory)
    {
        var executable = Path.Combine(Environment.SystemDirectory, "icacls.exe");
        var info = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in new[] { directory, "/setintegritylevel", "(OI)(CI)L" })
            info.ArgumentList.Add(argument);
        using var process = Process.Start(info) ?? throw new InvalidOperationException("Could not configure the private sandbox directory.");
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(30_000))
        {
            process.Kill();
            throw new IOException("Timed out configuring sandbox directory integrity.");
        }
        if (process.ExitCode != 0)
            throw new IOException($"Windows refused the sandbox directory integrity setting. {output.GetAwaiter().GetResult()} {error.GetAwaiter().GetResult()}");
    }

    private static Process StartProtected(LaunchPlan plan, IntPtr sid, string temp)
    {
        var arguments = new StringBuilder(string.Join(' ', plan.Arguments.Prepend(plan.Executable).Select(Quote)));
        var env = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var key in new[] { "SystemRoot", "SystemDrive", "WINDIR", "OS", "NUMBER_OF_PROCESSORS", "PROCESSOR_ARCHITECTURE" })
            if (Environment.GetEnvironmentVariable(key) is { } value)
                env[key] = value;
        env["PATH"] = Environment.SystemDirectory;
        env["TEMP"] = env["TMP"] = temp;
        env["USERPROFILE"] = env["APPDATA"] = env["LOCALAPPDATA"] = plan.Cache;
        var environment = Marshal.StringToHGlobalUni(string.Join('\0', env.Select(pair => $"{pair.Key}={pair.Value}")) + "\0\0");
        var buffer = IntPtr.Zero;
        var caps = IntPtr.Zero;
        var networkSid = IntPtr.Zero;
        var network = IntPtr.Zero;
        var initialized = false;
        try
        {
            var size = IntPtr.Zero;
            InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref size);
            buffer = Marshal.AllocHGlobal(size);
            Check(InitializeProcThreadAttributeList(buffer, 1, 0, ref size), "Initialize sandbox process attributes");
            initialized = true;
            if (plan.Internet)
            {
                Check(ConvertStringSidToSid("S-1-15-3-1", out networkSid), "Resolve outbound Internet capability");
                network = Marshal.AllocHGlobal(Marshal.SizeOf<SidAndAttributes>());
                Marshal.StructureToPtr(new SidAndAttributes { Sid = networkSid, Attributes = 4 }, network, false);
            }
            caps = Marshal.AllocHGlobal(Marshal.SizeOf<SecurityCapabilities>());
            Marshal.StructureToPtr(new SecurityCapabilities { Sid = sid, Capabilities = network, Count = plan.Internet ? 1U : 0 }, caps, false);
            Check(UpdateProcThreadAttribute(buffer, 0, (IntPtr)SecurityCapabilitiesAttribute, caps,
                (IntPtr)Marshal.SizeOf<SecurityCapabilities>(), IntPtr.Zero, IntPtr.Zero), "Set Windows AppContainer identity");
            var start = new StartupInfoEx { Info = new StartupInfo { Size = Marshal.SizeOf<StartupInfoEx>() }, Attributes = buffer };
            Check(CreateProcess(plan.Executable, arguments, IntPtr.Zero, IntPtr.Zero, false,
                ExtendedStartup | UnicodeEnvironment | Suspended | NoWindow, environment, plan.Image, ref start, out var process),
                "Start Windows AppContainer");
            try
            {
                Check(OpenProcessToken(process.Process, 0x0008, out var token), "Open sandbox token");
                try
                {
                    Check(GetTokenInformation(token, AppContainerTokenInformation, out var isolated, sizeof(int), out _), "Verify sandbox token");
                    if (isolated != 1)
                        throw new InvalidOperationException("Windows did not create an AppContainer token. Launch blocked.");
                }
                finally { CloseHandle(token); }
                var result = Process.GetProcessById(process.Id);
                // Keep a process handle while it is still suspended so fast exits retain their status.
                _ = result.SafeHandle;
                if (ResumeThread(process.Thread) == uint.MaxValue)
                {
                    result.Dispose();
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not resume the isolated process.");
                }
                return result;
            }
            catch
            {
                TerminateProcess(process.Process, 1);
                throw;
            }
            finally
            {
                CloseHandle(process.Thread);
                CloseHandle(process.Process);
            }
        }
        finally
        {
            if (initialized)
                DeleteProcThreadAttributeList(buffer);
            Marshal.FreeHGlobal(environment);
            Marshal.FreeHGlobal(buffer);
            Marshal.FreeHGlobal(caps);
            Marshal.FreeHGlobal(network);
            if (networkSid != IntPtr.Zero)
                LocalFree(networkSid);
        }
    }

    private static string Quote(string argument)
    {
        var result = new StringBuilder("\"");
        var slash = 0;
        foreach (var part in argument)
        {
            if (part == '\\')
            {
                slash++;
                continue;
            }
            result.Append('\\', part == '"' ? slash * 2 + 1 : slash).Append(part);
            slash = 0;
        }
        return result.Append('\\', slash * 2).Append('"').ToString();
    }

    private static void Check(bool success, string operation)
    {
        if (!success)
        {
            var code = Marshal.GetLastWin32Error();
            throw new Win32Exception(code, $"{operation}: {new Win32Exception(code).Message}");
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SidAndAttributes { public IntPtr Sid; public uint Attributes; }
    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityCapabilities { public IntPtr Sid, Capabilities; public uint Count, Reserved; }
    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfo
    {
        public int Size;
        public IntPtr Reserved, Desktop, Title;
        public int X, Y, XSize, YSize, XCountChars, YCountChars, FillAttribute, Flags;
        public short ShowWindow, ReservedSize;
        public IntPtr Reserved2, StdInput, StdOutput, StdError;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfoEx { public StartupInfo Info; public IntPtr Attributes; }
    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation { public IntPtr Process, Thread; public int Id, ThreadId; }

    [DllImport("userenv.dll", CharSet = CharSet.Unicode)]
    private static extern int CreateAppContainerProfile(string name, string display, string description, IntPtr capabilities, uint count, out IntPtr sid);
    [DllImport("userenv.dll", CharSet = CharSet.Unicode)]
    private static extern int DeriveAppContainerSidFromAppContainerName(string name, out IntPtr sid);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern IntPtr FreeSid(IntPtr sid);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool ConvertStringSidToSid(string sidText, out IntPtr sid);
    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool InitializeProcThreadAttributeList(IntPtr list, int count, int flags, ref IntPtr size);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool UpdateProcThreadAttribute(IntPtr list, int flags, IntPtr attribute, IntPtr value, IntPtr size, IntPtr previous, IntPtr returnedSize);
    [DllImport("kernel32.dll")]
    private static extern void DeleteProcThreadAttributeList(IntPtr list);
    [DllImport("kernel32.dll", EntryPoint = "CreateProcessW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcess(string application, StringBuilder arguments, IntPtr processSecurity, IntPtr threadSecurity,
        bool inherit, uint flags, IntPtr environment, string directory, ref StartupInfoEx startup, out ProcessInformation process);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr process, int access, out IntPtr token);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(IntPtr token, int type, out int value, int length, out int returned);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint ResumeThread(IntPtr thread);
    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);
    [DllImport("kernel32.dll")]
    private static extern bool TerminateProcess(IntPtr process, uint exitCode);
}
