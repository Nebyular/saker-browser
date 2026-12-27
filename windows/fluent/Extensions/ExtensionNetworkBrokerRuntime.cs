using System.Text.Json;

namespace SakerBrowser.Extensions;

internal sealed partial class ExtensionRuntimeCoordinator
{
    private readonly Dictionary<EngineTab,string> networkBrokerEpochs=[];
    private int networkMainHeaderReports;
    private int networkStageRejections;
    private bool NetworkBrokerCurrent(EngineTab tab,IntPtr page,string epoch)
        =>!disposed && !tab.Closed && !tab.RendererTerminated && tab.Page==page && !tab.IsExtensionHost
            && networkBrokerEpochs.TryGetValue(tab,out var current) && current==epoch;
    internal void NetworkBrokerNotification(EngineTab tab,JsonElement data,byte[] bytes)
    {
        // Only WebKitHost's rooted C API callback supplies the actual tab.
        // Public labels and renderer/context JSON never reach this entry point.
        if(disposed || tab.Closed || tab.RendererTerminated || tab.IsExtensionHost || tab.Page==IntPtr.Zero)return;
        string task="0",epoch="";var page=tab.Page;
        try{
            var name=Text(data,"eventName");
            if(name=="client.retired"){NetworkBrokerRetired(tab);return;}
            // UI-generated terminal errors intentionally need no public alias,
            // frame or document metadata. Exact private filter binding suffices.
            if(name.StartsWith("filter.",StringComparison.Ordinal)){NetworkBrokerFilterEvent(tab,data,bytes);return;}
            if(!WebRequestEvents.Contains(name) || name=="onBeforeRequest")return;
            epoch=WebRequestToken(data,"networkEpoch");
            if(networkBrokerEpochs.TryGetValue(tab,out var prior) && prior!=epoch)NetworkBrokerRetired(tab);
            networkBrokerEpochs[tab]=epoch;
            task=Text(data,"taskId");if(task.Length==0)task="0";if(task!="0")task=WebRequestDecimal(data,"taskId");
            var networkId=WebRequestDecimal(data,"networkRequestId");
            if((name is "onBeforeSendHeaders" or "onHeadersReceived")!=(task!="0"))throw new InvalidDataException("Invalid native stage continuation.");
            var metadata=Value(data,"details");
            if(metadata.ValueKind!=JsonValueKind.Object || Boolean(metadata,"documentUrlVerified")!=true)throw new UnauthorizedAccessException("Native document facts were not verified.");
            var address=Text(metadata,"url");
            if(!Uri.TryCreate(address,UriKind.Absolute,out var url) || url.Scheme is not ("http" or "https") || url.UserInfo.Length!=0 || address.Any(char.IsControl))throw new InvalidDataException("Invalid native HTTP URL.");
            var method=Text(metadata,"method");
            if(method.Length is <1 or >64 || method.Any(value=>!char.IsAsciiLetterOrDigit(value) && !"!#$%&'*+-.^_`|~".Contains(value)))throw new InvalidDataException("Invalid native HTTP method.");
            var type=Text(metadata,"type");if(!WebRequestTypes.Contains(type))type="other";
            var requestId=Text(data,"requestId");if(requestId.Length is <1 or >256 || requestId.Any(char.IsControl))throw new InvalidDataException("Invalid public request label.");
            var main=Boolean(data,"isMainFrame")??throw new InvalidDataException("Missing native frame kind.");
            var nativeFrameId=WebRequestDecimal(data,"nativeFrameId");
            var frame=host.NetworkFrameId(tab,nativeFrameId,main);
            var parentToken=Text(data,"nativeParentFrameId");
            var parent=main?-1:host.NetworkFrameId(tab,parentToken=="0"?"0":WebRequestDecimal(data,"nativeParentFrameId"),false);
            _=WebRequestDecimal(data,"sourceProcessId");
            if(frame<0 || !main && parent<0)throw new InvalidDataException("Invalid native frame binding.");
            var document=Text(metadata,"documentUrl");
            if(main && name=="onHeadersReceived" && Interlocked.Increment(ref networkMainHeaderReports)<=8){
                var documentKind=document.Length==0?"empty":document=="about:blank"?"blank":Uri.TryCreate(document,UriKind.Absolute,out var diagnosticUrl)?diagnosticUrl.Scheme:"invalid";
                Log.Write("Extension native response headers main=True type="+type+" status="+Integer(metadata,"statusCode",0)+" documentKind="+documentKind);
            }
            // Initial main navigation may precede any committed HTTP Document.
            // Require the UI main frame's provisional destination as well as
            // its native frame/Net binding: resource type is a scheduling hint.
            // Retain metadata but disclose no invented committed document URL.
            var principal="";
            if(main && frame==0 && type=="main_frame" && (document is "" or "about:blank") && host.IsInitialMainResource(tab,nativeFrameId,url))document="";
            // An embedded frame is blank until its first page arrives. The page
            // around it decides access; extensions are told no document address.
            else if(!main && WebKitHost.IsBlankDocument(document) && (principal=host.BlankFramePrincipal(tab,nativeFrameId)).Length!=0)document="";
            else if(!Uri.TryCreate(document,UriKind.Absolute,out var documentUrl) || documentUrl.Scheme is not ("http" or "https") || documentUrl.UserInfo.Length!=0 || document.Any(char.IsControl))throw new UnauthorizedAccessException("The native frame has no HTTP website grant context.");
            var operation=new WebRequestIntercept(task,"network:"+epoch,tab,url,method,type,requestId,document,frame,parent,Volatile.Read(ref webRequestRevision),bridge.CaptureCreationLease()){
                NetworkBroker=true,NetworkRequestId=networkId,NetworkEpoch=epoch,EventName=name,Metadata=metadata.Clone(),EffectiveDocumentUrl=principal.Length!=0?principal:document,InitialMainNavigation=main && document.Length==0,
                RequestHeaders=metadata.TryGetProperty("requestHeaders",out var requestHeaders)?ExtensionWebRequestHeaders.Read(requestHeaders):[],
                ResponseHeaders=metadata.TryGetProperty("responseHeaders",out var responseHeaders)?ExtensionWebRequestHeaders.Read(responseHeaders):[]
            };
            TrackResponseRequest(operation);
            if(!WebRequestSpace(tab) || webRequestIntercepts.ContainsKey(operation.Key)){
                operation.Cancellation.Dispose();QueueNetworkStageCompletion(operation,new(true));return;
            }
            webRequestIntercepts.Add(operation.Key,operation);
            if(!TryQueueCreationWork(()=>{operation.Started=true;_=RunWebRequest(operation);},()=>CompleteWebRequest(operation,new(true))))CompleteWebRequest(operation,new(true));
        }catch(Exception error){
            if(Interlocked.Increment(ref networkStageRejections)<=8){
                var facts=Value(data,"details");
                Log.Write("Extension native stage rejected event="+Text(data,"eventName")+" type="+Text(facts,"type")+" main="+Boolean(data,"isMainFrame")+" reason="+error.GetType().Name+": "+error.Message);
            }
            // Incomplete native metadata is not disclosed to an extension.
            // Cancel a covered UI-owned continuation after leaving the callback;
            // failed authentication must never release unfiltered traffic.
            if(task!="0" && epoch.Length!=0)QueueNetworkCompletion(tab,page,epoch,task);
        }
    }
    private void QueueNetworkCompletion(EngineTab tab,IntPtr page,string epoch,string task,bool cancel=true)
    {
        dispatcher.TryEnqueue(()=>{
            if(!NetworkBrokerCurrent(tab,page,epoch))return;
            try{host.NetworkBrokerCommand(page,new {method="stage.complete",taskId=task,cancel});}catch{/* The native deadline also cancels. */}
        });
    }
    private void QueueNetworkStageCompletion(WebRequestIntercept request,WebRequestDecision decision)
    {
        if(!request.Paused)return;
        if(responseRequests.TryGetValue(request.RequestId,out var trace) && trace.NativeRequestId==request.NetworkRequestId && trace.NetworkEpoch==request.NetworkEpoch)trace.CanAttach=false;
        if(decision.Cancel)foreach(var filter in responseFilters.Values.Where(value=>ReferenceEquals(value.Request.Tab,request.Tab)
            && value.Request.Page==request.Page && value.Request.NativeRequestId==request.NetworkRequestId && value.Request.NetworkEpoch==request.NetworkEpoch).ToArray())
                FailResponseFilter(filter,"The native request was cancelled.",true);
        void Reject(){TraceMainRedirect(request,decision,MainRedirectDiagnosticFields.Route.NetworkRejected,true);QueueNetworkCompletion(request.Tab,request.Page,request.NetworkEpoch,request.TaskId);}
        if(!TryQueueCreationWork(()=>{
            if(!NetworkBrokerCurrent(request.Tab,request.Page,request.NetworkEpoch)){TraceMainRedirect(request,decision,MainRedirectDiagnosticFields.Route.NetworkUnavailable);return;}
            var cancel=decision.Cancel || request.Revision!=Volatile.Read(ref webRequestRevision) || !bridge.IsCurrentCreationLease(request.Creation) || !WebRequestProtectionCurrent(request);
            if(cancel)foreach(var filter in responseFilters.Values.Where(value=>ReferenceEquals(value.Request.Tab,request.Tab)
                && value.Request.Page==request.Page && value.Request.NativeRequestId==request.NetworkRequestId && value.Request.NetworkEpoch==request.NetworkEpoch).ToArray())QueueResponseFilterFailure(filter,"The native response-header authority changed.");
            var command=new Dictionary<string,object?>{{"method","stage.complete"},{"taskId",request.TaskId},{"cancel",cancel}};
            var headers=request.EventName=="onBeforeSendHeaders"?decision.RequestHeaders:decision.ResponseHeaders;
            if(!cancel && headers!=null)command["headers"]=headers;
            try{var reply=host.NetworkBrokerCommand(request.Page,command);if(Boolean(reply,"ok")!=true)Reject();else TraceMainRedirect(request,decision,MainRedirectDiagnosticFields.Route.NetworkQueued,cancel);}catch{Reject();}
        },Reject))Reject();
    }
    internal void NetworkBrokerRetired(EngineTab tab)
    {
        networkBrokerEpochs.Remove(tab);
        foreach(var request in webRequestIntercepts.Values.Where(value=>value.NetworkBroker && ReferenceEquals(value.Tab,tab)).ToArray()){
            request.NativeCancelled=true;CompleteWebRequest(request,new(true));
        }
        foreach(var filter in responseFilters.Values.Where(value=>value.Request.NetworkBroker && ReferenceEquals(value.Request.Tab,tab)).ToArray())FailResponseFilter(filter,"The native network owner was retired.",false);
        foreach(var pair in responseRequests.Where(pair=>pair.Value.NetworkBroker && ReferenceEquals(pair.Value.Tab,tab)).ToArray())responseRequests.Remove(pair.Key);
    }
}
