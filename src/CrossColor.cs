using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Merchant;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Events;
using MegaCrit.Sts2.Core.Models.Relics;
using MegaCrit.Sts2.Core.Unlocks;
using MegaCrit.Sts2.Core.Runs;

namespace Sts2CharacterIsolation;

public static partial class ModEntry
{
    // These effects pick a source before they generate any cards. Filtering
    // individual cards afterwards can leave an empty reward or a dead option.
    // The rule also lets us reject a source whose eligible cards cannot satisfy
    // the whole reward, without consuming the game's RNG.
    enum SourceRule { OneCard, ThreeCards, ThreePerRarity, FivePerRarity }

    static IEnumerable<MethodBase> CrossColorTargets()
    {
        var pickup = AccessTools.DeclaredMethod(typeof(Kaleidoscope), nameof(Kaleidoscope.AfterObtained));
        var machine = pickup.GetCustomAttribute<AsyncStateMachineAttribute>()?.StateMachineType;
        yield return machine == null ? pickup : AccessTools.DeclaredMethod(machine, "MoveNext");
        yield return AccessTools.DeclaredMethod(typeof(ColorfulPhilosophers), "GenerateInitialOptions");
        yield return AccessTools.DeclaredMethod(typeof(Orobas), "GenerateInitialOptions");
        yield return AccessTools.Constructor(typeof(BlitzMerchantPrismaticCardRewardEntry), new[]{typeof(Player)});
    }

    static MethodInfo RewardBody(Type type, string method)
    {
        var target = AccessTools.DeclaredMethod(type, method);
        var machine = target.GetCustomAttribute<AsyncStateMachineAttribute>()?.StateMachineType;
        return machine == null ? target : AccessTools.DeclaredMethod(machine, "MoveNext");
    }

    static void HookCrossColor()
    {
        Hook(typeof(Kaleidoscope),"IsAllowedAtNeow",nameof(CheckKaleidoscope),new[]{typeof(Player)});
        foreach(var (type,method) in new[]{
            (typeof(Kaleidoscope),"AfterObtained"), (typeof(ColorfulPhilosophers),"GenerateInitialOptions"),
            (typeof(Orobas),"GenerateInitialOptions"), (typeof(BlitzMerchantPrismaticCardRewardEntry),".ctor")} )
        {
            try {
                MethodBase target=method==".ctor" ? AccessTools.Constructor(type,new[]{typeof(Player)})! : RewardBody(type,method);
                Patch.Value.Patch(target, transpiler: new HarmonyMethod(typeof(ModEntry), nameof(FilterRewardSources)) {priority=Priority.Last});
            } catch(Exception e){Log($"FAILED cross-color {type.Name} {e.Message}");}
        }
        foreach(var (type,method) in new[]{
            (typeof(Kaleidoscope),"AfterObtained"), (typeof(ColorfulPhilosophers),"OfferRewards"),
            (typeof(SeaGlass),"AfterObtained"), (typeof(BlitzMerchantPrismaticCardRewardEntry),"OnTrySelect")}){
            try {
                Patch.Value.Patch(RewardBody(type,method), transpiler:new HarmonyMethod(typeof(ModEntry),nameof(FilterRewardCards)));
            } catch(Exception e){Log($"FAILED cross-color cards {type.Name} {e.Message}");}
        }
    }

    // Constrain only options allocated by the four effects. A vanilla pool
    // can contain mod injections. Preserve each original rarity predicate.
    static IEnumerable<CodeInstruction> FilterRewardCards(IEnumerable<CodeInstruction> instructions)
    {
        var filter = AccessTools.DeclaredMethod(typeof(ModEntry), nameof(VanillaReward));
        int sites = 0;
        foreach(var op in instructions){
            yield return op;
            if(op.operand is not MethodBase method || method.DeclaringType != typeof(CardCreationOptions))continue;
            if(op.opcode != OpCodes.Newobj && !(op.opcode == OpCodes.Call && method.IsStatic &&
                (method.Name == nameof(CardCreationOptions.ForNonCombatWithUniformOdds) ||
                 method.Name == nameof(CardCreationOptions.ForNonCombatWithDefaultOdds))))continue;
            sites++;
            yield return new CodeInstruction(OpCodes.Call, filter);
        }
        if(sites == 0)throw new InvalidOperationException("Missing reward creation options");
    }

    static CardCreationOptions VanillaReward(CardCreationOptions options)
    {
        if(probing || Active() == null)return options;
        var match = options.CardPoolFilter;
        return options.WithFilter(card => card.GetType().Assembly == typeof(CardModel).Assembly &&
            (match == null || match(card)));
    }

    // Leave UnlockState, character selection and Kaleidoscope's unlock count
    // untouched. Keep the original getter call for other mods' transpilers.
    static IEnumerable<CodeInstruction> FilterRewardSources(IEnumerable<CodeInstruction> instructions, MethodBase __originalMethod)
    {
        var pools = AccessTools.PropertyGetter(typeof(UnlockState), nameof(UnlockState.CharacterCardPools));
        var heroes = AccessTools.PropertyGetter(typeof(UnlockState), nameof(UnlockState.Characters));
        var owner=__originalMethod.DeclaringType;
        var rule=owner==typeof(ColorfulPhilosophers) ? SourceRule.ThreePerRarity :
            owner==typeof(Orobas) ? SourceRule.FivePerRarity :
            owner==typeof(BlitzMerchantPrismaticCardRewardEntry) ? SourceRule.ThreeCards :
            SourceRule.OneCard;
        int sites = 0;
        foreach(var op in instructions){
            yield return op;
            Type? type = op.Calls(pools) ? typeof(CardPoolModel) : op.Calls(heroes) ? typeof(CharacterModel) : null;
            if(type == null) continue;
            sites++;
            var filter = AccessTools.DeclaredMethod(typeof(ModEntry), nameof(VanillaSources)).MakeGenericMethod(type);
            yield return new CodeInstruction(OpCodes.Ldc_I4,(int)rule);
            yield return new CodeInstruction(OpCodes.Call, filter);
        }
        if(sites != 1) throw new InvalidOperationException($"Expected one cross-color source, found {sites}");
    }

    static bool StandardCard(CardModel card) =>
        card.GetType().Assembly==typeof(CardModel).Assembly &&
        card.Rarity is CardRarity.Common or CardRarity.Uncommon or CardRarity.Rare;

    static bool Enough(SourceRule rule,int common,int uncommon,int rare) => rule switch {
        SourceRule.OneCard => common+uncommon+rare>=1,
        SourceRule.ThreeCards => common+uncommon+rare>=3,
        SourceRule.ThreePerRarity => common>=3 && uncommon>=3 && rare>=3,
        SourceRule.FivePerRarity => common>=5 && uncommon>=5 && rare>=5,
        _ => false
    };

    // Count canonical cards only. This is intentionally a pure inspection pass
    // so source selection does not roll odds, create card instances, or consume RNG.
    static bool Usable(Player player,CardPoolModel pool,SourceRule rule)
    {
        if(pool.GetType().Assembly!=typeof(CardPoolModel).Assembly)return false;
        int common=0,uncommon=0,rare=0;
        foreach(var card in pool.GetUnlockedCards(player.UnlockState,player.RunState.CardMultiplayerConstraint).DistinctBy(c=>c.Id)){
            if(!StandardCard(card) || !card.IsAllowedInRun(player.RunState))continue;
            switch(card.Rarity){
                case CardRarity.Common: common++;break;
                case CardRarity.Uncommon: uncommon++;break;
                case CardRarity.Rare: rare++;break;
            }
            if(Enough(rule,common,uncommon,rare))return true;
        }
        return false;
    }

    static Player? CurrentPlayer() => RunManager.Instance.DebugOnlyGetState()?.Players is {Count:1} players ? players[0] : null;

    static IEnumerable<CardPoolModel> OtherPools(Player player,SourceRule rule) =>
        player.UnlockState.CharacterCardPools.Distinct()
            .Where(p=>p!=player.Character.CardPool && Usable(player,p,rule));

    static void CheckKaleidoscope(Player __0,ref bool __result)
    {
        if(__result && !probing && Active()!=null)
            __result=OtherPools(__0,SourceRule.OneCard).Take(3).Count()==3;
    }

    static IEnumerable<T> VanillaSources<T>(IEnumerable<T> unlocked,SourceRule rule) where T : AbstractModel
    {
        if(probing || Active() == null) return unlocked;
        var player=CurrentPlayer();
        if(player==null)return unlocked;
        return unlocked.Distinct().Where(model => model switch {
            CharacterModel character => character.GetType().Assembly==typeof(CharacterModel).Assembly &&
                Usable(player,character.CardPool,rule),
            CardPoolModel pool => Usable(player,pool,rule),
            _ => false
        });
    }
}
