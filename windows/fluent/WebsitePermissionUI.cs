using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace SakerBrowser;

public sealed partial class MainWindow
{
    private readonly Queue<WebsitePermissionRequest> pendingWebsitePermissions=[];
    private readonly Queue<WebsiteMediaPermissionRequest> pendingWebsiteMediaPermissions=[];
    private readonly Dictionary<ulong,FrameworkElement> websiteNotificationRows=[];
    private StackPanel? websiteNotificationPanel,websiteNotificationList;
    private bool websitePermissionPromptActive;
    private void AttachWebsitePermissions()
    {
        host!.ConfigureWebsitePermissions(websitePermissionStore);
        host.WebsitePermissionRequested=request=>DispatcherQueue.TryEnqueue(()=>{pendingWebsitePermissions.Enqueue(request);PumpWebsitePermissions();});
        host.WebsiteMediaPermissionRequested=request=>{if(!DispatcherQueue.TryEnqueue(()=>{pendingWebsiteMediaPermissions.Enqueue(request);PumpWebsitePermissions();}))request.Complete(false);};
        host.WebsiteNotificationShown=ShowWebsiteNotification;
        host.WebsiteNotificationRemoved=id=>{if(websiteNotificationRows.Remove(id,out var row))websiteNotificationList?.Children.Remove(row);if(websiteNotificationPanel!=null)websiteNotificationPanel.Visibility=websiteNotificationRows.Count==0?Visibility.Collapsed:Visibility.Visible;};
    }
    private async void PumpWebsitePermissions()
    {
        if(closing || websitePermissionPromptActive || browserPrintDialogActive || windowsPrintActive || appDialogActive || activeScriptRequest!=null || FileExchangeOverlayActive)return;
        WebsitePermissionRequest? request=null;
        while(pendingWebsitePermissions.TryDequeue(out var next)){if(next.IsCompleted)continue;if(!next.Current || SelectedTab!=next.Tab){next.Complete(false);continue;}request=next;break;}
        if(request==null){PumpWebsiteMediaPermissions();return;}
        websitePermissionPromptActive=true;
        var remember=new CheckBox{Content="Remember for this site",IsChecked=false};
        var content=Form();content.Children.Add(Label(request.Origin));
        content.Children.Add(Label(request.Capability==WebsiteCapability.Notifications?"This website wants to show notifications inside this browser while its page is open.":"This website wants your location. Windows may ask too, and if you refuse there, the site doesn't get it."));content.Children.Add(remember);
        var dialog=new ContentDialog{Title=request.Capability==WebsiteCapability.Notifications?"Allow website notifications?":"Share your location?",Content=content,PrimaryButtonText="Allow",SecondaryButtonText="Block",CloseButtonText="Not now",DefaultButton=ContentDialogButton.Close};
        request.CancelPrompt=()=>dialog.Hide();
        try {
            var result=await ShowAppDialogAsync(dialog,allowExtensionTabCreationWait:false,consentDelay:true);
            if(request.IsCompleted)return;
            if(!request.Current || SelectedTab!=request.Tab || closing){request.Complete(false);return;}
            var allow=result==ContentDialogResult.Primary;
            if(result!=ContentDialogResult.None && remember.IsChecked==true){
                if(websitePermissionStore?.Available!=true)throw new InvalidOperationException();
                await websitePermissionStore.SetAsync(request.Origin,request.Capability,allow?WebsitePermissionDecision.Allow:WebsitePermissionDecision.Block,()=>!closing && request.Current && !request.IsCompleted && SelectedTab==request.Tab);
                // A saved Block also ends access that an open page of the site already has.
                if(!allow && !closing)host?.ResetWebsitePermission(request.Origin,request.Capability);
            }
            if(!request.IsCompleted)request.Complete(allow);
        }catch(Exception error){Log.Write("Website permission prompt: "+error.GetType().Name);if(!request.IsCompleted)request.Complete(false);if(!closing)StatusText.Text="The website permission could not be saved or completed. Access was blocked.";}
        finally{request.CancelPrompt=null;websitePermissionPromptActive=false;if(!closing)DispatcherQueue.TryEnqueue(PumpWebsitePermissions);}
    }
    private async void PumpWebsiteMediaPermissions()
    {
        WebsiteMediaPermissionRequest? request=null;
        while(pendingWebsiteMediaPermissions.TryDequeue(out var next)){if(next.IsCompleted)continue;if(!next.Current || SelectedTab!=next.Tab){next.Complete(false);continue;}request=next;break;}
        if(request==null)return;websitePermissionPromptActive=true;
        string device=request.Kinds==WebsiteMediaKind.Camera?"camera":request.Kinds==WebsiteMediaKind.Microphone?"microphone":"camera and microphone";
        var content=Form();content.Children.Add(Label(request.Origin));content.Children.Add(Label("This website wants to use your "+device+". Your choice is not saved. Your Windows privacy settings still apply."));
        var dialog=new ContentDialog{Title="Allow "+device+" access?",Content=content,PrimaryButtonText="Allow once",SecondaryButtonText="Block",CloseButtonText="Not now",DefaultButton=ContentDialogButton.Close};
        AutomationProperties.SetName(dialog,"Allow "+device+" access for "+request.Origin+"?");request.CancelPrompt=()=>dialog.Hide();
        try{
            var result=await ShowAppDialogAsync(dialog,allowExtensionTabCreationWait:false,consentDelay:true);
            if(!request.IsCompleted)request.Complete(result==ContentDialogResult.Primary && !closing && SelectedTab==request.Tab && request.Current);
        }catch(Exception error){Log.Write("Website media permission prompt: "+error.GetType().Name);if(!request.IsCompleted)request.Complete(false);}
        finally{request.CancelPrompt=null;websitePermissionPromptActive=false;if(!closing)DispatcherQueue.TryEnqueue(PumpWebsitePermissions);}
    }
    private void ShowWebsiteNotification(WebsiteNotificationView value)
    {
        if(closing || host==null)return;
        if(websiteNotificationPanel==null){
            foreach(var child in RootGrid.Children.OfType<FrameworkElement>().ToArray()){var row=Grid.GetRow(child);if(row>=2)Grid.SetRow(child,row+1);}RootGrid.RowDefinitions.Insert(2,new RowDefinition{Height=GridLength.Auto});
            websiteNotificationList=new StackPanel{Spacing=6};websiteNotificationPanel=new StackPanel{Spacing=6,Margin=new Thickness(12,0,12,8)};websiteNotificationPanel.Children.Add(new TextBlock{Text="Website notifications — in this browser",FontWeight=Microsoft.UI.Text.FontWeights.SemiBold});websiteNotificationPanel.Children.Add(new ScrollViewer{Content=websiteNotificationList,MaxHeight=200,HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled});Grid.SetRow(websiteNotificationPanel,2);RootGrid.Children.Add(websiteNotificationPanel);AutomationProperties.SetLiveSetting(websiteNotificationPanel,Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        }
        var content=new StackPanel{Spacing=3};content.Children.Add(Label(value.Origin));content.Children.Add(new TextBlock{Text=value.Title,FontWeight=Microsoft.UI.Text.FontWeights.SemiBold,TextWrapping=TextWrapping.Wrap});content.Children.Add(Label(value.Body));
        var rowGrid=new Grid{ColumnSpacing=8};rowGrid.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(1,GridUnitType.Star)});rowGrid.ColumnDefinitions.Add(new ColumnDefinition{Width=GridLength.Auto});
        var open=new Button{Content=content,HorizontalAlignment=HorizontalAlignment.Stretch,HorizontalContentAlignment=HorizontalAlignment.Left};AutomationProperties.SetName(open,"Notification from "+value.Origin+": "+value.Title);
        open.Click+=(_,_)=>{if(closing || host==null || value.Tab.Closed || value.Tab.DocumentGeneration!=value.Generation)return;if(items.TryGetValue(value.Tab,out var item))BrowserTabs.SelectedItem=item;host.ClickWebsiteNotification(value.Id);};
        var dismiss=new Button{Content="Dismiss"};dismiss.Click+=(_,_)=>host?.RemoveWebsiteNotification(value.Id,true);Grid.SetColumn(dismiss,1);rowGrid.Children.Add(open);rowGrid.Children.Add(dismiss);
        if(websiteNotificationRows.Remove(value.Id,out var previous))websiteNotificationList!.Children.Remove(previous);websiteNotificationRows[value.Id]=rowGrid;websiteNotificationList!.Children.Add(rowGrid);websiteNotificationPanel.Visibility=Visibility.Visible;
    }
    private void DisposeWebsitePermissionUI()
    {while(pendingWebsitePermissions.TryDequeue(out var request))if(!request.IsCompleted)request.Complete(false);while(pendingWebsiteMediaPermissions.TryDequeue(out var media))if(!media.IsCompleted)media.Complete(false);websiteNotificationRows.Clear();websiteNotificationList?.Children.Clear();if(websiteNotificationPanel!=null)websiteNotificationPanel.Visibility=Visibility.Collapsed;}
}
