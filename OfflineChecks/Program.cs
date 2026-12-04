using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text;
using PzMods;

if (args is ["probe", var privateFile, var hostFile, var readOnlyFile, var targetPort])
{
    var hostReadable = false;
    var gameWritable = false;
    var network = false;
    try { hostReadable = File.ReadAllText(hostFile).Length > 0; }
    catch (UnauthorizedAccessException) { }
    catch (IOException) { }
    try { File.WriteAllText(readOnlyFile, "unexpected"); gameWritable = true; }
    catch (UnauthorizedAccessException) { }
    catch (IOException) { }
    try
    {
        using var client = new TcpClient();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        await client.ConnectAsync(IPAddress.Loopback, int.Parse(targetPort), timeout.Token);
        network = true;
    }
    catch (SocketException) { }
    catch (OperationCanceledException) { }
    File.WriteAllText(privateFile, $"privateWrite=true;hostRead={hostReadable};imageWrite={gameWritable};loopback={network}");
    return 0;
}

var root = Path.Combine(Path.GetTempPath(), "knoxward-check-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
try
{
    if (args is ["--sandbox-probe"])
    {
        var image = Directory.CreateDirectory(Path.Combine(root, "image")).FullName;
        var code = Directory.CreateDirectory(Path.Combine(root, "code")).FullName;
        var gameData = Directory.CreateDirectory(Path.Combine(root, "private")).FullName;
        var host = Directory.CreateDirectory(Path.Combine(root, "host")).FullName;
        var result = Path.Combine(gameData, "result.txt");
        var protectedFile = Path.Combine(host, "secret.txt");
        var protectedImage = Path.Combine(image, "image.txt");
        File.WriteAllText(protectedFile, "offline test data");
        File.WriteAllText(protectedImage, "read-only image data");
        var source = Environment.ProcessPath ?? throw new InvalidOperationException("No test executable path.");
        foreach (var file in Directory.EnumerateFiles(Path.GetDirectoryName(source)!))
            File.Copy(file, Path.Combine(image, Path.GetFileName(file)));
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        var port = ((IPEndPoint)server.LocalEndpoint).Port;
        var probePlan = new LaunchPlan("unused", image, gameData, code, Path.Combine(image, Path.GetFileName(source)),
            ["probe", result, protectedFile, protectedImage, port.ToString()], false, Guid.NewGuid().ToString("N"));
        using var process = Sandbox.Start(probePlan);
        Require(process.WaitForExit(20_000), "Sandbox probe timed out.");
        Require(process.ExitCode == 0, $"Sandbox probe exited with {process.ExitCode}.");
        var evidence = File.ReadAllText(result);
        Require(evidence == "privateWrite=true;hostRead=False;imageWrite=False;loopback=False", evidence);
        Console.WriteLine($"PASS Windows AppContainer: {evidence}");
        return 0;
    }

    if (args is ["--installed-preflight" or "--clamav", var bundle])
    {
        var liveScanner = new ClamAv(Path.Combine(root, "clamav"), bundle);
        await liveScanner.Prepare(Console.WriteLine);
        var samples = Directory.CreateDirectory(Path.Combine(root, "scan-sample")).FullName;
        File.WriteAllText(Path.Combine(samples, "note.txt"), "KnoxWard clean fixture.");
        using (var cancel = new CancellationTokenSource())
        {
            var active = liveScanner.Scan(samples, cancel.Token);
            await Task.Delay(400);
            Require(!active.IsCompleted, "The antivirus process finished before the cancellation test.");
            cancel.Cancel();
            await ExpectAsync<OperationCanceledException>(() => active);
        }
        Console.WriteLine(await liveScanner.Scan(samples));
        Console.WriteLine("PASS bundled install, signature setup, active scanner cancellation and clean file scan after resuming");
        if (args[0] == "--clamav")
            return 0;
        var installed = Discovery.Find();
        var selected = installed.Mods.Where(mod => mod.WorkshopId is Discovery.BuddyItem or "3827957976").ToArray();
        Require(installed.Game is not null && selected.Length == 2, "Expected installed game, ZombieBuddy and Project Real Limbs.");
        var test = new Library(root, liveScanner);
        test.Import(new(installed.Game, selected));
        var testProfile = test.State.Profiles[0];
        foreach (var entry in test.State.Entries.Values)
        {
            var scanned = await test.Refresh(entry, Console.WriteLine);
            Require(scanned.Decision == VersionDecision.Pending, "Real Java package was not held for review.");
            Console.WriteLine($"{entry.Mod.Name}: {scanned.Findings.Length} access categories");
            test.Decide(entry, scanned, approve: true);
            testProfile.Enabled[entry.Mod.Key] = null;
        }
        var verified = await test.Verify(testProfile, Console.WriteLine);
        var launch = GameLaunch.Prepare(test, testProfile, verified);
        Require(launch.Arguments.Any(arg => arg.StartsWith("-javaagent:", StringComparison.Ordinal)), "ZombieBuddy agent missing.");
        Require(File.ReadAllText(Path.Combine(launch.Cache, "mods", "default.txt")).Contains("RealLimbs", StringComparison.Ordinal), "Real Limbs missing.");
        Console.WriteLine($"PASS installed game and {installed.Mods.Count} detected mods; real ZombieBuddy and Real Limbs staged offline");
        return 0;
    }

    var antivirus = new FixtureAntivirus();
    var library = new Library(Path.Combine(root, "manager"), antivirus);
    var home = Path.Combine(root, "Zomboid");
    var steam = Path.Combine(root, "Steam");
    var workshop = Path.Combine(steam, "steamapps", "workshop", "content", "108600");
    var apps = Path.Combine(steam, "steamapps");
    var game = Path.Combine(apps, "common", "ProjectZomboid");
    Directory.CreateDirectory(game);
    File.WriteAllText(Path.Combine(game, "ProjectZomboid64.json"), "{}");
    Directory.CreateDirectory(Path.Combine(game, "jre64", "bin"));
    File.WriteAllText(Path.Combine(game, "jre64", "bin", "javaw.exe"), "fixture only");
    using (var gameJar = ZipFile.Open(Path.Combine(game, "projectzomboid.jar"), ZipArchiveMode.Create))
        gameJar.CreateEntry("stock.txt");
    File.WriteAllText(Path.Combine(apps, "appmanifest_108600.acf"), "\"installdir\" \"ProjectZomboid\"");
    var buddy = CreateMod(Path.Combine(workshop, "3619862853", "mods", "ZombieBuddy"), "ZombieBuddy", "javaJarFile=../libs/ZombieBuddy.jar\n");
    Directory.CreateDirectory(Path.Combine(buddy, "libs"));
    WriteJar(Path.Combine(buddy, "libs", "ZombieBuddy.jar"), "first", "Premain-Class: demo.Agent\r\nImplementation-Version: 2.3.4\r\n");
    using (var archive = ZipFile.Open(Path.Combine(buddy, "libs", "ZombieBuddy.jar"), ZipArchiveMode.Update))
    using (var signing = archive.GetEntry("META-INF/MANIFEST.MF")!.Open())
    {
        signing.Position = signing.Length;
        signing.Write(Encoding.ASCII.GetBytes(new string('s', 1_100_000)));
    }
    var mod = CreateMod(Path.Combine(workshop, "1234", "mods", "Example"), "Example", "require=\\ZombieBuddy,\\LibraryMod\njavaJarFile=Example.jar\n");
    var modJar = Path.Combine(mod, "42", "Example.jar");
    WriteJar(modJar, "first", "", "java/nio/file/Files");
    var found = Discovery.Find(home: home, libraries: [steam]);
    Require(found.Game == game && found.Mods.Count == 2, "Automatic game and mod discovery failed.");
    library.Import(found);
    var profile = library.State.Profiles[0];
    var example = library.State.Entries["steam:1234:Example"];
    profile.Enabled.Add(example.Mod.Key, null);
    Expect<MissingDependencyException>(() => library.Resolve(profile));
    var local = CreateMod(Path.Combine(home, "mods", "LibraryMod"), "LibraryMod", "");
    library.Import(Discovery.Find(home: home, libraries: [steam]));
    Require(library.Resolve(profile).Last() == example, "The dependent mod must follow its dependencies.");
    Require(library.NeedsScan(example), "A mod that was never checked skipped its scan.");
    var first = await library.Refresh(example, _ => { });
    Require(!library.NeedsScan(example), "A checked mod would be scanned again.");
    Require(first.Decision == VersionDecision.Pending && first.Findings.Any(finding => finding.Access == "Files"), "First install did not request review.");
    library.Decide(example, first, approve: true);
    await library.Refresh(example, _ => { });
    Require(antivirus.Scans == 1, "Unchanged content was scanned more than once.");
    WriteJar(modJar, "update", "", "java/net/Socket");
    var update = await library.Refresh(example, _ => { });
    Require(update.Decision == VersionDecision.Pending && update.Digest != first.Digest && update.Findings.Any(finding => finding.Access == "Network"), "Update inherited approval or lost access evidence.");
    library.Decide(example, update, approve: false);
    var runtime = library.State.Entries["steam:3619862853:ZombieBuddy"];
    var runtimeVersion = await library.Refresh(runtime, _ => { });
    library.Decide(runtime, runtimeVersion, approve: true);
    await ExpectAsync<InvalidDataException>(() => library.Verify(profile, _ => { }));
    profile.Enabled[example.Mod.Key] = first.Digest;
    var launchable = await library.Verify(profile, _ => { });
    Require(launchable.Last().Digest == first.Digest, "Rollback did not use the approved copy.");
    var plan = GameLaunch.Prepare(library, profile, launchable);
    Require(plan.Arguments.Any(argument => argument.StartsWith("-javaagent:", StringComparison.Ordinal)) && !plan.Internet,
        "Launch preparation missed the verified runtime or had Internet enabled by default.");
    Require(File.ReadAllText(Path.Combine(plan.Cache, "mods", "default.txt")).Contains("mod = Example,", StringComparison.Ordinal), "The Build 42 mod list is missing a mod.");
    Require(File.Exists(Path.Combine(plan.Cache, "mods", "reset-mods-42_00.txt")), "Build 42 reset marker was not created.");
    var itemMods = Path.Combine(plan.Cache, "Workshop", "1234", "Contents", "mods");
    Require(Directory.EnumerateFiles(itemMods, "Example.jar", SearchOption.AllDirectories).Count() == 1, "Verified mod not staged.");
    GameLaunch.StageGame(plan, _ => { });
    Require(File.Exists(plan.Executable), "Private copy of the fixture game was not prepared.");
    Require(Directory.Exists(Path.Combine(itemMods, "Example")), "The staged mod lost its folder name.");
    Require(plan.Arguments.Contains("zombie.gameStates.MainScreenState"), "A profile without PZO must use the game's main class.");

    File.WriteAllText(Path.Combine(game, "ProjectZomboid64.json"),
        """{"vmArgs":["-Xmx9g","-XX:+UseShenandoahGC","-XX:OnError=calc","-agentlib:zbNative","-XX:ErrorFile=x.log","-Dpath=1"]}""");
    WriteJar(Path.Combine(game, "PZOptimEngine.jar"), "engine", "Premain-Class: com.pzoptimizer.PZOptimAgent\r\n");
    CreateMod(Path.Combine(workshop, "3787481250", "mods", "MPOptimiser"), "MPOptimizer", "");
    library.Import(Discovery.Find(home: home, libraries: [steam]));
    var optimised = new Profile();
    optimised.Enabled["steam:3787481250:MPOptimizer"] = null;
    var engine = library.Resolve(optimised).Single(entry => entry.Mod.Kind == ModKind.Agent);
    await library.Refresh(library.State.Entries["steam:3787481250:MPOptimizer"], _ => { });
    await ExpectAsync<InvalidDataException>(() => library.Verify(optimised, _ => { }));
    library.Decide(engine, engine.Current!, approve: true);
    var tuned = GameLaunch.Prepare(library, optimised, await library.Verify(optimised, _ => { })).Arguments;
    var entryPoint = tuned.ToList().IndexOf("com.pzoptimizer.PZOEntrypoint");
    Require(entryPoint > 0 && tuned[entryPoint - 1].Split(';')[0].EndsWith("PZOptimEngine.jar", StringComparison.Ordinal)
        && !tuned.Any(argument => argument.StartsWith("-javaagent:", StringComparison.Ordinal)), "PZO was not started from its own entry point.");
    Require(tuned.Contains("-Xmx9g") && tuned.Contains("-XX:+UseShenandoahGC") && tuned.Contains("-Dpzo.managed=true")
        && !tuned.Any(argument => argument.Contains("OnError") || argument.Contains("ErrorFile") || argument.StartsWith("-agentlib")),
        "The game's JVM settings were not carried over safely.");

    antivirus.Block = true;
    WriteJar(modJar, "bad update", "");
    await ExpectAsync<InvalidDataException>(() => library.Refresh(example, _ => { }));
    Require(example.Current is null && example.Issue is not null, "Blocked update was exposed as approved.");
    Require(!library.NeedsScan(example) && library.NeedsScan(example, retry: true), "A failed scan must be retried only on request.");
    Require((await library.Verify(profile, _ => { })).Last().Digest == first.Digest, "A blocked update broke the verified rollback.");
    profile.Enabled[example.Mod.Key] = null;
    var overrideDigest = library.SourceDigest(example);
    var scanCount = antivirus.Scans;
    var unscanned = await library.AllowWithoutScan(example, overrideDigest, _ => { });
    Require(unscanned.AntivirusSkipped && unscanned.Decision == VersionDecision.Approved && antivirus.Scans == scanCount,
        "Explicit bypass ran antivirus or was not recorded.");
    Require((await library.Verify(profile, _ => { }, allowNewScans: false)).Last().Digest == overrideDigest,
        "Cannot use a confirmed bypass while paused.");
    WriteJar(modJar, "new bytes after warning", "");
    await ExpectAsync<IOException>(() => library.AllowWithoutScan(example, overrideDigest, _ => { }));
    await ExpectAsync<ScanPausedException>(() => library.Verify(profile, _ => { }, allowNewScans: false));
    using (var cancel = new CancellationTokenSource())
    {
        antivirus.Block = false;
        antivirus.Wait = true;
        var active = library.Refresh(example, _ => { }, cancel.Token);
        cancel.Cancel();
        await ExpectAsync<OperationCanceledException>(() => active);
        Require(example.Current is null, "An interrupted scan was recorded as complete.");
        antivirus.Wait = false;
    }
    Require((await library.Refresh(example, _ => { })).Decision == VersionDecision.Pending, "Resuming inherited a previous version's exception.");
    Console.WriteLine("PASS discovery, dependencies, approvals, rollback, pause, resume, digest-scoped bypass and offline launch preparation");
    return 0;
}
finally { Directory.Delete(root, true); }

static void Require(bool value, string detail)
{
    if (!value)
        throw new InvalidOperationException(detail);
}

static void Expect<T>(Action action) where T : Exception
{
    try { action(); }
    catch (T) { return; }
    throw new InvalidOperationException($"Expected {typeof(T).Name}.");
}

static async Task ExpectAsync<T>(Func<Task> action) where T : Exception
{
    try { await action(); }
    catch (T) { return; }
    throw new InvalidOperationException($"Expected {typeof(T).Name}.");
}

static string CreateMod(string folder, string id, string info)
{
    Directory.CreateDirectory(Path.Combine(folder, "42"));
    File.WriteAllText(Path.Combine(folder, "42", "mod.info"), $"name={id}\nid={id}\n{info}");
    return folder;
}

static void WriteJar(string path, string version, string headers, string? java = null)
{
    File.Delete(path);
    using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
    using (var manifest = new StreamWriter(zip.CreateEntry("META-INF/MANIFEST.MF").Open()))
        manifest.Write($"Manifest-Version: 1.0\r\n{headers}\r\n");
    using (var marker = new StreamWriter(zip.CreateEntry("version.txt").Open()))
        marker.Write(version);
    if (java is not null)
    {
        var bytes = Encoding.ASCII.GetBytes(java);
        using var code = zip.CreateEntry("sample.dat").Open();
        code.Write([0xCA, 0xFE, 0xBA, 0xBE, 0, 0, 0, 61, 0, 2, 1, 0, (byte)bytes.Length]);
        code.Write(bytes);
    }
}

sealed class FixtureAntivirus : IAntivirus
{
    public string Name => "Fixture";
    public int Scans { get; private set; }
    public bool Block { get; set; }
    public bool Wait { get; set; }

    public async Task<string> Scan(string directory, CancellationToken cancellationToken = default)
    {
        Scans++;
        if (Wait)
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        return Block ? throw new InvalidDataException("Fixture antivirus blocked the package.") : "Fixture scan complete.";
    }
}
