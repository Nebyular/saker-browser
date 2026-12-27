using System.Text;
using System.Text.Json;

namespace SakerBrowser.Extensions;

internal sealed partial class ExtensionRuntimeCoordinator
{
    private static void StyleKeys(JsonElement element,params string[] names)
    {
        Keys(element,names);
        if(element.ValueKind==JsonValueKind.Object && element.EnumerateObject().Select(property=>property.Name).Distinct(StringComparer.Ordinal).Count()!=element.EnumerateObject().Count())throw new ArgumentException("Duplicate CSS operation properties.");
    }
    // The tabs service calls this only after acknowledging the pending token.
    // CSS uses the shared bounded native operation/expiry/activity machinery;
    // it never installs a content API grant solely to mutate engine styles.
    private async Task<object?> ExecuteStyle(string request,Endpoint sender,JsonElement args,bool remove)
    {
        manager.RequireScriptApiAccess(sender.Id,legacy:true);
        if(!host.SupportsExtensionStyles)throw new NotSupportedException("The loaded engine has no extension-style V1 backend.");
        manager.RequireStyleAccess(sender.Id,remove);
        StyleKeys(args,"tabId","details");var details=Value(args,"details");
        if(details.ValueKind!=JsonValueKind.Object)throw new ArgumentException("CSS details are required.");
        StyleKeys(details,"code","file","allFrames","frameId","matchAboutBlank","runAt","cssOrigin");
        var code=details.TryGetProperty("code",out var sourceValue);var file=details.TryGetProperty("file",out var fileValue);
        if(code==file)throw new ArgumentException("Specify exactly one CSS code or file source.");
        var value=code?sourceValue:fileValue;if(value.ValueKind!=JsonValueKind.String)throw new ArgumentException("CSS source must be a string.");
        var server=Server(sender.Id);
        var reference=file?ExtensionManager.ResolveStyleResourcePath(sender.Url,server.BaseUrl,value.GetString()!,server.NativePrivateOrigin?sender.Id:null):value.GetString()!;
        var allFrames=Boolean(details,"allFrames")??false;var about=Boolean(details,"matchAboutBlank")??false;
        var frame=details.TryGetProperty("frameId",out _)?Integer(details,"frameId",-1):0;
        if(frame<0 || allFrames && details.TryGetProperty("frameId",out _))throw new ArgumentException("Invalid or combined CSS frame selection.");
        var runAt=details.TryGetProperty("runAt",out _)?ScriptText(details,"runAt",32):"document_idle";
        if(runAt is not ("document_start" or "document_end" or "document_idle"))throw new ArgumentException("Invalid CSS phase.");
        var cssOrigin=details.TryGetProperty("cssOrigin",out _)?ScriptText(details,"cssOrigin",32).ToLowerInvariant():"author";
        uint origin=cssOrigin switch {"author"=>0,"user"=>1,_=>throw new ArgumentException("Invalid CSS origin.")};
        // Capture the default tab and its document before yielding for file I/O.
        // The existing operation also prevents discard while preparation waits;
        // a later active-tab change must never retarget this request.
        return await ExecuteStyleSource(request,sender,ArgumentTabId(sender,args),reference,file,allFrames,allFrames?null:[frame],about,runAt,origin,remove,legacy:true);
    }
    private async Task<object?> ExecuteStyleSource(string request,Endpoint sender,int tabId,string reference,bool file,bool allFrames,int[]? frameIds,bool about,string runAt,uint origin,bool remove,bool legacy)
    {
        manager.RequireScriptApiAccess(sender.Id,legacy);
        var server=Server(sender.Id);
        var target=host.ExtensionScriptTarget(tabId);
        if(scriptOperations.Count>=128)throw new InvalidOperationException("Too many extension page operations are pending.");
        var operation=new ScriptOperation(Token(),request,sender,EnabledExtension(sender.Id),target,legacy,style:true,removeStyle:remove);scriptOperations.Add(operation.Token,operation);Schedule();
        try {
            var source=await manager.ReadStyleSourceAsync(sender.Id,reference,file,remove);
            if(!Current(operation) || !pending.ContainsKey(request))throw new OperationCanceledException("The CSS target changed during source preparation.");
            manager.RequireScriptApiAccess(sender.Id,legacy);
            manager.RequireStyleAccess(sender.Id,remove);
            var sourceUrl=source.IsFile?server.ResourceUrl(source.RelativePath!):"data:text/css,";
            // V1 adds a fixed owner/origin/sheet fragment. Leave room below its
            // 4096-character key bound, and never accept a caller-supplied base URL.
            if(sourceUrl.Length>4000 || Encoding.UTF8.GetByteCount(sourceUrl)>4000)throw new InvalidDataException("CSS source URL exceeds the V1 key limit.");
            var selection=new Dictionary<string,object?>{{"allFrames",allFrames},{"matchAboutBlank",about}};if(!allFrames)selection["frameIds"]=(frameIds??[0]).Select(value=>RendererFrameId(target,value)).ToArray();
            bridge.SendToPage(operation.Page,"FluentExtensions.InspectFrames",new {operationId=operation.Token,id=sender.Id,selection});
            var snapshot=await operation.Snapshot.Task;
            if(!Current(operation) || !pending.ContainsKey(request))throw new OperationCanceledException("The CSS target changed.");
            manager.RequireScriptApiAccess(sender.Id,legacy);
            if(Boolean(snapshot,"complete")!=true)throw new InvalidOperationException("The native CSS frame tree is incomplete.");
            var frames=snapshot.GetProperty("frames");
            if(frames.ValueKind!=JsonValueKind.Array || frames.GetArrayLength() is <1 or >64)throw new InvalidDataException("Invalid native CSS targets.");
            var targets=new List<ScriptFrame>();var seen=new HashSet<string>();var numbers=new HashSet<int>();
            foreach(var item in frames.EnumerateArray()) {
                var candidate=new ScriptFrame(Text(item,"frameId"),Text(item,"navigationId"),Integer(item,"browserFrameId",-1),Text(item,"url"),Text(item,"effectiveUrl"),NativeCreationIdentity.Decimal(item,"nativeFrameId"),NativeCreationIdentity.RequiredString(item,"nativeDocumentId",128),NativeCreationIdentity.Decimal(item,"nativeGeneration"));
                if(candidate.FrameId=="" || candidate.NavigationId=="" || candidate.BrowserFrameId<0 || candidate.EffectiveUrl=="" || !seen.Add(candidate.FrameId) || !numbers.Add(candidate.BrowserFrameId) || !allFrames && !(frameIds??[0]).Contains(PublicFrameId(target,candidate.NativeFrameId,candidate.BrowserFrameId==0)))throw new InvalidDataException("Invalid native CSS frame identity.");
                // As in Firefox, a call for all frames runs where the extension has access.
                if(!manager.HasHostPermission(sender.Id,candidate.EffectiveUrl,target.ExtensionTabId)){if(allFrames)continue;throw new UnauthorizedAccessException("The extension has no host permission for a selected CSS frame.");}
                RequireCommittedMainFrame(sender.Id,target,candidate.BrowserFrameId,candidate.EffectiveUrl);
                targets.Add(candidate);
                operation.Frames.Add(candidate.FrameId,candidate);
            }
            if(targets.Count==0)throw new UnauthorizedAccessException("The extension has no host permission for any frame.");
            if(!allFrames && targets.Count!=(frameIds??[0]).Length)throw new InvalidDataException("Incomplete native CSS frame selection.");
            operation.Executing=true;
            bridge.SendToPage(operation.Page,remove?"FluentExtensions.RemoveCSS":"FluentExtensions.InsertCSS",new {
                operationId=operation.Token,id=sender.Id,sheetId=Token(),targets=targets.Select(item=>new {frameId=item.FrameId,navigationId=item.NavigationId,browserFrameId=item.BrowserFrameId}).ToArray(),
                identity=source.Identity,source=source.Source??"",sourceLoadError=source.SourceLoadError,sourceUrl,resourcePrefix=server.BaseUrl,origin,runAt,matchAboutBlank=about
            });
            var reply=await operation.Result.Task;
            if(!Current(operation) || !pending.ContainsKey(request))throw new OperationCanceledException("The CSS document changed.");
            var results=reply.GetProperty("results");
            if(results.ValueKind!=JsonValueKind.Array || results.GetArrayLength()!=targets.Count)throw new InvalidDataException("Incomplete native CSS result.");
            var returned=new HashSet<string>();
            foreach(var result in results.EnumerateArray()) {
                var frameId=Text(result,"frameId");var number=Integer(result,"browserFrameId",-1);
                if(!returned.Add(frameId) || !targets.Any(item=>item.FrameId==frameId && item.BrowserFrameId==number) || Boolean(result,"undefinedMarker")!=true || result.TryGetProperty("value",out _))throw new InvalidDataException("Invalid native CSS result.");
            }
            return null;
        } finally {scriptOperations.Remove(operation.Token);Touch(sender.Id,parentApi:true);Schedule();}
    }
}
