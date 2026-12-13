#Requires -Version 7.6
<#
.SYNOPSIS
  Builds the Claude Desktop "Talvora Chat" bridge (tools/claude-desktop-kopru) into a .mcpb and, with -Install,
  updates the installed extension in place.
.DESCRIPTION
  1. Builds the bundle in a temporary folder: pnpm, frozen lockfile, production dependencies, a plain
     node_modules tree (no links).
  2. Runs smoke.mjs against the running Talvora service; red stops here.
  3. Packs artifacts/claude-desktop-kopru/talvora-chat-<version>.mcpb (a zip with manifest.json at its root).
  4. -Install: packs the installed extension into a timestamped backup .mcpb (newest -KeepBackups kept),
     mirrors the new bundle into the installed folder and smoke-tests it there; on failure the backup goes back.
#>
[CmdletBinding()]
param(
    [switch] $Install,
    [string] $BackupRoot = (Join-Path $env:LOCALAPPDATA 'Talvora\claude-desktop-kopru-yedek'),
    [ValidateRange(1, 20)]
    [int] $KeepBackups = 3,
    # Test hooks: install into a copy of the extension folder, and fail after the mirror to run the restore.
    [Parameter(DontShow)] [string] $InstalledFolder,
    [Parameter(DontShow)] [switch] $FailAfterMirrorForTest
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$repoRoot = Split-Path -Parent $PSScriptRoot
$source = Join-Path $repoRoot 'tools\claude-desktop-kopru'
$extensionName = 'local.mcpb.taylan-soylu.talvora-chat-local'

function Invoke-Native([string] $File, [string[]] $Arguments) {
    & $File @Arguments
    if ($LASTEXITCODE -ne 0) { throw "$File $($Arguments -join ' ') exited with $LASTEXITCODE" }
}

$version = (Get-Content -LiteralPath (Join-Path $source 'manifest.json') -Raw | ConvertFrom-Json).version
$packageVersion = (Get-Content -LiteralPath (Join-Path $source 'package.json') -Raw | ConvertFrom-Json).version
if ($version -ne $packageVersion) { throw "manifest.json ($version) and package.json ($packageVersion) versions differ." }

$outDir = Join-Path $repoRoot 'artifacts\claude-desktop-kopru'
$bundleFile = Join-Path $outDir "talvora-chat-$version.mcpb"
$staging = Join-Path ([IO.Path]::GetTempPath()) "talvora-kopru-$([guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Path $staging | Out-Null
try {
    foreach ($item in 'manifest.json', 'package.json', 'pnpm-lock.yaml', 'pnpm-workspace.yaml', 'server') {
        Copy-Item -LiteralPath (Join-Path $source $item) -Destination $staging -Recurse
    }
    Push-Location $staging
    try { Invoke-Native 'pnpm' @('install', '--frozen-lockfile', '--prod', '--ignore-scripts', '--reporter=silent') }
    finally { Pop-Location }
    # Build-time files the extension does not need.
    Remove-Item -LiteralPath (Join-Path $staging 'pnpm-lock.yaml'), (Join-Path $staging 'pnpm-workspace.yaml') -Force
    $linked = @(Get-ChildItem -LiteralPath (Join-Path $staging 'node_modules') -Recurse -Force -Attributes ReparsePoint)
    if ($linked.Count -gt 0) { throw "The bundle must be a plain node_modules tree; found a link at $($linked[0].FullName)." }

    Invoke-Native 'node' @((Join-Path $source 'smoke.mjs'), $staging)

    New-Item -ItemType Directory -Path $outDir -Force | Out-Null
    # Throws with the reason when an open install dialog still holds the previous file.
    if (Test-Path -LiteralPath $bundleFile) { Remove-Item -LiteralPath $bundleFile -Force }
    [IO.Compression.ZipFile]::CreateFromDirectory($staging, $bundleFile, [IO.Compression.CompressionLevel]::Optimal, $false)
    Write-Host "TALVORA_CHAT_BRIDGE_BUILT $bundleFile"
}
finally {
    Remove-Item -LiteralPath $staging -Recurse -Force -ErrorAction SilentlyContinue
}

if (-not $Install) { return }

$candidates = if ($InstalledFolder) { @($InstalledFolder) } else {
    @(
        Get-ChildItem -LiteralPath (Join-Path $env:LOCALAPPDATA 'Claude-Data') -Directory -ErrorAction SilentlyContinue |
            ForEach-Object { Join-Path $_.FullName "Claude Extensions\$extensionName" }
        Join-Path $env:APPDATA "Claude\Claude Extensions\$extensionName"
    )
}
$installed = @($candidates | Where-Object { Test-Path -LiteralPath (Join-Path $_ 'manifest.json') -PathType Leaf })
if ($installed.Count -eq 0) {
    throw "Kurulu '$extensionName' bulunamadı. İlk kurulum Claude Desktop'tan yapılır: Ayarlar › Uzantılar › 'Uzantı yükle…' (Settings › Extensions › Install Extension…) ile $bundleFile seçilir."
}
if ($installed.Count -gt 1) {
    throw "Birden çok kurulu '$extensionName' bulundu; hangisinin güncelleneceği -InstalledFolder ile seçilmeli: $($installed -join '; ')"
}
$folder = [string] $installed[0]

function Invoke-Mirror([string] $From, [string] $To) {
    # robocopy: exit codes 0-7 are success, 8 and above are failures; its output names the file that failed.
    $output = & robocopy $From $To /MIR /NFL /NDL /NJH /NJS /NP /R:2 /W:1
    if ($LASTEXITCODE -ge 8) { throw "robocopy $From -> $To failed with $LASTEXITCODE`n$($output -join "`n")" }
    $global:LASTEXITCODE = 0
}

# The backup is a .mcpb: a rollback is the same mirror, or Desktop's own install dialog.
$installedVersion = (Get-Content -LiteralPath (Join-Path $folder 'manifest.json') -Raw | ConvertFrom-Json).version
$backup = Join-Path $BackupRoot ('{0}-{1}.mcpb' -f (Get-Date -Format 'yyyyMMdd-HHmmss'), $installedVersion)
New-Item -ItemType Directory -Path $BackupRoot -Force | Out-Null
# Written as .tmp and renamed, so a half-written zip never counts as a backup.
$pending = "$backup.tmp"
try { [IO.Compression.ZipFile]::CreateFromDirectory($folder, $pending, [IO.Compression.CompressionLevel]::Optimal, $false) }
catch { Remove-Item -LiteralPath $pending -Force -ErrorAction SilentlyContinue; throw }
Move-Item -LiteralPath $pending -Destination $backup
Write-Host "Backup of ${installedVersion}: $backup"
# Keep the newest -KeepBackups files, and always the newest backup of every version, so repeated runs of
# one version never push out the last copy of an older one.
$backups = @(Get-ChildItem -LiteralPath $BackupRoot -File -Filter '*.mcpb' | Sort-Object Name -Descending)
$keep = [Collections.Generic.HashSet[string]]::new([string[]] @($backups | Select-Object -First $KeepBackups | ForEach-Object Name))
foreach ($group in $backups | Group-Object { ($_.BaseName -split '-', 3)[2] }) { [void] $keep.Add($group.Group[0].Name) }
$backups | Where-Object { -not $keep.Contains($_.Name) } | Remove-Item -Force

# Update in place. Claude Desktop 19 reads an installed extension's version and manifest from its folder
# (extensions-installations.json rows drop `manifest` and `version` on load) and checks no content hash,
# so the folder is the install. A .mcpb handed to Desktop by file argument opened no dialog (2026-12-08).
# The running bridge keeps its loaded code; the new one starts with Desktop's next start of the extension.
$tempRoot = [IO.Path]::GetTempPath()
$unpacked = Join-Path $tempRoot "talvora-kopru-$([guid]::NewGuid().ToString('N'))"
$restored = Join-Path $tempRoot "talvora-kopru-geri-$([guid]::NewGuid().ToString('N'))"
try {
    [IO.Compression.ZipFile]::ExtractToDirectory($bundleFile, $unpacked)
    try {
        Invoke-Mirror $unpacked $folder
        if ($FailAfterMirrorForTest) { throw 'Forced failure after the mirror (test).' }
        Invoke-Native 'node' @((Join-Path $source 'smoke.mjs'), $folder)
    }
    catch {
        $failure = $_
        Write-Warning "Kurulum başarısız, $installedVersion yedekten geri konuyor: $($failure.Exception.Message)"
        try {
            [IO.Compression.ZipFile]::ExtractToDirectory($backup, $restored)
            Invoke-Mirror $restored $folder
        }
        catch {
            throw "Yedek geri konamadı ($backup): $($_.Exception.Message). Eklenti klasörü yarım kurulum durumunda: $folder. İlk hata: $($failure.Exception.Message)"
        }
        Write-Warning "$installedVersion geri kondu."
        throw $failure
    }
}
finally {
    Remove-Item -LiteralPath $unpacked, $restored -Recurse -Force -ErrorAction SilentlyContinue
}
Write-Host "TALVORA_CHAT_BRIDGE_INSTALLED $version (Claude Desktop yeni köprüyü bir sonraki açılışta yükler)"
