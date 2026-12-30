using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Unlocks;

namespace Sts2CharacterIsolation;
public static partial class ModEntry
{
    // Chapter lists are built before RunManager receives its singleplayer state.
    // Replace the argument only for a new singleplayer game. Do not mutate
    // cached lists, restore paths, or the underlying mod configuration.
    static bool SoloActs(Player __0, ref IReadOnlyList<ActModel> __2, GameMode __5,ref Task<RunState> __result)
    {
        if(__5!=GameMode.Standard)return true;
        try{
            if(!tested)Audit();
            if(!tested)throw new InvalidOperationException("Character ownership index not ready.");
            var filtered=FilterActs(For(__0.Character),__2,__0.UnlockState);
            if(filtered==null)throw new InvalidOperationException("No playable chapter remains after character isolation.");
            if(!ReferenceEquals(filtered,__2)){
                Log($"ACT {__0.Character.Id} before={string.Join(",",__2.Select(x=>x.Id))} after={string.Join(",",filtered.Select(x=>x.Id))}");
                __2=filtered;
            }
            return true;
        }catch(Exception ex){
            Log("ACT start refused: "+ex.Message);
            __result=Task.FromException<RunState>(ex);
            return false;
        }
    }

    static IReadOnlyList<ActModel>? FilterActs(Scope active,IReadOnlyList<ActModel> acts,UnlockState unlocks) =>
        FilterActSlots(acts,a=>CharacterOwners.Contains(Owner(a)) && !Fits(active,a),a=>a.Index,
            ()=>NativeActDefaults().Where(a=>a.IsUnlocked(unlocks)));

    static IEnumerable<ActModel> NativeActDefaults() => ModelDb.Acts.Where(a=>a.Index>=0 && a.IsDefault &&
        a.GetType().Assembly==typeof(AbstractModel).Assembly);

    static IReadOnlyList<T>? FilterActSlots<T>(IReadOnlyList<T> acts,Func<T,bool> blocked,Func<T,int> slot,
        Func<IEnumerable<T>> nativeDefaults) where T:class
    {
        if(acts.Count>0 && !acts.Any(blocked))return acts;
        var safeDefaults=nativeDefaults().Where(a=>!blocked(a)).DistinctBy(slot).ToDictionary(slot);
        var occupied=acts.Where(a=>!blocked(a)).Select(slot).ToHashSet();
        var result=new List<T>(acts.Count);
        foreach(var act in acts){
            if(!blocked(act)){result.Add(act);continue;}
            int index=slot(act);
            // A foreign chapter that replaced a base slot must not remove that slot.
            // A foreign appended chapter normally has no native counterpart.
            if(!occupied.Contains(index) && safeDefaults.TryGetValue(index,out var fallback)){
                occupied.Add(index);
                result.Add(fallback);
            }
        }
        if(result.Count>0)return result;
        // Never return the original rejected list. The caller refuses to start when
        // even the unlocked native default route is unavailable.
        return safeDefaults.Count==0 ? null : safeDefaults.OrderBy(x=>x.Key).Select(x=>x.Value).ToArray();
    }
}
