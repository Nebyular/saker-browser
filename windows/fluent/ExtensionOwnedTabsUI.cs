using SakerBrowser.Extensions;
using Microsoft.UI.Xaml.Controls;

namespace SakerBrowser;

// The row owns presentation and close completion; the coordinator owns API
// authority. A close callback may reenter cleanup, so retire before invoking
// external code and never restore it after a callback throws.
internal sealed class ExtensionOwnedTabLifetime(Action retiring)
{
    private Action? retirement=retiring;
    internal void Retire()=>Interlocked.Exchange(ref retirement,null)?.Invoke();
}

internal static class ExtensionOwnedTabUiRules
{
    internal static string Name(string value)
    {
        var clean=new string(value.Where(character=>!char.IsControl(character)).Take(128).ToArray()).Trim();
        return clean.Length==0?"Extension":clean;
    }
    internal static string ResourcePath(string url,string prefix)
    {
        // No origin, capability prefix, query or fragment is presented as a
        // website address. Authority is supplied by registration, not this text.
        if(prefix.Length==0 || !url.StartsWith(prefix,StringComparison.Ordinal))return "Extension page";
        var resource=url[prefix.Length..];var suffix=resource.IndexOfAny(['?','#']);
        if(suffix>=0)resource=resource[..suffix];
        resource=new string(resource.Where(character=>!char.IsControl(character)).Take(256).ToArray());
        return resource.Length==0?"Extension page":resource;
    }
    internal static int SelectedOrdinaryIndex(IReadOnlyList<bool> ordinary,int selected)
    {
        var count=ordinary.Count(value=>value);if(count==0)return 0;
        var preceding=ordinary.Take(Math.Clamp(selected,0,ordinary.Count)).Count(value=>value);
        return Math.Min(preceding,count-1);
    }
}

public sealed partial class MainWindow : IExtensionOwnedTabBrowser
{
    private sealed record OwnedExtensionTab(EngineTab Tab,TabViewItem Item,ExtensionOwnedTabCreate Properties,ExtensionOwnedTabLifetime Lifetime)
    {
        internal string Label=>ExtensionOwnedTabUiRules.Name(Properties.Name)+" — "+ExtensionOwnedTabUiRules.ResourcePath(Properties.Url,Properties.Prefix);
    }
    private readonly Dictionary<int,OwnedExtensionTab> ownedExtensionTabs=[];
    private readonly Dictionary<int,TaskCompletionSource<bool>> ownedExtensionTabCloses=[];
    private static bool IsOwnedBrowserTab(EngineTab tab)=>tab.IsExtensionHost && tab.ExtensionPurpose==ExtensionPagePurpose.BrowserTab;
    // Native links/redirects can bypass address submission. The coordinator's
    // cached resource registry also guards ordinary persistence in that case.
    private bool IsPrivateExtensionResource(string url)=>host?.IsExtensionResourceUrl(url)==true;
    private OwnedExtensionTab OwnedExtensionTabItem(int id)
    {
        RequireExtensionTabThread();
        if(!ownedExtensionTabs.TryGetValue(id,out var owned) || owned.Tab.Closed || !items.TryGetValue(owned.Tab,out var item) || !ReferenceEquals(item,owned.Item) || !BrowserTabs.TabItems.Contains(item))throw new KeyNotFoundException("The extension tab is no longer open.");
        return owned;
    }
    private string OwnedExtensionTabLabel(EngineTab tab)=>ownedExtensionTabs.TryGetValue(tab.ExtensionTabId,out var owned) && ReferenceEquals(owned.Tab,tab)?owned.Label:"Extension page";
    private ExtensionBrowserTab OwnedExtensionTabSnapshot(OwnedExtensionTab owned)
    {
        var tab=owned.Tab;var url=tab.Committed!=""?tab.Committed:tab.Pending!=""?tab.Pending:owned.Properties.Url;
        return new(tab.ExtensionTabId,1,BrowserTabs.TabItems.IndexOf(owned.Item),ReferenceEquals(BrowserTabs.SelectedItem,owned.Item),false,tab.AudioMuted,host?.IsAudioPlaying(tab)==true,false,tab.Loading?"loading":"complete",url,tab.Title,null);
    }
    ExtensionBrowserTab IExtensionOwnedTabBrowser.CreateOwnedTab(ExtensionOwnedTabCreate properties,Action<bool> retiring)
    {
        ArgumentNullException.ThrowIfNull(retiring);
        var lifetime=new ExtensionOwnedTabLifetime(()=>retiring(windowCloseRequested || closing));
        EngineTab? tab=null;OwnedExtensionTab? owned=null;object? previous=null;var active=false;
        var previousSwitch=switchingTab;var previousSelecting=selecting;
        try {
            // Runtime already owns a tracked reservation. Every refusal, even
            // before touching XAML or creating a view, must acknowledge its
            // retirement so there is no unobservable inert quota entry.
            RequireExtensionTabMutation(properties.Active);
            if(properties.TabId<=0 || ownedExtensionTabs.ContainsKey(properties.TabId) || BrowserTabs.TabItems.Count>=DeferredSessionTab.Limit)throw new InvalidOperationException("The browser cannot create this extension tab.");
            previous=BrowserTabs.SelectedItem;active=properties.Active || previous==null;
            switchingTab=true;selecting=true;
            // Runtime has already reserved the logical ID and registered its
            // exact owner/epoch. The factory creates role1/private-store before
            // WKView, then invokes this hook before RegisterPage/Navigate.
            tab=host!.CreateExtensionPage(properties.OwnerId,properties.Url,properties.Prefix,properties.Epoch,"options",logicalTabId:properties.TabId,windowId:1,purpose:ExtensionPagePurpose.BrowserTab,configureBeforeNavigate:created=>{
                tab=created;created.ExtensionSurfaceRetiring=lifetime.Retire;
                created.ExtensionSurfaceDialog=request=>DispatcherQueue.TryEnqueue(()=>QueueScriptDialog(request));
                created.ExtensionSurfaceClose=()=>{if(!closing)CommitCloseTab(created);};
                created.ExtensionSurfaceCloseCancelled=()=>CancelCloseTab(created);
                created.ExtensionSurfaceRequestsCancelled=()=>CancelOwnedTabDialogPresentation(created);
                var item=new TabViewItem {Tag=created,IsClosable=true};
                owned=new(created,item,properties,lifetime);item.Header=owned.Label;
                ownedExtensionTabs.Add(properties.TabId,owned);items.Add(created,item);ConfigureTabItem(item,created);
                ToolTipService.SetToolTip(item,owned.Label);Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(item,owned.Label);
                BrowserTabs.TabItems.Add(item);if(active){selectionGeneration++;addressOwner=null;BrowserTabs.SelectedItem=item;}
            });
            if(owned==null || tab.Closed || !ownedExtensionTabs.TryGetValue(properties.TabId,out var registered) || !ReferenceEquals(registered,owned) || !BrowserTabs.TabItems.Contains(owned.Item))throw new InvalidOperationException("The extension tab closed during creation.");
            if(active)host.Select(tab);else if(previous!=null && BrowserTabs.TabItems.Contains(previous))BrowserTabs.SelectedItem=previous;
        }catch {
            // Remove only this transaction's exact row. The host's retirement
            // hook precedes native unregister. Even a pre-view failure must
            // acknowledge retirement so the coordinator can release its inert
            // tracked entry/quota without guessing whether a surface exists.
            if(owned!=null && ownedExtensionTabs.TryGetValue(properties.TabId,out var registered) && ReferenceEquals(registered,owned)){
                ownedExtensionTabs.Remove(properties.TabId);BrowserTabs.TabItems.Remove(owned.Item);items.Remove(owned.Tab);
            }
            try{lifetime.Retire();}catch(Exception error){Log.Write("Extension tab rollback retirement: "+error.GetType().Name);}
            if(tab is {Closed:false})host?.CloseExtensionPage(tab);
            if(previous!=null && BrowserTabs.TabItems.Contains(previous)){
                BrowserTabs.SelectedItem=previous;
                if(previous is TabViewItem {Tag:EngineTab {Closed:false} retained}){host?.Select(retained);RefreshChrome(retained);}
                else RefreshDiscardedResourcePlaceholder();
            }
            throw;
        }finally{switchingTab=previousSwitch;selecting=previousSelecting;}
        if(active)ApplyTabSelection(tab!);else RefreshDiscardedResourcePlaceholder();
        SaveSessionSnapshot();PublishExtensionTabState();return OwnedExtensionTabSnapshot(owned!);
    }
    ExtensionBrowserTab IExtensionOwnedTabBrowser.GetOwnedTab(int id)=>OwnedExtensionTabSnapshot(OwnedExtensionTabItem(id));
    ExtensionBrowserTab IExtensionOwnedTabBrowser.ActivateOwnedTab(int id)
    {
        RequireExtensionTabMutation(true);var owned=OwnedExtensionTabItem(id);
        if(owned.Tab.CloseNegotiationPending)throw new InvalidOperationException("An extension tab close decision is pending.");
        BrowserTabs.SelectedItem=owned.Item;ApplyTabSelection(owned.Tab);return OwnedExtensionTabSnapshot(owned);
    }
    Task<bool> IExtensionOwnedTabBrowser.CloseOwnedTabAsync(int id)
    {
        RequireExtensionTabMutation();var owned=OwnedExtensionTabItem(id);
        if(ownedExtensionTabCloses.TryGetValue(id,out var prior))return prior.Task;
        if(ownedExtensionTabCloses.Count+extensionTabCloses.Count>=128)throw new InvalidOperationException("Too many tab-close decisions are awaiting completion.");
        var completion=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);ownedExtensionTabCloses.Add(id,completion);
        try{RequestCloseTab(owned.Tab);}catch(Exception error){ownedExtensionTabCloses.Remove(id);completion.TrySetException(error);}
        return completion.Task;
    }
    void IExtensionOwnedTabBrowser.ForceCloseOwnedTab(int id)
    {
        // Revocation/renderer failure/disposal must run even while creation work
        // is Retiring or the ordinary tab service has already been disposed.
        if(!DispatcherQueue.HasThreadAccess)throw new InvalidOperationException("Browser tabs belong to the UI dispatcher.");
        if(ownedExtensionTabs.TryGetValue(id,out var owned))CommitOwnedExtensionTabClose(owned);
    }
    private void CancelOwnedTabDialogPresentation(EngineTab tab)
    {
        if(activeScriptRequest is { } active && ReferenceEquals(active.Tab,tab))activeScriptDialog?.Hide();
        foreach(var request in dialogQueue.Where(value=>ReferenceEquals(value.Tab,tab) && value.IsCompleted).ToArray())dialogQueue.Remove(request);
    }
    private bool TryCommitOwnedExtensionTabClose(EngineTab tab)
    {
        if(!IsOwnedBrowserTab(tab))return false;
        if(ownedExtensionTabs.TryGetValue(tab.ExtensionTabId,out var owned) && ReferenceEquals(owned.Tab,tab))CommitOwnedExtensionTabClose(owned);
        return true;
    }
    private void CommitOwnedExtensionTabClose(OwnedExtensionTab owned)
    {
        var tab=owned.Tab;var id=tab.ExtensionTabId;
        if(!ownedExtensionTabs.TryGetValue(id,out var registered) || !ReferenceEquals(registered,owned))return;
        ownedExtensionTabs.Remove(id);pendingCloses.Remove(tab);
        var index=BrowserTabs.TabItems.IndexOf(owned.Item);var selected=ReferenceEquals(BrowserTabs.SelectedItem,owned.Item);
        // Clear UI ownership before delegates/native listener completion can
        // reenter us. Retirement is independent of the normal creation lease.
        try{owned.Lifetime.Retire();}catch(Exception error){Log.Write("Extension tab retirement: "+error.GetType().Name);}
        CancelOwnedTabDialogPresentation(tab);
        var previousSelecting=selecting;selecting=true;
        try{
            BrowserTabs.TabItems.Remove(owned.Item);items.Remove(tab);host?.CloseExtensionPage(tab);
            if(selected && BrowserTabs.TabItems.Count>0)BrowserTabs.SelectedIndex=Math.Clamp(index,0,BrowserTabs.TabItems.Count-1);
        }finally{selecting=previousSelecting;}
        NotifyExtensionTabClosed(id);SaveSessionSnapshot();
        if(closing)return;
        if(BrowserTabs.TabItems.Count==0){windowCloseRequested=true;DispatcherQueue.TryEnqueue(ContinueWindowClose);return;}
        if(!windowCloseRequested && bulkCloseReturnTab==null){if(selected)ApplySelectedLogicalTab();else if(SelectedTab is {} remaining)RefreshChrome(remaining);}
        if(windowCloseRequested)DispatcherQueue.TryEnqueue(ContinueWindowClose);
        else if(bulkCloseReturnTab!=null)DispatcherQueue.TryEnqueue(ContinueBulkClose);
    }
}
