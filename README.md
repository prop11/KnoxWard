# KnoxWard

Windows desktop mod manager for Project Zomboid Build 42. To package it from this repository, run `Pack-Windows.ps1` on Windows with the .NET 10 SDK. Extract the resulting ZIP and open `KnoxWard.cmd`. The package has no exe of its own: Microsoft's signed .NET runtime is included and starts `KnoxWard.dll`. It also includes the official portable ClamAV release under `third-party/ClamAV`.

## Manage a profile

1. Open **Library** to see items KnoxWard found across Steam libraries and local mod folders. New mods are scanned when KnoxWard opens and when you press **Scan for new mods**. Enabled mods are checked for changes before launch.
2. Open **Import mods** to add items to the active profile. Search before using **Select all** to select only the visible results. **Import JAR** accepts standalone Java agents and libraries.
3. Use **Resolve dependencies** to add available dependencies. If ZombieBuddy is missing, the button offers its exact Steam Workshop item. Subscribe in Steam, then press **Scan for new mods** when the download finishes. For other missing dependencies, it opens a Workshop search for the mod ID.
4. Select a Java mod to review and approve or deny the exact scanned version. Updates receive a new review. **Use previous approved version** pins a verified copy to the active profile if the latest revision is pending or blocked.
5. **Play in sandbox** prepares the profile and starts it only if the package checks and Windows AppContainer setup succeed. The initial private game copy takes disk space and can take several minutes. Steam Play integration is opt-in under **Installation settings**.

## Project Zomboid Optimiser

Enable the Project Zomboid Optimiser mod in a profile and KnoxWard adds its Java engine (`PZOptimEngine.jar` in the game folder) when PZO is installed. Review the engine once per version, like any other Java mod. The profile then starts through PZO and uses the memory and garbage collector settings from the game's `ProjectZomboid64.json`. Profiles keep their own PZO settings. PZO's own updater stays off here: update PZO in the normal game, then approve the new version.

## Security and launch coverage

KnoxWard checks the bundled ClamAV archive against the upstream SHA-256, installs it in its private data folder, and uses FreshClam to download malware definitions. First setup needs Internet access for the definitions. Future setup checks can update the engine from its official release and refresh the definitions. Users start from the single KnoxWard ZIP.

The scanner backend can use a system `clamscan` on Linux and macOS. The current desktop ZIP and sandbox target Windows.

Use **Pause scans** to stop the running ClamAV process and pause the queue. **Resume scans** starts outstanding work and keeps previously completed results. Select **Allow without antivirus** to bypass antivirus for a specific mod version after a warning. The exception applies only to those exact package bytes. Launch still checks package structure, runs the Java access inspection, and uses the sandbox. ZombieBuddy keeps its own approval step.

Local archive and class inspection looks for file access, networking, child process creation, native code, environment access, and direct path or host references. The review shows static evidence, which can come from a bundled library or an optional code path. A version approval lets the package run under the profile's shared permissions.

Windows AppContainer restricts the entire game process. Mods share the same permissions in a JVM. The initial policy gives read access to the private game image, writes to private profile data, and denies network by default. Outbound Internet is a separate profile setting. Direct writes to host folders and separate permissions for individual mods are outside this model. The launcher verifies the process token while it is suspended and aborts if Windows fails to apply the sandbox.

The sandbox launches Build 42 in offline mode, including when invoked through the optional Steam Play shortcut. Steam networking, multiplayer Workshop sync, ZombieBuddy early preload, and legacy class-replacement adapters are outside this build. The native library is stored in `%LOCALAPPDATA%\KnoxWard`.

## Build and test

```powershell
./Pack-Windows.ps1
dotnet run --project OfflineChecks/OfflineChecks.csproj
dotnet run --project OfflineChecks/OfflineChecks.csproj -- --clamav dist/third-party/ClamAV
dotnet publish OfflineChecks/OfflineChecks.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o dist/offline-checks
dist/offline-checks/OfflineChecks.exe --sandbox-probe
```

The checks build launch plans without starting Project Zomboid. The optional sandbox probe starts only the benign test executable. `dotnet KnoxWard.dll --offline-smoke` uses placeholder entries, and the fixture disables game launching. Set `KNOXWARD_UI_CAPTURE` to a PNG path to check bulk selection, save the window image, and close.
