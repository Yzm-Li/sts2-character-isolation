using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;

namespace Sts2CharacterIsolation;
public static partial class ModEntry
{
    static readonly FieldInfo BossField=AccessTools.Field(typeof(RoomSet),"_boss");
    static readonly FieldInfo AncientField=AccessTools.Field(typeof(RoomSet),"_ancient");
    static void GuardRooms()
    {
        Hook(typeof(RunManager),"GenerateRooms",nameof(FinalRooms));
        Hook(typeof(RunManager),"CreateRoom",nameof(AfterCreate),pairedPrefix:nameof(BeforeCreate));
        Hook(typeof(RunManager),"EnterRoom",nameof(DirectRoom),null,true);
        Hook(typeof(RunManager),"EnterRoomWithoutExitingCurrentRoom",nameof(DirectRoom),null,true);
        Hook(typeof(RoomSet),"set_Boss",nameof(KeepBoss),null,true);
        Hook(typeof(RoomSet),"set_SecondBoss",nameof(KeepSecond),null,true);
        Hook(typeof(RoomSet),"set_Ancient",nameof(KeepAncient),null,true);
        Hook(typeof(MegaCrit.Sts2.Core.Hooks.Hook),"ModifyNextEvent",nameof(KeepEvent));
    }
    static bool PermitSlot(RoomSet rooms,AbstractModel? candidate,AbstractModel? old,string slot)
    {
        if(candidate==null || old==null || probing || Active() is not Scope active)return true;
        var act=RunManager.Instance.DebugOnlyGetState()?.Acts.FirstOrDefault(a=>ReferenceEquals(a.GetRoomsDebug(),rooms));
        if(act==null)return true;
        if(Fits(active,candidate) || !Fits(active,old))return true;
        Denied(active,candidate,slot);
        return false;
    }
    static bool KeepBoss(RoomSet __instance,EncounterModel __0)=>
        PermitSlot(__instance,__0,BossField?.GetValue(__instance) as EncounterModel,"boss");
    static bool KeepSecond(RoomSet __instance,EncounterModel? __0)=>
        PermitSlot(__instance,__0,__instance.SecondBoss??BossField?.GetValue(__instance) as EncounterModel,"second-boss");
    static bool KeepAncient(RoomSet __instance,AncientEventModel __0)=>
        PermitSlot(__instance,__0,AncientField?.GetValue(__instance) as AncientEventModel,"ancient");
    static void KeepEvent(EventModel __1,ref EventModel __result)
    {
        if(__result!=__1 && Block(__result,"modify-event"))__result=__1;
    }

    static void MapRooms(ActModel __instance,RunState __0)
    {
        if(Active() is Scope active && !probing)ScreenRooms(__instance,__0,active,true);
    }
    static void FinalRooms()
    {
        if(probing || Active() is not Scope active || RunManager.Instance.DebugOnlyGetState() is not {} state)return;
        foreach(var act in state.Acts)ScreenRooms(act,state,active,false);
    }
    static void ScreenRooms(ActModel act,RunState state,Scope active,bool report)
    {
        try{
            var rooms=act.GetRoomsDebug();
            if(rooms==null)return;
            bool Good(AbstractModel m)=>Fits(active,m);
            void Repair<T>(List<T> items,string name,Func<T,IEnumerable<T>> pool) where T:AbstractModel
            {
                for(int i=items.Count-1;i>=0;i--){
                    var old=items[i];
                    if(Good(old))continue;
                    var safe=pool(old).FirstOrDefault(m=>Good(m))??items.FirstOrDefault(m=>Good(m));
                    if(safe!=null)items[i]=safe;
                    else if(items.Count>1)items.RemoveAt(i);
                    else{Log($"MAP WARNING no fallback {act.Id} {name}");continue;}
                    Denied(active,old,name);
                }
            }
            Repair(rooms.events,"event",_=>act.AllEvents.Concat(ModelDb.AllSharedEvents).Where(e=>e.IsAllowed(state)));
            Repair(rooms.normalEncounters,"monster",e=>e.IsWeak?act.AllWeakEncounters:act.AllRegularEncounters);
            Repair(rooms.eliteEncounters,"elite",_=>act.AllEliteEncounters);
            var boss=BossField?.GetValue(rooms) as EncounterModel;
            var second=rooms.SecondBoss;
            var ancient=AncientField?.GetValue(rooms) as AncientEventModel;
            if(boss!=null && !Good(boss)){
                var safe=act.AllBossEncounters.Where(e=>Good(e)).OrderBy(e=>e.Id==second?.Id).FirstOrDefault();
                if(safe!=null){Denied(active,boss,"map-boss");rooms.Boss=boss=safe;}
                else Log($"MAP WARNING no boss {act.Id}");
            }
            if(second!=null && !Good(second)){
                Denied(active,second,"map-second");
                rooms.SecondBoss=act.AllBossEncounters.FirstOrDefault(e=>Good(e)&&e.Id!=boss?.Id);
            }
            if(ancient!=null && !Good(ancient)){
                var safe=act.GetUnlockedAncients(state.UnlockState).Concat(state.UnlockState.SharedAncients).FirstOrDefault(m=>Good(m));
                if(safe!=null){Denied(active,ancient,"map-ancient");rooms.Ancient=safe;}
                else Log($"MAP WARNING no ancient {act.Id}");
            }
            if(report)Log($"MAP {active.Mod} act={act.Id} events={rooms.events.Count} normal={rooms.normalEncounters.Count} elite={rooms.eliteEncounters.Count} boss={boss?.Id} second={rooms.SecondBoss?.Id}");
        }catch(Exception e){Log($"MAP error {act.Id} {e.Message}");}
    }
    static void BeforeCreate(ref AbstractModel? __2)
    {
        if(probing || Active() is not Scope active || RunManager.Instance.DebugOnlyGetState() is not {} state ||
           CurrentAct(state) is not {} act)return;
        ScreenRooms(act,state,active,false);
        if(__2 is EventModel or EncounterModel && Block(__2,"create-room"))__2=null;
    }
    static void AfterCreate(ref AbstractRoom __result)=>DirectRoom(ref __result);
    static void DirectRoom(ref AbstractRoom __0)
    {
        if(probing || Active() is not Scope active || RunManager.Instance.DebugOnlyGetState() is not {} state ||
            CurrentAct(state) is not {} act)return;
        try{
            if(__0 is EventRoom ev && Block(ev.CanonicalEvent,"direct-event")){
                ScreenRooms(act,state,active,false);
                var safe=ev.CanonicalEvent is AncientEventModel ? act.PullAncient() : act.PullNextEvent(state);
                if(Fits(active,safe))__0=new EventRoom(safe);
                else Log($"MAP WARNING no safe event {act.Id}");
            }else if(__0 is CombatRoom battle && Block(battle.Encounter,"direct-encounter")){
                ScreenRooms(act,state,active,false);
                var safe=act.PullNextEncounter(battle.RoomType);
                if(Fits(active,safe))__0=new CombatRoom(safe.ToMutable(),state);
                else Log($"MAP WARNING no safe combat {act.Id}");
            }
        }catch(Exception e){Log($"MAP redirect failed {e.Message}");}
    }
}
