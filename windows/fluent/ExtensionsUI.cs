using SakerBrowser.Extensions;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;

namespace SakerBrowser;

public sealed partial class MainWindow
{
    private ExtensionManager? extensions;
    private string? extensionInitializationError;

    // MV2 declares website patterns inside permissions; MV3 uses
    // host_permissions. Content scripts run on their own sites without either.
    // This is requested metadata, never an optional grant.
    private static string[] RequestedExtensionWebsiteAccess(InstalledExtension entry)
        =>BroadestFirst(entry.Permissions.Where(ExtensionManager.IsHostPermissionPattern).Concat(entry.HostPermissions??[]).Concat(entry.ContentScripts.SelectMany(script=>script.Matches)));

    private async void ShowExtensions()
    {
        if(closing || appDialogActive)return;
        if(extensions is not {} manager){
            await ShowAppDialogAsync(new ContentDialog{Title="Extensions unavailable",Content=extensionInitializationError??"The extension host could not be started for this profile.",CloseButtonText="Close"});return;
        }
        var owner=profile;
        bool Alive()=>!closing && ReferenceEquals(extensions,manager) && ReferenceEquals(profile,owner);
        var body=Form();
        body.Children.Add(Label("Install Firefox extension packages and manage the extensions in this profile."));
        body.Children.Add(new InfoBar{IsOpen=true,IsClosable=false,Severity=InfoBarSeverity.Informational,Title="Firefox extension support is in development",Message="Compatibility varies. Packages that require unavailable features stay disabled. Installing an extension does not enable it."});
        var restartNotice=new InfoBar{IsClosable=false,Severity=InfoBarSeverity.Informational,Title="Apply extension changes",Message="Apply changes reloads your open tabs with the new extension configuration. Your saved extension data is retained."};
        body.Children.Add(restartNotice);

        var count=Label("");body.Children.Add(count);
        var search=new TextBox{PlaceholderText="Search extensions",MaxLength=256};
        AutomationProperties.SetName(search,"Search installed extensions");body.Children.Add(search);
        var filter=new ComboBox{Header="Show",HorizontalAlignment=HorizontalAlignment.Stretch};
        foreach(var label in new[]{"All extensions","Enabled","Disabled","Needs browser support"})filter.Items.Add(label);
        filter.SelectedIndex=0;body.Children.Add(filter);

        var install=new Button{Content="Install package…"};
        ToolTipService.SetToolTip(install,"Choose a Firefox .xpi or .zip package");
        var unpacked=new Button{Content="Load unpacked…"};
        ToolTipService.SetToolTip(unpacked,"Choose a folder containing manifest.json");
        var packageActions=new StackPanel{Orientation=Orientation.Horizontal,Spacing=8};
        packageActions.Children.Add(install);packageActions.Children.Add(unpacked);body.Children.Add(packageActions);
        var browseAddons=new Button{Content="Browse Firefox add-ons…"};body.Children.Add(browseAddons);

        var notice=Label("");AutomationProperties.SetLiveSetting(notice,AutomationLiveSetting.Polite);body.Children.Add(notice);
        var list=new StackPanel{Spacing=12};
        body.Children.Add(new ScrollViewer{Content=list,MaxHeight=360,HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled});
        var imported=new Button{Content=$"Imported extension list ({owner?.ExtensionInventory.Count??0:N0})",IsEnabled=owner!=null};
        body.Children.Add(imported);
        var reloadPage=new Button{Content="Reload current page",IsEnabled=SelectedTab is {} selected && !selected.Closed && !selected.IsExtensionHost && host!=null};
        body.Children.Add(reloadPage);
        body.Children.Add(Label("Disabling revokes extension API access immediately. Select Apply changes to activate a changed extension configuration. Reloading a page removes changes left by a disabled extension."));
        var nativeStatusText=Label(host?.ExtensionAdapterStatus??"Native adapter is not loaded.");
        var nativeStatus=new Expander{Header="Extension host details",HorizontalAlignment=HorizontalAlignment.Stretch,Content=nativeStatusText};body.Children.Add(nativeStatus);

        // Keep the title/Close button reachable on smaller Windows displays;
        // card details may grow without increasing the dialog beyond its owner.
        var content=new ScrollViewer{Content=body,MaxHeight=Math.Max(260,Math.Min(700,RootGrid.ActualHeight-180)),HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled};
        var dialog=new ContentDialog{Title="Extensions",Content=content,CloseButtonText="Close",DefaultButton=ContentDialogButton.Close};
        bool busy=false,dialogFinished=false,showImported=false,showStore=false,configurationChanged=false,restartRequested=false,offeredRestart=false;
        string? requestedOptions=null,requestedAction=null,requestedUninstallUrl=null,requestedOptionalAccess=null;
        EngineTab? requestedReload=null;
        bool Visible()=>Alive() && !dialogFinished && ReferenceEquals(appDialog,dialog);
        dialog.Closing+=(_,args)=>{if(busy && !closing && !windowCloseRequested)args.Cancel=true;};

        void Refresh()
        {
            if(!Alive() || dialogFinished)return;
            var entries=manager.Installed;
            var creationState=host?.ExtensionCreationState??NativeCreationState.Failed;
            var restartPending=configurationChanged || creationState is NativeCreationState.Retiring or NativeCreationState.RecreateRequired;
            restartNotice.IsOpen=restartPending;
            var restartNeeded=host is {ExtensionRestartNeeded:true,StartupProtectionPending:true};
            // Footer button: stays visible however far the list is scrolled.
            offeredRestart=!restartPending && restartNeeded;
            dialog.PrimaryButtonText=restartPending?"Apply changes":restartNeeded?"Restart Saker":"";dialog.IsPrimaryButtonEnabled=!busy;
            nativeStatusText.Text=host?.ExtensionAdapterStatus??"Native adapter is not loaded.";
            // A new configuration cannot reuse pages from the retired native
            // generation. Options/actions resume after an ordinary profile restart.
            var canOpenExtension=creationState==NativeCreationState.Ready && !restartPending;
            count.Text=$"{entries.Count:N0} installed · {entries.Count(value=>value.Enabled):N0} enabled";
            install.IsEnabled=unpacked.IsEnabled=!busy;
            browseAddons.IsEnabled=!busy;
            search.IsEnabled=filter.IsEnabled=imported.IsEnabled=!busy;
            imported.IsEnabled=imported.IsEnabled && owner!=null;
            reloadPage.IsEnabled=!busy && SelectedTab is {} tab && !tab.Closed && !tab.IsExtensionHost && host!=null;
            list.Children.Clear();
            var query=search.Text.Trim();
            var matching=entries.Where(entry=>
                (query.Length==0 || entry.Name.Contains(query,StringComparison.OrdinalIgnoreCase) || entry.SourceId.Contains(query,StringComparison.OrdinalIgnoreCase)) &&
                (filter.SelectedIndex switch {1=>entry.Enabled,2=>!entry.Enabled,3=>entry.Unsupported.Length!=0,_=>true}));
            foreach(var entry in matching.OrderBy(value=>value.Name,StringComparer.CurrentCultureIgnoreCase)){
                var row=new StackPanel{Spacing=8};
                var failure=manager.PackageFailureDescription(entry);
                var entryName=ExtensionDisplayName(entry.Name);var requestedHosts=RequestedExtensionWebsiteAccess(entry);
                var name=Label(entryName);name.FontWeight=Microsoft.UI.Text.FontWeights.SemiBold;name.FontSize=16;row.Children.Add(name);
                row.Children.Add(Label($"Version {entry.Version} · "+(entry.Enabled?restartPending?"Enabled · changes pending":"Enabled":failure==ExtensionManager.LimitMessage?"Not running: size limit":failure==ExtensionManager.ReceiptMessage?"Not running: install record missing or damaged":failure==ExtensionManager.InstallStateMessage?"Not running: saved settings damaged":failure.Length!=0?"Files damaged or unreadable":entry.Unsupported.Length!=0?"Needs browser support":"Disabled")));
                if(!manager.FromVerifiedStore(entry.Id) && failure.Length==0)row.Children.Add(Label("Not verified: installed from a file, not from Firefox Add-ons. Its name and ID are its own claims."));
                if(entry.VersionWarning is {Length:>0} versionWarning)row.Children.Add(Label(versionWarning)); // Warning only (FF2b).
                if(entry.ContentScripts.Any(script=>script.Matches.Any(pattern=>pattern.StartsWith("file:",StringComparison.Ordinal))))row.Children.Add(Label("Access to local file pages is off. This extension can run on its permitted websites."));

                if(CoversAllWebsites(requestedHosts))row.Children.Add(Label("When enabled, it can access all websites."));
                var (switchOn,canSwitch)=manager.EnableSwitch(entry);
                var toggle=new ToggleSwitch{Header="Enabled",IsOn=switchOn,IsEnabled=!busy && canSwitch,OnContent="On",OffContent="Off"};
                AutomationProperties.SetName(toggle,"Enable "+entryName);
                toggle.Toggled+=(_,_)=>{
                    if(!Visible() || busy)return;
                    // Turning off a package that does not run (damaged, or lacking browser
                    // support) changes no configuration: nothing to apply (A9).
                    try{manager.SetEnabled(entry.Id,toggle.IsOn);configurationChanged|=toggle.IsOn || entry.Enabled;notice.Text=entryName+(toggle.IsOn?" enabled. Select Apply changes to activate the extension configuration.":entry.Enabled?" disabled. Select Apply changes to activate the extension configuration; open pages may still contain changes it already made.":" turned off. It was not running, so there is nothing to apply."+(failure.Length==0 && entry.Unsupported.Length!=0?" It cannot be turned on again until the browser supports its required features.":""));}
                    // Turning off works for this session even when it could not be saved.
                    catch(Exception error){configurationChanged|=!toggle.IsOn && entry.Enabled;notice.Text=error.Message;}
                    Refresh();
                };
                row.Children.Add(toggle);
                if(failure.Length!=0){
                    row.Children.Add(Label(failure+(failure==ExtensionManager.LimitMessage?"":" Removing an extension deletes its saved data.")));
                    if(manager.IsBlockerOutOfService(entry.Id))row.Children.Add(Label("Web pages load without this extension's protection."+(creationState==NativeCreationState.Ready?"":" If pages do not load, "+(creationState==NativeCreationState.Failed?"restart Saker":"select Apply changes")+". If this happens at every launch, turn this extension off.")));
                }else if(entry.Unsupported.Length!=0)row.Children.Add(Label("This package cannot be enabled until the browser supports its required features. See details below."
                    // A saved-on blocker that cannot run still holds pages (H5).
                    +(manager.StartupBlockingRequirements.Any(value=>value.Id==entry.Id)?" Web pages wait for its protection and do not load. To load them without it, turn this extension off.":"")));

                var actions=new StackPanel{Orientation=Orientation.Horizontal,Spacing=8};
                if((entry.OptionalPermissions?.Length??0)+(entry.OptionalHostPermissions?.Length??0)>0){
                    var access=new Button{Content="Manage optional access…",IsEnabled=!busy};
                    access.Click+=(_,_)=>{if(!Visible() || busy)return;requestedOptionalAccess=entry.Id;dialog.Hide();};actions.Children.Add(access);
                }
                if(entry.Options!=null){
                    var options=new Button{Content="Options",IsEnabled=!busy && entry.Enabled && canOpenExtension};
                    ToolTipService.SetToolTip(options,restartPending?"Apply extension changes first":entry.Enabled?"Open this extension's options":"Enable this extension to open its options");
                    options.Click+=(_,_)=>{if(!Visible() || busy)return;requestedOptions=entry.Id;dialog.Hide();};actions.Children.Add(options);
                }
                if(entry.Action!=null){
                    var action=new Button{Content="Open toolbar action",IsEnabled=!busy && entry.Enabled && canOpenExtension};
                    action.Click+=(_,_)=>{if(!Visible() || busy)return;requestedAction=entry.Id;dialog.Hide();};actions.Children.Add(action);
                }
                var remove=new Button{Content="Remove…",IsEnabled=!busy};actions.Children.Add(remove);row.Children.Add(actions);
                var removal=new StackPanel{Spacing=8,Visibility=Visibility.Collapsed};
                removal.Children.Add(Label("Remove this extension from this profile? Reload open pages to remove changes it already made."));
                var removalActions=new StackPanel{Orientation=Orientation.Horizontal,Spacing=8};
                var confirm=new Button{Content="Remove extension"};var cancel=new Button{Content="Keep extension"};
                removalActions.Children.Add(confirm);removalActions.Children.Add(cancel);removal.Children.Add(removalActions);row.Children.Add(removal);
                remove.Click+=(_,_)=>{if(!Visible() || busy)return;removal.Visibility=Visibility.Visible;remove.IsEnabled=false;cancel.Focus(FocusState.Programmatic);};
                cancel.Click+=(_,_)=>{removal.Visibility=Visibility.Collapsed;remove.IsEnabled=true;remove.Focus(FocusState.Programmatic);};
                confirm.Click+=(_,_)=>{
                    if(!Visible() || busy)return;
                    try{
                        var result=manager.Uninstall(entry.Id,userInitiated:true);
                        configurationChanged|=entry.Enabled;
                        notice.Text=result.CleanupWarning??entryName+" removed. Select Apply changes to activate the extension configuration.";
                        Refresh();
                        if(result.UninstallUrl!=null){requestedUninstallUrl=result.UninstallUrl;dialog.Hide();}
                    }catch(Exception error){notice.Text=error.Message;}
                };

                var details=new StackPanel{Spacing=8};
                details.Children.Add(Label((manager.FromVerifiedStore(entry.Id)?"Package ID: ":"Package ID (not verified): ")+StoreReviewText(entry.SourceId.Length==0?entry.Id:entry.SourceId)));
                var desktopPackageStatus=manager.NativeMessagingProvenanceDescription(entry.Id);
                if(desktopPackageStatus.Length!=0)details.Children.Add(Label("Package verification for desktop access: "+desktopPackageStatus));
                var apiPermissions=entry.Permissions.Where(value=>!ExtensionManager.IsHostPermissionPattern(value)).ToArray();
                details.Children.Add(Label("Requested permissions: "+(apiPermissions.Length==0?"None":string.Join(", ",apiPermissions.Select(StoreReviewText)))));
                details.Children.Add(Label("Requested website access: "+(requestedHosts.Length==0?"None":string.Join(", ",requestedHosts.Select(StoreHostText).Distinct()))));
                if((entry.OptionalPermissions?.Length??0)+(entry.OptionalHostPermissions?.Length??0)>0){
                    details.Children.Add(Label("Declared optional access: "+string.Join(", ",(entry.OptionalPermissions??[]).Concat(entry.OptionalHostPermissions??[]).Select(StoreReviewText))));
                    var optional=manager.GrantedOptionalPermissions(entry);
                    details.Children.Add(Label("Granted optional access: "+(optional.Empty?"None":string.Join(", ",optional.Permissions.Concat(optional.Origins).Select(StoreReviewText)))));
                }
                details.Children.Add(Label($"Content-script declarations: {entry.ContentScripts.Length:N0}"));
                if(entry.ContentScripts.Any(script=>script.World=="MAIN"))details.Children.Add(Label("Some of its scripts run together with the website's own scripts."));
                if(entry.Background!=null)details.Children.Add(Label(entry.Background.Persistent?"Background page: persistent":"Background page: event driven"));
                if(entry.Commands is {Count:>0}){
                    details.Children.Add(Label("Keyboard shortcuts"));
                    try{foreach(var command in manager.EffectiveCommands(entry))details.Children.Add(Label((command.Description.Length==0?command.Name:command.Description)+": "+(command.Shortcut.Length==0?"No shortcut":command.Shortcut)));}
                    catch{details.Children.Add(Label("Shortcut preferences could not be read. This extension’s shortcuts remain unassigned."));}
                    details.Children.Add(Label("Browser shortcuts and collisions may prevent a shortcut from being assigned."));
                }
                if(entry.Unsupported.Length!=0){details.Children.Add(Label("Unavailable required features"));foreach(var missing in entry.Unsupported)details.Children.Add(Label("• "+StoreReviewText(missing)));}
                row.Children.Add(new Expander{Header="Permissions and details",Content=details,HorizontalAlignment=HorizontalAlignment.Stretch});
                list.Children.Add(new Border{Child=row,Padding=new Thickness(12),BorderThickness=new Thickness(1),CornerRadius=new CornerRadius(8),BorderBrush=new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Gray)});
            }
            if(list.Children.Count==0)list.Children.Add(Label(entries.Count==0?"No extensions installed. Choose Install package to add a Firefox .xpi or .zip file.":"No extensions match your search and filter."));
        }

        async Task Install(bool fromFolder)
        {
            if(!Visible() || busy)return;busy=true;Refresh();
            try{
                string? source;
                if(fromFolder){var picker=new FolderPicker(AppWindow.Id);source=(await picker.PickSingleFolderAsync())?.Path;}
                else{var picker=new FileOpenPicker(AppWindow.Id);picker.FileTypeFilter.Add(".xpi");picker.FileTypeFilter.Add(".zip");source=(await picker.PickSingleFileAsync())?.Path;}
                if(source==null || !Visible())return;
                notice.Text="Installing package…";
                // Extraction runs off the UI thread. Its mutation stays bound
                // to this captured manager; post-await UI updates must still
                // belong to the same profile and open dialog.
                var result=await Task.Run(()=>manager.Install(source));
                if(Visible())notice.Text=ExtensionDisplayName(result.Name)+" installed disabled. Review its permissions before enabling.";
            }catch(Exception error){if(Visible())notice.Text=error.Message;}
            finally{busy=false;if(Visible())Refresh();}
        }
        install.Click+=async(_,_)=>await Install(false);unpacked.Click+=async(_,_)=>await Install(true);
        search.TextChanged+=(_,_)=>Refresh();filter.SelectionChanged+=(_,_)=>Refresh();
        imported.Click+=(_,_)=>{if(!Visible() || busy)return;showImported=true;dialog.Hide();};
        browseAddons.Click+=(_,_)=>{if(!Visible() || busy)return;showStore=true;dialog.Hide();};
        dialog.PrimaryButtonClick+=(_,args)=>{if(!Visible() || busy){args.Cancel=true;return;}restartRequested=true;};
        reloadPage.Click+=(_,_)=>{if(!Visible() || busy || SelectedTab is not {} target || target.Closed || target.IsExtensionHost)return;requestedReload=target;dialog.Hide();};
        void Changed()=>DispatcherQueue.TryEnqueue(()=>{if(Visible())Refresh();});
        manager.Changed+=Changed;extensionsDialogRefresh=Changed;
        try{Refresh();await ShowAppDialogAsync(dialog);}
        finally{dialogFinished=true;manager.Changed-=Changed;extensionsDialogRefresh=null;}
        if(!Alive())return;
        // "Restart Saker" was offered for a blocker that could not start; it may have started since.
        if(restartRequested && offeredRestart && host is {ExtensionCreationState:NativeCreationState.Ready,ExtensionRestartNeeded:false}){StatusText.Text="Saker does not need a restart now.";return;}
        if(restartRequested){ApplyExtensionChanges();return;}
        // Privileged pages/actions open only after the modal has released its
        // overlay. The coordinator rechecks enabled package ownership.
        if(requestedOptions!=null)host?.OpenExtensionOptions(requestedOptions);
        if(requestedAction!=null)host?.InvokeExtensionAction(requestedAction);
        if(requestedOptionalAccess!=null)ShowOptionalExtensionAccess(requestedOptionalAccess);
        if(requestedReload is {} reload && !reload.Closed && !reload.IsExtensionHost){
            try{host?.Reload(reload);}catch(Exception error){StatusText.Text="The page could not be reloaded: "+error.Message;}
        }
        // Only an actual user removal can navigate the saved uninstall URL.
        if(requestedUninstallUrl!=null)AddTab(requestedUninstallUrl);
        if(showImported)ShowImportedExtensions();
        if(showStore)AddTab("https://addons.mozilla.org/firefox/");
    }

    private async void ShowImportedExtensions()
    {
        if(profile is not {} owner || closing || appDialogActive)return;
        var body=Form();body.Children.Add(Label("Use this list to find equivalent Firefox extensions. Imported Safari, Chrome and Edge packages are not installed, converted or enabled."));
        var search=new TextBox{PlaceholderText="Search imported extensions",MaxLength=256};AutomationProperties.SetName(search,"Search imported extensions");body.Children.Add(search);
        var count=Label("");body.Children.Add(count);var rows=new StackPanel{Spacing=14};
        void Refresh(){
            rows.Children.Clear();var query=search.Text.Trim();
            foreach(var value in owner.ExtensionInventory.Where(value=>query.Length==0 || value.Name.Contains(query,StringComparison.OrdinalIgnoreCase) || value.Browser.Contains(query,StringComparison.OrdinalIgnoreCase) || value.SourceIdentifier.Contains(query,StringComparison.OrdinalIgnoreCase)).OrderBy(value=>value.Name,StringComparer.CurrentCultureIgnoreCase)){
                var row=new StackPanel{Spacing=4};var name=Label(value.Name+(value.Version.Length==0?"":" "+value.Version));name.FontWeight=Microsoft.UI.Text.FontWeights.SemiBold;row.Children.Add(name);
                row.Children.Add(Label(value.Browser+" · "+value.SourceProfile));row.Children.Add(Label("Source ID: "+value.SourceIdentifier));
                if(value.Developer.Length!=0)row.Children.Add(Label(value.Developer));
                if(value.Marketplace.StoreIdentifier.Length!=0)row.Children.Add(Label("Source marketplace ID: "+value.Marketplace.StoreIdentifier));
                rows.Children.Add(row);
            }
            count.Text=$"{rows.Children.Count:N0} shown · {owner.ExtensionInventory.Count:N0} imported";
            if(rows.Children.Count==0)rows.Children.Add(Label(owner.ExtensionInventory.Count==0?"No extension inventories imported. Use Import browser data to add one.":"No imported extensions match your search."));
        }
        search.TextChanged+=(_,_)=>Refresh();Refresh();body.Children.Add(new ScrollViewer{Content=rows,MaxHeight=380,HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled});
        await ShowAppDialogAsync(new ContentDialog{Title="Imported extension list",Content=body,CloseButtonText="Close"});
    }
    private void MenuExtensions(object sender,RoutedEventArgs args)=>MenuAction(ShowExtensions);
}
