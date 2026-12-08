#Requires -Version 7.6
<#
.SYNOPSIS
  Builds the Claude Desktop "Talvora Chat" bridge (tools/claude-desktop-kopru) into a .mcpb and, with -Install,
  hands it to Claude Desktop.
.DESCRIPTION
  1. Builds the bundle in a temporary folder: pnpm, frozen lockfile, production dependencies, a plain
     node_modules tree (no links).
  2. Runs smoke.mjs against the running Talvora service; red stops here.
  3. Packs artifacts/claude-desktop-kopru/talvora-chat-<version>.mcpb (a zip with manifest.json at its root).
  4. -Install: packs the installed extension into a timestamped backup .mcpb (newest -KeepBackups kept) and
     hands the new .mcpb to Claude Desktop, whose own install dialog records the new version and hash.
#>
[CmdletBinding()]
param(
    [switch] $Install,
    [string] $BackupRoot = (Join-Path $env:LOCALAPPDATA 'Talvora\claude-desktop-kopru-yedek'),
    [ValidateRange(1, 20)]
    [int] $KeepBackups = 3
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

$installed = @(
    @(
        Get-ChildItem -LiteralPath (Join-Path $env:LOCALAPPDATA 'Claude-Data') -Directory -ErrorAction SilentlyContinue |
            ForEach-Object { Join-Path $_.FullName "Claude Extensions\$extensionName" }
        Join-Path $env:APPDATA "Claude\Claude Extensions\$extensionName"
    ) | Where-Object { Test-Path -LiteralPath (Join-Path $_ 'manifest.json') -PathType Leaf }
)
foreach ($folder in $installed) {
    # The backup is itself a .mcpb, so a rollback goes through Desktop's own dialog like an install.
    $installedVersion = (Get-Content -LiteralPath (Join-Path $folder 'manifest.json') -Raw | ConvertFrom-Json).version
    $backup = Join-Path $BackupRoot ('{0}-{1}.mcpb' -f (Get-Date -Format 'yyyyMMdd-HHmmss'), $installedVersion)
    New-Item -ItemType Directory -Path $BackupRoot -Force | Out-Null
    [IO.Compression.ZipFile]::CreateFromDirectory($folder, $backup, [IO.Compression.CompressionLevel]::Optimal, $false)
    Write-Host "Backup of ${installedVersion}: $backup"
}
if (Test-Path -LiteralPath $BackupRoot) {
    Get-ChildItem -LiteralPath $BackupRoot -File -Filter '*.mcpb' | Sort-Object Name -Descending |
        Select-Object -Skip $KeepBackups | Remove-Item -Force
}
# Claude Desktop owns the install: its dialog replaces the extension and updates its own records.
# .mcpb has no file association on Windows; the MSIX app execution alias takes the file as its argument.
$desktop = Join-Path $env:LOCALAPPDATA 'Microsoft\WindowsApps\claude-desktop.exe'
if (Test-Path -LiteralPath $desktop) {
    Start-Process -FilePath $desktop -ArgumentList "`"$bundleFile`""
    Write-Host 'Claude Desktop''ta kurulum penceresi açılmalı: "Yükle" (Install) seçilir, sonra Claude Desktop yeniden başlatılır.'
}
Write-Host "Pencere açılmazsa: Ayarlar › Uzantılar (Settings › Extensions) › Gelişmiş ayarlar › 'Uzantı yükle…' (Install Extension…) ile şu dosya seçilir: $bundleFile"
Write-Host "Doğrulama: Claude-Data altındaki extensions-installations.json içinde $extensionName sürümü $version olmalı."
