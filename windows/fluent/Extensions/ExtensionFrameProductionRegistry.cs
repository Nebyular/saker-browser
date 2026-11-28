using System.Diagnostics;
using Microsoft.UI.Dispatching;

namespace SakerBrowser.Extensions;

// An explicit browser-host option, not a permission or a capability projection.
// A null option leaves all current/default browsing paths unchanged.
internal sealed record ExtensionFrameProductionOptions(string ReviewedWebKit2SHA256,bool Metadata=true,bool Events=true,bool Ports=true)
{
    internal void Validate()
    {
        if(ReviewedWebKit2SHA256.Length!=64 || ReviewedWebKit2SHA256.Any(value=>value is not (>= '0' and <= '9') and not (>= 'a' and <= 'f')))throw new ArgumentException("An exact reviewed native backend hash is required.");
        if(Ports && !Events)throw new ArgumentException("Private Ports require event support.");
    }
}

// One registry per actual WKContext. Package paths only select an entry; the
// native action/owner/store/creator/ticket machinery supplies all authority.
internal sealed class ExtensionFrameProductionRegistry : IDisposable
{
    private sealed class Owner(InstalledExtension package,NativeCreationLease creation,long revision,ulong generation,Task predecessor)
    {
        internal readonly InstalledExtension Package=package;internal readonly NativeCreationLease Creation=creation;
        internal readonly long Revision=revision;internal readonly ulong Generation=generation;internal readonly Task Predecessor=predecessor;
        internal readonly CancellationTokenSource Lifetime=new();
        internal readonly TaskCompletionSource Ready=new(TaskCreationOptions.RunContinuationsAsynchronously),PreparationDone=new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal IntPtr Handle,Store;internal bool Active=true,Retiring;
    }
    private sealed class Page(EngineTab tab)
    {
        internal readonly EngineTab Tab=tab;internal readonly IntPtr Handle=tab.Page;internal bool Active=true;
        internal readonly bool PrivateRoot=tab.IsExtensionHost;
        internal readonly InstalledExtension? RootOwner=tab.PrivateViewOwner;
        internal readonly NativeCreationLease? RootCreation=tab.PrivateViewLease;
        internal readonly IntPtr RootStore=tab.PrivateViewStore;
    }
    private sealed class Policy(Page page,Owner owner,ExtensionFrameEntrySelection selection,ulong frame,IntPtr nativePage,IntPtr action,IntPtr listener,Action<IntPtr> beforeUse)
    {
        internal readonly Page Page=page;internal readonly Owner Owner=owner;internal readonly ExtensionFrameEntrySelection Selection=selection;
        internal readonly ulong Frame=frame;internal readonly long Deadline=Stopwatch.GetTimestamp()+5*Stopwatch.Frequency;
        internal readonly Action<IntPtr> BeforeUse=beforeUse;
        internal IntPtr NativePage=nativePage,Action=action,Listener=listener;internal bool Settled;
    }
    private sealed class PartitionDiagnostic(Page page,Owner owner,ulong frame,IntPtr handle,DispatcherQueueTimer timer)
    {
        internal readonly Page Page=page;internal readonly Owner Owner=owner;internal readonly ulong Frame=frame;
        internal readonly DispatcherQueueTimer Timer=timer;internal IntPtr Handle=handle;internal bool Active=true;
    }
    private readonly ExtensionManager manager;private readonly ExtensionHostBridge bridge;private readonly IExtensionFrameProductionNative native;
    private readonly ExtensionFrameResourceRuntime resources;private readonly ExtensionFrameRuntimeHost runtime;private readonly ExtensionFrameProductionOptions options;
    private readonly DispatcherQueue dispatcher;private readonly DispatcherQueueTimer timer;private readonly IntPtr context;
    private readonly Func<InstalledExtension,IntPtr> acquireStore;private readonly Action<IntPtr> releaseStore;private readonly Func<EngineTab,bool> pageCurrent;
    private readonly Dictionary<string,Owner> owners=[];private readonly Dictionary<IntPtr,Page> pages=[];
    private readonly Dictionary<(IntPtr Page,ulong Frame),Policy> policies=[];private readonly Dictionary<string,Task> retiring=[];private readonly HashSet<Task> cleanup=[];
    private readonly List<PartitionDiagnostic> partitionDiagnostics=[];
    private readonly TaskCompletionSource drained=new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long revision=1;private ulong nextGeneration;private bool disposed,drainFailed,warmQueued;
    internal Task Drained=>drained.Task;
    internal bool HasWork=>owners.Count!=0 || pages.Count!=0 || policies.Count!=0 || cleanup.Count!=0 || partitionDiagnostics.Count!=0;
    internal ExtensionFrameProductionRegistry(ExtensionManager manager,ExtensionHostBridge bridge,IExtensionFrameProductionNative native,ExtensionFrameResourceRuntime resources,ExtensionFrameRuntimeHost runtime,ExtensionFrameProductionOptions options,IntPtr context,Func<InstalledExtension,IntPtr> acquireStore,Action<IntPtr> releaseStore,Func<EngineTab,bool> pageCurrent)
    {
        options.Validate();this.manager=manager;this.bridge=bridge;this.native=native;this.resources=resources;this.runtime=runtime;this.options=options;this.context=context;
        this.acquireStore=acquireStore;this.releaseStore=releaseStore;this.pageCurrent=pageCurrent;
        dispatcher=DispatcherQueue.GetForCurrentThread()??throw new InvalidOperationException("Private frame registry requires the browser dispatcher.");
        timer=dispatcher.CreateTimer();timer.IsRepeating=false;timer.Tick+=(_,_)=>Expire();
        manager.Changed+=Changed;manager.OptionalPermissionsChanged+=PermissionsChanged;bridge.CreationReady+=QueueWarm;bridge.CreationRetirementSettled+=CreatorRetired;
        QueueWarm();
    }
    private void Thread(){if(!dispatcher.HasThreadAccess)throw new InvalidOperationException("Private frame registry belongs to the browser dispatcher.");}
    private bool PackageCurrent(InstalledExtension owner)=>manager.Installed.Any(value=>ReferenceEquals(value,owner) && value.Enabled && value.Unsupported.Length==0 && value.Background!=null);
    private bool Current(Owner owner)=>!disposed && owner.Active && owner.Revision==Volatile.Read(ref revision) && owners.TryGetValue(owner.Package.Id,out var actual) && ReferenceEquals(actual,owner)
        && PackageCurrent(owner.Package) && bridge.IsCurrentCreationLease(owner.Creation);
    private bool Current(Page page)=>!disposed && page.Active && pages.TryGetValue(page.Handle,out var actual) && ReferenceEquals(actual,page)
        && page.Tab.Page==page.Handle && !page.Tab.Closed && !page.Tab.RendererTerminated && page.Tab.IsExtensionHost==page.PrivateRoot
        && (!page.PrivateRoot || page.RootOwner!=null && ReferenceEquals(page.Tab.PrivateViewOwner,page.RootOwner) && page.Tab.PrivateViewLease==page.RootCreation && page.Tab.PrivateViewStore==page.RootStore)
        && pageCurrent(page.Tab);
    private Task OnUI(Action action)
    {
        var completion=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if(!dispatcher.TryEnqueue(()=>{try{action();completion.TrySetResult();}catch(Exception error){completion.TrySetException(error);}})){
            drainFailed=true;completion.TrySetException(new InvalidOperationException("Private frame dispatcher stopped."));
        }
        return completion.Task;
    }
    private void QueueWarm()
    {
        if(disposed || warmQueued)return;warmQueued=true;
        if(!dispatcher.TryEnqueue(()=>{warmQueued=false;if(!disposed)Warm();}))drainFailed=true;
    }
    private void Warm()
    {
        Thread();if(disposed)return;
        foreach(var owner in owners.Values.Where(value=>!Current(value)).ToArray())Retire(owner);
        if(bridge.CaptureCreationLease()==null)return;
        // Do not expand WAR wildcards or grant files here. Original B policy
        // parsing enforces MV2; concrete existing HTML is selected per action.
        foreach(var package in manager.Installed.Where(value=>value.Enabled && value.Unsupported.Length==0 && value.Background!=null && (value.WebAccessibleResources?.Length??0)>0))EnsureOwner(package);
    }
    private Owner? EnsureOwner(InstalledExtension package)
    {
        Thread();if(disposed || !PackageCurrent(package))return null;
        if(owners.TryGetValue(package.Id,out var old)){if(ReferenceEquals(old.Package,package) && Current(old))return old;Retire(old);}
        var creation=bridge.CaptureCreationLease();if(creation==null || owners.Count>=32 || nextGeneration==ulong.MaxValue)return null;
        var predecessor=retiring.TryGetValue(package.Id,out var pending)?pending:Task.CompletedTask;
        var owner=new Owner(package,creation,Volatile.Read(ref revision),++nextGeneration,predecessor);owners.Add(package.Id,owner);
        // Observe failures even for warm-only owners, without logging data.
        _=owner.Ready.Task.ContinueWith(task=>{_ = task.Exception;},CancellationToken.None,TaskContinuationOptions.OnlyOnFaulted,TaskScheduler.Default);
        _=Prepare(owner);return owner;
    }
    private async Task Prepare(Owner owner)
    {
        try{
            await owner.Predecessor.ConfigureAwait(false);
            Task? policy=null;
            await OnUI(()=>{
                if(!Current(owner))throw new OperationCanceledException();
                owner.Store=acquireStore(owner.Package);if(owner.Store==IntPtr.Zero)throw new InvalidOperationException("Native owner store is absent.");
                owner.Handle=native.CreateOwner(context,owner.Package,owner.Creation,owner.Generation,owner.Store);
                if(owner.Handle==IntPtr.Zero || !Current(owner))throw new UnauthorizedAccessException("Native owner creation was rejected.");
                policy=resources.RegisterOwnerAsync(owner.Handle,owner.Package,()=>Current(owner),owner.Generation,owner.Lifetime.Token);
            }).ConfigureAwait(false);
            await policy!.ConfigureAwait(false);
            await OnUI(()=>{
                if(!Current(owner))throw new OperationCanceledException();
                runtime.RegisterOwner(owner.Handle,owner.Package,owner.Creation,owner.Generation,()=>Current(owner),requireMetadata:options.Metadata,requireEvents:options.Events,requirePorts:options.Ports);
                if(!Current(owner))throw new OperationCanceledException();owner.Ready.TrySetResult();
            }).ConfigureAwait(false);
        }catch{
            await OnUI(()=>{owner.Ready.TrySetException(new InvalidOperationException("Private frame owner preparation failed."));Retire(owner);}).ConfigureAwait(false);
        }finally{
            // Cleanup waits this exact preparation, including failed/asynchronous
            // B reads, before it can release the initial native owner/store lease.
            owner.PreparationDone.TrySetResult();
        }
    }
    internal void AttachPage(EngineTab tab)
    {
        Thread();ObjectDisposedException.ThrowIf(disposed,this);
        if(!pageCurrent(tab) || tab.Page==IntPtr.Zero)throw new UnauthorizedAccessException("An actual current ordinary page or native-attested private root is required.");
        if(pages.ContainsKey(tab.Page))return;if(pages.Count>=128)throw new InvalidOperationException("Private frame page quota reached.");
        var page=new Page(tab);pages.Add(page.Handle,page);
        try{resources.AttachPage(page.Handle,page.PrivateRoot?page.RootOwner:null,()=>Current(page));runtime.AttachPage(tab,()=>Current(page),allowPrivateRoot:page.PrivateRoot);}
        catch{page.Active=false;pages.Remove(page.Handle);runtime.DetachPage(page.Handle);resources.DetachPage(page.Handle);throw;}
        QueueWarm();
    }
    // Observe EVERY navigation action before deciding eligibility. A newer
    // ordinary action must retire an older held moz action for that target too.
    internal void ObserveNavigation(EngineTab tab,IntPtr action)
    {
        Thread();if(!pages.TryGetValue(tab.Page,out var page) || !Current(page))return;
        if(native.TryTarget(page.Handle,action,out var frame,out var main)){
            foreach(var policy in policies.Values.Where(value=>ReferenceEquals(value.Page,page) && (main || value.Frame==frame)).ToArray())Settle(policy,false);
        }
    }
    internal bool TryHold(EngineTab tab,IntPtr action,IntPtr listener,string address,Action<IntPtr> beforeUse)
    {
        Thread();if(disposed || !pages.TryGetValue(tab.Page,out var page) || !Current(page)){
            if(tab.IsExtensionHost)ExtensionFrameFlowDiagnostics.Mark(ExtensionFrameFlowDiagnostics.Stage.Page,ExtensionFrameFlowDiagnostics.Result.Rejected,true);return false;
        }
        if(page.PrivateRoot)ExtensionFrameFlowDiagnostics.Mark(ExtensionFrameFlowDiagnostics.Stage.Page,ExtensionFrameFlowDiagnostics.Result.Accepted,true);
        ExtensionFrameEntrySelection? selection;
        if(page.PrivateRoot){
            if(page.RootOwner==null || !manager.TrySelectPrivateRootFrameEntryMetadata(address,page.RootOwner,out selection)){
                ExtensionFrameFlowDiagnostics.Mark(ExtensionFrameFlowDiagnostics.Stage.Selection,ExtensionFrameFlowDiagnostics.Result.Rejected,true);return false;
            }
            ExtensionFrameFlowDiagnostics.Mark(ExtensionFrameFlowDiagnostics.Stage.Selection,ExtensionFrameFlowDiagnostics.Result.Accepted,true);
        }else if(!manager.TrySelectPrivateFrameEntryMetadata(address,out selection))return false;
        // The current C host's proven route requires a declared background.
        // Other ordinary WAR navigations retain their existing public route;
        // this candidate does not pretend to implement a no-background peer.
        if(selection!.Owner.Background==null){if(page.PrivateRoot)ExtensionFrameFlowDiagnostics.Mark(ExtensionFrameFlowDiagnostics.Stage.Owner,ExtensionFrameFlowDiagnostics.Result.Rejected,true);return false;}
        if(!native.TryTarget(page.Handle,action,out var frame,out var main) || main){if(page.PrivateRoot)ExtensionFrameFlowDiagnostics.Mark(ExtensionFrameFlowDiagnostics.Stage.Target,ExtensionFrameFlowDiagnostics.Result.Rejected,true);return false;}
        if(page.PrivateRoot)ExtensionFrameFlowDiagnostics.Mark(ExtensionFrameFlowDiagnostics.Stage.Target,ExtensionFrameFlowDiagnostics.Result.Accepted,true);
        // Native registration selects the real target parent. Private roots
        // additionally use a same-owner single-use target/ancestor-lifetime
        // entry; their private file is never published as ordinary WAR.
        if(policies.Count>=128 || policies.Values.Count(value=>ReferenceEquals(value.Page,page))>=16){native.Ignore(listener);return true;}
        var owner=EnsureOwner(selection!.Owner);if(owner==null){if(page.PrivateRoot)ExtensionFrameFlowDiagnostics.Mark(ExtensionFrameFlowDiagnostics.Stage.Owner,ExtensionFrameFlowDiagnostics.Result.Rejected,true);native.Ignore(listener);return true;}
        if(page.PrivateRoot)ExtensionFrameFlowDiagnostics.Mark(ExtensionFrameFlowDiagnostics.Stage.Owner,ExtensionFrameFlowDiagnostics.Result.Accepted,true);
        IntPtr heldPage=IntPtr.Zero,heldAction=IntPtr.Zero,heldListener=IntPtr.Zero;
        try{
            heldPage=native.RetainObject(page.Handle);heldAction=native.RetainObject(action);heldListener=native.RetainObject(listener);
            var policy=new Policy(page,owner,selection,frame,heldPage,heldAction,heldListener,beforeUse);
            if(policies.Remove((page.Handle,frame),out var previous))Settle(previous,false);
            policies.Add((page.Handle,frame),policy);heldPage=heldAction=heldListener=IntPtr.Zero;Schedule();_=AwaitOwner(policy);return true;
        }finally{
            if(heldListener!=IntPtr.Zero)native.ReleaseObject(heldListener);if(heldAction!=IntPtr.Zero)native.ReleaseObject(heldAction);if(heldPage!=IntPtr.Zero)native.ReleaseObject(heldPage);
        }
    }
    private async Task AwaitOwner(Policy policy)
    {
        var ready=false;
        try{
            await policy.Owner.Ready.Task.ConfigureAwait(false);
            // The native listener is already retained with a finite deadline.
            // Inspect the one actual owned file off the UI/callback stack;
            // Settle repeats pure package/manifest/current checks afterward.
            ready=await Task.Run(()=>CurrentEntry(policy,true)).ConfigureAwait(false);
        }catch{}
        if(policy.Page.PrivateRoot)ExtensionFrameFlowDiagnostics.Mark(ExtensionFrameFlowDiagnostics.Stage.OwnerReady,ready?ExtensionFrameFlowDiagnostics.Result.Accepted:ExtensionFrameFlowDiagnostics.Result.Rejected,true);
        await OnUI(()=>Settle(policy,ready)).ConfigureAwait(false);
    }
    private bool CurrentEntry(Policy policy,bool inspectFile)=>policy.Page.PrivateRoot
        ? ReferenceEquals(policy.Page.RootOwner,policy.Selection.Owner) && manager.IsCurrentPrivateRootFrameEntry(policy.Selection,inspectFile)
        : inspectFile?manager.IsCurrentPrivateFrameEntry(policy.Selection):manager.IsCurrentPrivateFrameEntryMetadata(policy.Selection);
    private void Settle(Policy policy,bool use)
    {
        Thread();if(policy.Settled)return;policy.Settled=true;
        if(policies.TryGetValue((policy.Page.Handle,policy.Frame),out var actual) && ReferenceEquals(actual,policy))policies.Remove((policy.Page.Handle,policy.Frame));
        var listener=policy.Listener;policy.Listener=IntPtr.Zero;var decisionSent=false;
        try{
            use=use && Stopwatch.GetTimestamp()<policy.Deadline && Current(policy.Page) && Current(policy.Owner) && policy.Owner.Ready.Task.IsCompletedSuccessfully && CurrentEntry(policy,false);
            if(use){use=native.RegisterEntry(policy.NativePage,policy.Owner.Handle,policy.Action,policy.Selection.RelativePath);if(policy.Page.PrivateRoot)ExtensionFrameFlowDiagnostics.Mark(ExtensionFrameFlowDiagnostics.Stage.Entry,use?ExtensionFrameFlowDiagnostics.Result.Accepted:ExtensionFrameFlowDiagnostics.Result.Rejected,true);}
            else if(policy.Page.PrivateRoot)ExtensionFrameFlowDiagnostics.Mark(ExtensionFrameFlowDiagnostics.Stage.Entry,ExtensionFrameFlowDiagnostics.Result.Stale,true);
            if(use){policy.BeforeUse(policy.Action);use=Current(policy.Page) && Current(policy.Owner) && CurrentEntry(policy,false) && Stopwatch.GetTimestamp()<policy.Deadline;}
            // Use is void and may be a no-op for a listener already superseded
            // natively. This is a policy decision, never an observed load result.
            if(policy.Page.PrivateRoot)ExtensionFrameFlowDiagnostics.Mark(ExtensionFrameFlowDiagnostics.Stage.Use,use?ExtensionFrameFlowDiagnostics.Result.Accepted:ExtensionFrameFlowDiagnostics.Result.Rejected,true);
            decisionSent=true;if(use){native.Use(listener);SchedulePartitionDiagnostic(policy);}else native.Ignore(listener);
        }catch{if(policy.Page.PrivateRoot)ExtensionFrameFlowDiagnostics.Mark(ExtensionFrameFlowDiagnostics.Stage.Use,ExtensionFrameFlowDiagnostics.Result.Fault,true);if(!decisionSent && listener!=IntPtr.Zero){decisionSent=true;native.Ignore(listener);}}
        finally{
            if(listener!=IntPtr.Zero)native.ReleaseObject(listener);
            if(policy.Action!=IntPtr.Zero){native.ReleaseObject(policy.Action);policy.Action=IntPtr.Zero;}
            if(policy.NativePage!=IntPtr.Zero){native.ReleaseObject(policy.NativePage);policy.NativePage=IntPtr.Zero;}Schedule();
        }
    }
    private void SchedulePartitionDiagnostic(Policy policy)
    {
        // This observation never retains the page or custom owner. Only a real
        // copied target FrameHandle survives until the short UI timer; detach,
        // owner retirement and Dispose synchronously release it before unload.
        if(!policy.Page.PrivateRoot || native is not IExtensionFramePartitionDiagnosticsNative diagnostic
            || !Current(policy.Page) || !Current(policy.Owner) || !ReferenceEquals(policy.Page.RootOwner,policy.Owner.Package)
            || !ExtensionFrameFlowDiagnostics.TryReservePartitionSample())return;
        IntPtr handle=IntPtr.Zero;PartitionDiagnostic? sample=null;
        try{
            handle=diagnostic.CopyDiagnosticFrameHandle(policy.NativePage,policy.Action,policy.Frame);
            if(handle==IntPtr.Zero){ExtensionFrameFlowDiagnostics.Mark(ExtensionFrameFlowDiagnostics.Stage.PartitionSample,ExtensionFrameFlowDiagnostics.Result.Unavailable,true);return;}
            var delayed=dispatcher.CreateTimer();delayed.IsRepeating=false;delayed.Interval=TimeSpan.FromMilliseconds(500);
            sample=new(policy.Page,policy.Owner,policy.Frame,handle,delayed);partitionDiagnostics.Add(sample);handle=IntPtr.Zero;
            var captured=sample;delayed.Tick+=(_,_)=>SamplePartitionDiagnostic(captured);delayed.Start();
        }catch{
            ExtensionFrameFlowDiagnostics.Mark(ExtensionFrameFlowDiagnostics.Stage.PartitionSample,ExtensionFrameFlowDiagnostics.Result.Fault,true);
            if(sample!=null)CancelPartitionDiagnostic(sample);
        }finally{if(handle!=IntPtr.Zero)native.ReleaseObject(handle);}
    }
    private void SamplePartitionDiagnostic(PartitionDiagnostic sample)
    {
        if(!sample.Active)return;
        try{
            Thread();
            if(!Current(sample.Page) || !Current(sample.Owner) || !ReferenceEquals(sample.Page.RootOwner,sample.Owner.Package)){
                ExtensionFrameFlowDiagnostics.Mark(ExtensionFrameFlowDiagnostics.Stage.PartitionSample,ExtensionFrameFlowDiagnostics.Result.Stale,true);return;
            }
            // The native wrapper resolves this exact accepted target handle in
            // this still-current page. It does not use keyboard focus or demand
            // positive attestation/resource readiness before observing failure.
            if(native is IExtensionFramePartitionDiagnosticsNative diagnostic
                && diagnostic.TryReadPartitionDiagnostic(sample.Page.Handle,sample.Handle,sample.Frame,out var state))ExtensionFrameFlowDiagnostics.Partition(state);
            else ExtensionFrameFlowDiagnostics.Mark(ExtensionFrameFlowDiagnostics.Stage.PartitionSample,ExtensionFrameFlowDiagnostics.Result.Unavailable,true);
        }catch{ExtensionFrameFlowDiagnostics.Mark(ExtensionFrameFlowDiagnostics.Stage.PartitionSample,ExtensionFrameFlowDiagnostics.Result.Fault,true);}
        finally{CancelPartitionDiagnostic(sample);}
    }
    private void CancelPartitionDiagnostic(PartitionDiagnostic sample)
    {
        if(!sample.Active)return;sample.Active=false;sample.Timer.Stop();partitionDiagnostics.Remove(sample);
        var handle=sample.Handle;sample.Handle=IntPtr.Zero;if(handle!=IntPtr.Zero)native.ReleaseObject(handle);
    }
    internal void CancelPage(EngineTab tab)
    {Thread();foreach(var policy in policies.Values.Where(value=>ReferenceEquals(value.Page.Tab,tab)).ToArray())Settle(policy,false);}
    internal void DetachPage(EngineTab tab)
    {
        Thread();CancelPage(tab);if(!pages.Remove(tab.Page,out var page))return;page.Active=false;
        foreach(var sample in partitionDiagnostics.Where(value=>ReferenceEquals(value.Page,page)).ToArray())CancelPartitionDiagnostic(sample);
        runtime.DetachPage(page.Handle);resources.DetachPage(page.Handle);native.ClearEntries(page.Handle);
    }
    private void Schedule()
    {
        timer.Stop();if(disposed || policies.Count==0)return;
        timer.Interval=TimeSpan.FromSeconds(Math.Max(.001,(policies.Values.Min(value=>value.Deadline)-Stopwatch.GetTimestamp())/(double)Stopwatch.Frequency));timer.Start();
    }
    private void Expire(){foreach(var policy in policies.Values.Where(value=>Stopwatch.GetTimestamp()>=value.Deadline).ToArray())Settle(policy,false);Schedule();}
    private void PermissionsChanged(InstalledExtension owner,ExtensionPermissionSet permissions,bool added)=>Changed();
    private void Changed()
    {
        var changed=Interlocked.Increment(ref revision);
        if(!dispatcher.TryEnqueue(()=>{foreach(var owner in owners.Values.Where(value=>value.Revision<changed).ToArray())Retire(owner);foreach(var policy in policies.Values.Where(value=>!Current(value.Owner)).ToArray())Settle(policy,false);QueueWarm();}))drainFailed=true;
    }
    private void CreatorRetired(NativeCreationRetirementSettlement settlement)=>Changed();
    private void Retire(Owner owner)
    {
        foreach(var sample in partitionDiagnostics.Where(value=>ReferenceEquals(value.Owner,owner)).ToArray())CancelPartitionDiagnostic(sample);
        Thread();if(owner.Retiring)return;owner.Retiring=true;owner.Active=false;owner.Lifetime.Cancel();owner.Ready.TrySetCanceled();
        if(owners.TryGetValue(owner.Package.Id,out var actual) && ReferenceEquals(actual,owner))owners.Remove(owner.Package.Id);
        foreach(var policy in policies.Values.Where(value=>ReferenceEquals(value.Owner,owner)).ToArray())Settle(policy,false);
        var runtimeDrain=owner.Handle==IntPtr.Zero?Task.CompletedTask:runtime.InvalidateOwnerAsync(owner.Handle);
        var resourceDrain=owner.Handle==IntPtr.Zero?Task.CompletedTask:resources.InvalidateOwnerAsync(owner.Handle);
        var release=ReleaseRetired(owner,runtimeDrain,resourceDrain);cleanup.Add(release);
        var barrier=retiring.TryGetValue(owner.Package.Id,out var prior)?Task.WhenAll(prior,release):release;retiring[owner.Package.Id]=barrier;
        _=WatchRetirement(owner.Package.Id,release,barrier);
    }
    private async Task ReleaseRetired(Owner owner,Task runtimeDrain,Task resourceDrain)
    {
        await Task.WhenAll(owner.PreparationDone.Task,runtimeDrain,resourceDrain).ConfigureAwait(false);
        await OnUI(()=>{
            var handle=owner.Handle;owner.Handle=IntPtr.Zero;if(handle!=IntPtr.Zero){native.InvalidateOwner(handle);native.ReleaseOwner(handle);}
            var held=owner.Store;owner.Store=IntPtr.Zero;if(held!=IntPtr.Zero)releaseStore(held);owner.Lifetime.Dispose();
        }).ConfigureAwait(false);
    }
    private async Task WatchRetirement(string id,Task release,Task barrier)
    {
        try{await barrier.ConfigureAwait(false);}catch{drainFailed=true;}
        await OnUI(()=>{cleanup.Remove(release);if(retiring.TryGetValue(id,out var current) && ReferenceEquals(current,barrier))retiring.Remove(id);CheckDrained();}).ConfigureAwait(false);
    }
    public void Dispose()
    {
        Thread();if(disposed)return;disposed=true;Interlocked.Increment(ref revision);timer.Stop();
        foreach(var sample in partitionDiagnostics.ToArray())CancelPartitionDiagnostic(sample);
        manager.Changed-=Changed;manager.OptionalPermissionsChanged-=PermissionsChanged;bridge.CreationReady-=QueueWarm;bridge.CreationRetirementSettled-=CreatorRetired;
        foreach(var policy in policies.Values.ToArray())Settle(policy,false);
        foreach(var page in pages.Values.ToArray())DetachPage(page.Tab);
        foreach(var owner in owners.Values.ToArray())Retire(owner);
        runtime.Dispose();resources.Dispose();
        _=WatchRuntimeDrain();CheckDrained();
    }
    private async Task WatchRuntimeDrain()
    {try{await Task.WhenAll(runtime.Drained,resources.Drained).ConfigureAwait(false);await OnUI(CheckDrained).ConfigureAwait(false);}catch{drainFailed=true;}}
    private void CheckDrained()
    {if(disposed && !drainFailed && owners.Count==0 && pages.Count==0 && policies.Count==0 && cleanup.Count==0 && partitionDiagnostics.Count==0 && runtime.Drained.IsCompletedSuccessfully && resources.Drained.IsCompletedSuccessfully)drained.TrySetResult();}
}
