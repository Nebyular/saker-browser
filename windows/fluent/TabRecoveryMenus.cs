using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace SakerBrowser;

public sealed partial class MainWindow
{
    private ClosedTabSnapshot[] recentMenuSnapshots=[];

    private void MenuPinTab(object sender,RoutedEventArgs args)
    {
        if(BrowserTabs.SelectedItem is not TabViewItem item || LogicalSessionTab(item) is not {} tab)return;
        var pinned=!tab.Pinned;MenuAction(()=>SetLogicalTabPinned(item,pinned));
    }

    private void UpdateTabRecoveryMenuState()
    {
        if(PinTabMenuItem==null || RecentlyClosedMenuGroup==null)return;
        var selectedItem=BrowserTabs.SelectedItem as TabViewItem;
        PinTabMenuItem.Text=selectedItem!=null && LogicalSessionTab(selectedItem)?.Pinned==true ? "Unpin tab" : "Pin tab";
        PinTabMenuItem.IsEnabled=selectedItem!=null && CanChangeLogicalTabPinned(selectedItem);
        var snapshots=closedTabs.AsEnumerable().Reverse().Select(record=>record.Snapshot).ToArray();
        RecentlyClosedMenuGroup.Visibility=snapshots.Length==0 ? Visibility.Collapsed : Visibility.Visible;
        RecentlyClosedMenuGroup.IsEnabled=host!=null && !closing && !windowCloseRequested && snapshots.Length>0;
        RecentlyClosedMenuGroup.Text=$"Recently closed ({snapshots.Length})";
        // State refreshes arrive on page changes too. Leave live flyout items
        // intact unless their actual snapshot identities/order have changed.
        if(snapshots.Length==recentMenuSnapshots.Length && snapshots.Select((snapshot,index)=>ReferenceEquals(snapshot,recentMenuSnapshots[index])).All(value=>value))return;
        recentMenuSnapshots=snapshots;RecentlyClosedMenuGroup.Items.Clear();
        foreach(var snapshot in snapshots) {
            var title=string.IsNullOrWhiteSpace(snapshot.Title) ? snapshot.Url is "" or "about:blank" ? "New tab" : snapshot.Url : snapshot.Title;
            title=title.Replace('\r',' ').Replace('\n',' ').Trim();
            var label=title.Length>80 ? title[..79]+"…" : title;
            var entry=new MenuFlyoutItem {Text=label};
            ToolTipService.SetToolTip(entry,title+Environment.NewLine+snapshot.Url);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(entry,"Reopen "+title+". "+snapshot.Url);
            // Retaining this managed reference does not retain native state:
            // eviction/teardown still Dispose it. Resolve ownership at execution
            // instead of capturing an index that another close can invalidate.
            entry.Click+=(_,_)=>MenuAction(()=>RestoreClosedTabSnapshot(snapshot));
            RecentlyClosedMenuGroup.Items.Add(entry);
        }
    }

    private void RestoreClosedTabSnapshot(ClosedTabSnapshot snapshot)
    {
        if(host==null || closing || windowCloseRequested)return;
        if(TabCount>=DeferredSessionTab.Limit){StatusText.Text="The session already has 500 tabs. Close a tab before reopening another.";return;}
        var recordIndex=closedTabs.FindIndex(record=>ReferenceEquals(record.Snapshot,snapshot));
        if(recordIndex<0)return; // Already restored or evicted; never touch its disposed native reference.
        var record=closedTabs[recordIndex];var previous=BrowserTabs.SelectedItem;
        EngineTab? restored=null;TabViewItem? item=null;var registered=false;
        switchingTab=true;selectionGeneration++;addressOwner=null;
        try {
            restored=host.CreateRestoredTab(snapshot);
            item=new TabViewItem {Header=restored.Title,IsClosable=true,Tag=restored};ConfigureTabItem(item,restored);
            items.Add(restored,item);
            // Its group and colour, but a new id: as shared tab the old one is closed.
            if(restored.Pinned)ShareOf(item).Colour=record.Colour;else if(record.Group is {} group && tabGroups.ContainsKey(group))ShareOf(item).Group=group;
            BrowserTabs.TabItems.Insert(StripIndex(Math.Max(0,record.Index)),item);
            BrowserTabs.SelectedItem=item;RefreshChrome(restored);registered=true;
        } catch(Exception error) {
            // Keep the recovery record on a failed restore; only a successfully
            // registered tab consumes it. Any partially created view is ours.
            selecting=true;
            try {if(item!=null)BrowserTabs.TabItems.Remove(item);if(restored!=null){items.Remove(restored);host.CloseTab(restored);}if(previous!=null && BrowserTabs.TabItems.Contains(previous))BrowserTabs.SelectedItem=previous;}
            finally {selecting=false;}
            if(SelectedTab is {} retained){host.Select(retained);RefreshChrome(retained);}else RefreshDiscardedResourcePlaceholder();
            Log.Write("Closed tab restore unavailable: "+error.GetType().Name);StatusText.Text="The tab could not be restored. Its saved state remains available.";
        } finally {switchingTab=false;}
        // The rollback above owns only creation/registration failures. Once the
        // live tab is registered, consume this exact snapshot once; later state
        // publication cannot destroy the view or claim its disposed state remains.
        if(registered){closedTabs.RemoveAt(recordIndex);snapshot.Dispose();Log.Write("Reopened tab id="+restored!.Id);}
        UpdateCommandState();
        if(registered){SaveSessionSnapshot();PublishExtensionTabState();}
        if(SelectedTab is {} selected)QueueSelectedFocus(selected);
    }
}
