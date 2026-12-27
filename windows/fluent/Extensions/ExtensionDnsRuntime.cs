using System.Text.Json;

namespace SakerBrowser.Extensions;

internal sealed partial class ExtensionRuntimeCoordinator
{
    private sealed class DnsOperation(Endpoint sender,InstalledExtension owner,string id,long revision,long serial,ExtensionDnsNative.Request request)
    {
        internal readonly Endpoint Sender=sender;
        internal readonly InstalledExtension Owner=owner;
        internal readonly string Id=id;
        internal readonly long Revision=revision,Serial=serial;
        internal readonly ExtensionDnsNative.Request Request=request;
        internal readonly CancellationTokenSource Cancellation=new();
        internal bool Running;
    }
    private readonly Dictionary<string,DnsOperation> dnsOperations=[];
    private long dnsRevision;
    private int runningDns;
    private long dnsSerial;
    private readonly Dictionary<string,long> dnsServed=new(StringComparer.Ordinal);
    private bool HasDnsWork(string id)=>dnsOperations.Values.Any(value=>value.Sender.Id==id && DnsCurrent(value));
    private object DispatchDns(Endpoint sender,string method,JsonElement args)
    {
        // Authorize has already established the exact native page/document.
        // DNS is an extension-page API; content scripts message their owner.
        if(method!="dns.resolve")throw new NotSupportedException("Unknown DNS API method.");
        if(sender.Role is not ("background" or "popup" or "options") || !bridge.IsCurrentNativeIdentity(sender.NativeCreation))throw new UnauthorizedAccessException("DNS requires a current extension page.");
        var owner=EnabledExtension(sender.Id);
        if(!manager.HasPermission(owner,"dns"))throw new UnauthorizedAccessException("The dns permission is not granted.");
        if(!ExtensionDnsNative.Supported)throw new PlatformNotSupportedException("Windows DNS is unavailable.");
        var request=ExtensionDnsNative.Parse(args);
        if(dnsOperations.Count>=64 || dnsOperations.Values.Count(value=>value.Sender.Id==sender.Id)>=8)throw new InvalidOperationException("DNS lookup queue is full.");
        var id=Token();var operation=new DnsOperation(sender,owner,id,Volatile.Read(ref dnsRevision),++dnsSerial,request);dnsOperations.Add(id,operation);
        operation.Cancellation.Token.Register(()=>dispatcher.TryEnqueue(PumpDns));
        operation.Cancellation.CancelAfter(TimeSpan.FromSeconds(15));
        // Queue after returning the token: literal/cache hits can finish inline
        // in Windows and must not beat JS deferredCall mailbox registration.
        if(!dispatcher.TryEnqueue(PumpDns)){dnsOperations.Remove(id);operation.Cancellation.Dispose();throw new InvalidOperationException("The DNS dispatcher is unavailable.");}
        return new{pendingId=id};
    }
    private bool DnsRecipientCurrent(DnsOperation operation)=>!disposed && dnsOperations.TryGetValue(operation.Id,out var current) && ReferenceEquals(current,operation)
        && endpoints.TryGetValue(operation.Sender.DocumentId,out var endpoint) && endpoint==operation.Sender && bridge.IsCurrentNativeIdentity(operation.Sender.NativeCreation);
    private bool DnsCurrent(DnsOperation operation)=>DnsRecipientCurrent(operation) && !operation.Cancellation.IsCancellationRequested && operation.Revision==Volatile.Read(ref dnsRevision)
        && manager.Installed.Any(value=>ReferenceEquals(value,operation.Owner) && value.Enabled && value.Unsupported.Length==0) && manager.HasPermission(operation.Owner,"dns");
    private void PumpDns()
    {
        // A waiting lookup that expired or lost its page ends without a turn.
        var ended=dnsOperations.Values.Where(value=>!value.Running && !DnsCurrent(value)).ToArray();
        foreach(var operation in ended)FinishDns(operation,null,null);
        if(ended.Length!=0 && !disposed)Schedule();
        // Extensions take turns, and one can use only half of the slots. The
        // priority it chooses orders its own lookups, never another extension's.
        while(runningDns<4){
            var next=dnsOperations.Values.Where(value=>!value.Running && dnsOperations.Values.Count(other=>other.Running && other.Sender.Id==value.Sender.Id)<2)
                .OrderBy(value=>dnsServed.GetValueOrDefault(value.Sender.Id)).ThenBy(value=>value.Request.Priority).ThenBy(value=>value.Serial).FirstOrDefault();
            if(next==null)break;
            dnsServed[next.Sender.Id]=++dnsSerial;next.Running=true;runningDns++;
            _=Task.Run(()=>RunDns(next));
        }
    }
    private void FinishDns(DnsOperation operation,object? response,string? error)
    {
        try{
            if(DnsRecipientCurrent(operation)){
                // Revocation may send an error to that same still-live
                // document, but never releases addresses to a stale grant.
                bool current=DnsCurrent(operation);
                bridge.SendEvent(new{target=operation.Sender.Target,type="runtime.reply",requestId=operation.Id,response=current?response:null,error=current?error:"DNS authority was retired or the lookup was cancelled."});
                Touch(operation.Sender.Id,parentApi:true);
            }
        }catch(Exception failure){Log.Write("DNS reply: "+failure.GetType().Name);}
        finally{dnsOperations.Remove(operation.Id);if(operation.Running)runningDns--;operation.Cancellation.Dispose();}
    }
    private async Task RunDns(DnsOperation operation)
    {
        object? response=null;string? error=null;
        try{
            operation.Cancellation.Token.ThrowIfCancellationRequested();
            if(operation.Revision!=Volatile.Read(ref dnsRevision))throw new OperationCanceledException();
            response=await ExtensionDnsNative.ResolveAsync(operation.Request,operation.Cancellation.Token).ConfigureAwait(false);
        }catch(OperationCanceledException){error="DNS lookup cancelled or its deadline expired.";}
        catch(ExtensionDnsNative.DnsFailure failure){error=failure.Message;}
        catch(Exception){error="DNS lookup failed in the Windows resolver.";}
        var completedResponse=response;var completedError=error;
        if(!dispatcher.TryEnqueue(()=>{FinishDns(operation,completedResponse,completedError);PumpDns();Schedule();}))operation.Cancellation.Dispose();
    }
    private void RemoveDnsEndpoint(Endpoint endpoint)
    {foreach(var operation in dnsOperations.Values.Where(value=>value.Sender==endpoint))operation.Cancellation.Cancel();}
    private void InvalidateDnsRequests()
    {
        Interlocked.Increment(ref dnsRevision);
        dispatcher.TryEnqueue(()=>{foreach(var operation in dnsOperations.Values)operation.Cancellation.Cancel();});
    }
    private void DisposeDnsRequests()
    {
        Interlocked.Increment(ref dnsRevision);
        foreach(var operation in dnsOperations.Values)operation.Cancellation.Cancel();
    }
}
