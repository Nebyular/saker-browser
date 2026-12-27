using System.Diagnostics;
using System.Text.Json;

namespace SakerBrowser.Extensions;

internal sealed partial class ExtensionFrameRuntimeEventsHost
{
    private sealed class NativePort(Participant participant,ulong epoch)
    {
        internal readonly Participant Participant=participant;internal readonly ulong Epoch=epoch;
        internal readonly CancellationTokenSource Lifetime=new();internal ExtensionFramePortPeer Peer=null!;
        internal ulong LastPost;internal bool Closed;
        internal ExtensionFramePortKey Key=>new(Participant.Attachment,Participant.Endpoint,Epoch);
    }
    private sealed class PortControl(Participant participant,ulong id,NativePort? port,uint kind)
    {
        internal readonly Participant Participant=participant;internal readonly uint Kind=kind;internal readonly ulong ID=id;internal readonly NativePort? Port=port;
        internal readonly long Expires=Stopwatch.GetTimestamp()+5*Stopwatch.Frequency;internal bool Settled;
    }
    private sealed class PortDelivery(Participant participant,ulong port,ulong sequence,uint kind)
    {
        internal readonly IntPtr Document=participant.Handle,Page=participant.Page;internal readonly ulong Attachment=participant.Attachment,Endpoint=participant.Endpoint,Sequence=sequence;internal readonly uint Kind=kind;
        internal ulong Port=port;internal readonly long Expires=Stopwatch.GetTimestamp()+5*Stopwatch.Frequency;
        internal Participant? Participant=participant;internal TaskCompletionSource<ExtensionFramePortReply>? Completion=new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
    private sealed class Terminal(NativePort port,string? error)
    {
        internal readonly NativePort Port=port;internal readonly string? Error=error;
        internal readonly long Expires=Stopwatch.GetTimestamp()+5*Stopwatch.Frequency;internal long Retry;
    }
    private readonly IExtensionFramePortsNative? portNative;
    private readonly IExtensionFramePortRouter? portRouter;
    private readonly Dictionary<ExtensionFramePortKey,NativePort> nativePorts=[];
    private readonly Dictionary<(ulong Attachment,ulong Endpoint,ulong ID),PortControl> portControls=[];
    private readonly List<PortDelivery> portDeliveries=[];
    private readonly Dictionary<ExtensionFramePortKey,Terminal> terminals=[];
    private readonly Queue<ExtensionFramePortKey> closedPorts=[];
    private bool pumpingTerminals;
    internal bool SupportsPorts=>portNative!=null && portRouter!=null;
    // A finished delivery keeps its slot but not its owner, so the owner of each
    // document is kept here. Every delivery passes DeliverySpace first.
    private readonly Dictionary<(ulong Attachment,ulong Endpoint),string> deliveryOwners=[];
    private bool DeliverySpace(Participant participant)
    {
        var id=participant.Source.Package.Id;
        if(deliveryOwners.Count>=256){
            var used=deliveries.Values.Select(value=>(value.Attachment,value.Endpoint)).Concat(portDeliveries.Select(value=>(value.Attachment,value.Endpoint))).ToHashSet();
            foreach(var key in deliveryOwners.Keys.Where(key=>!used.Contains(key)).ToArray())deliveryOwners.Remove(key);
        }
        deliveryOwners[(participant.Attachment,participant.Endpoint)]=id;
        return deliveries.Values.Count(value=>deliveryOwners.GetValueOrDefault((value.Attachment,value.Endpoint))==id)+portDeliveries.Count(value=>deliveryOwners.GetValueOrDefault((value.Attachment,value.Endpoint))==id)<ExtensionFrameRuntimeHost.MaximumRequestsPerExtension
            && DocumentDeliverySpace(participant);
    }
    private bool DocumentDeliverySpace(Participant participant)=>deliveries.Count+portDeliveries.Count<128
        && deliveries.Values.Count(value=>value.Attachment==participant.Attachment && value.Endpoint==participant.Endpoint)+portDeliveries.Count(value=>value.Attachment==participant.Attachment && value.Endpoint==participant.Endpoint)<16;
    // Cached selection is only a routing hint inside root sync IPC. Actual
    // targets/Current/native Open are selected on the later queued UI turn.
    internal bool HasPortTargetsCached(InstalledExtension owner)=>!disposed && SupportsPorts && participants.Values.Any(value=>value.Active && value.Ports && value.ConnectEnabled && ReferenceEquals(value.Source.Package,owner));
    internal ExtensionFramePortTarget[] PortTargetsCached(InstalledExtension owner)=>disposed || !SupportsPorts?[]:participants.Values.Where(value=>value.Active && value.Ports && value.ConnectEnabled && ReferenceEquals(value.Source.Package,owner))
        .Select(value=>new ExtensionFramePortTarget(value.Source,new(value.Attachment,value.Endpoint,0),(name,sender)=>OpenPort(value,name,sender))).ToArray();
    internal ExtensionFramePortTarget[] PortTargets(InstalledExtension owner)
    {
        Thread();if(disposed || !SupportsPorts)return [];
        return participants.Values.Where(value=>value.Ports && value.ConnectEnabled && ReferenceEquals(value.Source.Package,owner) && Current(value))
            .Select(value=>new ExtensionFramePortTarget(value.Source,new(value.Attachment,value.Endpoint,0),(name,sender)=>OpenPort(value,name,sender))).ToArray();
    }
    private NativePort? AddPort(Participant participant,ulong epoch)
    {
        var key=new ExtensionFramePortKey(participant.Attachment,participant.Endpoint,epoch);
        if(!participant.Ports || !SupportsPorts || epoch==0 || nativePorts.ContainsKey(key) || !portRouter!.Budget.Open(key,participant.Source.Package.Id))return null;
        var port=new NativePort(participant,epoch);
        port.Peer=new(participant.Source,key,()=>!port.Closed && Current(participant),
            (sequence,message)=>DeliverPort(port,sequence,message),error=>ClosePort(port,true,error));
        nativePorts.Add(key,port);return port;
    }
    private void ClosePort(NativePort port,bool notifyNative,string? error)
    {
        if(port.Closed)return;port.Closed=true;nativePorts.Remove(port.Key);port.Lifetime.Cancel();port.Lifetime.Dispose();
        closedPorts.Enqueue(port.Key);while(closedPorts.Count>256)closedPorts.Dequeue();
        // Remove routing before peer callbacks. Router clears its exact queues/
        // continuations; receipt tombstones retain scalar correlation only.
        portRouter?.Closed(port.Peer,error);portRouter?.Budget.Close(port.Key);
        if(notifyNative && Current(port.Participant))terminals.TryAdd(port.Key,new(port,error));
        Schedule();
    }
    private ExtensionFramePortOpen? OpenPort(Participant participant,string name,JsonElement sender)
    {
        Thread();if(disposed || !SupportsPorts || !participant.ConnectEnabled || !Current(participant) || !DeliverySpace(participant) || !portRouter!.Budget.CanOpen(participant.Attachment,participant.Endpoint,participant.Source.Package.Id))return null;
        _=ExtensionFramePortProtocol.Name(name);var senderJSON=ExtensionFrameMessageEventProtocol.JSON(sender);
        // Reserve logical delivery credit before native outPortEpoch is known.
        // Native assigns it before any callback; callback work is queued, so
        // this reservation is bound to the actual returned even epoch first.
        var delivery=new PortDelivery(participant,0,1,1);portDeliveries.Add(delivery);var completion=delivery.Completion!;
        bool queued;ulong epoch;
        try{queued=portNative!.Open(participant.Handle,name,senderJSON,out epoch);}catch{FailPortDelivery(delivery,"Extension Port is unavailable.");if(Current(participant))core.Invalidate(participant.Handle);Schedule();return null;}
        if(!queued){portDeliveries.Remove(delivery);FailPortDelivery(delivery,"Extension Port is unavailable.");Schedule();return null;}
        delivery.Port=epoch;
        var port=(epoch&1)==0?AddPort(participant,epoch):null;
        if(port==null){FailPortDelivery(delivery,"Extension Port is unavailable.");if(Current(participant))core.Invalidate(participant.Handle);Schedule();return null;}
        _=ObserveOpen(port,completion.Task);Schedule();return new(port.Peer,completion.Task);
    }
    private async Task ObserveOpen(NativePort port,Task<ExtensionFramePortReply> task)
    {
        var result=await task.ConfigureAwait(false);
        dispatcher.TryEnqueue(()=>{if(!result.Accepted)ClosePort(port,true,result.Error??"Extension Port opening failed.");});
    }
    private Task<ExtensionFramePortReply> DeliverPort(NativePort port,ulong sequence,JsonElement message)
    {
        Thread();if(port.Closed || sequence==0 || !Current(port.Participant))return Task.FromResult(ExtensionFramePortReply.Failed("Extension Port is closed."));
        var json=ExtensionFrameMessageEventProtocol.JSON(message);return SendPortEvent(port,sequence,2,json,null,out _);
    }
    private Task<ExtensionFramePortReply> SendPortEvent(NativePort port,ulong sequence,uint kind,string? json,string? error,out bool queued)
    {
        queued=false;var participant=port.Participant;
        if(!Current(participant) || !DeliverySpace(participant) || portDeliveries.Any(value=>value.Attachment==participant.Attachment && value.Endpoint==participant.Endpoint && value.Port==port.Epoch && value.Sequence==sequence && value.Kind==kind))return Task.FromResult(ExtensionFramePortReply.Failed("Extension Port delivery is unavailable."));
        var delivery=new PortDelivery(participant,port.Epoch,sequence,kind);portDeliveries.Add(delivery);var completion=delivery.Completion!;
        try{queued=portNative!.Deliver(participant.Handle,port.Epoch,sequence,kind,json,error);if(!queued){portDeliveries.Remove(delivery);FailPortDelivery(delivery,"Extension Port delivery is unavailable.");}}
        catch{queued=true;FailPortDelivery(delivery,"Extension Port delivery is unavailable.");}
        Schedule();return completion.Task;
    }
    private static void FailPortDelivery(PortDelivery delivery,string error)
    {
        var completion=delivery.Completion;delivery.Completion=null;delivery.Participant=null;completion?.TrySetResult(ExtensionFramePortReply.Failed(error));
    }
    private void RunPort(Callback work,JsonElement value)
    {
        if(work.Kind is 101 or 120 or 121){PortCredit(work,value);return;}
        if(work.Operation==0 || !participants.TryGetValue(work.Document,out var participant) || participant.Attachment!=work.Attachment || !participant.Ports || !Current(participant)){
            native.Complete(work.Document,work.Operation,false,"Extension Port document is unavailable.");return;
        }
        if(work.Kind==5){
            var interest=ExtensionFrameMessageEventProtocol.Interest(value);
            if(interest.Revision<=participant.ConnectRevision){native.Complete(work.Document,work.Operation,false,"Stale Port interest.");return;}
            participant.ConnectRevision=interest.Revision;participant.ConnectEnabled=interest.Enabled;
            if(!native.Complete(work.Document,work.Operation,true,null))Retire(work.Document);return;
        }
        NativePort? port;Func<Task<ExtensionFramePortReply>>? begin=null;
        if(work.Kind==2){
            var request=ExtensionFramePortProtocol.Connect(value);port=AddPort(participant,request.Port);
            if(port!=null)begin=()=>portRouter!.Connect(port.Peer,request.Name,port.Lifetime.Token);
        }else if(work.Kind==3){
            var request=ExtensionFramePortProtocol.Post(value);nativePorts.TryGetValue(new(participant.Attachment,participant.Endpoint,request.Port),out port);
            if(port!=null && !port.Closed && port.LastPost<ulong.MaxValue && request.Sequence==port.LastPost+1){port.LastPost=request.Sequence;begin=()=>portRouter!.Post(port.Peer,request.Sequence,request.Message,port.Lifetime.Token);}
        }else if(work.Kind==4){
            var epoch=ExtensionFramePortProtocol.Disconnect(value);var key=new ExtensionFramePortKey(participant.Attachment,participant.Endpoint,epoch);
            if(nativePorts.TryGetValue(key,out port))ClosePort(port,false,null);
            native.Complete(work.Document,work.Operation,port!=null || closedPorts.Contains(key),port!=null || closedPorts.Contains(key)?null:"Extension Port is unavailable.");return;
        }else throw new ArgumentException("Unknown Port operation.");
        if(begin==null){if(port!=null)ClosePort(port,false,"Extension Port operation is unavailable.");native.Complete(work.Document,work.Operation,false,"Extension Port operation is unavailable.");return;}
        var keyControl=(participant.Attachment,participant.Endpoint,work.Operation);
        var package=participant.Source.Package.Id;
        if(portControls.Values.Count(value=>value.Participant.Source.Package.Id==package)>=ExtensionFrameRuntimeHost.MaximumRequestsPerExtension || portControls.Keys.Count(value=>value.Attachment==participant.Attachment && value.Endpoint==participant.Endpoint)>=16 || portControls.ContainsKey(keyControl)){
            if(port!=null)ClosePort(port,true,"Too many extension Port operations.");native.Complete(work.Document,work.Operation,false,"Too many extension Port operations.");return;
        }
        if(portControls.Count>=128){
            // Other extensions filled the table. Refuse this operation only; an
            // open Port stays open, and a connection that failed has none.
            if(work.Kind==2 && port!=null)ClosePort(port,true,"Too many extension Port operations.");
            native.Complete(work.Document,work.Operation,false,"Too many extension Port operations.");return;
        }
        core.RetainDocument(work.Document);var control=new PortControl(participant,work.Operation,port,work.Kind);portControls.Add(keyControl,control);
        try{_=AwaitControl(control,begin());}catch{FinishControl(control,ExtensionFramePortReply.Failed("Extension Port operation failed."));}Schedule();
    }
    private async Task AwaitControl(PortControl control,Task<ExtensionFramePortReply> task)
    {
        ExtensionFramePortReply result;try{result=await task.ConfigureAwait(false);}catch{result=ExtensionFramePortReply.Failed("Extension Port operation failed.");}
        if(!dispatcher.TryEnqueue(()=>FinishControl(control,result)))drainFailed=true;
    }
    private void FinishControl(PortControl control,ExtensionFramePortReply result)
    {
        if(control.Settled)return;control.Settled=true;var participant=control.Participant;portControls.Remove((participant.Attachment,participant.Endpoint,control.ID));
        try{var accepted=result.Accepted && Stopwatch.GetTimestamp()<control.Expires && control.Port is {Closed:false};
            var completed=Current(participant) && native.Complete(participant.Handle,control.ID,accepted,accepted?null:result.Error??"Extension Port closed.");
            if(control.Kind==2 && accepted && completed && control.Port is {Closed:false})portRouter!.Opened(control.Port.Peer);
            if((!accepted || !completed) && control.Port!=null)ClosePort(control.Port,false,result.Error);}
        finally{core.ReleaseDocument(participant.Handle);Schedule();CheckDrained();}
    }
    private void PortCredit(Callback work,JsonElement value)
    {
        var key=work.Kind==121?ExtensionFramePortProtocol.Release(value):GetCreditKey(value,work.Kind==120);
        if(work.Operation!=key.Sequence)return;
        var delivery=portDeliveries.SingleOrDefault(item=>item.Attachment==work.Attachment && item.Endpoint==key.Endpoint && item.Port==key.Port && item.Sequence==key.Sequence && item.Kind==key.Kind);
        if(delivery==null || work.Kind!=121 && delivery.Document!=work.Document)return;
        if(work.Kind!=120)portDeliveries.Remove(delivery);
        var completion=delivery.Completion;var participant=delivery.Participant;delivery.Completion=null;delivery.Participant=null;
        ExtensionFramePortReply result;
        if(work.Kind==121)result=ExtensionFramePortReply.Failed("Extension Port closed.");
        else{var credit=ExtensionFramePortProtocol.Credit(value,work.Kind==120);result=credit.Ok && Stopwatch.GetTimestamp()<delivery.Expires && participant!=null && Current(participant)?ExtensionFramePortReply.Success:ExtensionFramePortReply.Failed("Extension Port delivery failed.");}
        completion?.TrySetResult(result);
        // A negative/late result does not prove the renderer closed its Port.
        // Queue real terminal work; its bounded fallback retires this Doc only.
        if(work.Kind!=121 && !result.Accepted && nativePorts.TryGetValue(new(work.Attachment,key.Endpoint,key.Port),out var port))ClosePort(port,true,result.Error);
        // The nullable-Doc notification only releases scalar wire state. Native
        // C retirement/semantic120 already owns authority retirement. In
        // particular, do not pump unrelated terminal native work on this turn.
        Schedule(pumpTerminals:work.Kind!=121);CheckDrained();
    }
    private static (ulong Endpoint,ulong Port,ulong Sequence,uint Kind) GetCreditKey(JsonElement value,bool timeout)
    {var result=ExtensionFramePortProtocol.Credit(value,timeout);return(result.Endpoint,result.Port,result.Sequence,result.Kind);}
    private void RetirePorts(Participant participant)
    {
        participant.ConnectEnabled=false;
        foreach(var port in nativePorts.Values.Where(value=>ReferenceEquals(value.Participant,participant)).ToArray())ClosePort(port,false,"Extension document closed.");
        foreach(var value in portDeliveries.Where(value=>value.Attachment==participant.Attachment && value.Endpoint==participant.Endpoint).ToArray())FailPortDelivery(value,"Extension document closed.");
        foreach(var value in terminals.Where(value=>ReferenceEquals(value.Value.Port.Participant,participant)).Select(value=>value.Key).ToArray())terminals.Remove(value);
    }
    private void DetachPorts(IntPtr page)
    {
        foreach(var item in portDeliveries.Where(value=>value.Page==page).ToArray()){FailPortDelivery(item,"Extension document closed.");portDeliveries.Remove(item);}
    }
    private long PortDeadline()=>Math.Min(portControls.Values.Where(value=>!value.Settled).Select(value=>value.Expires).DefaultIfEmpty(long.MaxValue).Min(),
        Math.Min(portDeliveries.Where(value=>value.Completion!=null).Select(value=>value.Expires).DefaultIfEmpty(long.MaxValue).Min(),terminals.Values.Select(value=>Math.Min(value.Expires,value.Retry)).DefaultIfEmpty(long.MaxValue).Min()));
    private void ExpirePorts(long now)
    {
        foreach(var control in portControls.Values.Where(value=>value.Expires<=now).ToArray())FinishControl(control,ExtensionFramePortReply.Failed("Extension Port operation timed out."));
        foreach(var delivery in portDeliveries.Where(value=>value.Completion!=null && value.Expires<=now).ToArray()){
            FailPortDelivery(delivery,"Extension Port delivery timed out.");
            if(nativePorts.TryGetValue(new(delivery.Attachment,delivery.Endpoint,delivery.Port),out var port))ClosePort(port,true,"Extension Port delivery timed out.");
        }
        PumpTerminals();
    }
    private void PumpTerminals()
    {
        if(pumpingTerminals)return;pumpingTerminals=true;
        try{var now=Stopwatch.GetTimestamp();foreach(var pair in terminals.ToArray()){
            var terminal=pair.Value;var participant=terminal.Port.Participant;
            if(!Current(participant)){terminals.Remove(pair.Key);continue;}
            if(now>=terminal.Expires){terminals.Remove(pair.Key);core.Invalidate(participant.Handle);continue;}
            if(now<terminal.Retry)continue;
            if(!DeliverySpace(participant)){terminal.Retry=now+Stopwatch.Frequency/10;continue;}
            terminals.Remove(pair.Key);var task=SendPortEvent(terminal.Port,1,3,null,terminal.Error,out var queued);
            if(!queued){terminal.Retry=now+Stopwatch.Frequency/10;terminals.TryAdd(pair.Key,terminal);}else _=ObserveTerminal(terminal,task);
        }}finally{pumpingTerminals=false;}
    }
    private async Task ObserveTerminal(Terminal terminal,Task<ExtensionFramePortReply> task)
    {
        var result=await task.ConfigureAwait(false);
        dispatcher.TryEnqueue(()=>{if(!result.Accepted && Current(terminal.Port.Participant)){
            if(Stopwatch.GetTimestamp()>=terminal.Expires)core.Invalidate(terminal.Port.Participant.Handle);
            else{terminal.Retry=Stopwatch.GetTimestamp()+Stopwatch.Frequency/10;terminals.TryAdd(terminal.Port.Key,terminal);Schedule();}
        }});
    }
}
