using Microsoft.UI.Dispatching;
using SakerBrowser.Extensions;

namespace SakerBrowser;

// Applies a changed extension configuration in this window instead of
// relaunching (docs/extension-live-reload-design.md, Phase 1). Ordinary tabs
// are discarded with their native history through the existing resource
// discard path, so beforeunload still decides. The runtime closes its own
// retired pages; the bridge publishes the next plan once no page is left; the
// runtime then reconciles and the selected tab is restored. Anything that
// blocks this falls back to the existing browser restart.
public sealed partial class MainWindow
{
    private bool extensionRecyclePending,extensionRecycleAutomatic,extensionRecycleLate;
    private Action? extensionsDialogRefresh;
    // Discarded and saved tabs cannot load until the changed plan is applied.
    private bool ExtensionChangesHoldTabs=>host?.ExtensionCreationState is NativeCreationState.Retiring or NativeCreationState.RecreateRequired;
    private string NewTabFailureText=>!ExtensionChangesHoldTabs?"A new tab could not be opened."
        :extensionRecyclePending?"Extension changes are being applied. Open the tab again when that's done."
        :"To open new tabs, open Extensions and select Apply changes.";
    private string ExtensionChangesHoldText=>extensionRecyclePending?"Extension changes are being applied. This tab can load when that's done."
        :"To load this tab, open Extensions and select Apply changes.";
    private DispatcherQueueTimer? extensionRecycleFallback;
    private int extensionRecycleRetirementWaits;
    private static readonly TimeSpan ExtensionRecycleFallbackDelay=TimeSpan.FromSeconds(10);

    // Runtime callback. Pages wait and none has loaded, so applying loses no
    // page state. Never restarts Saker: the next launch can find the same damage.
    private void ApplyStoppedExtension()
    {
        if(host is not {ExtensionCreationState:NativeCreationState.RecreateRequired} owner || !owner.StartupProtectionPending && !owner.HoldsUnretiredTabs || !NoPageToLose(owner))return;
        ApplyExtensionChanges(automatic:true);
    }
    // No page has loaded and nothing is under way, so that applying a change loses nothing.
    private bool NoPageToLose(WebKitHost owner)=>!(closing || windowCloseRequested || appDialogActive || extensionRecyclePending || menuIsOpen || SessionTabBatchActive || restoringProfile
            || FileExchangeOverlayActive || discardAssessmentRunning || activeScriptRequest!=null || browserPrintDialogActive || windowsPrintActive
            || websitePermissionPromptActive || browserRestartPreparing)
        && !OrdinaryLiveTabs().Any(tab=>tab.Editing || tab.Committed!="" && tab.Committed!="about:blank" || tab.ResourceRelatedTabs.Count!=0
            || owner.ExtensionRecycleBlockReason(tab).Length!=0);
    private void ApplyExtensionChanges(bool automatic=false)
    {
        if(closing || windowCloseRequested || host is not {} owner)return;
        // The user's own command during an automatic apply adds the restart.
        if(extensionRecyclePending){extensionRecycleAutomatic&=automatic;return;}
        // Only a pending retirement can be applied in place. Ready (nothing to
        // publish) and Failed keep the existing restart behaviour.
        if(owner.ExtensionCreationState is not (NativeCreationState.Retiring or NativeCreationState.RecreateRequired)){RestartBrowserForExtensions();return;}
        // Closing a page whose retirement barrier is still in flight fails the
        // batch. Wait for the barriers to settle before discarding anything.
        if(owner.ExtensionCreationState==NativeCreationState.Retiring){
            if(++extensionRecycleRetirementWaits>40){extensionRecycleRetirementWaits=0;RestartBrowserForExtensions();return;}
            var retry=DispatcherQueue.CreateTimer();retry.Interval=TimeSpan.FromMilliseconds(250);retry.IsRepeating=false;
            retry.Tick+=(_,_)=>ApplyExtensionChanges();retry.Start();StatusText.Text="Applying extension changes…";return;
        }
        extensionRecycleRetirementWaits=0;
        var tabs=OrdinaryLiveTabs();
        foreach(var tab in tabs)if(owner.ExtensionRecycleBlockReason(tab) is {Length:>0} reason){
            StatusText.Text="Restarting to apply extension changes: "+reason;RestartBrowserForExtensions();return;
        }
        extensionRecyclePending=true;extensionRecycleAutomatic=automatic;extensionRecycleLate=false;StatusText.Text="Applying extension changes…";
        Log.Write("Extension recycle started tabs="+tabs.Length);
        foreach(var tab in tabs) {
            if(!extensionRecyclePending)return;
            try {
                if(tab.Closed)continue;
                if(owner.TryBeginExtensionRecycle(tab,out var reason))CommitResourceDiscard(tab);
                else if(reason!=""){CancelExtensionRecycle("Restarting to apply extension changes: "+reason,true);return;}
                // Otherwise native beforeunload decides; HandleResourceClose*
                // routes the answer back through CommitResourceDiscard.
            }catch(Exception error){Log.Write("Extension recycle discard: "+error.GetType().Name);CancelExtensionRecycle("Restarting to apply extension changes.",true);return;}
        }
        ExtensionRecycleTabDiscarded();
    }
    private EngineTab[] OrdinaryLiveTabs()=>items.Keys.Where(tab=>!tab.Closed && !tab.IsExtensionHost).ToArray();

    // Called after each committed discard. Once no ordinary page is left, the
    // runtime's own pages must close too; if the plan has not published within
    // the bound, a remaining page is holding it and the restart applies instead.
    private void ExtensionRecycleTabDiscarded()
    {
        if(!extensionRecyclePending || OrdinaryLiveTabs().Length!=0)return;
        extensionRecycleFallback??=CreateExtensionRecycleFallback();
        extensionRecycleFallback.Stop();extensionRecycleFallback.Start();
    }
    private DispatcherQueueTimer CreateExtensionRecycleFallback()
    {
        var timer=DispatcherQueue.CreateTimer();timer.Interval=ExtensionRecycleFallbackDelay;timer.IsRepeating=false;
        timer.Tick+=(_,_)=>{if(extensionRecyclePending && !closing){Log.Write("Extension recycle timed out; restarting");CancelExtensionRecycle("Restarting to apply extension changes.",true);}};
        return timer;
    }
    private void CancelExtensionRecycle(string status,bool restart)
    {
        if(!extensionRecyclePending)return;
        extensionRecyclePending=false;extensionRecycleFallback?.Stop();QueueRefusedTabRetry();
        if(closing)return;
        extensionRecycleLate=restart && extensionRecycleAutomatic;
        RefreshDiscardedResourcePlaceholder();
        if(extensionRecycleLate){
            StatusText.Text="Extension changes are not applied. Open Extensions, then select Apply changes.";return;
        }
        StatusText.Text=status;
        // Discarded tabs keep their snapshots and are saved with the session,
        // so the restart reopens them like any other tab.
        if(restart)RestartBrowserForExtensions();
    }
    // Runtime callback (queued to this dispatcher): the new plan is published
    // and the runtime has reconciled, so ordinary pages may be created again.
    private void ExtensionPagesRecreatable()
    {
        if(!extensionRecyclePending && !extensionRecycleLate || closing || windowCloseRequested)return;
        extensionRecyclePending=extensionRecycleLate=false;extensionRecycleFallback?.Stop();QueueRefusedTabRetry();
        Log.Write("Extension recycle applied");
        StatusText.Text="Extension changes applied.";
        ApplySelectedLogicalTab();
    }
}
