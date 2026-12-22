# No installed mod IDs required. Exercise unknown packages and shared IDs.
$ErrorActionPreference='Stop'
$bin=(Resolve-Path "$PSScriptRoot/bin/Release/netcoreapp9.0").Path
foreach($lib in '0Harmony','GodotSharp','sts2','Sts2CharacterIsolation'){
 [void][Reflection.Assembly]::LoadFrom("$bin/$lib.dll")
}
$ids=@('Vanilla','@Fallback.A','@Fallback.B')+@(1..60 | ForEach-Object {"new.package.$_"})
$roles=[Sts2CharacterIsolation.ModEntry].GetNestedType('Roster',[Reflection.BindingFlags]'NonPublic').GetField('Owners',[Reflection.BindingFlags]'Static,NonPublic').GetValue($null)
$roles.Clear()
$heroIds=$ids[1..32]
foreach($r in $heroIds){[void]$roles.Add($r)}
$checks=0
foreach($active in $ids){
 foreach($source in $ids){
  $expected=($source -notin $heroIds -or $source -eq $active)
  if([Sts2CharacterIsolation.ModEntry]::IsAllowed($active,$source) -ne $expected){throw "$active $source"}
  $checks++
 }
 if(![Sts2CharacterIsolation.ModEntry]::IsAllowed($active,$active.ToUpperInvariant())){throw $active}
 $checks++
}
$roles.Clear()
"PASS $checks source comparisons"
