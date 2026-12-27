using System.Diagnostics;
using System.Text.Json;
using Microsoft.UI.Dispatching;

namespace SakerBrowser.Extensions;

internal sealed partial class ExtensionRuntimeCoordinator
{
    private sealed class IdleObserver(InstalledExtension owner,NativeCreationLease? creation)
    {
        internal readonly InstalledExtension Owner=owner;
        internal readonly NativeCreationLease? Creation=creation;
        internal readonly HashSet<Endpoint> Listeners=[];
        internal readonly Queue<string> Notices=[];
        internal bool BackgroundInterested,Queued,Draining;
        internal int Seconds=60;
        internal string? LastState;
        internal bool Interested=>BackgroundInterested || Listeners.Count!=0;
    }
    private readonly ExtensionIdleSampler idleSampler=new();
    private readonly Dictionary<string,IdleObserver> idleObservers=[];
    private readonly Dictionary<string,InstalledExtension> idleQueries=[];
    private DispatcherQueueTimer? idleMonitor;
    private bool idleSamplePending,idleMonitorFailed,idleReconcileQueued;
    private int idleNoticeCount;
    private bool CurrentIdleOwner(InstalledExtension owner)=>!disposed && manager.Installed.Any(value=>ReferenceEquals(value,owner) && value.Enabled && value.Unsupported.Length==0) && manager.HasPermission(owner,"idle");
    private bool CurrentIdleObserver(IdleObserver owner)=>CurrentIdleOwner(owner.Owner) && bridge.IsCurrentCreationLease(owner.Creation) && idleObservers.TryGetValue(owner.Owner.Id,out var current) && ReferenceEquals(current,owner);
    private IdleObserver IdleObserverFor(InstalledExtension owner)
    {
        if(idleObservers.TryGetValue(owner.Id,out var previous)){
            if(ReferenceEquals(previous.Owner,owner) && bridge.IsCurrentCreationLease(previous.Creation))return previous;DropIdleObserver(previous);
        }
        var result=new IdleObserver(owner,bridge.CaptureCreationLease());idleObservers.Add(owner.Id,result);return result;
    }
    private static int IdleSeconds(JsonElement args)
    {
        if(!args.TryGetProperty("seconds",out var number) || number.ValueKind!=JsonValueKind.Number || !number.TryGetInt32(out var seconds) || seconds<15)throw new ArgumentException("Idle detection requires an integer interval of at least15 seconds.");return seconds;
    }
    private object? DispatchIdle(Endpoint sender,string method,JsonElement args)
    {
        if(sender.Role is not ("background" or "popup" or "options"))throw new UnauthorizedAccessException("Idle APIs require an authenticated extension page.");
        var owner=EnabledExtension(sender.Id);if(!ExtensionIdleNative.Supported || !CurrentIdleOwner(owner))throw new UnauthorizedAccessException("The Windows idle service or idle permission is unavailable.");
        if(method=="idle.listen"){
            Keys(args,"enabled");var enabled=Boolean(args,"enabled")??throw new ArgumentException("Expected idle listener state.");var observer=IdleObserverFor(owner);var interested=observer.Interested;
            if(enabled){if(!observer.Listeners.Contains(sender) && observer.Listeners.Count>=256)throw new InvalidOperationException("Too many idle listeners.");observer.Listeners.Add(sender);}else observer.Listeners.Remove(sender);
            if(sender.Role=="background")observer.BackgroundInterested=enabled;
            if(!interested && observer.Interested)observer.LastState=null;
            Queue(ReconcileIdle);return null;
        }
        if(method is not ("idle.queryState" or "idle.setDetectionInterval"))throw new NotSupportedException("This idle method is not implemented.");
        Keys(args,"seconds");var seconds=IdleSeconds(args);
        if(method=="idle.setDetectionInterval"){
            var observer=IdleObserverFor(owner);observer.Seconds=seconds;observer.LastState=null;Queue(ReconcileIdle);return null;
        }
        RequirePendingSpace(sender);
        if(idleQueries.Count>=32 || idleQueries.Values.Count(value=>value.Id==owner.Id)>=8)throw new InvalidOperationException("Too many idle queries.");
        var token=Token();pending[token]=new(sender,Stopwatch.GetTimestamp()+IdleTicks){DiagnosticName="idle.queryState"};idleQueries.Add(token,owner);
        if(!TryQueueCreationWork(()=>RunIdleQuery(token,sender,owner,seconds),()=>FinishIdleQuery(token,sender,owner,null,"The idle caller was retired."))){pending.Remove(token);idleQueries.Remove(token);throw new InvalidOperationException("The idle query could not be queued.");}
        return new{pendingId=token};
    }
    private async void RunIdleQuery(string token,Endpoint sender,InstalledExtension owner,int seconds)
    {
        try{
            var value=await idleSampler.ReadAsync().WaitAsync(TimeSpan.FromSeconds(10));
            dispatcher.TryEnqueue(()=>FinishIdleQuery(token,sender,owner,value.State(seconds),null));
        }catch(Exception error){
            // Explicit queries fail instead of claiming active/unlocked. Native
            // messages contain no session/user text; do not log timing values.
            dispatcher.TryEnqueue(()=>FinishIdleQuery(token,sender,owner,null,"Windows idle state is unavailable: "+error.GetType().Name));
        }
    }
    private void FinishIdleQuery(string token,Endpoint sender,InstalledExtension owner,string? state,string? error)
    {
        idleQueries.Remove(token);if(disposed || !pending.ContainsKey(token))return;
        if(!CurrentIdleOwner(owner) || !endpoints.TryGetValue(sender.DocumentId,out var live) || live!=sender || !bridge.IsCurrentNativeIdentity(sender.NativeCreation)){Reply(token,null,"Idle access denied.");return;}
        Reply(token,state,error);
    }
    private void ReconcileIdle()
    {
        foreach(var observer in idleObservers.Values.Where(value=>!CurrentIdleObserver(value)).ToArray())DropIdleObserver(observer);
        var interested=idleObservers.Values.Any(value=>CurrentIdleObserver(value) && value.Interested);
        if(!interested){idleMonitor?.Stop();return;}
        if(idleMonitor==null){idleMonitor=dispatcher.CreateTimer();idleMonitor.Interval=TimeSpan.FromSeconds(5);idleMonitor.IsRepeating=true;idleMonitor.Tick+=IdleMonitorTick;}
        if(!idleMonitor.IsRunning){idleMonitor.Start();SampleIdleObservers();}
    }
    private void IdleMonitorTick(DispatcherQueueTimer sender,object args)=>SampleIdleObservers();
    private async void SampleIdleObservers()
    {
        if(disposed || idleSamplePending || !idleObservers.Values.Any(value=>CurrentIdleObserver(value) && value.Interested))return;idleSamplePending=true;
        try{
            var value=await idleSampler.ReadAsync().WaitAsync(TimeSpan.FromSeconds(10));dispatcher.TryEnqueue(()=>ApplyIdleSample(value));
        }catch(Exception error){dispatcher.TryEnqueue(()=>{
            idleSamplePending=false;if(disposed)return;
            if(!idleMonitorFailed){idleMonitorFailed=true;Log.Write("Windows idle observation unavailable: "+error.GetType().Name);}
            // Retain the last known state, suppress unknown events and retry
            // only while listeners remain. Never synthesize an active state.
            ReconcileIdle();
        });}
    }
    private void ApplyIdleSample(ExtensionIdleSnapshot sample)
    {
        idleSamplePending=false;if(disposed)return;idleMonitorFailed=false;
        foreach(var observer in idleObservers.Values.ToArray()){
            if(!CurrentIdleObserver(observer) || !observer.Interested)continue;
            var state=sample.State(observer.Seconds);var previous=observer.LastState;observer.LastState=state;
            if(previous!=null && previous!=state){
                if(idleNoticeCount<128 && observer.Notices.Count<32){observer.Notices.Enqueue(state);idleNoticeCount++;QueueIdleDrain(observer);}
                else Log.Write("Extension idle event queue is full.");
            }
        }
        ReconcileIdle();
    }
    private void QueueIdleDrain(IdleObserver observer)
    {
        if(observer.Queued || observer.Draining || observer.Notices.Count==0 || !CurrentIdleObserver(observer))return;observer.Queued=true;
        if(!TryQueueCreationWork(()=>{observer.Queued=false;if(CurrentIdleObserver(observer))DrainIdleNotices(observer);else DropIdleObserver(observer);},()=>DropIdleObserver(observer)))DropIdleObserver(observer);
    }
    private async void DrainIdleNotices(IdleObserver observer)
    {
        if(observer.Draining || !CurrentIdleObserver(observer))return;observer.Draining=true;
        try{
            if(observer.BackgroundInterested && observer.Owner.Background!=null)try{await EnsureBackground(observer.Owner.Id).Ready.Task.WaitAsync(TimeSpan.FromSeconds(15));}catch(Exception error){Log.Write("Idle background unavailable: "+error.GetType().Name);}
            for(var count=0;count<16 && CurrentIdleObserver(observer) && observer.Notices.TryDequeue(out var state);count++){
                idleNoticeCount--;
                foreach(var listener in observer.Listeners.ToArray()){
                    if(!CurrentIdleObserver(observer))break;
                    if(!endpoints.TryGetValue(listener.DocumentId,out var live) || live!=listener || !bridge.IsCurrentNativeIdentity(listener.NativeCreation)){observer.Listeners.Remove(listener);continue;}
                    Touch(observer.Owner.Id);bridge.SendEvent(new{target=listener.Target,type="idle.changed",state});
                }
            }
        }finally{observer.Draining=false;if(!disposed){QueueIdleDrain(observer);Schedule();}}
    }
    private void DropIdleObserver(IdleObserver observer)
    {
        if(!idleObservers.TryGetValue(observer.Owner.Id,out var current) || !ReferenceEquals(current,observer))return;
        idleObservers.Remove(observer.Owner.Id);idleNoticeCount-=observer.Notices.Count;observer.Notices.Clear();observer.Listeners.Clear();
    }
    private void InvalidateIdle()
    {
        if(disposed || idleReconcileQueued)return;idleReconcileQueued=true;
        dispatcher.TryEnqueue(()=>{idleReconcileQueued=false;if(!disposed)ReconcileIdle();});
    }
    private bool HasIdleWork(string id)=>idleQueries.Values.Any(value=>value.Id==id) || idleObservers.TryGetValue(id,out var owner) && (owner.Queued || owner.Draining || owner.Notices.Count!=0);
    private void RemoveIdleEndpoint(Endpoint endpoint)
    {
        if(idleObservers.TryGetValue(endpoint.Id,out var observer))observer.Listeners.Remove(endpoint);
        // An event-page background interest survives its idle unload; actual
        // state changes wake it. A popup-only listener does not keep monitoring.
        Queue(ReconcileIdle);
    }
    private void DisposeIdle()
    {
        if(idleMonitor!=null){idleMonitor.Stop();idleMonitor.Tick-=IdleMonitorTick;idleMonitor=null;}
        idleObservers.Clear();idleQueries.Clear();idleNoticeCount=0;
    }
}
