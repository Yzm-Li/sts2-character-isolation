# Inspect local game IL without initializing Godot or loading player data.
param([string]$Log)
$ErrorActionPreference='Stop'
$bin=(Resolve-Path "$PSScriptRoot/bin/Release/netcoreapp9.0").Path
foreach($lib in '0Harmony','GodotSharp','sts2','Sts2CharacterIsolation'){[void][Reflection.Assembly]::LoadFrom("$bin/$lib.dll")}
$game=[Reflection.Assembly]::LoadFrom("$bin/sts2.dll")
$root='MegaCrit.Sts2.Core.'
$k=$game.GetType($root+'Models.Relics.Kaleidoscope',$true)
$async=$k.GetNestedTypes(36)|Where-Object Name -like '<AfterObtained>*'
$targets=@(
    $async.GetMethod('MoveNext',54)
    $game.GetType($root+'Models.Events.ColorfulPhilosophers',$true).GetMethod('GenerateInitialOptions',54)
    $game.GetType($root+'Models.Events.Orobas',$true).GetMethod('GenerateInitialOptions',54)
    $game.GetType($root+'Entities.Merchant.BlitzMerchantPrismaticCardRewardEntry',$true).GetConstructors()[0]
)
for($i=0;$i -lt $targets.Count;$i++){
    $getter=if($i -lt 2){'get_CharacterCardPools'}else{'get_Characters'}
    $ops=[HarmonyLib.PatchProcessor]::GetOriginalInstructions($targets[$i])
    $sources=@($ops | Where-Object {$_.operand -is [Reflection.MethodInfo] -and $_.operand.DeclaringType.FullName -eq ($root+'Unlocks.UnlockState') -and $_.operand.Name -in 'get_CharacterCardPools','get_Characters'})
    if($sources.Count -ne 1 -or $sources[0].operand.Name -ne $getter){throw 'Cross-color source call changed'}
}
'PASS four game reward source call sites'
if($Log){
    $lines=Get-Content -LiteralPath $Log
    if($lines -match '^(FAIL|STOP)' -or $lines[-1] -ne 'finished'){throw 'Incomplete device run'}
    $runs=$small=$large=$merchants=0
    foreach($line in $lines){
        if($line -like 'begin *'){
            if($runs -ne $merchants){throw 'Missing result'}
            $runs++
        }elseif($line -eq 'ok groups=2 cards=6'){$small++}
        elseif($line -eq 'ok groups=3 cards=9'){$large++}
        elseif($line -eq 'PASS merchant=20'){
            if($small -ne 4 -or $large -ne 3){throw 'Unexpected reward counts'}
            $small=$large=0
            $merchants++
        }
    }
    if(!$runs -or $runs -ne $merchants -or $small -or $large){throw 'Incomplete coverage'}
    "PASS $runs device runs"
}
