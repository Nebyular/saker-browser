using System.Text.Json;

namespace SakerBrowser.Extensions;

internal sealed partial class ExtensionRuntimeCoordinator
{
    // Presence is separate from a header stage: only this native UI API can
    // complete authentication, and auth metadata never traverses WebContent.
    internal void HTTPAuthenticationNotification(EngineTab tab,JsonElement data)
    {
        var task=Text(data,"taskId");var page=tab.Page;
        void Fallback()=>dispatcher.TryEnqueue(()=>host.CompleteHTTPAuthentication(page,task,0));
        try{
            if(disposed || !host.SupportsExtensionHTTPAuthentication || Text(data,"eventName")!="onAuthRequired") {Fallback();return;}
            task=WebRequestDecimal(data,"taskId");var epoch=WebRequestToken(data,"networkEpoch");
            _=WebRequestDecimal(data,"networkRequestId");_=WebRequestDecimal(data,"challengeGeneration");_=WebRequestDecimal(data,"sourceProcessId");
            var detail=Value(data,"details");
            if(detail.ValueKind!=JsonValueKind.Object || Boolean(detail,"documentUrlVerified")!=true || Boolean(detail,"isProxy")!=false
                || Text(detail,"scheme") is not ("basic" or "digest") || Integer(detail,"statusCode",0)!=401)throw new InvalidDataException();
            var address=Text(detail,"url");
            if(!Uri.TryCreate(address,UriKind.Absolute,out var url) || url.Scheme is not ("http" or "https") || url.UserInfo.Length!=0 || address.Any(char.IsControl))throw new InvalidDataException();
            var method=Text(detail,"method");if(method.Length is <1 or >64 || method.Any(value=>!char.IsAsciiLetterOrDigit(value) && !"!#$%&'*+-.^_`|~".Contains(value)))throw new InvalidDataException();
            var main=Boolean(data,"isMainFrame")??throw new InvalidDataException();
            var nativeFrame=WebRequestDecimal(data,"nativeFrameId");var frame=host.NetworkFrameId(tab,nativeFrame,main);
            var parentText=Text(data,"nativeParentFrameId");var parent=main?-1:host.NetworkFrameId(tab,parentText=="0"?"0":WebRequestDecimal(data,"nativeParentFrameId"),false);
            if(frame<0 || !main && parent<0)throw new InvalidDataException();
            var document=Text(detail,"documentUrl");var type=Text(detail,"type");if(!WebRequestTypes.Contains(type))type="other";
            var principal="";
            if(main && frame==0 && type=="main_frame" && (document is "" or "about:blank") && host.IsInitialMainResource(tab,nativeFrame,url))document="";
            else if(!main && WebKitHost.IsBlankDocument(document) && (principal=host.BlankFramePrincipal(tab,nativeFrame)).Length!=0)document="";
            else if(!Uri.TryCreate(document,UriKind.Absolute,out var documentUrl) || documentUrl.Scheme is not ("http" or "https") || documentUrl.UserInfo.Length!=0 || document.Any(char.IsControl))throw new InvalidDataException();
            var challenger=Value(detail,"challenger");
            if(Text(challenger,"host").Length is <1 or >253 || Integer(challenger,"port",0) is <1 or >65535 || Text(detail,"realm").Length>8192)throw new InvalidDataException();
            var label=Text(data,"requestId");if(label.Length is <1 or >256 || label.Any(char.IsControl))throw new InvalidDataException();
            var operation=new WebRequestIntercept(task,"auth:"+epoch,tab,url,method,type,label,document,frame,parent,Volatile.Read(ref webRequestRevision),bridge.CaptureCreationLease()){
                EventName="onAuthRequired",HTTPAuthentication=true,HTTPAuthGeneration=tab.DocumentGeneration,Metadata=detail.Clone(),NetworkEpoch=epoch,EffectiveDocumentUrl=principal.Length!=0?principal:document,InitialMainNavigation=main && document.Length==0,
                ResponseHeaders=detail.TryGetProperty("responseHeaders",out var headers)?ExtensionWebRequestHeaders.Read(headers):[]
            };
            if(!WebRequestSpace(tab) || webRequestIntercepts.ContainsKey(operation.Key)){operation.Cancellation.Dispose();Fallback();return;}
            webRequestIntercepts.Add(operation.Key,operation);
            if(!TryQueueCreationWork(()=>{operation.Started=true;_=RunHTTPAuthentication(operation);},()=>CompleteWebRequest(operation,new())))CompleteWebRequest(operation,new());
        }catch{Fallback();} // No realms, URLs, result bodies or credentials in logs.
    }
    private async Task RunHTTPAuthentication(WebRequestIntercept request)
    {
        var decision=new WebRequestDecision();
        try{
            request.Cancellation.CancelAfter(TimeSpan.FromSeconds(10));
            var wakes=await WebRequestUI(()=>{
                if(!WebRequestCurrent(request))throw new OperationCanceledException();
                var owners=webRequestBackgroundInterests.Values.Where(value=>WebRequestGranted(value.Owner,request) && value.Filters.Values.Any(interest=>interest.EventName==request.EventName && interest.Filter.Matches(request))).ToArray();
                foreach(var owner in owners)request.InterestedOwners.Add(owner.Owner.Id);
                return owners.Where(value=>value.Owner.Background!=null).Select(value=>EnsureBackground(value.Owner.Id).Ready.Task).ToArray();
            }).ConfigureAwait(false);
            if(wakes.Length!=0)await Task.WhenAll(wakes).WaitAsync(request.Cancellation.Token).ConfigureAwait(false);
            var listeners=await WebRequestUI(()=>webRequestListeners.Values.Where(value=>value.EventName==request.EventName).OrderBy(value=>value.Serial).ToArray()).ConfigureAwait(false);
            // Local conflict policy is explicit: first still-current non-empty
            // decision in registration order wins. No Firefox ordering claim.
            foreach(var listener in listeners){
                var invocation=await WebRequestUI(()=>DeliverWebRequest(request,listener)).ConfigureAwait(false);
                if(invocation==null)continue;
                var answer=await invocation.Reply.Task.WaitAsync(request.Cancellation.Token).ConfigureAwait(false);
                var admitted=await WebRequestUI(()=>WebRequestCurrent(request) && WebRequestListenerCurrent(listener) && WebRequestGranted(listener.Owner,request)).ConfigureAwait(false);
                if(admitted && (answer.Cancel || answer.AuthCredential!=null)){decision=answer;break;}
            }
        }catch{decision=new();} // A failed/revoked/dead listener abstains.
        finally{
            try{await WebRequestUI(()=>{CompleteWebRequest(request,decision);return true;}).ConfigureAwait(false);}catch{}
            request.Cancellation.Dispose();
        }
    }
    private static HTTPAuthCredential? ReadHTTPAuthCredential(JsonElement value)
        =>ExtensionHTTPAuthenticationPolicy.ReadCredential(value);
    private void CompleteHTTPAuthentication(WebRequestIntercept request,WebRequestDecision decision)
    {
        // Always queue out of native/privileged synchronous IPC. The native
        // token validates the exact current task again when the queue runs.
        dispatcher.TryEnqueue(()=>{
            var current=host.HTTPAuthenticationCurrent(request.Tab,request.Page,request.HTTPAuthGeneration);
            var stillGranted=request.Revision==Volatile.Read(ref webRequestRevision) && bridge.IsCurrentCreationLease(request.Creation)
                && request.Invocations.Any(value=>value.Reply.Task.IsCompletedSuccessfully && ReferenceEquals(value.Reply.Task.Result,decision)
                    && WebRequestListenerCurrent(value.Listener) && WebRequestGranted(value.Listener.Owner,request));
            var credential=current && stillGranted?decision.AuthCredential:null;
            // Target retirement cancels. Listener retirement merely abstains.
            host.CompleteHTTPAuthentication(request.Page,request.TaskId,!current?1u:decision.Cancel && stillGranted?1u:credential!=null?2u:0u,credential?.Username,credential?.Password);
        });
    }
}
