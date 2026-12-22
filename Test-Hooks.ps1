$ErrorActionPreference = 'Stop'
$bin = "$PSScriptRoot/bin/Release/netcoreapp9.0"
foreach ($lib in '0Harmony','GodotSharp','sts2','Sts2CharacterIsolation') {
    [void][Reflection.Assembly]::LoadFrom("$bin/$lib.dll")
}
$scan = [Sts2CharacterIsolation.ModEntry].GetMethod('ConcreteGameTypes',[Reflection.BindingFlags]'Static,NonPublic')
$assembly = [Reflection.Assembly]::LoadFrom("$bin/sts2.dll")
$types = $scan.Invoke($null,@($assembly))
if (!$types.Count -or ($types | Where-Object IsAbstract)) { throw 'Invalid type scan' }
foreach ($pair in 'RelicPoolModel.GetUnlockedRelics','PotionPoolModel.GetUnlockedPotions','EventModel.IsAllowed','ActModel.get_AllEvents','ActModel.GetUnlockedAncients') {
    $name,$method = $pair.Split('.')
    $base = "MegaCrit.Sts2.Core.Models.$name" -as [type]
    if (!$base) { throw $name }
    $old = [HarmonyLib.AccessTools]::GetTypesFromAssembly($base.Assembly)
    function Get-Targets($candidates) {
        foreach ($t in $candidates) {
            if (!$t.IsAbstract -and $base.IsAssignableFrom($t) -and [HarmonyLib.AccessTools]::DeclaredMethod($t,$method,$null,$null)) { $t.FullName }
        }
    }
    $expected = @(Get-Targets $old)
    $actual = @(Get-Targets $types)
    if (($expected -join '|') -cne ($actual -join '|')) { throw $pair }
    "PASS $pair ($($actual.Count) declarations)"
}
