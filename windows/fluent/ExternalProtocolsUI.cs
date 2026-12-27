using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace SakerBrowser;

internal sealed record ExternalProtocolRequest(WebKitHost Owner,EngineTab Tab,long Generation,Uri Target,string SourceDescription)
{
    public Uri Target {get;}=ExternalApplicationBroker.Canonical(Target);
    internal const string AddressBar="Address bar";
    internal readonly IntPtr NativePage=Tab.Page;
    internal readonly long Expires=Stopwatch.GetTimestamp()+30*Stopwatch.Frequency;
    internal static string MainPageOrigin(string committed)
    {
        if(Uri.TryCreate(committed,UriKind.Absolute,out var page) && page.Scheme is "http" or "https")
            return "Top-level page: "+new UriBuilder(page){UserName="",Password=""}.Uri.GetLeftPart(UriPartial.Authority)+" (initiating frame unavailable)";
        return "Initiating origin unavailable";
    }
}

public sealed partial class MainWindow
{
    private readonly Queue<ExternalProtocolRequest> externalApplicationRequests=[];
    private EngineTab? externalPromptTab;
    private void AttachExternalProtocols()
    {
        host!.ExternalProtocolRequested=request=>{
            // Native callback: metadata enqueue only, never launch or UI reentry.
            // One question at a time for each page.
            try{if(!closing && !downloadApplicationsDisposed && externalApplicationRequests.Count<8 && externalPromptTab!=request.Tab && !externalApplicationRequests.Any(value=>value.Tab==request.Tab)){externalApplicationRequests.Enqueue(request);PumpDownloadApplications();}}catch{ }
        };
        var owner=host;host.DownloadOpenRequested=item=>ConfirmDownloadApplicationAsync(owner,item);
    }
    private bool CurrentExternalProtocol(ExternalProtocolRequest request)=>!closing && !windowCloseRequested && !downloadApplicationsDisposed && ReferenceEquals(host,request.Owner)
        && !request.Tab.Closed && !request.Tab.IsExtensionHost && !request.Tab.RendererTerminated && request.Tab.Page==request.NativePage
        && request.Tab.DocumentGeneration==request.Generation && SelectedTab==request.Tab && Stopwatch.GetTimestamp()<request.Expires;
    private async Task ConfirmExternalProtocolAsync(ExternalProtocolRequest request)
    {
        externalPromptTab=request.Tab;
        try{await AskExternalProtocolAsync(request);}finally{externalPromptTab=null;}
    }
    private async Task AskExternalProtocolAsync(ExternalProtocolRequest request)
    {
        if(!CurrentExternalProtocol(request))return;
        var application=await ExternalApplicationBroker.ProtocolApplicationAsync(request.Target);
        if(!CurrentExternalProtocol(request))return;
        if(application==null && request.SourceDescription==ExternalProtocolRequest.AddressBar){StatusText.Text="No registered Windows application is available for this link.";return;}
        var content=new StackPanel{Spacing=12,MinWidth=340,MaxWidth=520};
        if(application==null){
            // A page can notice whether a dialog opens. Without one here it could
            // find out which apps are installed.
            content.Children.Add(new TextBlock{Text=request.SourceDescription,TextWrapping=TextWrapping.Wrap});
            content.Children.Add(new TextBlock{Text="No app on this PC opens "+request.Target.Scheme+" links.",TextWrapping=TextWrapping.Wrap});
            await ShowAppDialogAsync(new ContentDialog{Title="This link can't be opened",Content=content,CloseButtonText="Close",DefaultButton=ContentDialogButton.Close});return;
        }
        content.Children.Add(new TextBlock{Text=request.SourceDescription,TextWrapping=TextWrapping.Wrap});
        content.Children.Add(new TextBlock{Text="Open this "+request.Target.Scheme+" link with "+application.Name+"?",TextWrapping=TextWrapping.Wrap});
        content.Children.Add(new ScrollViewer{MaxHeight=180,Content=new TextBlock{Text=request.Target.OriginalString,TextWrapping=TextWrapping.Wrap,IsTextSelectionEnabled=true}});
        var result=await ShowAppDialogAsync(new ContentDialog{Title="Open an external application?",Content=content,PrimaryButtonText="Open application",CloseButtonText="Cancel",DefaultButton=ContentDialogButton.Close},consentDelay:true);
        if(result!=ContentDialogResult.Primary || !CurrentExternalProtocol(request))return;
        var launched=await ExternalApplicationBroker.LaunchProtocolAsync(request.Target,application,()=>CurrentExternalProtocol(request));
        if(CurrentExternalProtocol(request) && !launched)StatusText.Text="Windows did not open the application for this link.";
    }
}
