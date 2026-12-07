$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

# S3 put interactive runs under a parent folder the signed-in user cannot read.
# Run the real Rust helper as the current user in a run folder whose parent denies that user.
$repoRoot = Split-Path -Parent $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($env:TALVORA_USER_RUNNER_PATH)) {
    $env:TALVORA_USER_RUNNER_PATH = Join-Path $repoRoot 'src\Talvora.UserRunner\target\release\talvora-user-runner.exe'
}
if (-not [IO.File]::Exists($env:TALVORA_USER_RUNNER_PATH)) {
    throw "talvora-user-runner.exe is missing: $env:TALVORA_USER_RUNNER_PATH; run cargo build --release --locked"
}

$me = [Security.Principal.WindowsIdentity]::GetCurrent().User
# Two closed levels, like C:\ProgramData\Talvora\InteractiveRuns: Windows grants "read attributes" on a folder
# to anyone who may list the folder above it, so one closed level would not reproduce the failure.
$root = Join-Path ([IO.Path]::GetTempPath()) ('Talvora-RunnerParent-' + [Guid]::NewGuid().ToString('N'))
$parent = Join-Path $root 'runs'
$run = Join-Path $parent 'run'
New-Item -ItemType Directory -Path $run | Out-Null
$inherit = [Security.AccessControl.InheritanceFlags]'ContainerInherit,ObjectInherit'
try {
    # Run folder: the user may modify it (as the service grants per run).
    $runSecurity = [Security.AccessControl.DirectorySecurity]::new()
    $runSecurity.SetAccessRuleProtection($true, $false)
    $runSecurity.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($me, 'Modify', $inherit, 'None', 'Allow'))
    [IO.FileSystemAclExtensions]::SetAccessControl([IO.DirectoryInfo]::new($run), $runSecurity)
    $requestPath = Join-Path $run 'request.json'
    [IO.File]::WriteAllText($requestPath, (@{
        Executable = Join-Path $env:SystemRoot 'System32\whoami.exe'
        WorkingDirectory = $repoRoot
        Arguments = @()
        Environment = @{}
        StandardOutputPath = Join-Path $run 'stdout.raw'
        StandardErrorPath = Join-Path $run 'stderr.raw'
        MaximumRawBytes = 1073741824
        CloseStandardInput = $true
        StandardInputPath = $null
    } | ConvertTo-Json), [Text.UTF8Encoding]::new($false))

    # Parent and root: no entry for the user at all (owner keeps WRITE_DAC to restore them in finally).
    foreach ($closed in @($parent, $root)) {
        $closedSecurity = [Security.AccessControl.DirectorySecurity]::new()
        $closedSecurity.SetAccessRuleProtection($true, $false)
        $closedSecurity.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new(
            [Security.Principal.SecurityIdentifier]::new('S-1-5-18'), 'FullControl', $inherit, 'None', 'Allow'))
        [IO.FileSystemAclExtensions]::SetAccessControl([IO.DirectoryInfo]::new($closed), $closedSecurity)
    }

    & $env:TALVORA_USER_RUNNER_PATH run --request $requestPath | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "Interactive helper failed: $LASTEXITCODE" }
    $result = [IO.File]::ReadAllText((Join-Path $run 'result.json')) | ConvertFrom-Json
    if ($result.ExitCode -ne 0 -or $null -ne $result.Error) {
        throw "Interactive helper failed under an unreadable parent: $($result.Error)"
    }
    if ([IO.File]::Exists($requestPath)) { throw 'Interactive helper left its request file behind.' }
    $output = [IO.File]::ReadAllText((Join-Path $run 'stdout.raw')).Trim()
    if ($output -ne ([Security.Principal.WindowsIdentity]::GetCurrent().Name.ToLowerInvariant())) {
        throw "Interactive helper ran as '$output', not as the current user."
    }
}
finally {
    # One security object per folder: an applied DirectorySecurity is not re-persisted on a second folder.
    foreach ($closed in @($root, $parent)) {
        $restore = [Security.AccessControl.DirectorySecurity]::new()
        $restore.SetAccessRuleProtection($true, $false)
        $restore.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($me, 'FullControl', $inherit, 'None', 'Allow'))
        [IO.FileSystemAclExtensions]::SetAccessControl([IO.DirectoryInfo]::new($closed), $restore)
    }
    Remove-Item -LiteralPath $root -Recurse -Force
}

Write-Output 'INTERACTIVE_RUNNER_PARENT_ACCESS_GREEN'
