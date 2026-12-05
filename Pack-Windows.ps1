$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

$project = $PSScriptRoot
$dist = Join-Path $project 'dist'
$app = Join-Path $dist 'KnoxWard'
# Players only see the launcher and the text files at the top
$libs = Join-Path $app 'libs'
if (Test-Path -LiteralPath $app) { Remove-Item -LiteralPath $app -Recurse -Force }
& dotnet publish (Join-Path $project 'App\App.csproj') -c Release -r win-x64 --self-contained false `
    -p:DebugType=none -o $libs -v:q
if ($LASTEXITCODE -ne 0) { throw 'Windows publish failed.' }
& (Join-Path $project 'Guard\build.ps1') -Output (Join-Path $libs 'guard')

# An unsigned KnoxWard.exe gets flagged by antivirus, so Microsoft's signed dotnet.exe starts KnoxWard.dll instead
$dotnet = Split-Path (Get-Command dotnet).Source
Get-ChildItem -LiteralPath $libs -Filter '*.pdb' | Remove-Item
$runtime = Join-Path $libs 'runtime'
$runtimeVersion = Get-ChildItem -LiteralPath (Join-Path $dotnet 'shared\Microsoft.NETCore.App') -Directory |
    Where-Object { $_.Name -match '^10\.0\.\d+$' -and (Test-Path (Join-Path $dotnet "host/fxr/$($_.Name)")) } |
    Sort-Object { [version]$_.Name } | Select-Object -Last 1 -ExpandProperty Name
if (-not $runtimeVersion) { throw 'The .NET 10 Runtime is not installed.' }
foreach ($part in "host/fxr/$runtimeVersion", "shared\Microsoft.NETCore.App\$runtimeVersion") {
    $target = Join-Path $runtime $part
    New-Item -ItemType Directory -Force -Path (Split-Path $target) | Out-Null
    Copy-Item -LiteralPath (Join-Path $dotnet $part) -Destination $target -Recurse
}
foreach ($file in 'dotnet.exe', 'LICENSE.txt', 'ThirdPartyNotices.txt') {
    Copy-Item -LiteralPath (Join-Path $dotnet $file) -Destination $runtime
}
Get-ChildItem -LiteralPath $runtime -Recurse -Filter 'createdump.exe' | Remove-Item
foreach ($file in Get-ChildItem -LiteralPath $app -Recurse -Filter '*.exe') {
    $signature = Get-AuthenticodeSignature -LiteralPath $file.FullName
    if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Subject -notmatch 'O=Microsoft Corporation') {
        throw "Only Microsoft's signed runtime may be an exe: $($file.FullName)"
    }
}
Copy-Item -LiteralPath (Join-Path $project 'Start Manager.cmd') -Destination (Join-Path $app 'KnoxWard.cmd')

Copy-Item -LiteralPath (Join-Path $project 'README.md'), (Join-Path $project 'App\Licenses.txt') -Destination $app -Force

Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem
$output = Join-Path $dist 'KnoxWard-Windows-x64.zip'
$temporary = Join-Path $dist ('knoxward-' + [guid]::NewGuid().ToString('N') + '.zip')
try {
    $stream = [System.IO.File]::Open($temporary, [System.IO.FileMode]::CreateNew)
    try {
        $archive = [System.IO.Compression.ZipArchive]::new($stream, [System.IO.Compression.ZipArchiveMode]::Create, $true)
        try {
            $files = @(Get-ChildItem -LiteralPath $app -File -Recurse | Where-Object Extension -ne '.pdb')
            foreach ($file in $files) {
                $relative = $file.FullName.Substring($app.Length + 1).Replace('\', '/')
                [System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, $file.FullName, $relative, [System.IO.Compression.CompressionLevel]::Optimal) | Out-Null
            }
        }
        finally { $archive.Dispose() }
    }
    finally { $stream.Dispose() }
    Move-Item -LiteralPath $temporary -Destination $output -Force
    Get-Item -LiteralPath $output | Select-Object FullName, Length
}
finally {
    if (Test-Path -LiteralPath $temporary) { Remove-Item -LiteralPath $temporary -ErrorAction SilentlyContinue }
}
