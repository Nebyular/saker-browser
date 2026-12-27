using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace SakerBrowser;

public sealed partial class MainWindow
{
    internal Func<SiteAuthenticationRequest,Task<(string User,string Password)?>>? AuthenticationTestResponder {get;set;}
    private void AttachSiteAuthentication() {
        host!.AuthenticationRequested=request=>DispatcherQueue.TryEnqueue(()=>PromptSiteAuthentication(request));
    }
    private async void PromptSiteAuthentication(SiteAuthenticationRequest request) {
        if(request.IsCompleted)return;
        if(closing || request.Tab.Closed || SelectedTab!=request.Tab || appDialogActive || activeScriptRequest!=null || FileExchangeOverlayActive) {request.Complete();return;}
        var username=new TextBox {Header="Username",IsSpellCheckEnabled=false,IsTextPredictionEnabled=false};
        var password=new PasswordBox {Header="Password"};
        try {
            var regression=Environment.GetCommandLineArgs().Any(value=>value.StartsWith("--regression-output=",StringComparison.Ordinal));
            if(regression && AuthenticationTestResponder!=null) {
                var answer=await AuthenticationTestResponder(request);if(!request.IsCompleted){if(answer is {} value)request.Complete(value.User,value.Password);else request.Complete();}return;
            }
            var content=new StackPanel {Spacing=12,MinWidth=340,MaxWidth=500};
            var server=DisplayText.Clean(request.Host,255);
            content.Children.Add(new TextBlock {Text=(request.IsProxy?"Proxy: ":"Server: ")+server+":"+request.Port,TextWrapping=TextWrapping.Wrap,FontWeight=Microsoft.UI.Text.FontWeights.SemiBold});
            // The address bar still names the previous page while a new one loads.
            if(!request.IsProxy && Uri.TryCreate(request.Tab.Committed,UriKind.Absolute,out var shown) && shown.Host!="" && !(shown.IdnHost.Trim('[',']').Equals(request.Host.Trim('[',']'),StringComparison.OrdinalIgnoreCase) && shown.Port==request.Port))
                content.Children.Add(new InfoBar {IsOpen=true,IsClosable=false,Severity=InfoBarSeverity.Warning,Title="Different site",Message="Your user name and password will go to "+server+", not to "+shown.IdnHost+", the site in the address bar."});
            if(DisplayText.Clean(request.Realm,200) is {Length:>0} realm)content.Children.Add(new TextBlock {Text="Message from the server: "+realm,TextWrapping=TextWrapping.Wrap});
            if(!request.Secure)content.Children.Add(new TextBlock {Text="This connection may send your user name and password without encryption.",TextWrapping=TextWrapping.Wrap});
            if(request.PreviousFailures>0)content.Children.Add(new TextBlock {Text="The server didn't accept that user name or password. Try again or cancel.",TextWrapping=TextWrapping.Wrap});
            content.Children.Add(username);content.Children.Add(password);
            var dialog=new ContentDialog {Title="Sign in to this server",Content=content,PrimaryButtonText="Sign in",CloseButtonText="Cancel",DefaultButton=ContentDialogButton.Close};
            request.CancelPrompt=()=>dialog.Hide();
            var result=await ShowAppDialogAsync(dialog,allowExtensionTabCreationWait:false,consentDelay:true);
            if(!request.IsCompleted){if(result==ContentDialogResult.Primary && !closing && SelectedTab==request.Tab)request.Complete(username.Text,password.Password);else request.Complete();}
        }catch(Exception error){Log.Write("HTTP authentication prompt: "+error.GetType().Name);if(!request.IsCompleted)request.Complete();}
        finally{request.CancelPrompt=null;username.Text="";password.Password="";}
    }
}
