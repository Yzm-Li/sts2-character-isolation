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
    if(!$expected -and ($result.Heart -or $result.Denied)){return}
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
    $prefix=$sample.Split('0 CHARACTER.A seed 3 OnEnded',[StringSplitOptions]::None)[0].Replace('roster CHARACTER.C Pack','roster CHARACTER.C Third')
    $full=$prefix.Replace('scenario=test','scenario=all-keys')+@"
0 CHARACTER.A seed 4 HELD RELIC.EMERALD_KEY,RELIC.SAPPHIRE_KEY,RELIC.RUBY_KEY
0 CHARACTER.A seed 4 Act4Heart.KeyDoor.EveryoneHasAllKeys=True
0 CHARACTER.A seed 5 entered ACT.THE_ENDING ENCOUNTER.CORRUPT_HEART_BOSS keys=all
0 CHARACTER.A seed 5 HEART BOSS entered ENCOUNTER.CORRUPT_HEART_BOSS allKeys=True
0 CHARACTER.A seed 5 item encounter ENCOUNTER.CORRUPT_HEART_BOSS Vanilla
0 CHARACTER.A seed 6 OnEnded victory=True
0 CHARACTER.A seed 6 complete win=True plays=3 issues=0 executed=3 keysOk=True heart=True door=False
"@
    $partial=$prefix.Replace('scenario=test','scenario=no-blue')+@"
0 CHARACTER.A seed 4 HELD RELIC.EMERALD_KEY,RELIC.RUBY_KEY
0 CHARACTER.A seed 5 KeyDoor select OPTION.DELUSION
0 CHARACTER.A seed 6 OnEnded victory=True
0 CHARACTER.A seed 6 complete win=True plays=3 issues=0 executed=3 keysOk=False heart=False door=True
"@
    Test-Sample $full $table $null
    Test-Sample $partial $table $null
    Test-Sample ($full.Replace('RELIC.RUBY_KEY','RELIC.OTHER')) $table 'Invalid unlock'
    Test-Sample ($full.Replace('entered ACT.','planned ACT.')) $table 'Unexpected source|Registry mismatch|Malformed observation|Invalid heart entry'
    Test-Sample ($full.Replace('HEART BOSS entered','preview')) $table 'Missing route evidence'
    Test-Sample ($full.Replace('roster CHARACTER.C Third','roster CHARACTER.C Pack')) $table 'Missing sibling check'
    Test-Sample ($partial.Replace('RELIC.RUBY_KEY','RELIC.SAPPHIRE_KEY')) $table 'Unexpected blue key'
    Test-Sample ($partial.Replace('DELUSION','OTHER')) $table 'Missing route evidence'
    'PASS shared content, both key routes and thirteen negative controls'
} finally {
    Remove-Item -LiteralPath $log.FullName,$registry.FullName
}
