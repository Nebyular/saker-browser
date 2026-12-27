using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace SakerBrowser.Extensions;

internal sealed partial class ExtensionRuntimeCoordinator
{
    private sealed record ScriptFrame(string FrameId,string NavigationId,int BrowserFrameId,string Url,string EffectiveUrl,string NativeFrameId,string NativeDocumentId,string NativeGeneration)
    {
        internal string? DocumentId;
        internal string? NativeAuthorityKey;
    }
    private sealed class ScriptGrant(string token,string id,EngineTab tab,string pageId)
    {
        internal readonly string Token=token,Id=id,PageId=pageId;
        internal readonly EngineTab Tab=tab;
        internal readonly IntPtr Page=tab.Page;
        internal readonly Dictionary<string,ScriptFrame> Frames=[];
    }
    private sealed class ScriptOperation(string token,string request,Endpoint sender,InstalledExtension owner,EngineTab tab,bool legacy,bool style=false,bool removeStyle=false)
    {
        internal readonly string Token=token,Request=request,Id=sender.Id;
        internal readonly Endpoint Sender=sender;
        internal readonly InstalledExtension Owner=owner;
        internal readonly bool Legacy=legacy,Style=style,RemoveStyle=removeStyle;
        internal readonly Dictionary<string,ScriptFrame> Frames=[];
        // Frames whose own process asked for, and got, leave to run this script.
        internal readonly HashSet<string> Admitted=new(StringComparer.Ordinal);
        internal readonly EngineTab Tab=tab;
        internal readonly IntPtr Page=tab.Page;
        internal readonly long Generation=tab.DocumentGeneration,Expires=Stopwatch.GetTimestamp()+IdleTicks;
        internal readonly TaskCompletionSource<JsonElement> Snapshot=new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource<JsonElement> Result=new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal string PageId="";
        internal bool Executing;
    }
    private readonly Dictionary<string,ScriptOperation> scriptOperations=[];
    private readonly Dictionary<string,ScriptGrant> scriptGrants=[];
    private static readonly UTF8Encoding scriptUtf8=new(false,true);

    internal bool HasInjection(EngineTab tab)=>scriptOperations.Values.Any(operation=>ReferenceEquals(operation.Tab,tab));
    private bool Current(ScriptOperation operation)=>bridge.CreationWorkIsCurrent && !operation.Tab.Closed && !operation.Tab.RendererTerminated && operation.Tab.Error=="" && operation.Tab.Page==operation.Page && operation.Tab.DocumentGeneration==operation.Generation;
    private static string ScriptText(JsonElement value,string name,int limit)
    {
        if(!value.TryGetProperty(name,out var property) || property.ValueKind!=JsonValueKind.String)throw new ArgumentException("Expected script text.");
        var text=property.GetString()!;
        if(text.Length>limit || text.Contains('\0') || scriptUtf8.GetByteCount(text)>limit)throw new ArgumentException("Script text exceeds its quota or contains NUL.");
        return text;
    }
    // This starts only after returning the JS pending token. Neither browser
    // snapshot reads nor native frame inspection occurs inside sync bundle IPC.
    private async Task<object> ExecuteScript(string request,Endpoint sender,JsonElement args)
    {
        manager.RequireScriptApiAccess(sender.Id,legacy:true);
        Keys(args,"tabId","details");var details=Value(args,"details");
        if(details.ValueKind!=JsonValueKind.Object)throw new ArgumentException("Script details are required.");
        Keys(details,"code","file","allFrames","frameId","matchAboutBlank","runAt");
        var code=details.TryGetProperty("code",out _);var file=details.TryGetProperty("file",out _);
        if(code==file)throw new ArgumentException("Specify exactly one of code and file.");
        var source=code?ScriptText(details,"code",1024*1024):manager.ReadInjectionSource(sender.Id,ScriptText(details,"file",2048));
        var sourceUrl="fluent-extension://"+sender.Id+"/"+(file?details.GetProperty("file").GetString():"executeScript.js");
        var allFrames=Boolean(details,"allFrames")??false;var about=Boolean(details,"matchAboutBlank")??false;
        var frame=details.TryGetProperty("frameId",out _)?Integer(details,"frameId",-1):0;
        if(frame<0 || allFrames && details.TryGetProperty("frameId",out _))throw new ArgumentException("Invalid or combined frame selection.");
        var runAt=details.TryGetProperty("runAt",out _)?ScriptText(details,"runAt",32):"document_idle";
        if(runAt is not ("document_start" or "document_end" or "document_idle"))throw new ArgumentException("Invalid script phase.");
        return await ExecuteScriptSources(request,sender,ArgumentTabId(sender,args),[(source,sourceUrl)],allFrames,allFrames?null:[frame],about,runAt,legacy:true);
    }
    // MV2 and scripting share native frame/document grants. Files remain
    // separate evaluations so top-level lexical bindings have normal script
    // semantics and the final file supplies each frame's result.
    private async Task<object> ExecuteScriptSources(string request,Endpoint sender,int tabId,IReadOnlyList<(string Source,string Url)> sources,bool allFrames,int[]? frameIds,bool about,string runAt,bool legacy)
    {
        manager.RequireScriptApiAccess(sender.Id,legacy);
        var target=host.ExtensionScriptTarget(tabId);
        if(scriptOperations.Count>=128)throw new InvalidOperationException("Too many extension scripts are pending.");
        var operation=new ScriptOperation(Token(),request,sender,EnabledExtension(sender.Id),target,legacy);scriptOperations.Add(operation.Token,operation);Schedule();
        try {
            var selection=new Dictionary<string,object?>{{"allFrames",allFrames},{"matchAboutBlank",about}};if(!allFrames)selection["frameIds"]=(frameIds??[0]).Select(value=>RendererFrameId(target,value)).ToArray();
            bridge.SendToPage(operation.Page,"FluentExtensions.InspectFrames",new {operationId=operation.Token,id=sender.Id,selection});
            var snapshot=await operation.Snapshot.Task;
            if(!Current(operation) || !pending.ContainsKey(request))throw new OperationCanceledException("The script target changed.");
            manager.RequireScriptApiAccess(sender.Id,legacy);
            if(Boolean(snapshot,"complete")!=true)throw new InvalidOperationException("The native frame tree is incomplete.");
            var frameList=snapshot.GetProperty("frames");
            if(frameList.ValueKind!=JsonValueKind.Array || frameList.GetArrayLength() is <1 or >64)throw new InvalidDataException("Invalid native script targets.");
            var targets=new List<ScriptFrame>();var seen=new HashSet<string>();var numbers=new HashSet<int>();
            foreach(var value in frameList.EnumerateArray()) {
                var item=new ScriptFrame(Text(value,"frameId"),Text(value,"navigationId"),Integer(value,"browserFrameId",-1),Text(value,"url"),Text(value,"effectiveUrl"),NativeCreationIdentity.Decimal(value,"nativeFrameId"),NativeCreationIdentity.RequiredString(value,"nativeDocumentId",128),NativeCreationIdentity.Decimal(value,"nativeGeneration"));
                if(item.FrameId=="" || item.NavigationId=="" || item.BrowserFrameId<0 || item.EffectiveUrl=="" || !seen.Add(item.FrameId) || !numbers.Add(item.BrowserFrameId) || !allFrames && !(frameIds??[0]).Contains(PublicFrameId(target,item.NativeFrameId,item.BrowserFrameId==0)))throw new InvalidDataException("Invalid native frame identity.");
                // As in Firefox, a call for all frames runs where the extension has access.
                if(!manager.HasHostPermission(sender.Id,item.EffectiveUrl,target.ExtensionTabId)){if(allFrames)continue;throw new UnauthorizedAccessException("The extension has no host permission for a selected frame.");}
                RequireCommittedMainFrame(sender.Id,target,item.BrowserFrameId,item.EffectiveUrl);
                targets.Add(item);
                operation.Frames.Add(item.FrameId,item);
            }
            if(targets.Count==0)throw new UnauthorizedAccessException("The extension has no host permission for any frame.");
            if(!allFrames && targets.Count!=(frameIds??[0]).Length)throw new InvalidDataException("Incomplete native frame selection.");
            // One stable grant per native tab page preserves existing world
            // bindings, ports and timers across later injections. Script result
            // settlement is not a rollback of script effects or API authority.
            var grant=scriptGrants.Values.SingleOrDefault(value=>value.Id==sender.Id && ReferenceEquals(value.Tab,target) && value.Page==operation.Page);
            if(grant==null){if(scriptGrants.Count>=4096)throw new InvalidOperationException("Too many extension script grants.");grant=new(Token(),sender.Id,target,operation.PageId);scriptGrants.Add(grant.Token,grant);}
            if(grant.PageId!=operation.PageId)throw new InvalidDataException("Native page identity changed.");
            if(scriptGrants.Values.Sum(value=>value.Frames.Count)+targets.Count(value=>!grant.Frames.ContainsKey(value.FrameId))>4096)throw new InvalidOperationException("Too many dynamic extension frames.");
            foreach(var item in targets)if(!grant.Frames.TryGetValue(item.FrameId,out var prior) || prior.NavigationId!=item.NavigationId)grant.Frames[item.FrameId]=item;
            operation.Executing=true;
            bridge.SendToPage(operation.Page,"FluentExtensions.ExecuteScript",new {operationId=operation.Token,id=sender.Id,grantId=grant.Token,targets=targets.Select(value=>new {frameId=value.FrameId,navigationId=value.NavigationId,browserFrameId=value.BrowserFrameId}).ToArray(),sources=sources.Select(value=>new {source=value.Source,sourceUrl=value.Url}).ToArray(),runAt,matchAboutBlank=about});
            var reply=await operation.Result.Task;
            if(!Current(operation) || !pending.ContainsKey(request))throw new OperationCanceledException("The script document changed.");
            var results=reply.GetProperty("results");
            if(results.ValueKind!=JsonValueKind.Array || results.GetArrayLength()!=targets.Count)throw new InvalidDataException("Incomplete script results.");
            var wire=new List<JsonElement>();var returned=new HashSet<string>();
            foreach(var value in results.EnumerateArray()) {
                var frameId=Text(value,"frameId");var number=Integer(value,"browserFrameId",-1);
                if(!returned.Add(frameId) || !targets.Any(target=>target.FrameId==frameId && target.BrowserFrameId==number) || !operation.Admitted.Contains(frameId) || (Boolean(value,"undefinedMarker")==true)==value.TryGetProperty("value",out _))throw new InvalidDataException("Invalid native script result.");
                wire.Add(WithFrameId(value,PublicFrameId(target,targets.First(item=>item.FrameId==frameId).NativeFrameId,number==0)));
            }
            return wire.ToArray();
        } finally {scriptOperations.Remove(operation.Token);Touch(sender.Id,parentApi:true);Schedule();}
    }
    // The page's process reports the frame addresses. For the main frame the
    // browser knows the real one, so the two must agree before any extension
    // source is sent. A subframe's address can only come from its process.
    private void RequireCommittedMainFrame(string id,EngineTab target,int browserFrameId,string effectiveUrl)
    {
        if(browserFrameId!=0)return;
        var committed=target.Committed;
        // These documents take their origin from the page that opened them.
        if(committed.Length==0 || committed.StartsWith("about:",StringComparison.OrdinalIgnoreCase) || committed.StartsWith("blob:",StringComparison.OrdinalIgnoreCase))return;
        if(!manager.HasHostPermission(id,committed,target.ExtensionTabId) || !SameOrigin(effectiveUrl,committed))throw new UnauthorizedAccessException("The page changed or is not available to this extension.");
    }
    private bool InjectionNotification(string name,JsonElement data)
    {
        if(name=="FluentExtensions.FrameGone") {
            // A selected runAt target can disappear before an isolated world
            // was created. This independent native retirement closes that
            // reservation too; PageGone alone covers only installed contexts.
            var retiredPageId=Text(data,"pageId");var frameId=Text(data,"frameId");var navigation=Text(data,"navigationId");
            foreach(var grant in scriptGrants.Values.Where(value=>value.PageId==retiredPageId))
                if(grant.Frames.TryGetValue(frameId,out var frame) && frame.NavigationId==navigation)grant.Frames.Remove(frameId);
            return true;
        }
        if(name=="FluentExtensions.PageGone") {
            var grantId=Text(data,"grantId");var frameId=Text(data,"frameId");
            if(scriptGrants.TryGetValue(grantId,out var grant) && grant.Id==Text(data,"id") && grant.PageId==Text(data,"pageId") && grant.Frames.TryGetValue(frameId,out var frame) && frame.NavigationId==Text(data,"navigationId"))grant.Frames.Remove(frameId);
            return false;
        }
        if(name is not ("FluentExtensions.FrameSnapshot" or "FluentExtensions.ScriptResult"))return false;
        var token=Text(data,"operationId");
        if(!scriptOperations.TryGetValue(token,out var operation) || operation.Id!=Text(data,"id"))return true;
        if(!Current(operation)){CancelInjection(operation,"Script target is no longer current.");return true;}
        var pageId=Text(data,"pageId");
        if(pageId=="" || operation.PageId!="" && operation.PageId!=pageId){CancelInjection(operation,"Native script page identity changed.");return true;}
        if(name=="FluentExtensions.FrameSnapshot")operation.PageId=pageId;
        var completion=name=="FluentExtensions.FrameSnapshot"?operation.Snapshot:operation.Result;
        var error=Text(data,"error");
        if(error!="")completion.TrySetException(new InvalidOperationException(error));else completion.TrySetResult(data.Clone());
        return true;
    }
    private void AuthorizeInjection(Endpoint endpoint)
    {
        if(!scriptGrants.TryGetValue(endpoint.GrantId,out var grant) || grant.Id!=endpoint.Id || grant.PageId!=endpoint.PageId || grant.Tab.ExtensionTabId!=endpoint.TabId || grant.Tab.Closed || grant.Tab.RendererTerminated || grant.Tab.Page!=grant.Page || !grant.Frames.TryGetValue(endpoint.FrameId,out var frame) || frame.NavigationId!=endpoint.NavigationId || frame.BrowserFrameId!=endpoint.BrowserFrameId || frame.DocumentId!=null && frame.DocumentId!=endpoint.DocumentId
            || endpoint.NativeCreation is not {} native || frame.NativeFrameId!=native.TargetFrameId || frame.NativeDocumentId!=native.TargetDocumentId || frame.NativeGeneration!=native.TargetGeneration
            || frame.NativeAuthorityKey!=null && frame.NativeAuthorityKey!=native.AuthorityKey
            || !manager.HasHostPermission(endpoint.Id,endpoint.EffectiveUrl,endpoint.TabId))throw new UnauthorizedAccessException("The dynamic extension document is not authorized.");
        // The native adapter supplies the current effective URL and independently
        // checks its principal. SPA/history changes may update that URL while the
        // native navigation and isolated-world document identities stay fixed.
        frame.DocumentId=endpoint.DocumentId;
        frame.NativeAuthorityKey=native.AuthorityKey;
    }
    // Private native callback, authenticated by HostBridge before dispatch. It
    // admits one pending operation against its captured target; it neither
    // creates an API endpoint nor changes already initialized world lifetimes.
    internal void AuthorizeScriptExecution(JsonElement request,NativeCreationIdentity native)
    {
        var args=Value(request,"args");StyleKeys(args,"operationId");
        var token=Text(args,"operationId");
        if(!scriptOperations.TryGetValue(token,out var operation) || !operation.Executing || !Current(operation)
            || !pending.TryGetValue(operation.Request,out var awaiting) || awaiting.Sender!=operation.Sender
            || !endpoints.TryGetValue(operation.Sender.DocumentId,out var sender) || sender!=operation.Sender
            || !bridge.IsCurrentNativeIdentity(sender.NativeCreation) || !bridge.IsCurrentNativeIdentity(native)
            || !manager.Installed.Any(value=>ReferenceEquals(value,operation.Owner) && value.Enabled && value.Unsupported.Length==0)
            || Text(request,"id")!=operation.Id || Text(request,"role")!="content" || native.Role!=2
            || Text(request,"pageId")!=operation.PageId || Integer(request,"tabId",-1)!=operation.Tab.ExtensionTabId
            || !operation.Frames.TryGetValue(Text(request,"frameId"),out var frame)
            || frame.NavigationId!=Text(request,"navigationId") || frame.BrowserFrameId!=Integer(request,"browserFrameId",-1)
            || frame.NativeFrameId!=native.TargetFrameId || frame.NativeDocumentId!=native.TargetDocumentId || frame.NativeGeneration!=native.TargetGeneration
            || frame.NativeAuthorityKey!=null && frame.NativeAuthorityKey!=native.AuthorityKey)
            throw new UnauthorizedAccessException("The script execution target is no longer current.");
        manager.RequireScriptApiAccess(operation.Id,operation.Legacy);
        if(operation.Style)manager.RequireStyleAccess(operation.Id,operation.RemoveStyle);
        if(!manager.HasHostPermission(operation.Id,native.EffectiveUrl,operation.Tab.ExtensionTabId))throw new UnauthorizedAccessException("The script execution website grant changed.");
        RequireCommittedMainFrame(operation.Id,operation.Tab,frame.BrowserFrameId,native.EffectiveUrl);
        frame.NativeAuthorityKey=native.AuthorityKey;operation.Admitted.Add(frame.FrameId);
    }
    private void RemoveInjectionEndpoint(Endpoint endpoint)
    {
        foreach(var grant in scriptGrants.Values.Where(value=>value.Id==endpoint.Id && value.PageId==endpoint.PageId))
            if(grant.Frames.TryGetValue(endpoint.FrameId,out var frame) && frame.DocumentId==endpoint.DocumentId)grant.Frames.Remove(endpoint.FrameId);
    }
    private void CancelInjection(ScriptOperation operation,string reason)
    {
        if(!scriptOperations.Remove(operation.Token))return;
        // Settle managed state immediately; send cancellation only after leaving
        // the current native callback and only while the original WKPage lives.
        var error=new OperationCanceledException(reason);operation.Snapshot.TrySetException(error);operation.Result.TrySetException(error);
        Queue(()=>{if(!operation.Tab.Closed && operation.Tab.Page==operation.Page)bridge.SendToPage(operation.Page,"FluentExtensions.CancelScript",new {operationId=operation.Token,id=operation.Id});});
    }
    internal void CancelInjections(EngineTab tab,string reason)
    {
        foreach(var operation in scriptOperations.Values.Where(value=>ReferenceEquals(value.Tab,tab)).ToArray())CancelInjection(operation,reason);
        // A requested/provisional navigation can be refused by beforeunload.
        // Its existing isolated world must retain authority. The native PageGone
        // and navigation tokens retire actual documents; managed generation is
        // deliberately used only to cancel the in-flight operation above.
        if(tab.Closed || tab.RendererTerminated || tab.Page==IntPtr.Zero)
            foreach(var grant in scriptGrants.Values.Where(value=>ReferenceEquals(value.Tab,tab)).ToArray())scriptGrants.Remove(grant.Token);
        Schedule();
    }
    private void ReconcileInjections(Dictionary<string,InstalledExtension> enabled)
    {
        foreach(var operation in scriptOperations.Values.Where(value=>!enabled.ContainsKey(value.Id)).ToArray())CancelInjection(operation,"The extension was disabled.");
        foreach(var grant in scriptGrants.Values.Where(value=>!enabled.ContainsKey(value.Id)).ToArray())scriptGrants.Remove(grant.Token);
    }
    private void DisposeInjections()
    {
        foreach(var operation in scriptOperations.Values.ToArray())CancelInjection(operation,"The browser is closing.");scriptGrants.Clear();
    }
}
