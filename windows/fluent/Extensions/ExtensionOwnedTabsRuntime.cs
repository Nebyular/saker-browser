using System.Diagnostics;
using System.Text.Json;

namespace SakerBrowser.Extensions;

internal sealed partial class ExtensionRuntimeCoordinator
{
    private sealed record OwnedBrowserTab(InstalledExtension Owner,ExtensionResourceServer Server,string Epoch,int TabId,NativeCreationLease Creation)
    {
        internal bool Published;
        internal ExtensionBrowserTab? LastSnapshot;
    }
    private sealed record OwnedTabIntent(InstalledExtension Owner,Endpoint Sender,string Method,JsonElement Arguments,long Expires,NativeCreationLease Creation,OwnedBrowserTab? Target=null);
    private sealed record InvalidatedOwnedTab(OwnedBrowserTab Tab,long? RetirementBatch);
    private IExtensionOwnedTabBrowser? ownedTabBrowser;
    private readonly Dictionary<int,OwnedBrowserTab> ownedBrowserTabs=[];
    private readonly Dictionary<int,InvalidatedOwnedTab> invalidatedOwnedTabs=[];
    private readonly Dictionary<string,OwnedTabIntent> ownedTabIntents=[];
    private bool ownedTabPublishQueued;
    private int ownedTabInvalidationQueued;
    private int OwnedUiSurfaceCount=>uiPages.Count+ownedPopups.Count+ownedBrowserTabs.Count+invalidatedOwnedTabs.Count;

    internal void AttachOwnedTabs(IExtensionOwnedTabBrowser browser)
    {
        if(ownedTabBrowser!=null && !ReferenceEquals(ownedTabBrowser,browser))throw new InvalidOperationException("The owned browser-tab host is already attached.");
        ownedTabBrowser=browser;
    }
    // Cached origins only: an address typed into an ordinary website tab must
    // never be interpreted as a request to create privileged package authority.
    internal bool IsExtensionResourceUrl(string url)
    {
        var canonical=Uri.TryCreate(url,UriKind.Absolute,out var uri)?uri.AbsoluteUri:url;
        return resources.Values.Any(server=>url.StartsWith(server.BaseUrl,StringComparison.Ordinal) || canonical.StartsWith(server.BaseUrl,StringComparison.Ordinal));
    }
    private bool CurrentOwnedPackage(InstalledExtension owner)=>manager.Installed.Any(value=>ReferenceEquals(value,owner) && value.Enabled && value.Unsupported.Length==0);
    private bool LiveOwnedBrowserTab(OwnedBrowserTab tab)=>ownedBrowserTabs.TryGetValue(tab.TabId,out var current) && ReferenceEquals(current,tab)
        && bridge.CreationWorkIsCurrent && bridge.IsCurrentCreationLease(tab.Creation) && CurrentOwnedPackage(tab.Owner);
    private OwnedBrowserTab? OwnedTab(int id)=>ownedBrowserTabs.GetValueOrDefault(id);
    private bool TrustedOwnedBrowserTab(Endpoint endpoint)=>endpoint.Role=="options" && endpoint.WindowId==1 && OwnedTab(endpoint.TabId) is {} tab
        && LiveOwnedBrowserTab(tab) && tab.Owner.Id==endpoint.Id && tab.Epoch==endpoint.Epoch && endpoint.Url.StartsWith(tab.Server.BaseUrl,StringComparison.Ordinal);
    private ExtensionBrowserTab OwnedTabSnapshot(OwnedBrowserTab tab)
    {
        if(ownedTabBrowser==null || !LiveOwnedBrowserTab(tab))throw new KeyNotFoundException("The tab is no longer open.");
        var snapshot=ownedTabBrowser.GetOwnedTab(tab.TabId);
        // A UI delegate may synchronously retire/revoke this very entry. Never
        // accept a snapshot on the strength of the pre-delegate registry lookup.
        if(!LiveOwnedBrowserTab(tab) || snapshot.Id!=tab.TabId || snapshot.WindowId!=1 || snapshot.Discarded)throw new InvalidOperationException("The owned browser-tab identity is no longer current.");
        return snapshot;
    }
    private IEnumerable<ExtensionBrowserTab> VisibleOwnedBrowserTabs(string owner)=>ownedBrowserTabs.Values.ToArray()
        .Where(tab=>tab.Owner.Id==owner && LiveOwnedBrowserTab(tab)).Select(OwnedTabSnapshot);
    private int ActionTabId(string owner)=>VisibleTabs(owner).FirstOrDefault(tab=>tab.WindowId==1 && tab.Active)?.Id??-1;

    // Only the two new owned mutations acquire endpoint-independent lifetime.
    // Ordinary operations keep their established path. No native/UI snapshot
    // reads or resource IO occurs during this synchronous admission.
    private bool TryDispatchOwnedTabMutation(Endpoint sender,string method,JsonElement args,out object? result)
    {
        result=null;OwnedBrowserTab? target=null;
        if(method=="tabs.create") {
            var p=Value(args,"createProperties");
            if(p.ValueKind!=JsonValueKind.Object || !p.TryGetProperty("url",out var value) || value.ValueKind!=JsonValueKind.String || value.GetString() is not {} url || !IsExtensionResourceUrl(url))return false;
            Keys(args,"createProperties");Keys(p,"url","active","windowId");
            if(!resources.TryGetValue(sender.Id,out var server) || !url.StartsWith(server.BaseUrl,StringComparison.Ordinal))throw new UnauthorizedAccessException("A tab can open only its own packaged page.");
            if(p.TryGetProperty("active",out var active) && active.ValueKind is not (JsonValueKind.True or JsonValueKind.False))throw new ArgumentException("Expected a boolean active property.");
            if(p.TryGetProperty("windowId",out var window) && (window.ValueKind!=JsonValueKind.Number || !window.TryGetInt32(out var id) || ResolveWindow(sender,id)!=1))throw new NotSupportedException("Owned browser tabs require the main browser window.");
            if(!p.TryGetProperty("windowId",out _) && CurrentWindow(sender)!=1)throw new NotSupportedException("Owned browser tabs require the main browser window.");
        } else if(method=="tabs.update") {
            if(!args.TryGetProperty("tabId",out var idValue) || idValue.ValueKind!=JsonValueKind.Number || !idValue.TryGetInt32(out var id) || (target=OwnedTab(id))==null)return false;
            Keys(args,"tabId","updateProperties");RequireOwnedActivation(sender.Id,target,Value(args,"updateProperties"));
        } else return false;
        if(ownedTabBrowser==null)throw new NotSupportedException("Owned browser tabs are unavailable.");
        RequirePendingSpace(sender);
        if(ownedTabIntents.Count>=128)throw new InvalidOperationException("Too many extension tab operations.");
        var owner=EnabledExtension(sender.Id);var lease=sender.NativeCreation?.CreationLease??throw new UnauthorizedAccessException();
        if(!bridge.IsCurrentCreationLease(lease))throw new UnauthorizedAccessException("The native creation configuration is no longer current.");
        var request=Token();var expires=Stopwatch.GetTimestamp()+IdleTicks;
        ownedTabIntents.Add(request,new(owner,sender,method,args.Clone(),expires,lease,target));pending.Add(request,new(sender,expires){DiagnosticName=StartupDiagnosticOperation(method)});
        if(!TryQueueCreationWork(()=>RunOwnedTabIntent(request),()=>CancelOwnedTabIntent(request))) {
            ownedTabIntents.Remove(request);pending.Remove(request);
            throw new InvalidOperationException("The owned tab operation could not be queued.");
        }
        result=new {pendingId=request};return true;
    }
    private static void OwnedActivationProperties(JsonElement p)
    {
        if(p.ValueKind!=JsonValueKind.Object)throw new ArgumentException("Expected tab update properties.");
        Keys(p,"active");if(!p.TryGetProperty("active",out var active) || active.ValueKind!=JsonValueKind.True)throw new NotSupportedException("Only active:true updates are implemented for owned browser tabs.");
    }
    private void RequireOwnedActivation(string owner,OwnedBrowserTab tab,JsonElement p)
    {
        if(tab.Owner.Id!=owner || !LiveOwnedBrowserTab(tab))throw new KeyNotFoundException("The tab is no longer open.");
        OwnedActivationProperties(p);
    }
    private void CancelOwnedTabIntent(string request)
    {
        if(!ownedTabIntents.Remove(request))return;
        Reply(request,null,"The owned tab operation was cancelled.");
    }
    private async void RunOwnedTabIntent(string request)
    {
        if(!ownedTabIntents.TryGetValue(request,out var intent))return;
        bool Current()=>!disposed && ownedTabBrowser!=null && ownedTabIntents.TryGetValue(request,out var actual) && ReferenceEquals(actual,intent)
            && Stopwatch.GetTimestamp()<intent.Expires && bridge.IsCurrentCreationLease(intent.Creation) && CurrentOwnedPackage(intent.Owner);
        try {
            if(!Current())throw new OperationCanceledException("The owned tab operation is no longer current.");
            ExtensionBrowserTab snapshot;
            if(intent.Method=="tabs.create"){
                // An admitted owned intent survives only source-popup closure;
                // package/creator/deadline invalidation still cancels before
                // creation. Keep it registered while safe modal readiness waits.
                snapshot=await CreateTabWhenReady(Current,intent.Expires,()=>{
                    if(!Current() || !ownedTabIntents.Remove(request))throw new OperationCanceledException("The owned tab creation was retired.");
                    return Task.FromResult(CreateOwnedBrowserTab(intent.Owner,intent.Creation,Value(intent.Arguments,"createProperties")));
                });
            }else{
                ownedTabIntents.Remove(request);
                snapshot=ActivateOwnedBrowserTab(intent.Owner.Id,intent.Target??throw new InvalidOperationException());
            }
            // The genuine mutation precedes its response. Popup retirement may
            // drop that response, but never fabricates a replacement endpoint.
            if(!disposed)Reply(request,TabValue(intent.Owner.Id,snapshot),null);
        }catch(Exception error){if(!disposed)Reply(request,null,error is OperationCanceledException?"The owned tab operation was cancelled.":error.Message,failure:PendingFailureForException(error));}
        finally{if(ownedTabIntents.TryGetValue(request,out var actual) && ReferenceEquals(actual,intent))ownedTabIntents.Remove(request);}
    }
    private string OwnedTabUrl(InstalledExtension owner,ExtensionResourceServer server,string text)
    {
        if(text.Length is 0 or >8192 || text.Any(char.IsControl) || !Uri.TryCreate(text,UriKind.Absolute,out var uri) || uri.UserInfo!="" || uri.Scheme!=(server.NativePrivateOrigin?"moz-extension":"http") || !text.StartsWith(server.BaseUrl,StringComparison.Ordinal))throw new ArgumentException("An existing same-package HTML URL is required.");
        var relative=text[server.BaseUrl.Length..];var suffixAt=relative.IndexOfAny(['?','#']);var raw=suffixAt<0?relative:relative[..suffixAt];var suffix=suffixAt<0?"":relative[suffixAt..];
        // Decode once; encoded separators and dot segments cannot reinterpret
        // the resource selected by this browser-owned creation intent.
        if(raw.Contains("%2f",StringComparison.OrdinalIgnoreCase) || raw.Contains("%5c",StringComparison.OrdinalIgnoreCase))throw new ArgumentException("Unsafe packaged tab path.");
        var path=ExtensionManager.NormalizeResourcePath(Uri.UnescapeDataString(raw));
        if(Path.GetExtension(path).ToLowerInvariant() is not (".html" or ".htm"))throw new NotSupportedException("The tab must be an existing packaged HTML page.");
        _=manager.ReadResource(owner.Id,path);
        if(!CurrentOwnedPackage(owner))throw new OperationCanceledException();
        return server.ResourceUrl(path+suffix);
    }
    private ExtensionBrowserTab CreateOwnedBrowserTab(InstalledExtension owner,NativeCreationLease lease,JsonElement p)
    {
        if(ownedTabBrowser==null || host.CanShowExtensionUi?.Invoke()!=true)throw new InvalidOperationException("Extension tabs are unavailable during another browser interaction.");
        if(OwnedUiSurfaceCount>=32)throw new InvalidOperationException("Too many extension UI surfaces.");
        var server=Server(owner.Id);var url=OwnedTabUrl(owner,server,Text(p,"url"));
        if(!bridge.IsCurrentCreationLease(lease))throw new OperationCanceledException();
        var id=host.ReserveExtensionTabId();var tab=new OwnedBrowserTab(owner,server,Token(),id,lease);ownedBrowserTabs.Add(id,tab);
        try {
            var snapshot=ownedTabBrowser.CreateOwnedTab(new(owner.Id,owner.Name,url,server.BaseUrl,tab.Epoch,id,Boolean(p,"active")??true),closing=>RetireOwnedBrowserTab(tab,closing));
            if(!LiveOwnedBrowserTab(tab) || snapshot.Id!=id || snapshot.WindowId!=1 || snapshot.Discarded)throw new OperationCanceledException("The owned tab closed during creation.");
            tab.LastSnapshot=snapshot;tab.Published=true;QueueBrowserEvent("onCreated",[snapshot],owner);
            if(snapshot.Active)QueueBrowserEvent("onActivated",[new {tabId=id,windowId=1}],owner);
            OwnedTabsChanged();return snapshot;
        } catch {
            InvalidateOwnedBrowserTab(tab);throw;
        } finally {host.ReleaseReservedExtensionTabId(id);}
    }
    private ExtensionBrowserTab ActivateOwnedBrowserTab(string owner,OwnedBrowserTab tab)
    {
        if(ownedTabBrowser==null || tab.Owner.Id!=owner || !LiveOwnedBrowserTab(tab))throw new KeyNotFoundException("The tab is no longer open.");
        var snapshot=ownedTabBrowser.ActivateOwnedTab(tab.TabId);
        if(!LiveOwnedBrowserTab(tab) || snapshot.Id!=tab.TabId || snapshot.WindowId!=1 || !snapshot.Active)throw new OperationCanceledException("The owned tab could not be activated.");
        OwnedTabsChanged();return snapshot;
    }
    private void OpenManifestOptionsTab(InstalledExtension owner)
    {
        if(ownedTabBrowser==null || owner.Options==null)throw new NotSupportedException("Extension options tabs are unavailable.");
        var server=Server(owner.Id);var url=server.ResourceUrl(owner.Options.Page);
        // Reuse only a live same-owner page at the exact declared options URL.
        // An editor reached from settings remains a separate live owned tab.
        foreach(var existing in ownedBrowserTabs.Values.ToArray()){
            if(existing.Owner.Id!=owner.Id || !LiveOwnedBrowserTab(existing))continue;
            ExtensionBrowserTab snapshot;try{snapshot=OwnedTabSnapshot(existing);}catch{continue;}
            if(snapshot.Url!=url)continue;
            ActivateOwnedBrowserTab(owner.Id,existing);return;
        }
        var lease=bridge.CaptureCreationLease()??throw new UnauthorizedAccessException("The extension configuration is no longer current.");
        CreateOwnedBrowserTab(owner,lease,JsonSerializer.SerializeToElement(new {url,active=true}));
    }
    internal void OwnedTabsChanged()
    {
        if(disposed || ownedTabPublishQueued)return;ownedTabPublishQueued=true;
        if(!TryQueueCreationWork(()=>{ownedTabPublishQueued=false;PublishOwnedTabSnapshots();},()=>ownedTabPublishQueued=false))ownedTabPublishQueued=false;
    }
    private void PublishOwnedTabSnapshots()
    {
        foreach(var tab in ownedBrowserTabs.Values.ToArray()) {
            if(!tab.Published || !LiveOwnedBrowserTab(tab))continue;
            ExtensionBrowserTab next;
            try{next=OwnedTabSnapshot(tab);}catch{InvalidateOwnedBrowserTab(tab);continue;}
            if(!LiveOwnedBrowserTab(tab))continue;
            var old=tab.LastSnapshot;tab.LastSnapshot=next;if(old==null || old==next)continue;
            var changes=new Dictionary<string,object?>();
            if(old.Status!=next.Status)changes["status"]=next.Status;
            if(old.Url!=next.Url)changes["url"]=next.Url;
            if(old.Title!=next.Title)changes["title"]=next.Title;
            if(old.Audible!=next.Audible)changes["audible"]=next.Audible;
            if(changes.Count>0)QueueBrowserEvent("onUpdated",[tab.TabId,changes,next],tab.Owner);
            if(!old.Active && next.Active)QueueBrowserEvent("onActivated",[new {tabId=tab.TabId,windowId=1}],tab.Owner);
        }
    }
    private void RemoveOwnedTabEndpoints(OwnedBrowserTab tab)
    {
        foreach(var endpoint in endpoints.Values.Where(endpoint=>endpoint.Id==tab.Owner.Id && endpoint.Epoch==tab.Epoch && endpoint.TabId==tab.TabId).ToArray()){endpoints.Remove(endpoint.DocumentId);RemoveEndpoint(endpoint);}
        SignalContentChanged();
    }
    private void RetireOwnedBrowserTab(OwnedBrowserTab tab,bool windowClosing)
    {
        var removed=ownedBrowserTabs.TryGetValue(tab.TabId,out var active) && ReferenceEquals(active,tab) && ownedBrowserTabs.Remove(tab.TabId);
        if(invalidatedOwnedTabs.TryGetValue(tab.TabId,out var invalid) && ReferenceEquals(invalid.Tab,tab)){invalidatedOwnedTabs.Remove(tab.TabId);removed=true;}
        if(!removed)return;
        RemoveOwnedTabEndpoints(tab);
        if(tab.Published){tab.Published=false;QueueBrowserEvent("onRemoved",[tab.TabId,new {windowId=1,isWindowClosing=windowClosing}],tab.Owner);}
    }
    private void InvalidateOwnedBrowserTab(OwnedBrowserTab tab)
    {
        if(!ownedBrowserTabs.TryGetValue(tab.TabId,out var current) || !ReferenceEquals(current,tab))return;
        ownedBrowserTabs.Remove(tab.TabId);
        // Publish inert ownership before endpoint teardown can invoke another
        // close callback. That callback must find and retire this exact entry.
        var invalid=new InvalidatedOwnedTab(tab,bridge.CurrentCreationRetirementBatchId);invalidatedOwnedTabs[tab.TabId]=invalid;
        RemoveOwnedTabEndpoints(tab);
        TryDestroyInvalidatedOwnedTab(invalid);
    }
    private void TryDestroyInvalidatedOwnedTab(InvalidatedOwnedTab invalid,NativeCreationRetirementSettlement? settlement=null)
    {
        if(!invalidatedOwnedTabs.TryGetValue(invalid.Tab.TabId,out var current) || !ReferenceEquals(current,invalid))return;
        if(invalid.RetirementBatch is {} batch) {
            var outcome=settlement??bridge.LastCreationRetirementSettlement;
            if(outcome==null || outcome.BatchId!=batch || outcome.Lease!=invalid.Tab.Creation)return;
            // Failure is settled cleanup eligibility, never a successful native
            // retirement acknowledgement or permission to publish a new plan.
        } else if(bridge.CreationState==NativeCreationState.Retiring)return;
        try{ownedTabBrowser?.ForceCloseOwnedTab(invalid.Tab.TabId);}
        catch(Exception error){Log.Write("Owned tab forced teardown: "+error.GetType().Name);return;}
        // A broken UI adapter cannot keep endpoint authority live. Keep inert
        // ownership/quota until terminal disposal can retry; never invent its
        // close fact or forget a potentially surviving native surface.
        if(invalidatedOwnedTabs.TryGetValue(invalid.Tab.TabId,out current) && ReferenceEquals(current,invalid)) {
            Log.Write("Owned tab teardown did not report its actual retirement callback");
        }
    }
    private void QueueOwnedTabInvalidation()
    {
        if(disposed || Interlocked.Exchange(ref ownedTabInvalidationQueued,1)!=0)return;
        if(!dispatcher.TryEnqueue(()=>{
            Interlocked.Exchange(ref ownedTabInvalidationQueued,0);if(disposed)return;
            foreach(var request in ownedTabIntents.Keys.ToArray())if(ownedTabIntents.TryGetValue(request,out var intent) && (!bridge.IsCurrentCreationLease(intent.Creation) || !CurrentOwnedPackage(intent.Owner)))CancelOwnedTabIntent(request);
            foreach(var tab in ownedBrowserTabs.Values.ToArray())if(!LiveOwnedBrowserTab(tab))InvalidateOwnedBrowserTab(tab);
        }))Interlocked.Exchange(ref ownedTabInvalidationQueued,0);
    }
    private void OwnedTabRetirementSettled(NativeCreationRetirementSettlement settlement)
    {
        // This notification is not creation work. It must run after a failed or
        // retired lease too, and after the bridge accounts every native callback.
        dispatcher.TryEnqueue(()=>{if(disposed)return;foreach(var invalid in invalidatedOwnedTabs.Values.ToArray())TryDestroyInvalidatedOwnedTab(invalid,settlement);});
    }
    private void ReconcileOwnedTabs()
    {
        foreach(var tab in ownedBrowserTabs.Values.ToArray())if(!LiveOwnedBrowserTab(tab))InvalidateOwnedBrowserTab(tab);
        OwnedTabsChanged();
    }
    private void DisposeOwnedTabs()
    {
        ownedTabIntents.Clear();
        foreach(var tab in ownedBrowserTabs.Values.ToArray()) {
            ownedBrowserTabs.Remove(tab.TabId);invalidatedOwnedTabs[tab.TabId]=new(tab,null);
            RemoveOwnedTabEndpoints(tab);
        }
        // Terminal host disposal abandons pending work; it never fabricates a
        // native barrier result. The bridge owns reporting that terminal failure.
        foreach(var invalid in invalidatedOwnedTabs.Values.ToArray()) {
            try{ownedTabBrowser?.ForceCloseOwnedTab(invalid.Tab.TabId);}catch(Exception error){Log.Write("Owned tab disposal: "+error.GetType().Name);}
            RetireOwnedBrowserTab(invalid.Tab,true);
        }
        ownedTabBrowser=null;
    }
}
