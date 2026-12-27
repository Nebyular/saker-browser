using SakerBrowser.Extensions;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace SakerBrowser;

public sealed partial class MainWindow
{
    private bool extensionStoreBusy,extensionStoreCommitting;
    private CancellationTokenSource? extensionStoreCancellation;
    private Func<bool>? extensionStoreSourceCurrent;
    private bool ExtensionStoreInstallCommitting=>extensionStoreCommitting;

    private void RefreshExtensionStoreState()
    {
        TryOpenPasswordManagerInstall();
        if(ExtensionStoreInstallButton==null)return;
        var available=!closing && !windowCloseRequested && profile!=null && extensions!=null
            && SelectedTab is {Closed:false,IsExtensionHost:false,RendererTerminated:false,DeferredRestoreUrl:null} tab
            && ExtensionStoreService.TryGetListing(tab.Committed,out _);
        ExtensionStoreInstallButton.Visibility=available?Visibility.Visible:Visibility.Collapsed;
        ExtensionStoreInstallButton.IsEnabled=available && !extensionStoreBusy;
        if(extensionStoreBusy && !extensionStoreCommitting && extensionStoreSourceCurrent?.Invoke()==false)extensionStoreCancellation?.Cancel();
    }

    private void InstallFromExtensionStore(object sender,RoutedEventArgs args)
    {
        if(SelectedTab is {} tab)ShowExtensionStoreInstall(tab,null);
    }

    // Only the native navigation policy calls this for an ordinary AMO page's
    // explicit package click. The service must match that exact file against
    // current listing metadata; a different version is never substituted.
    private void RequestExtensionStoreInstall(EngineTab tab,string packageUrl)
    {
        if(!ExtensionStoreService.IsOfficialPackageUrl(packageUrl) || !Uri.TryCreate(packageUrl,UriKind.Absolute,out var expected))return;
        ShowExtensionStoreInstall(tab,expected);
    }

    private async void ShowExtensionStoreInstall(EngineTab sourceTab,Uri? expectedPackage)
        =>await ShowExtensionStoreInstallAsync(sourceTab,expectedPackage);

    // Setup resumes only after this existing owner/source-bound review has
    // disposed its package and cleared dialog/installation ownership. Deferring
    // restart never grants a permission or bypasses the actual package review.
    private const string UnverifiedCopyMessage="An extension installed from a file uses this add-on's ID, and Saker cannot confirm that it is the real one. Remove it in Extensions, then add this one from the store.";
    private async Task<SetupAddonInstallOutcome> ShowExtensionStoreInstallAsync(EngineTab? sourceTab,Uri? expectedPackage,bool deferRestart=false,string? expectedSourceId=null,FirstLaunchAddon? setupAddon=null)
    {
        if(extensionStoreBusy || closing || windowCloseRequested || appDialogActive || activeScriptRequest!=null
            || profile is not {} owner || extensions is not {} manager)return new("unavailable","The extension review is unavailable. You can retry or continue setup.");
        Uri listing;
        if(setupAddon!=null){
            if(sourceTab!=null || expectedPackage!=null || !deferRestart || expectedSourceId!=setupAddon.ExtensionId
                || !ReferenceEquals(FirstLaunchSetupCatalog.Find(setupAddon.Id),setupAddon)
                || !ExtensionStoreService.TryGetListing(setupAddon.Listing.AbsoluteUri,out listing)
                || !SetupAddonReviewCurrent(setupAddon,listing,owner,manager))return new("unavailable","The selected setup extension review is no longer current.");
        }else if(sourceTab==null || !ReferenceEquals(SelectedTab,sourceTab) || sourceTab.Closed || sourceTab.IsExtensionHost
            || !ExtensionStoreService.TryGetListing(sourceTab.Committed,out listing))return new("unavailable","The extension review is unavailable. You can retry or continue setup.");
        var outcome=new SetupAddonInstallOutcome("cancelled","No extension was installed.");
        var generation=sourceTab?.DocumentGeneration??0;
        using var lifetime=new CancellationTokenSource();
        bool OwnerCurrent()=>!closing && !windowCloseRequested && ReferenceEquals(profile,owner) && ReferenceEquals(extensions,manager);
        bool SourceCurrent()=>OwnerCurrent() && (setupAddon!=null?SetupAddonReviewCurrent(setupAddon,listing,owner,manager)
            :sourceTab!=null && ReferenceEquals(SelectedTab,sourceTab) && !sourceTab.Closed && !sourceTab.IsExtensionHost
                && sourceTab.DocumentGeneration==generation && ExtensionStoreService.TryGetListing(sourceTab.Committed,out var current)
                && current.AbsoluteUri==listing.AbsoluteUri);
        extensionStoreBusy=true;extensionStoreCancellation=lifetime;extensionStoreSourceCurrent=SourceCurrent;RefreshExtensionStoreState();
        ExtensionStorePackage? package=null;InstalledExtension? inspected=null;
        Task? preparation=null;bool finished=false,reviewReady=false,openManager=false,restartRequested=false;
        var heading=Label("Getting extension details…");heading.FontSize=18;heading.FontWeight=Microsoft.UI.Text.FontWeights.SemiBold;heading.MaxLines=3;heading.TextTrimming=TextTrimming.CharacterEllipsis;
        var progress=new ProgressRing{IsActive=true,Width=24,Height=24,HorizontalAlignment=HorizontalAlignment.Left};
        var details=new StackPanel{Spacing=10};var notice=Label("Downloading the package from Firefox Add-ons. Nothing is installed until you confirm.");
        var manage=new Button{Content="Open Extensions",Visibility=Visibility.Collapsed};
        var body=Form();body.Children.Add(heading);body.Children.Add(progress);body.Children.Add(details);body.Children.Add(notice);body.Children.Add(manage);
        var scroller=new ScrollViewer{Content=body,MaxHeight=Math.Max(260,Math.Min(650,RootGrid.ActualHeight-190)),HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled};
        var dialog=new ContentDialog{Title="Install extension",Content=scroller,CloseButtonText="Cancel",DefaultButton=ContentDialogButton.Close};
        bool Visible()=>!finished && OwnerCurrent() && ReferenceEquals(appDialog,dialog);
        void Result(string text,bool mayRestart)
        {
            reviewReady=false;dialog.PrimaryButtonText="";dialog.IsPrimaryButtonEnabled=false;
            dialog.SecondaryButtonText=mayRestart && !deferRestart?"Apply changes":"";dialog.CloseButtonText="Done";
            heading.Text="Extension installation";progress.IsActive=false;progress.Visibility=Visibility.Collapsed;
            notice.Text=text;manage.Visibility=deferRestart?Visibility.Collapsed:Visibility.Visible;
        }
        async Task Prepare()
        {
            try{
                package=expectedPackage==null
                    ?await ExtensionStoreService.DownloadAsync(listing,lifetime.Token)
                    :await ExtensionStoreService.DownloadAsync(listing,expectedPackage,lifetime.Token);
                if(!Visible() || !SourceCurrent()){lifetime.Cancel();return;}
                inspected=await Task.Run(()=>manager.InspectPackage(package.PackagePath,lifetime.Token),lifetime.Token);
                if(!Visible() || !SourceCurrent()){lifetime.Cancel();return;}
                if(inspected.SourceId.Length==0 || inspected.SourceId!=package.SourceId || inspected.Version!=package.Version)
                    throw new InvalidDataException("The downloaded package's identifier or version does not match its Firefox Add-ons listing.");
                if(expectedSourceId!=null && inspected.SourceId!=expectedSourceId)
                    throw new InvalidDataException("This listing no longer matches the selected add-on. No extension was installed.");
                heading.Text=ExtensionDisplayName(inspected.Name)+" · "+StoreReviewText(inspected.Version);
                details.Children.Add(Label("Published on Firefox Add-ons by "+StoreReviewText(package.Publisher)));
                details.Children.Add(Label(package.ListingUrl.AbsoluteUri));
                var existing=manager.Installed.FirstOrDefault(entry=>entry.SourceId==inspected.SourceId);
                if(existing!=null && !manager.FromVerifiedStore(existing.Id)){
                    outcome=new("unavailable",UnverifiedCopyMessage);Result(UnverifiedCopyMessage,false);return;
                }
                if(existing!=null){
                    outcome=new(existing.Enabled?"already-installed":"installed-disabled",existing.Enabled?"Already installed in this profile.":"Already installed, but currently disabled. Manage it in Extensions.");
                    Result(existing.Version==inspected.Version
                        ?"This version is already installed in this profile. Open Extensions to manage it."
                        :"Version "+StoreReviewText(existing.Version)+" is already installed. Updating existing extensions is not supported yet; open Extensions to manage this package.",false);
                    return;
                }
                if(inspected.VersionWarning is {Length:>0} versionWarning)details.Children.Add(new InfoBar{IsOpen=true,IsClosable=false,Severity=InfoBarSeverity.Informational,Title="Firefox version",Message=versionWarning}); // Warning only (FF2b).
                if(inspected.Unsupported.Length!=0)details.Children.Add(new InfoBar{IsOpen=true,IsClosable=false,Severity=InfoBarSeverity.Warning,Title="Needs browser support",Message="This package can be saved in this profile, but cannot be enabled yet."});
                var hosts=RequestedExtensionWebsiteAccess(inspected);
                var api=inspected.Permissions.Where(permission=>!ExtensionManager.IsHostPermissionPattern(permission)).ToArray();
                details.Children.Add(Label("Requested browser permissions"));
                details.Children.Add(Label(api.Length==0?"No additional browser API permissions.":string.Join("\n",api.Select(StorePermissionText))));
                details.Children.Add(Label("Requested website access"));
                details.Children.Add(Label(hosts.Length==0?"No website access.":string.Join("\n",hosts.Select(StoreHostText).Distinct())));
                var scriptSites=inspected.ContentScripts.SelectMany(script=>script.Matches).Distinct(StringComparer.Ordinal).ToArray();
                if(scriptSites.Length!=0)details.Children.Add(new Expander{Header="Where packaged scripts run",Content=Label(string.Join("\n",scriptSites.Select(StoreHostText))),HorizontalAlignment=HorizontalAlignment.Stretch});
                if(scriptSites.Any(pattern=>pattern.StartsWith("file:",StringComparison.Ordinal)))details.Children.Add(Label("Local file page access stays off. Installing this extension does not grant access to files on your computer."));
                var integrity=new Expander{Header="Download details",Content=Label(package.IntegrityDescription),HorizontalAlignment=HorizontalAlignment.Stretch};details.Children.Add(integrity);
                if(inspected.Unsupported.Length!=0){
                    details.Children.Add(new Expander{Header="Missing browser support",Content=Label(string.Join("\n",inspected.Unsupported.Select(StoreReviewText))),HorizontalAlignment=HorizontalAlignment.Stretch});
                    dialog.PrimaryButtonText="Install disabled";notice.Text="Installing keeps this extension disabled. No unsupported permission or API will be granted.";
                }else{
                    dialog.PrimaryButtonText="Add extension";notice.Text="Add this extension and allow the requested permissions in this profile. Apply changes afterward to activate it.";
                }
                reviewReady=true;dialog.IsPrimaryButtonEnabled=true;progress.IsActive=false;progress.Visibility=Visibility.Collapsed;
            }catch(OperationCanceledException){outcome=new("cancelled","The store request was cancelled. No extension was installed.");if(Visible()){progress.IsActive=false;progress.Visibility=Visibility.Collapsed;notice.Text=outcome.Message;dialog.CloseButtonText="Close";}}
            catch(Exception error){outcome=new("failed","The extension could not be prepared: "+error.Message);if(Visible()){progress.IsActive=false;progress.Visibility=Visibility.Collapsed;notice.Text=outcome.Message;dialog.CloseButtonText="Close";}}
        }
        dialog.Opened+=(_,_)=>preparation=Prepare();
        dialog.Closing+=(_,args)=>{if(extensionStoreCommitting && !closing){args.Cancel=true;return;}lifetime.Cancel();};
        dialog.PrimaryButtonClick+=async(_,args)=>{
            args.Cancel=true;
            if(extensionStoreCommitting || !reviewReady || package==null || inspected==null || !SourceCurrent() || lifetime.IsCancellationRequested)return;
            var approved=inspected;var approvedPackage=package;
            reviewReady=false;extensionStoreCommitting=true;dialog.IsPrimaryButtonEnabled=false;dialog.CloseButtonText="Installing…";
            progress.Visibility=Visibility.Visible;progress.IsActive=true;notice.Text="Installing extension…";
            try{
                // The actual mutation is bound to the captured manager/profile.
                // A short main-window close guard keeps profile ownership until
                // installation finishes; after approval, source navigation does
                // not retarget the install into a different browsing profile.
                var installed=await Task.Run(()=>{
                    if(manager.Installed.Any(entry=>entry.SourceId==approved.SourceId))throw new InvalidOperationException("This extension was installed while its review was open. Open Extensions before trying again.");
                    approvedPackage.VerifyForInstall();
                    var entry=manager.InstallFromStore(approvedPackage);
                    // Never keep a package whose access was not the reviewed one (OF5).
                    if(!ExtensionManager.SameReviewedAccess(approved,entry)){manager.Uninstall(entry.Id);throw new InvalidDataException("The installed package did not match the reviewed identity or permissions, so it was removed again.");}
                    return entry;
                });
                if(!ReferenceEquals(profile,owner) || !ReferenceEquals(extensions,manager))return;
                string enableNotice="";bool enabled=false;
                if(approved.Unsupported.Length==0 && installed.Unsupported.Length==0){
                    try{manager.SetEnabled(installed.Id,true);enabled=true;}
                    catch(Exception error){enableNotice=" Enabling was not confirmed: "+error.Message;}
                }
                outcome=new(enabled?"installed":"installed-disabled",StoreReviewText(installed.Name)+(enabled?(deferRestart?" was added. Restart after setup to activate it.":" was added. Select Apply changes to activate it."):" was installed disabled. Open Extensions to review its status.")+enableNotice,enabled);
                if(Visible())Result(outcome.Message,enabled);
            }catch(Exception error){outcome=new("failed","Installation did not finish normally: "+error.Message+" Check Extensions before retrying; a package may already have been saved.");if(Visible())Result(outcome.Message,false);}
            finally{extensionStoreCommitting=false;RefreshExtensionStoreState();}
        };
        dialog.SecondaryButtonClick+=(_,_)=>restartRequested=true;
        manage.Click+=(_,_)=>{if(extensionStoreCommitting)return;openManager=true;dialog.Hide();};
        try{await ShowAppDialogAsync(dialog,consentDelay:true);}
        finally{
            finished=true;lifetime.Cancel();
            if(preparation!=null){try{await preparation;}catch{}}
            package?.Dispose();
            if(ReferenceEquals(extensionStoreCancellation,lifetime)){extensionStoreCancellation=null;extensionStoreSourceCurrent=null;extensionStoreBusy=false;}
            RefreshExtensionStoreState();
        }
        if(!OwnerCurrent())return outcome;
        if(!deferRestart){if(restartRequested)ApplyExtensionChanges();else if(openManager)ShowExtensions();}
        return outcome;
    }

    private static string StoreReviewText(string value)=>DisplayText.Clean(value,512);
    private static string StoreHostText(string pattern)=>pattern is "<all_urls>" or "*://*/*"?"All supported websites (HTTP and HTTPS)":pattern is "file:///*" or "file://*/*"?"Local file pages (access is off)":StoreReviewText(pattern);
    private static string StorePermissionText(string permission)=>permission switch{
        "activeTab"=>"Access the current tab when you explicitly invoke the extension",
        "tabs"=>"Read tab titles and addresses",
        "storage"=>"Save extension settings and data",
        "alarms"=>"Schedule extension tasks",
        "contextMenus" or "menus"=>"Add items to browser context menus",
        "theme"=>"Change browser theme colors",
        "webRequest"=>"Observe website network requests",
        "webRequestBlocking"=>"Block or change website network requests",
        "webRequestFilterResponse"=>"Filter response data on permitted websites",
        "webNavigation"=>"Observe navigation on permitted websites",
        "dns"=>"Resolve website domain names using Windows",
        "publicSuffix"=>"Classify domain names using the browser’s public suffix list",
        "privacy"=>"Control supported browser privacy preferences",
        "nativeMessaging"=>"Connect to a native application",
        "clipboardWrite"=>"Copy information to the clipboard",
        "downloads"=>"Download files and manage download records",
        "idle"=>"Detect when the computer is idle or locked",
        "notifications"=>"Display extension notifications",
        "management"=>"List installed extensions and manage supported themes",
        "declarativeNetRequestWithHostAccess"=>"Apply network rules on permitted websites",
        "unlimitedStorage"=>"Store extension data without the normal quota",
        "scripting"=>"Run scripts on permitted websites",
        _=>StoreReviewText(permission)};
}
