$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$repoRoot = Split-Path -Parent $PSScriptRoot
$gate = [IO.File]::ReadAllText((Join-Path $repoRoot 'scripts/Invoke-QualityGate.ps1')).Replace([Environment]::NewLine, [string][char]10)
$scanLines = @($gate -split '\n' | Where-Object { $_ -notmatch '^\s*#' -and $_ -match 'modern-tara.*\bscan\b.*--gate' })
if ($scanLines.Count -ne 1) { throw 'D128: the quality gate must contain exactly one modern-tara scan --gate command line.' }
if (-not $scanLines[0].Contains("'--git-safe'") -or
    -not $scanLines[0].Contains("'--json'") -or
    -not $scanLines[0].Contains('artifacts/modern-gate.json') -or
    $scanLines[0] -match '--range|--allow-skipped|--all-lines') {
    throw 'D128: the scan must use the git-safe changed-line gate and write its JSON report without bypasses.'
}

$delivery = $gate.IndexOf("Invoke-QualityCheck 'Delivery'", [StringComparison]::Ordinal)
$modern = $gate.IndexOf("Invoke-QualityCheck 'Modern'", [StringComparison]::Ordinal)
$selected = $gate.IndexOf('$selected =', [StringComparison]::Ordinal)
if ($delivery -lt 0 -or $modern -le $delivery -or $selected -le $modern) {
    throw 'D128: Modern must run after Delivery and before regression selection.'
}
if (-not $gate.Contains('$env:GITHUB_ACTIONS -eq ''true''', [StringComparison]::Ordinal) -or
    -not $gate.Contains("Write-Host 'SKIP Modern (CI: modern-tara eylemi tarar)'", [StringComparison]::Ordinal)) {
    throw 'D128: CI must defer Modern to its dedicated action.'
}

$editorPath = Join-Path $repoRoot '.editorconfig'
if (-not (Test-Path -LiteralPath $editorPath -PathType Leaf)) { throw 'D128: the repository .editorconfig is missing.' }
$editorLines = [IO.File]::ReadAllText($editorPath).Replace([Environment]::NewLine, [string][char]10) -split '\n'
foreach ($line in @(
    'root = true',
    '[*.cs]',
    'csharp_style_namespace_declarations = file_scoped:suggestion',
    'csharp_style_prefer_primary_constructors = true:suggestion',
    'dotnet_style_prefer_collection_expression = when_types_loosely_match:suggestion',
    'csharp_style_implicit_object_creation_when_type_is_apparent = true:suggestion',
    'csharp_style_prefer_switch_expression = true:suggestion',
    'csharp_style_prefer_pattern_matching = true:suggestion',
    'csharp_style_prefer_not_pattern = true:suggestion',
    'csharp_style_pattern_matching_over_as_with_null_check = true:suggestion',
    'csharp_style_pattern_matching_over_is_with_cast_check = true:suggestion',
    'csharp_style_prefer_range_operator = true:suggestion',
    'csharp_style_prefer_index_operator = true:suggestion',
    'csharp_prefer_system_threading_lock = true:suggestion',
    'csharp_style_prefer_simple_property_accessors = true:suggestion',
    'dotnet_style_prefer_is_null_check_over_reference_equality_method = true:suggestion',
    'dotnet_style_collection_initializer = true:suggestion',
    'dotnet_style_coalesce_expression = true:suggestion',
    'dotnet_style_null_propagation = true:suggestion',
    'dotnet_style_prefer_compound_assignment = true:suggestion'
)) {
    if ($editorLines -cnotcontains $line) { throw "D128: .editorconfig is missing: $line" }
}

$workflow = [IO.File]::ReadAllText((Join-Path $repoRoot '.github/workflows/windows-ci.yml')).Replace([Environment]::NewLine, [string][char]10)
$steps = @([regex]::Split($workflow, '(?m)^(?=      - (?:name|uses): )') | Where-Object { $_ -match '^      - ' })
$modernStep = -1
$buildStep = -1
for ($i = 0; $i -lt $steps.Count; $i++) {
    if ($steps[$i] -match '^      - name: Modern constructs on changed lines\n') { $modernStep = $i }
    if ($steps[$i] -match '^      - name: Validate build and all test suites \(including SourceEdit\)\n') { $buildStep = $i }
}
if ($buildStep -lt 0 -or $modernStep -ne ($buildStep + 1)) {
    throw 'D128: the Modern action must immediately follow the full quality gate.'
}
if ($steps[$modernStep] -notmatch "(?m)^        if: steps\.changes\.outputs\.docs_only != 'true'$" -or
    $steps[$modernStep] -notmatch '(?m)^        uses: bingoweb/modern-tara@[0-9a-f]{40} # v[0-9]+\.[0-9]+\.[0-9]+$' -or
    $steps[$modernStep] -match '(?m)^\s+(?:with|version):') {
    throw 'D128: the Modern action must use the docs-only guard and release SHA pin without overriding inputs.'
}

$dependabot = [IO.File]::ReadAllText((Join-Path $repoRoot '.github/dependabot.yml')).Replace([Environment]::NewLine, [string][char]10)
if (-not $dependabot.Contains('dependency-name: "bingoweb/modern-tara"', [StringComparison]::Ordinal)) {
    throw 'D128: Dependabot must not move the modern-tara action pin.'
}

Write-Output 'QUALITY_GATE_MODERN_GREEN'
