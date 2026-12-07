$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$repoRoot = Split-Path -Parent $PSScriptRoot
$sourcePath = Join-Path $repoRoot 'src\Talvora.Tray\GiteaTrayClient.cs'

function Assert-Contract {
    param(
        [Parameter(Mandatory = $true)]
        [bool] $Condition,

        [Parameter(Mandatory = $true)]
        [string] $Message
    )

    if (-not $Condition) {
        throw $Message
    }
}

$source = Get-Content -LiteralPath $sourcePath -Raw
$stopStart = $source.IndexOf(
    'public static async Task<GiteaStatus> StopAsync(',
    [StringComparison]::Ordinal)
$restartStart = $source.IndexOf(
    'public static async Task<GiteaStatus> RestartAsync(',
    $stopStart,
    [StringComparison]::Ordinal)
Assert-Contract (
    $stopStart -ge 0 -and
    $restartStart -gt $stopStart
) 'Gitea StopAsync source range was not found.'
$stopBody = $source.Substring(
    $stopStart,
    $restartStart - $stopStart)

Assert-Contract (
    $stopBody.Contains('ProbeStoppedChainAsync(')
) 'Gitea stop must use the dedicated full-chain terminal probe.'
Assert-Contract (
    -not $stopBody.Contains('GetStatusAsync(')
) 'Gitea stop must not reuse normal status early-return semantics.'
Assert-Contract (
    $stopBody.IndexOf('DisconnectExistingAsync(', [StringComparison]::Ordinal) -ge 0 -and
    $stopBody.IndexOf('DisconnectExistingAsync(', [StringComparison]::Ordinal) -lt
        $stopBody.IndexOf('RunPrivilegedScriptAsync(', [StringComparison]::Ordinal)
) 'Adopted Gitea stop must disconnect the managed tunnel before stopping the local chain.'

$probeStart = $source.IndexOf(
    'private static async Task<(bool Success, string Detail)> ProbeStoppedChainAsync(',
    [StringComparison]::Ordinal)
$runScriptStart = $source.IndexOf(
    'internal static async Task<string> RunPrivilegedScriptAsync(',
    $probeStart,
    [StringComparison]::Ordinal)
Assert-Contract (
    $probeStart -ge 0 -and
    $runScriptStart -gt $probeStart
) 'Gitea full-chain stop probe source range was not found.'
$probeBody = $source.Substring(
    $probeStart,
    $runScriptStart - $probeStart)

foreach ($required in @(
    'BackendHealthUrl',
    'ProxyHealthUrl',
    'McpHealthUrl',
    'ProbeTunnelAsync('
)) {
    Assert-Contract (
        $probeBody.Contains($required)
    ) "Gitea full-chain stop probe is missing '$required'."
}

$adoptionSource = Get-Content -LiteralPath (Join-Path $repoRoot 'src\Talvora.Tray\ManagedMcpTunnelProvisioningService.GiteaAdoption.cs') -Raw
foreach ($field in @('SchemaVersion', 'Migration', 'CompletedAtUtc', 'LegacyRoot', 'TaskName',
    'TaskWasPresent', 'TaskWasOwned', 'TaskPreservedBecauseUnowned', 'LocalTunnelStateRemoved')) {
    Assert-Contract ($adoptionSource.Contains($field)) "Gitea adoption marker is missing '$field'."
}
Assert-Contract ($adoptionSource.Contains('gitea-tunnel-adopted-v1')) 'Gitea adoption marker must use its prescribed migration name.'

Write-Output 'GITEA_STOP_CHAIN_TERMINAL_GREEN'
