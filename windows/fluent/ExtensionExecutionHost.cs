using SakerBrowser.Extensions;

namespace SakerBrowser;

internal sealed partial class EngineTab
{
    internal bool IsExtensionHost;
    // Presentation does not grant ordinary website authority. BrowserTab
    // retains role1, private storage and all IsExtensionHost exclusions.
    internal bool IsMainBrowserSurface=>!IsExtensionHost || ExtensionPurpose==ExtensionPagePurpose.BrowserTab;
    // Logical user-tab identity survives releasing/recreating its WKView.
    // Closed/reopened tabs receive a fresh ID; renderer/view IDs remain logs.
    internal int ExtensionTabId;
    // Presentation purpose is browser-owned; it is never inferred from a URL
    // or accepted from extension JavaScript. Persistent popup/browser-tab pages
    // have logical identities and a negotiated dialog lifetime.
    internal ExtensionPagePurpose ExtensionPurpose {get;init;}
    internal int ExtensionWindowId=-1;
    internal int? ExtensionOpenerTabId;
    internal IntPtr ExtensionSurfaceParent;
    internal string? ExtensionResourcePrefix;
    // Captured by native owned-page creation, never inferred from a resource URL.
    internal string? ExtensionOwnerId;
    internal Func<uint,bool,bool>? ExtensionSurfaceShortcut;
    internal Action<bool>? ExtensionFocusTraversal;
    internal Action? ExtensionSurfaceClose;
    internal Action? ExtensionSurfaceRetiring;
    internal bool ExtensionSurfaceRetired,ExtensionSurfaceRetirementPending;
}
internal sealed partial class WebKitHost
{
    private ExtensionRuntimeCoordinator? extensionRuntime;
    private ExtensionResourceSchemeRuntime? extensionResourceScheme;
    internal bool SupportsNativeExtensionResources=>extensionResourceScheme!=null;
    internal bool SupportsNativeExtensionOrigins=>extensionResourceScheme?.SupportsOrigins==true;
    internal string PrivateExtensionOriginUrl(string id)=>extensionResourceScheme?.PrivateOriginUrl(id)??throw new NotSupportedException("Native extension origins are unavailable.");
    internal string PublicExtensionResourceUrl(string id,string path)=>extensionResourceScheme?.ResourceUrl(id,path)??throw new NotSupportedException("Native extension resources are unavailable.");
    internal bool IsPublicExtensionResourceUrlForOwner(string id,string url)=>extensionResourceScheme?.IsResourceUrlForOwner(id,url)==true;
    internal bool IsDeclaredPublicExtensionResource(string id,string path)=>extensionResourceScheme?.IsDeclaredResourcePath(id,path)==true;
    private Func<ExtensionResourceAccess,CancellationToken,Task<bool>>? extensionResourceReview;
    private ExtensionFrameResourceRuntime? reviewedFrameResources;
    internal void SetExtensionResourceReview(Func<ExtensionResourceAccess,CancellationToken,Task<bool>>? review)
    {
        extensionResourceReview=review;
        if(extensionResourceScheme!=null)extensionResourceScheme.AccessReview=review;
        if(reviewedFrameResources!=null)reviewedFrameResources.AccessReview=review;
    }
    internal EngineTab? ExtensionResourceTarget(IntPtr page)=>tabs.SingleOrDefault(tab=>tab.Page==page && !tab.Closed && !tab.RendererTerminated);
    internal Task InvalidateExtensionRequestCaches()=>Task.WhenAll(extensionWebsiteDataStores.Values.Prepend(store).Distinct().Select(value=>ProfileWebsiteData.ClearAsync(value,WebsiteDataCategory.MemoryCache)));
    private bool IsPublicExtensionResourceUrl(string url)=>Uri.TryCreate(url,UriKind.Absolute,out var uri) && IsPublicExtensionResourceUrlForOwner(uri.Host,url);
    internal bool SupportsExtensionRequestInterception=>nativeModule!=IntPtr.Zero && new[]{"WKBundleSetExtensionRequestClientV1","WKBundleCompleteExtensionRequestV1"}.All(name=>System.Runtime.InteropServices.NativeLibrary.TryGetExport(nativeModule,name,out _));
    internal bool SupportsExtensionNetworkFiltering=>extensionNetworkBroker!=null && extensionBridge?.SupportsAuthenticatedOwnedPages==true;
    private bool OwnedExtensionPageIsIsolated(IntPtr page,string owner)
    {
        var bridge=extensionBridge;if(bridge==null)return false;
        var current=tabs.SingleOrDefault(tab=>tab.Page==page && tab.IsExtensionHost && tab.ExtensionOwnerId==owner && !tab.Closed && !tab.RendererTerminated);
        if(current==null)return false;
        var process=bridge.PageProcessId(page);if(process==0)return false;
        // Native PID getters read UI-owned proxy state without IPC/JS. Recheck
        // on each privileged send/reply, not a one-time datastore assumption.
        return !tabs.Any(tab=>tab.Page!=IntPtr.Zero && !tab.Closed && !tab.RendererTerminated && tab.Page!=page
            && bridge.PageProcessId(tab.Page)==process && (!tab.IsExtensionHost || tab.ExtensionOwnerId!=owner));
    }
    internal EngineTab ExtensionRequestTarget(int id)=>tabs.SingleOrDefault(tab=>tab.ExtensionTabId==id && !tab.IsExtensionHost && !tab.Closed && !tab.RendererTerminated && tab.Page!=IntPtr.Zero)??throw new InvalidOperationException("The request page is no longer open.");
    private readonly string? extensionWebsiteDataRoot;
    private readonly Dictionary<string,IntPtr> extensionWebsiteDataStores=[];
    internal IntPtr OwnerWindow=>window;
    internal void AttachExtensionActions()=>extensionRuntime?.AttachActions();
    internal void AttachExtensionTheme(IExtensionThemeHost theme)=>extensionRuntime?.AttachTheme(theme);
    internal IReadOnlyList<ExtensionMenuGroup> ExtensionMenuViews(EngineTab tab,ExtensionMenuContext context)=>extensionRuntime?.MenuViews(tab,context)??[];
    internal bool InvokeExtensionContextMenu(EngineTab tab,ExtensionMenuSelection selection)=>extensionRuntime?.SelectContextMenu(tab,selection)==true;
    internal void CancelExtensionContextMenu(EngineTab tab,string token)=>extensionRuntime?.CancelMenuToken(tab,token);
    internal bool SupportsExtensionContextMenus=>nativeModule!=IntPtr.Zero && new[]{
        "WKBundleFrameGetJavaScriptWrapperForNodeForWorld","WKBundlePageSetContextMenuClient","WKBundleHitTestResultCopyNodeHandle","WKBundleNodeHandleCopyDocument","WKBundleNodeHandleCopyOwningDocumentFrame","WKBundleFrameCopyExtensionStyleDocumentIdentifierV1","WKBundleFrameGetPage",
        "WKBundleHitTestResultCopyAbsoluteLinkURL","WKBundleHitTestResultCopyAbsoluteImageURL","WKBundleHitTestResultCopyAbsoluteMediaURL","WKBundleHitTestResultCopyLinkLabel","WKBundleHitTestResultGetMediaType","WKBundleHitTestResultGetIsSelected",
        "WKDictionaryCreate","WKDictionaryGetTypeID","WKDictionaryGetSize","WKDictionaryGetItemForKey","WKFrameGetTypeID","WKFrameGetPage","WKFrameCreateFrameHandle","WKFrameHandleGetFrameID","WKContextMenuItemCreateAsSubmenu","WKContextMenuItemCreateAsCheckableAction","WKHitTestResultIsContentEditable"
    }.All(name=>System.Runtime.InteropServices.NativeLibrary.TryGetExport(nativeModule,name,out _));
    internal void ExtensionPageChanged(EngineTab tab){if(tab.IsExtensionHost)extensionBridge?.ObservePrivateViewState(tab.Page,tab.Closed || tab.RendererTerminated || tab.ExtensionSurfaceRetired);AttachNetworkBroker(tab);extensionRuntime?.PageChanged(tab);tab.ExtensionPopupLayoutChanged?.Invoke();}
    // Browser-owned pages retain privileged/private authority. BrowserTab can
    // occupy the main viewport without entering ordinary persistence or grants.
    internal EngineTab CreateExtensionPage(string id,string url,string prefix,string epoch,string role="background",IntPtr parent=default,int logicalTabId=-1,int windowId=-1,ExtensionPagePurpose purpose=ExtensionPagePurpose.ActionPopup,Action<EngineTab>? configureBeforeNavigate=null)
    {
        var browserTab=purpose==ExtensionPagePurpose.BrowserTab;
        var persistent=browserTab || purpose==ExtensionPagePurpose.BrowserPopup;
        if(persistent ? role!="options" || (browserTab ? windowId!=1 || parent!=IntPtr.Zero : windowId<2) || logicalTabId<=0 || !reservedSessionTabIds.Contains(logicalTabId) : logicalTabId!=-1 || windowId!=-1)
            throw new ArgumentException("Invalid owned extension-page identity.");
        EngineTab? tab=null;
        using var family=ReservePrivateViewFamily(id,role);
        try {
            tab=CreateTabCore(select:false,extensionPage:true,extensionTabId:logicalTabId,surfaceParent:parent,extensionStore:family.Store,extensionWindowId:Math.Max(0,windowId),extensionPurpose:purpose,privateFamily:family);
            if(persistent)reservedSessionTabIds.Remove(logicalTabId);
            tab.ExtensionResourcePrefix=prefix;tab.ExtensionWindowId=windowId;
            // Surface callbacks and purpose must exist before the first real
            // navigation can ask for dialogs or close its owning window.
            configureBeforeNavigate?.Invoke(tab);
            tab.ExtensionOwnerId=id;extensionBridge!.RegisterPage(tab.Page,id,role,prefix,epoch,logicalTabId,windowId);extensionResourceScheme?.AttachPage(tab.Page,id,prefix);
            // Inventory is complete before Navigate can synchronously start a
            // private page's first script; construction has no vendor code.
            family.Complete();Navigate(tab,url,ownedInitialNavigation:true);return tab;
        } catch {if(persistent)ReleaseReservedExtensionTabId(logicalTabId);if(tab!=null)CloseExtensionPage(tab);throw;}
    }
    internal void CloseExtensionPage(EngineTab tab){if(!tab.Closed)CloseTab(tab);}
    // Raised by the runtime after its first Ready reconcile following a
    // recreation barrier: the new plan is published and protections refreshed.
    internal Action? ExtensionPagesRecreatable;
    internal void NotifyExtensionPagesRecreatable()=>ExtensionPagesRecreatable?.Invoke();
    // Raised by the runtime when a running package was stopped for this session
    // and its changed plan waits for page recreation.
    internal Action? ExtensionStopped;
    internal void NotifyExtensionStopped()=>ExtensionStopped?.Invoke();
    internal string ExtensionWaitNotice=>extensionRuntime?.StartupWaitNotice??"";
    // Waiting pages cannot load in this session.
    internal bool ExtensionRestartNeeded=>ExtensionCreationState==NativeCreationState.Failed || extensionRuntime?.StartupStalled==true;
    internal Action? ExtensionRestartChanged;
    internal void NotifyExtensionRestartChanged()=>ExtensionRestartChanged?.Invoke();
    private bool RetireExtensionSurface(EngineTab tab)
    {
        if(!tab.IsExtensionHost)return true;
        if(tab.ExtensionSurfaceRetirementPending)return false;
        if(tab.ExtensionSurfaceRetired)return true;
        // Clear authority before arbitrary code. A nested close must not
        // destroy the view before the outer call unregisters its native page.
        tab.ExtensionSurfaceRetired=true;tab.ExtensionSurfaceRetirementPending=true;
        var retiring=tab.ExtensionSurfaceRetiring;tab.ExtensionSurfaceRetiring=null;
        try {try{retiring?.Invoke();}catch(Exception error){Log.Write("Extension surface retirement callback: "+error.GetType().Name);}}
        finally {
            try {if(tab.Page!=IntPtr.Zero)extensionBridge?.UnregisterPage(tab.Page);}
            catch(Exception error){Log.Write("Extension surface unregister: "+error.GetType().Name);}
            finally {tab.ExtensionSurfaceRetirementPending=false;}
        }
        return true;
    }
    private IntPtr ExtensionWebsiteDataStore(string id)
    {
        if(id.Length!=32 || !id.All(Uri.IsHexDigit))throw new ArgumentException("Invalid extension identity.");
        if(extensionWebsiteDataStores.TryGetValue(id,out var existing))return existing;
        // HTTP cookies are host-scoped, not port-scoped. Separate loopback
        // ports therefore require separate native cookie/storage sessions as
        // well. All owned pages of one extension deliberately share its store.
        IntPtr owned;
        if(extensionWebsiteDataRoot==null)owned=ExtensionReloadNative.WKWebsiteDataStoreCreateNonPersistentDataStore();
        else {
            var profile=Path.Combine(extensionWebsiteDataRoot,id);ProfileWebsiteData.Prepare(profile);
            var configuration=WK.WKWebsiteDataStoreConfigurationCreate();
            try{ProfileWebsiteData.Configure(configuration,profile);owned=WK.WKWebsiteDataStoreCreateWithConfiguration(configuration);}finally{WK.WKRelease(configuration);}
        }
        if(owned==IntPtr.Zero)throw new InvalidOperationException("Extension website data store could not be created.");
        extensionWebsiteDataStores[id]=owned;Log.Write("Extension website data store isolated id="+id);return owned;
    }
    private void DisposeExtensionWebsiteDataStores()
    {
        // Views have already been destroyed; release the host's final lease
        // before releasing the engine context. Disable keeps the lease so a
        // subsequent enable cannot borrow another extension's native session.
        foreach(var owned in extensionWebsiteDataStores.Values)WK.WKRelease(owned);extensionWebsiteDataStores.Clear();
    }
    internal void AttachExtensionBrowser(IExtensionTabBrowser browser)=>extensionRuntime?.AttachBrowser(browser);
    internal void AttachExtensionWindows(IExtensionWindowBrowser browser)=>extensionRuntime?.AttachWindows(browser);
    internal void PublishExtensionWindowFocus(int windowId,string? owner=null)=>extensionRuntime?.WindowFocusChanged(windowId,owner);
    internal void AttachExtensionOwnedTabs(IExtensionOwnedTabBrowser browser)=>extensionRuntime?.AttachOwnedTabs(browser);
    internal void PublishOwnedExtensionTabState()=>extensionRuntime?.OwnedTabsChanged();
    internal bool IsExtensionResourceUrl(string url)=>extensionRuntime?.IsExtensionResourceUrl(url)==true;
    internal Task RequestCloseOwnedExtensionPopupsAsync()=>extensionRuntime?.RequestCloseOwnedPopupsAsync()??Task.CompletedTask;
    internal void AttachExtensionCommands(Func<uint,bool,bool,bool,bool> isReserved)=>extensionRuntime?.AttachCommands(isReserved);
    // Called by both keyboard boundaries. The coordinator only checks cached
    // bindings and queues dispatch here; querying native tab state in this path
    // would reenter WebKit while its child-HWND key handler is still on stack.
    internal bool TryInvokeExtensionCommand(uint key,bool control,bool shift,bool alt,int triggerTabId)
        =>!disposed && triggerTabId>0 && CanShowExtensionUi?.Invoke()==true && extensionRuntime?.TryInvokeCommand(key,control,shift,alt,triggerTabId)==true;
    // Availability is a configured engine capability, not acceptance evidence.
    // Require the complete versioned surface; stock upstream builds expose none.
    internal bool SupportsExtensionStyles=>nativeModule!=IntPtr.Zero && new[]{
        "WKBundleFrameCopyExtensionStyleDocumentIdentifierV1",
        "WKBundleFrameAddExtensionStyleSheetV1",
        "WKBundleFrameRemoveExtensionStyleSheetV1"
    }.All(name=>System.Runtime.InteropServices.NativeLibrary.TryGetExport(nativeModule,name,out _));
    internal void PublishExtensionBrowserEvent(string name,object?[] args)=>extensionRuntime?.BrowserEvent(name,args);
    internal Action? ExtensionActionsChanged;
    internal Func<string,PopupPixelRect?>? ExtensionActionAnchor;
    internal Action<string>? ExtensionActionReturnFocus;
    internal void DismissExtensionActionPopups()=>extensionRuntime?.DismissActionPopups();
    internal Func<bool>? CanShowExtensionUi;
    // For the toolbar and its menu: extension-chosen texts are cleaned here.
    internal IReadOnlyList<ExtensionActionView> ExtensionActions()=>extensionRuntime?.ActionViews().Select(view=>view with{
        Name=DisplayText.Clean(view.Name) is {Length:>0} name?name:"Unnamed extension",Title=DisplayText.Clean(view.Title,1024)}).ToArray()??[];
    internal void InvokeExtensionAction(string id)=>extensionRuntime?.InvokeAction(id);
    internal void OpenExtensionOptions(string id)=>extensionRuntime?.OpenOptions(id);
    internal EngineTab ExtensionScriptTarget(int id)
    {
        ObjectDisposedException.ThrowIf(disposed,this);
        var tab=tabs.SingleOrDefault(tab=>tab.ExtensionTabId==id && !tab.IsExtensionHost && !tab.Closed)??throw new InvalidOperationException("The tab has no live renderer.");
        if(tab.Page==IntPtr.Zero || tab.RendererTerminated || tab.Error!="" || tab.DeferredRestoreUrl!=null || tab.CloseNegotiationPending || tab.ResourceDiscardPending)throw new InvalidOperationException("This tab is unavailable for script injection.");
        return tab;
    }
    internal void SetExtensionSurfaceBounds(EngineTab tab,int x,int y,int width,int height,double factor)
    {
        RequireLiveTab(tab);if(!tab.IsExtensionHost || tab.ExtensionSurfaceParent==IntPtr.Zero)throw new InvalidOperationException();
        var hwnd=WK.WKViewGetWindow(tab.View);WK.MoveWindow(hwnd,x,y,Math.Max(1,width),Math.Max(1,height),true);WK.WKPageSetCustomBackingScaleFactor(tab.Page,factor);
        NativeWindow.SetWindowPos(hwnd,IntPtr.Zero,0,0,0,0,0x1|0x2|0x10|0x40);
    }
    internal void FocusExtensionPage(EngineTab tab){if(!disposed && !tab.Closed && tab.IsExtensionHost && tab.ExtensionSurfaceParent!=IntPtr.Zero)WK.SetFocus(WK.WKViewGetWindow(tab.View));}
    internal void Reload(EngineTab tab,bool bypassCache=false)
    {
        RequireLiveTab(tab);
        if(tab.ExtensionPurpose==ExtensionPagePurpose.BrowserTab)throw new InvalidOperationException("Owned browser tab reload is not implemented.");
        if(IsWaitingForExtensionProtection(tab))return;
        if(HoldStartupNavigation(tab,()=>Reload(tab,bypassCache)))return;
        BeginDocumentChange(tab,"Extension reload requested");tab.Editing=false;tab.Stopped=false;tab.Error="";tab.Navigation=IntPtr.Zero;
        if(bypassCache)ExtensionReloadNative.WKPageReloadFromOrigin(tab.Page);else WK.WKPageReload(tab.Page);changed(tab);
    }
    private static class ExtensionReloadNative
    {
        [System.Runtime.InteropServices.DllImport("WebKit2.dll",CallingConvention=System.Runtime.InteropServices.CallingConvention.Cdecl)] internal static extern void WKPageReloadFromOrigin(IntPtr page);
        [System.Runtime.InteropServices.DllImport("WebKit2.dll",CallingConvention=System.Runtime.InteropServices.CallingConvention.Cdecl)] internal static extern IntPtr WKWebsiteDataStoreCreateNonPersistentDataStore();
    }
}
