using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace SakerBrowser;

internal sealed partial class EngineTab {internal bool Pinned;}

public sealed partial class MainWindow
{
    private readonly Queue<TabViewItem> bulkCloseQueue=[];
    private TabViewItem? bulkCloseReturnTab;
    private void ConfigureTabItem(TabViewItem item,EngineTab tab)
    {
        item.IsClosable=!tab.Pinned;item.IconSource=tab.Pinned?new SymbolIconSource {Symbol=Symbol.Pin}:null;
        ConfigureLogicalTabItem(item);
    }
    private void ConfigureLogicalTabItem(TabViewItem item)=>ConfigureTabContextMenu(item);
    private bool CanChangeLogicalTabPinned(TabViewItem item)=>host!=null && !closing && !windowCloseRequested && BrowserTabs.TabItems.Contains(item) && (item.Tag switch {
        EngineTab tab=>!tab.IsExtensionHost && !tab.Closed && !tab.CloseNegotiationPending && !tab.ResourceDiscardPending && items.TryGetValue(tab,out var owned) && ReferenceEquals(owned,item),
        DeferredSessionTab=>true,
        _=>false});
    private bool CanChangeTabPinned(EngineTab tab)=>items.TryGetValue(tab,out var item) && CanChangeLogicalTabPinned(item);
    private void SetTabPinned(EngineTab tab,bool pinned){if(items.TryGetValue(tab,out var item))SetLogicalTabPinned(item,pinned);}
    private void SetLogicalTabPinned(TabViewItem item,bool pinned)
    {
        if(!CanChangeLogicalTabPinned(item))return;
        var changed=LogicalSessionTab(item)?.Pinned!=pinned;
        if(item.Tag is EngineTab tab)tab.Pinned=pinned;else if(item.Tag is DeferredSessionTab record)record.Session=record.Session with {Pinned=pinned};
        item.IsClosable=!pinned;item.IconSource=pinned ? new SymbolIconSource{Symbol=Symbol.Pin} : null;
        if(changed){SaveSessionSnapshot();PublishExtensionTabState();}
        UpdateCommandState();if(ReferenceEquals(BrowserTabs.SelectedItem,item) && SelectedTab is {} selected)QueueSelectedFocus(selected);
    }
    private void BeginBulkClose(TabViewItem keep,bool rightOnly)
    {
        if(closing || windowCloseRequested || pendingCloses.Count!=0 || !BrowserTabs.TabItems.Contains(keep))return;
        bulkCloseQueue.Clear();bulkCloseReturnTab=keep;
        var ordered=BrowserTabs.TabItems.OfType<TabViewItem>().ToArray();
        var start=rightOnly ? Array.IndexOf(ordered,keep)+1 : 0;
        // Closeability is UI ownership, not serialization eligibility: an owned
        // extension row is deliberately absent from LogicalSessionTab.
        foreach(var item in ordered.Skip(start).Where(item=>!ReferenceEquals(item,keep) && IsUnpinnedCloseableTab(item)))bulkCloseQueue.Enqueue(item);
        ContinueBulkClose();
    }
    private void ContinueBulkClose()
    {
        if(closing || windowCloseRequested || pendingCloses.Count!=0)return;
        while(bulkCloseQueue.TryDequeue(out var item)){
            if(!BrowserTabs.TabItems.Contains(item))continue;
            // Closing unloaded metadata must never create a page to close it.
            if(item.Tag is DeferredSessionTab){TryCloseDeferredSessionTab(item);continue;}
            if(item.Tag is ResourceDiscardedTab){TryCloseDiscardedTab(item);continue;}
            if(item.Tag is EngineTab {Closed:false} tab){BrowserTabs.SelectedItem=item;ApplyTabSelection(tab);RequestCloseTab(tab);return;}
        }
        var retained=bulkCloseReturnTab;bulkCloseReturnTab=null;
        if(retained!=null && BrowserTabs.TabItems.Contains(retained)){var previous=selecting;selecting=true;try{BrowserTabs.SelectedItem=retained;}finally{selecting=previous;}ApplySelectedLogicalTab();}
    }
    private bool IsUnpinnedCloseableTab(TabViewItem item)=>item.Tag switch {
        EngineTab {Closed:false,Pinned:false} tab=>tab.IsMainBrowserSurface && items.TryGetValue(tab,out var owned) && ReferenceEquals(owned,item),
        DeferredSessionTab deferred=>!deferred.Session.Pinned,
        ResourceDiscardedTab discarded=>!discarded.Session.Pinned,
        _=>false};
}
