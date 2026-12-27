using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace SakerBrowser.Extensions;

internal sealed partial class ExtensionRuntimeCoordinator
{
    private sealed class FrameMessage(ExtensionFrameMessageSource source,JsonElement message,long revision)
    {
        internal readonly ExtensionFrameMessageSource Source=source;internal readonly JsonElement Message=message;internal readonly long Revision=revision;
        internal readonly long Expires=Stopwatch.GetTimestamp()+5*Stopwatch.Frequency;
        internal readonly TaskCompletionSource<ExtensionFrameMessageReply> Completion=new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly CancellationTokenSource Lifetime=new();
        internal Background? Background;internal Endpoint? Receiver;internal CancellationTokenRegistration Cancellation;internal bool ReplyQueued;
    }
    // This namespace cannot collide with legacy request IDs or be guessed by a
    // foreign extension. Late responses remain ours without stealing legacy IDs.
    private readonly string frameMessagePrefix="private-frame-"+Token()+":";
    private readonly Dictionary<string,FrameMessage> frameMessages=[];
    private readonly HashSet<ExtensionFrameRuntimeHost> frameRuntimeHosts=[];
    private long frameMessageRevision;
    internal Task FrameRuntimeDrained=>Task.WhenAll(frameRuntimeHosts.Select(value=>value.Drained));
    internal ExtensionFrameRuntimeHost? CreateFrameRuntimeHost(IntPtr admittedModule,bool requireEvents=false,bool requirePorts=false)
    {
        if(!dispatcher.HasThreadAccess)throw new InvalidOperationException("Private runtime setup belongs to the browser dispatcher.");
        ObjectDisposedException.ThrowIf(disposed,this);var native=ExtensionFrameRuntimeNative.TryCreate(admittedModule);if(native==null)return null;
        if(requirePorts && !requireEvents)throw new ArgumentException("Ports require the message-event policy.");
        var portsNative=requirePorts?ExtensionFramePortsNative.TryCreate(admittedModule):null;
        if(requirePorts && portsNative==null)throw new NotSupportedException("This engine does not expose private Ports.");
        var events=requireEvents?ExtensionFrameRuntimeEventsNative.TryCreate(admittedModule):null;
        if(requireEvents && events==null)throw new NotSupportedException("This engine does not expose private message events.");
        var runtime=new ExtensionFrameRuntimeHost(manager,bridge,native,dispatcher,SendFrameMessageAsync,events,portsNative,requirePorts?this:null);frameRuntimeHosts.Add(runtime);return runtime;
    }
    private bool FramePackageCurrent(FrameMessage operation)=>!disposed && operation.Revision==Volatile.Read(ref frameMessageRevision)
        && bridge.IsCurrentCreationLease(operation.Source.Creation) && manager.Installed.Any(value=>ReferenceEquals(value,operation.Source.Package) && value.Enabled && value.Unsupported.Length==0 && value.Background!=null);
    private bool FrameMessageCached(string token,FrameMessage operation)=>frameMessages.TryGetValue(token,out var actual) && ReferenceEquals(actual,operation)
        && Stopwatch.GetTimestamp()<operation.Expires && FramePackageCurrent(operation);
    private bool FrameMessageCurrent(string token,FrameMessage operation)=>FrameMessageCached(token,operation) && operation.Source.Current() && FrameMessageCached(token,operation);
    private bool FrameReceiverCurrent(FrameMessage operation,Endpoint receiver)=>receiver.Role=="background" && receiver.Id==operation.Source.Package.Id
        && backgrounds.TryGetValue(receiver.Id,out var background) && ReferenceEquals(background,operation.Background) && ReferenceEquals(background.Package,operation.Source.Package)
        && background.Epoch==receiver.Epoch && background.Endpoint==receiver && background.Ready.Task.IsCompletedSuccessfully && background.Ready.Task.Result==receiver
        && endpoints.TryGetValue(receiver.DocumentId,out var actual) && actual==receiver && bridge.IsCurrentNativeIdentity(receiver.NativeCreation);
    // Do not use Coordinator.TryQueueCreationWork: its legacy wrapper silently
    // skips disposed work. Every path below settles its own request exactly once.
    private void QueueFrameWork(Action action,Action rejected)
    {
        var claimed=0;void Reject(){if(Interlocked.Exchange(ref claimed,1)==0)rejected();}
        if(!bridge.TryQueueCreationWork(()=>{if(Interlocked.Exchange(ref claimed,1)!=0)return;if(disposed)rejected();else action();},Reject))Reject();
    }
    internal Task<ExtensionFrameMessageReply> SendFrameMessageAsync(ExtensionFrameMessageSource source,JsonElement message,CancellationToken cancellation)
    {
        if(!dispatcher.HasThreadAccess)throw new InvalidOperationException("Private runtime messaging belongs to the browser dispatcher.");
        if(FrameEventsEnabled(source))return SendFrameEventMessageAsync(source,message,cancellation);
        if(frameMessages.Values.Count(value=>value.Source.Package.Id==source.Package.Id)>=FrameRequestsPerExtension || frameMessages.Count>=ExtensionFrameRuntimeHost.MaximumRequests || cancellation.IsCancellationRequested)return Task.FromResult(ExtensionFrameMessageReply.Failed("Extension message is unavailable."));
        var operation=new FrameMessage(source,message.Clone(),Volatile.Read(ref frameMessageRevision));var token=frameMessagePrefix+Token();
        frameMessages.Add(token,operation);
        operation.Cancellation=cancellation.Register(()=>dispatcher.TryEnqueue(()=>FinishFrameMessage(token,operation,ExtensionFrameMessageReply.Failed("Extension document closed."))));
        QueueFrameWork(()=>BeginFrameMessage(token,operation),()=>FinishFrameMessage(token,operation,ExtensionFrameMessageReply.Failed("Extension message is unavailable.")));
        Schedule();return operation.Completion.Task;
    }
    private void BeginFrameMessage(string token,FrameMessage operation)
    {
        try{
            if(!FrameMessageCurrent(token,operation))throw new UnauthorizedAccessException();
            var background=EnsureBackground(operation.Source.Package.Id);
            if(!ReferenceEquals(background.Package,operation.Source.Package) || !FrameMessageCurrent(token,operation))throw new UnauthorizedAccessException();
            operation.Background=background;_ = AwaitFrameBackground(token,operation,background.Ready.Task);
        }catch{FinishFrameMessage(token,operation,ExtensionFrameMessageReply.Failed("Extension background is unavailable."));}
    }
    private async Task AwaitFrameBackground(string token,FrameMessage operation,Task<Endpoint> ready)
    {
        // The existing shared expiry timer enforces the five-second bound.
        // A terminal request cancels readiness without a second per-call timer.
        Endpoint? receiver=null;try{receiver=await ready.WaitAsync(operation.Lifetime.Token).ConfigureAwait(false);}catch{/* Terminal request or background retirement. */}
        if(!dispatcher.TryEnqueue(()=>QueueFrameWork(()=>DeliverFrameMessage(token,operation,receiver),()=>FinishFrameMessage(token,operation,ExtensionFrameMessageReply.Failed("Extension background is unavailable.")))))return;
    }
    private object FrameSender(ExtensionFrameMessageSource source)
    {
        // All facts are from the native handle + actual page mapping. The
        // SourceId is the exact installed package, never document-provided JSON.
        var state=source.State;var result=new Dictionary<string,object?>{{"id",source.Package.SourceId.Length==0?source.Package.Id:source.Package.SourceId},{"url",state.Url},{"documentId",state.DocumentId}};
        if(Uri.TryCreate(state.Url,UriKind.Absolute,out var url) && url.Scheme=="moz-extension" && url.Host==source.Package.Id)result["origin"]=url.GetLeftPart(UriPartial.Authority);
        var tab=source.Tab;if(tab.ExtensionTabId>0 && browser!=null){
            var actual=browser.GetTabs().SingleOrDefault(value=>value.Id==tab.ExtensionTabId);
            if(actual!=null){result["tab"]=TabValue(source.Package.Id,actual);result["frameId"]=host.NetworkFrameId(tab,state.FrameId,false);}
        }
        return result;
    }
    private void DeliverFrameMessage(string token,FrameMessage operation,Endpoint? receiver)
    {
        try{
            if(receiver==null || !FrameMessageCurrent(token,operation) || !FrameReceiverCurrent(operation,receiver))throw new UnauthorizedAccessException();
            var sender=FrameSender(operation.Source);
            // Native metadata/tab getters may reenter. Repeat the full native
            // sender and exact current background checks after all getters.
            if(!FrameMessageCurrent(token,operation) || !FrameReceiverCurrent(operation,receiver))throw new UnauthorizedAccessException();
            operation.Receiver=receiver;Touch(receiver.Id);
            bridge.SendEvent(new{target=receiver.Target,type="runtime.message",external=false,requestId=token,message=operation.Message,sender});Schedule();
        }catch{FinishFrameMessage(token,operation,ExtensionFrameMessageReply.Failed("Extension message is unavailable."));}
    }
    // Called from authenticated runtime.respond synchronous bundle IPC. This
    // function performs ONLY cached managed checks/parsing and queues native
    // checks/completion. It never invokes Source.Current or any native getter.
    private bool TryRespondFrameMessage(Endpoint sender,JsonElement args)
    {
        var token=Text(args,"requestId");if(!token.StartsWith(frameMessagePrefix,StringComparison.Ordinal))return false;
        if(!frameMessages.TryGetValue(token,out var operation))return true;
        if(operation.Receiver!=sender || sender.Role!="background" || sender.Id!=operation.Source.Package.Id || !FramePackageCurrent(operation))throw new UnauthorizedAccessException("The background reply is not the selected recipient.");
        if(operation.ReplyQueued)return true;
        var reply=ParseFrameReply(args);operation.ReplyQueued=true;
        QueueFrameWork(()=>{
            if(!FrameMessageCurrent(token,operation) || !FrameReceiverCurrent(operation,sender)){FinishFrameMessage(token,operation,ExtensionFrameMessageReply.Failed("Extension document closed."));return;}
            FinishFrameMessage(token,operation,reply);
        },()=>FinishFrameMessage(token,operation,ExtensionFrameMessageReply.Failed("Extension message is unavailable.")));return true;
    }
    private static ExtensionFrameMessageReply ParseFrameReply(JsonElement args)
    {
        Keys(args,"requestId","response","error","responseUndefined","unhandled");
        var unhandled=Boolean(args,"unhandled")==true;var undefined=Boolean(args,"responseUndefined")==true;
        var hasResponse=args.TryGetProperty("response",out var response);var hasError=args.TryGetProperty("error",out var errorValue);
        if(unhandled){if(hasResponse || hasError || undefined)throw new ArgumentException("Ambiguous message response.");return new(null,true,null);}
        if(hasError){if(errorValue.ValueKind!=JsonValueKind.String || errorValue.GetString() is not {Length:>0 and <=512} error || error.Contains('\0') || hasResponse && response.ValueKind!=JsonValueKind.Null || undefined)throw new ArgumentException("Invalid background error.");return ExtensionFrameMessageReply.Failed(error);}
        if(undefined){if(hasResponse && response.ValueKind!=JsonValueKind.Null)throw new ArgumentException("Ambiguous undefined response.");return new(null,true,null);}
        if(!hasResponse)throw new ArgumentException("A background response value is required.");
        var json=response.GetRawText();if(Encoding.UTF8.GetByteCount(json)>ExtensionFrameRuntimeHost.MaximumJSONBytes)throw new ArgumentException("Background response exceeds the native bound.");
        using var parsed=JsonDocument.Parse(json,new JsonDocumentOptions{MaxDepth=64});return new(json,false,null);
    }
    private void FinishFrameMessage(string token,FrameMessage operation,ExtensionFrameMessageReply result)
    {
        if(!frameMessages.TryGetValue(token,out var current) || !ReferenceEquals(current,operation))return;
        frameMessages.Remove(token);operation.Lifetime.Cancel();operation.Lifetime.Dispose();operation.Cancellation.Dispose();operation.Completion.TrySetResult(result);Touch(operation.Source.Package.Id);Schedule();
    }
    private void RemoveFrameMessageReceiver(Endpoint endpoint)
    {
        foreach(var pair in frameMessages.Where(pair=>pair.Value.Receiver==endpoint).ToArray())FinishFrameMessage(pair.Key,pair.Value,ExtensionFrameMessageReply.Failed("Extension background closed."));
    }
    private bool HasFrameMessageWork(string id)=>frameMessages.Values.Any(value=>value.Source.Package.Id==id);
    private void ExpireFrameMessages(long now)
    {
        foreach(var pair in frameMessages.Where(pair=>pair.Value.Expires<=now).ToArray())FinishFrameMessage(pair.Key,pair.Value,ExtensionFrameMessageReply.Failed("Extension message timed out."));
    }
    private void InvalidateFrameMessages()
    {
        Interlocked.Increment(ref frameMessageRevision);
        dispatcher.TryEnqueue(()=>{foreach(var pair in frameMessages.ToArray())FinishFrameMessage(pair.Key,pair.Value,ExtensionFrameMessageReply.Failed("Extension owner changed."));});
    }
    private void DisposeFrameMessages()
    {
        Interlocked.Increment(ref frameMessageRevision);foreach(var runtime in frameRuntimeHosts)runtime.Dispose();
        foreach(var pair in frameMessages.ToArray())FinishFrameMessage(pair.Key,pair.Value,ExtensionFrameMessageReply.Failed("Extension runtime closed."));
    }
}
