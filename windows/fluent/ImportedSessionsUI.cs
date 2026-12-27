using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace SakerBrowser;

public sealed partial class MainWindow
{
    private sealed record ArchivedWindowChoice(ImportedSessionWindow Window,string Caption)
    {public override string ToString()=>Caption;}

    private void MenuImportedSessions(object sender,RoutedEventArgs args)=>MenuAction(ShowImportedSessions);
    private async void ShowImportedSessions()
    {
        if(profile is not {} owner || closing)return;
        var archive=owner.ImportedSessionArchive;
        var bundles=new ComboBox{Header="Saved import",ItemsSource=archive.Bundles.OrderByDescending(b=>b.ImportedUtc).ToArray(),DisplayMemberPath=nameof(ImportedSessionBundleRecord.Label),HorizontalAlignment=HorizontalAlignment.Stretch};
        var windows=new ComboBox{Header="Source window",HorizontalAlignment=HorizontalAlignment.Stretch};
        var details=Label("");var tabs=new ListView{MaxHeight=220,SelectionMode=ListViewSelectionMode.None};
        var notice=Label(archive.Bundles.Count==0?"No imported sessions yet. To add one, choose Library → Import browser data and a Chrome or Edge session file.":"Look through a saved window, then add its tabs in the background. You stay on your current tab, and each page loads when you select it.");
        var add=new Button{Content="Add window's tabs in background",IsEnabled=false};
        var retry=new Button{Content="Retry saving",Visibility=Visibility.Collapsed};
        var body=Form();body.Children.Add(bundles);body.Children.Add(windows);body.Children.Add(details);body.Children.Add(tabs);
        body.Children.Add(Label("This adds the saved window's tabs to the current window. Its layout, tab groups and split views aren't recreated, but they stay in the saved import. Back and forward history and anything typed into forms aren't restored."));
        var actions=new StackPanel{Orientation=Orientation.Horizontal,Spacing=8};actions.Children.Add(add);actions.Children.Add(retry);body.Children.Add(actions);body.Children.Add(notice);
        var dialog=new ContentDialog{Title="Imported sessions",Content=new ScrollViewer{Content=body,MaxHeight=620,HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled},CloseButtonText="Close",DefaultButton=ContentDialogButton.Close};
        bool busy=false,unsaved=false;
        bool Alive()=>!closing && !windowCloseRequested && ReferenceEquals(profile,owner) && ReferenceEquals(appDialog,dialog);
        void Controls(){bundles.IsEnabled=windows.IsEnabled=!busy;add.IsEnabled=!busy && !unsaved && windows.SelectedItem is ArchivedWindowChoice;retry.Visibility=unsaved?Visibility.Visible:Visibility.Collapsed;retry.IsEnabled=!busy;}
        void WindowChanged()
        {
            if(windows.SelectedItem is not ArchivedWindowChoice choice || bundles.SelectedItem is not ImportedSessionBundleRecord bundle){tabs.ItemsSource=null;details.Text="";Controls();return;}
            var w=choice.Window;
            tabs.ItemsSource=w.Tabs.Select(t=>{
                var n=t.Navigations.Single(v=>v.Index==t.CurrentNavigationIndex);
                return $"{(t.Pinned?"Pinned · ":"")}{n.Title}\n{n.Url}\n{t.Navigations.Count:N0} stored navigation entries{(t.GroupToken!=null?" · grouped":"")}{(t.SplitToken!=null?" · split":"")}";
            }).ToArray();
            details.Text=$"{bundle.SourceBrowser} · captured {bundle.Snapshot.Source.CapturedUtc.ToLocalTime():g}\n{w.Tabs.Count:N0} tabs · {bundle.Snapshot.Groups.Count:N0} source groups · {bundle.Snapshot.Splits.Count:N0} source splits. Source file: {bundle.Snapshot.Source.Path}";
            Controls();
        }
        bundles.SelectionChanged+=(_,_)=>{
            windows.ItemsSource=bundles.SelectedItem is ImportedSessionBundleRecord b?b.Snapshot.Windows.Select((w,i)=>new ArchivedWindowChoice(w,$"Window {i+1} · {w.Tabs.Count:N0} tabs{(string.IsNullOrWhiteSpace(w.UserTitle)?"":" · "+w.UserTitle)}")).ToArray():null;
            if(windows.Items.Count>0)windows.SelectedIndex=0;else WindowChanged();
        };
        windows.SelectionChanged+=(_,_)=>WindowChanged();
        add.Click+=async(_,_)=>{
            if(!Alive() || busy || unsaved || windows.SelectedItem is not ArchivedWindowChoice choice || bundles.SelectedItem is not ImportedSessionBundleRecord bundle)return;
            busy=true;Controls();bool committed=false;var prepared=new List<TabViewItem>();
            try{
                if(!ReferenceEquals(archive,owner.ImportedSessionArchive) || !archive.Bundles.Any(b=>ReferenceEquals(b,bundle)))throw new InvalidOperationException("Imported sessions changed. Close this window and reopen Imported sessions.");
                var expected=owner.SavedSessionSnapshot;
                var records=ImportedSessionOpening.Prepare(choice.Window,TabCount);
                // Reserve rollback bookkeeping before any XAML item/ID exists.
                // List growth after a successful append could otherwise lose
                // the only reference identifying an item owned by this batch.
                prepared.EnsureCapacity(records.Count);
                // Suppress per-item saves, activation and extension events until
                // the entire inert UI batch and exact profile union are ready.
                using(var batch=BeginSessionTabBatch(saveOnDispose:false)){
                    try{
                        foreach(var record in records)prepared.Add(AppendDeferredSessionTab(record));
                        owner.CommitSessionSnapshot(expected,archive,LogicalSessionTabs(),LogicalSessionSelectedIndex(),TabGroupInfos());committed=true;
                    }catch{
                        // Before publication these IDs/items were never exposed
                        // to extensions or persisted. Remove only our own batch.
                        for(int i=prepared.Count-1;i>=0;i--){var item=prepared[i];
                            BrowserTabs.TabItems.Remove(item);
                            if(item.Tag is DeferredSessionTab inert)host?.ReleaseReservedExtensionTabId(inert.ExtensionTabId);
                        }
                        throw;
                    }
                }
                await owner.FlushAsync();
                if(Alive())notice.Text=$"Added {records.Count:N0} tabs in the background. Select a tab to load its page. The saved import is unchanged.";
            }catch(Exception error){
                if(Alive()){
                    unsaved=committed;
                    notice.Text=committed?"The tabs were added, but Saker couldn't confirm that they were saved. Keep Saker open and choose Retry saving. "+error.Message:"No tabs were added. "+error.Message;
                }
            }finally{if(Alive()){busy=false;Controls();}}
        };
        retry.Click+=async(_,_)=>{
            if(!Alive() || busy || !unsaved)return;busy=true;Controls();
            try{await owner.FlushAsync();if(Alive()){unsaved=false;notice.Text="Saved. The new tabs and the original import are both kept.";}}
            catch(Exception error){if(Alive())notice.Text="Saving was not confirmed: "+error.Message;}
            finally{if(Alive()){busy=false;Controls();}}
        };
        dialog.Closing+=(_,args)=>{if(busy && !closing && !windowCloseRequested)args.Cancel=true;};
        if(archive.Bundles.Count>0)bundles.SelectedIndex=0;
        await ShowAppDialogAsync(dialog);
    }
}
