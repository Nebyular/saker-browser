using System.Collections.ObjectModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;

namespace SakerBrowser;

public sealed partial class MainWindow
{
    private CancellationTokenSource? browserImportCancellation;
    private bool browserImportInProgress;

    // The dialog owns one preview at a time. Reading never mutates the profile;
    // changing a source/category invalidates the exact batch being reviewed.
    private async void ShowBrowserImport()=>await ShowBrowserImportAsync();

    // Setup awaits the same preview/apply dialog after dismissing its own
    // surface. Returning means the import lifetime and profile writer settled.
    private async Task ShowBrowserImportAsync()
    {
        if(profile==null || closing || browserImportInProgress)return;
        browserImportInProgress=true;
        using var lifetime=new CancellationTokenSource();
        browserImportCancellation=lifetime;
        var token=lifetime.Token;var owner=profile;
        bool Alive()=>!closing && ReferenceEquals(profile,owner) && !token.IsCancellationRequested;
        try {
            var allSources=(await BrowserImportService.DiscoverAsync(token)).ToList();
            var sources=new ObservableCollection<BrowserImportSource>();
            if(!Alive())return;
            var browserBox=new ComboBox{Header="1. Choose your browser",HorizontalAlignment=HorizontalAlignment.Stretch};
            foreach(var (name,browser) in new[]{("Google Chrome",ImportBrowserChoice.Chrome),("Microsoft Edge",ImportBrowserChoice.Edge),("Safari",ImportBrowserChoice.Safari),("Other exports",ImportBrowserChoice.Other)})browserBox.Items.Add(new ComboBoxItem{Content=name,Tag=browser});
            var browserHelp=Label("");
            var sourceBox=new ComboBox{Header="Source profile or selected file",ItemsSource=sources,DisplayMemberPath=nameof(BrowserImportSource.DisplayName),HorizontalAlignment=HorizontalAlignment.Stretch};
            var sourcePath=Label("");sourcePath.FontSize=12;
            var pathDetails=new Expander{Header="Source location",Content=sourcePath,HorizontalAlignment=HorizontalAlignment.Stretch,Visibility=Visibility.Collapsed};
            var formats=new ComboBox{Header="Or choose a file to transfer",HorizontalAlignment=HorizontalAlignment.Stretch};
            var formatHelp=Label("");formatHelp.FontSize=12;
            var browseFile=new Button{Content="Choose export file…"};
            var browseChrome=new Button{Content="Choose Chrome profile…"};
            var browseEdge=new Button{Content="Choose Edge profile…"};
            var browseProfiles=new StackPanel{Orientation=Orientation.Horizontal,Spacing=8};browseProfiles.Children.Add(browseChrome);browseProfiles.Children.Add(browseEdge);
            var categoryRows=new StackPanel{Spacing=10};
            var unavailableRows=new StackPanel{Spacing=10};
            var unavailableDetails=new Expander{Header="Other data and transfer options",Content=unavailableRows,HorizontalAlignment=HorizontalAlignment.Stretch,Visibility=Visibility.Collapsed};
            var selectAll=new Button{Content="Select all available"};var selectNone=new Button{Content="Clear selection"};
            var categoryActions=new StackPanel{Orientation=Orientation.Horizontal,Spacing=8};categoryActions.Children.Add(selectAll);categoryActions.Children.Add(selectNone);
            var categoryCount=Label("Choose a profile or file to see available data.");
            var choices=new List<(CheckBox Box,BrowserImportCategoryStatus Status)>();
            var previewButton=new Button{Content="Preview import",IsEnabled=false};
            var importButton=new Button{Content="Import selected data",IsEnabled=false};
            var retrySave=new Button{Content="Retry saving",Visibility=Visibility.Collapsed};
            var progress=new ProgressRing{IsActive=false,Width=20,Height=20};
            var notice=Label("Choose where to import from and what to bring over, then preview it.");
            var summary=Label("");
            var searchReview=new StackPanel{Spacing=8};var searchChoices=new List<(int Index,CheckBox Box)>();
            var warnings=Label("");
            var keepAll=new CheckBox{Content="Keep all browsing history until I clear it",Visibility=Visibility.Collapsed};
            var retentionNote=Label("If you include older history, this profile will keep all history from now on.");retentionNote.Visibility=Visibility.Collapsed;
            BrowserImportPreview? preview=null;BrowserImportResult? unsavedImport=null;bool busy=false,committing=false;
            var content=Form();content.Children.Add(Label("Bring data from Safari, Chrome or Edge into this profile. The source browser and export files are left unchanged."));
            var options=Form();options.Children.Add(browserBox);options.Children.Add(browserHelp);options.Children.Add(sourceBox);options.Children.Add(pathDetails);options.Children.Add(browseProfiles);options.Children.Add(formats);options.Children.Add(formatHelp);options.Children.Add(browseFile);
            var categoryHeading=Label("2. Choose what to bring over");categoryHeading.FontWeight=Microsoft.UI.Text.FontWeights.SemiBold;
            options.Children.Add(categoryHeading);options.Children.Add(categoryCount);options.Children.Add(categoryActions);options.Children.Add(categoryRows);options.Children.Add(unavailableDetails);
            var sourceScroll=new ScrollViewer{Content=options,MaxHeight=420,HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled};content.Children.Add(sourceScroll);
            // Reviewed counts and retention consent stay beside Import rather
            // than below all unsupported categories in the source scroller.
            var review=Form();review.Children.Add(summary);review.Children.Add(searchReview);review.Children.Add(warnings);review.Children.Add(keepAll);review.Children.Add(retentionNote);
            var reviewScroll=new ScrollViewer{Content=review,MaxHeight=200,Visibility=Visibility.Collapsed,HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled};content.Children.Add(reviewScroll);
            var actions=new StackPanel{Orientation=Orientation.Horizontal,Spacing=8};actions.Children.Add(previewButton);actions.Children.Add(importButton);actions.Children.Add(retrySave);actions.Children.Add(progress);content.Children.Add(actions);content.Children.Add(notice);
            var dialog=new ContentDialog{Title="Import browser data",Content=content,CloseButtonText="Close",DefaultButton=ContentDialogButton.Close};
            dialog.Closing+=(_,args)=>{
                // A committed merge must finish its durable save. Preview/file
                // reads can be cancelled; window teardown remains authoritative.
                if(committing && !closing && !windowCloseRequested){args.Cancel=true;return;}
                lifetime.Cancel();
            };
            bool Visible()=>Alive() && ReferenceEquals(appDialog,dialog);
            void Buttons()
            {
                var editable=!busy && unsavedImport==null;
                sourceBox.IsEnabled=editable;formats.IsEnabled=editable;browserBox.IsEnabled=editable;
                browseFile.IsEnabled=editable;browseChrome.IsEnabled=editable;browseEdge.IsEnabled=editable;
                selectAll.IsEnabled=selectNone.IsEnabled=editable && choices.Count>0;
                foreach(var choice in choices)choice.Box.IsEnabled=editable && choice.Status.Availability==BrowserImportAvailability.Available;
                previewButton.IsEnabled=editable && sourceBox.SelectedItem is BrowserImportSource && choices.Any(value=>value.Box.IsChecked==true);
                importButton.IsEnabled=editable && preview!=null && (preview.Batch.SearchEngines==null||searchChoices.Any(c=>c.Box.IsChecked==true));
                foreach(var item in searchChoices)item.Box.IsEnabled=editable;keepAll.IsEnabled=editable;
                retrySave.Visibility=unsavedImport==null?Visibility.Collapsed:Visibility.Visible;retrySave.IsEnabled=!busy && unsavedImport!=null;
                progress.IsActive=busy;dialog.CloseButtonText=committing?"Saving…":"Close";
                var available=choices.Count(choice=>choice.Status.Availability==BrowserImportAvailability.Available);
                categoryCount.Text=sourceBox.SelectedItem is BrowserImportSource?$"{choices.Count(choice=>choice.Box.IsChecked==true)} of {available} available categories selected":"Choose a profile or file to see available data.";
            }
            void Invalidate()
            {
                var hadPreview=preview!=null;preview=null;searchChoices.Clear();searchReview.Children.Clear();summary.Text="";warnings.Text="";keepAll.IsChecked=false;
                keepAll.Visibility=retentionNote.Visibility=Visibility.Collapsed;reviewScroll.Visibility=Visibility.Collapsed;sourceScroll.MaxHeight=420;Buttons();
                if(hadPreview)notice.Text="You changed what to import. Preview again before importing.";
            }
            void SelectSource()
            {
                categoryRows.Children.Clear();unavailableRows.Children.Clear();choices.Clear();Invalidate();
                pathDetails.Visibility=Visibility.Collapsed;unavailableDetails.Visibility=Visibility.Collapsed;
                if(sourceBox.SelectedItem is not BrowserImportSource selected){sourcePath.Text="";categoryRows.Children.Add(Label("Choose a profile folder or exported file above to continue."));return;}
                sourcePath.Text=selected.Path;pathDetails.Visibility=Visibility.Visible;
                foreach(var status in selected.Categories.OrderBy(s=>s.Availability==BrowserImportAvailability.Available?0:1)) {
                    var available=status.Availability==BrowserImportAvailability.Available;
                    // Secret-bearing categories require a deliberate selection
                    // even when the chosen archive has a supported adapter.
                    var box=new CheckBox{Content=ImportCategoryName(status.Category),IsChecked=BrowserImportSelectionPolicy.InitiallySelected(status.Category,available),IsEnabled=available};
                    var row=new StackPanel{Spacing=2};
                    var detail=Label(status.Detail);detail.FontSize=12;
                    if(available){row.Children.Add(box);row.Children.Add(detail);categoryRows.Children.Add(row);choices.Add((box,status));box.Checked+=(_,_)=>Invalidate();box.Unchecked+=(_,_)=>Invalidate();}
                    else{row.Children.Add(Label(ImportCategoryName(status.Category)+" · "+(status.Availability==BrowserImportAvailability.Protected?"Portable export needed":"Not available in this source")));row.Children.Add(detail);unavailableRows.Children.Add(row);}
                }
                unavailableDetails.Visibility=unavailableRows.Children.Count>0?Visibility.Visible:Visibility.Collapsed;
                notice.Text="Choose what to bring over, then preview it.";Buttons();
            }
            void AddSource(BrowserImportSource selected)
            {
                var existing=allSources.FirstOrDefault(value=>value.Kind==selected.Kind && string.Equals(value.Path,selected.Path,StringComparison.OrdinalIgnoreCase));
                if(existing!=null){allSources.Remove(existing);sources.Remove(existing);}allSources.Add(selected);sources.Add(selected);
                sourceBox.SelectedItem=selected;
            }
            void SelectBrowser()
            {
                if(browserBox.SelectedItem is not ComboBoxItem{Tag:ImportBrowserChoice browser})return;
                // Filter only presentation. The selected file is still described
                // and revalidated by the same strict source reader before preview.
                var previous=sourceBox.SelectedItem as BrowserImportSource;
                sources.Clear();foreach(var source in allSources.Where(source=>BrowserImportRoutes.Includes(browser,source.Kind)))sources.Add(source);
                sourceBox.SelectedItem=previous!=null && sources.Contains(previous)?previous:sources.FirstOrDefault();
                formats.Items.Clear();foreach(var route in BrowserImportRoutes.For(browser))formats.Items.Add(new ComboBoxItem{Content=route.Name,Tag=route.Kind});formats.SelectedIndex=0;
                browseChrome.Visibility=browser==ImportBrowserChoice.Chrome?Visibility.Visible:Visibility.Collapsed;
                browseEdge.Visibility=browser==ImportBrowserChoice.Edge?Visibility.Visible:Visibility.Collapsed;
                browseProfiles.Visibility=browser is ImportBrowserChoice.Chrome or ImportBrowserChoice.Edge?Visibility.Visible:Visibility.Collapsed;
                browserHelp.Text=browser switch {ImportBrowserChoice.Safari=>"Bring a Safari export from your Mac, then choose which data to keep.",ImportBrowserChoice.Other=>"Choose an exported file to add to this profile.",_=>"Choose a profile Saker found, browse for another profile folder, or import one exported file. Close the other browser first."};
                SelectSource();
            }
            async Task ChooseProfile(BrowserImportKind kind)
            {
                if(busy)return;busy=true;Buttons();
                try {
                    // Desktop pickers bind to this window and return paths; the
                    // existing post-await lifetime checks own source admission.
                    var picker=new FolderPicker(AppWindow.Id);
                    var folder=await picker.PickSingleFolderAsync();if(folder==null || !Visible())return;
                    var selected=await BrowserImportService.DescribeFileAsync(folder.Path,kind,token);if(Visible())AddSource(selected);
                }catch(OperationCanceledException){if(Visible())notice.Text="Reading the other browser's data took too long. Close that browser and try again.";}catch(Exception error){if(Visible())notice.Text=error.Message;}
                finally{if(Visible()){busy=false;Buttons();}}
            }
            sourceBox.SelectionChanged+=(_,_)=>SelectSource();
            browserBox.SelectionChanged+=(_,_)=>SelectBrowser();
            formats.SelectionChanged+=(_,_)=>{if(browserBox.SelectedItem is ComboBoxItem{Tag:ImportBrowserChoice browser} && formats.SelectedItem is ComboBoxItem{Tag:BrowserImportKind kind})formatHelp.Text=BrowserImportRoutes.For(browser).First(route=>route.Kind==kind).Help;};
            // Bulk selection is an explicit action; sensitive categories remain
            // unchecked on initial source selection through the shared policy.
            selectAll.Click+=(_,_)=>{foreach(var choice in choices)choice.Box.IsChecked=true;};
            selectNone.Click+=(_,_)=>{foreach(var choice in choices)choice.Box.IsChecked=false;};
            browseChrome.Click+=async(_,_)=>await ChooseProfile(BrowserImportKind.Chrome);
            browseEdge.Click+=async(_,_)=>await ChooseProfile(BrowserImportKind.Edge);
            browseFile.Click+=async(_,_)=>{
                if(busy || formats.SelectedItem is not ComboBoxItem{Tag:BrowserImportKind kind})return;
                busy=true;Buttons();
                try {
                    var picker=new FileOpenPicker(AppWindow.Id);
                    foreach(var extension in kind is BrowserImportKind.ChromeSession or BrowserImportKind.EdgeSession or BrowserImportKind.ChromiumPreferences or BrowserImportKind.ChromiumSearchPreferences or BrowserImportKind.ChromiumSearchEngines or BrowserImportKind.ChromeFormHistory or BrowserImportKind.EdgeFormHistory?new[]{"*"}:kind==BrowserImportKind.SafariArchive?new[]{".zip"}:kind is BrowserImportKind.BookmarksHtml or BrowserImportKind.ReadingListHtml?new[]{".html",".htm"}:kind==BrowserImportKind.PasswordCsv?new[]{".csv"}:kind==BrowserImportKind.ContactsVCard?new[]{".vcf"}:new[]{".json"})picker.FileTypeFilter.Add(extension);
                    var file=await picker.PickSingleFileAsync();if(file==null || !Visible())return;
                    var selected=await BrowserImportService.DescribeFileAsync(file.Path,kind,token);if(Visible())AddSource(selected);
                }catch(OperationCanceledException){if(Visible())notice.Text="Reading the exported file took too long. Try again.";}catch(Exception error){if(Visible())notice.Text=error.Message;}
                finally{if(Visible()){busy=false;Buttons();}}
            };
            previewButton.Click+=async(_,_)=>{
                if(busy || sourceBox.SelectedItem is not BrowserImportSource selected)return;
                var categories=choices.Where(value=>value.Box.IsChecked==true).Select(value=>value.Status.Category).ToHashSet();
                if(categories.Count==0)return;busy=true;Invalidate();notice.Text="Reading selected data…";Buttons();
                try {
                    var reviewedSettings=owner.Settings;
                    var prepared=await BrowserImportService.PreviewAsync(selected,categories,reviewedSettings.HistoryRetentionDays,token,owner.SecureDataSnapshot,owner.ImportedSessionArchive,owner.DownloadHistorySnapshot,reviewedSettings,owner.SearchEngines);
                    if(!Visible())return;preview=prepared;sourceScroll.MaxHeight=220;reviewScroll.Visibility=Visibility.Visible;
                    summary.Text=$"Found {prepared.BookmarkCount:N0} bookmarks, {prepared.ReadingListCount:N0} Reading List entries, {prepared.HistoryCount:N0} history records, {prepared.PasswordCount:N0} passwords, {prepared.PaymentCount:N0} payment cards, {prepared.AddressCount:N0} contacts and {prepared.ExtensionCount:N0} extension-list entries. Skipped {prepared.SkippedCount:N0} unsupported or invalid records.";
                    if(categories.Contains(BrowserImportCategory.FormValues))summary.Text+=$"\nSaved form values: {prepared.FormValueCount:N0} entries that can be imported. The preview shows only counts. After importing, you'll find them in Saved form values. To fill one, you choose a field, and confirm the site if Saker doesn't know which site the value came from.";
                    if(prepared.SessionBundleCount>0)summary.Text+=$"\nSession archive: {prepared.SessionWindowCount:N0} windows, {prepared.SessionTabCount:N0} tabs and {prepared.SessionNavigationCount:N0} history entries. Importing saves them without opening any pages. Open them from Library → Imported sessions.";
                    if(categories.Contains(BrowserImportCategory.Downloads))summary.Text+=$"\nDownload history: {prepared.DownloadCount:N0} records; {prepared.DownloadOmissionCount:N0} fields left out, with the reasons recorded. The files themselves aren't touched. See the imported list in Library → Imported download history.";
                    if(categories.Contains(BrowserImportCategory.Settings)){
                        summary.Text+=$"\nSettings: {prepared.SettingsCount:N0} setting to import; {prepared.SettingsOmissions.Count:N0} left out.";
                        if(prepared.Batch.Settings is {} patch){
                            if(patch.DownloadDirectory!=null)summary.Text+=$"\nCurrent download folder: {prepared.Batch.ExpectedSettings!.DownloadDirectory}\nProposed download folder: {patch.DownloadDirectory}";
                            if(patch.SearchProvider!=null)summary.Text+=$"\nCurrent search provider: {prepared.Batch.ExpectedSettings!.SearchProvider}\nProposed search provider: {patch.SearchProvider}\nYour searches will use Saker's own entry for this provider. The other browser may actually use a different provider from the one in its saved settings.";
                        }
                    }
                    if(prepared.Batch.SearchEngines is {} engines){
                        summary.Text+=$"\nCustom search: {engines.Count:N0} search engines can be imported, {prepared.SearchEngineOmissions.Count:N0} left out. Choose which ones to import. The search engine you use now doesn't change.";
                        var all=new CheckBox{Content="Select all search engines",IsChecked=false};searchReview.Children.Add(all);
                        for(int i=0;i<engines.Count;i++){
                            var entry=engines[i];var box=new CheckBox{Content=Label(entry.Definition.Name+" — "+entry.Definition.Keyword+"\n"+entry.Definition.Template+"\nSource: unverified Chromium plaintext"),IsChecked=false,HorizontalAlignment=HorizontalAlignment.Stretch};
                            searchChoices.Add((i,box));searchReview.Children.Add(box);box.Checked+=(_,_)=>Buttons();box.Unchecked+=(_,_)=>Buttons();
                        }
                        all.Checked+=(_,_)=>{foreach(var c in searchChoices)c.Box.IsChecked=true;Buttons();};all.Unchecked+=(_,_)=>{foreach(var c in searchChoices)c.Box.IsChecked=false;Buttons();};
                    }
                    warnings.Text=string.Join("\n",prepared.Warnings.Concat(prepared.SettingsOmissions.Select(value=>value.Field+": "+value.Reason)).Concat(prepared.SearchEngineOmissions.GroupBy(o=>o.Reason).Select(g=>$"Search omissions — {g.Key}: {g.Count():N0}")).Concat(prepared.FormValueOmissions.Select(FormHistoryOmissionText)));
                    if(prepared.OlderHistoryCount>0){keepAll.Visibility=retentionNote.Visibility=Visibility.Visible;warnings.Text+=$"\n{prepared.OlderHistoryCount:N0} history records are older than this profile keeps. To leave them out, keep the option below turned off.";}
                    notice.Text="3. Ready to import. Your selection will be added to this profile.";
                }catch(OperationCanceledException){if(Visible())notice.Text="The preview took too long, and nothing was imported. Close the other browser and try again.";}catch(Exception error){if(Visible())notice.Text=error.Message;}
                finally{if(Visible()){busy=false;Buttons();}}
            };
            // The union is visible in memory even if its durable save fails.
            // Refresh local favorites and download settings before save/retry UI.
            void RefreshCommittedProfile()
            {
                if(closing || !ReferenceEquals(profile,owner))return;
                if(host!=null)host.DownloadDirectory=owner.Settings.DownloadDirectory;
                RefreshStartPage();
            }
            importButton.Click+=async(_,_)=>{
                if(busy || preview==null)return;var prepared=preview.Batch.SearchEngines==null?preview:preview.WithSearchEngineSelection(searchChoices.Where(c=>c.Box.IsChecked==true).Select(c=>c.Index).ToHashSet());var keep=keepAll.IsChecked==true;
                busy=true;committing=true;notice.Text="Importing and saving…";Buttons();
                try {
                    var result=await BrowserImportService.ApplyAsync(owner,prepared,keep,token);
                    RefreshCommittedProfile();
                    if(!Visible())return;
                    Invalidate();notice.Text=ImportResultText(result);
                }catch(BrowserImportSaveException error){RefreshCommittedProfile();if(Visible()){unsavedImport=error.CommittedResult;Invalidate();notice.Text=error.Message;}}
                catch(OperationCanceledException){if(Visible())notice.Text="The import was cancelled, and nothing was imported.";}catch(Exception error){if(Visible())notice.Text="Import could not finish: "+error.Message;}
                finally{if(Visible()){busy=false;committing=false;Buttons();}}
            };
            retrySave.Click+=async(_,_)=>{
                if(busy || unsavedImport==null)return;var result=unsavedImport;busy=true;committing=true;notice.Text="Retrying profile save…";Buttons();
                try {await owner.FlushAsync();if(Visible()){unsavedImport=null;notice.Text="Saved. "+ImportResultText(result);}}
                catch(Exception error){if(Visible())notice.Text="The data was imported, but this profile couldn't be saved: "+error.Message;}
                finally{if(Visible()){busy=false;committing=false;Buttons();}}
            };
            browserBox.SelectedIndex=allSources.Any(source=>source.Kind==BrowserImportKind.Chrome)?0:allSources.Any(source=>source.Kind==BrowserImportKind.Edge)?1:2;
            await ShowAppDialogAsync(dialog);
        }catch(OperationCanceledException){}catch(Exception error){if(Alive())StatusText.Text="Import unavailable: "+error.Message;}
        finally{lifetime.Cancel();if(ReferenceEquals(browserImportCancellation,lifetime))browserImportCancellation=null;browserImportInProgress=false;}
    }
    private static string ImportResultText(BrowserImportResult result)=>$"Imported {result.BookmarksImported:N0} bookmarks, {result.ReadingListImported:N0} Reading List entries, {result.HistoryImported:N0} history records, {result.PasswordsImported:N0} passwords, {result.PaymentsImported:N0} payment cards, {result.AddressesImported:N0} contacts, {result.ExtensionsImported:N0} extension-list entries, {result.SessionBundlesImported:N0} session archives and {result.DownloadsImported:N0} download-history records and {result.SettingsImported:N0} settings changes. Imported {result.FormValuesImported:N0} saved form values. Imported {result.SearchEnginesImported:N0} custom search engines; added {result.SearchCitationsAdded:N0} records of where they came from. Added {result.DownloadProvenanceAdded:N0} such records to downloads you'd already imported. Created {result.FoldersCreated:N0} folders; skipped {result.DuplicatesSkipped:N0} duplicates and {result.OlderHistoryExcluded:N0} older visits.";
    private static string ImportCategoryName(BrowserImportCategory category)=>category switch {
        BrowserImportCategory.Bookmarks=>"Bookmarks and favorites",BrowserImportCategory.History=>"Browsing history",BrowserImportCategory.Passwords=>"Saved passwords",
        BrowserImportCategory.Cookies=>"Cookies and site data",BrowserImportCategory.Passkeys=>"Passkeys",BrowserImportCategory.PaymentMethods=>"Payment methods",
        BrowserImportCategory.Addresses=>"Saved addresses and contacts",BrowserImportCategory.OpenTabs=>"Open tabs",BrowserImportCategory.Settings=>"Browser settings",
        BrowserImportCategory.Extensions=>"Extension list",BrowserImportCategory.ReadingList=>"Reading List",BrowserImportCategory.Downloads=>"Download history",BrowserImportCategory.SearchEngines=>"Custom search engines",BrowserImportCategory.FormValues=>"Saved form values (encrypted)",_=>category.ToString()};
    private static string FormHistoryOmissionText(FormHistoryOmissionCount omission)
    {
        var reason=omission.Reason switch{FormHistoryOmissionReason.LabelContextUnsupported=>"label-sensitive context is unsupported",FormHistoryOmissionReason.RequiredNull=>"required source data is missing",FormHistoryOmissionReason.StorageClass=>"unsupported source data type",FormHistoryOmissionReason.FieldKey=>"unsupported field name",FormHistoryOmissionReason.Value=>"unsupported saved value",FormHistoryOmissionReason.DerivedValue=>"invalid source lookup data",FormHistoryOmissionReason.Date=>"source date cannot be represented",FormHistoryOmissionReason.UseCount=>"invalid source use count",_=>"unsupported record"};
        return $"Saved form value omissions — {reason}: {omission.Count:N0}";
    }
    private void MenuImportBrowserData(object sender,RoutedEventArgs args)=>MenuAction(ShowBrowserImport);
}
