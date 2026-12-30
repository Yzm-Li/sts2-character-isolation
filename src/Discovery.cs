using System;
using System.Linq;
using System.Collections.Generic;
using System.Reflection;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Unlocks;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
namespace Sts2CharacterIsolation;

public static partial class ModEntry
{
    [ThreadStatic] static bool probing;
    [ThreadStatic] static Scope? probeScope;
    [ThreadStatic] static int probeHits;

    // Resolve the actual implementation, including inherited intermediate overrides.
    static void Discover(IEnumerable<Type> types)
    {
        foreach(var t in types.Distinct()){
            if(t.Assembly==typeof(AbstractModel).Assembly) continue;
            if(typeof(EventModel).IsAssignableFrom(t))
                Hook(t,"IsAllowed",nameof(Allowed),new[]{typeof(IRunState)});
            if(typeof(RelicPoolModel).IsAssignableFrom(t))
                Hook(t,"GetUnlockedRelics",nameof(Relics),new[]{typeof(UnlockState)});
            if(typeof(PotionPoolModel).IsAssignableFrom(t))
                Hook(t,"GetUnlockedPotions",nameof(Potions),new[]{typeof(UnlockState)});
            if(typeof(ActModel).IsAssignableFrom(t)){
                Hook(t,"get_AllEvents",nameof(Events));
                Hook(t,"GetUnlockedAncients",nameof(Ancients),new[]{typeof(UnlockState)});
            }
        }
    }
    static void Audit()
    {
        if(tested)return;
        try{
            long started=Diagnostics ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
            Index();
            var all=ModelDb.All.ToArray();
            var chars=ModelDb.AllCharacters.ToArray();
            if(chars.Length==0)return;
            CharacterOwners.Clear();
            foreach(var c in chars.Concat(all.OfType<CharacterModel>())){var id=Owner(c);if(id!="Vanilla")CharacterOwners.Add(id);}
            if(Diagnostics)Log($"character mods={CharacterOwners.Count} ids={string.Join(",",CharacterOwners.OrderBy(x=>x))}");
            var content=all.Where(m=>m.GetType().Assembly!=typeof(AbstractModel).Assembly && IsContent(m))
                .ToLookup(Owner,StringComparer.OrdinalIgnoreCase);
            BuildMembership(chars,content);
            Discover(all.Select(m=>m.GetType()).Concat(ModelDb.AllAbstractModelSubtypes));
            PublishOwnershipRules(content);
            Log($"indexed characters={chars.Length} assemblies={Owners.Count} hooks={Installed.Count}");
            if(Diagnostics)Log($"DEBUG index+discovery elapsedMs={System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds:F2}");
            tested=true;
            foreach(var a in all.Select(m=>m.GetType().Assembly).Distinct())
                if(a!=typeof(AbstractModel).Assembly && !Owners.ContainsKey(a))Log($"unknown assembly {a.GetName().Name}");
            // Detailed checks are opt-in and run synchronously before any game starts.
            if(System.IO.File.Exists("/data/user/0/com.megacrit.sts2re/files/iso028.probe") ||
               Environment.GetEnvironmentVariable("STS2_ISOLATION_PROBE")=="1") Probe(chars);
        }catch(Exception e){Log("audit failed "+e);}
    }

    static void Probe(CharacterModel[] chars)
    {
        var roleMods=chars.Concat(ModelDb.All.OfType<CharacterModel>()).Select(Owner).Where(x=>x!="Vanilla").ToHashSet(StringComparer.OrdinalIgnoreCase);
        var tests=new List<(string kind,string id,Func<IEnumerable<AbstractModel>> read,AbstractModel[] raw)>();
        int errors=0;
        void Add(string kind,string id,Func<IEnumerable<AbstractModel>> read){
            try{tests.Add((kind,id,read,read().ToArray()));}
            catch(Exception e){errors++; Log($"baseline error {kind} {id} {e.Message}");}
        }
        var u=UnlockState.all;
        probing=true;
        try{
            foreach(var p in ModelDb.AllCardPools.Concat(chars.Select(c=>c.CardPool)).Distinct())
                Add("cards",p.Id.ToString(),()=>p.GetUnlockedCards(u,CardMultiplayerConstraint.SingleplayerOnly));
            foreach(var p in ModelDb.AllRelicPools.Concat(chars.Select(c=>c.RelicPool)).Distinct())
                Add("relics",p.Id.ToString(),()=>p.GetUnlockedRelics(u));
            foreach(var p in ModelDb.AllPotionPools.Concat(chars.Select(c=>c.PotionPool)).Distinct())
                Add("potions",p.Id.ToString(),()=>p.GetUnlockedPotions(u));
            Add("events","shared",()=>ModelDb.AllSharedEvents);
            Add("ancients","shared",()=>ModelDb.AllSharedAncients);
            foreach(var act in ModelDb.Acts){
                string id=act.Id.ToString();
                Add("events",id,()=>act.AllEvents);
                Add("ancients",id,()=>act.GetUnlockedAncients(u));
                Add("weak",id,()=>act.AllWeakEncounters);
                Add("normal",id,()=>act.AllRegularEncounters);
                Add("elite",id,()=>act.AllEliteEncounters);
                Add("boss",id,()=>act.AllBossEncounters);
            }
            foreach(var c in chars){
                var probeOwner=Owner(c);
                probeScope=For(c);
                bool InGroup(AbstractModel m)=>!Members.TryGetValue(m.GetType(),out var members) || members.Contains(c.GetType());
                bool Expected(AbstractModel m) => !roleMods.Contains(Owner(m)) ||
                    (StringComparer.OrdinalIgnoreCase.Equals(probeOwner,Owner(m)) && InGroup(m));
                var registered=ModelDb.Acts.Where(x=>x.Index>=0).ToArray();
                var selected=FilterActs(For(c),registered,u);
                var expectedIds=registered.Where(Expected).Select(x=>x.Id).ToArray();
                if(selected==null ? expectedIds.Length!=0 : !selected.Select(x=>x.Id).SequenceEqual(expectedIds)){
                    errors++;Log($"ACT mismatch {c.Id}");
                }
                var results=new List<string>();
                foreach(var group in tests.GroupBy(t=>t.kind)){
                    int kept=0,removed=0,bad=0,miss=0;
                    foreach(var t in group){
                        try{
                            probeHits=0;
                            var actual=t.read().ToArray();
                            if(probeHits==0){miss++;if(c==chars[0])Log($"unhooked {t.kind} {t.id}");}
                            var expected=t.raw.Where(Expected).ToArray();
                            kept+=actual.Length; removed+=t.raw.Length-expected.Length;
                            if(!actual.Select(x=>x.Id).SequenceEqual(expected.Select(x=>x.Id))){
                                bad++; if(bad==1)Log($"mismatch {c.Id} {t.kind} {t.id} expected={expected.Length} got={actual.Length}");
                            }
                        }catch(Exception e){bad++;if(bad==1) Log($"probe error {c.Id} {t.id} {e.Message}");}
                    }
                    results.Add($"{group.Key}={kept}/{removed}/{bad}/{miss}");
                }
                Log($"probe {c.Id} owner={probeOwner} "+string.Join(" ",results));
            }
            Log($"probe complete characters={chars.Length} sources={tests.Count} errors={errors}");
        } finally {probeScope=null; probing=false;}
    }
}
