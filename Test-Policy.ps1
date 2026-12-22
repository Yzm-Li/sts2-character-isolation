$ErrorActionPreference='Stop'
$bin=(Resolve-Path "$PSScriptRoot/bin/Release/netcoreapp9.0").Path
foreach($lib in '0Harmony','GodotSharp','sts2','Sts2CharacterIsolation'){[void][Reflection.Assembly]::LoadFrom("$bin/$lib.dll")}
# Synthetic pools avoid depending on private game logs.
$items=foreach($source in 'RoleA','RoleB','SharedPack','OtherMod'){
    foreach($kind in 'card','relic','event','boss'){
        [pscustomobject]@{Source=$source;Kind=$kind}
    }
}
$roles=[Sts2CharacterIsolation.ModEntry].GetNestedType('Roster',[Reflection.BindingFlags]'NonPublic').GetField('Owners',[Reflection.BindingFlags]'Static,NonPublic').GetValue($null)
$roles.Clear()
$roster=@("RoleA","RoleB","OtherMod")
foreach($r in $roster){[void]$roles.Add($r)}
foreach($active in 'Vanilla','RoleA'){
 foreach($kind in 'card','relic','event','boss'){
 $sources=@('Vanilla')+@($items|Where-Object Kind -eq $kind|ForEach-Object Source)
 $kept=@($sources|Where-Object {[Sts2CharacterIsolation.ModEntry]::IsAllowed($active,$_)})
 $expected=@($sources|Where-Object {$_ -notin $roster -and $_ -ne 'OtherMod' -or $_ -eq $active})
 if(($kept -join ',') -ne ($expected -join ',') -or ($active -eq 'RoleA' -and $kept.Count -lt 2)){throw "Failed $active $kind"}
 "PASS $active $kind $($kept.Count)/$($sources.Count)"
 }}
$roles.Clear()
