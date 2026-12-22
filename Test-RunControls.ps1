# Offline controls for the audit reader. Uses only synthetic records.
$ErrorActionPreference='Stop'
$sample=@'
0   0 ready 3
0   0 roster CHARACTER.A Pack
0   0 roster CHARACTER.B Other
0   0 roster CHARACTER.C Pack
0 CHARACTER.A seed 0 begin Pack scenario=test
0 CHARACTER.A seed 1 item deck CARD.ONE Pack
0 CHARACTER.A seed 1 item cardOffer CARD.ONE Pack
0 CHARACTER.A seed 1 item relic RELIC.ONE Pack
0 CHARACTER.A seed 1 item relicOffer RELIC.TWO Vanilla
0 CHARACTER.A seed 2 item event EVENT.ONE Shared
0 CHARACTER.A seed 3 cleared ACT.ONE 2 Event EVENT.ONE Shared options=1
0 CHARACTER.A seed 3 item encounter ENCOUNTER.ONE Shared
0 CHARACTER.A seed 3 cleared ACT.ONE 3 Boss ENCOUNTER.ONE Shared reward=True
0 CHARACTER.A seed 3 OnEnded victory=True
0 CHARACTER.A seed 3 result win=True plays=1 turns=1 foreign=0 unresolved=0 executed=1 missing=
'@
$table=@'
class|role|roleOwner|item|owner|assembly
assembly|-|Pack|-|-|Example
model|-|-|CARD.ONE|@Example, Version=1|Example
model|-|-|RELIC.ONE|Pack|Example
model|-|-|EVENT.ONE|Shared|Shared
model|-|-|ENCOUNTER.ONE|Shared|Shared
pool|CHARACTER.A|Pack|CARD.ONE|Pack|Example
pool|CHARACTER.A|Pack|RELIC.ONE|Pack|Example
pool|CHARACTER.C|Pack|RELIC.ONE|Pack|Example
'@
$log=New-TemporaryFile
$registry=New-TemporaryFile
function Test-Sample($data,$registration,$expected){
    Set-Content -LiteralPath $log.FullName -Value $data
    Set-Content -LiteralPath $registry.FullName -Value $registration.Replace('|',"`t")
    try {
        $result=& "$PSScriptRoot/Test-RunIsolation.ps1" -Log $log.FullName -Ownership $registry.FullName
    } catch {
        if($expected -and $_.Exception.Message -match $expected){return}
        throw
    }
    if($expected -or $result.Bosses -ne 1 -or $result.Events -ne 1){throw 'Unexpected audit result'}
}
try {
    Test-Sample $sample $table $null
    foreach($kind in 'cardOffer','relicOffer','event','encounter'){
        $bad=$sample -replace "item $kind (\S+) \S+",('item '+$kind+' $1 Other')
        Test-Sample $bad $table 'Unexpected source'
    }
    Test-Sample $sample ($table.Replace('pool|CHARACTER.A|Pack|CARD','pool|CHARACTER.C|Pack|CARD')) 'another character'
    Test-Sample ($sample.Replace('victory=True','victory=False')) $table 'Incomplete run'
    Test-Sample ($sample.Replace('EVENT.ONE Shared','EVENT.ONE Vanilla')) $table 'Registry mismatch'
    'PASS valid shared content and seven negative controls'
} finally {
    Remove-Item -LiteralPath $log.FullName,$registry.FullName
}
