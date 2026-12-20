<#
.SYNOPSIS
    Turns one `dotnet publish` output into the distributable FORGE archive.

.DESCRIPTION
    The publish directory is the distribution unit: the AOT executable, the native libraries next to it and `worker/` as
    its child directory (the self-contained C# worker that runs plugins and run_code). This script strips what must not
    ship (`.pdb`), adds the licence and third-party notices, and packs the whole tree — zip on Windows, tar.gz elsewhere
    — naming it `Forge-<version>-<rid>`. Whether the build is signed is said in the release notes, never in the name
    (see below).

    macOS packs a `.app` bundle instead of a bare tree: Finder, Dock, Gatekeeper and the update path all assume a bundle,
    and the app resolves `worker/` relative to `Contents/MacOS` without any code change.

.PARAMETER PublishDirectory
    The directory `dotnet publish src/Forge.App -c Release` produced.

.PARAMETER Rid
    Publish RID, e.g. win-x64, linux-x64, osx-arm64.

.PARAMETER Version
    The stamped version (a tag builds 1.2.0, anything else 0.0.0-ci.<run>).

.PARAMETER DistDirectory
    Where the archive is written. Default: ./dist.
#>
param(
    [Parameter(Mandatory)][string]$PublishDirectory,
    [Parameter(Mandatory)][string]$Rid,
    [Parameter(Mandatory)][string]$Version,
    [string]$DistDirectory = "dist"
)

$ErrorActionPreference = "Stop"
$repoRoot = Split-Path -Parent $PSScriptRoot
$publish = (Resolve-Path $PublishDirectory).Path
$dist = [System.IO.Path]::GetFullPath((Join-Path (Get-Location) $DistDirectory))
New-Item -ItemType Directory -Force -Path $dist | Out-Null

# Debug symbols are 3x the payload and never ship; the installer/licences must.
Get-ChildItem -Path $publish -Recurse -File -Filter *.pdb | Remove-Item -Force
Copy-Item (Join-Path $repoRoot "LICENSE.txt") $publish -Force
$notices = Join-Path $repoRoot "src/Forge.App/THIRD_PARTY_NOTICES.md"
if (Test-Path $notices) { Copy-Item $notices $publish -Force }

# The self-contained C# worker is part of the payload (plugins and run_code execute through it with no system .NET
# runtime): a publish missing it, or missing its bundled runtime, cannot be packaged.
$workerDir = Join-Path $publish "worker"
$workerName = if ($Rid.StartsWith("win-")) { "Forge.ClrWorker.exe" } else { "Forge.ClrWorker" }
$worker = Join-Path $workerDir $workerName
if (-not (Test-Path -LiteralPath $worker -PathType Leaf)) { throw "publish is missing the worker sidecar: $worker" }
$coreclr = if ($Rid.StartsWith("win-")) { "coreclr.dll" } elseif ($Rid.StartsWith("osx-")) { "libcoreclr.dylib" } else { "libcoreclr.so" }
if (-not (Test-Path -LiteralPath (Join-Path $workerDir $coreclr) -PathType Leaf)) {
    throw "worker is not self-contained: missing $workerDir/$coreclr"
}
$workerBytes = (Get-ChildItem -LiteralPath $workerDir -Recurse -File | Measure-Object -Property Length -Sum).Sum
if ($workerBytes -lt 10MB) { throw "worker tree is implausibly small: $workerDir ($workerBytes bytes)" }

# The name is a contract with scripts/make-update-manifest.ps1: the RID is the text between `Forge-<version>-` and the
# archive suffix, so nothing may be appended to it. Whether the build is signed is announced in the release notes, not in the
# file name; a `-unsigned` suffix would land in `updates.json` as a RID nobody has.
$name = "Forge-$Version-$Rid"

if ($Rid.StartsWith("osx-")) {
    # A bare macOS executable has no Dock identity, no bundle lookup and no Gatekeeper story: ship the `.app` it belongs in.
    $app = Join-Path ([System.IO.Path]::GetTempPath()) "$name-app"
    if (Test-Path $app) { Remove-Item $app -Recurse -Force }
    $macos = Join-Path $app "Contents/MacOS"
    New-Item -ItemType Directory -Force -Path $macos | Out-Null
    Copy-Item (Join-Path $publish "*") $macos -Recurse -Force
    $plist = @"
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0"><dict>
  <key>CFBundleName</key><string>Forge</string>
  <key>CFBundleDisplayName</key><string>Forge</string>
  <key>CFBundleIdentifier</key><string>dev.forge.app</string>
  <key>CFBundleExecutable</key><string>Forge.App</string>
  <key>CFBundlePackageType</key><string>APPL</string>
  <key>CFBundleShortVersionString</key><string>$Version</string>
  <key>CFBundleVersion</key><string>$Version</string>
  <key>LSMinimumSystemVersion</key><string>12.0</string>
  <key>NSHighResolutionCapable</key><true/>
</dict></plist>
"@
    Set-Content -Path (Join-Path $app "Contents/Info.plist") -Value $plist -Encoding utf8
    $bundle = Join-Path ([System.IO.Path]::GetTempPath()) "$name.app"
    if (Test-Path $bundle) { Remove-Item $bundle -Recurse -Force }
    Move-Item $app $bundle
    $archive = Join-Path $dist "$name.zip"
    if (Test-Path $archive) { Remove-Item $archive -Force }
    & ditto -c -k --sequesterRsrc --keepParent $bundle $archive
    if ($LASTEXITCODE -ne 0) { throw "ditto failed for $bundle" }
    $entries = & unzip -Z1 $archive
    if ($LASTEXITCODE -ne 0) { throw "unzip failed to list $archive" }
    if (-not ($entries -match '(^|/)worker/Forge\.ClrWorker$')) { throw "archive does not contain worker/Forge.ClrWorker: $archive" }
    Write-Host "wrote $archive"
    return
}

$archive = if ($Rid.StartsWith("win-")) { Join-Path $dist "$name.zip" } else { Join-Path $dist "$name.tar.gz" }
if (Test-Path $archive) { Remove-Item $archive -Force }
if ($Rid.StartsWith("win-")) {
    Compress-Archive -Path (Join-Path $publish "*") -DestinationPath $archive -CompressionLevel Optimal
    $zip = [System.IO.Compression.ZipFile]::OpenRead($archive)
    try {
        $entries = $zip.Entries | ForEach-Object { $_.FullName -replace '\\', '/' }
    }
    finally {
        $zip.Dispose()
    }
    if (-not ($entries -match '(^|/)worker/Forge\.ClrWorker\.exe$')) { throw "archive does not contain worker/Forge.ClrWorker.exe: $archive" }
}
else {
    & tar -C $publish -czf $archive .
    if ($LASTEXITCODE -ne 0) { throw "tar failed for $publish" }
    $entries = & tar -tzf $archive
    if ($LASTEXITCODE -ne 0) { throw "tar failed to list $archive" }
    if (-not ($entries -match '(^|/)worker/Forge\.ClrWorker$')) { throw "archive does not contain worker/Forge.ClrWorker: $archive" }
}

Write-Host "wrote $archive"
