param(
    [Parameter(Mandatory)] [string] $ReleasesJson,
    [Parameter(Mandatory)] [ValidateRange(1, 100)] [int] $Keep,
    [Parameter(Mandatory)] [string] $ProtectTag
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$releases = @(ConvertFrom-Json -InputObject $ReleasesJson |
    Where-Object { -not $_.isDraft -and $_.tagName -cmatch '^v0\.0\.[0-9]{1,5}\.[0-9]{1,5}\z' } |
    Sort-Object { [version]$_.tagName.Substring(1) } -Descending)
@($releases | Select-Object -Skip $Keep | ForEach-Object tagName | Where-Object { $_ -cne $ProtectTag })
