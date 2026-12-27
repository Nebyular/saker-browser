using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SakerBrowser.Extensions;

// BEGIN SAKER_MAIN_REDIRECT_DIAGNOSTIC_FIELDS_V1
// Temporary observer-only formatter: every output word is a fixed literal or
// bounded scalar. No URL/header/identity/digest string can enter this interface.
internal static class MainRedirectDiagnosticFields
{
    internal enum Source { RendererReported, AuthenticatedNetwork }
    internal enum Phase { BeforeRequest, BeforeHeaders, SentHeaders, ResponseHeaders, Redirect, Completed, Error, Other }
    internal enum Route { Notification, CommittedPosted, ProvisionalQueued, ProvisionalDenied, NetworkQueued, NetworkRejected, NetworkUnavailable, ResumeError }
    internal enum Destination { None, Google, YouTube, Consent, Accounts }
    internal enum PathKind { Root, Watch, Shorts, Consent, SignIn, Other }
    internal enum Continuity { Unknown, Same, Changed }
    internal readonly record struct Category(Destination Host,PathKind Path);
    internal readonly record struct Row(int Ordinal,Source Origin,Phase Stage,Route Completion,Category Current,Category Target,
        int Status,bool Cancel,bool ExtensionRedirect,bool HeadersEdited,int CookiePresent,int SetCookieCount,
        bool SequenceAdvanced,bool SameTarget,bool TwoBack,bool SameRequest,Continuity Navigation,bool PageChanged,bool ContextReset);
    internal static bool TryCategory(Uri url,out Category result)
    {
        result=default;
        if(!url.IsAbsoluteUri || url.OriginalString.Length>2048 || url.Scheme is not ("http" or "https") || url.UserInfo.Length!=0 || url.AbsoluteUri.Length>2048)return false;
        var host=url.IdnHost.ToLowerInvariant();
        var destination=host switch {
            "google.com" or "www.google.com"=>Destination.Google,
            "youtube.com" or "www.youtube.com" or "m.youtube.com"=>Destination.YouTube,
            "consent.google.com" or "consent.youtube.com"=>Destination.Consent,
            "accounts.google.com" or "accounts.youtube.com"=>Destination.Accounts,_=>Destination.None};
        if(destination==Destination.None)return false;
        var path=url.AbsolutePath;
        var kind=path=="/"?PathKind.Root:path=="/watch"?PathKind.Watch:path.StartsWith("/shorts/",StringComparison.Ordinal)?PathKind.Shorts:
            destination==Destination.Consent && path is "/m" or "/ml" or "/save"?PathKind.Consent:
            destination==Destination.Accounts && (path.StartsWith("/signin",StringComparison.Ordinal) || path.StartsWith("/v3/signin",StringComparison.Ordinal) || path=="/ServiceLogin")?PathKind.SignIn:PathKind.Other;
        result=new(destination,kind);return true;
    }
    internal static Phase Event(string name)=>name switch {"onBeforeRequest"=>Phase.BeforeRequest,"onBeforeSendHeaders"=>Phase.BeforeHeaders,"onSendHeaders"=>Phase.SentHeaders,"onHeadersReceived"=>Phase.ResponseHeaders,"onBeforeRedirect"=>Phase.Redirect,"onCompleted"=>Phase.Completed,"onErrorOccurred"=>Phase.Error,_=>Phase.Other};
    private static string Host(Destination value)=>value switch {Destination.Google=>"google",Destination.YouTube=>"youtube",Destination.Consent=>"consent",Destination.Accounts=>"accounts",_=>"other"};
    private static string Path(PathKind value)=>value switch {PathKind.Root=>"root",PathKind.Watch=>"watch",PathKind.Shorts=>"shorts",PathKind.Consent=>"consent",PathKind.SignIn=>"signin",_=>"other"};
    internal static string Format(Row value)
    {
        var origin=value.Origin switch {Source.AuthenticatedNetwork=>"authenticated-net",Source.RendererReported=>"renderer-reported",_=>"unknown"};
        var phase=value.Stage switch {Phase.BeforeRequest=>"before-request",Phase.BeforeHeaders=>"before-headers",Phase.SentHeaders=>"sent-headers",Phase.ResponseHeaders=>"response-headers",Phase.Redirect=>"redirect",Phase.Completed=>"completed",Phase.Error=>"error",_=>"other"};
        var route=value.Completion switch {Route.Notification=>"notification",Route.CommittedPosted=>"committed-posted",Route.ProvisionalQueued=>"provisional-queued",Route.ProvisionalDenied=>"provisional-denied",Route.NetworkQueued=>"network-queued",Route.NetworkRejected=>"network-rejected",Route.NetworkUnavailable=>"network-unavailable",_=>"resume-error"};
        var continuity=value.Navigation switch {Continuity.Same=>"same",Continuity.Changed=>"changed",_=>"unknown"};
        var status=value.Status is >=100 and <=599?value.Status:0;
        var cookie=value.CookiePresent switch {0=>"false",1=>"true",_=>"unknown"};
        var setCookies=value.SetCookieCount is >=0 and <=256?value.SetCookieCount.ToString(System.Globalization.CultureInfo.InvariantCulture):"unknown";
        return $"Main redirect diagnostic v2 sample={Math.Clamp(value.Ordinal,1,64)} source={origin} phase={phase} host={Host(value.Current.Host)} path={Path(value.Current.Path)} targetHost={Host(value.Target.Host)} targetPath={(value.Target.Host==Destination.None?"other":Path(value.Target.Path))} status={status} http3xx={status is >=300 and <=399} decision={(value.Cancel?"cancel":value.ExtensionRedirect?"extension-redirect":"allow")} route={route} headersEdited={value.HeadersEdited} cookieHeaderPresent={cookie} setCookieCount={setCookies} sequenceAdvanced={value.SequenceAdvanced} sameTargetAsPrior={value.SameTarget} matchesTwoBack={value.TwoBack} sameSourceRequest={value.SameRequest} navigation={continuity} pageChanged={value.PageChanged} contextReset={value.ContextReset}";
    }
}
// END SAKER_MAIN_REDIRECT_DIAGNOSTIC_FIELDS_V1

internal sealed partial class ExtensionRuntimeCoordinator
{
    private sealed record WebRequestPattern(string Scheme,string Host,Regex Path)
    {
        internal bool Matches(Uri url)=>((Scheme=="*" && url.Scheme is "http" or "https") || Scheme==url.Scheme)
            && (Host=="*" || (Host.StartsWith("*.",StringComparison.Ordinal)
                ?url.IdnHost.Equals(Host[2..],StringComparison.OrdinalIgnoreCase) || url.IdnHost.EndsWith("."+Host[2..],StringComparison.OrdinalIgnoreCase)
                :url.IdnHost.Equals(Host,StringComparison.OrdinalIgnoreCase))) && Path.IsMatch(url.PathAndQuery);
    }
    private sealed record WebRequestFilter(WebRequestPattern[] Urls,string[]? Types,int? TabId,int? WindowId,bool Blocking,bool RequestHeaders=false,bool ResponseHeaders=false,bool AsyncBlocking=false)
    {
        internal bool Matches(WebRequestIntercept request)=>Urls.Any(pattern=>pattern.Matches(request.Url))
            && (Types==null || Blocking && request.PublicResourceOwner.Length!=0 || Types.Contains(request.Type,StringComparer.Ordinal)) && (TabId==null || TabId==request.Tab.ExtensionTabId) && (WindowId==null || WindowId==1);
    }
    private sealed record WebRequestListener(Endpoint Sender,InstalledExtension Owner,string EventName,string Token,WebRequestFilter Filter,long Serial);
    private sealed record WebRequestInterest(string EventName,WebRequestFilter Filter);
    private sealed class WebRequestBackgroundInterest(InstalledExtension owner,string epoch)
    {
        internal readonly InstalledExtension Owner=owner;
        internal string Epoch=epoch;
        internal readonly Dictionary<string,WebRequestInterest> Filters=new(StringComparer.Ordinal);
    }
    private sealed record WebRequestDecision(bool Cancel=false,string? Redirect=null,ExtensionHttpHeader[]? RequestHeaders=null,ExtensionHttpHeader[]? ResponseHeaders=null,HTTPAuthCredential? AuthCredential=null);
    private sealed class WebRequestInvocation(WebRequestListener listener)
    {
        internal readonly WebRequestListener Listener=listener;
        internal readonly TaskCompletionSource<WebRequestDecision> Reply=new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
    private sealed class WebRequestIntercept(string taskId,string processId,EngineTab tab,Uri url,string method,string type,string requestId,string documentUrl,int frameId,int parentFrameId,long revision,NativeCreationLease? creation)
    {
        internal readonly string TaskId=taskId,ProcessId=processId,RequestId=requestId,Method=method,Type=type,DocumentUrl=documentUrl,Token=Guid.NewGuid().ToString("N");
        // Wire metadata retains the real document URL. Authorization uses its
        // independently attested effective principal, including inherited pages.
        internal string EffectiveDocumentUrl=documentUrl;
        internal bool InitialMainNavigation;
        // Captured only after the UI attests this exact provisional main owner.
        // It selects a specialized completion route, never a renderer/PID hint.
        internal string ProvisionalMainFrameId="";
        // Populated only by the native UI's authenticated receive-channel hook;
        // neither field is a principal grant or extension-visible metadata.
        internal string AuthenticatedSubframeReplyToken="",NativeSubframeReplyRoute="";
        internal string Key=>ProcessId+"/"+EventName+"/"+(TaskId=="0"?Token:TaskId);
        internal readonly EngineTab Tab=tab;
        internal readonly IntPtr Page=tab.Page;
        internal readonly Uri Url=url;
        internal readonly int FrameId=frameId,ParentFrameId=parentFrameId;
        internal readonly long Revision=revision;
        internal readonly NativeCreationLease? Creation=creation;
        internal readonly double TimeStamp=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        internal readonly CancellationTokenSource Cancellation=new();
        internal readonly HashSet<string> InterestedOwners=new(StringComparer.Ordinal);
        internal readonly List<WebRequestInvocation> Invocations=[];
        internal string EventName="onBeforeRequest";
        internal JsonElement Metadata;
        internal ExtensionHttpHeader[] RequestHeaders=[],ResponseHeaders=[];
        internal bool RequestHeadersChanged,ResponseHeadersChanged;
        internal bool DeclarativeHeaderDecision;
        internal DnrHeaderPlan[]? DeclarativePlans;
        internal bool HTTPAuthentication;
        internal long HTTPAuthGeneration;
        internal bool NetworkBroker;
        internal string PublicResourceOwner="";
        internal bool OwnPrivateResourcePage,PublicResourceBlocking;
        internal Action<bool>? PublicResourceCompleted;
        internal string NetworkRequestId="",NetworkEpoch="";
        internal readonly Dictionary<string,ExtensionHttpHeader[]> PolicyContributions=new(StringComparer.Ordinal);
        internal bool Paused=>TaskId!="0";
        internal bool Started,NativeResumed,NativeCancelled;
        internal bool FailedClosed,BlockingDecision,ProtectionReady;
        internal long ProtectionRevision;
        internal readonly long DiagnosticStarted=System.Diagnostics.Stopwatch.GetTimestamp();
        internal int DiagnosticOrdinal,DiagnosticEvents;
        internal bool MainRedirectDiagnosticRecorded;
    }
    private readonly Dictionary<(string Document,string Event,string Token),WebRequestListener> webRequestListeners=[];
    private readonly Dictionary<string,WebRequestBackgroundInterest> webRequestBackgroundInterests=new(StringComparer.Ordinal);
    private readonly Dictionary<string,WebRequestIntercept> webRequestIntercepts=new(StringComparer.Ordinal);
    private static readonly HashSet<string> WebRequestTypes=["main_frame","sub_frame","stylesheet","script","image","font","xmlhttprequest","media","other"];
    private static readonly HashSet<string> WebRequestEvents=["onBeforeRequest","onBeforeSendHeaders","onSendHeaders","onHeadersReceived","onResponseStarted","onBeforeRedirect","onCompleted","onErrorOccurred","onAuthRequired"];
    private static readonly HashSet<string> WebRequestBlockingEvents=["onBeforeRequest","onBeforeSendHeaders","onHeadersReceived","onAuthRequired"];
    private long webRequestRevision,webRequestListenerSerial;
    private int mainRequestDiagnosticCount,mainRequestRejectionCount;
    // At most64 records and64 weak histories per coordinator; no timer or
    // authority uses this temporary trace. Digest operands never leave memory.
    private sealed class MainRedirectDiagnosticHistory(EngineTab tab,bool network)
    {
        internal readonly WeakReference<EngineTab> Tab=new(tab);
        internal readonly bool Network=network;
        internal IntPtr Page,Navigation;
        internal long Seen;
        internal byte[]? Last,TwoBack,Request;
    }
    private readonly List<MainRedirectDiagnosticHistory> mainRedirectHistories=[];
    private int mainRedirectDiagnosticSamples;
    private enum PublicSubframeReplyEvent { Received,Queued,Denied,Cancelled,PrincipalRejected,MetadataRejected }
    private int publicSubframeReplySamples;
    private void TracePublicSubframeReply(EngineTab tab,Uri url,PublicSubframeReplyEvent phase)
    {
        try{
            if(!dispatcher.HasThreadAccess || publicSubframeReplySamples>=32 || tab.IsExtensionHost || tab.Closed
                || url.Scheme!="https" || url.Host!="accounts.google.com"
                || !Uri.TryCreate(tab.Committed,UriKind.Absolute,out var top) || top.Scheme!="https"
                || top.Host is not ("www.youtube.com" or "youtube.com") || top.AbsolutePath!="/")return;
            var label=phase switch {PublicSubframeReplyEvent.Received=>"received",PublicSubframeReplyEvent.Queued=>"queued-to-authenticated-owner",
                PublicSubframeReplyEvent.Denied=>"owner-route-denied",PublicSubframeReplyEvent.Cancelled=>"native-cancel-reason-unavailable",
                PublicSubframeReplyEvent.PrincipalRejected=>"document-principal-rejected",_=>"metadata-rejected"};
            publicSubframeReplySamples++;Log.Write("Public subframe reply diagnostic v1 outcome="+label);
        }catch{/* Observer-only fixed labels cannot decide or complete a request. */}
    }
    private void TraceMainRedirect(WebRequestIntercept request,WebRequestDecision decision,MainRedirectDiagnosticFields.Route route,bool? actualCancel=null)
    {
        try{
            if(!dispatcher.HasThreadAccess || mainRedirectDiagnosticSamples>=64 || request.MainRedirectDiagnosticRecorded
                || request.Type!="main_frame" || request.FrameId!=0 || request.ParentFrameId!=-1 || request.Tab.IsExtensionHost
                || request.Tab.Closed || request.Tab.Page!=request.Page || !MainRedirectDiagnosticFields.TryCategory(request.Url,out var category))return;
            var now=Stopwatch.GetTimestamp();
            mainRedirectHistories.RemoveAll(value=>Stopwatch.GetElapsedTime(value.Seen,now)>TimeSpan.FromSeconds(90) || !value.Tab.TryGetTarget(out var tab) || tab.Closed);
            var history=mainRedirectHistories.FirstOrDefault(value=>value.Network==request.NetworkBroker && value.Tab.TryGetTarget(out var tab) && ReferenceEquals(tab,request.Tab));
            var contextReset=history==null;var pageChanged=history!=null && history.Page!=request.Page;
            if(history==null){if(mainRedirectHistories.Count>=64)return;history=new(request.Tab,request.NetworkBroker);mainRedirectHistories.Add(history);}
            if(pageChanged){history.Last=history.TwoBack=history.Request=null;contextReset=true;}
            var navigation=history.Navigation==IntPtr.Zero || request.Tab.Navigation==IntPtr.Zero?MainRedirectDiagnosticFields.Continuity.Unknown:
                history.Navigation==request.Tab.Navigation?MainRedirectDiagnosticFields.Continuity.Same:MainRedirectDiagnosticFields.Continuity.Changed;
            contextReset|=navigation==MainRedirectDiagnosticFields.Continuity.Changed;
            var stage=MainRedirectDiagnosticFields.Event(request.EventName);
            var target=new MainRedirectDiagnosticFields.Category(MainRedirectDiagnosticFields.Destination.None,MainRedirectDiagnosticFields.PathKind.Other);Uri? targetUrl=null;
            if(decision.Redirect is {Length:>0 and <=2048} extensionTarget && Uri.TryCreate(extensionTarget,UriKind.Absolute,out var parsedTarget)
                && MainRedirectDiagnosticFields.TryCategory(parsedTarget,out target))targetUrl=parsedTarget;
            else if(request.NetworkBroker && stage==MainRedirectDiagnosticFields.Phase.Redirect && request.Metadata.TryGetProperty("redirectUrl",out var redirectValue)
                && redirectValue.ValueKind==JsonValueKind.String && redirectValue.GetString() is {Length:>0 and <=2048} redirectTarget
                && Uri.TryCreate(redirectTarget,UriKind.Absolute,out var nativeTarget) && MainRedirectDiagnosticFields.TryCategory(nativeTarget,out target))targetUrl=nativeTarget;
            var advance=!request.NetworkBroker && stage==MainRedirectDiagnosticFields.Phase.BeforeRequest
                || request.NetworkBroker && stage==MainRedirectDiagnosticFields.Phase.Redirect && targetUrl!=null;
            bool same=false,twoBack=false,sameRequest=false;
            if(advance){
                var canonical=(request.NetworkBroker?targetUrl!:request.Url).GetComponents(UriComponents.HttpRequestUrl,UriFormat.UriEscaped);
                if(canonical.Length>2048)return;
                var digest=System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(canonical));
                var identity=request.NetworkBroker?"network:"+request.NetworkEpoch+"/"+request.NetworkRequestId:"renderer:"+request.ProcessId+"/"+request.RequestId;
                if(identity.Length>512)return;
                var token=System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(identity));
                same=history.Last!=null && digest.AsSpan().SequenceEqual(history.Last);
                twoBack=history.TwoBack!=null && digest.AsSpan().SequenceEqual(history.TwoBack);
                sameRequest=history.Request!=null && token.AsSpan().SequenceEqual(history.Request);
                history.TwoBack=history.Last;history.Last=digest;history.Request=token;
                // Retain digests across observed Nav changes so reissued new
                // navigations are not hidden; continuity is reported separately.
                history.Navigation=request.Tab.Navigation;
            }
            history.Seen=now;history.Page=request.Page;
            if(history.Last==null)history.Navigation=request.Tab.Navigation;
            var statusKey=request.NetworkBroker?"statusCode":"redirectStatusCode";
            var status=request.Metadata.TryGetProperty(statusKey,out var statusValue) && statusValue.TryGetInt32(out var code)?code:0;
            var cookieKnown=request.Metadata.TryGetProperty("requestHeaders",out var requestFields) && requestFields.ValueKind==JsonValueKind.Array && requestFields.GetArrayLength()<=256;
            var responseKnown=request.Metadata.TryGetProperty("responseHeaders",out var responseFields) && responseFields.ValueKind==JsonValueKind.Array && responseFields.GetArrayLength()<=256;
            var selectedRequest=decision.RequestHeaders??request.RequestHeaders;var selectedResponse=decision.ResponseHeaders??request.ResponseHeaders;
            static int HeaderCount(JsonElement fields,string expected)=>fields.EnumerateArray().Count(value=>value.ValueKind==JsonValueKind.Object
                && value.TryGetProperty("name",out var name) && name.ValueKind==JsonValueKind.String && string.Equals(name.GetString(),expected,StringComparison.OrdinalIgnoreCase));
            // Legacy before-request metadata has not populated the typed header
            // arrays. Inspect only its field names, never treat defaults as an
            // observed empty header list. Net stages use their selected arrays.
            var cookie=cookieKnown?((request.NetworkBroker?selectedRequest.Any(value=>value.Name.Equals("cookie",StringComparison.OrdinalIgnoreCase)):HeaderCount(requestFields,"cookie")>0)?1:0):-1;
            var setCookies=responseKnown?(request.NetworkBroker?selectedResponse.Count(value=>value.Name.Equals("set-cookie",StringComparison.OrdinalIgnoreCase)):HeaderCount(responseFields,"set-cookie")):-1;
            var row=new MainRedirectDiagnosticFields.Row(++mainRedirectDiagnosticSamples,
                request.NetworkBroker?MainRedirectDiagnosticFields.Source.AuthenticatedNetwork:MainRedirectDiagnosticFields.Source.RendererReported,
                stage,route,category,target,status,actualCancel??decision.Cancel,decision.Redirect!=null,
                request.RequestHeadersChanged || request.ResponseHeadersChanged,cookie,setCookies,advance,same,twoBack,sameRequest,navigation,pageChanged,contextReset);
            request.MainRedirectDiagnosticRecorded=true;
            Log.Write(MainRedirectDiagnosticFields.Format(row));
        }catch{/* Observer failure must not alter a decision, route, callback or authority. */}
    }

    // Fixed categories and monotonic elapsed time only. Never serialize request
    // metadata, URLs, principals, provider replies, headers or exception messages.
    // The cap is per runtime and per request; logging cannot change a decision.
    private void TraceMainRequest(WebRequestIntercept request,string stage,string outcome)
    {
        if(request.Type!="main_frame" || request.Tab.IsExtensionHost)return;
        try{
            if(Volatile.Read(ref request.DiagnosticOrdinal)==0)Interlocked.CompareExchange(ref request.DiagnosticOrdinal,Interlocked.Increment(ref mainRequestDiagnosticCount),0);
            if(request.DiagnosticOrdinal>32 || Interlocked.Increment(ref request.DiagnosticEvents)>12)return;
            var phase=request.EventName switch {"onBeforeRequest"=>"before-request","onBeforeSendHeaders"=>"before-headers","onHeadersReceived"=>"response-headers","onAuthRequired"=>"authentication",_=>"other"};
            var elapsed=(long)System.Diagnostics.Stopwatch.GetElapsedTime(request.DiagnosticStarted).TotalMilliseconds;
            Log.Write($"Main request diagnostic v1 ordinal={request.DiagnosticOrdinal} phase={phase} stage={stage} outcome={outcome} elapsedMs={elapsed} started={request.Started} nativeCancelled={request.NativeCancelled} failedClosed={request.FailedClosed} protectionReady={request.ProtectionReady} blocking={request.BlockingDecision} listeners={request.Invocations.Count} provisionalRoute={request.ProvisionalMainFrameId.Length!=0}");
        }catch{/* Diagnostics must never complete, cancel or revive a request. */}
    }
    private static string MainRequestDiagnosticError(Exception error)=>error switch {
        OperationCanceledException=>"cancelled",UnauthorizedAccessException=>"unauthorized",ArgumentException=>"argument",
        NotSupportedException=>"unsupported",ObjectDisposedException=>"disposed",InvalidOperationException=>"invalid-operation",_=>"other"
    };
    internal bool WebRequestHasInterests=>webRequestListeners.Count!=0 || webRequestBackgroundInterests.Values.Any(value=>value.Filters.Count!=0) || ResponseFilterHasInterests || DeclarativeHeadersHaveInterests;
    private bool HasWebRequestWork(string id)=>webRequestIntercepts.Values.Any(value=>value.InterestedOwners.Contains(id)) || HasResponseFilterWork(id);
    private static void WebRequestKeys(JsonElement value,params string[] names)
    {
        Keys(value,names);if(value.ValueKind!=JsonValueKind.Object)throw new ArgumentException("Expected webRequest properties.");
        var seen=new HashSet<string>(StringComparer.Ordinal);foreach(var field in value.EnumerateObject())if(!seen.Add(field.Name))throw new ArgumentException("Duplicate webRequest property.");
    }
    private static string WebRequestToken(JsonElement args,string name)
    {
        var token=Text(args,name);if(token.Length is <1 or >128 || token.Any(char.IsControl))throw new ArgumentException("Invalid webRequest token.");return token;
    }
    private static string WebRequestDecimal(JsonElement args,string name)
    {
        var token=Text(args,name);if(token.Length is <1 or >20 || !ulong.TryParse(token,NumberStyles.None,CultureInfo.InvariantCulture,out var number) || number==0 || number.ToString(CultureInfo.InvariantCulture)!=token)throw new ArgumentException("Invalid native request identity.");return token;
    }
    private static string[] WebRequestStrings(JsonElement value,string name,bool required=false)
    {
        if(!value.TryGetProperty(name,out var list)){if(required)throw new ArgumentException("Missing webRequest "+name+".");return [];}
        if(list.ValueKind!=JsonValueKind.Array || list.GetArrayLength()>256)throw new ArgumentException("Invalid webRequest "+name+".");
        return list.EnumerateArray().Select(item=>item.ValueKind==JsonValueKind.String && item.GetString() is {Length:>0 and <=2048} text && !text.Any(char.IsControl)?text:throw new ArgumentException("Invalid webRequest filter item.")).Distinct(StringComparer.Ordinal).ToArray();
    }
    private WebRequestFilter WebRequestFilterFrom(InstalledExtension owner,string eventName,JsonElement args)
    {
        var filter=Value(args,"filter");WebRequestKeys(filter,"urls","types","tabId","windowId");
        var urls=WebRequestStrings(filter,"urls",true);if(urls.Length==0 || urls.Sum(value=>value.Length)>65536)throw new ArgumentException("A bounded nonempty URL filter is required.");
        var patterns=new List<WebRequestPattern>();
        foreach(var input in urls){
            var ownResource=host.SupportsNativeExtensionResources && input.StartsWith(host.PublicExtensionResourceUrl(owner.Id,""),StringComparison.Ordinal);
            if(!ExtensionManager.IsHostPermissionPattern(input) && !ownResource)throw new NotSupportedException("Only HTTP(S) and this extension's exact public-resource URL patterns are supported.");
            if(ownResource && (eventName!="onBeforeRequest" || input.Contains('?') || input.Contains('#')))throw new NotSupportedException("Public resources support before-request path guards only.");
            var pattern=input=="<all_urls>"?"*://*/*":input;var split=pattern.IndexOf("://",StringComparison.Ordinal);var slash=pattern.IndexOf('/',split+3);
            // A nonbacktracking path matcher avoids moving adversarial glob
            // work from an extension renderer into the browser UI thread.
            var path=new Regex("\\A"+Regex.Escape(pattern[slash..]).Replace("\\*",".*",StringComparison.Ordinal)+"\\z",RegexOptions.CultureInvariant|RegexOptions.NonBacktracking,TimeSpan.FromMilliseconds(25));
            patterns.Add(new(pattern[..split],pattern[(split+3)..slash],path));
        }
        var types=filter.TryGetProperty("types",out _)?WebRequestStrings(filter,"types"):null;
        if(types?.Any(type=>!WebRequestTypes.Contains(type))==true)throw new NotSupportedException("A requested webRequest resource type is not supported.");
        int? tab=filter.TryGetProperty("tabId",out _)?Integer(filter,"tabId",-2):null,window=filter.TryGetProperty("windowId",out _)?Integer(filter,"windowId",-2):null;
        if(tab is {} selectedTab && selectedTab< -1 || window is {} selectedWindow && selectedWindow< -1)throw new ArgumentException("Invalid webRequest tab/window filter.");
        var extra=WebRequestStrings(args,"extraInfoSpec");
        if(extra.Any(value=>value is not ("blocking" or "asyncBlocking" or "requestHeaders" or "responseHeaders" or "extraHeaders")))throw new NotSupportedException("This webRequest extra is not implemented.");
        var asynchronous=extra.Contains("asyncBlocking",StringComparer.Ordinal);
        if(asynchronous && (eventName!="onAuthRequired" || extra.Contains("blocking",StringComparer.Ordinal)))throw new ArgumentException("asyncBlocking applies only to authentication and cannot be combined with blocking.");
        var blocking=asynchronous || extra.Contains("blocking",StringComparer.Ordinal);
        var requestHeaders=extra.Contains("requestHeaders",StringComparer.Ordinal);var responseHeaders=extra.Contains("responseHeaders",StringComparer.Ordinal);
        // Chromium-flavored packages request extraHeaders to observe Cookie and
        // other sensitive request fields. This existing UI/Network broker already
        // provides the real Curl-prepared map, after native Cookie selection.
        // Admit that visibility marker only on these actual header stages; it
        // does not broaden grants or claim libcurl-generated/auth header coverage.
        if(extra.Contains("extraHeaders",StringComparer.Ordinal) && (!host.SupportsExtensionNetworkFiltering || !requestHeaders || eventName is not ("onBeforeSendHeaders" or "onSendHeaders")))throw new NotSupportedException("extraHeaders requires an actual native request-header stage.");
        if(blocking && !WebRequestBlockingEvents.Contains(eventName) || requestHeaders && eventName is not ("onBeforeSendHeaders" or "onSendHeaders") || responseHeaders && eventName is not ("onHeadersReceived" or "onResponseStarted" or "onBeforeRedirect" or "onCompleted" or "onAuthRequired"))throw new ArgumentException("The requested extra does not apply to this webRequest event.");
        if(blocking && !manager.HasPermission(owner,"webRequestBlocking"))throw new UnauthorizedAccessException("The webRequestBlocking permission is not granted.");
        return new(patterns.ToArray(),types,tab,window,blocking,requestHeaders,responseHeaders,asynchronous);
    }
    private object? DispatchWebRequest(Endpoint sender,string method,JsonElement args)
    {
        if(sender.Role is not ("background" or "popup" or "options"))throw new UnauthorizedAccessException("webRequest requires an authenticated extension page.");
        if(method=="webRequest.capabilities"){WebRequestKeys(args);return new {headers=host.SupportsExtensionNetworkFiltering,responseData=host.SupportsExtensionNetworkFiltering,authentication=host.SupportsExtensionHTTPAuthentication,declarativeHeaders=DeclarativeHeadersPublished(sender)};}
        var owner=EnabledExtension(sender.Id);
        if(method=="webRequest.reply")return ReplyWebRequest(sender,owner,args);
        if(!manager.HasPermission(owner,"webRequest"))throw new UnauthorizedAccessException("The webRequest permission is not granted.");
        if(method=="webRequest.handlerBehaviorChanged")return DispatchHandlerBehaviorChanged(sender,owner,args);
        var eventName=args.TryGetProperty("eventName",out _)?Text(args,"eventName"):"onBeforeRequest";
        if(eventName=="onAuthRequired" && !manager.HasPermission(owner,"webRequestBlocking"))throw new UnauthorizedAccessException("Authentication requires webRequestBlocking.");
        if(!WebRequestEvents.Contains(eventName) || eventName=="onAuthRequired" && !host.SupportsExtensionHTTPAuthentication || eventName is not ("onBeforeRequest" or "onAuthRequired") && !host.SupportsExtensionNetworkFiltering)throw new NotSupportedException("This webRequest event is not available in the current engine.");
        var token=WebRequestToken(args,"listenerToken");var key=(sender.DocumentId,eventName,token);var interestKey=eventName+"/"+token;
        switch(method){
            case "webRequest.listen":
                WebRequestKeys(args,"eventName","listenerToken","filter","extraInfoSpec");
                if(!webRequestListeners.ContainsKey(key) && (webRequestListeners.Count>=256 || webRequestListeners.Values.Count(value=>value.Owner.Id==owner.Id)>=64))throw new InvalidOperationException("Too many webRequest listeners.");
                var filter=WebRequestFilterFrom(owner,eventName,args);webRequestListeners[key]=new(sender,owner,eventName,token,filter,checked(++webRequestListenerSerial));
                if(sender.Role=="background"){
                    var interest=WebRequestBackground(owner,sender.Epoch);interest.Filters[interestKey]=new(eventName,filter);
                }
                Queue(PublishWebRequestInterests);return null;
            case "webRequest.unlisten":
                WebRequestKeys(args,"eventName","listenerToken");webRequestListeners.Remove(key);
                if(sender.Role=="background" && webRequestBackgroundInterests.TryGetValue(owner.Id,out var background) && background.Epoch==sender.Epoch)background.Filters.Remove(interestKey);
                ResolveRemovedWebRequestListener(sender,token,eventName);Queue(PublishWebRequestInterests);return null;
            case "webRequest.has":WebRequestKeys(args,"eventName","listenerToken");return webRequestListeners.TryGetValue(key,out var value) && value.Sender==sender;
            default:throw new NotSupportedException("This webRequest API is not implemented.");
        }
    }
    private WebRequestBackgroundInterest WebRequestBackground(InstalledExtension owner,string epoch)
    {
        if(!webRequestBackgroundInterests.TryGetValue(owner.Id,out var value) || !ReferenceEquals(value.Owner,owner))webRequestBackgroundInterests[owner.Id]=value=new(owner,epoch);
        if(value.Epoch!=epoch){value.Epoch=epoch;value.Filters.Clear();}return value;
    }
    private void WebRequestBackgroundReady(Endpoint sender)
    {
        if(sender.Role!="background")return;
        // A woken realm can intentionally register no listeners. Its old idle
        // interest metadata must not cause every later request to wake it again.
        WebRequestBackground(EnabledExtension(sender.Id),sender.Epoch);Queue(PublishWebRequestInterests);
    }
    private bool WebRequestOwnerCurrent(InstalledExtension owner,bool blocking=false)
        =>manager.Installed.Any(value=>ReferenceEquals(value,owner) && value.Enabled && value.Unsupported.Length==0)
            && manager.HasPermission(owner,"webRequest") && (!blocking || manager.HasPermission(owner,"webRequestBlocking"));
    private bool WebRequestGranted(InstalledExtension owner,WebRequestIntercept request)
        =>WebRequestOwnerCurrent(owner) && (request.PublicResourceOwner.Length!=0
            ?request.PublicResourceOwner==owner.Id
            :manager.HasHostPermission(owner.Id,request.Url.AbsoluteUri,request.Tab.ExtensionTabId)
                && (request.EffectiveDocumentUrl.Length!=0?manager.HasHostPermission(owner.Id,request.EffectiveDocumentUrl,request.Tab.ExtensionTabId):request.InitialMainNavigation));
    private static (string EffectiveUrl,bool InitialMainNavigation) ReadLegacyWebRequestPrincipal(JsonElement metadata,string document)
    {
        var effective=Text(metadata,"effectiveDocumentUrl");var state=Text(metadata,"documentPrincipalState");
        if(document.Length>8192 || document.Any(char.IsControl) || effective.Length>8192 || effective.Any(char.IsControl))throw new UnauthorizedAccessException("Invalid native document principal.");
        if(state=="initial-main-navigation" && effective.Length==0 && document is "" or "about:blank")return("",true);
        if(!Uri.TryCreate(effective,UriKind.Absolute,out var principal) || principal.Scheme is not ("http" or "https") || principal.UserInfo.Length!=0)throw new UnauthorizedAccessException("No native HTTP document principal.");
        var actualKind=document.Split('?', '#')[0];
        if(state=="http"?document!=effective:state!="inherited" || actualKind is not ("about:blank" or "about:srcdoc"))throw new UnauthorizedAccessException("The native document principal differs.");
        return(effective,false);
    }
    private bool WebRequestCurrent(WebRequestIntercept request)=>!disposed && !request.NativeCancelled && request.Revision==Volatile.Read(ref webRequestRevision)
        && bridge.IsCurrentCreationLease(request.Creation) && !request.Tab.Closed && !request.Tab.RendererTerminated && request.Tab.Page==request.Page
        && (!request.HTTPAuthentication || host.HTTPAuthenticationCurrent(request.Tab,request.Page,request.HTTPAuthGeneration))
        && (!request.NetworkBroker || NetworkBrokerCurrent(request.Tab,request.Page,request.NetworkEpoch))
        && webRequestIntercepts.TryGetValue(request.Key,out var current) && ReferenceEquals(current,request);
    private static bool StartupProtectedRequest(WebRequestIntercept request)=>!request.Tab.IsExtensionHost && request.PublicResourceOwner.Length==0 && !request.OwnPrivateResourcePage;
    private bool WebRequestProtectionCurrent(WebRequestIntercept request)=>request.HTTPAuthentication || !StartupProtectedRequest(request) || request.ProtectionReady && !startupProtection.IsPending && request.ProtectionRevision==startupProtection.Revision;
    // One tab's requests cannot use up the table for other tabs.
    private const int MaximumWebRequests=1024,WebRequestsPerTab=128;
    private bool WebRequestSpace(EngineTab tab)=>webRequestIntercepts.Count<MaximumWebRequests && webRequestIntercepts.Values.Count(value=>ReferenceEquals(value.Tab,tab))<WebRequestsPerTab;
    // Adapter frame numbers become the browser's own, as in the network events.
    // The message names no native parent frame, so only a frame with a content
    // script can be found; another parent keeps the adapter's number.
    private (int Frame,int Parent) WebRequestFrames(EngineTab tab,JsonElement data,int frame,int parent)
    {
        if(frame!=0){
            frame=PublicFrameId(tab,WebRequestDecimal(data,"nativeFrameId"),false);
            if(frame<=0)throw new UnauthorizedAccessException("Invalid native request frame identity.");
        }
        if(parent>0)parent=endpoints.Values.FirstOrDefault(value=>value.Role=="content" && value.TabId==tab.ExtensionTabId && value.RendererFrameId==parent)?.BrowserFrameId??parent;
        return(frame,parent);
    }
    // The context message has no proof of its sender: another web process can
    // name this tab. The space limit keeps the damage to the named tab.
    private bool WebRequestNotification(string name,JsonElement data)
    {
        // V2 headers/body bytes arrive only through the actual UI-page broker.
        // A renderer's context message is never a substitute for that callback.
        if(name is "FluentExtensions.ResponseFilterEvent" or "FluentExtensions.RequestStage" or "FluentExtensions.RequestEvent")return true;
        if(name is not ("FluentExtensions.RequestIntercept" or "FluentExtensions.RequestInterceptCancelled"))return false;
        var diagnosticCategory="envelope";var subframeRoute="";var subframeToken="";var subframe=false;
        EngineTab? diagnosticTab=null;Uri? diagnosticUrl=null;
        try{
            var metadata=Value(data,"metadata");
            subframe=Text(metadata,"type")=="sub_frame";
            if(subframe){subframeRoute=Text(data,"nativeSubframeReplyRoute");subframeToken=Text(data,"nativeSubframeReplyToken");}
            var eventName=Text(data,"eventName");if(eventName.Length==0 && metadata.ValueKind==JsonValueKind.Object)eventName=Text(metadata,"eventName");if(eventName.Length==0)eventName="onBeforeRequest";
            if(eventName!="onBeforeRequest")return true;
            var task=Text(data,"taskId");if(task.Length==0)task="0";if(task!="0")task=WebRequestDecimal(data,"taskId");
            var process=WebRequestToken(data,"processId");var key=process+"/"+eventName+"/"+task;
            if(name=="FluentExtensions.RequestInterceptCancelled"){
                dispatcher.TryEnqueue(()=>{if(webRequestIntercepts.TryGetValue(key,out var cancelled)){cancelled.NativeCancelled=true;TraceMainRequest(cancelled,"native-cancel","reason-unavailable");if(cancelled.Type=="sub_frame")TracePublicSubframeReply(cancelled.Tab,cancelled.Url,PublicSubframeReplyEvent.Cancelled);CompleteWebRequest(cancelled,new());}});return true;
            }
            diagnosticCategory="target-url";
            var tab=host.ExtensionRequestTarget(Integer(data,"tabId",-1));var address=Text(metadata,"url");
            if(!Uri.TryCreate(address,UriKind.Absolute,out var url) || url.Scheme is not ("http" or "https") || url.UserInfo.Length!=0 || address.Any(char.IsControl))throw new ArgumentException("Invalid native HTTP request URL.");
            var type=Text(metadata,"type");if(!WebRequestTypes.Contains(type))throw new NotSupportedException("Unsupported native request resource type.");
            subframe=type=="sub_frame";
            if(subframe){
                // Capture before principal parsing so a refused request can
                // cancel its actual actor. This does not bypass that parsing.
                diagnosticTab=tab;diagnosticUrl=url;TracePublicSubframeReply(tab,url,PublicSubframeReplyEvent.Received);
                if(subframeRoute=="provisional-child")subframeToken=WebRequestDecimal(data,"nativeSubframeReplyToken");
                else if(subframeRoute!="committed-main" || subframeToken.Length!=0)throw new UnauthorizedAccessException("The native subframe reply owner is unavailable.");
            }
            var method=Text(metadata,"method");if(method.Length is <1 or >64 || method.Any(value=>!char.IsAsciiLetterOrDigit(value) && !"!#$%&'*+-.^_`|~".Contains(value)))throw new ArgumentException("Invalid native HTTP method.");
            diagnosticCategory="document-principal";
            var document=Text(metadata,"documentUrl");string around;
            // A frame that starts in its own process doesn't know the page
            // around it. The browser's frame tree does.
            var principal=(EffectiveUrl:"",InitialMainNavigation:false);
            if(subframe && Text(metadata,"documentPrincipalState")=="unavailable" && Text(metadata,"effectiveDocumentUrl").Length==0 && WebKitHost.IsBlankDocument(document)
                && (around=host.BlankFramePrincipal(tab,WebRequestDecimal(data,"nativeFrameId"))).Length!=0){principal.EffectiveUrl=around;document="";}
            else principal=ReadLegacyWebRequestPrincipal(metadata,document);
            var requestId=Text(metadata,"requestId");if(requestId.Length is <1 or >128 || requestId.Any(char.IsControl))requestId=task;
            diagnosticCategory="frame-attestation";
            var frame=Integer(data,"browserFrameId",-1);var parent=Integer(data,"parentFrameId",-1);if(frame<0 || parent< -1)throw new ArgumentException("Invalid native request frame identity.");
            var nativeMainFrame=type=="main_frame" && frame==0 && parent==-1?WebRequestDecimal(data,"nativeFrameId"):"";
            if(principal.InitialMainNavigation && (frame!=0 || parent!=-1 || type!="main_frame" || !host.IsInitialMainResource(tab,nativeMainFrame,url)))throw new UnauthorizedAccessException("The initial main navigation was not attested.");
            // No native frame lookup for a request that is refused anyway.
            var refused=!WebRequestSpace(tab) || webRequestIntercepts.ContainsKey(key);
            if(!refused)(frame,parent)=WebRequestFrames(tab,data,frame,parent);
            var operation=new WebRequestIntercept(task,process,tab,url,method,type,process+":"+requestId,document,frame,parent,Volatile.Read(ref webRequestRevision),bridge.CaptureCreationLease()){
                EventName=eventName,Metadata=metadata.Clone(),EffectiveDocumentUrl=principal.EffectiveUrl,InitialMainNavigation=principal.InitialMainNavigation,
                AuthenticatedSubframeReplyToken=subframeToken,NativeSubframeReplyRoute=subframeRoute,
                ProvisionalMainFrameId=nativeMainFrame.Length!=0 && host.IsCurrentProvisionalMainResource(tab,nativeMainFrame,url)?nativeMainFrame:""
            };
            TraceMainRequest(operation,"received","attested");
            if(refused || webRequestIntercepts.ContainsKey(operation.Key)){
                TraceMainRequest(operation,"decision","task-quota-or-duplicate");
                operation.Cancellation.Dispose();dispatcher.TryEnqueue(()=>ResumeWebRequest(operation,new(true)));return true;
            }
            webRequestIntercepts.Add(operation.Key,operation);
            if(!TryQueueCreationWork(()=>{operation.Started=true;_=RunWebRequest(operation);},()=>CompleteWebRequest(operation,new(true))))CompleteWebRequest(operation,new(true));
        }catch(Exception error){
            if(subframe && diagnosticTab!=null && diagnosticUrl!=null)TracePublicSubframeReply(diagnosticTab,diagnosticUrl,
                diagnosticCategory=="document-principal"?PublicSubframeReplyEvent.PrincipalRejected:PublicSubframeReplyEvent.MetadataRejected);
            try{if(Text(Value(data,"metadata"),"type")=="main_frame" && Interlocked.Increment(ref mainRequestRejectionCount)<=16)Log.Write($"Main request diagnostic v1 stage=rejected category={diagnosticCategory} errorType={MainRequestDiagnosticError(error)}");}catch{}
            // A covered request whose metadata cannot be authenticated cancels;
            // it must not silently become unfiltered traffic during startup.
            try{
                var task=WebRequestDecimal(data,"taskId");var process=WebRequestToken(data,"processId");var tab=host.ExtensionRequestTarget(Integer(data,"tabId",-1));var page=tab.Page;
                var eventName=Text(data,"eventName");var metadata=Value(data,"metadata");if(eventName.Length==0 && metadata.ValueKind==JsonValueKind.Object)eventName=Text(metadata,"eventName");if(eventName.Length==0)eventName="onBeforeRequest";
                dispatcher.TryEnqueue(()=>{
                    if(tab.Closed || tab.Page!=page)return;
                    var reply=new {taskId=task,processId=process,eventName,cancel=true,redirectUrl=""};
                    if(subframe){
                        if(subframeRoute=="provisional-child"){
                            var queued=host.QueueAuthenticatedSubframeRequestCompletion(tab,page,subframeToken,reply);
                            if(diagnosticUrl!=null)TracePublicSubframeReply(tab,diagnosticUrl,queued?PublicSubframeReplyEvent.Queued:PublicSubframeReplyEvent.Denied);
                            return;
                        }
                        if(subframeRoute!="committed-main")return;
                    }
                    bridge.SendToPage(page,"FluentExtensions.CompleteRequest",reply);
                });
            }catch{/* Native deadline/cancellation remains the final fallback. */}
        }
        return true;
    }
    private Task<T> WebRequestUI<T>(Func<T> action)
    {
        if(dispatcher.HasThreadAccess){try{return Task.FromResult(action());}catch(Exception error){return Task.FromException<T>(error);}}
        var completion=new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        if(!dispatcher.TryEnqueue(()=>{try{completion.TrySetResult(action());}catch(Exception error){completion.TrySetException(error);}}))completion.TrySetException(new OperationCanceledException("The browser dispatcher closed."));
        return completion.Task;
    }
    private async Task RunWebRequest(WebRequestIntercept request)
    {
        try{
            TraceMainRequest(request,"start","queued-work-entered");
            // This wait has no fabricated readiness timeout. The native paused
            // request still has its fail-closed deadline and cancellation path.
            if(StartupProtectedRequest(request))await startupProtection.WaitUntilReadyAsync(request.Cancellation.Token).ConfigureAwait(false);
            TraceMainRequest(request,"protection","initial-wait-complete");
            // Only a background that can decide about this request holds it up.
            var passive=new List<string>();
            var wake=await WebRequestUI(()=>{
                if(!WebRequestCurrent(request))return Array.Empty<Task<Endpoint>>();
                var owners=webRequestBackgroundInterests.Values.Where(value=>WebRequestGranted(value.Owner,request) && value.Filters.Values.Any(interest=>interest.EventName==request.EventName && interest.Filter.Matches(request))).ToArray();
                foreach(var owner in owners)request.InterestedOwners.Add(owner.Owner.Id);
                var blocking=request.Paused && (webRequestListeners.Values.Any(listener=>listener.EventName==request.EventName && WebRequestGranted(listener.Owner,request) && listener.Filter.Blocking && listener.Filter.Matches(request))
                    || owners.Any(owner=>owner.Filters.Values.Any(interest=>interest.EventName==request.EventName && interest.Filter.Blocking && interest.Filter.Matches(request))));
                request.BlockingDecision=blocking;request.PublicResourceBlocking=blocking && request.PublicResourceOwner.Length!=0;
                var needed=new List<Task<Endpoint>>();
                foreach(var owner in owners.Where(value=>value.Owner.Background!=null)){
                    if(request.Paused && owner.Filters.Values.Any(interest=>interest.EventName==request.EventName && interest.Filter.Blocking && interest.Filter.Matches(request)))needed.Add(EnsureBackground(owner.Owner.Id).Ready.Task);
                    else passive.Add(owner.Owner.Id);
                }
                return needed.ToArray();
            }).ConfigureAwait(false);
            if(wake.Length!=0)await Task.WhenAll(wake).WaitAsync(request.Cancellation.Token).ConfigureAwait(false);
            TraceMainRequest(request,"background","wait-complete");
            // A real event-page wake establishes a new epoch. Its fresh parser
            // and actual listener publication must settle before dispatch.
            if(StartupProtectedRequest(request))await startupProtection.WaitUntilReadyAsync(request.Cancellation.Token).ConfigureAwait(false);
            await WebRequestUI(()=>{
                if(!WebRequestCurrent(request))throw new OperationCanceledException();
                request.ProtectionRevision=startupProtection.Revision;request.ProtectionReady=true;
                if(!WebRequestProtectionCurrent(request))throw new OperationCanceledException();
                TraceMainRequest(request,"protection","current");
                // uBO's returned Promise owns suspend/unsuspend readiness. Give
                // it25s, below the native30s cancel deadline, without a sleep.
                request.Cancellation.CancelAfter(TimeSpan.FromSeconds(25));
                ApplyDeclarativeHeaderStart(request);
                if(!request.BlockingDecision && !request.DeclarativeHeaderDecision)ResumeWebRequest(request,new());return true;
            }).ConfigureAwait(false);
            // Observers start after the request was released. Those that are awake
            // get the event now with everyone else, the others when they are ready.
            var late=passive.Count==0?Array.Empty<Task>():await WebRequestUI(()=>passive.Select(id=>PassiveBackground(id,5)).Where(task=>!task.IsCompleted).ToArray()).ConfigureAwait(false);
            var delivered=new HashSet<WebRequestListener>(ReferenceEqualityComparer.Instance);
            if(request.EventName is "onBeforeSendHeaders" or "onHeadersReceived"){
                // Each header listener sees the accepted edits of its preceding
                // listener. Never race independent full-header replacements.
                var listeners=await WebRequestUI(()=>webRequestListeners.Values.Where(value=>value.EventName==request.EventName).OrderBy(value=>value.Serial).ToArray()).ConfigureAwait(false);
                foreach(var listener in listeners){
                    delivered.Add(listener);
                    var invocation=await WebRequestUI(()=>DeliverWebRequest(request,listener)).ConfigureAwait(false);if(invocation==null)continue;
                    var decision=await invocation.Reply.Task.WaitAsync(request.Cancellation.Token).ConfigureAwait(false);
                    var cancelled=await WebRequestUI(()=>{
                        if(!WebRequestCurrent(request) || !WebRequestProtectionCurrent(request) || !WebRequestListenerCurrent(listener) || !WebRequestGranted(listener.Owner,request))throw new OperationCanceledException();
                        if(decision.RequestHeaders!=null){ExtensionWebRequestHeaders.RequireTransportUnchanged(request.RequestHeaders,decision.RequestHeaders);request.RequestHeadersChanged|=!ExtensionWebRequestHeaders.Same(request.RequestHeaders,decision.RequestHeaders);request.RequestHeaders=decision.RequestHeaders;}
                        if(decision.ResponseHeaders!=null){
                            ExtensionWebRequestHeaders.RequireTransportUnchanged(request.ResponseHeaders,decision.ResponseHeaders);
                            var merged=ExtensionWebRequestHeaders.PreservePeerPolicies(request.ResponseHeaders,decision.ResponseHeaders,listener.Owner.Id,request.PolicyContributions);
                            merged=ExtensionWebRequestHeaders.Read(JsonSerializer.SerializeToElement(merged));request.ResponseHeadersChanged|=!ExtensionWebRequestHeaders.Same(request.ResponseHeaders,merged);request.ResponseHeaders=merged;
                        }
                        // A later imperative listener must see the declarative
                        // result too, rather than a prior listener's attempt
                        // to restore a removed or locked header.
                        ReassertDeclarativeHeaders(request);
                        return decision.Cancel;
                    }).ConfigureAwait(false);
                    if(cancelled)break;
                }
            }else{
                var replies=await WebRequestUI(()=>{
                    if(!WebRequestCurrent(request) || !WebRequestProtectionCurrent(request))throw new OperationCanceledException();
                    foreach(var listener in webRequestListeners.Values.OrderBy(value=>value.Serial).ToArray()){delivered.Add(listener);DeliverWebRequest(request,listener);}
                    return request.Invocations.Select(value=>value.Reply.Task).ToArray();
                }).ConfigureAwait(false);
                if(replies.Length!=0)await Task.WhenAll(replies).WaitAsync(request.Cancellation.Token).ConfigureAwait(false);
            }
            if(late.Length!=0){
                // Every decision is in. The request goes on before the wait.
                await WebRequestUI(()=>{ReassertDeclarativeHeaders(request);ResumeWebRequest(request,WebRequestDecisionFor(request));return true;}).ConfigureAwait(false);
                await Task.WhenAll(late).WaitAsync(request.Cancellation.Token).ConfigureAwait(false);
                await WebRequestUI(()=>{
                    if(!WebRequestCurrent(request) || !WebRequestProtectionCurrent(request))return false;
                    foreach(var listener in webRequestListeners.Values.Where(value=>passive.Contains(value.Owner.Id) && !delivered.Contains(value)).OrderBy(value=>value.Serial).ToArray())DeliverWebRequest(request,listener);
                    return true;
                }).ConfigureAwait(false);
            }
        }catch(OperationCanceledException){request.FailedClosed=true;TraceMainRequest(request,"work-error","cancelled");}
        catch(Exception error){request.FailedClosed=true;TraceMainRequest(request,"work-error",MainRequestDiagnosticError(error));Log.Write("Extension request interception: "+error.GetType().Name);}
        finally{
            try{await WebRequestUI(()=>{
                try{ReassertDeclarativeHeaders(request);}catch(Exception error){request.FailedClosed=true;Log.Write("Declarative header completion: "+error.GetType().Name);}
                CompleteWebRequest(request,WebRequestDecisionFor(request));request.DeclarativePlans=null;return true;
            }).ConfigureAwait(false);}catch{}
            request.Cancellation.Dispose();
        }
    }
    private WebRequestInvocation? DeliverWebRequest(WebRequestIntercept request,WebRequestListener listener)
    {
        if(!WebRequestCurrent(request) || !WebRequestProtectionCurrent(request)){request.FailedClosed=true;return null;}
        if(listener.EventName!=request.EventName || !WebRequestGranted(listener.Owner,request) || !listener.Filter.Matches(request) || !WebRequestListenerCurrent(listener))return null;
        var details=new Dictionary<string,object?>{{"requestId",request.RequestId},{"url",request.Url.AbsoluteUri},{"method",request.Method},{"type",request.Type},{"tabId",request.Tab.ExtensionTabId},{"frameId",request.FrameId},{"parentFrameId",request.ParentFrameId},{"timeStamp",request.TimeStamp},{"incognito",false}};
        // An extension can guard its own declared assets without permission
        // to read the requesting website. Redact website URL metadata in that
        // case; possession of an asset never widens host permissions.
        if(request.DocumentUrl.Length!=0 && (request.PublicResourceOwner.Length==0 || request.OwnPrivateResourcePage || manager.HasHostPermission(listener.Owner.Id,request.DocumentUrl,request.Tab.ExtensionTabId)))details["documentUrl"]=request.DocumentUrl;
        if(request.PublicResourceOwner.Length!=0 && request.FrameId!=0)details.Remove("parentFrameId"); // Native resource facts do not expose the parent.
        foreach(var name in new[]{"statusCode","statusLine","fromCache","ip","redirectUrl","error","challenger","scheme","realm","isProxy","previousFailureCount"})if(request.Metadata.TryGetProperty(name,out var value))details[name]=value.Clone();
        if(listener.Filter.RequestHeaders)details["requestHeaders"]=request.RequestHeaders;
        if(listener.Filter.ResponseHeaders)details["responseHeaders"]=request.ResponseHeaders;
        request.InterestedOwners.Add(listener.Owner.Id);Touch(listener.Owner.Id);
        WebRequestInvocation? invocation=null;if(request.Paused && listener.Filter.Blocking){invocation=new(listener);request.Invocations.Add(invocation);}
        bridge.SendEvent(new {target=listener.Sender.Target,type="webRequest.event",eventName=request.EventName,requestToken=request.Token,listenerToken=listener.Token,blocking=invocation!=null,asyncBlocking=listener.Filter.AsyncBlocking,details});Schedule();return invocation;
    }
    private bool WebRequestListenerCurrent(WebRequestListener listener)=>WebRequestOwnerCurrent(listener.Owner,listener.Filter.Blocking || listener.EventName=="onAuthRequired")
        && endpoints.TryGetValue(listener.Sender.DocumentId,out var endpoint) && endpoint==listener.Sender && bridge.IsCurrentNativeIdentity(listener.Sender.NativeCreation)
        && webRequestListeners.TryGetValue((listener.Sender.DocumentId,listener.EventName,listener.Token),out var current) && ReferenceEquals(current,listener);
    private object? ReplyWebRequest(Endpoint sender,InstalledExtension owner,JsonElement args)
    {
        WebRequestKeys(args,"requestToken","listenerToken","result","error");var token=WebRequestToken(args,"requestToken");var listener=WebRequestToken(args,"listenerToken");
        var request=webRequestIntercepts.Values.SingleOrDefault(value=>value.Token==token);if(request==null)return null;
        var invocation=request.Invocations.SingleOrDefault(value=>value.Listener.Sender==sender && value.Listener.Token==listener);if(invocation==null)return null;
        if(!WebRequestCurrent(request) || !ReferenceEquals(invocation.Listener.Owner,owner) || !WebRequestListenerCurrent(invocation.Listener) || !WebRequestGranted(owner,request)){invocation.Reply.TrySetResult(new());return null;}
        try{
            var value=Value(args,"result");var decision=new WebRequestDecision();
            if(request.HTTPAuthentication){
                if(Text(args,"error").Length==0 && value.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined)){
                    WebRequestKeys(value,"cancel","authCredentials");var cancel=Boolean(value,"cancel")??false;
                    HTTPAuthCredential? credential=value.TryGetProperty("authCredentials",out var auth)?ReadHTTPAuthCredential(auth):null;
                    if(cancel && credential!=null)throw new ArgumentException("Authentication cannot both cancel and supply credentials.");
                    decision=new(cancel,AuthCredential:credential);
                }
                invocation.Reply.TrySetResult(decision);return null;
            }
            if(Text(args,"error").Length==0 && value.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined)){
                WebRequestKeys(value,"cancel","redirectUrl","requestHeaders","responseHeaders");var cancel=Boolean(value,"cancel")??false;string? redirect=null;
                if(value.TryGetProperty("redirectUrl",out var destination)){
                    if(request.EventName!="onBeforeRequest")throw new NotSupportedException("Redirects are not implemented at this network stage.");
                    if(destination.ValueKind!=JsonValueKind.String || destination.GetString() is not {Length:>0 and <=8192} address || address.Any(char.IsControl))throw new ArgumentException("Invalid extension redirect URL.");
                    if(!Uri.TryCreate(address,UriKind.Absolute,out var uri) || uri.UserInfo.Length!=0 || (uri.Scheme is not ("http" or "https") && !host.IsPublicExtensionResourceUrlForOwner(owner.Id,address)))throw new UnauthorizedAccessException("The redirect is not HTTP(S) or this extension's public resource.");
                    redirect=uri.AbsoluteUri;
                }
                ExtensionHttpHeader[]? requestHeaders=null,responseHeaders=null;
                if(value.TryGetProperty("requestHeaders",out var requestValues)){
                    if(request.EventName!="onBeforeSendHeaders")throw new ArgumentException("Request headers apply only to onBeforeSendHeaders.");
                    requestHeaders=ExtensionWebRequestHeaders.Read(requestValues);ExtensionWebRequestHeaders.RequireTransportUnchanged(request.RequestHeaders,requestHeaders);
                }
                if(value.TryGetProperty("responseHeaders",out var responseValues)){
                    if(request.EventName!="onHeadersReceived")throw new ArgumentException("Response headers apply only to onHeadersReceived.");
                    responseHeaders=ExtensionWebRequestHeaders.Read(responseValues);ExtensionWebRequestHeaders.RequireTransportUnchanged(request.ResponseHeaders,responseHeaders);
                }
                if(cancel && redirect!=null)throw new ArgumentException("A blocking response cannot both cancel and redirect.");decision=new(cancel,redirect,requestHeaders,responseHeaders);
            }
            invocation.Reply.TrySetResult(decision);return null;
        }catch{
            // An invalid listener result is an ignored result, not a five-second
            // stall of the website while its private reply error is reported.
            invocation.Reply.TrySetResult(request.HTTPAuthentication?new():new(true));throw;
        }
    }
    private WebRequestDecision WebRequestDecisionFor(WebRequestIntercept request)
    {
        if(request.FailedClosed || !WebRequestCurrent(request) || !WebRequestProtectionCurrent(request)){TraceMainRequest(request,"decision",request.FailedClosed?"failed-closed":"authority-or-protection-unavailable");return new(true);}string? redirect=null;
        if(request.BlockingDecision && (request.Invocations.Count==0 || request.Invocations.Any(value=>!value.Reply.Task.IsCompletedSuccessfully || !WebRequestListenerCurrent(value.Listener) || !WebRequestGranted(value.Listener.Owner,request)))){TraceMainRequest(request,"decision","blocking-listener-unavailable");return new(true);}
        if(request.PublicResourceBlocking && (request.Invocations.Count==0 || request.Invocations.Any(value=>!value.Reply.Task.IsCompletedSuccessfully))){TraceMainRequest(request,"decision","public-listener-unavailable");return new(true);}
        foreach(var invocation in request.Invocations.OrderBy(value=>value.Listener.Serial)){
            if(!invocation.Reply.Task.IsCompletedSuccessfully || !WebRequestListenerCurrent(invocation.Listener) || !WebRequestGranted(invocation.Listener.Owner,request))continue;
            var decision=invocation.Reply.Task.Result;if(decision.Cancel){TraceMainRequest(request,"decision","listener-cancel");return new(true);}
            if(decision.Redirect!=null && (Uri.TryCreate(decision.Redirect,UriKind.Absolute,out var url) && (url.Scheme is "http" or "https") || host.IsPublicExtensionResourceUrlForOwner(invocation.Listener.Owner.Id,decision.Redirect)))redirect=decision.Redirect;
        }
        var headerAuthority=request.Invocations.Where(value=>value.Reply.Task.IsCompletedSuccessfully && (value.Reply.Task.Result.RequestHeaders!=null || value.Reply.Task.Result.ResponseHeaders!=null))
            .All(value=>WebRequestListenerCurrent(value.Listener) && WebRequestGranted(value.Listener.Owner,request));
        TraceMainRequest(request,"decision",redirect==null?"allow":"allow-redirect");
        return new(false,redirect,headerAuthority && request.RequestHeadersChanged?request.RequestHeaders:null,headerAuthority && request.ResponseHeadersChanged?request.ResponseHeaders:null);
    }
    private void ResumeWebRequest(WebRequestIntercept request,WebRequestDecision decision)
    {
        if(request.NativeResumed || request.NativeCancelled)return;request.NativeResumed=true;
        TraceMainRequest(request,"resume",decision.Cancel?"cancel-requested":"allow-requested");
        if(request.PublicResourceCompleted!=null){request.PublicResourceCompleted(!disposed && request.Revision==Volatile.Read(ref webRequestRevision) && !decision.Cancel && decision.Redirect==null);return;}
        if(!request.Paused){TraceMainRedirect(request,decision,MainRedirectDiagnosticFields.Route.Notification);return;}
        if(request.HTTPAuthentication){CompleteHTTPAuthentication(request,decision);return;}
        if(request.Tab.Closed || request.Tab.RendererTerminated || request.Tab.Page!=request.Page)return;
        if(request.NetworkBroker){QueueNetworkStageCompletion(request,decision);return;}
        var reply=new Dictionary<string,object?>{{"taskId",request.TaskId},{"processId",request.ProcessId},{"eventName",request.EventName},{"cancel",decision.Cancel},{"redirectUrl",decision.Redirect??""}};
        if(decision.RequestHeaders!=null)reply["requestHeaders"]=decision.RequestHeaders;
        if(decision.ResponseHeaders!=null)reply["responseHeaders"]=decision.ResponseHeaders;
        if(request.Type=="sub_frame"){
            if(request.NativeSubframeReplyRoute=="provisional-child"){
                var queued=host.QueueAuthenticatedSubframeRequestCompletion(request.Tab,request.Page,request.AuthenticatedSubframeReplyToken,reply);
                if(!queued)request.FailedClosed=true;
                TracePublicSubframeReply(request.Tab,request.Url,queued?PublicSubframeReplyEvent.Queued:PublicSubframeReplyEvent.Denied);
                return;
            }
            if(request.NativeSubframeReplyRoute!="committed-main"){
                request.FailedClosed=true;TracePublicSubframeReply(request.Tab,request.Url,PublicSubframeReplyEvent.Denied);return;
            }
        }
        if(request.ProvisionalMainFrameId.Length!=0){
            var queued=host.QueueProvisionalMainRequestCompletion(request.Tab,request.Page,request.ProvisionalMainFrameId,request.Url,reply);
            if(!queued)request.FailedClosed=true;
            TraceMainRequest(request,"resume",queued?"queued-to-provisional":"provisional-route-denied");
            TraceMainRedirect(request,decision,queued?MainRedirectDiagnosticFields.Route.ProvisionalQueued:MainRedirectDiagnosticFields.Route.ProvisionalDenied);
            return;
        }
        try{bridge.SendToPage(request.Page,"FluentExtensions.CompleteRequest",reply);TraceMainRequest(request,"resume","posted-to-native");TraceMainRedirect(request,decision,MainRedirectDiagnosticFields.Route.CommittedPosted);}
        catch(Exception error){TraceMainRequest(request,"resume-error",MainRequestDiagnosticError(error));TraceMainRedirect(request,decision,MainRedirectDiagnosticFields.Route.ResumeError);Log.Write("Extension request completion: "+error.GetType().Name);}
    }
    private void CompleteWebRequest(WebRequestIntercept request,WebRequestDecision decision)
    {
        if(!webRequestIntercepts.Remove(request.Key))return;
        TraceMainRequest(request,"completion",request.NativeCancelled?"native-cancelled":decision.Cancel?"cancel":"allow");
        ResumeWebRequest(request,decision);request.Cancellation.Cancel();foreach(var invocation in request.Invocations)invocation.Reply.TrySetCanceled();
        RetireResponseRequest(request);if(!request.Started)request.Cancellation.Dispose();if(!disposed)Schedule();
    }
    private void ResolveRemovedWebRequestListener(Endpoint sender,string? token=null,string? eventName=null)
    {
        foreach(var invocation in webRequestIntercepts.Values.SelectMany(value=>value.Invocations).Where(value=>value.Listener.Sender==sender && (token==null || value.Listener.Token==token) && (eventName==null || value.Listener.EventName==eventName)))invocation.Reply.TrySetResult(invocation.Listener.EventName=="onAuthRequired"?new():new(true));
    }
    private void RemoveWebRequestEndpoint(Endpoint endpoint)
    {
        foreach(var key in webRequestListeners.Where(pair=>pair.Value.Sender==endpoint).Select(pair=>pair.Key).ToArray())webRequestListeners.Remove(key);
        ResolveRemovedWebRequestListener(endpoint);RemoveResponseFilterEndpoint(endpoint);Queue(PublishWebRequestInterests);
    }
    private WebRequestListener[] CurrentStartupBlockingListeners(InstalledExtension owner,Background background)
        =>webRequestListeners.Values.Where(listener=>ReferenceEquals(listener.Owner,owner) && listener.Filter.Blocking
            && WebRequestBlockingEvents.Contains(listener.EventName) && listener.Sender.Role=="background"
            && listener.Sender.Epoch==background.Epoch && background.Endpoint==listener.Sender
            && (listener.EventName switch {"onBeforeRequest"=>true,"onAuthRequired"=>host.SupportsExtensionHTTPAuthentication,
                _=>host.SupportsExtensionNetworkFiltering}) && WebRequestListenerCurrent(listener)).ToArray();
    private void PublishWebRequestInterests()
    {
        bridge.SendCommand("FluentExtensions.RequestInterests",new {enabled=WebRequestHasInterests || startupProtection.IsPending});
        foreach(var owner in manager.StartupBlockingRequirements){
            if(!backgrounds.TryGetValue(owner.Id,out var background) || !ReferenceEquals(background.Package,owner))continue;
            // A loss closes synchronously; gaining a listener cannot open the
            // gate before native page clients have actually accepted publication.
            var listeners=CurrentStartupBlockingListeners(owner,background);
            var expected=ExpectedStartupEvent(owner,background.Epoch);
            if(!listeners.Any(listener=>listener.EventName==expected))
                startupProtection.BlockingListenerPublished(owner,background.Epoch,false);
        }
        // Native attachment must leave privileged synchronous IPC. Positive
        // readiness uses freshly recomputed owner/realm/listener authority only
        // after both publications; a failure/throw closes any previous readiness.
        TryQueueCreationWork(()=>{
            bool published=false,authenticationPublished=false,networkPublished=false;
            try{
                authenticationPublished=host.SetHTTPAuthenticationInterests(webRequestListeners.Values.Any(value=>value.EventName=="onAuthRequired" && WebRequestListenerCurrent(value))
                    || webRequestBackgroundInterests.Values.Any(value=>WebRequestOwnerCurrent(value.Owner,true) && value.Filters.Values.Any(filter=>filter.EventName=="onAuthRequired")));
                networkPublished=host.SetNetworkBrokerInterests(WebRequestHasInterests || startupProtection.IsPending);
                published=true;
            }finally{
                foreach(var owner in manager.StartupBlockingRequirements){
                    if(!backgrounds.TryGetValue(owner.Id,out var background) || !ReferenceEquals(background.Package,owner))continue;
                    var listeners=CurrentStartupBlockingListeners(owner,background);
                    // All of this owner's qualifying phases must be attached.
                    // Legacy before-request uses the existing request bridge;
                    // header phases need the UI broker, and auth needs both.
                    // The expected event defaults to before-request until an
                    // explicit current package/epoch contract is verified. The
                    // first observed listener never defines startup completeness.
                    var expected=ExpectedStartupEvent(owner,background.Epoch);
                    var present=published && listeners.Any(listener=>listener.EventName==expected)
                        && listeners.All(listener=>listener.EventName switch {
                        "onBeforeRequest"=>true,"onAuthRequired"=>authenticationPublished && networkPublished,_=>networkPublished});
                    startupProtection.BlockingListenerPublished(owner,background.Epoch,present);
                }
            }
        });
    }
    private void ReconcileWebRequests(Dictionary<string,InstalledExtension> enabled)
    {
        foreach(var pair in webRequestListeners.ToArray())if(!enabled.TryGetValue(pair.Value.Owner.Id,out var owner) || !ReferenceEquals(owner,pair.Value.Owner) || !WebRequestListenerCurrent(pair.Value))webRequestListeners.Remove(pair.Key);
        foreach(var pair in webRequestBackgroundInterests.ToArray()){
            if(!enabled.TryGetValue(pair.Key,out var owner) || !ReferenceEquals(owner,pair.Value.Owner) || !WebRequestOwnerCurrent(owner)){webRequestBackgroundInterests.Remove(pair.Key);continue;}
            foreach(var token in pair.Value.Filters.Where(value=>value.Value.Filter.Blocking && !manager.HasPermission(owner,"webRequestBlocking")).Select(value=>value.Key).ToArray())pair.Value.Filters.Remove(token);
        }
        ReconcileResponseFilters();
        PublishWebRequestInterests();
    }
    private void InvalidateWebRequests()
    {
        Interlocked.Increment(ref webRequestRevision);
        InvalidateResponseFilters();
        dispatcher.TryEnqueue(()=>{
            foreach(var request in webRequestIntercepts.Values.ToArray())CompleteWebRequest(request,new(true));
            if(!disposed){var enabled=manager.Installed.Where(value=>value.Enabled && value.Unsupported.Length==0).ToDictionary(value=>value.Id);if(bridge.CreationWorkIsCurrent)ReconcileWebRequests(enabled);}
        });
    }
    private void DisposeWebRequests()
    {
        Interlocked.Increment(ref webRequestRevision);foreach(var request in webRequestIntercepts.Values.ToArray())CompleteWebRequest(request,new(true));
        DisposeResponseFilters();
        host.SetHTTPAuthenticationInterests(false);
        host.SetExtensionResourceReview(null);
        webRequestListeners.Clear();webRequestBackgroundInterests.Clear();networkBrokerEpochs.Clear();
    }
}
