using System;
using System.Collections.Generic;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Runs;

namespace Sts2CharacterIsolation;

public static partial class ModEntry
{
    // A snapshot belongs to one synchronous pass, never a whole run. Reacquire it
    // after awaiting the host and compare identities before mutating pending rewards.
    readonly record struct RunIsolation(RunState State,Player Player,Scope Scope);

    // The pool getter only needs to decide whether to install a lazy wrapper.
    // Its enumeration will acquire the full scope before it reads a single item.
    static bool TryGetSoloRun(out RunManager manager,out RunState state,out Player player)
    {
        manager=RunManager.Instance!;
        state=null!;
        player=null!;
        if(manager?.NetService?.Type!=NetGameType.Singleplayer ||
           manager.DebugOnlyGetState() is not {Players:{Count:1} players} active)return false;
        state=active;
        player=players[0];
        return true;
    }

    static bool TryGetRunIsolation(out RunIsolation context)
    {
        context=default;
        if(!TryGetSoloRun(out var manager,out var state,out var player))return false;
        if(!indexed)Index();
        var scope=For(player.Character);
        if(!manager.IsCleaningUp && decisions is {} index)scope=index.Resolve(state,player,scope);
        context=new(state,player,scope);
        return true;
    }

    static void ForgetRun(RunManager __instance)
    {
        if(__instance.DebugOnlyGetState() is {} state)decisions?.Forget(state);
    }

    // Pool probes supply an artificial hero; direct grants never run in probe mode.
    static Scope? Active()
    {
        if(probing)return probeScope;
        return TryGetRunIsolation(out var context) ? context.Scope : null;
    }

    static bool Block(AbstractModel? item,string path,Player? target=null)
    {
        if(item==null || item.GetType().Assembly==typeof(AbstractModel).Assembly || probing ||
           !TryGetRunIsolation(out var context) || (target!=null && target!=context.Player))return false;
        return BlockInScope(context.Scope,item,path);
    }

    // Batch callers resolve the player once, but always check the actual model.
    static bool BlockInScope(Scope active,AbstractModel? item,string path)
    {
        if(item==null || Fits(active,item))return false;
        Denied(active,item,path);
        return true;
    }

    static readonly HashSet<(Type Hero,Type Model,string Path)> Notices=new();
    static void Denied(Scope active,AbstractModel item,string path)
    {
        if(Diagnostics && Notices.Count<1024 && Notices.Add((active.Hero,item.GetType(),path)))
            Log($"BLOCK {path} role={active.Hero.Name} item={item.Id} owner={Owner(item)}");
    }
}
