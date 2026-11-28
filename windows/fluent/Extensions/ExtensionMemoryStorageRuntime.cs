using System.Diagnostics;
using System.Text.Json;

namespace SakerBrowser.Extensions;

internal sealed partial class ExtensionRuntimeCoordinator
{
    private sealed record SessionBucket(InstalledExtension Owner,ExtensionSessionStorage Storage);
    private readonly Dictionary<string,SessionBucket> sessionBuckets=new(StringComparer.Ordinal);
    private bool memoryStorageReconcileQueued;
    private bool CurrentMemoryStorageOwner(InstalledExtension owner)=>!disposed && manager.Installed.Any(value=>ReferenceEquals(value,owner) && value.Enabled && value.Unsupported.Length==0) && manager.HasPermission(owner,"storage");
    private void RequireMemoryStorageCaller(Endpoint sender,InstalledExtension owner)
    {
        if(sender.Role is not ("background" or "popup" or "options") || sender.NativeCreation?.Role!=1 || !bridge.IsCurrentNativeIdentity(sender.NativeCreation)
            || !CurrentMemoryStorageOwner(owner))throw new UnauthorizedAccessException("Session and managed storage require a current privileged extension page with storage permission.");
    }
    private object? DispatchMemoryStorage(Endpoint sender,string method,JsonElement args)
    {
        var owner=EnabledExtension(sender.Id);RequireMemoryStorageCaller(sender,owner);
        if(method.StartsWith("storage.managed.",StringComparison.Ordinal))return DispatchUnconfiguredManagedStorage(sender,method,args);
        if(!sessionBuckets.TryGetValue(owner.Id,out var bucket) || !ReferenceEquals(bucket.Owner,owner)){
            if(bucket!=null)bucket.Storage.Clear();sessionBuckets[owner.Id]=bucket=new(owner,new());
        }
        var result=bucket.Storage.Prepare(method,args);
        if(result.Notify){
            var bytes=System.Text.Encoding.UTF8.GetByteCount(result.Changes.GetRawText());
            if(storageEventCount>=256 || storageEvents.TryGetValue(owner.Id,out var queue) && queue.Count>=64 || storageEventBytes+bytes>32L*1024*1024)throw new InvalidOperationException("The session storage event queue is full; data was not changed.");
        }
        bucket.Storage.Commit(result);if(result.Notify)QueueStorageChange(owner,result.Changes,"session");return result.Result;
    }
    private object? DispatchUnconfiguredManagedStorage(Endpoint sender,string method,JsonElement args)
    {
        if(method=="storage.managed.getBytesInUse"){
            if(args.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))_=ExtensionSessionStorage.Keys(args);
            return 0;
        }
        if(method!="storage.managed.get")throw new NotSupportedException("Managed storage is read-only and no enterprise policy source is configured.");
        if(args.ValueKind is not (JsonValueKind.Object or JsonValueKind.Null or JsonValueKind.Undefined))_=ExtensionSessionStorage.Keys(args);
        if(pending.Count>=1024)throw new InvalidOperationException("Too many extension operations.");
        var token=Token();pending[token]=new(sender,Stopwatch.GetTimestamp()+IdleTicks){DiagnosticName="storage.managed.get"};
        if(!TryQueueCreationWork(()=>{if(!disposed && pending.ContainsKey(token))Reply(token,null,"Managed storage manifest not found",failure:PendingFailure.Unconfigured);},()=>{pending.Remove(token);})){pending.Remove(token);throw new InvalidOperationException("The managed storage query could not be queued.");}
        return new{pendingId=token};
    }
    private void ReconcileMemoryStorage()
    {
        foreach(var pair in sessionBuckets.Where(pair=>!CurrentMemoryStorageOwner(pair.Value.Owner)).ToArray()){pair.Value.Storage.Clear();sessionBuckets.Remove(pair.Key);}
    }
    private void InvalidateMemoryStorage()
    {
        if(disposed || memoryStorageReconcileQueued)return;memoryStorageReconcileQueued=true;
        dispatcher.TryEnqueue(()=>{memoryStorageReconcileQueued=false;if(!disposed)ReconcileMemoryStorage();});
    }
    private void DisposeMemoryStorage(){foreach(var bucket in sessionBuckets.Values)bucket.Storage.Clear();sessionBuckets.Clear();}
    private void SendSessionStorageChange(string id,JsonElement changes)
    {
        // A full10MiB clear/replace can exceed the ordinary2MiB page envelope.
        // Send one ordered, bounded transfer and reassemble exactly one event
        // inside each privileged world; content pages are excluded by host too.
        var text=changes.GetRawText();if(text.Length>24*1024*1024)throw new InvalidOperationException("Session storage change exceeds its bounded transfer.");
        const int chunkSize=65536;var count=Math.Max(1,(text.Length+chunkSize-1)/chunkSize);var transfer=Token();
        for(var index=0;index<count;index++)bridge.SendEvent(new{target=new{id},type="storage.sessionChangedChunk",area="session",transfer,index,count,text=text.Substring(index*chunkSize,Math.Min(chunkSize,text.Length-index*chunkSize))});
    }
}
