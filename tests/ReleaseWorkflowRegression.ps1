$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$root = Split-Path -Parent $PSScriptRoot
$path = Join-Path $root '.github/workflows/release.yml'
if (-not (Test-Path -LiteralPath $path -PathType Leaf)) {
    throw 'RL4: release.yml is missing; tag releases have no workflow.'
}
$release = [IO.File]::ReadAllText($path).Replace([Environment]::NewLine, [string][char]10)
$windowsCi = [IO.File]::ReadAllText(
    (Join-Path $root '.github/workflows/windows-ci.yml')).Replace([Environment]::NewLine, [string][char]10)

function Assert-Pattern([string] $Pattern, [string] $Description) {
    if (-not [regex]::IsMatch(
            $release,
            $Pattern,
            [Text.RegularExpressions.RegexOptions]::Multiline -bor
            [Text.RegularExpressions.RegexOptions]::CultureInvariant)) {
        throw "RL4: $Description"
    }
}

Assert-Pattern "(?s)on:\n\s+push:\n\s+tags:\s*\[\s*'v0\.0\.\*\.\*'\s*\]" 'v0.0.*.* tag trigger is missing.'
Assert-Pattern "workflow_dispatch:\s*\n\s+inputs:" 'Manual dispatch is missing.'
Assert-Pattern "version:\s*\n(?:.*\n){0,5}\s+type:\s+string" 'Manual version must be a string.'
Assert-Pattern "commit:\s*\n(?:.*\n){0,5}\s+type:\s+string" 'Manual commit must be a string.'
Assert-Pattern '\^\[0-9a-f\]\{40\}\\z' 'Commit must be a full lowercase SHA.'
Assert-Pattern 'GITHUB_REF\s+-cne\s+''refs/heads/main''' 'Real dispatch must use main.'
Assert-Pattern 'Elle yayın için commit gerekir; main''in son hâli etiket gönderilerek yayımlanır\.' 'Real dispatch must require a commit.'
Assert-Pattern 'build_sha' 'The build SHA must be an output.'
Assert-Pattern 'git\s+checkout\s+--detach' 'The release commit must be checked out.'
Assert-Pattern 'RUNNER_TEMP/release-notes\.md' 'Release notes must be preserved.'
Assert-Pattern 'merge-base\s+--is-ancestor\s+\$env:BUILD_SHA' 'Ancestry must check the build SHA.'
Assert-Pattern '--commit\s+\$env:BUILD_SHA' 'CI must check the build SHA.'
if ($release -cmatch 'is-ancestor\s+\$env:GITHUB_SHA' -or $release -cmatch '--commit\s+\$env:GITHUB_SHA') { throw 'RL4: ancestry and CI must not use GITHUB_SHA.' }
Assert-Pattern "dry_run:\s*\n(?:.*\n){0,5}\s+type:\s+boolean" 'Manual dry_run must be boolean.'
Assert-Pattern 'dry_run:[\s\S]{0,180}default:\s*true' 'Manual dispatch must default to dry run.'
Assert-Pattern '(?s)permissions:\s*\n\s+contents:\s*write\s*\n\s+actions:\s*read' 'Minimal release permissions must be declared.'
Assert-Pattern 'concurrency:\s*\n\s+group: release-' 'Per-tag release concurrency is required.'
Assert-Pattern 'runs-on:\s*windows-latest' 'The release must run on Windows.'
Assert-Pattern 'fetch-depth:\s*0' 'Full checkout history is needed to verify main ancestry.'
Assert-Pattern '\^v0\\\.0\\\.\[0-9\]\{1,5\}\\\.\[0-9\]\{1,5\}\\z' 'Tag-name validation must use ^v0\.0\.[0-9]{1,5}\.[0-9]{1,5}\z.'
Assert-Pattern '\^0\\\.0\\\.\[0-9\]\{1,5\}\\\.\[0-9\]\{1,5\}\\z' 'The selected version must have 0.0.x.x format.'
Assert-Pattern 'git\s+fetch\s+origin\s+main' 'The workflow must fetch main.'
Assert-Pattern 'git\s+merge-base\s+--is-ancestor' 'The released commit must be an ancestor of origin/main.'
Assert-Pattern 'origin/main' 'The ancestry check must be against origin/main.'
Assert-Pattern 'gh\s+run\s+list\s+--workflow\s+windows-ci\.yml\s+--commit' 'The workflow must inspect windows-ci on this commit.'
Assert-Pattern "conclusion[\s\S]{0,700}success" 'A successful CI conclusion is required.'
Assert-Pattern 'GH_TOKEN:' 'GitHub CLI must receive the Actions token.'
Assert-Pattern 'docs/releases/' 'Release notes must be present before publishing.'
Assert-Pattern 'Sürüm notu yok:' 'Missing release notes must fail in Turkish.'
Assert-Pattern 'Build-Windows-Installer\.ps1\s+-ReleaseVersion' 'The canonical installer must receive its release version.'
Assert-Pattern 'SHA256SUMS\.txt' 'The release must contain a SHA256SUMS file.'
Assert-Pattern 'Get-FileHash[\s\S]{0,130}SHA256' 'Checksum must be SHA-256 of the generated installer.'
Assert-Pattern 'ToLowerInvariant\(\)' 'Release checksum must be lowercase.'
Assert-Pattern 'gh\s+release\s+create' 'The release command is missing.'
Assert-Pattern '--title' 'The release must name the version.'
Assert-Pattern '--notes-file' 'The release must use committed release notes.'
Assert-Pattern '--latest' 'The release must be marked latest.'
Assert-Pattern 'if:\s+steps\.release\.outputs\.dry_run\s*!=\s*''true''' 'Real publishing must be skipped in dry runs.'

Assert-Pattern '--verify-tag' 'Publishing must verify the existing tag.'
Assert-Pattern '--notes-file\s+"\$env:RUNNER_TEMP/release-notes\.md"' 'Publishing must use the preserved notes.'
Assert-Pattern 'git\s+fetch\s+origin\s+"\+refs/tags/\$\{tag\}:refs/tags/\$\{tag\}"\s+--no-tags' 'The exact remote tag must be fetched.'
Assert-Pattern 'rev-parse\s+"refs/tags/\$tag\^\{commit\}"' 'The tag must resolve to a commit.'
Assert-Pattern '\$tagged\s+-cne\s+\$commit' 'The tag must point at the selected commit.'
Assert-Pattern 'Elle yayından önce' 'A missing tag must be refused.'
Assert-Pattern 'başka bir commit''i gösteriyor' 'A mismatched tag must be refused.'
Assert-Pattern '\$buildSha\s*=\s*\$commit\s*\?\s*\$commit\s*:\s*\$env:GITHUB_SHA' 'The selected commit must control the build SHA.'
Assert-Pattern '"build_sha=\$buildSha"' 'The selected build SHA must be emitted.'
Assert-Pattern '(?s)name: Require release notes.*name: Check out the release commit.*uses: actions/setup-dotnet.*Build-Windows-Installer\.ps1' 'Notes, checkout, setup and build must run in that order.'
Assert-Pattern 'if:\s+steps\.release\.outputs\.build_sha\s*!=\s*github\.sha' 'Checkout must run when the selected commit differs.'
Assert-Pattern 'Commit biçimi geçersiz' 'Invalid commits must be refused.'
Assert-Pattern 'beklenenden farklı' 'An unexpected checked-out commit must be refused.'
Assert-Pattern 'Copy-Item[^\n]*\$notes[^\n]*RUNNER_TEMP/release-notes\.md' 'Notes must be copied before checkout.'
Assert-Pattern 'group:\s+release-\$\{\{\s*inputs\.version\s*&&\s*format\(''v\{0\}'',\s*inputs\.version\)\s*\|\|\s*github\.ref_name\s*\}\}' 'Manual and tag runs must share the version concurrency group.'
if ([regex]::Matches($release, '\\z''').Count -lt 4) { throw 'RL4: validation patterns must end with \z.' }
if ($release -cmatch '--target') { throw 'RL4: the workflow must never create a tag (no --target).' }

Assert-Pattern 'if \(\$env:GITHUB_EVENT_NAME -eq ''workflow_dispatch'' -and -not \$dryRun\) \{' 'A real dispatch must run the main, commit and tag checks.'
Assert-Pattern '\$dryRun = \$env:GITHUB_EVENT_NAME -eq ''workflow_dispatch'' -and\n\s+\$env:REQUESTED_DRY_RUN -eq ''true''' 'Only a manual run can be a dry run.'
Assert-Pattern 'name: Publish GitHub release\n\s+if:\s+steps\.release\.outputs\.dry_run\s*!=\s*''true''' 'Publishing must be skipped in dry runs.'
Assert-Pattern '\[version\]\$version -le \$newest\[0\]' 'A version not above the newest release must be refused.'
Assert-Pattern 'yeni değil: ' 'The refusal must be Turkish.'
Assert-Pattern '\$tagged -cne \$env:BUILD_SHA' 'Publishing must recheck the tag against the build.'
Assert-Pattern '(?s)name: Keep the release trim selector.*name: Check out the release commit' 'The selector must be kept before the old commit is checked out.'
Assert-Pattern '(?s)name: Publish GitHub release.*name: Keep the newest five releases' 'Trimming must follow publishing.'
Assert-Pattern '-Keep \(\$dryRun \? 4 : 5\) -ProtectTag \$env:RELEASE_TAG' 'Trimming must keep five and protect the new tag.'
Assert-Pattern 'gh release delete \$tag --cleanup-tag --yes' 'An older release goes with its tag.'
Assert-Pattern '::warning::Sürüm yayımlandı ama ' 'A failed deletion must only warn.'
if ($release -cmatch 'DISPATCH_EVENT') { throw 'RL4: the unused DISPATCH_EVENT must go.' }
if ($release -cmatch '\\d') { throw 'RL4: version digits must be [0-9].' }

$selector = Join-Path $root 'scripts/Select-ReleasesToTrim.ps1'
function Get-Trim([string] $Json, [int] $Keep, [string] $Protect) { (@(& $selector -ReleasesJson $Json -Keep $Keep -ProtectTag $Protect)) -join ',' }
if ((Get-Trim '[{"tagName":"v0.0.9.9","isDraft":false},{"tagName":"v0.0.2.1","isDraft":false},{"tagName":"v0.0.10.0","isDraft":false},{"tagName":"v0.0.11.0","isDraft":true},{"tagName":"v0.0.3.0-rc1","isDraft":false},{"tagName":"nightly","isDraft":false}]' 2 'v0.0.10.0') -cne 'v0.0.2.1') {
    throw 'RL4: trim must keep the newest by version and skip drafts and other tags.'
}
if ((Get-Trim '[{"tagName":"v0.0.2.1","isDraft":false},{"tagName":"v0.0.2.0","isDraft":false}]' 1 'v0.0.2.0') -cne '') {
    throw 'RL4: the protected tag must never be selected.'
}
if ((Get-Trim '[]' 5 'v0.0.2.1') -cne '') {
    throw 'RL4: an empty list must select nothing.'
}

$pinPattern = '^(?<action>[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+(?:/[A-Za-z0-9_.-]+)*)@[0-9a-f]{40} # v\d+\.\d+\.\d+$'
$knownPins = @{}
foreach ($workflowText in @($windowsCi, $release)) {
    $usesLines = [regex]::Matches($workflowText, '(?m)^\s*(?:-\s*)?uses:\s*(?<pin>[^\r\n]+)$')
    foreach ($line in $usesLines) {
        $pin = $line.Groups['pin'].Value.Trim()
        $match = [regex]::Match($pin, $pinPattern)
        if (-not $match.Success) {
            throw "RL4: workflow action must use a full SHA and vX.Y.Z comment: $pin"
        }
        $action = $match.Groups['action'].Value
        if ($knownPins.ContainsKey($action) -and $knownPins[$action] -cne $pin) {
            throw "RL4: release and CI must use the same pinned action: $pin"
        }
        $knownPins[$action] = $pin
    }
}

if ([regex]::Matches($release, 'gh\s+release\s+create').Count -ne 1) {
    throw 'RL4: exactly one release command must exist.'
}
if ([regex]::Matches($release, 'SHA256SUMS\.txt').Count -lt 2) {
    throw 'RL4: checksum file must be built and uploaded.'
}
Write-Output 'RELEASE_WORKFLOW_GREEN'
