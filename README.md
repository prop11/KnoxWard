# KnoxWard

Mod manager for Project Zomboid Build 42 on Windows and Linux. It shows what each Java mod can do and only loads the ones you allow.

## Set up

### 1. Install KnoxWard

Download it from [Releases](https://github.com/prop11/KnoxWard/releases) and extract it to a folder you'll keep, such as `Documents/KnoxWard`. Steam needs to find it there later.

- **Windows:** right-click `KnoxWard-Windows-x64.zip`, choose **Extract All**, then open `KnoxWard.cmd`. If Windows asks whether to run it, choose **Run**.
- **Linux and Steam Deck:** extract `KnoxWard-Linux-x64.tar.gz`, then open `KnoxWard`. Use the game's Linux version, not Proton.

There is nothing else to install. From then on you can find KnoxWard in your desktop's search bar.

### 2. Choose your saves

KnoxWard asks about saves the first time it opens:

- **Keep this profile's saves separate** copies in the saves you tick. The originals stay as they are.
- **Share saves with the normal game** uses the saves you already have.

### 3. Choose your mods

The first profile starts with the mods and load order you use in the normal game. For any other profile, press **Match normal game** in **Import mods** to do the same. To change the list, pick a mod in **Library** and press **Enable in profile** or **Disable in profile**. If you want Project Zomboid Optimiser and don't have it, press **Install PZO** in the sidebar.

### 4. Add KnoxWard to Steam

This makes Steam's **Play** button start the game with your KnoxWard mods.

1. In KnoxWard, select the profile you want to play and open **Settings**.
2. Press **Use this profile and copy Steam option**. This copies the text Steam needs.
3. In Steam, right-click **Project Zomboid** and choose **Properties**.
4. In **General**, click the **Launch Options** box, delete anything KnoxWard put there before, and paste.
5. Close the window and press **Play** in Steam.

The first time a Java mod would load, KnoxWard shows what it can do. Choose **Allow** or **Don't load**.

You can skip this step and press **Play** in KnoxWard instead. Steam has to be running.

### Updating, moving or removing KnoxWard

- **Update:** KnoxWard downloads new versions by itself and installs them when you close it. Press **Restart to update** in the sidebar to do it straight away, or turn it off in **Settings**.
- **Move:** open KnoxWard once from its new folder and repeat step 4, because Steam still has the old location.
- **Remove:** turn off **Show KnoxWard** in **Settings**, then delete its folder.
- **Go back to the normal game:** clear the **Launch Options** box in Steam.

## Manage a profile

1. Open **Library** to see items KnoxWard found across Steam libraries and local mod folders. New mods are scanned when KnoxWard opens and when you press **Find new mods**. KnoxWard first finds your mods (step 1 of 2), then virus scans the new ones (step 2 of 2), and the bar at the bottom says which step it is on. Enabled mods are checked for changes before launch.
2. Open **Import mods** to add items to the active profile. Search before using **Select all** to select only the visible results. **Import JAR** accepts standalone Java agents and libraries.
   In **Library**, **Enable all** and **Disable all** apply to the mods in the list, so pick **Java** or **Lua** or search first to narrow them down. **Enable all** leaves out second copies of a mod and mods with a missing dependency.
   A mod with a missing dependency can't be enabled. It's marked **Missing dependency** and shown under **Needs attention**.
   Each status has its own colour and icon; the **i** next to the Status heading explains them all. The library lists mods that need a look first, then the ones that are on, then the rest. The coloured chips above the list count each kind of problem, such as **2 conflicting** or **1 needs a decision**; press one to see only those mods, and press it again to see them all.
   Select a mod and its most useful action is the highlighted button, such as **Sort out conflicts** or **Find in Workshop**. Less used actions are under **More**.
3. Use **Resolve dependencies** (under **More**) to add available dependencies. If ZombieBuddy is missing, the button offers its exact Steam Workshop item. Subscribe in Steam, then press **Find new mods** when the download finishes. For other missing dependencies, it opens a Workshop search for the mod ID.
4. Press **Play**. Steam has to be running. The first time a Java mod would load, KnoxWard shows what it can do and where, and you choose **Allow** or **Don't load**. The game starts without the mods you turn down and without anything that needs them. An updated Java mod asks again.
5. **Use previous allowed version** (under **More**) pins an older copy to the profile.
6. To delete a profile, select it and press the bin icon next to its name. Its saves and settings go to the Recycle Bin, or Trash on Linux.

KnoxWard asks about saves when it first opens and when you add a profile. Keep the profile's saves separate and copy in any you want, or share saves with the normal game. To change it later, select the profile and press the gear next to its name, then **Change saves**. A profile's own saves come back when you stop sharing.

### Mod updates

**Mod updates** in the sidebar shows how many Workshop mods have a newer version, and has Steam download them. Steam shows you as playing while it does. Only Workshop item numbers are sent to Steam.

### Load order

When two mods change the same thing, the one that loads later wins. In **Load order**, drag mods to where you want them, or use Alt+Up and Alt+Down. **Autosort** first follows the rules mods set themselves. Then it looks at what your mods actually change. When two mods replace the same file or the same Lua function, the later one wins, so a patch goes after the mod it patches: one that says so in its name, replaces a big share of the other's files, or builds on Lua the other replaces. Where there's no clear answer, your order stays. After that it puts frameworks first, then maps and tiles, other mods, add-ons that change those, and translations last. **Undo** takes back the last change.

The first sort reads what your enabled mods change, which takes a few seconds with a long list. After that only updated mods are read again, and sorting is instant. KnoxWard also does this in the background after it finds your mods.

**Conflicts** lists mods that change the same things and which one wins: the ones worth a look, the ones load order can't fix, and the ones Autosort sorted out. Load order can't fix two mods that define the same item or recipe in differently named script files (the game reads those by file name), mods that say they don't work together, or two versions of one mod from the same Workshop item, such as an original and an extended edition. For those, turn one off.

Each conflict has buttons. **Keep ... winning** and **Let ... win** set a rule that Autosort always keeps, and **It's fine** moves the conflict to Sorted out. Your rules are listed in the profile's settings (the gear next to its name), where you can remove them.

When you turn on two mods from the same Workshop item that look like versions of one mod, KnoxWard asks which one to use. A mod enabled twice, for example once from the Workshop and once from your own mods folder, shows up in Conflicts too, since the game only loads one of them.

### Problems KnoxWard spots for you

- **Errors in your last session:** when the game closes, KnoxWard reads its log and shows which mods caused errors, with the first error from each, and lets you turn them off. It only opens on its own when a mod is new to that list. Mods that had errors also get a badge in the library.
- **Wrong game build:** a mod whose versionMin or versionMax doesn't fit your game build gets a "Wrong game build" badge. The game skips those mods without telling you. KnoxWard reads your build from the game's log, so it knows it after you've played once.
- **Build 41 only:** mods with only the old Build 41 layout don't show up in Build 42 at all. KnoxWard lists them when it finds your mods.

### Share a mod list

In a profile's settings, **Copy list** and **Save to file** give the profile's mods in the Mods= and WorkshopItems= form a dedicated server's settings use, so the list also works for a server. **Import from file** or **Import from clipboard** reads such a list, or a server's settings file, and gives the profile those mods in that order. It offers to open the Workshop pages of any mods you don't have yet.

Importing a mod list or matching the normal game leaves scan-blocked and denied mods off, along with mods that require them.

Zomboid saves keep their own mod list. If your last save doesn't use a mod you enabled, KnoxWard offers to add it when you press **Play**. It never takes mods out of a save.

A mod always loads after the ones it needs. Your order also applies to saves the profile already has, without changing which mods they use. Saves shared with the normal game keep their own order.

## In the game

KnoxWard adds its own entry to the main menu and the pause menu. It lists the Java mods in the game, the last thing each one used and a log of the files, network addresses, programs and native code it touched. The full log is `knoxward/access.log` in the profile's game folder.

**Emergency stop** cuts a mod off from all of those at once, and KnoxWard won't load it next time. Its code stays in memory until the game restarts.

A mod can merge code into the game's own classes. What that code does counts as the game in the log, and an emergency stop doesn't block it.

## Game settings

Each launch brings in the settings of the normal game: graphics, display, sound, key bindings, controllers, mod options, sandbox presets and PZO's settings. A setting changed inside a profile stays until the same settings file changes in the normal game. What mods saved comes along too, such as presets, outfits and character builds. If you change one of those in a profile, the profile keeps its own from then on. Nothing is copied back.

## Project Zomboid Optimiser

**Install PZO** appears in the sidebar when PZO is missing. It runs the setup from the latest PZO release, which also sets PZO up for the normal game, and opens the Workshop page if you are not subscribed.

Enable the Project Zomboid Optimiser mod in a profile and KnoxWard adds its Java engine (`PZOptimEngine.jar` in the game folder) when PZO is installed. Review the engine once per version, like any other Java mod. The profile then starts through PZO and uses the memory and garbage collector settings from the game's `ProjectZomboid64.json`. PZO's own updater stays off here: update PZO in the normal game, then approve the new version.

## Security

- KnoxWard checks the official ClamAV package against the upstream SHA-256, installs it in its private data folder, and uses FreshClam to download malware definitions. First setup needs Internet access for them.
- Mods with only Lua and game files aren't scanned or copied, which keeps setup quick with a long mod list. A mod that contains any Java, program or script file is always checked. **Settings** can turn scanning on for every mod.
- **Stop virus scan** stops the running scan and keeps finished results. The rest are scanned next time. **Pause virus scans** stops the running scan and the queue. **Resume virus scans** carries on and keeps finished results. **Allow without antivirus** skips the scan for one exact version, after a warning.
- Reading a mod's classes finds file access, networking, other programs, native code, environment variables and changes to game code, with the paths and addresses written into it. What a mod works out while running can't be found this way.
- ZombieBuddy gets the list of allowed Java files and refuses every other one, including mods a server adds.
- An allowed mod is not limited to what the report lists.

### Strict sandbox

A profile can use a Windows AppContainer instead (the gear next to the profile's name). The game then runs from a private copy that can't reach your other files, with networking off by default. Steam and multiplayer don't work in it. The first launch copies the game and can take several minutes.

KnoxWard's data is in `%LOCALAPPDATA%\KnoxWard` on Windows and `~/.local/share/KnoxWard` on Linux.

## Build and test

```powershell
./Pack-Windows.ps1
dotnet run Pack-Linux.cs
dotnet run --project OfflineChecks/OfflineChecks.csproj
dotnet run --project UiChecks/UiChecks.csproj
dotnet run --project OfflineChecks/OfflineChecks.csproj -- --clamav none
dotnet publish OfflineChecks/OfflineChecks.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o dist/offline-checks
dist/offline-checks/OfflineChecks.exe --sandbox-probe
```

The checks build launch plans without starting Project Zomboid. The optional sandbox probe starts only the benign test executable. `UiChecks` runs the window without a screen, so nothing opens. Give it a folder to save what each view looks like.

The Windows package has no exe of its own: Microsoft's signed .NET runtime is included and starts `KnoxWard.dll`. The strict sandbox is only on Windows.

`Pack-Windows.ps1` needs the .NET 10 SDK, JDK 25 or newer and Project Zomboid installed. Run it before `Pack-Linux.cs`, which reuses the part that runs inside the game. The window is the same for both systems: `App/MainWindow.axaml`.
