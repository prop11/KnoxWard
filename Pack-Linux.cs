#:property PublishAot=false
// Builds dist/KnoxWard-Linux-x64.tar.gz on any system: dotnet run Pack-Linux.cs
// The in-game jars come from Guard/build.ps1, which Pack-Windows.ps1 runs.
using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;

var project = Directory.GetCurrentDirectory();
var guard = Path.Combine(project, "dist", "KnoxWard", "libs", "guard");
if (!File.Exists(Path.Combine(guard, "KnoxWardGuard.jar")))
    throw new FileNotFoundException("Run Pack-Windows.ps1 first. It builds the part that runs inside the game.");
var build = Path.Combine(project, "dist", "linux");
if (Directory.Exists(build))
    Directory.Delete(build, true);
var publish = Process.Start("dotnet", ["publish", Path.Combine(project, "App", "App.csproj"), "-c", "Release", "-r", "linux-x64", "--self-contained", "true",
    "-p:PublishSingleFile=true", "-p:IncludeNativeLibrariesForSelfExtract=true", "-p:EnableCompressionInSingleFile=true", "-p:DebugType=none", "-o", build, "-v:q"]);
publish.WaitForExit();
if (publish.ExitCode != 0)
    return 1;

var output = Path.Combine(project, "dist", "KnoxWard-Linux-x64.tar.gz");
using (var archive = new TarWriter(new GZipStream(File.Create(output), CompressionLevel.Optimal)))
{
    // Windows has no permission to run a file, so it is set here
    Add("KnoxWard", Path.Combine(build, "KnoxWard"), run: true);
    foreach (var jar in Directory.GetFiles(guard, "*.jar"))
        Add("guard/" + Path.GetFileName(jar), jar);
    Add("README.md", Path.Combine(project, "README.md"));
    Add("Licenses.txt", Path.Combine(project, "App", "Licenses.txt"));

    void Add(string name, string source, bool run = false)
    {
        using var content = File.OpenRead(source);
        archive.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "KnoxWard/" + name)
        {
            DataStream = content,
            Mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead
                | (run ? UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute : 0)
        });
    }
}
Console.WriteLine($"{output}  {new FileInfo(output).Length:N0} bytes: {string.Join(", ", Directory.GetFiles(build).Select(Path.GetFileName))}");
return 0;
