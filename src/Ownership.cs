using System;
using System.Collections.Generic;
using System.Linq;
using MegaCrit.Sts2.Core.Models;

namespace Sts2CharacterIsolation;

public static partial class ModEntry
{
    // Use the canonical model type for both templates and their mutable copies.
    // The full index is built once, outside of gameplay. Never scan assemblies per draw.
    private readonly record struct Scope(string Mod, Type Hero)
    {
        internal DecisionIndex? Index {get;init;}
        internal bool[]? Decisions {get;init;}
    }
    static Scope For(CharacterModel c) => new(Owner(c), c.GetType());
    static readonly Dictionary<Type,HashSet<Type>> Members = new();

    // Only immutable ownership facts are indexed. Eligibility still depends on the current
    // hero, and game-specific unlock, rarity and event checks stay at their call sites.
    readonly record struct OwnershipRule(string? RequiredMod,HashSet<Type>? Heroes)
    {
        internal bool Allows(Scope current) =>
            (RequiredMod==null || StringComparer.OrdinalIgnoreCase.Equals(RequiredMod,current.Mod)) &&
            (Heroes==null || Heroes.Contains(current.Hero));
    }
    static volatile DecisionIndex? decisions;

    static OwnershipRule RuleFor(Type type,string source)
    {
        Members.TryGetValue(type,out var heroes);
        return new(RequiredOwner(source),heroes);
    }

    static void PublishOwnershipRules(ILookup<string,AbstractModel> content)
    {
        var rules=new Dictionary<Type,OwnershipRule>();
        foreach(var group in content){
            foreach(var model in group){
                var type=model.GetType();
                rules[type]=RuleFor(type,Owner(model));
            }
        }
        decisions=new DecisionIndex(rules);
    }

    static bool Fits(Scope current, AbstractModel model)
    {
        if(model==null)return false;
        var type=model.GetType();
        if(type.Assembly==typeof(AbstractModel).Assembly)return true;
        if(decisions?.Lookup(type,current) is bool allowed)return allowed;
        // Registration-time calls and late/injected types follow the original lookup path.
        return RuleFor(type,Owner(model)).Allows(current);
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

    static void BuildMembership(CharacterModel[] chars,ILookup<string,AbstractModel> contentByOwner)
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
            var stats=Diagnostics ? new MembershipStats(roster) : null;
            foreach(var model in contentByOwner[group.Key]){
                var type=model.GetType();
                bool registered=direct.TryGetValue(type,out var users);
                if(!registered){
                    foreach(var path in Branches(type)){
                        if(!branches.TryGetValue(path,out var evidence))continue;
                        if(evidence.Count==1)Members[type]=users=evidence;
                        break;
                    }
                }
                stats?.Record(model,registered,users);
            }
            stats?.Report(group.Key,roster);
        }
    }
}
