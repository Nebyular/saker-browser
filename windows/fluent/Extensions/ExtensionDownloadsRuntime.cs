using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;

namespace SakerBrowser.Extensions;

internal sealed partial class ExtensionRuntimeCoordinator
{
    // At most one acknowledged decoded chunk per transfer. These quotas bound
    // host buffers separately from the per-file byte and lifetime limits.
    private const int DownloadGlobalTransfers=4,DownloadOwnerTransfers=2,DownloadInFlightBytes=4*ExtensionBlobDownloadFile.ChunkBytes;
    private sealed class BlobDownload(Endpoint sender,InstalledExtension owner,NativeCreationLease creation,long revision,long expected,string filename)
    {
        internal readonly string Grant=Token();internal readonly Endpoint Sender=sender;internal readonly InstalledExtension Owner=owner;
        internal readonly NativeCreationLease Creation=creation;internal readonly long Revision=revision,Expected=expected;internal readonly string Filename=filename;
        internal readonly CancellationTokenSource Cancellation=new(TimeSpan.FromMinutes(2));
        internal BrowserDownload Item=null!;internal ExtensionBlobDownloadFile? File;internal string? Pending;
        internal DownloadQueuedWork? Queued;
        internal bool Busy,Aborting,Terminal,Armed;internal string InterruptReason="FILE_FAILED";internal long Bytes;internal CancellationTokenRegistration Timeout;
    }
    // Exactly one queue path may take ownership of a work item's buffer. A
    // native lease rejection, enqueue failure or disposed coordinator all use
    // the same once-only rejection path before IO has started.
    private sealed class DownloadQueuedWork(byte[]? bytes)
    {
        internal readonly byte[]? Bytes=bytes;
        private int claimed;
        internal bool TryClaim()=>Interlocked.Exchange(ref claimed,1)==0;
    }
    private sealed class DownloadNotice(BlobDownload transfer,object delta)
    {
        internal readonly InstalledExtension Owner=transfer.Owner;internal readonly NativeCreationLease Creation=transfer.Creation;internal readonly long Id=transfer.Item.Id;
        internal readonly string Grant=transfer.Grant;internal readonly Endpoint Source=transfer.Sender;internal bool Armed=transfer.Armed;
        internal readonly object Delta=delta;internal readonly long Created=Stopwatch.GetTimestamp();internal readonly HashSet<string> Delivered=[];
    }
    private sealed class DownloadObserver(InstalledExtension owner,NativeCreationLease creation)
    {
        internal readonly InstalledExtension Owner=owner;internal readonly NativeCreationLease Creation=creation;internal readonly HashSet<Endpoint> Listeners=[];
        internal readonly List<DownloadNotice> Terminal=[];internal bool BackgroundInterest,Queued,Draining;
    }
    private readonly Dictionary<string,BlobDownload> blobDownloads=[];
    private readonly Dictionary<string,DownloadObserver> downloadObservers=[];
    private int downloadInFlightBytes;private long downloadRevision;private bool downloadsReconcileQueued;
    private bool DownloadOwnerCurrent(InstalledExtension owner)=>!disposed && host.SupportsExtensionBlobDownloads && manager.HasPermission(owner,"downloads")
        && manager.Installed.Any(value=>ReferenceEquals(value,owner) && value.Enabled && value.Unsupported.Length==0);
    private bool DownloadSenderCurrent(Endpoint sender,InstalledExtension owner)=>DownloadOwnerCurrent(owner) && (sender.Role is "background" or "popup" or "options")
        && sender.NativeCreation is {Role:1} native && bridge.IsCurrentNativeIdentity(native) && endpoints.TryGetValue(sender.DocumentId,out var current) && current==sender;
    private bool DownloadCurrent(BlobDownload transfer)=>!transfer.Terminal && !transfer.Aborting && !transfer.Cancellation.IsCancellationRequested
        && transfer.Revision==Volatile.Read(ref downloadRevision) && bridge.IsCurrentCreationLease(transfer.Creation) && DownloadSenderCurrent(transfer.Sender,transfer.Owner)
        && blobDownloads.TryGetValue(transfer.Grant,out var current) && ReferenceEquals(current,transfer);
    private DownloadObserver DownloadObserverFor(InstalledExtension owner)
    {
        if(downloadObservers.TryGetValue(owner.Id,out var old) && ReferenceEquals(old.Owner,owner) && bridge.IsCurrentCreationLease(old.Creation))return old;
        downloadObservers.Remove(owner.Id);if(downloadObservers.Count>=128)throw new InvalidOperationException("The download observer quota is full.");
        var observer=new DownloadObserver(owner,bridge.CaptureCreationLease()??throw new UnauthorizedAccessException());downloadObservers[owner.Id]=observer;return observer;
    }
    private bool DownloadObserverCurrent(DownloadObserver observer)=>DownloadOwnerCurrent(observer.Owner) && bridge.IsCurrentCreationLease(observer.Creation)
        && downloadObservers.TryGetValue(observer.Owner.Id,out var current) && ReferenceEquals(current,observer);
    private object? DispatchDownloads(Endpoint sender,string method,JsonElement args)
    {
        var owner=EnabledExtension(sender.Id);if(!DownloadSenderCurrent(sender,owner))throw new UnauthorizedAccessException("Downloads require a current private extension root and downloads permission.");
        if(method=="downloads.listen"){
            Keys(args,"enabled");var enabled=Boolean(args,"enabled")??throw new ArgumentException("Expected download listener state.");var observer=DownloadObserverFor(owner);
            if(enabled){if(observer.Listeners.Count>=128 && !observer.Listeners.Contains(sender))throw new InvalidOperationException("Too many download observers.");observer.Listeners.Add(sender);}else observer.Listeners.Remove(sender);
            if(sender.Role=="background")observer.BackgroundInterest=enabled;
            if(enabled)QueueDownloadNotices(observer);return null;
        }
        if(method=="downloads.arm"){
            Keys(args,"grant");var ticket=Text(args,"grant");
            if(blobDownloads.TryGetValue(ticket,out var active) && active.Sender==sender && ReferenceEquals(active.Owner,owner)){active.Armed=true;return null;}
            var observer=DownloadObserverFor(owner);var notice=observer.Terminal.SingleOrDefault(value=>value.Grant==ticket && value.Source==sender);
            if(notice==null)throw new UnauthorizedAccessException("The download delivery grant is not current.");notice.Armed=true;QueueDownloadNotices(observer);return null;
        }
        if(method=="downloads.begin"){
            Keys(args,"filename","expected");var filename=ExtensionBlobDownloadFile.ValidateFilename(Text(args,"filename"));
            if(!args.TryGetProperty("expected",out var size) || !size.TryGetInt64(out var expected) || expected is < -1 or > ExtensionBlobDownloadFile.MaximumBytes)throw new ArgumentException("Invalid Blob download length.");
            if(blobDownloads.Count>=DownloadGlobalTransfers || blobDownloads.Values.Count(value=>ReferenceEquals(value.Owner,owner))>=DownloadOwnerTransfers)throw new InvalidOperationException("The Blob download queue is full.");
            _=DownloadObserverFor(owner); // Reserve bounded terminal delivery before creating a file.
            var transfer=new BlobDownload(sender,owner,bridge.CaptureCreationLease()??throw new UnauthorizedAccessException(),Volatile.Read(ref downloadRevision),expected,filename);
            transfer.Pending=ReserveDownloadReply(sender,method);blobDownloads.Add(transfer.Grant,transfer);transfer.Busy=true;
            transfer.Timeout=transfer.Cancellation.Token.Register(()=>{
                if(!dispatcher.TryEnqueue(()=>RequestDownloadAbort(transfer,"NETWORK_TIMEOUT")))_ = transfer.File?.AbortAsync();
            });
            QueueBlobDownload(transfer,null,()=>StartBlobDownload(transfer));
            return new{pendingId=transfer.Pending};
        }
        if(method=="downloads.cancel"){
            Keys(args,"downloadId");if(!args.TryGetProperty("downloadId",out var item) || !item.TryGetInt64(out var id) || id<1)throw new ArgumentException("Invalid download ID.");
            var active=blobDownloads.Values.SingleOrDefault(value=>value.Item?.Id==id && ReferenceEquals(value.Owner,owner));if(active==null)throw new InvalidOperationException("This extension download is not active.");
            RequestDownloadAbort(active);return null;
        }
        Keys(args,method=="downloads.chunk"?["grant","offset","dataBase64"]:method=="downloads.finish"?["grant","total"]:["grant"]);
        var grant=Text(args,"grant");if(!blobDownloads.TryGetValue(grant,out var operation) || operation.Sender!=sender || !ReferenceEquals(operation.Owner,owner))throw new UnauthorizedAccessException("The download grant is not current.");
        if(method=="downloads.abort"){RequestDownloadAbort(operation);return null;}
        if(method is not ("downloads.chunk" or "downloads.finish") || !DownloadCurrent(operation) || operation.Busy || operation.File==null)throw new InvalidOperationException("The download is not ready for another operation.");
        byte[]? bytes=null;long amount;
        if(method=="downloads.chunk"){
            if(!args.TryGetProperty("offset",out var offset) || !offset.TryGetInt64(out amount) || amount!=operation.Bytes)throw new ArgumentException("The download offset differs.");
            if(!args.TryGetProperty("dataBase64",out var data) || data.ValueKind!=JsonValueKind.String || data.GetString() is not {Length:>0 and <=87384} text)throw new ArgumentException("Invalid download chunk.");
            bytes=Convert.FromBase64String(text);if(bytes.Length is <1 or >ExtensionBlobDownloadFile.ChunkBytes || Convert.ToBase64String(bytes)!=text
                || bytes.Length>ExtensionBlobDownloadFile.MaximumBytes-operation.Bytes || operation.Expected>=0 && bytes.Length>operation.Expected-operation.Bytes
                || downloadInFlightBytes+bytes.Length>DownloadInFlightBytes)throw new InvalidOperationException("The download chunk exceeds its quota.");
        }else if(!args.TryGetProperty("total",out var total) || !total.TryGetInt64(out amount) || amount!=operation.Bytes || operation.Expected>=0 && operation.Expected!=amount)throw new ArgumentException("The final Blob download length differs.");
        try{operation.Pending=ReserveDownloadReply(sender,method);}catch{if(bytes!=null)CryptographicOperations.ZeroMemory(bytes);throw;}
        if(bytes!=null)downloadInFlightBytes+=bytes.Length;operation.Busy=true;var buffer=bytes;
        QueueBlobDownload(operation,buffer,()=>WriteBlobDownload(operation,buffer,amount,method=="downloads.finish"));
        return new{pendingId=operation.Pending};
    }
    private void QueueBlobDownload(BlobDownload transfer,byte[]? bytes,Action action)
    {
        var work=new DownloadQueuedWork(bytes);transfer.Queued=work;
        bool Claim(){if(!work.TryClaim())return false;if(ReferenceEquals(transfer.Queued,work))transfer.Queued=null;return true;}
        void Reject(){if(Claim())FailQueuedDownload(transfer,work.Bytes);}
        // Bypass the coordinator's general wrapper, whose disposed guard skips
        // its action silently. The bridge still validates the captured native
        // creator lease, while downloads explicitly release reserved resources.
        if(!bridge.TryQueueCreationWork(()=>{if(disposed){Reject();return;}if(Claim())action();},Reject))Reject();
    }
    private string ReserveDownloadReply(Endpoint sender,string method)
    {RequirePendingSpace(sender);var token=Token();pending[token]=new(sender,Stopwatch.GetTimestamp()+IdleTicks){DiagnosticName=StartupDiagnosticOperation(method)};return token;}
    private async void StartBlobDownload(BlobDownload transfer)
    {
        ExtensionBlobDownloadFile? file=null;string? error=null;
        try{
            if(!DownloadCurrent(transfer))throw new OperationCanceledException();
            transfer.Item=host.AddExtensionDownload(transfer.Filename,transfer.Expected,()=>RequestDownloadAbort(transfer));
            file=await ExtensionBlobDownloadFile.CreateAsync(host.ExtensionDownloadDirectory,transfer.Filename,transfer.Cancellation.Token).ConfigureAwait(false);
        }catch{error="The Blob download destination could not be created.";}
        if(!dispatcher.TryEnqueue(()=>{
            transfer.File=file;transfer.Busy=false;
            if(error!=null || !DownloadCurrent(transfer)){AbortBlobDownload(transfer,error);return;}
            host.UpdateExtensionDownload(transfer.Item,file!.Path,0,"Downloading");FinishDownloadReply(transfer,new{id=transfer.Item.Id,grant=transfer.Grant});
        })){if(file!=null)await file.AbortAsync().ConfigureAwait(false);transfer.Cancellation.Dispose();}
    }
    private async void WriteBlobDownload(BlobDownload transfer,byte[]? bytes,long amount,bool finish)
    {
        string? error=null;var trusted=true;var length=bytes?.Length??0;
        try{
            if(!DownloadCurrent(transfer))throw new OperationCanceledException();
            await Task.Run(async()=>{
                if(transfer.Revision!=Volatile.Read(ref downloadRevision) || !manager.HasPermission(transfer.Owner,"downloads"))throw new OperationCanceledException();
                if(finish)trusted=await transfer.File!.FinishAsync(amount,transfer.Cancellation.Token).ConfigureAwait(false);
                else await transfer.File!.AppendAsync(bytes!,amount,transfer.Cancellation.Token).ConfigureAwait(false);
            }).ConfigureAwait(false);
        }catch{error="The Blob download was interrupted.";}
        finally{if(bytes!=null)CryptographicOperations.ZeroMemory(bytes);}
        if(!dispatcher.TryEnqueue(()=>{
            transfer.Busy=false;downloadInFlightBytes-=length;
            if(transfer.File?.Completed==true){FinishBlobDownload(transfer,true,trusted?"":"Saved, but the file couldn't be marked as downloaded from the internet.");return;}
            if(error!=null || !DownloadCurrent(transfer)){AbortBlobDownload(transfer,error);return;}
            transfer.Bytes=transfer.File!.Written;host.UpdateExtensionDownload(transfer.Item,transfer.File.Path,transfer.Bytes,"Downloading");FinishDownloadReply(transfer,new{offset=transfer.Bytes});
        })){if(transfer.File!=null)await transfer.File.AbortAsync().ConfigureAwait(false);transfer.Cancellation.Dispose();}
    }
    private void FinishDownloadReply(BlobDownload transfer,object? result,string? error=null)
    {var token=transfer.Pending;transfer.Pending=null;if(token!=null && !disposed && pending.ContainsKey(token))Reply(token,result,error);}
    private void FailQueuedDownload(BlobDownload transfer,byte[]? bytes)
    {if(bytes!=null){downloadInFlightBytes-=bytes.Length;CryptographicOperations.ZeroMemory(bytes);}transfer.Busy=false;RequestDownloadAbort(transfer);}
    private void RequestDownloadAbort(BlobDownload transfer,string reason="USER_CANCELED")
    {
        if(transfer.Terminal)return;
        if(!transfer.Aborting){transfer.Aborting=true;transfer.InterruptReason=reason;if(!transfer.Cancellation.IsCancellationRequested)transfer.Cancellation.Cancel();}
        // Dispose may mark an admitted queued operation Aborting while Busy.
        // Its later rejection clears Busy and must still drive this drain.
        if(!transfer.Busy)AbortBlobDownload(transfer,null);
    }
    private async void AbortBlobDownload(BlobDownload transfer,string? error)
    {
        if(transfer.Terminal || transfer.Busy)return;transfer.Busy=true;transfer.Aborting=true;if(!transfer.Cancellation.IsCancellationRequested)transfer.Cancellation.Cancel();
        var removed=transfer.File==null || await Task.Run(()=>transfer.File.AbortAsync()).ConfigureAwait(false);
        dispatcher.TryEnqueue(()=>{transfer.Busy=false;FinishBlobDownload(transfer,transfer.File?.Completed==true,error??(removed?"":"The owned partial file could not be removed."));});
    }
    private void FinishBlobDownload(BlobDownload transfer,bool complete,string error)
    {
        if(transfer.Terminal)return;transfer.Terminal=true;blobDownloads.Remove(transfer.Grant);transfer.Timeout.Dispose();transfer.Cancellation.Dispose();
        if(transfer.Item!=null)host.UpdateExtensionDownload(transfer.Item,transfer.File?.Path??"",transfer.File?.Written??0,complete?"Completed":transfer.InterruptReason=="USER_CANCELED"?"Cancelled":"Failed",error);
        FinishDownloadReply(transfer,complete?new{complete=true}:null,complete?null:"The Blob download was interrupted.");
        if(!disposed && transfer.Item!=null && DownloadOwnerCurrent(transfer.Owner) && bridge.IsCurrentCreationLease(transfer.Creation)){
            var observer=DownloadObserverFor(transfer.Owner);observer.Terminal.RemoveAll(value=>Stopwatch.GetElapsedTime(value.Created)>TimeSpan.FromMinutes(10));while(observer.Terminal.Count>=32)observer.Terminal.RemoveAt(0);
            object delta=complete?new{id=transfer.Item.Id,state=new{previous="in_progress",current="complete"}}:new{id=transfer.Item.Id,state=new{previous="in_progress",current="interrupted"},error=new{current=transfer.InterruptReason}};
            observer.Terminal.Add(new(transfer,delta));
            while(downloadObservers.Values.Sum(value=>value.Terminal.Count)>128){var oldest=downloadObservers.Values.Where(value=>value.Terminal.Count!=0).MinBy(value=>value.Terminal[0].Created)!;oldest.Terminal.RemoveAt(0);}
            QueueDownloadNotices(observer);
        }
        if(!disposed)Schedule();
    }
    private void QueueDownloadNotices(DownloadObserver observer)
    {
        if(observer.Queued || observer.Draining || !DownloadObserverCurrent(observer))return;observer.Queued=true;
        if(!TryQueueCreationWork(()=>{observer.Queued=false;DrainDownloadNotices(observer);},()=>observer.Queued=false))observer.Queued=false;
    }
    private async void DrainDownloadNotices(DownloadObserver observer)
    {
        if(observer.Draining || !DownloadObserverCurrent(observer))return;observer.Draining=true;
        try{
            if(observer.BackgroundInterest && observer.Owner.Background!=null)try{await EnsureBackground(observer.Owner.Id).Ready.Task.WaitAsync(TimeSpan.FromSeconds(15));}catch{/* A later real listener can consume the bounded terminal replay. */}
            if(!DownloadObserverCurrent(observer))return;
            observer.Terminal.RemoveAll(value=>Stopwatch.GetElapsedTime(value.Created)>TimeSpan.FromMinutes(10));
            foreach(var notice in observer.Terminal.ToArray())foreach(var listener in observer.Listeners.ToArray()){
                if(!DownloadObserverCurrent(observer))return;
                if(!DownloadSenderCurrent(listener,observer.Owner)){observer.Listeners.Remove(listener);continue;}
                // The caller arms delivery in a fresh JS task AFTER its ID
                // promise/callback handlers have registered their listeners.
                if(listener.DocumentId==notice.Source.DocumentId && !notice.Armed)continue;
                if(!notice.Delivered.Add(listener.DocumentId))continue;
                bridge.SendEvent(new{target=listener.Target,type="downloads.changed",delta=notice.Delta});Touch(listener.Id);
            }
        }finally{observer.Draining=false;if(!disposed){if(observer.Terminal.Any(notice=>observer.Listeners.Any(listener=>(listener.DocumentId!=notice.Source.DocumentId || notice.Armed) && !notice.Delivered.Contains(listener.DocumentId))))QueueDownloadNotices(observer);Schedule();}}
    }
    private bool HasDownloadWork(string id)=>blobDownloads.Values.Any(value=>value.Owner.Id==id) || downloadObservers.TryGetValue(id,out var observer) && (observer.Queued || observer.Draining);
    private void RemoveDownloadEndpoint(Endpoint endpoint)
    {if(downloadObservers.TryGetValue(endpoint.Id,out var observer))observer.Listeners.Remove(endpoint);foreach(var transfer in blobDownloads.Values.Where(value=>value.Sender==endpoint).ToArray())RequestDownloadAbort(transfer);}
    private void InvalidateDownloads()
    {
        Interlocked.Increment(ref downloadRevision);if(disposed || downloadsReconcileQueued)return;downloadsReconcileQueued=true;
        dispatcher.TryEnqueue(()=>{downloadsReconcileQueued=false;foreach(var transfer in blobDownloads.Values.ToArray())if(!DownloadCurrent(transfer))RequestDownloadAbort(transfer);foreach(var pair in downloadObservers.Where(value=>!DownloadObserverCurrent(value.Value)).ToArray())downloadObservers.Remove(pair.Key);});
    }
    // Only the extension that lost the permission is affected: another one's
    // permission change must not stop its downloads.
    private void DownloadPermissionChange(InstalledExtension owner,ExtensionPermissionSet changes,bool added)
    {
        if(disposed || added || !changes.Permissions.Contains("downloads",StringComparer.Ordinal))return;
        dispatcher.TryEnqueue(()=>{
            if(disposed)return;
            foreach(var transfer in blobDownloads.Values.Where(value=>ReferenceEquals(value.Owner,owner)).ToArray())if(!DownloadCurrent(transfer))RequestDownloadAbort(transfer);
            if(downloadObservers.TryGetValue(owner.Id,out var observer) && !DownloadObserverCurrent(observer))downloadObservers.Remove(owner.Id);
        });
    }
    private void DisposeDownloads()
    {Interlocked.Increment(ref downloadRevision);downloadObservers.Clear();foreach(var transfer in blobDownloads.Values.ToArray())RequestDownloadAbort(transfer);}
}
