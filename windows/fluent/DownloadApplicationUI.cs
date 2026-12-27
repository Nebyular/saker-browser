using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Controls;

namespace SakerBrowser;

public sealed partial class MainWindow
{
    private sealed record DownloadApplicationIntent(WebKitHost Owner,BrowserDownload Item);
    private readonly Queue<DownloadApplicationIntent> downloadApplicationRequests=[];
    private readonly HashSet<long> observedDownloadApplications=[];
    private readonly List<DownloadPermissionRequest> downloadPermissionRequests=[];
    private readonly Queue<BrowserDownload> insecureDownloadRequests=[];
    private DownloadPermissionRequest? shownDownloadPermission;
    private DownloadPermissionRequest? NextDownloadPermission=>downloadPermissionRequests.FirstOrDefault(value=>!value.IsCompleted && value.Tab==SelectedTab);
    private bool downloadApplicationPumpQueued,downloadApplicationPrompt,downloadApplicationsDisposed;
    private bool DownloadApplicationUiIdle=>!closing && !windowCloseRequested && !downloadApplicationsDisposed && host!=null && !appDialogActive
        && activeScriptRequest==null && !FileExchangeOverlayActive && !menuIsOpen && !SessionTabBatchActive;
    private bool CurrentDownloadApplication(WebKitHost owner,BrowserDownload item)=>!closing && !windowCloseRequested && !downloadApplicationsDisposed
        && ReferenceEquals(host,owner) && ReferenceEquals(item.Host,owner) && owner.Downloads.Any(value=>ReferenceEquals(value,item) && value.Id==item.Id)
        && item.Status=="Completed" && item.FilePath.Length!=0;
    // TryResolveAddress's sole caller is the actual address-bar Enter handler.
    // Consume an explicit scheme before https/search fallback, including unknown
    // handlers: app URI payloads must never be submitted as search queries.
    private bool TryHandleAddressProtocol(string text,out string status)
    {
        status="";var colon=text.IndexOf(':');
        if(colon<1 || !char.IsAsciiLetter(text[0]))return false;
        for(var index=1;index<colon;index++)if(!char.IsAsciiLetterOrDigit(text[index]) && text[index] is not ('+' or '-' or '.'))return false;
        if(colon>64 || text.Length>8192 || !Uri.TryCreate(text,UriKind.Absolute,out var target) || !ExternalApplicationBroker.IsExternalProtocolCandidate(target)){
            status="This address type is not supported.";return true;
        }
        if(!DownloadApplicationUiIdle || SelectedTab is not {Closed:false,IsExtensionHost:false,RendererTerminated:false} tab || host is not {} owner
            || !ReferenceEquals(addressOwner,tab) || AddressBox.FocusState==Microsoft.UI.Xaml.FocusState.Unfocused || tab.Page==IntPtr.Zero){
            status="The address request is no longer current.";return true;
        }
        if(externalApplicationRequests.Count>=8){status="Another request to open an app is waiting for your answer.";return true;}
        // Genuine chrome submission, explicitly not a forged website gesture,
        // frame origin, navigation or extension/native creation identity.
        externalApplicationRequests.Enqueue(new ExternalProtocolRequest(owner,tab,tab.DocumentGeneration,target,ExternalProtocolRequest.AddressBar));
        PumpDownloadApplications();status="Confirm opening the registered Windows application.";return true;
    }
    // Every real DownloadChanged before progress coalescing: no IO, dialog or
    // exception may escape into WebKit's callback and prevent native cleanup.
    private void ObserveDownloadApplication(BrowserDownload item)
    {
        try{
            var owner=host;if(owner==null || !CurrentDownloadApplication(owner,item))return;
            observedDownloadApplications.IntersectWith(owner.Downloads.Select(value=>value.Id));
            if(!ExternalApplicationBroker.IsSafeFileCandidate(item.FilePath) || observedDownloadApplications.Contains(item.Id))return;
            observedDownloadApplications.Add(item.Id);
            // A profile's PDF choice suppresses only automatic opening prompts.
            // The completed file and the explicit Downloads → Open remain intact.
            if(KeepCompletedPDF(item))return;
            // Saker offers to open a file by itself only when the user asked for
            // the download and the type cannot run anything.
            if(!item.UserStarted || !ExternalApplicationBroker.IsPassiveFile(item.FilePath))return;
            if(downloadApplicationRequests.Count<8)downloadApplicationRequests.Enqueue(new(owner,item));
            PumpDownloadApplications();
        }catch{ }
    }
    private void PumpDownloadApplications()
    {
        if(downloadApplicationsDisposed || closing || downloadApplicationPumpQueued)return;
        downloadApplicationPumpQueued=true;
        // Normal-priority explicit commands posted after Closed win before an
        // automatic completion prompt. Event-driven, with no polling timer.
        if(!DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low,ProcessDownloadApplications))downloadApplicationPumpQueued=false;
    }
    private async void ProcessDownloadApplications()
    {
        downloadApplicationPumpQueued=false;if(!DownloadApplicationUiIdle || downloadApplicationPrompt)return;
        try{
            if(externalApplicationRequests.TryDequeue(out var protocol)){
                downloadApplicationPrompt=true;
                try{await ConfirmExternalProtocolAsync(protocol);}finally{downloadApplicationPrompt=false;}
            }else if(NextDownloadPermission is {} question){
                downloadApplicationPrompt=true;
                try{await ConfirmMoreDownloadsAsync(question);}finally{downloadApplicationPrompt=false;}
            }else if(insecureDownloadRequests.TryDequeue(out var insecure)){
                downloadApplicationPrompt=true;
                try{await ConfirmInsecureDownloadAsync(insecure);}finally{downloadApplicationPrompt=false;}
            }else while(downloadApplicationRequests.TryDequeue(out var file)){
                if(!CurrentDownloadApplication(file.Owner,file.Item) || file.Item.OriginTab is not {} weak || !weak.TryGetTarget(out var origin) || origin!=SelectedTab)continue;
                await ConfirmDownloadApplicationAsync(file.Owner,file.Item,automatic:true);break;
            }
        }catch(Exception error){Log.Write("External application consent: "+error.GetType().Name);if(!closing)StatusText.Text="The application request could not be completed.";}
        finally{if(DownloadApplicationUiIdle && (externalApplicationRequests.Count!=0 || downloadApplicationRequests.Count!=0 || insecureDownloadRequests.Count!=0 || NextDownloadPermission!=null))PumpDownloadApplications();}
    }
    private static StackPanel DownloadQuestion(params string[] lines)
    {
        var content=new StackPanel{Spacing=12,MinWidth=340,MaxWidth=520};
        foreach(var line in lines)content.Children.Add(new TextBlock{Text=line,TextWrapping=Microsoft.UI.Xaml.TextWrapping.Wrap});
        return content;
    }
    // One answer covers the page's further downloads.
    private async Task ConfirmMoreDownloadsAsync(DownloadPermissionRequest request)
    {
        downloadPermissionRequests.RemoveAll(value=>value.IsCompleted || value==request);shownDownloadPermission=request;
        try{
            var result=await ShowAppDialogAsync(new ContentDialog{Title="Allow more downloads?",Content=DownloadQuestion((request.Site.Length!=0?request.Site:"This page")+" wants to download more files."),
                PrimaryButtonText="Allow",CloseButtonText="Block",DefaultButton=ContentDialogButton.Close},consentDelay:true);
            if(!request.IsCompleted)request.Complete(result==ContentDialogResult.Primary);
        }finally{shownDownloadPermission=null;if(!request.IsCompleted)request.Complete(false);}
    }
    private async Task ConfirmInsecureDownloadAsync(BrowserDownload item)
    {
        if(host is not {} owner || !ReferenceEquals(item.Host,owner) || !owner.Downloads.Contains(item) || item.InsecureHost is not {} site)return;
        var result=await ShowAppDialogAsync(new ContentDialog{Title="Download over HTTP?",Content=DownloadQuestion(item.Name,
                site+" sends this file over HTTP. Others on the network could read or change it.","If you continue, Saker allows HTTP pages and files from "+site+" until it closes."),
            PrimaryButtonText="Download",CloseButtonText="Don't download",DefaultButton=ContentDialogButton.Close},consentDelay:true);
        if(result!=ContentDialogResult.Primary || closing || !ReferenceEquals(host,owner) || !owner.Downloads.Contains(item))return;
        var started=await owner.AllowInsecureDownloadAsync(item);
        if(!closing && !started)StatusText.Text="Download this file again from its webpage.";
    }
    private async Task<bool> ConfirmDownloadApplicationAsync(WebKitHost owner,BrowserDownload item,bool automatic=false)
    {
        if(!DownloadApplicationUiIdle || downloadApplicationPrompt || !CurrentDownloadApplication(owner,item))return false;
        if(automatic && KeepCompletedPDF(item))return false;
        downloadApplicationPrompt=true;observedDownloadApplications.Add(item.Id);
        var retained=downloadApplicationRequests.Where(value=>!ReferenceEquals(value.Owner,owner) || !ReferenceEquals(value.Item,item)).ToArray();
        downloadApplicationRequests.Clear();foreach(var intent in retained)downloadApplicationRequests.Enqueue(intent);
        try{
            var path=item.FilePath;var application=await ExternalApplicationBroker.FileApplicationAsync(path);
            if(!CurrentDownloadApplication(owner,item) || item.FilePath!=path)return false;
            if(application==null){if(!automatic)StatusText.Text="No app on this PC opens this file, or Windows blocked it after checking it. You can still choose Open file location.";return false;}
            // The name comes from the website, so it stands on a line of its own.
            var file=WebKitHost.SiteOf(item.Url);
            var source=item.Site.Length==0?file:file.Length==0 || file==item.Site?item.Site:item.Site+" (the file is on "+file+")";
            var content=DownloadQuestion(DisplayText.Clean(item.Name,200),"Type: "+Path.GetExtension(path),"From: "+(source.Length!=0?source:"unknown website"),"Opens with: "+application.Name,
                "You'll be asked each time. You can keep the downloaded file instead.");
            var result=await ShowAppDialogAsync(new ContentDialog{Title="Open downloaded file?",Content=content,PrimaryButtonText="Open",CloseButtonText="Keep file",DefaultButton=ContentDialogButton.Close},consentDelay:true);
            if(result!=ContentDialogResult.Primary || !CurrentDownloadApplication(owner,item) || item.FilePath!=path)return false;
            var launched=await owner.LaunchConfirmedDownloadAsync(item,application);
            if(CurrentDownloadApplication(owner,item) && !launched)StatusText.Text="Windows did not open the downloaded file.";
            return launched;
        }catch(Exception error){Log.Write("Downloaded file handoff: "+error.GetType().Name);return false;}
        finally{downloadApplicationPrompt=false;PumpDownloadApplications();}
    }
    private void DisposeDownloadApplications()
    {
        downloadApplicationsDisposed=true;downloadApplicationRequests.Clear();externalApplicationRequests.Clear();observedDownloadApplications.Clear();insecureDownloadRequests.Clear();downloadPermissionRequests.Clear();
        if(host!=null)host.DownloadOpenRequested=null;
    }
}
