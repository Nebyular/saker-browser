using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Windowing;

namespace SakerBrowser;

internal sealed record ScriptDialogAnswer(bool Accepted,string? Text=null);

public sealed partial class MainWindow
{
    private readonly List<ScriptDialogRequest> dialogQueue=[];
    private readonly HashSet<EngineTab> pendingCloses=[];
    private ScriptDialogRequest? activeScriptRequest;
    private ContentDialog? activeScriptDialog;
    private bool dialogPumpRunning,menuIsOpen,windowCloseRequested,permitWindowClose,extensionChildrenCloseRunning;
    // Opt-in regression only: native callbacks/listeners remain real; this hook
    // supplies answers without pretending to exercise ContentDialog hit testing.
    internal Func<ScriptDialogRequest,Task<ScriptDialogAnswer>>? DialogTestResponder;

    private void AttachWebsiteInteractions()
    {
        host!.DismissChromeMenusRequested=DismissChromeMenus;
        host!.DialogRequested=request=>DispatcherQueue.TryEnqueue(()=>QueueScriptDialog(request));
        host.CloseRequested=tab=>DispatcherQueue.TryEnqueue(()=>{if(!HandleResourceCloseAccepted(tab))CommitCloseTab(tab);});
        host.CloseCancelled=tab=>DispatcherQueue.TryEnqueue(()=>{if(!HandleResourceCloseCancelled(tab))CancelCloseTab(tab);});
        host.CreatePageRequested=CreateWebsitePage;
        host.ExtensionPagesRecreatable=()=>DispatcherQueue.TryEnqueue(ExtensionPagesRecreatable);
        host.ExtensionStopped=()=>DispatcherQueue.TryEnqueue(ApplyStoppedExtension);
        host.CloseRefusedTab=CloseRefusedTab; // Already queued by the host.
        host.ExtensionRestartChanged=()=>DispatcherQueue.TryEnqueue(()=>{extensionsDialogRefresh?.Invoke();QueueRefusedTabRetry();});
    }
    private EngineTab? CreateWebsitePage(EngineTab opener,IntPtr configuration,IntPtr action,IntPtr features)
    {
        if(closing || windowCloseRequested || appDialogActive || activeScriptRequest!=null || host==null || opener.Closed || opener.IsExtensionHost)return null;
        if(SessionTabBatchActive || BrowserTabs.TabItems.Count>=DeferredSessionTab.Limit)return null;
        // The pinned navigation-action C API has no modifier getter. Current
        // Win32 key state is a best-effort modifier hint; ordinary requested
        // windows open foreground, never as an unrelated URL-only navigation.
        var control=(NativeWindow.GetKeyState(0x11)&0x8000)!=0;
        var middle=(NativeWindow.GetKeyState(0x04)&0x8000)!=0;
        var shift=(NativeWindow.GetKeyState(0x10)&0x8000)!=0;
        // Never in front of the tab whose file picker is open.
        var foreground=(!(control || middle) || shift) && !FileExchangeOverlayActive;
        var previous=SelectedTab;
        var tab=host.CreateRelatedTab(configuration);
        tab.OpenerSite=WebKitHost.SourceOrigin(action)??WebKitHost.SiteOf(opener.Committed);
        try {
            switchingTab=true;selectionGeneration++;
            var item=new TabViewItem {Header=tab.Title,IsClosable=true,Tag=tab};
            ConfigureTabItem(item,tab);
            items.Add(tab,item);
            host.RegisterResourceRelationship(opener,tab);
            tab.ExtensionOpenerTabId=opener.ExtensionTabId;
            var position=items.TryGetValue(opener,out var source) ? BrowserTabs.TabItems.IndexOf(source)+1 : BrowserTabs.TabItems.Count;
            BrowserTabs.TabItems.Insert(position,item);
            if(foreground){addressOwner=null;BrowserTabs.SelectedItem=item;host.Select(tab);RefreshChrome(tab);}
            else if(previous!=null)host.Select(previous);
            Log.Write($"Website tab registered id={tab.Id} opener={opener.Id} foreground={foreground}");
        } catch {if(items.Remove(tab,out var item))BrowserTabs.TabItems.Remove(item);host.CloseTab(tab);throw;}
        finally {switchingTab=false;}
        if(foreground)QueueSelectedFocus(tab);
        PublishExtensionTabState();
        return tab;
    }
    private void UpdateOverlaySuppression()
    {
        // Windowed chrome flyouts arbitrate input/dialogs through menuIsOpen,
        // independently of in-tree overlays that must suppress the native HWND.
        if(host!=null) {
            host.NativeContentInputSuppressed=menuIsOpen || FeedbackCaptureActive;
            host.NativeContentSuppressed=activeScriptRequest!=null || (appDialogActive && !FeedbackCaptureActive) || FileExchangeOverlayActive || startPageVisible || ResourceDiscardPlaceholderVisible;
        }
        QueueRefusedTabRetry(); // A dialog, menu or overlay may have closed (OF15).
    }
    private bool HasPendingDialog(EngineTab tab)=>
        activeScriptRequest is {IsCompleted:false} active && active.Tab==tab || dialogQueue.Any(request=>!request.IsCompleted && request.Tab==tab);
    private void QueueScriptDialog(ScriptDialogRequest request)
    {
        if(request.IsCompleted)return;
        if(request.Tab.IsExtensionHost && !request.Tab.IsMainBrowserSurface){if(!closing && request.Tab.ExtensionSurfaceDialog is {} owned)owned(request);else request.Complete(false);return;}
        if(closing || request.Tab.Closed || dialogQueue.Count>=32){request.Complete(false);return;}
        dialogQueue.Add(request);EngineChanged(request.Tab);PumpScriptDialogs();
    }
    private void PollWebsiteInteractions()
    {
        if(activeScriptRequest is {IsCompleted:true})activeScriptDialog?.Hide();
        foreach(var request in dialogQueue.Where(request=>request.IsCompleted || request.Tab.Closed).ToArray()) {
            dialogQueue.Remove(request);if(!request.IsCompleted)request.Complete(false);
            if(!request.Tab.Closed)EngineChanged(request.Tab);
        }
        PumpScriptDialogs();
        downloadPermissionRequests.RemoveAll(request=>request.IsCompleted);
        if(NextDownloadPermission!=null && DownloadApplicationUiIdle)PumpDownloadApplications();
    }
    private async void PumpScriptDialogs()
    {
        if(dialogPumpRunning || closing || menuIsOpen || appDialogActive || FileExchangeOverlayActive)return;
        dialogPumpRunning=true;
        try {
            while(!closing && !menuIsOpen) {
                // Background requests advertise attention on their own tab. They
                // neither steal focus nor block a selected tab's later request.
                var request=dialogQueue.FirstOrDefault(value=>!value.IsCompleted && !value.Tab.Closed && value.Tab==SelectedTab);
                if(request==null)break;
                dialogQueue.Remove(request);activeScriptRequest=request;
                var selection=selectionGeneration;UpdateOverlaySuppression();
                try {
                    ScriptDialogAnswer answer;
                    var regression=Environment.GetCommandLineArgs().Any(value=>value.StartsWith("--regression-output=",StringComparison.Ordinal));
                    if(regression && DialogTestResponder!=null)answer=await DialogTestResponder(request);
                    else answer=await ShowWebsiteDialog(request);
                    if(!request.IsCompleted)request.Complete(answer.Accepted,answer.Text);
                } catch(Exception error) {
                    Log.Write("Website dialog failed: "+error.GetType().Name);
                    if(!request.IsCompleted)request.Complete(false);
                } finally {
                    activeScriptDialog=null;activeScriptRequest=null;UpdateOverlaySuppression();
                    if(!closing && !request.Tab.Closed){EngineChanged(request.Tab);
                        if(selection==selectionGeneration && SelectedTab==request.Tab && !windowCloseRequested && !menuIsOpen) {
                            if(request.Tab.Error=="")host?.FocusContent();else FocusAddress(false);
                        }
                    }
                }
            }
        } finally {dialogPumpRunning=false;}
    }
    private async Task<ScriptDialogAnswer> ShowWebsiteDialog(ScriptDialogRequest request)
    {
        if(request.IsCompleted)return new(false);
        var beforeUnload=request.Kind==ScriptDialogKind.BeforeUnload;
        var content=new StackPanel {Spacing=12,MinWidth=300,MaxWidth=520};
        var requester=IsOwnedBrowserTab(request.Tab)?"Requesting extension: "+OwnedExtensionTabLabel(request.Tab):"Requesting site: "+(string.IsNullOrWhiteSpace(request.Origin)?"Unknown origin":request.Origin);
        content.Children.Add(new TextBlock {Text=requester,TextWrapping=TextWrapping.Wrap});
        // Page-provided text is plain content, never trusted shell markup/title.
        var message=beforeUnload ? "Changes you made may not be saved." : request.Message;
        if(message.Length>8192)message=message[..8192]+"…";
        content.Children.Add(new ScrollViewer {MaxHeight=260,Content=new TextBlock {Text=message,TextWrapping=TextWrapping.Wrap}});
        TextBox? prompt=null;
        if(request.Kind==ScriptDialogKind.Prompt) {
            prompt=new TextBox {MaxLength=ScriptDialogRequest.InputLimit,Text=request.DefaultText,PlaceholderText="Your response"};
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(prompt,"Your response");content.Children.Add(prompt);
        }
        CheckBox? stop=null;
        if(!beforeUnload && request.Tab.DialogCount>1){
            stop=new CheckBox {Content="Don't let this page show more messages"};content.Children.Add(stop);
        }
        var dialog=new ContentDialog {
            XamlRoot=RootGrid.XamlRoot,Content=content,
            Title=beforeUnload ? "Leave this page?" : request.Kind==ScriptDialogKind.Alert ? "This page says" : request.Kind==ScriptDialogKind.Confirm ? "This page asks" : "This page requests input",
            PrimaryButtonText=beforeUnload ? "Leave" : "OK",
            CloseButtonText=request.Kind==ScriptDialogKind.Alert ? "" : beforeUnload ? "Stay" : "Cancel",
            DefaultButton=request.Kind==ScriptDialogKind.Alert ? ContentDialogButton.Primary : ContentDialogButton.Close
        };
        activeScriptDialog=dialog;
        var result=await dialog.ShowAsync();
        if(stop?.IsChecked==true && !request.IsCompleted){
            request.Tab.DialogsBlocked=true;
            foreach(var other in dialogQueue.Where(value=>value.Tab==request.Tab && value.Kind!=ScriptDialogKind.BeforeUnload && !value.IsCompleted).ToArray())other.Complete(false);
        }
        return new(result==ContentDialogResult.Primary,result==ContentDialogResult.Primary ? prompt?.Text : null);
    }
    private void WindowClosingRequested(AppWindow sender,AppWindowClosingEventArgs args)
    {
        if(permitWindowClose || closing){Cleanup();return;}
        args.Cancel=true;
        RequestWindowClose();
    }
    // AppWindow.Closing describes a system close affordance; programmatic
    // Window.Close must not be used as an implicit entry into that event.
    // Both routes negotiate pages and await the existing UI-pumped native
    // owner drain before FinishWindowClose permits actual window destruction.
    private void RequestWindowClose()
    {
        if(closing)return;
        // Package publication runs off the UI thread against this profile.
        // Let its atomic install finish before native/profile teardown.
        if(ExtensionStoreInstallCommitting){StatusText.Text="Finishing extension installation…";return;}
        if(PasswordManagerChoiceCommitting){StatusText.Text="Saving your password manager choice…";return;}
        if(FirstLaunchSetupCommitting){StatusText.Text="Saving your browser setup…";return;}
        if(ProfileManagerCommitting){StatusText.Text="Saving browser profiles…";return;}
        if(FeedbackSending){StatusText.Text="Sending feedback…";return;}
        if(windowCloseRequested){DispatcherQueue.TryEnqueue(ContinueWindowClose);return;}
        DisposeSakerFeedback();SaveSessionSnapshot();windowCloseRequested=true;
        // An earlier close of an inactive dirty tab may already be awaiting its
        // own prompt. Whole-window close now supplies intent to select that tab.
        var pending=pendingCloses.FirstOrDefault(tab=>!tab.Closed && items.ContainsKey(tab));
        if(pending!=null){BrowserTabs.SelectedItem=items[pending];ApplyTabSelection(pending);PumpScriptDialogs();}
        else ContinueWindowClose();
    }
    private async void ContinueWindowClose()
    {
        if(closing || !windowCloseRequested || pendingCloses.Count>0 || extensionChildrenCloseRunning)return;
        // Win32 ownership must not destroy a dirty extension editor as an
        // accidental consequence of main-window destruction. Negotiate its
        // real page before closing ordinary tabs; Stay retains this owner.
        extensionChildrenCloseRunning=true;
        try{if(host!=null)await host.RequestCloseOwnedExtensionPopupsAsync();}
        catch(Exception error){if(error is not OperationCanceledException)Log.Write("Extension child close failed: "+error.GetType().Name);windowCloseRequested=false;CancelPendingBrowserRestart();bulkCloseQueue.Clear();bulkCloseReturnTab=null;return;}
        finally{extensionChildrenCloseRunning=false;}
        if(closing || !windowCloseRequested || pendingCloses.Count>0)return;
        var tab=SelectedTab ?? items.Keys.FirstOrDefault(value=>!value.Closed);
        if(tab==null){FinishWindowClose();return;}
        if(SelectedTab!=tab){BrowserTabs.SelectedItem=items[tab];ApplyTabSelection(tab);}
        RequestCloseTab(tab);
    }
    private void RequestCloseTab(EngineTab tab)
    {
        // Closing the last ordinary tab also closes its owner window. Keep that
        // tab alive until persistent children approve, so Stay leaves a usable
        // main browser rather than an empty owner with a revoked native page.
        if(!windowCloseRequested && !closing && BrowserTabs.TabItems.Count==1 && items.ContainsKey(tab) && extensionPopupWindows.Count>0){SaveSessionSnapshot();windowCloseRequested=true;ContinueWindowClose();return;}
        if(closing || host==null || tab.Closed || !items.ContainsKey(tab) || !pendingCloses.Add(tab))return;
        // A page blocked on an ordinary script dialog cannot answer close
        // negotiation. Explicit close dismisses those requests as cancellation;
        // beforeunload itself is never bypassed by this cancellation path.
        if(activeScriptRequest is {IsCompleted:false} active && active.Tab==tab && active.Kind!=ScriptDialogKind.BeforeUnload) {
            active.Complete(false);activeScriptDialog?.Hide();
        }
        foreach(var request in dialogQueue.Where(value=>value.Tab==tab && !value.IsCompleted && value.Kind!=ScriptDialogKind.BeforeUnload).ToArray())request.Complete(false);
        try {if(host.TryClose(tab))CommitCloseTab(tab);else WatchTabClose(tab,tab.CloseAttempt);}
        catch(Exception error){Log.Write("Close request failed: "+error.GetType().Name);CancelCloseTab(tab);}
    }
    // A page that keeps its process busy never answers the close request.
    private ContentDialog? closePrompt;
    private EngineTab? closePromptTab;
    private async void WatchTabClose(EngineTab tab,long attempt)
    {
        bool Waiting()=>!closing && !tab.Closed && pendingCloses.Contains(tab) && tab.CloseAttempt==attempt;
        try{
            while(true){
                await Task.Delay(TimeSpan.FromSeconds(5));
                if(!Waiting())return;
                if(HasPendingDialog(tab) || appDialogActive || activeScriptRequest!=null || menuIsOpen || FileExchangeOverlayActive)continue;
                var title=DisplayText.Clean(tab.Title,80);
                var dialog=new ContentDialog{Title="This page isn't answering",Content=new TextBlock{Text=(title.Length!=0?title:"The page")+" doesn't respond to closing. Changes you made on it may not be saved.",TextWrapping=TextWrapping.Wrap},
                    PrimaryButtonText="Close anyway",CloseButtonText="Wait",DefaultButton=ContentDialogButton.Close};
                closePrompt=dialog;closePromptTab=tab;
                ContentDialogResult result;
                try{result=await ShowAppDialogAsync(dialog);}finally{closePrompt=null;closePromptTab=null;}
                if(result==ContentDialogResult.Primary && Waiting()){CommitCloseTab(tab);return;}
            }
        }catch(Exception error){Log.Write("Close prompt: "+error.GetType().Name);}
    }
    private void HideClosePrompt(EngineTab tab){if(closePromptTab==tab)closePrompt?.Hide();}
    private void CancelCloseTab(EngineTab tab)
    {
        if(!pendingCloses.Remove(tab))return;
        HideClosePrompt(tab);NotifyExtensionTabCloseCancelled(tab.ExtensionTabId);
        bulkCloseQueue.Clear();bulkCloseReturnTab=null;
        windowCloseRequested=false;
        CancelPendingBrowserRestart();
        if(!closing && !tab.Closed && items.TryGetValue(tab,out var item)) {
            BrowserTabs.SelectedItem=item;ApplyTabSelection(tab);
            Log.Write("Close cancelled; tab retained id="+tab.Id);
        }
    }
    // OF3 (c): the host queues this for a tab whose page loaded under the old
    // extension setup. It closes at once, without the page's close negotiation,
    // and is not kept for "reopen closed tab". The last tab cannot be replaced
    // (no new tab opens while its page is unretired, OF13): the automatic Apply
    // changes discards and recreates it instead. Until a tab is closed or applied
    // it is kept here and tried again when something that can unblock the apply
    // happens (OF15): an apply ends, the plan changes, a dialog or menu closes, a
    // tab changes. A bounded fallback (every 5 s, for 2 min) covers the rest. In
    // a Failed plan only a restart helps: no retry, the status says so.
    private readonly HashSet<EngineTab> refusedPageTabs=[];
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? refusedPageRetry;
    private int refusedPageRetryTicks;
    private bool refusedPageRetryQueued;
    private string RefusedPageText=>host?.ExtensionCreationState==Extensions.NativeCreationState.Failed
        ?"This tab's page loaded under the old extension setup. Restart Saker to reload it."
        :"This tab's page loaded under the old extension setup. It reloads when extension changes are applied.";
    private void QueueRefusedTabRetry()
    {
        if(refusedPageTabs.Count==0 || refusedPageRetryQueued || closing)return;
        refusedPageRetryQueued=DispatcherQueue.TryEnqueue(()=>{refusedPageRetryQueued=false;RetryRefusedTabs();});
    }
    private void RetryRefusedTabs()
    {
        refusedPageTabs.RemoveWhere(value=>value.Closed);
        if(refusedPageTabs.Count==0 || closing || host?.ExtensionCreationState==Extensions.NativeCreationState.Failed){refusedPageRetry?.Stop();return;}
        foreach(var value in refusedPageTabs.ToArray())CloseRefusedTab(value);
    }
    private void CloseRefusedTab(EngineTab tab)
    {
        if(closing || windowCloseRequested || host==null || tab.Closed || !items.ContainsKey(tab) || !host.IsUnretiredTab(tab)){refusedPageTabs.Remove(tab);return;}
        if(tab.ResourceDiscardPending || extensionRecyclePending || BrowserTabs.TabItems.Count==1){
            if(refusedPageTabs.Add(tab)){
                if(refusedPageRetry==null){
                    refusedPageRetry=DispatcherQueue.CreateTimer();refusedPageRetry.Interval=TimeSpan.FromSeconds(5);refusedPageRetry.IsRepeating=true;
                    refusedPageRetry.Tick+=(_,_)=>{if(++refusedPageRetryTicks>=24)refusedPageRetry?.Stop();RetryRefusedTabs();};
                }
                refusedPageRetryTicks=0;refusedPageRetry.Start();
                // Shown once; a refresh during an apply keeps "Applying…" (OF16).
                if(SelectedTab==tab && !extensionRecyclePending)RefreshChrome(tab);
            }
            if(!tab.ResourceDiscardPending && !extensionRecyclePending && host.ExtensionCreationState!=Extensions.NativeCreationState.Failed)ApplyStoppedExtension();
            return;
        }
        refusedPageTabs.Remove(tab);
        CommitCloseTab(tab,remember:false);
        if(!closing && SelectedTab is {} current && current!=tab)StatusText.Text="A tab was closed because its page loaded under the old extension setup.";
    }
    private void CommitCloseTab(EngineTab tab,bool remember=true)
    {
        if(TryCommitOwnedExtensionTabClose(tab))return;
        if(closing || host==null || tab.Closed || !items.TryGetValue(tab,out var item))return;
        pendingCloses.Remove(tab);HideClosePrompt(tab);
        var index=BrowserTabs.TabItems.IndexOf(item);var selected=SelectedTab==tab;
        // Only accepted closure enters recovery. A failed snapshot must not make
        // a crashed renderer impossible to close; teardown still owns the view.
        if(remember)try {RememberClosedTab(tab,index);}catch(Exception error){Log.Write("Closed tab snapshot unavailable: "+error.GetType().Name);}
        var previousSelecting=selecting;selecting=true;
        try {BrowserTabs.TabItems.Remove(item);items.Remove(tab);host.CloseTab(tab);if(selected && BrowserTabs.TabItems.Count>0)BrowserTabs.SelectedIndex=Math.Min(index,BrowserTabs.TabItems.Count-1);}finally {selecting=previousSelecting;}
        NotifyExtensionTabClosed(tab.ExtensionTabId);
        if(BrowserTabs.TabItems.Count==0){windowCloseRequested=true;DispatcherQueue.TryEnqueue(ContinueWindowClose);return;}
        if(!windowCloseRequested && bulkCloseReturnTab==null){if(selected)ApplySelectedLogicalTab();else if(SelectedTab is {} remaining)RefreshChrome(remaining);}
        // Sequential whole-window close is deliberate: tabs already approved
        // can close before a later refusal keeps the remaining window alive.
        if(windowCloseRequested)DispatcherQueue.TryEnqueue(ContinueWindowClose);
        else if(bulkCloseReturnTab!=null)DispatcherQueue.TryEnqueue(ContinueBulkClose);
    }
    private void CancelWebsiteInteractionUI()
    {
        activeScriptDialog?.Hide();
        if(activeScriptRequest is {IsCompleted:false} active)active.Complete(false);
        foreach(var request in dialogQueue.ToArray())if(!request.IsCompleted)request.Complete(false);
        dialogQueue.Clear();pendingCloses.Clear();
    }
}
