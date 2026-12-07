$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$repoRoot = Split-Path -Parent $PSScriptRoot
$trayProject = Join-Path $repoRoot 'src\Talvora.Tray\Talvora.Tray.csproj'
$trayOutput = Join-Path $repoRoot 'src\Talvora.Tray\bin\Release\net10.0-windows\win-x64'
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

& dotnet build $trayProject -c Release -p:UseSharedCompilation=false --nologo
if ($LASTEXITCODE -ne 0) {
    throw "Talvora.Tray Release build failed with exit code $LASTEXITCODE."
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

$assemblyPath = Join-Path $trayOutput 'Talvora.Tray.dll'
$assembly = [Reflection.Assembly]::LoadFrom($assemblyPath)
$type = $assembly.GetType(
    'Talvora.Tray.GiteaTrayClient',
    $true)
$method = $type.GetMethod(
    'BuildLifecycleScript',
    [Reflection.BindingFlags]'NonPublic,Static')
if ($null -eq $method) {
    throw 'Gitea BuildLifecycleScript method was not found.'
}

$stopScript = [string]$method.Invoke(
    $null,
    @('stop'))

$tokens = $null
$parseErrors = $null
[void][Management.Automation.Language.Parser]::ParseInput(
    $stopScript,
    [ref]$tokens,
    [ref]$parseErrors)
if ($parseErrors.Count -gt 0) {
    throw "Embedded Gitea stop script parse failed: $($parseErrors[0].Message)"
}

foreach ($required in @(
    'Add-OwnedTaskProcesses',
    '$process.ExecutablePath',
    '$action.Execute',
    '$action.Arguments',
    '$_.ParentProcessId',
    'Stop-ScheduledTask',
    'Stop-Process -Id $processId -Force',
    '$ownedAlive.Count -eq 0',
    'OwnedProcesses=',
    "Stop-ServiceIfRunning -Name 'caddy'",
    "Stop-ServiceIfRunning -Name 'gitea'"
)) {
    Assert-Contract (
        $stopScript.Contains($required)
    ) "Embedded Gitea stop script is missing '$required'."
}

$captureIndex = $stopScript.IndexOf(
    'Add-OwnedTaskProcesses',
    [StringComparison]::Ordinal)
$taskStopIndex = $stopScript.IndexOf(
    'Stop-ScheduledTask',
    $captureIndex,
    [StringComparison]::Ordinal)
$processStopIndex = $stopScript.IndexOf(
    'Stop-Process -Id $processId -Force',
    $taskStopIndex,
    [StringComparison]::Ordinal)
$terminalIndex = $stopScript.IndexOf(
    '$ownedAlive.Count -eq 0',
    $processStopIndex,
    [StringComparison]::Ordinal)

Assert-Contract (
    $captureIndex -ge 0 -and
    $taskStopIndex -gt $captureIndex -and
    $processStopIndex -gt $taskStopIndex -and
    $terminalIndex -gt $processStopIndex
) 'Gitea task stop ordering must capture owned roots/children before task stop, terminate tracked processes, and verify no owned process remains.'

foreach ($operation in @('start', 'stop', 'restart', 'repair-mcp', 'repair-tunnel')) {
    $legacyScript = [string]$method.Invoke($null, @($operation))
    $tokens = $null
    $parseErrors = $null
    [void][Management.Automation.Language.Parser]::ParseInput($legacyScript, [ref]$tokens, [ref]$parseErrors)
    Assert-Contract ($parseErrors.Count -eq 0 -and $legacyScript.Contains('Gitea MCP Tunnel')) "Legacy Gitea operation '$operation' must remain valid and retain its tunnel task."
    if ($operation -ne 'repair-tunnel') {
        $localScript = [string]$method.Invoke($null, @("$operation-local"))
        $tokens = $null
        $parseErrors = $null
        [void][Management.Automation.Language.Parser]::ParseInput($localScript, [ref]$tokens, [ref]$parseErrors)
        $expectedLocal = ($legacyScript -split "`n" | Where-Object { -not $_.Contains('Gitea MCP Tunnel') }) -join "`n"
        Assert-Contract (
            $parseErrors.Count -eq 0 -and
            -not $localScript.Contains('Gitea MCP Tunnel') -and
            $localScript -ceq $expectedLocal
        ) "Adopted Gitea operation '$operation-local' must retain only the existing local chain."
    }
}

$legacyMethod = $type.GetMethod('BuildLegacyTunnelScript', [Reflection.BindingFlags]'NonPublic,Static')
Assert-Contract ($null -ne $legacyMethod) 'Gitea legacy tunnel operation builder was not found.'
foreach ($operation in @('legacy-tunnel-stop', 'legacy-tunnel-remove', 'legacy-tunnel-restore')) {
    $migrationScript = [string]$legacyMethod.Invoke($null, @($operation, 'C:\x\tunnel-client.exe'))
    $tokens = $null
    $parseErrors = $null
    [void][Management.Automation.Language.Parser]::ParseInput($migrationScript, [ref]$tokens, [ref]$parseErrors)
    Assert-Contract ($parseErrors.Count -eq 0) "Gitea migration operation '$operation' must parse."
}
$removeScript = [string]$legacyMethod.Invoke($null, @('legacy-tunnel-remove', 'C:\x\tunnel-client.exe'))
Assert-Contract (
    $removeScript.Contains('Unregister-ScheduledTask') -and
    $removeScript.Contains('Gitea-Tunnel.vbs') -and
    $removeScript.Contains('@(Get-ChildItem -LiteralPath $folder -Force).Count -eq 0') -and
    $removeScript.IndexOf('@(Get-ChildItem -LiteralPath $folder -Force).Count -eq 0', [StringComparison]::Ordinal) -lt
        $removeScript.IndexOf('Remove-Item -LiteralPath $folder', [StringComparison]::Ordinal)
) 'Legacy Gitea removal must remove the owned task and launcher, then remove only an empty launcher folder.'

$adoptionSource = Get-Content -LiteralPath (Join-Path $repoRoot 'src\Talvora.Tray\ManagedMcpTunnelProvisioningService.GiteaAdoption.cs') -Raw
foreach ($field in @('SchemaVersion', 'Migration', 'CompletedAtUtc', 'LegacyRoot', 'TaskName',
    'TaskWasPresent', 'TaskWasOwned', 'TaskPreservedBecauseUnowned', 'LocalTunnelStateRemoved')) {
    Assert-Contract ($adoptionSource.Contains($field)) "Gitea adoption marker is missing '$field'."
}
Assert-Contract ($adoptionSource.Contains('gitea-tunnel-adopted-v1')) 'Gitea adoption marker must use its prescribed migration name.'

Write-Output 'GITEA_STOP_CHAIN_TERMINAL_GREEN'
