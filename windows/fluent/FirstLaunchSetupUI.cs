using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage.Pickers;

namespace SakerBrowser;

public sealed partial class MainWindow
{
    private bool firstLaunchSetupBusy,firstLaunchSetupCommitting,firstLaunchSetupAttempted,firstLaunchSetupManualPending;
    private ContentDialog? firstLaunchSetupDialog;
    private CancellationTokenSource? firstLaunchSetupCancellation;
    private bool FirstLaunchSetupBusy=>firstLaunchSetupBusy;
    private bool FirstLaunchSetupCommitting=>firstLaunchSetupCommitting;
    private bool CanShowFirstLaunchSetup=>!closing && !windowCloseRequested && !appDialogActive && activeScriptRequest==null
        && !FileExchangeOverlayActive && !menuIsOpen && !SessionTabBatchActive && !profileManagerBusy && !passwordManagerOnboardingBusy
        && profile!=null && extensions!=null && host!=null && RootGrid.XamlRoot!=null;
    private static readonly string[] SetupStepNames={"Your profile","Bring your data","Search","Passwords","Ad blocking","Useful add-ons","Files and startup","Ready to browse"};

    private void MaybeShowFirstLaunchSetup()
    {
        if(firstLaunchSetupBusy || PasswordManagerDiagnosticRun() || !CanShowFirstLaunchSetup)return;
        if(!firstLaunchSetupManualPending && firstLaunchSetupAttempted)return;
        ShowFirstLaunchSetupCore(!firstLaunchSetupManualPending);
    }
    private void ShowFirstLaunchSetup()
    {
        if(closing || windowCloseRequested || PasswordManagerDiagnosticRun())return;
        firstLaunchSetupManualPending=true;MaybeShowFirstLaunchSetup();
    }

    // Every external review/import runs only after our ContentDialog fully
    // closes. Busy spans the handoff, preventing automatic idle hooks from
    // reopening setup behind another dialog. No timer or hidden installer runs.
    private async void ShowFirstLaunchSetupCore(bool automatic)
    {
        if(profile is not {} owner || firstLaunchSetupBusy)return;
        firstLaunchSetupBusy=true;
        using var lifetime=new CancellationTokenSource();firstLaunchSetupCancellation=lifetime;
        var cancellation=lifetime.Token;bool restartAfter=false;Uri? openAfter=null;
        bool Current()=>!closing && !windowCloseRequested && !cancellation.IsCancellationRequested && ReferenceEquals(profile,owner);
        try{
            var store=new FirstLaunchSetupStore(owner.DirectoryPath);
            var saved=await store.ReadAsync(cancellation);
            // Existing users already answered the old chooser. Upgrading must
            // not force all the new steps on their established profile.
            if(automatic && saved==null && !firstLaunchSetupManualPending){
                var legacy=await new PasswordManagerOnboardingStore(owner.DirectoryPath).ReadAsync(cancellation);
                if(legacy!=null && !firstLaunchSetupManualPending){firstLaunchSetupAttempted=true;return;}
            }
            if(!Current())return;
            if(passwordManagerManualPending)return;
            var manual=!automatic || firstLaunchSetupManualPending;
            if(!manual && (saved is {Completed:true} or {Deferred:true})){firstLaunchSetupAttempted=true;return;}
            var state=saved??new FirstLaunchSetupState();
            if(manual && state.Completed)state=state with{Step=0,Completed=false};
            state=state with{Deferred=false};
            var profiles=await BrowserProfileCatalog.OpenAsync(owner.DirectoryPath);
            if(!Current())return;
            var pdf=await PdfOpenPreferences.ReadAsync(owner.DirectoryPath,cancellation);
            if(!Current())return;
            pdfOpenPreference=pdf;pdfOpenPreferenceOwner=owner;
            var notice="";
            while(Current()){
                if(!CanShowFirstLaunchSetup){firstLaunchSetupManualPending=true;return;}
                var page=state.Step;var action="";FirstLaunchAddon[] review=[];Uri? destination=null;
                var body=new StackPanel{Spacing=16,MinWidth=Math.Max(260,Math.Min(520,RootGrid.ActualWidth-120)),MaxWidth=640};
                body.Children.Add(SakerBrand.CreateHeader(40));
                body.Children.Add(new TextBlock{Text=$"Step {page+1} of {SetupStepNames.Length}",Opacity=.75});
                body.Children.Add(new TextBlock{Text=SetupStepNames[page],FontSize=25,FontWeight=Microsoft.UI.Text.FontWeights.SemiBold,TextWrapping=TextWrapping.Wrap});
                var status=Label(notice);AutomationProperties.SetLiveSetting(status,AutomationLiveSetting.Polite);
                var dialog=new ContentDialog{Title="Make Saker yours",Content=new ScrollViewer{Content=body,MaxHeight=Math.Max(220,RootGrid.ActualHeight-250),HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled},
                    PrimaryButtonText=page==7?(SetupRestartRequired?"Finish and restart":"Start browsing"):"Continue",SecondaryButtonText=page==0?"":"Back",
                    CloseButtonText=page==7?"Finish without restarting":"Finish later",DefaultButton=ContentDialogButton.Primary,MaxWidth=820};
                dialog.Resources["ContentDialogMaxWidth"]=820.0;
                firstLaunchSetupDialog=dialog;
                Func<Task> apply=()=>Task.CompletedTask;Func<Task>? forward=null;Func<FirstLaunchSetupState> draft=()=>state;var saving=false;
                var interactive=new List<Control>();var availability=new Dictionary<Control,Func<bool>>();Control? initialFocus=null;
                void Enable(bool enabled){dialog.IsPrimaryButtonEnabled=dialog.IsSecondaryButtonEnabled=enabled;foreach(var control in interactive)control.IsEnabled=enabled && (!availability.TryGetValue(control,out var available) || available());}
                async Task Commit(Func<Task> operation)
                {
                    if(saving || !Current())return;
                    saving=true;firstLaunchSetupCommitting=true;Enable(false);status.Text="Saving…";
                    try{await operation();}
                    catch(OperationCanceledException){ }
                    catch(Exception error){Log.Write("First-launch setup save: "+error.GetType().Name);if(Current())status.Text="Couldn’t save this step. "+error.Message;}
                    finally{firstLaunchSetupCommitting=false;saving=false;if(Current())Enable(true);}
                }
                async Task Leave(string next,FirstLaunchAddon[]? selected=null,Uri? uri=null)
                {
                    await Commit(async()=>{
                        var candidate=draft();
                        if(next=="next" || next=="finish")await apply();
                        if(!Current())return;
                        candidate=next switch{
                            "next"=>candidate with{Step=Math.Min(7,page+1)},
                            "back"=>candidate with{Step=Math.Max(0,page-1)},
                            "later" or "store"=>candidate with{Deferred=true},
                            "finish" or "finish-no-restart"=>candidate with{Step=7,Completed=true,Deferred=false},
                            _=>candidate
                        };
                        await store.SaveAsync(candidate,cancellation);
                        if(!Current())return;state=candidate;action=next;review=selected??[];destination=uri;dialog.Hide();
                    });
                }
                Button ActionButton(string text,Func<Task> command)
                {
                    var button=new Button{Content=text,HorizontalAlignment=HorizontalAlignment.Left};interactive.Add(button);
                    button.Click+=async(_,_)=>{if(saving || !Current())return;try{await command();}catch(OperationCanceledException){ }catch(Exception error){Log.Write("Setup action: "+error.GetType().Name);if(Current())status.Text="That action couldn’t be completed. Try again or continue with setup.";}};return button;
                }
                void StoreLink(string text,Uri uri)
                {
                    var button=new HyperlinkButton{Content=new TextBlock{Text=text,TextWrapping=TextWrapping.Wrap},HorizontalAlignment=HorizontalAlignment.Left};
                    interactive.Add(button);button.Click+=async(_,_)=>await Leave("store",uri:uri);body.Children.Add(button);
                }
                RadioButton[] AddonChoices(IReadOnlyList<FirstLaunchAddon> addons,string? selected,bool includeNone)
                {
                    // A visible radio indicator makes a choice distinct from
                    // review/install. Avoid a nested ListView selection surface
                    // inside the dialog's ScrollViewer; each whole row is one
                    // native, keyboard-accessible mutually exclusive control.
                    var choices=new StackPanel{Spacing=4};var buttons=new List<RadioButton>();var group="setup-addons-"+Guid.NewGuid().ToString("N");
                    AutomationProperties.SetName(choices,SetupStepNames[page]+" choices");
                    if(includeNone){var none=new RadioButton{GroupName=group,Tag="",Content=SetupChoiceContent("Not now","Continue without choosing an extension."),IsChecked=selected==null,MinHeight=64,Padding=new Thickness(12,8,12,8),HorizontalContentAlignment=HorizontalAlignment.Stretch,HorizontalAlignment=HorizontalAlignment.Stretch};buttons.Add(none);choices.Children.Add(none);}
                    foreach(var addon in addons){
                        state.ReviewedOutcomes.TryGetValue(addon.Id,out var outcome);
                        var item=new RadioButton{GroupName=group,Tag=addon.Id,IsChecked=addon.Id==selected,Content=SetupChoiceContent(addon.Name,addon.Description+"\n"+FirstLaunchSetupCatalog.OutcomeLabel(outcome)),MinHeight=76,Padding=new Thickness(12,8,12,8),HorizontalContentAlignment=HorizontalAlignment.Stretch,HorizontalAlignment=HorizontalAlignment.Stretch};
                        AutomationProperties.SetName(item,addon.Name+". "+addon.Description+". "+FirstLaunchSetupCatalog.OutcomeLabel(outcome));buttons.Add(item);choices.Children.Add(item);
                    }
                    interactive.AddRange(buttons);body.Children.Add(choices);return buttons.ToArray();
                }
                if(page==0){
                    body.Children.Add(Label("Start with a profile of your own. Each profile keeps its browsing data, settings and extensions separate."));
                    var name=new TextBox{Header=profiles.CurrentEntry.IsDefault?"Name your first profile":"Profile name",Text=profiles.CurrentEntry.Name,MaxLength=64,PlaceholderText="Personal, Work, or a name you like"};interactive.Add(name);body.Children.Add(name);initialFocus=name;
                    body.Children.Add(Label("Continue saves this name. You can create and switch profiles later from the Profiles menu."));
                    apply=()=>profiles.RenameCurrentAsync(name.Text);
                }else if(page==1){
                    dialog.PrimaryButtonText="Skip for now";
                    body.Children.Add(Label("Bring supported data from another browser, or start fresh. You’ll choose the source and review what to import."));
                    body.Children.Add(Label("Import supported Chrome and Edge data, Safari exports, or another browser’s export file. Password-manager vaults stay with their provider."));
                    body.Children.Add(ActionButton("Choose data to import…",()=>Leave("import")));
                    body.Children.Add(Label("This step is optional. Continue to skip it; Import browser data remains available from the menu."));
                }else if(page==2){
                    body.Children.Add(Label("Choose where an address-bar search goes when you press Enter."));
                    var settings=owner.Settings;var engines=owner.SearchEngines;
                    var choices=new[]{new SearchProviderChoice("None",null,"No search provider — addresses only"),new("DuckDuckGo",null,"DuckDuckGo"),new("Google",null,"Google"),new("Bing",null,"Bing"),new("Brave",null,"Brave Search")}
                        .Concat(engines.Records.Select(value=>new SearchProviderChoice("Custom",value.Id,CustomEngineLabel(value.Definition)))).ToArray();
                    var search=new ComboBox{Header="Search provider",ItemsSource=choices,SelectedItem=choices.FirstOrDefault(value=>value.Provider==settings.SearchProvider && value.Id==settings.CustomSearchEngineId),HorizontalAlignment=HorizontalAlignment.Stretch};interactive.Add(search);body.Children.Add(search);initialFocus=search;
                    body.Children.Add(Label("Continue saves your selection. You can change this or add a custom search engine in Settings. Nothing is searched while you type."));
                    var expectedSettings=settings;
                    apply=async()=>{var choice=search.SelectedItem as SearchProviderChoice??throw new InvalidOperationException("Choose a search provider.");owner.UpdateSettings(expectedSettings with{SearchProvider=choice.Provider,CustomSearchEngineId=choice.Id},expectedSettings,engines);expectedSettings=owner.Settings;await owner.FlushAsync();RefreshStartPage();};
                }else if(page is 3 or 4){
                    var passwords=page==3;var addons=passwords?FirstLaunchSetupCatalog.PasswordManagers:FirstLaunchSetupCatalog.AdBlockers;
                    body.Children.Add(Label(passwords?"Bring your own password manager. Your passwords stay with the service you choose.":"Choose one ad blocker, or continue without one. Running several blockers together can cause conflicts."));
                    var choices=AddonChoices(addons,passwords?state.PasswordManagerId:state.AdBlockerId,true);initialFocus=choices.FirstOrDefault(value=>value.IsChecked==true)??choices[0];
                    string? Selected()=>choices.FirstOrDefault(value=>value.IsChecked==true)?.Tag is string{Length:>0} id?id:null;
                    draft=()=>passwords?state with{PasswordManagerId=Selected()}:state with{AdBlockerId=Selected()};
                    bool NeedsReview()=>Selected() is {} id && (!state.ReviewedOutcomes.TryGetValue(id,out var outcome) || !FirstLaunchSetupCatalog.IsInstalledStatus(outcome));
                    var skip=ActionButton("Continue without installing",()=>Leave("next"));
                    void RefreshAddonSelection(){
                        skip.IsEnabled=!saving && NeedsReview();
                        dialog.PrimaryButtonText=Selected()==null?"Skip for now":NeedsReview()?"Review and install":"Continue";
                        // Keep review in the always-visible dialog footer,
                        // rather than below a scrolled provider list. Enter
                        // must not start a review just by selecting a radio.
                        dialog.DefaultButton=NeedsReview()?ContentDialogButton.None:ContentDialogButton.Primary;
                    }
                    forward=()=>NeedsReview() && FirstLaunchSetupCatalog.Find(Selected()) is {} addon?Leave("review",[addon]):Leave("next");
                    availability[skip]=NeedsReview;foreach(var choice in choices){choice.Checked+=(_,_)=>RefreshAddonSelection();choice.Unchecked+=(_,_)=>RefreshAddonSelection();}RefreshAddonSelection();body.Children.Add(skip);
                    body.Children.Add(Label("You’ll review the extension’s actual permissions before installing. Some add-ons may need more browser support in this alpha."));
                    if(passwords){StoreLink("Can’t see yours here? Check out the Firefox store",PasswordManagerCatalog.Store);StoreLink("How to connect the 1Password desktop app",PasswordManagerCatalog.OnePasswordGuide);}
                    else StoreLink("Browse more ad blockers in the Firefox store",new("https://addons.mozilla.org/firefox/search/?q=ad%20blocker&type=extension"));
                }else if(page==5){
                    body.Children.Add(Label("A few useful extras. Choose only what you need; none are selected by default."));
                    var boxes=new Dictionary<string,CheckBox>(StringComparer.Ordinal);
                    foreach(var addon in FirstLaunchSetupCatalog.Utilities){
                        state.ReviewedOutcomes.TryGetValue(addon.Id,out var outcome);
                        var box=new CheckBox{Content=SetupChoiceContent(addon.Name,addon.Description+"\n"+FirstLaunchSetupCatalog.OutcomeLabel(outcome)),IsChecked=state.SelectedUtilities.Contains(addon.Id),HorizontalContentAlignment=HorizontalAlignment.Stretch,MinHeight=76,Padding=new Thickness(8)};
                        AutomationProperties.SetName(box,addon.Name+". "+addon.Description);boxes.Add(addon.Id,box);interactive.Add(box);body.Children.Add(box);
                    }
                    string[] Selected()=>boxes.Where(pair=>pair.Value.IsChecked==true).Select(pair=>pair.Key).ToArray();
                    draft=()=>state with{UtilityIds=Selected()};
                    var reviewSelected=ActionButton("Review selected add-ons…",()=>Leave("review",FirstLaunchSetupCatalog.Utilities.Where(value=>Selected().Contains(value.Id)).ToArray()));
                    availability[reviewSelected]=()=>Selected().Length!=0;reviewSelected.IsEnabled=Selected().Length!=0;
                    void RefreshUtilitySelection(){var selected=Selected();reviewSelected.IsEnabled=!saving && selected.Length!=0;dialog.PrimaryButtonText=selected.Length==0?"Skip for now":selected.Any(id=>!state.ReviewedOutcomes.TryGetValue(id,out var outcome) || !FirstLaunchSetupCatalog.IsInstalledStatus(outcome))?"Continue without installing":"Continue";}
                    foreach(var box in boxes.Values){box.Checked+=(_,_)=>RefreshUtilitySelection();box.Unchecked+=(_,_)=>RefreshUtilitySelection();}RefreshUtilitySelection();body.Children.Add(reviewSelected);
                    body.Children.Add(Label("Each selected add-on gets its own review. Compatibility varies in this alpha, and you can continue if an add-on cannot be installed."));
                    StoreLink("Discover more in the Firefox store",new("https://addons.mozilla.org/firefox/extensions/"));
                }else if(page==6){
                    body.Children.Add(Label("Choose how downloaded PDFs and your next browser session should behave. Continue saves these choices."));
                    var settings=owner.Settings;var engines=owner.SearchEngines;
                    var pdfChoice=new ComboBox{Header="When a PDF finishes downloading",HorizontalAlignment=HorizontalAlignment.Stretch};
                    pdfChoice.Items.Add(new ComboBoxItem{Content="Ask before opening in my Windows PDF app",Tag=PdfOpenPreference.Ask});
                    pdfChoice.Items.Add(new ComboBoxItem{Content="Keep the downloaded file",Tag=PdfOpenPreference.KeepDownloadedFile});pdfChoice.SelectedIndex=pdf==PdfOpenPreference.Ask?0:1;interactive.Add(pdfChoice);body.Children.Add(pdfChoice);initialFocus=pdfChoice;
                    body.Children.Add(Label("PDFs download first. This alpha uses your registered Windows PDF app; you can always open a saved PDF from Downloads."));
                    var folder=new TextBox{Header="Download folder",Text=settings.DownloadDirectory,IsReadOnly=true};interactive.Add(folder);body.Children.Add(folder);
                    body.Children.Add(ActionButton("Choose download folder…",async()=>{
                        var picker=new FolderPicker();picker.FileTypeFilter.Add("*");WinRT.Interop.InitializeWithWindow.Initialize(picker,WinRT.Interop.WindowNative.GetWindowHandle(this));
                        var selected=await picker.PickSingleFolderAsync();if(Current() && selected!=null)folder.Text=selected.Path;
                    }));
                    var restore=new ToggleSwitch{Header="When the browser starts",OnContent="Restore previous tabs",OffContent="Start with a new tab",IsOn=settings.RestoreSession};interactive.Add(restore);body.Children.Add(restore);
                    var expectedSettings=settings;
                    apply=async()=>{
                        var chosen=(pdfChoice.SelectedItem as ComboBoxItem)?.Tag is PdfOpenPreference value?value:throw new InvalidOperationException("Choose PDF behavior.");
                        var path=ProfileImportSettingsPatch.NormalizeDownloadDirectory(folder.Text);
                        owner.UpdateSettings(expectedSettings with{DownloadDirectory=path,RestoreSession=restore.IsOn},expectedSettings,engines);expectedSettings=owner.Settings;if(Current() && host!=null)host.DownloadDirectory=owner.Settings.DownloadDirectory;await owner.FlushAsync();
                        await PdfOpenPreferences.SaveAsync(owner.DirectoryPath,chosen,cancellation);
                        if(Current()){pdf=chosen;pdfOpenPreference=chosen;pdfOpenPreferenceOwner=owner;if(host!=null)host.DownloadDirectory=owner.Settings.DownloadDirectory;}
                    };
                }else{
                    body.Children.Add(Label("Your browser is ready. You can revisit Setup or change these choices from the menu at any time."));
                    body.Children.Add(SetupChoiceContent("Profile",profiles.CurrentEntry.Name));
                    var searchLabel=owner.Settings.SearchProvider switch{
                        "None"=>"Addresses only",
                        "Custom"=>owner.SearchEngines.Records.FirstOrDefault(value=>value.Id==owner.Settings.CustomSearchEngineId) is {} engine?CustomEngineLabel(engine.Definition):"Custom search engine",
                        "Brave"=>"Brave Search",
                        _=>owner.Settings.SearchProvider
                    };
                    body.Children.Add(SetupChoiceContent("Search",searchLabel));
                    body.Children.Add(SetupChoiceContent("PDFs",pdf==PdfOpenPreference.Ask?"Ask before opening in your Windows PDF app":"Keep downloaded files"));
                    var selectedIds=new[]{state.PasswordManagerId,state.AdBlockerId}.Where(value=>value!=null).Select(value=>value!).Concat(state.SelectedUtilities).Distinct(StringComparer.Ordinal).ToArray();
                    foreach(var id in selectedIds){var addon=FirstLaunchSetupCatalog.Find(id)!;state.ReviewedOutcomes.TryGetValue(id,out var outcome);body.Children.Add(SetupChoiceContent(addon.Name,FirstLaunchSetupCatalog.OutcomeLabel(outcome)));}
                    if(SetupRestartRequired)body.Children.Add(Label("Some installed extensions need a browser restart. Finish and restart now, or finish without restarting and do it later."));
                    else dialog.CloseButtonText="";
                }
                body.Children.Add(status);
                dialog.Opened+=(_,_)=>{firstLaunchSetupAttempted=true;firstLaunchSetupManualPending=false;if(initialFocus!=null)initialFocus.Focus(FocusState.Programmatic);};
                dialog.PrimaryButtonClick+=async(_,args)=>{args.Cancel=true;if(forward!=null)await forward();else await Leave(page==7?"finish":"next");};
                dialog.SecondaryButtonClick+=async(_,args)=>{args.Cancel=true;await Leave("back");};
                dialog.CloseButtonClick+=async(_,args)=>{args.Cancel=true;await Leave(page==7?"finish-no-restart":"later");};
                dialog.Closing+=(_,args)=>{if(saving && action.Length==0 && !closing)args.Cancel=true;};
                await ShowAppDialogAsync(dialog);firstLaunchSetupDialog=null;
                if(!Current())return;
                if(action=="next" || action=="back"){notice="";continue;}
                if(action=="import"){
                    await RunSetupImportAsync();if(!Current())return;
                    notice="Import review closed. Continue when you’re ready.";continue;
                }
                if(action=="review"){
                    var messages=new List<string>();
                    foreach(var addon in review){
                        var result=await ReviewSetupAddonAsync(addon);if(!Current())return;
                        if(!FirstLaunchSetupCatalog.IsOutcome(result.Status))throw new InvalidDataException("Unsupported extension review outcome.");
                        var outcomes=state.ReviewedOutcomes.ToDictionary(pair=>pair.Key,pair=>pair.Value,StringComparer.Ordinal);outcomes[addon.Id]=result.Status;
                        firstLaunchSetupCommitting=true;
                        try{state=state with{Outcomes=outcomes};await store.SaveAsync(state,cancellation);}finally{firstLaunchSetupCommitting=false;}
                        messages.Add(addon.Name+": "+FirstLaunchSetupCatalog.OutcomeLabel(result.Status)+(string.IsNullOrWhiteSpace(result.Message)?"":". "+result.Message));
                        if(result.Status=="cancelled")break;
                    }
                    notice=messages.Count==0?"Choose an add-on to review, or continue without one.":string.Join("\n",messages);continue;
                }
                if(action=="store"){openAfter=destination;return;}
                if(action=="finish"){restartAfter=SetupRestartRequired;return;}
                return; // Escape leaves the last successfully saved step intact.
            }
        }catch(OperationCanceledException){ }
        catch(Exception error){
            if(automatic)firstLaunchSetupAttempted=true;
            Log.Write("First-launch setup: "+error.GetType().Name);
            if(Current()){firstLaunchSetupManualPending=false;StatusText.Text="Setup couldn’t open or save. Your existing data is preserved. Try Setup again from the menu.";}
        }finally{
            firstLaunchSetupDialog=null;firstLaunchSetupCommitting=false;firstLaunchSetupBusy=false;
            if(ReferenceEquals(firstLaunchSetupCancellation,lifetime))firstLaunchSetupCancellation=null;
            if(Current()){
                if(openAfter!=null)AddTab(openAfter.AbsoluteUri);
                if(restartAfter)FinishSetupRestart();
                else if(passwordManagerManualPending)DispatcherQueue.TryEnqueue(MaybeShowPasswordManagerOnboarding);
                else if(firstLaunchSetupManualPending)DispatcherQueue.TryEnqueue(MaybeShowFirstLaunchSetup);
            }
        }
    }

    // An imported engine chooses its own name, so always show where searches go.
    private static string CustomEngineLabel(SearchEngineDefinition engine)=>DisplayText.Clean(engine.Name)+" — "+SearchTemplate.Authority(engine.Template);
    private static StackPanel SetupChoiceContent(string title,string description)
    {
        var content=new StackPanel{Spacing=4};content.Children.Add(new TextBlock{Text=title,FontWeight=Microsoft.UI.Text.FontWeights.SemiBold,TextWrapping=TextWrapping.Wrap});
        content.Children.Add(Label(description));return content;
    }
    private void DisposeFirstLaunchSetup()
    {
        firstLaunchSetupManualPending=false;firstLaunchSetupCancellation?.Cancel();firstLaunchSetupDialog?.Hide();
    }
}
