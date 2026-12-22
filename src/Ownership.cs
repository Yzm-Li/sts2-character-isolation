using System;
using System.Collections.Generic;
using System.Linq;
using MegaCrit.Sts2.Core.Models;

namespace Sts2CharacterIsolation;

public static partial class ModEntry
{
    // Use the canonical model type for both templates and their mutable copies.
    // The full index is built once, outside of gameplay. Never scan assemblies per draw.
    private readonly record struct Scope(string Mod, Type Hero);
    static Scope For(CharacterModel c) => new(Owner(c), c.GetType());
    static readonly Dictionary<Type,HashSet<Type>> Members = new();

    static bool Fits(Scope current, AbstractModel model)
    {
        if(model==null)return false;
        // BuildMembership never assigns vanilla types to a mod character.
        if(model.GetType().Assembly==typeof(AbstractModel).Assembly)return true;
        var source=Owner(model);
        if(!IsAllowed(current.Mod,source))return false;
        return !Members.TryGetValue(model.GetType(),out var heroes) || heroes.Contains(current.Hero);
    }

    static IEnumerable<string> Branches(Type t)
    {
        var path=t.Namespace;
        while(!string.IsNullOrEmpty(path)){
            yield return path;
            int n=path.LastIndexOf('.');
            if(n<0)break;
            path=path[..n];
        }
    }

    static bool IsContent(AbstractModel m) => m is CardModel or RelicModel or PotionModel or
        EventModel or EncounterModel or ActModel or MonsterModel;

    static void BuildMembership(CharacterModel[] chars,AbstractModel[] all)
    {
        Members.Clear();
        foreach(var group in chars.GroupBy(Owner,StringComparer.OrdinalIgnoreCase)){
            var roster=group.DistinctBy(c=>c.GetType()).ToArray();
            if(group.Key=="Vanilla" || roster.Length<2)continue;
            var direct=new Dictionary<Type,HashSet<Type>>();
            int failures=0;
            foreach(var c in roster){
                void Register(AbstractModel model){
                    if(model==null || !string.Equals(Owner(model),group.Key,StringComparison.OrdinalIgnoreCase))return;
                    if(!direct.TryGetValue(model.GetType(),out var set))direct[model.GetType()]=set=new();
                    set.Add(c.GetType());
                }
                void Read(string label,Func<IEnumerable<AbstractModel>> get){
                    try{foreach(var m in get())Register(m);}
                    catch(Exception ex){failures++; Log($"ownership read failed {c.Id} {label} {ex.GetType().Name}");}
                }
                Register(c);
                Read("cards",()=>c.CardPool.AllCards);
                Read("relics",()=>c.RelicPool.AllRelics);
                Read("potions",()=>c.PotionPool.AllPotions);
                Read("deck",()=>c.StartingDeck);
                Read("startingRelics",()=>c.StartingRelics);
                Read("startingPotions",()=>c.StartingPotions);
            }
            // Do not assume a partially read pool belongs to only one of its users.
            if(failures!=0){Log($"ownership incomplete {group.Key} using mod boundary");continue;}
            var branches=new Dictionary<string,HashSet<Type>>(StringComparer.Ordinal);
            foreach(var pair in direct){
                Members[pair.Key]=pair.Value;
                foreach(var path in Branches(pair.Key)){
                    if(!branches.TryGetValue(path,out var users))branches[path]=users=new();
                    users.UnionWith(pair.Value);
                }
            }
            // Only a distinct namespace subtree with unambiguous registration evidence
            // can extend a claim to an event, token, encounter or other unpooled type.
            // Never infer ownership from a translated title or substring of the ID.
            var content=all.Where(m=>IsContent(m) && string.Equals(Owner(m),group.Key,StringComparison.OrdinalIgnoreCase)).ToArray();
            int inferred=0;
            foreach(var m in content){
                var type=m.GetType();
                if(direct.ContainsKey(type))continue;
                foreach(var path in Branches(type)){
                    if(!branches.TryGetValue(path,out var users))continue;
                    if(users.Count==1){Members[type]=users; inferred++;}
                    break;
                }
            }
            Log($"ownership {group.Key} roles={roster.Length} total={content.Length} registered={content.Count(m=>direct.ContainsKey(m.GetType()))} shared={content.Count(m=>direct.TryGetValue(m.GetType(),out var set)&&set.Count>1)} inferred={inferred} unassigned={content.Count(m=>!Members.ContainsKey(m.GetType()))}");
            foreach(var c in roster){
                int Count<T>()=>content.Count(m=>m is T && Members.TryGetValue(m.GetType(),out var users) && users.Count==1 && users.Contains(c.GetType()));
                Log($"exclusive {c.Id} cards={Count<CardModel>()} relics={Count<RelicModel>()} potions={Count<PotionModel>()} events={Count<EventModel>()} encounters={Count<EncounterModel>()}");
            }
        }
    }
}
