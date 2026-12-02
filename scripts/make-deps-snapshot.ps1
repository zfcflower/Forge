<#
.SYNOPSIS
    Writes the dependency snapshot the app ships with: the .NET runtime and MinGit payloads for every release RID.

.DESCRIPTION
    The snapshot lets the first release install prerequisites before any `deps.json` exists on the manifest tag. It records
    the exact version, upstream URL and SHA-256 of each payload, so the installer can verify every byte it downloads.

    The URL is the upstream one (dotnet builds, Git for Windows releases): the app downloads straight from the vendor rather
    than from us — no mirroring, no re-distribution, and no bandwidth of our own.

.PARAMETER OutputPath
    File to write. Default: src/Forge.App/Prerequisites/deps.snapshot.json

.PARAMETER Channel
    .NET release channel. Default: 11.0
#>
param(
    [string]$OutputPath = "src/Forge.App/Prerequisites/deps.snapshot.json",
    [string]$Channel = "11.0"
)

$ErrorActionPreference = "Stop"
$ProgressPreference = "SilentlyContinue"

$runtimes = [ordered]@{}
$tools = [ordered]@{}
$temp = Join-Path ([System.IO.Path]::GetTempPath()) ("forge-deps-" + [guid]::NewGuid().ToString("N"))
New-Item -ItemType Directory -Force -Path $temp | Out-Null
try {
    # .NET publishes its release metadata per channel; the runtime files are the RID-specific archives we install.
    $metadataUrl = "https://builds.dotnet.microsoft.com/dotnet/release-metadata/$Channel/releases.json"
    $metadata = Invoke-RestMethod $metadataUrl
    $release = $metadata.releases[0]
    $runtimeVersion = $release.runtime.version
    $targets = [ordered]@{
        "win-x64"   = "win-x64.zip"
        "linux-x64" = "linux-x64.tar.gz"
        "osx-arm64" = "osx-arm64.tar.gz"
    }

    foreach ($rid in $targets.Keys) {
        $fileName = "dotnet-runtime-$runtimeVersion-$($targets[$rid])"
        $file = $release.runtime.files | Where-Object { $_.name -eq $fileName } | Select-Object -First 1
        if ($null -eq $file) { throw "no runtime file $fileName in the $Channel metadata" }

        # The metadata carries SHA-512; the app verifies SHA-256, so the payload is hashed once here.
        $local = Join-Path $temp $fileName
        Invoke-WebRequest $file.url -OutFile $local
        $sha = (Get-FileHash $local -Algorithm SHA256).Hash.ToLowerInvariant()
        $runtimes[$rid] = [ordered]@{
            version   = $runtimeVersion
            url       = $file.url
            sha256    = $sha
            sizeBytes = (Get-Item $local).Length
        }
        Remove-Item $local -Force
        Write-Host "$rid runtime $runtimeVersion"
    }

    # MinGit is the embedding distribution of Git for Windows (the busybox variant swaps the POSIX tools and is not it).
    # The release publishes its hashes only in the notes, so the archive is hashed here like the runtimes.
    $gitRelease = Invoke-RestMethod "https://api.github.com/repos/git-for-windows/git/releases/latest"
    $minGit = $gitRelease.assets |
        Where-Object { $_.name -like "MinGit-*-64-bit.zip" -and $_.name -notlike "*busybox*" } |
        Select-Object -First 1
    if ($null -eq $minGit) { throw "no MinGit archive in the latest Git for Windows release" }
    $gitVersion = ($minGit.name -replace "^MinGit-", "" -replace "-64-bit\.zip$", "")
    $local = Join-Path $temp $minGit.name
    Invoke-WebRequest $minGit.browser_download_url -OutFile $local
    $tools["git:win-x64"] = [ordered]@{
        version   = $gitVersion
        url       = $minGit.browser_download_url
        sha256    = (Get-FileHash $local -Algorithm SHA256).Hash.ToLowerInvariant()
        sizeBytes = (Get-Item $local).Length
    }
    Remove-Item $local -Force
    Write-Host "win-x64 MinGit $gitVersion"

    # Git Credential Manager is what makes HTTPS private clones work inside an app with no console to prompt on. The app
    # unpacks this extra into MinGit's exec path (mingw64/libexec/git-core) and selects it with credential.helper=manager.
    $gcmRelease = Invoke-RestMethod "https://api.github.com/repos/git-credential-manager/git-credential-manager/releases/latest"
    $gcm = $gcmRelease.assets | Where-Object { $_.name -eq "gcm-win-x86-$($gcmRelease.tag_name.TrimStart('v')).zip" } | Select-Object -First 1
    if ($null -eq $gcm) {
        $gcm = $gcmRelease.assets | Where-Object { $_.name -like "gcm-win-*.zip" } | Select-Object -First 1
    }

    if ($null -ne $gcm) {
        $local = Join-Path $temp $gcm.name
        Invoke-WebRequest $gcm.browser_download_url -OutFile $local
        # The app drops an extra entry without a version, so this must be GCM's own, never empty.
        $tools["git:win-x64"].extra = @([ordered]@{
            version   = $gcmRelease.tag_name.TrimStart('v')
            url       = $gcm.browser_download_url
            sha256    = (Get-FileHash $local -Algorithm SHA256).Hash.ToLowerInvariant()
            sizeBytes = (Get-Item $local).Length
        })
        Remove-Item $local -Force
        Write-Host "win-x64 Git Credential Manager"
    }

    $snapshot = [ordered]@{
        schema      = 1
        generatedAt = (Get-Date).ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ")
        runtimes    = $runtimes
        tools       = $tools
    }
    $json = $snapshot | ConvertTo-Json -Depth 8
    Set-Content -Path $OutputPath -Value $json -Encoding utf8
    Write-Host "wrote $OutputPath"
}
finally {
    Remove-Item $temp -Recurse -Force -ErrorAction SilentlyContinue
}
