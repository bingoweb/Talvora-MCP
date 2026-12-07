$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$output = & dotnet run --project tests\Talvora.Smoke\Talvora.Smoke.csproj -c Release --no-build -- --storage-maintenance-only 2>&1
if ($LASTEXITCODE -ne 0 -or $output -notcontains 'STORAGE_MAINTENANCE_GREEN') {
    throw "Storage maintenance regression failed: $($output -join [Environment]::NewLine)"
}
Write-Output 'STORAGE_MAINTENANCE_BEHAVIOR_GREEN'
