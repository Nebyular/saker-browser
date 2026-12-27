using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace SakerBrowser.Extensions;

internal sealed partial class ExtensionRuntimeCoordinator
{
    private sealed class BackgroundFetch(Endpoint sender,InstalledExtension package,string requestId,SemaphoreSlim extensionSlots)
    {
        internal readonly Endpoint Sender=sender;
        internal readonly InstalledExtension Package=package;
        internal readonly string RequestId=requestId;
        internal readonly SemaphoreSlim ExtensionSlots=extensionSlots;
        internal readonly CancellationTokenSource Cancellation=new();
    }
    private sealed record FetchProbe(BackgroundFetch Fetch,Uri Url,long Revision,TaskCompletionSource<bool> Completion);
    private readonly ExtensionBackgroundFetchTransport fetchTransport=new();
    private readonly SemaphoreSlim backgroundFetchSlots=new(4,4);
    private readonly Dictionary<string,BackgroundFetch> backgroundFetches=[];
    private readonly Dictionary<string,FetchProbe> fetchProbes=[];
    private long fetchRevision;
    private const int MaximumFetchEnvelopeBytes=2*1024*1024; // As SendBackgroundFetchEvent.
    private static readonly JsonSerializerOptions fetchJson=new(){Encoder=JavaScriptEncoder.UnsafeRelaxedJsonEscaping};
    private object? DispatchBackgroundFetch(Endpoint sender,string method,JsonElement args)
    {
        if(sender.Role!="background" || sender.NativeCreation?.Role!=1 || !backgrounds.TryGetValue(sender.Id,out var background)
            || background.Epoch!=sender.Epoch || background.Tab is not {Closed:false,RendererTerminated:false})throw new UnauthorizedAccessException();
        if(method=="backgroundFetch.abort") {
            Keys(args,"requestId");var id=Text(args,"requestId");
            if(backgroundFetches.TryGetValue(id,out var pendingFetch) && pendingFetch.Sender==sender)pendingFetch.Cancellation.Cancel();
            return null;
        }
        if(method!="backgroundFetch.start")throw new NotSupportedException("Unknown background fetch request.");
        Keys(args,"url","redirect","cache","method","headers","bodyBase64");var uri=ExtensionBackgroundFetchTransport.ValidateUrl(Text(args,"url"));var redirect=Text(args,"redirect");var cache=Text(args,"cache");
        if(redirect is not ("follow" or "error"))throw new ArgumentException("Unsupported redirect policy.");
        ExtensionBackgroundFetchTransport.ValidateCache(cache);
        var requestHeaders=new List<string[]>();
        if(args.TryGetProperty("headers",out var headerValues)){
            if(headerValues.ValueKind!=JsonValueKind.Array || headerValues.GetArrayLength()>64)throw new ArgumentException("Invalid extension request headers.");
            foreach(var pair in headerValues.EnumerateArray()){
                if(pair.ValueKind!=JsonValueKind.Array || pair.GetArrayLength()!=2 || pair[0].ValueKind!=JsonValueKind.String || pair[1].ValueKind!=JsonValueKind.String)throw new ArgumentException("Invalid extension request header.");
                requestHeaders.Add([pair[0].GetString()!,pair[1].GetString()!]);
            }
        }
        string? requestBody=null;
        if(args.TryGetProperty("bodyBase64",out var bodyValue) && bodyValue.ValueKind!=JsonValueKind.Null){
            if(bodyValue.ValueKind!=JsonValueKind.String)throw new ArgumentException("Invalid extension request body.");requestBody=bodyValue.GetString();
        }
        var httpMethod=args.TryGetProperty("method",out var methodValue)?methodValue.ValueKind==JsonValueKind.String?methodValue.GetString()!:throw new ArgumentException("Invalid extension HTTP method."):"GET";
        var request=ExtensionBackgroundFetchTransport.PrepareRequest(httpMethod,requestHeaders.ToArray(),requestBody);
        if(backgroundFetches.Count>=32 || backgroundFetches.Values.Count(value=>value.Sender.Id==sender.Id)>=16)throw new InvalidOperationException("Background fetch burst queue is full.");
        var package=EnabledExtension(sender.Id);
        if(!ReferenceEquals(package,background.Package) || !manager.HasHostPermission(sender.Id,uri.AbsoluteUri))throw new UnauthorizedAccessException("The extension has no declared host permission.");
        var fetch=new BackgroundFetch(sender,package,Token(),background.FetchSlots);backgroundFetches.Add(fetch.RequestId,fetch);
        // Queue wait is included in the whole admitted operation deadline.
        fetch.Cancellation.CancelAfter(ExtensionBackgroundFetchTransport.MaximumDuration);
        var revision=Volatile.Read(ref fetchRevision);
        // Network, decompression, stream reading and base64 serialization run
        // outside the dispatcher. UI work is only admission and IPC dispatch.
        _=Task.Run(()=>RunBackgroundFetch(fetch,uri,request,redirect,cache,revision));
        return new {pendingId=fetch.RequestId};
    }
    private bool FetchCurrent(BackgroundFetch fetch,long revision,bool allowCancelled=false)
        =>!disposed && revision==Volatile.Read(ref fetchRevision) && (allowCancelled || !fetch.Cancellation.IsCancellationRequested)
        && backgroundFetches.TryGetValue(fetch.RequestId,out var current) && ReferenceEquals(current,fetch)
        && bridge.IsCurrentNativeIdentity(fetch.Sender.NativeCreation)
        && endpoints.TryGetValue(fetch.Sender.DocumentId,out var endpoint) && endpoint==fetch.Sender
        && backgrounds.TryGetValue(fetch.Sender.Id,out var background) && ReferenceEquals(background.Package,fetch.Package)
        && background.Epoch==fetch.Sender.Epoch && background.Tab is {Closed:false,RendererTerminated:false}
        && manager.Installed.Any(value=>ReferenceEquals(value,fetch.Package) && value.Enabled && value.Unsupported.Length==0);
    private async Task AuthorizeFetchHop(BackgroundFetch fetch,Uri uri,long revision,CancellationToken token)
    {
        var completion=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);var probeId=Token();
        if(!dispatcher.TryEnqueue(()=>{
            try {
                if(!FetchCurrent(fetch,revision) || !manager.HasHostPermission(fetch.Sender.Id,uri.AbsoluteUri)){completion.TrySetException(new UnauthorizedAccessException("Background fetch authority was retired or the host is undeclared."));return;}
                fetchProbes.Add(probeId,new(fetch,uri,revision,completion));
                bridge.SendEvent(new {target=fetch.Sender.Target,type="background.fetch.probe",probeId,nativeAuthorityKey=fetch.Sender.NativeCreation!.AuthorityKey});
            }catch(Exception error){fetchProbes.Remove(probeId);completion.TrySetException(error);}
        }))throw new OperationCanceledException("The browser dispatcher is unavailable.");
        try {if(!await completion.Task.WaitAsync(TimeSpan.FromSeconds(2),token).ConfigureAwait(false))throw new UnauthorizedAccessException("The native background Document is no longer current.");}
        finally {dispatcher.TryEnqueue(()=>fetchProbes.Remove(probeId));}
        token.ThrowIfCancellationRequested();
        if(revision!=Volatile.Read(ref fetchRevision))throw new UnauthorizedAccessException("Background fetch configuration changed.");
    }
    private bool BackgroundFetchNotification(string name,JsonElement data)
    {
        if(name!="FluentExtensions.BackgroundFetchProbe")return false;
        var probeId=Text(data,"probeId");if(!fetchProbes.Remove(probeId,out var probe))return true;
        var sender=probe.Fetch.Sender;
        probe.Completion.TrySetResult(FetchCurrent(probe.Fetch,probe.Revision) && manager.HasHostPermission(sender.Id,probe.Url.AbsoluteUri)
            && Text(data,"documentId")==sender.DocumentId && Text(data,"nativeAuthorityKey")==sender.NativeCreation?.AuthorityKey && Boolean(data,"current")==true);
        return true;
    }
    private async Task RunBackgroundFetch(BackgroundFetch fetch,Uri uri,ExtensionBackgroundFetchTransport.Request request,string redirect,string cache,long revision)
    {
        object? response=null;string? error=null;bool extensionSlot=false,globalSlot=false;
        try {
            await fetch.ExtensionSlots.WaitAsync(fetch.Cancellation.Token).ConfigureAwait(false);extensionSlot=true;
            await backgroundFetchSlots.WaitAsync(fetch.Cancellation.Token).ConfigureAwait(false);globalSlot=true;
            response=await fetchTransport.FetchAsync(uri,request,redirect,cache,(hop,token)=>AuthorizeFetchHop(fetch,hop,revision,token),fetch.Cancellation.Token,CreateBackgroundDnrHooks(fetch,revision),CreateBackgroundConnectPolicy(fetch,revision)).ConfigureAwait(false);
        }
        catch(OperationCanceledException){error="AbortError";}
        catch(UnauthorizedAccessException){error="Background fetch access denied or document retired.";}
        catch(Exception){error="Background HTTP(S) request failed or exceeded its limits.";}
        finally {if(globalSlot)backgroundFetchSlots.Release();if(extensionSlot)fetch.ExtensionSlots.Release();}
        // Even error delivery is targeted to the exact native Document. A
        // retired owner is silently drained; it cannot wake a replacement page.
        string Envelope(object? value,string? failure)=>JsonSerializer.Serialize(new {target=fetch.Sender.Target,type="background.fetch.result",requestId=fetch.RequestId,response=value,error=failure,nativeAuthorityKey=fetch.Sender.NativeCreation!.AuthorityKey},fetchJson);
        const string failed="Background HTTP(S) request failed or exceeded its limits.";
        // A response that cannot be delivered must still answer the extension,
        // or its request would wait for ever.
        string envelope;
        try{envelope=Envelope(response,error);if(Encoding.UTF8.GetByteCount(envelope)>MaximumFetchEnvelopeBytes)envelope=Envelope(null,failed);}
        catch(Exception){envelope=Envelope(null,failed);}
        if(!dispatcher.TryEnqueue(()=>{
            try {
                if(FetchCurrent(fetch,revision,allowCancelled:true)) {
                    try{bridge.SendBackgroundFetchEvent(envelope);}
                    catch(Exception problem){Log.Write("Background fetch delivery: "+problem.GetType().Name);bridge.SendBackgroundFetchEvent(Envelope(null,failed));}
                    Touch(fetch.Sender.Id,parentApi:true);
                }
            }catch(Exception problem){Log.Write("Background fetch reply: "+problem.GetType().Name);}
            finally {backgroundFetches.Remove(fetch.RequestId);fetch.Cancellation.Dispose();Schedule();}
        }))fetch.Cancellation.Dispose();
    }
    private void RemoveBackgroundFetchEndpoint(Endpoint endpoint)
    {foreach(var fetch in backgroundFetches.Values.Where(value=>value.Sender==endpoint))fetch.Cancellation.Cancel();}
    private void InvalidateBackgroundFetches()
    {
        // Changed may originate on package extraction workers. Increment before
        // posting so an old hop cannot be admitted during queue delay.
        Interlocked.Increment(ref fetchRevision);
        dispatcher.TryEnqueue(()=>{foreach(var fetch in backgroundFetches.Values)fetch.Cancellation.Cancel();});
    }
    private void DisposeBackgroundFetches()
    {
        Interlocked.Increment(ref fetchRevision);
        foreach(var fetch in backgroundFetches.Values)fetch.Cancellation.Cancel();
        foreach(var probe in fetchProbes.Values)probe.Completion.TrySetCanceled();fetchProbes.Clear();
        fetchTransport.Dispose();
    }
}
