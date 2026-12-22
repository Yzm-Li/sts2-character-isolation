# Validate a single batch from a local gameplay audit. No game files are read.
param([Parameter(Mandatory)][string]$Log, [ValidateRange(1,10000)][int]$MinimumHeroes=1, [string]$Ownership)
$ErrorActionPreference='Stop'
$lines=Get-Content -LiteralPath $Log
# Match model IDs against the registry separately from the audit observer.
$models=@{}
$registered=@{}
if($Ownership){
    $table=Import-Csv -LiteralPath $Ownership -Delimiter "`t"
    $assemblies=@{}
    foreach($entry in $table){
        if($entry.class -eq 'assembly'){ $assemblies[$entry.assembly]+=@($entry.roleOwner) }
    }
    function Resolve-Owner([string]$value){
        if(!$value.StartsWith('@')){return $value}
        $name=$value.Substring(1).Split(',')[0]
        $names=@($assemblies[$name]|Sort-Object -Unique)
        if($names.Count -eq 1 -and $names[0]){return $names[0]}
        return $value
    }
    foreach($entry in $table){
        $entry.owner=Resolve-Owner $entry.owner
        $entry.roleOwner=Resolve-Owner $entry.roleOwner
        if($entry.class -eq 'model'){ $models.Add($entry.item,$entry.owner) }
        if($entry.class -eq 'pool' -and $entry.owner -eq $entry.roleOwner -and $entry.owner -ne 'Vanilla'){
            $registered[$entry.item]+=@($entry.role)
        }
        if($entry.class -eq 'error'){ throw 'Incomplete pool registration data' }
    }
    if(!$models.Count){throw 'Missing model registry'}
}
$roster=@{}
$expected=0
$results=@()
$hero=$null
$number=0
foreach($line in $lines){
    $number++
    if($line -match '^\S+\s+0 ready (\d+)$'){ $expected=[int]$Matches[1]; continue }
    if($line -match '^\S+\s+0 roster (\S+) (\S+)$'){
        $roster.Add($Matches[1],$Matches[2])
        continue
    }
    if($line -match ' (FOREIGN|UNRESOLVED|REVIEW|interrupted|STOP|abandoned|map-read|CHECK FAIL|CHECK error|incomplete)( |$)'){ throw "Audit failed at line $number" }
    if($line -notmatch '^\S+ (CHARACTER\.\S+) \S+ \d+ (.+)$'){ continue }
    $id,$record=$Matches[1],$Matches[2]
    if($record -match '^begin (\S+) '){
        if($hero -or !$expected -or $roster.Count -ne $expected -or $roster[$id] -ne $Matches[1]){ throw 'Missing roster or unfinished run' }
        $hero=$id
        $owner=$roster[$hero]
        $observed=@{}
        $events=$bosses=$checked=0
        $victory=$false
        $route=if($record -match ' scenario=(all-keys|no-blue)$'){$Matches[1]}else{''}
        $held=@()
        $unlocked=$entered=$heart=$denied=$false
        $checks=@{}
        continue
    }
    if(!$hero -or $id -ne $hero){throw "Unexpected character $id"}
    if($record -match '^(?:item |planned \S+ )(\S+) (\S+) (\S+)$'){
        $kind,$model,$source=$Matches[1],$Matches[2],$Matches[3]
        if($source.StartsWith('@') -or ($source -ne 'Vanilla' -and $source -ne $owner -and $source -in $roster.Values)){
            throw "Unexpected source for $model ($source) in $hero"
        }
        if($Ownership){
            $registryOwner=$models[$model] ?? 'Vanilla'
            if($registryOwner -ne $source){ throw "Registry mismatch for $model in $hero" }
            if($source -eq $owner -and $registered[$model] -and $hero -notin $registered[$model]){
                throw "Model registered to another character in the same pack: $model"
            }
        }
        $checked++
        if($record.StartsWith('item ')){
            if(!$observed.ContainsKey($kind)){ $observed[$kind]=@{} }
            $observed[$kind][$model]=$true
        }
    } elseif($record -match '^(item|planned) '){throw 'Malformed observation'}
    elseif($route -and $record -like 'CHECK PASS *'){
        $checks[$record.Split(' ')[2]]=$true
    } elseif($route -and $record -like 'HELD *'){
        $held=$record.Substring(5).Split(',')
        if($route -eq 'no-blue' -and 'RELIC.SAPPHIRE_KEY' -in $held){throw 'Unexpected blue key'}
    } elseif($route -and $record -eq 'Act4Heart.KeyDoor.EveryoneHasAllKeys=True'){
        if($route -ne 'all-keys' -or (('RELIC.EMERALD_KEY','RELIC.SAPPHIRE_KEY','RELIC.RUBY_KEY' | Where-Object {$_ -notin $held}))){throw 'Invalid unlock'}
        $unlocked=$true
    } elseif($route -and $record -match '^KeyDoor select .*\.DELUSION$'){
        if($route -ne 'no-blue' -or 'RELIC.EMERALD_KEY' -notin $held -or 'RELIC.RUBY_KEY' -notin $held){throw 'Invalid denial'}
        $denied=$true
    } elseif($route -and $record -like 'entered ACT.THE_ENDING ENCOUNTER.CORRUPT_HEART_BOSS *'){
        if(!$unlocked -or $victory){throw 'Unexpected heart room'}
        $entered=$true
    } elseif($route -and $record -like 'HEART BOSS entered *'){
        if(!$entered -or $record -ne 'HEART BOSS entered ENCOUNTER.CORRUPT_HEART_BOSS allKeys=True'){throw 'Invalid heart entry'}
        $heart=$true
    } elseif($record -match '^cleared \S+ \d+ (Event|Boss) (\S+) '){
        $type,$model=$Matches[1],$Matches[2]
        if($type -eq 'Boss'){
            if(!$observed.encounter[$model]){throw "Unobserved boss $model"}
            $bosses++
        } elseif($observed.event -and $observed.event[$model]){ $events++ }
    } elseif($record -eq 'OnEnded victory=True' -or $record -like 'OnEnded victory=True *'){
        if($route -and !($heart -or $denied)){throw 'Missing route evidence'}
        $victory=$true
    } elseif($record -like 'complete *'){
        if(!$route -or !$victory -or $record -notmatch '^complete win=True .* issues=0 executed=[1-9]\d* keysOk=(True|False) heart=(True|False) door=(True|False)$'){throw 'Incomplete route'}
        if($Matches[1] -ne "$unlocked" -or $Matches[2] -ne "$heart" -or ($denied -and $Matches[3] -ne 'True')){throw 'Inconsistent route'}
        if($heart -and (!$observed.encounter -or !$observed.encounter['ENCOUNTER.CORRUPT_HEART_BOSS'])){throw 'Missing heart observation'}
        if(!$observed.deck -or !$observed.relic -or !$observed.cardOffer -or !$observed.relicOffer){throw 'Missing rewards'}
        if($owner -ne 'Vanilla' -and @($roster.Values | Where-Object {$_ -eq $owner}).Count -gt 1){
            foreach($test in 'sibling-pool','own-pool','add-card','grant-relic','mixed-rewards','combat-generated'){
                if(!$checks[$test]){throw "Missing sibling check $test"}
            }
        }
        $results+=[pscustomobject]@{Hero=$hero; Route=$route; Heart=$heart; Denied=$denied; Checks=$checked; Challenges=$checks.Count}
        $hero=$null
    } elseif($record -like 'result *'){
        if($route){throw 'Missing route summary'}
        if(!$victory -or $record -notmatch '^result win=True .* foreign=0 unresolved=0 executed=[1-9]\d* missing=\s*$'){throw "Incomplete run for $hero"}
        if(!$events -or !$bosses -or !$observed.relicOffer -or !$observed.deck -or !$observed.relic -or !$observed.cardOffer){throw "Missing gameplay coverage for $hero"}
        $results+=[pscustomobject]@{
            Hero=$hero; Deck=$observed.deck.Count; CardOffers=$observed.cardOffer.Count
            Relics=$observed.relic.Count; RelicOffers=$observed.relicOffer.Count
            Events=$events; Bosses=$bosses; Checks=$checked
        }
        $hero=$null
    }
}
if($hero -or !$results.Count -or @($results.Hero|Sort-Object -Unique).Count -lt $MinimumHeroes){ throw 'Insufficient completed runs' }
$results
