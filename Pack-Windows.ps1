$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

$project = $PSScriptRoot
$dist = Join-Path $project 'dist'
$app = Join-Path $dist 'KnoxWard'
$cache = Join-Path $dist 'third-party\ClamAV'
$thirdParty = Join-Path $app 'third-party\ClamAV'
New-Item -ItemType Directory -Force -Path $cache, $thirdParty | Out-Null

$release = Invoke-RestMethod 'https://api.github.com/repos/Cisco-Talos/clamav/releases/latest' -Headers @{ 'User-Agent' = 'KnoxWard' }
if ($release.tag_name -notmatch '^clamav-([0-9]+\.[0-9]+\.[0-9]+)$') { throw 'Unexpected ClamAV release tag.' }
$version = $Matches[1]
$zipName = "clamav-$version.win.x64.zip"
$sourceName = "clamav-$version.tar.gz"

function Get-OfficialClamAvAsset($name) {
    $asset = $release.assets | Where-Object name -eq $name | Select-Object -First 1
    $officialUrl = "https://github.com/Cisco-Talos/clamav/releases/download/$($release.tag_name)/$name"
    if (-not $asset -or $asset.browser_download_url -ne $officialUrl -or $asset.digest -notmatch '^sha256:[a-fA-F0-9]{64}$') {
        throw "Official ClamAV asset or checksum is missing for $name."
    }
    $file = Join-Path $cache $name
    $expected = $asset.digest.Substring(7)
    if (-not (Test-Path -LiteralPath $file) -or (Get-FileHash -LiteralPath $file).Hash -ne $expected) {
        $incoming = $file + '.part'
        & curl.exe --fail --location --show-error --silent --output $incoming $officialUrl
        if ($LASTEXITCODE -ne 0) { throw "ClamAV download failed for $name." }
        if ((Get-FileHash -LiteralPath $incoming).Hash -ne $expected -or (Get-Item -LiteralPath $incoming).Length -ne $asset.size) {
            throw "Checksum or size mismatch for $name."
        }
        Move-Item -LiteralPath $incoming -Destination $file -Force
    }
    return $asset
}

$portable = Get-OfficialClamAvAsset $zipName
$null = Get-OfficialClamAvAsset $sourceName
@{ version = $version; archive = $zipName; sha256 = $portable.digest.Substring(7); bytes = $portable.size } |
    ConvertTo-Json | Set-Content -LiteralPath (Join-Path $cache 'release.json') -Encoding ascii

& dotnet publish (Join-Path $project 'Windows\Windows.csproj') -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true -p:DebugType=none -o $app -v:q
if ($LASTEXITCODE -ne 0) { throw 'Windows publish failed.' }

foreach ($file in @($zipName, $sourceName, 'release.json')) {
    Copy-Item -LiteralPath (Join-Path $cache $file) -Destination $thirdParty -Force
}
@"
ClamAV $version by Cisco and the ClamAV contributors is an independent antivirus program distributed under GPLv2.
The portable ZIP is the unmodified upstream Windows binary package, including its license notices.
The matching upstream source archive is included in this folder.
https://github.com/Cisco-Talos/clamav/releases/tag/clamav-$version
"@ | Set-Content -LiteralPath (Join-Path $thirdParty 'NOTICE.txt') -Encoding ascii
Copy-Item -LiteralPath (Join-Path $project 'README.md') -Destination $app -Force

Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem
$output = Join-Path $dist 'KnoxWard-Windows-x64.zip'
$temporary = Join-Path $dist ('knoxward-' + [guid]::NewGuid().ToString('N') + '.zip')
try {
    $stream = [System.IO.File]::Open($temporary, [System.IO.FileMode]::CreateNew)
    try {
        $archive = [System.IO.Compression.ZipArchive]::new($stream, [System.IO.Compression.ZipArchiveMode]::Create, $true)
        try {
            $files = @(Get-ChildItem -LiteralPath $app -File | Where-Object Extension -ne '.pdb')
            foreach ($file in @($zipName, $sourceName, 'release.json', 'NOTICE.txt')) {
                $files += Get-Item -LiteralPath (Join-Path $thirdParty $file)
            }
            foreach ($file in $files) {
                $relative = $file.FullName.Substring($app.Length + 1).Replace('\', '/')
                $compression = if ($file.Extension -in '.zip', '.gz') { [System.IO.Compression.CompressionLevel]::NoCompression } `
                    else { [System.IO.Compression.CompressionLevel]::Fastest }
                [System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, $file.FullName, $relative, $compression) | Out-Null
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
