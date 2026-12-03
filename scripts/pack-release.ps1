<#
.SYNOPSIS
    Turns one `dotnet publish` output into the distributable FORGE archive.

.DESCRIPTION
    The publish directory is the distribution unit: the AOT executable, the native libraries next to it and `jit/` as its
    child directory. This script strips what must not ship (`.pdb`), adds the licence and third-party notices, and packs the
    whole tree — zip on Windows, tar.gz elsewhere — naming it `Forge-<version>-<rid>`. Whether the build is signed is said
    in the release notes, never in the name (see below).

    The `.pdb` files it strips are not thrown away: they are moved out with their paths relative to the publish root and
    packed into a separate per-release asset `Forge-<version>-<rid>.symbols.zip` next to the install archive, so a stack
    trace in a user's log (method names only, no `file:line`) can be resolved against the exact build it came from. The
    symbols zip is not an install archive: `scripts/make-update-manifest.ps1` would read `.symbols` as a RID, so the
    caller must keep it out of the manifest (the release workflow does).

    macOS packs a `.app` bundle instead of a bare tree: Finder, Dock, Gatekeeper and the update path all assume a bundle,
    and the app resolves `jit/` relative to `Contents/MacOS` without any code change.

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

# The name is a contract with scripts/make-update-manifest.ps1: the RID is the text between `Forge-<version>-` and the
# archive suffix, so nothing may be appended to it. Whether the build is signed is announced in the release notes, not in
# the file name; a `-unsigned` suffix would land in `updates.json` as a RID nobody has. The symbols zip below deliberately
# steps outside that contract — its `.symbols` middle would be read as a RID by make-update-manifest.ps1, so the release
# workflow keeps it away from the manifest.
$name = "Forge-$Version-$Rid"

# Debug symbols are 3x the payload and never ship in the install archive; the installer/licences must. They move out
# (paths kept relative to the publish root, `jit/` included) into a staging tree that becomes the symbols zip below — the
# move is the strip: nothing with a `.pdb` name is left behind for the package, and the symbols asset is exactly the pdbs
# that publish produced.
$pdbs = @(Get-ChildItem -Path $publish -Recurse -File -Filter *.pdb)
$stage = $null
if ($pdbs.Count -gt 0) {
    $stage = Join-Path ([System.IO.Path]::GetTempPath()) "$name-symbols"
    if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
    foreach ($pdb in $pdbs) {
        $relative = [System.IO.Path]::GetRelativePath($publish, $pdb.FullName)
        $target = Join-Path $stage $relative
        New-Item -ItemType Directory -Force -Path (Split-Path -Parent $target) | Out-Null
        Move-Item -LiteralPath $pdb.FullName -Destination $target -Force
    }
}
else {
    Write-Warning "no .pdb files under $publish; the symbols zip is skipped"
}
Copy-Item (Join-Path $repoRoot "LICENSE.txt") $publish -Force
$notices = Join-Path $repoRoot "src/Forge.App/THIRD_PARTY_NOTICES.md"
if (Test-Path $notices) { Copy-Item $notices $publish -Force }

# The symbols asset is built from the same packed/validated publish as the install archive and lands next to it in dist.
if ($stage) {
    $symbolsZip = Join-Path $dist "$name.symbols.zip"
    if (Test-Path $symbolsZip) { Remove-Item $symbolsZip -Force }
    Compress-Archive -Path (Join-Path $stage "*") -DestinationPath $symbolsZip -CompressionLevel Optimal
    Remove-Item $stage -Recurse -Force
    Write-Host "wrote $symbolsZip"
}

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
    Write-Host "wrote $archive"
    return
}

$archive = if ($Rid.StartsWith("win-")) { Join-Path $dist "$name.zip" } else { Join-Path $dist "$name.tar.gz" }
if (Test-Path $archive) { Remove-Item $archive -Force }
if ($Rid.StartsWith("win-")) {
    Compress-Archive -Path (Join-Path $publish "*") -DestinationPath $archive -CompressionLevel Optimal
}
else {
    & tar -C $publish -czf $archive .
    if ($LASTEXITCODE -ne 0) { throw "tar failed for $publish" }
}

Write-Host "wrote $archive"
