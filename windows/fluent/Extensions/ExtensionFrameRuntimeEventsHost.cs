using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.UI.Dispatching;

namespace SakerBrowser.Extensions;

internal sealed record ExtensionFrameEventTarget(ExtensionFrameMessageSource Source,Func<JsonElement,JsonElement,Task<ExtensionFrameEventReply>> Deliver);

// Companion to C, not a second authority system. C admits/retains the actual
// native Document, then supplies its exact package/creator/current predicate.
// E only adds opt-in subscription and real reverse delivery to that participant.
internal sealed partial class ExtensionFrameRuntimeEventsHost : IDisposable
{
    private sealed class Participant(IntPtr handle,IntPtr page,ulong attachment,ExtensionFrameMessageSource source)
    {
        internal readonly IntPtr Handle=handle,Page=page;internal readonly ulong Attachment=attachment,Endpoint=ulong.Parse(source.State.EndpointEpoch,System.Globalization.CultureInfo.InvariantCulture);internal readonly ExtensionFrameMessageSource Source=source;
        internal ulong Revision,ConnectRevision;internal bool Enabled,ConnectEnabled,Ports,Active=true;
    }
    private sealed class Delivery(Participant participant)
    {
        internal readonly IntPtr Document=participant.Handle,Page=participant.Page;internal readonly ulong Attachment=participant.Attachment,Endpoint=participant.Endpoint;
        internal readonly long Expires=Stopwatch.GetTimestamp()+5*Stopwatch.Frequency;
        internal Participant? Participant=participant;
        internal TaskCompletionSource<ExtensionFrameEventReply>? Completion=new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
    private sealed class Callback(IntPtr document,ulong operation,uint kind,string json,int bytes,ulong attachment)
    {
        internal readonly IntPtr Document=document;internal readonly ulong Operation=operation,Attachment=attachment;internal readonly uint Kind=kind;internal readonly string JSON=json;internal readonly int Bytes=bytes;internal bool Claimed;
    }
    private readonly IExtensionFrameRuntimeNative core;private readonly IExtensionFrameRuntimeEventsNative native;private readonly DispatcherQueue dispatcher;private readonly DispatcherQueueTimer timer;
    private readonly ExtensionFrameRuntimeEventsNative.Operation operation;
    private readonly Dictionary<IntPtr,ulong> pages=[];private readonly Dictionary<ulong,IntPtr> attachments=[];private readonly Dictionary<IntPtr,Participant> participants=[];private readonly Dictionary<ulong,Delivery> deliveries=[];private readonly HashSet<Callback> callbacks=[];
    private readonly TaskCompletionSource drained=new(TaskCreationOptions.RunContinuationsAsynchronously);
    private ulong nextDelivery;private static long nextAttachment;private int queuedBytes;private bool disposed,drainFailed,emergencyQueued;
    internal Task Drained=>drained.Task;
    internal ExtensionFrameRuntimeEventsHost(IExtensionFrameRuntimeNative core,IExtensionFrameRuntimeEventsNative native,DispatcherQueue dispatcher,IExtensionFramePortsNative? ports=null,IExtensionFramePortRouter? router=null)
    {
        this.core=core;this.native=native;this.dispatcher=dispatcher;portNative=ports;portRouter=router;operation=Operated;timer=dispatcher.CreateTimer();timer.IsRepeating=false;timer.Tick+=(_,_)=>Expire();
    }
    private void Thread(){if(!dispatcher.HasThreadAccess)throw new InvalidOperationException("Private message events belong to the browser dispatcher.");}
    internal bool Configure(IntPtr owner,ulong revision,bool ports=false){Thread();return !disposed && (ports?SupportsPorts && portNative!.Configure(owner,revision):native.Configure(owner,revision));}
    private static ulong NextAttachment()
    {
        // Process-wide, including replacement companion instances. No wrap or
        // reuse even if a managed delegate thunk/address is eventually reused.
        while(true){var previous=Volatile.Read(ref nextAttachment);if(previous==long.MaxValue)return 0;
            if(Interlocked.CompareExchange(ref nextAttachment,previous+1,previous)==previous)return (ulong)(previous+1);}
    }
    internal bool Attach(IntPtr page)
    {
        Thread();if(disposed || pages.Count>=128 || pages.ContainsKey(page))return false;
        var attachment=NextAttachment();if(attachment==0)return false;pages.Add(page,attachment);attachments.Add(attachment,page);
        try{if(native.Attach(page,attachment,operation))return true;}catch{drainFailed=true;throw;}
        pages.Remove(page);attachments.Remove(attachment);return false;
    }
    internal bool Detach(IntPtr page)
    {
        Thread();if(!pages.ContainsKey(page))return true;
        // Successful native detach clears callback pointers and cancels its E
        // deliveries synchronously. Only then can these scalar correlations go.
        if(!native.Detach(page)){drainFailed=true;return false;}var attachment=pages[page];pages.Remove(page);attachments.Remove(attachment);
        foreach(var participant in participants.Values.Where(value=>value.Page==page).ToArray())Retire(participant.Handle);
        foreach(var pair in deliveries.Where(pair=>pair.Value.Page==page).ToArray()){Fail(pair.Value,"Extension document closed.");deliveries.Remove(pair.Key);}
        DetachPorts(page);Schedule();CheckDrained();return true;
    }
    internal void Track(IntPtr document,IntPtr page,ExtensionFrameMessageSource source,bool ports=false)
    {
        Thread();if(disposed || !pages.ContainsKey(page) || participants.Count>=128 || participants.ContainsKey(document))throw new InvalidOperationException("Private event participant is unavailable.");
        core.RetainDocument(document);participants.Add(document,new(document,page,pages[page],source){Ports=ports});
    }
    private static bool Current(Participant participant)
    {
        try{return participant.Active && participant.Source.Current() && participant.Active;}catch{return false;}
    }
    internal bool Owns(ExtensionFrameMessageSource source)=>participants.Values.Any(value=>value.Active && ReferenceEquals(value.Source.Package,source.Package) && ReferenceEquals(value.Source.Tab,source.Tab) && value.Source.State.SameDocument(source.State) && Current(value));
    internal ExtensionFrameEventTarget[] Targets(InstalledExtension owner,string? exceptDocument=null)
    {
        Thread();if(disposed)return [];
        return participants.Values.Where(value=>value.Enabled && value.Source.State.DocumentId!=exceptDocument && ReferenceEquals(value.Source.Package,owner) && Current(value))
            .Select(value=>new ExtensionFrameEventTarget(value.Source,(message,sender)=>Deliver(value,message,sender))).ToArray();
    }
    internal void Retire(IntPtr document)
    {
        Thread();if(!participants.Remove(document,out var participant))return;participant.Active=false;participant.Enabled=false;RetirePorts(participant);
        foreach(var delivery in deliveries.Values.Where(value=>ReferenceEquals(value.Participant,participant)).ToArray())Fail(delivery,"Extension document closed.");
        core.ReleaseDocument(document);Schedule();CheckDrained();
    }
    private Task<ExtensionFrameEventReply> Deliver(Participant participant,JsonElement message,JsonElement sender)
    {
        Thread();if(disposed || !participant.Enabled || !Current(participant) || !DeliverySpace(participant) || nextDelivery==ulong.MaxValue)return Task.FromResult(ExtensionFrameEventReply.Failed("Extension message is unavailable."));
        var messageJSON=ExtensionFrameMessageEventProtocol.JSON(message);var senderJSON=ExtensionFrameMessageEventProtocol.JSON(sender);
        if(!Current(participant))return Task.FromResult(ExtensionFrameEventReply.Failed("Extension document closed."));
        var id=++nextDelivery;var delivery=new Delivery(participant);var completion=delivery.Completion!;deliveries.Add(id,delivery);
        // Reserve before a native call that may reenter with a real callback.
        // False has the agreed no-wire/no-callback meaning. True includes the
        // framework default reply path; local timeout NEVER frees that slot.
        try{
            if(!native.Deliver(participant.Handle,id,messageJSON,senderJSON) && deliveries.TryGetValue(id,out var actual) && ReferenceEquals(actual,delivery)){deliveries.Remove(id);Fail(delivery,"Extension message is unavailable.");}
        }catch{
            // An unexpected managed/native boundary exception is not proof that
            // no wire send occurred. Fail authority but keep scalar credit until
            // an actual callback or successful detach establishes the outcome.
            Fail(delivery,"Extension message is unavailable.");
        }
        Schedule();return completion.Task;
    }
    private static void Fail(Delivery delivery,string error)
    {
        var completion=delivery.Completion;delivery.Completion=null;delivery.Participant=null;completion?.TrySetResult(ExtensionFrameEventReply.Failed(error));
    }
    private void Operated(IntPtr document,ulong id,uint kind,IntPtr json,IntPtr info)
    {
        try{
            Thread();var token=info.ToInt64();
            // clientInfo is our private per-attachment token. Old callbacks must
            // never target a replacement Page/client, even at the same address.
            if(token<=0 || !attachments.ContainsKey((ulong)token))return;
            if(kind is 111 or 121 ? document!=IntPtr.Zero : document==IntPtr.Zero){Emergency();return;}
            if(callbacks.Count>=256 || queuedBytes>=128*ExtensionFrameRuntimeHost.MaximumJSONBytes){Emergency();return;}
            var text=kind is >=2 and <=5 or 101 or 120 or 121 && portNative!=null?portNative.BorrowedJSON(json):core.BorrowedJSON(json);var bytes=Encoding.UTF8.GetByteCount(text);
            if(queuedBytes+bytes>128*ExtensionFrameRuntimeHost.MaximumJSONBytes){Emergency();return;}
            // A scalar wire release has NO native Document. Never Retain,
            // IsCurrent or copy state for that notification.
            if(document!=IntPtr.Zero)core.RetainDocument(document);
            var work=new Callback(document,id,kind,text,bytes,(ulong)token);callbacks.Add(work);queuedBytes+=bytes;
            if(!dispatcher.TryEnqueue(()=>Run(work)))drainFailed=true;
        }catch{Emergency();}
    }
    private void Emergency()
    {
        if(emergencyQueued)return;emergencyQueued=true;
        if(!dispatcher.TryEnqueue(()=>{emergencyQueued=false;foreach(var page in pages.Keys.ToArray())Detach(page);})){drainFailed=true;}
    }
    private void Run(Callback work)
    {
        Thread();if(work.Claimed)return;work.Claimed=true;
        try{
            if(!attachments.ContainsKey(work.Attachment))return;
            using var parsed=JsonDocument.Parse(work.JSON,new JsonDocumentOptions{MaxDepth=64});
            if(work.Kind==1)Interest(work.Document,work.Operation,work.Attachment,parsed.RootElement);
            else if(work.Kind==100)Result(work.Document,work.Attachment,parsed.RootElement);
            else if(work.Kind==110)Timeout(work.Document,work.Attachment,parsed.RootElement);
            else if(work.Kind==111)WireReleased(work.Attachment,parsed.RootElement);
            else if(work.Kind is >=2 and <=5 or 101 or 120 or 121)RunPort(work,parsed.RootElement);
            else {if(work.Kind is >=1 and <=4 && work.Operation!=0)native.Complete(work.Document,work.Operation,false,"This private event capability is unavailable.");Retire(work.Document);}
        }catch{
            if(work.Kind is >=1 and <=5 && work.Operation!=0)try{native.Complete(work.Document,work.Operation,false,"Invalid private event operation.");}catch{drainFailed=true;}
            // Unknown/malformed result cannot recycle an unidentified wire slot.
            // Successful detach is the only non-callback ledger clearing path.
            if(work.Kind is 100 or 110 or 111 or 101 or 120 or 121)Emergency();else Retire(work.Document);
        }
        finally{callbacks.Remove(work);queuedBytes-=work.Bytes;if(work.Document!=IntPtr.Zero)core.ReleaseDocument(work.Document);CheckDrained();}
    }
    private void Interest(IntPtr document,ulong operationID,ulong attachment,JsonElement value)
    {
        var interest=ExtensionFrameMessageEventProtocol.Interest(value);
        if(operationID==0 || disposed || !participants.TryGetValue(document,out var participant) || participant.Attachment!=attachment || !Current(participant) || interest.Revision<=participant.Revision){native.Complete(document,operationID,false,"Extension document is unavailable.");return;}
        participant.Revision=interest.Revision;participant.Enabled=interest.Enabled;
        if(!Current(participant) || !native.Complete(document,operationID,true,null))Retire(document);
    }
    private void Result(IntPtr document,ulong attachment,JsonElement value)
    {
        var result=ExtensionFrameMessageEventProtocol.Result(value);
        if(!TryDelivery(result.Delivery,result.Endpoint,attachment,out var delivery) || delivery.Document!=document)return;
        deliveries.Remove(result.Delivery);var completion=delivery.Completion;var participant=delivery.Participant;delivery.Completion=null;delivery.Participant=null;
        // Retired correlations are consumed without authority work or native
        // current getters. A still-live result repeats exact C current checks.
        if(completion!=null)completion.TrySetResult(participant!=null && Current(participant)?result.Result:ExtensionFrameEventReply.Failed("Extension document closed."));
        Schedule();CheckDrained();
    }
    private bool TryDelivery(ulong id,ulong endpoint,ulong attachment,out Delivery delivery)
    {
        if(deliveries.TryGetValue(id,out var actual) && actual.Endpoint==endpoint && actual.Attachment==attachment && attachments.TryGetValue(attachment,out var page) && page==actual.Page){delivery=actual;return true;}
        delivery=null!;return false;
    }
    private void Timeout(IntPtr document,ulong attachment,JsonElement value)
    {
        var result=ExtensionFrameMessageEventProtocol.Timeout(value);
        if(!TryDelivery(result.Delivery,result.Endpoint,attachment,out var delivery) || delivery.Document!=document)return;
        // This is semantic settlement only: no removal, quota recycle, current
        // check or extension-provided value. The normal wire is still possible.
        Fail(delivery,"Extension message timed out.");Schedule();
    }
    private void WireReleased(ulong attachment,JsonElement value)
    {
        var result=ExtensionFrameMessageEventProtocol.WireReleased(value);
        if(!TryDelivery(result.Delivery,result.Endpoint,attachment,out var delivery))return;
        deliveries.Remove(result.Delivery);Fail(delivery,"Extension document closed.");Schedule(pumpTerminals:false);CheckDrained();
    }
    private void Schedule(bool pumpTerminals=true)
    {
        timer.Stop();if(disposed)return;if(pumpTerminals)PumpTerminals();
        var deadline=Math.Min(deliveries.Values.Where(value=>value.Completion!=null).Select(value=>value.Expires).DefaultIfEmpty(long.MaxValue).Min(),PortDeadline());
        if(deadline==long.MaxValue)return;timer.Interval=TimeSpan.FromSeconds(Math.Max(0.001,(deadline-Stopwatch.GetTimestamp())/(double)Stopwatch.Frequency));timer.Start();
    }
    private void Expire()
    {
        var now=Stopwatch.GetTimestamp();ExpirePorts(now);foreach(var delivery in deliveries.Values.Where(value=>value.Completion!=null && value.Expires<=now).ToArray())Fail(delivery,"Extension message timed out.");Schedule();
    }
    public void Dispose()
    {
        Thread();if(disposed)return;disposed=true;timer.Stop();foreach(var page in pages.Keys.ToArray())Detach(page);foreach(var work in callbacks.ToArray())Run(work);CheckDrained();
    }
    private void CheckDrained()
    {
        if(disposed && !drainFailed && pages.Count==0 && attachments.Count==0 && participants.Count==0 && deliveries.Count==0 && nativePorts.Count==0 && portControls.Count==0 && portDeliveries.Count==0 && terminals.Count==0 && callbacks.Count==0 && queuedBytes==0){GC.KeepAlive(operation);drained.TrySetResult();}
    }
}
