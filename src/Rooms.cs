using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using HarmonyLib;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using GameHooks = MegaCrit.Sts2.Core.Hooks.Hook;

namespace Sts2CharacterIsolation;
public static partial class ModEntry
{
    static ActModel? CurrentAct(RunState state) =>
        (uint)state.CurrentActIndex<(uint)state.Acts.Count ? state.Act : null;

    static void GuardRooms()
    {
        Hook(typeof(RunManager),"GenerateRooms",nameof(FinalRooms));
        try{
            var setup=AccessTools.DeclaredMethod(typeof(RunManager),nameof(RunManager.SetUpNewSingleplayer));
            Patch.Value.Patch(setup,finalizer:new HarmonyMethod(typeof(ModEntry),nameof(ReleaseRejectedRun)));
        }catch(Exception e){Log($"FAILED room setup guard {e.Message}");}
        Hook(typeof(RunManager),"CreateRoom",nameof(AfterCreate),
            new[]{typeof(RoomType),typeof(MapPointType),typeof(AbstractModel)},pairedPrefix:nameof(BeforeCreate));
        Hook(typeof(RunManager),"EnterRoom",nameof(BeforeEnter),new[]{typeof(AbstractRoom)},true);
        Hook(typeof(RunManager),"EnterRoomWithoutExitingCurrentRoom",nameof(BeforeEnterNested),new[]{typeof(AbstractRoom),typeof(bool)},true);
        Hook(typeof(NMapScreen),"TravelToMapCoord",nameof(BeforeMapTravel),new[]{typeof(MapCoord)},true);
        Hook(typeof(RoomSet),"set_Boss",nameof(KeepBoss),null,true);
        Hook(typeof(RoomSet),"set_SecondBoss",nameof(KeepSecond),null,true);
        Hook(typeof(RoomSet),"set_Ancient",nameof(KeepAncient),null,true);
        Hook(typeof(GameHooks),"ModifyNextEvent",nameof(KeepEvent));
    }
    static bool PermitSlot(RoomSet rooms,AbstractModel? candidate,string slot)
    {
        if(candidate==null || probing || candidate.GetType().Assembly==typeof(AbstractModel).Assembly ||
           !TryGetRunIsolation(out var context) || Fits(context.Scope,candidate))return true;
        bool belongs=false;
        var acts=context.State.Acts;
        for(int i=0;i<acts.Count;i++){
            if(!ReferenceEquals(acts[i].GetRoomsDebug(),rooms))continue;
            belongs=true;
            break;
        }
        if(!belongs)return true;
        Denied(context.Scope,candidate,slot);
        return false;
    }
    static bool KeepBoss(RoomSet __instance,EncounterModel __0)=>PermitSlot(__instance,__0,"boss");
    static bool KeepSecond(RoomSet __instance,EncounterModel? __0)=>PermitSlot(__instance,__0,"second-boss");
    static bool KeepAncient(RoomSet __instance,AncientEventModel __0)=>PermitSlot(__instance,__0,"ancient");
    static void KeepEvent(EventModel __1,ref EventModel __result)
    {
        if(__result!=__1 && Block(__result,"modify-event"))__result=__1;
    }

    [Flags]
    enum RoomPools { None=0, Events=1, Normal=2, Elite=4, Boss=8, Ancient=16, All=Events|Normal|Elite|Boss|Ancient }

    static RoomPools PoolsFor(RoomType roomType,MapPointType pointType) => roomType switch {
        RoomType.Monster=>RoomPools.Normal,
        RoomType.Elite=>RoomPools.Elite,
        RoomType.Boss=>RoomPools.Boss, // primary and second Boss slots are validated together
        RoomType.Event when pointType==MapPointType.Ancient=>RoomPools.Ancient,
        RoomType.Event=>RoomPools.Events,
        _=>RoomPools.None
    };

    sealed class MissingRequiredRoom(string message):InvalidOperationException(message);

    // SetUpNewSingleplayer installs State before generating rooms. Do not leave it
    // installed on our own generation refusal, or touch unrelated errors / saves.
    static void ReleaseRejectedRun(RunManager __instance,RunState __0,Exception? __exception)
    {
        if(__exception is not MissingRequiredRoom || !ReferenceEquals(__instance.DebugOnlyGetState(),__0))return;
        Log("MAP start refused: "+__exception.Message);
        __instance.CleanUp(false);
    }

    readonly record struct RoomPass(RunState State,ActModel Act,Scope Active,RoomSet? Rooms)
    {
        internal RoomPass(RunIsolation context,ActModel act):this(context.State,act,context.Scope,act.GetRoomsDebug()){}
    }

    static void MapRooms(ActModel __instance,RunState __0)
    {
        if(!probing && TryGetRunIsolation(out var context) && ReferenceEquals(__0,context.State))
            ScreenRooms(new RoomPass(context,__instance),RoomPools.All,true);
    }
    static void FinalRooms()
    {
        if(probing || !TryGetRunIsolation(out var context))return;
        foreach(var act in context.State.Acts)ScreenRooms(new RoomPass(context,act),RoomPools.All,false);
    }
    static void RepairSlots<T>(List<T> items,Func<T,bool> allowed,Func<T,T?> fallback,Action<T> removed,
        Func<T,bool>? alternate=null) where T:class
    {
        (bool Searched,T? Item) primary=default,secondary=default;
        for(int i=items.Count-1;i>=0;i--){
            var old=items[i];
            if(allowed(old))continue;
            // Share even a miss within this synchronous pass. Normal encounters
            // distinguish weak vs. regular; all other lists use a single group.
            ref var cached=ref (alternate?.Invoke(old)==true ? ref secondary : ref primary);
            if(!cached.Searched)cached=(true,fallback(old));
            if(cached.Item is {} candidate && allowed(candidate))items[i]=candidate;
            else items.RemoveAt(i);
            removed(old);
        }
    }
    static ActModel? NativeActFor(ActModel act,RunState state) => NativeActDefaults().FirstOrDefault(a=>a.Index==act.Index && a.IsUnlocked(state.UnlockState));

    static void ScreenRooms(RoomPass pass,RoomPools pools,bool report)
    {
        var (state,act,active,rooms)=pass;
        if(rooms==null){
            if(pools==RoomPools.All)throw new MissingRequiredRoom($"No room set for {act.Id}");
            return;
        }
        try{
            bool Good(AbstractModel m)=>Fits(active,m);
            // Only reuse events from the generated list: it already respects the game's epoch gates.
            if((pools&RoomPools.Events)!=0)
                RepairSlots(rooms.events,Good,_=>rooms.events.FirstOrDefault(Good),m=>Denied(active,m,"event"));
            if((pools&RoomPools.Normal)!=0)
                RepairSlots(rooms.normalEncounters,Good,m=>(m.IsWeak?act.AllWeakEncounters:act.AllRegularEncounters).FirstOrDefault(Good),
                    m=>Denied(active,m,"monster"),m=>m.IsWeak);
            if((pools&RoomPools.Elite)!=0)
                RepairSlots(rooms.eliteEncounters,Good,_=>act.AllEliteEncounters.FirstOrDefault(Good),m=>Denied(active,m,"elite"));
            var boss=(pools&RoomPools.Boss)!=0 ? ScreenBosses(rooms,act,state,active) : null;
            if((pools&RoomPools.Ancient)!=0)ScreenAncient(rooms,act,state,active);
            if(report && Diagnostics)Log($"MAP {active.Mod} act={act.Id} events={rooms.events.Count} normal={rooms.normalEncounters.Count} elite={rooms.eliteEncounters.Count} boss={boss?.Id} second={rooms.SecondBoss?.Id}");
        }catch(Exception e){
            Log($"MAP error {act.Id} {e.Message}");
        }
        // Check the actual installed slot before the host reads BossEncounter.Id,
        // including after other setters or an unrelated repair failed.
        if(pools==RoomPools.All &&
           (act.GetRoomsDebug() is not {} installedRooms || GameAccessors.Boss(installedRooms) is not {} installed || !Fits(active,installed)))
            throw new MissingRequiredRoom($"{act.Id} has no usable boss");
    }

    static T? ResolvePrimary<T>(T? primary,T? second,Func<T,bool> allowed,Func<T?> fallback) where T:class
    {
        if(primary!=null && allowed(primary))return primary;
        var next=fallback();
        if(next!=null && allowed(next))return next;
        return second!=null && allowed(second) ? second : null;
    }

    static EncounterModel? ScreenBosses(RoomSet rooms,ActModel act,RunState state,Scope active)
    {
        var boss=GameAccessors.Boss(rooms);
        var second=rooms.SecondBoss;
        if(boss==null || !Fits(active,boss)){
            if(boss!=null)Denied(active,boss,"map-boss");
            boss=ResolvePrimary<EncounterModel>(null,second,e=>Fits(active,e),()=>BossFallback(act,state,active,second));
            if(boss!=null)rooms.Boss=boss;
            else Log($"MAP WARNING no safe boss {act.Id}");
        }
        if(second!=null){
            bool allowed=Fits(active,second);
            if(!allowed || second.Id==boss?.Id){
                if(!allowed)Denied(active,second,"map-second");
                rooms.SecondBoss=act.AllBossEncounters.FirstOrDefault(e=>Fits(active,e)&&e.Id!=boss?.Id);
            }
        }
        return boss;
    }

    static void ScreenAncient(RoomSet rooms,ActModel act,RunState state,Scope active)
    {
        var ancient=GameAccessors.Ancient(rooms);
        if(ancient!=null && Fits(active,ancient))return;
        if(ancient!=null)Denied(active,ancient,"map-ancient");
        ancient=AncientFallback(act,state,active);
        if(ancient!=null)rooms.Ancient=ancient;
        else Log($"MAP WARNING no safe ancient {act.Id}");
    }

    static EncounterModel? BossFallback(ActModel act,RunState state,Scope active,EncounterModel? avoid=null) =>
        act.AllBossEncounters.FirstOrDefault(e=>Fits(active,e) && e.Id!=avoid?.Id) ??
        NativeActFor(act,state)?.AllBossEncounters.FirstOrDefault(e=>Fits(active,e) && e.Id!=avoid?.Id);

    static AncientEventModel? AncientFallback(ActModel act,RunState state,Scope active) =>
        act.GetUnlockedAncients(state.UnlockState).Concat(state.UnlockState.SharedAncients).FirstOrDefault(m=>Fits(active,m)) ??
        NativeActFor(act,state)?.GetUnlockedAncients(state.UnlockState).FirstOrDefault(m=>Fits(active,m));

    static (T? Item,int Offset) PlanEvent<T>(IReadOnlyList<T> events,int cursor,Func<T,bool> eligible,Func<T,bool> visited) where T:class
    {
        (T? Item,int Offset) repeat=(null,0);
        for(int i=0;i<events.Count;i++){
            var item=events[(int)(((long)cursor+i)%events.Count)];
            if(!eligible(item))continue;
            if(!visited(item))return (item,i);
            if(repeat.Item==null)repeat=(item,i);
        }
        return repeat;
    }

    static TOut? CommitPlannedEvent<T,TOut>((T? Item,int Offset) plan,Func<T,T?> modify,Func<T,bool> allowed,
        Func<T,TOut> create,Action<T,int> record) where T:class where TOut:class
    {
        if(plan.Item is not {} original || !allowed(original))return null;
        // Modification is part of the actual draw, never a probe. The host no longer receives
        // PullNextEvent for this draw, so nothing can record an event before this validation.
        var candidate=modify(original);
        var selected=candidate!=null && allowed(candidate) ? candidate : original;
        var room=create(selected);
        record(selected,plan.Offset);
        return room;
    }

    static EventRoom? SelectEventRoom(RoomPass pass,bool ancient,bool naturalDraw)
    {
        var (state,act,active,rooms)=pass;
        if(ancient){
            var current=rooms==null ? null : GameAccessors.Ancient(rooms);
            var safe=current!=null && Fits(active,current) ? current : AncientFallback(act,state,active);
            return safe==null ? null : new EventRoom(safe);
        }
        if(rooms==null)return null;
        var plan=PlanEvent(rooms.events,rooms.eventsVisited,e=>Fits(active,e) && e.IsAllowed(state),
            e=>state.VisitedEventIds.Contains(e.Id));
        if(!naturalDraw)return plan.Item is {} item ? new EventRoom(item) : null;
        return CommitPlannedEvent(plan,e=>GameHooks.ModifyNextEvent(state,e),e=>Fits(active,e),e=>new EventRoom(e),(e,offset)=>{
            state.AddVisitedEvent(e);
            rooms.eventsVisited+=offset; // the host adds the final increment upon successful room entry
        });
    }

    static EncounterModel? SelectBoss(RoomPass pass)
    {
        var (state,act,active,rooms)=pass;
        if(rooms!=null){
            var boss=GameAccessors.Boss(rooms);
            var upcoming=rooms.bossEncountersVisited!=0 ? rooms.SecondBoss??boss : boss;
            if(upcoming!=null && Fits(active,upcoming))return upcoming;
        }
        return BossFallback(act,state,active);
    }

    static bool BeforeMapTravel(MapCoord __0,ref Task __result)
    {
        if(probing || !TryGetRunIsolation(out var context) ||
           context.State.Map?.GetPoint(__0)?.PointType!=MapPointType.Boss ||
           CurrentAct(context.State) is not {} act || SelectBoss(new RoomPass(context,act))!=null)return true;
        // A terminal boss point must not be consumed as an empty map room. Cancel the
        // UI travel before it fades out or the host mutates VisitedMapCoords.
        Log($"MAP WARNING no safe boss {act.Id}; travel not started");
        __result=Task.CompletedTask;
        return false;
    }

    static CombatRoom? SelectCombatRoom(RoomPass pass,RoomType type)
    {
        var (state,act,active,rooms)=pass;
        EncounterModel? safe=null;
        if(type==RoomType.Boss){
            safe=SelectBoss(pass);
        }else if(type is RoomType.Monster or RoomType.Elite){
            var pool=type==RoomType.Monster ? rooms?.normalEncounters : rooms?.eliteEncounters;
            if(rooms!=null && pool!=null){
                var cursor=type==RoomType.Monster ? rooms.normalEncountersVisited : rooms.eliteEncountersVisited;
                for(int i=0;i<pool.Count;i++){
                    var m=pool[(int)(((long)cursor+i)%pool.Count)];
                    if(Fits(active,m)){safe=m;break;}
                }
            }
            if(safe==null){
                IEnumerable<EncounterModel> Candidates(ActModel a)=>type==RoomType.Monster
                    ? a.AllRegularEncounters.Concat(a.AllWeakEncounters) : a.AllEliteEncounters;
                safe=Candidates(act).FirstOrDefault(m=>Fits(active,m));
                if(safe==null && NativeActFor(act,state) is {} native)safe=Candidates(native).FirstOrDefault(m=>Fits(active,m));
            }
        }
        return safe==null ? null : new CombatRoom(safe.ToMutable(),state);
    }

    static bool BeforeCreate(RoomType __0,MapPointType __1,AbstractModel? __2,ref AbstractRoom __result)
    {
        var type=__0;
        var pools=PoolsFor(type,__1);
        if(pools==RoomPools.None || probing || !TryGetRunIsolation(out var context) ||
           CurrentAct(context.State) is not {} act)return true;
        if((type==RoomType.Event ? __2 is EventModel : __2 is EncounterModel) && !BlockInScope(context.Scope,__2,"create-room"))return true;
        var pass=new RoomPass(context,act);
        // Generation checks all pools. Travel repairs only the pool being consumed;
        // other pools will be checked against live data when they are used.
        ScreenRooms(pass,pools,false);
        // Return a non-null room even after rejection: the host has already begun travel
        // and dereferences CreateRoom's result to record map history.
        __result=(type==RoomType.Event ? SelectEventRoom(pass,__1==MapPointType.Ancient,true) :
            (AbstractRoom?)SelectCombatRoom(pass,type)) ?? SafeMapRoom(act,type);
        return false;
    }

    static AbstractRoom SafeMapRoom(ActModel act,RoomType type)
    {
        Log($"MAP WARNING no safe {type} in {act.Id}; returning to map without entering rejected room");
        return new MapRoom();
    }

    static bool TryRedirect(AbstractRoom room,out AbstractRoom? replacement,out ActModel? act)
    {
        replacement=null;
        act=null;
        if(room is not (EventRoom or CombatRoom) || probing || !TryGetRunIsolation(out var context) ||
           CurrentAct(context.State) is not {} current)return false;
        act=current;
        var active=context.Scope;
        try{
            // Explicit/direct room entry does not draw an event. Selection here must not invoke
            // ModifyNextEvent, advance the cursor or write a visited event before entry.
            if(room is EventRoom ev && BlockInScope(active,ev.CanonicalEvent,"direct-event")){
                replacement=SelectEventRoom(new RoomPass(context,current),ev.CanonicalEvent is AncientEventModel,false);
                return true;
            }
            if(room is CombatRoom battle && BlockInScope(active,battle.Encounter,"direct-encounter")){
                replacement=SelectCombatRoom(new RoomPass(context,current),battle.RoomType);
                return true;
            }
        }catch(Exception e){
            Log($"MAP redirect refused: {e.Message}");
            return true;
        }
        return false;
    }

    static void AfterCreate(ref AbstractRoom __result)
    {
        if(TryRedirect(__result,out var safe,out var act))__result=safe??SafeMapRoom(act!,__result.RoomType);
    }
    static bool BeforeEnter(ref AbstractRoom __0,ref Task __result)=>GuardEntry(ref __0,ref __result,false);
    static bool BeforeEnterNested(ref AbstractRoom __0,ref Task __result)=>GuardEntry(ref __0,ref __result,true);
    static bool GuardEntry(ref AbstractRoom room,ref Task result,bool nested)
    {
        if(!TryRedirect(room,out var safe,out var act))return true;
        if(safe!=null){room=safe;return true;}
        // Keep an existing room/stack intact. For ordinary map travel the host has
        // already exited the previous room, so returning to the map is the safe option.
        if(!nested && RunManager.Instance.DebugOnlyGetState()?.CurrentRoomCount==0){
            room=SafeMapRoom(act!,room.RoomType);
            return true;
        }
        Log($"MAP WARNING no safe {room.RoomType} in {act!.Id}; entry skipped");
        result=Task.CompletedTask;
        return false;
    }
}
