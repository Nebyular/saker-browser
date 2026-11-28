using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace SakerBrowser;

internal sealed record ExternalProtocolRequest(WebKitHost Owner,EngineTab Tab,long Generation,Uri Target,string SourceDescription)
{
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
    private void AttachExternalProtocols()
    {
        host!.ExternalProtocolRequested=request=>{
            // Native callback: metadata enqueue only, never launch or UI reentry.
            try{if(!closing && !downloadApplicationsDisposed && externalApplicationRequests.Count<8){externalApplicationRequests.Enqueue(request);PumpDownloadApplications();}}catch{ }
        };
        var owner=host;host.DownloadOpenRequested=item=>ConfirmDownloadApplicationAsync(owner,item);
    }
    private bool CurrentExternalProtocol(ExternalProtocolRequest request)=>!closing && !windowCloseRequested && !downloadApplicationsDisposed && ReferenceEquals(host,request.Owner)
        && !request.Tab.Closed && !request.Tab.IsExtensionHost && !request.Tab.RendererTerminated && request.Tab.Page==request.NativePage
        && request.Tab.DocumentGeneration==request.Generation && SelectedTab==request.Tab && Stopwatch.GetTimestamp()<request.Expires;
    private async Task ConfirmExternalProtocolAsync(ExternalProtocolRequest request)
    {
        if(!CurrentExternalProtocol(request))return;
        var application=await ExternalApplicationBroker.ProtocolApplicationAsync(request.Target);
        if(!CurrentExternalProtocol(request))return;
        if(application==null){StatusText.Text="No registered Windows application is available for this link.";return;}
        var content=new StackPanel{Spacing=12,MinWidth=340,MaxWidth=520};
        content.Children.Add(new TextBlock{Text=request.SourceDescription,TextWrapping=TextWrapping.Wrap});
        content.Children.Add(new TextBlock{Text="Open this "+request.Target.Scheme+" link with "+application.Name+"?",TextWrapping=TextWrapping.Wrap});
        content.Children.Add(new ScrollViewer{MaxHeight=180,Content=new TextBlock{Text=request.Target.AbsoluteUri,TextWrapping=TextWrapping.Wrap,IsTextSelectionEnabled=true}});
        var result=await ShowAppDialogAsync(new ContentDialog{Title="Open an external application?",Content=content,PrimaryButtonText="Open application",CloseButtonText="Cancel",DefaultButton=ContentDialogButton.Close});
        if(result!=ContentDialogResult.Primary || !CurrentExternalProtocol(request))return;
        var launched=await ExternalApplicationBroker.LaunchProtocolAsync(request.Target,application,()=>CurrentExternalProtocol(request));
        if(CurrentExternalProtocol(request) && !launched)StatusText.Text="Windows did not open the application for this link.";
    }
}
