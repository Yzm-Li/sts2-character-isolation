using System;
using System.Text.Json;
using System.Collections.Generic;
using System.Linq;
using MegaCrit.Sts2.Core.Models;
using GD=Godot.GD;

namespace Sts2CharacterIsolation;

public static partial class ModEntry
{
    static string BuildVersion
    {
        get{
            using var stream=typeof(ModEntry).Assembly.GetManifestResourceStream("isolation.manifest")
                ?? throw new InvalidOperationException("Build manifest missing");
            using var manifest=JsonDocument.Parse(stream);
            return manifest.RootElement.GetProperty("version").GetString() ?? "unknown";
        }
    }

    static bool Diagnostics => DiagnosticsSettings.Enabled || probing;
    static class DiagnosticsSettings
    {
        internal static readonly bool Enabled=Environment.GetEnvironmentVariable("STS2_ISOLATION_DEBUG")=="1" ||
            Environment.GetEnvironmentVariable("STS2_ISOLATION_PROBE")=="1";
    }
    // Allocated only in diagnostic mode; aggregate during the membership pass.
    sealed class MembershipStats(CharacterModel[] roster)
    {
        sealed class Counts { internal int Cards,Relics,Potions,Events,Encounters; }
        readonly Dictionary<Type,Counts> byHero=roster.ToDictionary(c=>c.GetType(),_=>new Counts());
        int total,registered,shared,inferred,unassigned;
        internal void Record(AbstractModel model,bool direct,HashSet<Type>? owners)
        {
            total++;
            if(direct)registered++;
            else if(owners==null)unassigned++;
            else inferred++;
            if(owners==null)return;
            if(owners.Count>1){shared++;return;}
            if(owners.Count!=1 || !byHero.TryGetValue(owners.First(),out var count))return;
            switch(model){
                case CardModel:count.Cards++;break;
                case RelicModel:count.Relics++;break;
                case PotionModel:count.Potions++;break;
                case EventModel:count.Events++;break;
                case EncounterModel:count.Encounters++;break;
            }
        }
        internal void Report(string mod,CharacterModel[] heroes)
        {
            Log($"ownership {mod} roles={heroes.Length} total={total} registered={registered} shared={shared} inferred={inferred} unassigned={unassigned}");
            foreach(var hero in heroes){
                var c=byHero[hero.GetType()];
                Log($"exclusive {hero.Id} cards={c.Cards} relics={c.Relics} potions={c.Potions} events={c.Events} encounters={c.Encounters}");
            }
        }
    }
    static void Log(string message) => GD.Print("[Sts2CharacterIsolation] " + message);
}
