# D152: verify the repository-local SDK installer without contacting the network.
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
Add-Type -AssemblyName System.IO.Compression.FileSystem

$repoRoot = Split-Path -Parent $PSScriptRoot
$installer = Join-Path $repoRoot 'scripts\Install-PinnedDotnetSdk.ps1'
$work = Join-Path $env:TEMP ('talvora-pinned-sdk-' + [Guid]::NewGuid().ToString('N'))
$metadataRoot = Join-Path $work 'metadata'
$metadataDir = Join-Path $metadataRoot '11.0'
$metadataPath = Join-Path $metadataDir 'releases.json'
$zip = Join-Path $metadataRoot 'dotnet-sdk-11.0.199-win-x64.zip'
$version = '11.0.199'

function Assert-Case([bool] $Condition, [string] $Message) {
    if (-not $Condition) { throw $Message }
}

function Write-Metadata([string] $Url, [string] $Hash) {
    $data = @{
        releases = @(@{ sdks = @(@{
            version = $version
            files = @(@{ rid = 'win-x64'; name = 'dotnet-sdk-win-x64.zip'; url = $Url; hash = $Hash })
        }) })
    }
    $data | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $metadataPath -Encoding utf8
}

function New-Zip([bool] $IncludeSdk) {
    $source = Join-Path $work 'zip-source'
    if (Test-Path -LiteralPath $source) { Remove-Item -LiteralPath $source -Recurse -Force }
    if (Test-Path -LiteralPath $zip) { Remove-Item -LiteralPath $zip -Force }
    New-Item -ItemType Directory -Path (Join-Path $source "sdk\$version") -Force | Out-Null
    Set-Content -LiteralPath (Join-Path $source 'dotnet.exe') -Value 'fake host'
    if ($IncludeSdk) {
        Set-Content -LiteralPath (Join-Path $source "sdk\$version\dotnet.dll") -Value 'fake SDK'
    }
    [IO.Compression.ZipFile]::CreateFromDirectory($source, $zip)
    return (Get-FileHash -LiteralPath $zip -Algorithm SHA512).Hash
}

function Get-Signature([string] $Root) {
    @(
        Get-ChildItem -LiteralPath $Root -File -Recurse -Force | Sort-Object FullName | ForEach-Object {
            [IO.Path]::GetRelativePath($Root, $_.FullName) + ':' + (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash
        }
    ) -join '|'
}

function Assert-NoLeftovers([string] $Root) {
    Assert-Case (-not (Test-Path -LiteralPath "$Root.staging")) 'Staging folder remained.'
    Assert-Case (-not (Test-Path -LiteralPath "$Root.download")) 'Download folder remained.'
    Assert-Case (-not (Test-Path -LiteralPath "$Root.old")) 'Old folder remained.'
}

function Assert-Refused([string] $Name, [string] $RequestedVersion, [string] $ExpectedMessage) {
    $root = Join-Path $work $Name
    New-Item -ItemType Directory -Path (Join-Path $root 'sdk\11.0.150') -Force | Out-Null
    Set-Content -LiteralPath (Join-Path $root 'sdk\11.0.150\dotnet.dll') -Value 'old SDK'
    @{ version = '11.0.150'; sha512 = ('a' * 128) } | ConvertTo-Json -Compress |
        Set-Content -LiteralPath (Join-Path $root '.talvora-sdk.json') -Encoding utf8
    $before = Get-Signature $root
    $errorText = ''
    try { & $installer -Version $RequestedVersion -InstallRoot $root -OfflineMetadataRoot $metadataRoot | Out-Null }
    catch { $errorText = $_.Exception.Message }
    Assert-Case ($errorText.Contains($ExpectedMessage)) "$Name expected $ExpectedMessage; got: $errorText"
    Assert-Case ((Get-Signature $root) -ceq $before) "$Name changed the old root."
    Assert-NoLeftovers $root
    Write-Output "PASS $Name"
}

try {
    Assert-Case (Test-Path -LiteralPath $installer -PathType Leaf) 'Install-PinnedDotnetSdk.ps1 is missing.'
    New-Item -ItemType Directory -Path $metadataDir -Force | Out-Null
    $hash = New-Zip $true
    Write-Metadata $zip $hash
    $root = Join-Path $work 'fresh-install'
    $receipt = @(& $installer -Version $version -InstallRoot $root -OfflineMetadataRoot $metadataRoot)
    Assert-Case ($receipt -ccontains "SDK $version installed (.dotnet, SHA-512 verified)") 'Install receipt missing.'
    $marker = Get-Content -LiteralPath (Join-Path $root '.talvora-sdk.json') -Raw | ConvertFrom-Json
    Assert-Case ($marker.version -ceq $version -and $marker.sha512 -eq $hash) 'Wrong SDK marker.'
    Assert-Case (Test-Path -LiteralPath (Join-Path $root "sdk\$version\dotnet.dll") -PathType Leaf) 'SDK missing.'
    Assert-NoLeftovers $root
    Write-Output 'PASS fresh-install'

    Remove-Item -LiteralPath $zip
    $receipt = @(& $installer -Version $version -InstallRoot $root -OfflineMetadataRoot $metadataRoot)
    Assert-Case ($receipt -ccontains "SDK $version ready (.dotnet)") 'Ready receipt missing.'
    Write-Output 'PASS ready-without-network'

    $hash = New-Zip $true
    Write-Metadata $zip ('0' * 128)
    Assert-Refused 'hash-mismatch' $version "SHA-512 mismatch for dotnet-sdk-$version-win-x64.zip."
    Write-Metadata $zip $hash
    Assert-Refused 'unknown-version' '11.0.198' "SDK 11.0.198 is not in Microsoft's release metadata for 11.0."
    Write-Metadata 'https://example.com/dotnet-sdk.zip' $hash
    Assert-Refused 'foreign-url' $version 'https://example.com/dotnet-sdk.zip is not an official .NET download.'
    $hash = New-Zip $false
    Write-Metadata $zip $hash
    Assert-Refused 'archive-without-sdk' $version "The archive does not contain sdk\$version."
    Write-Output 'PINNED_SDK_INSTALL_GREEN cases=6'
}
finally {
    if (Test-Path -LiteralPath $work) { Remove-Item -LiteralPath $work -Recurse -Force }
}
