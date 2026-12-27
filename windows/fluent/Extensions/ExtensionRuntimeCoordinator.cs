using System.Text.Json;
using System.Diagnostics;
using Microsoft.UI.Dispatching;

namespace SakerBrowser.Extensions;

// UI-thread state, with no WebKit re-entry inside synchronous bundle IPC.
// Replies/events are always queued until the native request has returned its
// pending token. Endpoint authority includes the native document generation.
internal sealed partial class ExtensionRuntimeCoordinator : IDisposable
{
    private sealed record Endpoint(string Id,string PageId,string FrameId,string DocumentId,string Url,string Role,string Epoch,int TabId=-1,int WindowId=-1,int BrowserFrameId=-1,string AccessKind="",string GrantId="",string NavigationId="",string EffectiveUrl="",string RegistrationId="",bool RegisteredBound=false,NativeCreationIdentity? NativeCreation=null)
    {
        // The web process's own frame number. Only commands sent back to the
        // adapter use it; BrowserFrameId is the browser's number for the frame.
        internal int RendererFrameId {get;init;}=-1;
        internal object Target=>new {id=Id,pageId=PageId,frameId=FrameId,documentId=DocumentId};
        // A fragment/history change updates metadata, not endpoint authority.
        public bool Equals(Endpoint? other)=>other!=null && Id==other.Id && PageId==other.PageId && FrameId==other.FrameId && DocumentId==other.DocumentId && Role==other.Role && Epoch==other.Epoch && TabId==other.TabId && WindowId==other.WindowId && BrowserFrameId==other.BrowserFrameId && NativeCreation?.AuthorityKey==other.NativeCreation?.AuthorityKey;
        public override int GetHashCode()=>HashCode.Combine(HashCode.Combine(Id,PageId,FrameId,DocumentId,Role,Epoch),TabId,WindowId,BrowserFrameId);
    }
    private sealed class Background(ExtensionResourceServer server,string epoch,bool persistent,InstalledExtension package)
    {
        internal readonly ExtensionResourceServer Server=server;
        internal readonly string Epoch=epoch;
        internal readonly bool Persistent=persistent;
        internal readonly InstalledExtension Package=package;
        internal readonly SemaphoreSlim FetchSlots=new(2,2);
        internal long LastActivity=Stopwatch.GetTimestamp();
        internal EngineTab? Tab;
        internal Endpoint? Endpoint;
        internal TaskCompletionSource<Endpoint> Ready=new(TaskCreationOptions.RunContinuationsAsynchronously);
        // The readiness that already ran out of time. Nobody waits for it again.
        internal Task<Endpoint>? Overdue;
    }
    private enum PendingDiagnosticOperation { Other,RuntimeSendMessage }
    private enum PendingFailure { Failed,NoReceiver,BackgroundTimeout,RemoteError,Timeout,AccessDenied,Disposed,NotSupported,InvalidArguments,InvalidData,InvalidJson,InvalidFormat,InvalidState,NotFound,IO,Cancelled,MatchTimeout,Unconfigured }
    // Standard Firefox connection failure, not a fabricated receiver/reply.
    private const string RuntimeNoReceiverError="Could not establish connection. Receiving end does not exist.";
    private sealed record Pending(Endpoint Sender,long Expires)
    {
        internal PendingDiagnosticOperation DiagnosticOperation=PendingDiagnosticOperation.Other;
        // Set only through fixed operation switches/literals at real admission.
        // Re-filter at logging too; no unknown method can enter telemetry.
        internal string DiagnosticName="other";
        internal MessageRouteTrace? Route;
        internal ExtensionStartupGateDiagnostics.Trace? StartupGate;
        internal readonly HashSet<Endpoint> Receivers=[];
        internal readonly HashSet<Endpoint> Declined=[];
    }
    private sealed class Port(Endpoint sender,string name)
    {
        internal readonly Endpoint Sender=sender;
        internal readonly string Name=name;
        internal readonly HashSet<Endpoint> Receivers=[];
        internal readonly Queue<JsonElement> Buffered=[];
        internal int DiagnosticMessages;
    }
    private sealed record StorageChange(InstalledExtension Owner,JsonElement Changes,int Bytes,string Area="local",NativeCreationLease? Creation=null);
    private readonly WebKitHost host;
    private readonly ExtensionStartupGateDiagnostics startupGateDiagnostics=new(Log.Write);
    private readonly ExtensionManager manager;
    private readonly ExtensionHostBridge bridge;
    private readonly DispatcherQueue dispatcher;
    private readonly DispatcherQueueTimer expiry;
    private static readonly long IdleTicks=(long)(Stopwatch.Frequency*30.0);
    private long scheduledDeadline;
    private readonly Dictionary<string,Background> backgrounds=[];
    private readonly Dictionary<string,ExtensionResourceServer> resources=[];
    private readonly Dictionary<string,Endpoint> endpoints=[];
    private readonly Dictionary<string,Pending> pending=[];
    private readonly Dictionary<string,Port> ports=[];
    private readonly Dictionary<string,Queue<StorageChange>> storageEvents=[];
    private readonly HashSet<string> storageDraining=[];
    private int storageEventCount;
    private long storageEventBytes;
    private readonly Dictionary<string,int> pageDiagnosticCounts=[];
    private readonly ExtensionStartupProtection startupProtection;
    private sealed record SleepingStartupBackground(InstalledExtension Package,string Epoch);
    private readonly Dictionary<string,SleepingStartupBackground> startupSleepingBackgrounds=new(StringComparer.Ordinal);
    private readonly HashSet<string> startupRecoveryAttempted=new(StringComparer.Ordinal);
    internal bool StartupProtectionPending=>startupProtection.IsPending;
    private bool disposed;
    internal ExtensionRuntimeCoordinator(WebKitHost host,ExtensionManager manager,ExtensionHostBridge bridge)
    {
        this.host=host;this.manager=manager;this.bridge=bridge;
        dispatcher=DispatcherQueue.GetForCurrentThread()!;expiry=dispatcher.CreateTimer();expiry.IsRepeating=false;expiry.Tick+=(_,_)=>Expire();
        startupProtection=new(StartupProtectionChanged);
        startupContracts=new(StartupContractCurrent,AcquireStartupContract,action=>dispatcher.TryEnqueue(()=>action()),StartupContractChanged,Log.Write);
        manager.PackageMutating+=StartupPackageMutating;manager.OptionalPermissionsChanged+=StartupContractPermissionsChanged;
        // D108 fail closed: may fire on a worker or under the manager gate, so
        // only queue; the manager recomputes everything on the UI thread.
        manager.PackageIntegrityFailed+=PackageIntegrityFailed;manager.PrivateResourceFailed+=PrivateResourceFailed;
        // Persisted enable intent closes the cold-start gate before capability
        // projection or queued reconciliation can run an ordinary navigation.
        RefreshStartupProtection();
        bridge.Request=Dispatch;bridge.ScriptExecutionRequested=AuthorizeScriptExecution;bridge.Notification=Notification;bridge.EventPages=EventTargetPages;bridge.CreationReady+=CreationReady;bridge.CreationRetirementSettled+=OwnedTabRetirementSettled;bridge.CreationRecreationRequired+=RecreationRequired;UpdateRuntimeCapabilities();
        RefreshStartupProtection();
        manager.Changed+=Changed;manager.OptionalPermissionsChanged+=OptionalPermissionChange;manager.OptionalPermissionsChanged+=DownloadPermissionChange;Queue(Reconcile);
        host.SetExtensionResourceReview(ReviewPublicExtensionResource);
    }
    private void PackageIntegrityFailed(string id)=>dispatcher.TryEnqueue(()=>RetirePackage(id));
    // A background that cannot read its files never becomes ready. Pages must
    // not wait for it all session. Requests of its popup and options do not count.
    private void PrivateResourceFailed(InstalledExtension owner,IntPtr page,Exception error)=>dispatcher.TryEnqueue(()=>{
        if(disposed || !startupProtection.IsWaitingFor(owner) || !backgrounds.TryGetValue(owner.Id,out var background)
            || !ReferenceEquals(background.Package,owner) || background.Tab?.Page!=page)return;
        if(error is IOException or UnauthorizedAccessException)manager.MarkUnreadable(owner,error);else WatchMissingFile(owner);
    });
    // A background may look for a file that is optional, so a missing file does
    // not end the wait. If the wait is still there later, the window says why.
    private readonly HashSet<InstalledExtension> missingFileWatched=new(ReferenceEqualityComparer.Instance),missingFileShown=new(ReferenceEqualityComparer.Instance);
    private void WatchMissingFile(InstalledExtension owner)
    {
        if(!missingFileWatched.Add(owner))return;
        var timer=dispatcher.CreateTimer();timer.Interval=TimeSpan.FromSeconds(10);timer.IsRepeating=false;
        timer.Tick+=(_,_)=>{
            missingFileWatched.Remove(owner);if(disposed || !startupProtection.IsPendingFor(owner))return;
            Log.Write("Extension background asked for a missing file and pages still wait.");
            missingFileShown.Add(owner);host.RefreshWaitingTabs();
        };
        timer.Start();
    }
    internal string StartupWaitNotice=>missingFileShown.FirstOrDefault(startupProtection.IsPendingFor) is {} owner
        ?owner.Name+" could not load one of its files. If pages do not load, open Extensions and turn it off.":"";
    private bool runningPackageStopped;
    private void NotifyRunningPackageStopped()
    {
        if(!runningPackageStopped || bridge.CreationState!=NativeCreationState.RecreateRequired)return;
        runningPackageStopped=false;host.NotifyExtensionStopped();
    }
    private void RetirePackage(string id)
    {
        if(disposed)return;
        var ran=manager.IsRunning(id);
        try{manager.ApplyIntegrityFailure(id);}
        catch(Exception error){
            Log.Write("Extension package retirement: "+error.GetType().Name);
            // This coordinator may not have been notified, or only in part. The
            // hold comes first.
            foreach(var step in new Action[]{RefreshStartupProtection,Changed})
                try{step();}catch(Exception failure){Log.Write("Extension package retirement refresh: "+failure.GetType().Name);}
        }
        if(!ran || bridge.CreationState==NativeCreationState.Ready)return;
        // Until the changed plan is applied, intercepted requests of open pages
        // are refused. Navigations wait instead of failing; Reconcile releases them.
        if(bridge.RequestInterestsEnabled && manager.IsBlockerOutOfService(id))host.SetStartupProtectionPending(true);
        runningPackageStopped=true;NotifyRunningPackageStopped();
    }
    private void CreationReady()=>Queue(Reconcile);
    // The bridge publishes the next plan only after every creation page is
    // forgotten. Retired runtime pages already lost their native authority, so
    // close them now; the next Ready reconcile starts backgrounds again, as a
    // restart would. Queued so no page closes inside the bridge's settlement.
    private bool recreationPending;
    private void RecreationRequired()=>dispatcher.TryEnqueue(()=>{
        if(disposed || bridge.CreationState!=NativeCreationState.RecreateRequired)return;
        recreationPending=true;
        foreach(var pair in backgrounds.ToArray()){
            backgrounds.Remove(pair.Key);pair.Value.Ready.TrySetCanceled();
            foreach(var endpoint in endpoints.Values.Where(value=>value.Id==pair.Key && value.Role=="background").ToArray()){endpoints.Remove(endpoint.DocumentId);RemoveEndpoint(endpoint);}
            if(pair.Value.Tab!=null)host.CloseExtensionPage(pair.Value.Tab);
        }
        initializedBackgrounds.Clear();
        foreach(var popup in ownedPopups.Values.ToArray())ForceCloseOwnedPopup(popup);
        NotifyRunningPackageStopped();
    });
    private void RefreshStartupProtection()
    {
        var required=manager.StartupBlockingRequirements;
        startupProtection.Reconcile(required);
        if(!dispatcher.HasThreadAccess){dispatcher.TryEnqueue(()=>{if(!disposed)RefreshStartupProtection();});return;}
        foreach(var pair in startupSleepingBackgrounds.ToArray())if(!required.Any(owner=>owner.Id==pair.Key && ReferenceEquals(owner,pair.Value.Package)))startupSleepingBackgrounds.Remove(pair.Key);
    }
    private void StartupProtectionChanged()
    {
        // Closing is immediate. Opening/native calls must leave synchronous IPC
        // and must recompute the current state when the queued work executes.
        if(startupProtection.IsPending){bridge.CacheRequestInterestsForStartup(true);host.SetStartupProtectionPending(true);}
        Queue(()=>{
            PublishWebRequestInterests();host.SetStartupProtectionPending(startupProtection.IsPending);
            missingFileShown.RemoveWhere(owner=>!startupProtection.IsPendingFor(owner));UpdateRestartOffer();
        });
    }
    private void RetireStartupBackground(Endpoint endpoint)
    {
        if(endpoint.Role!="background")return;
        if(startupSleepingBackgrounds.TryGetValue(endpoint.Id,out var sleeping) && sleeping.Epoch==endpoint.Epoch)return;
        startupContracts.Retire(endpoint.Id,endpoint.Epoch);
        var owner=manager.StartupBlockingRequirements.FirstOrDefault(value=>value.Id==endpoint.Id);
        if(owner!=null && startupProtection.RetireBackground(owner,endpoint.Epoch))InvalidateWebRequests();
    }
    internal void ActionNavigating(int tabId)=>Queue(()=>ResetActionVisualsForNavigation(tabId));
    private void UpdateRuntimeCapabilities()
    {
        List<string> capabilities=["internationalization","contentScripts.register","permission:alarms","permission:unlimitedStorage","permission:nativeMessaging","manifest:web_accessible_resources","manifest:externally_connectable"];
        if(OperatingSystem.IsWindows() && bridge.SupportsAuthenticatedOwnedPages)capabilities.Add("permission:dns");
        if(bridge.SupportsAuthenticatedOwnedPages && host.PublicSuffix!=null)capabilities.Add("permission:publicSuffix");
        if(ExtensionIdleNative.Supported && bridge.SupportsAuthenticatedOwnedPages)capabilities.Add("permission:idle");
        if(ExtensionClipboardNative.Supported && bridge.SupportsAuthenticatedOwnedPages)capabilities.Add("permission:clipboardWrite");
        if(bridge.SupportsAuthenticatedOwnedPages)capabilities.Add("permission:management");
        if(bridge.SupportsAuthenticatedOwnedPages && notificationHost?.Available==true)capabilities.Add("permission:notifications");
        if(host.SupportsExtensionPrivacy)capabilities.Add("permission:privacy");
        if(bridge.SupportsAuthenticatedOwnedPages)capabilities.Add("background");
        if(bridge.SupportsAuthenticatedOwnedPages && host.SupportsExtensionBlobDownloads)capabilities.Add("permission:downloads");
        if(permissionReview!=null)capabilities.AddRange(["manifest:optional_permissions","manifest:optional_host_permissions"]);
        if(host.SupportsExtensionRequestInterception)capabilities.AddRange(["permission:webRequest","permission:webRequestBlocking"]);
        if(host.SupportsExtensionNetworkFiltering)capabilities.Add("permission:webRequestFilterResponse");
        if(host.SupportsExtensionDeclarativeHeaders && bridge.SupportsAuthenticatedOwnedPages)capabilities.AddRange(["permission:declarativeNetRequestWithHostAccess","manifest:declarative_net_request"]);
        if(browser!=null) {
            capabilities.AddRange(["permission:tabs","tabs.executeScript","permission:scripting","permission:webNavigation"]);
            if(host.SupportsNativeExtensionCreation)capabilities.Add("permission:activeTab");
            if(host.SupportsExtensionStyles)capabilities.AddRange(["tabs.insertCSS","tabs.removeCSS"]);
        }
        if(actionsAttached)capabilities.AddRange(["manifest:action","manifest:browser_action","options"]);
        if(commandsAttached && browser!=null)capabilities.Add("manifest:commands");
        if(themeHost!=null)capabilities.Add("permission:theme");
        if(browser!=null && host.SupportsExtensionContextMenus)capabilities.AddRange(["permission:contextMenus","permission:menus"]);
        if(host.SupportsNativeExtensionCreation)capabilities.AddRange(["nativeExtensionCreation","content_scripts.match_about_blank"]);
        manager.SetRuntimeCapabilities(capabilities.ToArray());
    }
    private bool TryQueueCreationWork(Action action,Action? rejected=null)=>bridge.TryQueueCreationWork(()=>{if(!disposed)action();},rejected);
    private void Queue(Action action)=>TryQueueCreationWork(action);
    private static string Text(JsonElement value,string name)=>value.TryGetProperty(name,out var property) && property.ValueKind==JsonValueKind.String && property.GetString() is {Length:>0 and <=8192} text ? text : "";
    private static JsonElement Value(JsonElement value,string name)=>value.ValueKind==JsonValueKind.Object && value.TryGetProperty(name,out var property)?property.Clone():JsonSerializer.SerializeToElement<object?>(null);
    // Renderer-supplied names are observations, not trusted exception types.
    // Revalidate every category at the persistent sink; never log its input.
    private static string PageErrorNameCategory(JsonElement args)=>Text(args,"category") switch {
        "error"=>"error",
        "eval-error"=>"eval-error",
        "range-error"=>"range-error",
        "reference-error"=>"reference-error",
        "syntax-error"=>"syntax-error",
        "type-error"=>"type-error",
        "uri-error"=>"uri-error",
        "aggregate-error"=>"aggregate-error",
        "compile-error"=>"compile-error",
        "link-error"=>"link-error",
        "wasm-runtime-error"=>"wasm-runtime-error",
        "security"=>"security",
        "version"=>"version",
        "quota"=>"quota",
        "data"=>"data",
        "constraint"=>"constraint",
        "transaction-inactive"=>"transaction-inactive",
        "invalid-state"=>"invalid-state",
        "not-supported"=>"not-supported",
        "abort"=>"abort",
        "not-allowed"=>"not-allowed",
        "not-found"=>"not-found",
        "operation"=>"operation",
        "data-clone"=>"data-clone",
        "network"=>"network",
        "timeout"=>"timeout",
        "unknown"=>"unknown",
        "read-only"=>"read-only",
        "invalid-access"=>"invalid-access",
        _=>"other"
    };
    // Numeric pairs are renderer observations. Persist neither partial nor
    // coerced locations; source identity and exception causality remain unknown.
    private static (uint Line,uint Column) PageErrorLocation(JsonElement args)
    {
        if(args.TryGetProperty("line",out var line) && line.ValueKind==JsonValueKind.Number && line.TryGetUInt32(out var lineNumber) && lineNumber is >=1 and <=1048576
            && args.TryGetProperty("column",out var column) && column.ValueKind==JsonValueKind.Number && column.TryGetUInt32(out var columnNumber) && columnNumber is >=1 and <=16777216)
            return (lineNumber,columnNumber);
        return (0,0);
    }
    private static string Token()=>Guid.NewGuid().ToString("N");
    // Tables shared by all extensions. Each caller's own share is checked before
    // the total, so one extension or one website cannot shut out the others.
    private const int MaximumPending=1024,PendingPerExtension=256,PendingPerTab=128,PendingPerDocument=64,PendingUntimed=32;
    private const int MaximumPorts=1024,PortsPerExtension=384,PortsPerTab=128;
    // Content documents stop below the total, which keeps room for extension pages.
    private const int MaximumEndpoints=4096,ContentEndpoints=3584,ContentEndpointsPerExtension=2048,ContentEndpointsPerTab=1024,ContentEndpointsPerExtensionTab=384;
    private const int FrameRequestsPerExtension=48;
    private const long StorageBytesPerExtension=8*1024*1024,SessionBytesPerExtension=32*1024*1024,MaximumStorageBytes=128*1024*1024;
    // untimed: the operation has no time limit, for example a question to the user.
    private void RequirePendingSpace(Endpoint sender,bool untimed=false)
    {
        int own=0,tab=0,document=0,waiting=0;
        foreach(var value in pending.Values){
            if(value.Sender.Id!=sender.Id)continue;own++;
            if(value.Expires==long.MaxValue)waiting++;
            if(value.Sender.Role=="content" && value.Sender.TabId==sender.TabId)tab++;
            if(value.Sender.DocumentId==sender.DocumentId)document++;
        }
        if(own>=PendingPerExtension || untimed && waiting>=PendingUntimed || sender.Role=="content" && (tab>=PendingPerTab || document>=PendingPerDocument))throw new InvalidOperationException("This extension has too many pending operations.");
        if(pending.Count>=MaximumPending)throw new InvalidOperationException("Too many pending extension operations.");
    }
    private void RequirePortSpace(Endpoint sender)
    {
        if(ports.Values.Count(value=>value.Sender.Id==sender.Id)>=PortsPerExtension
            || sender.Role=="content" && ports.Values.Count(value=>value.Sender.Id==sender.Id && value.Sender.Role=="content" && value.Sender.TabId==sender.TabId)>=PortsPerTab)throw new InvalidOperationException("This extension has too many open ports.");
        if(ports.Count>=MaximumPorts)throw new InvalidOperationException("Too many extension ports.");
    }
    private void RequireEndpointSpace(Endpoint endpoint)
    {
        if(endpoint.Role=="content"){
            // A web process that ended while its page moved to another one reports
            // nothing. Its documents make room; one that is restored later asks again.
            if(endpoints.Values.Count(value=>value.Role=="content" && value.TabId==endpoint.TabId && value.Id==endpoint.Id)>=ContentEndpointsPerExtensionTab || endpoints.Values.Count(value=>value.Role=="content" && value.TabId==endpoint.TabId)>=ContentEndpointsPerTab){
                var old=endpoints.Values.Where(value=>value.Role=="content" && value.TabId==endpoint.TabId && !bridge.IsContentProcessCurrent(value.DocumentId)).ToArray();
                foreach(var value in old)endpoints.Remove(value.DocumentId);
                // Not here: this runs inside a synchronous native request.
                if(old.Length!=0)dispatcher.TryEnqueue(()=>{if(!disposed)foreach(var value in old)if(!endpoints.ContainsKey(value.DocumentId))RemoveEndpoint(value);});
            }
            int all=0,own=0,tab=0,ownTab=0;
            foreach(var value in endpoints.Values){
                if(value.Role!="content")continue;all++;
                if(value.Id==endpoint.Id)own++;
                if(value.TabId==endpoint.TabId){tab++;if(value.Id==endpoint.Id)ownTab++;}
            }
            if(ownTab>=ContentEndpointsPerExtensionTab || tab>=ContentEndpointsPerTab)throw new InvalidOperationException("This tab has too many extension documents.");
            if(own>=ContentEndpointsPerExtension || all>=ContentEndpoints)throw new InvalidOperationException("Too many extension documents.");
        }
        if(endpoints.Count>=MaximumEndpoints)throw new InvalidOperationException("Too many extension documents.");
    }
    // bytes: the exact size when it is known before the write (session storage).
    // Otherwise one more change may cross the limit; each store has its own cap.
    private void RequireStorageEventSpace(string id,long bytes=0)
    {
        var count=0;long own=0;
        if(storageEvents.TryGetValue(id,out var queue)){count=queue.Count;foreach(var value in queue)own+=value.Bytes;}
        if(count>=64 || (bytes==0?own>=StorageBytesPerExtension:own+bytes>SessionBytesPerExtension))throw new InvalidOperationException("This extension has too many storage events waiting; data was not changed.");
        if(storageEventCount>=1024 || storageEventBytes+bytes>MaximumStorageBytes)throw new InvalidOperationException("The extension storage event queue is full; data was not changed.");
    }
    // Starts a background for an event it only observes. The task never fails, and
    // one that did not become ready in time does not hold up later events.
    private Task PassiveBackground(string id,int seconds)
    {
        Background background;try{background=EnsureBackground(id);}catch(Exception error){Log.Write("Extension event background unavailable: "+error.GetType().Name);return Task.CompletedTask;}
        var ready=background.Ready.Task;if(ready.IsCompleted || ReferenceEquals(background.Overdue,ready))return Task.CompletedTask;
        return Wait();
        async Task Wait()
        {
            try{await ready.WaitAsync(TimeSpan.FromSeconds(seconds)).ConfigureAwait(false);}
            catch(TimeoutException){background.Overdue=ready;Log.Write("Extension event background did not become ready.");}
            catch{/* The background was retired. */}
        }
    }
    // The browser's own number for a frame, the same one webRequest and
    // webNavigation use. Web processes count frames separately, so their numbers
    // can be equal for frames of different websites.
    private int PublicFrameId(EngineTab tab,string nativeFrameId,bool main)=>host.NetworkFrameId(tab,nativeFrameId,main);
    // A script result with the browser's frame number in place of the adapter's.
    private static JsonElement WithFrameId(JsonElement result,int frame)
    {
        var fields=result.EnumerateObject().ToDictionary(value=>value.Name,value=>value.Value,StringComparer.Ordinal);
        fields["browserFrameId"]=JsonSerializer.SerializeToElement(frame);return JsonSerializer.SerializeToElement(fields);
    }
    // Back to the adapter's number, for commands that select a frame.
    private int RendererFrameId(EngineTab tab,int frame)=>frame==0?0:endpoints.Values.FirstOrDefault(value=>value.Role=="content" && value.TabId==tab.ExtensionTabId && value.BrowserFrameId==frame)?.RendererFrameId??frame;
    private Endpoint Authorize(JsonElement request)
    {
        var native=bridge.ValidateCreationRequest(request);
        var endpoint=new Endpoint(Text(request,"id"),Text(request,"pageId"),Text(request,"frameId"),Text(request,"documentId"),Text(request,"url"),Text(request,"role"),Text(request,"epoch"),Integer(request,"tabId",-1),Integer(request,"windowId",-1),Integer(request,"browserFrameId",-1),Text(request,"accessKind"),Text(request,"grantId"),Text(request,"navigationId"),native.EffectiveUrl,Text(request,"registrationId"),NativeCreation:native);
        if(endpoints.TryGetValue(endpoint.DocumentId,out var oldNative) && oldNative.NativeCreation?.AuthorityKey!=native.AuthorityKey)throw new UnauthorizedAccessException("A native Document generation changed under an existing endpoint.");
        if(endpoint.Id=="" || endpoint.PageId=="" || endpoint.FrameId=="" || endpoint.DocumentId=="")throw new UnauthorizedAccessException();
        var trusted=endpoint.Role=="background" && backgrounds.TryGetValue(endpoint.Id,out var background) && background.Epoch==endpoint.Epoch && endpoint.Url.StartsWith(background.Server.BaseUrl,StringComparison.Ordinal) || endpoint.Role is "popup" or "options" && TrustedUi(endpoint);
        if(endpoint.Role!="content" && !trusted)throw new UnauthorizedAccessException();
        var dynamic=endpoint.Role=="content" && endpoint.AccessKind=="dynamic";
        if(dynamic)AuthorizeInjection(endpoint);
        if(endpoint.Role=="content") {
            // The bridge proved the native frame and its main-frame state. The
            // number in the request is only the web process's own count.
            var main=endpoint.BrowserFrameId==0;var number=PublicFrameId(host.ExtensionRequestTarget(endpoint.TabId),native.TargetFrameId,main);
            if(main?number!=0:number<=0)throw new UnauthorizedAccessException("The native frame identity differs.");
            endpoint=endpoint with {RendererFrameId=endpoint.BrowserFrameId,BrowserFrameId=number};
        }
        if(endpoint.Role=="content" && endpoint.RegistrationId!="" && endpoint.NavigationId!="" && endpoint.EffectiveUrl!="") {
            // Unregister stops future injection; it does not revoke a live
            // initialized context. Only an active native registration can bind
            // the first request. Later requests must retain the exact native
            // page/frame/document/navigation identity and current host grant.
            var retained=endpoints.TryGetValue(endpoint.DocumentId,out var prior) && prior==endpoint && prior.RegisteredBound && prior.RegistrationId==endpoint.RegistrationId && prior.NavigationId==endpoint.NavigationId;
            var first=manager.IsRegisteredContent(endpoint.Id,endpoint.RegistrationId,endpoint.EffectiveUrl);
            endpoint=endpoint with {RegisteredBound=(retained || first) && manager.HasHostPermission(endpoint.Id,endpoint.EffectiveUrl)};
        }
        if(endpoint.AccessKind=="registered" && !endpoint.RegisteredBound)throw new UnauthorizedAccessException("The native registered content document is not authorized.");
        manager.Dispatch(endpoint.Id,endpoint.Url,"runtime.id",JsonSerializer.SerializeToElement<object?>(null),trusted,dynamic,dynamic || endpoint.RegisteredBound || native.Inherited?endpoint.EffectiveUrl:null,endpoint.RegisteredBound,native.Inherited,endpoint.TabId);
        if(!endpoints.ContainsKey(endpoint.DocumentId))RequireEndpointSpace(endpoint);
        if(endpoint.Role=="content")bridge.BindContentDocument(endpoint.DocumentId,endpoint.Id);
        endpoints[endpoint.DocumentId]=endpoint;return endpoint;
    }
    private object? Local(Endpoint sender,string method,JsonElement args)
    {
        using var parsed=JsonDocument.Parse(manager.Dispatch(sender.Id,sender.Url,method,args,sender.Role!="content",sender.AccessKind=="dynamic",sender.AccessKind=="dynamic" || sender.RegisteredBound || sender.NativeCreation?.Inherited==true?sender.EffectiveUrl:null,sender.RegisteredBound,sender.NativeCreation?.Inherited==true,sender.TabId));return parsed.RootElement.Clone();
    }
    // Fixed metadata labels only: NEVER return an unknown guest method or
    // exception message/type name. This is diagnostics, not API admission.
    private static string StartupDiagnosticOperation(string method)=>method switch {
        "action.clicked"=>"action.clicked",
        "action.get"=>"action.get",
        "action.getUserSettings"=>"action.getUserSettings",
        "action.listen"=>"action.listen",
        "action.openPopup"=>"action.openPopup",
        "action.set"=>"action.set",
        "action.setIcon"=>"action.setIcon",
        "alarms.alarm"=>"alarms.alarm",
        "alarms.clear"=>"alarms.clear",
        "alarms.clearAll"=>"alarms.clearAll",
        "alarms.create"=>"alarms.create",
        "alarms.get"=>"alarms.get",
        "alarms.getAll"=>"alarms.getAll",
        "alarms.listen"=>"alarms.listen",
        "backgroundFetch.abort"=>"backgroundFetch.abort",
        "backgroundFetch.start"=>"backgroundFetch.start",
        "backgroundXhr.abort"=>"backgroundXhr.abort",
        "backgroundXhr.ack"=>"backgroundXhr.ack",
        "backgroundXhr.start"=>"backgroundXhr.start",
        "clipboard.writeText"=>"clipboard.writeText",
        "commands.command"=>"commands.command",
        "commands.getAll"=>"commands.getAll",
        "commands.listen"=>"commands.listen",
        "commands.reset"=>"commands.reset",
        "commands.update"=>"commands.update",
        "contentScripts.register"=>"contentScripts.register",
        "contentScripts.unregister"=>"contentScripts.unregister",
        "contextMenus.allocateId"=>"contextMenus.allocateId",
        "contextMenus.create"=>"contextMenus.create",
        "contextMenus.listen"=>"contextMenus.listen",
        "contextMenus.remove"=>"contextMenus.remove",
        "contextMenus.removeAll"=>"contextMenus.removeAll",
        "contextMenus.update"=>"contextMenus.update",
        "declarativeNetRequest.getEnabledRulesets"=>"declarativeNetRequest.getEnabledRulesets",
        "declarativeNetRequest.getSessionRules"=>"declarativeNetRequest.getSessionRules",
        "declarativeNetRequest.updateSessionRules"=>"declarativeNetRequest.updateSessionRules",
        "dns.resolve"=>"dns.resolve",
        "publicSuffix.available"=>"publicSuffix.available",
        "publicSuffix.getDomain"=>"publicSuffix.getDomain",
        "publicSuffix.getKnownSuffix"=>"publicSuffix.getKnownSuffix",
        "publicSuffix.isKnownSuffix"=>"publicSuffix.isKnownSuffix",
        "downloads.abort"=>"downloads.abort",
        "downloads.arm"=>"downloads.arm",
        "downloads.begin"=>"downloads.begin",
        "downloads.cancel"=>"downloads.cancel",
        "downloads.changed"=>"downloads.changed",
        "downloads.chunk"=>"downloads.chunk",
        "downloads.finish"=>"downloads.finish",
        "downloads.listen"=>"downloads.listen",
        "extension.getViewsInventory"=>"extension.getViewsInventory",
        "extension.isAllowedFileSchemeAccess"=>"extension.isAllowedFileSchemeAccess",
        "extension.registerView"=>"extension.registerView",
        "idle.changed"=>"idle.changed",
        "idle.listen"=>"idle.listen",
        "idle.queryState"=>"idle.queryState",
        "idle.setDetectionInterval"=>"idle.setDetectionInterval",
        "management.getAll"=>"management.getAll",
        "management.getSelf"=>"management.getSelf",
        "management.setEnabled"=>"management.setEnabled",
        "menus.allocateId"=>"menus.allocateId",
        "menus.clicked"=>"menus.clicked",
        "menus.create"=>"menus.create",
        "menus.listen"=>"menus.listen",
        "menus.remove"=>"menus.remove",
        "menus.removeAll"=>"menus.removeAll",
        "menus.update"=>"menus.update",
        "nativeMessaging.ack"=>"nativeMessaging.ack",
        "nativeMessaging.connect"=>"nativeMessaging.connect",
        "nativeMessaging.disconnect"=>"nativeMessaging.disconnect",
        "nativeMessaging.postMessage"=>"nativeMessaging.postMessage",
        "nativeMessaging.send"=>"nativeMessaging.send",
        "notifications.clear"=>"notifications.clear",
        "notifications.create"=>"notifications.create",
        "notifications.event"=>"notifications.event",
        "notifications.getAll"=>"notifications.getAll",
        "notifications.listen"=>"notifications.listen",
        "notifications.update"=>"notifications.update",
        "permissions.contains"=>"permissions.contains",
        "permissions.event"=>"permissions.event",
        "permissions.getAll"=>"permissions.getAll",
        "permissions.listen"=>"permissions.listen",
        "permissions.remove"=>"permissions.remove",
        "permissions.request"=>"permissions.request",
        "privacy.changed"=>"privacy.changed",
        "privacy.clear"=>"privacy.clear",
        "privacy.get"=>"privacy.get",
        "privacy.listen"=>"privacy.listen",
        "privacy.set"=>"privacy.set",
        "responseFilter.abort"=>"responseFilter.abort",
        "responseFilter.ack"=>"responseFilter.ack",
        "responseFilter.close"=>"responseFilter.close",
        "responseFilter.create"=>"responseFilter.create",
        "responseFilter.disconnect"=>"responseFilter.disconnect",
        "responseFilter.event"=>"responseFilter.event",
        "responseFilter.resume"=>"responseFilter.resume",
        "responseFilter.status"=>"responseFilter.status",
        "responseFilter.suspend"=>"responseFilter.suspend",
        "responseFilter.write"=>"responseFilter.write",
        "runtime.connect"=>"runtime.connect",
        "runtime.contentReady"=>"runtime.contentReady",
        "runtime.contextInfo"=>"runtime.contextInfo",
        "runtime.disconnect"=>"runtime.disconnect",
        "runtime.getBrowserInfo"=>"runtime.getBrowserInfo",
        "runtime.getManifest"=>"runtime.getManifest",
        "runtime.getPlatformInfo"=>"runtime.getPlatformInfo",
        "runtime.getURL"=>"runtime.getURL",
        "runtime.id"=>"runtime.id",
        "runtime.lifecycle"=>"runtime.lifecycle",
        "runtime.listenExternal"=>"runtime.listenExternal",
        "runtime.listenLifecycle"=>"runtime.listenLifecycle",
        "runtime.message"=>"runtime.message",
        "runtime.openOptionsPage"=>"runtime.openOptionsPage",
        "runtime.portCancel"=>"runtime.portCancel",
        "runtime.portCommit"=>"runtime.portCommit",
        "runtime.portConnectAck"=>"runtime.portConnectAck",
        "runtime.portDeliveryAck"=>"runtime.portDeliveryAck",
        "runtime.portReserve"=>"runtime.portReserve",
        "runtime.postMessage"=>"runtime.postMessage",
        "runtime.ready"=>"runtime.ready",
        "runtime.registrationReady"=>"runtime.registrationReady",
        "runtime.reply"=>"runtime.reply",
        "runtime.reportPageError"=>"runtime.reportPageError",
        "runtime.respond"=>"runtime.respond",
        "runtime.sendMessage"=>"runtime.sendMessage",
        "runtime.setUninstallURL"=>"runtime.setUninstallURL",
        "runtime.suspendHandled"=>"runtime.suspendHandled",
        "scripting.executeScript"=>"scripting.executeScript",
        "scripting.getRegisteredContentScripts"=>"scripting.getRegisteredContentScripts",
        "scripting.insertCSS"=>"scripting.insertCSS",
        "scripting.registerContentScripts"=>"scripting.registerContentScripts",
        "scripting.removeCSS"=>"scripting.removeCSS",
        "scripting.unregisterContentScripts"=>"scripting.unregisterContentScripts",
        "scripting.updateContentScripts"=>"scripting.updateContentScripts",
        "storage.changed"=>"storage.changed",
        "storage.local.clear"=>"storage.local.clear",
        "storage.local.get"=>"storage.local.get",
        "storage.local.getBytesInUse"=>"storage.local.getBytesInUse",
        "storage.local.remove"=>"storage.local.remove",
        "storage.local.set"=>"storage.local.set",
        "storage.managed.clear"=>"storage.managed.clear",
        "storage.managed.get"=>"storage.managed.get",
        "storage.managed.getBytesInUse"=>"storage.managed.getBytesInUse",
        "storage.managed.remove"=>"storage.managed.remove",
        "storage.managed.set"=>"storage.managed.set",
        "storage.session.clear"=>"storage.session.clear",
        "storage.session.get"=>"storage.session.get",
        "storage.session.getBytesInUse"=>"storage.session.getBytesInUse",
        "storage.session.remove"=>"storage.session.remove",
        "storage.session.set"=>"storage.session.set",
        "storage.sessionChangedChunk"=>"storage.sessionChangedChunk",
        "storage.sync.clear"=>"storage.sync.clear",
        "storage.sync.get"=>"storage.sync.get",
        "storage.sync.getBytesInUse"=>"storage.sync.getBytesInUse",
        "storage.sync.getKeys"=>"storage.sync.getKeys",
        "storage.sync.remove"=>"storage.sync.remove",
        "storage.sync.set"=>"storage.sync.set",
        "tabs.connect"=>"tabs.connect",
        "tabs.create"=>"tabs.create",
        "tabs.event"=>"tabs.event",
        "tabs.executeScript"=>"tabs.executeScript",
        "tabs.get"=>"tabs.get",
        "tabs.getCurrent"=>"tabs.getCurrent",
        "tabs.insertCSS"=>"tabs.insertCSS",
        "tabs.listen"=>"tabs.listen",
        "tabs.move"=>"tabs.move",
        "tabs.query"=>"tabs.query",
        "tabs.reload"=>"tabs.reload",
        "tabs.remove"=>"tabs.remove",
        "tabs.removeCSS"=>"tabs.removeCSS",
        "tabs.sendMessage"=>"tabs.sendMessage",
        "tabs.update"=>"tabs.update",
        "theme.getCurrent"=>"theme.getCurrent",
        "theme.listen"=>"theme.listen",
        "theme.reset"=>"theme.reset",
        "theme.update"=>"theme.update",
        "theme.updated"=>"theme.updated",
        "webNavigation.capabilities"=>"webNavigation.capabilities",
        "webNavigation.event"=>"webNavigation.event",
        "webNavigation.getAllFrames"=>"webNavigation.getAllFrames",
        "webNavigation.getFrame"=>"webNavigation.getFrame",
        "webNavigation.has"=>"webNavigation.has",
        "webNavigation.listen"=>"webNavigation.listen",
        "webNavigation.unlisten"=>"webNavigation.unlisten",
        "webRequest.beforeRequest"=>"webRequest.beforeRequest",
        "webRequest.capabilities"=>"webRequest.capabilities",
        "webRequest.event"=>"webRequest.event",
        "webRequest.handlerBehaviorChanged"=>"webRequest.handlerBehaviorChanged",
        "webRequest.has"=>"webRequest.has",
        "webRequest.listen"=>"webRequest.listen",
        "webRequest.reply"=>"webRequest.reply",
        "webRequest.unlisten"=>"webRequest.unlisten",
        "windows.create"=>"windows.create",
        "windows.event"=>"windows.event",
        "windows.focusChanged"=>"windows.focusChanged",
        "windows.get"=>"windows.get",
        "windows.getAll"=>"windows.getAll",
        "windows.getCurrent"=>"windows.getCurrent",
        "windows.getLastFocused"=>"windows.getLastFocused",
        "windows.listen"=>"windows.listen",
        "windows.listenFocus"=>"windows.listenFocus",
        "windows.onCreated"=>"windows.onCreated",
        "windows.onRemoved"=>"windows.onRemoved",
        "windows.update"=>"windows.update",
        "action.getTitle"=>"action.getTitle",
        "action.setTitle"=>"action.setTitle",
        "action.getPopup"=>"action.getPopup",
        "action.setPopup"=>"action.setPopup",
        "action.getBadgeText"=>"action.getBadgeText",
        "action.setBadgeText"=>"action.setBadgeText",
        "action.getBadgeBackgroundColor"=>"action.getBadgeBackgroundColor",
        "action.setBadgeBackgroundColor"=>"action.setBadgeBackgroundColor",
        "action.getBadgeTextColor"=>"action.getBadgeTextColor",
        "action.setBadgeTextColor"=>"action.setBadgeTextColor",
        _=>"other"
    };
    private static PendingFailure PendingFailureForException(Exception error)=>error switch {
        UnauthorizedAccessException=>PendingFailure.AccessDenied,
        ObjectDisposedException=>PendingFailure.Disposed,
        NotSupportedException=>PendingFailure.NotSupported,
        ArgumentException=>PendingFailure.InvalidArguments,
        InvalidDataException=>PendingFailure.InvalidData,
        JsonException=>PendingFailure.InvalidJson,
        KeyNotFoundException or FileNotFoundException or DirectoryNotFoundException=>PendingFailure.NotFound,
        FormatException=>PendingFailure.InvalidFormat,
        System.Text.RegularExpressions.RegexMatchTimeoutException=>PendingFailure.MatchTimeout,
        TimeoutException=>PendingFailure.Timeout,
        OperationCanceledException=>PendingFailure.Cancelled,
        InvalidOperationException=>PendingFailure.InvalidState,
        IOException=>PendingFailure.IO,
        _=>PendingFailure.Failed
    };
    private static string StartupDiagnosticCategory(Exception error)=>error switch {
        UnauthorizedAccessException=>"access-denied",
        ObjectDisposedException=>"disposed",
        NotSupportedException=>"not-supported",
        ArgumentException=>"invalid-arguments",
        InvalidDataException=>"invalid-data",
        JsonException=>"invalid-json",
        KeyNotFoundException=>"not-found",
        FormatException=>"invalid-format",
        System.Text.RegularExpressions.RegexMatchTimeoutException=>"match-timeout",
        TimeoutException=>"timeout",
        OperationCanceledException=>"cancelled",
        InvalidOperationException=>"invalid-state",
        IOException=>"io",
        _=>"other"
    };
    private object? Dispatch(JsonElement request)
    {
        ObjectDisposedException.ThrowIf(disposed,this);Endpoint sender;
        try{sender=Authorize(request);}catch{RouteInvalidSender(request);throw;}
        var method=Text(request,"method");var args=request.GetProperty("args");
        object? result;
        try{result=DispatchAuthorized(sender,method,args,Boolean(request,"userGesture")==true);}
        catch(Exception error){Log.Write("Extension API rejected id="+sender.Id+" role="+sender.Role+" operation="+StartupDiagnosticOperation(method)+" category="+StartupDiagnosticCategory(error));throw;}
        // Only successful API activity extends the event page lifetime. This
        // schedules app-owned bookkeeping; no WebKit call occurs in sync IPC.
        // Cleanup APIs during onSuspend do not themselves cancel suspension.
        // Genuine incoming messages/browser work retain their normal Touch.
        if(method!="runtime.suspendHandled")Touch(sender.Id,parentApi:sender.Role=="background");Schedule();return result;
    }
    private object? DispatchAuthorized(Endpoint sender,string method,JsonElement args,bool userGesture=false)
    {
        if(method.StartsWith("downloads.",StringComparison.Ordinal))return DispatchDownloads(sender,method,args);
        if(method=="extension.getViewsInventory")return DispatchExtensionViews(sender,args);
        if(method.StartsWith("storage.session.",StringComparison.Ordinal) || method.StartsWith("storage.managed.",StringComparison.Ordinal))return DispatchMemoryStorage(sender,method,args);
        if(method.StartsWith("backgroundFetch.",StringComparison.Ordinal))return DispatchBackgroundFetch(sender,method,args);
        if(method.StartsWith("backgroundXhr.",StringComparison.Ordinal))return DispatchBackgroundXhr(sender,method,args);
        if(method.StartsWith("contentScripts.",StringComparison.Ordinal))return DispatchContentScripts(sender,method,args);
        if(method.StartsWith("tabs.",StringComparison.Ordinal))return DispatchTabs(sender,method,args);
        if(method=="windows.listenFocus")return ListenWindowFocus(sender,args);
        if(method.StartsWith("windows.",StringComparison.Ordinal))return DispatchWindows(sender,method,args);
        if(method.StartsWith("action.",StringComparison.Ordinal) || method=="runtime.openOptionsPage")return DispatchAction(sender,method,args);
        if(method.StartsWith("commands.",StringComparison.Ordinal))return DispatchCommands(sender,method,args);
        if(method.StartsWith("alarms.",StringComparison.Ordinal))return DispatchAlarms(sender,method,args);
        if(method.StartsWith("permissions.",StringComparison.Ordinal))return DispatchPermissions(sender,method,args,userGesture);
        if(method.StartsWith("scripting.",StringComparison.Ordinal))return DispatchScripting(sender,method,args);
        if(method.StartsWith("webRequest.",StringComparison.Ordinal))return DispatchWebRequest(sender,method,args);
        if(method.StartsWith("dns.",StringComparison.Ordinal))return DispatchDns(sender,method,args);
        if(method.StartsWith("publicSuffix.",StringComparison.Ordinal))return DispatchPublicSuffix(sender,method,args);
        if(method.StartsWith("idle.",StringComparison.Ordinal))return DispatchIdle(sender,method,args);
        if(method.StartsWith("clipboard.",StringComparison.Ordinal))return DispatchClipboard(sender,method,args);
        if(method.StartsWith("privacy.",StringComparison.Ordinal))return DispatchPrivacy(sender,method,args);
        if(method.StartsWith("management.",StringComparison.Ordinal))return DispatchManagement(sender,method,args,userGesture);
        if(method.StartsWith("notifications.",StringComparison.Ordinal))return DispatchNotifications(sender,method,args);
        if(method.StartsWith("declarativeNetRequest.",StringComparison.Ordinal))return DispatchDeclarativeNetRequest(sender,method,args);
        if(method.StartsWith("webNavigation.",StringComparison.Ordinal))return DispatchWebNavigation(sender,method,args);
        if(method.StartsWith("responseFilter.",StringComparison.Ordinal))return DispatchResponseFilter(sender,method,args);
        if(method.StartsWith("nativeMessaging.",StringComparison.Ordinal))return DispatchNativeMessaging(sender,method,args);
        if(method.StartsWith("theme.",StringComparison.Ordinal))return DispatchTheme(sender,method,args);
        if(method.StartsWith("contextMenus.",StringComparison.Ordinal) || method.StartsWith("menus.",StringComparison.Ordinal))return DispatchContextMenus(sender,method,args);
        if(method is "runtime.listenLifecycle" or "runtime.suspendHandled" or "runtime.setUninstallURL" or "extension.isAllowedFileSchemeAccess")return DispatchLifecycle(sender,method,args);
        if(method.StartsWith("storage.sync.",StringComparison.Ordinal)) {
            var storageOwner=EnabledExtension(sender.Id);
            var mutates=method is "storage.sync.set" or "storage.sync.remove" or "storage.sync.clear";
            // Queue admission precedes publication, just as for local. The
            // helper constructs its detached exact diff before atomic commit;
            // there is no post-commit reread that can miss or invent a change.
            if(mutates)RequireStorageEventSpace(sender.Id);
            var result=manager.DispatchSync(sender.Id,sender.Url,method,args,sender.Role!="content",sender.AccessKind=="dynamic",sender.AccessKind=="dynamic" || sender.RegisteredBound || sender.NativeCreation?.Inherited==true?sender.EffectiveUrl:null,sender.RegisteredBound,sender.NativeCreation?.Inherited==true,sender.TabId);
            if(result.Notify)QueueStorageChange(storageOwner,result.Changes,"sync");
            return result.Result;
        }
        if(method.StartsWith("storage.local.",StringComparison.Ordinal)) {
            var storageOwner=EnabledExtension(sender.Id);
            var mutates=method is "storage.local.set" or "storage.local.remove" or "storage.local.clear";
            // Refuse new mutations before committing data when their ordered
            // notification queue is already full. One extra bounded storage
            // diff can cross the byte watermark; the manager caps each store.
            if(mutates)RequireStorageEventSpace(sender.Id);
            if(!mutates)return Local(sender,method,args);
            // The manager detaches changes from the same authorized candidate
            // before committing it. Never reread a committed store to infer its
            // event, or turn a successful write into a later read failure.
            var result=manager.DispatchLocalMutation(sender.Id,sender.Url,method,args,sender.Role!="content",sender.AccessKind=="dynamic",sender.AccessKind=="dynamic" || sender.RegisteredBound || sender.NativeCreation?.Inherited==true?sender.EffectiveUrl:null,sender.RegisteredBound,sender.NativeCreation?.Inherited==true,sender.TabId);
            if(result.Notify)QueueStorageChange(storageOwner,result.Changes,"local");
            return result.Result;
        }
        switch(method) {
            case "runtime.reportPageError":{
                // Native-authenticated pages may report bounded categories only.
                // Do not persist vendor exception, console, path or arbitrary kind text.
                if(sender.Role=="content")throw new UnauthorizedAccessException();
                Keys(args,"kind","category","line","column");
                var count=pageDiagnosticCounts.GetValueOrDefault(sender.DocumentId);
                if(count>=12)return null;pageDiagnosticCounts[sender.DocumentId]=count+1;
                var kind=Text(args,"kind") switch {
                    "error"=>"script-error", "unhandledrejection"=>"unhandled-rejection",
                    "console.error"=>"console-error", "console.trace"=>"console-trace",
                    "downloads.changed"=>"download-listener", "idle.changed"=>"idle-listener",
                    "notification.onClicked" or "notification.onButtonClicked" or "notification.onClosed"=>"notification-listener",
                    "port.connect"=>"port-connect-listener", "port.connectAck"=>"port-connect-receipt",
                    "port.message"=>"port-message-listener", "port.deliveryAck"=>"port-delivery-receipt",
                    _=>"other-callback"
                };
                // Console/listener diagnostics keep their existing shape and do
                // not inspect console arguments or callback exception objects.
                var observation="";
                if(kind is "script-error" or "unhandled-rejection"){
                    var location=PageErrorLocation(args);
                    observation=" category="+PageErrorNameCategory(args)+" line="+location.Line.ToString(System.Globalization.CultureInfo.InvariantCulture)+" column="+location.Column.ToString(System.Globalization.CultureInfo.InvariantCulture);
                }
                Log.Write("Extension page error id="+sender.Id+" role="+sender.Role+" kind="+kind+observation);return null;
            }
            case "runtime.registrationReady":
                Keys(args,"registrationId");
                if(sender.Role!="content" || !sender.RegisteredBound || !manager.IsRegisteredContent(sender.Id,Text(args,"registrationId"),sender.EffectiveUrl))throw new UnauthorizedAccessException("The content script registration is no longer active.");
                return null;
            case "runtime.contextInfo":return new {role=sender.Role,tabId=sender.TabId,frameId=sender.BrowserFrameId,documentId=sender.DocumentId};
            case "runtime.contentReady":
                if(sender.Role!="content")throw new UnauthorizedAccessException();
                contentReady.Add(sender.DocumentId);SignalContentChanged();return null;
            case "runtime.id":case "runtime.getManifest":
            case "runtime.getBrowserInfo":case "runtime.getPlatformInfo":return Local(sender,method,args);
            case "runtime.getURL":{
                var path=Text(args,"path");
                if(sender.Role!="content" && Server(sender.Id).NativePrivateOrigin)return Server(sender.Id).ResourceUrl(path);
                if(sender.Role!="content" && path=="")return Server(sender.Id).OriginRootUrl;
                return host.SupportsNativeExtensionResources && (sender.Role=="content" || path is "/" or "./" || host.IsDeclaredPublicExtensionResource(sender.Id,path))
                    ?host.PublicExtensionResourceUrl(sender.Id,path):Server(sender.Id).ApiResourceUrl(path,sender.Role=="content"?sender.EffectiveUrl:null);
            }
            case "runtime.ready":
                Log.Write("Extension parser ready id="+sender.Id+" role="+sender.Role);
                if(sender.Role is "popup" or "options"){contentReady.Add(sender.DocumentId);SignalContentChanged();Queue(()=>LifecycleReady(sender.Id));return null;}
                if(sender.Role!="background" || !backgrounds.TryGetValue(sender.Id,out var ready))throw new UnauthorizedAccessException();
                ready.Endpoint=sender;startupContracts.Begin(ready.Package,ready.Epoch);startupProtection.BeginBackground(ready.Package,ready.Epoch);startupProtection.ParserReady(ready.Package,ready.Epoch);
                var completion=ready.Ready;Queue(()=>{if(endpoints.ContainsKey(sender.DocumentId) && backgrounds.TryGetValue(sender.Id,out var current) && ReferenceEquals(current,ready) && ReferenceEquals(current.Ready,completion)){Touch(sender.Id);WebRequestBackgroundReady(sender);WebNavigationBackgroundReady(sender);completion.TrySetResult(sender);LifecycleReady(sender.Id);Schedule();}});return null;
            case "runtime.sendMessage": {
                return DispatchRuntimeMessage(sender,args);
            }
            case "runtime.respond": {
                if(TryRespondEventFrameMessage(sender,args))return null;
                if(TryRespondFrameMessage(sender,args))return null;
                var id=Text(args,"requestId");
                if(!pending.TryGetValue(id,out var awaiting)){RouteUnmatchedCallback(sender);return null;} // A first response or timeout already settled this request.
                if(!awaiting.Receivers.Contains(sender)){Route(awaiting.Route,RouteEvent.CallbackRejected,RoutingRole(sender.Role));throw new UnauthorizedAccessException();}
                if(Boolean(args,"unhandled")==true){if(args.TryGetProperty("response",out _) || args.TryGetProperty("error",out _) || Boolean(args,"responseUndefined")==true){Route(awaiting.Route,RouteEvent.CallbackRejected,RoutingRole(sender.Role));throw new ArgumentException("Ambiguous message response.");}RouteCallback(awaiting,sender,true);Queue(()=>DeclineMessage(id,sender));return null;}
                var response=Value(args,"response");var error=Text(args,"error");var responseUndefined=Boolean(args,"responseUndefined")==true;RouteCallback(awaiting,sender,false);Queue(()=>Reply(id,response,error==""?null:error,responseUndefined,error==""?PendingFailure.Failed:PendingFailure.RemoteError,startupGateResponder:ExtensionStartupGateDiagnostics.Role(sender.Role)));return null;
            }
            case "runtime.portConnectAck":if(!TryFramePortAck(sender,args,true))throw new UnauthorizedAccessException("Unknown Port receipt.");return null;
            case "runtime.portDeliveryAck":if(!TryFramePortAck(sender,args,false))throw new UnauthorizedAccessException("Unknown Port receipt.");return null;
            case "runtime.portReserve":return ReserveFramePortPost(sender,args);
            case "runtime.portCommit":CommitFramePortPost(sender,args);return null;
            case "runtime.portCancel":CancelFramePortPost(sender,args);return null;
            case "runtime.connect": {
                if(TryFrameRuntimeConnect(sender,args,out var frameConnection))return frameConnection;
                return DispatchRuntimeConnect(sender,args);
            }
            case "runtime.listenExternal":return DispatchExternalListener(sender,args);
            case "runtime.postMessage": {
                if(TryFramePortPost(sender,args))return null;
                var id=Text(args,"portId");if(!ports.TryGetValue(id,out var port) || sender!=port.Sender && !port.Receivers.Contains(sender))throw new UnauthorizedAccessException();
                if(port.DiagnosticMessages++<6)Log.Write("Extension port message owner="+sender.Id+" from="+sender.Role+" receivers="+port.Receivers.Count+" sequence="+port.DiagnosticMessages);
                var message=Value(args,"message");
                if(port.DiagnosticMessages<=6 && message.ValueKind==JsonValueKind.Object){
                    var body=Value(message,"msg");
                    if(sender.Role=="content" && Text(body,"what")=="retrieveContentScriptParameters")Log.Write("Extension content parameters requested tab="+sender.TabId+" frame="+sender.BrowserFrameId);
                    if(sender.Role=="background" && body.ValueKind==JsonValueKind.Object && body.TryGetProperty("specificCosmeticFilters",out var cosmetic))Log.Write("Extension content parameters returned genericDisabled="+Boolean(body,"noGenericCosmeticFiltering")+" specificDisabled="+Boolean(body,"noSpecificCosmeticFiltering")+" cssBytes="+Text(cosmetic,"injectedCSS").Length);
                }
                if(port.Receivers.Count==0){if(port.Buffered.Count>=64)throw new InvalidOperationException("Port buffer is full.");port.Buffered.Enqueue(message);}
                else {var recipients=sender==port.Sender?port.Receivers.ToArray():[port.Sender];Queue(()=>{foreach(var receiver in recipients)bridge.SendEvent(new {target=receiver.Target,type="port.message",portId=id,message});});}
                return null;
            }
            case "runtime.disconnect": {
                if(TryFramePortDisconnect(sender,args))return null;
                var id=Text(args,"portId");if(ports.TryGetValue(id,out var port) && (sender==port.Sender || port.Receivers.Contains(sender)))Queue(()=>Disconnect(id,initiator:sender));return null;
            }
            default:throw new NotSupportedException("This extension API is not implemented.");
        }
    }
    private void CheckSameExtension(Endpoint sender,JsonElement args){var id=Text(args,"extensionId");if(id!="" && id!=sender.Id && id!=EnabledExtension(sender.Id).SourceId)throw new UnauthorizedAccessException("Cross-extension messaging is not available.");}
    private ExtensionResourceServer Server(string id)
    {
        if(resources.TryGetValue(id,out var server))return server;
        // A port is an origin in the shared website data store. Keep each
        // listener reserved for this browser lifetime, including revocation,
        // so the OS cannot recycle it for a different extension in this run.
        if(resources.Count>=64)throw new InvalidOperationException("This browser run has reserved its 64 extension origins; restart before loading another distinct extension.");
        var extension=manager.Installed.Single(value=>value.Id==id && value.Enabled && value.Unsupported.Length==0);
        server=new(manager,extension,host.SupportsNativeExtensionOrigins?host.PrivateExtensionOriginUrl(id):null);resources[id]=server;return server;
    }
    private Background EnsureBackground(string id)
    {
        if(backgrounds.TryGetValue(id,out var prior)){startupContracts.Begin(prior.Package,prior.Epoch);Touch(id);return prior;}
        var extension=manager.Installed.Single(value=>value.Id==id && value.Enabled && value.Unsupported.Length==0 && !manager.IsOutOfService(value.Id));
        if(extension.Background==null)throw new InvalidOperationException("No background receiver exists.");
        var background=new Background(Server(id),Token(),extension.Background.Persistent,extension);backgrounds[id]=background;
        startupSleepingBackgrounds.Remove(id);startupProtection.BeginBackground(extension,background.Epoch);startupContracts.Begin(extension,background.Epoch);
        try{background.Tab=host.CreateExtensionPage(id,background.Server.BackgroundUrl,background.Server.BaseUrl,background.Epoch);if(!background.Persistent)Log.Write("Extension event page woke id="+id);Schedule();}
        catch{backgrounds.Remove(id);startupContracts.Retire(id,background.Epoch);startupProtection.RetireBackground(extension,background.Epoch);Schedule();throw;}
        try{UpdateRestartOffer();}catch(Exception error){Log.Write("Extension restart offer: "+error.GetType().Name);}
        return background;
    }
    private async Task<Endpoint[]> RuntimeReceivers(Endpoint sender,bool allowEmpty=false)
    {
        if(sender.Role!="background" && EnabledExtension(sender.Id).Background!=null){var background=EnsureBackground(sender.Id);await background.Ready.Task.WaitAsync(TimeSpan.FromSeconds(15));}
        var receivers=endpoints.Values.Where(endpoint=>endpoint.Id==sender.Id && endpoint!=sender && (endpoint.Role=="background" && backgrounds.TryGetValue(endpoint.Id,out var background) && background.Endpoint==endpoint || endpoint.Role is "popup" or "options" && contentReady.Contains(endpoint.DocumentId))).ToArray();
        if(receivers.Length==0 && !allowEmpty)throw new InvalidOperationException("No extension page receiver exists.");return receivers;
    }
    private async void DeliverMessage(string id,JsonElement message)
    {
        if(!pending.TryGetValue(id,out var awaiting))return;
        try {
            Route(awaiting.Route,RouteEvent.Selecting);
            var external=externalMessages.TryGetValue(id,out var recipient);
            var receivers=external?await ExternalReceivers(awaiting.Sender,recipient!,"onMessageExternal"):await RuntimeReceivers(awaiting.Sender,true);
            if(disposed || !pending.ContainsKey(id) || !endpoints.ContainsKey(awaiting.Sender.DocumentId)){Route(awaiting.Route,RouteEvent.SenderGone,terminal:true);return;}
            foreach(var receiver in receivers)awaiting.Receivers.Add(receiver);
            RouteSelected(awaiting,receivers);
            // Frames are reserved now but sent last. A website controls them, so
            // they must not delay or replace the extension's own pages.
            var frames=external?[]:SelectLegacyFrameEvents(id,awaiting);
            if(receivers.Length==0 && frames.Length==0){
                // Only this native-selected empty recipient set is NoReceiver.
                // Keep the rejection, sender exclusion and all authority checks.
                Reply(id,null,RuntimeNoReceiverError,failure:PendingFailure.NoReceiver);return;
            }
            foreach(var receiver in receivers){Touch(receiver.Id);Route(awaiting.Route,RouteEvent.LegacyAttempt,RoutingRole(receiver.Role));bridge.SendEvent(new {target=receiver.Target,type="runtime.message",external,requestId=id,message,sender=MessageSender(awaiting.Sender,external,receiver.Id)});Route(awaiting.Route,RouteEvent.LegacySendReturnedUnobserved,RoutingRole(receiver.Role));}
            if(frames.Length!=0)DeliverLegacyFrameEvents(id,awaiting,frames,message);
            Schedule();
        }catch(Exception error){
            Route(awaiting.Route,RouteEvent.SelectionFailed);
            // A serialization/native-delivery/current-owner failure is not
            // evidence of an absent recipient. Never classify error text.
            if(!disposed)Reply(id,null,error is TimeoutException?"Extension background did not become ready.":"Extension message delivery failed.",failure:error is TimeoutException?PendingFailure.BackgroundTimeout:PendingFailure.Failed);
        }
    }
    private void DeclineMessage(string id,Endpoint receiver)
    {
        if(!pending.TryGetValue(id,out var awaiting) || !awaiting.Receivers.Contains(receiver))return;
        awaiting.Declined.Add(receiver);
        // Each extension document can decline independently. An unrelated
        // options/popup listener must not preempt a real background response.
        CompleteLegacyDeclines(id,awaiting);
    }
    private void Reply(string id,object? response,string? error,bool responseUndefined=false,PendingFailure failure=PendingFailure.Failed,ExtensionStartupGateDiagnostics.Responder startupGateResponder=ExtensionStartupGateDiagnostics.Responder.None)
    {
        // Callers are often the last catch of an async method, so nothing here may throw.
        if(!pending.Remove(id,out var awaiting))return;
        if(error is {Length:>1024})error=error[..1024];
        RouteReply(awaiting,response,error!=null,responseUndefined,failure);
        startupGateDiagnostics.Settle(awaiting.StartupGate,response,error!=null,responseUndefined,failure is PendingFailure.Timeout or PendingFailure.BackgroundTimeout?ExtensionStartupGateDiagnostics.Outcome.Timeout:failure==PendingFailure.NoReceiver?ExtensionStartupGateDiagnostics.Outcome.NoReceiver:ExtensionStartupGateDiagnostics.Outcome.TransportError,startupGateResponder);
        legacyEventRecipients.Remove(id);
        // Preserve the exact browser-facing error below; logging never reads its text.
        if(error!=null){
            var operation=awaiting.DiagnosticOperation switch{PendingDiagnosticOperation.RuntimeSendMessage=>"runtime.sendMessage",_=>StartupDiagnosticOperation(awaiting.DiagnosticName)};
            var category=failure switch{PendingFailure.NoReceiver=>"no-receiver",PendingFailure.BackgroundTimeout=>"background-timeout",PendingFailure.RemoteError=>"remote-error",PendingFailure.Timeout=>"timeout",PendingFailure.AccessDenied=>"access-denied",PendingFailure.Disposed=>"disposed",PendingFailure.NotSupported=>"not-supported",PendingFailure.InvalidArguments=>"invalid-arguments",PendingFailure.InvalidData=>"invalid-data",PendingFailure.InvalidJson=>"invalid-json",PendingFailure.InvalidFormat=>"invalid-format",PendingFailure.InvalidState=>"invalid-state",PendingFailure.NotFound=>"not-found",PendingFailure.IO=>"io",PendingFailure.Cancelled=>"cancelled",PendingFailure.MatchTimeout=>"match-timeout",PendingFailure.Unconfigured=>"unconfigured",_=>"failed"};
            Log.Write("Extension operation failed id="+awaiting.Sender.Id+" role="+awaiting.Sender.Role+" operation="+operation+" category="+category);
        }
        externalMessages.Remove(id);
        if(!bridge.IsCurrentNativeIdentity(awaiting.Sender.NativeCreation)){startupGateDiagnostics.Delivery(awaiting.StartupGate,ExtensionStartupGateDiagnostics.Outcome.DropRetired);Route(awaiting.Route,RouteEvent.ReplyDropRetired,terminal:true);return;}
        Touch(awaiting.Sender.Id,parentApi:awaiting.Sender.Role=="background");foreach(var receiver in awaiting.Receivers)Touch(receiver.Id);
        var startupGate=ExtensionStartupGateDiagnostics.WireTag(awaiting.StartupGate);
        object replyEnvelope=startupGate==null?new {target=awaiting.Sender.Target,type="runtime.reply",requestId=id,response,error,responseUndefined}:new {target=awaiting.Sender.Target,type="runtime.reply",requestId=id,response,error,responseUndefined,startupGate};
        try{bridge.SendEvent(replyEnvelope);}
        catch(Exception failed){
            startupGateDiagnostics.Delivery(awaiting.StartupGate,ExtensionStartupGateDiagnostics.Outcome.SendThrew);
            Log.Write("Extension reply not delivered: "+failed.GetType().Name);
            try{bridge.SendEvent(new {target=awaiting.Sender.Target,type="runtime.reply",requestId=id,response=(object?)null,error="The extension reply could not be delivered.",responseUndefined=false});}
            catch(Exception second){Log.Write("Extension reply failure not delivered: "+second.GetType().Name);}
            Schedule();return;
        }
        startupGateDiagnostics.Delivery(awaiting.StartupGate,ExtensionStartupGateDiagnostics.Outcome.SendReturnedUnobserved);Route(awaiting.Route,RouteEvent.ReplySendReturnedUnobserved,terminal:true);Schedule();
    }
    private async void ConnectPort(string id)
    {
        if(!ports.TryGetValue(id,out var port))return;
        try {
            var external=externalPortTargets.TryGetValue(id,out var recipient);
            var receivers=external?await ExternalReceivers(port.Sender,recipient!,"onConnectExternal"):portTargets.TryGetValue(id,out var target)?await ContentReceivers(port.Sender.Id,target):await RuntimeReceivers(port.Sender);
            if(disposed || !ports.ContainsKey(id) || !endpoints.ContainsKey(port.Sender.DocumentId))return;
            Log.Write("Extension port connected owner="+port.Sender.Id+" from="+port.Sender.Role+" receivers="+string.Join(',',receivers.Select(r=>r.Role)));
            foreach(var receiver in receivers){Touch(receiver.Id);port.Receivers.Add(receiver);bridge.SendEvent(new {target=receiver.Target,type="runtime.connect",external,portId=id,name=port.Name,sender=MessageSender(port.Sender,external,receiver.Id)});}
            while(port.Buffered.TryDequeue(out var message))foreach(var receiver in port.Receivers)bridge.SendEvent(new {target=receiver.Target,type="port.message",portId=id,message});
            Schedule();
        }catch{if(!disposed)Disconnect(id,"No extension port receiver is available.");}
    }
    private void Disconnect(string id,string? error=null,Endpoint? initiator=null)
    {
        if(!ports.Remove(id,out var port))return;
        portTargets.Remove(id);externalPortTargets.Remove(id);Touch(port.Sender.Id,parentApi:port.Sender==initiator && port.Sender.Role=="background");
        var targets=new List<object>();
        if(port.Sender!=initiator)targets.Add(port.Sender.Target);
        foreach(var receiver in port.Receivers){Touch(receiver.Id,parentApi:receiver==initiator && receiver.Role=="background");if(receiver!=initiator)targets.Add(receiver.Target);}
        // Revoke transport authority above immediately, but preserve event order:
        // an already-admitted post is queued, and a popup may close in the same
        // JS task. An inline disconnect otherwise overtakes that post and makes
        // the live background discard it. Only exact recipient notifications
        // join the existing FIFO; the closed sender acquires no new authority.
        var recipients=targets.ToArray();
        if(recipients.Length!=0)Queue(()=>{foreach(var target in recipients)bridge.SendEvent(new {target,type="port.disconnect",portId=id,error});});
        Schedule();
    }
    private void Notification(string name,JsonElement data)
    {
        if(name=="FluentExtensions.StartupClient"){
            // A renderer string cannot claim a popup role: the existing native
            // page callback supplies the current owned-page/document proof.
            var clientDocument=Text(data,"documentId");
            if(!bridge.IsOwnedEndpointNotification(clientDocument) || !endpoints.TryGetValue(clientDocument,out var popup)
                || popup.Role!="popup" || !bridge.IsCurrentNativeIdentity(popup.NativeCreation)
                || Text(data,"id")!=popup.Id || Text(data,"pageId")!=popup.PageId || Text(data,"frameId")!=popup.FrameId || Text(data,"epoch")!=popup.Epoch
                || !data.TryGetProperty("role",out var role) || role.ValueKind!=JsonValueKind.String || !role.ValueEquals("popup")
                || !data.TryGetProperty("method",out var method) || method.ValueKind!=JsonValueKind.String || !method.ValueEquals("runtime.startupClient"))return;
            if(data.TryGetProperty("args",out var args))startupGateDiagnostics.Client(popup.Role,true,args);
            return;
        }
        if(WebRequestNotification(name,data))return;
        if(BackgroundFetchNotification(name,data))return;
        if(ContextMenuNotification(name,data))return;
        if(InjectionNotification(name,data))return;
        if(name!="FluentExtensions.PageGone")return;var document=Text(data,"documentId");
        // Only the page that holds the document may end it. The context-wide
        // route does not say which web process sent a message.
        if(!endpoints.TryGetValue(document,out var source) || !(source.Role=="content"?bridge.IsContentEndpointNotification(document):bridge.IsOwnedEndpointNotification(document)))return;
        if(endpoints.Remove(document,out var endpoint)) {
            RemoveEndpoint(endpoint);
            if(endpoint.Role=="background" && backgrounds.TryGetValue(endpoint.Id,out var background) && background.Endpoint==endpoint) {
                background.Endpoint=null;background.Ready.TrySetCanceled();background.Ready=new(TaskCreationOptions.RunContinuationsAsynchronously);
            }
            Schedule();
        }
    }
    internal void PageChanged(EngineTab tab)
    {
        WebNavigationPageChanged(tab);
        WebRequestPageChanged(tab);
        if(!tab.RendererTerminated && tab.Error=="")return;
        if(tab.IsExtensionHost && tab.ExtensionPurpose==ExtensionPagePurpose.BrowserTab) {
            // Renderer/retired-configuration cleanup is not new creation work.
            // Always leave native callbacks before removing its owning surface.
            dispatcher.TryEnqueue(()=>{if(!disposed && OwnedTab(tab.ExtensionTabId) is {} owned)InvalidateOwnedBrowserTab(owned);});return;
        }
        Queue(()=>{
            var popup=PopupTab(tab.ExtensionTabId);if(popup!=null && tab.IsExtensionHost){ForceCloseOwnedPopup(popup);Log.Write("Extension browser popup stopped after renderer/navigation failure");return;}
            var surface=uiPages.Values.FirstOrDefault(page=>ReferenceEquals(page.Window?.Page,tab));if(surface!=null){CloseUiPage(surface.Epoch);Log.Write("Extension UI stopped after renderer/navigation failure");return;}
            var pair=backgrounds.FirstOrDefault(pair=>ReferenceEquals(pair.Value.Tab,tab));if(pair.Value==null)return;
            backgrounds.Remove(pair.Key);pair.Value.Ready.TrySetCanceled();
            foreach(var endpoint in endpoints.Values.Where(value=>value.Id==pair.Key && value.Role=="background").ToArray()){endpoints.Remove(endpoint.DocumentId);RemoveEndpoint(endpoint);}
            host.CloseExtensionPage(tab);Log.Write("Extension background stopped; next message will create a fresh page");
            // A held foreground navigation cannot itself wake a crashed
            // blocker. Retry once automatically; repeated failures stay closed
            // for explicit user recovery instead of creating a restart loop.
            if(manager.StartupBlockingRequirements.Any(owner=>owner.Id==pair.Key)){
                if(startupRecoveryAttempted.Add(pair.Key))Queue(Reconcile);else{backgroundStartFailed=true;UpdateRestartOffer();}
            }
            Schedule();
        });
    }
    // A web process that ended cannot report that its documents are gone, and a
    // closed tab has none left. Not Queue: that drops work during a retirement.
    private void RetireTabDocuments(EngineTab tab)
    {
        if(tab.IsExtensionHost || !tab.Closed && !tab.RendererTerminated)return;
        var retired=endpoints.Values.Where(value=>value.Role=="content" && value.TabId==tab.ExtensionTabId).ToArray();
        dispatcher.TryEnqueue(()=>{
            if(disposed)return;WebRequestPageChanged(tab);
            foreach(var endpoint in retired)if(endpoints.TryGetValue(endpoint.DocumentId,out var current) && current==endpoint){endpoints.Remove(endpoint.DocumentId);RemoveEndpoint(endpoint);}
        });
    }
    private void RemoveEndpoint(Endpoint endpoint)
    {
        RetireBackgroundSuspension(endpoint);
        RemoveFramePortEndpoint(endpoint);
        RemoveEventFrameEndpoint(endpoint);
        RemoveFrameMessageReceiver(endpoint);
        RetireStartupBackground(endpoint);
        bridge.ForgetEndpointDocument(endpoint.DocumentId);
        RemoveBackgroundFetchEndpoint(endpoint);
        RemoveDnsEndpoint(endpoint);
        RemovePrivacyEndpoint(endpoint);
        RemoveNotificationEndpoint(endpoint);
        RemoveIdleEndpoint(endpoint);
        RemoveClipboardEndpoint(endpoint);
        RemoveDownloadEndpoint(endpoint);
        RemoveWebNavigationEndpoint(endpoint);
        RemoveRegistrationOwner(endpoint);
        RemoveInjectionEndpoint(endpoint);
        actionListeners.Remove(endpoint);
        commandListeners.Remove(endpoint);
        RemoveAlarmEndpoint(endpoint);
        windowFocusListeners.Remove(endpoint);lifecycleListeners.Remove(endpoint);permissionListeners.Remove(endpoint);externalListeners.Remove(endpoint);RemoveNativeMessagingEndpoint(endpoint);RemoveWebRequestEndpoint(endpoint);
        RemoveThemeEndpoint(endpoint);
        RemoveMenuEndpoint(endpoint);
        pageDiagnosticCounts.Remove(endpoint.DocumentId);contentReady.Remove(endpoint.DocumentId);RemoveBrowserEndpoint(endpoint);SignalContentChanged();
        foreach(var id in ports.Where(pair=>pair.Value.Sender==endpoint || pair.Value.Receivers.Contains(endpoint)).Select(pair=>pair.Key).ToArray())Disconnect(id,initiator:endpoint);
        foreach(var pair in pending.ToArray()) {
            if(pair.Value.Sender==endpoint){startupGateDiagnostics.Abandon(pair.Value.StartupGate,ExtensionStartupGateDiagnostics.Outcome.SenderRetired);Route(pair.Value.Route,RouteEvent.SenderRetired,terminal:true);pending.Remove(pair.Key);externalMessages.Remove(pair.Key);}
            else if(pair.Value.Receivers.Remove(endpoint)){Route(pair.Value.Route,RouteEvent.ReceiverRetired,RoutingRole(endpoint.Role));pair.Value.Declined.Remove(endpoint);if(pair.Value.Receivers.Count==0 && !(legacyEventRecipients.TryGetValue(pair.Key,out var frames) && frames.Remaining>0))Reply(pair.Key,null,"Extension receiver closed.");else CompleteLegacyDeclines(pair.Key,pair.Value);}
        }
        Schedule();
    }
    private void Touch(string id,bool parentApi=false)
    {
        if(!backgrounds.TryGetValue(id,out var background))return;
        if(backgroundSuspensions.TryGetValue(id,out var suspension) && ReferenceEquals(suspension.Background,background)){
            if(parentApi)return;
            CancelBackgroundSuspension(suspension,notify:true);
        }
        background.LastActivity=Stopwatch.GetTimestamp();
    }
    private void QueueStorageChange(InstalledExtension owner,JsonElement value,string area)
    {
        var id=owner.Id;
        var bytes=System.Text.Encoding.UTF8.GetByteCount(value.GetRawText());
        if(storageEvents.TryGetValue(id,out var old) && old.TryPeek(out var first) && !ReferenceEquals(first.Owner,owner))DropStorageChanges(id);
        if(!storageEvents.TryGetValue(id,out var queue))storageEvents[id]=queue=new();
        queue.Enqueue(new(owner,value,bytes,area,bridge.CaptureCreationLease()));storageEventCount++;storageEventBytes+=bytes;
        Queue(()=>DrainStorageChanges(id));
    }
    private void DropStorageChanges(string id)
    {
        if(!storageEvents.Remove(id,out var queue))return;
        foreach(var item in queue){storageEventCount--;storageEventBytes-=item.Bytes;}
    }
    private async void DrainStorageChanges(string id)
    {
        if(!storageDraining.Add(id))return;
        try {
            while(!disposed && storageEvents.TryGetValue(id,out var queue) && queue.TryPeek(out var next)) {
                if(!bridge.IsCurrentCreationLease(next.Creation)){queue.Dequeue();storageEventCount--;storageEventBytes-=next.Bytes;continue;}
                var extension=manager.Installed.SingleOrDefault(value=>value.Id==id && value.Enabled && value.Unsupported.Length==0);
                if(extension==null || !ReferenceEquals(extension,next.Owner)){DropStorageChanges(id);break;}
                if(extension.Background!=null)await PassiveBackground(id,15);
                if(disposed)break;
                // Revocation may have dropped this queue while a background
                // was starting. Never send/retry that stale event to a later
                // installation; each queued mutation is broadcast only once.
                if(!storageEvents.TryGetValue(id,out var current) || !ReferenceEquals(current,queue) || !queue.TryPeek(out var first) || !ReferenceEquals(first,next))break;
                if(!manager.Installed.Any(value=>ReferenceEquals(value,next.Owner) && value.Enabled && value.Unsupported.Length==0)){DropStorageChanges(id);break;}
                if(next.Area=="session")SendSessionStorageChange(id,next.Changes);
                else bridge.SendEvent(new {target=new {id},type="storage.changed",changes=next.Changes,area=next.Area});
                queue.Dequeue();storageEventCount--;storageEventBytes-=next.Bytes;if(queue.Count==0)storageEvents.Remove(id);
                Touch(id);Schedule();
            }
        } catch(Exception error){if(!disposed)Log.Write("Extension storage event delivery: "+error.GetType().Name);DropStorageChanges(id);}
        finally {
            storageDraining.Remove(id);Schedule();
            // A disable/re-enable can replace the queue while the former
            // drainer awaits readiness. Start that new queue after releasing
            // the per-extension drain lock; its earlier queued start may have
            // correctly observed this old drainer and returned.
            if(!disposed && storageEvents.TryGetValue(id,out var remaining) && remaining.Count!=0)Queue(()=>DrainStorageChanges(id));
        }
    }
    private bool IdleEligible(string id,Background background)=>!background.Persistent && bridge.CreationWorkIsCurrent && !HasOpenExtensionView(id) && background.Tab is {Closed:false,RendererTerminated:false,Loading:false} && background.Endpoint is {} endpoint && background.Ready.Task.IsCompletedSuccessfully && endpoints.ContainsKey(endpoint.DocumentId)
        && !backgroundFetches.Values.Any(fetch=>fetch.Sender.Id==id) && !NativeMessagingKeepsAlive(id) && !HasWebRequestWork(id) && !HasDnsWork(id) && !HasWebNavigationWork(id)
        && !ports.Values.Any(port=>port.Sender.Id==id || port.Receivers.Any(receiver=>receiver.Id==id))
        && !frameRootPorts.Values.Any(value=>value.Owner?.Id==id) && !eventFrameMessages.Values.Any(value=>value.Source.Package.Id==id) && !HasFrameMessageWork(id) && !pending.Values.Any(request=>request.Sender.Id==id || request.Receivers.Any(receiver=>receiver.Id==id))
        && !storageDraining.Contains(id) && (!storageEvents.TryGetValue(id,out var queue) || queue.Count==0) && !HasQueuedBrowserEvents(id) && !actionDispatching.Contains(id) && !HasCommandWork(id) && !HasAlarmWork(id) && !HasLifecycleWork(id) && !HasThemeWork(id) && !HasNotificationWork(id) && !HasIdleWork(id) && !HasClipboardWork(id) && !HasDownloadWork(id) && !HasMenuWork(id) && !scriptOperations.Values.Any(operation=>operation.Id==id) && !HasRegistrationKeepalive(id);
    private void Schedule()
    {
        if(disposed)return;long deadline=FramePortDeadline();
        foreach(var request in pending.Values)deadline=Math.Min(deadline,request.Expires);
        foreach(var request in frameMessages.Values)deadline=Math.Min(deadline,request.Expires);
        foreach(var request in eventFrameMessages.Values)deadline=Math.Min(deadline,request.Expires);
        foreach(var request in legacyEventRecipients.Values)deadline=Math.Min(deadline,request.Expires);
        foreach(var operation in scriptOperations.Values)deadline=Math.Min(deadline,operation.Expires);
        if(alarms.NextDue is {} alarmDeadline)deadline=Math.Min(deadline,alarmDeadline);
        foreach(var pair in backgrounds)if(!backgroundSuspensions.ContainsKey(pair.Key) && IdleEligible(pair.Key,pair.Value))deadline=Math.Min(deadline,pair.Value.LastActivity+IdleTicks);
        deadline=Math.Min(deadline,BackgroundSuspensionDeadline());
        if(deadline==long.MaxValue){expiry.Stop();scheduledDeadline=0;return;}
        if(expiry.IsRunning && scheduledDeadline==deadline)return;
        expiry.Stop();scheduledDeadline=deadline;
        // Long alarms share this one-shot timer. Chunking avoids platform timer
        // range overflow without polling or one Windows timer per alarm.
        expiry.Interval=TimeSpan.FromSeconds(Math.Clamp((deadline-Stopwatch.GetTimestamp())/(double)Stopwatch.Frequency,0.001,86400));expiry.Start();
    }
    private void Expire()
    {
        scheduledDeadline=0;var now=Stopwatch.GetTimestamp();
        ExpireFramePorts(now);
        ExpireFrameMessages(now);
        foreach(var pair in legacyEventRecipients.Where(pair=>pair.Value.Expires<=now).ToArray())ExpireLegacyFrameRecipients(pair.Key);
        foreach(var pair in eventFrameMessages.Where(pair=>pair.Value.Expires<=now).ToArray())FinishEventFrameMessage(pair.Key,pair.Value,ExtensionFrameMessageReply.Failed("Extension message timed out."));
        CollectAlarms(now); // Selected work keeps its ready receiver out of the idle sweep.
        foreach(var operation in scriptOperations.Values.Where(operation=>operation.Expires<=now).ToArray())CancelInjection(operation,"Extension script timed out.");
        foreach(var pair in pending.Where(pair=>pair.Value.Expires<=now).ToArray())Reply(pair.Key,null,"Extension message timed out.",failure:PendingFailure.Timeout);
        ExpireBackgroundSuspensions(now);
        foreach(var pair in backgrounds.Where(pair=>IdleEligible(pair.Key,pair.Value) && pair.Value.LastActivity+IdleTicks<=now).ToArray()) {
            // Keep the package, storage and distinct loopback origin. Removing
            // the background record before teardown prevents late callbacks
            // from reviving this epoch; the next event creates a fresh page.
            if(!backgrounds.TryGetValue(pair.Key,out var current) || !ReferenceEquals(current,pair.Value) || !IdleEligible(pair.Key,current))continue;
            if(!backgroundSuspensions.ContainsKey(pair.Key))BeginBackgroundSuspension(pair.Key,current,now);
        }
        Schedule();
    }
    // The page hold comes first. No step can skip another.
    private void Changed()
    {
        Exception? first=null;
        foreach(var step in new Action[]{RefreshStartupProtection,startupContracts.InvalidateAll,InvalidateFrameMessages,InvalidateEventFrameMessages,InvalidateFramePorts,InvalidateBackgroundFetches,InvalidateNativeMessaging,InvalidateWebRequests,InvalidateDnsRequests,InvalidateClipboardWrites,InvalidateDownloads,InvalidatePrivacy,InvalidateThemes,InvalidateNotifications,InvalidateIdle,InvalidateMemoryStorage,InvalidateWebNavigation,InvalidateCommands,QueueOwnedTabInvalidation,()=>Queue(Reconcile)})
            try{step();}catch(Exception error){Log.Write("Extension runtime invalidation: "+error.GetType().Name);first??=error;}
        if(first!=null)System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
    }
    // Runs without a creation lease: it only takes a theme away. Reconcile stops
    // early while a disabled extension's configuration is being retired.
    private void InvalidateThemes()=>dispatcher.TryEnqueue(()=>{
        if(disposed)return;
        try{ReconcileThemes(manager.Installed.Where(value=>value.Enabled && value.Unsupported.Length==0 && !manager.IsOutOfService(value.Id)).ToDictionary(value=>value.Id));}
        catch(Exception error){Log.Write("Extension theme revocation: "+error.GetType().Name);}
    });
    internal bool ReconcileFailed {get;private set;}
    private bool backgroundStartFailed,restartOffered;
    // Pages wait for a blocker that has no background, and the last attempt to
    // start one failed. A blocker that is starting is not offered a restart.
    internal bool StartupStalled=>!disposed && bridge.CreationState==NativeCreationState.Ready && (ReconcileFailed || backgroundStartFailed)
        && manager.StartupBlockingRequirements.Any(owner=>startupProtection.IsPendingFor(owner) && !startupSleepingBackgrounds.ContainsKey(owner.Id)
            && !(backgrounds.TryGetValue(owner.Id,out var background) && ReferenceEquals(background.Package,owner)));
    private void UpdateRestartOffer()
    {
        var stalled=StartupStalled;if(stalled==restartOffered)return;
        restartOffered=stalled;try{host.RefreshWaitingTabs();}finally{host.NotifyExtensionRestartChanged();}
    }
    private void Reconcile()
    {
        var done=false;backgroundStartFailed=false;
        try{ReconcileSteps();done=true;}
        finally{
            ReconcileFailed=!done;
            if(!disposed && bridge.CreationState==NativeCreationState.Ready){
                // A blocker that did not start stays pending, so pages still
                // wait; the window then offers a restart.
                if(!done){RefreshStartupProtection();host.RefreshWaitingTabs();}
                // A queued release is dropped when its creation plan is retired first.
                // Recompute here, after every required background has (re)started.
                host.SetStartupProtectionPending(startupProtection.IsPending);
                if(recreationPending){recreationPending=false;host.NotifyExtensionPagesRecreatable();}
            }
            if(!disposed)UpdateRestartOffer();
        }
    }
    private void ReconcileSteps()
    {
        RetireStaleBackgroundSuspensions();
        ReconcileMemoryStorage();
        RefreshStartupProtection();RefreshStartupContracts();
        // Old native pages keep browsing without extension authority while the
        // explicit recreation barrier is pending; never reopen owned pages early.
        if(bridge.CreationState!=NativeCreationState.Ready)return;
        var commandRevisionAtStart=Volatile.Read(ref commandRevision);
        var enabled=manager.Installed.Where(value=>value.Enabled && value.Unsupported.Length==0 && !manager.IsOutOfService(value.Id)).ToDictionary(value=>value.Id);
        ReconcileAlarms(enabled);
        ReconcileCommands(enabled,commandRevisionAtStart);
        ReconcileBrowserRuntime(enabled);
        ReconcileOwnedTabs();
        ReconcileActions(enabled);
        ReconcileWindows(enabled);
        ReconcileInjections(enabled);
        ReconcileRegistrations(enabled);
        ReconcileDeclarativeHeaderOwners();ReconcileWebRequests(enabled);
        ReconcileWebNavigation(enabled);
        ReconcilePrivacy(enabled);
        ReconcileNotifications();
        ReconcileIdle();
        // A fast disable/re-enable or capability revalidation can leave only
        // the newest enabled state when this queued turn runs. Retire the old
        // background epoch by package identity, not just by enabled id.
        foreach(var pair in backgrounds.Where(pair=>!enabled.TryGetValue(pair.Key,out var current) || !ReferenceEquals(current,pair.Value.Package)).ToArray()){
            backgrounds.Remove(pair.Key);pair.Value.Ready.TrySetCanceled();
            foreach(var endpoint in endpoints.Values.Where(value=>value.Id==pair.Key && value.Role=="background").ToArray()){endpoints.Remove(endpoint.DocumentId);RemoveEndpoint(endpoint);}
            if(pair.Value.Tab!=null)host.CloseExtensionPage(pair.Value.Tab);initializedBackgrounds.Remove(pair.Key);
        }
        ReconcileWindowFocus(enabled);ReconcileLifecycle(enabled);
        ReconcileThemes(enabled);
        ReconcileContextMenus(enabled);
        foreach(var endpoint in permissionListeners.Keys.Where(value=>!enabled.ContainsKey(value.Id) || !endpoints.ContainsKey(value.DocumentId)).ToArray())permissionListeners.Remove(endpoint);
        foreach(var pair in storageEvents.Where(pair=>!enabled.TryGetValue(pair.Key,out var owner) || pair.Value.TryPeek(out var next) && !ReferenceEquals(next.Owner,owner)).ToArray())DropStorageChanges(pair.Key);
        foreach(var id in resources.Keys.Where(id=>!enabled.ContainsKey(id)).ToArray()) {
            foreach(var endpoint in endpoints.Values.Where(value=>value.Id==id).ToArray()){RemoveEndpoint(endpoint);endpoints.Remove(endpoint.DocumentId);}
            if(backgrounds.Remove(id,out var background)){background.Ready.TrySetCanceled();if(background.Tab!=null)host.CloseExtensionPage(background.Tab);}
            // Keep the origin's listener lease until browser shutdown. The
            // resource server independently rejects disabled/removed packages.
        }
        // Event pages wake on actual messaging/port demand. Persistent pages
        // retain their explicit manifest behavior and start with the profile.
        var startupRequired=manager.StartupBlockingRequirements;
        foreach(var extension in enabled.Values.Where(value=>value.Background!=null && (value.Background.Persistent || !initializedBackgrounds.Contains(value.Id) || startupRequired.Any(owner=>ReferenceEquals(owner,value)) && !startupSleepingBackgrounds.ContainsKey(value.Id))))try{EnsureBackground(extension.Id);initializedBackgrounds.Add(extension.Id);}catch(Exception error){Log.Write("Extension background start: "+error.GetType().Name);backgroundStartFailed|=startupRequired.Any(owner=>ReferenceEquals(owner,extension));}
        Schedule();
    }
    public void Dispose()
    {
        if(!disposed){manager.PackageMutating-=StartupPackageMutating;manager.PackageIntegrityFailed-=PackageIntegrityFailed;manager.PrivateResourceFailed-=PrivateResourceFailed;manager.OptionalPermissionsChanged-=StartupContractPermissionsChanged;startupContracts.Dispose();host.DisposeStartupProtection();startupProtection.Dispose();startupSleepingBackgrounds.Clear();}
        if(!disposed){DisposeFramePorts();DisposeFrameMessages();DisposeEventFrameMessages();DisposeDnsRequests();DisposeClipboardWrites();DisposeDownloads();DisposePrivacy();DisposeNotifications();DisposeIdle();DisposeMemoryStorage();DisposeWebNavigation();DisposeDeclarativeHeaders();handlerCacheCalls.Clear();}
        if(disposed)return;startupGateDiagnostics.StopClient();manager.ClearActiveTabGrants();DisposeWebRequests();DisposeNativeMessaging();DisposeBackgroundFetches();DisposeInjections();DisposeRegistrations();DisposeThemes();DisposeContextMenus();disposed=true;DisposeLifecycle();permissionListeners.Clear();DisposeAlarms();DisposeCommands();DisposeOwnedTabs();DisposeWindows();DisposeActions();DisposeBrowserRuntime();manager.Changed-=Changed;manager.OptionalPermissionsChanged-=OptionalPermissionChange;manager.OptionalPermissionsChanged-=DownloadPermissionChange;bridge.CreationReady-=CreationReady;bridge.CreationRetirementSettled-=OwnedTabRetirementSettled;bridge.CreationRecreationRequired-=RecreationRequired;bridge.Request=null;bridge.ScriptExecutionRequested=null;bridge.Notification=null;expiry.Stop();
        foreach(var endpoint in endpoints.Values.ToArray())RemoveFramePortEndpoint(endpoint);
        foreach(var background in backgrounds.Values){background.Ready.TrySetCanceled();if(background.Tab!=null)host.CloseExtensionPage(background.Tab);}
        foreach(var awaiting in pending.Values)startupGateDiagnostics.Abandon(awaiting.StartupGate,ExtensionStartupGateDiagnostics.Outcome.Disposed);
        foreach(var resource in resources.Values)resource.Dispose();DisposeMessageRoutingDiagnostics();backgrounds.Clear();resources.Clear();pending.Clear();ports.Clear();endpoints.Clear();externalListeners.Clear();externalMessages.Clear();externalPortTargets.Clear();storageEvents.Clear();storageDraining.Clear();storageEventCount=0;storageEventBytes=0;
    }
}
