using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Rooms;

namespace Sts2CharacterIsolation;

public static partial class ModEntry
{
    // Resolve each private field once. A missing field must never be confused with
    // an empty slot; prefer the public getter on an incompatible host.
    static class GameAccessors
    {
        static readonly FieldInfo? BossField=Field(typeof(RoomSet),"_boss",typeof(EncounterModel));
        static readonly FieldInfo? AncientField=Field(typeof(RoomSet),"_ancient",typeof(AncientEventModel));
        static readonly FieldInfo? OptionsField=Field(typeof(CardReward),"_cards",typeof(List<CardCreationResult>));

        static FieldInfo? Field(Type owner,string name,Type expected)
        {
            var field=AccessTools.Field(owner,name);
            return field is {IsStatic:false} && field.FieldType==expected ? field : null;
        }

        internal static void Validate()
        {
            if(BossField==null)Log("WARNING RoomSet._boss unavailable; using public getter");
            if(AncientField==null)Log("WARNING RoomSet._ancient unavailable; using public getter");
            if(OptionsField==null)Log("FAILED CardReward._cards incompatible; reward trimming unavailable, choice and grant guards remain");
        }

        internal static EncounterModel? Boss(RoomSet rooms)
        {
            if(BossField!=null)return BossField.GetValue(rooms) as EncounterModel;
            try{return rooms.Boss;}
            catch(InvalidOperationException){return null;}
        }
        internal static AncientEventModel? Ancient(RoomSet rooms) => AncientField!=null
            ? AncientField.GetValue(rooms) as AncientEventModel : rooms.HasAncient ? rooms.Ancient : null;
        internal static List<CardCreationResult>? Options(CardReward reward) =>
            OptionsField?.GetValue(reward) as List<CardCreationResult>;
    }
}
