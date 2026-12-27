using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace SakerBrowser;

public sealed partial class MainWindow
{
    // Memory-only recovery: bounded native session snapshots own references, never
    // HWNDs. Closing the final window ends this stack; restart recovery is separate.
    private const int ClosedTabLimit=10;
    private readonly List<(ClosedTabSnapshot Snapshot,int Index,Guid? Group,string? Colour)> closedTabs=[];
    private bool updatingFind,menuCommandInvoked;
    private static readonly double[] ZoomSteps=[0.5,0.67,0.8,0.9,1,1.1,1.25,1.5,1.75,2,2.5,3];

    private void RememberClosedTab(EngineTab tab,TabViewItem item)
    {
        if(host==null || closing || tab.IsExtensionHost || IsPrivateExtensionResource(tab.Committed) || IsPrivateExtensionResource(tab.Pending))return;
        RememberClosedTab(host.CaptureClosedTab(tab),item);
    }
    // Takes the snapshot over. The row must still be in the strip.
    private void RememberClosedTab(ClosedTabSnapshot snapshot,TabViewItem item)
    {
        var share=tabShares.GetValueOrDefault(item);closedTabs.Add((snapshot,TabIndexOf(item),share?.Group,share?.Colour));
        if(closedTabs.Count>ClosedTabLimit){closedTabs[0].Snapshot.Dispose();closedTabs.RemoveAt(0);}
        UpdateCommandState();
    }
    private void ReopenClosedTab()
    {
        if(closedTabs.Count>0)RestoreClosedTabSnapshot(closedTabs[^1].Snapshot);
    }
    private void ShowFind()
    {
        if(host==null || SelectedTab is not {Closed:false,Error:""} tab)return;
        tab.Editing=false;addressOwner=null;tab.FindOpen=true;RefreshChrome(tab);
        FindBox.Focus(FocusState.Programmatic);FindBox.SelectAll();
    }
    private void CloseFind()
    {
        if(host==null || SelectedTab is not {} tab)return;
        host.ClearFind(tab);RefreshFind(tab);
        if(tab.Error=="")host.FocusContent();else FocusAddress(false);
    }
    private void FindNext(bool backward=false)
    {
        if(host==null || SelectedTab is not {Error:""} tab)return;
        if(!tab.FindOpen){ShowFind();return;}
        if(tab.FindQuery.Length>0)host.Find(tab,tab.FindQuery,backward);
    }
    // TextChanging is synchronous. Deferred TextChanged can run after a native
    // callback has already rebound the shared field to the previous query.
    private void FindTextChanging(TextBox sender,TextBoxTextChangingEventArgs args)
    {
        if(!updatingFind && host!=null && SelectedTab is {FindOpen:true} tab)host.Find(tab,FindBox.Text);
    }
    private void FindKeyDown(object sender,KeyRoutedEventArgs args)
    {
        if(args.Key==VirtualKey.Enter){FindNext((NativeWindow.GetKeyState(0x10)&0x8000)!=0);args.Handled=true;}
    }
    private void FindPreviousClicked(object sender,RoutedEventArgs args)=>FindNext(true);
    private void FindNextClicked(object sender,RoutedEventArgs args)=>FindNext();
    private void FindCloseClicked(object sender,RoutedEventArgs args)=>CloseFind();
    private void RefreshFind(EngineTab tab)
    {
        FindPanel.Visibility=tab.FindOpen ? Visibility.Visible : Visibility.Collapsed;
        updatingFind=true;try {if(FindBox.Text!=tab.FindQuery)FindBox.Text=tab.FindQuery;}finally {updatingFind=false;}
        FindStatus.Text=tab.FindResult switch {
            "found"=>$"{tab.FindMatchCount} matches",
            "not-found"=>"No matches",
            "searching"=>"Searching…",
            "page-changed"=>"Page changed — find again",
            "unavailable"=>"Search unavailable — try again",
            _=>"Enter text to find"
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(FindStatus,FindStatus.Text);
        FindPreviousButton.IsEnabled=FindNextButton.IsEnabled=tab.Error=="" && tab.FindQuery.Length>0 && tab.FindMatchCount>0;
        FindBox.IsEnabled=tab.Error=="";
    }
    private void ChangeZoom(int step)
    {
        if(host==null || SelectedTab is not {Error:""} tab)return;
        var current=host.GetZoom(tab);
        var next=step==0 ? 1 : step>0 ? ZoomSteps.FirstOrDefault(value=>value>current+0.001,ZoomSteps[^1]) : ZoomSteps.LastOrDefault(value=>value<current-0.001,ZoomSteps[0]);
        host.SetZoom(tab,next);UpdateCommandState();
    }
    private void UpdateCommandState()
    {
        if(ReopenMenuItem==null)return;
        ReopenMenuItem.IsEnabled=host!=null && closedTabs.Count>0;
        var available=HasLivePageForCommands;
        FindMenuItem.IsEnabled=available;
        var zoom=available ? host!.GetZoom(SelectedTab!) : 1;
        ZoomResetMenuItem.Text=$"Reset to 100% (current {zoom:P0})";
        ZoomResetMenuItem.IsEnabled=available;
        ZoomInMenuItem.IsEnabled=available && zoom<ZoomSteps[^1]-0.001;
        ZoomOutMenuItem.IsEnabled=available && zoom>ZoomSteps[0]+0.001;
        // A discarded placeholder has no live EngineTab but still has a real
        // tab item that CloseTab can close without restoring its native page.
        CloseTabMenuItem.IsEnabled=host!=null && BrowserTabs.SelectedItem is TabViewItem;
        UpdatePageToolCommandState();
        UpdateBrowserDocumentCommands();
        UpdateTabRecoveryMenuState();
    }
    private void BrowserMenuOpening(object sender,object args)
    {
        BeginChromeMenu(MenuButton,BrowserMenu);
    }
    private void BrowserMenuClosed(object sender,object args)
    {
        EndChromeMenu(BrowserMenu);
    }
    private void MenuAction(Action command)
    {
        menuCommandInvoked=true;
        // Run after native flyout dismissal finishes so its focus restoration
        // cannot overwrite the command's requested Find/address/page focus.
        DispatcherQueue.TryEnqueue(()=>{if(!closing){command();UpdateCommandState();}});
    }
    private void MenuNewTab(object sender,RoutedEventArgs args)=>MenuAction(()=>AddTab());
    private void MenuCloseTab(object sender,RoutedEventArgs args)=>MenuAction(()=>{if(BrowserTabs.SelectedItem is TabViewItem item)CloseTab(item);});
    private void MenuReopen(object sender,RoutedEventArgs args)=>MenuAction(ReopenClosedTab);
    private void MenuFind(object sender,RoutedEventArgs args)=>MenuAction(ShowFind);
    private void MenuZoomIn(object sender,RoutedEventArgs args)=>MenuAction(()=>{ChangeZoom(1);host?.FocusContent();});
    private void MenuZoomOut(object sender,RoutedEventArgs args)=>MenuAction(()=>{ChangeZoom(-1);host?.FocusContent();});
    private void MenuZoomReset(object sender,RoutedEventArgs args)=>MenuAction(()=>{ChangeZoom(0);host?.FocusContent();});
}
