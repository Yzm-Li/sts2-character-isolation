$ErrorActionPreference='Stop'
$bin=(Resolve-Path "$PSScriptRoot/bin/Release/netcoreapp9.0").Path
foreach($lib in '0Harmony','GodotSharp','sts2','Sts2CharacterIsolation'){[void][Reflection.Assembly]::LoadFrom("$bin/$lib.dll")}
$roles=[Sts2CharacterIsolation.ModEntry].GetNestedType('Roster',[Reflection.BindingFlags]'NonPublic').GetField('Owners',[Reflection.BindingFlags]'Static,NonPublic').GetValue($null)
$roles.Clear()
foreach($r in 'ExampleA','ExampleB','roleC','RoleD'){[void]$roles.Add($r)}
$checks=0
foreach($owner in 'Vanilla','ExampleA','ExampleB','RoleD','roleC'){
  foreach($source in 'Vanilla','ExampleA','ExampleB','OnlyRooms','RoomPack2','UnrelatedContent','ExtraRooms','ExtraChapter','ExtraEvents','ExtraMap','RoleD','ROLEC'){
   $expected=($source -notin 'ExampleA','ExampleB','roleC','RoleD' -or $source -eq $owner)
   if([Sts2CharacterIsolation.ModEntry]::IsAllowed($owner,$source) -ne $expected){throw "$owner/$source"}
   $checks++
  }
}
if(![Sts2CharacterIsolation.ModEntry]::IsAllowed('RoleD','ExtraChapter')){throw 'Independent ExtraChapter rejected'}
[void]$roles.Add('ExtraChapter')
if([Sts2CharacterIsolation.ModEntry]::IsAllowed('RoleD','ExtraChapter')){throw 'Mod name overrode registration'}
[void]$roles.Add('RoleWithOwnFourthAct')
if(![Sts2CharacterIsolation.ModEntry]::IsAllowed('RoleWithOwnFourthAct','RoleWithOwnFourthAct')){throw 'Own fourth act rejected'}
foreach($other in 'Vanilla','RoleD','roleC','ExampleA'){
 if([Sts2CharacterIsolation.ModEntry]::IsAllowed($other,'RoleWithOwnFourthAct')){throw "Fourth act leaked to $other"}
}
$roles.Clear()
"PASS $checks chapter comparisons and independent/character registration switch"
