using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.UI.Dispatching;

namespace SakerBrowser.Extensions;

internal sealed record ExtensionFrameMessageReply(string? JSON,bool Undefined,string? Error)
{
    internal static ExtensionFrameMessageReply Failed(string error)=>new(null,false,error);
}
internal sealed record ExtensionFrameDocumentState(string FrameId,string DocumentId,string Url,string Generation,string Incarnation,string BindEpoch,string EndpointEpoch,string PolicyRevision,string OwnerKey,string ExtensionId,bool Ready)
{
    internal static ExtensionFrameDocumentState Read(string json)
    {
        using var parsed=JsonDocument.Parse(json,new JsonDocumentOptions{MaxDepth=8});var value=parsed.RootElement;
        string Text(string key,int maximum=256)=>NativeCreationIdentity.RequiredString(value,key,maximum);
        string Number(string key)=>NativeCreationIdentity.Decimal(value,key);
        if(value.GetProperty("networkReady").ValueKind!=JsonValueKind.False)throw new UnauthorizedAccessException("Private frame network authority must remain disabled.");
        return new(Number("frameId"),Text("documentId"),Text("documentUrl",8192),Number("nativeGeneration"),Number("documentIncarnation"),Number("bindEpoch"),Number("endpointEpoch"),Number("policyRevision"),Number("ownerKey"),Text("extensionId"),value.GetProperty("runtimeSendMessageReady").GetBoolean());
    }
    internal bool SameDocument(ExtensionFrameDocumentState other)=>this with{Url="",Ready=false}==other with{Url="",Ready=false};
}
// This carries native-origin facts and an actual UI object, never an Endpoint or
// NativeCreationIdentity manufactured for a child. Current is UI-only.
internal sealed record ExtensionFrameMessageSource(InstalledExtension Package,NativeCreationLease Creation,EngineTab Tab,ExtensionFrameDocumentState State,Func<bool> Current);

internal sealed class ExtensionFrameRuntimeHost : IDisposable
{
    internal const int MaximumJSONBytes=65536,MaximumRequests=128,MaximumRequestsPerDocument=16,MaximumRequestsPerExtension=48;
    private sealed class Owner(IntPtr handle,InstalledExtension package,NativeCreationLease creation,ulong policy,Func<bool> current,long revision)
    {
        internal readonly IntPtr Handle=handle;internal readonly InstalledExtension Package=package;internal readonly NativeCreationLease Creation=creation;
        internal bool Events,Ports;internal readonly ulong Policy=policy;internal readonly Func<bool> CallerCurrent=current;internal readonly long Revision=revision;internal bool Active=true,Released;
        internal readonly TaskCompletionSource Drained=new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
    private sealed class Page(EngineTab tab,Func<bool> current,bool allowPrivateRoot)
    {
        internal readonly EngineTab Tab=tab;internal readonly IntPtr Handle=tab.Page;internal readonly Func<bool> CallerCurrent=current;internal bool Active=true,Detached;
        internal readonly bool AllowPrivateRoot=allowPrivateRoot;
    }
    private sealed class Document(IntPtr handle,Owner owner,Page page,ExtensionFrameDocumentState state)
    {
        internal readonly IntPtr Handle=handle;internal readonly Owner Owner=owner;internal readonly Page Page=page;internal readonly ExtensionFrameDocumentState State=state;
        internal bool Active=true,Released;internal readonly Dictionary<ulong,Request> Requests=[];
    }
    private sealed class Request(Document document,ulong id)
    {
        internal readonly Document Document=document;internal readonly ulong Id=id;internal readonly CancellationTokenSource Cancellation=new();internal bool Settled;
    }
    private sealed class Callback(IntPtr document,Action action,int bytes)
    {
        internal readonly IntPtr Document=document;internal readonly Action Action=action;internal readonly int Bytes=bytes;internal bool Claimed;
    }
    private readonly ExtensionManager manager;private readonly ExtensionHostBridge bridge;private readonly IExtensionFrameRuntimeNative native;
    private readonly DispatcherQueue dispatcher;private readonly Func<ExtensionFrameMessageSource,JsonElement,CancellationToken,Task<ExtensionFrameMessageReply>> send;
    private readonly ExtensionFrameRuntimeNative.Admit admit;private readonly ExtensionFrameRuntimeNative.Message message;private readonly ExtensionFrameRuntimeNative.Retired retired;
    private readonly Dictionary<IntPtr,Owner> owners=[];private readonly Dictionary<IntPtr,Page> pages=[];private readonly Dictionary<IntPtr,Document> documents=[];
    private readonly HashSet<Callback> callbacks=[];private long revision;private int requestCount,queuedJSONBytes;private bool disposed,drainFailed,emergencyQueued;
    private readonly TaskCompletionSource drained=new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal ExtensionFrameRuntimeEventsHost? Events {get;}
    internal Task Drained=>Events==null?drained.Task:Task.WhenAll(drained.Task,Events.Drained);
    internal ExtensionFrameRuntimeHost(ExtensionManager manager,ExtensionHostBridge bridge,IExtensionFrameRuntimeNative native,DispatcherQueue dispatcher,Func<ExtensionFrameMessageSource,JsonElement,CancellationToken,Task<ExtensionFrameMessageReply>> send,IExtensionFrameRuntimeEventsNative? events=null,IExtensionFramePortsNative? ports=null,IExtensionFramePortRouter? router=null)
    {
        this.manager=manager;this.bridge=bridge;this.native=native;this.dispatcher=dispatcher;this.send=send;Events=events==null?null:new(native,events,dispatcher,ports,router);
        Thread();admit=Admitted;message=Messaged;retired=Retired;manager.Changed+=Changed;manager.OptionalPermissionsChanged+=PermissionsChanged;
    }
    private void Thread(){if(!dispatcher.HasThreadAccess)throw new InvalidOperationException("Native document runtime belongs to the browser dispatcher.");}
    private bool PackageCurrent(Owner owner)=>manager.Installed.Any(value=>ReferenceEquals(value,owner.Package) && value.Enabled && value.Unsupported.Length==0 && value.Background!=null);
    private bool Cached(Owner owner)=>!disposed && owner.Active && owner.Revision==Volatile.Read(ref revision) && owners.TryGetValue(owner.Handle,out var actual) && ReferenceEquals(actual,owner)
        && PackageCurrent(owner) && bridge.IsCurrentCreationLease(owner.Creation);
    private bool Current(Owner owner)=>Cached(owner) && owner.CallerCurrent() && Cached(owner);
    private bool Cached(Page page)=>page.Active && pages.TryGetValue(page.Handle,out var actual) && ReferenceEquals(actual,page) && !page.Tab.Closed && !page.Tab.RendererTerminated && (!page.Tab.IsExtensionHost || page.AllowPrivateRoot) && page.Tab.Page==page.Handle;
    private bool Current(Page page)=>Cached(page) && page.CallerCurrent() && Cached(page);
    // B's resource policy must already be registered, and no entries/processes
    // may yet exist. The native immutable configure call repeats this ordering.
    internal void RegisterOwner(IntPtr ownerRef,InstalledExtension package,NativeCreationLease creation,ulong policyRevision,Func<bool> callerCurrent,bool requireMetadata=false,bool requireEvents=false,bool requirePorts=false)
    {
        Thread();ObjectDisposedException.ThrowIf(disposed,this);ArgumentNullException.ThrowIfNull(callerCurrent);
        if(ownerRef==IntPtr.Zero || policyRevision==0 || owners.Count>=32 || owners.ContainsKey(ownerRef))throw new InvalidOperationException("The private runtime owner is unavailable.");
        if(requireMetadata && native is not IExtensionFrameRuntimeMetadataNative{SupportsMetadata:true})throw new NotSupportedException("This engine does not expose private runtime metadata.");
        if(requirePorts && (!requireEvents || Events?.SupportsPorts!=true))throw new NotSupportedException("This engine does not expose private Ports.");
        if(requireEvents && Events==null)throw new NotSupportedException("This engine does not expose private message events.");
        var owner=new Owner(ownerRef,package,creation,policyRevision,callerCurrent,Volatile.Read(ref revision)){Events=requireEvents,Ports=requirePorts};
        native.RetainOwner(ownerRef);
        try{
            owners.Add(ownerRef,owner);if(!Current(owner) || !native.Configure(ownerRef,policyRevision) || !Current(owner))throw new UnauthorizedAccessException("The exact owner/package/creator runtime policy could not be admitted.");
            if(requireMetadata){
                var metadata=manager.CaptureFrameRuntimeMetadata(package);
                if(!Current(owner) || native is not IExtensionFrameRuntimeMetadataNative provider || !provider.ConfigureMetadata(ownerRef,policyRevision,metadata) || !Current(owner))throw new UnauthorizedAccessException("The exact owner metadata policy could not be admitted.");
            }
            if(requireEvents && (!Current(owner) || !Events!.Configure(ownerRef,policyRevision,requirePorts) || !Current(owner)))throw new UnauthorizedAccessException("The exact owner event policy could not be admitted.");
        }
        catch{owner.Active=false;Release(owner);throw;}
    }
    // The default remains ordinary pages. The production registry may select
    // an exact native-attested private root; its ongoing callerCurrent callback
    // joins owner/store/lease, and native B/C attach repeats the native gate.
    internal void AttachPage(EngineTab tab,Func<bool> callerCurrent,bool allowPrivateRoot=false)
    {
        Thread();ObjectDisposedException.ThrowIf(disposed,this);ArgumentNullException.ThrowIfNull(callerCurrent);
        if(tab.Page==IntPtr.Zero || pages.Count>=128 || pages.ContainsKey(tab.Page))throw new InvalidOperationException("The private runtime page is unavailable.");
        var page=new Page(tab,callerCurrent,allowPrivateRoot);pages.Add(page.Handle,page);
        var attached=false;
        try{if(!Current(page) || !(attached=native.Attach(page.Handle,admit,message,retired)))throw new UnauthorizedAccessException("Native runtime client could not attach.");
            if(Events!=null && !Events.Attach(page.Handle))throw new UnauthorizedAccessException("Native event client could not attach.");}
        catch{
            page.Active=false;
            // If C attached but E failed, retain the page/delegates on a failed
            // native rollback; never claim Drained while C can still callback.
            if(Events!=null && !Events.Detach(page.Handle)){drainFailed=true;throw;}
            if(attached && !native.Detach(page.Handle)){drainFailed=true;throw;}
            pages.Remove(page.Handle);throw;
        }
    }
    internal void DetachPage(IntPtr pageRef)
    {
        Thread();if(!pages.TryGetValue(pageRef,out var page))return;page.Active=false;
        if(Events!=null && !Events.Detach(pageRef)){drainFailed=true;return;}
        // Keep failed detach and its rooted delegates alive. Drained cannot be
        // claimed while native may still select these callback pointers.
        if(!native.Detach(pageRef)){drainFailed=true;return;}page.Detached=true;pages.Remove(pageRef);
        foreach(var document in documents.Values.Where(value=>ReferenceEquals(value.Page,page)).ToArray())Retire(document,false);
        CheckDrained();
    }
    internal void InvalidateOwner(IntPtr ownerRef){Thread();if(owners.TryGetValue(ownerRef,out var owner))Invalidate(owner);}
    // Waits this exact runtime retain and actual Document/request refs. Scalar
    // E1/E2 wire charges remain in their existing actual-reply ledgers; semantic
    // Port closure or a quiet scheduler does not complete those native wires.
    internal Task InvalidateOwnerAsync(IntPtr ownerRef)
    {Thread();if(!owners.TryGetValue(ownerRef,out var owner))return Task.CompletedTask;Invalidate(owner);return owner.Drained.Task;}
    private void Invalidate(Owner owner)
    {
        owner.Active=false;foreach(var document in documents.Values.Where(value=>ReferenceEquals(value.Owner,owner)).ToArray())Retire(document,true);Release(owner);
    }
    private void Release(Owner owner)
    {
        if(owner.Active || owner.Released || documents.Values.Any(value=>ReferenceEquals(value.Owner,owner)))return;
        owner.Released=true;owners.Remove(owner.Handle);native.ReleaseOwner(owner.Handle);owner.Drained.TrySetResult();CheckDrained();
    }
    private ExtensionFrameDocumentState Snapshot(Document document,bool ready)
    {
        Thread();if(!document.Active || !Current(document.Owner) || !Current(document.Page) || !native.IsCurrent(document.Handle))throw new UnauthorizedAccessException();
        var state=ExtensionFrameDocumentState.Read(native.CopyState(document.Handle));
        if(!document.State.SameDocument(state) || ready && !state.Ready || !Current(document.Owner) || !Current(document.Page) || !native.IsCurrent(document.Handle)
            || !document.Active || !documents.TryGetValue(document.Handle,out var actual) || !ReferenceEquals(actual,document) || !Cached(document.Owner) || !Cached(document.Page))throw new UnauthorizedAccessException();return state;
    }
    private bool Current(Document document){try{_ = Snapshot(document,true);return true;}catch{return false;}}
    // Borrowed document handles must be retained before returning to native.
    // No IsCurrent/CopyState/completion/retirement or caller predicate is run on
    // this callback stack. Failed enqueues remain owned until UI Dispose drains
    // them; if UI cannot pump, Drained stays incomplete and module stays loaded.
    private void QueueCallback(IntPtr document,Action action,int bytes=0)
    {
        Thread();
        if(callbacks.Count>=256 || queuedJSONBytes+bytes>MaximumRequests*MaximumJSONBytes){QueueEmergencyRetirement();return;}
        native.RetainDocument(document);var work=new Callback(document,action,bytes);callbacks.Add(work);queuedJSONBytes+=bytes;
        if(!dispatcher.TryEnqueue(()=>Run(work)))drainFailed=true;
    }
    private void QueueEmergencyRetirement()
    {
        // No borrowed pointer or message is retained on overload. One queued
        // host-wide negative transition bounds callback memory; native finite
        // deadlines reject any unretained admission/request meanwhile.
        if(emergencyQueued)return;emergencyQueued=true;
        if(!dispatcher.TryEnqueue(()=>{emergencyQueued=false;foreach(var page in pages.Keys.ToArray())DetachPage(page);foreach(var owner in owners.Values.ToArray())Invalidate(owner);})){drainFailed=true;}
    }
    private void Run(Callback work)
    {
        Thread();if(work.Claimed)return;work.Claimed=true;
        try{work.Action();}catch{try{native.Invalidate(work.Document);}catch{drainFailed=true;}}
        finally{callbacks.Remove(work);queuedJSONBytes-=work.Bytes;native.ReleaseDocument(work.Document);CheckDrained();}
    }
    private void Admitted(IntPtr pageRef,IntPtr documentRef,IntPtr ownerRef,IntPtr info)
    {
        try{QueueCallback(documentRef,()=>AdmitDocument(pageRef,documentRef,ownerRef));}catch{drainFailed=true;}
    }
    private void AdmitDocument(IntPtr pageRef,IntPtr documentRef,IntPtr ownerRef)
    {
        if(disposed || documents.Count>=128 || documents.ContainsKey(documentRef) || !owners.TryGetValue(ownerRef,out var owner) || !Current(owner) || !pages.TryGetValue(pageRef,out var page) || !Current(page) || !native.IsCurrent(documentRef)){native.CompleteAdmission(documentRef,false);return;}
        var state=ExtensionFrameDocumentState.Read(native.CopyState(documentRef));
        if(state.Ready || state.ExtensionId!=owner.Package.Id || state.PolicyRevision!=owner.Policy.ToString(CultureInfo.InvariantCulture)
            || !Uri.TryCreate(state.Url,UriKind.Absolute,out var uri) || uri.Scheme!="moz-extension" || uri.Host!=owner.Package.Id || uri.UserInfo.Length!=0 || !uri.IsDefaultPort
            || !Current(owner) || !Current(page) || !native.IsCurrent(documentRef)){native.CompleteAdmission(documentRef,false);return;}
        native.RetainDocument(documentRef);var document=new Document(documentRef,owner,page,state);documents.Add(documentRef,document);
        try{_ = Snapshot(document,false);
            if(owner.Events)Events!.Track(documentRef,pageRef,new(owner.Package,owner.Creation,page.Tab,state,()=>Current(document)),owner.Ports);
            if(!native.CompleteAdmission(documentRef,true))Retire(document,true);}
        catch{Retire(document,true);}
    }
    private void Messaged(IntPtr documentRef,ulong request,IntPtr json,IntPtr info)
    {
        try{Thread();if(callbacks.Count>=256 || queuedJSONBytes>=MaximumRequests*MaximumJSONBytes){QueueEmergencyRetirement();return;}var text=native.BorrowedJSON(json);QueueCallback(documentRef,()=>StartMessage(documentRef,request,text),Encoding.UTF8.GetByteCount(text));}catch{try{QueueCallback(documentRef,()=>native.Invalidate(documentRef));}catch{drainFailed=true;}}
    }
    private void StartMessage(IntPtr documentRef,ulong id,string text)
    {
        if(id==0 || !documents.TryGetValue(documentRef,out var document) || !Current(document) || documents.Values.Where(value=>value.Owner.Package.Id==document.Owner.Package.Id).Sum(value=>value.Requests.Count)>=MaximumRequestsPerExtension || requestCount>=MaximumRequests || document.Requests.Count>=MaximumRequestsPerDocument || document.Requests.ContainsKey(id)){
            native.CompleteMessage(documentRef,id,ExtensionFrameMessageReply.Failed("Extension message is unavailable."));return;
        }
        if(Encoding.UTF8.GetByteCount(text)>MaximumJSONBytes)throw new InvalidDataException("Message exceeds the private runtime bound.");
        using var parsed=JsonDocument.Parse(text,new JsonDocumentOptions{MaxDepth=64});var snapshot=Snapshot(document,true);
        var operation=new Request(document,id);document.Requests.Add(id,operation);requestCount++;
        var source=new ExtensionFrameMessageSource(document.Owner.Package,document.Owner.Creation,document.Page.Tab,snapshot,()=>Current(document));
        Task<ExtensionFrameMessageReply> task;
        try{task=send(source,parsed.RootElement.Clone(),operation.Cancellation.Token);}catch{FinishMessage(operation,ExtensionFrameMessageReply.Failed("Extension background is unavailable."));return;}
        _=AwaitMessage(operation,task);
    }
    private async Task AwaitMessage(Request operation,Task<ExtensionFrameMessageReply> task)
    {
        ExtensionFrameMessageReply result;try{result=await task.ConfigureAwait(false);}catch{result=ExtensionFrameMessageReply.Failed("Extension message failed.");}
        // Always leave any runtime.respond sync IPC before completing native.
        if(!dispatcher.TryEnqueue(()=>FinishMessage(operation,result)))drainFailed=true;
    }
    private void FinishMessage(Request operation,ExtensionFrameMessageReply result)
    {
        Thread();if(operation.Settled)return;operation.Settled=true;var document=operation.Document;
        document.Requests.Remove(operation.Id);requestCount--;operation.Cancellation.Dispose();
        try{if(Current(document))native.CompleteMessage(document.Handle,operation.Id,result);else Retire(document,true);}
        finally{Release(document);CheckDrained();}
    }
    private void Retired(IntPtr documentRef,uint reason,IntPtr info)
    {
        try{if(documents.TryGetValue(documentRef,out var document))document.Active=false;QueueCallback(documentRef,()=>{if(documents.TryGetValue(documentRef,out var actual))Retire(actual,false);});}catch{drainFailed=true;}
    }
    private void Retire(Document document,bool invalidate)
    {
        document.Active=false;Events?.Retire(document.Handle);if(invalidate && !native.Invalidate(document.Handle))drainFailed=true;
        foreach(var request in document.Requests.Values.ToArray())request.Cancellation.Cancel();Release(document);
    }
    private void Release(Document document)
    {
        if(document.Active || document.Released || document.Requests.Count!=0)return;
        document.Released=true;documents.Remove(document.Handle);native.ReleaseDocument(document.Handle);Release(document.Owner);CheckDrained();
    }
    private void PermissionsChanged(InstalledExtension owner,ExtensionPermissionSet permissions,bool added)=>Changed();
    private void Changed()
    {
        // A worker notification revokes local authority immediately. Native
        // retirement is always deferred outside bundle IPC and onto the UI.
        var eventRevision=Interlocked.Increment(ref revision);
        // A queued older notice must not retire an owner registered afterward
        // under the current revision. Later notices still revoke Cached/Current
        // immediately before their UI-only native retirement runs.
        if(!dispatcher.TryEnqueue(()=>{foreach(var owner in owners.Values.Where(value=>value.Revision<eventRevision).ToArray())Invalidate(owner);}))drainFailed=true;
    }
    public void Dispose()
    {
        Thread();if(disposed)return;disposed=true;Interlocked.Increment(ref revision);manager.Changed-=Changed;manager.OptionalPermissionsChanged-=PermissionsChanged;
        Events?.Dispose();
        foreach(var page in pages.Keys.ToArray())DetachPage(page);
        foreach(var owner in owners.Values.ToArray())Invalidate(owner);
        // These callbacks only copy/retain; execute their rejection/cleanup now
        // on the UI, after the synchronous native detach callbacks have returned.
        foreach(var work in callbacks.ToArray())Run(work);CheckDrained();
    }
    private void CheckDrained()
    {
        if(disposed && !drainFailed && pages.Count==0 && owners.Count==0 && documents.Count==0 && callbacks.Count==0 && requestCount==0 && queuedJSONBytes==0){GC.KeepAlive(admit);GC.KeepAlive(message);GC.KeepAlive(retired);drained.TrySetResult();}
    }
}
