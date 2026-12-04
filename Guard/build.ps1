param([string]$Game, [string]$Output = (Join-Path $PSScriptRoot 'out'))
$ErrorActionPreference = 'Stop'

# Builds the two jars that run inside the game. Needs JDK 25 or newer and an installed Project Zomboid to compile against.
$jdk = @($env:JAVA_HOME) + @(Get-ChildItem 'C:\Program Files\Java', 'C:\Program Files\Eclipse Adoptium' -Directory -ErrorAction SilentlyContinue |
    Where-Object Name -match '^jdk-(2[5-9]|[3-9]\d)' | Sort-Object Name -Descending | ForEach-Object FullName) |
    Where-Object { $_ -and (Test-Path (Join-Path $_ 'bin\javac.exe')) } | Select-Object -First 1
if (-not $jdk) { throw 'JDK 25 or newer is needed to build the in-game part.' }
if (-not $Game) {
    $steam = (Get-ItemProperty 'HKCU:\Software\Valve\Steam').SteamPath
    $folders = Get-Content (Join-Path $steam 'steamapps\libraryfolders.vdf') -Raw
    $libraries = @($steam) + @([regex]::Matches($folders, '"path"\s+"([^"]+)"') | ForEach-Object { $_.Groups[1].Value.Replace('\\', '\') })
    $Game = $libraries | ForEach-Object { Join-Path $_ 'steamapps\common\ProjectZomboid' } |
        Where-Object { Test-Path (Join-Path $_ 'projectzomboid.jar') } | Select-Object -First 1
}
if (-not $Game) { throw 'Project Zomboid was not found. Pass its folder with -Game.' }

$gameJar = Join-Path $Game 'projectzomboid.jar'
$work = Join-Path $PSScriptRoot ('obj\' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force -Path "$work\boot", "$work\agent\knoxward", $Output | Out-Null
$javac = Join-Path $jdk 'bin\javac.exe'
$jar = Join-Path $jdk 'bin\jar.exe'
& $javac --release 25 -d "$work\boot" "$PSScriptRoot\boot\knoxward\boot\Hook.java"
if ($LASTEXITCODE) { throw 'The boot jar did not compile.' }
& $javac --release 25 -cp "$work\boot;$gameJar" -d "$work\agent" (Get-ChildItem "$PSScriptRoot\agent\knoxward\*.java").FullName
if ($LASTEXITCODE) { throw 'The agent jar did not compile.' }
Copy-Item "$PSScriptRoot\agent\knoxward\menu.lua" "$work\agent\knoxward"
Set-Content "$work\manifest.txt" "Premain-Class: knoxward.Agent`r`nCan-Retransform-Classes: true`r`n" -Encoding ascii
& $jar cf (Join-Path $Output 'KnoxWardBoot.jar') -C "$work\boot" .
& $jar cfm (Join-Path $Output 'KnoxWardGuard.jar') "$work\manifest.txt" -C "$work\agent" .
if ($LASTEXITCODE) { throw 'The in-game jars could not be packed.' }
