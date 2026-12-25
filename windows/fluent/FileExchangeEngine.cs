using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text;

namespace SakerBrowser;

internal sealed class FileSelectionRequest
{
    private IntPtr listener;
    private readonly int thread=Environment.CurrentManagedThreadId;
    private readonly Action<FileSelectionRequest> completed;
    internal EngineTab Tab {get;}
    internal long Generation {get;}
    internal bool Multiple {get;}
    internal bool Directories {get;}
    internal string[] Extensions {get;}
    internal string[] MimeTypes {get;}
    internal bool IsCompleted=>listener==IntPtr.Zero;
    internal Action? CancelPicker;
    internal FileSelectionRequest(EngineTab tab,IntPtr listener,IntPtr parameters,Action<FileSelectionRequest> completed) {
        Tab=tab;Generation=tab.DocumentGeneration;this.completed=completed;
        Multiple=FileWK.WKOpenPanelParametersGetAllowsMultipleFiles(parameters);
        Directories=FileWK.WKOpenPanelParametersGetAllowsDirectories(parameters);
        Extensions=FileWK.CopyStrings(FileWK.WKOpenPanelParametersCopyAcceptedFileExtensions(parameters));
        MimeTypes=FileWK.CopyStrings(FileWK.WKOpenPanelParametersCopyAcceptedMIMETypes(parameters));
        this.listener=WK.WKRetain(listener);
    }
    internal void Complete(IReadOnlyList<string>? paths) {
        if(Environment.CurrentManagedThreadId!=thread)throw new InvalidOperationException("File listener completion must use its UI thread");
        if(IsCompleted)return;
        var owned=listener;listener=IntPtr.Zero;
        var values=new List<IntPtr>();IntPtr urls=IntPtr.Zero,mimes=IntPtr.Zero;
        try {
            if(paths==null || paths.Count==0 || Tab.Closed || Generation!=Tab.DocumentGeneration || Directories) {FileWK.WKOpenPanelResultListenerCancel(owned);try{CancelPicker?.Invoke();}catch(Exception error){Log.Write("File picker cancellation: "+error.GetType().Name);}return;}
            foreach(var path in paths.Take(Multiple?int.MaxValue:1)) {
                var full=Path.GetFullPath(path);
                if(!File.Exists(full))throw new IOException("Selected file no longer exists");
                values.Add(WK.WKURLCreateWithUTF8CString(Encoding.UTF8.GetBytes(new Uri(full).AbsoluteUri+"\0")));
            }
            urls=FileWK.WKArrayCreate(values.ToArray(),(UIntPtr)(uint)values.Count);
            // Pinned adapter unconditionally dereferences this array. Empty means
            // unrestricted engine-side MIME handling; accept remains picker UI.
            mimes=FileWK.WKArrayCreate([],UIntPtr.Zero);
            if(urls==IntPtr.Zero || mimes==IntPtr.Zero)throw new IOException("Could not create selected-file array");
            FileWK.WKOpenPanelResultListenerChooseFiles(owned,urls,mimes);
        } catch {FileWK.WKOpenPanelResultListenerCancel(owned);throw;}
        finally {if(urls!=IntPtr.Zero)WK.WKRelease(urls);if(mimes!=IntPtr.Zero)WK.WKRelease(mimes);foreach(var value in values)if(value!=IntPtr.Zero)WK.WKRelease(value);WK.WKRelease(owned);completed(this);}
    }
}

internal sealed partial class BrowserDownload
{
    internal long Id;
    internal IntPtr Native;
    internal string Url="",FilePath="",Name="Download",Status="Starting",Error="";
    internal long Bytes,Expected=-1;
    internal string RequestMethod="",SourceScheme="";
    internal WeakReference<EngineTab>? OriginTab;
    internal IntPtr OriginPage;
    internal long OriginGeneration;
    internal bool RetryPending,TrustMetadataWritten;
    internal bool IsActive=>Status is "Starting" or "Downloading" or "Cancelling";
    internal FileWK.Destination? Destination;
    internal FileWK.DataWritten? Written;
    internal FileWK.DownloadSignal? Finished;
    internal FileWK.DownloadFailure? Failed;
    internal WebKitHost Host=null!;
    // Extension Blob transfers share this normal UI record; their owned file
    // writer handles cancellation without inventing a WKDownloadRef.
    internal Action? ManagedCancel;
}

internal sealed partial class EngineTab
{
    internal bool FileDownloadNavigation,PolicyNavigationIgnored;
    internal string DownloadReturnUrl="";
    internal long DownloadReturnGeneration;
    internal FileWK.OpenPanel? OpenPanelCallback;
    internal FileWK.Policy? DownloadResponsePolicy;
    internal FileWK.Policy? FileNavigationPolicy;
    internal FileWK.BecameDownload? ActionDownload,ResponseDownload;
    internal FileWK.ContextDownload? MenuDownload;
}

internal sealed partial class WebKitHost
{
    private readonly HashSet<FileSelectionRequest> fileRequests=[];
    private readonly List<BrowserDownload> downloads=[];
    private static long nextDownloadId;
    private static readonly ConcurrentDictionary<long,BrowserDownload> cancellingDownloads=new();
    private static readonly FileWK.Cancelled downloadCancelled=(data,info)=> {
        if(cancellingDownloads.TryRemove(info.ToInt64(),out var value))value.Host.CompleteDownload(value,"Cancelled","");
    };
    internal Action<FileSelectionRequest>? OpenPanelRequested;
    internal Action<BrowserDownload>? DownloadChanged;
    internal Action<EngineTab,string>? NavigationBlocked;
    internal Action<ExternalProtocolRequest>? ExternalProtocolRequested;
    internal Action<EngineTab,string>? ExtensionStoreInstallRequested;
    internal IReadOnlyList<BrowserDownload> Downloads=>downloads;
    internal string DownloadDirectory {get;set;}="";

    private void AttachFileWebsiteClients(EngineTab tab,IntPtr[] pointers) {
        tab.OpenPanelCallback=(page,frame,parameters,listener,info)=> {
            FileSelectionRequest? request=null;
            try {
                if(disposed || tab.Closed || tab.IsExtensionHost || page!=tab.Page || Unretired(tab) && tab.Committed==""){FileWK.WKOpenPanelResultListenerCancel(listener);return;} // OF14: not for a refused document (OF3).
                request=new FileSelectionRequest(tab,listener,parameters,value=>fileRequests.Remove(value));fileRequests.Add(request);
                if(OpenPanelRequested==null)request.Complete(null);else OpenPanelRequested(request);
            }catch(Exception error){Log.Write("File selection failed: "+error.GetType().Name);if(request!=null)request.Complete(null);else FileWK.WKOpenPanelResultListenerCancel(listener);}
        };
        pointers[28]=Marshal.GetFunctionPointerForDelegate(tab.OpenPanelCallback);
    }
    private void AttachDownloadNavigation(EngineTab tab,IntPtr[] existing) {
        var pointers=new IntPtr[27];Array.Copy(existing,pointers,existing.Length);
        tab.FileNavigationPolicy=(page,action,listener,userData,info)=> {
            IntPtr request=IntPtr.Zero,url=IntPtr.Zero;
            try {
                if(disposed || tab.Closed || page!=tab.Page){FileWK.WKFramePolicyListenerIgnore(listener);return;}
                // The engine refused to retire this page (S1): it keeps its old binding and never loads a document.
                if(!tab.IsExtensionHost && Unretired(tab)){FileWK.WKFramePolicyListenerIgnore(listener);return;}
                ObserveProductionPrivateFrameNavigation(tab,action);
                request=FileWK.WKNavigationActionCopyRequest(action);url=FileWK.WKURLRequestCopyURL(request);
                var text=WK.TakeString(WK.WKURLCopyString(url));
                // A registered extension surface cannot turn into an ordinary
                // website or download while retaining its native page binding.
                if(tab.IsExtensionHost){
                    if(!FileWK.WKNavigationActionShouldPerformDownload(action) && HandlePrivateRootNestedNavigation(tab,action,listener,text))return;
                    var privateTarget=tab.ExtensionResourcePrefix!=null && text.StartsWith(tab.ExtensionResourcePrefix,StringComparison.Ordinal);
                    var publicChild=false;
                    if(!privateTarget && tab.ExtensionOwnerId is {} owner && IsPublicExtensionResourceUrlForOwner(owner,text)){
                        var frame=FileWK.WKNavigationActionCopyTargetFrameInfo(action);
                        try{publicChild=frame!=IntPtr.Zero && !FileWK.WKFrameInfoGetIsMainFrame(frame);}finally{if(frame!=IntPtr.Zero)WK.WKRelease(frame);}
                    }
                    if((privateTarget || publicChild) && !FileWK.WKNavigationActionShouldPerformDownload(action))FileWK.WKFramePolicyListenerUse(listener);else FileWK.WKFramePolicyListenerIgnore(listener);return;
                }
                if(IsExtensionStorePackageClick(tab,action,text)){
                    // The package URL is a hint, not install authority. Keep the
                    // store listing loaded; its native review resolves current
                    // official metadata and requires the exact selected file.
                    FileWK.WKFramePolicyListenerIgnore(listener);
                    tab.PolicyNavigationIgnored=true;tab.Loading=false;tab.Pending=tab.Committed;tab.Error="";changed(tab);
                    ExtensionStoreInstallRequested?.Invoke(tab,text);return;
                }
                var nativeDownload=FileWK.WKNavigationActionShouldPerformDownload(action);
                var userGesture=WK.WKNavigationActionHasUnconsumedUserGesture(action);
                // WebKit has already classified the real anchor action as a
                // download. Generated blob/data files must reach its native
                // download path; they never become external-app navigation.
                var supportedNavigation=Uri.TryCreate(text,UriKind.Absolute,out var target) && (target.Scheme is "http" or "https" or "file" || nativeDownload && (target.Scheme is "blob" or "data") || target.AbsoluteUri=="about:blank" || IsPublicExtensionResourceUrl(target.AbsoluteUri));
                if(!supportedNavigation && target?.AbsoluteUri=="about:srcdoc") {
                    // srcdoc is an embedded engine document, not an external
                    // scheme handoff. Require native target-frame evidence;
                    // neither a missing frame nor a main-frame request qualifies.
                    var embeddedFrame=FileWK.WKNavigationActionCopyTargetFrameInfo(action);
                    try{supportedNavigation=embeddedFrame!=IntPtr.Zero && !FileWK.WKFrameInfoGetIsMainFrame(embeddedFrame);}
                    finally{if(embeddedFrame!=IntPtr.Zero)WK.WKRelease(embeddedFrame);}
                }
                if(!supportedNavigation) {
                    // Decline the native navigation before any asynchronous UI.
                    // Only explicit supported schemes with a real live gesture
                    // can become a separately confirmed Windows handoff.
                    var frame=FileWK.WKNavigationActionCopyTargetFrameInfo(action);
                    try {
                        if(frame!=IntPtr.Zero && FileWK.WKFrameInfoGetIsMainFrame(frame)) {
                            tab.PolicyNavigationIgnored=true;tab.Loading=false;tab.Pending=tab.Committed;tab.Error="";changed(tab);
                        }
                    }finally{if(frame!=IntPtr.Zero)WK.WKRelease(frame);}
                    var external=target!=null && ExternalApplicationBroker.IsExternalProtocolCandidate(target) && userGesture
                        ?new ExternalProtocolRequest(this,tab,tab.DocumentGeneration,target,ExternalProtocolSourceDescription(tab,action)):null;
                    FileWK.WKFramePolicyListenerIgnore(listener);
                    if(external!=null && ExternalProtocolRequested!=null)
                        ExternalProtocolRequested(external);
                    else NavigationBlocked?.Invoke(tab,"This address type is not supported or needs a direct click. External applications were not opened.");
                    return;
                }
                if(HttpsOnly && !nativeDownload && target is {Scheme:"http"} && IsMainFrameAction(action) && UpgradeInsecureNavigation(tab,listener,target))return;
                if(!FileWK.WKNavigationActionShouldPerformDownload(action) && HoldProductionPrivateFrameNavigation(tab,action,listener,text))return;
                CaptureExtensionNavigationAction(tab,action);
                if(FileWK.WKNavigationActionShouldPerformDownload(action)){BeginDownloadNavigation(tab);FileWK.WKFramePolicyListenerDownload(listener);}
                else UsePolicy(action,listener);
            }catch(Exception error){Log.Write("Navigation action policy: "+error.GetType().Name);FileWK.WKFramePolicyListenerIgnore(listener);}
            finally{if(url!=IntPtr.Zero)WK.WKRelease(url);if(request!=IntPtr.Zero)WK.WKRelease(request);}
        };
        tab.DownloadResponsePolicy=(page,response,listener,userData,info)=> {
            IntPtr actual=IntPtr.Zero;
            try {
                if(disposed || tab.Closed){FileWK.WKFramePolicyListenerIgnore(listener);return;}
                if(!tab.IsExtensionHost && Unretired(tab)){FileWK.WKFramePolicyListenerIgnore(listener);return;}
                actual=FileWK.WKNavigationResponseCopyResponse(response);
                if(tab.IsExtensionHost){
                    if(IsPrivateRootInheritedResponse(tab,response)){FileWK.WKFramePolicyListenerUse(listener);return;}
                    var responseUrl=FileWK.WKURLResponseCopyURL(actual);string text;try{text=WK.TakeString(WK.WKURLCopyString(responseUrl));}finally{if(responseUrl!=IntPtr.Zero)WK.WKRelease(responseUrl);}if(tab.ExtensionResourcePrefix==null || !text.StartsWith(tab.ExtensionResourcePrefix,StringComparison.Ordinal)){FileWK.WKFramePolicyListenerIgnore(listener);return;}
                }
                if(FileWK.WKURLResponseIsAttachment(actual) || DownloadOrdinaryPDFResponse(tab,response,actual) || !FileWK.WKNavigationResponseCanShowMIMEType(response)){if(tab.IsExtensionHost)FileWK.WKFramePolicyListenerIgnore(listener);else {BeginDownloadNavigation(tab);FileWK.WKFramePolicyListenerDownload(listener);}}
                else FileWK.WKFramePolicyListenerUse(listener);
            }catch(Exception error){Log.Write("Download response policy: "+error.GetType().Name);FileWK.WKFramePolicyListenerIgnore(listener);}
            finally{if(actual!=IntPtr.Zero)WK.WKRelease(actual);}
        };
        tab.ActionDownload=(page,action,download,info)=>ReceiveDownload(tab,download);
        tab.ResponseDownload=(page,response,download,info)=>ReceiveDownload(tab,download);
        tab.MenuDownload=(page,download,info)=>ReceiveDownload(tab,download);
        pointers[0]=Marshal.GetFunctionPointerForDelegate(tab.FileNavigationPolicy);pointers[1]=Marshal.GetFunctionPointerForDelegate(tab.DownloadResponsePolicy);
        AttachAuthenticationClient(tab,pointers);
        pointers[24]=Marshal.GetFunctionPointerForDelegate(tab.ActionDownload);pointers[25]=Marshal.GetFunctionPointerForDelegate(tab.ResponseDownload);pointers[26]=Marshal.GetFunctionPointerForDelegate(tab.MenuDownload);
        var client=new FileWK.NavigationClient {Version=3,Callbacks=pointers};
        if(Marshal.SizeOf<FileWK.NavigationClient>()!=232 || Marshal.SizeOf<FileWK.DownloadClient>()!=64)throw new InvalidOperationException("Unexpected download ABI layout");
        FileWK.WKPageSetPageNavigationClient(tab.Page,ref client);
    }
    internal void CancelFileRequests(EngineTab tab) {foreach(var request in fileRequests.Where(value=>value.Tab==tab).ToArray())request.Complete(null);}
    private bool IsExtensionStorePackageClick(EngineTab tab,IntPtr action,string url)
    {
        if(ExtensionStoreInstallRequested==null || tab.IsExtensionHost || action==IntPtr.Zero
            || !SakerBrowser.Extensions.ExtensionStoreService.TryGetListing(tab.Committed,out _)
            || !SakerBrowser.Extensions.ExtensionStoreService.IsOfficialPackageUrl(url)
            || !WK.WKNavigationActionHasUnconsumedUserGesture(action))return false;
        var frame=FileWK.WKNavigationActionCopyTargetFrameInfo(action);
        if(frame==IntPtr.Zero)return false;
        try{
            if(!FileWK.WKFrameInfoGetIsMainFrame(frame))return false;
            var origin=WK.WKFrameInfoCopySecurityOrigin(frame);if(origin==IntPtr.Zero)return false;
            try{
                // This pin exposes target-frame metadata, not the initiating
                // frame. Do not label it source-frame proof. The subsequent
                // native review is restricted to the current listing's exact
                // official metadata, even if a framed link supplied the hint.
                var text=WK.TakeString(WK.WKSecurityOriginCopyToString(origin));
                return Uri.TryCreate(text,UriKind.Absolute,out var parsed) && parsed.Scheme=="https" && parsed.IdnHost=="addons.mozilla.org" && parsed.IsDefaultPort && parsed.UserInfo=="";
            }finally{WK.WKRelease(origin);}
        }finally{WK.WKRelease(frame);}
    }
    private static void BeginDownloadNavigation(EngineTab tab) {
        // A download is a navigation attempt, not a new committed document.
        // Capture before the policy listener can start its handoff callbacks.
        tab.DownloadReturnUrl=tab.Committed;tab.DownloadReturnGeneration=tab.DocumentGeneration;tab.FileDownloadNavigation=true;
    }
    internal void CancelAllFileExchange() {
        foreach(var request in fileRequests.ToArray())request.Complete(null);
        foreach(var download in downloads.Where(value=>value.IsActive).ToArray()){if(download.Transfer!=null)StopTransferKeepingPart(download);else CancelDownload(download);}
    }
    private static string ExternalProtocolSourceDescription(EngineTab tab,IntPtr action)
    {
        IntPtr frame=IntPtr.Zero,origin=IntPtr.Zero;
        try{
            if(!FileWK.SupportsSourceFrameInfo)return ExternalProtocolRequest.MainPageOrigin(tab.Committed);
            frame=FileWK.WKNavigationActionCopyExtensionSourceFrameInfoV1(action);
            if(frame==IntPtr.Zero)return ExternalProtocolRequest.MainPageOrigin(tab.Committed);
            origin=WK.WKFrameInfoCopySecurityOrigin(frame);
            if(origin!=IntPtr.Zero){var text=WK.TakeString(WK.WKSecurityOriginCopyToString(origin));if(text.Length<=2048 && !text.Any(char.IsControl) && Uri.TryCreate(text,UriKind.Absolute,out var value) && value.UserInfo.Length==0)return "Initiating frame: "+value.GetLeftPart(UriPartial.Authority);}
        }catch{ }
        finally{if(origin!=IntPtr.Zero)WK.WKRelease(origin);if(frame!=IntPtr.Zero)WK.WKRelease(frame);}
        return ExternalProtocolRequest.MainPageOrigin(tab.Committed);
    }
    private void DisposeFileExchange() {
        CancelAllFileExchange();
        RetireBrowserDownloadStarts();
        // Shutdown runs outside native download callbacks. Cancel has its own
        // static rooted completion; detach per-download delegates and release
        // host-owned refs now even if cancellation replies outlive the window.
        foreach(var download in downloads.ToArray())ReleaseDownload(download);
    }
    private void ReceiveDownload(EngineTab tab,IntPtr native) {
        if(native==IntPtr.Zero || downloads.Any(value=>value.Native==native))return;
        if(disposed){FileWK.WKDownloadCancel(native,IntPtr.Zero,downloadCancelled);return;}
        if(downloads.Count(value=>value.IsActive)>=32){FileWK.WKDownloadCancel(native,IntPtr.Zero,downloadCancelled);return;}
        BrowserDownload? item=null;
        try {
            item=new BrowserDownload {Id=Interlocked.Increment(ref nextDownloadId),Host=this,Native=WK.WKRetain(native),OriginTab=new(tab),OriginPage=tab.Page,OriginGeneration=tab.DocumentGeneration};
            var request=FileWK.WKDownloadCopyRequest(native);
            try {
                item.RequestMethod=WK.TakeString(FileWK.WKURLRequestCopyHTTPMethod(request));
                var url=FileWK.WKURLRequestCopyURL(request);
                try{item.SourceScheme=WK.TakeString(FileWK.WKURLCopyScheme(url));if(item.SourceScheme!="data"){var source=WK.TakeString(WK.WKURLCopyString(url));if(source.Length<=8192)item.Url=source;}}
                finally{if(url!=IntPtr.Zero)WK.WKRelease(url);}
            }finally{if(request!=IntPtr.Zero)WK.WKRelease(request);}
            var current=item;
            item.Destination=(download,response,suggested,info)=>{try {
                var expected=FileWK.WKURLResponseGetExpectedContentLength(response);
                current.Expected=expected is 0 or uint.MaxValue ? -1 : expected;
                return ChooseDownloadDestination(current,WK.BorrowedString(suggested));
            }catch(Exception error){Log.Write("Download destination callback: "+error.GetType().Name);return IntPtr.Zero;}};
            item.Written=(download,bytes,total,expected,info)=> {try {
                // Curl supplies per-chunk bytes with total/expected both0.
                // Prefer an actual cumulative total when a port provides one;
                // otherwise count its positive delta exactly once, saturating.
                if(total>0)current.Bytes=Math.Max(current.Bytes,total);
                else if(bytes>0)current.Bytes=current.Bytes>long.MaxValue-bytes?long.MaxValue:current.Bytes+bytes;
                // This port can report 0/0 progress even for a nonempty saved
                // file. Never replace a real positive response length with 0.
                if(expected>0)current.Expected=expected;
                NotifyDownload(current);
            }catch(Exception error){Log.Write("Download progress: "+error.GetType().Name);}};
            item.Finished=(download,info)=>CompleteDownload(current,"Completed","");
            item.Failed=(download,error,resume,info)=>{try{CompleteDownload(current,"Failed",WK.TakeString(WK.WKErrorCopyLocalizedDescription(error)));}catch(Exception failure){Log.Write("Download failure callback: "+failure.GetType().Name);CompleteDownload(current,"Failed","Download failed");}};
            var callbacks=new IntPtr[6];callbacks[2]=Marshal.GetFunctionPointerForDelegate(item.Destination);callbacks[3]=Marshal.GetFunctionPointerForDelegate(item.Written);callbacks[4]=Marshal.GetFunctionPointerForDelegate(item.Finished);callbacks[5]=Marshal.GetFunctionPointerForDelegate(item.Failed);
            var client=new FileWK.DownloadClient {Version=0,Callbacks=callbacks};FileWK.WKDownloadSetClient(native,ref client);
            downloads.Add(item);while(downloads.Count>100 && downloads.FirstOrDefault(value=>!value.IsActive && !value.IsPaused) is {} old)downloads.Remove(old);
            // Downloads are independent of the originating page after handoff.
            if(tab.FileDownloadNavigation && tab.DownloadReturnGeneration==tab.DocumentGeneration) {
                tab.Committed=tab.DownloadReturnUrl;tab.Loading=false;tab.Pending=tab.Committed;tab.Error="";
                if(!tab.Editing)tab.Draft=tab.Committed=="about:blank"?"":tab.Committed;
                changed(tab);
            }
            NotifyDownload(item);
        }catch(Exception error){Log.Write("Download initialization: "+error.GetType().Name);if(item!=null)CompleteDownload(item,"Failed","Could not initialize download");}
    }
    private IntPtr ChooseDownloadDestination(BrowserDownload item,string suggested) {
        try {
            if(disposed || !item.IsActive)return IntPtr.Zero;
            var directory=Path.GetFullPath(string.IsNullOrWhiteSpace(DownloadDirectory)?FileWK.DownloadsDirectory():DownloadDirectory);Directory.CreateDirectory(directory);
            // Treat server names as untrusted leaf names. Never accept paths,
            // alternate streams, trailing dots or Windows device basenames.
            var leaf=suggested.Replace('\\','/').Split('/').LastOrDefault()??"download";
            leaf=new string(leaf.Where(value=>!Path.GetInvalidFileNameChars().Contains(value) && !char.IsControl(value)).ToArray()).Trim().TrimEnd('.',' ');
            if(leaf.Length>150)leaf=leaf[..150];if(string.IsNullOrWhiteSpace(leaf))leaf="download";
            var stem=Path.GetFileNameWithoutExtension(leaf);var extension=Path.GetExtension(leaf);
            if(new[]{"CON","PRN","AUX","NUL","COM1","COM2","COM3","COM4","COM5","COM6","COM7","COM8","COM9","LPT1","LPT2","LPT3","LPT4","LPT5","LPT6","LPT7","LPT8","LPT9"}.Contains(stem,StringComparer.OrdinalIgnoreCase))leaf="download-"+leaf;
            var path=Path.Combine(directory,leaf);var suffix=1;
            while(File.Exists(path) || Directory.Exists(path) || downloads.Any(value=>value!=item && StringComparer.OrdinalIgnoreCase.Equals(value.FilePath,path)))path=Path.Combine(directory,Path.GetFileNameWithoutExtension(leaf)+" ("+(suffix++)+")"+extension);
            item.FilePath=path;item.Name=Path.GetFileName(path);item.Status="Downloading";NotifyDownload(item);
            // WKDownloadRef.cpp adoptRef's this callback result and always uses
            // AllowOverwrite::No. A racing existing destination fails safely.
            return WK.WKStringCreateWithUTF8CString(Encoding.UTF8.GetBytes(path+"\0"));
        }catch(Exception error){item.Error="Download destination unavailable: "+error.Message;return IntPtr.Zero;}
    }
    internal void CancelDownload(BrowserDownload item) {
        if(CurrentDownload(item) && item.IsPaused){CancelPausedDownload(item);return;}
        if(ReferenceEquals(item.Host,this) && item.IsActive && item.ManagedCancel is {} cancel){if(item.Status!="Cancelling"){item.Status="Cancelling";NotifyDownload(item);cancel();}return;}
        if(!ReferenceEquals(item.Host,this) || !item.IsActive || item.Native==IntPtr.Zero || item.Status=="Cancelling")return;
        item.Status="Cancelling";cancellingDownloads[item.Id]=item;NotifyDownload(item);
        try{FileWK.WKDownloadCancel(item.Native,new IntPtr(item.Id),downloadCancelled);}catch(Exception error){cancellingDownloads.TryRemove(item.Id,out _);CompleteDownload(item,"Failed",error.Message);}
    }
    private void NotifyDownload(BrowserDownload item) {if(!disposed)DownloadChanged?.Invoke(item);}
    private void CompleteDownload(BrowserDownload item,string status,string error) {
        try {
            if(!item.IsActive || item.CheckingPart)return;
            // Pausing ends the engine's transfer. If the file finished first, it is complete.
            if(item.Resume is {} point && item.Transfer==null && item.Native!=IntPtr.Zero){
                if(status=="Completed"){item.Resume=null;DeletePart(point.PartPath);item.Status=status;item.Error=error;}
                else FinishPause(item,point);
            }else{item.Status=status;item.Error=error;}
            if(status=="Completed" && item.FilePath!="") {
                try {
                    // Successful finish follows native file closure. The actual
                    // final file size covers ports that omit progress callbacks.
                    item.Bytes=new FileInfo(item.FilePath).Length;
                    if(item.Bytes==0 && item.Expected<0)item.Expected=0;
                }catch{item.Error="Saved; final file size could not be read";}
                try{File.WriteAllText(item.FilePath+":Zone.Identifier","[ZoneTransfer]\r\nZoneId=3\r\n");item.TrustMetadataWritten=true;}
                catch {item.Error="Saved; Windows download trust metadata could not be written";}
            }
            NotifyDownload(item);
            // Never replace a download client while inside that client's native
            // callback. Deferred cleanup owns the retained ref and delegates.
            var dispatcher=Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
            if(dispatcher!=null)dispatcher.TryEnqueue(()=>ReleaseDownload(item));
        }catch(Exception failure){Log.Write("Download completion: "+failure.GetType().Name);}
    }
    private static void ReleaseDownload(BrowserDownload item) {
        if(item.Native==IntPtr.Zero)return;
        var native=item.Native;item.Native=IntPtr.Zero;
        var client=new FileWK.DownloadClient {Version=0,Callbacks=new IntPtr[6]};FileWK.WKDownloadSetClient(native,ref client);WK.WKRelease(native);
    }
}
