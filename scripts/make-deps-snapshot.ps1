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
        "win-x64"   = ".zip"
        "linux-x64" = ".tar.gz"
        "osx-arm64" = ".tar.gz"
    }

    foreach ($rid in $targets.Keys) {
        # The metadata's file names carry no version ("dotnet-runtime-win-x64.zip"); the version is a field of the release
        # and only the download URL spells it out. So the archive is picked by RID and extension, never by a built name.
        $extension = $targets[$rid]
        $file = $release.runtime.files |
            Where-Object {
                $_.rid -eq $rid -and
                $_.name.StartsWith("dotnet-runtime-", [System.StringComparison]::Ordinal) -and
                $_.name.EndsWith($extension, [System.StringComparison]::Ordinal)
            } |
            Select-Object -First 1
        if ($null -eq $file) { throw "no dotnet-runtime$extension archive for $rid in the $Channel metadata" }

        # The metadata carries SHA-512; the app verifies SHA-256, so the payload is hashed once here - after checking it
        # against what .NET published, so a snapshot never ships a hash of a truncated download.
        $local = Join-Path $temp $file.name
        Invoke-WebRequest $file.url -OutFile $local
        if ($file.hash -and -not (Get-FileHash $local -Algorithm SHA512).Hash.Equals($file.hash, [System.StringComparison]::OrdinalIgnoreCase)) {
            throw "$($file.name) does not match the SHA-512 the $Channel metadata publishes for it"
        }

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

    # Authenticate GitHub API calls when a token is available (CI runners share egress IPs and hit the 60/hr unauthenticated cap).
    $githubHeaders = @{
        "Accept"     = "application/vnd.github+json"
        "User-Agent" = "Forge-Release"
    }
    $githubToken = if (-not [string]::IsNullOrWhiteSpace($env:GH_TOKEN)) { $env:GH_TOKEN } else { $env:GITHUB_TOKEN }
    if (-not [string]::IsNullOrWhiteSpace($githubToken)) {
        $githubHeaders["Authorization"] = "Bearer $githubToken"
    }

    # MinGit is the embedding distribution of Git for Windows (the busybox variant swaps the POSIX tools and is not it).
    # The release publishes its hashes only in the notes, so the archive is hashed here like the runtimes.
    $gitRelease = Invoke-RestMethod "https://api.github.com/repos/git-for-windows/git/releases/latest" -Headers $githubHeaders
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
    # The project moved to the git-ecosystem org, and 3.x publishes x64 and arm64 only: the archive has to match MinGit's
    # architecture (both are the 64-bit Windows build), and a symbols zip must never be picked as the payload.
    $gcmRelease = Invoke-RestMethod "https://api.github.com/repos/git-ecosystem/git-credential-manager/releases/latest" -Headers $githubHeaders
    $gcmVersion = $gcmRelease.tag_name.TrimStart('v')
    $gcm = $gcmRelease.assets |
        Where-Object { $_.name -eq "gcm-win-x64-$gcmVersion.zip" } |
        Select-Object -First 1
    if ($null -eq $gcm) { throw "no gcm-win-x64-$gcmVersion.zip in the latest git-credential-manager release" }

    $local = Join-Path $temp $gcm.name
    Invoke-WebRequest $gcm.browser_download_url -OutFile $local
    # The app drops an extra entry without a version, so this must be GCM's own, never empty.
    $tools["git:win-x64"].extra = @([ordered]@{
        version   = $gcmVersion
        url       = $gcm.browser_download_url
        sha256    = (Get-FileHash $local -Algorithm SHA256).Hash.ToLowerInvariant()
        sizeBytes = (Get-Item $local).Length
    })
    Remove-Item $local -Force
    Write-Host "win-x64 Git Credential Manager $gcmVersion"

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
