# KnoxWard

Windows desktop mod manager for Project Zomboid Build 42. To package it from this repository, run `Pack-Windows.ps1` on Windows with the .NET 10 SDK, JDK 25 or newer and Project Zomboid installed. Extract the resulting ZIP and open `KnoxWard.cmd`. The package has no exe of its own: Microsoft's signed .NET runtime is included and starts `KnoxWard.dll`. It also includes the official portable ClamAV release under `third-party/ClamAV`.

## Manage a profile

1. Open **Library** to see items KnoxWard found across Steam libraries and local mod folders. New mods are scanned when KnoxWard opens and when you press **Scan for new mods**. Enabled mods are checked for changes before launch.
2. Open **Import mods** to add items to the active profile. Search before using **Select all** to select only the visible results. **Import JAR** accepts standalone Java agents and libraries.
   In **Library**, **Enable all** and **Disable all** apply to the mods in the list, so pick **Java** or **Lua** or search first to narrow them down. **Enable all** leaves out second copies of a mod and mods with a missing dependency.
   A mod with a missing dependency can't be enabled. It's marked **Missing dependency** and listed under **Needs review**.
3. Use **Resolve dependencies** to add available dependencies. If ZombieBuddy is missing, the button offers its exact Steam Workshop item. Subscribe in Steam, then press **Scan for new mods** when the download finishes. For other missing dependencies, it opens a Workshop search for the mod ID.
4. Press **Play**. Steam has to be running. The first time a Java mod would load, KnoxWard shows what it can do and where, and you choose **Allow** or **Don't load**. The game starts without the mods you turn down and without anything that needs them. An updated Java mod asks again.
5. **Use previous allowed version** pins an older copy to the profile.

Saves belong to each profile, so the normal game's saves don't show up here.

## In the game

KnoxWard adds its own entry to the main menu and the pause menu. It lists the Java mods in the game, the last thing each one used and a log of the files, network addresses, programs and native code it touched. The full log is `knoxward/access.log` in the profile's game folder.

**Emergency stop** cuts a mod off from all of those at once, and KnoxWard won't load it next time. Its code stays in memory until the game restarts.

A mod can merge code into the game's own classes. What that code does counts as the game in the log, and an emergency stop doesn't block it.

## Game settings

Each launch brings in the settings of the normal game: graphics, display, sound, key bindings, controllers, mod options, sandbox presets and PZO's settings. A setting changed inside a profile stays until the same settings file changes in the normal game. Nothing is copied back, and saves, saved servers and other mods' files are not copied.

## Project Zomboid Optimiser

**Install PZO** appears in the sidebar when PZO is missing. It runs the setup from the latest PZO release, which also sets PZO up for the normal game, and opens the Workshop page if you are not subscribed.

Enable the Project Zomboid Optimiser mod in a profile and KnoxWard adds its Java engine (`PZOptimEngine.jar` in the game folder) when PZO is installed. Review the engine once per version, like any other Java mod. The profile then starts through PZO and uses the memory and garbage collector settings from the game's `ProjectZomboid64.json`. PZO's own updater stays off here: update PZO in the normal game, then approve the new version.

## Security

- KnoxWard checks the bundled ClamAV archive against the upstream SHA-256, installs it in its private data folder, and uses FreshClam to download malware definitions. First setup needs Internet access for them.
- Mods with only Lua and game files aren't scanned or copied, which keeps setup quick with a long mod list. A mod that contains any Java, program or script file is always checked. **Settings** can turn scanning on for every mod.
- **Cancel scan** stops the running scan and keeps finished results. The rest are scanned next time. **Pause scans** stops the running scan and the queue. **Resume scans** carries on and keeps finished results. **Allow without antivirus** skips the scan for one exact version, after a warning.
- Reading a mod's classes finds file access, networking, other programs, native code, environment variables and changes to game code, with the paths and addresses written into it. What a mod works out while running can't be found this way.
- ZombieBuddy gets the list of allowed Java files and refuses every other one, including mods a server adds.
- An allowed mod is not limited to what the report lists.

### Strict sandbox

A profile can use a Windows AppContainer instead (**Settings**). The game then runs from a private copy that can't reach your other files, with networking off by default. Steam and multiplayer don't work in it. The first launch copies the game and can take several minutes.

KnoxWard's data is in `%LOCALAPPDATA%\KnoxWard`.

## Build and test

```powershell
./Pack-Windows.ps1
dotnet run --project OfflineChecks/OfflineChecks.csproj
dotnet run --project OfflineChecks/OfflineChecks.csproj -- --clamav dist/third-party/ClamAV
dotnet publish OfflineChecks/OfflineChecks.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o dist/offline-checks
dist/offline-checks/OfflineChecks.exe --sandbox-probe
```

The checks build launch plans without starting Project Zomboid. The optional sandbox probe starts only the benign test executable. `dotnet KnoxWard.dll --offline-smoke` uses placeholder entries, and the fixture disables game launching. Set `KNOXWARD_UI_CAPTURE` to a PNG path to check bulk selection, save the window image, and close.
