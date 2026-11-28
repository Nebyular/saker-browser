using System.Text.Json;

namespace SakerBrowser.Extensions;

internal sealed partial class ExtensionRuntimeCoordinator
{
    private sealed class BackgroundXhr(BackgroundFetch operation,long revision)
    {
        internal readonly BackgroundFetch Operation=operation;
        internal readonly long Revision=revision;
        internal int Sequence;
        internal TaskCompletionSource? Acknowledgement;
    }
    private readonly Dictionary<string,BackgroundXhr> backgroundXhrs=[];
    private object? DispatchBackgroundXhr(Endpoint sender,string method,JsonElement args)
    {
        if(sender.Role!="background" || sender.NativeCreation?.Role!=1)throw new UnauthorizedAccessException();
        if(method is "backgroundXhr.ack" or "backgroundXhr.abort"){
            Keys(args,"requestId","sequence");var id=Text(args,"requestId");
            if(!backgroundXhrs.TryGetValue(id,out var operation) || operation.Operation.Sender!=sender)return null;
            if(method=="backgroundXhr.abort")operation.Operation.Cancellation.Cancel();
            else if(Integer(args,"sequence",-1)==operation.Sequence)operation.Acknowledgement?.TrySetResult();
            return null;
        }
        if(method!="backgroundXhr.start")throw new NotSupportedException("Unknown background XHR operation.");
        Keys(args,"url","method","headers","bodyBase64");
        if(!backgrounds.TryGetValue(sender.Id,out var background) || background.Epoch!=sender.Epoch || background.Tab is not {Closed:false,RendererTerminated:false})throw new UnauthorizedAccessException();
        var package=EnabledExtension(sender.Id);var url=ExtensionBackgroundFetchTransport.ValidateUrl(Text(args,"url"));
        if(!ReferenceEquals(background.Package,package) || !manager.HasHostPermission(sender.Id,url.AbsoluteUri))throw new UnauthorizedAccessException("The extension has no host permission for this update.");
        var list=Value(args,"headers");List<string[]> headers=[];
        if(list.ValueKind!=JsonValueKind.Array || list.GetArrayLength()>64)throw new ArgumentException("Invalid XHR headers.");
        foreach(var pair in list.EnumerateArray()){
            if(pair.ValueKind!=JsonValueKind.Array || pair.GetArrayLength()!=2 || pair[0].ValueKind!=JsonValueKind.String || pair[1].ValueKind!=JsonValueKind.String)throw new ArgumentException("Invalid XHR header pair.");
            headers.Add([pair[0].GetString()!,pair[1].GetString()!]);
        }
        var bodyValue=Value(args,"bodyBase64");if(bodyValue.ValueKind is not (JsonValueKind.Null or JsonValueKind.String))throw new ArgumentException("Invalid XHR body.");
        var request=ExtensionBackgroundFetchTransport.PrepareRequest(Text(args,"method"),headers.ToArray(),bodyValue.ValueKind==JsonValueKind.String?bodyValue.GetString():null);
        if(backgroundFetches.Count>=32 || backgroundFetches.Values.Count(value=>value.Sender.Id==sender.Id)>=16)throw new InvalidOperationException("Background network queue is full.");
        var fetch=new BackgroundFetch(sender,package,Token(),background.FetchSlots);fetch.Cancellation.CancelAfter(TimeSpan.FromMinutes(2));
        backgroundFetches.Add(fetch.RequestId,fetch);var operationNew=new BackgroundXhr(fetch,Volatile.Read(ref fetchRevision));backgroundXhrs.Add(fetch.RequestId,operationNew);
        _=Task.Run(()=>RunBackgroundXhr(operationNew,url,request));return new {requestId=fetch.RequestId};
    }
    private async Task SendBackgroundXhrFrame(BackgroundXhr operation,string type,object? data,CancellationToken cancellation)
    {
        var sent=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? acknowledgement=null;
        if(!dispatcher.TryEnqueue(()=>{
            try{
                if(!FetchCurrent(operation.Operation,operation.Revision))throw new OperationCanceledException();
                operation.Sequence++;operation.Acknowledgement=new(TaskCreationOptions.RunContinuationsAsynchronously);acknowledgement=operation.Acknowledgement.Task;
                var sender=operation.Operation.Sender;
                bridge.SendEvent(new {target=sender.Target,type,requestId=operation.Operation.RequestId,sequence=operation.Sequence,data,nativeAuthorityKey=sender.NativeCreation!.AuthorityKey});
                sent.TrySetResult();
            }catch(Exception error){sent.TrySetException(error);}
        }))throw new OperationCanceledException();
        await sent.Task.WaitAsync(cancellation).ConfigureAwait(false);
        await acknowledgement!.WaitAsync(TimeSpan.FromSeconds(10),cancellation).ConfigureAwait(false);
    }
    private async Task RunBackgroundXhr(BackgroundXhr operation,Uri url,ExtensionBackgroundFetchTransport.Request request)
    {
        var fetch=operation.Operation;var token=fetch.Cancellation.Token;bool local=false,global=false;string? error=null;long received=0;int status=0;
        try{
            await fetch.ExtensionSlots.WaitAsync(token).ConfigureAwait(false);local=true;
            await backgroundFetchSlots.WaitAsync(token).ConfigureAwait(false);global=true;
            await fetchTransport.StreamAsync(url,request,(hop,ct)=>AuthorizeFetchHop(fetch,hop,operation.Revision,ct),
                (headers,ct)=>{status=headers.Status;return SendBackgroundXhrFrame(operation,"background.xhr.headers",headers,ct);},
                (bytes,count,ct)=>{received+=count;return SendBackgroundXhrFrame(operation,"background.xhr.data",new {bodyBase64=Convert.ToBase64String(bytes,0,count)},ct);},token,CreateBackgroundDnrHooks(fetch,operation.Revision),CreateBackgroundConnectPolicy(fetch,operation.Revision)).ConfigureAwait(false);
        }catch(OperationCanceledException){error="AbortError";}
        catch(UnauthorizedAccessException){error="Extension update access was revoked.";}
        catch(Exception){error="The anonymous extension HTTP request failed or exceeded its limits.";}
        finally{if(global)backgroundFetchSlots.Release();if(local)fetch.ExtensionSlots.Release();}
        Log.Write("Extension background XHR owner="+fetch.Sender.Id+" status="+status+" bytes="+received+" result="+(error??"complete"));
        if(!dispatcher.TryEnqueue(()=>{
            try{
                if(FetchCurrent(fetch,operation.Revision,allowCancelled:true)){
                    var sender=fetch.Sender;bridge.SendEvent(new {target=sender.Target,type="background.xhr.complete",requestId=fetch.RequestId,error,nativeAuthorityKey=sender.NativeCreation!.AuthorityKey});Touch(sender.Id,parentApi:true);
                }
            }finally{backgroundXhrs.Remove(fetch.RequestId);backgroundFetches.Remove(fetch.RequestId);fetch.Cancellation.Dispose();Schedule();}
        }))fetch.Cancellation.Dispose();
    }
}
