using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace SakerBrowser.Extensions;

// UI-thread accounting only. Settlement means all requests have a terminal
// outcome; failure never becomes native retirement success or a new plan.
internal sealed record NativeCreationRetirementSettlement(long BatchId,NativeCreationLease Lease,bool Success,bool Abandoned=false);
internal sealed class NativeCreationRetirementBatch(long id,NativeCreationLease lease)
{
    internal long Id {get;}=id;
    internal NativeCreationLease Lease {get;}=lease;
    private readonly HashSet<(IntPtr Page,long Registration)> pending=[];
    private readonly HashSet<(IntPtr Page,long Registration)> dispatched=[];
    internal bool DispatchComplete {get;set;}
    internal bool Failed {get;private set;}
    internal int PendingCount=>pending.Count;
    internal bool Add(IntPtr page,long registration=0)=>pending.Add((page,registration));
    internal bool Contains(IntPtr page,long registration=0)=>pending.Contains((page,registration));
    internal bool TryDispatch(IntPtr page,long registration=0)=>pending.Contains((page,registration)) && dispatched.Add((page,registration));
    internal void Fail()=>Failed=true;
    internal bool Complete(IntPtr page,bool success,long registration=0){if(!pending.Remove((page,registration)))return false;if(!success)Failed=true;return true;}
    internal bool CanSettle(int inFlight)=>DispatchComplete && pending.Count==0 && inFlight==0;
}

// UI-thread owned. The native renderer adapter supplies identity and document
// URL itself; page code never receives an API in its main JavaScript world.
// Synchronous IPC authenticates bounded requests and copies their values. Native
// operations and transport work are queued outside dispatch. Native page/process
// identity getters read UI state; dispatch never evaluates JS or sends IPC.
internal sealed partial class ExtensionHostBridge : IDisposable
{
    private readonly ExtensionManager manager;
    private readonly IntPtr context;
    private readonly Received received;
    private readonly ReceivedSync receivedSync;
    private readonly Microsoft.UI.Dispatching.DispatcherQueue dispatcher;
    private bool disposed;
    private readonly ExtensionCreationNative? creationNative;
    private readonly string creationOwner=Guid.NewGuid().ToString("N");
    private NativeCreationPlan? creationPlan;
    private string? pendingCreationConfiguration;
    private sealed record CreationPage(byte Role,NativeCreationPlan? Plan,int TabId,int WindowId,long RegistrationId);
    private readonly Dictionary<IntPtr,CreationPage> creationPages=[];
    // Pages whose retirement the engine refused. They keep their old binding,
    // so they must close before the next plan; the host holds their loads.
    private readonly HashSet<IntPtr> unretiredPages=[];
    internal bool IsUnretired(IntPtr page)=>unretiredPages.Contains(page);
    // Host: true when the page has no document and no load can commit before it closes.
    internal Func<IntPtr,bool>? HoldUnretiredPage;
    // Host: the plan's state for a refused page is final; refresh its tab.
    internal Action<IntPtr>? UnretiredPageChanged;
    private readonly NativeCreationReservations inFlightCreations=new();
    private readonly HashSet<string> retirementBarriers=new(StringComparer.Ordinal);
    private NativeCreationRetirementBatch? retirementBatch;
    private long nextRetirementBatch;
    internal long? CurrentCreationRetirementBatchId=>retirementBatch?.Id;
    internal NativeCreationRetirementSettlement? LastCreationRetirementSettlement {get;private set;}
    internal event Action<NativeCreationRetirementSettlement>? CreationRetirementSettled;
    internal NativeCreationState CreationState {get;private set;}=NativeCreationState.Ready;
    internal bool NativeCreationAdmitted=>creationNative!=null;
    internal event Action? CreationReady;
    internal event Action? CreationRecreationRequired;
    internal Func<JsonElement,object?>? Request;
    // Native execution admission has no API endpoint side effect. The content
    // transport authenticates its actual frame/Document before this callback.
    internal Action<JsonElement,NativeCreationIdentity>? ScriptExecutionRequested;
    internal Action<string,JsonElement>? Notification;
    // Browser-owned messages are never routed through extension dispatch.
    internal event Action<string,JsonElement>? BrowserNotification;
    private string? adapterStatus;
    internal string? LastAdapterStatus {
        get {
            var state=CreationState switch {
                NativeCreationState.Retiring=>"Retiring extension scripts. Apply changes (or restart) to activate extension changes; open pages remain available.",
                NativeCreationState.RecreateRequired=>"Apply changes (or restart) to activate extension changes. Open pages remain available while extension scripts are inactive.",
                NativeCreationState.Failed=>"Extension scripts are inactive after native admission or retirement failure. "+adapterStatus,
                _=>adapterStatus
            };
            return creationNative?.TestOnly==true?"TEST-ONLY UNPROVEN native creator V2: "+state:creationNative==null && ExtensionCreationNative.TestAdmissionRequested?"TEST-ONLY ADMISSION REJECTED: "+state:state;
        }
        private set=>adapterStatus=value;
    }
    internal string? CreationAdmissionReceipt=>creationNative?.AdmissionReceiptJson;
    internal bool CreationWorkIsCurrent=>CreationState==NativeCreationState.Ready && creationPlan!=null && (NativeCreationWorkScope.Current==null || IsCurrentCreationLease(NativeCreationWorkScope.Current));
    internal NativeCreationLease? CaptureCreationLease()=>CreationWorkIsCurrent && creationPlan!=null?NativeCreationLease.From(creationPlan):null;
    internal bool IsCurrentCreationLease(NativeCreationLease? lease)=>lease?.IsCurrent(creationPlan,CreationState)==true;
    internal bool IsCurrentNativeIdentity(NativeCreationIdentity? identity)=>IsCurrentCreationLease(identity?.CreationLease);
    internal void RequireCurrentCreationWork(){if(!CreationWorkIsCurrent)throw new UnauthorizedAccessException("The native creation owner/configuration was retired.");}
    internal bool TryQueueCreationWork(Action action,Action? rejected=null)
    {
        var lease=CaptureCreationLease();if(lease==null)return false;
        var startup=ExtensionStartupWorkDiagnostics.CaptureQueued();
        return dispatcher.TryEnqueue(()=>{using var timing=ExtensionStartupWorkDiagnostics.BeginQueued(startup);try{if(disposed || !lease.TryRun(creationPlan,CreationState,action))rejected?.Invoke();}catch(Exception error){Log.Write("Native creation work: "+error.GetType().Name);}});
    }
    internal ExtensionHostBridge(ExtensionManager manager,IntPtr context,ExtensionCreationNative? nativeCreation,IntPtr nativeModule)
    {
        this.manager=manager;this.context=context;received=Message;receivedSync=MessageSync;
        dispatcher=Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread()??throw new InvalidOperationException("Create the extension bridge on the WebKit UI thread.");
        InitializeOwnedPageChannels(nativeModule);
        InitializeContentPageChannels(nativeModule);
        // An older engine must not receive initial extension scripts without
        // content peer proof. Hosts requiring private frames also require this
        // admitted creator and therefore reject an unmatched runtime explicitly.
        creationNative=SupportsAuthenticatedContentPages?nativeCreation:null;
        if(creationNative!=null)Log.Write("Native creation admission receipt: "+creationNative.AdmissionReceiptJson);
        var client=new BundleClient {Version=0,DidReceive=Marshal.GetFunctionPointerForDelegate(received),DidReceiveSync=Marshal.GetFunctionPointerForDelegate(receivedSync)};
        Native.WKContextSetInjectedBundleClient(context,ref client);ReloadConfiguration();manager.Changed+=ConfigurationChanged;manager.ScriptRegistrationsChanged+=ScriptRegistrationsChanged;
    }
    internal static bool ConfigureContextConfiguration(IntPtr configuration,string adapterPath)
    {
        adapterPath=Path.GetFullPath(adapterPath);if(!File.Exists(adapterPath))return false;
        var path=String(adapterPath);try{Native.WKContextConfigurationSetInjectedBundlePath(configuration,path);}finally{WK.WKRelease(path);}return true;
    }
    internal void ReloadConfiguration()
    {
        if(!dispatcher.HasThreadAccess)throw new InvalidOperationException("WebKit extension configuration belongs to its UI thread.");
        if(disposed)return;
        var desired=manager.BuildConfiguration();
        if(creationPlan?.PackageJson==desired && pendingCreationConfiguration==null)return;
        pendingCreationConfiguration=desired;
        if(creationNative==null){CreationState=NativeCreationState.Failed;LastAdapterStatus="Native creation ABI/runtime admission unavailable; extensions inactive.";return;}
        if(creationPlan==null || CreationState==NativeCreationState.Ready && creationPages.Count==0 && inFlightCreations.Count==0){PublishCreationConfiguration();return;}
        if(CreationState!=NativeCreationState.Ready)return;
        // Reject old configuration dispatch before any asynchronous retirement.
        CreationState=NativeCreationState.Retiring;retirementBarriers.Clear();
        var batch=retirementBatch=new(checked(++nextRetirementBatch),NativeCreationLease.From(creationPlan));
        var captured=creationPages.ToArray();
        foreach(var entry in captured)batch.Add(entry.Key,entry.Value.RegistrationId);
        LastAdapterStatus="Retiring native extension configuration; initial scripts require page recreation.";
        foreach(var entry in captured)StartRetirement(entry.Key,entry.Value.Plan??throw new InvalidOperationException(),entry.Value.RegistrationId);
        batch.DispatchComplete=true;
        CompleteRetirementIfReady();
    }
    private void PublishCreationConfiguration()
    {
        if(pendingCreationConfiguration==null || creationNative==null || creationPages.Count!=0 || inFlightCreations.Count!=0)throw new InvalidOperationException("Close retired native pages before replacing initial scripts.");
        var next=creationPlan==null?1UL:checked(creationPlan.ConfigurationGeneration+1);
        creationPlan=NativeCreationPlan.Create(creationOwner,1,next,pendingCreationConfiguration);
        pendingCreationConfiguration=null;CreationState=NativeCreationState.Ready;
        var json=String(creationPlan.Json);var name=String("FluentExtensions.Configure");
        try {RefreshMutableInitialization();Native.WKContextPostMessageToInjectedBundle(context,name,json);}
        finally {WK.WKRelease(name);WK.WKRelease(json);}
        LastAdapterStatus="Native creation configuration ready for new pages.";CreationReady?.Invoke();
    }
    private void StartRetirement(IntPtr page,NativeCreationPlan expected,long registration)
    {
        var batch=retirementBatch??throw new InvalidOperationException("Native retirement requires an accounting batch.");
        if(!batch.TryDispatch(page,registration))return;
        // A manager notification can reenter during initial native script IPC.
        // Retain the page locally and leave that stack before sending native IPC.
        IntPtr retained;
        try{retained=WK.WKRetain(page);}catch(Exception error){Log.Write("Native retirement retain: "+error.GetType().Name);RetirementCompleted(batch,page,expected,registration,null);return;}
        try{if(!dispatcher.TryEnqueue(()=>{
            try {
                if(disposed)return;
                if(!creationNative!.BeginRetirement(retained,expected,result=>{
                    if(!dispatcher.TryEnqueue(()=>RetirementCompleted(batch,page,expected,registration,result)))RetirementCompleted(batch,page,expected,registration,null);
                }))RetirementCompleted(batch,page,expected,registration,null);
            }catch(Exception error){Log.Write("Native retirement start: "+error.GetType().Name);RetirementCompleted(batch,page,expected,registration,null);
            }finally{WK.WKRelease(retained);}
        })) {
            WK.WKRelease(retained);RetirementCompleted(batch,page,expected,registration,null);
        }}catch(Exception error){Log.Write("Native retirement queue: "+error.GetType().Name);WK.WKRelease(retained);RetirementCompleted(batch,page,expected,registration,null);}
    }
    private void RetirementCompleted(NativeCreationRetirementBatch batch,IntPtr page,NativeCreationPlan expected,long registration,NativeCreationBarrierResult? result)
    {
        if(disposed || !ReferenceEquals(retirementBatch,batch) || batch.Lease!=NativeCreationLease.From(expected) || !batch.Contains(page,registration))return;
        var success=result!=null && result.Success && result.Owner==expected.Owner && result.OwnerGeneration==expected.OwnerGeneration.ToString(System.Globalization.CultureInfo.InvariantCulture) && result.ConfigurationGeneration==expected.ConfigurationGeneration.ToString(System.Globalization.CultureInfo.InvariantCulture) && retirementBarriers.Add(result.BarrierId);
        var refused=!success && creationPages.ContainsKey(page);
        if(refused){unretiredPages.Add(page);Log.Write("Native retirement refused; the page loads nothing until it closes.");}
        var held=refused && HoldUnretiredPage?.Invoke(page)==true;
        if(!batch.Complete(page,success || held,registration))return;
        if(!success && !held){CreationState=NativeCreationState.Failed;LastAdapterStatus="Native retirement failed or returned stale identity; restart is required.";}
        CompleteRetirementIfReady();
        // Z2: every marked tab, since this refusal can fail the plan for tabs refused earlier in the batch.
        if(!success)foreach(var unretired in unretiredPages.ToArray())UnretiredPageChanged?.Invoke(unretired);
    }
    private void CompleteRetirementIfReady()
    {
        var batch=retirementBatch;
        if(batch==null || !batch.CanSettle(inFlightCreations.Count))return;
        var success=!batch.Failed && CreationState==NativeCreationState.Retiring;
        var settled=new NativeCreationRetirementSettlement(batch.Id,batch.Lease,success);
        retirementBatch=null;LastCreationRetirementSettlement=settled;
        if(!success){CreationState=NativeCreationState.Failed;NotifyRetirementSettled(settled);return;}
        CreationState=NativeCreationState.RecreateRequired;
        LastAdapterStatus="Apply changes (or restart) to activate extension changes. Your open pages remain available while extension scripts are inactive.";
        NotifyRetirementSettled(settled);CreationRecreationRequired?.Invoke();
        if(creationPages.Count==0)PublishCreationConfiguration();
    }
    private void NotifyRetirementSettled(NativeCreationRetirementSettlement settled)
    {
        // Subscribers enqueue cleanup independently of the retired creation
        // lease. One observer cannot erase another observer's terminal event.
        if(CreationRetirementSettled is not {} handlers)return;
        foreach(Action<NativeCreationRetirementSettlement> handler in handlers.GetInvocationList())
            try{handler(settled);}catch(Exception error){Log.Write("Native retirement observer: "+error.GetType().Name);}
    }
    internal sealed class CreationReservation(ExtensionHostBridge owner,NativeCreationTicket ticket,bool owned,int tabId,int windowId):IDisposable
    {
        private bool completed;
        internal void Bind(IntPtr configuration)=>owner.BindCreationConfiguration(configuration,ticket,owned,tabId,windowId);
        internal void Complete(IntPtr page){owner.TrackCreationPage(page,ticket,owned,tabId,windowId);completed=true;}
        public void Dispose(){if(!completed){completed=true;owner.AbandonCreation(ticket);}}
    }
    internal CreationReservation? ReserveCreationPage(bool owned,int tabId,int windowId)
    {
        if(!dispatcher.HasThreadAccess || disposed)throw new InvalidOperationException("Native creation belongs to the live UI dispatcher.");
        if(creationNative==null){if(owned)throw new NotSupportedException("Owned pages require native creation admission.");return null;}
        RequireCurrentCreationWork();
        if(creationPlan==null || !owned && (tabId<=0 || windowId!=1))throw new InvalidOperationException("Reserve a live native creation identity first.");
        return new(this,inFlightCreations.Reserve(creationPlan),owned,tabId,windowId);
    }
    private void BindCreationConfiguration(IntPtr configuration,NativeCreationTicket ticket,bool owned,int tabId,int windowId)
    {
        RequireCurrentCreationWork();
        if(!inFlightCreations.Contains(ticket) || !NativeCreationLease.From(ticket.Plan).IsCurrent(creationPlan,CreationState))throw new UnauthorizedAccessException("Creation reservation was retired before binding.");
        if(!creationNative!.Bind(configuration,owned?(byte)1:(byte)2,tabId,windowId,ticket.Plan))throw new InvalidOperationException("Native creation binding rejected.");
    }
    private void TrackCreationPage(IntPtr page,NativeCreationTicket ticket,bool owned,int tabId,int windowId)
    {
        if(page==IntPtr.Zero || !inFlightCreations.Contains(ticket) || !creationPages.TryAdd(page,new(owned?(byte)1:(byte)2,ticket.Plan,Math.Max(0,tabId),Math.Max(0,windowId),ticket.Token)))throw new InvalidOperationException("Native creation identity is duplicated or stale.");
        inFlightCreations.Complete(ticket);
        // A reentrant configuration change cannot relabel this returned page.
        // Its exact admitted old stamp must retire before the next plan publishes.
        if(CreationState!=NativeCreationState.Ready){retirementBatch?.Add(page,ticket.Token);StartRetirement(page,ticket.Plan,ticket.Token);}
        CompleteRetirementIfReady();
    }
    internal void TrackUnboundCreationPage(IntPtr page,bool owned)
    {if(page==IntPtr.Zero || !creationPages.TryAdd(page,new(owned?(byte)1:(byte)2,null,0,0,0)))throw new InvalidOperationException("Native page identity is duplicated.");}
    private void AbandonCreation(NativeCreationTicket ticket)
    {
        if(!inFlightCreations.Contains(ticket))return;inFlightCreations.Complete(ticket);
        if(retirementBatch!=null){retirementBatch.Fail();CreationState=NativeCreationState.Failed;LastAdapterStatus="In-flight native creation ended during retirement; restart is required.";CompleteRetirementIfReady();foreach(var unretired in unretiredPages.ToArray())UnretiredPageChanged?.Invoke(unretired);}
    }
    internal void ForgetCreationPage(IntPtr page)
    {
        RemoveContentPageChannel(page);
        RemoveOwnedPageChannel(page);
        creationPages.Remove(page);unretiredPages.Remove(page);
        if(!disposed && CreationState==NativeCreationState.RecreateRequired && creationPages.Count==0 && inFlightCreations.Count==0)PublishCreationConfiguration();
    }
    internal NativeCreationIdentity ValidateCreationRequest(JsonElement request)
    {
        if(creationNative==null || CreationState!=NativeCreationState.Ready || creationPlan==null)throw new UnauthorizedAccessException("Native creation generation is inactive.");
        var role=request.GetProperty("role").GetString();
        if(role is not ("content" or "background" or "popup" or "options"))throw new UnauthorizedAccessException("Unknown native endpoint role.");
        ValidateOwnedPageSender(request,role);
        var identity=NativeCreationIdentity.Parse(request.GetProperty("nativeCreation"),request.GetProperty("url").GetString()??"",role=="content");
        if(role=="content")identity=ValidateContentPageSender(request,identity);
        if(identity.Owner!=creationPlan.Owner || identity.OwnerGeneration!=creationPlan.OwnerGeneration.ToString(System.Globalization.CultureInfo.InvariantCulture) || identity.ConfigurationGeneration!=creationPlan.ConfigurationGeneration.ToString(System.Globalization.CultureInfo.InvariantCulture))throw new UnauthorizedAccessException("Native creation generation differs.");
        // Content returns browser-derived authority, not renderer assertions.
        // Never re-enter WebKit during its synchronous injected-bundle request.
        return identity;
    }
    private void ConfigurationChanged()
    {
        // Package extraction can run on a background worker. Its notification
        // never enters native WebKit on that worker or after bridge teardown.
        if(dispatcher.HasThreadAccess){ReloadConfiguration();return;}
        dispatcher.TryEnqueue(()=>{try{if(!disposed)ReloadConfiguration();}catch(Exception error){Log.Write("Extension configuration reload: "+error.GetType().Name);}});
    }
    // Any web process can send a status. Only these known ones count, and the
    // text shown and logged is the browser's own.
    private static readonly (string Received,string Text)[] adapterStatuses=[
        ("Configured isolated content-script host: ","Extension scripts are ready."),
        ("Isolated extension adapter ready; no configuration","The extension host is ready. No extension is configured."),
        ("Extension document ready ","An extension page is ready."),
        ("Extension content block succeeded","An extension script ran."),
        ("Extension MAIN content block succeeded","An extension script ran in the page."),
        ("Extension content block failed","An extension script failed."),
        ("Extension MAIN content block failed","An extension script failed in the page."),
        ("Extension resource evaluation failed","An extension file could not run."),
        ("Extension MAIN resource evaluation failed","An extension file could not run in the page."),
        ("Extension script runner has no live native binding","An extension script was stopped because its page changed."),
        ("Extension script runner authorization rejected","An extension script was not allowed to run."),
        ("Extension content block no longer matches or is unregistered","An extension script no longer applies to its page."),
        ("Extension API bootstrap failed for ","An extension could not start on a page."),
        ("Background fetch bootstrap failed for ","An extension background could not start its network access."),
        ("Background XHR bootstrap failed for ","An extension background could not start its network access."),
        ("Extension menu snapshot unavailable","Extension menu items were not available."),
        ("Content-script injection failed","An extension script could not be added to a page."),
        ("Initial native extension bootstrap denied","Extensions could not start on a page. Open the page again."),
        ("Complete initial script plan rejected","The extension scripts for a page were refused."),
        ("Owned extension-page readiness notification failed","An extension page did not report that it is ready."),
        ("Dynamic injection phase update failed","A waiting extension script could not run."),
        ("Native creation callback rejected","Extensions could not start on a page."),
        ("Extension content CSS used the page style fallback","An extension style was added to the page itself."),
        ("Extension injection skipped ","An extension script was skipped on a page."),
        ("Extension scripts denied for one frame","The extension scripts for one frame were refused."),
        ("Initial extension state rejected","The extension settings for a page were refused."),
        ("Initial state of one extension rejected","The settings of one extension were refused."),
        ("Unusable optional host pattern ignored","A website pattern of an extension was not usable."),
        ("Retired CSS lease released","An extension style may stay until the page is reloaded."),
        ("Extension configuration/event rejected","An extension setting or event was refused."),
        ("Targeted extension event rejected","An extension event was refused."),
        ("Owned extension-page registration rejected","An extension page was refused.")];
    private long adapterStatusWindow;private int adapterStatusCount;
    private void AdapterStatusReceived(string received)
    {
        var text=adapterStatuses.FirstOrDefault(value=>received.StartsWith(value.Received,StringComparison.Ordinal)).Text;if(text==null)return;
        LastAdapterStatus=text;
        var now=Environment.TickCount64;if(adapterStatusCount==0 || now-adapterStatusWindow>=60000){adapterStatusWindow=now;adapterStatusCount=0;}
        if(++adapterStatusCount<=60)Log.Write("Extension adapter: "+text);
    }
    private void Message(IntPtr _,IntPtr name,IntPtr body,IntPtr info)
    {
        try {
            if(disposed)return;var text=ReadBody(body);
            var messageName=WK.BorrowedString(name);
            if(messageName=="FluentExtensions.Status"){AdapterStatusReceived(text);return;}
            using var parsed=JsonDocument.Parse(text);var data=parsed.RootElement.Clone();
            dispatcher.TryEnqueue(()=>{if(disposed)return;if(messageName.StartsWith("FluentBrowser.",StringComparison.Ordinal))BrowserNotification?.Invoke(messageName,data);else Notification?.Invoke(messageName,data);});
        }
        catch {LastAdapterStatus="Adapter status could not be read.";}
    }
    private void MessageSync(IntPtr _,IntPtr name,IntPtr body,ref IntPtr result,IntPtr info)
    {
        // The context-global legacy route carries no page/frame proof. It must
        // not inherit authority if a callback is synchronously reentered.
        var owned=authenticatedOwnedPage;var page=authenticatedContentPage;var proof=authenticatedContentProof;
        authenticatedOwnedPage=IntPtr.Zero;authenticatedContentPage=IntPtr.Zero;authenticatedContentProof=null;
        try{result=DispatchSyncMessage(name,body);}
        finally{authenticatedOwnedPage=owned;authenticatedContentPage=page;authenticatedContentProof=proof;}
    }
    private IntPtr DispatchSyncMessage(IntPtr name,IntPtr body)
    {
        var startup=ExtensionStartupWorkDiagnostics.CaptureRequest();
        try{
            string response;
            try {
                if(disposed || WK.BorrowedString(name)!="FluentExtensions.Request")throw new InvalidDataException("Invalid extension request.");
                using var document=JsonDocument.Parse(ReadBody(body),new JsonDocumentOptions {MaxDepth=32});var root=document.RootElement;var native=ValidateCreationRequest(root);using var work=NativeCreationWorkScope.Enter(native.CreationLease);
                object? value;var method=root.GetProperty("method").GetString();
                startup=ExtensionStartupWorkDiagnostics.ClassifyRequest(startup,method);
                if(method=="extension.executionReady"){
                    if(root.GetProperty("role").GetString()!="content" || ScriptExecutionRequested==null)throw new UnauthorizedAccessException("Script execution admission is unavailable.");
                    ScriptExecutionRequested(root,native);value=null;
                }
                else if(method=="extension.registerView")value=RegisterPrivateMainView(root,native);
                else if(Request!=null)value=Request(root);
                else {using var parsed=JsonDocument.Parse(manager.Dispatch(root.GetProperty("id").GetString()!,root.GetProperty("url").GetString()!,method!,root.GetProperty("args")));value=parsed.RootElement.Clone();}
                response=JsonSerializer.Serialize(new {ok=true,result=value});
            } catch(Exception error) {response=JsonSerializer.Serialize(new {ok=false,error=error is UnauthorizedAccessException ? "Extension access denied." : "Extension API unavailable or invalid request."});}
            // returnRetainedData transfers this owned reference to the engine.
            return String(response);
        }finally{startup.Dispose();}
    }
    internal void RegisterPage(IntPtr page,string id,string role,string urlPrefix,string epoch,int tabId=-1,int windowId=-1)
    {
        if((tabId!=-1 || windowId!=-1) && (role!="options" || tabId<=0 || windowId<1))throw new ArgumentException("Invalid owned page identity.");
        RequireCurrentCreationWork();
        if(!creationPages.TryGetValue(page,out var creationRole) || creationRole.Role!=1 || creationRole.TabId!=Math.Max(0,tabId) || creationRole.WindowId!=Math.Max(0,windowId))throw new UnauthorizedAccessException("Owned pages must be excluded before native creation.");
        RegisterOwnedPageChannel(page,id,role,urlPrefix,epoch);
        var name=String("FluentExtensions.RegisterPage");var data=String(JsonSerializer.Serialize(new {id,role,urlPrefix,epoch,tabId,windowId,owner=creationOwner,ownerGeneration="1",configurationGeneration=creationPlan?.ConfigurationGeneration.ToString(System.Globalization.CultureInfo.InvariantCulture)}));
        try{Native.WKPagePostMessageToInjectedBundle(page,name,data);}finally{WK.WKRelease(name);WK.WKRelease(data);}
    }
    internal void RegisterTab(IntPtr page,int tabId)
    {
        if(!creationPages.TryGetValue(page,out var creationRole) || creationRole.Role!=2)throw new UnauthorizedAccessException("Ordinary pages must bind before native creation.");
        if(creationRole.Plan==null)return; // Unbound ordinary browsing has no extension authority.
        if(creationRole.TabId!=tabId)throw new UnauthorizedAccessException("The ordinary tab differs from its native binding.");
        RegisterContentPageChannel(page,creationRole);
        var name=String("FluentExtensions.RegisterTab");var data=String(JsonSerializer.Serialize(new {tabId,windowId=creationRole.WindowId,owner=creationOwner,ownerGeneration="1",configurationGeneration=creationPlan?.ConfigurationGeneration.ToString(System.Globalization.CultureInfo.InvariantCulture)}));
        try{Native.WKPagePostMessageToInjectedBundle(page,name,data);}finally{WK.WKRelease(name);WK.WKRelease(data);}
    }
    internal void UnregisterPage(IntPtr page)
    {
        RemoveContentPageChannel(page);
        RemoveOwnedPageChannel(page);
        var name=String("FluentExtensions.UnregisterPage");try{Native.WKPagePostMessageToInjectedBundle(page,name,IntPtr.Zero);}finally{WK.WKRelease(name);}
    }
    private static string ReadBody(IntPtr body)
    {
        // The native maximum is a worst-case allocation bound, not actual
        // UTF8 length. Permit that bounded expansion, then enforce wire bytes.
        if(body==IntPtr.Zero || WK.WKGetTypeID(body)!=WK.WKStringGetTypeID() || WK.WKStringGetMaximumUTF8CStringSize(body).ToUInt64()>6*1024*1024+1)throw new InvalidDataException("Extension message exceeds allocation quota.");
        var text=WK.BorrowedString(body);if(Encoding.UTF8.GetByteCount(text)>2*1024*1024)throw new InvalidDataException("Extension message exceeds wire quota.");return text;
    }
    internal void SendToPage(IntPtr page,string message,object data)
    {
        if(!dispatcher.HasThreadAccess)throw new InvalidOperationException("Extension page messages require the native UI dispatcher.");
        ObjectDisposedException.ThrowIf(disposed,this);if(page==IntPtr.Zero)throw new ArgumentException("A live native page is required.");
        // Negative cancellation can drain after retirement. Positive native DOM
        // work also needs the adapter's final exact native target check.
        var responseDrain=message=="FluentExtensions.ResponseFilter" && JsonSerializer.SerializeToElement(data).TryGetProperty("operation",out var operation) && operation.GetString() is "abort" or "ack";
        if(message.StartsWith("FluentExtensions.",StringComparison.Ordinal) && message is not ("FluentExtensions.CancelScript" or "FluentExtensions.CancelContextMenu" or "FluentExtensions.CompleteRequest") && !responseDrain)RequireCurrentCreationWork();
        var json=JsonSerializer.Serialize(data);if(Encoding.UTF8.GetByteCount(json)>2*1024*1024)throw new InvalidDataException("Extension page command exceeds wire quota.");
        var name=String(message);var body=String(json);try{Native.WKPagePostMessageToInjectedBundle(page,name,body);}finally{WK.WKRelease(name);WK.WKRelease(body);}
    }
    internal void SendEvent(object envelope)
    {
        if(disposed || !CreationWorkIsCurrent)return;
        SendTargetedEvent(JsonSerializer.SerializeToElement(envelope));
    }
    internal void SendCommand(string message,object payload)
    {
        if(!dispatcher.HasThreadAccess)throw new InvalidOperationException("Extension commands require the native UI dispatcher.");
        ObjectDisposedException.ThrowIf(disposed,this);RequireCurrentCreationWork();
        if(message is not ("FluentExtensions.UpdateOptionalHosts" or "FluentExtensions.UpdateRegisteredScripts" or "FluentExtensions.RequestInterests"))throw new ArgumentException("Unknown extension configuration command.");
        var fields=JsonSerializer.SerializeToElement(payload).EnumerateObject().ToDictionary(value=>value.Name,value=>(object?)value.Value.Clone(),StringComparer.Ordinal);
        var current=creationPlan??throw new InvalidOperationException("Native extension configuration is unavailable.");
        fields["owner"]=current.Owner;fields["ownerGeneration"]=current.OwnerGeneration.ToString(System.Globalization.CultureInfo.InvariantCulture);fields["configurationGeneration"]=current.ConfigurationGeneration.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if(message=="FluentExtensions.RequestInterests")requestInterestsEnabled=JsonSerializer.SerializeToElement(payload).GetProperty("enabled").GetBoolean();
        var json=JsonSerializer.Serialize(fields);if(Encoding.UTF8.GetByteCount(json)>(message=="FluentExtensions.UpdateRegisteredScripts"?16*1024*1024:1024*1024))throw new InvalidDataException("Extension command exceeds wire quota.");
        RefreshMutableInitialization();
        var name=String(message);var data=String(json);
        try{Native.WKContextPostMessageToInjectedBundle(context,name,data);}finally{WK.WKRelease(name);WK.WKRelease(data);}
    }
    private bool requestInterestsEnabled;
    internal bool RequestInterestsEnabled=>requestInterestsEnabled;
    // Initial creation consumes this cached configuration before any ordinary
    // request can start. Never send IPC from startup reconciliation callbacks.
    internal void CacheRequestInterestsForStartup(bool enabled){if(enabled)requestInterestsEnabled=true;}
    private static readonly JsonSerializerOptions initializationJson=new(){Encoder=System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping};
    private void RefreshMutableInitialization()
    {
        if(creationPlan==null)return;
        var enabled=manager.Installed.Where(value=>value.Enabled && value.Unsupported.Length==0).ToArray();
        // The engine admission plan is immutable. Only the adapter's mutable
        // registered definitions/grants travel alongside it for new processes.
        // A package out of service can still be in the plan until its queued
        // step runs: it gets empty rows, so that a renderer started now does not
        // use its plan-time grants (H3). Empty rows also keep the size small (G7).
        var json=JsonSerializer.Serialize(new {kind="fluent-extension-state-v1",plan=creationPlan.Json,
            optionalHosts=enabled.Select(value=>new {id=value.Id,hosts=manager.IsOutOfService(value.Id)?[]:manager.GrantedOptionalHostPatterns(value)}).ToArray(),
            registeredScripts=enabled.Select(value=>manager.IsOutOfService(value.Id)?(object)new {id=value.Id,scripts=Array.Empty<object>()}:manager.BuildRegisteredScriptsUpdate(value.Id)).ToArray(),requestInterests=requestInterestsEnabled},initializationJson);
        if(json.Length>(64*1024*1024-1)/3)throw new InvalidDataException("Extension initialization snapshot exceeds its limit.");
        var data=String(json);try{Native.WKContextSetInitializationUserDataForInjectedBundle(context,data);}finally{WK.WKRelease(data);}
    }
    private void ScriptRegistrationsChanged(string id)
    {TryQueueCreationWork(()=>{if(manager.Installed.Any(value=>value.Id==id && value.Enabled))SendCommand("FluentExtensions.UpdateRegisteredScripts",manager.BuildRegisteredScriptsUpdate(id));});}
    // JSON/base64 preparation is performed on the fetch worker. Only this
    // bounded native IPC send runs on the UI thread; the adapter still checks
    // the exact current Document and native authority stamp at delivery.
    internal void SendBackgroundFetchEvent(string json)
    {
        if(!dispatcher.HasThreadAccess)throw new InvalidOperationException("Fetch delivery requires the UI dispatcher.");
        if(disposed || !CreationWorkIsCurrent)return;
        if(Encoding.UTF8.GetByteCount(json)>2*1024*1024)throw new InvalidDataException("Fetch envelope exceeds wire quota.");
        using var parsed=JsonDocument.Parse(json);SendTargetedEvent(parsed.RootElement);
    }
    internal void SendBrowserDataToPage(IntPtr page,string message,byte[] data)
    {
        if(!dispatcher.HasThreadAccess)throw new InvalidOperationException("Browser commands require the native UI dispatcher.");
        ObjectDisposedException.ThrowIf(disposed,this);
        if(page==IntPtr.Zero || (message!="FluentBrowser.AutofillFill" && message!="FluentBrowser.FormValueFill") || data.Length>65536)throw new ArgumentException("Invalid browser data command.");
        var name=String(message);var body=Native.WKDataCreate(data,(nuint)data.Length);
        try{Native.WKPagePostMessageToInjectedBundle(page,name,body);}finally{WK.WKRelease(name);if(body!=IntPtr.Zero)WK.WKRelease(body);}
    }
    public void Dispose()
    {
        if(disposed)return;disposed=true;CreationState=NativeCreationState.Failed;CreationReady=null;CreationRecreationRequired=null;manager.Changed-=ConfigurationChanged;manager.ScriptRegistrationsChanged-=ScriptRegistrationsChanged;
        if(retirementBatch is {} abandoned){
            var outcome=new NativeCreationRetirementSettlement(abandoned.Id,abandoned.Lease,false,Abandoned:true);
            retirementBatch=null;LastCreationRetirementSettlement=outcome;NotifyRetirementSettled(outcome);
            Log.Write("Native retirement abandoned during terminal disposal; no acknowledgment claimed.");
        }
        CreationRetirementSettled=null;
        BrowserNotification=null;
        DisposeContentPageChannels();DisposeOwnedPageChannels();EventPages=null;OwnedPageIsolation=null;
        var empty=new BundleClient();Native.WKContextSetInjectedBundleClient(context,ref empty);
        GC.KeepAlive(received);GC.KeepAlive(receivedSync);
    }
    internal static IntPtr String(string text)=>WK.WKStringCreateWithUTF8CString(Encoding.UTF8.GetBytes(text+"\0"));
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void Received(IntPtr context,IntPtr name,IntPtr body,IntPtr info);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void ReceivedSync(IntPtr context,IntPtr name,IntPtr body,ref IntPtr result,IntPtr info);
    [StructLayout(LayoutKind.Sequential)] private struct BundleClient {internal int Version;internal IntPtr ClientInfo,DidReceive,DidReceiveSync;}
    private static class Native
    {
        [DllImport("WebKit2.dll",CallingConvention=CallingConvention.Cdecl)] internal static extern void WKContextConfigurationSetInjectedBundlePath(IntPtr configuration,IntPtr path);
        [DllImport("WebKit2.dll",CallingConvention=CallingConvention.Cdecl)] internal static extern void WKContextSetInitializationUserDataForInjectedBundle(IntPtr context,IntPtr data);
        [DllImport("WebKit2.dll",CallingConvention=CallingConvention.Cdecl)] internal static extern void WKContextPostMessageToInjectedBundle(IntPtr context,IntPtr name,IntPtr data);
        [DllImport("WebKit2.dll",CallingConvention=CallingConvention.Cdecl)] internal static extern void WKContextSetInjectedBundleClient(IntPtr context,ref BundleClient client);
        [DllImport("WebKit2.dll",CallingConvention=CallingConvention.Cdecl)] internal static extern void WKPagePostMessageToInjectedBundle(IntPtr page,IntPtr name,IntPtr data);
        [DllImport("WebKit2.dll",CallingConvention=CallingConvention.Cdecl)] internal static extern IntPtr WKDataCreate(byte[] bytes,nuint length);
    }
}
