using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.Potions;
using MegaCrit.Sts2.Core.Hooks;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Random;
using MegaCrit.Sts2.Core.Rewards;

namespace Sts2CharacterIsolation;
public static partial class ModEntry
{
    static void GuardGifts()
    {
        Hook(typeof(RelicCmd),"Obtain",nameof(ObtainRelic),new[]{typeof(RelicModel),typeof(Player),typeof(int)},true);
        Hook(typeof(RelicCmd),"Replace",nameof(ReplaceRelic),null,true);
        Hook(typeof(Player),"AddRelicInternal",nameof(AddRelic),null,true);
        Hook(typeof(Player),"AddPotionInternal",nameof(AddPotion),null,true);
        Hook(typeof(PotionCmd),"TryToProcure",nameof(Procure),new[]{typeof(PotionModel),typeof(Player),typeof(int)},true);
        Hook(typeof(CardPile),"AddInternal",nameof(AddCard),null,true);
        Hook(typeof(CardPileCmd),"Add",nameof(CompleteBatch),new[]{typeof(IEnumerable<CardModel>),typeof(CardPile),
            typeof(CardPilePosition),typeof(AbstractModel),typeof(bool),typeof(bool)},pairedPrefix:nameof(BeginBatch));
        Hook(typeof(CardPileCmd),"AddGeneratedCardsToCombat",nameof(CompleteBatch),pairedPrefix:nameof(BeginGenerated));
        Hook(typeof(CardCmd),"Transform",nameof(Transform),new[]{typeof(IEnumerable<CardTransformation>),typeof(Rng),typeof(CardPreviewStyle)},true);
        Hook(typeof(MegaCrit.Sts2.Core.Hooks.Hook),"ModifyCardBeingAddedToDeck",nameof(ModifiedCard));
    }
    static void GuardRewards()
    {
        Hook(typeof(RewardsSet),"GenerateWithoutOffering",nameof(FinishRewards));
        Hook(typeof(CardReward),"Populate",nameof(TrimCards));
        Hook(typeof(CardSelectCmd),"FromChooseACardScreen",nameof(CardChoices),null,true);
        Hook(typeof(RelicSelectCmd),"FromChooseARelicScreen",nameof(RelicChoices),null,true);
        Hook(typeof(CardSelectCmd),"FromSimpleGridForRewards",nameof(RewardGrid),null,true);
        Hook(typeof(CardSelectCmd),"FromSimpleGrid",nameof(SimpleGrid),null,true);
        Hook(typeof(CardSelectCmd),nameof(CardSelectCmd.FromChooseABundleScreen),nameof(CardBundles),
            new[]{typeof(Player),typeof(IReadOnlyList<IReadOnlyList<CardModel>>),typeof(bool)},true);
    }

    // Obtain<T> casts the result back to T. Return the unowned input without ever
    // running inventory, history, unlock, animation or AfterObtained side effects.
    static bool ObtainRelic(RelicModel __0,Player __1,ref Task<RelicModel> __result)
    {
        if(!Block(__0,"relic",__1))return true;
        __result=Task.FromResult(__0);
        return false;
    }
    static bool ReplaceRelic(RelicModel __0,RelicModel __1,ref Task<RelicModel> __result)
    {
        if(!Block(__1,"replace"))return true;
        __result=Task.FromResult(__0);
        return false;
    }
    static bool AddRelic(Player __instance,RelicModel __0)=>!Block(__0,"inventory",__instance);
    static PotionProcureResult RefusedPotion(PotionModel potion) =>
        new(){potion=potion,success=false,failureReason=PotionProcureFailureReason.NotAllowed};
    static bool AddPotion(Player __instance,PotionModel __0,ref PotionProcureResult __result)
    {
        if(!Block(__0,"slot",__instance))return true;
        __result=RefusedPotion(__0);
        return false;
    }
    static bool Procure(PotionModel __0,Player __1,ref Task<PotionProcureResult> __result)
    {
        if(!Block(__0,"potion",__1))return true;
        __result=Task.FromResult(RefusedPotion(__0));
        return false;
    }
    static bool AddCard(CardPile __instance,CardModel __0)
    {
        // A combat copy of an existing card is not a new grant.
        if(__instance.IsCombatPile && __0.DeckVersion!=null)return true;
        return !Block(__0,"pile");
    }

    sealed record Batch(CardModel[] Cards,bool[] Rejected,int KeptCount,PileType Pile);
    static void BeginBatch(ref IEnumerable<CardModel> __0,CardPile __1,out Batch? __state)
        =>__state=SplitBatch(ref __0,__1.Type);
    static void BeginGenerated(ref IEnumerable<CardModel> __0,PileType __1,out Batch? __state)
        =>__state=SplitBatch(ref __0,__1);
    static Batch? SplitBatch(ref IEnumerable<CardModel> input,PileType pile)
    {
        if(probing || !TryGetRunIsolation(out var context))return null;
        // A one-shot input is already materialized here; reuse that private snapshot.
        var original=input is IReadOnlyList<CardModel> ? null : input.ToArray();
        var list=original ?? (IReadOnlyList<CardModel>)input;
        input=list;
        int count=list.Count,keptCount=count;
        bool[]? rejected=null;
        for(int i=0;i<count;i++){
            var card=list[i];
            if(pile!=PileType.Deck && card.DeckVersion!=null)continue;
            if(!BlockInScope(context.Scope,card,"card"))continue;
            (rejected??=new bool[count])[i]=true;
            keptCount--;
        }
        if(rejected==null)return null;
        original??=list.ToArray(); // host-owned lists can change before the async merge
        input=CopyAccepted(original,rejected,keptCount);
        return new Batch(original,rejected,keptCount,pile);
    }
    static T[] CopyAccepted<T>(T[] items,bool[] rejected,int keptCount)
    {
        if(keptCount==0)return Array.Empty<T>();
        var accepted=new T[keptCount];
        for(int i=0,j=0;i<items.Length;i++){
            if(!rejected[i])accepted[j++]=items[i];
        }
        return accepted;
    }
    static void CompleteBatch(Batch? __state,ref Task<IReadOnlyList<CardPileAddResult>> __result)
    {
        if(__state!=null)__result=Merge(__state,__result);
    }
    static Task<IReadOnlyList<CardPileAddResult>> Merge(Batch batch,Task<IReadOnlyList<CardPileAddResult>> pending) =>
        MergeBatchResults(batch.Cards,batch.Rejected,batch.KeptCount,pending,r=>r.cardAdded,card=>new CardPileAddResult{
            cardAdded=card,oldPile=card.Pile,targetPile=batch.Pile,success=false
        });

    static async Task<IReadOnlyList<TResult>> MergeBatchResults<TCard,TResult>(TCard[] cards,bool[] rejected,int keptCount,
        Task<IReadOnlyList<TResult>> pending,Func<TResult,TCard?> resultCard,Func<TCard,TResult> declined) where TCard:class
    {
        var kept=await pending;
        var result=new TResult[cards.Length];
        // The stock API returns results in input order, and may return none (e.g. combat ended).
        // A complete response may legitimately contain transformed card instances. For a short
        // response only place a result we can identify; don't shift it onto a different input.
        bool complete=kept.Count==keptCount;
        for(int i=0,j=0;i<result.Length;i++){
            var card=cards[i];
            if(!rejected[i] && j<kept.Count && resultCard(kept[j]) is {} added &&
               (complete || ReferenceEquals(added,card))){
                result[i]=kept[j++];
            }else{
                if(!rejected[i] && complete && j<kept.Count)j++;
                result[i]=declined(card);
            }
        }
        return result;
    }
    // Only for private snapshots, never for arrays borrowed from the host.
    static T[] CompactSnapshot<T>(T[] items,Func<T,bool> allowed)
    {
        int kept=0;
        for(int i=0;i<items.Length;i++){
            var item=items[i];
            if(!allowed(item))continue;
            if(i!=kept)items[kept]=item;
            kept++;
        }
        if(kept!=items.Length)Array.Resize(ref items,kept);
        return items;
    }

    static void Transform(ref IEnumerable<CardTransformation> __0)
    {
        if(probing || !TryGetRunIsolation(out var context))return;
        var active=context.Scope;
        var keep=new List<CardTransformation>();
        foreach(var change in __0){
            if(BlockInScope(active,change.Replacement,"transform"))continue;
            if(change.ReplacementOptions is not {} options){keep.Add(change);continue;}
            // Transform can await the host: never share a mutable input with the pending command.
            var allowed=CompactSnapshot(options.ToArray(),m=>!BlockInScope(active,m,"transform-options"));
            if(allowed.Length>0)keep.Add(new CardTransformation(change.Original,allowed));
        }
        __0=keep;
    }
    static void ModifiedCard(CardModel __1,ref CardModel __result)
    {
        if(__result!=__1 && Block(__result,"modify-deck"))__result=__1;
    }

    static void TrimCards(CardReward __instance)
    {
        if(!probing && TryGetRunIsolation(out var context))TrimRewardCards(context.Scope,__instance);
    }
    static void TrimRewardCards(Scope active,CardReward reward)
    {
        if(GameAccessors.Options(reward) is not {} cards)return;
        int kept=0;
        for(int i=0;i<cards.Count;i++){
            var option=cards[i];
            if(BlockInScope(active,option.Card,"reward-card"))continue;
            if(kept!=i)cards[kept]=option;
            kept++;
        }
        if(kept!=cards.Count)cards.RemoveRange(kept,cards.Count-kept);
    }
    static void FinishRewards(RewardsSet __instance,ref Task __result)
    {
        if(!probing && TryGetRunIsolation(out var context) && ReferenceEquals(__instance.Player,context.Player))
            __result=CleanRewards(__instance,__result,context);
    }
    static async Task CleanRewards(RewardsSet set,Task pending,RunIsolation started)
    {
        await pending;
        if(probing || !TryGetRunIsolation(out var current) || !ReferenceEquals(started.State,current.State) ||
           !ReferenceEquals(started.Player,current.Player) || started.Scope.Hero!=current.Scope.Hero ||
           !StringComparer.OrdinalIgnoreCase.Equals(started.Scope.Mod,current.Scope.Mod))return;
        // Run after asynchronous ModifyRewards handlers but before the offer UI.
        // Use the freshly resolved scope once for the entire reward set, including card options.
        var active=current.Scope;
        set.Rewards.RemoveAll(reward=>{
            if(reward is CardReward cards){TrimRewardCards(active,cards);return !cards.IsPopulated;}
            return reward is RelicReward relic && BlockInScope(active,relic.Relic,"reward-relic") ||
                reward is PotionReward potion && BlockInScope(active,potion.Potion,"reward-potion");
        });
    }

    // Check each option once. If nothing is denied keep the original list and avoid a copy.
    static List<T>? RejectOptions<T,TState>(IReadOnlyList<T> options,TState state,Func<TState,T,bool> denied)
    {
        List<T>? kept=null;
        int count=options.Count;
        for(int i=0;i<count;i++){
            var item=options[i];
            if(!denied(state,item)){kept?.Add(item);continue;}
            if(kept!=null)continue;
            kept=new List<T>(count-1);
            for(int j=0;j<i;j++)kept.Add(options[j]);
        }
        return kept;
    }
    static bool TargetScope(Player target,out Scope scope)
    {
        scope=default;
        if(probing || !TryGetRunIsolation(out var current) || !ReferenceEquals(target,current.Player))return false;
        scope=current.Scope;
        return true;
    }
    static bool CardChoices(ref IReadOnlyList<CardModel> __1,Player __2,ref Task<CardModel?> __result)
    {
        if(!TargetScope(__2,out var active) ||
           RejectOptions(__1,active,static (scope,c)=>BlockInScope(scope,c,"choice-card")) is not {} kept)return true;
        __1=kept;
        if(kept.Count>0)return true;
        __result=Task.FromResult<CardModel?>(null);return false;
    }
    static bool RelicChoices(Player __0,ref IReadOnlyList<RelicModel> __1,ref Task<RelicModel?> __result)
    {
        if(!TargetScope(__0,out var active) ||
           RejectOptions(__1,active,static (scope,r)=>BlockInScope(scope,r,"choice-relic")) is not {} kept)return true;
        __1=kept;
        if(kept.Count>0)return true;
        __result=Task.FromResult<RelicModel?>(null);return false;
    }
    static class SelectionResults
    {
        internal static readonly Task<IEnumerable<CardModel>> Empty=Task.FromResult(Enumerable.Empty<CardModel>());
    }

    static bool CardBundles(Player __0,ref IReadOnlyList<IReadOnlyList<CardModel>> __1,ref Task<IEnumerable<CardModel>> __result)
    {
        if(!TargetScope(__0,out var active))return true;
        // A bundle is a single option and has a single choice index. Do not edit
        // its cards in place. Keep the identity/order of each surviving option.
        var kept=RejectOptions(__1,active,static (scope,bundle)=>RejectBundle(bundle,scope,
            static (owner,card)=>BlockInScope(owner,card,"choice-bundle")));
        if(kept!=null)__1=kept;
        if(__1.Count>0)return true;
        // The host reports a softlock for zero options. An unavailable choice
        // returns an empty result without opening the screen or reserving a choice.
        __result=SelectionResults.Empty;return false;
    }
    static bool RejectBundle<T,TState>(IReadOnlyList<T> bundle,TState state,Func<TState,T,bool> denied)
    {
        if(bundle.Count==0)return true;
        for(int i=0;i<bundle.Count;i++)if(denied(state,bundle[i]))return true;
        return false;
    }
    static bool RewardGrid(ref List<CardCreationResult> __1,Player __2,ref Task<IEnumerable<CardModel>> __result)
    {
        if(!TargetScope(__2,out var active))return true;
        // All three Sea Glass rolls may be exhausted before reaching this selector.
        // Empty input and a fully rejected grid both mean there is no choice to offer.
        if(__1.Count!=0){
            var kept=RejectOptions(__1,active,static (scope,c)=>BlockInScope(scope,c.Card,"grid-reward"));
            if(kept==null)return true;
            __1=kept;
            if(kept.Count>0)return true;
        }
        __result=SelectionResults.Empty;return false;
    }
    static bool SimpleGrid(ref IReadOnlyList<CardModel> __1,Player __2,ref Task<IEnumerable<CardModel>> __result)
    {
        if(!TargetScope(__2,out var active) ||
           RejectOptions(__1,active,static (scope,c)=>BlockInScope(scope,c,"grid")) is not {} kept)return true;
        __1=kept;
        if(kept.Count>0)return true;
        __result=SelectionResults.Empty;return false;
    }
}
