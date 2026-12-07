using System.Text.Json.Nodes;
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
    if (OperatingSystem.IsWindows() && args is ["--sandbox-probe"])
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
        var verified = (await test.Verify(testProfile, Console.WriteLine)).Versions;
        var launch = GameLaunch.Prepare(test, testProfile, verified);
        Require(launch.Arguments.Any(arg => arg.StartsWith("-javaagent:", StringComparison.Ordinal)), "ZombieBuddy agent missing.");
        Require(File.ReadAllText(Path.Combine(launch.Cache, "mods", "default.txt")).Contains("RealLimbs", StringComparison.Ordinal), "Real Limbs missing.");
        Console.WriteLine($"PASS installed game and {installed.Mods.Count} detected mods; real ZombieBuddy and Real Limbs staged offline");
        return 0;
    }

    const string flagged = "ClamAV flagged this package.\nC:\\KnoxWard\\incoming-1\\files\\42\\Example.jar: ";
    Require(ScanIssue.Explain(flagged + "Heuristics.Limits.Exceeded.MaxFileSize FOUND\r\n") is var large && large.StartsWith("42/Example.jar is too big", StringComparison.Ordinal)
        && large.Contains("No virus was found", StringComparison.Ordinal), "A file too big to scan was reported as a virus.");
    Require(ScanIssue.Explain(flagged + "Win.Trojan.Agent-1 FOUND") is var virus && virus.StartsWith("ClamAV reports Win.Trojan.Agent-1 in 42/Example.jar.", StringComparison.Ordinal)
        && !virus.Contains("No virus", StringComparison.Ordinal), "A detection was not reported clearly.");

    NewVersion? Newer(string tag, string page = "https://github.com/prop11/KnoxWard/releases/tag/x") => Updates.Read($$"""{"tag_name":"{{tag}}","html_url":"{{page}}"}""", new Version(0, 9, 0, 0));
    Require(Newer("v0.10.0")?.Version == "0.10.0" && Newer("v0.9.0") is null && Newer("v0.8.5") is null && Newer("nightly") is null
        && Newer("v2.0.0", "https://example.com/") is null && Updates.Read("{}", new Version(1, 0)) is null, "Updates are not recognised correctly.");

    var asset = $$"""{"tag_name":"v1.2.0","html_url":"https://github.com/prop11/KnoxWard/releases/tag/v1.2.0","assets":[{"name":"{{Updates.Package}}","size":5,"digest":"sha256:{{new string('a', 64)}}","browser_download_url":"https://github.com/prop11/KnoxWard/releases/download/v1.2.0/x"}]}""";
    Require(Updates.Read(asset, new Version(1, 0)) is { Installable: true } && Updates.Read(asset.Replace("KnoxWard/releases/download", "Other/releases/download", StringComparison.Ordinal), new Version(1, 0)) is { Installable: false },
        "An update from anywhere but KnoxWard's releases could be installed.");

    var copyOld = Path.Combine(root, "installed");
    var copyNew = Path.Combine(root, "newer");
    foreach (var (folder, text) in new[] { (copyOld, "old"), (copyNew, "new") })
    {
        Directory.CreateDirectory(Path.Combine(folder, "libs", "guard"));
        File.WriteAllText(Path.Combine(folder, "README.md"), text);
        File.WriteAllText(Path.Combine(folder, "libs", "guard", "a.jar"), text);
    }
    File.WriteAllText(Path.Combine(copyOld, "libs", "gone.dll"), "old");
    File.WriteAllText(Path.Combine(copyOld, "my notes.txt"), "player's file");
    // README.md can't be read, so the update fails after libs was already replaced
    using (File.Open(Path.Combine(copyNew, "README.md"), FileMode.Open, FileAccess.Read, FileShare.None))
        if (OperatingSystem.IsWindows())
            Expect<IOException>(() => SelfUpdate.Replace(copyNew, copyOld));
    Require(File.ReadAllText(Path.Combine(copyOld, "README.md")) == "old" && File.ReadAllText(Path.Combine(copyOld, "libs", "guard", "a.jar")) == "old"
        && File.Exists(Path.Combine(copyOld, "libs", "gone.dll")), "A failed update did not put the old version back.");
    SelfUpdate.Replace(copyNew, copyOld);
    Require(File.ReadAllText(Path.Combine(copyOld, "README.md")) == "new" && File.ReadAllText(Path.Combine(copyOld, "libs", "guard", "a.jar")) == "new"
        && File.Exists(Path.Combine(copyOld, "my notes.txt")) && Directory.GetFileSystemEntries(copyOld, "*", SearchOption.AllDirectories).Length == 5, "An update left old files behind, or took the player's.");

    var steamList = "\"WorkshopItemsInstalled\"{ \"11\" { \"size\" \"1\" \"timeupdated\" \"100\" \"manifest\" \"7\" } \"12\" { \"size\" \"1\" \"timeupdated\" \"100\" \"manifest\" \"8\" } \"13\" { \"size\" \"1\" \"timeupdated\" \"100\" \"manifest\" \"9\" } } \"WorkshopItemDetails\" { \"14\" { \"size\" \"1\" \"timeupdated\" \"1\" \"manifest\" \"1\" } }";
    var steamSays = """{"response":{"publishedfiledetails":[{"publishedfileid":"11","time_updated":200,"hcontent_file":"70"},{"publishedfileid":"12","time_updated":200,"hcontent_file":"8"},{"publishedfileid":"13","result":9}]}}""";
    Require(WorkshopUpdates.Outdated(steamSays, WorkshopUpdates.Installed(steamList)).SequenceEqual(["11"]) && WorkshopUpdates.Installed(steamList).Count == 3, "Mod updates are not recognised correctly.");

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
    File.WriteAllText(Path.Combine(game, "jre64", "bin", OperatingSystem.IsWindows() ? "javaw.exe" : "java"), "fixture only");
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
    var linuxGame = Path.Combine(root, "LinuxGame", "projectzomboid");
    Directory.CreateDirectory(Path.Combine(linuxGame, "jre64", "bin"));
    foreach (var name in new[] { "projectzomboid.jar", Path.Combine("jre64", "bin", "java"), Path.Combine("jre64", "bin", "javaw.exe") })
        File.WriteAllText(Path.Combine(linuxGame, name), "fixture only");
    Require(Discovery.ReadGame(Path.Combine(root, "LinuxGame")) == linuxGame, "The Linux game folder, one level down, was not found.");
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
    Require(first.Decision == VersionDecision.Pending && first.Findings.Any(finding => finding.Access == "Read or write files"), "First install did not request review.");
    library.Decide(example, first, approve: true);
    await library.Refresh(example, _ => { });
    Require(antivirus.Scans == 1, "Unchanged content was scanned more than once.");
    WriteJar(modJar, "update", "", "java/net/Socket");
    var update = await library.Refresh(example, _ => { });
    Require(update.Decision == VersionDecision.Pending && update.Digest != first.Digest && update.Findings.Any(finding => finding.Access == "Use the internet"), "Update inherited approval or lost access evidence.");
    library.Decide(example, update, approve: false);
    var runtime = library.State.Entries["steam:3619862853:ZombieBuddy"];
    var runtimeVersion = await library.Refresh(runtime, _ => { });
    library.Decide(runtime, runtimeVersion, approve: true);
    var refused = await library.Verify(profile, _ => { });
    Require(refused.Versions.Count == 2 && refused.Skipped.Single() is { Refused: true, Review: null } && refused.Skipped[0].Entry == example,
        "A mod the player refused was loaded, or stopped the others.");
    var plain = library.State.Entries.Values.Single(entry => entry.Mod.ModId == "LibraryMod");
    Require(refused.Versions.Single(version => version.Mod == plain.Mod).InPlace && plain.Current is null && !library.NeedsScan(plain), "A Lua mod was scanned.");
    WriteJar(Path.Combine(local, "42", "hidden.jar"), "added later", "", "java/net/Socket");
    Require((await library.Verify(profile, _ => { })).Skipped.Any(item => item.Entry == plain && item.Review is not null), "A Lua mod that gained Java loaded without asking.");
    File.Delete(Path.Combine(local, "42", "hidden.jar"));
    library.State.SkipLuaMods = false;
    Require(!(await library.Verify(profile, _ => { })).Versions.Single(version => version.Mod.ModId == "LibraryMod").InPlace, "Scanning Lua mods could not be turned on.");
    library.State.SkipLuaMods = true;
    library.Decide(runtime, runtimeVersion, approve: false);
    profile.Enabled[example.Mod.Key] = first.Digest;
    var orphaned = await library.Verify(profile, _ => { });
    Require(orphaned.Skipped.Count == 2 && orphaned.Versions.Single().Mod.ModId == "LibraryMod", "A mod was loaded without the one it needs.");
    library.Decide(runtime, runtimeVersion, approve: true);
    profile.Enabled[example.Mod.Key] = first.Digest;
    var launchable = (await library.Verify(profile, _ => { })).Versions;
    Require(launchable.Last().Digest == first.Digest, "Rollback did not use the approved copy.");
    Directory.CreateDirectory(Path.Combine(home, "Lua"));
    File.WriteAllText(Path.Combine(home, "options.ini"), "width=2560");
    File.WriteAllText(Path.Combine(home, "Lua", "host.ini"), "private");
    var plan = GameLaunch.Prepare(library, profile, launchable, home);
    var options = Path.Combine(plan.Cache, "options.ini");
    Require(File.ReadAllText(options) == "width=2560", "The game's settings did not reach the profile.");
    var normalPresets = Path.Combine(home, "mod_storage", "hordes", "presets.txt");
    var presets = Path.Combine(plan.Cache, "mod_storage", "hordes", "presets.txt");
    Directory.CreateDirectory(Path.GetDirectoryName(normalPresets)!);
    Directory.CreateDirectory(Path.GetDirectoryName(presets)!);
    File.WriteAllText(normalPresets, "my presets");
    File.WriteAllText(presets, "empty");
    GameLaunch.Prepare(library, profile, launchable, home);
    Require(File.ReadAllText(presets) == "my presets" && File.ReadAllText(Path.Combine(library.ProfileFolder(profile), "replaced", "mod_storage", "hordes", "presets.txt")) == "empty",
        "A mod's presets did not reach the profile.");
    File.WriteAllText(normalPresets, "my newer presets");
    GameLaunch.Prepare(library, profile, launchable, home);
    Require(File.ReadAllText(presets) == "my newer presets", "Newer presets were not brought over.");
    File.WriteAllText(presets, "made here");
    File.WriteAllText(normalPresets, "changed there too");
    GameLaunch.Prepare(library, profile, launchable, home);
    Require(File.ReadAllText(presets) == "made here", "Presets made in the profile were lost.");
    Require(!File.Exists(Path.Combine(plan.Cache, "Lua", "host.ini")), "A private file was shared with the sandbox.");
    File.WriteAllText(options, "width=1920");
    GameLaunch.Prepare(library, profile, launchable, home);
    Require(File.ReadAllText(options) == "width=1920", "Settings changed inside the profile were lost.");
    File.WriteAllText(Path.Combine(home, "options.ini"), "width=3840");
    GameLaunch.Prepare(library, profile, launchable, home);
    Require(File.ReadAllText(options) == "width=3840", "Newer settings from the normal game were not picked up.");
    Require(plan.Arguments.Any(argument => argument.EndsWith("ZombieBuddy.jar=prop_prefix=pzmanager.zb,policy=deny-new", StringComparison.Ordinal)),
        "ZombieBuddy was not told to refuse Java mods that aren't allowed.");
    var rules = File.ReadAllText(Path.Combine(plan.Cache, "zombiebuddy", "mod_approvals.json"));
    Require(rules.Contains(library.JarHashes(first).Single(), StringComparison.Ordinal) && !rules.Contains(library.JarHashes(update).Single(), StringComparison.Ordinal),
        "The list of allowed Java files is wrong.");
    Require(!plan.Strict && plan.Image == game && plan.Arguments.Contains("-Dzomboid.steam=1") && !plan.Arguments.Contains("-nosteam"),
        "The game does not run normally through Steam.");
    Require(File.ReadAllText(Path.Combine(plan.Cache, "mods", "default.txt")).Contains("mod = Example,", StringComparison.Ordinal), "The Build 42 mod list is missing a mod.");
    Require(File.Exists(Path.Combine(plan.Cache, "mods", "reset-mods-42_00.txt")), "Build 42 reset marker was not created.");
    var copies = Path.Combine(plan.Cache, "Workshop");
    Require(File.Exists(Path.Combine(copies, "knoxward-1234", "Contents", "mods", "Example", "42", "Example.jar")), "The pinned version was not put in front of Steam's.");
    Require(Directory.Exists(Path.Combine(copies, "knoxward-local", "Contents", "mods", "LibraryMod")), "A local mod is missing from the profile.");
    Require(!Directory.Exists(Path.Combine(copies, "knoxward-3619862853")), "A Workshop mod Steam already provides was copied.");
    var normal = Path.Combine(home, "Saves", "Sandbox", "World");
    var inProfile = Path.Combine(plan.Cache, "Saves");
    Directory.CreateDirectory(normal);
    File.WriteAllText(Path.Combine(normal, "map.bin"), "normal");
    File.WriteAllText(Path.Combine(home, "latestSave.ini"), "World\r\nSandbox\r\n");
    Directory.CreateDirectory(Path.Combine(inProfile, "Sandbox", "Mine"));
    profile.ShareSaves = true;
    GameLaunch.Prepare(library, profile, launchable, home);
    GameLaunch.Prepare(library, profile, launchable, home);
    File.WriteAllText(Path.Combine(inProfile, "Sandbox", "World", "map.bin"), "played");
    Require(File.ReadAllText(Path.Combine(normal, "map.bin")) == "played" && !Directory.Exists(Path.Combine(inProfile, "Sandbox", "Mine"))
        && File.Exists(Path.Combine(plan.Cache, "latestSave.ini")), "The normal saves were not shared.");
    profile.Strict = true;
    ProfileSaves.Apply(library, profile, home);
    Require(!Directory.Exists(Path.Combine(inProfile, "Sandbox", "World")), "The strict sandbox could reach the normal saves.");
    profile.Strict = false;
    ProfileSaves.Apply(library, profile, home);
    profile.ShareSaves = false;
    var brought = ProfileSaves.Find(home);
    Require(ProfileSaves.Import(library, profile, brought, _ => { }, home: home) == 1 && Directory.Exists(Path.Combine(inProfile, "Sandbox", "Mine")),
        "The profile's own saves did not come back.");
    File.WriteAllText(Path.Combine(inProfile, "Sandbox", "World", "map.bin"), "separate");
    Require(ProfileSaves.Import(library, profile, brought, _ => { }, home: home) == 0 && File.ReadAllText(Path.Combine(normal, "map.bin")) == "played"
        && File.ReadAllText(Path.Combine(inProfile, "Sandbox", "World", "map.bin")) == "separate", "Copied saves were not kept separate.");
    Directory.CreateDirectory(Path.Combine(copies, "my-own-upload"));
    File.WriteAllText(Path.Combine(plan.Cache, "mods", "note.txt"), "player's file");
    profile.Strict = true;
    var strictPlan = GameLaunch.Prepare(library, profile, launchable, home);
    GameLaunch.StageGame(strictPlan, _ => { });
    Require(File.Exists(strictPlan.Executable) && strictPlan.Image != game, "Private copy of the fixture game was not prepared.");
    Require(File.Exists(Path.Combine(plan.Cache, "mods", "Example", "42", "Example.jar")) && strictPlan.Arguments.Contains("-nosteam")
        && strictPlan.Arguments[strictPlan.Arguments.ToList().IndexOf("-modfolders") + 1] == "mods", "The sandboxed game can't find its mods.");
    profile.Strict = false;
    GameLaunch.Prepare(library, profile, launchable, home);
    Require(!Directory.Exists(Path.Combine(plan.Cache, "mods", "Example")) && Directory.Exists(Path.Combine(copies, "my-own-upload"))
        && File.Exists(Path.Combine(plan.Cache, "mods", "note.txt")), "Old copies were left behind, or the player's own files were removed.");
    Require(plan.Arguments.Contains("zombie.gameStates.MainScreenState"), "A profile without PZO must use the game's main class.");

    File.WriteAllText(Path.Combine(game, "ProjectZomboid64.json"),
        """{"vmArgs":["-Xmx9g","-XX:+UseShenandoahGC","-XX:OnError=calc","-agentlib:zbNative","-XX:ErrorFile=x.log","-Dpath=1"]}""");
    WriteJar(Path.Combine(game, "PZOptimEngine.jar"), "engine", "Premain-Class: com.pzoptimizer.PZOptimAgent\r\n");
    CreateMod(Path.Combine(workshop, "3787481250", "mods", "MPOptimiser"), "MPOptimizer", "");
    library.Import(Discovery.Find(home: home, libraries: [steam]));
    File.WriteAllText(Path.Combine(home, "Lua", "pzo_config.json"), $$"""{"fast_load":true,"approved_java_mods":"{{library.JarHashes(update).Single()}}","blocked_java_mods":""}""");
    var optimised = new Profile();
    optimised.Enabled["steam:3787481250:MPOptimizer"] = null;
    var engine = library.Resolve(optimised).Single(entry => entry.Mod.Kind == ModKind.Agent);
    await library.Refresh(library.State.Entries["steam:3787481250:MPOptimizer"], _ => { });
    Require((await library.Verify(optimised, _ => { })).Skipped.Single().Review == engine.Current, "The PZO engine did not ask for permission.");
    library.Decide(engine, engine.Current!, approve: true);
    var tuned = GameLaunch.Prepare(library, optimised, (await library.Verify(optimised, _ => { })).Versions, home).Arguments;
    var entryPoint = tuned.ToList().IndexOf("com.pzoptimizer.PZOEntrypoint");
    Require(entryPoint > 0 && tuned[entryPoint - 1].Split(Path.PathSeparator)[0].EndsWith("PZOptimEngine.jar", StringComparison.Ordinal)
        && tuned.Any(argument => argument.StartsWith("-javaagent:", StringComparison.Ordinal)) != OperatingSystem.IsWindows(), "PZO was not started from its own entry point.");
    Require(tuned.Contains("-Xmx9g") && tuned.Contains("-XX:+UseShenandoahGC") && tuned.Contains("-Dpzo.managed=true")
        && !tuned.Any(argument => argument.Contains("OnError") || argument.Contains("ErrorFile") || argument.StartsWith("-agentlib")),
        "The game's JVM settings were not carried over safely.");

    var answers = JsonNode.Parse(File.ReadAllText(Path.Combine(library.ProfileFolder(optimised), "game", "Lua", "pzo_config.json")))!;
    Require(answers["approved_java_mods"]!.ToString().Contains(library.JarHashes(first).Single(), StringComparison.Ordinal)
        && answers["blocked_java_mods"]!.ToString() == library.JarHashes(update).Single() && answers["fast_load"]!.GetValue<bool>(), "PZO was not given the player's answers.");

    CreateMod(Path.Combine(home, "mods", "MPOptimiserCopy"), "MPOptimizer", "");
    CreateMod(Path.Combine(home, "mods", "Orphan"), "Orphan", "require=NotInstalled\n");
    Directory.CreateDirectory(Path.Combine(home, "mods", "Orphan", "common"));
    File.WriteAllText(Path.Combine(home, "mods", "Orphan", "common", "mod.info"), "id=Orphan\nrequire=ReplacedLongAgo\n");
    library.Import(Discovery.Find(home: home, libraries: [steam]));
    Require(library.MissingDependencies() is { Count: 1 } incomplete && incomplete.Single().Value is ["NotInstalled"], "Missing dependencies were not reported.");
    var everything = new Profile();
    var (added, leftOut) = library.EnableAll(everything, library.State.Entries.Values);
    Require(leftOut == 2 && added == library.State.Entries.Count - 2 && everything.Enabled.ContainsKey("steam:3787481250:MPOptimizer")
        && library.Resolve(everything).Count == added, "Enable all left the profile unable to launch.");
    Require(library.EnableAll(everything, library.State.Entries.Values).Added == 0, "Enable all added a mod twice.");

    Require(Discovery.Place(Path.Combine(home, "Workshop", "Upload", "Contents", "mods", "Thing"), home) == Path.Combine(Path.GetFileName(home), "Workshop", "Upload") + " > Thing"
        && Discovery.Place(Path.Combine(root, "elsewhere", "Mod"), home) == Path.Combine(root, "elsewhere", "Mod"), "A local mod's folder was not shown in a way that tells copies apart.");
    var copyKey = $"local:{Path.GetFullPath(Path.Combine(home, "mods", "MPOptimiserCopy"))}";
    Require(library.State.Entries[copyKey].Mod.Origin.Contains("MPOptimiserCopy", StringComparison.Ordinal), "A local copy's origin doesn't name its folder.");
    CreateMod(Path.Combine(home, "mods", "NeedsPzo"), "NeedsPzo", "require=\\MPOptimizer\n");
    library.Import(Discovery.Find(home: home, libraries: [steam]));
    var needsKey = $"local:{Path.GetFullPath(Path.Combine(home, "mods", "NeedsPzo"))}";
    Require(library.State.Entries[needsKey].Added is not null, "A new mod has no date for sorting.");
    var tester = new Profile();
    tester.Enabled[needsKey] = null;
    Require(library.Resolve(tester).Any(entry => entry.Mod.Key == "steam:3787481250:MPOptimizer") && library.Resolve(tester).All(entry => entry.Mod.Key != copyKey),
        "With no copy on, the Workshop copy of a dependency was not picked.");
    const string pzoKey = "steam:3787481250:MPOptimizer";
    Require(library.NeedsOffMods(tester) is { Count: 1 } needsOff && needsOff[needsKey].SequenceEqual([pzoKey]),
        "A mod that is off but needed by an enabled mod was not reported (the PZO engine must not count).");
    var leftOutRun = await library.Verify(tester, _ => { }, leaveOut: [needsKey]);
    Require(leftOutRun.Versions.Count == 0 && leftOutRun.Skipped.Count == 0, "Leaving out a mod still loaded the mod it needs.");
    var both = new Profile();
    both.Enabled[needsKey] = null;
    both.Enabled[pzoKey] = null;
    Require(library.NeedsOffMods(both).Count == 0 && library.EnabledDependents(both, pzoKey).SequenceEqual([needsKey]) && library.EnabledDependents(both, needsKey).Length == 0,
        "The mods that need an enabled mod were not found.");
    tester.Enabled[copyKey] = null;
    Require(library.Resolve(tester).Any(entry => entry.Mod.Key == copyKey), "The local copy the player turned on was not used.");
    tester.Enabled["steam:3787481250:MPOptimizer"] = null;
    try
    {
        library.Resolve(tester);
        Require(false, "Two copies of a dependency were both accepted.");
    }
    catch (InvalidDataException error)
    {
        Require(error.Message.Contains("MPOptimiserCopy", StringComparison.Ordinal) && error.Message.Contains("#3787481250", StringComparison.Ordinal),
            "The two-copies message doesn't say which copies: " + error.Message);
    }
    library.State.Profiles.Add(tester);
    library.Remove([library.State.Entries[copyKey]]);
    library.State.Profiles.Remove(tester);
    library.Import(Discovery.Find(home: home, libraries: [steam]));
    Require(!library.State.Entries.ContainsKey(copyKey) && !tester.Enabled.ContainsKey(copyKey), "A removed mod came back, or stayed in a profile.");
    Require(library.Restore() == 1, "Removed mods could not be restored.");
    library.Import(Discovery.Find(home: home, libraries: [steam]));
    Require(library.State.Entries.ContainsKey(copyKey), "A restored mod didn't come back.");
    Directory.Delete(Path.Combine(home, "mods", "NeedsPzo"), true);
    library.Import(Discovery.Find(home: home, libraries: [steam]));
    library.Remove([library.State.Entries[needsKey]]);
    Require(!library.State.Entries.ContainsKey(needsKey) && library.State.Removed.Count == 0, "A mod whose files are gone was kept out instead of forgotten.");
    foreach (var copy in new[] { "MPOptimiserCopy", "Orphan" })
        Directory.Delete(Path.Combine(home, "mods", copy), true);
    library.Import(Discovery.Find(home: home, libraries: [steam]));

    foreach (var (id, info) in new[] { ("Words", ""), ("Addon", "require=\\Vehicles\n"), ("Vehicles", "require=Toolkit\nloadModAfter=\\Early\n"), ("Early", ""), ("Town", ""),
        ("Toolkit", ""), ("First", "loadModBefore=Toolkit\n") })
        CreateMod(Path.Combine(home, "mods", "sort" + id), id, info);
    Directory.CreateDirectory(Path.Combine(home, "mods", "sortTown", "42", "media", "maps", "Town"));
    Directory.CreateDirectory(Path.Combine(home, "mods", "sortWords", "42", "media", "lua", "shared", "Translate", "FR"));
    library.Import(Discovery.Find(home: home, libraries: [steam]));
    Directory.CreateDirectory(Path.Combine(home, "mods"));
    File.WriteAllText(Path.Combine(home, "mods", "default.txt"), "VERSION = 1,\n\nmods\n{\n    mod = \\Town,\n    mod = Addon,\n    mod = NotInstalled,\n    mod = Early,\n    mod = Vehicles,\n    mod = Toolkit,\n}\n\nmaps\n{\n    map = Town,\n}\n");
    var matched = new Profile();
    matched.Enabled["steam:3787481250:MPOptimizer"] = null;
    Require(LoadOrder.UseNormalGame(library, matched, home) == (5, 1)
        && LoadOrder.Current(library, matched).Select(entry => entry.Mod.ModId).SequenceEqual(["Town", "Addon", "Early", "Vehicles", "Toolkit"]),
        "The normal game's mods and order were not taken over.");
    Require(library.Resolve(matched).Select(entry => entry.Mod.ModId).SequenceEqual(["Town", "Toolkit", "Vehicles", "Addon", "Early"]),
        "Launch dependency order changed after importing the normal game's mod list.");
    File.Delete(Path.Combine(home, "mods", "default.txt"));
    var sorting = new Profile { ShareSaves = false };
    library.EnableAll(sorting, library.State.Entries.Values.Where(entry => entry.Mod.Source.Contains("sort", StringComparison.Ordinal)));
    string Order() => string.Join(' ', LoadOrder.Current(library, sorting).Select(entry => entry.Mod.ModId));
    string Key(string id) => library.State.Entries.Values.Single(entry => entry.Mod.ModId == id).Mod.Key;
    Require(LoadOrder.Sort(library, sorting).Moved && !LoadOrder.Sort(library, sorting).Moved, "Sorting was not stable.");
    var sorted = Order().Split(' ').ToList();
    Require(sorted.IndexOf("First") < sorted.IndexOf("Toolkit") && sorted.IndexOf("Early") < sorted.IndexOf("Vehicles") && sorted.IndexOf("Toolkit") < sorted.IndexOf("Vehicles")
        && sorted.IndexOf("Town") < sorted.IndexOf("Addon") && sorted.IndexOf("Vehicles") < sorted.IndexOf("Addon") && sorted[^1] == "Words", "Autosort gave a poor order: " + Order());
    Require(LoadOrder.Move(library, sorting, Key("Town"), null) && Order().EndsWith("Words Town", StringComparison.Ordinal), "A mod could not be moved to the end.");
    Require(!LoadOrder.Move(library, sorting, Key("Addon"), Key(sorted[0])) && Order().StartsWith("Toolkit Vehicles Addon", StringComparison.Ordinal), "What a mod needs did not move with it: " + Order());
    Require(string.Join(' ', library.Resolve(sorting).Select(entry => entry.Mod.ModId)) == Order(), "Mods don't launch in their load order.");
    var ownSave = Path.Combine(library.ProfileFolder(sorting), "game", "Saves", "Sandbox", "World", "mods.txt");
    Directory.CreateDirectory(Path.GetDirectoryName(ownSave)!);
    File.WriteAllText(ownSave, "VERSION = 1,\n\nmods\n{\n    mod = Town,\n    mod = NotInKnoxWard,\n    mod = Toolkit,\n}\n\nmaps\n{\n}\n");
    GameLaunch.Prepare(library, sorting, (await library.Verify(sorting, _ => { })).Versions, home);
    Require(File.ReadAllText(ownSave).Contains("mod = Toolkit,\n    mod = NotInKnoxWard,\n    mod = Town,\n}", StringComparison.Ordinal), "The order did not reach an existing save, or changed its mods.");

    var forgotten = CreateMod(Path.Combine(home, "mods", "Forgotten"), "Forgotten", "");
    library.Import(Discovery.Find(home: home, libraries: [steam]));
    File.WriteAllText(ownSave, "VERSION = 1,\n\nmods\n{\n    mod = \\Town,\n    mod = Forgotten,\n}\n\nmaps\n{\n    map = Town,\n}\n");
    var inUse = (await library.Verify(sorting, _ => { })).Versions;
    var visible = GameLaunch.Prepare(library, sorting, inUse, home).Cache;
    GameLaunch.Prepare(library, sorting, inUse, home);
    var links = new DirectoryInfo(Path.Combine(visible, "mods")).EnumerateDirectories().Where(item => item.LinkTarget is not null).ToArray();
    Require(links.Any(item => item.LinkTarget == forgotten) && !links.Any(item => item.LinkTarget!.Contains("sort", StringComparison.Ordinal)), "A save's mod would be lost, or an unused copy replaced one in use.");
    File.WriteAllText(Path.Combine(visible, "latestSave.ini"), "World\r\nSandbox\r\n");
    var last = LoadOrder.LastSave(visible, inUse.Select(version => version.Mod))!.Value;
    Require(last.Missing.Length == inUse.Count - 1 && !last.Missing.Contains("Town"), "The save's missing mods were not found.");
    LoadOrder.AddToSave(sorting, visible, ownSave, last.Missing, inUse.Select(version => version.Mod.ModId));
    Require(LoadOrder.LastSave(visible, inUse.Select(version => version.Mod))!.Value.Missing.Length == 0 && File.ReadAllText(ownSave) is var added2
        && added2.Contains("mod = Forgotten,", StringComparison.Ordinal) && added2.EndsWith("}\n\nmaps\n{\n    map = Town,\n}\n", StringComparison.Ordinal), "Mods were not added to the save properly.");
    sorting.Strict = true;
    GameLaunch.Prepare(library, sorting, inUse, home);
    Require(!new DirectoryInfo(Path.Combine(visible, "mods")).EnumerateDirectories().Any(item => item.LinkTarget is not null) && Directory.Exists(forgotten), "The strict sandbox could reach the player's mods.");

    var blockedImport = library.State.Entries[Key("Town")];
    var deniedImport = library.State.Entries[Key("Toolkit")];
    antivirus.Block = true;
    await ExpectAsync<InvalidDataException>(() => library.Refresh(blockedImport, _ => { }));
    antivirus.Block = false;
    library.Decide(deniedImport, await library.Refresh(deniedImport, _ => { }), approve: false);
    var (importIds, _) = LoadOrder.Parse("Mods=Words;Town;Addon;Toolkit;Early;NotInstalled");
    Require(LoadOrder.UseList(library, matched, importIds) == (2, 4)
        && LoadOrder.Current(library, matched).Select(entry => entry.Mod.ModId).SequenceEqual(["Words", "Early"])
        && !matched.Enabled.ContainsKey(blockedImport.Mod.Key) && !matched.Enabled.ContainsKey(deniedImport.Mod.Key)
        && library.NeedsOffMods(matched).Count == 0,
        "A list import enabled a scan-blocked or denied mod, or a mod that requires one.");

    // Conflicts: what the game really resolves by load order, and what it doesn't
    {
        var clashRoot = Path.Combine(root, "clashes");
        var clashHome = Path.Combine(clashRoot, "Zomboid");
        var clashSteam = Path.Combine(clashRoot, "Steam");
        void Put(string mod, string relative, string text) { var path = Path.Combine(mod, "42", relative); Directory.CreateDirectory(Path.GetDirectoryName(path)!); File.WriteAllText(path, text); }
        var item = Path.Combine(clashSteam, "steamapps", "workshop", "content", "108600", "9001", "mods");
        var guns = CreateMod(Path.Combine(item, "Guns"), "Guns", "");
        var extended = CreateMod(Path.Combine(item, "GunsExtended"), "GunsExtended", "");
        var holster = CreateMod(Path.Combine(clashHome, "mods", "Holster"), "Holster", "");
        var retexture = CreateMod(Path.Combine(clashHome, "mods", "Retexture"), "Retexture", "");
        var pack = CreateMod(Path.Combine(clashHome, "mods", "BigPack"), "BigPack", "");
        var lite = CreateMod(Path.Combine(clashHome, "mods", "Lite"), "Lite", "incompatible=\\Guns\n");
        var copy = CreateMod(Path.Combine(clashHome, "mods", "SameFiles"), "SameFiles", "");
        Put(guns, "media/lua/client/Guns.lua", "GunMenu = GunMenu or {}\nfunction GunMenu.open()\nend\nlocal function helper() end\n");
        Put(guns, "media/scripts/guns.txt", "module Base\n{\n    item Pistol\n    {\n        Weight = 1,\n    }\n    model PistolModel\n    {\n    }\n}\n");
        Put(extended, "media/scripts/guns_extended.txt", "module Base\n{\n    item Pistol\n    {\n        Weight = 2,\n    }\n}\n");
        foreach (var name in new[] { "a", "b" })
        {
            Put(guns, $"media/textures/{name}.png", "original " + name);
            Put(extended, $"media/textures/{name}.png", "extended version " + name);
        }
        Put(holster, "media/lua/client/Holster.lua", "local old = GunMenu.open\nfunction GunMenu.open()\n    old()\nend\n");
        for (var i = 0; i < 10; i++)
            Put(pack, $"media/textures/tex{i}.png", $"pack {i}");
        for (var i = 0; i < 3; i++)
            Put(retexture, $"media/textures/tex{i}.png", $"better texture {i}");
        foreach (var folder in new[] { guns, copy, lite })
        {
            Put(folder, "media/lua/client/shared_helper.lua", "-- the same file in every folder\n");
            Put(folder, "media/sandbox-options.txt", "VERSION = 1,\n" + Path.GetFileName(folder));
            Put(folder, "media/registries.lua", "-- " + Path.GetFileName(folder));
            Put(folder, "media/lua/shared/Translate/EN/UI_EN.txt", "UI_EN = { " + Path.GetFileName(folder) + " }");
        }
        var clashLibrary = new Library(Path.Combine(clashRoot, "data"), new FixtureAntivirus());
        clashLibrary.Import(Discovery.Find(home: clashHome, libraries: [clashSteam]));
        var clashing = clashLibrary.State.Profiles[0];
        string Id(string key) => clashLibrary.State.Entries[key].Mod.ModId;
        string ClashKey(string id) => clashLibrary.State.Entries.Values.Single(entry => entry.Mod.ModId == id).Mod.Key;
        foreach (var id in new[] { "Holster", "Retexture", "BigPack", "Guns", "GunsExtended", "Lite", "SameFiles" })
            clashing.Enabled[ClashKey(id)] = null;
        var clashMods = LoadOrder.Current(clashLibrary, clashing).Select(entry => entry.Mod).ToArray();
        var cache = Path.Combine(clashRoot, "index");
        ModIndexes.Forget();
        Require(!ModIndexes.AllKnown(clashMods), "Mods counted as checked before they were read.");
        ModIndexes.Build(cache, clashMods, _ => { }, CancellationToken.None);
        var result = LoadOrder.Sort(clashLibrary, clashing);
        var placed = LoadOrder.Current(clashLibrary, clashing).Select(entry => entry.Mod.ModId).ToList();
        Require(result.Moved && !result.Partial && placed.IndexOf("Holster") > placed.IndexOf("Guns") && placed.IndexOf("Retexture") > placed.IndexOf("BigPack"),
            "A wrap or an add-on did not go after the mod it changes: " + string.Join(' ', placed));
        Require(result.Reasons.Any(reason => reason.Contains("builds on GunMenu.open", StringComparison.Ordinal)) && result.Reasons.Any(reason => reason.Contains("add-on", StringComparison.Ordinal)),
            "Autosort did not say why it moved mods: " + string.Join(" / ", result.Reasons));
        Require(!LoadOrder.Sort(clashLibrary, clashing).Moved, "Sorting with conflicts was not stable.");
        var clashList = result.Conflicts;
        Require(clashList.Any(conflict => conflict.Kind == ConflictKind.Incompatible && !conflict.Fixable && new[] { Id(conflict.Winner), Id(conflict.Loser) }.Order().SequenceEqual(["Guns", "Lite"])),
            "A mod's incompatible= was not shown.");
        Require(clashList.Count(conflict => conflict.Reason.Contains("same Workshop item", StringComparison.Ordinal)) == 1
            && clashList.Any(conflict => conflict.Kind == ConflictKind.Script && !conflict.Fixable && conflict.Items.SequenceEqual(["item Base.Pistol"])),
            "An original and an extended version of one mod were not flagged, or the item clash was missed.");
        Require(!clashList.Any(conflict => conflict.Items.Any(path => path.Contains("translate", StringComparison.Ordinal) || path.Contains("sandbox-options", StringComparison.Ordinal)
                || path.Contains("registries", StringComparison.Ordinal) || path.Contains("shared_helper", StringComparison.Ordinal) || path.Contains("model", StringComparison.Ordinal))),
            "Files the game reads from every mod, or identical files, were counted as conflicts.");
        Require(clashList.Where(conflict => conflict.Kind == ConflictKind.Lua).All(conflict => conflict.Decided && Id(conflict.Winner) == "Holster"), "The Lua wrap was not marked as sorted out.");
        Require(LoadOrder.Check(clashLibrary, clashing).Count == clashList.Count, "Checking the order clashList different conflicts than sorting.");
        string ClashName(string key) => clashLibrary.State.Entries[key].Mod.Name;
        Require(clashList.All(conflict => conflict.Reason.Contains(ClashName(conflict.Winner), StringComparison.Ordinal) && conflict.Reason.Contains(ClashName(conflict.Loser), StringComparison.Ordinal)),
            "A conflict doesn't say which two mods it is about: " + string.Join(" / ", clashList.Select(conflict => conflict.Reason)));

        // An updated mod is read again, and only that one
        Put(holster, "media/lua/client/Holster.lua", "local old = GunMenu.open\nfunction GunMenu.open()\n    old()\nend\nfunction GunMenu.close()\nend\n");
        File.SetLastWriteTimeUtc(Path.Combine(holster, "42", "media", "lua", "client", "Holster.lua"), DateTime.UtcNow.AddMinutes(1));
        ModIndexes.Forget();
        ModIndexes.Build(cache, clashMods, _ => { }, CancellationToken.None);
        Require(ModIndexes.Known(clashMods.Single(mod => mod.ModId == "Holster"))!.Lua.Any(definition => definition.Name == "GunMenu.close"), "A changed mod was not read again.");

        // Your own rules beat Autosort, and conflicts marked as fine count as sorted out
        var packKey = ClashKey("BigPack");
        var retextureKey = ClashKey("Retexture");
        LoadOrder.AddRule(clashLibrary, clashing, packKey, retextureKey);
        LoadOrder.Sort(clashLibrary, clashing);
        placed = LoadOrder.Current(clashLibrary, clashing).Select(entry => entry.Mod.ModId).ToList();
        Require(placed.IndexOf("BigPack") > placed.IndexOf("Retexture") && clashing.Rules.Count == 1, "Autosort undid the player's own rule: " + string.Join(' ', placed));
        LoadOrder.AddRule(clashLibrary, clashing, retextureKey, packKey);
        Require(clashing.Rules.SequenceEqual([$"{retextureKey}|{packKey}"]), "A rule the other way round was not replaced.");
        var open = LoadOrder.Check(clashLibrary, clashing).First(conflict => conflict.Kind == ConflictKind.Incompatible && conflict.Reason.Contains("says it doesn't work", StringComparison.Ordinal));
        clashing.Ignored.Add(open.Id);
        Require(LoadOrder.Check(clashLibrary, clashing).Single(conflict => conflict.Id == open.Id).Decided, "A conflict marked as fine still needs a look.");

        // Two versions from one Workshop item, checked when turning one on
        var gunsMod = clashMods.Single(mod => mod.ModId == "Guns");
        var extendedMod = clashMods.Single(mod => mod.ModId == "GunsExtended");
        Require(Conflicts.LookLikeVersions(gunsMod, extendedMod, ModIndexes.Known) && !Conflicts.LookLikeVersions(gunsMod, clashMods.Single(mod => mod.ModId == "Lite"), ModIndexes.Known),
            "Versions of one mod were not recognised when turning one on.");

        // The same mod enabled twice, once from the Workshop and once locally
        var twin = CreateMod(Path.Combine(clashHome, "mods", "GunsLocal"), "Guns", "");
        clashLibrary.Import(Discovery.Find(home: clashHome, libraries: [clashSteam]));
        clashing.Enabled[$"local:{Path.GetFullPath(twin)}"] = null;
        Require(LoadOrder.Check(clashLibrary, clashing).Any(conflict => conflict.Reason.Contains("is enabled twice", StringComparison.Ordinal)), "A mod enabled twice was not shown.");
        clashing.Enabled.Remove($"local:{Path.GetFullPath(twin)}");

        // Sharing a mod list, and taking one from a server's settings
        var exported = LoadOrder.Export(clashLibrary, clashing);
        var (listIds, listItems) = LoadOrder.Parse(exported);
        Require(listIds.SequenceEqual(LoadOrder.Current(clashLibrary, clashing).Select(entry => entry.Mod.ModId)) && listItems.SequenceEqual(["9001"]), "The exported list did not read back the same: " + exported);
        var (serverIds, serverItems) = LoadOrder.Parse("PVP=true\r\nMods=\\Lite;\\Holster;NotHere\r\nWorkshopItems=9001;123\r\nMap=Muldraugh, KY\r\n");
        Require(serverIds.SequenceEqual(["Lite", "Holster", "NotHere"]) && serverItems.SequenceEqual(["9001", "123"]), "A server's mod list was not read.");
        var imported = new Profile();
        Require(LoadOrder.UseList(clashLibrary, imported, serverIds) == (2, 1)
            && LoadOrder.Current(clashLibrary, imported).Select(entry => entry.Mod.ModId).SequenceEqual(["Lite", "Holster"]), "An imported list did not keep its order.");

        // Errors in a session, blamed on the mod in the stack trace
        var console = Path.Combine(clashRoot, "console.txt");
        File.WriteAllText(console, "LOG  : General      f:0> version=42.23.0-RC2 a394c913e1 demo=false\n"
            + string.Concat(Enumerable.Repeat("ERROR: General      f:0 at KahluaThread.flushErrorMessage      > dumping Lua stack trace\n-----------------------------------------\nSTACK TRACE\n-----------------------------------------\n"
                + "\tLua((MOD:Holster)).open(Holster.lua:3)\n\tLua(Vanilla).onTick(Tick.lua:9)\nERROR: General      f:0> Lua((MOD:Holster)).open> Exception thrown\n"
                + "\tjava.lang.RuntimeException: attempted index: x of non-table: null\n", 3))
            + "STACK TRACE\n-----------------------------------------\n\tLua(Vanilla).update(Update.lua:1)\nERROR: General      f:0> something vanilla\n");
        var errors = GameLog.Errors(console, clashMods);
        Require(errors is [{ Name: "Holster", Count: 3 } holsterErrors] && holsterErrors.Sample.StartsWith("java.lang.RuntimeException: attempted index", StringComparison.Ordinal),
            "Errors were not blamed on the right mod: " + string.Join(", ", errors));
        Require(GameBuild.FromLog(console) == "42.23.0-RC2", "The game build was not read from the log.");

        // The game build: version limits, and version folders newer than the game
        Require(GameBuild.Parse("42.23.0-RC2") == 42_023_000 && GameBuild.Parse("42.12", 999) == 42_012_999 && GameBuild.Parse("junk") is null, "Game builds were not parsed like the game does.");
        var newer = new Mod("x", "Future", "", "Future", null, ModKind.Game, [], MinBuild: "42.30");
        var older = new Mod("y", "Past", "", "Past", null, ModKind.Game, [], MaxBuild: "42.12");
        Require(GameBuild.Problem(newer, "42.23.0") is not null && GameBuild.Problem(older, "42.23.0") is not null && GameBuild.Problem(older, "42.12.5") is null
            && GameBuild.Problem(newer, null) is null, "A mod outside its game builds was not flagged.");
        var ahead = CreateMod(Path.Combine(clashHome, "mods", "Ahead"), "Ahead", "");
        Directory.CreateDirectory(Path.Combine(ahead, "42.99"));
        File.WriteAllText(Path.Combine(ahead, "42.99", "mod.info"), "name=Ahead next\nid=Ahead\nrequire=FromTheFuture\n");
        var oldOnly = Path.Combine(clashHome, "mods", "OldTimer");
        Directory.CreateDirectory(oldOnly);
        File.WriteAllText(Path.Combine(oldOnly, "mod.info"), "name=Old Timer\nid=OldTimer\n");
        Discovery.Build = "42.23.0";
        var withBuild = Discovery.Find(home: clashHome, libraries: [clashSteam]);
        var folders = Discovery.ContentFolders(ahead);
        Discovery.Build = null;
        Require(withBuild.Mods.Single(mod => mod.ModId == "Ahead").Requires.Length == 0 && folders.All(folder => !folder.EndsWith("42.99", StringComparison.Ordinal))
            && Discovery.ContentFolders(ahead).Any(folder => folder.EndsWith("42.99", StringComparison.Ordinal)), "A version folder newer than the game was used.");
        Require(withBuild.OldMods is ["Old Timer"], "A Build 41 only mod was not reported.");

        // What was saved for removed mods is cleaned up
        var stale = Path.Combine(cache, "0123456789abcdef01234567.json");
        File.WriteAllText(stale, "{}");
        ModIndexes.Prune(cache, clashMods);
        Require(!File.Exists(stale) && Directory.EnumerateFiles(cache).Any(), "Saved data for removed mods was not cleaned up, or too much was.");

        // A long list, already read: Autosort has to stay quick
        var big = new Library(Path.Combine(clashRoot, "big"), new FixtureAntivirus());
        var many = new Profile();
        var indexes = new Dictionary<string, ModIndex>();
        for (var i = 0; i < 500; i++)
        {
            var made = new Mod($"big:{i}", $"Mod {i}", Path.Combine(clashRoot, "none", i.ToString()), $"Mod{i}", (i / 5).ToString(), ModKind.Game, i % 7 == 0 && i > 0 ? [$"Mod{i - 1}"] : []);
            big.State.Entries[made.Key] = new() { Mod = made };
            many.Enabled[made.Key] = null;
            var files = new Dictionary<string, IndexedFile>();
            for (var f = 0; f < 200; f++)
                files[$"media/textures/mod{i}/file{f}.png"] = new($"x{i}-{f}", f);
            // Every tenth mod retextures part of the one before it
            if (i % 10 == 1)
                for (var f = 0; f < 80; f++)
                    files[$"media/textures/mod{i - 1}/file{f}.png"] = new($"y{i}-{f}", 1000 + f);
            indexes[made.Key] = new("", files, [new($"Shared.fn{i % 40}", $"media/lua/client/m{i}.lua", i % 3 == 0)],
                [new($"item Base.Thing{i % 60}", $"media/scripts/m{i}.txt")]);
        }
        LoadOrder.Sort(big, many, mod => indexes.GetValueOrDefault(mod.Key));
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var bigResult = LoadOrder.Sort(big, many, mod => indexes.GetValueOrDefault(mod.Key));
        clock.Stop();
        Console.WriteLine($"Autosort with 500 mods: {clock.ElapsedMilliseconds} ms, {bigResult.Conflicts.Count} conflicts");
        Require(clock.ElapsedMilliseconds < 1000, $"Autosort took {clock.ElapsedMilliseconds} ms with 500 mods.");
        Require(bigResult.Conflicts.Any(conflict => conflict.Decided && conflict.Kind == ConflictKind.Files), "The long list found no add-ons.");
    }

    // Uses the real Recycle Bin, so not on someone's own PC
    if (!OperatingSystem.IsWindows() || Environment.GetEnvironmentVariable("CI") is not null)
    {
        var doomed = new Profile { Name = "Doomed", ShareSaves = true };
        Expect<InvalidOperationException>(() => library.Delete(profile, home));
        library.State.Profiles.Add(doomed);
        library.State.SteamProfile = doomed.Id;
        ProfileSaves.Apply(library, doomed, home);
        Require(Directory.Exists(Path.Combine(library.ProfileFolder(doomed), "game", "Saves", "Sandbox", "World")), "Shared saves are missing.");
        library.Delete(doomed, home);
        Require(!Directory.Exists(library.ProfileFolder(doomed)) && library.State.Profiles.Count == 1 && library.State.SteamProfile is null
            && File.Exists(Path.Combine(normal, "map.bin")), "Deleting a profile left it behind, or took the normal game's saves.");
    }

    antivirus.Block = true;
    WriteJar(modJar, "bad update", "");
    await ExpectAsync<InvalidDataException>(() => library.Refresh(example, _ => { }));
    Require(example.Current is null && example.Issue is not null, "Blocked update was exposed as approved.");
    Require(!library.NeedsScan(example) && library.NeedsScan(example, retry: true), "A failed scan must be retried only on request.");
    var stops = Path.Combine(plan.Cache, "knoxward", "stopped.txt");
    Require(File.ReadAllText(Path.Combine(plan.Cache, "knoxward", "mods.txt")).Contains("\tExample\n", StringComparison.Ordinal), "The in-game menu was not told about a mod.");
    File.WriteAllText(stops, library.JarHashes(first).Single() + "\n");
    Require((await library.Verify(profile, _ => { })).Skipped.Single().Refused && !File.Exists(stops), "A mod stopped in the game would load again.");
    library.Decide(example, example.Revisions[first.Digest], approve: true);
    Require((await library.Verify(profile, _ => { })).Versions.Last().Digest == first.Digest, "A blocked update broke the verified rollback.");
    profile.Enabled[example.Mod.Key] = null;
    var overrideDigest = library.SourceDigest(example);
    var scanCount = antivirus.Scans;
    var unscanned = await library.AllowWithoutScan(example, overrideDigest, _ => { });
    Require(unscanned.AntivirusSkipped && unscanned.Decision == VersionDecision.Approved && antivirus.Scans == scanCount,
        "Explicit bypass ran antivirus or was not recorded.");
    Require((await library.Verify(profile, _ => { }, allowNewScans: false)).Versions.Last().Digest == overrideDigest,
        "Cannot use a confirmed bypass while paused.");
    WriteJar(modJar, "new bytes after warning", "");
    await ExpectAsync<IOException>(() => library.AllowWithoutScan(example, overrideDigest, _ => { }));
    Require((await library.Verify(profile, _ => { }, allowNewScans: false)).Skipped.Single() is { Refused: false, Review: null }, "An unscanned update was loaded while scans were paused.");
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
finally
{
    // Links first, so the test's own mods are only removed from where they really are
    foreach (var link in new DirectoryInfo(root).EnumerateDirectories("*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 })
        .Where(item => item.LinkTarget is not null).ToArray())
        link.Delete(recursive: false);
    Directory.Delete(root, true);
}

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
