using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace Sts2CharacterIsolation;

public static partial class ModEntry
{
    // Share a compact immutable type -> slot map across all heroes. Build only the
    // static membership bits per single-player run. No game models or eligibility
    // results (unlocks, odds, events, encounter state) belong in this table.
    sealed class DecisionIndex
    {
        readonly FrozenDictionary<Type,int> slots;
        readonly OwnershipRule[] rules;
        readonly ConditionalWeakTable<object,Entry> byRun=new();
        sealed record Entry(object Player,Scope Active);

        internal DecisionIndex(Dictionary<Type,OwnershipRule> source)
        {
            var ids=new Dictionary<Type,int>(source.Count);
            rules=new OwnershipRule[source.Count];
            int i=0;
            foreach(var (type,rule) in source){ids.Add(type,i);rules[i++]=rule;}
            slots=ids.ToFrozenDictionary();
        }

        internal Scope Resolve(object run,object player,Scope scope)
        {
            if(byRun.TryGetValue(run,out var entry) && ReferenceEquals(entry.Player,player) &&
               entry.Active.Hero==scope.Hero && StringComparer.OrdinalIgnoreCase.Equals(entry.Active.Mod,scope.Mod))
                return entry.Active;
            var values=new bool[rules.Length];
            for(int i=0;i<values.Length;i++)values[i]=rules[i].Allows(scope);
            var resolved=scope with { Index=this, Decisions=values };
            byRun.AddOrUpdate(run,new Entry(player,resolved));
            return resolved;
        }

        internal void Forget(object run)=>byRun.Remove(run);

        // Unknown types must take the live ownership path; unknown is not 'allowed'.
        internal bool? Lookup(Type type,Scope scope)
        {
            if(!slots.TryGetValue(type,out int slot))return null;
            return scope.Decisions is {} values && ReferenceEquals(scope.Index,this)
                ? values[slot] : rules[slot].Allows(scope);
        }
    }
}
