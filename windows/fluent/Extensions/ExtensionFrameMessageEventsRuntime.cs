using System.Diagnostics;
using System.Text.Json;

namespace SakerBrowser.Extensions;

internal sealed partial class ExtensionRuntimeCoordinator
{
    private sealed class EventFrameMessage(ExtensionFrameMessageSource source,long revision)
    {
        internal readonly ExtensionFrameMessageSource Source=source;internal readonly long Revision=revision;
        internal readonly long Expires=Stopwatch.GetTimestamp()+5*Stopwatch.Frequency;
        internal readonly TaskCompletionSource<ExtensionFrameMessageReply> Completion=new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly CancellationTokenSource Lifetime=new();internal CancellationTokenRegistration Cancellation;
        internal readonly Dictionary<Endpoint,bool> Legacy=[];internal readonly HashSet<Endpoint> ReplyQueued=[];
        internal int NativeRemaining,Total,NativeFailed;internal bool Started;
    }
    private sealed class LegacyEventRecipients(Pending awaiting,InstalledExtension owner,int count)
    {
        internal readonly Pending Awaiting=awaiting;internal readonly InstalledExtension Owner=owner;internal readonly long Expires=Stopwatch.GetTimestamp()+5*Stopwatch.Frequency;internal readonly int Total=count;internal int Remaining=count,Failed;
    }
    // Private native-Document transactions never manufacture legacy endpoints.
    // Root senders retain their original authenticated Pending identity.
    private readonly string eventFramePrefix="private-frame-events-"+Token()+":";
    private readonly Dictionary<string,EventFrameMessage> eventFrameMessages=[];
    private readonly Dictionary<string,LegacyEventRecipients> legacyEventRecipients=[];
    private bool FrameEventsEnabled(ExtensionFrameMessageSource source)=>frameRuntimeHosts.Any(value=>value.Events?.Owns(source)==true);
    private ExtensionFrameEventTarget[] FrameEventTargets(InstalledExtension owner,string? exceptDocument=null)=>frameRuntimeHosts.SelectMany(value=>value.Events?.Targets(owner,exceptDocument)??[]).ToArray();
    private bool EventPackageCurrent(InstalledExtension owner)=>!disposed && manager.Installed.Any(value=>ReferenceEquals(value,owner) && value.Enabled && value.Unsupported.Length==0);
    private bool EventSourceCurrent(EventFrameMessage request)
    {
        try{return !disposed && request.Revision==Volatile.Read(ref frameMessageRevision) && EventPackageCurrent(request.Source.Package) && bridge.IsCurrentCreationLease(request.Source.Creation) && request.Source.Current()
            && request.Revision==Volatile.Read(ref frameMessageRevision) && EventPackageCurrent(request.Source.Package) && bridge.IsCurrentCreationLease(request.Source.Creation);}catch{return false;}
    }
    private bool EventRootCurrent(Endpoint endpoint,InstalledExtension owner)=>EventPackageCurrent(owner) && endpoint.Id==owner.Id
        && endpoints.TryGetValue(endpoint.DocumentId,out var actual) && actual==endpoint && bridge.IsCurrentNativeIdentity(endpoint.NativeCreation)
        && (endpoint.Role=="background" && backgrounds.TryGetValue(owner.Id,out var background) && ReferenceEquals(background.Package,owner) && background.Endpoint==endpoint && background.Epoch==endpoint.Epoch && background.Ready.Task.IsCompletedSuccessfully
            || endpoint.Role is "popup" or "options" && contentReady.Contains(endpoint.DocumentId));
    private Task<ExtensionFrameMessageReply> SendFrameEventMessageAsync(ExtensionFrameMessageSource source,JsonElement message,CancellationToken cancellation)
    {
        if(eventFrameMessages.Values.Count(value=>value.Source.Package.Id==source.Package.Id)>=FrameRequestsPerExtension || eventFrameMessages.Count>=128 || cancellation.IsCancellationRequested)return Task.FromResult(ExtensionFrameMessageReply.Failed("Extension message is unavailable."));
        _=ExtensionFrameMessageEventProtocol.JSON(message);
        var request=new EventFrameMessage(source,Volatile.Read(ref frameMessageRevision));var id=eventFramePrefix+Token();eventFrameMessages.Add(id,request);
        request.Cancellation=cancellation.Register(()=>dispatcher.TryEnqueue(()=>FinishEventFrameMessage(id,request,ExtensionFrameMessageReply.Failed("Extension document closed."))));
        QueueFrameWork(()=>BeginEventFrameMessage(id,request,message.Clone()),()=>FinishEventFrameMessage(id,request,ExtensionFrameMessageReply.Failed("Extension message is unavailable.")));Schedule();return request.Completion.Task;
    }
    private void BeginEventFrameMessage(string id,EventFrameMessage request,JsonElement message)
    {
        try{
            if(!EventSourceCurrent(request))throw new UnauthorizedAccessException();
            var background=EnsureBackground(request.Source.Package.Id);if(!ReferenceEquals(background.Package,request.Source.Package) || !EventSourceCurrent(request))throw new UnauthorizedAccessException();
            _=AwaitEventBackground(id,request,message,background.Ready.Task);
        }catch{FinishEventFrameMessage(id,request,ExtensionFrameMessageReply.Failed("Extension background is unavailable."));}
    }
    private async Task AwaitEventBackground(string id,EventFrameMessage request,JsonElement message,Task<Endpoint> ready)
    {
        try{await ready.WaitAsync(request.Lifetime.Token).ConfigureAwait(false);}catch{}
        dispatcher.TryEnqueue(()=>QueueFrameWork(()=>DeliverEventFrameMessage(id,request,message),()=>FinishEventFrameMessage(id,request,ExtensionFrameMessageReply.Failed("Extension message is unavailable."))));
    }
    private void DeliverEventFrameMessage(string id,EventFrameMessage request,JsonElement message)
    {
        try{
            if(!eventFrameMessages.TryGetValue(id,out var actual) || !ReferenceEquals(actual,request) || !EventSourceCurrent(request))throw new UnauthorizedAccessException();
            var owner=request.Source.Package;var roots=endpoints.Values.Where(value=>EventRootCurrent(value,owner)).ToArray();var targets=FrameEventTargets(owner,request.Source.State.DocumentId);
            var sender=JsonSerializer.SerializeToElement(FrameSender(request.Source));if(!EventSourceCurrent(request))throw new UnauthorizedAccessException();
            // Reserve all recipients before any send can reenter/respond.
            foreach(var root in roots)request.Legacy.Add(root,false);request.NativeRemaining=targets.Length;request.Total=roots.Length+targets.Length;request.Started=true;
            if(request.Total==0){FinishEventFrameMessage(id,request,ExtensionFrameMessageReply.Failed("No extension receiver is available."));return;}
            foreach(var root in roots){if(!EventSourceCurrent(request) || !EventRootCurrent(root,owner))throw new UnauthorizedAccessException();Touch(root.Id);bridge.SendEvent(new{target=root.Target,type="runtime.message",external=false,requestId=id,message,sender});}
            foreach(var target in targets){if(!EventSourceCurrent(request))throw new UnauthorizedAccessException();_ = AwaitNativeEventFrameResult(id,request,DeliverFrameEvent(target,message,sender));}Schedule();
        }catch{FinishEventFrameMessage(id,request,ExtensionFrameMessageReply.Failed("Extension message is unavailable."));}
    }
    private async Task AwaitNativeEventFrameResult(string id,EventFrameMessage request,Task<ExtensionFrameEventReply> task)
    {
        ExtensionFrameEventReply result;try{result=await task.ConfigureAwait(false);}catch{result=ExtensionFrameEventReply.Failed("Extension message failed.");}
        dispatcher.TryEnqueue(()=>QueueFrameWork(()=>{
            if(!eventFrameMessages.TryGetValue(id,out var actual) || !ReferenceEquals(actual,request))return;
            if(!EventSourceCurrent(request)){FinishEventFrameMessage(id,request,ExtensionFrameMessageReply.Failed("Extension document closed."));return;}
            request.NativeRemaining--;if(!result.Ok)request.NativeFailed++;
            if(result.Ok && result.Handled)FinishEventFrameMessage(id,request,result.Reply);else DeclineEventFrameMessage(id,request);
        },()=>FinishEventFrameMessage(id,request,ExtensionFrameMessageReply.Failed("Extension message is unavailable."))));
    }
    // Synchronous runtime.respond authenticates cached membership only. Native
    // checks and all completions are deferred outside the bundle IPC callback.
    private bool TryRespondEventFrameMessage(Endpoint sender,JsonElement args)
    {
        var id=Text(args,"requestId");if(!id.StartsWith(eventFramePrefix,StringComparison.Ordinal))return false;
        if(!eventFrameMessages.TryGetValue(id,out var request))return true;
        if(!request.Legacy.ContainsKey(sender) || sender.Id!=request.Source.Package.Id || request.Revision!=Volatile.Read(ref frameMessageRevision) || !EventPackageCurrent(request.Source.Package))throw new UnauthorizedAccessException("The reply is not from an admitted recipient.");
        if(request.ReplyQueued.Contains(sender))return true;var reply=ParseFrameReply(args);var declined=Boolean(args,"unhandled")==true;request.ReplyQueued.Add(sender);
        QueueFrameWork(()=>{
            if(!eventFrameMessages.TryGetValue(id,out var actual) || !ReferenceEquals(actual,request))return;
            if(!EventSourceCurrent(request) || !EventRootCurrent(sender,request.Source.Package)){FinishEventFrameMessage(id,request,ExtensionFrameMessageReply.Failed("Extension document closed."));return;}
            if(declined){request.Legacy[sender]=true;DeclineEventFrameMessage(id,request);}else FinishEventFrameMessage(id,request,reply);
        },()=>FinishEventFrameMessage(id,request,ExtensionFrameMessageReply.Failed("Extension message is unavailable.")));return true;
    }
    private void DeclineEventFrameMessage(string id,EventFrameMessage request)
    {
        if(request.Started && request.Total>0 && request.NativeRemaining==0 && request.Legacy.Values.All(value=>value))FinishEventFrameMessage(id,request,request.NativeFailed==request.Total?ExtensionFrameMessageReply.Failed("Extension message failed."):new(null,true,null));
    }
    private void FinishEventFrameMessage(string id,EventFrameMessage request,ExtensionFrameMessageReply result)
    {
        if(!eventFrameMessages.TryGetValue(id,out var actual) || !ReferenceEquals(actual,request))return;
        eventFrameMessages.Remove(id);request.Lifetime.Cancel();request.Lifetime.Dispose();request.Cancellation.Dispose();request.Completion.TrySetResult(result);Touch(request.Source.Package.Id);Schedule();
    }
    // Genuine legacy senders keep their Pending record. Opaque native recipients
    // are tracked separately, never inserted into the Endpoint authority set.
    // A website can embed, close and flood these frames. One that fails, is full
    // or is late counts as "no answer", like a listener that declines.
    private ExtensionFrameEventTarget[] SelectLegacyFrameEvents(string id,Pending awaiting)
    {
        var owner=EnabledExtension(awaiting.Sender.Id);var targets=FrameEventTargets(owner);RouteNativeSelected(awaiting,targets);
        if(targets.Length!=0)legacyEventRecipients.Add(id,new(awaiting,owner,targets.Length));return targets;
    }
    private void DeliverLegacyFrameEvents(string id,Pending awaiting,ExtensionFrameEventTarget[] targets,JsonElement message)
    {
        // A page may have answered or closed while the pages were being sent to.
        if(!legacyEventRecipients.TryGetValue(id,out var state) || !ReferenceEquals(state.Awaiting,awaiting))return;
        var sender=JsonSerializer.SerializeToElement(MessageSender(awaiting.Sender,false,awaiting.Sender.Id));
        foreach(var target in targets){if(!EventPackageCurrent(state.Owner) || !endpoints.TryGetValue(awaiting.Sender.DocumentId,out var actual) || actual!=awaiting.Sender || !bridge.IsCurrentNativeIdentity(awaiting.Sender.NativeCreation))throw new UnauthorizedAccessException();Route(awaiting.Route,RouteEvent.NativeAttempt);_ = AwaitLegacyFrameEvent(id,state,DeliverFrameEvent(target,message,sender));}
    }
    private static Task<ExtensionFrameEventReply> DeliverFrameEvent(ExtensionFrameEventTarget target,JsonElement message,JsonElement sender)
    {
        // Frames take smaller messages than pages; a larger one throws here.
        try{return target.Deliver(message,sender);}catch{return Task.FromResult(ExtensionFrameEventReply.Failed("Extension message is unavailable."));}
    }
    private void ExpireLegacyFrameRecipients(string id)
    {
        if(!legacyEventRecipients.Remove(id,out var state) || !pending.TryGetValue(id,out var awaiting) || !ReferenceEquals(awaiting,state.Awaiting))return;
        if(awaiting.Receivers.Count==0)Reply(id,null,"Extension message timed out.",failure:PendingFailure.Timeout);else CompleteLegacyDeclines(id,awaiting);
    }
    private async Task AwaitLegacyFrameEvent(string id,LegacyEventRecipients state,Task<ExtensionFrameEventReply> task)
    {
        ExtensionFrameEventReply result;try{result=await task.ConfigureAwait(false);}catch{result=ExtensionFrameEventReply.Failed("Extension message failed.");}
        dispatcher.TryEnqueue(()=>QueueFrameWork(()=>{
            if(!legacyEventRecipients.TryGetValue(id,out var actual) || !ReferenceEquals(actual,state) || !pending.TryGetValue(id,out var awaiting) || !ReferenceEquals(awaiting,state.Awaiting))return;
            if(!EventPackageCurrent(state.Owner) || !endpoints.TryGetValue(awaiting.Sender.DocumentId,out var sender) || sender!=awaiting.Sender || !bridge.IsCurrentNativeIdentity(sender.NativeCreation)){Route(awaiting.Route,RouteEvent.SenderGone);Reply(id,null,"Extension sender closed.");return;}
            // This is the native host transaction result. A failed result can
            // also be local cancellation/timeout; never claim wire delivery.
            Route(awaiting.Route,!result.Ok?RouteEvent.NativeResultFailed:result.Handled?RouteEvent.NativeResultHandled:RouteEvent.NativeResultDeclined,result:!result.Ok?RouteResult.Error:result.Handled?(result.Reply.Undefined?RouteResult.Undefined:result.Reply.JSON==null?RouteResult.Null:RouteResult.Present):RouteResult.Unobserved);
            state.Remaining--;if(!result.Ok)state.Failed++;
            if(result.Ok && result.Handled){object? response=result.Reply.JSON==null?null:JsonSerializer.Deserialize<JsonElement>(result.Reply.JSON);Reply(id,response,null,result.Reply.Undefined);}else CompleteLegacyDeclines(id,awaiting);
        },()=>Reply(id,null,"Extension message is unavailable.")));
    }
    private void CompleteLegacyDeclines(string id,Pending awaiting)
    {
        var frames=legacyEventRecipients.GetValueOrDefault(id);if(awaiting.Declined.Count!=awaiting.Receivers.Count || frames is {Remaining:>0})return;
        // An error only when there was nobody else who could have answered.
        if(awaiting.Receivers.Count==0 && frames!=null && frames.Failed==frames.Total)Reply(id,null,"Extension message failed.");
        else{Route(awaiting.Route,RouteEvent.AllDeclined,result:RouteResult.Undefined);Reply(id,null,null,true);}
    }
    private void RemoveEventFrameEndpoint(Endpoint endpoint)
    {
        foreach(var id in legacyEventRecipients.Where(pair=>pair.Value.Awaiting.Sender==endpoint).Select(pair=>pair.Key).ToArray())legacyEventRecipients.Remove(id);
        foreach(var pair in eventFrameMessages.Where(pair=>pair.Value.Legacy.ContainsKey(endpoint)).ToArray())FinishEventFrameMessage(pair.Key,pair.Value,ExtensionFrameMessageReply.Failed("Extension receiver closed."));
    }
    private void InvalidateEventFrameMessages()
    {
        dispatcher.TryEnqueue(()=>{foreach(var pair in eventFrameMessages.ToArray())if(pair.Value.Revision!=Volatile.Read(ref frameMessageRevision))FinishEventFrameMessage(pair.Key,pair.Value,ExtensionFrameMessageReply.Failed("Extension owner changed."));foreach(var pair in legacyEventRecipients.ToArray())if(!EventPackageCurrent(pair.Value.Owner))Reply(pair.Key,null,"Extension owner changed.");});
    }
    private void DisposeEventFrameMessages()
    {
        foreach(var pair in eventFrameMessages.ToArray())FinishEventFrameMessage(pair.Key,pair.Value,ExtensionFrameMessageReply.Failed("Extension runtime closed."));legacyEventRecipients.Clear();
    }
}
