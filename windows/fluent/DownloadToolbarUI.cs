using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;

namespace SakerBrowser;

public sealed partial class MainWindow
{
    private const int DownloadToolbarLimit=30;
    private sealed record DownloadToolbarRow(Border Root,TextBlock Name,TextBlock Status,TextBlock Error,ProgressBar Progress,Button Open,Button Retry,Button Pause,Button Cancel,Button Copy,Button Reveal,Button Delete,Button Remove);
    private enum DownloadToolbarAction {Open,Retry,Copy,Reveal,Delete,All}
    private sealed record DownloadToolbarCommand(WebKitHost Owner,BrowserDownload? Item,DownloadToolbarAction Action);
    private readonly Dictionary<BrowserDownload,DownloadToolbarRow> downloadToolbarRows=[];
    private WebKitHost? downloadToolbarOwner;
    private DownloadToolbarCommand? downloadToolbarCommand;
    private bool downloadToolbarOpen,downloadToolbarDisposed;

    private bool DownloadToolbarActionsAvailable=>!closing && !windowCloseRequested && !appDialogActive
        && activeScriptRequest==null && !FileExchangeOverlayActive && !SessionTabBatchActive;
    private bool CurrentDownloadToolbarItem(WebKitHost owner,BrowserDownload item)=>!closing && !windowCloseRequested
        && !downloadToolbarDisposed && ReferenceEquals(host,owner) && ReferenceEquals(item.Host,owner)
        && owner.Downloads.Any(current=>ReferenceEquals(current,item) && current.Id==item.Id);

    private void DownloadsFlyoutOpening(object sender,object args)
    {
        downloadToolbarOpen=true;downloadToolbarOwner=host;downloadToolbarCommand=null;
        downloadToolbarRows.Clear();DownloadSessionRows.Children.Clear();
        BeginChromeMenu(DownloadsButton,DownloadsFlyout);RefreshDownloadToolbar();
        if(!DownloadToolbarActionsAvailable)DispatcherQueue.TryEnqueue(()=>DownloadsFlyout.Hide());
    }
    private void DownloadsFlyoutClosed(object sender,object args)
    {
        downloadToolbarOpen=false;var command=downloadToolbarCommand;downloadToolbarCommand=null;downloadToolbarOwner=null;
        downloadToolbarRows.Clear();DownloadSessionRows.Children.Clear();
        EndChromeMenu(DownloadsFlyout);
        if(command!=null && !closing)DispatcherQueue.TryEnqueue(()=>ExecuteDownloadToolbarCommand(command));
    }
    private void ShowAllSessionDownloads(object sender,RoutedEventArgs args)
    {
        if(host is {} owner && downloadToolbarOpen && DownloadToolbarActionsAvailable)
            QueueDownloadToolbarCommand(new(owner,null,DownloadToolbarAction.All));
    }
    private void QueueDownloadToolbarCommand(DownloadToolbarCommand command)
    {
        if(!downloadToolbarOpen || downloadToolbarCommand!=null || !DownloadToolbarActionsAvailable
            || !ReferenceEquals(downloadToolbarOwner,command.Owner) || !ReferenceEquals(host,command.Owner))return;
        if(command.Item!=null && !CurrentDownloadToolbarItem(command.Owner,command.Item))return;
        downloadToolbarCommand=command;menuCommandInvoked=true;DownloadsFlyout.Hide();
    }
    private async void ExecuteDownloadToolbarCommand(DownloadToolbarCommand command)
    {
        // An explicit click outlives only its own popup. Dismissal restores the
        // native viewport before a request, Windows handoff or dialog begins.
        if(!DownloadToolbarActionsAvailable || menuIsOpen || downloadToolbarDisposed || !ReferenceEquals(host,command.Owner))return;
        if(command.Action==DownloadToolbarAction.All){ShowDownloads();return;}
        if(command.Item is not {} item || !CurrentDownloadToolbarItem(command.Owner,item))return;
        try{
            bool result;
            switch(command.Action){
                case DownloadToolbarAction.Copy:
                    if(item.Url.Length==0)return;
                    var content=new DataPackage();content.SetText(item.Url);Clipboard.SetContent(content);Clipboard.Flush();
                    StatusText.Text="Download link copied.";DownloadsButton.Focus(FocusState.Programmatic);return;
                case DownloadToolbarAction.Retry:
                    if(!command.Owner.CanRetryDownload(item))return;
                    result=await command.Owner.RetryDownloadAsync(item);
                    if(CurrentDownloadToolbarItem(command.Owner,item))StatusText.Text=result?"Download restarted.":"The download could not be retried.";
                    break;
                case DownloadToolbarAction.Open:
                    if(item.Status!="Completed" || item.FilePath.Length==0)return;
                    result=await command.Owner.OpenDownloadedFileAsync(item);
                    if(CurrentDownloadToolbarItem(command.Owner,item) && !result)StatusText.Text="Windows did not open this downloaded file.";
                    break;
                case DownloadToolbarAction.Delete:
                    await DeleteDownloadedFileAsync(command.Owner,item);break;
                case DownloadToolbarAction.Reveal:
                    if(item.Status!="Completed" || item.FilePath.Length==0)return;
                    result=await command.Owner.RevealDownloadedFileAsync(item);
                    if(CurrentDownloadToolbarItem(command.Owner,item) && !result)StatusText.Text="The download's file location could not be opened.";
                    break;
            }
        }catch(Exception error){
            Log.Write("Download toolbar command: "+error.GetType().Name);
            if(CurrentDownloadToolbarItem(command.Owner,item))StatusText.Text="This download action could not be completed.";
        }
    }
    private DownloadToolbarRow CreateDownloadToolbarRow(WebKitHost owner,BrowserDownload item)
    {
        var name=new TextBlock{FontWeight=Microsoft.UI.Text.FontWeights.SemiBold,TextWrapping=TextWrapping.Wrap,MaxLines=2};
        var status=new TextBlock{TextWrapping=TextWrapping.Wrap};
        var error=new TextBlock{TextWrapping=TextWrapping.Wrap,MaxLines=3};
        var progress=new ProgressBar{Minimum=0,Maximum=100,Height=4,HorizontalAlignment=HorizontalAlignment.Stretch};
        var open=new Button{Content="Open",MinHeight=32};
        var retry=new Button{Content="Retry",MinHeight=32};
        var pause=new Button{Content="Pause",MinHeight=32};
        var cancel=new Button{Content="Cancel",MinHeight=32};
        var copy=DownloadToolbarIconButton(Symbol.Copy,"Copy link");
        var reveal=DownloadToolbarIconButton(Symbol.Folder,"Open file location");
        var delete=DownloadToolbarIconButton(Symbol.Delete,"Delete file");
        var remove=DownloadToolbarIconButton(Symbol.Cancel,"Remove from list");
        var actions=new StackPanel{Orientation=Orientation.Horizontal,Spacing=6};
        foreach(var action in new[]{open,retry,pause,cancel,copy,reveal,delete,remove})actions.Children.Add(action);
        var body=new StackPanel{Spacing=6};body.Children.Add(name);body.Children.Add(status);body.Children.Add(error);body.Children.Add(progress);body.Children.Add(actions);
        var root=new Border{Padding=new Thickness(4,8,4,12),Child=body};
        open.Click+=(_,_)=>QueueDownloadToolbarCommand(new(owner,item,DownloadToolbarAction.Open));
        retry.Click+=(_,_)=>QueueDownloadToolbarCommand(new(owner,item,DownloadToolbarAction.Retry));
        copy.Click+=(_,_)=>QueueDownloadToolbarCommand(new(owner,item,DownloadToolbarAction.Copy));
        reveal.Click+=(_,_)=>QueueDownloadToolbarCommand(new(owner,item,DownloadToolbarAction.Reveal));
        delete.Click+=(_,_)=>QueueDownloadToolbarCommand(new(owner,item,DownloadToolbarAction.Delete));
        remove.Click+=(_,_)=>{
            if(!downloadToolbarOpen || !DownloadToolbarActionsAvailable || !ReferenceEquals(downloadToolbarOwner,owner) || !CurrentDownloadToolbarItem(owner,item))return;
            if(owner.RemoveDownload(item))RefreshDownloadToolbar();
        };
        pause.Click+=(_,_)=>{
            if(!downloadToolbarOpen || !DownloadToolbarActionsAvailable || !ReferenceEquals(downloadToolbarOwner,owner) || !CurrentDownloadToolbarItem(owner,item))return;
            if(item.IsPaused)ResumeDownload(owner,item);else PauseDownload(owner,item);
        };
        cancel.Click+=(_,_)=>{
            if(!downloadToolbarOpen || !DownloadToolbarActionsAvailable || !ReferenceEquals(downloadToolbarOwner,owner)
                || !CurrentDownloadToolbarItem(owner,item) || !item.IsActive && !item.IsPaused || item.Status=="Cancelling")return;
            try{owner.CancelDownload(item);RefreshDownloadToolbar();}
            catch(Exception failure){Log.Write("Download toolbar cancel: "+failure.GetType().Name);StatusText.Text="The download could not be cancelled.";}
        };
        return new(root,name,status,error,progress,open,retry,pause,cancel,copy,reveal,delete,remove);
    }
    private Button DownloadToolbarIconButton(Symbol symbol,string caption)
    {
        var button=new Button{Style=(Style)RootGrid.Resources["BrowserIconButtonStyle"],Content=new SymbolIcon(symbol)};
        ToolTipService.SetToolTip(button,caption);AutomationProperties.SetName(button,caption);return button;
    }
    private static string DownloadToolbarBytes(long bytes)=>bytes switch{
        <1024=>$"{Math.Max(0,bytes):N0} B",<1024*1024=>$"{bytes/1024d:N1} KB",<1024L*1024*1024=>$"{bytes/(1024d*1024):N1} MB",_=>$"{bytes/(1024d*1024*1024):N1} GB"};
    private void UpdateDownloadToolbarRow(WebKitHost owner,BrowserDownload item,DownloadToolbarRow row)
    {
        var focused=RootGrid.XamlRoot==null?null:FocusManager.GetFocusedElement(RootGrid.XamlRoot);
        var label=item.Name.Length==0?"Download":item.Name;
        if(row.Name.Text!=label){row.Name.Text=label;ToolTipService.SetToolTip(row.Name,label);}
        var canRetry=owner.CanRetryDownload(item);var retryState=item.Status is "Failed" or "Cancelled";
        var retryHint=retryState && !canRetry?"Download this file again from its webpage.":"";
        var details=item.Status+" · "+DownloadToolbarBytes(item.Bytes)+(item.Expected>=0?" of "+DownloadToolbarBytes(item.Expected):"")+(retryHint.Length==0?"":"\n"+retryHint);
        if(row.Status.Text!=details)row.Status.Text=details;
        if(row.Error.Text!=item.Error)row.Error.Text=item.Error;
        row.Error.Visibility=item.Error.Length==0?Visibility.Collapsed:Visibility.Visible;
        row.Progress.Visibility=item.IsActive || item.IsPaused?Visibility.Visible:Visibility.Collapsed;
        row.Progress.IsIndeterminate=item.IsActive && item.Expected<=0;
        row.Progress.Value=item.Expected>0?Math.Clamp(item.Bytes*100d/item.Expected,0,100):0;
        AutomationProperties.SetName(row.Progress,label+", download progress");
        var allowed=DownloadToolbarActionsAvailable && CurrentDownloadToolbarItem(owner,item);
        var completed=item.Status=="Completed" && item.FilePath.Length!=0;
        row.Open.Visibility=completed?Visibility.Visible:Visibility.Collapsed;row.Open.IsEnabled=allowed && completed;
        row.Reveal.Visibility=completed?Visibility.Visible:Visibility.Collapsed;row.Reveal.IsEnabled=allowed && completed;
        var deletable=completed && owner.CanDeleteDownloadedFile(item);
        row.Delete.Visibility=deletable?Visibility.Visible:Visibility.Collapsed;row.Delete.IsEnabled=allowed && deletable;
        row.Remove.Visibility=item.IsActive || item.IsPaused?Visibility.Collapsed:Visibility.Visible;row.Remove.IsEnabled=allowed && !item.RetryPending;
        row.Cancel.Visibility=item.IsActive || item.IsPaused?Visibility.Visible:Visibility.Collapsed;row.Cancel.IsEnabled=allowed && row.Cancel.Visibility==Visibility.Visible && item.Status!="Cancelling";
        row.Pause.Visibility=item.IsPaused || item.Status=="Downloading"?Visibility.Visible:Visibility.Collapsed;
        row.Pause.Content=item.IsPaused?"Resume":item.PausePending?"Pausing…":"Pause";
        row.Pause.IsEnabled=allowed && (item.IsPaused?owner.CanResumeDownload(item):owner.CanPauseDownload(item));
        AutomationProperties.SetName(row.Pause,(item.IsPaused?"Resume ":"Pause ")+label);
        row.Retry.Visibility=retryState?Visibility.Visible:Visibility.Collapsed;row.Retry.IsEnabled=allowed && canRetry;
        ToolTipService.SetToolTip(row.Retry,canRetry?"Retry download":retryHint);AutomationProperties.SetHelpText(row.Retry,retryHint);
        row.Copy.IsEnabled=allowed && item.Url.Length!=0;
        AutomationProperties.SetName(row.Open,"Open "+label);
        AutomationProperties.SetName(row.Retry,"Retry "+label);
        AutomationProperties.SetName(row.Cancel,"Cancel "+label);
        AutomationProperties.SetName(row.Copy,"Copy download link for "+label);
        AutomationProperties.SetName(row.Reveal,"Open file location for "+label);
        AutomationProperties.SetName(row.Delete,"Delete file "+label);
        AutomationProperties.SetName(row.Remove,"Remove from list "+label);
        if(allowed && focused is Control previous && (previous.Visibility==Visibility.Collapsed || !previous.IsEnabled)
            && new[]{row.Open,row.Retry,row.Pause,row.Cancel,row.Copy,row.Reveal,row.Delete,row.Remove}.Any(button=>ReferenceEquals(button,previous))){
            var replacement=new[]{row.Open,row.Retry,row.Pause,row.Cancel,row.Copy,row.Reveal,row.Delete,row.Remove}.FirstOrDefault(button=>button.Visibility==Visibility.Visible && button.IsEnabled);
            if(replacement==null)DownloadsButton.Focus(FocusState.Programmatic);else replacement.Focus(FocusState.Programmatic);
        }
    }
    private bool DownloadToolbarRowContainsFocus(DownloadToolbarRow row)
    {
        if(RootGrid.XamlRoot==null)return false;
        var focused=FocusManager.GetFocusedElement(RootGrid.XamlRoot) as DependencyObject;
        while(focused!=null){if(ReferenceEquals(focused,row.Root))return true;focused=VisualTreeHelper.GetParent(focused);}
        return false;
    }
    private void RefreshDownloadToolbar()
    {
        if(downloadToolbarDisposed || closing || DownloadsButton==null)return;
        var owner=host;var all=owner?.Downloads.ToArray()??[];
        var active=all.Count(item=>item.IsActive);
        DownloadActivityRing.IsActive=active!=0;
        DownloadActivityRing.Visibility=active!=0?Visibility.Visible:Visibility.Collapsed;
        var caption=active==0?"Downloads":$"Downloads, {active:N0} active";
        AutomationProperties.SetName(DownloadsButton,caption);
        ToolTipService.SetToolTip(DownloadsButton,active==0?"Downloads":"Downloads · "+active.ToString("N0")+" active");
        if(!downloadToolbarOpen)return;
        AllSessionDownloadsButton.IsEnabled=DownloadToolbarActionsAvailable && owner!=null;
        if(owner==null || !ReferenceEquals(downloadToolbarOwner,owner)){
            DownloadSessionSummary.Text="Downloads are unavailable.";return;
        }
        var visible=all.Reverse().Take(DownloadToolbarLimit).ToArray();
        DownloadSessionSummary.Text=all.Length==0?"No downloads."
            :$"{all.Length:N0} "+(all.Length==1?"download":"downloads")+(active==0?"":$" · {active:N0} active");
        DownloadSessionLimit.Text=all.Length>DownloadToolbarLimit?$"Showing the {DownloadToolbarLimit} most recent. View all downloads below.":"";
        DownloadSessionLimit.Visibility=all.Length>DownloadToolbarLimit?Visibility.Visible:Visibility.Collapsed;
        var retained=visible.ToHashSet();
        foreach(var item in downloadToolbarRows.Keys.Where(item=>!retained.Contains(item)).ToArray()){
            var row=downloadToolbarRows[item];
            // A terminal-record eviction must not strand keyboard focus in an
            // unloaded control. Ordinary byte/status events never replace rows.
            if(DownloadToolbarRowContainsFocus(row))DownloadsButton.Focus(FocusState.Programmatic);
            DownloadSessionRows.Children.Remove(row.Root);downloadToolbarRows.Remove(item);
        }
        for(var index=0;index<visible.Length;index++){
            var item=visible[index];
            if(!downloadToolbarRows.TryGetValue(item,out var row)){
                row=CreateDownloadToolbarRow(owner,item);downloadToolbarRows.Add(item,row);DownloadSessionRows.Children.Insert(index,row.Root);
            }else{
                var current=DownloadSessionRows.Children.IndexOf(row.Root);
                if(current!=index){DownloadSessionRows.Children.RemoveAt(current);DownloadSessionRows.Children.Insert(index,row.Root);}
            }
            UpdateDownloadToolbarRow(owner,item,row);
        }
    }
    private void DisposeDownloadToolbar()
    {
        downloadToolbarDisposed=true;downloadToolbarCommand=null;downloadToolbarOwner=null;
        if(downloadToolbarOpen)DownloadsFlyout.Hide();
        downloadToolbarOpen=false;downloadToolbarRows.Clear();DownloadSessionRows.Children.Clear();DownloadActivityRing.IsActive=false;
    }
}
