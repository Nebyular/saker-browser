using System.Diagnostics;
using System.Text.Json;

namespace SakerBrowser.Extensions;

internal sealed partial class ExtensionRuntimeCoordinator
{
    private object DispatchScripting(Endpoint sender,string method,JsonElement args)
    {
        if(browser==null || sender.Role is not ("background" or "popup" or "options"))throw new UnauthorizedAccessException("Scripting requires an authenticated extension page.");
        manager.RequireScriptApiAccess(sender.Id,legacy:false);
        if(method is not ("scripting.executeScript" or "scripting.insertCSS" or "scripting.removeCSS" or "scripting.registerContentScripts" or "scripting.updateContentScripts" or "scripting.unregisterContentScripts" or "scripting.getRegisteredContentScripts"))throw new NotSupportedException("This scripting API is not implemented.");
        if(pending.Count>=1024)throw new InvalidOperationException("Too many extension operations.");
        var request=Token();pending[request]=new(sender,Stopwatch.GetTimestamp()+IdleTicks){DiagnosticName=StartupDiagnosticOperation(method)};
        var arguments=args.Clone();Queue(()=>RunScriptingOperation(request,sender,method,arguments));return new {pendingId=request};
    }
    private static (int TabId,bool AllFrames,int[]? FrameIds) ScriptingTarget(JsonElement target)
    {
        StyleKeys(target,"tabId","allFrames","frameIds","documentIds");
        if(target.TryGetProperty("documentIds",out _))throw new NotSupportedException("Document ID selection is not implemented; use frameIds.");
        var tabId=Integer(target,"tabId",-1);if(tabId<=0)throw new ArgumentException("A positive target tab ID is required.");
        var all=Boolean(target,"allFrames")??false;int[]? frames=null;
        if(target.TryGetProperty("frameIds",out var list)){
            if(all || list.ValueKind!=JsonValueKind.Array || list.GetArrayLength() is <1 or >64)throw new ArgumentException("Select frameIds or allFrames.");
            frames=list.EnumerateArray().Select(value=>value.ValueKind==JsonValueKind.Number && value.TryGetInt32(out var frame) && frame>=0?frame:throw new ArgumentException("Invalid frame ID.")).ToArray();
            if(frames.Distinct().Count()!=frames.Length)throw new ArgumentException("Duplicate target frame IDs.");
        }
        return(tabId,all,all?null:frames??[0]);
    }
    private static string[] ScriptingFiles(JsonElement args)
    {
        if(!args.TryGetProperty("files",out var list) || list.ValueKind!=JsonValueKind.Array || list.GetArrayLength() is <1 or >32)throw new ArgumentException("Supply one to 32 package files.");
        return list.EnumerateArray().Select(value=>value.ValueKind==JsonValueKind.String && value.GetString() is {Length:>0 and <=2048} text && !text.Any(char.IsControl)?text:throw new ArgumentException("Invalid scripting package file.")).ToArray();
    }
    private async void RunScriptingOperation(string request,Endpoint sender,string method,JsonElement args)
    {
        try{
            if(!bridge.CreationWorkIsCurrent || !bridge.IsCurrentNativeIdentity(sender.NativeCreation) || !pending.ContainsKey(request) || !endpoints.TryGetValue(sender.DocumentId,out var admitted) || admitted!=sender)return;
            manager.RequireScriptApiAccess(sender.Id,legacy:false);object? result=null;
            if(method is "scripting.registerContentScripts" or "scripting.updateContentScripts"){
                StyleKeys(args,"scripts");manager.ChangeScriptingRegistrations(sender.Id,Value(args,"scripts"),method=="scripting.updateContentScripts");
            }else if(method is "scripting.getRegisteredContentScripts" or "scripting.unregisterContentScripts"){
                StyleKeys(args,"filter");var filter=Value(args,"filter");StyleKeys(filter,"ids");
                var ids=filter.ValueKind==JsonValueKind.Object && filter.TryGetProperty("ids",out var list)
                    ?list.ValueKind==JsonValueKind.Array && list.GetArrayLength()<=64?list.EnumerateArray().Select(value=>value.ValueKind==JsonValueKind.String?value.GetString()!:throw new ArgumentException("Invalid script ID.")).ToArray():throw new ArgumentException("Invalid script IDs.")
                    :null;
                if(method=="scripting.getRegisteredContentScripts")result=manager.GetScriptingRegistrations(sender.Id,ids);
                else manager.UnregisterScriptingRegistrations(sender.Id,ids);
            }else{
                var selection=ScriptingTarget(Value(args,"target"));
                // Preserve the browser's ordinary-tab restriction and exact
                // document binding before reading any package source.
                var tabArgs=JsonSerializer.SerializeToElement(new {tabId=selection.TabId});RequireOrdinaryScriptTab(sender,tabArgs);
                if(method=="scripting.executeScript"){
                    StyleKeys(args,"target","files","functionSource","args","injectImmediately","world");
                    var world=args.TryGetProperty("world",out _)?ScriptText(args,"world",32):"ISOLATED";
                    if(world!="ISOLATED")throw new NotSupportedException("Programmatic MAIN-world execution is not implemented.");
                    var files=args.TryGetProperty("files",out _);var function=args.TryGetProperty("functionSource",out _);
                    if(files==function)throw new ArgumentException("Supply package files or a serialized function, not both.");
                    var sources=new List<(string Source,string Url)>();
                    if(files){
                        if(args.TryGetProperty("args",out _))throw new ArgumentException("args requires a function.");
                        foreach(var file in ScriptingFiles(args))sources.Add((manager.ReadInjectionSource(sender.Id,file),"fluent-extension://"+sender.Id+"/"+file));
                    }else{
                        var functionSource=ScriptText(args,"functionSource",1024*1024);
                        var parameters=args.TryGetProperty("args",out var supplied)?supplied:JsonSerializer.SerializeToElement(Array.Empty<object>());
                        if(parameters.ValueKind!=JsonValueKind.Array || parameters.GetArrayLength()>256 || scriptUtf8.GetByteCount(parameters.GetRawText())>256*1024)throw new ArgumentException("Function arguments exceed the JSON array limit.");
                        sources.Add(("("+functionSource+")(..."+parameters.GetRawText()+")","fluent-extension://"+sender.Id+"/scripting-function.js"));
                    }
                    if(sources.Sum(value=>scriptUtf8.GetByteCount(value.Source))>1024*1024)throw new ArgumentException("Combined scripting source exceeds 1 MiB.");
                    var runAt=Boolean(args,"injectImmediately")==true?"document_start":"document_idle";
                    var values=(JsonElement[])await ExecuteScriptSources(request,sender,selection.TabId,sources,selection.AllFrames,selection.FrameIds,false,runAt,legacy:false);
                    result=values.Select(value=>{
                        var item=new Dictionary<string,object?>{{"frameId",Integer(value,"browserFrameId",-1)}};
                        if(value.TryGetProperty("documentId",out var document))item["documentId"]=document.Clone();
                        if(value.TryGetProperty("value",out var output))item["result"]=output.Clone();else item["undefinedMarker"]=true;
                        return item;
                    }).ToArray();
                }else{
                    StyleKeys(args,"target","files","css","origin");
                    if(!host.SupportsExtensionStyles)throw new NotSupportedException("The engine has no extension stylesheet backend.");
                    var file=args.TryGetProperty("files",out _);var css=args.TryGetProperty("css",out _);if(file==css)throw new ArgumentException("Supply CSS text or package files, not both.");
                    var origin=args.TryGetProperty("origin",out _)?ScriptText(args,"origin",32).ToUpperInvariant():"AUTHOR";
                    uint nativeOrigin=origin switch {"AUTHOR"=>0,"USER"=>1,_=>throw new ArgumentException("Invalid CSS origin.")};
                    var remove=method=="scripting.removeCSS";manager.RequireStyleAccess(sender.Id,remove);
                    var references=file?ScriptingFiles(args):[ScriptText(args,"css",1024*1024)];
                    // Each stylesheet retains its own identity and package base,
                    // enabling exact later removeCSS and engine USER origins.
                    var target=host.ExtensionScriptTarget(selection.TabId);var generation=target.DocumentGeneration;var page=target.Page;
                    foreach(var reference in references){
                        if(target.Closed || target.RendererTerminated || target.Page!=page || target.DocumentGeneration!=generation)throw new OperationCanceledException("The CSS target document changed.");
                        await ExecuteStyleSource(request,sender,selection.TabId,reference,file,selection.AllFrames,selection.FrameIds,false,"document_start",nativeOrigin,remove,legacy:false);
                    }
                }
            }
            Reply(request,result,null);
        }catch(Exception error){Reply(request,null,error.Message,failure:PendingFailureForException(error));}
    }
}
