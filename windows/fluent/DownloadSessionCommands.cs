using System.Collections.Concurrent;
using System.Text;

namespace SakerBrowser;

internal sealed partial class WebKitHost
{
    private readonly Microsoft.UI.Dispatching.DispatcherQueue downloadDispatcher=Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread()??throw new InvalidOperationException("Downloads require the native UI thread.");
    private sealed class BrowserDownloadStart(WebKitHost owner,BrowserDownload source)
    {
        internal readonly WeakReference<WebKitHost> Owner=new(owner);
        internal readonly WeakReference<BrowserDownload> Source=new(source);
        internal WeakReference<BrowserDownload>? Item;
        internal readonly TaskCompletionSource<bool> Completion=new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly CancellationTokenSource Deadline=new(TimeSpan.FromSeconds(15));
        internal CancellationTokenRegistration Timeout;
        internal IntPtr Native;
    }
    private static long nextBrowserDownloadStart;
    private static readonly ConcurrentDictionary<long,BrowserDownloadStart> browserDownloadStarts=new();
    // The callback is rooted for process lifetime. clientInfo is a monotonic
    // scalar, never a GCHandle whose memory could be freed before a late call.
    private static readonly FileWK.BrowserDownloadStarted browserDownloadStarted=(native,info)=>{
        var token=info.ToInt64();
        if(!browserDownloadStarts.TryGetValue(token,out var request) || !request.Owner.TryGetTarget(out var owner)){
            if(request!=null)RetireDetachedBrowserDownloadStart(token,request);
            if(native!=IntPtr.Zero)FileWK.WKDownloadCancel(native,IntPtr.Zero,downloadCancelled);return;
        }
        var retained=native==IntPtr.Zero?IntPtr.Zero:WK.WKRetain(native);
        if(!owner.downloadDispatcher.TryEnqueue(()=>{
            try{owner.CompleteBrowserDownloadStart(token,request,retained);}
            finally{if(retained!=IntPtr.Zero)WK.WKRelease(retained);}
        })){
            if(retained!=IntPtr.Zero){FileWK.WKDownloadCancel(retained,IntPtr.Zero,downloadCancelled);WK.WKRelease(retained);}
            RetireDetachedBrowserDownloadStart(token,request);
        }
    };
    internal Func<BrowserDownload,Task<bool>>? DownloadOpenRequested;
    private bool CurrentDownload(BrowserDownload item)=>!disposed && ReferenceEquals(item.Host,this) && downloads.Any(value=>ReferenceEquals(value,item) && value.Id==item.Id);
    internal bool CanRetryDownload(BrowserDownload item)=>CurrentDownload(item) && !item.RetryPending && item.Status is "Cancelled" or "Failed"
        && item.RequestMethod=="GET" && Uri.TryCreate(item.Url,UriKind.Absolute,out var url) && url.Scheme is "http" or "https" && url.UserInfo.Length==0
        && FileWK.SupportsBrowserDownload && item.OriginTab is {} weak && weak.TryGetTarget(out var tab) && !tab.Closed && !tab.IsExtensionHost && !tab.RendererTerminated
        && tabs.Contains(tab) && tab.Page==item.OriginPage && tab.DocumentGeneration==item.OriginGeneration;

    internal Task<bool> RetryDownloadAsync(BrowserDownload item)
    {
        if(!CanRetryDownload(item) || browserDownloadStarts.Count>=16 || downloads.Count(value=>value.IsActive)>=32
            || item.OriginTab is not {} origin || !origin.TryGetTarget(out var tab))return Task.FromResult(false);
        var token=Interlocked.Increment(ref nextBrowserDownloadStart);
        if(token<=0)return Task.FromResult(false);
        var pending=new BrowserDownloadStart(this,item);item.RetryPending=true;
        if(!browserDownloadStarts.TryAdd(token,pending)){item.RetryPending=false;pending.Deadline.Dispose();return Task.FromResult(false);}
        pending.Timeout=pending.Deadline.Token.Register(()=>{
            if(!downloadDispatcher.TryEnqueue(()=>CancelBrowserDownloadStart(token,pending)))RetireDetachedBrowserDownloadStart(token,pending);
        });
        IntPtr url=IntPtr.Zero,native=IntPtr.Zero;
        try{
            // Same actual ordinary Page/store and unchanged document only. The
            // native request is a fresh GET with current cookies/site context,
            // not old POST/auth-header/referrer replay or another selected tab.
            if(!CanRetryOrigin(item,tab))throw new OperationCanceledException();
            url=WK.WKURLCreateWithUTF8CString(Encoding.UTF8.GetBytes(item.Url+"\0"));
            native=FileWK.WKPageStartBrowserDownloadV1(tab.Page,url,new IntPtr(token),browserDownloadStarted);
            if(native==IntPtr.Zero){FinishBrowserDownloadStart(token,pending,false);return pending.Completion.Task;}
            if(disposed || !browserDownloadStarts.TryGetValue(token,out var actual) || !ReferenceEquals(actual,pending)){
                FileWK.WKDownloadCancel(native,IntPtr.Zero,downloadCancelled);FinishBrowserDownloadStart(token,pending,false);return pending.Completion.Task;
            }
            pending.Native=native;
            ReceiveDownload(tab,native);
            var created=downloads.SingleOrDefault(value=>value.Native==native);
            if(created==null){FileWK.WKDownloadCancel(native,IntPtr.Zero,downloadCancelled);FinishBrowserDownloadStart(token,pending,false);}
            else pending.Item=new(created);
        }catch{if(native!=IntPtr.Zero)FileWK.WKDownloadCancel(native,IntPtr.Zero,downloadCancelled);FinishBrowserDownloadStart(token,pending,false);}
        finally{if(url!=IntPtr.Zero)WK.WKRelease(url);if(native!=IntPtr.Zero)WK.WKRelease(native);}
        return pending.Completion.Task;
    }
    private bool CanRetryOrigin(BrowserDownload item,EngineTab tab)=>CurrentDownload(item) && !tab.Closed && !tab.IsExtensionHost && !tab.RendererTerminated
        && tabs.Contains(tab) && tab.Page==item.OriginPage && tab.DocumentGeneration==item.OriginGeneration;
    private void CompleteBrowserDownloadStart(long token,BrowserDownloadStart request,IntPtr native)
    {
        if(!browserDownloadStarts.TryGetValue(token,out var current) || !ReferenceEquals(current,request)){
            if(native!=IntPtr.Zero)FileWK.WKDownloadCancel(native,IntPtr.Zero,downloadCancelled);return;
        }
        var accepted=!disposed && native!=IntPtr.Zero && native==request.Native && request.Item is {} weak && weak.TryGetTarget(out var item)
            && CurrentDownload(item) && item.Status is not ("Cancelled" or "Cancelling");
        if(!accepted && native!=IntPtr.Zero)FileWK.WKDownloadCancel(native,IntPtr.Zero,downloadCancelled);
        FinishBrowserDownloadStart(token,request,accepted);
    }
    // Thread-safe scalar fallback only. A dead owner/dispatcher cannot leave a
    // static route or timer behind, and is never touched from the timer thread.
    private static void RetireDetachedBrowserDownloadStart(long token,BrowserDownloadStart request)
    {
        if(!browserDownloadStarts.TryRemove(new KeyValuePair<long,BrowserDownloadStart>(token,request)))return;
        request.Timeout.Dispose();request.Deadline.Dispose();request.Completion.TrySetResult(false);
    }
    private void FinishBrowserDownloadStart(long token,BrowserDownloadStart request,bool result)
    {
        if(!browserDownloadStarts.TryRemove(new KeyValuePair<long,BrowserDownloadStart>(token,request)))return;
        request.Timeout.Dispose();request.Deadline.Dispose();
        request.Completion.TrySetResult(result);
        if(request.Source.TryGetTarget(out var source)){source.RetryPending=false;NotifyDownload(source);}
    }
    private void CancelBrowserDownloadStart(long token,BrowserDownloadStart request)
    {
        // A deadline turn already queued before success/disposal must not cancel
        // a later, genuinely started transfer after its ticket was consumed.
        if(!browserDownloadStarts.TryGetValue(token,out var current) || !ReferenceEquals(current,request))return;
        if(request.Item is {} weak && weak.TryGetTarget(out var item) && CurrentDownload(item) && item.IsActive)CancelDownload(item);
        FinishBrowserDownloadStart(token,request,false);
    }
    private void RetireBrowserDownloadStarts()
    {
        foreach(var pair in browserDownloadStarts.ToArray())if(pair.Value.Owner.TryGetTarget(out var owner) && ReferenceEquals(owner,this))CancelBrowserDownloadStart(pair.Key,pair.Value);
        DownloadOpenRequested=null;
    }
    internal Task<bool> OpenDownloadedFileAsync(BrowserDownload item)=>CurrentDownload(item) && item.Status=="Completed" && DownloadOpenRequested!=null
        ?DownloadOpenRequested(item):Task.FromResult(false);
    internal async Task<bool> LaunchConfirmedDownloadAsync(BrowserDownload item,RegisteredApplication application)
    {
        if(!CurrentDownload(item) || item.Status!="Completed")return false;
        var path=item.FilePath;var bytes=item.Bytes;
        return await ExternalApplicationBroker.LaunchFileAsync(path,bytes,application,()=>CurrentDownload(item) && item.Status=="Completed" && item.FilePath==path && item.Bytes==bytes);
    }
    internal async Task<bool> RevealDownloadedFileAsync(BrowserDownload item)
    {
        if(!CurrentDownload(item) || item.Status!="Completed" || item.FilePath.Length==0)return false;
        var path=item.FilePath;
        try{
            var file=await Windows.Storage.StorageFile.GetFileFromPathAsync(path);
            var folder=await file.GetParentAsync();
            if(!CurrentDownload(item) || item.Status!="Completed" || item.FilePath!=path || folder==null)return false;
            var options=new Windows.System.FolderLauncherOptions();options.ItemsToSelect.Add(file);
            return await Windows.System.Launcher.LaunchFolderAsync(folder,options);
        }catch{return false;}
    }
}
