param([Parameter(Mandatory)][string]$Log, [string]$Baseline)
$ErrorActionPreference = 'Stop'
$version = (Get-Content "$PSScriptRoot/Sts2CharacterIsolation.json" -Raw | ConvertFrom-Json).version
$lines = @(Get-Content -LiteralPath $Log | Where-Object { $_ -match '\[Sts2CharacterIsolation\]' })
if (!($lines -like "* v$version active solo hooks=*")) { throw "Missing startup for $version" }
$failures = $lines -match 'FAILED|mismatch|unhooked|probe error|baseline error|ownership incomplete'
if ($failures) { throw ($failures -join [Environment]::NewLine) }
$summary = @($lines -match 'probe complete')
if ($summary.Count -ne 1 -or $summary[0] -notmatch 'probe complete characters=([1-9]\d*) sources=([1-9]\d*) errors=0\s*$') { throw 'Missing, repeated or failed probe' }
$count = [int]$Matches[1]
$rows = @($lines -match ' probe CHARACTER\.')
$heroes = @{}
foreach ($row in $rows) {
    if ($row -notmatch ' probe (CHARACTER\.\S+) owner=') { throw $row }
    $heroes.Add($Matches[1],$true)
    foreach ($kind in 'cards','relics','potions','events','ancients','weak','normal','elite','boss') {
        if ($row -notmatch " $kind=\d+/\d+/0/0(\s|$)") { throw "Mismatch or missing hook for $kind in $row" }
    }
}
if ($heroes.Count -ne $count) { throw 'Incomplete character list' }
if ($Baseline) {
    $previous = @(Get-Content -LiteralPath $Baseline | Where-Object { $_ -match ' probe CHARACTER\.' })
    if (Compare-Object $previous $rows -CaseSensitive) { throw 'Per-character counts differ from baseline' }
}
$summary[0]
"PASS $count characters, $($count * 9) category checks"
