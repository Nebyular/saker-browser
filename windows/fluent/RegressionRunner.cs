using System.Diagnostics;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace SakerBrowser;

public sealed partial class MainWindow
{
    // Opt-in integration lane. It drives the real UI-thread state/engine APIs,
    // never fabricates input or claims to test native keyboard/hit testing.
    private async void StartRegressionIfRequested()
    {
        var arguments=Environment.GetCommandLineArgs();
        var resourceOutput=arguments.FirstOrDefault(value=>value.StartsWith("--resource-workload-output=",StringComparison.Ordinal));
        if(resourceOutput!=null){await RunResourceWorkload(arguments,resourceOutput["--resource-workload-output=".Length..]);return;}
        var outputArgument=arguments.FirstOrDefault(value=>value.StartsWith("--regression-output=",StringComparison.Ordinal));
        if(outputArgument==null)return;
        var report=new RegressionReport {ProcessId=Environment.ProcessId,AppPath=Environment.ProcessPath??"",StartedUtc=DateTimeOffset.UtcNow};
        string? output=null;
        try {
            output=Path.GetFullPath(outputArgument["--regression-output=".Length..]);
            if(host==null || SelectedTab is not {} initial)throw new InvalidOperationException("Real WebKit host is not initialized");
            var initialUrl=new Uri(initial.Pending);
            if(initialUrl.Scheme!="http" || !initialUrl.IsLoopback)throw new InvalidOperationException("Regression mode requires an HTTP loopback fixture URL");
            var origin=initialUrl.GetLeftPart(UriPartial.Authority);
            var nonce=Guid.NewGuid().ToString("N");
            string Url(string path,string tag)=>$"{origin}{path}{(path.Contains('?')?'&':'?')}run={nonce}-{tag}";
            report.Initial=RegressionSnapshot();

            await RegressionCheck(report,"isolated-adjacent-engine",()=>{
                using var process=Process.GetCurrentProcess();
                var module=process.Modules.Cast<ProcessModule>().Single(value=>string.Equals(value.ModuleName,"WebKit2.dll",StringComparison.OrdinalIgnoreCase));
                report.EngineDirectory=Path.GetDirectoryName(module.FileName)??"";
                RegressionRequire(string.Equals(Path.GetFullPath(report.EngineDirectory),Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,"engine")),StringComparison.OrdinalIgnoreCase),"WebKit must load from the staged adjacent engine directory");
                RegressionRequire(string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WEBKIT_RUNTIME")),"Child must not rely on WEBKIT_RUNTIME");
                RegressionRequire(System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture==System.Runtime.InteropServices.Architecture.X64,"Native x64 process required");
                return Task.FromResult("Actual loaded WebKit2.dll path and process architecture verified");
            });

            var a=initial;
            var aBaseline=Url("/a","baseline");
            await RegressionCheck(report,"fresh-local-javascript-and-timer",async()=>{
                await RegressionWait(()=>!a.Loading && a.Error=="" && a.Title.Contains("WEBKIT_TIMER_PASS"),"initial fixture");
                host!.Navigate(a,aBaseline);
                await RegressionPage(a,aBaseline,nonce+"-baseline");
                return "Committed URL, fresh nonce and both JavaScript markers observed through real engine callbacks";
            });

            EngineTab? b=null;
            await RegressionCheck(report,"independent-tabs-concurrent-load-and-stop",async()=>{
                var originalView=a.View;var originalPage=a.Page;
                host!.Navigate(a,Url("/slow?delayMs=3000","slow"));
                await RegressionWait(()=>a.Loading && a.Navigation!=IntPtr.Zero,"slow provisional navigation");
                var fast=Url("/b","fast");var stopwatch=Stopwatch.StartNew();
                AddTab(fast);b=SelectedTab!;
                RegressionRequire(b!=a && b.Id!=a.Id && b.View!=a.View && b.Page!=a.Page,"Tabs require independent native identities");
                await RegressionPage(b,fast,nonce+"-fast");
                RegressionRequire(stopwatch.ElapsedMilliseconds<2800 && a.Loading,"Fast tab must finish before the slow headers, without fixture serialization");
                host.ReloadStop(a);
                RegressionRequire(a.Stopped && !a.Loading && a.Error=="","Stop must end loading without failure UI");
                await Task.Delay(3400);
                RegressionRequire(a.Committed==aBaseline && a.View==originalView && a.Page==originalPage && !a.Loading && a.Error=="","Stopped page must retain committed state and handles after the late response");
                RegressionRequire(SelectedTab==b && AddressBox.Text==fast,"Background callbacks must not overwrite selected chrome");
                return "Distinct retained views; fast concurrent tab; Stop retained committed page after delayed response";
            });

            await RegressionCheck(report,"navigation-after-stop-and-slow-replacement",async()=>{
                var resumed=Url("/a","resumed");host!.Navigate(a,resumed);
                await RegressionPage(a,resumed,nonce+"-resumed");
                host.Navigate(a,Url("/slow?delayMs=2000","replaced"));
                await RegressionWait(()=>a.Loading && a.Navigation!=IntPtr.Zero,"replacement provisional navigation");
                var replacement=Url("/a","replacement");host.Navigate(a,replacement);
                await RegressionPage(a,replacement,nonce+"-replacement");
                await Task.Delay(2400);
                RegressionRequire(a.Committed==replacement && !a.Loading && a.Error=="" && a.Title.Contains(nonce+"-replacement"),"Old callbacks must not replace a completed newer navigation");
                return "New navigation after Stop and slow-to-fast replacement remained terminal and correctly committed";
            });

            await RegressionCheck(report,"redirect-and-back-forward-history",async()=>{
                await RegressionSelect(b!);
                var redirect=Url("/redirect?count=2","redirect");
                var final=Url("/a?redirected=1","redirect");
                host!.Navigate(b!,redirect);await RegressionPage(b!,final,nonce+"-redirect");
                var next=Url("/b","history");host.Navigate(b!,next);await RegressionPage(b!,next,nonce+"-history");
                RegressionRequire(WK.WKPageCanGoBack(b!.Page),"Engine back history should be available");
                host.Back(b);await RegressionPage(b,final,nonce+"-redirect");
                RegressionRequire(WK.WKPageCanGoForward(b.Page),"Engine forward history should be available");
                host.Forward(b);await RegressionPage(b,next,nonce+"-history");
                return "Redirect committed its final destination; real engine Back/Forward restored expected pages";
            });

            await RegressionCheck(report,"draft-retention-and-background-chrome-isolation",async()=>{
                await RegressionSelect(a);FocusAddress();
                var draft="https://unsubmitted.invalid/"+nonce;AddressBox.Text=draft;
                var background=Url("/b","background");host!.Navigate(b!,background);
                await RegressionPage(b!,background,nonce+"-background");
                RegressionRequire(a.Editing && a.Draft==draft && AddressBox.Text==draft,"Background title/load must not overwrite a draft");
                await RegressionSelect(b!);await RegressionSelect(a);
                RegressionRequire(a.Editing && AddressBox.Text==draft,"Switching tabs must restore the original unsubmitted draft");
                HandleShortcut(0x1B,false,false,false);
                RegressionRequire(!a.Editing && AddressBox.Text==a.Committed,"Escape command must restore committed address");
                return "Real TextBox draft retained through background completion and tab switching; common Escape command restored committed URL";
            });

            await RegressionCheck(report,"menu-find-results-and-tab-isolation",async()=>{
                await RegressionSelect(a);
                RegressionRequire(BrowserMenu.Items.Count>=4 && ReopenMenuItem.IsEnabled==(closedTabs.Count>0),"Menu must expose real commands and reflect closed-tab availability");
                ShowFind();
                RegressionRequire(FindPanel.Visibility==Visibility.Visible && a.FindOpen,"Find command must show its live tab's search UI");
                FindBox.Text="WEBKIT_SMOKE_TEST_PASS";
                await RegressionFind(a,"WEBKIT_SMOKE_TEST_PASS",true);
                RegressionRequire(a.FindMatchCount>0 && !string.IsNullOrWhiteSpace(FindStatus.Text),"Known fixture text must produce actual engine matches and visible status");
                var missing="missing-find-"+nonce;
                FindBox.Text=missing;await RegressionFind(a,missing,false);
                RegressionRequire(a.FindMatchCount==0,"Absent fixture text must produce an explicit zero-match engine result");
                FindBox.Text="WEBKIT_";await RegressionFind(a,"WEBKIT_",true);
                RegressionRequire(a.FindMatchCount>=2,"Multiple fixture markers must be searchable by the engine");
                FindNext();await RegressionFind(a,"WEBKIT_",true);
                FindNext(true);await RegressionFind(a,"WEBKIT_",true);
                FindBox.Text="";
                await RegressionWait(()=>a.FindQuery=="" && a.FindResult=="idle","empty Find query cleared results");
                RegressionRequire(a.FindOpen && FindPanel.Visibility==Visibility.Visible && a.FindMatchCount==null,"Deleting the query must keep Find open and clear match state");
                // Queue edits before their native results can all settle. The
                // final query must win, including when an old same-text search
                // was already in flight; a terminal status alone is insufficient.
                FindBox.Text="WEBKIT_SMOKE_TEST_PASS";await Task.Delay(1);
                FindBox.Text=missing;FindBox.Text="WEBKIT_SMOKE_TEST_PASS";
                await RegressionFind(a,"WEBKIT_SMOKE_TEST_PASS",true);
                RegressionRequire(a.FindCompletedRevision==a.FindRevision,"Rapid edits must complete the latest query revision rather than accept an obsolete reply");
                FindBox.Text="WEBKIT_";await RegressionFind(a,"WEBKIT_",true);
                await RegressionSelect(b!);
                RegressionRequire(FindPanel.Visibility==Visibility.Collapsed && !b!.FindOpen,"A tab's search UI must not leak into an untouched neighbor");
                await RegressionSelect(a);
                RegressionRequire(FindPanel.Visibility==Visibility.Visible && FindBox.Text=="WEBKIT_" && a.FindQuery=="WEBKIT_","Returning to a tab must restore its own query");
                FindBox.Text="SHELL_PAGE_A";
                var findDestination=Url("/b","find-navigation");
                host!.Navigate(a,findDestination);await RegressionPage(a,findDestination,nonce+"-find-navigation");
                RegressionRequire(a.FindOpen && a.FindQuery=="SHELL_PAGE_A" && a.FindResult=="page-changed" && a.FindMatchCount==null,"Navigation must retain the query but invalidate results from the previous document");
                FindNext();await RegressionFind(a,"SHELL_PAGE_A",false);
                FindBox.Text="SHELL_PAGE_B";await RegressionFind(a,"SHELL_PAGE_B",true);
                RegressionRequire(a.FindCompletedRevision==a.FindRevision,"Find must recover against the new document after a pending search/navigation transition");
                CloseFind();
                RegressionRequire(FindPanel.Visibility==Visibility.Collapsed && !a.FindOpen,"Close Find must remove search UI from the selected tab");
                return "Real engine positive/zero/multiple-match callbacks, next/previous, empty-query retention, latest rapid-edit results, navigation invalidation/recovery and per-tab query UI passed; active highlight direction remains a separate actual-input acceptance check";
            });

            await RegressionCheck(report,"page-zoom-isolation-and-reset",async()=>{
                await RegressionSelect(a);
                var otherZoom=host!.GetZoom(b!);var originalView=a.View;var committed=a.Committed;
                ChangeZoom(1);
                await RegressionWait(()=>host.GetZoom(a)>1.0,"engine page zoom increase");
                var increased=host.GetZoom(a);
                RegressionRequire(Math.Abs(host.GetZoom(b!)-otherZoom)<0.001,"Zoom must not alter the neighboring engine page");
                await RegressionSelect(b!);await RegressionSelect(a);
                RegressionRequire(Math.Abs(host.GetZoom(a)-increased)<0.001,"Tab switching must retain page zoom");
                ChangeZoom(-1);await RegressionWait(()=>host.GetZoom(a)<increased,"engine page zoom decrease");
                ChangeZoom(1);ChangeZoom(0);
                await RegressionWait(()=>Math.Abs(host.GetZoom(a)-1.0)<0.001,"engine page zoom reset");
                RegressionRequire(a.View==originalView && a.Committed==committed && Math.Abs(host.GetZoom(b!)-otherZoom)<0.001,"Zoom/reset must retain navigation, native view and neighbor state");
                return "Actual per-page engine zoom increased/decreased, survived selection, left the neighbor unchanged and reset to 100%";
            });

            await RegressionCheck(report,"invalid-address-error-and-recovery",async()=>{
                var committed=a.Committed;host!.Navigate(a,"file://[invalid");
                RegressionRequire(a.Error!="" && a.Committed==committed && ErrorBar.IsOpen && LoadingBar.Visibility==Visibility.Collapsed,"Malformed address must show error without changing committed URL/loading");
                var recovery=Url("/a","recovery");host.Navigate(a,recovery);await RegressionPage(a,recovery,nonce+"-recovery");
                RegressionRequire(!ErrorBar.IsOpen,"Successful navigation must clear selected error UI");
                return "Malformed address failed visibly; valid navigation recovered the same native tab";
            });

            await RegressionCheck(report,"network-failure-and-retry",async()=>{
                var flaky=Url("/flaky","retry");host!.Navigate(a,flaky);
                await RegressionWait(()=>!a.Loading && a.Error!="","controlled connection failure");
                RegressionRequire(ErrorBar.IsOpen && a.FailedUrl==flaky,"Error must identify the failed request");
                RetryClicked(this,null!);await RegressionPage(a,flaky,nonce+"-retry");
                RegressionRequire(!ErrorBar.IsOpen,"Retry must clear failure state after actual success");
                return "First connection dropped; actual Retry command recovered against the same destination";
            });

            await RegressionCheck(report,"close-loading-tab-and-retain-neighbor",async()=>{
                await RegressionSelect(b!);host!.Navigate(b!,Url("/slow?delayMs=2000","close"));
                await RegressionWait(()=>b!.Loading && b.Navigation!=IntPtr.Zero,"close provisional navigation");
                var hwnd=WK.WKViewGetWindow(b!.View);var retained=a.View;var committed=a.Committed;
                CloseTab(items[b]);
                await RegressionWait(()=>b.Closed,"loading tab close committed");
                RegressionRequire(b.Closed && b.View==IntPtr.Zero && b.Page==IntPtr.Zero && !NativeWindow.GetClientRect(hwnd,out _),"Closed view and its native window must be destroyed");
                await Task.Delay(2400);
                RegressionRequire(SelectedTab==a && a.View==retained && a.Committed==committed && BrowserTabs.TabItems.Count==1,"Late closed-tab callbacks must not alter retained neighbor");
                return "Loading tab destroyed; late response did not disturb surviving page or selected chrome";
            });

            await RegressionCheck(report,"reopen-native-history-and-zoom",async()=>{
                var first=Url("/a","reopen-a");var second=Url("/b","reopen-b");
                AddTab(first);var original=SelectedTab!;await RegressionPage(original,first,nonce+"-reopen-a");
                host!.Navigate(original,second);await RegressionPage(original,second,nonce+"-reopen-b");
                ChangeZoom(1);var savedZoom=host.GetZoom(original);
                var hwnd=WK.WKViewGetWindow(original.View);var count=BrowserTabs.TabItems.Count;
                CloseTab(items[original]);
                await RegressionWait(()=>original.Closed,"history tab close committed");
                RegressionRequire(original.Closed && !NativeWindow.GetClientRect(hwnd,out _) && ReopenMenuItem.IsEnabled,"Close must destroy the view and enable recovery");
                ReopenClosedTab();var reopened=SelectedTab!;
                RegressionRequire(reopened!=original && !reopened.Closed && BrowserTabs.TabItems.Count==count,"Reopen must create a new live tab, not reuse the destroyed EngineTab");
                await RegressionPage(reopened,second,nonce+"-reopen-b");
                RegressionRequire(Math.Abs(host.GetZoom(reopened)-savedZoom)<0.001,"Reopen must restore saved engine zoom");
                RegressionRequire(WK.WKPageCanGoBack(reopened.Page),"Reopen must restore native back history, not merely reload the last URL");
                host.Back(reopened);await RegressionPage(reopened,first,nonce+"-reopen-a");
                RegressionRequire(WK.WKPageCanGoForward(reopened.Page),"Restored native history must retain its forward item");
                host.Forward(reopened);await RegressionPage(reopened,second,nonce+"-reopen-b");
                CloseTab(items[reopened]);await RegressionWait(()=>reopened.Closed,"reopened history tab close committed");await RegressionSelect(a);
                return "Destroyed tab recovered as a fresh native view with final URL, page zoom and working A/B back-forward history; live DOM/form preservation is not claimed";
            });

            await RegressionCheck(report,"closed-tab-stack-is-bounded",async()=>{
                // Blank pages are deliberate controlled pages here: this tests
                // snapshot lifetime/capacity without adding external requests or
                // spending the fixture's timer delay on every closed record.
                for(var index=0;index<=ClosedTabLimit;index++) {
                    AddTab();var temporary=SelectedTab!;
                    await RegressionWait(()=>!temporary.Loading && temporary.Committed=="about:blank","blank page committed before close");
                    var hwnd=WK.WKViewGetWindow(temporary.View);
                    CloseTab(items[temporary]);
                    await RegressionWait(()=>temporary.Closed,"blank tab close committed");
                    RegressionRequire(temporary.Closed && !NativeWindow.GetClientRect(hwnd,out _),"Each bounded-history input must release its native view");
                }
                RegressionRequire(closedTabs.Count==ClosedTabLimit && ReopenMenuItem.IsEnabled,"Repeated real closes must retain only the bounded recovery capacity");
                var liveCount=BrowserTabs.TabItems.Count;ReopenClosedTab();var recovered=SelectedTab!;
                await RegressionWait(()=>!recovered.Loading && recovered.Committed=="about:blank","recent blank snapshot restored");
                RegressionRequire(BrowserTabs.TabItems.Count==liveCount+1 && closedTabs.Count==ClosedTabLimit-1,"Reopen must consume the newest retained record and create one live tab");
                CloseTab(items[recovered]);await RegressionWait(()=>recovered.Closed,"recovered blank tab close committed");await RegressionSelect(a);
                return "More than the recovery limit of real tab closes released HWNDs, capped retained records and left the newest snapshot restorable";
            });

            EngineTab? interactionTab=null;
            await RegressionCheck(report,"real-script-dialog-results-and-sequencing",async()=>{
                var interactionUrl=Url("/interactions","dialogs");
                AddTab(interactionUrl);interactionTab=SelectedTab!;
                await RegressionPage(interactionTab,interactionUrl,nonce+"-dialogs");
                RegressionRequire(await host!.EvaluateJavaScriptAsync(interactionTab,"1+1")=="2","The native no-gesture evaluation bridge must return a plain JavaScript result before dialog tests");
                var tabCountBeforeAutomaticPopup=BrowserTabs.TabItems.Count;
                var automaticPopup=await host.EvaluateJavaScriptAsync(interactionTab,"window.open('/interaction-child','_blank')===null");
                await Task.Delay(100);
                RegressionRequire(automaticPopup=="true" && BrowserTabs.TabItems.Count==tabCountBeforeAutomaticPopup,"Script evaluation without a user gesture must not create a popup tab");
                var expected=new Queue<(ScriptDialogKind Kind,string Message,ScriptDialogAnswer Answer)>([
                    (ScriptDialogKind.Alert,"reg-alert",new(true)),
                    (ScriptDialogKind.Confirm,"reg-confirm-yes",new(true)),
                    (ScriptDialogKind.Confirm,"reg-confirm-no",new(false)),
                    (ScriptDialogKind.Prompt,"reg-prompt-value",new(true,"typed response")),
                    (ScriptDialogKind.Prompt,"reg-prompt-empty",new(true,"")),
                    (ScriptDialogKind.Prompt,"reg-prompt-cancel",new(false)),
                    (ScriptDialogKind.Alert,"fixture alert",new(true)),
                    (ScriptDialogKind.Confirm,"fixture confirm",new(false)),
                    (ScriptDialogKind.Prompt,"fixture prompt",new(true,"sequence result"))
                ]);
                var observed=0;
                DialogTestResponder=request=>{
                    RegressionRequire(expected.Count>0,"Engine must not create unsolicited additional dialogs");
                    var next=expected.Dequeue();
                    RegressionRequire(request.Tab==interactionTab && request.Kind==next.Kind && request.Message==next.Message,"Dialog must retain its real source tab, kind and message through the UI coordinator");
                    RegressionRequire(request.Origin==origin,"Dialog origin must come from the requesting local page");
                    observed++;return Task.FromResult(next.Answer);
                };
                try {
                    var actual=await host!.EvaluateJavaScriptAsync(interactionTab,"(function(){alert('reg-alert');return JSON.stringify({yes:confirm('reg-confirm-yes'),no:confirm('reg-confirm-no'),value:prompt('reg-prompt-value','default'),empty:prompt('reg-prompt-empty','default'),cancel:prompt('reg-prompt-cancel','default')});})()");
                    using(var values=JsonDocument.Parse(actual)) {
                        var result=values.RootElement;
                        RegressionRequire(result.GetProperty("yes").GetBoolean() && !result.GetProperty("no").GetBoolean(),"Real JavaScript confirm values must distinguish accept from cancel");
                        RegressionRequire(result.GetProperty("value").GetString()=="typed response" && result.GetProperty("empty").GetString()=="" && result.GetProperty("cancel").ValueKind==JsonValueKind.Null,"Real prompt results must distinguish entered text, accepted empty and cancelled null");
                    }
                    var state=await host.EvaluateJavaScriptAsync(interactionTab,"runSequence(); JSON.stringify(window.interactionState)");
                    using(var values=JsonDocument.Parse(state)) {
                        RegressionRequire(values.RootElement.GetProperty("sequence").GetString()=="completed" && !values.RootElement.GetProperty("confirm").GetBoolean() && values.RootElement.GetProperty("prompt").GetString()=="sequence result","Consecutive real dialogs must complete in order and update the fixture DOM state");
                    }
                    RegressionRequire(expected.Count==0 && observed==9,"Every expected real dialog must complete once through the UI responder");
                } finally {DialogTestResponder=null;}
                var backgroundUrl=Url("/interactions","background-dialog");
                AddTab(backgroundUrl);var backgroundDialogTab=SelectedTab!;
                await RegressionPage(backgroundDialogTab,backgroundUrl,nonce+"-background-dialog");
                await RegressionSelect(interactionTab);
                var backgroundAnswered=false;var backgroundPresentations=0;
                DialogTestResponder=request=>{
                    backgroundPresentations++;
                    RegressionRequire(request.Tab==backgroundDialogTab && request.Message=="reg-background-confirm","Background queue must keep the requesting page identity");
                    backgroundAnswered=true;return Task.FromResult(new ScriptDialogAnswer(false));
                };
                try {
                    var evaluation=host!.EvaluateJavaScriptAsync(backgroundDialogTab,"JSON.stringify(confirm('reg-background-confirm'))");
                    await RegressionWait(()=>HasPendingDialog(backgroundDialogTab),"background dialog queued for its own tab");
                    RegressionRequire(SelectedTab==interactionTab && !backgroundAnswered && !host.NativeContentSuppressed,"Background dialog must not steal selection or obscure the active page");
                    await RegressionSelect(backgroundDialogTab);
                    RegressionRequire(await evaluation=="false" && backgroundAnswered,"Selecting the requesting tab must activate and complete its own queued dialog");
                    await RegressionSelect(interactionTab);
                    var cancelledEvaluation=host.EvaluateJavaScriptAsync(backgroundDialogTab,"confirm('reg-background-cancel')");
                    await RegressionWait(()=>HasPendingDialog(backgroundDialogTab),"second background dialog queued before close");
                    CloseTab(items[backgroundDialogTab]);
                    await RegressionWait(()=>backgroundDialogTab.Closed && cancelledEvaluation.IsCompleted,"background queued dialog cancelled by source-tab close");
                    var cancelled=false;try {await cancelledEvaluation;}catch(OperationCanceledException){cancelled=true;}
                    RegressionRequire(cancelled && backgroundPresentations==1 && SelectedTab==interactionTab,"Closing a background tab must cancel its queued dialog without presenting it or stealing selection");
                } finally {DialogTestResponder=null;}
                return "Nine actual engine dialogs confirmed boolean/text/empty/null results and sequencing; a background request stayed queued without stealing focus and completed on its source-tab selection. Responses were automated, not pointer input; no trusted user gesture was simulated";
            });

            await RegressionCheck(report,"pending-dialog-navigation-and-close-cancellation",async()=>{
                await RegressionSelect(interactionTab!);
                async Task ExpectPendingCancellation(bool close) {
                    ScriptDialogRequest? pending=null;
                    var answer=new TaskCompletionSource<ScriptDialogAnswer>(TaskCreationOptions.RunContinuationsAsynchronously);
                    DialogTestResponder=request=>{pending=request;return answer.Task;};
                    try {
                        var evaluation=host!.EvaluateJavaScriptAsync(interactionTab!,"confirm('reg-pending-lifetime')");
                        await RegressionWait(()=>pending!=null,"real pending dialog callback");
                        RegressionRequire(pending!.Tab==interactionTab && !pending.IsCompleted,"Pending dialog must be owned by its still-live source tab");
                        if(close)CloseTab(items[interactionTab!]);
                        else host.Navigate(interactionTab!,Url("/interactions","dialog-navigation"));
                        await RegressionWait(()=>pending.IsCompleted && evaluation.IsCompleted,"dialog listener and evaluation invalidated by "+(close ? "close" : "navigation"));
                        var cancelled=false;
                        try {await evaluation;} catch(OperationCanceledException){cancelled=true;}
                        RegressionRequire(cancelled,"A script invalidated by navigation/close must cancel, not publish a result for the new document");
                        if(close)await RegressionWait(()=>interactionTab!.Closed,"dialog-owning tab close committed");
                        else await RegressionPage(interactionTab!,Url("/interactions","dialog-navigation"),nonce+"-dialog-navigation");
                        // A late test response deliberately arrives only after
                        // cancellation. It must not complete the old listener twice.
                        answer.TrySetResult(new ScriptDialogAnswer(true));await Task.Delay(100);
                    } finally {answer.TrySetResult(new ScriptDialogAnswer(false));DialogTestResponder=null;}
                }
                await ExpectPendingCancellation(false);
                var result=await host!.EvaluateJavaScriptAsync(interactionTab!,"JSON.stringify(window.interactionState.ready)");
                RegressionRequire(result=="true","A page replacing a dialog must remain script-responsive");
                await ExpectPendingCancellation(true);
                await RegressionSelect(a);
                return "Actual pending confirm listeners and script evaluations cancelled on navigation and source-tab close; deliberately late responder answers did not revive old requests";
            });

            await RegressionCheck(report,"renderer-termination-and-explicit-recovery",async()=>{
                var crashUrl=Url("/a","renderer");AddTab(crashUrl);var crashed=SelectedTab!;
                await RegressionPage(crashed,crashUrl,nonce+"-renderer");
                ShowFind();FindBox.Text="WEBKIT_";await RegressionFind(crashed,"WEBKIT_",true);
                host!.Terminate(crashed);
                await RegressionWait(()=>crashed.RendererTerminated,"actual renderer termination callback");
                RegressionRequire(crashed.RendererTerminationReason==2 && !crashed.Loading && crashed.Error!="" && ErrorBar.IsOpen && crashed.FindMatchCount==null,"Requested native termination must produce reasoned recovery UI and invalidate loading/find state");
                RetryClicked(this,null!);await RegressionPage(crashed,crashUrl,nonce+"-renderer");
                RegressionRequire(!crashed.RendererTerminated && !ErrorBar.IsOpen,"Explicit Retry must recover the actual engine page after process termination");
                CloseFind();CloseTab(items[crashed]);await RegressionWait(()=>crashed.Closed,"recovered renderer tab close");
                await RegressionSelect(a);
                // A renderer can serve more than one page. Recover any retained
                // neighbor affected by the same controlled process termination;
                // distinct tab identities do not imply separate renderer processes.
                if(a.RendererTerminated) {
                    var recovery=Url("/a","neighbor-renderer-recovery");host.Navigate(a,recovery);await RegressionPage(a,recovery,nonce+"-neighbor-renderer-recovery");
                }
                return "WKPageTerminate produced a real reasoned callback; chrome/error state stayed usable and explicit Retry restored fresh local JavaScript/timer content. No per-process isolation claim is made";
            });

            await RegressionCheck(report,"native-state-title-notifications-and-idle",async()=>{
                RegressionRequire(System.Runtime.InteropServices.Marshal.SizeOf<WK.PageStateClient>()==184,"Pinned x64 V0 state client must be 184 bytes");
                var stateUrl=Url("/a","state-notification");AddTab(stateUrl);var stateTab=SelectedTab!;
                await RegressionPage(stateTab,stateUrl,nonce+"-state-notification");
                await RegressionWait(()=>!MaintenanceTimerRunning,"maintenance timer stopped after static load");
                var notificationsBefore=host!.StateNotificationCount;
                var title="LIVE_TITLE_"+nonce;
                await host.EvaluateJavaScriptAsync(stateTab,"setTimeout(()=>document.title="+JsonSerializer.Serialize(title)+",800);'scheduled'");
                await RegressionWait(()=>!MaintenanceTimerRunning,"maintenance stopped before late title change");
                await RegressionWait(()=>stateTab.Title==title && Title==title+" — "+SakerBrand.Name,"native title notification into selected chrome");
                RegressionRequire(host.StateNotificationCount>notificationsBefore,"Real title change must arrive through native state notification");
                await RegressionSelect(a);var selectedAddress=AddressBox.Text;
                var backgroundTitle="BACKGROUND_TITLE_"+nonce;
                await host.EvaluateJavaScriptAsync(stateTab,"setTimeout(()=>document.title="+JsonSerializer.Serialize(backgroundTitle)+",800);'scheduled'");
                await RegressionWait(()=>!MaintenanceTimerRunning,"maintenance stopped before background title change");
                await RegressionWait(()=>stateTab.Title==backgroundTitle,"background native title notification");
                RegressionRequire(SelectedTab==a && AddressBox.Text==selectedAddress && items[stateTab].Header.ToString()==backgroundTitle,"Background title notification must update its tab without stealing selection/address");
                await Task.Delay(1000);
                var titles=host.TitleReadCount;var chrome=host.ChromeNotificationCount;var ticks=MaintenanceTickCount;
                await Task.Delay(3000);
                RegressionRequire(host.TitleReadCount==titles && host.ChromeNotificationCount==chrome,"Settled static tabs must not poll native titles or repaint chrome repeatedly");
                RegressionRequire(!MaintenanceTimerRunning && MaintenanceTickCount==ticks,"Settled idle maintenance timer must remain stopped with no ticks");
                CloseTab(items[stateTab]);await RegressionWait(()=>stateTab.Closed,"notification test tab close");
                return $"Actual selected/background document.title changes updated native tab/chrome state with maintenance stopped; settled static interval had no extra title reads/chrome notifications/timer ticks. Power registrations={powerMonitor?.RegistrationCount}; diagnostic writer EcoQoS setter accepted={Log.WriterEcoQoSEnabled} (unsupported fallback allowed; no energy claim)";
            });

            if(arguments.Contains("--regression-https",StringComparer.Ordinal)) {
                await RegressionCheck(report,"external-https",async()=>{
                    AddTab("https://example.com/");var https=SelectedTab!;
                    await RegressionWait(()=>!https.Loading && (https.Error!="" || https.Committed=="https://example.com/"),"HTTPS terminal state",30000);
                    RegressionRequire(https.Error=="","HTTPS failed: "+https.Error);
                    await RegressionWait(()=>https.Title=="Example Domain","HTTPS title");
                    return "Strict engine HTTPS completed; this host is not a pristine-machine test";
                });
            } else report.Checks.Add(new RegressionResult {Name="external-https",Status="skipped",Detail="Offline integration default; use --regression-https for the external network check"});

            report.Final=RegressionSnapshot();
            await RegressionCheck(report,"native-teardown",async ()=>{
                var windows=items.Keys.Where(tab=>!tab.Closed).Select(tab=>WK.WKViewGetWindow(tab.View)).ToArray();
                var container=windows.Length>0 ? NativeWindow.GetParent(windows[0]) : IntPtr.Zero;
                var ownedPowerMonitor=powerMonitor;
                await PrepareRegressionCleanupAsync();
                RegressionRequire(windows.All(hwnd=>!NativeWindow.GetClientRect(hwnd,out _)) && (container==IntPtr.Zero || !NativeWindow.GetClientRect(container,out _)),"All owned native views/container must be destroyed");
                RegressionRequire(ownedPowerMonitor==null || ownedPowerMonitor.RegistrationCount==0,"Window-owned power registrations must be released during teardown");
                return "Native child windows and clipping container released before application shutdown";
            });
            report.Status="passed";
        } catch(Exception error) {
            report.Status="failed";report.Errors.Add(error.ToString());Log.Write("Regression failed: "+error);
            report.Final??=RegressionSnapshot();
            try {await PrepareRegressionCleanupAsync();} catch(Exception cleanupError){report.Errors.Add("Cleanup: "+cleanupError);}
        } finally {
            report.CompletedUtc=DateTimeOffset.UtcNow;
            try {
                if(output!=null) {
                    Directory.CreateDirectory(Path.GetDirectoryName(output)!);
                    var temporary=output+".partial";
                    File.WriteAllText(temporary,JsonSerializer.Serialize(report,new JsonSerializerOptions {WriteIndented=true,PropertyNamingPolicy=JsonNamingPolicy.CamelCase}));
                    File.Move(temporary,output,true);
                }
            } catch(Exception error){Log.Write("Regression report write failed: "+error);}
            if(closing){if(host==null && profile==null && permitWindowClose)ClosePreparedWindow();}
            else RequestWindowClose();
        }
    }

    private async Task PrepareRegressionCleanupAsync()
    {
        if(closing)return;
        SaveSessionSnapshot();windowCloseRequested=true;
        await DrainWindowResourcesForCloseAsync();
        permitWindowClose=true;Cleanup();
    }

    // Separate opt-in, loopback-only workload preparation. It creates real tabs
    // via the same shell path, then leaves them untouched for an external tree
    // sampler. This is neither input automation nor a startup benchmark.
    private async Task RunResourceWorkload(string[] arguments,string outputArgument)
    {
        string? output=null;
        try {
            output=Path.GetFullPath(outputArgument);
            if(File.Exists(output))throw new InvalidOperationException("Resource workload output already exists");
            if(host==null || SelectedTab is not {} initial)throw new InvalidOperationException("Real WebKit host required");
            var uri=new Uri(initial.Pending);
            if(uri.Scheme!="http" || !uri.IsLoopback)throw new InvalidOperationException("Resource workload requires an HTTP loopback fixture");
            var countArgument=arguments.FirstOrDefault(value=>value.StartsWith("--resource-tabs=",StringComparison.Ordinal));
            var tabCount=countArgument==null ? 1 : int.Parse(countArgument["--resource-tabs=".Length..]);
            if(tabCount<1 || tabCount>30)throw new InvalidOperationException("Resource workload supports 1–30 tabs");
            var pages=new List<EngineTab>{initial};
            await RegressionWait(()=>!initial.Loading && initial.Error=="" && initial.Title.Contains("WEBKIT_TIMER_PASS"),"resource initial static page");
            for(var index=1;index<tabCount;index++){
                var url=uri.GetLeftPart(UriPartial.Authority)+"/a?run=resource-tab-"+index;
                AddTab(url);var page=SelectedTab!;pages.Add(page);
                await RegressionWait(()=>!page.Loading && page.Error=="" && page.Title.Contains("WEBKIT_TIMER_PASS"),"resource static tab "+index);
            }
            await RegressionSelect(initial);await Task.Delay(2000);
            Directory.CreateDirectory(Path.GetDirectoryName(output)!);
            File.WriteAllText(output,JsonSerializer.Serialize(new {status="ready",scope="internal-real-engine-static-resource-workload",uiInput=false,processId=Environment.ProcessId,tabCount,readyUtc=DateTimeOffset.UtcNow,holdSeconds=100,tabs=pages.Select(page=>new{page.Id,page.Title,page.Committed}),counters=new{host.PollCount,host.StateNotificationCount,host.TitleReadCount,host.ChromeNotificationCount}},new JsonSerializerOptions{WriteIndented=true}));
            await Task.Delay(100000);
            File.WriteAllText(output+".completed.json",JsonSerializer.Serialize(new {status="completed",completedUtc=DateTimeOffset.UtcNow,counters=new{host.PollCount,host.StateNotificationCount,host.TitleReadCount,host.ChromeNotificationCount}},new JsonSerializerOptions{WriteIndented=true}));
        } catch(Exception error){Log.Write("Resource workload failed: "+error);if(output!=null)File.WriteAllText(output+".error.txt",error.ToString());}
        finally {RequestWindowClose();}
    }

    private async Task RegressionCheck(RegressionReport report,string name,Func<Task<string>> action)
    {
        var result=new RegressionResult {Name=name,Before=RegressionSnapshot()};var watch=Stopwatch.StartNew();
        try {result.Detail=await action();result.Status="passed";Log.Write("Regression PASS "+name);}
        catch(Exception error){result.Status="failed";result.Detail=error.Message;Log.Write("Regression FAIL "+name+": "+error.Message);throw;}
        finally {result.ElapsedMs=watch.ElapsedMilliseconds;result.After=RegressionSnapshot();report.Checks.Add(result);}
    }
    private async Task RegressionSelect(EngineTab tab)
    {
        BrowserTabs.SelectedItem=items[tab];await Task.Delay(100);
        RegressionRequire(SelectedTab==tab && host?.Selected==tab,"XAML and engine selection must agree");
    }
    private static Task RegressionPage(EngineTab tab,string url,string nonce)=>RegressionWait(()=>
        !tab.Closed && !tab.Loading && tab.Error=="" && tab.Committed==url && tab.Title.Contains(nonce) && tab.Title.Contains("WEBKIT_SMOKE_TEST_PASS") && tab.Title.Contains("WEBKIT_TIMER_PASS"),"fresh page "+url);
    private static Task RegressionFind(EngineTab tab,string query,bool found)=>RegressionWait(()=>
        !tab.Closed && tab.FindQuery==query && tab.FindMatchCount.HasValue && tab.FindCompletedRevision==tab.FindRevision && tab.FindResult==(found ? "found" : "not-found"),"engine find "+(found ? "matches" : "no match")+" for "+query);
    private static async Task RegressionWait(Func<bool> predicate,string description,int timeoutMs=15000)
    {
        var watch=Stopwatch.StartNew();while(!predicate()) {if(watch.ElapsedMilliseconds>timeoutMs)throw new TimeoutException(description);await Task.Delay(50);}
    }
    private static void RegressionRequire(bool condition,string message) {if(!condition)throw new InvalidOperationException(message);}
    private object RegressionSnapshot()=>new {
        selectedId=SelectedTab?.Id,address=AddressBox.Text,errorOpen=ErrorBar.IsOpen,tabCount=BrowserTabs.TabItems.Count,
        maintenanceTimerRunning=MaintenanceTimerRunning,maintenanceTicks=MaintenanceTickCount,enginePolls=host?.PollCount,stateNotifications=host?.StateNotificationCount,titleReads=host?.TitleReadCount,chromeNotifications=host?.ChromeNotificationCount,
        power=powerMonitor==null ? null : new {powerMonitor.RegistrationCount,powerMonitor.OnBattery,powerMonitor.SaverEnabled,powerMonitor.DisplayOff,powerMonitor.Minimized},diagnosticWriterEcoQoSSetterAccepted=Log.WriterEcoQoSEnabled,
        findVisible=FindPanel.Visibility==Visibility.Visible,findText=FindBox.Text,findStatus=FindStatus.Text,closedTabCount=closedTabs.Count,
        tabs=items.Keys.Select(tab=>new {tab.Id,tab.Closed,tab.Loading,tab.Stopped,tab.Editing,tab.Title,tab.Committed,tab.Pending,tab.Draft,tab.Error,tab.FailedUrl,tab.FindOpen,tab.FindQuery,tab.FindResult,tab.FindMatchCount,tab.RendererTerminated,tab.RendererTerminationReason,zoom=!tab.Closed && tab.Page!=IntPtr.Zero ? host?.GetZoom(tab) : null,view=tab.View.ToInt64(),page=tab.Page.ToInt64()}).ToArray()
    };
    private sealed class RegressionReport
    {
        public int SchemaVersion {get;set;}=1;
        public string Status {get;set;}="running";
        public string EvidenceScope {get;set;}="internal-engine-control-integration";
        public bool UiInput {get;set;}=false;
        public string Architecture {get;set;}="x64";
        public int ProcessId {get;set;}
        public string AppPath {get;set;}="";
        public string EngineDirectory {get;set;}="";
        public DateTimeOffset StartedUtc {get;set;}
        public DateTimeOffset CompletedUtc {get;set;}
        public object? Initial {get;set;}
        public object? Final {get;set;}
        public List<RegressionResult> Checks {get;set;}=[];
        public List<string> Errors {get;set;}=[];
    }
    private sealed class RegressionResult
    {
        public string Name {get;set;}="";
        public string Status {get;set;}="running";
        public string Detail {get;set;}="";
        public long ElapsedMs {get;set;}
        public object? Before {get;set;}
        public object? After {get;set;}
    }
}
