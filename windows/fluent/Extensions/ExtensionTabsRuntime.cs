using System.Diagnostics;
using System.Text.Json;

namespace SakerBrowser.Extensions;

internal sealed partial class ExtensionRuntimeCoordinator
{
    private sealed record TabTarget(int TabId,int? FrameId=null,string? DocumentId=null);
    private sealed record BrowserNotification(string Name,object?[] Arguments,InstalledExtension? Owner=null,NativeCreationLease? Creation=null);
    private IExtensionTabBrowser? browser;
    private readonly HashSet<string> contentReady=[],initializedBackgrounds=[];
    private TaskCompletionSource<bool> contentChanged=new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Dictionary<string,TabTarget> portTargets=[];
    private readonly Dictionary<(string Id,string Name),HashSet<Endpoint>> tabListeners=[];
    private readonly Dictionary<string,HashSet<string>> backgroundTabInterests=[];
    private readonly Dictionary<string,Queue<BrowserNotification>> browserEvents=[];
    private readonly HashSet<string> browserEventDraining=[];
    private static readonly HashSet<string> tabEventNames=["onCreated","onUpdated","onRemoved","onActivated","onMoved"];

    internal void AttachBrowser(IExtensionTabBrowser browser)
    {
        this.browser=browser;UpdateRuntimeCapabilities();Queue(Reconcile);
    }
    private static int Integer(JsonElement element,string name,int fallback)
    {
        if(element.ValueKind!=JsonValueKind.Object || !element.TryGetProperty(name,out var value) || value.ValueKind==JsonValueKind.Null)return fallback;
        return value.TryGetInt32(out var result)?result:throw new ArgumentException("Expected an integer.");
    }
    private static bool? Boolean(JsonElement element,string name)
    {
        if(element.ValueKind!=JsonValueKind.Object || !element.TryGetProperty(name,out var value) || value.ValueKind==JsonValueKind.Null)return null;
        return value.ValueKind is JsonValueKind.True or JsonValueKind.False?value.GetBoolean():throw new ArgumentException("Expected a boolean.");
    }
    private static void Keys(JsonElement element,params string[] names)
    {
        if(element.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)return;
        if(element.ValueKind!=JsonValueKind.Object)throw new ArgumentException("Expected API properties.");
        foreach(var value in element.EnumerateObject())if(!names.Contains(value.Name,StringComparer.Ordinal))throw new NotSupportedException("This API property is not implemented: "+value.Name);
    }
    private ExtensionBrowserTab Tab(int id)=>browser?.GetTabs().SingleOrDefault(tab=>tab.Id==id)??throw new KeyNotFoundException("The tab is no longer open.");
    private int ActiveTab()=>browser?.GetTabs().FirstOrDefault(tab=>tab.Active)?.Id??throw new InvalidOperationException("No active tab.");
    private IEnumerable<ExtensionBrowserTab> VisibleTabs(string ownerId)=>browser!.GetTabs()
        .Concat(VisibleOwnedBrowserTabs(ownerId))
        .Concat(ownedPopups.Values.ToArray().Where(popup=>popup.Owner.Id==ownerId && HasPopupOwner(popup)).Select(OwnedPopupTab))
        .OrderBy(tab=>tab.WindowId).ThenBy(tab=>tab.Index);
    private ExtensionBrowserTab VisibleTab(string ownerId,int id)
    {
        if(OwnedTab(id) is {} owned) {
            if(owned.Owner.Id!=ownerId)throw new KeyNotFoundException("The tab is no longer open.");
            return OwnedTabSnapshot(owned);
        }
        if(PopupTab(id) is {} popup) {
            if(popup.Owner.Id!=ownerId || !HasPopupOwner(popup))throw new KeyNotFoundException("The tab is no longer open.");
            return OwnedPopupTab(popup);
        }
        return Tab(id);
    }
    private int CurrentWindow(Endpoint sender)
    {
        if(sender.WindowId>0)return sender.WindowId;
        // Existing action widgets/manifest options belong to the main browser,
        // not whichever editor happened to become focused most recently.
        if(sender.Role!="background")return 1;
        return windowBrowser?.LastFocusedWindowId??1;
    }
    private int ResolveWindow(Endpoint sender,int id)=>id== -2?CurrentWindow(sender):id;
    private int ArgumentTabId(Endpoint sender,JsonElement args)
    {
        if(args.TryGetProperty("tabId",out var value) && value.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined)) {
            var id=Integer(args,"tabId",0);if(id<=0)throw new ArgumentException("Invalid tab ID.");return id;
        }
        return VisibleTabs(sender.Id).FirstOrDefault(tab=>tab.Active && tab.WindowId==CurrentWindow(sender))?.Id??throw new InvalidOperationException("No active tab in the current window.");
    }
    private bool CanReadTab(string id,ExtensionBrowserTab tab)
    {
        if(OwnedTab(tab.Id) is {} owned)return owned.Owner.Id==id && LiveOwnedBrowserTab(owned);
        if(PopupTab(tab.Id) is {} popup)return popup.Owner.Id==id && HasPopupOwner(popup);
        // These HTTP origins implement private package resources. A broad tabs
        // or all_urls grant must not disclose another package's private token.
        if(resources.Any(pair=>pair.Key!=id && tab.Url.StartsWith(pair.Value.BaseUrl,StringComparison.Ordinal)))return false;
        var extension=manager.Installed.Single(value=>value.Id==id && value.Enabled && value.Unsupported.Length==0);
        return manager.HasPermission(extension,"tabs") || manager.HasHostPermission(id,tab.Url,tab.Id) || extension.ContentScripts.Any(script=>ExtensionManager.ScriptMatches(script,tab.Url));
    }
    private Dictionary<string,object?> TabValue(string id,ExtensionBrowserTab tab)
    {
        if(OwnedTab(tab.Id) is {} owned && (owned.Owner.Id!=id || !LiveOwnedBrowserTab(owned)))throw new UnauthorizedAccessException("The tab is not available to this extension.");
        if(PopupTab(tab.Id) is {} popup && popup.Owner.Id!=id)throw new UnauthorizedAccessException("The tab is not available to this extension.");
        var value=new Dictionary<string,object?>{{"id",tab.Id},{"windowId",tab.WindowId},{"index",tab.Index},{"active",tab.Active},{"highlighted",tab.Active},{"pinned",tab.Pinned},{"audible",tab.Audible},{"discarded",tab.Discarded},{"status",tab.Status},{"incognito",false},{"mutedInfo",new {muted=tab.Muted}}};
        if(tab.OpenerTabId is {} opener)value["openerTabId"]=opener;
        if(CanReadTab(id,tab)){value["url"]=tab.Url;value["title"]=tab.Title;}
        return value;
    }
    // Called only by deferred dispatch, never during synchronous bundle IPC:
    // the browser snapshot also queries actual native audio state.
    private object SenderValue(Endpoint endpoint)
    {
        var owner=EnabledExtension(endpoint.Id);
        var value=new Dictionary<string,object?>{{"id",owner.SourceId.Length==0?owner.Id:owner.SourceId},{"url",endpoint.Url},{"documentId",endpoint.DocumentId}};
        if(endpoint.TabId>0)value["frameId"]=endpoint.BrowserFrameId;
        // about:blank keeps its real URL, but its authenticated inherited
        // principal supplies the sender origin. Never derive an "about:"
        // authority or accept an origin supplied in extension arguments.
        var principalUrl=endpoint.Role=="content" && endpoint.EffectiveUrl!=""?endpoint.EffectiveUrl:endpoint.Url;
        if(Uri.TryCreate(principalUrl,UriKind.Absolute,out var uri) && (uri.Scheme is "http" or "https" || endpoint.Role!="content" && uri.Scheme=="moz-extension" && host.SupportsNativeExtensionOrigins && principalUrl.StartsWith(host.PrivateExtensionOriginUrl(endpoint.Id),StringComparison.Ordinal)))value["origin"]=uri.GetLeftPart(UriPartial.Authority);
        if(endpoint.TabId>0 && browser!=null && VisibleTabs(endpoint.Id).SingleOrDefault(tab=>tab.Id==endpoint.TabId) is {} tab)value["tab"]=TabValue(endpoint.Id,tab);
        return value;
    }
    private object DispatchTabs(Endpoint sender,string method,JsonElement args)
    {
        if(browser==null || sender.Role=="content")throw new UnauthorizedAccessException("Tab APIs require an extension page.");
        if(method is "tabs.executeScript" or "tabs.insertCSS" or "tabs.removeCSS")manager.RequireScriptApiAccess(sender.Id,legacy:true);
        if(TryDispatchOwnedTabMutation(sender,method,args,out var owned))return owned!;
        if(method=="tabs.listen") {
            var name=Text(args,"name");var enabled=Boolean(args,"enabled")??throw new ArgumentException();
            if(!tabEventNames.Contains(name))throw new NotSupportedException();
            var key=(sender.Id,name);if(!tabListeners.TryGetValue(key,out var listeners))tabListeners[key]=listeners=[];
            if(enabled)listeners.Add(sender);else listeners.Remove(sender);
            if(sender.Role=="background") {
                if(!backgroundTabInterests.TryGetValue(sender.Id,out var interests))backgroundTabInterests[sender.Id]=interests=[];
                if(enabled)interests.Add(name);else interests.Remove(name);
            }
            return null!;
        }
        if(method=="tabs.connect") {
            if(ports.Count>=256)throw new InvalidOperationException("Too many extension ports.");
            var info=Value(args,"connectInfo");Keys(info,"name","frameId","documentId");
            var id=Token();ports[id]=new(sender,Text(info,"name"));portTargets[id]=Target(args,info);Queue(()=>ConnectPort(id));return new {portId=id};
        }
        if(pending.Count>=1024)throw new InvalidOperationException("Too many extension operations.");
        var request=Token();pending[request]=new(sender,method=="tabs.remove"?long.MaxValue:Stopwatch.GetTimestamp()+IdleTicks){DiagnosticName=StartupDiagnosticOperation(method)};
        var arguments=args.Clone();Queue(()=>RunTabOperation(request,sender,method,arguments));return new {pendingId=request};
    }
    private static TabTarget Target(JsonElement args,JsonElement options)
    {
        var tabId=Integer(args,"tabId",-1);var frame=Integer(options,"frameId",-1);var document=Text(options,"documentId");
        if(tabId<=0 || frame< -1)throw new ArgumentException("Invalid tab/frame target.");
        return new(tabId,frame<0?null:frame,document==""?null:document);
    }
    private string NavigationUrl(Endpoint sender,string? text)
    {
        text=string.IsNullOrEmpty(text)?"about:blank":text;
        if(text.Any(char.IsControl) || !Uri.TryCreate(text,UriKind.Absolute,out var uri) || uri.UserInfo!="" || uri.Scheme is not ("http" or "https") && text!="about:blank")throw new ArgumentException("Unsupported tab URL.");
        // Packaged UI pages need actual trusted page registration, implemented
        // separately from ordinary web tabs. URL possession grants no API.
        if(resources.Values.Any(server=>text.StartsWith(server.BaseUrl,StringComparison.Ordinal)))throw new NotSupportedException("Packaged extension UI tabs are not implemented yet.");
        return text;
    }
    private static int[] TabIds(JsonElement args)
    {
        var ids=Value(args,"tabIds");var result=ids.ValueKind==JsonValueKind.Array?ids.EnumerateArray().Select(value=>value.GetInt32()).ToArray():[ids.GetInt32()];
        if(result.Length is 0 or >128 || result.Any(id=>id<=0) || result.Distinct().Count()!=result.Length)throw new ArgumentException("Invalid tab IDs.");return result;
    }
    private sealed class NoContentReceiverException:InvalidOperationException
    {internal NoContentReceiverException():base(RuntimeNoReceiverError){}}

    // Queue/deadline cancellation wins until the actual native-create commit.
    // Once committed, report the genuine result/error rather than racing a
    // cancelled response against a tab already created. No load completion or
    // provider UI is awaited. Native/UI mutations re-enter the creator lease.
    private async Task<T> CreateTabWhenReady<T>(Func<bool> current,long expires,Func<Task<T>> create)
    {
        var remaining=TimeSpan.FromSeconds(Math.Min(15,(expires-Stopwatch.GetTimestamp())/(double)Stopwatch.Frequency));
        if(remaining<=TimeSpan.Zero)throw new TimeoutException("Tab creation readiness expired.");
        using var deadline=new CancellationTokenSource(remaining);
        var actualBrowser=browser??throw new InvalidOperationException("The tab browser is unavailable.");
        try{await actualBrowser.WaitForTabCreationAsync(current,deadline.Token);}
        catch(OperationCanceledException)when(deadline.IsCancellationRequested){throw new TimeoutException("The browser did not become ready for tab creation.");}
        var completion=new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var phase=0; // 0 queued,1 actual creation claimed,2 cancelled before creation
        using var cancellation=deadline.Token.Register(()=>{
            if(Interlocked.CompareExchange(ref phase,2,0)==0)completion.TrySetException(new TimeoutException("Tab creation readiness expired."));
        });
        void Reject(){if(Interlocked.CompareExchange(ref phase,2,0)==0)completion.TrySetException(new OperationCanceledException("The tab creation owner was retired."));}
        async void Commit(){
            if(Interlocked.CompareExchange(ref phase,1,0)!=0)return;
            try{
                if(deadline.IsCancellationRequested || Stopwatch.GetTimestamp()>=expires)throw new TimeoutException("Tab creation readiness expired.");
                if(!ReferenceEquals(browser,actualBrowser) || !current())throw new OperationCanceledException("The tab creation owner was retired.");
                var result=await create();completion.TrySetResult(result);
            }catch(Exception error){completion.TrySetException(error);}
        }
        // Do not read coordinator/native state from a timer/continuation
        // thread; the actual admission recheck and create run on its dispatcher.
        if(!dispatcher.TryEnqueue(()=>{if(!TryQueueCreationWork(Commit,Reject))Reject();}))Reject();
        return await completion.Task;
    }
    private bool CurrentOrdinaryTabCreate(string request,Pending admitted,Endpoint sender,InstalledExtension owner,NativeCreationLease lease)
        =>!disposed && bridge.IsCurrentCreationLease(lease) && CurrentOwnedPackage(owner)
        && pending.TryGetValue(request,out var actual) && ReferenceEquals(actual,admitted)
        && endpoints.TryGetValue(sender.DocumentId,out var endpoint) && endpoint==sender && bridge.IsCurrentNativeIdentity(sender.NativeCreation);
    private async void RunTabOperation(string request,Endpoint sender,string method,JsonElement args)
    {
        try {
            if(!bridge.CreationWorkIsCurrent || !bridge.IsCurrentNativeIdentity(sender.NativeCreation) || !pending.ContainsKey(request) || !endpoints.TryGetValue(sender.DocumentId,out var admitted) || admitted!=sender)return;
            if(method is "tabs.executeScript" or "tabs.insertCSS" or "tabs.removeCSS")manager.RequireScriptApiAccess(sender.Id,legacy:true);
            object? result;
            switch(method) {
                case "tabs.insertCSS":RequireOrdinaryScriptTab(sender,args);result=await ExecuteStyle(request,sender,args,remove:false);break;
                case "tabs.removeCSS":RequireOrdinaryScriptTab(sender,args);result=await ExecuteStyle(request,sender,args,remove:true);break;
                case "tabs.executeScript":RequireOrdinaryScriptTab(sender,args);result=await ExecuteScript(request,sender,args);break;
                case "tabs.query":result=QueryTabs(sender,Value(args,"queryInfo")).Select(tab=>TabValue(sender.Id,tab)).ToArray();break;
                case "tabs.get":result=TabValue(sender.Id,VisibleTab(sender.Id,Integer(args,"tabId",-1)));break;
                case "tabs.getCurrent":result=sender.TabId>0?TabValue(sender.Id,VisibleTab(sender.Id,sender.TabId)):null;break;
                case "tabs.create": {
                    var p=Value(args,"createProperties");Keys(p,"url","active","pinned","index","openerTabId","windowId");
                    if(ResolveWindow(sender,Integer(p,"windowId",-2))!=1)throw new NotSupportedException("Ordinary tabs can only be created in the main browser window.");
                    var properties=new ExtensionTabCreate(NavigationUrl(sender,Text(p,"url")),Boolean(p,"active")??true,Boolean(p,"pinned")??false,p.TryGetProperty("index",out _)?Integer(p,"index",-1):null,p.TryGetProperty("openerTabId",out _)?Integer(p,"openerTabId",-1):null);
                    var owner=EnabledExtension(sender.Id);var lease=sender.NativeCreation?.CreationLease??throw new UnauthorizedAccessException();var tabCreatePending=pending[request];
                    var tab=await CreateTabWhenReady(()=>CurrentOrdinaryTabCreate(request,tabCreatePending,sender,owner,lease),tabCreatePending.Expires,()=>browser!.CreateAsync(properties));
                    result=TabValue(sender.Id,tab);break;
                }
                case "tabs.update": {
                    var p=Value(args,"updateProperties");Keys(p,"url","active","pinned","muted");
                    var id=ArgumentTabId(sender,args);_=VisibleTab(sender.Id,id);
                    if(OwnedTab(id) is {} owned) {
                        RequireOwnedActivation(sender.Id,owned,p);result=TabValue(sender.Id,ActivateOwnedBrowserTab(sender.Id,owned));break;
                    }
                    if(PopupTab(id) is {} popup) {
                        Keys(p,"active");if(Boolean(p,"active")!=true)throw new NotSupportedException("Only active:true updates are implemented for owned popup tabs.");
                        _=FocusOwnedWindow(sender.Id,popup.WindowId);result=TabValue(sender.Id,OwnedPopupTab(popup));break;
                    }
                    var tab=await browser!.UpdateAsync(id,new(p.TryGetProperty("url",out _)?NavigationUrl(sender,Text(p,"url")):null,Boolean(p,"active"),Boolean(p,"pinned"),Boolean(p,"muted")));
                    result=TabValue(sender.Id,tab);break;
                }
                case "tabs.remove": {
                    var ids=TabIds(args);foreach(var id in ids)_=VisibleTab(sender.Id,id);
                    if(ids.Any(id=>OwnedTab(id)!=null))throw new NotSupportedException("Removing owned browser tabs through tabs.remove is not implemented.");
                    foreach(var id in ids){bridge.RequireCurrentCreationWork();if(PopupTab(id) is {} popup)await windowBrowser!.ClosePopupAsync(popup.WindowId);else await browser!.RemoveAsync(id);}
                    result=null;break;
                }
                case "tabs.reload": {
                    var p=Value(args,"reloadProperties");Keys(p,"bypassCache");var id=ArgumentTabId(sender,args);_=VisibleTab(sender.Id,id);
                    if(PopupTab(id)!=null || OwnedTab(id)!=null)throw new NotSupportedException("Owned extension UI reload is not implemented.");
                    await browser!.ReloadAsync(id,Boolean(p,"bypassCache")??false);result=null;break;
                }
                case "tabs.move": {
                    var p=Value(args,"moveProperties");Keys(p,"index","windowId");if(ResolveWindow(sender,Integer(p,"windowId",1))!=1)throw new NotSupportedException();
                    var ids=TabIds(args);foreach(var id in ids){_=VisibleTab(sender.Id,id);if(PopupTab(id)!=null || OwnedTab(id)!=null)throw new NotSupportedException("Moving owned extension UI tabs is not implemented.");}
                    var moved=await browser!.MoveAsync(ids,Integer(p,"index",-1));result=moved.Select(tab=>TabValue(sender.Id,tab)).ToArray();break;
                }
                case "tabs.sendMessage": {
                    var options=Value(args,"options");Keys(options,"frameId","documentId");var receivers=await ContentReceivers(sender.Id,Target(args,options),includeOwnedPages:true);
                    if(disposed || !pending.TryGetValue(request,out var operation))return;
                    var message=Value(args,"message");foreach(var receiver in receivers){operation.Receivers.Add(receiver);bridge.SendEvent(new {target=receiver.Target,type="runtime.message",requestId=request,message,sender=SenderValue(sender)});}Schedule();return;
                }
                default:throw new NotSupportedException("This tab API is not implemented.");
            }
            if(!disposed)Reply(request,result,null);
        }catch(Exception error){if(!disposed)Reply(request,null,error is OperationCanceledException?"The tab operation was cancelled.":error.Message,failure:error is NoContentReceiverException?PendingFailure.NoReceiver:PendingFailureForException(error));}
    }
    private void RequireOrdinaryScriptTab(Endpoint sender,JsonElement args)
    {
        var id=ArgumentTabId(sender,args);_=VisibleTab(sender.Id,id);
        if(PopupTab(id)!=null || OwnedTab(id)!=null)throw new NotSupportedException("Ordinary script and stylesheet injection cannot target owned extension UI.");
    }
    private bool QueryUrlMatches(string ownerId,string pattern,ExtensionBrowserTab tab)
    {
        if(OwnedTab(tab.Id) is {} owned)return owned.Owner.Id==ownerId && Uri.TryCreate(pattern,UriKind.Absolute,out var wanted) && Uri.TryCreate(tab.Url,UriKind.Absolute,out var current) && wanted.AbsoluteUri==current.AbsoluteUri;
        if(PopupTab(tab.Id) is {} popup) {
            // Our private resource origin includes a port and secret path. The
            // manifest host matcher deliberately has no authority over it.
            return popup.Owner.Id==ownerId && Uri.TryCreate(pattern,UriKind.Absolute,out var expected) && Uri.TryCreate(tab.Url,UriKind.Absolute,out var actual) && expected.AbsoluteUri==actual.AbsoluteUri;
        }
        return ExtensionManager.Matches(pattern,tab.Url);
    }
    private IEnumerable<ExtensionBrowserTab> QueryTabs(Endpoint sender,JsonElement query)
    {
        var id=sender.Id;
        Keys(query,"active","currentWindow","lastFocusedWindow","windowId","windowType","pinned","audible","muted","discarded","status","title","url","index","highlighted");
        var tabs=VisibleTabs(id);
        if(Boolean(query,"currentWindow") is {} current){var currentId=CurrentWindow(sender);tabs=tabs.Where(tab=>(tab.WindowId==currentId)==current);}
        if(Boolean(query,"lastFocusedWindow") is {} focused){var focusedId=windowBrowser?.LastFocusedWindowId??1;tabs=tabs.Where(tab=>(tab.WindowId==focusedId)==focused);}
        if(query.ValueKind==JsonValueKind.Object && query.TryGetProperty("windowId",out var requested) && requested.ValueKind!=JsonValueKind.Null){var window=ResolveWindow(sender,Integer(query,"windowId",0));tabs=tabs.Where(tab=>tab.WindowId==window);}
        var type=Text(query,"windowType");if(type!="")tabs=tabs.Where(tab=>(tab.WindowId==1?"normal":"popup")==type);
        foreach(var property in new[]{"active","highlighted","pinned","audible","muted","discarded"})if(Boolean(query,property) is {} expected)tabs=tabs.Where(tab=>(property switch {"active" or "highlighted"=>tab.Active,"pinned"=>tab.Pinned,"audible"=>tab.Audible,"muted"=>tab.Muted,_=>tab.Discarded})==expected);
        if(Integer(query,"index",-1) is >=0 and var index)tabs=tabs.Where(tab=>tab.Index==index);
        var status=Text(query,"status");if(status!="")tabs=tabs.Where(tab=>tab.Status==status);
        var title=Text(query,"title");if(title!="")tabs=tabs.Where(tab=>CanReadTab(id,tab) && Glob(title,tab.Title));
        var urls=Value(query,"url");if(urls.ValueKind!=JsonValueKind.Null){var patterns=urls.ValueKind==JsonValueKind.Array?urls.EnumerateArray().Select(value=>value.GetString()!).ToArray():[urls.GetString()!];tabs=tabs.Where(tab=>CanReadTab(id,tab) && patterns.Any(pattern=>QueryUrlMatches(id,pattern,tab)));}
        return tabs;
    }
    private static bool Glob(string pattern,string value)
    {
        int p=0,v=0,star=-1,retry=0;while(v<value.Length){if(p<pattern.Length && pattern[p]==value[v]){p++;v++;}else if(p<pattern.Length && pattern[p]=='*'){star=p++;retry=v;}else if(star>=0){p=star+1;v=++retry;}else return false;}while(p<pattern.Length && pattern[p]=='*')p++;return p==pattern.Length;
    }
    private void SignalContentChanged(){var old=contentChanged;contentChanged=new(TaskCreationOptions.RunContinuationsAsynchronously);old.TrySetResult(true);}
    private async Task<Endpoint[]> ContentReceivers(string extension,TabTarget target,bool includeOwnedPages=false)
    {
        var deadline=Stopwatch.GetTimestamp()+Stopwatch.Frequency*15;
        while(!disposed) {
            var changed=contentChanged.Task;var owned=includeOwnedPages?OwnedTab(target.TabId):null;
            var tab=owned==null?Tab(target.TabId):VisibleTab(extension,target.TabId);
            // Snapshot delegates can retire/replace the entry synchronously.
            // Bind this iteration to the exact actual owned-tab object, not an
            // ID/URL that could identify another document after replacement.
            if(owned!=null && (!ReferenceEquals(OwnedTab(target.TabId),owned) || !LiveOwnedBrowserTab(owned)))throw new KeyNotFoundException("The tab is no longer open.");
            if(tab.Discarded)throw new NoContentReceiverException();
            // tabs.sendMessage can address a real own extension page in a tab.
            // Keep its privileged options role and authenticated endpoint;
            // neither popup roots nor opaque native E participants are content
            // endpoints. tabs.connect retains its original content-only path.
            var all=endpoints.Values.Where(value=>value.Id==extension && value.TabId==target.TabId
                && (owned==null?value.Role=="content":value.Role=="options" && value.Epoch==owned.Epoch && TrustedOwnedBrowserTab(value) && bridge.IsCurrentNativeIdentity(value.NativeCreation))
                && (target.FrameId==null || value.BrowserFrameId==target.FrameId) && (target.DocumentId==null || value.DocumentId==target.DocumentId)).ToArray();
            var ready=all.Where(value=>contentReady.Contains(value.DocumentId)).ToArray();if(ready.Length>0)return ready;
            if(tab.Discarded || tab.Status!="loading" && all.Length==0)throw new NoContentReceiverException();
            var remaining=TimeSpan.FromSeconds((deadline-Stopwatch.GetTimestamp())/(double)Stopwatch.Frequency);if(remaining<=TimeSpan.Zero)break;
            await changed.WaitAsync(remaining);
        }
        throw new InvalidOperationException("The content-script receiver did not become ready.");
    }
    internal void BrowserEvent(string name,object?[] arguments)
    {
        QueueBrowserEvent(name,arguments,null);
    }
    private void QueueBrowserEvent(string name,object?[] arguments,InstalledExtension? owner)
    {
        if(!tabEventNames.Contains(name) && !windowLifecycleNames.Contains(name))return;var notification=new BrowserNotification(name,arguments.ToArray(),owner,bridge.CaptureCreationLease());
        Queue(()=>{
            if(name=="onRemoved" && arguments.FirstOrDefault() is int removed)foreach(var key in actionStates.Keys.Where(key=>key.Tab==removed).ToArray())actionStates.Remove(key);
            SignalContentChanged();foreach(var extension in manager.Installed.Where(value=>value.Enabled && value.Unsupported.Length==0)) {
                if(owner!=null && !ReferenceEquals(extension,owner))continue;
                var initializing=backgrounds.TryGetValue(extension.Id,out var background) && !background.Ready.Task.IsCompleted;
                var interested=backgroundTabInterests.TryGetValue(extension.Id,out var names) && names.Contains(name) || tabListeners.TryGetValue((extension.Id,name),out var listeners) && listeners.Count!=0;
                if(!initializing && !interested)continue;
                if(!browserEvents.TryGetValue(extension.Id,out var queue))browserEvents[extension.Id]=queue=[];
                if(queue.Count>=256){Log.Write("Extension tab event queue reached quota");continue;}
                queue.Enqueue(notification);DrainBrowserEvents(extension.Id);
            }
            Schedule();
        });
    }
    private async void DrainBrowserEvents(string id)
    {
        if(!browserEventDraining.Add(id))return;
        try {
            while(!disposed && browserEvents.TryGetValue(id,out var queue) && queue.TryPeek(out var notification)) {
                if(!bridge.IsCurrentCreationLease(notification.Creation)){queue.Dequeue();continue;}
                if(!manager.Installed.Any(value=>value.Id==id && value.Enabled && value.Unsupported.Length==0)){browserEvents.Remove(id);break;}
                if(notification.Owner!=null && !manager.Installed.Any(value=>ReferenceEquals(value,notification.Owner) && value.Enabled && value.Unsupported.Length==0)){queue.Dequeue();continue;}
                if(backgroundTabInterests.TryGetValue(id,out var names) && names.Contains(notification.Name) || backgrounds.TryGetValue(id,out var starting) && !starting.Ready.Task.IsCompleted) {
                    try{await EnsureBackground(id).Ready.Task.WaitAsync(TimeSpan.FromSeconds(15));}catch{ }
                }
                if(disposed || !browserEvents.TryGetValue(id,out var current) || !ReferenceEquals(queue,current))break;
                if(notification.Owner!=null && !manager.Installed.Any(value=>ReferenceEquals(value,notification.Owner) && value.Enabled && value.Unsupported.Length==0)){queue.Dequeue();continue;}
                if(tabListeners.TryGetValue((id,notification.Name),out var listeners))foreach(var endpoint in listeners.Where(value=>endpoints.ContainsKey(value.DocumentId)).ToArray()) {
                    var args=notification.Arguments.Select(value=>value is ExtensionBrowserTab tab?TabValue(id,tab):value is ExtensionBrowserWindow window?WindowValue(id,window):value).ToArray();
                    if(notification.Name=="onUpdated" && notification.Arguments[2] is ExtensionBrowserTab updated && !CanReadTab(id,updated) && args[1] is Dictionary<string,object?> changes)args[1]=changes.Where(pair=>pair.Key is not ("url" or "title" or "favIconUrl")).ToDictionary(pair=>pair.Key,pair=>pair.Value);
                    var windowEvent=windowLifecycleNames.Contains(notification.Name);
                    bridge.SendEvent(new {target=endpoint.Target,type=windowEvent?"windows.event":"tabs.event",name=windowEvent?notification.Name[8..]:notification.Name,args});
                }
                queue.Dequeue();if(queue.Count==0)browserEvents.Remove(id);Touch(id);
            }
        }catch(Exception error){Log.Write("Extension tab event: "+error.GetType().Name);browserEvents.Remove(id);}
        finally{browserEventDraining.Remove(id);Schedule();if(!disposed && browserEvents.TryGetValue(id,out var remaining) && remaining.Count!=0)Queue(()=>DrainBrowserEvents(id));}
    }
    private bool HasQueuedBrowserEvents(string id)=>browserEventDraining.Contains(id) || browserEvents.TryGetValue(id,out var queue) && queue.Count!=0;
    private void RemoveBrowserEndpoint(Endpoint endpoint){foreach(var listeners in tabListeners.Values)listeners.Remove(endpoint);}
    private void ReconcileBrowserRuntime(Dictionary<string,InstalledExtension> enabled)
    {
        initializedBackgrounds.RemoveWhere(id=>!enabled.ContainsKey(id));
        foreach(var key in tabListeners.Keys.Where(key=>!enabled.ContainsKey(key.Id)).ToArray())tabListeners.Remove(key);
        foreach(var id in backgroundTabInterests.Keys.Where(id=>!enabled.ContainsKey(id)).ToArray())backgroundTabInterests.Remove(id);
        foreach(var id in browserEvents.Keys.Where(id=>!enabled.ContainsKey(id)).ToArray())browserEvents.Remove(id);
    }
    private void DisposeBrowserRuntime(){browser=null;contentChanged.TrySetCanceled();contentReady.Clear();initializedBackgrounds.Clear();portTargets.Clear();tabListeners.Clear();backgroundTabInterests.Clear();browserEvents.Clear();browserEventDraining.Clear();}
}
