using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace SakerBrowser;

internal sealed class ResourceDiscardedTab(ClosedTabSnapshot snapshot,SessionTab session) : IDisposable
{
    internal ClosedTabSnapshot Snapshot {get;}=snapshot;
    internal SessionTab Session {get;set;}=session;
    public void Dispose()=>Snapshot.Dispose();
}

public sealed partial class MainWindow
{
    private readonly HashSet<ResourceDiscardedTab> discardedResourceTabs=[];
    private StackPanel? discardedResourcePanel;
    private Button? discardedResourceRestoreButton;
    private bool discardAssessmentRunning;
    internal bool ResourceDiscardPlaceholderVisible {get;private set;}

    private async void DiscardSelectedTab() {
        if(closing || host==null || SelectedTab is not {} tab || discardAssessmentRunning || windowCloseRequested)return;
        discardAssessmentRunning=true;
        try {
            var generation=tab.DocumentGeneration;
            var dialog=new ContentDialog {Title="Discard this tab?",Content=new TextBlock {Text="This releases the live page. Selecting the tab again reloads it from its saved navigation history. In-page state and unsaved work are not backed up.",TextWrapping=TextWrapping.Wrap,MaxWidth=480},PrimaryButtonText="Check and discard",CloseButtonText="Cancel",DefaultButton=ContentDialogButton.Close};
            if(await ShowAppDialogAsync(dialog)!=ContentDialogResult.Primary || closing || tab.Closed || SelectedTab!=tab || host==null || generation!=tab.DocumentGeneration)return;
            var assessment=await host.CheckManualDiscardAsync(tab);
            if(closing || tab.Closed || SelectedTab!=tab || host==null)return;
            if(!assessment.Allowed){StatusText.Text=assessment.Reason;return;}
            var immediate=host.TryBeginResourceDiscard(tab,out var reason);
            if(reason!=""){StatusText.Text=reason;return;}
            if(immediate)CommitResourceDiscard(tab);
            // Otherwise the existing native beforeunload coordinator decides;
            // its accepted/cancelled signal is routed by the parent window.
        }catch(Exception error){tab.ResourceDiscardPending=false;Log.Write("Manual tab discard: "+error.GetType().Name);if(!closing)StatusText.Text="This tab could not be discarded. It remains open.";}
        finally{discardAssessmentRunning=false;}
    }
    private bool HandleResourceCloseAccepted(EngineTab tab) {
        if(!tab.ResourceDiscardPending)return false;
        CommitResourceDiscard(tab);return true;
    }
    private bool HandleResourceCloseCancelled(EngineTab tab) {
        if(!tab.ResourceDiscardPending)return false;
        tab.ResourceDiscardPending=false;tab.CloseWhenAsleep=false;var automatic=tab.AutomaticSleepPending;tab.AutomaticSleepPending=false;tab.LastUsedTick=Environment.TickCount64;
        if(!closing){if(!automatic)StatusText.Text="Discard cancelled; the live page was retained.";if(windowCloseRequested)DispatcherQueue.TryEnqueue(ContinueWindowClose);}
        CancelExtensionRecycle("A page asked to stay. Extension changes apply after a restart.",false);return true;
    }
    private void CommitResourceDiscard(EngineTab tab) {
        if(closing || host==null || tab.Closed || !items.TryGetValue(tab,out var item))return;
        try {
            var currentUrl=WebKitHost.RecoverableUrl(tab);
            var session=new SessionTab(currentUrl,tab.Zoom,tab.Title,tab.Pinned,host.BrowserFileIntentSnapshot(tab,currentUrl));
            var record=new ResourceDiscardedTab(host.CaptureAndDiscard(tab),session);discardedResourceTabs.Add(record);
            items.Remove(tab);recordedVisits.Remove(tab);restoreZoom.Remove(tab);item.Tag=record;item.Header=session.Title+(tab.AutomaticSleepPending?" — asleep":" — discarded");
            var flyout=new MenuFlyout {ShouldConstrainToRootBounds=false};var restore=new MenuFlyoutItem {Text="Restore tab"};
            // Restoring replaces ContextFlyout; closing removes its anchor.
            // Defer both until dismissal and keep the captured record identity.
            bool StillOwned()=>!windowCloseRequested && host!=null && ReferenceEquals(item.Tag,record)
                && discardedResourceTabs.Contains(record) && BrowserTabs.TabItems.Contains(item);
            restore.Click+=(_,_)=>MenuAction(()=>{if(StillOwned()){BrowserTabs.SelectedItem=item;RestoreDiscardedSelection();}});flyout.Items.Add(restore);
            var close=new MenuFlyoutItem {Text="Close tab"};close.Click+=(_,_)=>MenuAction(()=>{if(StillOwned())TryCloseDiscardedTab(item);});flyout.Items.Add(close);item.ContextFlyout=flyout;
            flyout.Opening+=(_,_)=>{
                // The window's groups may have changed since the tab went to sleep.
                while(flyout.Items.Count>2)flyout.Items.RemoveAt(2);
                foreach(var entry in TabGroupMenuItems(item,action=>MenuAction(()=>{if(StillOwned())action();})))flyout.Items.Add(entry);
                TrackChromeFlyout(flyout,true);
            };
            flyout.Closed+=(_,_)=>TrackChromeFlyout(flyout,false);
            host.UpdateVisibility();RefreshDiscardedResourcePlaceholder();SaveSessionSnapshot();UpdateCommandState();
            PublishExtensionTabState();
            if(!windowCloseRequested && !tab.AutomaticSleepPending)discardedResourceRestoreButton?.Focus(FocusState.Programmatic);
            Log.Write("Native view discarded tab="+tab.Id+"; session snapshot retained");
            if(windowCloseRequested)DispatcherQueue.TryEnqueue(ContinueWindowClose);
            ExtensionRecycleTabDiscarded();
            SharedTabSlept(tab,item);
        }catch(Exception error){tab.ResourceDiscardPending=false;Log.Write("Discard snapshot: "+error.GetType().Name);StatusText.Text="The tab could not be discarded.";CancelExtensionRecycle("Restarting to apply extension changes.",true);}
    }
    private bool RestoreDiscardedSelection() {
        if(BrowserTabs.SelectedItem is not TabViewItem {Tag:ResourceDiscardedTab record} item)return false;
        if(closing || windowCloseRequested || SessionTabBatchActive || host==null)return true;
        switchingTab=true;selectionGeneration++;addressOwner=null;
        try {
            var tab=host.CreateRestoredTab(record.Snapshot,preserveTabId:true);tab.Pinned=record.Session.Pinned;
            item.Tag=tab;item.Header=tab.Title;ConfigureTabItem(item,tab);items.Add(tab,item);
            discardedResourceTabs.Remove(record);record.Dispose();RefreshDiscardedResourcePlaceholder();
        }catch(Exception error){Log.Write("Restore discarded tab: "+error.GetType().Name);StatusText.Text=ExtensionChangesHoldTabs?ExtensionChangesHoldText:"This tab could not be restored. Its saved state remains available.";}
        finally{switchingTab=false;}
        if(SelectedTab is {} restored)ApplyTabSelection(restored);
        PublishExtensionTabState();
        return true;
    }
    // `remember`: another device closed it, so the user can get it back here.
    private bool TryCloseDiscardedTab(TabViewItem item,bool remember=false) {
        if(item.Tag is not ResourceDiscardedTab record)return false;
        var index=BrowserTabs.TabItems.IndexOf(item);var selected=ReferenceEquals(BrowserTabs.SelectedItem,item);
        if(remember)RememberClosedTab(record.Snapshot,item);
        selecting=true;
        try{BrowserTabs.TabItems.Remove(item);discardedResourceTabs.Remove(record);if(!remember)record.Dispose();}finally{selecting=false;}
        NotifyExtensionTabClosed(record.Snapshot.ExtensionTabId);
        if(TabCount==0){RequestWindowClose();return true;}
        if(selected){var previous=selecting;selecting=true;try{SelectNearTab(index);}finally{selecting=previous;}if(bulkCloseReturnTab==null)ApplySelectedLogicalTab();}
        RefreshDiscardedResourcePlaceholder();SaveSessionSnapshot();UpdateCommandState();return true;
    }
    private IReadOnlyList<SessionTab> ResourceAwareSessionTabs()=>BrowserTabs.TabItems.OfType<TabViewItem>().Select(LogicalSessionTab).Where(value=>value!=null).Cast<SessionTab>().ToArray();
    private void RefreshDiscardedResourcePlaceholder() {
        var selectedItem=BrowserTabs.SelectedItem as TabViewItem;var record=selectedItem?.Tag as ResourceDiscardedTab;var deferred=selectedItem?.Tag as DeferredSessionTab;
        var placeholder=record!=null || deferred!=null;ResourceDiscardPlaceholderVisible=placeholder;
        if(discardedResourcePanel==null && placeholder) {
            discardedResourcePanel=new StackPanel {Spacing=16,MaxWidth=600,Margin=new Thickness(32),HorizontalAlignment=HorizontalAlignment.Center,VerticalAlignment=VerticalAlignment.Center};
            discardedResourcePanel.Children.Add(new TextBlock {Text="This tab was discarded",FontSize=28});
            discardedResourcePanel.Children.Add(new TextBlock {Text="Its live page has been released. Restore to reload its saved navigation history.",TextWrapping=TextWrapping.Wrap});
            discardedResourceRestoreButton=new Button {Content="Restore tab"};discardedResourceRestoreButton.Click+=(_,_)=>ApplySelectedLogicalTab();discardedResourcePanel.Children.Add(discardedResourceRestoreButton);WebViewport.Children.Add(discardedResourcePanel);
        }
        if(discardedResourcePanel!=null){discardedResourcePanel.Visibility=placeholder?Visibility.Visible:Visibility.Collapsed;var labels=discardedResourcePanel.Children.OfType<TextBlock>().ToArray();labels[0].Text=deferred!=null?"Saved tab is waiting to load":"This tab was discarded";labels[1].Text=ExtensionChangesHoldTabs?ExtensionChangesHoldText:deferred!=null?"Its address and tab settings are preserved. Retry loading this tab.":"Its live page has been released. Restore to reload its saved navigation history.";}
        AddressBox.IsReadOnly=placeholder;
        if(placeholder) {
            var session=record?.Session??deferred!.Session;
            updatingAddress=true;try{AddressBox.Text=session.Url=="about:blank"?"":session.Url;}finally{updatingAddress=false;}
            FindPanel.Visibility=Visibility.Collapsed;LoadingBar.Visibility=Visibility.Collapsed;ErrorBar.IsOpen=false;
            BackButton.IsEnabled=ForwardButton.IsEnabled=ReloadButton.IsEnabled=false;PictureInPictureButton.Visibility=Visibility.Collapsed;
            StatusText.Text=ExtensionChangesHoldTabs?ExtensionChangesHoldText:deferred!=null?"Saved tab — select Restore tab to retry":"Tab discarded — restore to reload";
            if(startPage!=null)startPage.Visibility=Visibility.Collapsed;startPageVisible=false;
        }
        UpdateOverlaySuppression();
    }
    private void DisposeResourceControls() {
        foreach(var tab in items.Keys)tab.ResourceDiscardPending=false;
        foreach(var record in discardedResourceTabs)record.Dispose();discardedResourceTabs.Clear();
    }
}
