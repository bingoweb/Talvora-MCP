$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$repoRoot = Split-Path -Parent $PSScriptRoot

function Read-RepoText {
    param([Parameter(Mandatory = $true)][string] $RelativePath)
    return [IO.File]::ReadAllText(
        (Join-Path $repoRoot $RelativePath),
        [Text.Encoding]::UTF8)
}

function Assert-Contains {
    param(
        [Parameter(Mandatory = $true)][string] $Text,
        [Parameter(Mandatory = $true)][string] $Expected,
        [Parameter(Mandatory = $true)][string] $Contract
    )

    if (-not $Text.Contains($Expected, [StringComparison]::Ordinal)) {
        throw "Control Center repair contract failed: $Contract"
    }
}

function Assert-NotContains {
    param(
        [Parameter(Mandatory = $true)][string] $Text,
        [Parameter(Mandatory = $true)][string] $Expected,
        [Parameter(Mandatory = $true)][string] $Contract
    )

    if ($Text.Contains($Expected, [StringComparison]::Ordinal)) {
        throw "Control Center repair contract failed: $Contract"
    }
}

$repair = Read-RepoText 'src\Talvora.Tray\ControlCenterRepairService.cs'
$actions = Read-RepoText 'src\Talvora.Tray\Views\ShellWindow.UI4.cs'
$tray = Read-RepoText 'src\Talvora.Tray\TrayApplicationContext.cs'
$gitea = Read-RepoText 'src\Talvora.Tray\GiteaTrayClient.cs'
$program = Read-RepoText 'src\Talvora.Tray\Program.cs'

Assert-Contains $repair 'ManagedMcpRepairResult' 'repair returns an inspectable strategy/result contract'
Assert-Contains $repair 'TryRepairWithoutRestartAsync' 'repair attempts a targeted non-restart path first'
Assert-Contains $repair 'ConnectExistingAsync' 'a broken secure tunnel can be repaired without restarting a healthy local MCP'
Assert-Contains $repair 'VerifyReadyAsync' 'repair success is gated by post-repair readiness verification'
Assert-Contains $repair 'kontrollü yeniden başlatma' 'targeted generic repair has an explicit escalation path'
Assert-Contains $repair 'targetedFailure' 'a thrown targeted repair failure is retained for controlled fallback'
Assert-Contains $repair 'escalating to controlled restart' 'a thrown targeted repair failure escalates instead of ending the repair pipeline'
Assert-NotContains $repair 'if (state.Health == ControlCenterHealthState.Offline)' 'an offline overall state does not prevent tunnel-only diagnosis when the local protocol is still healthy'
Assert-Contains $repair 'ManagedMcpSessionState.IsManuallyStopped' 'repair respects an explicit user stop decision'

Assert-Contains $gitea 'DiagnoseRepairAsync' 'Gitea repair diagnoses the failed layer before acting'
Assert-Contains $gitea '"repair-backend"' 'Gitea backend has a targeted repair strategy'
Assert-Contains $gitea '"repair-proxy"' 'Caddy has a targeted repair strategy'
Assert-Contains $gitea '"repair-mcp"' 'Gitea MCP runtime has a targeted repair strategy'
Assert-Contains $gitea '"repair-tunnel"' 'Gitea tunnel has a targeted repair strategy'
Assert-Contains $gitea 'escalating to full chain restart' 'Gitea targeted repair escalates only after readiness remains broken'

$repairStart = $gitea.IndexOf('public static async Task<GiteaRepairOutcome> RepairAsync(', [StringComparison]::Ordinal)
if ($repairStart -lt 0) {
    throw 'Control Center repair contract failed: Gitea repair range was not found'
}
$repairEnd = $gitea.IndexOf('private static async Task<(string? Operation, string Strategy)>', $repairStart, [StringComparison]::Ordinal)
if ($repairEnd -le $repairStart) {
    throw 'Control Center repair contract failed: Gitea repair range was not found'
}
$repairBody = $gitea.Substring($repairStart, $repairEnd - $repairStart)
$escalation = $repairBody.IndexOf('DecideRepairEscalation(', [StringComparison]::Ordinal)
$restart = $repairBody.IndexOf('BuildLifecycleScript("restart")', [StringComparison]::Ordinal)
if ($escalation -lt 0 -or $restart -le $escalation) {
    throw 'Control Center repair contract failed: Gitea chain escalation must be decided before a full restart'
}

$notNeeded = [regex]::Match($repairBody, 'if \(escalation == GiteaRepairEscalation\.NotNeeded\)\s*\{\s*var status = await GetStatusAsync\(cancellationToken\);\s*return new GiteaRepairOutcome\(')
$tunnelOnly = [regex]::Match($repairBody, 'if \(escalation == GiteaRepairEscalation\.TunnelOnlyFailure\)\s*\{[\s\S]*?throw new GiteaTunnelOnlyFailureException\(')
if (-not $notNeeded.Success -or -not $tunnelOnly.Success -or
    $notNeeded.Index -ge $tunnelOnly.Index -or $tunnelOnly.Index -ge $restart) {
    throw 'Control Center repair contract failed: healthy and tunnel-only paths must finish before restart'
}

$probeStart = $gitea.IndexOf('private static async Task<GiteaChainProbe> ProbeChainAsync(', [StringComparison]::Ordinal)
if ($probeStart -lt 0) { throw 'Control Center repair contract failed: Gitea probe range was not found' }
$probeEnd = $gitea.IndexOf('private static', $probeStart + 1, [StringComparison]::Ordinal)
if ($probeEnd -le $probeStart) { throw 'Control Center repair contract failed: Gitea probe range was not found' }
$probeBody = $gitea.Substring($probeStart, $probeEnd - $probeStart)
if ($probeBody -cnotmatch 'new GiteaChainProbe\(backend\.Success,\s*proxy\.Success,\s*mcp\.Success,\s*protocol\.Success,\s*tunnel\.Success\)') {
    throw 'Control Center repair contract failed: all five probe outcomes must be retained'
}
$probeOrder = -1
foreach ($pattern in @('var backend = await ProbeAsync\(BackendHealthUrl', 'var proxy = await ProbeAsync\(ProxyHealthUrl', 'var mcp = await ProbeAsync\(McpHealthUrl', 'var protocol = await ProbeMcpProtocolAsync\(', 'var tunnel = await ProbeTunnelAsync\(')) {
    $probe = [regex]::Match($probeBody, $pattern)
    if (-not $probe.Success -or $probe.Index -le $probeOrder) {
        throw 'Control Center repair contract failed: Gitea probes must run in chain order'
    }
    $probeOrder = $probe.Index
}

$giteaAttemptStart = $tray.IndexOf(
    'if (!_giteaRecoveryState.CanAttempt(nowUtc))',
    [StringComparison]::Ordinal)
$giteaFailure = $tray.IndexOf(
    'var failure = _giteaRecoveryState.RegisterFailure(nowUtc);',
    $giteaAttemptStart,
    [StringComparison]::Ordinal)
if ($giteaAttemptStart -lt 0 -or $giteaFailure -le $giteaAttemptStart) {
    throw 'Control Center repair contract failed: Gitea recovery attempt range was not found'
}
$giteaAttemptBody = $tray.Substring(
    $giteaAttemptStart,
    $giteaFailure - $giteaAttemptStart)
Assert-NotContains $giteaAttemptBody '_giteaRecoveryState.ResetForManualAction()' 'Gitea failure counter is not reset before an automatic repair attempt'
Assert-NotContains $giteaAttemptBody 'ManagedMcpSessionState.ClearManualStop("gitea")' 'automatic repair does not silently override a manual-stop decision'

$trayRecovery = $tray.Substring($giteaAttemptStart)
$tunnelCatch = [regex]::Match($trayRecovery, 'catch \(GiteaTunnelOnlyFailureException ex\)\s*\{')
$generalCatch = $trayRecovery.IndexOf('catch (Exception ex)', [StringComparison]::Ordinal)
if (-not $tunnelCatch.Success -or $generalCatch -le $tunnelCatch.Index) {
    throw 'Control Center repair contract failed: tunnel-only recovery must precede general failure'
}
$tunnelCatchBody = $trayRecovery.Substring($tunnelCatch.Index, $generalCatch - $tunnelCatch.Index)
Assert-Contains $tunnelCatchBody '"recovery:gitea:tunnel-only"' 'tunnel-only recovery retains its own event'
Assert-NotContains $tunnelCatchBody '"recovery:gitea:failed"' 'tunnel-only recovery must not emit the general failure event'

Assert-Contains $tray 'ControlCenterRepairService.RepairAsync' 'automatic managed-MCP recovery uses the same canonical repair engine as Control Center'
Assert-NotContains $tray 'TryRepairGenericWithoutRestartAsync' 'the legacy duplicate repair implementation was removed'
Assert-Contains $actions 'ControlCenterRepairService.RepairAsync' 'the Sorunu düzelt UI action invokes the canonical repair engine'
Assert-Contains $actions 'Sorun tanılanıyor; en az kesintiyle onarım uygulanıyor...' 'detail repair communicates diagnostic-first behavior'
Assert-Contains $program '"--managed-mcp-repair"' 'a deterministic repair command exists for acceptance and operations'

Write-Output 'CONTROL_CENTER_REPAIR_SOURCE_GREEN'
