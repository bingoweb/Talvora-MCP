[CmdletBinding()]
param(
    [ValidatePattern('^\d+\.\d+\.\d+$')]
    [string] $Version,
    [string] $InstallRoot = (Join-Path (Split-Path -Parent $PSScriptRoot) '.dotnet'),
    [string] $OfflineMetadataRoot
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
Add-Type -AssemblyName System.IO.Compression.FileSystem

if (-not $Version) {
    $globalPath = Join-Path (Split-Path -Parent $PSScriptRoot) 'global.json'
    $Version = [string](Get-Content -LiteralPath $globalPath -Raw | ConvertFrom-Json).sdk.version
}
if ($Version -notmatch '^\d+\.\d+\.\d+$') { throw "Invalid SDK version: $Version" }

$markerName = '.talvora-sdk.json'
$markerPath = Join-Path $InstallRoot $markerName
$sdkRelative = "sdk\$Version\dotnet.dll"
if ((Test-Path -LiteralPath (Join-Path $InstallRoot $sdkRelative) -PathType Leaf) -and
    (Test-Path -LiteralPath $markerPath -PathType Leaf)) {
    try {
        $marker = Get-Content -LiteralPath $markerPath -Raw | ConvertFrom-Json
        if ($marker.version -ceq $Version -and $marker.sha512 -match '^[0-9a-fA-F]{128}$') {
            Write-Output "SDK $Version ready (.dotnet)"
            exit 0
        }
    }
    catch {
        # A malformed receipt does not prove the SDK is ready.
    }
}

$channel = ([version]$Version).ToString(2)
$downloadRoot = "$InstallRoot.download"
$stagingRoot = "$InstallRoot.staging"
$oldRoot = "$InstallRoot.old"
$zipName = "dotnet-sdk-$Version-win-x64.zip"

try {
    $metadata = if ($OfflineMetadataRoot) {
        Get-Content -LiteralPath (Join-Path $OfflineMetadataRoot "$channel\releases.json") -Raw | ConvertFrom-Json
    }
    else {
        Invoke-RestMethod -Uri "https://builds.dotnet.microsoft.com/dotnet/release-metadata/$channel/releases.json"
    }
    $sdk = $metadata.releases | ForEach-Object { $_.sdks } |
        Where-Object { $_.version -ceq $Version } | Select-Object -First 1
    $file = if ($null -ne $sdk) {
        $sdk.files | Where-Object { $_.rid -ceq 'win-x64' -and $_.name -ceq 'dotnet-sdk-win-x64.zip' } |
            Select-Object -First 1
    }
    if ($null -eq $file) { throw "SDK $Version is not in Microsoft's release metadata for $channel." }

    $url = [string]$file.url
    $hash = [string]$file.hash
    $offlineFile = $false
    if ($OfflineMetadataRoot) {
        $rootPath = [IO.Path]::GetFullPath($OfflineMetadataRoot).TrimEnd('\') + '\'
        try {
            $offlineFile = [IO.Path]::GetFullPath($url).StartsWith($rootPath, [StringComparison]::OrdinalIgnoreCase)
        }
        catch {
            $offlineFile = $false
        }
    }
    if (-not $offlineFile -and
        -not $url.StartsWith("https://builds.dotnet.microsoft.com/dotnet/Sdk/$Version/", [StringComparison]::Ordinal)) {
        throw "$url is not an official .NET download."
    }

    New-Item -ItemType Directory -Path $downloadRoot -Force | Out-Null
    $zipPath = Join-Path $downloadRoot $zipName
    if ($offlineFile) { Copy-Item -LiteralPath $url -Destination $zipPath -Force }
    else { Invoke-WebRequest -Uri $url -OutFile $zipPath }
    $actualHash = (Get-FileHash -LiteralPath $zipPath -Algorithm SHA512).Hash
    if (-not [string]::Equals($actualHash, $hash, [StringComparison]::OrdinalIgnoreCase)) {
        throw "SHA-512 mismatch for $zipName."
    }

    if (Test-Path -LiteralPath $stagingRoot) { Remove-Item -LiteralPath $stagingRoot -Recurse -Force }
    [IO.Compression.ZipFile]::ExtractToDirectory($zipPath, $stagingRoot)
    if (-not (Test-Path -LiteralPath (Join-Path $stagingRoot 'dotnet.exe') -PathType Leaf) -or
        -not (Test-Path -LiteralPath (Join-Path $stagingRoot $sdkRelative) -PathType Leaf)) {
        throw "The archive does not contain sdk\$Version."
    }
    @{ version = $Version; sha512 = $hash } | ConvertTo-Json -Compress |
        Set-Content -LiteralPath (Join-Path $stagingRoot $markerName) -Encoding utf8

    $hadOldRoot = Test-Path -LiteralPath $InstallRoot
    if ($hadOldRoot) { [IO.Directory]::Move($InstallRoot, $oldRoot) }
    try {
        [IO.Directory]::Move($stagingRoot, $InstallRoot)
    }
    catch {
        if ($hadOldRoot) { [IO.Directory]::Move($oldRoot, $InstallRoot) }
        throw
    }
    if ($hadOldRoot) { Remove-Item -LiteralPath $oldRoot -Recurse -Force }
}
finally {
    if (Test-Path -LiteralPath $stagingRoot) { Remove-Item -LiteralPath $stagingRoot -Recurse -Force }
    if (Test-Path -LiteralPath $downloadRoot) { Remove-Item -LiteralPath $downloadRoot -Recurse -Force }
}
Write-Output "SDK $Version installed (.dotnet, SHA-512 verified)"
