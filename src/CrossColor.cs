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

    static MethodInfo RewardBody(Type type, string method)
    {
        var target = AccessTools.DeclaredMethod(type, method);
        var machine = target.GetCustomAttribute<AsyncStateMachineAttribute>()?.StateMachineType;
        return machine == null ? target : AccessTools.DeclaredMethod(machine, "MoveNext");
    }

    static void HookCrossColor()
    {
        GuardFinalRolls();
        GuardKaleidoscopeReroll();
        Hook(typeof(Kaleidoscope),"IsAllowedAtNeow",nameof(CheckKaleidoscope),new[]{typeof(Player)});
        foreach(var (type,method) in new[]{
            (typeof(Kaleidoscope),"AfterObtained"), (typeof(ColorfulPhilosophers),"GenerateInitialOptions"),
            (typeof(Orobas),"GenerateInitialOptions"), (typeof(BlitzMerchantPrismaticCardRewardEntry),".ctor")} )
        {
            try {
                MethodBase target=method==".ctor" ? AccessTools.Constructor(type,new[]{typeof(Player)})! : RewardBody(type,method);
                // Append to the produced sequence, not between Player.UnlockState and the getter.
                // Hora can still replace the original pair when Harmony reapplies its transpilers.
                Patch.Value.Patch(target, transpiler: new HarmonyMethod(typeof(ModEntry), nameof(FilterRewardSources)) {priority=Priority.First});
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
    static IEnumerable<CodeInstruction> FilterRewardCards(IEnumerable<CodeInstruction> instructions,MethodBase __originalMethod)
    {
        var code=instructions.ToList();
        var filter=AccessTools.DeclaredMethod(typeof(ModEntry),nameof(VanillaReward));
        var rerollTag=AccessTools.DeclaredMethod(typeof(ModEntry),nameof(TagKaleidoscopeReroll));
        if(code.Any(op=>op.Calls(filter)||op.Calls(rerollTag)))return code;
        var owner=RewardOwner(__originalMethod)?.Name;
        int expected=owner==nameof(Kaleidoscope) ? 2 : owner is nameof(SeaGlass) or nameof(ColorfulPhilosophers) ? 3 : 1;
        var sites=code.FindAll(op=>op.operand is MethodBase method && method.DeclaringType==filter.ReturnType &&
            (op.opcode==OpCodes.Newobj || (op.opcode==OpCodes.Call && method.IsStatic &&
                (method.Name==nameof(CardCreationOptions.ForNonCombatWithUniformOdds) ||
                 method.Name==nameof(CardCreationOptions.ForNonCombatWithDefaultOdds)))));
        if(sites.Count!=expected)return RewardIlMismatch(__originalMethod,"options",code);
        var reroll=owner==nameof(Kaleidoscope) ? sites.Where(op=>op.operand is MethodInfo m &&
            m.Name==nameof(CardCreationOptions.ForNonCombatWithDefaultOdds)).ToArray() : [];
        if(owner==nameof(Kaleidoscope) && reroll.Length!=1)return RewardIlMismatch(__originalMethod,"reroll options",code);
        var matched=sites.ToHashSet();
        return WidenBranches(code.SelectMany(op=>matched.Contains(op) ?
            new[]{op,new CodeInstruction(OpCodes.Call,reroll.Length==1 && op==reroll[0] ? rerollTag : filter)} : new[]{op}));
    }

    static Type? RewardOwner(MethodBase body) => body.Name=="MoveNext" ? body.DeclaringType?.DeclaringType : body.DeclaringType;

    static CardCreationOptions VanillaReward(CardCreationOptions options)
    {
        if(probing || Active() == null)return options;
        if(!RewardIlState.FinalCandidatesReady)throw new InvalidOperationException("Cross-color reward unavailable: final candidate guard is not installed");
        var match = options.CardPoolFilter;
        Func<CardModel,bool> required=card=>card.GetType().Assembly==typeof(CardModel).Assembly &&
            (match==null || match(card));
        CrossFilters.AddOrUpdate(options,required);
        return options.WithFilter(required);
    }

    // Leave UnlockState, character selection and Kaleidoscope's unlock count
    // untouched. Keep the original getter call for other mods' transpilers.
    static IEnumerable<CodeInstruction> FilterRewardSources(IEnumerable<CodeInstruction> instructions, MethodBase __originalMethod)
    {
        var code=instructions.ToList();
        var owner=RewardOwner(__originalMethod);
        var unlock=owner?.Assembly.GetType("MegaCrit.Sts2.Core.Unlocks.UnlockState");
        var player=owner?.Assembly.GetType("MegaCrit.Sts2.Core.Entities.Players.Player");
        if(unlock==null || player==null)return RewardIlMismatch(__originalMethod,"source owner",code);
        var pools=AccessTools.PropertyGetter(unlock,nameof(UnlockState.CharacterCardPools));
        var heroes=AccessTools.PropertyGetter(unlock,nameof(UnlockState.Characters));
        var filter=AccessTools.DeclaredMethod(typeof(ModEntry),nameof(VanillaSources));
        if(code.Any(op=>op.operand is MethodInfo m && m.IsGenericMethod && m.GetGenericMethodDefinition()==filter))return code;
        var rule=owner?.Name switch {
            nameof(ColorfulPhilosophers)=>SourceRule.ThreePerRarity,
            nameof(Orobas)=>SourceRule.FivePerRarity,
            nameof(BlitzMerchantPrismaticCardRewardEntry)=>SourceRule.ThreeCards,
            _=>SourceRule.OneCard
        };
        int index=-1;
        Type? type=null;
        for(int i=0;i<code.Count;i++){
            var op=code[i];
            var producer=op.operand as MethodInfo;
            var source=producer!=null && (op.Calls(pools) || op.Calls(heroes) ||
                IsHoraSource(op,producer,player,pools.ReturnType,heroes.ReturnType)) ? producer.ReturnType.GetGenericArguments()[0] : null;
            if(source==null)continue;
            if(index>=0)return RewardIlMismatch(__originalMethod,"source",code);
            index=i;
            type=source;
        }
        if(type==null)return RewardIlMismatch(__originalMethod,"source",code);
        code.InsertRange(index+1,new[]{new CodeInstruction(OpCodes.Ldc_I4,(int)rule),
            new CodeInstruction(OpCodes.Call,filter.MakeGenericMethod(type))});
        return WidenBranches(code);
    }

    // If another Harmony ordering has already applied Hora, wrap its verified
    // producer result instead. No reference to or invocation of Hora is needed.
    static bool IsHoraSource(CodeInstruction op,MethodInfo m,Type player,Type pools,Type heroes)
    {
        if(op.opcode!=OpCodes.Call || !m.IsStatic || m.DeclaringType?.FullName!="Hora.HoraCode.Patches.HoraCardAvailability" ||
           m.DeclaringType.Assembly.GetName().Name!="Hora")return false;
        return (m.Name=="GetCharacterCardPools" && m.ReturnType==pools || m.Name=="GetCharactersForCards" && m.ReturnType==heroes) &&
            m.GetParameters() is [var arg] && arg.ParameterType==player;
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
        var run=player.RunState;
        foreach(var card in pool.GetUnlockedCards(player.UnlockState,run.CardMultiplayerConstraint).DistinctBy(c=>c.Id)){
            if(!StandardCard(card) || !card.IsAllowedInRun(run))continue;
            switch(card.Rarity){
                case CardRarity.Common: common++;break;
                case CardRarity.Uncommon: uncommon++;break;
                case CardRarity.Rare: rare++;break;
            }
            if(Enough(rule,common,uncommon,rare))return true;
        }
        return false;
    }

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
        if(probing || !TryGetRunIsolation(out var context))return unlocked;
        var player=context.Player;
        return unlocked.Distinct().Where(model => model switch {
            CharacterModel character => character.GetType().Assembly==typeof(CharacterModel).Assembly &&
                Usable(player,character.CardPool,rule),
            CardPoolModel pool => Usable(player,pool,rule),
            _ => false
        });
    }
}
