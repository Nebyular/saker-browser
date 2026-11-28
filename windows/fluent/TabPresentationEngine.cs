using Microsoft.UI.Dispatching;

namespace SakerBrowser;

// Optional geometry keeps ActionPopup's existing four-argument capture contract.
internal sealed record TabPresentationTarget(EngineTab Tab,IntPtr Page,IntPtr Window,long DocumentGeneration,long Revision=0,int Width=0,int Height=0,double Scale=0);

// UI-thread state machine. Queue MUST defer work to that same UI dispatcher;
// only NativeReturned may arrive on another thread. Each live ordinary tab owns
// one native page. Re-selection coalesces while that page has a native request.
// A completion means rendering coordination finished, not that pixels are proven.
internal sealed class TabPresentationScheduler : IDisposable
{
    private const int MaximumEntries=512,MaximumNativeTokens=4096,MaximumFailures=3;
    private static readonly object tokenGate=new();
    private static readonly Dictionary<long,WeakReference<TabPresentationScheduler>> tokens=[];
    private static long nextToken;
    // Process-lifetime callback root; native context is an ID, never a GCHandle
    // or managed address. Removing an ID makes an arbitrarily late reply safe.
    internal static readonly WK.ForceRepaintReturned NativeCompletion=NativeReturned;
    private readonly WeakReference<TabPresentationScheduler> weakSelf;
    private readonly Func<Action,bool> queue;
    private readonly Func<EngineTab,TabPresentationTarget?> capture;
    private readonly Action<TabPresentationTarget,long> render;
    private readonly Action<TabPresentationTarget> redraw;
    private readonly Action<string> diagnostic;
    private readonly Dictionary<EngineTab,Entry> entries=[];
    private EngineTab? active;
    private long epoch,activeRevision,nextWaiter;
    private Waiter? waiter;
    private int failures,traces,completionQueueFailed;
    private bool disposed;
    private sealed class Entry {internal long Desired;internal bool Queued;internal Request? Pending;}
    private sealed record Request(long Token,long Epoch,TabPresentationTarget Target);
    private sealed record Waiter(long Id,TabPresentationTarget Owner,Action<bool> Complete);

    internal TabPresentationScheduler(Func<Action,bool> queue,Func<EngineTab,TabPresentationTarget?> capture,Action<TabPresentationTarget,long> render,Action<TabPresentationTarget> redraw,Action<string> diagnostic)
    {this.queue=queue;this.capture=capture;this.render=render;this.redraw=redraw;this.diagnostic=diagnostic;weakSelf=new(this);}

    // Null records a real hidden/invalid transition. Repeated visible updates
    // for the same tab/revision do nothing, including title/progress changes.
    internal void Observe(EngineTab? tab,long revision=0)=>Observe(tab,revision,false);
    private void Observe(EngineTab? tab,long revision,bool force)
    {
        if(disposed)return;
        if(Interlocked.Exchange(ref completionQueueFailed,0)!=0){Failure("completion UI queue unavailable; refresh retired");Dispose();return;}
        if(!force&&ReferenceEquals(active,tab)&&activeRevision==revision)return;
        active=tab;activeRevision=revision;epoch++;
        if(waiter is {} waiting&&!ReferenceEquals(waiting.Owner.Tab,tab))EndWaiter(false);
        if(disposed||!ReferenceEquals(active,tab)||activeRevision!=revision)return; // waiter callback can reenter disposal/selection.
        if(tab==null||failures>=MaximumFailures){if(tab!=null)EndWaiter(false);return;}
        if(!entries.TryGetValue(tab,out var entry)){
            if(entries.Count>=MaximumEntries){Failure("entry limit");EndWaiter(false);return;}
            entry=new();entries.Add(tab,entry);
        }
        entry.Desired=epoch;Schedule(tab,entry);
    }
    // One optional UI-thread capture waiter shares this scheduler's native slot.
    // Canceling the waiter never clears a live native request or starts another.
    internal IDisposable AwaitNextPresentation(EngineTab tab,long revision,Action<bool> complete)
    {
        ObjectDisposedException.ThrowIf(disposed,this);ArgumentNullException.ThrowIfNull(complete);
        if(waiter!=null)throw new InvalidOperationException("A presentation waiter is already active.");
        var owner=capture(tab)??throw new InvalidOperationException("The page is not ready for presentation.");
        var id=checked(++nextWaiter);waiter=new(id,owner,complete);
        Observe(tab,revision,true);
        if(!entries.ContainsKey(tab))EndWaiter(false);
        return new WaiterLease(this,id);
    }
    private sealed class WaiterLease(TabPresentationScheduler owner,long id):IDisposable
    {
        private TabPresentationScheduler? scheduler=owner;
        public void Dispose(){var live=scheduler;scheduler=null;if(live?.waiter?.Id==id)live.waiter=null;}
    }
    private static bool SameOwner(TabPresentationTarget first,TabPresentationTarget second)
        =>ReferenceEquals(first.Tab,second.Tab)&&first.Page==second.Page&&first.Window==second.Window&&first.DocumentGeneration==second.DocumentGeneration;
    private void EndWaiter(bool success)
    {
        var waiting=waiter;waiter=null;
        if(waiting==null)return;
        try{waiting.Complete(success);}catch(Exception){Failure("presentation waiter callback unavailable");}
    }
    private void Schedule(EngineTab tab,Entry entry)
    {
        if(disposed||entry.Queued||entry.Pending!=null||failures>=MaximumFailures)return;
        entry.Queued=true;var owner=weakSelf;var target=new WeakReference<EngineTab>(tab);
        bool queued=false;
        try{queued=queue(()=>{if(owner.TryGetTarget(out var live)&&target.TryGetTarget(out var page))live.Drain(page);});}
        catch(Exception){ }
        if(!queued){entry.Queued=false;entries.Remove(tab);Failure("UI queue unavailable");EndWaiter(false);}
    }
    private void Drain(EngineTab tab)
    {
        if(disposed||!entries.TryGetValue(tab,out var entry))return;
        entry.Queued=false;
        if(!ReferenceEquals(active,tab)||entry.Desired!=epoch||failures>=MaximumFailures){if(entry.Pending==null)entries.Remove(tab);return;}
        TabPresentationTarget? target;
        try{target=capture(tab);}catch(Exception){entries.Remove(tab);Failure("target unavailable");EndWaiter(false);return;}
        if(target==null){entries.Remove(tab);EndWaiter(false);return;}
        if(waiter is {} waiting&&!SameOwner(waiting.Owner,target))EndWaiter(false);
        if(disposed||!ReferenceEquals(active,tab)||entry.Desired!=epoch||!entries.TryGetValue(tab,out var liveEntry)||!ReferenceEquals(liveEntry,entry))return;
        // Actual geometry can change before its queued native observation runs.
        // Reconcile it now, then drain once at the latest desired revision.
        if(target.Revision!=activeRevision){Observe(tab,target.Revision);return;}
        long token=Register(weakSelf);
        if(token==0){entries.Remove(tab);Failure("native token limit");EndWaiter(false);return;}
        // Publish before calling C: a no-process path may callback synchronously.
        var request=new Request(token,epoch,target);entry.Pending=request;
        try{Trace("request",request);render(target,token);}
        catch(Exception){Forget(token);entry.Pending=null;entries.Remove(tab);Failure("render request unavailable");EndWaiter(false);}
    }
    private static long Register(WeakReference<TabPresentationScheduler> owner)
    {
        lock(tokenGate){
            if(tokens.Count>=MaximumNativeTokens)foreach(var stale in tokens.Where(p=>!p.Value.TryGetTarget(out _)).Select(p=>p.Key).ToArray())tokens.Remove(stale);
            long maximum=IntPtr.Size==8?long.MaxValue:int.MaxValue;
            if(tokens.Count>=MaximumNativeTokens||nextToken>=maximum)return 0;
            long token=++nextToken;tokens.Add(token,owner);return token;
        }
    }
    private static void Forget(long token){lock(tokenGate)tokens.Remove(token);}
    private static void NativeReturned(IntPtr error,IntPtr context)
    {
        // No exception crosses an unmanaged callback. No engine/window query or
        // mutable UI state is accessed until the deferred owning-thread action.
        try{
            long token=context.ToInt64();WeakReference<TabPresentationScheduler>? owner;
            lock(tokenGate){if(token<=0||!tokens.Remove(token,out owner))return;}
            if(owner.TryGetTarget(out var live))live.QueueCompletion(token,error!=IntPtr.Zero);
        }catch(Exception){ }
    }
    private void QueueCompletion(long token,bool error)
    {
        var owner=weakSelf;bool queued=false;
        try{queued=queue(()=>{if(owner.TryGetTarget(out var live))live.Complete(token,error);});}
        catch(Exception){ }
        if(!queued)Interlocked.Exchange(ref completionQueueFailed,1);
        // A shut-down dispatcher cannot be touched from this callback thread.
        // The next UI observation retires this feature, or close/disposal clears
        // its bounded state. The global token is gone; it retains no native page.
    }
    private void Complete(long token,bool error)
    {
        if(disposed)return;
        var pair=entries.FirstOrDefault(p=>p.Value.Pending?.Token==token);
        if(pair.Key==null||pair.Value.Pending is not {} request)return;
        var tab=pair.Key;var entry=pair.Value;entry.Pending=null;
        if(error){Failure("native completion reported an error");if(waiter is {} failed&&ReferenceEquals(failed.Owner.Tab,tab))EndWaiter(false);}
        else if(ReferenceEquals(active,tab)){
            try{
                var current=capture(tab);
                if(current==null){EndWaiter(false);Trace("stale target ignored",request);}
                else {
                    if(waiter is {} waiting&&!SameOwner(waiting.Owner,current))EndWaiter(false);
                    if(current.Revision!=activeRevision)Observe(tab,current.Revision);
                    if(!disposed&&request.Epoch==epoch&&entry.Desired==epoch&&current==request.Target){
                        var readyWaiter=waiter;
                        redraw(current);Trace("redraw after completion",request);
                        if(!disposed&&request.Epoch==epoch&&ReferenceEquals(active,tab)&&ReferenceEquals(waiter,readyWaiter)
                            &&readyWaiter!=null&&SameOwner(readyWaiter.Owner,current)
                            &&entries.TryGetValue(tab,out var stillLive)&&ReferenceEquals(stillLive,entry))EndWaiter(true);
                    }else Trace("stale target ignored",request);
                }
            }catch(Exception){Failure("completion redraw unavailable");EndWaiter(false);}
        }
        // Win32 redraw (or another delegate) can reenter Retire/Observe. This
        // completion must not remove or schedule the replacement entry.
        if(disposed||!entries.TryGetValue(tab,out var currentEntry)||!ReferenceEquals(currentEntry,entry))return;
        if(!disposed&&ReferenceEquals(active,tab)&&entry.Desired==epoch&&entry.Desired!=request.Epoch&&failures<MaximumFailures)Schedule(tab,entry);
        else if(!entry.Queued)entries.Remove(tab);
    }
    private void Trace(string phase,Request request)
    {
        if(traces++>=64)return;
        try{diagnostic("Tab presentation "+phase+" tab="+request.Target.Tab.Id+" epoch="+request.Epoch+" document="+request.Target.DocumentGeneration+" token="+request.Token+" revision="+request.Target.Revision+" width="+request.Target.Width+" height="+request.Target.Height+" scale="+request.Target.Scale);}
        catch(Exception){ }
    }
    private void Failure(string reason)
    {
        if(failures>=MaximumFailures)return;
        failures++;
        try{diagnostic("Tab presentation refresh unavailable: "+reason+(failures==MaximumFailures?"; further requests disabled for this host":""));}catch(Exception){ }
    }
    internal void Retire(EngineTab tab)
    {
        if(entries.Remove(tab,out var entry)&&entry.Pending is {} pending)Forget(pending.Token);
        if(ReferenceEquals(active,tab)){active=null;epoch++;}
        if(waiter is {} waiting&&ReferenceEquals(waiting.Owner.Tab,tab))EndWaiter(false);
    }
    public void Dispose()
    {
        if(disposed)return;disposed=true;
        foreach(var entry in entries.Values)if(entry.Pending is {} request)Forget(request.Token);
        entries.Clear();active=null;epoch++;
        EndWaiter(false);
    }
}

internal sealed partial class WebKitHost
{
    private TabPresentationScheduler? tabPresentations;
    private bool tabPresentationsDisposed;
    private sealed record PresentationGeometry(IntPtr Page,IntPtr Window,long Document,int Width,int Height,double Scale);
    private sealed record GeometryStamp(PresentationGeometry Geometry,long Revision);
    private sealed record NativePresentationOwner(EngineTab Tab,IntPtr Page,IntPtr View,IntPtr Window,long Document);
    private readonly Dictionary<EngineTab,GeometryStamp> presentationGeometry=[];
    private long nextPresentationRevision,nativePresentationQueueGeneration;
    private NativePresentationOwner? nativePresentationObservation;
    private bool nativePresentationObservationQueued;

    // Capture before chaining the original procedure; schedule only afterward.
    // Inspector/ActionPopup/other child HWNDs never supply ordinary-tab work.
    private Action? NativePresentationFollowup(IntPtr hwnd,uint message)
    {
        if(message is not (0x5 or 0x18)||disposed||tabPresentationsDisposed // WM_SIZE / WM_SHOWWINDOW
            ||Selected is not {Closed:false,IsMainBrowserSurface:true} tab||tab.NativeViewWindow!=hwnd)return null;
        var owner=new NativePresentationOwner(tab,tab.Page,tab.View,hwnd,tab.DocumentGeneration);
        return ()=>{
            if(!CurrentPresentationOwner(owner))return;
            nativePresentationObservation=owner;
            if(nativePresentationObservationQueued)return;
            var dispatcher=DispatcherQueue.GetForCurrentThread();if(dispatcher==null)return;
            nativePresentationObservationQueued=true;
            var generation=++nativePresentationQueueGeneration;var weak=new WeakReference<WebKitHost>(this);
            if(!dispatcher.TryEnqueue(()=>{if(weak.TryGetTarget(out var live))live.DrainNativePresentationObservation(generation);})){nativePresentationObservationQueued=false;nativePresentationObservation=null;}
        };
    }
    private bool CurrentPresentationOwner(NativePresentationOwner owner)
        =>!disposed&&!tabPresentationsDisposed&&!owner.Tab.Closed&&ReferenceEquals(Selected,owner.Tab)
            &&owner.Page!=IntPtr.Zero&&owner.View!=IntPtr.Zero&&owner.Window!=IntPtr.Zero&&owner.Tab.Page==owner.Page&&owner.Tab.View==owner.View
            &&owner.Tab.NativeViewWindow==owner.Window&&owner.Tab.DocumentGeneration==owner.Document;
    private void DrainNativePresentationObservation(long generation)
    {
        if(disposed||tabPresentationsDisposed||generation!=nativePresentationQueueGeneration)return;
        nativePresentationObservationQueued=false;var owner=nativePresentationObservation;nativePresentationObservation=null;
        if(owner==null||!CurrentPresentationOwner(owner))return;
        ObserveTabPresentation(!nativeContentSuppressed&&boundsVisible&&owner.Tab.Error=="");
    }
    private TabPresentationScheduler? EnsureTabPresentations()
    {
        if(disposed||tabPresentationsDisposed)return null;
        if(tabPresentations==null){
            var dispatcher=DispatcherQueue.GetForCurrentThread();if(dispatcher==null)return null;
            tabPresentations=new(action=>dispatcher.TryEnqueue(()=>action()),CaptureTabPresentation,
                (target,token)=>WK.WKPageForceRepaint(target.Page,new IntPtr(token),TabPresentationScheduler.NativeCompletion),
                target=>{
                    // Direct GPU views present in ForceRepaint itself. GDI
                    // redraw belongs only to the separate offscreen bitmap path.
                    if(target.Tab.UsesOffscreenRendering&&!NativeWindow.RedrawWindow(target.Window,IntPtr.Zero,IntPtr.Zero,0x1|0x4|0x80|0x100))throw new InvalidOperationException("Native redraw was refused");
                },Log.Write);
        }
        return tabPresentations;
    }
    private void ObserveTabPresentation(bool visible)
    {
        if(disposed||tabPresentationsDisposed)return;
        // Capture shares this exact scheduler/native slot. While its surface is
        // restored, real geometry observations can coalesce its latest frame.
        if(browserCapturePresentationActive&&!browserCapturePresentationWaiting){tabPresentations?.Observe(null);return;}
        var selected=visible&&Selected is {Closed:false,IsMainBrowserSurface:true,RendererTerminated:false,Error:""} live&&live.Page!=IntPtr.Zero&&live.View!=IntPtr.Zero&&live.NativeViewWindow!=IntPtr.Zero?live:null;
        var current=selected==null?null:CaptureTabPresentation(selected);
        if(current==null){tabPresentations?.Observe(null);return;}
        EnsureTabPresentations()?.Observe(selected,current.Revision);
    }
    private TabPresentationTarget? CaptureTabPresentation(EngineTab tab)
    {
        if(disposed||tabPresentationsDisposed||nativeContentSuppressed||!boundsVisible||Selected!=tab||tab.Closed||!tab.IsMainBrowserSurface||tab.RendererTerminated||tab.Error!=""||tab.Page==IntPtr.Zero||tab.View==IntPtr.Zero||tab.NativeViewWindow==IntPtr.Zero||!NativeWindow.IsWindowVisible(tab.NativeViewWindow)
            ||!NativeWindow.GetClientRect(tab.NativeViewWindow,out var rect))return null;
        var w=rect.Right-rect.Left;var h=rect.Bottom-rect.Top;if(w<=0||h<=0)return null;
        var geometry=new PresentationGeometry(tab.Page,tab.NativeViewWindow,tab.DocumentGeneration,w,h,scale);
        if(!presentationGeometry.TryGetValue(tab,out var stamp)||stamp.Geometry!=geometry){
            if(stamp==null&&presentationGeometry.Count>=512)return null;
            stamp=new(geometry,checked(++nextPresentationRevision));presentationGeometry[tab]=stamp;
        }
        return new(tab,tab.Page,tab.NativeViewWindow,tab.DocumentGeneration,stamp.Revision,w,h,scale);
    }
    private void RetireTabPresentation(EngineTab tab){presentationGeometry.Remove(tab);if(nativePresentationObservation?.Tab==tab)nativePresentationObservation=null;tabPresentations?.Retire(tab);}
    private void DisposeTabPresentations(){tabPresentationsDisposed=true;nativePresentationQueueGeneration++;nativePresentationObservation=null;nativePresentationObservationQueued=false;presentationGeometry.Clear();tabPresentations?.Dispose();tabPresentations=null;}
}
