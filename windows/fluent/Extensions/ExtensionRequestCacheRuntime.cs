using System.Diagnostics;
using System.Text.Json;

namespace SakerBrowser.Extensions;

internal sealed partial class ExtensionRuntimeCoordinator
{
    private readonly Dictionary<string,Queue<long>> handlerCacheCalls=new(StringComparer.Ordinal);
    private Task? handlerCacheFlush;
    private object DispatchHandlerBehaviorChanged(Endpoint sender,InstalledExtension owner,JsonElement args)
    {
        WebRequestKeys(args);
        if(pending.Count>=1024)throw new InvalidOperationException("Too many extension operations.");
        if(!handlerCacheCalls.TryGetValue(owner.Id,out var calls))handlerCacheCalls[owner.Id]=calls=new();
        var now=Stopwatch.GetTimestamp();while(calls.TryPeek(out var oldest) && Stopwatch.GetElapsedTime(oldest,now)>=TimeSpan.FromMinutes(10))calls.Dequeue();
        if(calls.Count>=20)throw new InvalidOperationException("handlerBehaviorChanged exceeds 20 calls per ten minutes.");
        calls.Enqueue(now);var request=Token();pending[request]=new(sender,now+IdleTicks){DiagnosticName="webRequest.handlerBehaviorChanged"};Schedule();
        // The engine owns resource memory caches. This call
        // awaits its existing completion callbacks; no cookie/site-storage
        // category is touched and a successful reply is never a placebo.
        if(!TryQueueCreationWork(()=>Flush(),()=>Reply(request,null,"The extension runtime retired."))){pending.Remove(request);throw new OperationCanceledException("The extension runtime retired.");}
        return new {pendingId=request};
        async void Flush(){
            try{
                if(!pending.ContainsKey(request))return;
                if(handlerCacheFlush==null || handlerCacheFlush.IsCompleted)handlerCacheFlush=host.InvalidateExtensionRequestCaches();
                await handlerCacheFlush;
                if(!disposed && manager.Installed.Any(value=>ReferenceEquals(value,owner) && value.Enabled && value.Unsupported.Length==0) && manager.HasPermission(owner,"webRequest"))Reply(request,null,null,true);
                else Reply(request,null,"The extension package or permission changed.");
            }catch(Exception error){Reply(request,null,"The browser could not invalidate request caches: "+error.GetType().Name,failure:PendingFailureForException(error));}
        }
    }
}
