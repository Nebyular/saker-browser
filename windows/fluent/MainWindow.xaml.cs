using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Windowing;
using Windows.System;
using Windows.Graphics;
using SakerBrowser.Extensions;
namespace SakerBrowser;
public sealed partial class MainWindow : Window
{
    private WebKitHost? host;
    private readonly Dictionary<EngineTab, TabViewItem> items = [];
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private bool closing, updatingAddress, selecting, switchingTab,initializing;
    private long selectionGeneration;
    private EngineTab? addressOwner;
    private (int, int, int, int, double)? lastBounds;
    private EngineTab? SelectedTab => (BrowserTabs.SelectedItem as TabViewItem)?.Tag as EngineTab;
    public MainWindow()
    {
        InitializeComponent();
        SakerBrand.ConfigureWindowIcon(this);
        ExtendsContentIntoTitleBar=true;SetTitleBar(DragRegion);
        AppWindow.TitleBar.PreferredHeightOption=TitleBarHeightOption.Standard;
        AppWindow.Resize(new SizeInt32(1200,820));
        AppWindow.Changed+=(_,args)=>{if(args.DidPositionChange || args.DidSizeChange)host?.DismissExtensionActionPopups();};
        Activated+=(_,args)=>ExtensionMainActivationChanged(args.WindowActivationState!=WindowActivationState.Deactivated);
        RootGrid.ActualThemeChanged+=(_,_)=>{UpdateCaptionInsets();host?.SetDarkPages(RootGrid.ActualTheme==ElementTheme.Dark);};
        RootGrid.LayoutUpdated += (_,_) => UpdateBounds();
        // Synchronous draft capture keeps deferred programmatic TextChanged
        // events from turning a navigation/download repaint into a user edit.
        AddressBox.TextChanging += (_,_) => { if(!switchingTab && !updatingAddress && (addressOwner ?? SelectedTab) is {IsExtensionHost:false} tab) {tab.Editing=AddressBox.Text!=DisplayUrl(tab);tab.Draft=AddressBox.Text;} };
        AddressBox.SizeChanged += (_,_) => { if(!closing && SelectedTab is {Closed:false} tab)RefreshAddress(tab); };

        // Ctrl+Tab is consumed once in the tunnelling route, before controls can
        // interpret it as focus traversal or invoke their own tab accelerator.
        RootGrid.PreviewKeyDown += (_,args) => {
            var control=(NativeWindow.GetKeyState(0x11)&0x8000)!=0;
            var shift=(NativeWindow.GetKeyState(0x10)&0x8000)!=0;
            var alt=(NativeWindow.GetKeyState(0x12)&0x8000)!=0;
            if(IsShortcut((uint)args.Key,control,shift,alt))args.Handled=HandleShortcut((uint)args.Key,control,shift,alt);
            else if(SelectedTab is {Closed:false} commandTab && host!=null && ExtensionCommandKeyGesture.CanDispatch((uint)args.Key,control,shift,alt,args.KeyStatus.WasKeyDown,(NativeWindow.GetKeyState(0xA5)&0x8000)!=0,(NativeWindow.GetKeyState(0x5B)&0x8000)!=0 || (NativeWindow.GetKeyState(0x5C)&0x8000)!=0))
                args.Handled=host.TryInvokeExtensionCommand((uint)args.Key,control,shift,alt,commandTab.ExtensionTabId);
            else if(args.Key==VirtualKey.Tab && !control && !alt && SelectedTab is {Error:""} && host!=null) {
                var focused=FocusManager.GetFocusedElement(RootGrid.XamlRoot);
                // The HWND is outside XAML's tab-order tree. Bridge only the
                // adjacent chrome endpoints; never intercept Tab within a page.
                if(!shift && ReferenceEquals(focused,SelectedTab.FindOpen ? FindCloseButton : MenuButton) || shift && ReferenceEquals(focused,BrowserTabs.SelectedItem)) {
                    host.FocusContent();args.Handled=true;
                }
            }
        };



        timer.Tick += (_,_) => {MaintenanceTickCount++;RunMaintenance();};
        AppWindow.Closing += WindowClosingRequested;
        BrowserTabs.TabItemsChanged+=(_,_)=>{CancelStaleTabHeaderVisibility();if(settlingTabs)return;SaveSessionSnapshot();QueueTabSettle();};
        InitializeTabGroups();
        Closed += (_,_) => Cleanup();
    }
    private void Cleanup() {if(closing)return;SaveSessionSnapshot();closing=true;DisposeSync();DisposeDOMFullscreenUI();CancelStartupProvenancePreparation();DisposePerformancePhaseDiagnostics();DisposePictureInPictureUI();DisposeSakerFeedback();DisposeSakerUpdates();DisposeDownloadToolbar();DisposeDownloadApplications();DisposeProfileTaskbarRelaunch();DisposeFirstLaunchSetup();CancelSetupAddonInstall();DisposePasswordManagerOnboarding();passwordManagerInstallIntent=null;DisposeExtensionToolbarPreferences();DisposeExtensionThemeUI();DisposeExtensionNotificationsUI();DisposeWebsitePermissionUI();DisposeBrowserPrintingUI();CancelTabHeaderVisibility();browserImportCancellation?.Cancel();DisposeExtensionTabService();timer.Stop();sleepTimer?.Stop();appDialog?.Hide();SaveDownloadListAtExit();CancelFileExchange();CancelWebsiteInteractionUI();ClosePageSourceWindows();DisposeResourceControls();foreach(var record in closedTabs)record.Snapshot.Dispose();closedTabs.Clear();host?.Dispose();host=null;powerMonitor?.Dispose();powerMonitor=null;DisposeStartupProfile();FinishStartupProvenancePreparation();CompletePendingBrowserRestart();CompletePendingSakerUpdate();Log.Shutdown();}
    // TabView.Padding is forwarded into its tab list, leaving a caption-sized
    // gap before the add button. Reserve caption space outside the whole strip.
    private void UpdateCaptionInsets() {var scale=RootGrid.XamlRoot?.RasterizationScale??1;BrowserTabs.Margin=new Thickness(0,0,AppWindow.TitleBar.RightInset/scale,0);}
    private void NewTabClicked(object sender,RoutedEventArgs args) => AddTab();
    // Status bar text of a tab whose navigation waits for extension protection.
    private string WaitingText(WebKitHost owner)
    {
        var reason=owner.ExtensionCreationState==NativeCreationState.Failed?"Waiting for a restart of Saker"
            :owner.ExtensionRestartNeeded?"Waiting for a restart of Saker. If this happens again, open Extensions and turn the extension off."
            :owner.ExtensionCreationState==NativeCreationState.Ready?"Waiting for extension protection":"Waiting for Apply changes";
        var notes=string.Join(" ",new[]{extensionNotice,owner.ExtensionWaitNotice}.Where(note=>note.Length!=0));
        return notes.Length==0?(reason.EndsWith('.')?reason:reason+"…"):reason.TrimEnd('.')+". "+notes;
    }
    private void AddTab(string url="about:blank",bool browserFileIntent=false,Guid? group=null)
    {
        if(host==null || closing || windowCloseRequested)return;
        if(TabCount>=DeferredSessionTab.Limit){StatusText.Text="You already have 500 tabs open. Close one before opening another.";return;}
        // Native selection can temporarily restore XAML's remembered focus before
        // the shared address is repainted. Those focus events must not capture
        // another tab's displayed URL as this tab's draft.
        switchingTab=true;selectionGeneration++;addressOwner=null;
        try {
            EngineTab tab;
            try{tab=host.CreateTab(url,browserFileIntent);}
            catch(Exception error){
                Log.Write("New tab: "+error.GetType().Name);
                if(SelectedTab is {} current)RefreshChrome(current);
                StatusText.Text=NewTabFailureText;return;
            }
            var item=new TabViewItem {Header=tab.Title,IsClosable=true,Tag=tab};
            ConfigureTabItem(item,tab);
            items.Add(tab,item);AddTabRow(item,group);BrowserTabs.SelectedItem=item;RefreshChrome(tab);
        } finally {switchingTab=false;}
        SettleTabs();SaveSessionSnapshot();PublishExtensionTabState();if(url=="about:blank")FocusAddress();else if(SelectedTab is {} current)QueueSelectedFocus(current);
    }
    private void TabCloseRequested(TabView sender,TabViewTabCloseRequestedEventArgs args)=>CloseTab(args.Tab);
    private void CloseTab(TabViewItem item)
    {if(TryCloseDeferredSessionTab(item) || TryCloseDiscardedTab(item))return;if(item.Tag is EngineTab tab)RequestCloseTab(tab);}
    private void SelectedTabChanged(object sender,SelectionChangedEventArgs args)
    {
        CancelStaleTabHeaderVisibility();
        if(LeaveTabGroupHeader())return;
        RefreshExtensionStoreState();
        if(selecting || switchingTab || restoringProfile || SessionTabBatchActive || windowCloseRequested || closing || host==null)return;
        ApplySelectedLogicalTab();
    }
    private void ApplyTabSelection(EngineTab tab)
    {
        if(SessionTabBatchActive || closing || host==null || tab.Closed)return;
        RevealSelectedTab();
        tab.LastUsedTick=Environment.TickCount64;Log.Write("Selected tab="+tab.Id+" index="+BrowserTabs.SelectedIndex);
        switchingTab=true;selectionGeneration++;addressOwner=null;
        try {host.Select(tab);if(!windowCloseRequested)EnsureRestoredTabLoaded(tab);RefreshChrome(tab);} finally {switchingTab=false;}
        RefreshDiscardedResourcePlaceholder();SaveSessionSnapshot();PublishExtensionTabState();QueueSelectedTabHeaderVisibility();QueueSelectedFocus(tab);DispatcherQueue.TryEnqueue(PumpScriptDialogs);
    }
    private void QueueSelectedFocus(EngineTab tab)
    {
        // Finish TabView's own selection/focus update before crossing into a
        // native HWND. A later selection/close invalidates this queued intent.
        DispatcherQueue.TryEnqueue(()=>{
            if(closing || tab.Closed || SelectedTab!=tab || host==null || activeScriptRequest!=null || menuIsOpen)return;
            if(tab.Editing || tab.Error!="" || startPageVisible && !tab.FindOpen)FocusAddress(false);else if(tab.FindOpen)FindBox.Focus(FocusState.Programmatic);else host.FocusContent();
        });
    }
    private void EngineChanged(EngineTab tab)
    {
        if(closing || tab.Closed)return;
        if(tab.IsExtensionHost){host?.ExtensionPageChanged(tab);if(!tab.IsMainBrowserSurface || tab.Closed)return;}
        QueueMaintenance();QueueRefusedTabRetry();
        if(!tab.IsExtensionHost)RecordProfileState(tab);
        PublishExtensionTabState();
        if(items.TryGetValue(tab,out var item)){var label=IsOwnedBrowserTab(tab)?OwnedExtensionTabLabel(tab):tab.Title;item.Header=label+(HasPendingDialog(tab) ? " — needs attention" : "");ToolTipService.SetToolTip(item,label);Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(item,label+(HasPendingDialog(tab)?", needs attention":""));UpdateSiteIcon(tab,item);}
        if(SelectedTab==tab)RefreshChrome(tab);
    }
    private static string DisplayUrl(EngineTab tab)
    {
        // Pending is navigation intent, not the identity of the still-visible
        // document. An ordinary page can initiate and stall that navigation.
        // Explicit address editing remains a separate Draft path below.
        // Another page can write into a window it opened before anything loads there.
        return IsOpenedBlankPage(tab)?"about:blank":BrowserAddressDisplay.ForCommittedDocument(tab.Committed,tab.Error!="",tab.FailedUrl);
    }
    private static bool IsOpenedBlankPage(EngineTab tab)=>tab.OpenedByPage && tab.Error=="" && tab.Committed is "" or "about:blank" && (tab.Loading || tab.Committed=="" && tab.Pending!="");
    private (string Address,double Width,string Shown) fittedAddress=("",-1,"");
    private string FitAddress(string address)
    {
        var width=AddressBox.ActualWidth-AddressBox.Padding.Left-AddressBox.Padding.Right-4;
        if(width<=0 || address.Length==0)return address;
        if(fittedAddress.Address==address && fittedAddress.Width==width)return fittedAddress.Shown;
        var ruler=new TextBlock{FontFamily=AddressBox.FontFamily,FontSize=AddressBox.FontSize,FontWeight=AddressBox.FontWeight};
        var shown=BrowserAddressDisplay.FitHost(address,text=>{ruler.Text=text;ruler.Measure(new Windows.Foundation.Size(double.PositiveInfinity,double.PositiveInfinity));return ruler.DesiredSize.Width<=width;});
        fittedAddress=(address,width,shown);return shown;
    }
    // Only text the user typed (Draft) may replace the address of the page. The
    // complete address is shown while the box has focus, a fitted one otherwise.
    private void RefreshAddress(EngineTab tab)
    {
        var value=IsOwnedBrowserTab(tab)?OwnedExtensionTabLabel(tab):tab.Editing?tab.Draft:DisplayUrl(tab);
        if(!tab.IsExtensionHost && !tab.Editing && addressOwner!=tab)value=IsOpenedBlankPage(tab)?"about:blank — opened by another page":FitAddress(value);
        var previous=updatingAddress;updatingAddress=true;
        try{
            AddressBox.IsReadOnly=tab.IsExtensionHost;if(AddressBox.Text==value)return;
            var all=addressOwner==tab && AddressBox.Text.Length!=0 && AddressBox.SelectionLength==AddressBox.Text.Length;
            AddressBox.Text=value;if(all)AddressBox.SelectAll();
        }finally{updatingAddress=previous;}
    }
    private void RefreshChrome(EngineTab tab)
    {
        if(host==null || tab.Closed)return;
        RefreshAddress(tab);
        BackButton.IsEnabled=!tab.IsExtensionHost && WK.WKPageCanGoBack(tab.Page);ForwardButton.IsEnabled=!tab.IsExtensionHost && WK.WKPageCanGoForward(tab.Page);
        ReloadButton.IsEnabled=!tab.IsExtensionHost;ReloadIcon.Glyph=tab.Loading ? "\uE71A" : "\uE72C";
        var name=tab.Loading ? "Stop loading (Esc)" : "Reload (Ctrl+R)";
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(ReloadButton,name);ToolTipService.SetToolTip(ReloadButton,name);
        LoadingBar.Visibility=tab.Loading ? Visibility.Visible : Visibility.Collapsed;
        if(tab.Loading)LoadingBar.Value=Math.Clamp(WK.WKPageGetEstimatedProgress(tab.Page)*100,0,100);
        ErrorBar.Title=tab.RendererTerminated ? "Page renderer stopped" : tab.InsecureFallback!=null ? "Secure connection not available" : "Can't open this page";RetryButton.Content=tab.RendererTerminated ? "Reload page" : tab.InsecureFallback!=null ? "Continue to HTTP site" : "Retry";
        RetryButton.IsEnabled=!tab.IsExtensionHost && (tab.RendererTerminated || tab.InsecureFallback!=null || !IsFileAddress(tab.FailedUrl) || HasFileIntent(tab));
        ErrorBar.Message=tab.Error=="" ? "" : tab.IsExtensionHost?OwnedExtensionTabLabel(tab)+Environment.NewLine+"This extension page could not be loaded. Close it and open the extension again.":DisplayUrl(tab)+Environment.NewLine+tab.Error;ErrorBar.IsOpen=tab.Error!="";
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(ErrorBar,ErrorBar.Title+". "+ErrorBar.Message);
        StatusText.Text=tab.IsExtensionHost && tab.Error!=""?"This extension page isn't available. Close it and open the extension again":refusedPageTabs.Contains(tab)?RefusedPageText:tab.RendererTerminated ? "This page stopped working. Reload it" : host.IsUnretiredTab(tab) && !host.IsWaitingForExtensionProtection(tab) ? (host.ExtensionRestartNeeded ? "Restart Saker to load pages in this tab" : ExtensionChangesHoldText) : tab.Error!="" ? "This page didn't load. Try again or check the address" : host.IsWaitingForExtensionProtection(tab) ? WaitingText(host) : tab.Loading ? "Loading…" : tab.Stopped ? "Stopped" : extensionNotice.Length!=0 ? extensionNotice : "Ready";
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(StatusText,StatusText.Text==extensionNotice?"Ready":StatusText.Text);Title=(IsOwnedBrowserTab(tab)?OwnedExtensionTabLabel(tab):tab.Title)+" — "+SakerBrand.Name;RefreshFind(tab);UpdateCommandState();RefreshStartPage();RefreshDiscardedResourcePlaceholder();host.UpdateVisibility();RefreshExtensionStoreState();RefreshPictureInPictureButton();
    }
    private void BackClicked(object sender,RoutedEventArgs args) {if(SelectedTab is {IsExtensionHost:false} tab)host?.Back(tab);}
    private void ForwardClicked(object sender,RoutedEventArgs args) {if(SelectedTab is {IsExtensionHost:false} tab)host?.Forward(tab);}
    private void ReloadClicked(object sender,RoutedEventArgs args) {if(SelectedTab is {IsExtensionHost:false} tab)host?.ReloadStop(tab);}
    private void RetryClicked(object sender,RoutedEventArgs args) {if(SelectedTab is not {IsExtensionHost:false} tab)return;if(tab.InsecureFallback!=null && !tab.RendererTerminated)host?.OpenInsecureFallback(tab);else if(tab.RendererTerminated && IsFileAddress(tab.Committed))host?.ReloadStop(tab);else host?.Navigate(tab,tab.FailedUrl,browserFileIntent:HasFileIntent(tab));}
    // Retry keeps the permission of the failed load. A file link that a page
    // supplied was refused, and Retry must not turn it into the user's choice.
    private static bool HasFileIntent(EngineTab tab)=>BrowserFileNavigation.IntentFor(tab.FailedUrl,tab.BrowserFileIntentUrl)!=null;
    private static bool IsFileAddress(string address)=>Uri.TryCreate(address,UriKind.Absolute,out var uri) && uri.IsFile;
    private void EditAddressClicked(object sender,RoutedEventArgs args)=>FocusAddress();
    private void FocusAddress(bool selectAll=true){addressOwner=SelectedTab;AddressBox.Focus(FocusState.Programmatic);if(addressOwner is {Closed:false} tab)RefreshAddress(tab);if(selectAll)AddressBox.SelectAll();}
    private void AddressKeyDown(object sender,KeyRoutedEventArgs args)
    {
        if(SelectedTab is not {} tab || host==null)return;
        if(tab.IsExtensionHost){if(args.Key is VirtualKey.Enter or VirtualKey.Down or VirtualKey.Escape)args.Handled=true;return;}
        if(args.Key==VirtualKey.Down && (NativeWindow.GetKeyState(0x12)&0x8000)!=0){ShowAddressSuggestions();args.Handled=true;}
        else if(args.Key==VirtualKey.Enter){if(TryResolveAddress(AddressBox.Text,out var address,out var error)){host.Navigate(tab,address,browserFileIntent:true);if(tab.Error=="")host.FocusContent();}else{StatusText.Text=error;Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(StatusText,error);}args.Handled=true;}
        else if(args.Key==VirtualKey.Escape){tab.Editing=false;RefreshChrome(tab);AddressBox.SelectAll();args.Handled=true;}
    }
    private void AddressGotFocus(object sender,RoutedEventArgs args) {if(switchingTab)return;addressOwner=SelectedTab;if(addressOwner is {Closed:false} tab)RefreshAddress(tab);}
    private void AddressLostFocus(object sender,RoutedEventArgs args)
    {
        // Selection/focus event ordering varies between pointer and Ctrl+Tab.
        // Capture the owner before the shared address is repainted for another tab.
        var owner=addressOwner;addressOwner=null;if(switchingTab || owner==null || owner.Closed)return;
        var generation=selectionGeneration;
        DispatcherQueue.TryEnqueue(()=>{
            if(closing || generation!=selectionGeneration || owner.Closed || addressOwner==owner)return;
            if(SelectedTab==owner){owner.Editing=false;RefreshChrome(owner);AddressBox.Select(0,0);}
            // A background tab retains its already captured draft for selection.
        });
    }
    private async void ViewportLoaded(object sender,RoutedEventArgs args)
    {
        if(host!=null || closing || initializing)return;initializing=true;
        using var startupWork=StartupWorkDiagnostics.Begin(StartupWorkDiagnostics.Stage.ViewportStartup);
        try {
            using(StartupWorkDiagnostics.Begin(StartupWorkDiagnostics.Stage.ProfileInitialization))await InitializeProfileAsync();if(closing)return;
            using var startupCapabilities=extensions?.BeginStartupCapabilityBatch();
            // Verify fresh package bytes off the dispatcher before host creation.
            // No ordinary tab/native host is exposed during this await. The
            // retained leases bind the later UI-only parse/publication below.
            using var startupProvenance=await PrepareStartupProvenanceAsync(startupCapabilities);
            if(closing || windowCloseRequested)return;
            // Keep engine DLLs isolated from the self-contained .NET/WinUI runtime.
            var runtime=Environment.GetEnvironmentVariable("WEBKIT_RUNTIME") ?? Path.Combine(AppContext.BaseDirectory,"engine");
            string reviewedBackend;
            using(StartupWorkDiagnostics.Begin(StartupWorkDiagnostics.Stage.ReviewedBackendSelection))reviewedBackend=ReviewedExtensionBackends.Select(runtime);
            powerMonitor=new WindowsPowerMonitor(WinRT.Interop.WindowNative.GetWindowHandle(this),QueueMaintenance);
            using(StartupWorkDiagnostics.Begin(StartupWorkDiagnostics.Stage.HostConstruction))
            host=new WebKitHost(WinRT.Interop.WindowNative.GetWindowHandle(this),runtime,EngineChanged,extensions,profile?.DirectoryPath,
                // A private window runs no extensions, so it needs none of their page support.
                privateFrames:PrivateWindowSettings.Active?null:new ExtensionFrameProductionOptions(reviewedBackend),
                originalPolicies:PrivateWindowSettings.Active?null:new ExtensionRootPolicyOptions(reviewedBackend,DeclarativeHeaders:true));
            using(StartupWorkDiagnostics.Begin(StartupWorkDiagnostics.Stage.FeatureAttachment)){
            host.ActivityChanged=QueueMaintenance;
            host.OverlayChanged=UpdateExtensionWindowVisibility;
            host.AttachExtensionBrowser(this);
            host.AttachExtensionPermissions(ReviewExtensionPermissionsAsync);
            host.AttachExtensionOwnedTabs(this);
            host.AttachExtensionWindows(this);
            if(InitializeExtensionThemeUI())host.AttachExtensionTheme(this);
            host.AttachExtensionNotifications(this);
            host.ExtensionActionsChanged=RefreshExtensionToolbar;host.ExtensionActionAnchor=ExtensionActionAnchor;host.ExtensionActionReturnFocus=ReturnExtensionActionFocus;host.AttachExtensionActions();
            host.CanShowExtensionUi=()=>!closing && !windowCloseRequested && !appDialogActive && activeScriptRequest==null && !FileExchangeOverlayActive && !menuIsOpen;
            host.AttachExtensionCommands(IsReservedExtensionCommand);
            ExtensionTabEvent=(name,args)=>host?.PublishExtensionBrowserEvent(name,args);
            AttachWebsiteInteractions();
            AttachNativeInputControls();
            host.OpenContextUrlRequested=(tab,url,background)=>DispatcherQueue.TryEnqueue(()=>OpenContextTab(tab,url,background));
            host.InspectorUnavailable=(tab,message)=>DispatcherQueue.TryEnqueue(()=>{if(!closing && SelectedTab==tab)StatusText.Text=message;});
            AttachFileExchange();
            // A native AMO package click only schedules a browser-owned review.
            // The selected listing/profile and exact metadata are rechecked by
            // the UI after leaving WebKit's synchronous navigation policy.
            host.ExtensionStoreInstallRequested=(tab,url)=>DispatcherQueue.TryEnqueue(()=>{
                if(!closing && !windowCloseRequested && !tab.Closed && ReferenceEquals(SelectedTab,tab))RequestExtensionStoreInstall(tab,url);
            });
            AttachSiteAuthentication();
            AttachWebsitePermissions();
            AttachBrowserPrinting();
            AttachPictureInPictureUI();
            AttachDOMFullscreenUI();
            AttachExternalProtocols();
            host.DownloadsReset=DownloadListChanged;host.SetDarkPages(RootGrid.ActualTheme==ElementTheme.Dark);
            if(profile!=null){host.DownloadDirectory=profile.Settings.DownloadDirectory;_=InitializeDownloadListAsync(profile,host);}
            else if(PrivateWindowSettings.Active)host.DownloadDirectory=PrivateWindowSettings.Current.DownloadDirectory;
            InitializePrivateWindow();ApplyInterfacePreferences();
            host.ContentFocused=tab=>{
                if(closing || switchingTab || tab.Closed || SelectedTab!=tab)return;
                var editing=tab.Editing;tab.Editing=false;
                var ownedAddress=addressOwner==tab;if(ownedAddress)addressOwner=null;
                if(editing || ownedAddress){Log.Write("Native content focus ended address edit tab="+tab.Id);RefreshChrome(tab);}
            };
            host.FocusTraversal=(tab,backward)=>DispatcherQueue.TryEnqueue(()=>{
                if(closing || tab.Closed || SelectedTab!=tab || host==null || activeScriptRequest!=null || menuIsOpen)return;
                Log.Write("WebKit focus boundary tab="+tab.Id+" backward="+backward);
                if(backward){if(tab.FindOpen)FindCloseButton.Focus(FocusState.Programmatic);else MenuButton.Focus(FocusState.Programmatic);}else FocusTabs();
            });
            host.Shortcut=(key,control,shift,alt)=>{
                if(!IsShortcut(key,control,shift,alt))return false;
                var contentTab=host?.Selected;
                if(key==0x1B && host?.DOMFullscreenOwner is {} fullscreenOwner){DispatcherQueue.TryEnqueue(()=>host?.RequestExitDOMFullscreen(fullscreenOwner));return true;}
                if(key==0x1B && AppWindow.Presenter.Kind==AppWindowPresenterKind.FullScreen){DispatcherQueue.TryEnqueue(ToggleBrowserFullscreen);return true;}
                if(key==0x1B && contentTab is {FindOpen:true}){DispatcherQueue.TryEnqueue(()=>{if(!closing && !contentTab.Closed && SelectedTab==contentTab)CloseFind();});return true;}
                if(key==0x1B) {
                    // Escape originating in a native page targets its load, never
                    // XAML's stale edit/focus bookkeeping. Leave ordinary page
                    // Escape input alone when there is no navigation to stop.
                    if(contentTab is not {Closed:false,Loading:true,IsExtensionHost:false})return false;
                    DispatcherQueue.TryEnqueue(()=>{
                        if(closing || contentTab.Closed || SelectedTab!=contentTab || !contentTab.Loading || host==null)return;
                        contentTab.Editing=false;if(addressOwner==contentTab)addressOwner=null;
                        Log.Write("Native Escape stopping tab="+contentTab.Id);host.ReloadStop(contentTab);
                    });return true;
                }
                // Native F6 identifies its actual origin explicitly, rather than
                // trusting XAML's remembered focused element.
                DispatcherQueue.TryEnqueue(()=>{if(closing || contentTab is null || contentTab.Closed || SelectedTab!=contentTab)return;if(key==0x75)CycleFocus(shift,true);else HandleShortcut(key,control,shift,alt);});return true;
            };
            }
            // Provider attachment is synchronous and creates no ordinary tabs.
            // Publish one fully revalidated capability configuration before the
            // initial session or any deferred navigation can start. A failed
            // startup disposes the scope without publishing an intermediate set.
            if(items.Count!=0 || BrowserTabs.TabItems.Count!=0 || host.Selected!=null)
                throw new InvalidOperationException("Initial tabs must wait for startup capability publication.");
            if(startupCapabilities!=null)startupCapabilities.Complete(startupProvenance??throw new InvalidOperationException("Fresh startup provenance is unavailable."));
            RootGrid.XamlRoot.Changed+=(_,_)=>{UpdateCaptionInsets();UpdateBounds();};
            UpdateBounds();
            // Explicit copied-build opt-in remains OFF. A reviewed successor
            // may select true; the exact internal-ID CLI request is also required.
            if(Environment.GetCommandLineArgs().Any(value=>value.StartsWith(ReviewedStartupActivationArgument,StringComparison.Ordinal))){
                if(!await ActivateReviewedExtensionAtStartupAsync(developerOptIn:true) || closing || windowCloseRequested)return;
            }
            var initial=Environment.GetCommandLineArgs().Skip(1).FirstOrDefault(value=>Uri.TryCreate(value,UriKind.Absolute,out _));
            await StartSyncAddonsAtStartupAsync();if(closing || windowCloseRequested)return;
            using(StartupWorkDiagnostics.Begin(StartupWorkDiagnostics.Stage.InitialTabs))OpenInitialTabs(initial);InitializePerformancePhaseDiagnostics();QueueMaintenance();Log.Write("Actual WinUI XAML loaded; native Fluent/Mica and real WebKit attached");
            StartRegressionIfRequested();
        }catch(OperationCanceledException) when(closing || windowCloseRequested){return;}
        catch(Exception error){if(closing)return;Log.Write("Engine initialization failed: "+error);host?.Dispose();host=null;powerMonitor?.Dispose();powerMonitor=null;ErrorBar.Message="The pinned WebKit runtime could not be started. "+error.Message;ErrorBar.IsOpen=true;StatusText.Text="WebKit initialization failed";ReloadButton.IsEnabled=false;}
        finally{FinishStartupProvenancePreparation();}
        if(closing || windowCloseRequested)return;
        InitializeSakerUpdates();InitializeSync();DispatcherQueue.TryEnqueue(MaybeShowPasswordManagerOnboarding);
    }
    private void UpdateBounds()
    {
        if(host==null || closing || WebViewport.XamlRoot==null)return;
        EnforceDOMFullscreenChrome();
        var r=WebViewport.TransformToVisual(RootGrid).TransformBounds(new Windows.Foundation.Rect(0,0,WebViewport.ActualWidth,WebViewport.ActualHeight));
        var scale=WebViewport.XamlRoot.RasterizationScale;var x=(int)Math.Round(r.Left*scale);var y=(int)Math.Round(r.Top*scale);
        var width=Math.Max(0,(int)Math.Round(r.Right*scale)-x);var height=Math.Max(0,(int)Math.Round(r.Bottom*scale)-y);
        var bounds=(x,y,width,height,scale);if(lastBounds==bounds)return;lastBounds=bounds;
        host.DismissExtensionActionPopups();
        host.SetBounds(x,y,width,height,scale);Log.Write($"Viewport pixels={x},{y},{width},{height} scale={scale}");
    }
    private void ViewportSizeChanged(object sender,SizeChangedEventArgs args) {UpdateCaptionInsets();UpdateBounds();}
    private void FocusTabs()
    {
        if(BrowserTabs.SelectedItem is TabViewItem item)item.Focus(FocusState.Programmatic);
        else BrowserTabs.Focus(FocusState.Programmatic);
    }
    private void CycleFocus(bool backward,bool fromContent=false)
    {
        var hasFind=SelectedTab is {FindOpen:true};var contentRegion=hasFind ? 3 : 2;
        var region=fromContent ? contentRegion : 1;
        if(!fromContent) {
            var focused=FocusManager.GetFocusedElement(RootGrid.XamlRoot) as DependencyObject;
            for(var item=focused;item!=null;item=Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(item))
                if(ReferenceEquals(item,BrowserTabs)){region=0;break;}
                else if(hasFind && ReferenceEquals(item,FindPanel)){region=2;break;}
        }
        var count=contentRegion+1;var next=(region+(backward ? count-1 : 1))%count;
        if(next==contentRegion && (host==null || SelectedTab is not {Error:""}))next=backward ? contentRegion-1 : 0;
        Log.Write($"F6 focus region={region} next={next} backward={backward}");
        if(next==0)FocusTabs();else if(next==1)FocusAddress();else if(hasFind && next==2)FindBox.Focus(FocusState.Programmatic);else host?.FocusContent();
    }
    private static bool IsReservedExtensionCommand(uint key,bool control,bool shift,bool alt)=>IsShortcut(key,control,shift,alt) || ExtensionCommandKeyGesture.IsStandardReserved(key,control,shift,alt);
    private static bool IsShortcut(uint key,bool control,bool shift,bool alt)=>
        control && shift && !alt && key==0x79 && PerformancePhaseDiagnosticRequested()
        ||
        control && shift && !alt && key==0x7B && Environment.GetCommandLineArgs().Contains("--interaction-probe",StringComparer.Ordinal)
        ||
        control && shift && !alt && key==0x4E
        ||
        control && !alt && (key is 0x55 or 0x54 or 0x09 or 0x44 or 0x48 or 0x4A or 0x4F || shift && key is 0x41 or 0x42 || !shift && key is 0x50 or 0x4C or 0x57 or 0x52 or 0x46 or 0x30 or 0x60 or 0x6B or 0x6D or 0xBD || key==0xBB)
        || alt && !control && !shift && (key is 0x25 or 0x27)
        || !control && !alt && (key is 0x72 or 0x75 || !shift && key is 0x74 or 0x1B or 0x7A or 0x7B);
    private bool HandleShortcut(uint key,bool control,bool shift,bool alt)
    {
        if(closing || windowCloseRequested || menuIsOpen || activeScriptRequest!=null || appDialogActive || FileExchangeOverlayActive || !IsShortcut(key,control,shift,alt))return false;var tab=SelectedTab;
        Log.Write($"Shortcut key=0x{key:X} control={control} shift={shift} alt={alt} selected={tab?.Id}");
        if(control && shift && !alt && key==0x79){CollectPerformancePhaseDiagnostics();return true;}
        // A loopback-only, opt-in fault probe permits real input/recovery QA
        // without killing shared helper processes or exposing a product command.
        if(control && shift && key==0x7B) {
            if(tab!=null && Uri.TryCreate(tab.Committed,UriKind.Absolute,out var probeUri) && probeUri.IsLoopback)host?.Terminate(tab);
        }
        else if(control && key==0x55 && tab is {IsExtensionHost:false})ShowPageSource();
        else if(!control && !alt && key==0x7A)ToggleBrowserFullscreen();
        else if(!control && !alt && key==0x7B && tab is {IsExtensionHost:false})ShowInspector();
        else if(key==0x1B && host?.RequestExitDOMFullscreen()==true){}
        else if(key==0x1B && AppWindow.Presenter.Kind==AppWindowPresenterKind.FullScreen)ToggleBrowserFullscreen();
        else if(control && key==0x4C)FocusAddress();
        else if(control && key==0x44)BookmarkCurrentPage();
        else if(control && key==0x48)ShowLibrary(true);
        else if(control && key==0x4A)ShowDownloads();
        else if(control && key==0x4F)OpenLocalFile();
        else if(control && !shift && key==0x50)ShowBrowserPrintPreview();
        else if(control && shift && key==0x41)ShowTabSearch();
        else if(control && shift && key==0x42)ShowLibrary();
        else if(control && key==0x54 && shift)ReopenClosedTab();
        else if(control && key==0x54)AddTab();
        else if(control && shift && key==0x4E)OpenPrivateWindow();
        else if(control && key==0x46)ShowFind();
        else if(control && key is 0xBB or 0x6B)ChangeZoom(1);
        else if(control && key is 0xBD or 0x6D)ChangeZoom(-1);
        else if(control && key is 0x30 or 0x60)ChangeZoom(0);
        else if(control && key==0x57 && BrowserTabs.SelectedItem is TabViewItem item)CloseTab(item);
        else if(control && key==0x09)SelectNextTab(shift);
        else if(alt && key==0x25 && tab is {IsExtensionHost:false})host?.Back(tab);
        else if(alt && key==0x27 && tab is {IsExtensionHost:false})host?.Forward(tab);
        else if((control && key==0x52 || key==0x74) && tab is {Loading:false,IsExtensionHost:false})host?.ReloadStop(tab);
        else if(key==0x1B && tab is {} current){if(current.Editing){current.Editing=false;RefreshChrome(current);AddressBox.SelectAll();}else if(current.FindOpen)CloseFind();else if(current.Loading && !current.IsExtensionHost)host?.ReloadStop(current);}
        else if(key==0x72)FindNext(shift);
        else if(key==0x75)CycleFocus(shift);
        return true;
    }
}
