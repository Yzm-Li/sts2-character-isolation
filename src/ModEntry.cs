using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Unlocks;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Factories;
using MegaCrit.Sts2.Core.Nodes.Screens.CharacterSelect;
using MegaCrit.Sts2.Core.Random;

namespace Sts2CharacterIsolation;

[ModInitializer("Initialize")]
public static partial class ModEntry
{
    static readonly Lazy<Harmony> Patch = new(()=>new Harmony("local.sts2.characterisolation"));
    static readonly Dictionary<Assembly,string> Owners = new();
    static readonly HashSet<MethodInfo> Installed = new();
    static readonly HashSet<(string,Type)> Seen = new();
    static bool tested;
    static void Hook(Type type,string method,string handler,Type[]? args=null,bool prefix=false,string? pairedPrefix=null)
    {
        try {
            var target = args==null ? AccessTools.Method(type,method) : AccessTools.Method(type,method,args);
            if(target == null) throw new MissingMethodException();
            if(target.ReflectedType!=target.DeclaringType)
                target=AccessTools.DeclaredMethod(target.DeclaringType,method,target.GetParameters().Select(p=>p.ParameterType).ToArray()) ?? throw new MissingMethodException();
            if(target.IsAbstract) return; // 抽象声明没有方法体，子类由 HookVirtual 单独处理
            if(Installed.Contains(target)) return;
            var hm=new HarmonyMethod(typeof(ModEntry),handler){priority=Priority.Last};
            if(!prefix && Harmony.GetPatchInfo(target) is { } patches)
                hm.after=patches.Postfixes.Select(p=>p.owner).Distinct().ToArray();
            if(pairedPrefix!=null) Patch.Value.Patch(target,prefix:new HarmonyMethod(typeof(ModEntry),pairedPrefix){priority=Priority.Last},postfix:hm);
            else if(prefix) Patch.Value.Patch(target,prefix:hm); else Patch.Value.Patch(target,postfix:hm);
            Installed.Add(target);
        } catch(Exception e){Log($"FAILED {type.Name}.{method} {e.Message}");}
    }
    // 基类虚方法被覆盖时，打在基类上的后置补丁不会进入覆盖实现。
    // 这里对基类与所有实际声明该方法的子类分别打补丁，避免漏网。
    static Type[] ConcreteGameTypes(Assembly assembly) =>
        AccessTools.GetTypesFromAssembly(assembly)
            .Where(t => !t.IsAbstract).ToArray();

    static void HookVirtual<TBase>(Type[] types,string method,string handler,Type[]? args=null)
    {
        // 基类可能是抽象类但方法有具体实现（如 EventModel.IsAllowed），必须照样挂钩
        Hook(typeof(TBase),method,handler,args);
        foreach(var t in types){
            if(!typeof(TBase).IsAssignableFrom(t))continue;
            if(AccessTools.DeclaredMethod(t,method,args) != null) Hook(t,method,handler,args);
        }
    }
    static void RegisterGroup(string name,Action register)
    {
        var before=Installed.Count;
        long started=Diagnostics ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
        register();
        if(Diagnostics)Log($"DEBUG {name} regularHooks={Installed.Count-before} elapsedMs={System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds:F2}");
    }
    public static void Initialize()
    {
        GameAccessors.Validate();
        RegisterGroup("lifecycle",GuardLifecycle);
        RegisterGroup("cross-color",HookCrossColor);
        RegisterGroup("model-pools",GuardPools);
        RegisterGroup("grants",GuardGifts);
        RegisterGroup("rewards",GuardRewards);
        RegisterGroup("rooms",GuardRooms);
        Log($"v{BuildVersion} active solo hooks={Installed.Count}");
    }
    static void GuardLifecycle()
    {
        Hook(typeof(NCharacterSelectScreen),"InitializeSingleplayer",nameof(Audit));
        Hook(typeof(NCharacterSelectScreen),"SelectCharacter",nameof(Audit));
        Hook(typeof(MegaCrit.Sts2.Core.Nodes.Screens.MainMenu.NMainMenu),"_Ready",nameof(Audit));

        Hook(typeof(MegaCrit.Sts2.Core.Nodes.NGame),"StartNewSingleplayerRun",nameof(SoloActs),null,true);

        Hook(typeof(RunManager),nameof(RunManager.CleanUp),nameof(ForgetRun),new[]{typeof(bool)},true);
    }
    static void GuardPools()
    {
        // 卡牌
        Hook(typeof(CardPoolModel),"GetUnlockedCards",nameof(Cards));
        Hook(typeof(CardFactory),"FilterForRun",nameof(Cards));
        Hook(typeof(CardFactory),"FilterForCombat",nameof(Cards));

        // Share one reflection scan across all five hooks, then release the array.
        var gameTypes = ConcreteGameTypes(typeof(AbstractModel).Assembly);
        // 遗物
        HookVirtual<RelicPoolModel>(gameTypes,"GetUnlockedRelics",nameof(Relics),new[]{typeof(UnlockState)});
        Hook(typeof(RelicGrabBag),"Populate",nameof(SharedRelics),new[]{typeof(IEnumerable<RelicModel>),typeof(Rng)},true);
        Hook(typeof(RelicModel),"IsAllowed",nameof(Allowed),new[]{typeof(IRunState)});

        // 药水（0.2.4 完全未覆盖）
        HookVirtual<PotionPoolModel>(gameTypes,"GetUnlockedPotions",nameof(Potions),new[]{typeof(UnlockState)});
        Hook(typeof(PotionFactory),"GetPotionOptions",nameof(Potions),new[]{typeof(Player)});

        // 事件（含被覆盖的 IsAllowed）
        HookVirtual<EventModel>(gameTypes,"IsAllowed",nameof(Allowed),new[]{typeof(IRunState)});
        HookVirtual<ActModel>(gameTypes,"get_AllEvents",nameof(Events));
        Hook(typeof(ModelDb),"get_AllSharedEvents",nameof(Events));

        // 遭遇 / Boss
        Hook(typeof(ActModel),"get_AllEncounters",nameof(Bosses));
        Hook(typeof(ActModel),"get_AllWeakEncounters",nameof(Bosses));
        Hook(typeof(ActModel),"get_AllRegularEncounters",nameof(Bosses));
        Hook(typeof(ActModel),"get_AllEliteEncounters",nameof(Bosses));
        Hook(typeof(ActModel),"get_AllBossEncounters",nameof(Bosses));
        Hook(typeof(ActModel),"GenerateRooms",nameof(MapRooms),new[]{typeof(RunState)});

        // 先古（0.2.4 完全未覆盖）
        HookVirtual<ActModel>(gameTypes,"GetUnlockedAncients",nameof(Ancients),new[]{typeof(UnlockState)});
        Hook(typeof(ModelDb),"get_AllSharedAncients",nameof(Ancients));
        Hook(typeof(UnlockState),"get_SharedAncients",nameof(Ancients));
    }
    static bool indexed;
    static void Index()
    {
        foreach(var mod in ModManager.GetLoadedMods())
            foreach(var assembly in mod.assemblies)
                if(mod.manifest?.id is {Length:>0} id) {
                    if(assembly==mod.GetType().Assembly || assembly==typeof(Harmony).Assembly || assembly==typeof(GD).Assembly) continue;
                    if(Owners.TryGetValue(assembly,out var prev) && !StringComparer.OrdinalIgnoreCase.Equals(prev,id)){
                        Owners[assembly]="@"+assembly.FullName;
                        Log($"ambiguous assembly {assembly.GetName().Name} owners={prev},{id}");
                    } else Owners[assembly]=id;
                }
        indexed=true;
    }
    static string Owner(AbstractModel m)
    {
        var a=m.GetType().Assembly;
        if(a==typeof(AbstractModel).Assembly) return "Vanilla";
        return Owners.TryGetValue(a,out var id)?id:"@"+a.FullName;
    }
    // Only mods with registered characters are subject to isolation. Classify once at
    // the main menu, before any run. Fall back to assembly identity for unresolved IDs.
    static class Roster
    {
        internal static readonly HashSet<string> Owners = new(StringComparer.OrdinalIgnoreCase);
    }
    static HashSet<string> CharacterOwners => Roster.Owners;
    static string? RequiredOwner(string source) => source!="Vanilla" && CharacterOwners.Contains(source) ? source : null;
    public static bool IsAllowed(string active,string source) =>
        RequiredOwner(source) is not {} required || StringComparer.OrdinalIgnoreCase.Equals(active,required);

    // The game caches derived enumerables (notably ActModel's encounter pools).
    // Store the resolver, never the hero from the getter that constructed the query.
    static IEnumerable<T> DeferredPool<T,TContext>(IEnumerable<T> source,Func<TContext?> resolve,
        Func<TContext,T,bool> allowed) where TContext:struct => source switch {
        T[] array=>DeferredArray(array,resolve,allowed),
        // A derived List can supply its own IEnumerable<T>. Preserve that custom enumerator.
        List<T> list when source.GetType()==typeof(List<T>)=>DeferredList(list,resolve,allowed),
        _=>DeferredSequence(source,resolve,allowed)
    };
    static IEnumerable<T> DeferredArray<T,TContext>(T[] source,Func<TContext?> resolve,
        Func<TContext,T,bool> allowed) where TContext:struct
    {
        if(resolve() is {} scope){
            foreach(var item in source)if(allowed(scope,item))yield return item;
        }else foreach(var item in source)yield return item;
    }
    static IEnumerable<T> DeferredList<T,TContext>(List<T> source,Func<TContext?> resolve,
        Func<TContext,T,bool> allowed) where TContext:struct
    {
        // Use the version-checked List<T>.Enumerator, not an index loop on a mutable list.
        var current=resolve();
        foreach(var item in source)
            if(current is not {} scope || allowed(scope,item))yield return item;
    }
    static IEnumerable<T> DeferredSequence<T,TContext>(IEnumerable<T> source,Func<TContext?> resolve,
        Func<TContext,T,bool> allowed) where TContext:struct
    {
        var current=resolve();
        foreach(var item in source)
            if(current is not {} scope || allowed(scope,item))yield return item;
    }
    static void Apply<T>(ref IEnumerable<T> pool) where T:AbstractModel
    {
        if(pool==null)return;
        if(probing || Diagnostics){
            if(Active() is not Scope active)return;
            if(probing)probeHits++;
            else if(Seen.Add((active.Hero.FullName ?? active.Mod,typeof(T))))
                Log($"live {active.Mod}/{active.Hero.Name} {typeof(T).Name}");
        }else if(!TryGetSoloRun(out _,out _,out _))return;
        pool=DeferredPool<T,Scope>(pool,Active,static (scope,item)=>Fits(scope,item));
    }
    static IEnumerable<CardModel> Cards(IEnumerable<CardModel> result){Apply(ref result);return result;}
    static IEnumerable<RelicModel> Relics(IEnumerable<RelicModel> result){Apply(ref result);return result;}
    static IEnumerable<EventModel> Events(IEnumerable<EventModel> result){Apply(ref result);return result;}
    static IEnumerable<EncounterModel> Bosses(IEnumerable<EncounterModel> result){Apply(ref result);return result;}
    static IEnumerable<PotionModel> Potions(IEnumerable<PotionModel> result){Apply(ref result);return result;}
    static IEnumerable<AncientEventModel> Ancients(IEnumerable<AncientEventModel> result){Apply(ref result);return result;}
    static bool SharedRelics(ref IEnumerable<RelicModel> __0)
    {
        if(__0!=null && Active() is Scope active) __0=__0.Where(item=>Fits(active,item)).ToArray();
        return true;
    }
    static void Allowed(AbstractModel __instance,ref bool __result)
    {
        if(!__result)return;
        if(probing){
            if(probeScope is Scope scope)__result=Fits(scope,__instance);
            return;
        }
        var checkColors=__instance is MegaCrit.Sts2.Core.Models.Events.ColorfulPhilosophers;
        // Ordinary vanilla ownership is unconditionally accepted by Fits. This does not
        // skip host eligibility (it already returned true) or the Philosopher quota.
        if(!checkColors && __instance.GetType().Assembly==typeof(AbstractModel).Assembly)return;
        if(!TryGetRunIsolation(out var context))return;
        __result=Fits(context.Scope,__instance);
        // Colorful Philosophers must not remain selectable when every other
        // source would produce an incomplete common/uncommon/rare set.
        if(__result && checkColors)
            __result=OtherPools(context.Player,SourceRule.ThreePerRarity).Any();
    }
}
