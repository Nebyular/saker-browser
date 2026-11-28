using System.Diagnostics;
using System.Text.Json;
using System.Threading.Channels;

namespace SakerBrowser.Extensions;

internal sealed partial class ExtensionRuntimeCoordinator
{
    private sealed class NativeMessagingConnection(Endpoint sender,InstalledExtension owner,string application,string id,long revision,bool oneShot,byte[]? firstMessage,object provenance)
    {
        internal readonly Endpoint Sender=sender;
        internal readonly InstalledExtension Owner=owner;
        internal readonly object Provenance=provenance;
        internal readonly string Application=application,Id=id;
        internal readonly long Revision=revision;
        internal readonly bool OneShot=oneShot;
        internal readonly byte[]? FirstMessage=firstMessage;
        internal readonly CancellationTokenSource Cancellation=new();
        internal readonly Channel<byte[]> Outgoing=Channel.CreateBounded<byte[]>(new BoundedChannelOptions(64){SingleReader=true,SingleWriter=true,FullMode=BoundedChannelFullMode.Wait});
        internal int QueuedBytes;
        // Delivery state is dispatcher-owned. The worker waits for an actual
        // native JS delivery acknowledgment before reading another host frame.
        internal string? DeliveryId;
        internal TaskCompletionSource<bool>? Delivery;
        internal bool DisconnectedByExtension;
    }
    // A real delivered message may be acknowledged after the transport exits.
    // This finite witness is cleanup-only: no process, message, credentials or
    // continuation survives here. It cannot post, reconnect or revive a host.
    private sealed class NativeDeliveryReceipt(NativeMessagingConnection connection,string deliveryId)
    {
        internal readonly Endpoint Sender=connection.Sender;
        internal readonly InstalledExtension Owner=connection.Owner;
        internal readonly object Provenance=connection.Provenance;
        internal readonly long Revision=connection.Revision;
        internal readonly string PortId=connection.Id,DeliveryId=deliveryId;
        internal readonly long Expires=Stopwatch.GetTimestamp()+10*Stopwatch.Frequency;
        internal readonly CancellationTokenSource Lifetime=new();
    }
    private readonly Dictionary<(string Port,string Delivery),NativeDeliveryReceipt> nativeDeliveryReceipts=[];
    private readonly Dictionary<string,NativeMessagingConnection> nativeMessagingConnections=[];
    private long nativeMessagingRevision;
    private static readonly JsonElement NativeMessagingPermission=JsonSerializer.SerializeToElement(new{permissions=new[]{"nativeMessaging"}});

    // Called only after Authorize established the exact native sender. Content
    // scripts must message their background; they cannot launch native hosts.
    private object? DispatchNativeMessaging(Endpoint sender,string method,JsonElement args)
    {
        if(sender.Role is not ("background" or "popup" or "options"))throw new UnauthorizedAccessException("Native messaging requires an extension page.");
        var owner=EnabledExtension(sender.Id);
        if(!manager.ContainsPermissions(owner,NativeMessagingPermission))throw new UnauthorizedAccessException("The nativeMessaging permission is not granted.");
        if(method is "nativeMessaging.send" or "nativeMessaging.connect"){
            var oneShot=method=="nativeMessaging.send";if(oneShot)Keys(args,"application","message");else Keys(args,"application");
            var application=Text(args,"application");
            if(!ExtensionNativeMessagingTransport.ValidApplication(application))throw new ArgumentException("Invalid native application name.");
            var provenance=manager.CaptureNativeMessagingProvenance(owner);
            if(owner.SourceId.Length==0)throw new ExtensionNativeProvenanceDeniedException();
            if(nativeMessagingConnections.Count>=16 || nativeMessagingConnections.Values.Count(value=>value.Owner.Id==sender.Id)>=4)throw new InvalidOperationException("Too many native messaging connections.");
            var payload=oneShot?ExtensionNativeMessagingTransport.Encode(Value(args,"message")):null;
            var id=Token();var connection=new NativeMessagingConnection(sender,owner,application,id,Volatile.Read(ref nativeMessagingRevision),oneShot,payload,provenance);
            nativeMessagingConnections.Add(id,connection);
            if(oneShot)connection.Cancellation.CancelAfter(ExtensionNativeMessagingTransport.SingleMessageDeadline);
            // Start only after this synchronous request returns its token. All
            // registry/file/process/pipe work then stays off the dispatcher.
            // This bookkeeping must still drain if a native creation lease is
            // retired before the queued turn. The connection performs its own
            // exact generation/permission checks before starting any process.
            if(!dispatcher.TryEnqueue(()=>{if(NativeMessagingCurrent(connection))_ = Task.Run(()=>RunNativeMessaging(connection));else FinishNativeMessaging(connection,null,"The native connection was retired.");})){
                nativeMessagingConnections.Remove(id);connection.Cancellation.Dispose();throw new InvalidOperationException("The browser dispatcher is unavailable.");
            }
            return oneShot?new{pendingId=id}:(object)new{portId=id};
        }
        if(method is not ("nativeMessaging.postMessage" or "nativeMessaging.disconnect" or "nativeMessaging.ack"))throw new NotSupportedException("Unknown native messaging operation.");
        if(method=="nativeMessaging.postMessage")Keys(args,"portId","message");else if(method=="nativeMessaging.ack")Keys(args,"portId","deliveryId");else Keys(args,"portId");
        var portId=Text(args,"portId");
        if(method=="nativeMessaging.ack"){AcknowledgeNativeDelivery(sender,portId,Text(args,"deliveryId"));return null;}
        if(!nativeMessagingConnections.TryGetValue(portId,out var port) || port.OneShot || port.Sender!=sender || !NativeMessagingCurrent(port))throw new UnauthorizedAccessException("The native messaging port is not available.");
        if(method=="nativeMessaging.disconnect"){
            port.DisconnectedByExtension=true;port.Cancellation.Cancel();port.Outgoing.Writer.TryComplete();port.Delivery?.TrySetCanceled();return null;
        }
        var bytes=ExtensionNativeMessagingTransport.Encode(Value(args,"message"));
        // Include the currently writing frame in the byte allowance. A host
        // which stops reading cannot accumulate unbounded extension writes.
        if(Volatile.Read(ref port.QueuedBytes)+bytes.Length>4*1024*1024)throw new InvalidOperationException("The native messaging write buffer is full.");
        Interlocked.Add(ref port.QueuedBytes,bytes.Length);
        if(!port.Outgoing.Writer.TryWrite(bytes)){Interlocked.Add(ref port.QueuedBytes,-bytes.Length);throw new InvalidOperationException("The native messaging write buffer is full.");}
        return null;
    }

    private NativeDeliveryReceipt ReserveNativeDelivery(NativeMessagingConnection connection,string deliveryId)
    {
        if(nativeDeliveryReceipts.Count>=128 || nativeDeliveryReceipts.Values.Count(value=>value.Owner.Id==connection.Owner.Id)>=16)throw new InvalidOperationException("Too many unacknowledged native deliveries.");
        var receipt=new NativeDeliveryReceipt(connection,deliveryId);
        nativeDeliveryReceipts.Add((receipt.PortId,receipt.DeliveryId),receipt);
        _=ExpireNativeDelivery(receipt);return receipt;
    }
    private void RetireNativeDelivery(NativeDeliveryReceipt receipt)
    {
        var key=(receipt.PortId,receipt.DeliveryId);
        if(!nativeDeliveryReceipts.TryGetValue(key,out var actual) || !ReferenceEquals(actual,receipt))return;
        nativeDeliveryReceipts.Remove(key);receipt.Lifetime.Cancel();receipt.Lifetime.Dispose();
    }
    private async Task ExpireNativeDelivery(NativeDeliveryReceipt receipt)
    {
        try{await Task.Delay(TimeSpan.FromSeconds(10),receipt.Lifetime.Token).ConfigureAwait(false);}
        catch(OperationCanceledException){return;}
        // Bookkeeping only, outside bundle IPC. No native/owner action or
        // background keepalive is caused by a receipt's expiration.
        dispatcher.TryEnqueue(()=>RetireNativeDelivery(receipt));
    }
    private bool NativeDeliveryCurrent(NativeDeliveryReceipt receipt,Endpoint sender)
    {
        if(disposed || receipt.Sender!=sender || receipt.Revision!=Volatile.Read(ref nativeMessagingRevision)
            || !bridge.IsCurrentNativeIdentity(sender.NativeCreation)
            || !endpoints.TryGetValue(sender.DocumentId,out var current) || current!=sender
            || !manager.Installed.Any(value=>ReferenceEquals(value,receipt.Owner) && value.Enabled && value.Unsupported.Length==0))return false;
        try{return manager.ContainsPermissions(receipt.Owner,NativeMessagingPermission) && manager.NativeMessagingProvenanceCurrent(receipt.Owner,receipt.Provenance);}catch(UnauthorizedAccessException){return false;}
    }
    private void AcknowledgeNativeDelivery(Endpoint sender,string portId,string deliveryId)
    {
        if(!nativeDeliveryReceipts.TryGetValue((portId,deliveryId),out var receipt) || !NativeDeliveryCurrent(receipt,sender))throw new UnauthorizedAccessException("The native message delivery is not current.");
        if(Stopwatch.GetTimestamp()>=receipt.Expires){RetireNativeDelivery(receipt);throw new UnauthorizedAccessException("The native message delivery expired.");}
        // Consume exactly once. A terminal transport only releases this witness;
        // it receives no continuation, writes, messages or new authority.
        RetireNativeDelivery(receipt);
        if(nativeMessagingConnections.TryGetValue(portId,out var port) && !port.OneShot && port.Sender==sender && NativeMessagingCurrent(port)
            && port.DeliveryId==deliveryId && port.Delivery is {} completion){
            port.DeliveryId=null;port.Delivery=null;completion.TrySetResult(true);
        }
    }

    private bool NativeMessagingCurrent(NativeMessagingConnection connection,bool allowCancelled=false)
    {
        if(disposed || connection.Revision!=Volatile.Read(ref nativeMessagingRevision) || !allowCancelled && connection.Cancellation.IsCancellationRequested
            || !nativeMessagingConnections.TryGetValue(connection.Id,out var current) || !ReferenceEquals(current,connection)
            || !bridge.IsCurrentNativeIdentity(connection.Sender.NativeCreation)
            || !endpoints.TryGetValue(connection.Sender.DocumentId,out var sender) || sender!=connection.Sender
            || !manager.Installed.Any(value=>ReferenceEquals(value,connection.Owner) && value.Enabled && value.Unsupported.Length==0))return false;
        try{return manager.ContainsPermissions(connection.Owner,NativeMessagingPermission) && manager.NativeMessagingProvenanceCurrent(connection.Owner,connection.Provenance);}catch(UnauthorizedAccessException){return false;}
    }

    private async Task AuthorizeNativeMessagingStart(NativeMessagingConnection connection,CancellationToken token)
    {
        var completion=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        if(!dispatcher.TryEnqueue(()=>{
            try{if(NativeMessagingCurrent(connection))completion.TrySetResult(true);else completion.TrySetException(new UnauthorizedAccessException("The native messaging owner was retired."));}
            catch(Exception error){completion.TrySetException(error);}
        }))throw new OperationCanceledException("The browser dispatcher is unavailable.");
        await completion.Task.WaitAsync(TimeSpan.FromSeconds(3),token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if(connection.Revision!=Volatile.Read(ref nativeMessagingRevision))throw new OperationCanceledException("The extension configuration changed.");
    }

    private async Task RunNativeMessaging(NativeMessagingConnection connection)
    {
        JsonElement? response=null;string? error=null;
        try{
            // Recheck the sealed receipt/archive on the worker, then hold read
            // leases until this connection ends. Extracted bytes are checked by
            // every package read. The transport still asks
            // UI for current native owner/permission authority before launch.
            using var provenance=await manager.AcquireNativeMessagingProvenance(connection.Owner,connection.Provenance,connection.Cancellation.Token).ConfigureAwait(false);
            using var transport=await ExtensionNativeMessagingTransport.StartAsync(connection.Application,connection.Owner.SourceId,ct=>AuthorizeNativeMessagingStart(connection,ct),connection.Cancellation.Token).ConfigureAwait(false);
            // Windows anonymous pipes may finish cancellation only after the
            // peer closes. Always retire our owned host on cancellation too;
            // callbacks only queue cleanup and never wait on the UI thread.
            using var cancellation=connection.Cancellation.Token.Register(()=>ThreadPool.QueueUserWorkItem(_=>transport.Dispose()));
            if(connection.OneShot){
                var firstReply=transport.ReadAsync(connection.Cancellation.Token);
                try{
                    await transport.WriteAsync(connection.FirstMessage!,connection.Cancellation.Token).ConfigureAwait(false);
                    // Only the first native reply belongs to sendNativeMessage.
                    // The owned process closes immediately after that reply.
                    response=await firstReply.ConfigureAwait(false);
                }
                catch{
                    transport.Dispose();try{await firstReply.ConfigureAwait(false);}catch{}throw;
                }
            }
            else{
                var reading=ReadNativePort(connection,transport);var writing=WriteNativePort(connection,transport);
                await Task.WhenAny(reading,writing).ConfigureAwait(false);
                connection.Cancellation.Cancel();connection.Outgoing.Writer.TryComplete();
                transport.Dispose();
                // Observe both tasks; no failed pipe task escapes as an
                // unobserved exception or survives the process owner.
                try{await reading.ConfigureAwait(false);}catch(Exception failure){error=NativeMessagingError(failure,connection.OneShot);}
                try{await writing.ConfigureAwait(false);}catch(Exception failure){error??=NativeMessagingError(failure,connection.OneShot);}
            }
        }
        catch(Exception failure){error=NativeMessagingError(failure,connection.OneShot);}
        finally{
            connection.Outgoing.Writer.TryComplete();while(connection.Outgoing.Reader.TryRead(out var queued))Interlocked.Add(ref connection.QueuedBytes,-queued.Length);
            var capturedResponse=response;var capturedError=error;
            if(!dispatcher.TryEnqueue(()=>FinishNativeMessaging(connection,capturedResponse,capturedError)))connection.Cancellation.Dispose();
        }
    }

    private async Task WriteNativePort(NativeMessagingConnection connection,ExtensionNativeMessagingTransport transport)
    {
        await foreach(var message in connection.Outgoing.Reader.ReadAllAsync(connection.Cancellation.Token).ConfigureAwait(false)){
            try{
                using var deadline=CancellationTokenSource.CreateLinkedTokenSource(connection.Cancellation.Token);deadline.CancelAfter(TimeSpan.FromSeconds(10));
                using var stalledWrite=deadline.Token.Register(()=>ThreadPool.QueueUserWorkItem(_=>transport.Dispose()));
                await transport.WriteAsync(message,deadline.Token).ConfigureAwait(false);
            }
            finally{Interlocked.Add(ref connection.QueuedBytes,-message.Length);}
        }
    }

    private async Task ReadNativePort(NativeMessagingConnection connection,ExtensionNativeMessagingTransport transport)
    {
        for(;;){
            var message=await transport.ReadAsync(connection.Cancellation.Token).ConfigureAwait(false);
            var completion=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);var deliveryId=Token();
            if(!dispatcher.TryEnqueue(()=>{
                try{
                    if(!NativeMessagingCurrent(connection)){completion.TrySetCanceled();return;}
                    // Reserve the exact cleanup witness before guest delivery
                    // can reenter, disconnect, or race a terminal host failure.
                    _=ReserveNativeDelivery(connection,deliveryId);
                    connection.DeliveryId=deliveryId;connection.Delivery=completion;
                    bridge.SendEvent(new{target=connection.Sender.Target,type="native.port.message",portId=connection.Id,deliveryId,message,nativeAuthorityKey=connection.Sender.NativeCreation!.AuthorityKey});
                    Touch(connection.Sender.Id);
                }
                catch(Exception failure){completion.TrySetException(failure);}
            }))throw new OperationCanceledException("The browser dispatcher is unavailable.");
            await completion.Task.WaitAsync(TimeSpan.FromSeconds(10),connection.Cancellation.Token).ConfigureAwait(false);
        }
    }

    private static string NativeMessagingError(Exception error,bool oneShot)=>error switch{
        ExtensionNativeProvenanceDeniedException=>ExtensionPackageProvenance.DeniedDescription,
        NativeMessagingException known=>known.Message,
        OperationCanceledException or TimeoutException=>oneShot?"The native application did not reply within 30 seconds or the connection was cancelled.":"The native messaging port closed or exceeded its delivery deadline.",
        UnauthorizedAccessException=>"Native messaging access was revoked.",
        _=>"The native application disconnected or its messaging protocol failed."
    };

    // Dispatcher-only terminal publication. A result can only reach the exact
    // original native Document/package; it never wakes a replacement page.
    private void FinishNativeMessaging(NativeMessagingConnection connection,JsonElement? response,string? error)
    {
        var current=NativeMessagingCurrent(connection,allowCancelled:true);
        if(!nativeMessagingConnections.Remove(connection.Id)){connection.Cancellation.Dispose();return;}
        connection.Delivery?.TrySetCanceled();connection.Delivery=null;connection.DeliveryId=null;
        // Already delivered receipts survive transport retirement until their
        // exact current sender ACKs or the original finite deadline expires.
        if(current){
            if(connection.OneShot)bridge.SendEvent(new{target=connection.Sender.Target,type="native.message.result",requestId=connection.Id,response,error,nativeAuthorityKey=connection.Sender.NativeCreation!.AuthorityKey});
            else if(!connection.DisconnectedByExtension)bridge.SendEvent(new{target=connection.Sender.Target,type="native.port.disconnect",portId=connection.Id,error,nativeAuthorityKey=connection.Sender.NativeCreation!.AuthorityKey});
            Touch(connection.Sender.Id,parentApi:connection.OneShot || connection.DisconnectedByExtension);
        }
        connection.Cancellation.Dispose();if(!disposed)Schedule();
    }

    private bool NativeMessagingKeepsAlive(string id)=>nativeMessagingConnections.Values.Any(value=>value.Sender.Id==id);
    private void RemoveNativeMessagingEndpoint(Endpoint endpoint)
    {
        foreach(var receipt in nativeDeliveryReceipts.Values.Where(value=>value.Sender==endpoint).ToArray())RetireNativeDelivery(receipt);
        foreach(var connection in nativeMessagingConnections.Values.Where(value=>value.Sender==endpoint)){
            connection.Cancellation.Cancel();connection.Outgoing.Writer.TryComplete();connection.Delivery?.TrySetCanceled();
        }
    }
    private void InvalidateNativeMessaging()
    {
        Interlocked.Increment(ref nativeMessagingRevision);
        dispatcher.TryEnqueue(()=>{foreach(var receipt in nativeDeliveryReceipts.Values.ToArray())RetireNativeDelivery(receipt);foreach(var connection in nativeMessagingConnections.Values){connection.Cancellation.Cancel();connection.Outgoing.Writer.TryComplete();connection.Delivery?.TrySetCanceled();}});
    }
    private void DisposeNativeMessaging()
    {
        Interlocked.Increment(ref nativeMessagingRevision);
        foreach(var receipt in nativeDeliveryReceipts.Values.ToArray())RetireNativeDelivery(receipt);
        foreach(var connection in nativeMessagingConnections.Values){connection.Cancellation.Cancel();connection.Outgoing.Writer.TryComplete();connection.Delivery?.TrySetCanceled();}
    }
}
