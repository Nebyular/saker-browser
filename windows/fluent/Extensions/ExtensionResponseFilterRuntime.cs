using System.Diagnostics;
using System.Text.Json;

namespace SakerBrowser.Extensions;

internal sealed partial class ExtensionRuntimeCoordinator
{
    private sealed class ResponseRequest(WebRequestIntercept request)
    {
        internal readonly string PublicId=request.RequestId,NativeRequestId=request.NetworkRequestId,NetworkEpoch=request.NetworkEpoch;
        internal readonly bool NetworkBroker=request.NetworkBroker;
        internal readonly EngineTab Tab=request.Tab;
        internal readonly IntPtr Page=request.Page;
        internal readonly NativeCreationLease? Creation=request.Creation;
        internal readonly long Revision=request.Revision;
        internal Uri Url=request.Url;
        internal string DocumentUrl=request.EffectiveDocumentUrl;
        internal long LastSeen=Stopwatch.GetTimestamp();
        internal bool CanAttach=true,Completed;
    }
    private sealed class ResponseFilter(Endpoint sender,InstalledExtension owner,ResponseRequest request,string clientToken,bool manifestV3)
    {
        internal readonly Endpoint Sender=sender;
        internal readonly InstalledExtension Owner=owner;
        internal readonly ResponseRequest Request=request;
        internal readonly string ClientToken=clientToken,NativeToken=Guid.NewGuid().ToString("N");
        internal string NativeFilterId="";
        internal readonly bool ManifestV3=manifestV3;
        internal string State="uninitialized",BeforeSuspend="transferringdata";
        internal string? ChunkToken;
        internal long InputBytes,OutputBytes,QueuedBytes;
        internal int QueuedCommands;
        internal bool Terminal=>State is "closed" or "disconnected" or "failed";
    }
    private readonly Dictionary<string,ResponseRequest> responseRequests=new(StringComparer.Ordinal);
    private readonly Dictionary<(string Document,string Token),ResponseFilter> responseFilters=[];
    private readonly Dictionary<string,ResponseFilter> nativeResponseFilters=new(StringComparer.Ordinal);
    private long responseFilterQueuedBytes;
    private bool ResponseFilterHasInterests=>responseFilters.Count!=0;
    private bool HasResponseFilterWork(string id)=>responseFilters.Values.Any(value=>value.Owner.Id==id && ResponseFilterCurrent(value));
    private static string ResponseFilterPayload(JsonElement args,string name,int maximum)
    {
        if(!args.TryGetProperty(name,out var value))return "";
        if(value.ValueKind!=JsonValueKind.String || value.GetString() is not {} text || text.Length>maximum)throw new ArgumentException("Invalid response-filter byte payload.");return text;
    }

    private void TrackResponseRequest(WebRequestIntercept request)
    {
        // The public request label can originate in WebContent. Never derive
        // authority by splitting it: V2 supplies separate Net-owned identifiers.
        if(!request.NetworkBroker)return;
        PruneResponseRequests();
        if(responseRequests.TryGetValue(request.RequestId,out var existing)){
            if(!ReferenceEquals(existing.Tab,request.Tab) || existing.Page!=request.Page || existing.Revision!=request.Revision || existing.NativeRequestId!=request.NetworkRequestId || existing.NetworkEpoch!=request.NetworkEpoch){
                foreach(var filter in responseFilters.Values.Where(value=>ReferenceEquals(value.Request,existing)).ToArray())FailResponseFilter(filter,"The response request changed.",true);
                responseRequests.Remove(request.RequestId);
            }else{
                existing.Url=request.Url;existing.DocumentUrl=request.EffectiveDocumentUrl;existing.LastSeen=Stopwatch.GetTimestamp();
                if(request.EventName=="onHeadersReceived")existing.CanAttach=request.Paused && !request.NativeResumed;
                if(request.EventName is "onResponseStarted" or "onBeforeRedirect")existing.CanAttach=false;
                if(request.EventName is "onCompleted" or "onErrorOccurred"){existing.CanAttach=false;existing.Completed=true;}
                return;
            }
        }
        if(responseRequests.Count>=2048)return;
        var trace=new ResponseRequest(request){CanAttach=request.EventName=="onHeadersReceived" && request.Paused && !request.NativeResumed,Completed=request.EventName is "onCompleted" or "onErrorOccurred"};
        responseRequests.Add(trace.PublicId,trace);
    }
    private void RetireResponseRequest(WebRequestIntercept request)
    {
        if(request.EventName is not ("onCompleted" or "onErrorOccurred"))return;
        if(responseRequests.TryGetValue(request.RequestId,out var trace)){
            trace.Completed=true;trace.CanAttach=false;
            if(!responseFilters.Values.Any(value=>ReferenceEquals(value.Request,trace)))responseRequests.Remove(trace.PublicId);
        }
    }
    private bool ResponseRequestCurrent(ResponseRequest request)=>!disposed && request.Revision==Volatile.Read(ref webRequestRevision)
        && bridge.IsCurrentCreationLease(request.Creation) && request.NetworkBroker && NetworkBrokerCurrent(request.Tab,request.Page,request.NetworkEpoch);
    private bool ResponseRequestPending(ResponseRequest request)=>request.CanAttach && !request.Completed && PausedResponseIntercepts(request).Any();
    private IEnumerable<WebRequestIntercept> PausedResponseIntercepts(ResponseRequest request)=>webRequestIntercepts.Values.Where(value=>value.NetworkBroker
        && ReferenceEquals(value.Tab,request.Tab) && value.Page==request.Page && value.NetworkEpoch==request.NetworkEpoch && value.NetworkRequestId==request.NativeRequestId
        && value.EventName=="onHeadersReceived" && value.Paused && !value.NativeResumed && !value.NativeCancelled);
    private bool ResponseFilterGranted(InstalledExtension owner,ResponseRequest request,bool manifestV3)
        =>WebRequestOwnerCurrent(owner,true) && (!manifestV3 || manager.HasPermission(owner,"webRequestFilterResponse"))
            && manager.HasHostPermission(owner.Id,request.Url.AbsoluteUri,request.Tab.ExtensionTabId)
            && (request.DocumentUrl.Length==0 || manager.HasHostPermission(owner.Id,request.DocumentUrl,request.Tab.ExtensionTabId));
    private bool ResponseFilterCurrent(ResponseFilter filter)=>ResponseRequestCurrent(filter.Request) && ResponseFilterGranted(filter.Owner,filter.Request,filter.ManifestV3)
        && endpoints.TryGetValue(filter.Sender.DocumentId,out var endpoint) && endpoint==filter.Sender && bridge.IsCurrentNativeIdentity(filter.Sender.NativeCreation)
        && nativeResponseFilters.TryGetValue(filter.NativeToken,out var current) && ReferenceEquals(current,filter);
    private object? DispatchResponseFilter(Endpoint sender,string method,JsonElement args)
    {
        if(sender.Role is not ("background" or "popup" or "options") || !host.SupportsExtensionNetworkFiltering)throw new UnauthorizedAccessException("Response filtering requires an owned extension page and native engine support.");
        if(method=="responseFilter.create"){
            WebRequestKeys(args,"requestId","filterToken");var requestId=Text(args,"requestId");var clientToken=WebRequestToken(args,"filterToken");
            if(requestId.Length is <1 or >256 || requestId.Any(char.IsControl))throw new ArgumentException("Invalid response request ID.");
            PruneResponseRequests();
            if(!responseRequests.TryGetValue(requestId,out var request) || !ResponseRequestCurrent(request) || !ResponseRequestPending(request))throw new InvalidOperationException("Response filtering requires a pending native response-header event; before-request attachment is unavailable.");
            var owner=EnabledExtension(sender.Id);var manifest=(JsonElement)Local(sender,"runtime.getManifest",JsonSerializer.SerializeToElement<object?>(null))!;
            var v3=manifest.GetProperty("manifest_version").GetInt32()==3;
            if(!ResponseFilterGranted(owner,request,v3))throw new UnauthorizedAccessException("Response filtering permissions or website access are not granted.");
            if(responseFilters.ContainsKey((sender.DocumentId,clientToken)))throw new ArgumentException("The response filter token is already in use.");
            if(responseFilters.Values.Any(value=>ReferenceEquals(value.Request,request)))throw new NotSupportedException("Only one response filter may own this response stream.");
            if(responseFilters.Values.Count(value=>value.Owner.Id==owner.Id && ReferenceEquals(value.Request.Tab,request.Tab))>=8
                || responseFilters.Values.Count(value=>value.Owner.Id==owner.Id)>=32 || responseFilters.Count>=64){
                // The extension wants to change this response. Without a filter it
                // would reach the page unchanged, so it is cancelled instead.
                foreach(var paused in PausedResponseIntercepts(request).ToArray())paused.FailedClosed=true;
                throw new InvalidOperationException("Too many active response filters; the response was cancelled.");
            }
            var filter=new ResponseFilter(sender,owner,request,clientToken,v3);responseFilters.Add((sender.DocumentId,clientToken),filter);nativeResponseFilters.Add(filter.NativeToken,filter);
            QueueResponseFilterCommand(filter,"create");Queue(PublishWebRequestInterests);Schedule();return new {filterToken=clientToken,status="uninitialized"};
        }
        var token=WebRequestToken(args,"filterToken");
        if(!responseFilters.TryGetValue((sender.DocumentId,token),out var state) || state.Sender!=sender){
            if(method is "responseFilter.ack" or "responseFilter.close" or "responseFilter.disconnect" or "responseFilter.abort")return null;
            throw new InvalidOperationException("The response filter is no longer active.");
        }
        if(method=="responseFilter.abort"){
            WebRequestKeys(args,"filterToken");QueueResponseFilterFailure(state,"The extension rejected response-filter data.");return null;
        }
        if(!ResponseFilterCurrent(state)){QueueResponseFilterFailure(state,"The response-filter authority changed.");throw new UnauthorizedAccessException("The response-filter authority changed.");}
        switch(method){
            case "responseFilter.write":
                WebRequestKeys(args,"filterToken","dataBase64");
                if(state.Terminal || state.State=="uninitialized")throw new InvalidOperationException("Response data can be written only after the stream starts.");
                var text=ResponseFilterPayload(args,"dataBase64",43692);
                byte[] bytes;try{bytes=Convert.FromBase64String(text);}catch(FormatException){throw new ArgumentException("Invalid response data bytes.");}
                if(bytes.Length>32768 || Convert.ToBase64String(bytes)!=text)throw new ArgumentException("Invalid response data fragment.");
                if(state.OutputBytes+bytes.Length>128L*1024*1024 || state.QueuedBytes+bytes.Length>64L*1024*1024 || responseFilterQueuedBytes+bytes.Length>128L*1024*1024 || state.QueuedCommands>=2048){QueueResponseFilterFailure(state,"Response-filter output exceeds its resource limit.");throw new InvalidOperationException("Response-filter output exceeds its resource limit.");}
                state.OutputBytes+=bytes.Length;state.QueuedBytes+=bytes.Length;responseFilterQueuedBytes+=bytes.Length;state.QueuedCommands++;
                QueueResponseFilterCommand(state,"write",data:text,queuedBytes:bytes.Length);return null;
            case "responseFilter.ack":
                WebRequestKeys(args,"filterToken","chunkToken");var chunk=WebRequestToken(args,"chunkToken");
                if(state.ChunkToken!=chunk)return null;state.ChunkToken=null;QueueResponseFilterCommand(state,"ack",chunk);return null;
            case "responseFilter.suspend":
                WebRequestKeys(args,"filterToken");if(state.Terminal || state.State=="uninitialized")throw new InvalidOperationException("The response filter has not started.");
                if(state.State!="suspended"){state.BeforeSuspend=state.State;state.State="suspended";QueueResponseFilterCommand(state,"suspend");}return null;
            case "responseFilter.resume":
                WebRequestKeys(args,"filterToken");if(state.State=="suspended"){state.State=state.BeforeSuspend;QueueResponseFilterCommand(state,"resume");}return null;
            case "responseFilter.close":case "responseFilter.disconnect":
                WebRequestKeys(args,"filterToken");if(state.Terminal)return null;if(state.State=="uninitialized")throw new InvalidOperationException("The response filter has not started.");
                var operation=method=="responseFilter.close"?"close":"disconnect";state.State=operation=="close"?"closed":"disconnected";QueueResponseFilterCommand(state,operation);return null;
            case "responseFilter.status":WebRequestKeys(args,"filterToken");return new {status=state.State};
            default:throw new NotSupportedException("This response filter operation is not implemented.");
        }
    }
    private void QueueResponseFilterCommand(ResponseFilter filter,string operation,string? chunk=null,string? data=null,int queuedBytes=0)
    {
        void Release(){if(operation=="write"){filter.QueuedBytes-=queuedBytes;responseFilterQueuedBytes-=queuedBytes;filter.QueuedCommands--;}}
        void Rejected(){Release();QueueResponseFilterFailure(filter,"The native response-filter configuration changed.");}
        if(!TryQueueCreationWork(()=>{
            try{
                if(!ResponseFilterCurrent(filter)){QueueResponseFilterFailure(filter,"The response-filter owner changed.");return;}
                var command=new Dictionary<string,object?>{{"method","filter."+operation},{"networkRequestId",filter.Request.NativeRequestId},{"networkEpoch",filter.Request.NetworkEpoch}};
                if(operation=="create"){
                    if(!ResponseRequestPending(filter.Request))throw new InvalidOperationException("The native response-header stage was already resumed.");
                }else{
                    if(filter.NativeFilterId.Length==0)throw new InvalidOperationException("The native response filter was not accepted.");command["filterId"]=filter.NativeFilterId;
                }
                if(chunk!=null)command["chunkId"]=chunk;
                var bytes=data==null?null:Convert.FromBase64String(data);
                var reply=host.NetworkBrokerCommand(filter.Request.Page,command,bytes);
                if(Boolean(reply,"ok")!=true || Boolean(reply,"accepted")!=true)throw new InvalidOperationException("The native UI broker rejected the response operation.");
                if(operation=="create")filter.NativeFilterId=WebRequestDecimal(reply,"filterId");
                if(operation is "close" or "disconnect")RemoveResponseFilter(filter);
            }catch(Exception error){QueueResponseFilterFailure(filter,"Native response-filter operation failed: "+error.GetType().Name);}
            finally{Release();}
        },Rejected))Rejected();
    }
    private void NetworkBrokerFilterEvent(EngineTab tab,JsonElement data,byte[] bytes)
    {
        ResponseFilter? matched=null;
        try{
            var nativeId=WebRequestDecimal(data,"networkRequestId");var epoch=WebRequestToken(data,"networkEpoch");var filterId=WebRequestDecimal(data,"filterId");
            matched=nativeResponseFilters.Values.SingleOrDefault(value=>ReferenceEquals(value.Request.Tab,tab) && value.Request.Page==tab.Page
                && value.Request.NativeRequestId==nativeId && value.Request.NetworkEpoch==epoch && value.NativeFilterId==filterId);
            if(matched==null)return;
            var filter=matched;var nativeName=Text(data,"eventName");
            if(!nativeName.StartsWith("filter.",StringComparison.Ordinal))return;var name=nativeName[7..];
            if(name is not ("start" or "data" or "stop" or "error"))throw new InvalidDataException("Unknown native filter event.");
            var chunk="";var payload="";var error=Text(data,"error");if(error.Length==0 && Value(data,"details") is {ValueKind:JsonValueKind.Object} details)error=Text(details,"error");
            if(name=="data"){
                chunk=WebRequestDecimal(data,"chunkId");if(bytes.Length>32768)throw new InvalidDataException("Response input exceeds its event limit.");payload=Convert.ToBase64String(bytes);
            }else if(bytes.Length!=0)throw new InvalidDataException("Unexpected response bytes outside a data event.");
            // The direct callback has already copied native bytes and bound the
            // actual UI page. Only this exact extension realm receives a copy.
            dispatcher.TryEnqueue(()=>DeliverResponseFilterEvent(filter,name,chunk,payload,error));
        }catch{
            if(matched!=null)QueueResponseFilterFailure(matched,"Invalid native response-filter event.");
        }
    }
    private void DeliverResponseFilterEvent(ResponseFilter filter,string name,string chunk,string payload,string error)
    {
        if(!ResponseFilterCurrent(filter)){FailResponseFilter(filter,"The response-filter authority changed.",true);return;}
        if(filter.Terminal)return;
        if(name=="error"){FailResponseFilter(filter,error.Length is >0 and <=4096?error:"The response stream failed.",false);return;}
        if(name=="start"){
            if(filter.State!="uninitialized"){FailResponseFilter(filter,"The response stream started twice.",true);return;}filter.State="transferringdata";
        }else if(name=="data"){
            if(filter.State is "uninitialized" or "finishedtransferringdata" || filter.ChunkToken!=null){FailResponseFilter(filter,"The response input credit or event order was violated.",true);return;}
            filter.InputBytes+=Convert.FromBase64String(payload).Length;if(filter.InputBytes>128L*1024*1024){FailResponseFilter(filter,"Response-filter input exceeds its stream limit.",true);return;}filter.ChunkToken=chunk;
        }else if(name=="stop"){
            if(filter.State=="uninitialized"){FailResponseFilter(filter,"The response stream ended before it started.",true);return;}
            if(filter.State=="suspended")filter.BeforeSuspend="finishedtransferringdata";else filter.State="finishedtransferringdata";
        }
        Touch(filter.Owner.Id);bridge.SendEvent(new {target=filter.Sender.Target,type="responseFilter.event",filterToken=filter.ClientToken,eventName=name,chunkToken=chunk.Length==0?null:chunk,dataBase64=name=="data"?payload:null,error=(string?)null});Schedule();
    }
    private void QueueResponseFilterFailure(ResponseFilter filter,string error)
    {dispatcher.TryEnqueue(()=>FailResponseFilter(filter,error,true));}
    private void FailResponseFilter(ResponseFilter filter,string error,bool abort)
    {
        if(!nativeResponseFilters.ContainsKey(filter.NativeToken))return;filter.State="failed";RemoveResponseFilter(filter);
        if(abort && filter.NativeFilterId.Length!=0){
            // Negative cleanup must drain even while the extension creation
            // epoch retires, and must never reenter from privileged sync IPC.
            dispatcher.TryEnqueue(()=>{
                if(filter.Request.Tab.Closed || filter.Request.Tab.RendererTerminated || filter.Request.Tab.Page!=filter.Request.Page)return;
                try{host.NetworkBrokerCommand(filter.Request.Page,new {method="filter.abort",networkRequestId=filter.Request.NativeRequestId,networkEpoch=filter.Request.NetworkEpoch,filterId=filter.NativeFilterId});}catch{}
            });
        }
        if(endpoints.TryGetValue(filter.Sender.DocumentId,out var endpoint) && endpoint==filter.Sender && bridge.IsCurrentNativeIdentity(filter.Sender.NativeCreation))
            bridge.SendEvent(new {target=filter.Sender.Target,type="responseFilter.event",filterToken=filter.ClientToken,eventName="error",error=error.Length<=4096?error:error[..4096]});
    }
    private void RemoveResponseFilter(ResponseFilter filter)
    {
        responseFilters.Remove((filter.Sender.DocumentId,filter.ClientToken));nativeResponseFilters.Remove(filter.NativeToken);
        if(filter.Request.Completed && !responseFilters.Values.Any(value=>ReferenceEquals(value.Request,filter.Request)))responseRequests.Remove(filter.Request.PublicId);
        Queue(PublishWebRequestInterests);if(!disposed)Schedule();
    }
    private void PruneResponseRequests()
    {
        var deadline=Stopwatch.GetTimestamp()-Stopwatch.Frequency*120;
        foreach(var pair in responseRequests.Where(pair=>!responseFilters.Values.Any(value=>ReferenceEquals(value.Request,pair.Value)) && (!ResponseRequestCurrent(pair.Value) || pair.Value.Completed || pair.Value.LastSeen<deadline)).ToArray())responseRequests.Remove(pair.Key);
    }
    private void ReconcileResponseFilters()
    {foreach(var filter in responseFilters.Values.Where(value=>!ResponseFilterCurrent(value)).ToArray())FailResponseFilter(filter,"The response-filter owner changed.",true);PruneResponseRequests();}
    private void RemoveResponseFilterEndpoint(Endpoint endpoint)
    {foreach(var filter in responseFilters.Values.Where(value=>value.Sender==endpoint).ToArray())FailResponseFilter(filter,"The response-filter extension page closed.",true);}
    private void InvalidateResponseFilters()
    {dispatcher.TryEnqueue(()=>{foreach(var filter in responseFilters.Values.ToArray())FailResponseFilter(filter,"The response-filter permissions or configuration changed.",true);responseRequests.Clear();});}
    private void DisposeResponseFilters()
    {foreach(var filter in responseFilters.Values.ToArray())FailResponseFilter(filter,"The browser response-filter host closed.",true);responseRequests.Clear();}
    private void WebRequestPageChanged(EngineTab tab)
    {
        if(tab.Closed || tab.RendererTerminated || responseRequests.Values.Any(value=>ReferenceEquals(value.Tab,tab) && tab.Page!=value.Page))NetworkBrokerRetired(tab);
        foreach(var request in webRequestIntercepts.Values.Where(value=>ReferenceEquals(value.Tab,tab) && (tab.Closed || tab.RendererTerminated || tab.Page!=value.Page)).ToArray())CompleteWebRequest(request,new());
        foreach(var filter in responseFilters.Values.Where(value=>ReferenceEquals(value.Request.Tab,tab) && (tab.Closed || tab.RendererTerminated || tab.Page!=value.Request.Page)).ToArray())FailResponseFilter(filter,"The filtered response page closed.",true);
    }
}
