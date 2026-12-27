using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace SakerBrowser;

// Restart metadata has no native history, page, view, HWND or callback ownership.
// A stable logical ID is reserved separately and transferred on activation.
internal sealed class DeferredSessionTab
{
    internal const int Limit=500;
    internal SessionTab Session {get;set;}
    internal int ExtensionTabId {get;}
    internal bool AudioMuted {get;set;}
    internal DeferredSessionTab(SessionTab session,int extensionTabId)
    {
        if(extensionTabId<=0)throw new ArgumentOutOfRangeException(nameof(extensionTabId));
        if(session.BrowserFileIntentUrl!=null && BrowserFileNavigation.IntentFor(session.Url,session.BrowserFileIntentUrl)==null)throw new ArgumentException("Invalid saved file intent.");
        if(!double.IsFinite(session.Zoom) || session.Zoom<0.25 || session.Zoom>5 || session.Title.Length>4096 || !Uri.TryCreate(session.Url,UriKind.Absolute,out var uri) || uri.UserInfo!="" || !(uri.Scheme is "http" or "https" or "file" || uri.AbsoluteUri=="about:blank"))throw new ArgumentException("Invalid saved tab metadata.");
        Session=session;ExtensionTabId=extensionTabId;
    }
    internal static (IReadOnlyList<SessionTab> Tabs,int SelectedIndex,bool RequestedTabRejected) Plan(SavedSessionRecord? saved,bool restore,string? requested,bool keepShared=false)
    {
        // An explicit launch URL is additive even when ordinary automatic
        // restoration is disabled: it must not overwrite the saved session.
        var tabs=(restore || requested!=null ? saved?.Tabs : null)?.ToList()??[];
        // Pinned and grouped tabs that sync are on every device. Starting without them would close them there.
        if(!restore && requested==null && keepShared && saved!=null){saved=SyncProfile.SharedOnly(saved,Limit);tabs=saved.Tabs.ToList();}
        if(tabs.Count>Limit)throw new InvalidOperationException("Saved session exceeds the tab limit.");
        var selected=tabs.Count==0?0:Math.Clamp(saved!.SelectedIndex,0,tabs.Count-1);var rejected=false;
        if(requested!=null){if(tabs.Count==Limit)rejected=true;else{selected=tabs.Count;tabs.Add(new(requested,BrowserFileIntentUrl:BrowserFileNavigation.IntentFor(requested,requested)));}}
        if(tabs.Count==0)tabs.Add(new("about:blank"));
        return(tabs,selected,rejected);
    }
}

public sealed partial class MainWindow
{
    private int sessionTabBatchDepth;
    private bool SessionTabBatchActive=>sessionTabBatchDepth!=0;
    private sealed class SessionTabBatch(MainWindow owner,bool preserveSelection,bool saveOnDispose) : IDisposable
    {
        private MainWindow? window=owner;
        private readonly object? selected=preserveSelection?owner.BrowserTabs.SelectedItem:null;
        public void Dispose()
        {
            var current=Interlocked.Exchange(ref window,null);if(current==null)return;
            try{if(selected!=null && current.BrowserTabs.TabItems.Contains(selected))current.BrowserTabs.SelectedItem=selected;}
            finally{if(--current.sessionTabBatchDepth==0){current.SettleTabs();if(saveOnDispose)current.SaveSessionSnapshot();current.PublishExtensionTabState();current.QueueSelectedTabHeaderVisibility();}}
        }
    }
    // UI-thread only. The caller can suppress automatic persistence while a
    // larger profile transaction is prepared. Disposal never activates a tab.
    internal IDisposable BeginSessionTabBatch(bool preserveSelection=true,bool saveOnDispose=true)
    {
        if(!DispatcherQueue.HasThreadAccess)throw new InvalidOperationException("Browser tabs belong to the UI dispatcher.");
        var scope=new SessionTabBatch(this,preserveSelection,saveOnDispose);sessionTabBatchDepth++;return scope;
    }
    internal TabViewItem AppendDeferredSessionTab(SessionTab session)
    {
        if(host==null || closing || windowCloseRequested)throw new InvalidOperationException("The browser is not ready to append tabs.");
        if(TabCount>=DeferredSessionTab.Limit)throw new InvalidOperationException("The session already has 500 tabs.");
        using var batch=BeginSessionTabBatch();
        var id=host.ReserveExtensionTabId();TabViewItem? item=null;
        try{
            var record=new DeferredSessionTab(session,id);item=new TabViewItem {Tag=record};
            RestoreTabShare(item,record);ConfigureDeferredSessionItem(item,record);BrowserTabs.TabItems.Add(item);return item;
        }catch{if(item!=null && BrowserTabs.TabItems.Contains(item))BrowserTabs.TabItems.Remove(item);host.ReleaseReservedExtensionTabId(id);throw;}
    }
    private void ConfigureDeferredSessionItem(TabViewItem item,DeferredSessionTab record){LabelDeferredSessionItem(item,record);ConfigureLogicalTabItem(item);}
    private void LabelDeferredSessionItem(TabViewItem item,DeferredSessionTab record)
    {
        item.Header=record.Session.Title==""?WebKitHost.Fallback(record.Session.Url):record.Session.Title;
        item.IsClosable=!record.Session.Pinned;ShowTabIcon(item,record.Session.Url,record.Session.Pinned);
        ToolTipService.SetToolTip(item,item.Header);Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(item,(string)item.Header);
    }
    private EngineTab MaterializeDeferredSessionTab(TabViewItem item)
    {
        if(item.Tag is not DeferredSessionTab record || host==null || !BrowserTabs.TabItems.Contains(item))throw new InvalidOperationException("The deferred tab is no longer open.");
        var tab=host.CreateDeferredTab(record.ExtensionTabId);
        try{
            tab.DeferredRestoreUrl=record.Session.Url;tab.Pending=record.Session.Url;tab.Draft=record.Session.Url=="about:blank"?"":record.Session.Url;
            tab.BrowserFileIntentUrl=BrowserFileNavigation.IntentFor(record.Session.Url,record.Session.BrowserFileIntentUrl);
            tab.Title=record.Session.Title;tab.Pinned=record.Session.Pinned;tab.Zoom=record.Session.Zoom;
            // Apply before the first navigation; retain the metadata zoom until
            // a real page callback reports an actual change.
            host.SetZoom(tab,record.Session.Zoom);host.SetAudioMuted(tab,record.AudioMuted);
            items.Add(tab,item);item.Tag=tab;ConfigureTabItem(item,tab);item.Header=tab.Title==""?WebKitHost.Fallback(record.Session.Url):tab.Title;
            restoreZoom[tab]=record.Session.Zoom;return tab;
        }catch{
            items.Remove(tab);host.CloseTab(tab);host.RetainReservedExtensionTabId(record.ExtensionTabId);item.Tag=record;ConfigureDeferredSessionItem(item,record);throw;
        }
    }
    private bool RestoreDeferredSessionSelection()
    {
        if(BrowserTabs.SelectedItem is not TabViewItem {Tag:DeferredSessionTab} item)return false;
        if(closing || windowCloseRequested || SessionTabBatchActive || host==null)return true;
        var previous=switchingTab;switchingTab=true;
        try{var tab=MaterializeDeferredSessionTab(item);ApplyTabSelection(tab);}
        catch(Exception error){Log.Write("Deferred session activation: "+error.GetType().Name);StatusText.Text=ExtensionChangesHoldTabs?ExtensionChangesHoldText:"This saved tab could not be loaded. Select it again to retry.";RefreshDiscardedResourcePlaceholder();}
        finally{switchingTab=previous;}
        return true;
    }
    private void ApplySelectedLogicalTab()
    {
        if(closing || windowCloseRequested || SessionTabBatchActive)return;
        AddressBox.IsReadOnly=false;
        RevealSelectedTab();
        try{if(RestoreDeferredSessionSelection() || RestoreDiscardedSelection())return;if(SelectedTab is {} tab)ApplyTabSelection(tab);}
        finally{QueueSelectedTabHeaderVisibility();}
    }
    private bool TryCloseDeferredSessionTab(TabViewItem item)
    {
        if(item.Tag is not DeferredSessionTab record)return false;
        var index=BrowserTabs.TabItems.IndexOf(item);if(index<0)return true;
        var selected=ReferenceEquals(BrowserTabs.SelectedItem,item);var previous=selecting;selecting=true;
        try{BrowserTabs.TabItems.Remove(item);host?.ReleaseReservedExtensionTabId(record.ExtensionTabId);if(selected && TabCount>0)SelectNearTab(index);}
        finally{selecting=previous;}
        NotifyExtensionTabClosed(record.ExtensionTabId);
        if(TabCount==0){RequestWindowClose();return true;}
        if(selected && bulkCloseReturnTab==null)ApplySelectedLogicalTab();
        RefreshDiscardedResourcePlaceholder();SaveSessionSnapshot();UpdateCommandState();return true;
    }
    internal IReadOnlyList<SessionTab> LogicalSessionTabs()=>ResourceAwareSessionTabs();
    // Physical TabView positions include volatile privileged rows. Persist only
    // the selected position in the filtered ordinary sequence, including []/0.
    private int LogicalSessionSelectedIndex()=>ExtensionOwnedTabUiRules.SelectedOrdinaryIndex(BrowserTabs.TabItems.OfType<TabViewItem>().Select(item=>LogicalSessionTab(item)!=null).ToArray(),BrowserTabs.SelectedIndex);
    private SessionTab? LogicalSessionTab(TabViewItem item)=>UnsharedSessionTab(item) is {} session?session with {Shared=SavedShare(item,session.Url)}:null;
    private SessionTab? UnsharedSessionTab(TabViewItem item)=>item.Tag switch {
        DeferredSessionTab deferred=>IsPrivateExtensionResource(deferred.Session.Url)?null:deferred.Session,
        ResourceDiscardedTab discarded=>IsPrivateExtensionResource(discarded.Session.Url)?null:discarded.Session,
        EngineTab {Closed:false,IsExtensionHost:false} tab=>OrdinaryLiveSessionTab(tab),
        _=>null};
    private SessionTab? OrdinaryLiveSessionTab(EngineTab tab)
    {
        var url=WebKitHost.RecoverableUrl(tab);
        return IsPrivateExtensionResource(tab.DeferredRestoreUrl??tab.Committed) || tab.Committed is "" or "about:blank" && IsPrivateExtensionResource(tab.Pending) || IsPrivateExtensionResource(url)?null:new(url,tab.Zoom,tab.Title,tab.Pinned,host?.BrowserFileIntentSnapshot(tab,url));
    }
}
