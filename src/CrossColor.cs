using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Merchant;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Events;
using MegaCrit.Sts2.Core.Models.Relics;
using MegaCrit.Sts2.Core.Unlocks;

namespace Sts2CharacterIsolation;

public static partial class ModEntry
{
    // These effects pick a source before they generate any cards. Filtering
    // individual cards afterwards can leave an empty reward or a dead option.
    static IEnumerable<MethodBase> CrossColorTargets()
    {
        var pickup = AccessTools.DeclaredMethod(typeof(Kaleidoscope), nameof(Kaleidoscope.AfterObtained));
        var machine = pickup.GetCustomAttribute<AsyncStateMachineAttribute>()?.StateMachineType;
        yield return machine == null ? pickup : AccessTools.DeclaredMethod(machine, "MoveNext");
        yield return AccessTools.DeclaredMethod(typeof(ColorfulPhilosophers), "GenerateInitialOptions");
        yield return AccessTools.DeclaredMethod(typeof(Orobas), "GenerateInitialOptions");
        yield return AccessTools.Constructor(typeof(BlitzMerchantPrismaticCardRewardEntry), new[]{typeof(Player)});
    }

    static void HookCrossColor()
    {
        foreach(var target in CrossColorTargets()){
            try {
                Patch.Value.Patch(target, transpiler: new HarmonyMethod(typeof(ModEntry), nameof(FilterRewardSources)) {priority=Priority.Last});
            } catch(Exception e){Log($"FAILED cross-color {target?.DeclaringType?.Name} {e.Message}");}
        }
    }

    // Leave UnlockState, character selection and Kaleidoscope's unlock count
    // untouched. Keep the original getter call for other mods' transpilers.
    static IEnumerable<CodeInstruction> FilterRewardSources(IEnumerable<CodeInstruction> instructions)
    {
        var pools = AccessTools.PropertyGetter(typeof(UnlockState), nameof(UnlockState.CharacterCardPools));
        var heroes = AccessTools.PropertyGetter(typeof(UnlockState), nameof(UnlockState.Characters));
        int sites = 0;
        foreach(var op in instructions){
            yield return op;
            Type? type = op.Calls(pools) ? typeof(CardPoolModel) : op.Calls(heroes) ? typeof(CharacterModel) : null;
            if(type == null) continue;
            sites++;
            var filter = AccessTools.DeclaredMethod(typeof(ModEntry), nameof(VanillaSources)).MakeGenericMethod(type);
            yield return new CodeInstruction(OpCodes.Call, filter);
        }
        if(sites != 1) throw new InvalidOperationException($"Expected one cross-color source, found {sites}");
    }

    static IEnumerable<T> VanillaSources<T>(IEnumerable<T> unlocked) where T : AbstractModel
    {
        if(probing || Active() == null) return unlocked;
        return unlocked.Where(model => model != null && model.GetType().Assembly == typeof(AbstractModel).Assembly).Distinct();
    }
}
