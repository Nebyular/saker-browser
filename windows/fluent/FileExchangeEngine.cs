using System.Collections.Concurrent;
using System.Diagnostics;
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

// The name under which a download is saved. Names from servers and pages are
// untrusted: no paths, alternate streams, device names, invisible or reordering
// characters, and nothing that Windows would change when it opens the path.
internal static class DownloadFileName
{
    private const int Limit=150;
    // Windows acts on these without the user opening them: Explorer reads them
    // when it shows the folder, and programs load .dll and .local files that
    // lie beside them.
    private static readonly HashSet<string> activeTypes=new(StringComparer.OrdinalIgnoreCase){".lnk",".url",".pif",".scf",".website",".library-ms",".searchconnector-ms",".search-ms",".settingcontent-ms",".local",".dll"};
    internal static bool ActsByItself(string leaf)
    {
        var extension=Path.GetExtension(leaf);
        return activeTypes.Contains(extension) || extension.StartsWith(".{",StringComparison.Ordinal)
            || leaf.Equals("desktop.ini",StringComparison.OrdinalIgnoreCase) || leaf.Equals("autorun.inf",StringComparison.OrdinalIgnoreCase);
    }
    internal static string From(string suggested)
    {
        var invalid=Path.GetInvalidFileNameChars();
        var leaf=Trim(new string(DisplayText.Clean(suggested.Replace('\\','/').Split('/')[^1],4096).Where(value=>!invalid.Contains(value)).ToArray()));
        if(leaf.Length>Limit){
            var extension=Path.GetExtension(leaf);if(extension.Length is <2 or >32)extension="";
            var length=Limit-extension.Length;if(char.IsHighSurrogate(leaf[length-1]))length--;
            leaf=Trim(leaf[..length])+extension;
        }
        if(leaf.Length==0)leaf="download";
        if(Reserved(leaf.Split('.')[0].TrimEnd(' ')))leaf="download-"+leaf;
        return ActsByItself(leaf)?leaf+".download":leaf;
    }
    // Windows drops dots and spaces at the end of a path.
    private static string Trim(string value)=>value.Trim().TrimEnd('.',' ');
    private static bool Reserved(string stem)=>stem.ToUpperInvariant() is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$"
        || stem.Length==4 && (stem.StartsWith("COM",StringComparison.OrdinalIgnoreCase) || stem.StartsWith("LPT",StringComparison.OrdinalIgnoreCase)) && stem[3] is >='0' and <='9' or '\u00B9' or '\u00B2' or '\u00B3';
}

// First: the page's next download without a user action needs no question.
internal enum AutomaticDownloadState {First,Used,Allowed,Blocked}

// Downloads that a page started by itself, held until the user answers once for
// all of them. The engine waits for each listener.
internal sealed class DownloadPermissionRequest(EngineTab tab,string site,Action<DownloadPermissionRequest,bool?> answered)
{
    private readonly List<IntPtr> listeners=[];
    internal EngineTab Tab {get;}=tab;
    internal string Site {get;}=site;
    internal bool IsCompleted {get;private set;}
    internal Action? CancelPrompt;
    internal bool Add(IntPtr listener)
    {
        if(IsCompleted || listeners.Count>=16)return false;
        listeners.Add(WK.WKRetain(listener));return true;
    }
    // null: the page went away before there was an answer.
    internal void Complete(bool? allowed)
    {
        if(IsCompleted)return;
        IsCompleted=true;answered(this,allowed);
        foreach(var listener in listeners)
            try{if(allowed==true)FileWK.WKFramePolicyListenerDownload(listener);else FileWK.WKFramePolicyListenerIgnore(listener);}
            finally{WK.WKRelease(listener);}
        listeners.Clear();
        if(allowed==null)CancelPrompt?.Invoke();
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
    // The user's own action started it, not the page by itself.
    internal bool UserStarted;
    // The website that was open when it started.
    internal string Site="";
    // Set when HTTPS-only mode refused this host's plain HTTP address.
    internal string? InsecureHost;
    private bool markTried;
    // Marks the file as soon as it exists, so that a crash leaves no unmarked part.
    internal void MarkEarly()
    {
        if(markTried || FilePath.Length==0)return;
        markTried=true;
        try{if(File.Exists(FilePath))MarkFromInternet(FilePath);}
        catch(Exception error) when(error is IOException or UnauthorizedAccessException or NotSupportedException){}
    }
    internal static void MarkFromInternet(string path)=>File.WriteAllText(path+":Zone.Identifier","[ZoneTransfer]\r\nZoneId=3\r\n");
    internal bool IsActive=>Status is "Starting" or "Downloading" or "Cancelling";
    internal FileWK.Redirect? Redirected;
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
    internal long DownloadReturnGeneration;
    // One user action allows one download, and is spent by it.
    internal bool UserAction,DownloadUserStarted;
    internal long LastUserDownload;
    internal AutomaticDownloadState AutomaticDownloads;
    internal string AutomaticDownloadSite="";
    internal DownloadPermissionRequest? DownloadPermission;
    internal int DownloadQuestions;
    // The site asked by the main-frame load that has not opened yet.
    internal string PendingSite="";
    internal WK.NavigationChanged? DocumentCommitted;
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
    internal Action<DownloadPermissionRequest>? DownloadPermissionRequested;
    internal Action<BrowserDownload>? InsecureDownloadRequested;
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
                var mainFrame=IsMainFrameAction(action);
                NoteUserAction(tab,mainFrame,nativeDownload,userGesture);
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
                    var redirectedBy=mainFrame && tab.Loading?tab.PendingSite:"";
                    if(mainFrame){tab.PolicyNavigationIgnored=true;tab.Loading=false;tab.Pending=tab.Committed;tab.Error="";changed(tab);}
                    var external=target!=null && ExternalApplicationBroker.IsExternalProtocolCandidate(target) && userGesture
                        ?new ExternalProtocolRequest(this,tab,tab.DocumentGeneration,target,ExternalProtocolSourceDescription(tab,action,redirectedBy)):null;
                    FileWK.WKFramePolicyListenerIgnore(listener);
                    if(external!=null && ExternalProtocolRequested!=null)
                        ExternalProtocolRequested(external);
                    else NavigationBlocked?.Invoke(tab,"Saker doesn't support this kind of address, or it only opens when you click it yourself. No other app was opened.");
                    return;
                }
                if(!nativeDownload && mainFrame && target is {Scheme:"http"} && UpgradeInsecureNavigation(tab,listener,target,action))return;
                if(!nativeDownload && HoldProductionPrivateFrameNavigation(tab,action,listener,text))return;
                CaptureExtensionNavigationAction(tab,action);
                if(nativeDownload){
                    if(!AdmitDownload(tab,listener))return;
                    if(InsecureAddress(target)){
                        tab.PolicyNavigationIgnored=true;FileWK.WKFramePolicyListenerIgnore(listener);
                        RefuseInsecureDownload(tab,text,WK.TakeString(FileWK.WKURLRequestCopyHTTPMethod(request)),tab.DownloadUserStarted);return;
                    }
                    BeginDownloadNavigation(tab);FileWK.WKFramePolicyListenerDownload(listener);return;
                }
                if(mainFrame && target!=null){tab.PendingSite=SiteOf(target.AbsoluteUri);NoteUpgradeStarted(tab,target);}
                UsePolicy(action,listener);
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
                if(FileWK.WKURLResponseIsAttachment(actual) || DownloadOrdinaryPDFResponse(tab,response,actual) || !FileWK.WKNavigationResponseCanShowMIMEType(response)){if(tab.IsExtensionHost)FileWK.WKFramePolicyListenerIgnore(listener);else if(AdmitDownload(tab,listener)){BeginDownloadNavigation(tab);FileWK.WKFramePolicyListenerDownload(listener);}}
                else FileWK.WKFramePolicyListenerUse(listener);
            }catch(Exception error){Log.Write("Download response policy: "+error.GetType().Name);FileWK.WKFramePolicyListenerIgnore(listener);}
            finally{if(actual!=IntPtr.Zero)WK.WKRelease(actual);}
        };
        tab.ActionDownload=(page,action,download,info)=>ReceiveDownload(tab,download,tab.DownloadUserStarted);
        tab.ResponseDownload=(page,response,download,info)=>ReceiveDownload(tab,download,tab.DownloadUserStarted);
        tab.MenuDownload=(page,download,info)=>ReceiveDownload(tab,download);
        pointers[0]=Marshal.GetFunctionPointerForDelegate(tab.FileNavigationPolicy);pointers[1]=Marshal.GetFunctionPointerForDelegate(tab.DownloadResponsePolicy);
        if(!tab.IsExtensionHost && tab.CommittedCallback is {} committed){
            tab.DocumentCommitted=(page,navigation,data,info)=>{
                Safe(tab,()=>{if(page==tab.Page && !Stale(tab,navigation) && !tab.Stopped && !Unretired(tab))DocumentCommitting(tab);});
                committed(page,navigation,data,info);
            };
            pointers[6]=Marshal.GetFunctionPointerForDelegate(tab.DocumentCommitted);
        }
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
        tab.DownloadReturnGeneration=tab.DocumentGeneration;tab.FileDownloadNavigation=true;
    }
    // The address comes from the engine, never from before the download: another
    // page can have opened in the tab since then.
    private void RestoreAfterDownload(EngineTab tab) {
        if(tab.Closed || tab.Page==IntPtr.Zero || !tab.FileDownloadNavigation || tab.DownloadReturnGeneration!=tab.DocumentGeneration || Unretired(tab))return;
        tab.Committed=WK.CommittedUrl(tab.Page);tab.Loading=false;tab.Pending=tab.Committed;tab.Error="";
        if(!tab.Editing)tab.Draft=tab.Committed=="about:blank"?"":tab.Committed;
        changed(tab);
    }
    // Scheme, host and port of a website's address, or "".
    internal static string SiteOf(string address)=>Uri.TryCreate(address,UriKind.Absolute,out var url) && url.Scheme is "http" or "https"
        ?url.GetComponents(UriComponents.SchemeAndServer,UriFormat.UriEscaped):"";
    // Runs before the tab shows a new document's address.
    private void DocumentCommitting(EngineTab tab) {
        tab.FileDownloadNavigation=false;tab.PendingSite="";tab.BrowserLoad=false;ForgetUpgrade(tab);
        if(tab.UserAction){
            // The user opened this page, so what the last one used up starts again.
            if(tab.AutomaticDownloads!=AutomaticDownloadState.Allowed)tab.AutomaticDownloads=AutomaticDownloadState.First;
            tab.DownloadQuestions=0;tab.DialogCount=0;tab.DialogsBlocked=false;tab.UserAction=false;
        }
        // A dialog of the previous document must not stand under the new address.
        foreach(var request in dialogRequests.Where(value=>value.Tab==tab && value.Kind!=ScriptDialogKind.BeforeUnload).ToArray())request.Complete(false);
    }
    // Browser commands start a load without a navigation identity. Page scripts
    // can start several downloads from one click, so one action counts once.
    private static void NoteUserAction(EngineTab tab,bool mainFrame,bool download,bool gesture) {
        if(mainFrame && !download && tab.Navigation==IntPtr.Zero){tab.UserAction=true;tab.BrowserLoad=tab.Loading || tab.Committed!="";}
        else if(mainFrame && !download && !tab.Loading)tab.BrowserLoad=false;
        if(gesture && Stopwatch.GetElapsedTime(tab.LastUserDownload)>TimeSpan.FromSeconds(1))tab.UserAction=true;
    }
    // True when the download may start now. Otherwise the listener was refused,
    // or is held for the user's answer.
    private bool AdmitDownload(EngineTab tab,IntPtr listener) {
        tab.DownloadUserStarted=tab.UserAction;
        if(tab.UserAction){tab.UserAction=false;tab.LastUserDownload=Stopwatch.GetTimestamp();return true;}
        var site=SiteOf(tab.Committed);
        if(tab.AutomaticDownloads==AutomaticDownloadState.First){tab.AutomaticDownloads=AutomaticDownloadState.Used;return true;}
        if(tab.AutomaticDownloads==AutomaticDownloadState.Allowed && tab.AutomaticDownloadSite==site)return true;
        // A page that withdraws its question again and again gets no more of them.
        if(tab.AutomaticDownloads==AutomaticDownloadState.Blocked || DownloadPermissionRequested==null || tab.DownloadPermission==null && ++tab.DownloadQuestions>3){
            tab.PolicyNavigationIgnored=true;FileWK.WKFramePolicyListenerIgnore(listener);NavigationBlocked?.Invoke(tab,"Saker blocked more downloads from this page.");return false;
        }
        if(tab.DownloadPermission is {} pending){if(!pending.Add(listener))FileWK.WKFramePolicyListenerIgnore(listener);return false;}
        var request=new DownloadPermissionRequest(tab,site,(done,allowed)=>{
            if(done.Tab.DownloadPermission==done)done.Tab.DownloadPermission=null;
            if(allowed!=true)done.Tab.PolicyNavigationIgnored=true;
            if(allowed is not {} answer)return;
            done.Tab.AutomaticDownloads=answer?AutomaticDownloadState.Allowed:AutomaticDownloadState.Blocked;done.Tab.AutomaticDownloadSite=done.Site;done.Tab.DownloadQuestions=0;
            if(answer){done.Tab.DownloadUserStarted=false;BeginDownloadNavigation(done.Tab);}
        });
        request.Add(listener);tab.DownloadPermission=request;DownloadPermissionRequested(request);return false;
    }
    private static void CancelDownloadPermission(EngineTab tab)=>tab.DownloadPermission?.Complete(null);
    private static string InsecureDownloadText(string site)=>"HTTPS-only mode is on, and "+site+" sends this file over HTTP.";
    private void AddDownload(BrowserDownload item) {
        downloads.Add(item);while(downloads.Count>100 && downloads.FirstOrDefault(value=>!value.IsActive && !value.IsPaused) is {} old)downloads.Remove(old);
    }
    // Lists the refused file. Only a download the user started also asks.
    private void RefuseInsecureDownload(EngineTab tab,string address,string method,bool userStarted) {
        var url=new Uri(address);
        var item=new BrowserDownload {Id=Interlocked.Increment(ref nextDownloadId),Host=this,OriginTab=new(tab),OriginPage=tab.Page,OriginGeneration=tab.DocumentGeneration,
            Url=address.Length<=8192?address:"",Name=DownloadFileName.From(Uri.UnescapeDataString(url.AbsolutePath)),RequestMethod=method,SourceScheme=url.Scheme,UserStarted=userStarted,Site=SiteOf(tab.Committed),
            InsecureHost=url.IdnHost,Status="Failed",Error=InsecureDownloadText(url.IdnHost)};
        AddDownload(item);NotifyDownload(item);if(userStarted)InsecureDownloadRequested?.Invoke(item);
    }
    // For an address that a running download reached. Takes over the WKURL.
    private bool RefuseInsecureStep(BrowserDownload item,IntPtr url) {
        if(url==IntPtr.Zero)return false;
        string text;try{text=WK.TakeString(WK.WKURLCopyString(url));}finally{WK.WKRelease(url);}
        if(!Uri.TryCreate(text,UriKind.Absolute,out var address) || !InsecureAddress(address))return false;
        item.InsecureHost=address.IdnHost;
        // The engine can drop a refused download without saying so.
        downloadDispatcher.TryEnqueue(()=>CancelDownload(item));return true;
    }
    // The user accepted plain HTTP from this host, until Saker quits.
    internal Task<bool> AllowInsecureDownloadAsync(BrowserDownload item) {
        if(!CurrentDownload(item) || item.InsecureHost is not {} site)return Task.FromResult(false);
        insecureHosts.Add(site);item.InsecureHost=null;
        return item.IsPaused?Task.FromResult(ResumeDownload(item)):RetryDownloadAsync(item);
    }
    internal void CancelAllFileExchange() {
        foreach(var request in fileRequests.ToArray())request.Complete(null);
        foreach(var download in downloads.Where(value=>value.IsActive).ToArray()){if(download.Transfer!=null)StopTransferKeepingPart(download);else CancelDownload(download);}
    }
    private static string ExternalProtocolSourceDescription(EngineTab tab,IntPtr action,string redirectedBy)
    {
        var source=SourceOrigin(action);
        var text=source!=null?"Initiating frame: "+source:ExternalProtocolRequest.MainPageOrigin(tab.Committed);
        // The site that answered with this address is not the one with the link.
        return redirectedBy.Length==0 || redirectedBy==source?text:"Sent by: "+redirectedBy+Environment.NewLine+text;
    }
    // The origin of the frame that started a navigation, or null when unknown.
    internal static string? SourceOrigin(IntPtr action)
    {
        IntPtr frame=IntPtr.Zero,origin=IntPtr.Zero;
        try{
            if(action==IntPtr.Zero || !FileWK.SupportsSourceFrameInfo)return null;
            frame=FileWK.WKNavigationActionCopyExtensionSourceFrameInfoV1(action);
            if(frame==IntPtr.Zero)return null;
            origin=WK.WKFrameInfoCopySecurityOrigin(frame);
            if(origin!=IntPtr.Zero){var text=WK.TakeString(WK.WKSecurityOriginCopyToString(origin));if(text.Length<=2048 && !text.Any(char.IsControl) && Uri.TryCreate(text,UriKind.Absolute,out var value) && value.UserInfo.Length==0)return value.GetLeftPart(UriPartial.Authority);}
        }catch{ }
        finally{if(origin!=IntPtr.Zero)WK.WKRelease(origin);if(frame!=IntPtr.Zero)WK.WKRelease(frame);}
        return null;
    }
    private void DisposeFileExchange() {
        CancelAllFileExchange();
        RetireBrowserDownloadStarts();
        // Shutdown runs outside native download callbacks. Cancel has its own
        // static rooted completion; detach per-download delegates and release
        // host-owned refs now even if cancellation replies outlive the window.
        foreach(var download in downloads.ToArray())ReleaseDownload(download);
    }
    // The context menu and Retry are the user's own; the page's downloads say so themselves.
    private void ReceiveDownload(EngineTab tab,IntPtr native,bool userStarted=true) {
        if(native==IntPtr.Zero || downloads.Any(value=>value.Native==native))return;
        if(disposed){FileWK.WKDownloadCancel(native,IntPtr.Zero,downloadCancelled);return;}
        if(downloads.Count(value=>value.IsActive)>=32){FileWK.WKDownloadCancel(native,IntPtr.Zero,downloadCancelled);return;}
        BrowserDownload? item=null;
        try {
            item=new BrowserDownload {Id=Interlocked.Increment(ref nextDownloadId),Host=this,Native=WK.WKRetain(native),OriginTab=new(tab),OriginPage=tab.Page,OriginGeneration=tab.DocumentGeneration,UserStarted=userStarted,Site=SiteOf(tab.Committed)};
            var address="";
            var request=FileWK.WKDownloadCopyRequest(native);
            try {
                item.RequestMethod=WK.TakeString(FileWK.WKURLRequestCopyHTTPMethod(request));
                var url=FileWK.WKURLRequestCopyURL(request);
                try{item.SourceScheme=WK.TakeString(FileWK.WKURLCopyScheme(url));if(item.SourceScheme!="data"){address=WK.TakeString(WK.WKURLCopyString(url));if(address.Length<=8192)item.Url=address;}}
                finally{if(url!=IntPtr.Zero)WK.WKRelease(url);}
            }finally{if(request!=IntPtr.Zero)WK.WKRelease(request);}
            if(Uri.TryCreate(address,UriKind.Absolute,out var start) && InsecureAddress(start)){
                FileWK.WKDownloadCancel(native,IntPtr.Zero,downloadCancelled);WK.WKRelease(item.Native);item.Native=IntPtr.Zero;
                RestoreAfterDownload(tab);RefuseInsecureDownload(tab,address,item.RequestMethod,userStarted);return;
            }
            var current=item;
            item.Redirected=(download,response,next,info)=>{try {
                return !RefuseInsecureStep(current,FileWK.WKURLRequestCopyURL(next));
            }catch(Exception error){Log.Write("Download redirect: "+error.GetType().Name);return false;}};
            item.Destination=(download,response,suggested,info)=>{try {
                if(RefuseInsecureStep(current,FileWK.WKURLResponseCopyURL(response)))return IntPtr.Zero;
                var expected=FileWK.WKURLResponseGetExpectedContentLength(response);
                current.Expected=expected is 0 or uint.MaxValue ? -1 : expected;
                return ChooseDownloadDestination(current,WK.BorrowedString(suggested));
            }catch(Exception error){Log.Write("Download destination callback: "+error.GetType().Name);return IntPtr.Zero;}};
            item.Written=(download,bytes,total,expected,info)=> {try {
                current.MarkEarly();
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
            var callbacks=new IntPtr[6];callbacks[0]=Marshal.GetFunctionPointerForDelegate(item.Redirected);callbacks[2]=Marshal.GetFunctionPointerForDelegate(item.Destination);callbacks[3]=Marshal.GetFunctionPointerForDelegate(item.Written);callbacks[4]=Marshal.GetFunctionPointerForDelegate(item.Finished);callbacks[5]=Marshal.GetFunctionPointerForDelegate(item.Failed);
            var client=new FileWK.DownloadClient {Version=0,Callbacks=callbacks};FileWK.WKDownloadSetClient(native,ref client);
            AddDownload(item);
            // Downloads are independent of the originating page after handoff.
            RestoreAfterDownload(tab);
            NotifyDownload(item);
        }catch(Exception error){Log.Write("Download initialization: "+error.GetType().Name);if(item!=null)CompleteDownload(item,"Failed","Could not initialize download");}
    }
    private IntPtr ChooseDownloadDestination(BrowserDownload item,string suggested) {
        try {
            if(disposed || !item.IsActive)return IntPtr.Zero;
            var directory=Path.GetFullPath(string.IsNullOrWhiteSpace(DownloadDirectory)?FileWK.DownloadsDirectory():DownloadDirectory);Directory.CreateDirectory(directory);
            var leaf=DownloadFileName.From(suggested);var extension=Path.GetExtension(leaf);
            var path=Path.Combine(directory,leaf);var suffix=1;
            while(File.Exists(path) || Directory.Exists(path) || downloads.Any(value=>value!=item && StringComparer.OrdinalIgnoreCase.Equals(value.FilePath,path)))path=Path.Combine(directory,Path.GetFileNameWithoutExtension(leaf)+" ("+(suffix++)+")"+extension);
            // The internet mark must go on the file that Windows really creates.
            if(path!=Path.GetFullPath(path))throw new IOException("The file name is not usable");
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
            var insecure=status!="Completed"?item.InsecureHost:null;
            if(insecure!=null){status="Failed";error=InsecureDownloadText(insecure);}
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
                }catch{item.Error="Saved, but the file's size couldn't be read";}
                try{BrowserDownload.MarkFromInternet(item.FilePath);item.TrustMetadataWritten=true;}
                catch {item.Error="Saved, but the file couldn't be marked as downloaded from the internet";}
            }
            NotifyDownload(item);
            if(insecure!=null && item.UserStarted)InsecureDownloadRequested?.Invoke(item);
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
