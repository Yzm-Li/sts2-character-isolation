using System;
using System.Collections.Generic;
using System.Linq;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Runs;

namespace Sts2CharacterIsolation;
public static partial class ModEntry
{
    // Chapter lists are built before RunManager receives its singleplayer state.
    // Replace the argument only for a new singleplayer game. Do not mutate
    // cached lists, restore paths, or the underlying mod configuration.
    static void SoloActs(Player __0, ref IReadOnlyList<ActModel> __2, GameMode __5)
    {
        if(__0==null || __2==null || __2.Count==0 || __5!=GameMode.Standard)return;
        try{
            if(!tested)Audit();
            if(!tested)return;
            var active=For(__0.Character);
            var filtered=FilterActs(active,__2);
            if(!ReferenceEquals(filtered,__2)){
                Log($"ACT {__0.Character.Id} before={string.Join(",",__2.Select(x=>x.Id))} after={string.Join(",",filtered.Select(x=>x.Id))}");
                __2=filtered;
            }
        }catch(Exception ex){Log("ACT error "+ex.Message);}
    }

    static bool IsOtherCharacter(Scope active,ActModel act) =>
        CharacterOwners.Contains(Owner(act)) && !Fits(active,act);

    static IReadOnlyList<ActModel> FilterActs(Scope active,IReadOnlyList<ActModel> acts)
    {
        if(!acts.Any(a=>IsOtherCharacter(active,a)))return acts;
        var result=new List<ActModel>(acts.Count);
        foreach(var a in acts){
            if(!IsOtherCharacter(active,a)){result.Add(a);continue;}
            // For a replacement chapter, use the game's default in the same slot.
            // An appended, character-only chapter normally has no such counterpart.
            var fallback=ModelDb.Acts.FirstOrDefault(candidate=>candidate.GetType().Assembly==typeof(AbstractModel).Assembly
                && candidate.Index==a.Index && candidate.IsDefault);
            if(fallback!=null && !acts.Any(x=>x.Index==a.Index && !IsOtherCharacter(active,x))
                && !result.Any(x=>x.Index==a.Index))result.Add(fallback);
        }
        if(result.Count!=0)return result;
        Log("ACT warning: no playable replacement chapter");
        return acts;
    }
}
