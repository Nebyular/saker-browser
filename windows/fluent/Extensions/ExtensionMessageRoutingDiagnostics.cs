using System.Globalization;
using System.Text.Json;

namespace SakerBrowser.Extensions;

internal sealed partial class ExtensionRuntimeCoordinator
{
    // Developer-only observations, never message authority. All state belongs
    // to this coordinator's UI dispatcher. Local ordinals are unrelated to IPC
    // tokens, native IDs and extension identities; none of those are logged.
    // No payload/name/URL/error text is accepted by the logging interface.
    private enum RouteEvent
    {
        Admitted, Queued, QueueRejected, Selecting, Selected, SelectionFailed,
        SenderGone, LegacyAttempt, LegacySendReturnedUnobserved, NativeSelected,
        NativeAttempt, NativeResultHandled, NativeResultDeclined, NativeResultFailed,
        CallbackHandled, CallbackDeclined, CallbackDuplicate, CallbackTrackingFull,
        CallbackRejected, CallbackUnmatched, AllDeclined, Settled, ReplySendReturnedUnobserved,
        ReplyDropRetired, SenderRetired, ReceiverRetired, Disposed, SenderRejected,
        ExternalMessageEnabled, ExternalMessageDisabled, ExternalConnectEnabled,
        ExternalConnectDisabled, BudgetExhausted
    }
    private enum RouteRole { Background, Popup, Options, Content, Unknown }
    private enum RouteResult { Unobserved, Present, PresentErrorTag, Null, Undefined, Error, Timeout, NoReceiver, PresentSuccessTag, PresentSuccessWithoutData, PresentNoListenerTag }
    private sealed class RouteOwner(int ordinal)
    {
        internal readonly int Ordinal=ordinal;
        internal readonly int[] Records=new int[4],Requests=new int[4];
        internal readonly bool[] BudgetReported=new bool[4];
    }
    private sealed class MessageRouteTrace(RouteOwner owner,long ordinal,RouteRole sender)
    {
        internal readonly RouteOwner Owner=owner;
        internal readonly long Ordinal=ordinal;
        internal readonly RouteRole Sender=sender;
        internal readonly HashSet<Endpoint> Callbacks=[];
        internal int Records,Legacy,Native,Background,Popup,Options,Content,Other,SharedFrameCandidates;
    }
    private readonly Dictionary<string,RouteOwner> routeOwners=new(StringComparer.Ordinal);
    private long nextRouteRequest;
    private int unownedRouteRecords;
    private static RouteRole RoutingRole(string role)=>role switch{"background"=>RouteRole.Background,"popup"=>RouteRole.Popup,"options"=>RouteRole.Options,"content"=>RouteRole.Content,_=>RouteRole.Unknown};
    private static string RoutingRoleName(RouteRole role)=>role switch{RouteRole.Background=>"background",RouteRole.Popup=>"popup",RouteRole.Options=>"options",RouteRole.Content=>"content",_=>"unknown"};
    private static string RoutingResultName(RouteResult result)=>result switch{RouteResult.Present=>"present",RouteResult.PresentErrorTag=>"present-error-tag",RouteResult.PresentSuccessTag=>"present-success-tag",RouteResult.PresentSuccessWithoutData=>"present-success-without-data",RouteResult.PresentNoListenerTag=>"present-no-listener-tag",RouteResult.Null=>"null",RouteResult.Undefined=>"undefined",RouteResult.Error=>"error",RouteResult.Timeout=>"timeout",RouteResult.NoReceiver=>"no-receiver",_=>"unobserved"};
    private static string RoutingEventName(RouteEvent code)=>code switch
    {
        RouteEvent.Admitted=>"admitted",RouteEvent.Queued=>"queued",RouteEvent.QueueRejected=>"queue-rejected",RouteEvent.Selecting=>"selecting",RouteEvent.Selected=>"selected",RouteEvent.SelectionFailed=>"selection-failed",
        RouteEvent.SenderGone=>"sender-gone",RouteEvent.LegacyAttempt=>"legacy-attempt",RouteEvent.LegacySendReturnedUnobserved=>"legacy-send-returned-unobserved",RouteEvent.NativeSelected=>"native-selected",RouteEvent.NativeAttempt=>"native-attempt",
        RouteEvent.NativeResultHandled=>"native-result-handled",RouteEvent.NativeResultDeclined=>"native-result-declined",RouteEvent.NativeResultFailed=>"native-result-failed",RouteEvent.CallbackHandled=>"callback-handled",RouteEvent.CallbackDeclined=>"callback-declined",
        RouteEvent.CallbackDuplicate=>"callback-duplicate",RouteEvent.CallbackTrackingFull=>"callback-tracking-full",RouteEvent.CallbackRejected=>"callback-rejected",RouteEvent.CallbackUnmatched=>"callback-unmatched",RouteEvent.AllDeclined=>"all-declined",
        RouteEvent.Settled=>"settled",RouteEvent.ReplySendReturnedUnobserved=>"reply-send-returned-unobserved",RouteEvent.ReplyDropRetired=>"reply-drop-retired",RouteEvent.SenderRetired=>"sender-retired",RouteEvent.ReceiverRetired=>"receiver-retired",RouteEvent.Disposed=>"disposed",
        RouteEvent.SenderRejected=>"sender-rejected",RouteEvent.ExternalMessageEnabled=>"external-message-enabled",RouteEvent.ExternalMessageDisabled=>"external-message-disabled",RouteEvent.ExternalConnectEnabled=>"external-connect-enabled",RouteEvent.ExternalConnectDisabled=>"external-connect-disabled",_=>"budget-exhausted"
    };
    private RouteOwner? RoutingOwner(Endpoint endpoint)
    {
        if(routeOwners.TryGetValue(endpoint.Id,out var owner))return owner;
        // No eviction/reuse: a reinstall cannot reset the diagnostic budget.
        if(routeOwners.Count>=64)return null;
        owner=new(routeOwners.Count+1);routeOwners.Add(endpoint.Id,owner);return owner;
    }
    private MessageRouteTrace? BeginMessageRoute(Endpoint sender)
    {
        try{
            var role=RoutingRole(sender.Role);if(role==RouteRole.Unknown || !dispatcher.HasThreadAccess)return null;
            var owner=RoutingOwner(sender);var limit=role switch{RouteRole.Background=>64,RouteRole.Popup=>32,_=>16};
            if(owner==null || owner.Requests[(int)role]>=limit || nextRouteRequest==long.MaxValue)return null;
            owner.Requests[(int)role]++;var trace=new MessageRouteTrace(owner,++nextRouteRequest,role);Route(trace,RouteEvent.Admitted);return trace;
        }catch{return null;} // Diagnostic allocation/I/O never changes messaging.
    }
    private void Route(MessageRouteTrace? trace,RouteEvent code,RouteRole receiver=RouteRole.Unknown,RouteResult result=RouteResult.Unobserved,bool terminal=false)
    {
        if(trace==null)return;
        try{
            if(!dispatcher.HasThreadAccess || trace.Records>=16 && !terminal)return;
            var role=(int)trace.Sender;var budget=role switch{0=>256,1=>128,_=>64};
            if(trace.Owner.Records[role]>=budget){
                if(!trace.Owner.BudgetReported[role]){trace.Owner.BudgetReported[role]=true;WriteRoute(trace,RouteEvent.BudgetExhausted,RouteRole.Unknown,RouteResult.Unobserved);}return;
            }
            trace.Owner.Records[role]++;trace.Records++;WriteRoute(trace,code,receiver,result);
        }catch{/* Fixed metadata must not break an admitted browser operation. */}
    }
    private static void WriteRoute(MessageRouteTrace trace,RouteEvent code,RouteRole receiver,RouteResult result)
    {
        // Every string below is a compile-time label. Counts describe selection
        // or observed callbacks, not proof of browser/provider readiness.
        static string N(long value)=>value.ToString(CultureInfo.InvariantCulture);
        Log.Write("Extension route v1 owner="+N(trace.Owner.Ordinal)+" request="+N(trace.Ordinal)+" sender="+RoutingRoleName(trace.Sender)+" event="+RoutingEventName(code)+" receiver="+RoutingRoleName(receiver)+" result="+RoutingResultName(result)
            +" legacy="+N(trace.Legacy)+" native="+N(trace.Native)+" background="+N(trace.Background)+" popup="+N(trace.Popup)+" options="+N(trace.Options)+" content="+N(trace.Content)+" other="+N(trace.Other)+" shared-frame-candidates="+N(trace.SharedFrameCandidates));
    }
    private void RouteSelected(Pending awaiting,Endpoint[] receivers)
    {
        try{
            if(awaiting.Route is not {} trace)return;
            trace.Legacy=receivers.Length;
            foreach(var receiver in receivers)switch(RoutingRole(receiver.Role)){case RouteRole.Background:trace.Background++;break;case RouteRole.Popup:trace.Popup++;break;case RouteRole.Options:trace.Options++;break;case RouteRole.Content:trace.Content++;break;default:trace.Other++;break;}
            Route(trace,RouteEvent.Selected);
        }catch{}
    }
    private void RouteNativeSelected(Pending awaiting,ExtensionFrameEventTarget[] targets)
    {
        try{
            if(awaiting.Route is not {} trace)return;
            trace.Native=targets.Length;
            // Existing native frame IDs are compared only in memory. No new
            // CAPI query, endpoint admission or full document/process join is
            // made here. A matching frame is only an overlap candidate.
            trace.SharedFrameCandidates=targets.Count(target=>awaiting.Receivers.Any(receiver=>receiver.NativeCreation is {} native && native.TargetFrameId==target.Source.State.FrameId));
            Route(trace,RouteEvent.NativeSelected);
        }catch{}
    }
    private void RouteCallback(Pending awaiting,Endpoint receiver,bool declined)
    {
        try{
            if(awaiting.Route is not {} trace)return;
            if(trace.Callbacks.Contains(receiver))Route(trace,RouteEvent.CallbackDuplicate,RoutingRole(receiver.Role));
            else if(trace.Callbacks.Count<64)trace.Callbacks.Add(receiver);
            else Route(trace,RouteEvent.CallbackTrackingFull,RoutingRole(receiver.Role));
            Route(trace,declined?RouteEvent.CallbackDeclined:RouteEvent.CallbackHandled,RoutingRole(receiver.Role));
        }catch{}
    }
    private void RouteUnmatchedCallback(Endpoint sender)
    {
        try{if(!dispatcher.HasThreadAccess || unownedRouteRecords>=32)return;unownedRouteRecords++;var owner=RoutingOwner(sender);var role=RoutingRole(sender.Role);if(owner!=null && role!=RouteRole.Unknown)Route(new(owner,0,role),RouteEvent.CallbackUnmatched);}catch{}
    }
    private void RouteInvalidSender(JsonElement request)
    {
        try{
            if(!dispatcher.HasThreadAccess || unownedRouteRecords>=32 || request.ValueKind!=JsonValueKind.Object || !request.TryGetProperty("method",out var method) || method.ValueKind!=JsonValueKind.String || method.GetString() is not ("runtime.sendMessage" or "runtime.respond"))return;
            unownedRouteRecords++;
            Log.Write("Extension route v1 owner=0 request=0 sender=unknown event=sender-rejected receiver=unknown result=unobserved legacy=0 native=0 background=0 popup=0 options=0 content=0 other=0 shared-frame-candidates=0");
        }catch{}
    }
    private void RouteExternalInterest(Endpoint sender,bool message,bool enabled)
    {
        try{var owner=RoutingOwner(sender);var role=RoutingRole(sender.Role);if(owner!=null && role!=RouteRole.Unknown)Route(new(owner,0,role),message?(enabled?RouteEvent.ExternalMessageEnabled:RouteEvent.ExternalMessageDisabled):(enabled?RouteEvent.ExternalConnectEnabled:RouteEvent.ExternalConnectDisabled));}catch{}
    }
    // Observe fixed wrapper tags and data-property presence in copied JSON only.
    // Never enumerate/serialize a response or read a data value, message or body.
    // These shapes are not transport success, source identity or readiness proof.
    private static RouteResult RuntimeResponseShape(PendingDiagnosticOperation operation,object? response)
    {
        try {
            if(operation!=PendingDiagnosticOperation.RuntimeSendMessage
                || response is not JsonElement {ValueKind:JsonValueKind.Object} value
                || !value.TryGetProperty("type",out var tag)
                || tag.ValueKind!=JsonValueKind.String)return RouteResult.Present;
            if(tag.ValueEquals("Error"))return RouteResult.PresentErrorTag;
            if(tag.ValueEquals("NoListener"))return RouteResult.PresentNoListenerTag;
            if(tag.ValueEquals("Success"))return value.TryGetProperty("data",out var data) && data.ValueKind!=JsonValueKind.Undefined
                ?RouteResult.PresentSuccessTag:RouteResult.PresentSuccessWithoutData;
        }catch{/* Best-effort diagnostics cannot acquire authority. */}
        return RouteResult.Present;
    }

    private void RouteReply(Pending awaiting,object? response,bool error,bool undefined,PendingFailure failure)
        =>Route(awaiting.Route,RouteEvent.Settled,result:error?(failure==PendingFailure.Timeout?RouteResult.Timeout:failure==PendingFailure.NoReceiver?RouteResult.NoReceiver:RouteResult.Error):undefined?RouteResult.Undefined:response==null || response is JsonElement {ValueKind:JsonValueKind.Null}?RouteResult.Null:RuntimeResponseShape(awaiting.DiagnosticOperation,response),terminal:true);
    private void DisposeMessageRoutingDiagnostics()
    {
        try{foreach(var request in pending.Values)Route(request.Route,RouteEvent.Disposed,terminal:true);routeOwners.Clear();}catch{}
    }
}
