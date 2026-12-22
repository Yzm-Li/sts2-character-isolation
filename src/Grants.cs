using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using HarmonyLib;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.Potions;
using MegaCrit.Sts2.Core.Hooks;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Random;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Runs;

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
        Hook(typeof(RewardsSet),"GenerateWithoutOffering",nameof(FinishRewards));
        Hook(typeof(CardReward),"Populate",nameof(TrimCards));
        Hook(typeof(CardSelectCmd),"FromChooseACardScreen",nameof(CardChoices),null,true);
        Hook(typeof(RelicSelectCmd),"FromChooseARelicScreen",nameof(RelicChoices),null,true);
        Hook(typeof(CardSelectCmd),"FromSimpleGridForRewards",nameof(RewardGrid),null,true);
        Hook(typeof(CardSelectCmd),"FromSimpleGrid",nameof(SimpleGrid),null,true);
    }

    static ActModel? CurrentAct(RunState state) =>
        (uint)state.CurrentActIndex<(uint)state.Acts.Count ? state.Act : null;
    static readonly HashSet<(Type,Type,string)> Notices=new();
    static void Denied(Scope active, AbstractModel item,string path)
    {
        if(Notices.Count<1024 && Notices.Add((active.Hero,item.GetType(),path)))
            Log($"BLOCK {path} role={active.Hero.Name} item={item.Id} owner={Owner(item)}");
    }
    static bool Block(AbstractModel? item,string path,Player? target=null)
    {
        if(item==null || item.GetType().Assembly==typeof(AbstractModel).Assembly || probing || Active() is not Scope active)return false;
        var state=RunManager.Instance.DebugOnlyGetState();
        if(state==null || (target!=null && target!=state.Players[0]))return false;
        if(Fits(active,item))return false;
        Denied(active,item,path);
        return true;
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

    sealed record Batch(CardModel?[] Rejected,PileType Pile);
    static void BeginBatch(ref IEnumerable<CardModel> __0,CardPile __1,out Batch? __state)
        =>__state=SplitBatch(ref __0,__1.Type);
    static void BeginGenerated(ref IEnumerable<CardModel> __0,PileType __1,out Batch? __state)
        =>__state=SplitBatch(ref __0,__1);
    static Batch? SplitBatch(ref IEnumerable<CardModel> input,PileType pile)
    {
        if(probing || Active()==null)return null;
        var list=input as IReadOnlyList<CardModel> ?? input.ToArray();
        input=list;
        CardModel?[]? rejected=null;
        for(int i=0;i<list.Count;i++){
            var card=list[i];
            if(pile!=PileType.Deck && card.DeckVersion!=null)continue;
            if(!Block(card,"card"))continue;
            (rejected??=new CardModel?[list.Count])[i]=card;
        }
        if(rejected==null)return null;
        input=list.Where((_,i)=>rejected[i]==null).ToArray();
        return new Batch(rejected,pile);
    }
    static void CompleteBatch(Batch? __state,ref Task<IReadOnlyList<CardPileAddResult>> __result)
    {
        if(__state!=null)__result=Merge(__state,__result);
    }
    static async Task<IReadOnlyList<CardPileAddResult>> Merge(Batch batch,Task<IReadOnlyList<CardPileAddResult>> pending)
    {
        var kept=await pending;
        var result=new CardPileAddResult[batch.Rejected.Length];
        for(int i=0,j=0;i<result.Length;i++){
            if(batch.Rejected[i] is {} card)
                result[i]=new(){cardAdded=card,oldPile=card.Pile,targetPile=batch.Pile,success=false};
            else if(j<kept.Count)result[i]=kept[j++];
        }
        return result;
    }
    static void Transform(ref IEnumerable<CardTransformation> __0)
    {
        if(Active()==null || probing)return;
        var keep=new List<CardTransformation>();
        foreach(var change in __0){
            if(Block(change.Replacement,"transform"))continue;
            if(change.ReplacementOptions is not {} options){keep.Add(change);continue;}
            var allowed=options.Where(m=>!Block(m,"transform-options")).ToArray();
            if(allowed.Length>0)keep.Add(new CardTransformation(change.Original,allowed));
        }
        __0=keep;
    }
    static void ModifiedCard(CardModel __1,ref CardModel __result)
    {
        if(__result!=__1 && Block(__result,"modify-deck"))__result=__1;
    }

    static readonly System.Reflection.FieldInfo CardOptions=AccessTools.Field(typeof(CardReward),"_cards");
    static void TrimCards(CardReward __instance)
    {
        if(CardOptions?.GetValue(__instance) is List<CardCreationResult> cards)
            cards.RemoveAll(c=>Block(c.Card,"reward-card"));
    }
    static void FinishRewards(RewardsSet __instance,ref Task __result)
    {
        if(!probing && Active()!=null)__result=CleanRewards(__instance,__result);
    }
    static async Task CleanRewards(RewardsSet set,Task pending)
    {
        await pending;
        if(Active()==null)return;
        // Run after asynchronous ModifyRewards handlers but before the offer UI.
        set.Rewards.RemoveAll(reward=>{
            if(reward is CardReward cards){TrimCards(cards);return !cards.IsPopulated;}
            return reward is RelicReward relic && Block(relic.Relic,"reward-relic") ||
                reward is PotionReward potion && Block(potion.Potion,"reward-potion");
        });
    }
    static bool CardChoices(ref IReadOnlyList<CardModel> __1,ref Task<CardModel?> __result)
    {
        if(!__1.Any(c=>Block(c,"choice-card")))return true;
        __1=__1.Where(c=>!Block(c,"choice-card")).ToArray();
        if(__1.Count>0)return true;
        __result=Task.FromResult<CardModel?>(null);return false;
    }
    static bool RelicChoices(ref IReadOnlyList<RelicModel> __1,ref Task<RelicModel?> __result)
    {
        if(!__1.Any(r=>Block(r,"choice-relic")))return true;
        __1=__1.Where(r=>!Block(r,"choice-relic")).ToArray();
        if(__1.Count>0)return true;
        __result=Task.FromResult<RelicModel?>(null);return false;
    }
    static bool RewardGrid(ref List<CardCreationResult> __1,ref Task<IEnumerable<CardModel>> __result)
    {
        if(!__1.Any(c=>Block(c.Card,"grid-reward")))return true;
        __1=__1.Where(c=>!Block(c.Card,"grid-reward")).ToList();
        if(__1.Count>0)return true;
        __result=Task.FromResult(Enumerable.Empty<CardModel>());return false;
    }
    static bool SimpleGrid(ref IReadOnlyList<CardModel> __1,ref Task<IEnumerable<CardModel>> __result)
    {
        if(!__1.Any(c=>Block(c,"grid")))return true;
        __1=__1.Where(c=>!Block(c,"grid")).ToArray();
        if(__1.Count>0)return true;
        __result=Task.FromResult(Enumerable.Empty<CardModel>());return false;
    }
}
