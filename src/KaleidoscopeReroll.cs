using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Factories;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Runs;

namespace Sts2CharacterIsolation;

public static partial class ModEntry
{
    static class RerollIlState
    {
        internal static volatile bool PopulateReady;
    }
    static class RerollState
    {
        internal static readonly ConditionalWeakTable<CardCreationOptions,object> Options=new();
        internal static readonly object Marker=new();
        [ThreadStatic] internal static StagedReroll? Pending;
    }
    sealed class StagedReroll(CardReward reward,CardCreationOptions options,CardCreationResult[] cards)
    {
        CardCreationResult[]? available=cards;
        internal CardCreationResult[]? Take(CardReward target,CardCreationOptions source)
        {
            if(!ReferenceEquals(reward,target) || !ReferenceEquals(options,source))return null;
            var result=available;
            available=null;
            return result;
        }
    }

    static CardCreationOptions TagKaleidoscopeReroll(CardCreationOptions options)
    {
        var marked=VanillaReward(options);
        if(CrossFilters.TryGetValue(marked,out _))RerollState.Options.AddOrUpdate(marked,RerollState.Marker);
        return marked;
    }

    static void GuardKaleidoscopeReroll()
    {
        try{
            var type=typeof(CardReward);
            Patch.Value.Patch(AccessTools.DeclaredMethod(type,nameof(CardReward.Populate)),transpiler:
                new HarmonyMethod(typeof(ModEntry),nameof(ReadStagedReroll)){priority=Priority.Last});
            Patch.Value.Patch(AccessTools.DeclaredMethod(type,nameof(CardReward.Reroll)),transpiler:
                new HarmonyMethod(typeof(ModEntry),nameof(StageBeforeReroll)){priority=Priority.Last});
        }catch(Exception ex){Log("FAILED Kaleidoscope reroll guard: "+ex.Message);}
    }

    // Run the real, fully patched factory once, before Reroll changes its flag, run
    // history, existing cards or the UI. Materialize any lazy third-party result here.
    static bool PrepareReroll(CardReward reward,int count,out CardCreationResult[]? staged)
    {
        staged=null;
        var options=reward.RerollOptions;
        if(probing || !RerollState.Options.TryGetValue(options,out _) || !TryGetRunIsolation(out var before) ||
           !ReferenceEquals(before.Player,reward.Player))return true;
        if(!RerollIlState.PopulateReady || !RewardIlState.FinalCandidatesReady || !RewardIlState.BatchStopReady){
            Log("WARNING Kaleidoscope reroll guard incomplete; keeping original options");
            return false;
        }
        var pending=MaterializeReroll(CardFactory.CreateForReward(reward.Player,count,options));
        if(pending==null || !TryGetRunIsolation(out var now) || now!=before || !ReferenceEquals(options,reward.RerollOptions))return false;
        staged=pending;
        return true;
    }

    static T[]? MaterializeReroll<T>(IEnumerable<T> results)
    {
        var snapshot=results.ToArray();
        return snapshot.Length==0 ? null : snapshot;
    }

    static void PopulateRerolledReward(CardReward reward,CardCreationResult[]? staged)
    {
        if(staged==null){reward.Populate();return;}
        var previous=RerollState.Pending;
        RerollState.Pending=new(reward,reward.RerollOptions,staged);
        try{reward.Populate();}
        finally{RerollState.Pending=previous;}
    }

    static IEnumerable<CardCreationResult> GetRerollResults(Player player,int count,CardCreationOptions options,CardReward reward) =>
        RerollState.Pending?.Take(reward,options) ?? CardFactory.CreateForReward(player,count,options);

    static IEnumerable<CodeInstruction> ReadStagedReroll(IEnumerable<CodeInstruction> instructions,MethodBase __originalMethod)
    {
        var code=instructions.ToList();
        var read=AccessTools.DeclaredMethod(typeof(ModEntry),nameof(GetRerollResults));
        if(code.Any(i=>i.Calls(read))){RerollIlState.PopulateReady=true;return code;}
        var args=read.GetParameters().Take(3).Select(p=>p.ParameterType).ToArray();
        var sites=code.Select((op,index)=>(op,index)).Where(pair=>pair.op.operand is MethodInfo m &&
            pair.op.opcode==OpCodes.Call && m.IsStatic && m.DeclaringType?.Name==nameof(CardFactory) &&
            m.DeclaringType.Assembly==__originalMethod.DeclaringType?.Assembly && m.Name==nameof(CardFactory.CreateForReward) &&
            m.ReturnType==read.ReturnType && m.GetParameters().Select(p=>p.ParameterType).SequenceEqual(args)).ToArray();
        if(sites.Length!=1 || code.Any(i=>i.blocks.Count!=0)){
            RerollIlState.PopulateReady=false;
            return RewardIlMismatch(__originalMethod,"reroll result consumer",code);
        }
        var site=sites[0].index;
        code=WidenBranches(code);
        code[site]=new CodeInstruction(code[site]){opcode=OpCodes.Ldarg_0,operand=null};
        code.Insert(site+1,new CodeInstruction(OpCodes.Call,read));
        RerollIlState.PopulateReady=true;
        return code;
    }

    static IEnumerable<CodeInstruction> StageBeforeReroll(IEnumerable<CodeInstruction> instructions,ILGenerator generator,MethodBase __originalMethod)
    {
        var code=instructions.ToList();
        var prepare=AccessTools.DeclaredMethod(typeof(ModEntry),nameof(PrepareReroll));
        var apply=AccessTools.DeclaredMethod(typeof(ModEntry),nameof(PopulateRerolledReward));
        if(code.Any(i=>i.Calls(prepare)))return code;
        var type=__originalMethod.DeclaringType;
        var count=AccessTools.PropertyGetter(type,"OptionCount");
        var canReroll=AccessTools.PropertySetter(type,nameof(CardReward.CanReroll));
        var populate=AccessTools.DeclaredMethod(type,nameof(CardReward.Populate));
        var populateBase=populate?.GetBaseDefinition();
        bool IsPopulate(CodeInstruction op)=>op.Calls(populate) || op.Calls(populateBase);
        var field=AccessTools.DeclaredField(type,"_hasBeenRerolled");
        var cards=AccessTools.DeclaredField(type,"_cards");
        var clear=cards!=null ? AccessTools.Method(cards.FieldType,"Clear",Type.EmptyTypes) : null;
        int state=code.FindIndex(i=>i.opcode==OpCodes.Stfld && Equals(i.operand,field));
        int clearAt=code.FindIndex(i=>i.Calls(clear));
        int consumer=code.FindIndex(IsPopulate);
        // Verify the host's entry, commit order and terminal Populate dispatch.
        // The history foreach has its own EH block; both inserted calls are outside it.
        if(count?.ReturnType!=typeof(int) || field?.FieldType!=typeof(bool) || clear==null || populate==null ||
           canReroll==null || state<3 || clearAt<=state || consumer<=clearAt || consumer!=code.Count-2 ||
           code[^1].opcode!=OpCodes.Ret || code[0].opcode!=OpCodes.Ldarg_0 || code[1].opcode!=OpCodes.Ldc_I4_0 ||
           !code[2].Calls(canReroll) || code[0].labels.Count!=0 || code[0].blocks.Count!=0 ||
           code[consumer].blocks.Count!=0 || code[consumer-1].opcode!=OpCodes.Ldarg_0 ||
           code.Count(IsPopulate)!=1){
            return RewardIlMismatch(__originalMethod,"reroll commit",code);
        }
        code=WidenBranches(code);
        var result=generator.DeclareLocal(apply.GetParameters()[1].ParameterType);
        var commit=generator.DefineLabel();
        code[0]=new CodeInstruction(code[0]);
        code[0].labels.Add(commit);
        code[consumer]=new CodeInstruction(code[consumer]){opcode=OpCodes.Ldloc,operand=result};
        code.Insert(consumer+1,new CodeInstruction(OpCodes.Call,apply));
        code.InsertRange(0,new[]{new CodeInstruction(OpCodes.Ldarg_0),new CodeInstruction(OpCodes.Ldarg_0),
            new CodeInstruction(OpCodes.Call,count),new CodeInstruction(OpCodes.Ldloca,result),new CodeInstruction(OpCodes.Call,prepare),
            new CodeInstruction(OpCodes.Brtrue,commit),new CodeInstruction(OpCodes.Ret)});
        return code;
    }
}
