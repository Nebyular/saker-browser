using System.Globalization;
using System.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace SakerBrowser;

public sealed partial class MainWindow
{
    private sealed record DownloadHistoryChoice(DownloadHistoryRecord Record,string Caption);
    private void MenuImportedDownloads(object sender,RoutedEventArgs args)=>MenuAction(ShowImportedDownloads);

    // This panel deliberately accepts only immutable history records. Do not
    // feed them into BrowserDownload/RefreshDownloads: even checking whether a
    // source UNC path exists would turn displaying metadata into network IO.
    private async void ShowImportedDownloads()
    {
        if(profile is not {} owner || closing)return;
        var snapshot=owner.DownloadHistorySnapshot;
        var search=new TextBox{Header="Search imported history",PlaceholderText="Name, path, URL or source browser",IsSpellCheckEnabled=false};
        var count=Label("");
        var rows=new ListView{MaxHeight=190,SelectionMode=ListViewSelectionMode.Single,DisplayMemberPath=nameof(DownloadHistoryChoice.Caption)};
        var details=Label("");details.IsTextSelectionEnabled=true;
        var remove=new Button{Content="Remove selected record",IsEnabled=false};
        var clear=new Button{Content="Clear imported history",IsEnabled=false};
        var retry=new Button{Content="Retry saving",Visibility=Visibility.Collapsed};
        var confirmText=Label("");
        var confirm=new Button{Content="Confirm removal"};
        var cancel=new Button{Content="Keep history"};
        var confirmation=Form();confirmation.Visibility=Visibility.Collapsed;confirmation.Children.Add(confirmText);
        var confirmationActions=new StackPanel{Orientation=Orientation.Horizontal,Spacing=8};confirmationActions.Children.Add(confirm);confirmationActions.Children.Add(cancel);confirmation.Children.Add(confirmationActions);
        var notice=Label("This list came from another browser, so it doesn't show whether the files are still there or safe. Importing or viewing it doesn't copy, open, check or resume any of them.");
        var body=Form();body.Children.Add(search);body.Children.Add(count);body.Children.Add(rows);
        body.Children.Add(new ScrollViewer{Content=details,MaxHeight=240,HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled});
        var actions=new StackPanel{Orientation=Orientation.Horizontal,Spacing=8};actions.Children.Add(remove);actions.Children.Add(clear);actions.Children.Add(retry);
        body.Children.Add(actions);body.Children.Add(confirmation);body.Children.Add(notice);
        var dialog=new ContentDialog{Title="Imported download history",Content=new ScrollViewer{Content=body,MaxHeight=600,HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled},CloseButtonText="Close",DefaultButton=ContentDialogButton.Close};
        bool busy=false,unsaved=false,clearPending=false;Guid? removePending=null;
        bool Alive()=>!closing && !windowCloseRequested && ReferenceEquals(profile,owner) && ReferenceEquals(appDialog,dialog);
        void ResetConfirmation(){removePending=null;clearPending=false;confirmation.Visibility=Visibility.Collapsed;}
        void Controls()
        {
            search.IsEnabled=rows.IsEnabled=!busy;
            remove.IsEnabled=!busy && !unsaved && rows.SelectedItem is DownloadHistoryChoice;
            clear.IsEnabled=!busy && !unsaved && snapshot.Records.Count>0;
            confirm.IsEnabled=cancel.IsEnabled=!busy;
            retry.Visibility=unsaved?Visibility.Visible:Visibility.Collapsed;retry.IsEnabled=!busy;
        }
        void Refresh(Guid? selected=null)
        {
            ResetConfirmation();snapshot=owner.DownloadHistorySnapshot;
            var term=search.Text.Trim();
            var matches=snapshot.Records.Where(r=>DownloadHistoryMatches(r,term)).OrderByDescending(r=>r.Metadata.StartTimeMicroseconds).ThenBy(r=>r.Id).ToArray();
            // Bound realized captions; the complete archive stays searchable.
            var shown=matches.Take(200).Select(r=>new DownloadHistoryChoice(r,DownloadHistoryCaption(r))).ToArray();
            rows.ItemsSource=shown;
            count.Text=$"{matches.Length:N0} matching · {snapshot.Records.Count:N0} saved"+(matches.Length>shown.Length?" · showing the first 200. Search to narrow them down":"");
            if(selected is {} id && shown.FirstOrDefault(r=>r.Record.Id==id) is {} choice)rows.SelectedItem=choice;
            else if(shown.Length>0)rows.SelectedIndex=0;
            else {details.Text=snapshot.Records.Count==0?"No imported download history. To add some, choose Library → Import browser data, pick a Chrome or Edge profile and turn on Download history.":"No records match your search.";Controls();}
        }
        bool Current()
        {
            if(ReferenceEquals(snapshot,owner.DownloadHistorySnapshot))return true;
            Refresh();notice.Text="The list has changed. Check it again before you remove anything.";return false;
        }
        rows.SelectionChanged+=(_,_)=>{
            ResetConfirmation();
            if(rows.SelectedItem is DownloadHistoryChoice choice)details.Text=DownloadHistoryDetails(choice.Record);
            Controls();
        };
        search.TextChanged+=(_,_)=>{if(!busy)Refresh();};
        remove.Click+=(_,_)=>{
            if(!Alive() || busy || unsaved || !Current() || rows.SelectedItem is not DownloadHistoryChoice choice)return;
            removePending=choice.Record.Id;clearPending=false;
            confirmText.Text="Remove this record? The downloaded file and the other browser aren't changed.";
            confirmation.Visibility=Visibility.Visible;
        };
        clear.Click+=(_,_)=>{
            if(!Alive() || busy || unsaved || !Current() || snapshot.Records.Count==0)return;
            removePending=null;clearPending=true;
            confirmText.Text=$"Remove all {snapshot.Records.Count:N0} imported history records? Downloaded files, downloads in progress and other browser data aren't changed.";
            confirmation.Visibility=Visibility.Visible;
        };
        cancel.Click+=(_,_)=>ResetConfirmation();
        confirm.Click+=async(_,_)=>{
            if(!Alive() || busy || unsaved || (!clearPending && removePending==null) || !Current())return;
            bool committed=false;busy=true;Controls();
            try{
                // No await separates the snapshot check and exact-ID mutation.
                // Backup redaction/preflight happens before publication in store.
                if(clearPending){owner.ClearDownloadHistory();committed=true;}
                else committed=owner.RemoveDownloadHistory(removePending!.Value);
                ResetConfirmation();Refresh();
                if(!committed){notice.Text="That record is already gone. The list is up to date now.";return;}
                await owner.FlushAsync();if(Alive())notice.Text="Removed from the list and saved. No files were deleted.";
            }catch(Exception error){if(Alive()){unsaved=committed;notice.Text=committed?"The list changed, but Saker couldn't confirm that it was saved. Keep Saker open and choose Retry saving. "+error.Message:"History could not be changed: "+error.Message;}}
            finally{if(Alive()){busy=false;Controls();}}
        };
        retry.Click+=async(_,_)=>{
            if(!Alive() || busy || !unsaved)return;busy=true;Controls();
            try{await owner.FlushAsync();if(Alive()){unsaved=false;notice.Text="History saved.";}}
            catch(Exception error){if(Alive())notice.Text="Saving was not confirmed: "+error.Message;}
            finally{if(Alive()){busy=false;Controls();}}
        };
        dialog.Closing+=(_,args)=>{if(busy && !closing && !windowCloseRequested)args.Cancel=true;};
        Refresh();await ShowAppDialogAsync(dialog);
    }

    private static string DownloadHistoryState(int state)=>state switch{0=>"Source was in progress",1=>"Source marked complete",2=>"Source marked cancelled",4=>"Source marked interrupted",_=>"Unknown source state"};
    private static string DownloadHistoryCaption(DownloadHistoryRecord record)
    {
        var m=record.Metadata;var path=m.TargetPath.Length>0?m.TargetPath:m.CurrentPath;
        // Pure text slicing; never normalize/stat an imported local/UNC path.
        var split=path.LastIndexOfAny(['\\','/']);var name=path[(split+1)..];
        if(name.Length==0)name="Download "+m.Guid;
        if(name.Length>180)name=name[..180]+"…";
        return name+" · "+DownloadHistoryState(m.State)+" · "+record.Provenance[0].SourceBrowser;
    }
    private static bool DownloadHistoryMatches(DownloadHistoryRecord record,string term)
    {
        if(term.Length==0)return true;var m=record.Metadata;
        bool Has(string? text)=>text?.Contains(term,StringComparison.OrdinalIgnoreCase)==true;
        return Has(m.CurrentPath)||Has(m.TargetPath)||Has(m.Guid)||Has(m.MimeType)||Has(m.ByExtensionName)||Has(m.ByWebAppId)||
            m.UrlChain.Any(c=>Has(c.Url))||record.Provenance.Any(p=>Has(p.SourceBrowser)||Has(p.SourceProfile));
    }
    private static string DownloadHistoryDetails(DownloadHistoryRecord record)
    {
        var m=record.Metadata;var text=new StringBuilder();
        void Line(string name,object? value)=>text.Append(name).Append(": ").AppendLine(value is null?"[omitted; see reasons]":Convert.ToString(value,CultureInfo.InvariantCulture));
        void Time(string name,long raw,DateTimeOffset? utc)=>Line(name,(utc?.ToString("u",CultureInfo.InvariantCulture)??(raw==0?"Not supplied":"Outside UTC range"))+" · raw "+raw.ToString(CultureInfo.InvariantCulture));
        Line("Source state",DownloadHistoryState(m.State)+" ("+m.State+")");
        Line("Target path",m.TargetPath);Line("Current path",m.CurrentPath);
        Line("Source ID",m.SourceId);Line("Source GUID",m.Guid);
        Time("Started",m.StartTimeMicroseconds,m.StartTimeUtc);Time("Ended",m.EndTimeMicroseconds,m.EndTimeUtc);Time("Last accessed",m.LastAccessTimeMicroseconds,m.LastAccessTimeUtc);
        Line("Received bytes",m.ReceivedBytes);Line("Total bytes",m.TotalBytesUnknown?"Unknown (source value 0)":m.TotalBytes.ToString(CultureInfo.InvariantCulture));
        Line("Source danger code",m.DangerType+" · historical source assessment only");Line("Source interrupt code",m.InterruptReason);
        Line("Source opened flag",m.Opened);Line("Source transient flag",m.Transient);
        Line("Source content hash (Base64)",m.HashBase64.Length==0?"Not supplied":m.HashBase64+" · may be incomplete; the file wasn't checked");
        Line("Referrer",m.Referrer);Line("Site URL",m.SiteUrl);Line("Tab URL",m.TabUrl);Line("Tab referrer",m.TabReferrerUrl);Line("HTTP method",m.HttpMethod);
        Line("Extension ID",m.ByExtensionId);Line("Extension name",m.ByExtensionName);Line("Web app ID",m.ByWebAppId);
        Line("ETag",m.Etag);Line("Last-Modified",m.LastModified);Line("MIME type",m.MimeType);Line("Original MIME type",m.OriginalMimeType);
        text.AppendLine("Redirect chain:");foreach(var c in m.UrlChain)Line("  "+c.Index,c.Url);
        text.AppendLine("Stored slices (metadata only):");foreach(var s in m.Slices)Line("  Offset "+s.Offset,s.ReceivedBytes+" bytes · finished "+s.Finished);
        text.AppendLine("Recorded omissions:");foreach(var o in m.Omissions)Line("  "+o.Field+(o.Index is {} i?"["+i+"]":""),o.Reason+" · "+o.OriginalByteLength+" source bytes");
        Line("Imported",record.ImportedUtc.ToString("u",CultureInfo.InvariantCulture));Line("Metadata fingerprint",record.MetadataSHA256);
        text.AppendLine("Sources:");foreach(var p in record.Provenance){
            Line("  Browser / profile",p.SourceBrowser+" / "+p.SourceProfile);Line("  Artifact",p.SourceFileName+" · "+p.Bytes+" bytes");
            Line("  Capture SHA256",p.SHA256);Line("  Captured",p.CapturedUtc.ToString("u",CultureInfo.InvariantCulture));Line("  Source last write",p.LastWriteUtc.ToString("u",CultureInfo.InvariantCulture));
            Line("  File identity",p.FileIdentity);Line("  History schema",p.HistoryVersion+" / compatible "+p.HistoryCompatibleVersion);Line("  Memory-only WAL header normalization",p.ClosedWalHeaderNormalized);Line("  Chromium revision",p.ChromiumRevision);
        }
        return text.ToString();
    }
}
