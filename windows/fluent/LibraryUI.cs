using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage.Pickers;
using Windows.System;

namespace SakerBrowser;

public sealed partial class MainWindow
{
    private ProfileStore? profile;
    private bool appDialogActive,restoringProfile;
    private ContentDialog? appDialog;
    private readonly Dictionary<EngineTab,(string Url,long Generation,Guid Visit)> recordedVisits=[];
    private readonly Dictionary<EngineTab,(DateTimeOffset Start,int Count)> visitRates=[];
    private const int VisitsPerMinute=30;
    // One history entry per document for changes after '#', and a limit on how
    // many entries one tab can add: a page can change its address in a loop.
    private bool ReuseVisit(EngineTab tab,(string Url,long Generation,Guid Visit) previous)
    {
        static string Document(string url){var end=url.IndexOf('#');return end<0?url:url[..end];}
        if(previous.Generation==tab.DocumentGeneration && Document(previous.Url)==Document(tab.Committed))return true;
        var now=DateTimeOffset.UtcNow;
        var rate=visitRates.TryGetValue(tab,out var saved) && now-saved.Start<TimeSpan.FromMinutes(1)?saved:(now,0);
        visitRates[tab]=(rate.Item1,rate.Item2+1);
        return rate.Item2>=VisitsPerMinute;
    }
    private readonly Dictionary<EngineTab,double> restoreZoom=[];

    // One XAML dialog at a time, also shared by files/library/settings. Native
    // HWND content is suppressed for the complete overlay lifetime.
    // consentDelay: for a prompt that a page or extension can make appear. Its
    // answers other than Close stay disabled for a moment after it opens and
    // after the window becomes active, so a click meant for the page cannot
    // land on them.
    private static readonly TimeSpan ConsentDelay=TimeSpan.FromMilliseconds(800);
    private void DelayConsent(ContentDialog dialog)
    {
        var primary=dialog.IsPrimaryButtonEnabled;var secondary=dialog.IsSecondaryButtonEnabled;var waiting=false;
        var wait=DispatcherQueue.CreateTimer();wait.Interval=ConsentDelay;wait.IsRepeating=false;
        void Hold(){
            if(!waiting){primary=dialog.IsPrimaryButtonEnabled;secondary=dialog.IsSecondaryButtonEnabled;waiting=true;}
            dialog.IsPrimaryButtonEnabled=false;dialog.IsSecondaryButtonEnabled=false;wait.Stop();wait.Start();
        }
        wait.Tick+=(_,_)=>{waiting=false;dialog.IsPrimaryButtonEnabled=primary;dialog.IsSecondaryButtonEnabled=secondary;};
        void WindowActivated(object sender,WindowActivatedEventArgs args){if(args.WindowActivationState!=WindowActivationState.Deactivated)Hold();}
        Hold();dialog.Opened+=(_,_)=>{Hold();Activated+=WindowActivated;};
        dialog.Closed+=(_,_)=>{wait.Stop();Activated-=WindowActivated;};
    }
    private async Task<ContentDialogResult> ShowAppDialogAsync(ContentDialog dialog,bool allowExtensionTabCreationWait=true,bool consentDelay=false)
    {
        if(closing || appDialogActive || activeScriptRequest!=null)return ContentDialogResult.None;
        appDialogActive=true;appDialog=dialog;appDialogAllowsExtensionTabCreationWait=allowExtensionTabCreationWait;dialog.XamlRoot=RootGrid.XamlRoot;UpdateOverlaySuppression();if(consentDelay)DelayConsent(dialog);
        try {return await dialog.ShowAsync();}
        finally {appDialog=null;appDialogActive=false;appDialogAllowsExtensionTabCreationWait=false;UpdateOverlaySuppression();if(!closing){QueueMaintenance();PumpScriptDialogs();if(SelectedTab is {} tab)QueueSelectedFocus(tab);DispatcherQueue.TryEnqueue(MaybeShowPasswordManagerOnboarding);DispatcherQueue.TryEnqueue(TryOpenPasswordManagerInstall);DrainDeferredExtensionTabCreations();PumpDownloadApplications();PumpWebsitePermissions();}}
    }
    private void RecordProfileState(EngineTab tab)
    {
        if(profile==null || restoringProfile || closing || tab.Closed || tab.IsExtensionHost || IsPrivateExtensionResource(tab.Committed))return;
        if(!tab.Loading && tab.Error=="" && !tab.Stopped && !tab.FileDownloadNavigation) {
            if(restoreZoom.Remove(tab,out var zoom))host?.SetZoom(tab,zoom);
            if(!recordedVisits.TryGetValue(tab,out var previous) || previous.Url!=tab.Committed || previous.Generation!=tab.DocumentGeneration) {
                Guid? reused=previous.Visit!=Guid.Empty && ReuseVisit(tab,previous)?previous.Visit:null;
                var visit=profile.AddVisit(tab.Committed,tab.Title,reused);
                if(visit!=null)recordedVisits[tab]=(tab.Committed,tab.DocumentGeneration,visit.Id);
            } else profile.UpdateVisitTitle(previous.Visit,tab.Title);
        }
        SaveSessionSnapshot();
    }
    private void SaveSessionSnapshot()
    {
        // A responsive startup can be closed while package verification is
        // awaiting a worker and no host/tabs exist. Preserve the saved session.
        if(profile==null || host==null || restoringProfile || SessionTabBatchActive || closing || windowCloseRequested)return;
        var tabs=ResourceAwareSessionTabs();
        profile.SaveSession(tabs,LogicalSessionSelectedIndex(),TabGroupInfos());NoteSharedTabs();if(tabSettleOwed)QueueTabSettle();
    }
    private async Task InitializeProfileAsync()
    {
        if(PrivateWindowSettings.Active)return;
        // Diagnostics use an ephemeral logical profile: never rewrite normal
        // browsing history/session just because an internal fixture was run.
        var arguments=Environment.GetCommandLineArgs();
        var directory=arguments.FirstOrDefault(arg=>arg.StartsWith("--profile-directory=",StringComparison.Ordinal))?["--profile-directory=".Length..];
        if(directory==null && arguments.Any(arg=>arg.StartsWith("--regression-output=",StringComparison.Ordinal) || arg.StartsWith("--resource-workload-output=",StringComparison.Ordinal)))return;
        var previous=profile;ProfileStore opened;
        using(StartupWorkDiagnostics.Begin(StartupWorkDiagnostics.Stage.ProfileOpen))opened=await ProfileStore.OpenAsync(directory);
        var published=false;SakerBrowser.Extensions.ExtensionManager? loaded=null;
        try{
            if(closing || windowCloseRequested || !ReferenceEquals(profile,previous))return;
            using(StartupWorkDiagnostics.Begin(StartupWorkDiagnostics.Stage.WebsiteDataPreparation))await ProfileWebsiteData.PrepareAsync(opened.DirectoryPath);
            if(closing || windowCloseRequested || !ReferenceEquals(profile,previous))return;
            // Initial manifest/provenance validation can read/decompress every
            // original package member. Keep it off the XAML dispatcher without
            // skipping any checks. Retain this LOCAL profile and ownership lock
            // until the worker finishes; Cleanup cannot dispose an unpublished
            // profile beneath an in-flight migration/validation.
            Exception? loadError=null;
            try{loaded=await LoadStartupExtensionManagerAsync(Path.Combine(opened.DirectoryPath,"Extensions"));}
            catch(Exception error){loadError=error;}
            if(loaded!=null){
                if(pendingStartupRegistryManager!=null)throw new InvalidOperationException("A startup registry manager is already owned.");
                pendingStartupRegistryManager=loaded;
            }
            if(closing || windowCloseRequested || !ReferenceEquals(profile,previous))return;
            WebsitePermissionStore permissions;
            using(StartupWorkDiagnostics.Begin(StartupWorkDiagnostics.Stage.WebsitePermissionsOpen))permissions=await WebsitePermissionStore.OpenAsync(opened.DirectoryPath);
            if(closing || windowCloseRequested || !ReferenceEquals(profile,previous))return;
            using var publicationWork=StartupWorkDiagnostics.Begin(StartupWorkDiagnostics.Stage.ProfilePublication);
            websitePermissionStore=permissions;profile=opened;published=true;ConfigureProfileTaskbarRelaunch(opened);InitializeSiteIcons(opened);await InitializeInterfacePreferencesAsync(opened);
            await InitializePdfOpenPreferencesAsync(opened);
            if(closing || windowCloseRequested || !ReferenceEquals(profile,opened))return;
            // Publish only on the original live UI/profile continuation. A failed
            // extension load still leaves the ordinary browser profile usable.
            if(loadError==null){
                try{
                    extensions=loaded!;InitializeExtensionToolbarPreferences(extensions);
                    _=Interlocked.CompareExchange(ref pendingStartupRegistryManager,null,loaded);
                }
                catch(Exception error){loadError=error;}
            }
            if(loadError!=null){extensionInitializationError="Saved extension configuration could not be loaded. Existing files were preserved. "+loadError.Message;Log.Write("Extension configuration unavailable: "+loadError.GetType().Name);}
        }finally{
            // A closed/failed UI continuation may never publish this manager or
            // begin its startup batch. Release its retained verification before
            // releasing the local profile ownership lock.
            if(loaded!=null)_=Interlocked.CompareExchange(ref pendingStartupRegistryManager,null,loaded);
            if(!ReferenceEquals(extensions,loaded))loaded?.RetireStartupRegistryVerification();
            if(!published)await opened.DisposeAsync();
        }
    }
    private void OpenInitialTabs(string? requested)
    {
        // An explicit browser restart restores ordinary saved tabs once without
        // changing the user's normal startup preference or persisting owned pages.
        var restart=Environment.GetCommandLineArgs().Contains("--restore-session-on-restart",StringComparer.Ordinal);
        var plan=DeferredSessionTab.Plan(profile?.SavedSession,profile?.Settings.RestoreSession==true || restart,requested,profile!=null && SyncIsSetUp(profile));
        restoringProfile=true;
        try {
            using var batch=BeginSessionTabBatch(preserveSelection:false,saveOnDispose:false);
            RestoreTabGroups(profile?.SavedSession.Groups);
            foreach(var record in plan.Tabs)AppendDeferredSessionTab(record);
            BrowserTabs.SelectedIndex=plan.SelectedIndex;
        }finally{restoringProfile=false;}
        ApplySelectedLogicalTab();SaveSessionSnapshot();PublishExtensionTabState();
        if(plan.RequestedTabRejected)StatusText.Text="You already have 500 tabs, and they've all been kept. Close one to open this address.";
        if(profile?.RecoveryNotice is {} notice)ShowProfileNotice(notice);
    }
    private async void ShowProfileNotice(string notice)
    {
        try{
            while(!closing && appDialogActive)await Task.Delay(500);
            if(!closing)await ShowAppDialogAsync(new ContentDialog{Title="Problem with your profile",Content=notice,CloseButtonText="OK",DefaultButton=ContentDialogButton.Close});
        }catch(Exception error){Log.Write("Profile notice: "+error.GetType().Name);}
    }
    private void EnsureRestoredTabLoaded(EngineTab tab)
    {
        if(tab.DeferredRestoreUrl is not {} url)return;host?.Navigate(tab,url,browserFileIntent:BrowserFileNavigation.IntentFor(url,tab.BrowserFileIntentUrl)!=null);tab.DeferredRestoreUrl=null;
    }
    private static bool NavigableUrl(string text)=>Uri.TryCreate(text,UriKind.Absolute,out var uri) && uri.UserInfo=="" && (uri.Scheme is "http" or "https" or "file" || uri.AbsoluteUri=="about:blank");
    private bool TryResolveAddress(string text,out string url,out string error)
    {
        text=text.Trim();url="";error="";if(text.Length==0){url="about:blank";return true;}
        if(NavigableUrl(text)){url=text;return true;}
        var explicitSearch=ExternalApplicationBroker.IsKnownSearchOperatorQuery(text);
        if(!explicitSearch && ExternalApplicationBroker.IsBareHostPortAddress(text)){url="https://"+text;return true;}
        if(!explicitSearch && TryHandleAddressProtocol(text,out var protocolStatus)){error=protocolStatus;return false;}
        if(!explicitSearch && !text.Any(char.IsWhiteSpace) && (text.Contains('.') || text.StartsWith("localhost",StringComparison.OrdinalIgnoreCase) || text.StartsWith("127.") || text.StartsWith('['))){url="https://"+text;return true;}
        // Only an explicit submit resolves a query. Rejection retains the draft;
        // no fallback provider or accidental reload sends it somewhere else.
        if(PrivateWindowSettings.Active)return PrivateWindowSettings.Current.TryResolveSearch(text,out url,out error);
        if(profile==null){error="Search settings are unavailable.";return false;}
        return SearchTemplate.TryResolveQuery(profile.Settings,profile.SearchEngines,text,out url,out error);
    }
    private static TextBlock Label(string text)=>new(){Text=text,TextWrapping=TextWrapping.Wrap};
    private static StackPanel Form()=>new(){Spacing=12,MinWidth=400,MaxWidth=640};
    private async void BookmarkCurrentPage()
    {
        if(profile==null || SelectedTab is not {IsExtensionHost:false} tab || !NavigableUrl(tab.Committed) || IsPrivateExtensionResource(tab.Committed))return;
        var pageUrl=tab.Committed;if(pageUrl=="about:blank")return;
        var existing=profile.Bookmarks.FirstOrDefault(value=>value.Url==pageUrl);
        var title=new TextBox{Header="Name",Text=existing?.Title??tab.Title};
        var folder=new TextBox{Header="Folder",Text=existing?.Folder??""};
        var body=Form();body.Children.Add(title);body.Children.Add(folder);body.Children.Add(Label(pageUrl));
        var dialog=new ContentDialog{Title=existing==null ? "Add bookmark" : "Edit bookmark",Content=body,PrimaryButtonText="Save",SecondaryButtonText=existing==null ? "" : "Remove",CloseButtonText="Cancel",DefaultButton=ContentDialogButton.Primary};
        var result=await ShowAppDialogAsync(dialog);
        if(result==ContentDialogResult.Primary)profile.UpsertBookmark(title.Text,pageUrl,folder.Text,existing?.Id);
        else if(result==ContentDialogResult.Secondary && existing!=null)profile.RemoveBookmark(existing.Id);
    }
    private async void ShowLibrary(bool history=false,string? initialQuery=null)
    {
        if(profile==null)return;var owner=profile;
        var query=new TextBox{PlaceholderText=history ? "Search history by title or address" : "Search bookmarks",Text=initialQuery??""};
        var results=new ListView{MaxHeight=360,SelectionMode=ListViewSelectionMode.Single};
        var body=Form();body.Children.Add(query);body.Children.Add(results);
        var buttons=new StackPanel{Orientation=Orientation.Horizontal,Spacing=8};
        var remove=new Button{Content="Delete selected"};buttons.Children.Add(remove);
        if(!history) {
            var import=new Button{Content="Import HTML"};var export=new Button{Content="Export HTML"};
            buttons.Children.Add(import);buttons.Children.Add(export);
            import.Click+=async(_,_)=>{try {var picker=new FileOpenPicker();WinRT.Interop.InitializeWithWindow.Initialize(picker,WinRT.Interop.WindowNative.GetWindowHandle(this));picker.FileTypeFilter.Add(".html");picker.FileTypeFilter.Add(".htm");var file=await picker.PickSingleFileAsync();if(file!=null){await profile.ImportBookmarksHtmlAsync(file.Path);Refresh();}}catch(Exception error){query.PlaceholderText=error.Message;}};
            export.Click+=async(_,_)=>{try {var picker=new FileSavePicker{SuggestedFileName="bookmarks"};WinRT.Interop.InitializeWithWindow.Initialize(picker,WinRT.Interop.WindowNative.GetWindowHandle(this));picker.FileTypeChoices.Add("HTML",new List<string>{".html"});var file=await picker.PickSaveFileAsync();if(file!=null)await profile.ExportBookmarksHtmlAsync(file.Path,overwrite:true);}catch(Exception error){query.PlaceholderText=error.Message;}};
        }
        body.Children.Add(buttons);
        var deletionStatus=Label("");if(history)body.Children.Add(deletionStatus);
        void Refresh() {
            results.Items.Clear();
            if(history)foreach(var entry in profile.QueryHistory(query.Text).Take(200))results.Items.Add(new ListViewItem{Tag=entry,Content=SiteIconRow(entry.Url,entry.Title+"\n"+entry.Url+"\n"+entry.VisitedUtc.ToLocalTime().ToString("g"))});
            else foreach(var entry in profile.QueryBookmarks(query.Text).Take(200))results.Items.Add(new ListViewItem{Tag=entry,Content=SiteIconRow(entry.Url,(entry.Folder=="" ? "" : entry.Folder+" / ")+entry.Title+"\n"+entry.Url)});
        }
        query.TextChanged+=(_,_)=>Refresh();
        remove.Click+=async(_,_)=>{
            if(closing || !ReferenceEquals(profile,owner) || !remove.IsEnabled || results.SelectedItem is not ListViewItem item)return;
            if(item.Tag is BookmarkRecord bookmark){owner.RemoveBookmark(bookmark.Id);Refresh();return;}
            if(item.Tag is not HistoryRecord visit)return;
            remove.IsEnabled=false;deletionStatus.Text="Removing history entry…";
            try{
                owner.DeleteVisit(visit.Id);await owner.FlushAsync();
                if(!closing && ReferenceEquals(profile,owner)){deletionStatus.Text="History entry removed.";PruneSiteIcons(owner);Refresh();}
            }catch(Exception error){
                if(!closing && ReferenceEquals(profile,owner)){deletionStatus.Text="Some history couldn't be removed: "+error.Message;Refresh();}
            }finally{if(!closing && ReferenceEquals(profile,owner))remove.IsEnabled=true;}
        };
        Refresh();
        var dialog=new ContentDialog{Title=history ? "Browsing history" : "Bookmarks",Content=body,PrimaryButtonText="Open selected",CloseButtonText="Close"};
        if(await ShowAppDialogAsync(dialog)==ContentDialogResult.Primary && results.SelectedItem is ListViewItem selected) {
            var url=selected.Tag is BookmarkRecord bookmark ? bookmark.Url : (selected.Tag as HistoryRecord)?.Url;
            if(url!=null)AddTab(url,browserFileIntent:true);
        }
    }
    private async void ShowSettings()
    {
        if(profile==null)return;
        var owner=profile;var settings=owner.Settings;var engines=owner.SearchEngines;var shown=interfacePreferences;var body=Form();
        var searchChoices=new[]{"None","Bing","Google","DuckDuckGo","Brave"}.Select(p=>new SearchProviderChoice(p,null,p)).Concat(engines.Records.Select(r=>new SearchProviderChoice("Custom",r.Id,r.Definition.Name+" — "+SearchTemplate.Authority(r.Definition.Template)))).ToArray();
        var search=new ComboBox{Header="Search provider",ItemsSource=searchChoices,SelectedItem=searchChoices.FirstOrDefault(c=>c.Provider==settings.SearchProvider&&c.Id==settings.CustomSearchEngineId),HorizontalAlignment=HorizontalAlignment.Stretch};
        var manageSearch=new Button{Content="Manage custom search engines…"};bool manageRequested=false,setupRequested=false,profilesRequested=false,syncRequested=false;
        var restore=new ToggleSwitch{Header="Startup",OnContent="Restore previous tabs",OffContent="Start with a new tab",IsOn=settings.RestoreSession};
        var download=new TextBox{Header="Download folder",Text=settings.DownloadDirectory};
        var keepHistory=new ToggleSwitch{Header="History retention",OnContent="Keep history until I clear it",OffContent="Remove older visits",IsOn=settings.HistoryRetentionDays==0};
        var retention=new NumberBox{Header="History retention in days",Minimum=1,Maximum=3650,Value=settings.HistoryRetentionDays==0?90:settings.HistoryRetentionDays,IsEnabled=!keepHistory.IsOn,SpinButtonPlacementMode=NumberBoxSpinButtonPlacementMode.Compact};
        keepHistory.Toggled+=(_,_)=>retention.IsEnabled=!keepHistory.IsOn;
        var starButton=new ToggleSwitch{Header="Bookmarks button in the toolbar",IsOn=interfacePreferences.ShowBookmarksButton};
        body.Children.Add(search);body.Children.Add(manageSearch);body.Children.Add(restore);body.Children.Add(starButton);body.Children.Add(download);body.Children.Add(keepHistory);body.Children.Add(retention);
        var httpsOnly=new ToggleSwitch{Header="HTTPS-only mode",OnContent="Try HTTPS first, and ask before opening an HTTP site",OffContent="Off",IsOn=interfacePreferences.HttpsOnly};
        var privacyControl=new ToggleSwitch{Header="Ask websites not to sell or share my data",OnContent="On (Global Privacy Control)",OffContent="Off",IsOn=interfacePreferences.GlobalPrivacyControl};
        var autoplay=new ToggleSwitch{Header="Play media with sound automatically",OnContent="On",OffContent="Wait for a click",IsOn=interfacePreferences.AutoplaySound};
        var sleepChoices=new[]{0,5,15,30,60,120,240}.Append(interfacePreferences.SleepTabsAfterMinutes).Distinct().Order().ToArray();
        var sleep=new ComboBox{Header="Put unused tabs to sleep",ItemsSource=sleepChoices.Select(value=>value==0?"Never":value<60?"After "+value+" minutes":value==60?"After 1 hour":value%60==0?"After "+value/60+" hours":"After "+value+" minutes").ToArray(),SelectedIndex=Array.IndexOf(sleepChoices,interfacePreferences.SleepTabsAfterMinutes),HorizontalAlignment=HorizontalAlignment.Stretch};
        body.Children.Add(httpsOnly);body.Children.Add(privacyControl);body.Children.Add(autoplay);body.Children.Add(sleep);
        body.Children.Add(Label("Sleeping tabs free memory and load again when selected. Tabs playing media, or with unsaved form entries, stay awake. With battery saver on, unused tabs sleep after 5 minutes."));
        body.Children.Add(Label("A search is sent only when you press Enter. Restoring tabs brings back their addresses and zoom, but nothing you'd typed into forms."));
        var syncSettings=new Button{Content="Sync…"};var setup=new Button{Content="Set up browser…"};var profiles=new Button{Content="Profiles…"};
        body.Children.Add(syncSettings);body.Children.Add(Label("Keep this profile the same on your other devices, through a Saker Sync Server you run yourself."));
        body.Children.Add(setup);body.Children.Add(profiles);
        body.Children.Add(Label("Open setup again to choose add-ons and how PDFs open, or manage your profiles."));
        var updateSettingsRefresh=AddSakerUpdateSettings(body);
        body.Children.Add(Label("Update settings are saved as soon as you change them. The development feedback settings have their own Save button."));
        AddDeveloperFeedbackSettings(body);
        var status=Label("");body.Children.Add(status);
        var dialog=new ContentDialog{Title="Settings",Content=new ScrollViewer{Content=body,MaxHeight=Math.Max(240,Math.Min(600,RootGrid.ActualHeight-240)),HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled},PrimaryButtonText="Save",CloseButtonText="Cancel"};
        var committed=false;
        manageSearch.Click+=(_,_)=>{if(committed)return;manageRequested=true;dialog.Hide();};
        setup.Click+=(_,_)=>{if(committed)return;setupRequested=true;dialog.Hide();};
        profiles.Click+=(_,_)=>{if(committed)return;profilesRequested=true;dialog.Hide();};
        syncSettings.Click+=(_,_)=>{if(committed)return;syncRequested=true;dialog.Hide();};
        dialog.PrimaryButtonClick+=async(_,args)=>{
            var deferral=args.GetDeferral();
            try {
                if(!ReferenceEquals(profile,owner) || closing)throw new InvalidOperationException("This profile is no longer available.");
                if(!committed) {
                    var path=Path.GetFullPath(download.Text);
                    // Only what the user changed in the dialog is written. What an
                    // import or Sync changed meanwhile stays.
                    var choice=search.SelectedItem as SearchProviderChoice??throw new InvalidOperationException("Choose a search provider");
                    var wanted=settings with{SearchProvider=choice.Provider,CustomSearchEngineId=choice.Id,RestoreSession=restore.IsOn,DownloadDirectory=path,HistoryRetentionDays=keepHistory.IsOn?0:(int)retention.Value};
                    var now=owner.Settings;owner.UpdateSettings(now.Edited(settings,wanted),now,owner.SearchEngines);
                    committed=true;if(host!=null)host.DownloadDirectory=owner.Settings.DownloadDirectory;
                    search.IsEnabled=manageSearch.IsEnabled=restore.IsEnabled=download.IsEnabled=keepHistory.IsEnabled=retention.IsEnabled=false;
                    dialog.CloseButtonText="Close";
                }
                // Publication precedes persistence. A failed write keeps the
                // applied values; Retry saving only flushes that committed state.
                await owner.FlushAsync();await SaveInterfacePreferencesAsync(owner,interfacePreferences.Edited(shown,shown with{ShowBookmarksButton=starButton.IsOn,HttpsOnly=httpsOnly.IsOn,GlobalPrivacyControl=privacyControl.IsOn,AutoplaySound=autoplay.IsOn,SleepTabsAfterMinutes=sleepChoices[Math.Max(0,sleep.SelectedIndex)]}));
            }
            catch(Exception error){args.Cancel=true;dialog.PrimaryButtonText=committed?"Retry saving":"Save";status.Text=(committed?"Your settings are in use, but couldn't be saved. Try saving again now, or close this and try later. ":"")+error.Message;}
            finally{deferral.Complete();}
        };
        sakerUpdateUiChanged=updateSettingsRefresh;updateSettingsRefresh();
        try{await ShowAppDialogAsync(dialog);}finally{if(ReferenceEquals(sakerUpdateUiChanged,updateSettingsRefresh))sakerUpdateUiChanged=null;}
        if(!closing && ReferenceEquals(profile,owner)){
            if(setupRequested)ShowFirstLaunchSetup();
            else if(profilesRequested)ShowProfileManager();
            else if(syncRequested)ShowSyncSettings();
            else if(manageRequested){await ShowSearchEnginesAsync(owner);if(!closing&&ReferenceEquals(profile,owner))ShowSettings();}
        }
    }
    private void ClearHistoryRecords(ProfileStore owner)
    {
        owner.ClearHistory();recordedVisits.Clear();PruneSiteIcons(owner);
        foreach(var record in closedTabs)record.Snapshot.Dispose();
        closedTabs.Clear();ReopenMenuItem.IsEnabled=false;UpdateTabRecoveryMenuState();Log.RemoveOld();
    }
    private async void ShowClearHistory()
    {
        if(profile==null || closing)return;var owner=profile;
        var dialog=new ContentDialog{Title="Clear browsing history?",Content="Remove saved page visits and recently closed tabs from this profile. Imported sessions, bookmarks, website cookies and downloaded files are kept.",PrimaryButtonText="Clear history",CloseButtonText="Cancel",DefaultButton=ContentDialogButton.Close};
        if(await ShowAppDialogAsync(dialog)!=ContentDialogResult.Primary || closing || !ReferenceEquals(profile,owner))return;
        try{
            ClearHistoryRecords(owner);StatusText.Text="Clearing browsing history…";
            await owner.FlushAsync();
            if(!closing && ReferenceEquals(profile,owner))StatusText.Text="Browsing history cleared.";
        }catch(Exception error){if(!closing && ReferenceEquals(profile,owner))StatusText.Text="Some history couldn't be cleared: "+error.Message;}
    }
    private async void OpenLocalFile()
    {
        try {var picker=new FileOpenPicker();WinRT.Interop.InitializeWithWindow.Initialize(picker,WinRT.Interop.WindowNative.GetWindowHandle(this));picker.FileTypeFilter.Add("*");var file=await picker.PickSingleFileAsync();if(file!=null)AddTab(new Uri(file.Path).AbsoluteUri,browserFileIntent:true);}
        catch(Exception error){Log.Write("Open local file: "+error.Message);}
    }
    private async void ShowClearBrowsingData()
    {
        if(profile==null || host==null || closing)return;var owner=profile;var engine=host;
        var body=Form();body.Children.Add(Label("This clears what you select for every site in this profile, however old it is. Bookmarks and downloaded files are kept. Reload open pages afterwards."));
        var history=new CheckBox{Content="Browsing history",IsChecked=true};
        var downloadEntries=new CheckBox{Content="Downloads list (the files are kept)",IsChecked=true};
        var sessions=new CheckBox{Content="Imported sessions"};
        var importedDownloads=new CheckBox{Content="Imported download history"};
        var updateBackups=new CheckBox{Content="Profile copies made by updates (returning to the Release version may then start with an empty profile)"};
        var cookies=new CheckBox{Content="Cookies (sign out of websites)"};
        var storage=new CheckBox{Content="Website storage and service workers"};
        var cache=new CheckBox{Content="Cached pages and resources"};
        var addresses=new CheckBox{Content="Saved addresses and contact details"};
        var formValues=new CheckBox{Content="Saved form values",IsChecked=false};
        body.Children.Add(history);body.Children.Add(downloadEntries);body.Children.Add(sessions);body.Children.Add(importedDownloads);body.Children.Add(updateBackups);body.Children.Add(cookies);body.Children.Add(storage);body.Children.Add(cache);body.Children.Add(addresses);body.Children.Add(formValues);
        if(await ShowAppDialogAsync(new ContentDialog{Title="Clear browsing data",Content=body,PrimaryButtonText="Clear selected",CloseButtonText="Cancel",DefaultButton=ContentDialogButton.Close})!=ContentDialogResult.Primary)return;
        if(closing || !ReferenceEquals(profile,owner) || !ReferenceEquals(host,engine))return;
        try {
            if(history.IsChecked==true)ClearHistoryRecords(owner);
            if(sessions.IsChecked==true)owner.ClearImportedSessions();
            if(importedDownloads.IsChecked==true)owner.ClearDownloadHistory();
            if(downloadEntries.IsChecked==true)engine.RemoveFinishedDownloads();
            if(addresses.IsChecked==true || formValues.IsChecked==true)await owner.ClearSecureDataAsync(false,false,addresses.IsChecked==true,formValues.IsChecked==true);
            // Website data is cleared even if the profile could not be saved.
            Exception? unsaved=null;try{await owner.FlushAsync();}catch(Exception error){unsaved=error;}
            if(closing || !ReferenceEquals(host,engine))return;
            WebsiteDataCategory categories=0;
            if(cookies.IsChecked==true)categories|=WebsiteDataCategory.Cookies;
            if(storage.IsChecked==true)categories|=WebsiteDataCategory.LocalStorage|WebsiteDataCategory.IndexedDB|WebsiteDataCategory.CacheStorage|WebsiteDataCategory.ServiceWorkers;
            if(cache.IsChecked==true)categories|=WebsiteDataCategory.NetworkCache|WebsiteDataCategory.MemoryCache;
            if(categories!=0)await ProfileWebsiteData.ClearAsync(engine.WebsiteDataStore,categories);
            if(updateBackups.IsChecked==true)await RemoveSakerProfileBackupsAsync(owner.DirectoryPath);
            if(unsaved!=null)throw unsaved;
            if(!closing)StatusText.Text="Browsing data cleared. Reload open pages for this to take effect there.";
        }catch(Exception error){if(!closing)StatusText.Text="Some browsing data could not be cleared: "+error.Message;}
    }
    private void DuplicateTab(){if(SelectedTab is {IsExtensionHost:false} tab && !IsPrivateExtensionResource(tab.Committed)){var url=tab.Committed=="" ? "about:blank" : tab.Committed;AddTab(url,browserFileIntent:host?.BrowserFileIntentSnapshot(tab,url)!=null,group:BrowserTabs.SelectedItem is TabViewItem item?GroupOf(item):null);}}
    private async void ShowTabSearch()
    {
        var query=new TextBox{PlaceholderText="Search open tabs"};var list=new ListView{MaxHeight=360};var body=Form();body.Children.Add(query);body.Children.Add(list);
        void Refresh(){list.Items.Clear();foreach(var tabItem in BrowserTabs.TabItems.OfType<TabViewItem>()){if(LogicalSessionTab(tabItem) is {} tab && (tab.Title.Contains(query.Text,StringComparison.OrdinalIgnoreCase)||tab.Url.Contains(query.Text,StringComparison.OrdinalIgnoreCase)))list.Items.Add(new ListViewItem{Tag=tabItem,Content=(tab.Title==""?WebKitHost.Fallback(tab.Url):tab.Title)+"\n"+tab.Url});}}
        query.TextChanged+=(_,_)=>Refresh();Refresh();
        if(await ShowAppDialogAsync(new ContentDialog{Title="Search tabs",Content=body,PrimaryButtonText="Switch to tab",CloseButtonText="Close"})==ContentDialogResult.Primary && list.SelectedItem is ListViewItem item && item.Tag is TabViewItem chosen && BrowserTabs.TabItems.Contains(chosen)){BrowserTabs.SelectedItem=chosen;ApplySelectedLogicalTab();}
    }
    private void MenuBookmark(object sender,RoutedEventArgs args)=>MenuAction(BookmarkCurrentPage);
    private void MenuBookmarks(object sender,RoutedEventArgs args)=>MenuAction(()=>ShowLibrary());
    private void MenuHistory(object sender,RoutedEventArgs args)=>MenuAction(()=>ShowLibrary(true));
    private void MenuSettings(object sender,RoutedEventArgs args)=>MenuAction(ShowSettings);
    private void MenuClearHistory(object sender,RoutedEventArgs args)=>MenuAction(ShowClearHistory);
    private void MenuClearData(object sender,RoutedEventArgs args)=>MenuAction(ShowClearBrowsingData);
    private void MenuDownloads(object sender,RoutedEventArgs args)=>MenuAction(ShowDownloads);
    private void MenuOpenFile(object sender,RoutedEventArgs args)=>MenuAction(OpenLocalFile);
    private void MenuDuplicate(object sender,RoutedEventArgs args)=>MenuAction(DuplicateTab);
    private void MenuTabSearch(object sender,RoutedEventArgs args)=>MenuAction(ShowTabSearch);
}

internal sealed partial class EngineTab
{
    // Native page/view exists, but the saved site has not loaded this run.
    internal string? DeferredRestoreUrl;
}
