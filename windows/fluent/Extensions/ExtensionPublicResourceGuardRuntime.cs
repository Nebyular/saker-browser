using System.Text.Json;

namespace SakerBrowser.Extensions;

internal sealed partial class ExtensionRuntimeCoordinator
{
    private Task<bool> ReviewPublicExtensionResource(ExtensionResourceAccess access,CancellationToken cancellation)
    {
        // The scheme callback, not renderer JSON, supplies actual page and
        // requesting origin. These are owner-only cancellation guards; normal
        // website webRequest listeners cannot inspect another package's assets.
        var tab=host.ExtensionResourceTarget(access.Page);
        if(disposed || tab==null || cancellation.IsCancellationRequested || webRequestIntercepts.Count>=128)return Task.FromResult(false);
        if(!Uri.TryCreate(access.Facts.Url,UriKind.Absolute,out var url))return Task.FromResult(false);
        var completion=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var token=Token();
        var frame=host.NetworkFrameId(tab,access.Facts.NativeFrameId,access.Facts.IsMainFrame);
        var request=new WebRequestIntercept(token,"public-resource",tab,url,access.Facts.Method,"other","resource:"+token,access.Facts.RequestingDocumentUrl,frame,-1,Volatile.Read(ref webRequestRevision),bridge.CaptureCreationLease()){
            Metadata=JsonSerializer.SerializeToElement(new {}),PublicResourceOwner=access.OwnerId,
            OwnPrivateResourcePage=access.PageOwnerId==access.OwnerId,PublicResourceCompleted=value=>completion.TrySetResult(value)
        };
        webRequestIntercepts.Add(request.Key,request);
        if(!TryQueueCreationWork(()=>{request.Started=true;_=RunWebRequest(request);},()=>CompleteWebRequest(request,new(true))))CompleteWebRequest(request,new(true));
        return AwaitGuard();
        async Task<bool> AwaitGuard(){
            try{return await completion.Task.WaitAsync(cancellation).ConfigureAwait(false);}
            catch(OperationCanceledException){dispatcher.TryEnqueue(()=>CompleteWebRequest(request,new(true)));return false;}
        }
    }
}
