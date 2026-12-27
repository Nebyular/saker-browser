using SakerBrowser.Extensions;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation.Collections;

namespace SakerBrowser;

public sealed partial class MainWindow : IExtensionTabBrowser
{
    private readonly Dictionary<int,TaskCompletionSource> extensionTabCloses=[];
    private Dictionary<int,ExtensionBrowserTab> publishedExtensionTabs=[];
    private readonly HashSet<int> extensionMovedTabCandidates=[];
    private bool extensionTabServiceDisposed,extensionTabPublishQueued,extensionTabItemsHooked;
    internal Action<string,object?[]>? ExtensionTabEvent;

    private void RequireExtensionTabThread()
    {
        if(!DispatcherQueue.HasThreadAccess)throw new InvalidOperationException("Browser tabs belong to the UI dispatcher.");
        ObjectDisposedException.ThrowIf(extensionTabServiceDisposed,this);
    }
    private void RequireExtensionTabMutation(bool foreground=false)
    {
        RequireExtensionTabThread();host?.RequireExtensionCreationWork();
        if(closing || windowCloseRequested || host==null || restoringProfile || SessionTabBatchActive || switchingTab)throw new InvalidOperationException("The browser is not ready to change tabs.");
        if(appDialogActive || FileExchangeOverlayActive || foreground && activeScriptRequest!=null)throw new InvalidOperationException("A browser dialog is awaiting a decision.");
    }
    private static int ExtensionItemId(TabViewItem item)=>item.Tag switch {
        EngineTab {Closed:false,IsExtensionHost:false} tab=>tab.ExtensionTabId,
        ResourceDiscardedTab record=>record.Snapshot.ExtensionTabId,
        DeferredSessionTab record=>record.ExtensionTabId,
        _=>-1};
    private TabViewItem ExtensionItem(int id)
    {
        if(id<=0)throw new ArgumentOutOfRangeException(nameof(id));
        return BrowserTabs.TabItems.OfType<TabViewItem>().SingleOrDefault(item=>ExtensionItemId(item)==id)??throw new KeyNotFoundException("The browser tab is no longer open.");
    }
    private ExtensionBrowserTab ExtensionSnapshot(TabViewItem item,int index)
    {
        var active=ReferenceEquals(BrowserTabs.SelectedItem,item);
        if(item.Tag is DeferredSessionTab deferred)return new(deferred.ExtensionTabId,1,index,active,deferred.Session.Pinned,deferred.AudioMuted,false,true,"complete",deferred.Session.Url,deferred.Session.Title,null);
        if(item.Tag is ResourceDiscardedTab record) {
            var snapshot=record.Snapshot;
            return new(snapshot.ExtensionTabId,1,index,active,record.Session.Pinned,snapshot.AudioMuted,false,true,"complete",record.Session.Url,record.Session.Title,snapshot.ExtensionOpenerTabId);
        }
        if(item.Tag is not EngineTab {Closed:false,IsExtensionHost:false} tab || tab.ExtensionTabId<=0)throw new InvalidOperationException("This is not a user browser tab.");
        // Before anything loads in a window that a page opened, that page controls
        // its content. Never report it as the site it is only on its way to.
        var url=tab.DeferredRestoreUrl??(tab.Committed!=""?tab.Committed:tab.Pending!="" && !tab.OpenedByPage?tab.Pending:"about:blank");
        return new(tab.ExtensionTabId,1,index,active,tab.Pinned,tab.AudioMuted,host?.IsAudioPlaying(tab)==true,false,tab.Loading?"loading":"complete",url,tab.Title,tab.ExtensionOpenerTabId);
    }
    IReadOnlyList<ExtensionBrowserTab> IExtensionTabBrowser.GetTabs()=>GetExtensionTabSnapshots();
    private IReadOnlyList<ExtensionBrowserTab> GetExtensionTabSnapshots()
    {
        RequireExtensionTabThread();
        return TabRows().Select((item,index)=>(item,index)).Where(value=>ExtensionItemId(value.item)>0).Select(value=>ExtensionSnapshot(value.item,value.index)).ToArray();
    }
    private ExtensionBrowserTab ExtensionSnapshot(int id)
    {
        var item=ExtensionItem(id);return ExtensionSnapshot(item,TabIndexOf(item));
    }
    private static void ValidateExtensionTabUrl(string url)
    {
        // The coordinator separately checks extension-specific capabilities.
        // The UI also refuses executable/external schemes and URL credentials.
        if(!NavigableUrl(url) || url.Any(char.IsControl))throw new ArgumentException("This browser cannot navigate to that URL.");
    }
    Task<ExtensionBrowserTab> IExtensionTabBrowser.CreateAsync(ExtensionTabCreate properties)
    {
        RequireExtensionTabMutation(properties.Active);ValidateExtensionTabUrl(properties.Url);
        if(TabCount>=DeferredSessionTab.Limit)throw new InvalidOperationException("The session already has 500 tabs.");
        if(properties.Index is <0 || properties.Index>TabCount)throw new ArgumentOutOfRangeException(nameof(properties.Index));
        if(properties.OpenerTabId is {} opener)ExtensionItem(opener);
        var previous=BrowserTabs.SelectedItem;var active=properties.Active || previous==null;
        var tab=host!.CreateDeferredTab();TabViewItem? item=null;
        var previousSwitch=switchingTab;var previousSelecting=selecting;
        switchingTab=true;selecting=true;
        try {
            tab.Pinned=properties.Pinned;tab.ExtensionOpenerTabId=properties.OpenerTabId;
            item=new TabViewItem {Tag=tab,Header=WebKitHost.Fallback(properties.Url),IsClosable=!tab.Pinned};ConfigureTabItem(item,tab);
            items.Add(tab,item);BrowserTabs.TabItems.Insert(properties.Index is {} index?StripIndex(index):BrowserTabs.TabItems.Count,item);
            if(active){selectionGeneration++;addressOwner=null;BrowserTabs.SelectedItem=item;host.Select(tab);}
            host.Navigate(tab,properties.Url);
            if(!active && previous!=null)BrowserTabs.SelectedItem=previous;
        }catch {
            if(item!=null){BrowserTabs.TabItems.Remove(item);items.Remove(tab);}host.CloseTab(tab);
            if(previous!=null && BrowserTabs.TabItems.Contains(previous)) {
                BrowserTabs.SelectedItem=previous;
                if(previous is TabViewItem {Tag:EngineTab {Closed:false} retained}){host.Select(retained);RefreshChrome(retained);}
                else RefreshDiscardedResourcePlaceholder();
            }
            throw;
        }finally{switchingTab=previousSwitch;selecting=previousSelecting;}
        if(active){ApplyTabSelection(tab);if(properties.Url=="about:blank")FocusAddress();}else RefreshDiscardedResourcePlaceholder();
        SettleTabs();SaveSessionSnapshot();PublishExtensionTabState();
        return Task.FromResult(ExtensionSnapshot(tab.ExtensionTabId));
    }
    // Mutating an inactive discarded tab restores its genuine native history
    // in a background view. Only explicit activation changes the selected item.
    private EngineTab RestoreExtensionTab(TabViewItem item)
    {
        if(item.Tag is EngineTab {Closed:false} existing)return existing;
        if(item.Tag is DeferredSessionTab)return MaterializeDeferredSessionTab(item);
        if(item.Tag is not ResourceDiscardedTab record || host==null)throw new InvalidOperationException("This browser tab cannot be restored.");
        var tab=host.CreateRestoredTab(record.Snapshot,preserveTabId:true,select:false);
        tab.Pinned=record.Session.Pinned;item.Tag=tab;item.Header=tab.Title;
        ConfigureTabItem(item,tab);items.Add(tab,item);discardedResourceTabs.Remove(record);record.Dispose();
        if(ReferenceEquals(BrowserTabs.SelectedItem,item))ApplyTabSelection(tab);
        else RefreshDiscardedResourcePlaceholder();
        return tab;
    }
    Task<ExtensionBrowserTab> IExtensionTabBrowser.UpdateAsync(int id,ExtensionTabUpdate properties)
    {
        RequireExtensionTabMutation(properties.Active==true);
        if(properties.Url!=null)ValidateExtensionTabUrl(properties.Url);
        var item=ExtensionItem(id);
        if(item.Tag is EngineTab {CloseNegotiationPending:true} or EngineTab {ResourceDiscardPending:true})throw new InvalidOperationException("A close or discard decision is pending for this tab.");
        if(item.Tag is DeferredSessionTab deferred && properties.Url==null && properties.Active!=true){
            if(properties.Pinned is {} pinned){deferred.Session=deferred.Session with {Pinned=pinned};item.IsClosable=!pinned;RefreshTabIcons();}
            if(properties.Muted is {} muted)deferred.AudioMuted=muted;
        }else if(item.Tag is ResourceDiscardedTab discarded && properties.Url==null && properties.Active!=true) {
            if(properties.Pinned is {} pinned){discarded.Session=discarded.Session with {Pinned=pinned};item.IsClosable=!pinned;RefreshTabIcons();}
            // There is no live audio source while discarded. Retain the desired
            // flag and apply it before native navigation when the tab restores.
            if(properties.Muted is {} muted)discarded.Snapshot.AudioMuted=muted;
        }else {
            var tab=RestoreExtensionTab(item);
            if(properties.Pinned is {} pinned){tab.Pinned=pinned;ConfigureTabItem(item,tab);}
            if(properties.Muted is {} muted)host!.SetAudioMuted(tab,muted);
            if(properties.Url!=null){tab.DeferredRestoreUrl=null;restoreZoom.Remove(tab);host!.Navigate(tab,properties.Url);}
            if(properties.Active==true){BrowserTabs.SelectedItem=item;ApplyTabSelection(tab);}
            else if(SelectedTab==tab)RefreshChrome(tab);
        }
        SettleTabs();SaveSessionSnapshot();PublishExtensionTabState();return Task.FromResult(ExtensionSnapshot(id));
    }
    Task IExtensionTabBrowser.RemoveAsync(int id)
    {
        RequireExtensionTabMutation();var item=ExtensionItem(id);
        if(extensionTabCloses.TryGetValue(id,out var prior))return prior.Task;
        if(extensionTabCloses.Count+ownedExtensionTabCloses.Count>=128)throw new InvalidOperationException("Too many tab-close decisions are awaiting completion.");
        if(item.Tag is EngineTab {ResourceDiscardPending:true})throw new InvalidOperationException("A discard decision is pending for this tab.");
        var completion=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);extensionTabCloses[id]=completion;
        try {
            if(item.Tag is ResourceDiscardedTab or DeferredSessionTab) {
                if(!TryCloseDeferredSessionTab(item))TryCloseDiscardedTab(item);
                if(!BrowserTabs.TabItems.Contains(item))NotifyExtensionTabClosed(id);
            }else if(item.Tag is EngineTab tab)RequestCloseTab(tab);
            else throw new InvalidOperationException("This browser tab cannot be closed.");
        }catch(Exception error){extensionTabCloses.Remove(id);completion.TrySetException(error);}
        return completion.Task;
    }
    Task IExtensionTabBrowser.ReloadAsync(int id,bool bypassCache)
    {
        RequireExtensionTabMutation();var item=ExtensionItem(id);
        var wasDiscarded=item.Tag is ResourceDiscardedTab;var tab=RestoreExtensionTab(item);
        if(tab.CloseNegotiationPending || tab.ResourceDiscardPending)throw new InvalidOperationException("A close or discard decision is pending for this tab.");
        if(wasDiscarded && !bypassCache){PublishExtensionTabState();return Task.CompletedTask;}
        if(tab.DeferredRestoreUrl!=null){EnsureRestoredTabLoaded(tab);if(bypassCache)host!.Reload(tab,true);}else host!.Reload(tab,bypassCache);
        PublishExtensionTabState();return Task.CompletedTask;
    }
    Task<IReadOnlyList<ExtensionBrowserTab>> IExtensionTabBrowser.MoveAsync(IReadOnlyList<int> ids,int index)
    {
        RequireExtensionTabMutation();if(index< -1)throw new ArgumentOutOfRangeException(nameof(index));
        if(ids.Count!=ids.Distinct().Count())throw new ArgumentException("A tab can appear only once in a move request.");
        var moving=ids.Select(ExtensionItem).ToArray();var selected=BrowserTabs.SelectedItem;
        var wasSelecting=selecting;var wasSwitching=switchingTab;selecting=true;switchingTab=true;
        try {
            foreach(var item in moving)BrowserTabs.TabItems.Remove(item);
            var position=index==-1?BrowserTabs.TabItems.Count:StripIndex(index);
            // The first tab of a group stays behind its own header.
            if(moving.Length!=0 && position<BrowserTabs.TabItems.Count && BrowserTabs.TabItems[position] is TabViewItem {Tag:TabGroupHeader header} && header.Id==GroupOf(moving[0]))position++;
            foreach(var item in moving){BrowserTabs.TabItems.Insert(position++,item);extensionMovedTabCandidates.Add(ExtensionItemId(item));}
            if(selected!=null && BrowserTabs.TabItems.Contains(selected))BrowserTabs.SelectedItem=selected;
        }finally{selecting=wasSelecting;switchingTab=wasSwitching;}
        foreach(var item in moving)SettleMovedTab(item);
        SaveSessionSnapshot();PublishExtensionTabState();
        return Task.FromResult<IReadOnlyList<ExtensionBrowserTab>>(ids.Select(ExtensionSnapshot).ToArray());
    }
    private void NotifyExtensionTabClosed(int id)
    {
        if(ownedExtensionTabCloses.Remove(id,out var ownedCompletion))ownedCompletion.TrySetResult(true);
        if(extensionTabCloses.Remove(id,out var completion))completion.TrySetResult();PublishExtensionTabState();
    }
    private void NotifyExtensionTabCloseCancelled(int id)
    {
        if(ownedExtensionTabCloses.Remove(id,out var ownedCompletion))ownedCompletion.TrySetResult(false);
        if(extensionTabCloses.Remove(id,out var completion))completion.TrySetException(new OperationCanceledException("The website or user kept this tab open."));
    }
    private void DisposeExtensionTabService()
    {
        extensionTabServiceDisposed=true;DisposeDeferredExtensionTabCreations();ExtensionTabEvent=null;
        foreach(var completion in ownedExtensionTabCloses.Values)completion.TrySetCanceled();ownedExtensionTabCloses.Clear();
        foreach(var completion in extensionTabCloses.Values)completion.TrySetCanceled();extensionTabCloses.Clear();publishedExtensionTabs.Clear();extensionMovedTabCandidates.Clear();
    }
    private void PublishExtensionTabState()
    {
        if(!DispatcherQueue.HasThreadAccess){DispatcherQueue.TryEnqueue(PublishExtensionTabState);return;}
        // Owned snapshots/events are scoped by the runtime's exact registry;
        // they never enter this ordinary service or global event publisher.
        host?.PublishOwnedExtensionTabState();
        if(extensionTabServiceDisposed || SessionTabBatchActive || closing)return;
        if(!extensionTabItemsHooked) {
            extensionTabItemsHooked=true;
            BrowserTabs.TabItemsChanged+=(_,args)=>{
                if(args.CollectionChange==CollectionChange.ItemInserted && args.Index<BrowserTabs.TabItems.Count && BrowserTabs.TabItems[(int)args.Index] is TabViewItem item) {
                    var id=ExtensionItemId(item);if(publishedExtensionTabs.ContainsKey(id))extensionMovedTabCandidates.Add(id);
                }
                PublishExtensionTabState();
            };
        }
        if(extensionTabPublishQueued)return;extensionTabPublishQueued=true;
        DispatcherQueue.TryEnqueue(()=>{
            extensionTabPublishQueued=false;if(extensionTabServiceDisposed || SessionTabBatchActive || closing || host==null)return;
            try {PublishExtensionTabStateNow();}catch(Exception error){Log.Write("Extension tab snapshot: "+error.GetType().Name);}
        });
    }
    private void EmitExtensionTabEvent(string name,params object?[] arguments)
    {try{ExtensionTabEvent?.Invoke(name,arguments);}catch(Exception error){Log.Write("Extension tab event: "+error.GetType().Name);}}
    private void PublishExtensionTabStateNow()
    {
        RefreshExtensionToolbar();
        var next=GetExtensionTabSnapshots().ToDictionary(tab=>tab.Id);var previous=publishedExtensionTabs;publishedExtensionTabs=next;
        foreach(var tab in previous.Values.Where(tab=>!next.ContainsKey(tab.Id)))EmitExtensionTabEvent("onRemoved",tab.Id,new {windowId=1,isWindowClosing=windowCloseRequested});
        foreach(var tab in next.Values.OrderBy(tab=>tab.Index)) {
            if(!previous.TryGetValue(tab.Id,out var old)){EmitExtensionTabEvent("onCreated",tab);continue;}
            var changes=new Dictionary<string,object?>();
            if(old.Status!=tab.Status)changes["status"]=tab.Status;if(old.Url!=tab.Url)changes["url"]=tab.Url;if(old.Title!=tab.Title)changes["title"]=tab.Title;
            if(old.Pinned!=tab.Pinned)changes["pinned"]=tab.Pinned;if(old.Muted!=tab.Muted)changes["mutedInfo"]=new {muted=tab.Muted};
            if(old.Audible!=tab.Audible)changes["audible"]=tab.Audible;if(old.Discarded!=tab.Discarded)changes["discarded"]=tab.Discarded;
            if(old.OpenerTabId!=tab.OpenerTabId)changes["openerTabId"]=tab.OpenerTabId;
            if(changes.Count>0)EmitExtensionTabEvent("onUpdated",tab.Id,changes,tab);
            // Collection insertion identifies the actual reinserted tab. Index
            // shifts caused only by a neighbor's creation/removal are not moves.
            if(old.Index!=tab.Index && extensionMovedTabCandidates.Contains(tab.Id))EmitExtensionTabEvent("onMoved",tab.Id,new {windowId=1,fromIndex=old.Index,toIndex=tab.Index});
        }
        extensionMovedTabCandidates.Clear();
        var active=next.Values.FirstOrDefault(tab=>tab.Active);var former=previous.Values.FirstOrDefault(tab=>tab.Active);
        if(active!=null && active.Id!=former?.Id) {
            var info=new Dictionary<string,object?>{{"tabId",active.Id},{"windowId",1}};if(former!=null)info["previousTabId"]=former.Id;
            EmitExtensionTabEvent("onActivated",info);
        }
    }
}
