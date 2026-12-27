using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using SakerBrowser.Extensions;
namespace SakerBrowser;
internal sealed partial class EngineTab
{
    internal int Id;
    internal IntPtr View,Page,Navigation;
    // Captured once when the native view is created. Keyboard matching uses
    // this HWND without querying WebKit reentrantly from its window procedure.
    internal IntPtr NativeViewWindow;
    // Set from the actual creation API, not from the layered HWND probe.
    // Only offscreen views have a GDI backing store to present after repaint.
    internal bool UsesOffscreenRendering;
    internal bool Closed,Loading,Stopped,Editing;
    // Created for a page's own window.open or link, so that page can write into it.
    internal bool OpenedByPage {get;init;}
    internal string Title="New tab",Committed="",Pending="",Draft="",Error="",FailedUrl="";
    internal WK.NavigationChanged? Started,CommittedCallback,Finished;
    internal WK.NavigationFailed? Failed;
    internal WK.NavigationFailed? DiagnosticProvisionalFailed,DiagnosticCommittedFailed;
    internal WK.SameDocumentChanged? SameDocument;
    internal WK.TakeFocus? TakeFocusCallback;
    internal bool FindOpen;
    internal string FindQuery="",FindResult="idle";
    internal uint? FindMatchCount;
    internal long FindRevision,FindCompletedRevision,FindDocumentRevision;
    internal double Zoom=1;
    internal WK.FindFound? Found,Counted;
    internal WK.FindMissing? NotFound;
    internal FindRequest? ActiveFind,QueuedFind;
}
internal sealed record FindRequest(string Query,bool Backward,long Revision,long DocumentRevision,long IssuedTimestamp=0);

// Owned, memory-only native session snapshot. The window's bounded closed-tab
// stack must Dispose popped/evicted entries and all entries at window teardown.
// Use capture/restore/disposal on the same UI thread as the owning host.
internal sealed class ClosedTabSnapshot : IDisposable
{
    private IntPtr state;
    internal WebKitHost Owner {get;}
    internal string Url {get;}
    internal string Title {get;}
    internal double Zoom {get;}
    internal bool HasNavigableState {get;}
    internal bool Pinned {get;}
    internal int ExtensionTabId {get;}
    internal int? ExtensionOpenerTabId {get;}
    internal bool AudioMuted {get;set;}
    internal string? BrowserFileIntentUrl {get;}
    internal string? PendingUrl {get;init;}
    internal IntPtr State => state!=IntPtr.Zero ? state : throw new ObjectDisposedException(nameof(ClosedTabSnapshot));
    internal ClosedTabSnapshot(WebKitHost owner,IntPtr state,string url,string title,double zoom,bool hasNavigableState,bool pinned=false,int extensionTabId=0,int? extensionOpenerTabId=null,bool audioMuted=false,string? browserFileIntentUrl=null)
    {Owner=owner;this.state=state;Url=url;Title=title;Zoom=zoom;HasNavigableState=hasNavigableState;Pinned=pinned;ExtensionTabId=extensionTabId;ExtensionOpenerTabId=extensionOpenerTabId;AudioMuted=audioMuted;BrowserFileIntentUrl=BrowserFileNavigation.IntentFor(url,browserFileIntentUrl);}
    public void Dispose() {var owned=Interlocked.Exchange(ref state,IntPtr.Zero);if(owned!=IntPtr.Zero)WK.WKRelease(owned);}
}
internal sealed partial class WebKitHost : IDisposable
{
    private int navigationFailureDiagnosticCount;
    private static string? nativeDirectory;
    private static IntPtr nativeModule;
    private static bool resolverInstalled;
    private readonly IntPtr container;
    private readonly IntPtr window;
    private readonly IntPtr context,store,preferences;
    private readonly List<EngineTab> tabs=[];
    private readonly Action<EngineTab> changed;
    private readonly NativeWindow.SubclassProc subclass;
    private readonly NativeWindow.SubclassProc chromeMenuSubclass;
    private static readonly UIntPtr ChromeMenuSubclassId=(UIntPtr)0x574B4D44u;
    private bool chromeMenuSubclassInstalled,chromeMenuWindowDestroyed;
    // WinUI interop still needs an opaque redirected child for WebKit's GDI
    // fallback, including a plain page before accelerated composition. Keep
    // that surface independent of the old hide/show/synthetic-size diagnostic.
    private readonly string nativeProbe=Environment.GetEnvironmentVariable("WEBKIT_NATIVE_PROBE") ?? "layered";
    private static bool IsOffscreenActionPopup(bool extensionPage,IntPtr surfaceParent,ExtensionPagePurpose purpose)=>extensionPage && surfaceParent!=IntPtr.Zero && purpose==ExtensionPagePurpose.ActionPopup;
    private bool NeedsLayeredView(EngineTab tab)=>tab.UsesOffscreenRendering || nativeProbe is "layered" or "layered-view";
    private bool LegacyViewRefresh=>nativeProbe is "show-refresh" or "layered-view";
    private readonly Dictionary<IntPtr,int> paintCounts=[];
    internal Func<uint,bool,bool,bool,bool>? Shortcut;
    internal Action<EngineTab>? ContentFocused;
    internal Action<EngineTab,bool>? FocusTraversal;
    internal Action? DismissChromeMenusRequested;
    internal EngineTab? Selected {get;private set;}
    private int nextId,width=1,height=1,viewportX,viewportY;
    private double scale=1;
    private bool disposed,oleInitialized,boundsVisible;
    private ExtensionHostBridge? extensionBridge;
    internal void RequireExtensionCreationWork(){if(extensionBridge==null)throw new UnauthorizedAccessException();extensionBridge.RequireCurrentCreationWork();}
    internal bool SupportsNativeExtensionCreation=>extensionBridge?.NativeCreationAdmitted==true;
    internal NativeCreationState ExtensionCreationState=>extensionBridge?.CreationState??NativeCreationState.Failed;
    internal string ExtensionAdapterStatus=>extensionBridge?.LastAdapterStatus??"No extension adapter status received";
    internal IntPtr WebsiteDataStore=>store;
    private bool nativeContentSuppressed;
    private bool nativeContentInputSuppressed;
    private bool nativeContentInputRequested;
    private uint chromeDismissButtons;
    internal bool NativeContentInputSuppressed {
        get=>nativeContentInputSuppressed;
        set {
            if(disposed || chromeMenuWindowDestroyed)return;
            nativeContentInputRequested=value;UpdateNativeContentInputState();
        }
    }
    private void UpdateNativeContentInputState()
    {
        // Closed can run synchronously inside the dismissal callback. Retain a
        // separate gesture latch until every captured button has come up. The
        // child remains enabled/visible: its known message route consumes input
        // before WebKit, rather than guessing where a disabled child's hit goes.
        var suppressed=nativeContentInputRequested || chromeDismissButtons!=0;
        if(disposed || chromeMenuWindowDestroyed || nativeContentInputSuppressed==suppressed)return;
        nativeContentInputSuppressed=suppressed;
    }
    internal bool NativeContentSuppressed {
        get=>nativeContentSuppressed;
        set {if(disposed)return;nativeContentSuppressed=value;UpdateVisibility();OverlayChanged?.Invoke();}
    }
    internal Action? OverlayChanged;
    // Top-level windows of extension pages, which Windows keeps above the main window.
    internal IntPtr[] ExtensionWindowHandles()=>tabs.Where(tab=>!tab.Closed && tab.ExtensionSurfaceParent!=IntPtr.Zero).Select(tab=>NativeWindow.GetParent(tab.ExtensionSurfaceParent)).Where(handle=>handle!=IntPtr.Zero && handle!=window).Distinct().ToArray();
    internal const double MinZoom=0.25,MaxZoom=5.0;
    private const uint MaximumFindMatches=10000;
    internal WebKitHost(IntPtr window,string runtime,Action<EngineTab> stateChanged,ExtensionManager? extensions=null,string? profileDirectory=null,ExtensionFrameProductionOptions? privateFrames=null,ExtensionRootPolicyOptions? originalPolicies=null)
    {
        extensionWebsiteDataRoot=profileDirectory==null?null:Path.Combine(Path.GetFullPath(profileDirectory),"ExtensionWebsiteData");
        if(extensionWebsiteDataRoot!=null)extensions?.RemoveOrphanedWebsiteData(extensionWebsiteDataRoot);
        changed=tab=> {ChromeNotificationCount++;try {stateChanged(tab);}finally {ActivityChanged?.Invoke();}};subclass=NativeMessage;chromeMenuSubclass=ChromeMenuMessage;this.window=window;
        if(!resolverInstalled) {
            nativeDirectory=Path.GetFullPath(runtime);
            NativeLibrary.SetDllImportResolver(typeof(WK).Assembly,ResolveEngine);resolverInstalled=true;
        } else if(!StringComparer.OrdinalIgnoreCase.Equals(nativeDirectory,Path.GetFullPath(runtime)))throw new InvalidOperationException("A different WebKit runtime is already loaded in this process");
        // WinUI initializes a STA; OLE initialization additionally enables native
        // WebKit clipboard/drag-drop services. Balance even S_FALSE on teardown.
        var oleResult=NativeWindow.OleInitialize(IntPtr.Zero);
        if(oleResult<0)Marshal.ThrowExceptionForHR(oleResult);oleInitialized=true;
        try {
        container=NativeWindow.CreateContainer(window);
        // The live page subclass consumes the dismissal down before WebKit.
        // This dedicated top-level subclass owns the captured up/cancel path;
        // its viewport fallback never handles XAML or page keyboard routing.
        if(!NativeWindow.SetWindowSubclass(window,chromeMenuSubclass,ChromeMenuSubclassId,IntPtr.Zero))throw new Win32Exception(Marshal.GetLastWin32Error(),"Could not install native menu dismissal bridge");
        chromeMenuSubclassInstalled=true;
        // Optional development probes keep composition hypotheses separate from
        // the default host. They never change global desktop/display settings.
        if(nativeProbe=="layered-container")MakeLayered(container);
        if(nativeProbe=="clip-children") {
            NativeWindow.SetWindowLongPtr(window,-16,new IntPtr(NativeWindow.GetWindowLongPtr(window,-16).ToInt64()|NativeWindow.ClipChildren));
            NativeWindow.SetWindowPos(window,IntPtr.Zero,0,0,0,0,0x1|0x2|0x4|0x10|0x20);
        }
        Log.Write("Native composition probe="+(nativeProbe=="" ? "none" : nativeProbe));
        if(PrivateWindowSettings.Active)store=WKWebsiteDataStoreCreateNonPersistentDataStore();
        else{var dataConfig=WK.WKWebsiteDataStoreConfigurationCreate();
        try {if(profileDirectory!=null)ProfileWebsiteData.Configure(dataConfig,profileDirectory);store=WK.WKWebsiteDataStoreCreateWithConfiguration(dataConfig);} finally {WK.WKRelease(dataConfig);}}
        var config=WK.WKContextConfigurationCreate();
        try {
            if(extensions!=null && !ExtensionHostBridge.ConfigureContextConfiguration(config,Path.Combine(AppContext.BaseDirectory,"FluentExtensionAdapter.dll")))Log.Write("Extension adapter unavailable; local packages remain inactive");
            context=WK.WKContextCreateWithConfiguration(config);
            if(extensions!=null && File.Exists(Path.Combine(AppContext.BaseDirectory,"FluentExtensionAdapter.dll")))extensionBridge=new ExtensionHostBridge(extensions,context,ExtensionCreationNative.TryCreate(nativeDirectory!,nativeModule),nativeModule);
        } finally {WK.WKRelease(config);}
        preferences=WK.WKPreferencesCreate();
        // This pin compiles the standard idle-deadline scheduler but defaults
        // its testable feature off. Enable the real engine implementation for
        // ordinary and packaged pages; no timer-based extension polyfill.
        var idleFeature=WK.WKStringCreateWithUTF8CString(Encoding.UTF8.GetBytes("RequestIdleCallbackEnabled\0"));
        try{WK.WKPreferencesSetExperimentalFeatureForKey(preferences,true,idleFeature);}finally{WK.WKRelease(idleFeature);}
        ConfigureWebFeatures();
        ConfigureBrowserInputPickerPreferences();
        ConfigureProductionPrivateFramePreferences(preferences,extensions,privateFrames);
        if(privateFrameOptions!=null)InstallNativeInvalidMessageDiagnostics();
        if(extensionBridge!=null){extensionBridge.OwnedPageIsolation=OwnedExtensionPageIsIsolated;extensionBridge.PrivateViewInventory=PrivateViewRoots;extensionBridge.HoldUnretiredPage=HoldUnretiredPage;extensionBridge.UnretiredPageChanged=RefreshUnretiredPage;}
        if(extensionBridge?.SupportsAuthenticatedOwnedPages==true)extensionNetworkBroker=ExtensionNetworkBrokerNative.TryCreate(nativeModule,NetworkBrokerEvent);
        if(extensionNetworkBroker!=null)extensionHTTPAuthentication=ExtensionHTTPAuthenticationNative.TryCreate(nativeModule,HTTPAuthenticationEvent);
        ConfigureOriginalExtensionPolicies(runtime,extensions,originalPolicies);
        if(extensions!=null)extensionResourceScheme=ExtensionResourceSchemeRuntime.TryCreate(extensions,nativeModule,extensionOriginalPolicies);
        if(extensions!=null && extensionBridge!=null)extensionRuntime=new ExtensionRuntimeCoordinator(this,extensions,extensionBridge);
        InitializeProductionPrivateFrames(extensions);
        Log.Write("WebKit loaded from "+nativeDirectory+"; separate native clipping container created");
        } catch {Dispose();throw;}
    }
    private static IntPtr ResolveEngine(string name,Assembly assembly,DllImportSearchPath? path)
    {
        if(!name.Equals("WebKit2.dll",StringComparison.OrdinalIgnoreCase))return IntPtr.Zero;
        if(nativeModule!=IntPtr.Zero)return nativeModule;
        // Scope dependency lookup to the pinned engine module directory plus safe
        // default directories. Never change WinUI's process-wide DLL search path.
        nativeModule=NativeWindow.LoadLibraryExW(Path.Combine(nativeDirectory!,"WebKit2.dll"),IntPtr.Zero,0x100|0x1000);
        if(nativeModule==IntPtr.Zero)throw new Win32Exception(Marshal.GetLastWin32Error(),"Could not load pinned WebKit engine");
        return nativeModule;
    }
    internal EngineTab CreateTab(string url,bool browserFileIntent=false)
    {
        var tab=CreateTabCore();
        try {Navigate(tab,url,browserFileIntent:browserFileIntent);return tab;}catch {CloseTab(tab);throw;}
    }
    private readonly HashSet<int> reservedSessionTabIds=[];
    internal int ReserveExtensionTabId(){ObjectDisposedException.ThrowIf(disposed,this);var id=checked(++nextId);reservedSessionTabIds.Add(id);return id;}
    internal void ReleaseReservedExtensionTabId(int id)=>reservedSessionTabIds.Remove(id);
    internal void RetainReservedExtensionTabId(int id){ObjectDisposedException.ThrowIf(disposed,this);if(tabs.Any(tab=>!tab.Closed && tab.ExtensionTabId==id))throw new InvalidOperationException("The logical tab ID already has a native page.");reservedSessionTabIds.Add(id);}
    internal EngineTab CreateDeferredTab()=>CreateTabCore(select:false);
    internal EngineTab CreateDeferredTab(int reservedExtensionTabId)
    {
        if(!reservedSessionTabIds.Contains(reservedExtensionTabId))throw new InvalidOperationException("The logical tab ID is not reserved.");
        var tab=CreateTabCore(select:false,extensionTabId:reservedExtensionTabId);reservedSessionTabIds.Remove(reservedExtensionTabId);return tab;
    }
    private EngineTab CreateTabCore(IntPtr suppliedConfiguration=default,bool select=true,bool extensionPage=false,int extensionTabId=0,IntPtr surfaceParent=default,IntPtr extensionStore=default,int extensionWindowId=1,ExtensionPagePurpose extensionPurpose=ExtensionPagePurpose.ActionPopup,PrivateViewFamily? privateFamily=null)
    {
        ObjectDisposedException.ThrowIf(disposed,this);
        var previousFocus=select ? IntPtr.Zero : NativeWindow.GetFocus();
        if(privateFamily!=null && (!extensionPage || suppliedConfiguration!=IntPtr.Zero || privateFamily.Store!=extensionStore))throw new UnauthorizedAccessException("Invalid private view family.");
        var tab=new EngineTab {Id=checked(++nextId),IsExtensionHost=extensionPage,OpenedByPage=suppliedConfiguration!=IntPtr.Zero && !extensionPage,ExtensionSurfaceParent=surfaceParent,ExtensionPurpose=extensionPurpose,ExtensionWindowId=extensionPage?extensionWindowId:1,
            PrivateViewOwner=privateFamily?.Owner,PrivateViewLease=privateFamily?.Lease,PrivateViewStore=privateFamily?.Store??IntPtr.Zero,PrivateViewRole=privateFamily?.Role,ExtensionOwnerId=privateFamily?.Owner.Id};
        // An owned browser popup/tab consumes an explicit reserved logical ID;
        // other privileged pages remain outside ordinary tab registration.
        tab.ExtensionTabId=extensionTabId>0 ? extensionTabId : extensionPage ? -1 : tab.Id;
        using var creation=extensionBridge?.ReserveCreationPage(extensionPage,tab.ExtensionTabId,extensionWindowId);
        var config=suppliedConfiguration==IntPtr.Zero ? WK.WKPageConfigurationCreate() : suppliedConfiguration;
        try {
            if(suppliedConfiguration==IntPtr.Zero){WK.WKPageConfigurationSetContext(config,context);WK.WKPageConfigurationSetWebsiteDataStore(config,extensionStore==IntPtr.Zero?store:extensionStore);WK.WKPageConfigurationSetPreferences(config,preferences);if(!extensionPage)SetDefaultPagePolicies(config);}
            if(privateFamily!=null){var related=PrivateViewAnchor(privateFamily);if(related!=IntPtr.Zero)PrivateViewNative.WKPageConfigurationSetRelatedPage(config,related);}
            // The complete native plan/role exists before initial frame creation,
            // including an engine-supplied related configuration.
            creation?.Bind(config);
            var viewRect=new WK.Rect {Right=tab.IsMainBrowserSurface?width:1,Bottom=tab.IsMainBrowserSurface?height:1};
            var viewParent=surfaceParent==IntPtr.Zero?container:surfaceParent;
            if(IsOffscreenActionPopup(extensionPage,surfaceParent,extensionPurpose)){
                // A layered child consumes WebKit's GDI bitmap presentation.
                // Keep GPU layer composition, but choose its offscreen result
                // before native page creation. A related live background page
                // can cause CreateWebPage inside WKViewCreate, so the existing
                // post-create setter is too late for this presentation mode.
                if(nativeModule==IntPtr.Zero || !NativeLibrary.TryGetExport(nativeModule,"WKViewCreateWithOffscreenRenderingV1",out _))
                    throw new NotSupportedException("Extension popup rendering is unavailable in this browser build.");
                tab.View=WK.WKViewCreateWithOffscreenRenderingV1(viewRect,config,viewParent);
                tab.UsesOffscreenRendering=true;
            } else tab.View=WK.WKViewCreate(viewRect,config,viewParent);
        } finally {if(suppliedConfiguration==IntPtr.Zero)WK.WKRelease(config);}
        if(tab.View==IntPtr.Zero)throw new InvalidOperationException("WKViewCreate returned null");
        try {
        tab.Page=WK.WKViewGetPage(tab.View);if(creation!=null)creation.Complete(tab.Page);else extensionBridge?.TrackUnboundCreationPage(tab.Page,extensionPage);WK.WKViewSetIsInWindow(tab.View,true);
        ConfigureWebsiteBrowserIdentity(tab);
        if(!extensionPage)extensionBridge?.RegisterTab(tab.Page,tab.ExtensionTabId);
        if(!extensionPage)extensionResourceScheme?.AttachPage(tab.Page);
        if(!extensionPage)AttachNetworkBroker(tab);
        Attach(tab);tabs.Add(tab);AttachPictureInPicture(tab);AttachDOMFullscreen(tab);
        if(!extensionPage)AttachProductionPrivateFrames(tab);
        var hwnd=WK.WKViewGetWindow(tab.View);
        tab.NativeViewWindow=hwnd;
        if(!NativeWindow.SetWindowSubclass(hwnd,subclass,(UIntPtr)1,IntPtr.Zero))throw new Win32Exception(Marshal.GetLastWin32Error(),"Could not install native browser shortcut bridge");
        if(NeedsLayeredView(tab))MakeLayered(hwnd);
        WK.WKPageSetCustomBackingScaleFactor(tab.Page,scale);if(select)Select(tab);else WK.ShowWindow(hwnd,0);
        // WKView creation may claim Win32 focus even for a hidden background
        // page. Preserve the live page/XAML edit that owned keyboard input.
        if(!select && previousFocus!=IntPtr.Zero)WK.SetFocus(previousFocus);
        Log.Write("Tab created id="+tab.Id);return tab;
        } catch {CloseTab(tab);throw;}
    }
    private static void MakeLayered(IntPtr hwnd)
    {
        NativeWindow.SetWindowLongPtr(hwnd,-20,new IntPtr(NativeWindow.GetWindowLongPtr(hwnd,-20).ToInt64()|0x80000));
        if(!NativeWindow.SetLayeredWindowAttributes(hwnd,0,255,2))throw new Win32Exception(Marshal.GetLastWin32Error(),"Layered-child diagnostic failed");
        Log.Write("Layered alpha255 diagnostic applied "+NativeWindow.Describe(hwnd));
    }
    private void Attach(EngineTab tab)
    {
        tab.Started=(p,n,u,i)=>Safe(tab,()=> {
            // A queued start for a cancelled navigation must not revive loading.
            // A fresh link click has a new navigation identity and resumes normally.
            if(tab.Stopped && (n==IntPtr.Zero || n==tab.Navigation))return;
            RetireDOMFullscreen(tab);ClosePictureInPicture(tab);tab.DocumentGeneration++;CancelTabRequests(tab,"Navigation changed");tab.RendererTerminated=false;tab.FileDownloadNavigation=false;tab.PolicyNavigationIgnored=false;
            InvalidateFindForNavigation(tab);
            ApplyDarkPage(tab);tab.Stopped=false;tab.Navigation=n;tab.Loading=true;tab.Error="";tab.InsecureFallback=null;
            var active=WK.ActiveUrl(p);if(active!="")tab.Pending=active;changed(tab);
        });
        // A page the engine could not retire may not get a document (OF3): a commit
        // that arrives after the refusal is stopped and not shown (nor reported to
        // extensions, OF7). The engine has made the document anyway, so the tab is
        // closed (queued, OF3 option c). A commit after Stop still changed the page,
        // so the shown address must change too.
        tab.CommittedCallback=(p,n,u,i)=>Safe(tab,()=> {if(Stale(tab,n))return;if(Unretired(tab)){WK.WKPageStopLoading(tab.Page);Log.Write("Commit refused for a page that could not be retired tab="+tab.Id);QueueRefusedTabClose(tab);changed(tab);return;}ReadCommittedUrl(tab,p);ForgetWebsiteDocument(tab);ApplyDarkPage(tab);tab.UpgradedFrom=null;tab.Pending=tab.Committed;tab.Title=Fallback(tab.Committed);AttachDOMFullscreen(tab);Log.Write("Commit tab="+tab.Id);changed(tab);});
        tab.Finished=(p,n,u,i)=>Safe(tab,()=> {if(Stale(tab,n) || tab.RendererTerminated)return;if(Unretired(tab)){changed(tab);return;}tab.Loading=false;AttachDOMFullscreen(tab);changed(tab);});
        tab.Failed=(p,n,e,u,i)=>Safe(tab,()=> {
            if(Stale(tab,n) || tab.RendererTerminated)return;
            // A held tab runs no load of its own: a failure is one that was stopped
            // or refused while the hold waits, and must not end the shown hold.
            if(startupNavigations.ContainsKey(tab)){changed(tab);return;}
            tab.Loading=false;
            if((tab.FileDownloadNavigation || tab.PolicyNavigationIgnored) && WK.WKErrorGetErrorCode(e)==102){tab.Pending=tab.Committed;tab.Error="";changed(tab);return;}
            if(tab.Stopped) {changed(tab);return;}
            tab.FailedUrl=tab.Pending;var domain=WK.TakeString(WK.WKErrorCopyDomain(e));var code=WK.WKErrorGetErrorCode(e);tab.Error=LoadErrorText(domain,code,tab.FailedUrl,WK.TakeString(WK.WKErrorCopyLocalizedDescription(e)));ExplainFailedUpgrade(tab);ExplainCertificate(tab,domain,code);
            Log.Write("Navigation failed tab="+tab.Id+" code="+code);changed(tab);
        });
        // The refused document of an unretired page changes no tab state (OF10).
        tab.SameDocument=(p,n,t,u,i)=>Safe(tab,()=> {if(Unretired(tab))return;ReadCommittedUrl(tab,p);changed(tab);});
        tab.Terminated=(p,reason,i)=>Safe(tab,()=>{ClosePictureInPicture(tab);RetireTabPresentation(tab);RendererEnded(tab,p,reason);});
        var ptr=new IntPtr[22];ptr[3]=Marshal.GetFunctionPointerForDelegate(tab.Started);ptr[5]=Marshal.GetFunctionPointerForDelegate(tab.Failed);ptr[6]=Marshal.GetFunctionPointerForDelegate(tab.CommittedCallback);ptr[7]=Marshal.GetFunctionPointerForDelegate(tab.Finished);ptr[8]=ptr[5];ptr[11]=Marshal.GetFunctionPointerForDelegate(tab.SameDocument);ptr[21]=Marshal.GetFunctionPointerForDelegate(tab.Terminated);
        AttachExtensionWebNavigation(tab,ptr);
        AttachNavigationFailureDiagnostics(tab,ptr);
        AttachDownloadNavigation(tab,ptr);
        // Leave ordinary Tab editing/navigation to WebKit. It calls takeFocus
        // only when its own focus traversal reaches the document boundary.
        tab.TakeFocusCallback=(p,direction,i)=>Safe(tab,()=>{if(!tab.IsMainBrowserSurface)tab.ExtensionFocusTraversal?.Invoke(direction==0);else FocusTraversal?.Invoke(tab,direction==0);});
        var uiPointers=new IntPtr[64];uiPointers[3]=Marshal.GetFunctionPointerForDelegate(tab.TakeFocusCallback);
        AttachWebsiteClients(tab,uiPointers);
        AttachWebsitePermissionClients(tab,uiPointers);
        AttachBrowserPrintingClient(tab,uiPointers);
        AttachFileWebsiteClients(tab,uiPointers);
        AttachResourceActivity(tab,uiPointers);
        var uiClient=new WK.UIClient {Version=7,Callbacks=uiPointers};WK.WKPageSetPageUIClient(tab.Page,ref uiClient);
        tab.Found=(p,q,count,i)=>Safe(tab,()=>CompleteFind(tab,p,WK.BorrowedString(q),count));
        tab.NotFound=(p,q,i)=>Safe(tab,()=>CompleteFind(tab,p,WK.BorrowedString(q),0));
        tab.Counted=(p,q,count,i)=>Safe(tab,()=>CompleteFind(tab,p,WK.BorrowedString(q),count));
        var findClient=new WK.FindClient {Version=0,
            DidFindString=Marshal.GetFunctionPointerForDelegate(tab.Found),
            DidFailToFindString=Marshal.GetFunctionPointerForDelegate(tab.NotFound),
            DidCountStringMatches=Marshal.GetFunctionPointerForDelegate(tab.Counted)};
        WK.WKPageSetPageFindClient(tab.Page,ref findClient);
        AttachStateClient(tab);
        AttachPageTools(tab);
        AttachBrowserInputPickers(tab);
    }
    // When the new address cannot be read, never keep the previous site's address.
    private static void ReadCommittedUrl(EngineTab tab,IntPtr page)
    {
        tab.Committed="";
        try{tab.Committed=WK.CommittedUrl(page);}
        catch(Exception error){
            Log.Write("Committed address unavailable tab="+tab.Id+" "+error.GetType().Name);
            tab.Stopped=true;tab.Loading=false;tab.FailedUrl="";tab.Error="Saker could not read this page's address, so the page is not shown.";WK.WKPageStopLoading(tab.Page);
        }
    }
    private void AttachNavigationFailureDiagnostics(EngineTab tab,IntPtr[] callbacks)
    {
        if(tab.IsExtensionHost)return;
        // Keep the exact registered callback slot as the phase; a provisional
        // URL may already be cleared when WebKit invokes its failure client.
        // Root both delegates for the page lifetime and preserve the existing
        // extension/shell failure handler once, in its original order.
        var failed=tab.Failed!;
        tab.DiagnosticProvisionalFailed=(page,navigation,error,data,info)=>{TraceNavigationFailure(tab,page,navigation,error,"provisional");failed(page,navigation,error,data,info);};
        tab.DiagnosticCommittedFailed=(page,navigation,error,data,info)=>{TraceNavigationFailure(tab,page,navigation,error,"committed");failed(page,navigation,error,data,info);};
        callbacks[5]=Marshal.GetFunctionPointerForDelegate(tab.DiagnosticProvisionalFailed);
        callbacks[8]=Marshal.GetFunctionPointerForDelegate(tab.DiagnosticCommittedFailed);
    }
    private void TraceNavigationFailure(EngineTab tab,IntPtr page,IntPtr navigation,IntPtr error,string phase)
    {
        try{
            if(Interlocked.Increment(ref navigationFailureDiagnosticCount)>32)return;
            var domain=WK.TakeString(WK.WKErrorCopyDomain(error));
            // Unknown error domains cannot put arbitrary producer text in a
            // diagnostic. Known engine domains and the integer code suffice.
            domain=domain is "WebKitErrorDomain" or "WebKitNetworkError" or "WebKitPolicyError" or "CurlErrorDomain"?domain:"other";
            var code=WK.WKErrorGetErrorCode(error);
            Log.Write($"Navigation failure diagnostic v1 phase={phase} domain={domain} code={code} currentPage={page==tab.Page} stale={Stale(tab,navigation)} stopped={tab.Stopped} rendererTerminated={tab.RendererTerminated}");
            if(domain=="WebKitErrorDomain" && (code is 101 or 302) && page==tab.Page && !tab.IsExtensionHost && !tab.Closed && !Stale(tab,navigation))
                Log.Write("Main redirect diagnostic v1 "+ConsumeMainRedirectDiagnostic(tab,page));
        }catch{/* A diagnostic failure must not alter the original callback. */}
    }
    private void RequireLiveTab(EngineTab tab)
    {
        ObjectDisposedException.ThrowIf(disposed,this);
        if(tab.Closed || tab.Page==IntPtr.Zero || !tabs.Contains(tab))throw new InvalidOperationException("Tab does not belong to this live WebKit host");
    }
    internal void Find(EngineTab tab,string query,bool backward=false)
    {
        RequireLiveTab(tab);ArgumentNullException.ThrowIfNull(query);
        if(query.Length==0){
            tab.FindRevision++;tab.FindOpen=true;tab.FindQuery="";tab.FindResult="idle";tab.FindMatchCount=null;tab.QueuedFind=null;
            WK.WKPageHideFindUI(tab.Page);changed(tab);return;
        }
        if(query.Contains('\0'))throw new ArgumentException("Find query cannot contain a null character",nameof(query));
        tab.FindOpen=true;tab.FindQuery=query;tab.FindResult="searching";tab.FindMatchCount=null;tab.FindRevision++;
        var request=new FindRequest(query,backward,tab.FindRevision,tab.FindDocumentRevision);
        if(tab.ActiveFind!=null)tab.QueuedFind=request;else IssueFind(tab,request);
        changed(tab);
    }
    private void IssueFind(EngineTab tab,FindRequest request)
    {
        // V0 replies have query text, not request IDs. Serialize native requests
        // and coalesce pending edits so an old same-text reply cannot satisfy a
        // later command. A cancelled request remains owned until its reply drains.
        tab.ActiveFind=request with {IssuedTimestamp=Stopwatch.GetTimestamp()};
        var text=WK.WKStringCreateWithUTF8CString(Encoding.UTF8.GetBytes(request.Query+"\0"));
        if(text==IntPtr.Zero){tab.ActiveFind=null;throw new InvalidOperationException("Could not create native Find query");}
        try {
            var options=WK.FindCaseInsensitive|WK.FindWrapAround|WK.FindShowIndicator|WK.FindShowHighlight;
            if(request.Backward)options|=WK.FindBackwards;
            WK.WKPageFindString(tab.Page,text,options,MaximumFindMatches);
        } catch {tab.ActiveFind=null;throw;}
        finally {if(text!=IntPtr.Zero)WK.WKRelease(text);}
    }
    private void CompleteFind(EngineTab tab,IntPtr page,string query,uint count)
    {
        var request=tab.ActiveFind;
        if(page!=tab.Page || request==null || query!=request.Query)return;
        tab.ActiveFind=null;
        if(tab.FindOpen && tab.FindQuery==query && tab.FindRevision==request.Revision && tab.FindDocumentRevision==request.DocumentRevision) {
            tab.FindMatchCount=count;tab.FindResult=count==0 ? "not-found" : "found";tab.FindCompletedRevision=request.Revision;
            changed(tab);
        }
        var queued=tab.QueuedFind;tab.QueuedFind=null;
        if(queued!=null && tab.FindOpen && queued.Revision==tab.FindRevision && queued.DocumentRevision==tab.FindDocumentRevision)IssueFind(tab,queued);
    }
    internal void ClearFind(EngineTab tab)
    {
        RequireLiveTab(tab);tab.FindRevision++;tab.FindOpen=false;tab.FindQuery="";tab.FindResult="idle";tab.FindMatchCount=null;tab.QueuedFind=null;
        WK.WKPageHideFindUI(tab.Page);changed(tab);
    }
    private static void InvalidateFindForNavigation(EngineTab tab)
    {
        tab.FindDocumentRevision++;tab.FindRevision++;tab.QueuedFind=null;tab.FindMatchCount=null;
        tab.FindResult=tab.FindOpen && tab.FindQuery!="" ? "page-changed" : "idle";
        WK.WKPageHideFindUI(tab.Page);
    }
    internal double GetZoom(EngineTab tab)
    {
        RequireLiveTab(tab);return tab.Zoom=WK.WKPageGetPageZoomFactor(tab.Page);
    }
    internal double SetZoom(EngineTab tab,double factor)
    {
        RequireLiveTab(tab);if(!double.IsFinite(factor))throw new ArgumentOutOfRangeException(nameof(factor));
        WK.WKPageSetPageZoomFactor(tab.Page,Math.Clamp(factor,MinZoom,MaxZoom));
        tab.Zoom=WK.WKPageGetPageZoomFactor(tab.Page);changed(tab);return tab.Zoom;
    }
    internal ClosedTabSnapshot CaptureClosedTab(EngineTab tab)
    {
        RequireLiveTab(tab);
        if(tab.IsExtensionHost)throw new InvalidOperationException("Owned extension pages cannot enter ordinary closed-tab recovery.");
        if(IsExtensionResourceUrl(tab.Committed) || IsExtensionResourceUrl(tab.Pending))throw new InvalidOperationException("Packaged extension resources cannot enter ordinary closed-tab recovery.");
        // A held restore is not in the engine yet, so its own state is kept.
        var held=tab.ResourceDiscardPending && startupNavigations.TryGetValue(tab,out var waiting)?waiting.State:IntPtr.Zero;
        var state=held!=IntPtr.Zero?WK.WKRetain(held):CopyBrowserSessionState(tab);
        if(state==IntPtr.Zero)throw new InvalidOperationException("WebKit could not capture the tab session");
        // A discarded tab keeps the address it was loading, as the session saves it.
        var capturedUrl=held!=IntPtr.Zero && tab.DeferredRestoreUrl==null ? tab.Pending : tab.ResourceDiscardPending ? RecoverableUrl(tab)
            : tab.DeferredRestoreUrl??(tab.Committed=="" ? "about:blank" : tab.Committed);
        try {return new ClosedTabSnapshot(this,state,capturedUrl,tab.Title,tab.DeferredRestoreUrl!=null ? tab.Zoom : GetZoom(tab),
            tab.DeferredRestoreUrl==null && (held!=IntPtr.Zero || tab.Committed!="" && tab.Committed!="about:blank" || WK.WKPageCanGoBack(tab.Page) || WK.WKPageCanGoForward(tab.Page)),tab.Pinned,tab.ExtensionTabId,tab.ExtensionOpenerTabId,tab.AudioMuted,BrowserFileIntentForSnapshot(tab,capturedUrl)){PendingUrl=UnfinishedUrl(tab)};}
        catch {WK.WKRelease(state);throw;}
    }
    // The address that the session saves: a page that has not committed (a new
    // tab has committed about:blank) is saved with the address it was loading,
    // if that is one the session can save and load again.
    internal static string RecoverableUrl(EngineTab tab)
    {
        var url=tab.DeferredRestoreUrl??(tab.Committed is "" or "about:blank" && Restorable(tab.Pending) ? tab.Pending : tab.Committed=="" ? "about:blank" : tab.Committed);
        return Restorable(url)?url:"about:blank";
    }
    // ProfileStore.TryUrl's rule, so that saving the session cannot fail on it.
    private static bool Restorable(string url)=>url.Length<=32768 && Uri.TryCreate(url,UriKind.Absolute,out var uri) && uri.UserInfo.Length==0 && uri.Scheme is "http" or "https" or "file";
    internal EngineTab CreateRestoredTab(ClosedTabSnapshot snapshot,bool preserveTabId=false,bool select=true)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if(!ReferenceEquals(snapshot.Owner,this))throw new InvalidOperationException("Closed-tab session belongs to a different host");
        var state=snapshot.State; // Validate before creating any native resources.
        var tab=CreateTabCore(select:select,extensionTabId:preserveTabId ? snapshot.ExtensionTabId : 0);
        try {
            tab.Title=snapshot.Title;tab.Pinned=snapshot.Pinned;tab.ExtensionOpenerTabId=snapshot.ExtensionOpenerTabId;SetAudioMuted(tab,snapshot.AudioMuted);SetZoom(tab,snapshot.Zoom);
            tab.BrowserFileIntentUrl=snapshot.BrowserFileIntentUrl;
            var pendingUrl=snapshot.PendingUrl;
            void Restore(IntPtr session){RestoreBrowserSessionState(tab,session);if(pendingUrl!=null)Navigate(tab,pendingUrl);}
            // Kept also when Navigate refuses it: a file address without proof.
            if(!snapshot.HasNavigableState)tab.Pending=snapshot.Url;
            if(!snapshot.HasNavigableState && pendingUrl!=null)Navigate(tab,pendingUrl);
            else if(!snapshot.HasNavigableState)Navigate(tab,snapshot.Url,browserFileIntent:BrowserFileNavigation.IntentFor(snapshot.Url,tab.BrowserFileIntentUrl)!=null);
            else {
                tab.Pending=pendingUrl??snapshot.Url;tab.Loading=true;tab.Navigation=IntPtr.Zero;
                // The caller can dispose the snapshot immediately on return;
                // deferred restoration owns its own native reference.
                if(startupProtectionPending){
                    var retained=WK.WKRetain(state);
                    void Release(){if(retained!=IntPtr.Zero){WK.WKRelease(retained);retained=IntPtr.Zero;}}
                    if(DeferStartupNavigation(tab,()=>{try{Restore(retained);changed(tab);}finally{Release();}},reason=>{Release();if(!disposed&&!tab.Closed){tab.Loading=false;tab.Stopped=true;tab.Error=reason;changed(tab);}},retained,pendingUrl)){changed(tab);return tab;}
                    Release();
                }
                // Pinned WKPage.cpp copies SessionState and invokes restoration
                // with navigate=true. No initial blank URL load races this call.
                Restore(state);changed(tab);
                Log.Write("Restoring native session tab="+tab.Id);
            }
            return tab;
        } catch {CloseTab(tab);throw;}
    }
    private static bool Stale(EngineTab tab,IntPtr nav)=>tab.Navigation!=IntPtr.Zero && nav!=IntPtr.Zero && tab.Navigation!=nav;
    private static void Safe(EngineTab tab,Action action) {if(tab.Closed)return;try {action();} catch(Exception error) {Log.Write("Engine callback: "+error);}}
    internal void Navigate(EngineTab tab,string input,bool ownedInitialNavigation=false,bool browserFileIntent=false)
    {
        if(tab.IsExtensionHost && tab.ExtensionPurpose==ExtensionPagePurpose.BrowserTab && !ownedInitialNavigation)throw new InvalidOperationException("Owned browser tabs cannot be navigated through ordinary commands.");
        var value=input.Trim();if(value=="")value="about:blank";
        if(!value.Contains("://") && !value.StartsWith("about:",StringComparison.OrdinalIgnoreCase) && !value.StartsWith("file:",StringComparison.OrdinalIgnoreCase))value="https://"+value;
        if(!Uri.TryCreate(value,UriKind.Absolute,out var uri) || !(uri.Scheme is "https" or "http" or "file") && uri.AbsoluteUri!="about:blank" && !IsPublicExtensionResourceUrl(uri.AbsoluteUri) && !(ownedInitialNavigation && tab.IsExtensionHost && tab.ExtensionResourcePrefix is {} privatePrefix && uri.AbsoluteUri.StartsWith(privatePrefix,StringComparison.Ordinal)) || uri.UserInfo!="") {
            tab.Stopped=true;tab.Loading=false;WK.WKPageStopLoading(tab.Page);
            tab.Editing=false;tab.Error="Enter a website address such as https://example.com/";tab.FailedUrl=input;changed(tab);return;
        }
        if(!tab.IsExtensionHost && extensionRuntime?.IsExtensionResourceUrl(uri.AbsoluteUri)==true)throw new InvalidOperationException("Packaged extension pages require their owning extension tab.");
        if(uri.IsFile && (tab.IsExtensionHost || !browserFileIntent)){
            tab.Stopped=true;tab.Loading=false;tab.Editing=false;WK.WKPageStopLoading(tab.Page);
            tab.Error="To open this local file, enter its address or choose Open file from the browser menu.";tab.FailedUrl=uri.AbsoluteUri;changed(tab);return;
        }
        if(uri.IsFile)tab.BrowserFileIntentUrl=uri.AbsoluteUri;
        CancelStartupNavigation(tab,"A newer navigation replaced the pending request.");
        if(!tab.IsExtensionHost && ((uri.Scheme is "http" or "https") && startupProtectionPending || Unretired(tab))){
            WK.WKPageStopLoading(tab.Page);tab.Pending=uri.AbsoluteUri;tab.Draft=uri.AbsoluteUri;
            if(HoldStartupNavigation(tab,()=>Navigate(tab,uri.AbsoluteUri),uri.AbsoluteUri))return;
        }
        BeginDocumentChange(tab,"Navigation requested");tab.RendererTerminated=false;
        AttachNetworkBroker(tab);
        tab.Editing=false;tab.Pending=uri.AbsoluteUri;tab.Draft=uri.AbsoluteUri=="about:blank" ? "" : uri.AbsoluteUri;tab.Error="";tab.FailedUrl="";tab.InsecureFallback=null;tab.UpgradedFrom=null;tab.Stopped=false;tab.Loading=true;tab.Navigation=IntPtr.Zero;
        var url=WK.WKURLCreateWithUTF8CString(Encoding.UTF8.GetBytes(uri.AbsoluteUri+"\0"));
        try {
            if(uri.IsFile){
                if(!LoadBrowserChosenFile(tab,url)){
                    tab.Stopped=true;tab.Loading=false;tab.Error="This file couldn't be opened safely. Choose a file on this PC that your Windows account can open.";tab.FailedUrl=uri.AbsoluteUri;
                }
            }else WK.WKPageLoadURL(tab.Page,url);
        }finally {WK.WKRelease(url);}
        Log.Write("Navigate tab="+tab.Id);changed(tab);
    }
    internal void Select(EngineTab tab) {
        if(!tab.IsMainBrowserSurface)throw new InvalidOperationException("Extension pages have independent surfaces.");
        ExitDOMFullscreenForSelection(tab);
        // A sign-in prompt must not stay open over another tab's address.
        if(Selected is {} oldSelection && oldSelection!=tab){CancelBrowserInputPickerRequests(oldSelection);CancelAuthenticationRequests(oldSelection);}
        if(Selected is {} previous && previous!=tab && NativeWindow.GetFocus()==WK.WKViewGetWindow(previous.View))WK.SetFocus(window);
        Selected=tab;UpdateVisibility();
        foreach(var item in tabs.Where(item=>item.ExtensionSurfaceParent==IntPtr.Zero))WK.ShowWindow(WK.WKViewGetWindow(item.View),item==tab ? 5 : 0);
        if(LegacyViewRefresh) {
            var hwnd=WK.WKViewGetWindow(tab.View);WK.ShowWindow(hwnd,0);WK.ShowWindow(hwnd,5);
            // A docked Inspector owns a smaller actual page rectangle. Report
            // that client size rather than the full host's global viewport.
            NativeWindow.GetClientRect(hwnd,out var visibleClient);
            NativeWindow.SendMessageW(hwnd,5,IntPtr.Zero,new IntPtr(((visibleClient.Bottom-visibleClient.Top)<<16)|((visibleClient.Right-visibleClient.Left)&0xFFFF)));
            // Native redraw follows the queued render completion, not a paint
            // of an old backing store in the middle of this selection callback.
            Log.Write("Show/size diagnostic refreshed tab="+tab.Id);
        }
    }
    internal void SetBounds(int x,int y,int w,int h,double factor)
    {
        if(NativeWindow.GetClientRect(window,out var client)){x=Math.Clamp(x,0,client.Right);y=Math.Clamp(y,0,client.Bottom);w=Math.Min(w,client.Right-x);h=Math.Min(h,client.Bottom-y);}
        viewportX=x;viewportY=y;boundsVisible=w>0 && h>0;width=Math.Max(1,w);height=Math.Max(1,h);scale=factor;
        NativeWindow.SetWindowPos(container,IntPtr.Zero,x,y,width,height,0x10);
        foreach(var tab in tabs.Where(tab=>tab.IsMainBrowserSurface)) {WK.MoveWindow(WK.WKViewGetWindow(tab.View),0,0,width,height,true);WK.WKPageSetCustomBackingScaleFactor(tab.Page,factor);}
        UpdateVisibility();
    }
    internal void UpdateVisibility()
    {
        var visible=!nativeContentSuppressed && boundsVisible && Selected is {Closed:false,Error:""};
        if(visible) {
            // WinUI can finish creating/raising its content-island HWND after the
            // first viewport Loaded. Reassert native sibling z-order after tab
            // creation/state updates even when the rectangle did not change.
            NativeWindow.SetWindowPos(container,IntPtr.Zero,0,0,0,0,0x1|0x2|0x10|0x40);
        } else WK.ShowWindow(container,0);
        UpdateInspectorVisibility();
        ObserveTabPresentation(visible);
    }
    internal void FocusContent() {if(!nativeContentSuppressed && !nativeContentInputSuppressed && Selected is {Closed:false,Error:""} tab)WK.SetFocus(WK.WKViewGetWindow(tab.View));}
    internal void Back(EngineTab tab) {
        if(tab.IsExtensionHost && tab.ExtensionPurpose==ExtensionPagePurpose.BrowserTab)throw new InvalidOperationException("Owned browser tab navigation is not implemented.");
        if(!WK.WKPageCanGoBack(tab.Page))return;
        if(HoldStartupNavigation(tab,()=>Back(tab)))return;
        BeginDocumentChange(tab,"Back requested");tab.Editing=false;tab.Stopped=false;tab.Error="";tab.Navigation=IntPtr.Zero;BrowserHistoryCommand(tab,"WKPageGoBackFromBrowserV1",()=>WK.WKPageGoBack(tab.Page));changed(tab);
    }
    internal void Forward(EngineTab tab) {
        if(tab.IsExtensionHost && tab.ExtensionPurpose==ExtensionPagePurpose.BrowserTab)throw new InvalidOperationException("Owned browser tab navigation is not implemented.");
        if(!WK.WKPageCanGoForward(tab.Page))return;
        if(HoldStartupNavigation(tab,()=>Forward(tab)))return;
        BeginDocumentChange(tab,"Forward requested");tab.Editing=false;tab.Stopped=false;tab.Error="";tab.Navigation=IntPtr.Zero;BrowserHistoryCommand(tab,"WKPageGoForwardFromBrowserV1",()=>WK.WKPageGoForward(tab.Page));changed(tab);
    }
    private void ReloadProtected(EngineTab tab){
        if(HoldStartupNavigation(tab,()=>ReloadProtected(tab)))return;
        BeginDocumentChange(tab,"Reload requested");tab.Editing=false;tab.Stopped=false;tab.Error="";tab.Navigation=IntPtr.Zero;BrowserHistoryCommand(tab,"WKPageReloadFromBrowserV1",()=>WK.WKPageReload(tab.Page));changed(tab);
    }
    internal void ReloadStop(EngineTab tab) {
        if(tab.IsExtensionHost && tab.ExtensionPurpose==ExtensionPagePurpose.BrowserTab)throw new InvalidOperationException("Owned browser tab navigation is not implemented.");
        if(tab.RendererTerminated){
            // Reopening a crashed file document must use its UI-owned history
            // stamp, rather than promoting a cached/renderer-reported URL.
            if(tab.Committed.StartsWith("file:",StringComparison.OrdinalIgnoreCase))ReloadProtected(tab);
            else Navigate(tab,tab.Committed=="" ? "about:blank" : tab.Committed);
            return;
        }
        if(tab.Loading){CancelStartupNavigation(tab,"Navigation stopped.");tab.Stopped=true;tab.Loading=false;WK.WKPageStopLoading(tab.Page);changed(tab);}
        else ReloadProtected(tab);
    }
    internal void Poll()
    {
        if(disposed || polling)return;
        polling=true;PollCount++;
        try {
        DrainStateNotifications();
        ExpireEvaluations();
        foreach(var tab in tabs.Where(value=>value.ActiveFind!=null).ToArray()) {
            if(tab.Closed)continue;
            // Native V0 Find replies have no request ID. Ordinary requests are
            // serialized, but a cancelled/unresponsive request must not block
            // later searches forever. Report an unavailable result, never a
            // fabricated no-match, and let a queued/new command make progress.
            if(tab.ActiveFind is {} active && Stopwatch.GetElapsedTime(active.IssuedTimestamp)>TimeSpan.FromSeconds(5)) {
                tab.ActiveFind=null;var queued=tab.QueuedFind;tab.QueuedFind=null;
                if(queued!=null && tab.FindOpen && queued.Revision==tab.FindRevision && queued.DocumentRevision==tab.FindDocumentRevision)IssueFind(tab,queued);
                else if(tab.FindOpen && active.Revision==tab.FindRevision){tab.FindResult="unavailable";tab.FindMatchCount=null;changed(tab);}
            }
        }
        } finally {polling=false;}
    }
    internal static string Fallback(string url) {if(url=="" || url=="about:blank")return "New tab";return Uri.TryCreate(url,UriKind.Absolute,out var uri) ? (uri.IsFile ? Path.GetFileName(uri.LocalPath) : uri.Host) : "Untitled page";}
    internal static string SafeUrl(string url) {if(!Uri.TryCreate(url,UriKind.Absolute,out var uri))return "";if(uri.IsFile || uri.Scheme=="about")return uri.AbsoluteUri;return new UriBuilder(uri){UserName="",Password="",Query="",Fragment=""}.Uri.GetLeftPart(UriPartial.Path);}
    private static bool ChromeMouseButton(uint message,IntPtr wParam,out uint button,out bool down)
    {
        down=message is 0x201 or 0x203 or 0x204 or 0x206 or 0x207 or 0x209 or 0x20B or 0x20D;
        button=message switch {
            0x201 or 0x202 or 0x203=>1u,
            0x204 or 0x205 or 0x206=>2u,
            0x207 or 0x208 or 0x209=>4u,
            0x20B or 0x20C or 0x20D=>(wParam.ToInt64()>>16&0xFFFF) switch {1=>8u,2=>16u,_=>0u},
            _=>0u
        };
        return button!=0;
    }
    private void EndChromeDismissGesture(bool releaseCapture)
    {
        var ownedGesture=chromeDismissButtons!=0;chromeDismissButtons=0;
        // Never release a flyout's or another control's capture. Clear our latch
        // first because ReleaseCapture synchronously raises WM_CAPTURECHANGED.
        if(releaseCapture && ownedGesture && NativeWindow.GetCapture()==window)NativeWindow.ReleaseCapture();
        UpdateNativeContentInputState();
    }
    private bool TryBeginChromeDismissGesture(uint button,string source)
    {
        if(disposed || chromeMenuWindowDestroyed || !nativeContentInputRequested || nativeContentSuppressed)return false;
        var dismiss=DismissChromeMenusRequested;
        if(dismiss==null || NativeWindow.GetCapture()!=IntPtr.Zero){Log.Write("Chrome menu dismissal deferred source="+source+": callback unavailable or capture already owned");return false;}
        chromeDismissButtons=button;UpdateNativeContentInputState(); // Before synchronous capture/Hide callbacks.
        NativeWindow.SetCapture(window);var captured=NativeWindow.GetCapture()==window;
        if(chromeDismissButtons==0 || !captured){
            // Cancellation can reenter SetCapture. Release only the acquisition
            // this call still owns, never capture belonging to another window.
            if(captured)chromeDismissButtons=button;
            EndChromeDismissGesture(true);Log.Write("Chrome menu dismissal capture unavailable source="+source+"; menu retained");return false;
        }
        Log.Write("Chrome menu outside-pointer dismissal captured source="+source+" button="+button);
        dismiss();return true;
    }
    private void ContinueChromeDismissButton(uint button,bool down)
    {
        if(down)chromeDismissButtons|=button;
        else if((chromeDismissButtons&~button)==0)EndChromeDismissGesture(true);
        else chromeDismissButtons&=~button;
    }
    private bool IsChromeMenuInputWindow(IntPtr hwnd,out bool ordinary)
    {
        ordinary=false;
        foreach(var tab in tabs) {
            if(tab.Closed || tab.IsExtensionHost)continue;
            if(tab.View!=IntPtr.Zero && WK.WKViewGetWindow(tab.View)==hwnd){ordinary=true;return true;}
            // The existing Inspector owner verifies the exact native frontend
            // round trip. Only its docked child shares this menu's input scope;
            // detached Inspector and privileged extension surfaces stay separate.
            if(tab.InspectorFrontendWindow==hwnd && NativeWindow.GetParent(hwnd)==container && IsVerifiedInspectorFrontend(tab))return true;
        }
        return false;
    }
    private bool TryHandleChromeMenuInput(IntPtr hwnd,uint message,IntPtr wParam,IntPtr lParam,out IntPtr result)
    {
        result=IntPtr.Zero;if(disposed || !nativeContentInputSuppressed || nativeContentSuppressed)return false;
        var owned=false;
        try {
            if(!IsChromeMenuInputWindow(hwnd,out var ordinary))return false;owned=true;
            if(ChromeMouseButton(message,wParam,out var button,out var down)) {
                if(message is 0x20B or 0x20C or 0x20D)result=new IntPtr(1);
                if(down) {
                    Log.Write("Chrome menu native pointer intercepted hwnd=0x"+hwnd.ToInt64().ToString("X")+" button="+button+" held="+(chromeDismissButtons!=0));
                    if(chromeDismissButtons!=0)ContinueChromeDismissButton(button,true);
                    else TryBeginChromeDismissGesture(button,"native-child");
                } else if(chromeDismissButtons!=0)ContinueChromeDismissButton(button,false);
                return true; // Never forward this dismissal gesture into WebKit.
            }
            if(message is 0x200 or 0x20A or 0x20E or 0x7B)return true; // move, wheels, context menu
            if(message is >=0x100 and <=0x109) {
                // Preserve the separately accepted ordinary-page system-close
                // bridge below. Inspector/extension HWNDs cannot take that path.
                if(ordinary && message==0x104 && wParam.ToInt64()==0x73 && (lParam.ToInt64()&(1L<<29))!=0)return false;
                if((message is 0x100 or 0x104) && wParam.ToInt64()==0x1B) {
                    Log.Write("Chrome menu native Escape dismissal");DismissChromeMenusRequested?.Invoke();
                }
                return true;
            }
        } catch(Exception error) {
            Log.Write("Chrome menu native input bridge: "+error.GetType().Name);
            if(chromeDismissButtons!=0 && NativeWindow.GetCapture()!=window)EndChromeDismissGesture(false);
            return owned;
        }
        return false;
    }
    private IntPtr ChromeMenuMessage(IntPtr hwnd,uint message,IntPtr wParam,IntPtr lParam,UIntPtr id,IntPtr data)
    {
        if(disposed)return NativeWindow.DefSubclassProc(hwnd,message,wParam,lParam);
        try {
            if(message==0x82) { // WM_NCDESTROY: the subclass delegate must not outlive this HWND.
                // Descendant windows may already be gone. Retire input state
                // before releasing capture and detaching the rooted callback.
                chromeMenuWindowDestroyed=true;nativeContentInputRequested=false;nativeContentInputSuppressed=false;
                EndChromeDismissGesture(true);
                if(chromeMenuSubclassInstalled){chromeMenuSubclassInstalled=false;NativeWindow.RemoveWindowSubclass(window,chromeMenuSubclass,ChromeMenuSubclassId);}
                return NativeWindow.DefSubclassProc(hwnd,message,wParam,lParam);
            }
            if(message==0x215 && lParam!=window)EndChromeDismissGesture(false); // WM_CAPTURECHANGED
            else if(message==0x1F || message==0x1C && wParam==IntPtr.Zero || message==0x6 && (wParam.ToInt64()&0xFFFF)==0)EndChromeDismissGesture(true); // cancel/deactivate
            if(ChromeMouseButton(message,wParam,out var button,out var down)) {
                var handled=message is 0x20B or 0x20C or 0x20D ? new IntPtr(1) : IntPtr.Zero;
                if(chromeDismissButtons!=0) {
                    ContinueChromeDismissButton(button,down);
                    return handled;
                }
                if(down && nativeContentInputRequested && !nativeContentSuppressed && boundsVisible && Selected is {Closed:false,Error:""}) {
                    var x=unchecked((short)(lParam.ToInt64()&0xFFFF));var y=unchecked((short)(lParam.ToInt64()>>16&0xFFFF));
                    if(x>=viewportX && y>=viewportY && (long)x<viewportX+(long)width && (long)y<viewportY+(long)height) {
                        TryBeginChromeDismissGesture(button,"main-window");
                        return handled;
                    }
                }
            } else if(chromeDismissButtons!=0 && message is 0x200 or 0x20A or 0x20E)return IntPtr.Zero;
        } catch(Exception error) {
            Log.Write("Chrome menu dismissal bridge: "+error.GetType().Name);
            // Keep a successfully captured gesture latched through button-up,
            // even if a managed Hide handler failed; no input reaches the page.
            if(chromeDismissButtons!=0){if(NativeWindow.GetCapture()!=window)EndChromeDismissGesture(false);return message is 0x20B or 0x20C or 0x20D ? new IntPtr(1) : IntPtr.Zero;}
        }
        return NativeWindow.DefSubclassProc(hwnd,message,wParam,lParam);
    }
    private void DetachChromeMenuDismissal()
    {
        if(chromeMenuSubclassInstalled){chromeMenuSubclassInstalled=false;NativeWindow.RemoveWindowSubclass(window,chromeMenuSubclass,ChromeMenuSubclassId);}
        DismissChromeMenusRequested=null;nativeContentInputRequested=false;EndChromeDismissGesture(true);
    }
    private IntPtr NativeMessage(IntPtr hwnd,uint message,IntPtr wParam,IntPtr lParam,UIntPtr id,IntPtr data)
    {
        if(message==0x82) { // WM_NCDESTROY: invalidate even outside managed CloseTab.
            // A later Windows allocation may reuse this value. No dead HWND may
            // remain eligible for a selected-tab shortcut identity match.
            foreach(var tab in tabs)if(tab.NativeViewWindow==hwnd){RetireDOMFullscreen(tab);RetireTabPresentation(tab);tab.NativeViewWindow=IntPtr.Zero;}
            return NativeWindow.DefSubclassProc(hwnd,message,wParam,lParam);
        }
        if(TryHandleChromeMenuInput(hwnd,message,wParam,lParam,out var handled))return handled;
        if(!nativeContentInputSuppressed && message is (0x7 or 0x201)) {
            // Win32 focus and XAML's remembered focus are distinct. Native focus
            // or a pointer press ends the selected tab's address edit even when
            // WinUI does not raise TextBox.LostFocus across the HWND boundary.
            try {
                if(Selected is {Closed:false} tab && WK.WKViewGetWindow(tab.View)==hwnd)ContentFocused?.Invoke(tab);
            } catch(Exception error) {Log.Write("Native content focus: "+error);}
        }
        if(message==0xF) {
            paintCounts.TryGetValue(hwnd,out var count);paintCounts[hwnd]=count+1;
            if(count<3)Log.Write("Native WM_PAINT hwnd=0x"+hwnd.ToInt64().ToString("X")+" count="+(count+1));
        }
        if(message is 0x100 or 0x104) {
            var surface=tabs.FirstOrDefault(tab=>!tab.IsMainBrowserSurface && !tab.Closed && tab.NativeViewWindow==hwnd);
            if(surface!=null){try {if(surface.ExtensionSurfaceShortcut?.Invoke((uint)wParam.ToInt64(),(NativeWindow.GetKeyState(0x11)&0x8000)!=0)==true)return IntPtr.Zero;}catch(Exception error){Log.Write("Extension shortcut: "+error.GetType().Name);}return NativeWindow.DefSubclassProc(hwnd,message,wParam,lParam);}
            if(message==0x104 && wParam.ToInt64()==0x73 && (lParam.ToInt64()&(1L<<29))!=0) {
                // This port consumes system keys inside WebKit's child HWND.
                // Queue the caption's normal close command instead of closing
                // views reentrantly here; the shell still negotiates beforeunload.
                // Inspector HWNDs share this subclass, so require an exact live
                // ordinary-tab view rather than treating every other HWND as one.
                var ordinary=tabs.FirstOrDefault(tab=>tab.IsMainBrowserSurface && !tab.Closed && tab.NativeViewWindow==hwnd);
                if(ordinary!=null) {
                    if(NativeWindow.PostMessageW(window,0x112,(IntPtr)0xF060,IntPtr.Zero)) {
                        Log.Write("Native Alt+F4 queued caption close tab="+ordinary.Id);return IntPtr.Zero;
                    }
                    Log.Write("Native Alt+F4 queue failed error="+Marshal.GetLastWin32Error());
                }
            }
            try {if(Shortcut?.Invoke((uint)wParam.ToInt64(),(NativeWindow.GetKeyState(0x11)&0x8000)!=0,(NativeWindow.GetKeyState(0x10)&0x8000)!=0,(NativeWindow.GetKeyState(0x12)&0x8000)!=0)==true)return IntPtr.Zero;} catch(Exception error) {Log.Write("Native shortcut: "+error);}
            // Inspector and extension surfaces share native plumbing but are
            // not command sources for the selected user tab. Keep matching and
            // enqueueing pure; dispatch/tab queries run after this callback.
            if(!nativeContentSuppressed && !nativeContentInputSuppressed && boundsVisible && Selected is {Closed:false,IsExtensionHost:false} commandTab && commandTab.NativeViewWindow==hwnd) {
                var key=(uint)wParam.ToInt64();var control=(NativeWindow.GetKeyState(0x11)&0x8000)!=0;var shift=(NativeWindow.GetKeyState(0x10)&0x8000)!=0;var alt=(NativeWindow.GetKeyState(0x12)&0x8000)!=0;
                if(ExtensionCommandKeyGesture.CanDispatch(key,control,shift,alt,(lParam.ToInt64()&(1L<<30))!=0,(NativeWindow.GetKeyState(0xA5)&0x8000)!=0,(NativeWindow.GetKeyState(0x5B)&0x8000)!=0 || (NativeWindow.GetKeyState(0x5C)&0x8000)!=0)) {
                    try {if(TryInvokeExtensionCommand(key,control,shift,alt,commandTab.ExtensionTabId))return IntPtr.Zero;}
                    catch(Exception error){Log.Write("Extension command shortcut: "+error.GetType().Name);}
                }
            }
        }
        Action? inspectorFollowup=null,presentationFollowup=null;
        try {presentationFollowup=NativePresentationFollowup(hwnd,message);}
        catch(Exception error){Log.Write("Native presentation observation preparation: "+error.GetType().Name);}
        try {inspectorFollowup=InspectorContextMenuFollowup(hwnd,message,wParam,lParam);}
        catch(Exception error){Log.Write("Inspector context surface preparation: "+error.GetType().Name);}
        var result=NativeWindow.DefSubclassProc(hwnd,message,wParam,lParam);
        // Real native size/visibility handling completes before deferred work.
        // The followup rechecks its captured page/HWND/document after reentrancy.
        try {presentationFollowup?.Invoke();}
        catch(Exception error){Log.Write("Native presentation observation dispatch: "+error.GetType().Name);}
        try {inspectorFollowup?.Invoke();}
        catch(Exception error){Log.Write("Inspector context surface integration: "+error.GetType().Name);}
        return result;
    }
    internal void CloseTab(EngineTab tab)
    {
        if(tab.Closed || !RetireExtensionSurface(tab))return;
        if(tab.Closed)return;
        CancelStartupNavigation(tab,"The tab was closed before your extensions were ready to protect it.");
        RetireDOMFullscreen(tab);DetachPictureInPicture(tab);
        RetireTabPresentation(tab);
        // Retire keyboard identity before teardown can invoke native callbacks.
        // A creation failure may occur before the cache is populated, so the
        // existing view getter remains a cleanup-only fallback below.
        var hwnd=tab.NativeViewWindow;tab.NativeViewWindow=IntPtr.Zero;
        tab.Closed=true;tab.DocumentGeneration++;CancelTabRequests(tab,"Tab closed");
        extensionRuntime?.WebNavigationPageChanged(tab);
        dirtyStateTabs.Remove(tab);
        if(tab.Page!=IntPtr.Zero){
            DetachBrowserInputPickers(tab);
            DetachProductionPrivateFrames(tab);
            DetachNetworkBroker(tab);
            extensionResourceScheme?.DetachPage(tab.Page);
            extensionBridge?.ForgetCreationPage(tab.Page);
            DetachPageTools(tab);
            DetachStateClient(tab);
            var empty=new WK.NavigationClient {Version=1,Callbacks=new IntPtr[22]};WK.WKPageSetPageNavigationClient(tab.Page,ref empty);
            var emptyUI=new WK.UIClient {Version=7,Callbacks=new IntPtr[64]};WK.WKPageSetPageUIClient(tab.Page,ref emptyUI);
            var emptyFind=new WK.FindClient {Version=0};WK.WKPageSetPageFindClient(tab.Page,ref emptyFind);
        }
        if(hwnd==IntPtr.Zero)hwnd=WK.WKViewGetWindow(tab.View);
        if(NativeWindow.GetFocus()==hwnd)WK.SetFocus(tab.ExtensionSurfaceParent==IntPtr.Zero?window:NativeWindow.GetParent(tab.ExtensionSurfaceParent));
        NativeWindow.RemoveWindowSubclass(hwnd,subclass,(UIntPtr)1);WK.DestroyWindow(hwnd);WK.WKRelease(tab.View);
        paintCounts.Remove(hwnd);
        tab.View=tab.Page=tab.NativeViewWindow=IntPtr.Zero;tabs.Remove(tab);if(Selected==tab)Selected=null;Log.Write("Tab closed id="+tab.Id);
    }
    public void Dispose()
    {
        if(disposed)return;AssertProductionPrivateFramesDrained();RetireSiteIconDecoder();DisposeDOMFullscreen();DisposeStartupProtection();DisposeTabPresentations();DetachChromeMenuDismissal();extensionRuntime?.Dispose();extensionRuntime=null;DisposeOriginalExtensionPolicies();DisposeFileExchange();DisposeWebsitePermissions();DisposeBrowserPrinting();disposed=true;foreach(var tab in tabs.ToArray())CloseTab(tab);reservedSessionTabIds.Clear();
        if(container!=IntPtr.Zero)WK.DestroyWindow(container);
        extensionResourceScheme?.Dispose();extensionResourceScheme=null;
        extensionHTTPAuthentication?.Dispose();extensionHTTPAuthentication=null;
        extensionNetworkBroker?.Dispose();extensionNetworkBroker=null;
        extensionBridge?.Dispose();extensionBridge=null;
        DisposeExtensionWebsiteDataStores();
        if(preferences!=IntPtr.Zero)WK.WKRelease(preferences);if(store!=IntPtr.Zero)WK.WKRelease(store);if(context!=IntPtr.Zero)WK.WKRelease(context);
        if(oleInitialized){NativeWindow.OleUninitialize();oleInitialized=false;}
        Log.Write("Native engine views/container released");
    }
}
