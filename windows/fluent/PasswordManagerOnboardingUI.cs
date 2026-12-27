using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;

namespace SakerBrowser;

public sealed partial class MainWindow
{
    private bool passwordManagerOnboardingBusy,passwordManagerChoiceCommitting,passwordManagerManualPending;
    private CancellationTokenSource? passwordManagerOnboardingCancellation;
    private ContentDialog? passwordManagerChooser;
    private bool PasswordManagerChoiceCommitting=>passwordManagerChoiceCommitting;
    private bool CanShowPasswordManagerChooser=>!closing && !windowCloseRequested && !appDialogActive && activeScriptRequest==null
        && !FirstLaunchSetupBusy && !FileExchangeOverlayActive && !menuIsOpen && !SessionTabBatchActive && profile!=null && extensions!=null && host!=null && RootGrid.XamlRoot!=null;
    private static bool PasswordManagerDiagnosticRun()=>Environment.GetCommandLineArgs().Any(argument=>
        argument.StartsWith("--regression-",StringComparison.Ordinal) || argument.StartsWith("--resource-workload-",StringComparison.Ordinal)
        || argument.StartsWith("--resource-tabs=",StringComparison.Ordinal) || argument=="--interaction-probe");

    // Root calls this after the real profile/engine/initial tabs exist. A busy
    // UI is left pending for its normal idle hook; there is no polling timer.
    private void MaybeShowPasswordManagerOnboarding()
    {
        // The full setup flow owns automatic first launch. Keep the existing
        // explicit Password manager entry and its durable choice untouched.
        if(passwordManagerManualPending){
            if(!passwordManagerOnboardingBusy && !PasswordManagerDiagnosticRun() && CanShowPasswordManagerChooser)ShowPasswordManagerChooserCore();
            return;
        }
        MaybeShowFirstLaunchSetup();
    }
    private void ShowPasswordManagerChooser()
    {
        if(closing || windowCloseRequested || PasswordManagerDiagnosticRun() || passwordManagerChooser!=null)return;
        // MenuAction may run before the native flyout's Closed event. Retain
        // this explicit request for its existing idle hook instead of dropping
        // it behind the automatic first-launch completion flag. An in-flight
        // preference read also retains the request; an existing chooser fulfills it.
        passwordManagerManualPending=true;MaybeShowPasswordManagerOnboarding();
    }
    private async void ShowPasswordManagerChooserCore()
    {
        if(profile is not {} owner || extensions is not {} manager || passwordManagerOnboardingBusy)return;
        passwordManagerOnboardingBusy=true;
        using var lifetime=new CancellationTokenSource();passwordManagerOnboardingCancellation=lifetime;var cancellation=lifetime.Token;
        bool OwnerCurrent()=>!closing && !windowCloseRequested && !cancellation.IsCancellationRequested && ReferenceEquals(profile,owner) && ReferenceEquals(extensions,manager);
        try{
            var store=new PasswordManagerOnboardingStore(owner.DirectoryPath);PasswordManagerChoice? previous=null;var readNotice="";
            try{previous=await store.ReadAsync(cancellation);}
            catch(PasswordManagerChoiceVersionException){if(OwnerCurrent()){passwordManagerManualPending=false;StatusText.Text="Your saved password manager choice needs a newer browser version.";}return;}
            catch(Exception error) when(error is IOException or InvalidDataException or System.Text.Json.JsonException){Log.Write("Password manager choice read: "+error.GetType().Name);readNotice="We couldn’t load your previous choice. You can choose again.";}
            if(!OwnerCurrent())return;
            // Another dialog/menu may win while the preference read awaits.
            // Keep an explicit request until actual Opened, even when a saved
            // choice suppresses automatic offers. Existing idle hooks retry it.
            if(!CanShowPasswordManagerChooser)return;
            var body=new StackPanel{Spacing=12,MinWidth=340,MaxWidth=520};
            body.Children.Add(Label("Choose yours to add its browser extension. Your passwords stay with your password manager."));
            body.Children.Add(Label("Install the extension to get started. Some password managers don't fully work in Saker yet."));
            var providers=new ListView{SelectionMode=ListViewSelectionMode.Single,MaxHeight=300};AutomationProperties.SetName(providers,"Password managers");
            foreach(var provider in PasswordManagerCatalog.Providers){
                var content=new StackPanel{Spacing=2};content.Children.Add(new TextBlock{Text=provider.Name,FontWeight=Microsoft.UI.Text.FontWeights.SemiBold});content.Children.Add(Label(provider.Description));
                var item=new ListViewItem{Content=content,Tag=provider.Id,MinHeight=60,Padding=new Thickness(12,8,12,8),HorizontalContentAlignment=HorizontalAlignment.Stretch};AutomationProperties.SetName(item,provider.Name);
                providers.Items.Add(item);if(previous?.ProviderId==provider.Id)providers.SelectedItem=item;
            }
            body.Children.Add(providers);
            var guide=new HyperlinkButton{Content="Connect the 1Password desktop app",HorizontalAlignment=HorizontalAlignment.Left,Visibility=Visibility.Collapsed};body.Children.Add(guide);
            var more=new HyperlinkButton{Content=new TextBlock{Text="Can’t see yours here? Check out the Firefox store",TextWrapping=TextWrapping.Wrap},HorizontalAlignment=HorizontalAlignment.Left};body.Children.Add(more);
            var notice=Label(readNotice);AutomationProperties.SetLiveSetting(notice,AutomationLiveSetting.Polite);body.Children.Add(notice);
            var dialog=new ContentDialog{Title="Choose your password manager",Content=new ScrollViewer{Content=body,MaxHeight=Math.Max(240,Math.Min(600,RootGrid.ActualHeight-180)),HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled},PrimaryButtonText="Install extension",CloseButtonText="Not now",DefaultButton=ContentDialogButton.Close};
            passwordManagerChooser=dialog;string? action=null;PasswordManagerProvider? selected=null;var saving=false;
            // Consume the explicit request only when the dialog really opens.
            dialog.Opened+=(_,_)=>passwordManagerManualPending=false;
            PasswordManagerProvider? Selection()=>providers.SelectedItem is ListViewItem{Tag:string id}?PasswordManagerCatalog.Find(id):null;
            void Refresh(){
                dialog.IsPrimaryButtonEnabled=!saving && Selection()!=null;providers.IsEnabled=more.IsEnabled=guide.IsEnabled=!saving;
                guide.Visibility=Selection()?.Id=="1password"?Visibility.Visible:Visibility.Collapsed;
            }
            async Task SaveChoice(string outcome,PasswordManagerProvider? provider)
            {
                if(saving || !OwnerCurrent())return;saving=true;passwordManagerChoiceCommitting=true;Refresh();notice.Text="Saving your choice…";
                try{
                    await store.SaveAsync(outcome,provider?.Id,cancellation);
                    if(!OwnerCurrent())return;selected=provider;action=outcome;dialog.Hide();
                }catch(OperationCanceledException){ }
                catch(Exception error){Log.Write("Password manager choice save: "+error.GetType().Name);if(OwnerCurrent())notice.Text="Couldn’t save your choice. Try again, or press Escape to continue without saving.";}
                finally{saving=false;passwordManagerChoiceCommitting=false;if(OwnerCurrent())Refresh();}
            }
            providers.SelectionChanged+=(_,_)=>Refresh();
            dialog.PrimaryButtonClick+=async(_,args)=>{args.Cancel=true;if(Selection() is {} provider)await SaveChoice("choice",provider);};
            dialog.CloseButtonClick+=async(_,args)=>{args.Cancel=true;await SaveChoice("later",null);};
            dialog.Closing+=(_,args)=>{if(saving && action==null && !closing)args.Cancel=true;};
            more.Click+=async(_,_)=>await SaveChoice("store",null);
            guide.Click+=(_,_)=>{if(saving || !OwnerCurrent())return;action="guide";dialog.Hide();};
            Refresh();await ShowAppDialogAsync(dialog);passwordManagerChooser=null;
            if(!OwnerCurrent())return;
            // The chooser is fully dismissed and the browser's HWND/input state
            // restored. Only the existing root store-review path may install.
            if(action=="choice" && selected!=null)BeginPasswordManagerInstall(selected.Id,selected.Listing);
            else if(action=="store")OpenPasswordManagerStore(PasswordManagerCatalog.Store);
            else if(action=="guide")AddTab(PasswordManagerCatalog.OnePasswordGuide.AbsoluteUri);
        }catch(OperationCanceledException){ }
        catch(Exception error){Log.Write("Password manager chooser: "+error.GetType().Name);if(OwnerCurrent()){passwordManagerManualPending=false;StatusText.Text="The password manager chooser couldn’t open. Try again from the browser menu.";}}
        finally{
            if(ReferenceEquals(passwordManagerOnboardingCancellation,lifetime))passwordManagerOnboardingCancellation=null;
            passwordManagerChooser=null;passwordManagerChoiceCommitting=false;passwordManagerOnboardingBusy=false;
            if(!closing && !windowCloseRequested && firstLaunchSetupManualPending)DispatcherQueue.TryEnqueue(MaybeShowFirstLaunchSetup);
        }
    }
    private void DisposePasswordManagerOnboarding()
    {
        passwordManagerManualPending=false;passwordManagerOnboardingCancellation?.Cancel();passwordManagerChooser?.Hide();
    }
}
