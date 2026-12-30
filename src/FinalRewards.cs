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
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Relics;
using MegaCrit.Sts2.Core.Runs;

namespace Sts2CharacterIsolation;

public static partial class ModEntry
{
    // Identity, not record equality: only options created at the four tagged effects
    // participate. No run/player is retained by the table. Capture before host modifiers.
    static readonly ConditionalWeakTable<CardCreationOptions,Func<CardModel,bool>> CrossFilters=new();
    static class RewardIlState
    {
        internal static readonly System.Collections.Concurrent.ConcurrentDictionary<(MethodBase,string),byte> ReportedShapes=new();
        internal static volatile bool FinalCandidatesReady,BatchStopReady,SingleDrawReady;
    }

    // Harmony reruns our transpilers when another mod patches a shared target.
    // Do not abort that mod's registration or return a partially changed body.
    static List<CodeInstruction> RewardIlMismatch(MethodBase target,string part,List<CodeInstruction> original)
    {
        if(RewardIlState.ReportedShapes.TryAdd((target,part),0))
            Console.WriteLine($"[Sts2CharacterIsolation] WARNING reward IL unrecognized: {target.DeclaringType?.FullName}.{target.Name} ({part}); rewrite not applied");
        return original;
    }

    static List<CodeInstruction> WidenBranches(IEnumerable<CodeInstruction> code)
    {
        // Copy instructions: a subsequent transpiler can still modify the branch
        // labels; don't change an upstream list or shared instruction in place.
        return code.Select(op=>op.opcode.OperandType==OperandType.ShortInlineBrTarget ? new CodeInstruction(op){opcode=
            op.opcode.Value switch {
                0x2b=>OpCodes.Br,0x2c=>OpCodes.Brfalse,0x2d=>OpCodes.Brtrue,0x2e=>OpCodes.Beq,
                0x2f=>OpCodes.Bge,0x30=>OpCodes.Bgt,0x31=>OpCodes.Ble,0x32=>OpCodes.Blt,
                0x33=>OpCodes.Bne_Un,0x34=>OpCodes.Bge_Un,0x35=>OpCodes.Bgt_Un,0x36=>OpCodes.Ble_Un,
                0x37=>OpCodes.Blt_Un,0xde=>OpCodes.Leave,_=>op.opcode
            }} : op).ToList();
    }
    static void GuardFinalRolls()
    {
        try{
            var outer=AccessTools.DeclaredMethod(typeof(CardFactory),nameof(CardFactory.CreateForReward),
                new[]{typeof(Player),typeof(int),typeof(CardCreationOptions)});
            var inner=AccessTools.DeclaredMethod(typeof(CardFactory),nameof(CardFactory.CreateForReward),
                new[]{typeof(Player),typeof(IEnumerable<CardModel>),typeof(CardCreationOptions)});
            // Install consumers before the producer can signal exhaustion.
            Patch.Value.Patch(RewardBody(typeof(Kaleidoscope),"AfterObtained"),
                transpiler:new HarmonyMethod(typeof(ModEntry),nameof(GuardSingleDraw)));
            Patch.Value.Patch(outer,transpiler:new HarmonyMethod(typeof(ModEntry),nameof(StopExhaustedBatch)));
            Patch.Value.Patch(inner,transpiler:new HarmonyMethod(typeof(ModEntry),nameof(GuardFinalCandidates)){priority=Priority.Last});
        }catch(Exception ex){Log("FAILED final reward guard: "+ex.Message);}
    }

    static CardModel[]? CheckedRoll(CardModel[] cards,CardCreationOptions original,CardCreationOptions modified,Player player)
    {
        if(!CrossFilters.TryGetValue(original,out var required) || probing || !TryGetRunIsolation(out var run) ||
           !ReferenceEquals(run.Player,player))return cards;
        // The host has applied the blacklist and current run. The original filter
        // still needs enforcing if another mod replaced the options or the predicate.
        var eligible=FinishCrossRoll(cards,ReferenceEquals(required,modified.CardPoolFilter) ? null : required);
        if(eligible==null && (!RewardIlState.BatchStopReady || !RewardIlState.SingleDrawReady))
            throw new InvalidOperationException("Cross-color reward exhausted, but a compatible result consumer is unavailable");
        return eligible;
    }

    static CardModel[]? FinishCrossRoll(CardModel[] cards,Func<CardModel,bool>? originalFilter)
    {
        // Keep closure allocation off the ordinary (untagged) reward path.
        var eligible=CompactSnapshot(cards,c=>StandardCard(c) && (originalFilter==null || originalFilter(c)));
        if(eligible.Length>0)return eligible;
        Log("WARNING cross-color candidates exhausted; stopping this reward without rerolling");
        return null;
    }

    // Guard the host-owned temporary ToArray just before odds/RNG, not the shared pool.
    static IEnumerable<CodeInstruction> GuardFinalCandidates(IEnumerable<CodeInstruction> instructions,ILGenerator generator,MethodBase __originalMethod)
    {
        var code=instructions.ToList();
        var check=AccessTools.DeclaredMethod(typeof(ModEntry),nameof(CheckedRoll));
        if(code.Any(i=>i.Calls(check))){RewardIlState.FinalCandidatesReady=true;return code;}
        var optionsType=__originalMethod.GetParameters()[2].ParameterType;
        var modelType=((MethodInfo)__originalMethod).ReturnType;
        var possible=code.FindIndex(i=>i.operand is MethodInfo m && m.DeclaringType==optionsType && m.Name=="GetPossibleCards");
        int filter=code.FindIndex(i=>i.operand is MethodInfo m && m.DeclaringType==__originalMethod.DeclaringType && m.Name=="FilterForRun");
        int site=filter+1;
        if(possible<0 || filter<=possible || site+1>=code.Count || code[site].operand is not MethodInfo array ||
           array.DeclaringType!=typeof(Enumerable) || array.Name!="ToArray" || array.ReturnType!=modelType.MakeArrayType() ||
           code.Count(i=>i.Calls(array))!=1 || code.Any(i=>i.blocks.Count!=0)){
            RewardIlState.FinalCandidatesReady=false;
            return RewardIlMismatch(__originalMethod,"final candidates",code);
        }
        code=WidenBranches(code);
        code[site+1]=new CodeInstruction(code[site+1]);
        var original=generator.DeclareLocal(optionsType);
        var valid=generator.DefineLabel();
        code[site+1].labels.Add(valid);
        // The candidates are an array, while the original method returns a model.
        // Discard the empty sentinel and load a correctly typed null on the return path.
        code.InsertRange(site+1,new[]{new CodeInstruction(OpCodes.Ldloc,original),new CodeInstruction(OpCodes.Ldarg_2),
            new CodeInstruction(OpCodes.Ldarg_0),CodeInstruction.Call(typeof(ModEntry),nameof(CheckedRoll)),
            new CodeInstruction(OpCodes.Dup),new CodeInstruction(OpCodes.Brtrue,valid),new CodeInstruction(OpCodes.Pop),
            new CodeInstruction(OpCodes.Ldnull),new CodeInstruction(OpCodes.Ret)});
        code.InsertRange(0,new[]{new CodeInstruction(OpCodes.Ldarg_2),new CodeInstruction(OpCodes.Stloc,original)});
        RewardIlState.FinalCandidatesReady=true;
        return code;
    }

    static IEnumerable<CodeInstruction> StopExhaustedBatch(IEnumerable<CodeInstruction> instructions,ILGenerator generator,MethodBase __originalMethod)
    {
        var code=instructions.ToList();
        var guard=AccessTools.DeclaredMethod(typeof(ModEntry),nameof(IsGuardedDraw));
        if(code.Any(i=>i.Calls(guard))){RewardIlState.BatchStopReady=true;return code;}
        var args=__originalMethod.GetParameters();
        var draw=code.FindIndex(i=>i.operand is MethodInfo m && m.DeclaringType==__originalMethod.DeclaringType &&
            m.Name==__originalMethod.Name && m.ReturnType.Name==nameof(CardModel) &&
            m.GetParameters() is [var player,var cards,var options] && player.ParameterType==args[0].ParameterType &&
            cards.ParameterType==typeof(IEnumerable<>).MakeGenericType(m.ReturnType) && options.ParameterType==args[2].ParameterType);
        var drawCall=draw>=0 ? (MethodInfo?)code[draw].operand : null;
        int loop=code.FindIndex(i=>i.opcode==OpCodes.Blt || i.opcode==OpCodes.Blt_S);
        if(draw<0 || code.Count(i=>i.Calls(drawCall))!=1 || loop<=draw || loop+1>=code.Count ||
           code[loop].operand is not Label start || !code.Take(draw).Any(i=>i.labels.Contains(start)) ||
           code.Any(i=>i.blocks.Count!=0)){
            RewardIlState.BatchStopReady=false;
            return RewardIlMismatch(__originalMethod,"batch draw",code);
        }
        code=WidenBranches(code);
        code[draw+1]=new CodeInstruction(code[draw+1]);
        code[loop+1]=new CodeInstruction(code[loop+1]);
        var valid=generator.DefineLabel();
        var finish=generator.DefineLabel();
        code[draw+1].labels.Add(valid);
        code[loop+1].labels.Add(finish);
        // A partial batch still goes through the host's normal post-processing hooks.
        // Only handle null from a marked cross-color operation. Unknown callers retain
        // their original behavior even if another mod replaced the private method.
        code.InsertRange(draw+1,new[]{new CodeInstruction(OpCodes.Dup),new CodeInstruction(OpCodes.Brtrue,valid),
            new CodeInstruction(OpCodes.Ldarg_2),new CodeInstruction(OpCodes.Call,guard),
            new CodeInstruction(OpCodes.Brfalse,valid),new CodeInstruction(OpCodes.Pop),new CodeInstruction(OpCodes.Br,finish)});
        RewardIlState.BatchStopReady=true;
        return code;
    }

    static bool IsGuardedDraw(CardCreationOptions options) =>
        !probing && CrossFilters.TryGetValue(options,out _) && Active()!=null;

    static void AddSingleDraw(List<CardModel> target,IEnumerable<CardCreationResult> results)
    {
        using var iter=results.GetEnumerator();
        if(iter.MoveNext())target.Add(iter.Current.Card);
        else if(probing || Active()==null)throw new InvalidOperationException("Sequence contains no elements");
    }

    static IEnumerable<CodeInstruction> GuardSingleDraw(IEnumerable<CodeInstruction> instructions,MethodBase __originalMethod)
    {
        var code=instructions.ToList();
        var add=AccessTools.DeclaredMethod(typeof(ModEntry),nameof(AddSingleDraw));
        if(code.Any(i=>i.Calls(add))){RewardIlState.SingleDrawReady=true;return code;}
        var types=add.GetParameters();
        var list=types[0].ParameterType;
        var result=types[1].ParameterType.GetGenericArguments()[0];
        int draw=code.FindIndex(i=>i.operand is MethodInfo m && m.DeclaringType?.Name==nameof(CardFactory) &&
            m.Name==nameof(CardFactory.CreateForReward) && m.ReturnType==types[1].ParameterType);
        if(draw<0 || draw+3>=code.Count || code[draw+1].operand is not MethodInfo first || first.Name!="First" ||
           first.ReturnType!=result || first.GetParameters().Length!=1 ||
           !code[draw+2].Calls(AccessTools.PropertyGetter(result,"Card")) ||
           !code[draw+3].Calls(AccessTools.Method(list,"Add")) ||
           code.Skip(draw+1).Take(3).Any(i=>i.labels.Count!=0 || i.blocks.Count!=0)){
            RewardIlState.SingleDrawReady=false;
            return RewardIlMismatch(__originalMethod,"Kaleidoscope result",code);
        }
        code.RemoveRange(draw+1,3);
        code.Insert(draw+1,new CodeInstruction(OpCodes.Call,add));
        RewardIlState.SingleDrawReady=true;
        return WidenBranches(code);
    }
}
