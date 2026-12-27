using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace SakerBrowser.Extensions;

internal sealed partial class ExtensionRuntimeCoordinator : IExtensionFramePortRouter
{
    private sealed record RootPortStamp(string Owner,string Document,string Epoch,string Native)
    {
        internal static RootPortStamp From(Endpoint value)=>new(value.Id,value.DocumentId,value.Epoch,value.NativeCreation?.AuthorityKey??throw new UnauthorizedAccessException());
        internal bool Matches(Endpoint value)=>value.Role=="background" && Owner==value.Id && Document==value.DocumentId && Epoch==value.Epoch && Native==value.NativeCreation?.AuthorityKey;
    }
    private sealed class FramePortPair(string id,string name,InstalledExtension owner,long revision)
    {
        internal readonly string ID=id,Name=name;internal readonly long Revision=revision;
        internal InstalledExtension? Owner=owner;internal ExtensionFramePortTarget? Target;internal ExtensionFramePortPeer? Peer;internal Endpoint? Root;internal bool Closed,Opened,ToRootRunning,ToFrameRunning;
        internal readonly long Expires=Stopwatch.GetTimestamp()+5*Stopwatch.Frequency;
        internal readonly CancellationTokenSource Lifetime=new();internal CancellationTokenRegistration Cancellation;
        internal readonly TaskCompletionSource<ExtensionFramePortReply> Ready=new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly Queue<FramePortPost> ToRoot=[],ToFrame=[];
        internal FramePortPost? ActiveRoot,ActiveFrame;internal int Messages,Bytes;internal ulong ToFrameSequence;
    }
    private sealed class FramePortPost(JsonElement message,int bytes,IDisposable charge,bool ready=true)
    {
        internal JsonElement Message=message;internal int Bytes=bytes;internal bool Ready=ready;internal string? Reservation;
        internal IDisposable? Charge=charge;internal readonly long Expires=Stopwatch.GetTimestamp()+5*Stopwatch.Frequency;
        internal readonly TaskCompletionSource<ExtensionFramePortReply> Completion=new(TaskCreationOptions.RunContinuationsAsynchronously);internal bool Finished;
    }
    private sealed class FramePortReceipt(RootPortStamp root,string port,bool connect,ExtensionFramePortKey key,string owner)
    {
        // Retired receipt has scalars only. Never retain Peer/Source/owner/Doc
        // or an async continuation while a late root ACK remains possible.
        internal readonly RootPortStamp Root=root;internal readonly string Port=port;internal readonly bool Connect=connect;internal readonly ExtensionFramePortKey Key=key;internal readonly string Owner=owner;
        internal readonly long Expires=Stopwatch.GetTimestamp()+5*Stopwatch.Frequency;internal bool Queued;
        internal TaskCompletionSource<ExtensionFramePortReply>? Completion=new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
    private readonly ExtensionFramePortBudget framePortBudget=new();
    ExtensionFramePortBudget IExtensionFramePortRouter.Budget=>framePortBudget;
    private readonly Dictionary<ExtensionFramePortPeer,FramePortPair> framePortPeers=new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<string,FramePortPair> frameRootPorts=[];
    private readonly Dictionary<string,FramePortReceipt> framePortReceipts=[];
    private readonly Dictionary<string,(FramePortPair Pair,FramePortPost Post,RootPortStamp Root)> framePortReservations=[];
    private readonly string framePortInstance=Guid.NewGuid().ToString("N");private ulong nextFramePort,nextFrameReceipt,nextFrameReservation;
    private string FramePortID()=>nextFramePort==ulong.MaxValue?throw new InvalidOperationException("Extension Port identity exhausted."):"efp1:"+framePortInstance+":"+(++nextFramePort).ToString(CultureInfo.InvariantCulture);
    private bool FramePairCached(FramePortPair pair)=>!disposed && !pair.Closed && (pair.Opened || Stopwatch.GetTimestamp()<pair.Expires) && pair.Revision==Volatile.Read(ref frameMessageRevision) && pair.Owner!=null && EventPackageCurrent(pair.Owner)
        && frameRootPorts.TryGetValue(pair.ID,out var current) && ReferenceEquals(current,pair);
    private bool FramePairCurrent(FramePortPair pair)=>FramePairCached(pair) && pair.Peer!=null && pair.Peer.Current() && FramePairCached(pair);
    private bool FrameRootCurrent(FramePortPair pair)=>FramePairCached(pair) && pair.Root is {} root && root.Role=="background" && EventRootCurrent(root,pair.Owner!);
    private FramePortPair CreateFramePair(InstalledExtension owner,string name)
    {
        if(frameRootPorts.Count>=256 || frameRootPorts.Values.Count(value=>value.Owner?.Id==owner.Id)>=64)throw new InvalidOperationException("Too many extension Ports.");
        var pair=new FramePortPair(FramePortID(),ExtensionFramePortProtocol.Name(name),owner,Volatile.Read(ref frameMessageRevision));frameRootPorts.Add(pair.ID,pair);return pair;
    }
    Task<ExtensionFramePortReply> IExtensionFramePortRouter.Connect(ExtensionFramePortPeer peer,string name,CancellationToken cancellation)
    {
        if(!dispatcher.HasThreadAccess)throw new InvalidOperationException("Port routing belongs to the browser dispatcher.");
        if(disposed || cancellation.IsCancellationRequested || !peer.Current() || !EventPackageCurrent(peer.Source.Package) || framePortPeers.ContainsKey(peer))return Task.FromResult(ExtensionFramePortReply.Failed("Extension Port is unavailable."));
        var pair=CreateFramePair(peer.Source.Package,name);pair.Peer=peer;framePortPeers.Add(peer,pair);
        pair.Cancellation=cancellation.Register(()=>dispatcher.TryEnqueue(()=>CloseFramePair(pair,"Extension document closed.",false)));
        QueueFrameWork(()=>BeginNativeFramePort(pair),()=>CloseFramePair(pair,"Extension background is unavailable.",true));Schedule();return pair.Ready.Task;
    }
    private void BeginNativeFramePort(FramePortPair pair)
    {
        try{if(!FramePairCurrent(pair))throw new UnauthorizedAccessException();var background=EnsureBackground(pair.Owner!.Id);
            if(!ReferenceEquals(background.Package,pair.Owner) || !FramePairCurrent(pair))throw new UnauthorizedAccessException();_=AwaitFramePortBackground(pair,background.Ready.Task);
        }catch{CloseFramePair(pair,"Extension background is unavailable.",true);}
    }
    private async Task AwaitFramePortBackground(FramePortPair pair,Task<Endpoint> ready)
    {
        Endpoint? root=null;try{root=await ready.WaitAsync(pair.Lifetime.Token).ConfigureAwait(false);}catch{}
        dispatcher.TryEnqueue(()=>QueueFrameWork(()=>{
            try{if(root==null || !FramePairCurrent(pair) || !EventRootCurrent(root,pair.Owner!))throw new UnauthorizedAccessException();pair.Root=root;
                var receipt=ReserveFrameReceipt(pair,true);var task=receipt.Receipt.Completion!.Task;
                var sender=FrameSender(pair.Peer!.Source);if(!FramePairCurrent(pair) || !FrameRootCurrent(pair))throw new UnauthorizedAccessException();
                Touch(root.Id);bridge.SendEvent(new{target=root.Target,type="runtime.connect",external=false,portId=pair.ID,name=pair.Name,sender,connectInvocationToken=receipt.Token});_=AwaitFrameConnectReceipt(pair,task);Schedule();
            }catch{CloseFramePair(pair,"Extension Port connection failed.",true);}
        },()=>CloseFramePair(pair,"Extension Port connection failed.",true)));
    }
    private async Task AwaitFrameConnectReceipt(FramePortPair pair,Task<ExtensionFramePortReply> task)
    {
        var result=await task.ConfigureAwait(false);
        dispatcher.TryEnqueue(()=>QueueFrameWork(()=>{
            if(!result.Accepted || !FramePairCurrent(pair) || !FrameRootCurrent(pair)){CloseFramePair(pair,"Extension Port connection failed.",true);return;}
            pair.Ready.TrySetResult(ExtensionFramePortReply.Success);Schedule();
        },()=>CloseFramePair(pair,"Extension Port connection failed.",true)));
    }
    void IExtensionFramePortRouter.Opened(ExtensionFramePortPeer peer)
    {
        // Called only AFTER the actual control2 completion was sent. Its normal
        // reply precedes queued reverse Message deliveries on that connection.
        if(!framePortPeers.TryGetValue(peer,out var pair) || !FramePairCurrent(pair) || !FrameRootCurrent(pair)){peer.Close("Extension Port peer changed.");return;}
        pair.Opened=true;PumpFramePort(pair);Schedule();
    }
    Task<ExtensionFramePortReply> IExtensionFramePortRouter.Post(ExtensionFramePortPeer peer,ulong sequence,JsonElement message,CancellationToken cancellation)
    {
        if(!dispatcher.HasThreadAccess)throw new InvalidOperationException("Port routing belongs to the browser dispatcher.");
        if(cancellation.IsCancellationRequested || !framePortPeers.TryGetValue(peer,out var pair) || !FramePairCurrent(pair))return Task.FromResult(ExtensionFramePortReply.Failed("Extension Port is closed."));
        return EnqueueFramePort(pair,message,true).Completion.Task;
    }
    void IExtensionFramePortRouter.Closed(ExtensionFramePortPeer peer,string? error)
    {if(framePortPeers.TryGetValue(peer,out var pair))CloseFramePair(pair,error,false);}
    private (string Token,FramePortReceipt Receipt) ReserveFrameReceipt(FramePortPair pair,bool connect)
    {
        if(!FramePairCurrent(pair) || !FrameRootCurrent(pair) || nextFrameReceipt==ulong.MaxValue || framePortReceipts.Values.Count(value=>value.Owner==pair.Owner!.Id)>=FrameRequestsPerExtension || framePortReceipts.Count>=128 || framePortReceipts.Values.Count(value=>value.Key.Attachment==pair.Peer!.Key.Attachment && value.Key.Endpoint==pair.Peer.Key.Endpoint)>=16)throw new InvalidOperationException("Extension receipt quota is full.");
        var token=(connect?"efc1:":"efd1:")+framePortInstance+":"+(++nextFrameReceipt).ToString(CultureInfo.InvariantCulture);
        var receipt=new FramePortReceipt(RootPortStamp.From(pair.Root!),pair.ID,connect,pair.Peer!.Key,pair.Owner!.Id);framePortReceipts.Add(token,receipt);return(token,receipt);
    }
    private bool TryFramePortAck(Endpoint sender,JsonElement args,bool connect)
    {
        Keys(args,"portId","token",connect?"invocationCount":"consumed");var token=Text(args,"token");var prefix=(connect?"efc1:":"efd1:")+framePortInstance+":";
        if(!token.StartsWith(prefix,StringComparison.Ordinal))return false;
        var ordinal=token[prefix.Length..];if(token.Length>96 || !ulong.TryParse(ordinal,NumberStyles.None,CultureInfo.InvariantCulture,out var number) || number==0 || number.ToString(CultureInfo.InvariantCulture)!=ordinal)throw new ArgumentException("Invalid Port ACK token.");
        if(!framePortReceipts.TryGetValue(token,out var receipt))return true;
        if(receipt.Connect!=connect || receipt.Port!=Text(args,"portId") || !receipt.Root.Matches(sender))throw new UnauthorizedAccessException("Extension Port ACK is not from its selected endpoint.");
        bool accepted;
        if(connect){var count=args.GetProperty("invocationCount");if(count.ValueKind!=JsonValueKind.Number || !count.TryGetInt32(out var calls) || calls<0)throw new ArgumentException("Invalid Port invocation count.");accepted=calls>0;}
        else accepted=Boolean(args,"consumed")??throw new ArgumentException("Expected Port delivery credit.");
        if(receipt.Queued)return true;receipt.Queued=true;
        QueueFrameWork(()=>{
            if(!framePortReceipts.TryGetValue(token,out var current) || !ReferenceEquals(current,receipt))return;
            framePortReceipts.Remove(token);var completion=receipt.Completion;receipt.Completion=null;
            if(completion!=null){var active=frameRootPorts.TryGetValue(receipt.Port,out var pair) && pair.Root==sender && FramePairCurrent(pair) && FrameRootCurrent(pair);completion.TrySetResult(active && accepted && Stopwatch.GetTimestamp()<receipt.Expires?ExtensionFramePortReply.Success:ExtensionFramePortReply.Failed("Extension Port delivery failed."));}Schedule();
        },()=>{if(framePortReceipts.Remove(token)){var completion=receipt.Completion;receipt.Completion=null;completion?.TrySetResult(ExtensionFramePortReply.Failed("Extension Port is unavailable."));}});return true;
    }
    private FramePortPost EnqueueFramePort(FramePortPair pair,JsonElement message,bool toRoot)
    {
        if(!FramePairCached(pair) || pair.Messages>=64 || pair.ToRoot.Count+pair.ToFrame.Count>=64)throw new InvalidOperationException("Extension Port queue is full.");
        var json=ExtensionFrameMessageEventProtocol.JSON(message);var bytes=Encoding.UTF8.GetByteCount(json);
        if(pair.Bytes+bytes>1024*1024)throw new InvalidOperationException("Extension Port queue is full.");
        var charge=pair.Peer==null?framePortBudget.Pending(pair.Target?.Key??throw new InvalidOperationException("A real native target is required."),bytes,pair.Owner!.Id):framePortBudget.Enqueue(pair.Peer.Key,bytes);
        if(charge==null)throw new InvalidOperationException("Extension Port queue quota is full.");
        FramePortPost post;try{post=new(message.Clone(),bytes,charge);}catch{charge.Dispose();throw;}
        pair.Messages++;pair.Bytes+=bytes;(toRoot?pair.ToRoot:pair.ToFrame).Enqueue(post);
        QueueFrameWork(()=>PumpFramePort(pair),()=>CloseFramePair(pair,"Extension Port is unavailable.",true));Schedule();return post;
    }
    private void FinishFramePortPost(FramePortPair pair,FramePortPost post,ExtensionFramePortReply reply)
    {
        if(post.Finished)return;post.Finished=true;post.Charge?.Dispose();post.Charge=null;pair.Messages--;pair.Bytes-=post.Bytes;post.Completion.TrySetResult(reply);
    }
    private void PumpFramePort(FramePortPair pair)
    {
        if(!FramePairCached(pair) || !pair.Opened)return;
        if(!FramePairCurrent(pair) || !FrameRootCurrent(pair)){CloseFramePair(pair,"Extension Port peer changed.",true);return;}
        while(pair.ToRoot.TryPeek(out var skippedRoot) && skippedRoot.Finished)pair.ToRoot.Dequeue();
        while(pair.ToFrame.TryPeek(out var skippedFrame) && skippedFrame.Finished)pair.ToFrame.Dequeue();
        if(!pair.ToRootRunning && pair.ToRoot.TryPeek(out var rootPost) && rootPost.Ready){pair.ToRoot.Dequeue();pair.ToRootRunning=true;pair.ActiveRoot=rootPost;_=SendFramePortToRoot(pair,rootPost);}
        if(!pair.ToFrameRunning && pair.ToFrame.TryPeek(out var framePost) && framePost.Ready){
            pair.ToFrame.Dequeue();pair.ToFrameRunning=true;pair.ActiveFrame=framePost;
            if(pair.ToFrameSequence==ulong.MaxValue){CloseFramePair(pair,"Extension Port sequence exhausted.",true);return;}
            _=SendFramePortToNative(pair,framePost,++pair.ToFrameSequence);
        }
    }
    private async Task SendFramePortToRoot(FramePortPair pair,FramePortPost post)
    {
        ExtensionFramePortReply result;
        try{
            if(Stopwatch.GetTimestamp()>=post.Expires || !FramePairCurrent(pair) || !FrameRootCurrent(pair))throw new UnauthorizedAccessException();
            var receipt=ReserveFrameReceipt(pair,false);var completion=receipt.Receipt.Completion!.Task;var root=pair.Root!;
            Touch(root.Id);bridge.SendEvent(new{target=root.Target,type="port.message",portId=pair.ID,message=post.Message,deliveryInvocationToken=receipt.Token});Schedule();result=await completion.ConfigureAwait(false);
        }catch{result=ExtensionFramePortReply.Failed("Extension Port delivery failed.");}
        dispatcher.TryEnqueue(()=>QueueFrameWork(()=>CompleteFramePortPost(pair,post,result,true),()=>CloseFramePair(pair,"Extension Port delivery failed.",true)));
    }
    private async Task SendFramePortToNative(FramePortPair pair,FramePortPost post,ulong sequence)
    {
        ExtensionFramePortReply result;try{if(Stopwatch.GetTimestamp()>=post.Expires || !FramePairCurrent(pair) || !FrameRootCurrent(pair))throw new UnauthorizedAccessException();result=await pair.Peer!.Deliver(sequence,post.Message).ConfigureAwait(false);}catch{result=ExtensionFramePortReply.Failed("Extension Port delivery failed.");}
        dispatcher.TryEnqueue(()=>QueueFrameWork(()=>CompleteFramePortPost(pair,post,result,false),()=>CloseFramePair(pair,"Extension Port delivery failed.",true)));
    }
    private void CompleteFramePortPost(FramePortPair pair,FramePortPost post,ExtensionFramePortReply result,bool toRoot)
    {
        if(post.Finished)return;
        if(!result.Accepted || Stopwatch.GetTimestamp()>=post.Expires || !FramePairCurrent(pair) || !FrameRootCurrent(pair)){FinishFramePortPost(pair,post,ExtensionFramePortReply.Failed("Extension Port delivery failed."));CloseFramePair(pair,"Extension Port delivery failed.",true);return;}
        FinishFramePortPost(pair,post,ExtensionFramePortReply.Success);
        if(toRoot){pair.ToRootRunning=false;pair.ActiveRoot=null;}else{pair.ToFrameRunning=false;pair.ActiveFrame=null;}PumpFramePort(pair);Schedule();
    }
    private void CloseFramePair(FramePortPair pair,string? error,bool closeNative,bool notifyRoot=true)
    {
        if(pair.Closed)return;pair.Closed=true;var peer=pair.Peer;var root=pair.Root;var owner=pair.Owner;
        frameRootPorts.Remove(pair.ID);if(peer!=null)framePortPeers.Remove(peer);
        pair.Ready.TrySetResult(ExtensionFramePortReply.Failed(error??"Extension Port closed."));pair.Lifetime.Cancel();pair.Lifetime.Dispose();pair.Cancellation.Dispose();
        foreach(var post in pair.ToRoot.Concat(pair.ToFrame).Concat(new[]{pair.ActiveRoot,pair.ActiveFrame}.OfType<FramePortPost>()).ToArray())FinishFramePortPost(pair,post,ExtensionFramePortReply.Failed(error??"Extension Port closed."));
        pair.ToRoot.Clear();pair.ToFrame.Clear();pair.ActiveRoot=null;pair.ActiveFrame=null;
        // A receipt that nobody waits for frees its slot. A late answer to an
        // unknown token is ignored.
        foreach(var token in framePortReceipts.Where(value=>value.Value.Port==pair.ID).Select(value=>value.Key).ToArray()){
            var receipt=framePortReceipts[token];framePortReceipts.Remove(token);
            var completion=receipt.Completion;receipt.Completion=null;completion?.TrySetResult(ExtensionFramePortReply.Failed(error??"Extension Port closed."));
        }
        foreach(var token in framePortReservations.Where(value=>ReferenceEquals(value.Value.Pair,pair)).Select(value=>value.Key).ToArray())framePortReservations.Remove(token);
        pair.Peer=null;pair.Target=null;pair.Root=null;pair.Owner=null;
        // This method is also reached from authenticated root synchronous IPC.
        // Authority/queues are gone now; native getters/close and root delivery
        // always leave that stack and repeat the actual current endpoint checks.
        QueueFrameWork(()=>{
            if(closeNative && peer!=null)peer.Close(error);
            if(notifyRoot && root!=null && owner!=null && EventRootCurrent(root,owner))bridge.SendEvent(new{target=root.Target,type="port.disconnect",portId=pair.ID,error});
        },()=>{});Schedule();
    }
    private bool LegacyFramePortReceivers(Endpoint sender)=>endpoints.Values.Any(value=>value.Id==sender.Id && value!=sender
        && (value.Role=="background" && backgrounds.TryGetValue(value.Id,out var background) && background.Endpoint==value || value.Role is "popup" or "options" && contentReady.Contains(value.DocumentId)));
    private bool TryFrameRuntimeConnect(Endpoint sender,JsonElement args,out object? result)
    {
        result=null;if(sender.Role!="background")return false;var owner=EnabledExtension(sender.Id);var requested=Text(args,"extensionId");
        if(requested.Length!=0 && requested!=owner.Id && requested!=owner.SourceId || LegacyFramePortReceivers(sender))return false;
        // Cached subscription is ONLY a routing hint on sync IPC. The queued
        // work below selects exactly one actual current native target.
        var targets=frameRuntimeHosts.SelectMany(value=>value.Events?.PortTargetsCached(owner)??[]).ToArray();if(targets.Length==0)return false;
        if(targets.Length!=1)throw new InvalidOperationException("Exactly one native Port target is required.");
        var pair=CreateFramePair(owner,Text(args,"name"));pair.Root=sender;pair.Target=targets[0];result=new{portId=pair.ID,framePort=true};
        QueueFrameWork(()=>BeginReverseFramePort(pair),()=>CloseFramePair(pair,"Extension Port is unavailable.",false));Schedule();return true;
    }
    private void BeginReverseFramePort(FramePortPair pair)
    {
        try{
            if(!FrameRootCurrent(pair) || LegacyFramePortReceivers(pair.Root!))throw new UnauthorizedAccessException();
            var target=pair.Target??throw new InvalidOperationException("The selected native target is absent.");
            var sender=JsonSerializer.SerializeToElement(MessageSender(pair.Root!,false,pair.Root!.Id));
            if(!FrameRootCurrent(pair))throw new UnauthorizedAccessException();var opened=target.Open(pair.Name,sender)??throw new InvalidOperationException("Native Port receiver rejected opening.");
            if(opened.Peer.Key.Attachment!=target.Key.Attachment || opened.Peer.Key.Endpoint!=target.Key.Endpoint)throw new UnauthorizedAccessException("Native target changed.");
            pair.Peer=opened.Peer;framePortPeers.Add(opened.Peer,pair);
            // Transfer bounded early root input to the selected real Doc quota.
            foreach(var post in pair.ToFrame.Where(value=>!value.Finished)){post.Charge?.Dispose();post.Charge=framePortBudget.Enqueue(opened.Peer.Key,post.Bytes)??throw new InvalidOperationException("Native Port input quota is full.");}
            _=AwaitReverseFramePort(pair,opened.Ready);
        }catch{CloseFramePair(pair,"Native Port receiver is unavailable.",true);}
    }
    private async Task AwaitReverseFramePort(FramePortPair pair,Task<ExtensionFramePortReply> ready)
    {
        var result=await ready.ConfigureAwait(false);
        dispatcher.TryEnqueue(()=>QueueFrameWork(()=>{
            if(!result.Accepted || !FramePairCurrent(pair) || !FrameRootCurrent(pair)){CloseFramePair(pair,"Native Port receiver rejected opening.",true);return;}
            pair.Opened=true;pair.Ready.TrySetResult(ExtensionFramePortReply.Success);PumpFramePort(pair);Schedule();
        },()=>CloseFramePair(pair,"Native Port receiver is unavailable.",true)));
    }
    private bool TryFramePortPost(Endpoint sender,JsonElement args)
    {
        var id=Text(args,"portId");if(!id.StartsWith("efp1:"+framePortInstance+":",StringComparison.Ordinal))return false;
        if(!frameRootPorts.TryGetValue(id,out var pair))throw new InvalidOperationException("Extension Port is closed.");
        if(pair.Root!=sender || sender.Role!="background" || !FramePairCached(pair))throw new UnauthorizedAccessException();
        throw new NotSupportedException("Native frame Ports require reserved input.");
    }
    private void ValidateReservationToken(string token)
    {
        var prefix="efr1:"+framePortInstance+":";
        if(!token.StartsWith(prefix,StringComparison.Ordinal) || token.Length>96)throw new ArgumentException("Invalid Port reservation token.");
        var text=token[prefix.Length..];if(!ulong.TryParse(text,NumberStyles.None,CultureInfo.InvariantCulture,out var number) || number==0 || number.ToString(CultureInfo.InvariantCulture)!=text)throw new ArgumentException("Invalid Port reservation token.");
    }
    private FramePortPair ReservedFramePair(Endpoint sender,JsonElement args)
    {
        var id=Text(args,"portId");if(!id.StartsWith("efp1:"+framePortInstance+":",StringComparison.Ordinal) || !frameRootPorts.TryGetValue(id,out var pair) || pair.Root!=sender || sender.Role!="background" || !FramePairCached(pair))throw new UnauthorizedAccessException("Extension Port is not this endpoint's current peer.");return pair;
    }
    private object ReserveFramePortPost(Endpoint sender,JsonElement args)
    {
        Keys(args,"portId");var pair=ReservedFramePair(sender,args);
        // Cancelled interior tickets still occupy a physical FIFO position
        // until preceding held work is resolved. Bound those slots too, even
        // though their byte/message quota was correctly returned on cancel.
        if(nextFrameReservation==ulong.MaxValue || framePortReservations.Values.Count(value=>value.Pair.Owner?.Id==pair.Owner!.Id)>=256 || framePortReservations.Count>=1024 || pair.Messages>=64 || pair.ToRoot.Count+pair.ToFrame.Count>=64 || pair.Bytes+65536>1024*1024)throw new InvalidOperationException("Extension Port reservation quota is full.");
        var key=pair.Peer?.Key??pair.Target?.Key??throw new InvalidOperationException("Native target is absent.");
        var charge=pair.Peer==null?framePortBudget.Pending(key,65536,pair.Owner!.Id):framePortBudget.Enqueue(key,65536);
        if(charge==null)throw new InvalidOperationException("Extension Port reservation quota is full.");
        var token="efr1:"+framePortInstance+":"+(++nextFrameReservation).ToString(CultureInfo.InvariantCulture);
        var post=new FramePortPost(default,65536,charge,false){Reservation=token};
        framePortReservations.Add(token,(pair,post,RootPortStamp.From(sender)));pair.ToFrame.Enqueue(post);pair.Messages++;pair.Bytes+=65536;Schedule();return new{token};
    }
    private void CommitFramePortPost(Endpoint sender,JsonElement args)
    {
        Keys(args,"portId","token","message");var pair=ReservedFramePair(sender,args);var token=Text(args,"token");ValidateReservationToken(token);
        if(!framePortReservations.TryGetValue(token,out var reservation) || !ReferenceEquals(reservation.Pair,pair) || !reservation.Root.Matches(sender) || reservation.Post.Ready || reservation.Post.Finished)throw new UnauthorizedAccessException("Extension Port reservation is unavailable.");
        var post=reservation.Post;
        if(Stopwatch.GetTimestamp()>=post.Expires){CancelFrameReservation(token,reservation);throw new InvalidOperationException("Extension Port reservation expired.");}
        var message=Value(args,"message");var json=ExtensionFrameMessageEventProtocol.JSON(message);var bytes=Encoding.UTF8.GetByteCount(json);
        // Conversion is managed JSON only. Its original worst-case charge and
        // queue ordinal already existed before root guest serialization began.
        var clone=message.Clone();post.Charge!.Dispose();post.Charge=null;
        var key=pair.Peer?.Key??pair.Target?.Key??throw new InvalidOperationException("Native target is absent.");
        var charge=pair.Peer==null?framePortBudget.Pending(key,bytes,pair.Owner!.Id):framePortBudget.Enqueue(key,bytes);
        if(charge==null){CancelFrameReservation(token,reservation);throw new InvalidOperationException("Extension Port input quota is unavailable.");}
        post.Charge=charge;pair.Bytes-=post.Bytes-bytes;post.Bytes=bytes;post.Message=clone;post.Ready=true;post.Reservation=null;framePortReservations.Remove(token);
        QueueFrameWork(()=>PumpFramePort(pair),()=>CloseFramePair(pair,"Extension Port is unavailable.",true));Schedule();
    }
    private void CancelFramePortPost(Endpoint sender,JsonElement args)
    {
        Keys(args,"portId","token");var pair=ReservedFramePair(sender,args);var token=Text(args,"token");ValidateReservationToken(token);
        if(!framePortReservations.TryGetValue(token,out var reservation))return;
        if(!ReferenceEquals(reservation.Pair,pair) || !reservation.Root.Matches(sender))throw new UnauthorizedAccessException("Extension Port reservation is not this endpoint's.");
        if(reservation.Post.Ready || reservation.Post.Finished)return;CancelFrameReservation(token,reservation);
    }
    private void CancelFrameReservation(string token,(FramePortPair Pair,FramePortPost Post,RootPortStamp Root) reservation)
    {
        if(reservation.Post.Ready || reservation.Post.Finished)return;
        framePortReservations.Remove(token);reservation.Post.Reservation=null;FinishFramePortPost(reservation.Pair,reservation.Post,ExtensionFramePortReply.Failed("Extension Port input was not committed."));
        QueueFrameWork(()=>PumpFramePort(reservation.Pair),()=>CloseFramePair(reservation.Pair,"Extension Port is unavailable.",true));Schedule();
    }
    private bool TryFramePortDisconnect(Endpoint sender,JsonElement args)
    {
        var id=Text(args,"portId");if(!id.StartsWith("efp1:"+framePortInstance+":",StringComparison.Ordinal))return false;
        if(frameRootPorts.TryGetValue(id,out var pair)){
            if(pair.Root!=sender || sender.Role!="background" || !FramePairCached(pair))throw new UnauthorizedAccessException();
            CloseFramePair(pair,null,true,false);
        }return true;
    }
    private void RemoveFramePortEndpoint(Endpoint endpoint)
    {
        foreach(var pair in frameRootPorts.Values.Where(value=>value.Root==endpoint).ToArray())CloseFramePair(pair,"Extension root endpoint closed.",true,false);
        foreach(var token in framePortReceipts.Where(pair=>pair.Value.Root.Matches(endpoint)).Select(pair=>pair.Key).ToArray()){
            var receipt=framePortReceipts[token];framePortReceipts.Remove(token);var completion=receipt.Completion;receipt.Completion=null;completion?.TrySetResult(ExtensionFramePortReply.Failed("Extension root endpoint closed."));
        }
    }
    private long FramePortDeadline()=>Math.Min(frameRootPorts.Values.Where(value=>!value.Opened).Select(value=>value.Expires).DefaultIfEmpty(long.MaxValue).Min(),
        Math.Min(framePortReceipts.Values.Where(value=>value.Completion!=null).Select(value=>value.Expires).DefaultIfEmpty(long.MaxValue).Min(),
            frameRootPorts.Values.SelectMany(value=>value.ToRoot.Concat(value.ToFrame).Concat(new[]{value.ActiveRoot,value.ActiveFrame}.OfType<FramePortPost>())).Where(value=>!value.Finished).Select(value=>value.Expires).DefaultIfEmpty(long.MaxValue).Min()));
    private void ExpireFramePorts(long now)
    {
        foreach(var pair in framePortReservations.Where(value=>value.Value.Post.Expires<=now).ToArray())CancelFrameReservation(pair.Key,pair.Value);
        foreach(var token in framePortReceipts.Where(value=>value.Value.Expires<=now).Select(value=>value.Key).ToArray()){
            if(!framePortReceipts.Remove(token,out var receipt))continue;
            var completion=receipt.Completion;receipt.Completion=null;completion?.TrySetResult(ExtensionFramePortReply.Failed("Extension Port ACK timed out."));
            if(frameRootPorts.TryGetValue(receipt.Port,out var pair))CloseFramePair(pair,"Extension Port ACK timed out.",true);
        }
        foreach(var pair in frameRootPorts.Values.Where(value=>!value.Opened && value.Expires<=now || value.ToRoot.Concat(value.ToFrame).Concat(new[]{value.ActiveRoot,value.ActiveFrame}.OfType<FramePortPost>()).Any(post=>!post.Finished && post.Expires<=now)).ToArray())CloseFramePair(pair,"Extension Port delivery timed out.",true);
    }
    private void InvalidateFramePorts()
    {dispatcher.TryEnqueue(()=>{foreach(var pair in frameRootPorts.Values.Where(value=>value.Revision!=Volatile.Read(ref frameMessageRevision)).ToArray())CloseFramePair(pair,"Extension owner changed.",true);});}
    private void DisposeFramePorts()
    {
        foreach(var pair in frameRootPorts.Values.ToArray())CloseFramePair(pair,"Extension runtime closed.",true);
        // Called before the actual root endpoints/native context are retired.
        // Scalar ACK tombstones clear only through those endpoint hooks below.
    }
}
