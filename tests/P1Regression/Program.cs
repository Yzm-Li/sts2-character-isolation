using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Sts2CharacterIsolation;

static class Regression
{
    const BindingFlags PrivateStatic=BindingFlags.Static|BindingFlags.NonPublic;
    sealed record Act(string Name,int Slot,bool Foreign=false);
    sealed record Node(string Name,bool Eligible=true,bool Visited=false,bool Weak=false);
    sealed class Card;
    readonly record struct AddResult(Card? Card,bool Success,string? Pile);
    static MethodInfo Find(string name)=>typeof(ModEntry).GetMethod(name,PrivateStatic) ?? throw new MissingMethodException(name);
    static void Check(bool ok,string message){if(!ok)throw new InvalidOperationException(message);}

    static void Chapters()
    {
        var filter=Find("FilterActSlots").MakeGenericMethod(typeof(Act));
        var base0=new Act("base0",0);
        var base1=new Act("base1",1);
        var owned=new Act("owned",1);
        var other0=new Act("foreign0",0,true);
        var other1=new Act("foreign1",1,true);
        var extra=new Act("foreign optional",5,true);
        IReadOnlyList<Act>? Filter(Act[] input,params Act[] fallbacks)=>(IReadOnlyList<Act>?)filter.Invoke(null,new object[]{
            input,(Func<Act,bool>)(a=>a.Foreign),(Func<Act,int>)(a=>a.Slot),(Func<IEnumerable<Act>>)(()=>fallbacks)});
        Act[] ready=[base0,owned];
        Check(ReferenceEquals(ready,Filter(ready)),"Safe chapter route should be left alone");
        Check(Filter([other0,owned,other1,extra],base0,base1)!.SequenceEqual([base0,owned]),"Replace existing base slot, do not duplicate an occupied slot or keep a foreign append");
        Check(Filter([extra],base1,base0)!.SequenceEqual([base0,base1]),"All-foreign route should fall back to ordered native defaults");
        Check(Filter([extra],extra)==null,"No safe route must refuse instead of reusing the rejected list");
        Check(Filter([other0,other0],base0)!.SequenceEqual([base0]),"Multiple rejected acts must not insert duplicate defaults");
    }

    static void Rooms()
    {
        var repair=Find("RepairSlots").MakeGenericMethod(typeof(Node));
        var denied=new Node("foreign",false);
        var safe=new Node("native");
        var removed=new List<Node>();
        void Repair(List<Node> input,Node? fallback)=>repair.Invoke(null,new object?[]{
            input,(Func<Node,bool>)(n=>n.Eligible),(Func<Node,Node?>)(_=>fallback),(Action<Node>)removed.Add,null});
        List<Node> last=[denied];
        Repair(last,null);
        Check(last.Count==0 && removed.SequenceEqual([denied]),"Last unsafe room must be removed if no fallback exists");
        List<Node> foreignFallback=[denied];
        Repair(foreignFallback,denied);
        Check(foreignFallback.Count==0,"An unsafe fallback must not be reinserted");
        List<Node> normal=[safe,denied];
        Repair(normal,safe);
        Check(normal.SequenceEqual([safe,safe]),"Safe fallback should fill the rejected slot without dropping valid rooms");
    }

    static void RoomPoolScans()
    {
        var repair=Find("RepairSlots").MakeGenericMethod(typeof(Node));
        var weak=new Node("foreign weak",false,Weak:true);
        var normal=new Node("foreign normal",false);
        var nativeWeak=new Node("safe weak",Weak:true);
        var nativeNormal=new Node("safe normal");
        var notices=new List<Node>();
        int weakSearches=0,normalSearches=0,checks=0;
        bool Allowed(Node n){checks++;return n.Eligible;}
        void Repair(List<Node> items,Func<Node,Node?> fallback,Func<Node,bool>? alternate=null)=>repair.Invoke(null,new object?[]{
            items,(Func<Node,bool>)Allowed,fallback,(Action<Node>)notices.Add,alternate});
        Node? Seek(Node n){if(n.Weak){weakSearches++;return nativeWeak;}normalSearches++;return null;}
        List<Node> list=[weak,normal,weak,normal,nativeNormal];
        Repair(list,Seek,n=>n.Weak);
        Check(weakSearches==1 && normalSearches==1,"Search each subgroup once, including missing fallbacks");
        Check(checks==7 && notices.Count==4 && list.SequenceEqual([nativeWeak,nativeWeak,nativeNormal]),
            "Still check all original slots and both replacement assignments; preserve order and drop misses");
        // Late writes or a new pass must not reuse either a previous candidate or a previous miss.
        list.Insert(0,normal);
        int newSearches=0;
        Repair(list,_=>{newSearches++;return nativeNormal;},n=>n.Weak);
        Check(newSearches==1 && ReferenceEquals(list[0],nativeNormal),"A later injection must be checked with a fresh fallback lookup");
        Repair(list,_=>throw new InvalidOperationException("Fallback should not be searched when all slots are safe"));

        static string[] Calls(string name)=>PatchProcessor.GetOriginalInstructions(Find(name))
            .Select(i=>i.operand).OfType<MethodInfo>().Select(m=>m.Name).ToArray();
        var create=Calls("BeforeCreate");
        Check(create.Contains("PoolsFor") && create.Contains("ScreenRooms") && create.Contains("BlockInScope") &&
            create.Contains("SelectEventRoom") && create.Contains("SelectCombatRoom"),"Create must repair the selected pool and validate actual candidates");
        Check(Calls("MapRooms").Contains("ScreenRooms") && Calls("FinalRooms").Contains("ScreenRooms"),"Both generation sweeps remain active");
        Check(Calls("AfterCreate").Contains("TryRedirect") && Calls("BeforeEnter").Contains("GuardEntry") &&
            Calls("BeforeEnterNested").Contains("GuardEntry") && Calls("TryRedirect").Contains("BlockInScope"),
            "After-creation and both entry guards must still check actual models");
    }

    static void Events()
    {
        var planEvent=Find("PlanEvent").MakeGenericMethod(typeof(Node));
        var commitEvent=Find("CommitPlannedEvent").MakeGenericMethod(typeof(Node),typeof(string));
        var rejected=new Node("foreign",false);
        var old=new Node("visited",Visited:true);
        var safe=new Node("unvisited");
        var replacement=new Node("allowed override");
        int cursor=7,hooks=0;
        var history=new List<Node>();
        bool Eligible(Node e)=>e.Eligible;
        (Node?,int) Plan(params Node[] input)=>((Node?,int))planEvent.Invoke(null,new object[]{
            input,cursor,(Func<Node,bool>)Eligible,(Func<Node,bool>)(e=>e.Visited)})!;
        string? Commit((Node?,int) plan,Node? proposed,bool fail=false)=>(string?)commitEvent.Invoke(null,new object?[]{
            plan,(Func<Node,Node?>)(_=>{hooks++;return proposed;}),(Func<Node,bool>)Eligible,
            (Func<Node,string>)(e=>fail?throw new InvalidOperationException("synthetic constructor failure"):e.Name),
            (Action<Node,int>)((e,offset)=>{history.Add(e);cursor+=offset;})});

        // cursor=7 => index 1, so the choice skips the foreign candidate at offset 0.
        var plan=Plan(old,rejected,safe);
        Check(ReferenceEquals(plan.Item1,safe) && plan.Item2==1,"Pick the first eligible unvisited event in wrapped map order");
        Check(cursor==7 && history.Count==0 && hooks==0,"Looking up a direct replacement must not modify or record events");
        Check(Plan(rejected,old).Item1==old,"Exhausted unvisited events may repeat an eligible event");
        Check(Commit(Plan(rejected),safe)==null && Commit(Plan(),safe)==null && cursor==7 && history.Count==0 && hooks==0,
            "No candidate must never run a modifier, write history or advance the cursor");
        Check(Commit(plan,rejected)==safe.Name && cursor==8 && history.SequenceEqual([safe]) && hooks==1,
            "A foreign modifier result must not be recorded; keep the safe original once");
        Check(Commit((safe,0),replacement)==replacement.Name && history.SequenceEqual([safe,replacement]) && hooks==2,
            "A valid modifier result must be recorded exactly once");
        try{Commit((safe,2),safe,fail:true);throw new InvalidOperationException("Expected constructor failure");}
        catch(TargetInvocationException e) when(e.InnerException is InvalidOperationException){ }
        Check(cursor==8 && history.Count==2,"A failed room constructor must leave the event history and cursor unchanged");
    }

    static async Task Batches()
    {
        var a=new Card();var b=new Card();var c=new Card();var transformed=new Card();
        var merge=Find("MergeBatchResults").MakeGenericMethod(typeof(Card),typeof(AddResult));
        Task<IReadOnlyList<AddResult>> Merge(Card[] cards,bool[] rejected,Task<IReadOnlyList<AddResult>> host)=>
            (Task<IReadOnlyList<AddResult>>)merge.Invoke(null,new object[]{cards,rejected,rejected.Count(x=>!x),host,
                (Func<AddResult,Card?>)(r=>r.Card),(Func<Card,AddResult>)(card=>new(card,false,"Hand"))})!;
        static Task<IReadOnlyList<AddResult>> Completed(params AddResult[] host)=>Task.FromResult<IReadOnlyList<AddResult>>(host);
        static AddResult Success(Card card)=>new(card,true,"Hand");
        static void CheckFailed(AddResult result,Card card)=>Check(!result.Success && ReferenceEquals(result.Card,card)
            && result.Pile=="Hand","Missing or rejected add must identify its input and target pile");

        Card[] cards=[a,b,c];
        bool[] rejected=[false,true,false];
        var pending=new TaskCompletionSource<IReadOnlyList<AddResult>>();
        var merged=Merge(cards,rejected,pending.Task);
        Check(!merged.IsCompleted,"Do not merge before the host completes");
        pending.SetResult([]);
        var empty=await merged;
        Check(empty.Count==3,"An empty host result must still account for all original inputs");
        CheckFailed(empty[0],a);CheckFailed(empty[1],b);CheckFailed(empty[2],c);

        var full=await Merge(cards,rejected,Completed(Success(transformed),Success(c)));
        Check(full[0].Success && full[0].Card==transformed && full[2].Success && full[2].Card==c,
            "A complete host result preserves order and transformed instances");
        CheckFailed(full[1],b);
        var partial=await Merge(cards,rejected,Completed(Success(c)));
        CheckFailed(partial[0],a);CheckFailed(partial[1],b);
        Check(partial[2].Success && partial[2].Card==c,"A short result must not move the remaining card to an earlier position");
        var allRejected=await Merge([b],[true],Completed());
        Check(allRejected.Count==1,"An all-rejected batch still reports the rejected input");
        CheckFailed(allRejected[0],b);
    }

    static void BatchCopies()
    {
        var copy=Find("CopyAccepted").MakeGenericMethod(typeof(int)).CreateDelegate<Func<int[],bool[],int,int[]>>();
        int[] cards=[0,1,2,3,4,5,6,7];
        for(int mask=0;mask<256;mask++){
            var rejected=cards.Select(i=>(mask & (1<<i))!=0).ToArray();
            var expected=cards.Where((_,i)=>!rejected[i]).ToArray();
            Check(copy(cards,rejected,expected.Length).SequenceEqual(expected),"Unexpected accepted card order");
        }
        Check(cards.SequenceEqual(Enumerable.Range(0,8)),"Splitting must not mutate the original input");
    }

    static void OwnershipRules()
    {
        var root=typeof(ModEntry);
        var scope=root.GetNestedType("Scope",BindingFlags.NonPublic)!;
        var rule=root.GetNestedType("OwnershipRule",BindingFlags.NonPublic)!;
        var owners=(HashSet<string>)root.GetNestedType("Roster",BindingFlags.NonPublic)!.GetField("Owners",PrivateStatic)!.GetValue(null)!;
        var requiredOwner=Find("RequiredOwner");
        var allows=rule.GetMethod("Allows",BindingFlags.Instance|BindingFlags.NonPublic)!;
        owners.Add("Pack");owners.Add("Other");
        try{
            foreach(var source in new[]{"Vanilla","Independent","Pack","Other"}){
                foreach(var members in new HashSet<Type>?[]{null,new(){typeof(Card)},new(){typeof(Card),typeof(Node)}}){
                    var compiled=Activator.CreateInstance(rule,requiredOwner.Invoke(null,[source]),members);
                    foreach(var active in new[]{"Vanilla","PACK","Other"}){
                        foreach(var hero in new[]{typeof(Node),typeof(Card),typeof(Act)}){
                            var current=Activator.CreateInstance(scope,active,hero);
                            bool expected=(source is "Vanilla" or "Independent" || string.Equals(source,active,StringComparison.OrdinalIgnoreCase)) &&
                                (members==null || members.Contains(hero));
                            Check((bool)allows.Invoke(compiled,[current])! == expected,"Compiled ownership lost a mod or hero boundary");
                        }
                    }
                }
            }
        }finally{owners.Remove("Pack");owners.Remove("Other");}
    }

    static void RewardFiltering()
    {
        var filter=Find("RejectOptions").MakeGenericMethod(typeof(int),typeof(int))
            .CreateDelegate<Func<IReadOnlyList<int>,int,Func<int,int,bool>,List<int>?>>();
        const int divisor=2;
        int[] options=[2,3,4,7,6];
        var checkedItems=new List<int>();
        var kept=filter(options,divisor,(state,n)=>{checkedItems.Add(n);return n%state!=0;});
        Check(kept!.SequenceEqual([2,4,6]) && checkedItems.SequenceEqual(options),
            "Reward options must be checked exactly once, preserving order and never skipping denied options");
        Check(filter(options,divisor,static (_,_)=>false)==null,"Keep the original reward list when every option is allowed");
        Check(filter(options,divisor,static (_,_)=>true) is {Count:0},"Distinguish all options rejected from an unchanged list");
        Check(filter([],divisor,static (_,_)=>throw new InvalidOperationException())==null,"Empty input does not invoke the predicate");
    }

    static void BundleFiltering()
    {
        var reject=Find("RejectBundle").MakeGenericMethod(typeof(int),typeof(int))
            .CreateDelegate<Func<IReadOnlyList<int>,int,Func<int,int,bool>,bool>>();
        var filter=Find("RejectOptions").MakeGenericMethod(typeof(IReadOnlyList<int>),typeof(int))
            .CreateDelegate<Func<IReadOnlyList<IReadOnlyList<int>>,int,Func<int,IReadOnlyList<int>,bool>,List<IReadOnlyList<int>>?>>();
        IReadOnlyList<int> a=new[]{1,4},b=new[]{6},mixed=new[]{1,3,4},empty=Array.Empty<int>();
        bool Denied(int n,IReadOnlyList<int> bundle)=>reject(bundle,n,static (state,card)=>card==state);
        var result=filter([a,mixed,b,empty,a],3,Denied);
        Check(result is {Count:3} && ReferenceEquals(result[0],a) && ReferenceEquals(result[1],b) && ReferenceEquals(result[2],a),
            "Keep untouched bundles and their original order and duplicate references");
        Check(mixed.SequenceEqual([1,3,4]),"A mixed bundle cannot be partially rewritten");
        Check(filter([mixed,empty],3,Denied) is {Count:0} && filter([a,b],3,Denied)==null,"Exhaustion is distinct from an unchanged list");
    }

    static void ScopeReadBoundaries()
    {
        // Metadata assertions guard the call boundaries without initializing Godot or a game run.
        static string[] Calls(MethodBase method)=>PatchProcessor.GetOriginalInstructions(method)
            .Select(i=>i.operand).OfType<MethodInfo>().Select(m=>m.Name).ToArray();
        foreach(var name in new[]{"SplitBatch","TrimCards","FinishRewards","TargetScope","Transform","VanillaSources","Allowed"}){
            var method=Find(name);
            if(method.IsGenericMethodDefinition)method=method.MakeGenericMethod(method.GetGenericArguments()[0].GetGenericParameterConstraints()[0]);
            var calls=Calls(method);
            Check(calls.Count(x=>x=="TryGetRunIsolation")==1 && !calls.Contains("Active"),$"{name} must resolve its run once");
        }
        var apply=Find("Apply").MakeGenericMethod(Assembly.Load("sts2").GetType("MegaCrit.Sts2.Core.Models.AbstractModel",true)!);
        var applyCalls=Calls(apply);
        Check(applyCalls.Contains("TryGetSoloRun") && applyCalls.Contains("DeferredPool") && !applyCalls.Contains("TryGetRunIsolation"),
            "The ordinary pool getter must only gate wrapper installation; enumeration owns the full run decision");
        var allowed=PatchProcessor.GetOriginalInstructions(Find("Allowed"));
        int quota=allowed.FindIndex(i=>i.operand is MethodInfo m && m.Name=="OtherPools");
        int host=allowed.FindIndex(i=>i.operand is MethodInfo m && m.Name=="TryGetRunIsolation");
        Check(quota>host && host>0 && allowed.Take(host).Any(i=>i.opcode==OpCodes.Isinst && i.operand is Type t && t.Name=="ColorfulPhilosophers"),
            "The vanilla shortcut must retain Colorful Philosophers' live eligibility check");
        var fits=Calls(Find("Fits"));
        Check(fits.Contains("Lookup") && fits.Contains("RuleFor") && fits.Contains("Allows"),
            "Use registered type rules but keep live fallback for unregistered types");
        Check(Calls(Find("Usable")).Count(m=>m=="get_RunState")==1 && Calls(Find("Usable")).Contains("IsAllowedInRun"),
            "Cross-color eligibility must keep per-card checks and read the run once per pool");
        var batch=Calls(Find("SplitBatch"));
        Check(Array.IndexOf(batch,"TryGetRunIsolation")<Array.IndexOf(batch,"BlockInScope") && batch.Contains("get_DeckVersion"),
            "Batch must establish scope before checking individual cards, and keep the deck-copy guard");
        var item=Calls(Find("BlockInScope"));
        Check(item.Contains("Fits") && !item.Any(m=>m is "Active" or "TryGetRunIsolation" or "DebugOnlyGetState"),
            "Per-item checks must still apply ownership rules without rereading the run");
        Check(!Calls(Find("TrimRewardCards")).Contains("TryGetRunIsolation"),"Nested reward options reuse the set's scope");
        foreach(var name in new[]{"CardChoices","RelicChoices","RewardGrid","SimpleGrid","CardBundles"}){
            var calls=Calls(Find(name));
            Check(calls.Count(m=>m=="TargetScope")==1 && !calls.Contains("TryGetRunIsolation"),$"{name} must resolve the actual recipient once");
        }
        var targetBody=PatchProcessor.GetOriginalInstructions(Find("TargetScope"));
        int recipient=targetBody.FindIndex(i=>i.operand is MethodInfo m && m.Name=="get_Player");
        Check(recipient>=2 && targetBody[recipient-2].opcode==OpCodes.Ldarg_0 &&
            targetBody.Skip(recipient+1).Take(2).Any(i=>i.Calls(typeof(object).GetMethod(nameof(ReferenceEquals))) ||
            i.opcode==OpCodes.Ceq || i.opcode==OpCodes.Beq || i.opcode==OpCodes.Beq_S ||
            i.opcode==OpCodes.Bne_Un || i.opcode==OpCodes.Bne_Un_S),"Compare the actual target to the active player by reference");
        var grid=Calls(Find("RewardGrid"));
        Check(grid.Contains("get_Count") && Array.IndexOf(grid,"get_Count")<Array.IndexOf(grid,"RejectOptions") &&
            PatchProcessor.GetOriginalInstructions(Find("RewardGrid")).Any(i=>i.operand is FieldInfo f && f.Name=="Empty"),
            "Exhausted reward grids must not open an empty selection");
        var machine=Find("CleanRewards").GetCustomAttribute<AsyncStateMachineAttribute>()!.StateMachineType;
        var resumed=Calls(machine.GetMethod("MoveNext",BindingFlags.Instance|BindingFlags.NonPublic)!);
        Check(resumed.Count(m=>m=="TryGetRunIsolation")==1 && resumed.Count(m=>m=="get_State")==2 &&
            resumed.Count(m=>m=="get_Player")==2 && resumed.Count(m=>m=="get_Hero")==2 &&
            resumed.Count(m=>m=="get_Mod")==2 && resumed.Contains("GetResult") &&
            Array.IndexOf(resumed,"GetResult")<Array.IndexOf(resumed,"TryGetRunIsolation"),
            "Async cleanup must reacquire scope after completion and match the original run and player");
    }

    static void DecisionLifetime()
    {
        var root=typeof(ModEntry);
        var scope=root.GetNestedType("Scope",BindingFlags.NonPublic)!;
        var rule=root.GetNestedType("OwnershipRule",BindingFlags.NonPublic)!;
        var indexType=root.GetNestedType("DecisionIndex",BindingFlags.NonPublic)!;
        var table=(System.Collections.IDictionary)Activator.CreateInstance(typeof(Dictionary<,>).MakeGenericType(typeof(Type),rule))!;
        var types=typeof(string).Assembly.GetTypes().Where(t=>t.IsPublic && t.IsClass && !t.IsAbstract && !t.ContainsGenericParameters).Take(32).ToArray();
        var keys=Enumerable.Range(0,30000).Select(i=>typeof(Tuple<,,>).MakeGenericType(types[i%32],types[(i/32)%32],types[i/1024])).ToArray();
        for(int i=0;i<keys.Length;i++){
            table.Add(keys[i],Activator.CreateInstance(rule,i%3==0?null:"pack",i%3==2?new HashSet<Type>{typeof(Card)}:null));
        }
        var flags=BindingFlags.NonPublic|BindingFlags.Instance;
        object Index()=>Activator.CreateInstance(indexType,flags,null,[table],null)!;
        var index=Index();
        var a=Activator.CreateInstance(scope,"PACK",typeof(Card))!;
        var b=Activator.CreateInstance(scope,"pack",typeof(Node))!;
        var other=Activator.CreateInstance(scope,"Other",typeof(Act))!;
        var run=new object();var player=new object();
        var resolve=indexType.GetMethod("Resolve",flags)!;
        var lookup=indexType.GetMethod("Lookup",flags)!;
        object Use(object current)=>resolve.Invoke(index,[run,player,current])!;
        object Bits(object current)=>scope.GetProperty("Decisions",flags)!.GetValue(current)!;
        foreach(var hero in new[]{a,b,other,a}){
            var active=Use(hero);
            Check(ReferenceEquals(Bits(active),Bits(Use(hero))),"Repeated reads must reuse the same run decision table");
            for(int i=0;i<keys.Length;i++){
                var expected=i%3==0 || hero==a || (i%3==1 && hero==b);
                Check((bool)lookup.Invoke(index,[keys[i],active])! == expected,"Reference policy mismatch after changing hero");
            }
            Check(lookup.Invoke(index,[typeof(Regression),active])==null,"Unregistered types must not receive a cached answer");
        }
        var old=Use(a);
        player=new object();var replaced=Use(a);
        Check(!ReferenceEquals(Bits(old),Bits(replaced)),"A replacement player cannot reuse decisions");
        run=new object();var restored=Use(a);
        Check(!ReferenceEquals(Bits(restored),Bits(replaced)),"A restored run needs its own table");
        indexType.GetMethod("Forget",flags)!.Invoke(index,[run]);
        Check(!ReferenceEquals(Bits(restored),Bits(Use(a))),"Cleanup must evict the run immediately");
        table[keys[0]]=Activator.CreateInstance(rule,"Other",null);
        var rebuilt=Index();
        Check((bool)lookup.Invoke(rebuilt,[keys[0],old])! == false,"Never index an old run's bits with new slots");
    }

    sealed class CustomPool : List<string>, IEnumerable<string>
    {
        IEnumerator<string> IEnumerable<string>.GetEnumerator()=>Enumerable.Reverse(this.ToArray()).AsEnumerable().GetEnumerator();
    }

    static void RunBoundaries()
    {
        var deferred=Find("DeferredPool").MakeGenericMethod(typeof(string),typeof(int))
            .CreateDelegate<Func<IEnumerable<string>,Func<int?>,Func<int,string,bool>,IEnumerable<string>>>();
        string[] items=["shared","one","two","one"];
        IEnumerable<string> OneShot(){foreach(var item in items)yield return item;}
        foreach(var source in new IEnumerable<string>[] {items,items.ToList(),OneShot(),new CustomPool{ "one","two","one","shared" }}){
            int? current=1;
            int reads=0,checks=0;
            bool Allows(int hero,string item){checks++;return item=="shared" || item==(hero==1?"one":"two");}
            var cached=deferred(source,()=>{reads++;return current;},Allows).Where(_=>true);
            Check(reads==0 && checks==0,"Wrapper construction must not evaluate or filter its source");
            foreach(var hero in new int?[]{1,2,1,null,2}){
                current=hero;
                var before=checks;
                string[] expected=hero switch{1=>["shared","one","one"],2=>["shared","two"],_=>items};
                Check(cached.SequenceEqual(expected),"A cached pool must preserve order, duplicates and the current hero or inactive context");
                Check(checks-before==(hero.HasValue?items.Length:0),"Check each live model once and none when inactive");
            }
            Check(reads==5,"Resolve once per enumeration, not per model");
        }
        var mutable=items.ToList();
        using(var iter=deferred(mutable,()=>1,static (_,_)=>true).GetEnumerator()){
            Check(iter.MoveNext(),"Mutable list not enumerated");
            mutable.Add("late");
            try{iter.MoveNext();throw new Exception("List version validation was bypassed");}catch(InvalidOperationException){}
        }
        Check(deferred(mutable,()=>null,static (_,_)=>false).Last()=="late","A later enumeration must see a changed list");
        var primary=Find("ResolvePrimary").MakeGenericMethod(typeof(Node));
        Node? Pick(Node? boss,Node? second,Node? spare)=>(Node?)primary.Invoke(null,new object?[]{boss,second,
            (Func<Node,bool>)(n=>n.Eligible),(Func<Node?>)(()=>spare)});
        var blocked=new Node("blocked",false);var first=new Node("first");var other=new Node("second");
        Check(Pick(first,other,null)==first && Pick(blocked,other,first)==first && Pick(null,other,blocked)==other,
            "Preserve a valid first boss, prefer a distinct legal replacement, then promote a legal second boss");
        Check(Pick(null,blocked,blocked)==null && Pick(blocked,null,null)==null,"No legal boss must signal refusal");
    }

    static void FinalRolls()
    {
        var trim=Find("CompactSnapshot").MakeGenericMethod(typeof(int)).CreateDelegate<Func<int[],Func<int,bool>,int[]>>();
        var complete=new[]{1,2,3};
        Check(ReferenceEquals(complete,trim(complete,_=>true)),"Do not allocate a second array for a valid roll");
        Check(trim([1,2,3,4],i=>i%2==0).SequenceEqual([2,4]) && trim([1,3],i=>i%2==0).Length==0,
            "Final roll must not refill excluded candidates or alter ordering");
        var game=Assembly.Load("sts2");
        var draws=game.GetType("MegaCrit.Sts2.Core.Factories.CardFactory",true)!.GetMethods(BindingFlags.Static|BindingFlags.Public|BindingFlags.NonPublic)
            .Where(m=>m.Name=="CreateForReward").ToArray();
        var kaleidoscope=game.GetType("MegaCrit.Sts2.Core.Models.Relics.Kaleidoscope",true)!.GetMethod("AfterObtained")!
            .GetCustomAttribute<AsyncStateMachineAttribute>()!.StateMachineType.GetMethod("MoveNext",BindingFlags.Instance|BindingFlags.NonPublic)!;
        foreach(var method in draws.Append(kaleidoscope)){
            var source=PatchProcessor.GetOriginalInstructions(method,out var il);
            var patch=method==kaleidoscope ? "GuardSingleDraw" : method.IsPublic ? "StopExhaustedBatch" : "GuardFinalCandidates";
            var args=method==kaleidoscope ? new object[]{source,method} : [source,il,method];
            var patched=((IEnumerable<CodeInstruction>)Find(patch).Invoke(null,args)!).ToList();
            var expected=method==kaleidoscope ? "AddSingleDraw" : method.IsPublic ? "TryModifyCardRewardOptions" : "CheckedRoll";
            Check(patched.Count(i=>i.operand is MethodInfo m && m.Name==expected)==1,"Missing reward guard or final host hook: "+patch);
            if(patch=="StopExhaustedBatch")Check(patched.Count>source.Count,"Missing exhaustion branch");
            foreach(var op in patched)if(op.operand is System.Reflection.Emit.Label label)
                Check(patched.Any(i=>i.labels.Contains(label)),"Dangling branch after reward patch");
            List<CodeInstruction> changed=[new(OpCodes.Nop),new(OpCodes.Ret)];
            var drifted=(IEnumerable<CodeInstruction>)Find(patch).Invoke(null,method==kaleidoscope?[changed,method]:[changed,il,method])!;
            Check(drifted.SequenceEqual(changed),"Unknown/late replacement must not abort other patch registration: "+patch);
        }
        Check(draws.Length==2,"Host reward overloads changed");
        foreach(var (owner,name,count) in new[]{("Models.Relics.Kaleidoscope","AfterObtained",2),
            ("Models.Relics.SeaGlass","AfterObtained",3),("Models.Events.ColorfulPhilosophers","OfferRewards",3),
            ("Entities.Merchant.BlitzMerchantPrismaticCardRewardEntry","OnTrySelect",1)}){
            var method=game.GetType("MegaCrit.Sts2.Core."+owner,true)!.GetMethod(name,BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Instance)!;
            var body=method.GetCustomAttribute<AsyncStateMachineAttribute>()!.StateMachineType.GetMethod("MoveNext",BindingFlags.Instance|BindingFlags.NonPublic)!;
            var source=PatchProcessor.GetOriginalInstructions(body);
            if(owner.EndsWith("Kaleidoscope"))source=((IEnumerable<CodeInstruction>)Find("GuardSingleDraw").Invoke(null,[source,body])!).ToList();
            var rewritten=(IEnumerable<CodeInstruction>)Find("FilterRewardCards").Invoke(null,[source,body])!;
            var isKaleidoscope=owner.EndsWith("Kaleidoscope");
            var tagged=rewritten.ToList();
            Check(tagged.Count(op=>op.operand is MethodInfo m && m.Name=="VanillaReward")==count-(isKaleidoscope?1:0) &&
                tagged.Count(op=>op.operand is MethodInfo m && m.Name=="TagKaleidoscopeReroll")== (isKaleidoscope?1:0),"Bad tagging for "+owner);
            if(isKaleidoscope){
                int at=tagged.FindIndex(op=>op.operand is MethodInfo m && m.Name=="TagKaleidoscopeReroll");
                Check(tagged[at-1].operand is MethodInfo m && m.Name=="ForNonCombatWithDefaultOdds","Only Kaleidoscope reroll options are staged");
            }
            var changed=source.Where(i=>i.operand is not MethodBase m || m.DeclaringType?.Name!="CardCreationOptions").ToList();
            var untouched=(IEnumerable<CodeInstruction>)Find("FilterRewardCards").Invoke(null,[changed,body])!;
            Check(untouched.SequenceEqual(changed),"Unknown options shape must not corrupt an upstream chain");
        }
    }

    static void KaleidoscopeReroll()
    {
        var stage=Find("MaterializeReroll").MakeGenericMethod(typeof(int)).CreateDelegate<Func<IEnumerable<int>,int[]?>>();
        int starts=0;
        IEnumerable<int> Draw(params int[] cards){starts++;foreach(var card in cards)yield return card;}
        Check(stage(Draw())==null && starts==1,"Empty factory result must not commit and must enumerate only once");
        Check(stage(Draw(3,7,5))!.SequenceEqual([3,7,5]) && starts==2,"A non-empty factory result is staged once, in original order");
        var owner=Assembly.Load("sts2").GetType("MegaCrit.Sts2.Core.Rewards.CardReward",true)!;
        foreach(var (method,patch) in new[]{("Populate","ReadStagedReroll"),("Reroll","StageBeforeReroll")}){
            var target=owner.GetMethod(method)!;
            var source=PatchProcessor.GetOriginalInstructions(target,out var il);
            List<CodeInstruction> Rewrite(List<CodeInstruction> input)=>( (IEnumerable<CodeInstruction>)Find(patch).Invoke(null,
                method=="Reroll"?[input,il,target]:[input,target])!).ToList();
            var output=Rewrite(source);
            int Call(string name)=>output.FindIndex(i=>i.operand is MethodInfo m && m.Name==name);
            if(method=="Reroll"){
                var guard=Call("PrepareReroll");
                var mutate=Call("set_CanReroll");
                Check(guard>=0&&mutate>guard&&output[guard+1].opcode==OpCodes.Brtrue&&output[guard+2].opcode==OpCodes.Ret&&
                    output[guard+3].labels.Contains((Label)output[guard+1].operand),"Rejected reroll must return before any host mutation");
                Check(Call("Clear")>mutate && Call("PopulateRerolledReward")>Call("Clear") && Call("Populate")==-1,"Preserve the host commit before consuming the staged draws");
            }else{
                Check(Call("GetRerollResults")>=0&&Call("CreateForReward")==-1&&Call("RefreshOptions")>Call("GetRerollResults"),"Reuse the staged draw through the host refresh path");
            }
            Check(Rewrite(output).SequenceEqual(output),"Reroll rewrite must be idempotent");
            List<CodeInstruction> foreign=[new(OpCodes.Nop),new(OpCodes.Ret)];
            Check(Rewrite(foreign).SequenceEqual(foreign),"Do not change an unknown reroll implementation");
        }
    }

    static void CrossColorComposition()
    {
        var game=Assembly.Load("sts2");
        Type Host(string name)=>game.GetType("MegaCrit.Sts2.Core."+name,true)!;
        var player=Host("Entities.Players.Player");
        var unlock=Host("Unlocks.UnlockState");
        MethodInfo[] getters=[unlock.GetProperty("CharacterCardPools")!.GetMethod!,unlock.GetProperty("Characters")!.GetMethod!];
        var unlockGetter=player.GetProperty("UnlockState")!.GetMethod!;
        // Model the installed Hora ABI and the actual two-instruction replacement,
        // without shipping Hora or requiring Godot to initialize.
        var assembly=AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("Hora"),AssemblyBuilderAccess.Run);
        var fixture=assembly.DefineDynamicModule("Fixture").DefineType("Hora.HoraCode.Patches.HoraCardAvailability");
        foreach(var (name,getter) in new[]{("GetCharacterCardPools",getters[0]),("GetCharactersForCards",getters[1])}){
            var method=fixture.DefineMethod(name,MethodAttributes.Public|MethodAttributes.Static,getter.ReturnType,[player]);
            var il=method.GetILGenerator();il.Emit(OpCodes.Ldnull);il.Emit(OpCodes.Ret);
        }
        var producer=fixture.CreateType()!;
        List<CodeInstruction> Wrap(List<CodeInstruction> raw,MethodBase body)=>
            ((IEnumerable<CodeInstruction>)Find("FilterRewardSources").Invoke(null,[raw,body])!).ToList();
        int ApplyHora(List<CodeInstruction> code)
        {
            for(int i=0;i+1<code.Count;i++)if(code[i].Calls(unlockGetter)){
                int j=Array.FindIndex(getters,g=>code[i+1].Calls(g));
                if(j<0)continue;
                code[i]=new CodeInstruction(code[i]){opcode=OpCodes.Nop,operand=null};
                code[i+1]=new CodeInstruction(code[i+1]){opcode=OpCodes.Call,operand=producer.GetMethod(j==0 ? "GetCharacterCardPools" : "GetCharactersForCards")};
                return i+1;
            }
            throw new Exception("Expected adjacent getters for Hora-style rewrite");
        }
        foreach(var (owner,name,mode,hora) in new[]{("Models.Relics.Kaleidoscope","AfterObtained",0,true),
            ("Models.Events.ColorfulPhilosophers","GenerateInitialOptions",2,false),
            ("Models.Events.Orobas","GenerateInitialOptions",3,true),
            ("Entities.Merchant.BlitzMerchantPrismaticCardRewardEntry",".ctor",1,true)}){
            var flags=BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Instance;
            var type=Host(owner);
            var method=name==".ctor" ? (MethodBase)type.GetConstructor(flags,null,[player],null)! : type.GetMethod(name,flags)!;
            var body=method.GetCustomAttribute<AsyncStateMachineAttribute>()?.StateMachineType.GetMethod("MoveNext",flags)??method;
            var raw=PatchProcessor.GetOriginalInstructions(body);
            var guarded=Wrap(raw,body);
            bool Filter(CodeInstruction op)=>op.operand is MethodInfo m && m.Name=="VanillaSources";
            Check(guarded.Count(Filter)==1 && Wrap(guarded,body).Count==guarded.Count,"One idempotent source filter: "+owner);
            var idx=guarded.FindIndex(Filter);
            Check((int)guarded[idx-1].operand==mode,"Incorrect host-specific source quota: "+owner);
            if(hora){
                var prior=ApplyHora(guarded);
                Check(prior==idx-2,"Hora still sees adjacent getters when this mod patches first");
                var horaFirst=raw.ToList();prior=ApplyHora(horaFirst);
                var composed=Wrap(horaFirst,body);
                Check(Filter(composed[prior+2]) && Equals(composed[prior].operand,horaFirst[prior].operand),
                    "When Hora patches first, preserve its producer and wrap its result");
            }
            List<CodeInstruction> foreign=[new(OpCodes.Nop),new(OpCodes.Ret)];
            Check(Wrap(foreign,body).SequenceEqual(foreign),"Unknown source should leave the foreign patch intact");
            var repeated=raw.Concat(raw).ToList();
            Check(Wrap(repeated,body).SequenceEqual(repeated),"Ambiguous source should not partially rewrite");
        }
    }

    static void HostContract()
    {
        using var doc=System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory,"Sts2CharacterIsolation.json")));
        var version=typeof(ModEntry).GetProperty("BuildVersion",PrivateStatic)!.GetValue(null) as string;
        Check(!string.IsNullOrEmpty(version) && version==doc.RootElement.GetProperty("version").GetString(),"DLL / manifest version disagreement");
        var game=Assembly.Load("sts2");
        Type Host(string name)=>game.GetType("MegaCrit.Sts2.Core."+name,true)!;
        var set=Host("Rooms.RoomSet");
        var flags=BindingFlags.Instance|BindingFlags.NonPublic;
        Check(set.GetField("_boss",flags)?.FieldType==Host("Models.EncounterModel") &&
            set.GetField("_ancient",flags)?.FieldType==Host("Models.AncientEventModel"),"Room slot schema changed");
        Check(Host("Rewards.CardReward").GetField("_cards",flags)?.FieldType==typeof(List<>).MakeGenericType(Host("Entities.Cards.CardCreationResult")),
            "Card reward schema changed");
        var manager=Host("Runs.RunManager");
        Check(manager.GetMethod("CleanUp",[typeof(bool)])!=null && manager.GetMethod("SetUpNewSingleplayer")!.GetParameters()[0].ParameterType==Host("Runs.RunState"),
            "Run cleanup / refusal contract changed");
        var calls=PatchProcessor.GetOriginalInstructions(typeof(ModEntry).GetMethod(nameof(ModEntry.Initialize))!).Select(i=>i.operand).OfType<MethodInfo>().Select(m=>m.Name).ToHashSet();
        foreach(var group in new[]{"GuardLifecycle","HookCrossColor","GuardPools","GuardGifts","GuardRewards","GuardRooms"})
            Check(calls.Contains(group),"Missing patch group: "+group);
        Console.WriteLine($"PASS embedded manifest {version}, host field types, lifecycle and six patch groups");
    }

    public static async Task Main()
    {
        HostContract();
        DecisionLifetime();Console.WriteLine("PASS 120000 decision comparisons, player/hero/restore/cleanup/reindex/unknown");
        RunBoundaries();Console.WriteLine("PASS cached lazy pools A/B/A/inactive and primary/second boss policy");
        FinalRolls();Console.WriteLine("PASS final candidates and three offline reward IL rewrites with shape-drift fallback");
        KaleidoscopeReroll();Console.WriteLine("PASS Kaleidoscope staged results, no empty commit, native nonempty commit and IL drift fallback");
        CrossColorComposition();Console.WriteLine("PASS four source targets, Hora-style composition in both orders and unknown/ambiguous IL");
        Chapters();Console.WriteLine("PASS P1 chapter replacement and refusal");
        Rooms();Console.WriteLine("PASS P1 room repair rejects a last unsafe slot");
        RoomPoolScans();Console.WriteLine("PASS room-specific scans, one fallback lookup per subgroup, fresh next pass and retained entry guards");
        Events();Console.WriteLine("PASS P1 event plan is read-only; commit records only the validated event once");
        await Batches();Console.WriteLine("PASS P1 batch empty, partial, complete and all-rejected responses");
        BatchCopies();Console.WriteLine("PASS 256 batch masks, card order and original input");
        OwnershipRules();Console.WriteLine("PASS 108 ownership rule combinations with changing heroes");
        BundleFiltering();Console.WriteLine("PASS choice bundles preserve atomicity, order, duplicates and safe exhaustion");
        RewardFiltering();Console.WriteLine("PASS reward options retain order and run each isolation check once");
        ScopeReadBoundaries();Console.WriteLine("PASS batch and reward scope gates, including post-await revalidation");
    }
}
