using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage.Pickers;

namespace SakerBrowser;

public sealed partial class MainWindow
{
    internal bool FileExchangeOverlayActive {get;private set;}
    private bool downloadsDialogVisible,downloadRefreshQueued;
    private StackPanel? downloadRows;
    // Test-only injection is consulted only under the existing explicit engine
    // regression flag; normal launches always invoke the real Windows picker.
    internal Func<FileSelectionRequest,Task<IReadOnlyList<string>?>>? FileSelectionTestResponder {get;set;}

    private void AttachFileExchange() {
        host!.OpenPanelRequested=request=>DispatcherQueue.TryEnqueue(()=>ChooseWebsiteFiles(request));
        host.NavigationBlocked=(tab,message)=>DispatcherQueue.TryEnqueue(()=>{if(!closing && SelectedTab==tab)StatusText.Text=message;});
        // Native callbacks: only remember the question here.
        host.DownloadPermissionRequested=request=>{
            if(closing){DispatcherQueue.TryEnqueue(()=>request.Complete(null));return;}
            request.CancelPrompt=()=>{if(shownDownloadPermission==request)appDialog?.Hide();};
            downloadPermissionRequests.Add(request);PumpDownloadApplications();
        };
        host.InsecureDownloadRequested=item=>{if(!closing && insecureDownloadRequests.Count<8){insecureDownloadRequests.Enqueue(item);PumpDownloadApplications();}};
        host.DownloadChanged=item=> {
            if(!closing){ObserveDownloadApplication(item);if(!item.IsActive || item.Transfer!=null)SaveDownloadList();}
            if(closing || downloadRefreshQueued)return;
            downloadRefreshQueued=true;DispatcherQueue.TryEnqueue(()=>{downloadRefreshQueued=false;if(!closing){UpdateToolbarCommandState();RefreshDownloadToolbar();if(downloadsDialogVisible)RefreshDownloads();}});
        };
    }
    private void CancelFileExchange() {host?.CancelAllFileExchange();}

    private async void ChooseWebsiteFiles(FileSelectionRequest request) {
        if(request.IsCompleted)return;
        if(closing || request.Tab.Closed || FileExchangeOverlayActive || appDialogActive || activeScriptRequest!=null || request.Tab!=SelectedTab) {request.Complete(null);return;}
        if(request.Directories) {
            request.Complete(null);StatusText.Text="Folder uploads are not supported yet. Select individual files instead.";return;
        }
        FileExchangeOverlayActive=true;UpdateOverlaySuppression();
        try {
            IReadOnlyList<string>? selected;
            var regression=Environment.GetCommandLineArgs().Any(value=>value.StartsWith("--regression-output=",StringComparison.Ordinal));
            if(regression && FileSelectionTestResponder!=null)selected=await FileSelectionTestResponder(request);
            else {
                var picker=new FileOpenPicker {SuggestedStartLocation=PickerLocationId.DocumentsLibrary,ViewMode=PickerViewMode.List};
                // The picker covers the address bar, so it says where the file goes.
                if(Uri.TryCreate(request.Tab.Committed,UriKind.Absolute,out var site) && site.Scheme is "http" or "https" && site.IdnHost is {Length:>0} name)
                    picker.CommitButtonText="Upload to "+(name.Length<=40?name:"…"+name[^39..]);
                WinRT.Interop.InitializeWithWindow.Initialize(picker,WinRT.Interop.WindowNative.GetWindowHandle(this));
                var filters=request.Extensions.Select(value=>value.StartsWith('.')?value:"."+value).Where(value=>value.Length>1 && value.Length<30 && value.Skip(1).All(character=>char.IsLetterOrDigit(character) || character is '-' or '_')).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                // MIME-only accept values have no OS extension wildcard mapping.
                // Common cases filter usefully; unknown types remain selectable.
                foreach(var mime in request.MimeTypes) {
                    foreach(var extension in mime.ToLowerInvariant() switch {
                        "image/*"=>new[]{".png",".jpg",".jpeg",".gif",".webp",".bmp",".svg"},
                        "image/png"=>new[]{".png"},"image/jpeg"=>new[]{".jpg",".jpeg"},"application/pdf"=>new[]{".pdf"},"text/plain"=>new[]{".txt"},"text/csv"=>new[]{".csv"},_=>Array.Empty<string>()})if(!filters.Contains(extension))filters.Add(extension);
                }
                foreach(var extension in filters.Count==0?new[]{"*"}:filters.ToArray())picker.FileTypeFilter.Add(extension);
                if(request.Multiple) {
                    var operation=picker.PickMultipleFilesAsync();request.CancelPicker=()=>operation.Cancel();
                    var files=await operation;selected=files?.Select(file=>file.Path).ToArray();
                } else {
                    var operation=picker.PickSingleFileAsync();request.CancelPicker=()=>operation.Cancel();
                    var file=await operation;selected=file==null?null:new[]{file.Path};
                }
            }
            // The user chose the file for the page that they saw.
            if(closing || SelectedTab!=request.Tab){
                if(selected is {Count:>0} && !closing)StatusText.Text="The file wasn't sent, because another tab is open now.";
                selected=null;
            }
            if(!request.IsCompleted)request.Complete(selected);
        }catch(OperationCanceledException){if(!request.IsCompleted)request.Complete(null);}
        catch(Exception error){Log.Write("Windows file picker: "+error.GetType().Name);if(!request.IsCompleted)request.Complete(null);if(!closing)StatusText.Text="The file picker could not complete. Try again.";}
        finally {
            request.CancelPicker=null;FileExchangeOverlayActive=false;UpdateOverlaySuppression();
            if(!closing){QueueMaintenance();PumpScriptDialogs();if(SelectedTab==request.Tab && !request.Tab.Closed && request.Tab.Error=="")host?.FocusContent();}
        }
    }

    private async void ShowDownloads() {
        if(closing || downloadsDialogVisible || FileExchangeOverlayActive)return;
        downloadsDialogVisible=true;
        downloadRows=new StackPanel {Spacing=14,MinWidth=460,MaxWidth=620};RefreshDownloads();
        try {await ShowAppDialogAsync(new ContentDialog {Title="Downloads",CloseButtonText="Close",DefaultButton=ContentDialogButton.Close,Content=DownloadsDialogContent(downloadRows)});}
        catch(Exception error){Log.Write("Downloads panel: "+error.GetType().Name);}
        finally{downloadsDialogVisible=false;downloadRows=null;}
    }
    private StackPanel DownloadsDialogContent(StackPanel rows)
    {
        var clear=new Button {Content="Clear list"};ToolTipService.SetToolTip(clear,"Removes finished downloads from this list. The files are kept.");
        clear.Click+=(_,_)=>{if(!closing && downloadsDialogVisible)host?.RemoveFinishedDownloads();};
        var content=new StackPanel {Spacing=12};content.Children.Add(new ScrollViewer {Content=rows,MaxHeight=400});content.Children.Add(clear);return content;
    }
    private void RefreshDownloads() {
        if(downloadRows is not {} rows || host is not {} owner)return;
        rows.Children.Clear();
        if(owner.Downloads.Count==0){rows.Children.Add(new TextBlock {Text="Downloaded files will appear here."});return;}
        foreach(var item in owner.Downloads.Reverse()) {
            bool Current()=>!closing && !windowCloseRequested && downloadsDialogVisible && ReferenceEquals(downloadRows,rows)
                && ReferenceEquals(host,owner) && ReferenceEquals(item.Host,owner)
                && owner.Downloads.Any(current=>ReferenceEquals(current,item) && current.Id==item.Id);
            var row=new StackPanel {Spacing=5};
            row.Children.Add(new TextBlock {Text=item.Name,FontWeight=Microsoft.UI.Text.FontWeights.SemiBold,TextWrapping=TextWrapping.Wrap});
            row.Children.Add(new TextBlock {Text=item.Status+" · "+item.Bytes.ToString("N0")+(item.Expected>=0?" / "+item.Expected.ToString("N0"):"")+" bytes",TextWrapping=TextWrapping.Wrap});
            if(item.Error!="")row.Children.Add(new TextBlock {Text=item.Error,TextWrapping=TextWrapping.Wrap});
            if(item.IsActive && item.Expected>0)row.Children.Add(new ProgressBar {Minimum=0,Maximum=100,Value=Math.Clamp(item.Bytes*100d/item.Expected,0,100)});
            var actions=new StackPanel {Orientation=Orientation.Horizontal,Spacing=8};
            if(item.IsActive) {
                var cancel=new Button {Content="Cancel",IsEnabled=item.Status!="Cancelling"};cancel.Click+=(_,_)=>host?.CancelDownload(item);
                var pause=new Button {Content=item.PausePending?"Pausing…":"Pause",IsEnabled=owner.CanPauseDownload(item)};pause.Click+=(_,_)=>{if(Current())PauseDownload(owner,item);};
                actions.Children.Add(pause);actions.Children.Add(cancel);
            } else if(item.IsPaused) {
                var resume=new Button {Content="Resume",IsEnabled=owner.CanResumeDownload(item)};resume.Click+=(_,_)=>{if(Current())ResumeDownload(owner,item);};
                var cancel=new Button {Content="Cancel"};cancel.Click+=(_,_)=>{if(Current())owner.CancelDownload(item);};
                actions.Children.Add(resume);actions.Children.Add(cancel);
            } else if(item.Status is "Cancelled" or "Failed") {
                var canRetry=owner.CanRetryDownload(item);var retryHint=canRetry?"":"Download this file again from its webpage.";
                if(!canRetry)row.Children.Add(new TextBlock {Text=retryHint,TextWrapping=TextWrapping.Wrap});
                var retry=new Button {Content="Retry",IsEnabled=canRetry};ToolTipService.SetToolTip(retry,canRetry?"Retry download":retryHint);
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetHelpText(retry,retryHint);
                retry.Click+=async(_,_)=> {
                    if(!Current() || !owner.CanRetryDownload(item))return;
                    retry.IsEnabled=false;
                    try {
                        var started=await owner.RetryDownloadAsync(item);
                        if(Current() && !started)StatusText.Text="The download could not be retried.";
                    }catch(Exception error){Log.Write("Retry download: "+error.GetType().Name);if(Current())StatusText.Text="The download could not be retried.";}
                    finally{if(Current())retry.IsEnabled=owner.CanRetryDownload(item);}
                };actions.Children.Add(retry);
            }
            if(item.Status=="Completed" && File.Exists(item.FilePath)) {
                var reveal=new Button {Content="Show in folder"};reveal.Click+=async(_,_)=> {
                    if(!Current() || item.Status!="Completed")return;
                    reveal.IsEnabled=false;
                    try {
                        var shown=await owner.RevealDownloadedFileAsync(item);
                        if(Current() && !shown)StatusText.Text="Could not show the file's folder.";
                    }catch(Exception error){Log.Write("Reveal download: "+error.GetType().Name);if(Current())StatusText.Text="Could not show the file's folder.";}
                    finally{if(Current())reveal.IsEnabled=true;}
                };actions.Children.Add(reveal);
            }
            if(owner.CanDeleteDownloadedFile(item)) {
                var delete=new Button {Content="Delete file"};ToolTipService.SetToolTip(delete,"Moves the file to the Recycle Bin.");
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(delete,"Delete file "+item.Name);
                delete.Click+=async(_,_)=>{if(!Current())return;delete.IsEnabled=false;await DeleteDownloadedFileAsync(owner,item);if(Current())delete.IsEnabled=true;};
                actions.Children.Add(delete);
            }
            if(!item.IsActive && !item.IsPaused) {
                var remove=new Button {Content="Remove",IsEnabled=!item.RetryPending};ToolTipService.SetToolTip(remove,"Removes this download from the list. The file is kept.");
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(remove,"Remove from list "+item.Name);
                remove.Click+=(_,_)=>{if(Current())owner.RemoveDownload(item);};
                actions.Children.Add(remove);
            }
            row.Children.Add(actions);rows.Children.Add(row);
        }
    }
}
