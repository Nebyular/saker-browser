namespace SakerBrowser;

internal sealed partial class WebKitHost
{
    // State is the borrowed native session of a held restore; Url is the address
    // that the held work loads, if known.
    private sealed record StartupNavigation(IntPtr Page,Action Start,Action<string> Reject,IntPtr State,string? Url);
    private readonly Dictionary<EngineTab,StartupNavigation> startupNavigations=[];
    private bool startupProtectionPending,startupProtectionDisposed;
    internal bool StartupProtectionPending=>startupProtectionPending;
    internal bool IsWaitingForExtensionProtection(EngineTab tab)=>startupNavigations.ContainsKey(tab);
    // The engine refused to retire this tab's page (S1). It may stay open only
    // without a document: nothing committed, and its load is held or none runs.
    // Navigate holds and the navigation policy refuses its loads; Apply changes
    // then discards it like any waiting tab.
    private bool Unretired(EngineTab tab)=>extensionBridge?.IsUnretired(tab.Page)==true;
    internal bool HoldsUnretiredTabs=>tabs.Any(tab=>!tab.Closed && Unretired(tab));
    internal bool IsUnretiredTab(EngineTab tab)=>!tab.Closed && Unretired(tab);
    private void RefreshUnretiredPage(IntPtr page){if(tabs.FirstOrDefault(value=>!value.Closed && value.Page==page) is {} tab)changed(tab);}
    internal const string UnretiredRestartText="Restart Saker to finish the extension changes. This tab can't load pages until then.";
    private bool HoldUnretiredPage(IntPtr page)
    {
        var tab=tabs.FirstOrDefault(value=>!value.Closed && value.Page==page);
        if(tab==null || tab.IsExtensionHost)return false;
        // Any load that is not held could commit under the old binding, also one
        // the page started that is not reported yet: stop it (flags first, as the
        // engine may report the cancel at once). A page with a document, or one
        // whose load was running, makes the plan fail (restart). A held tab's
        // document can also have a load running that the page started (X5): stop
        // it too. Its held state stays; the failure callback ignores held tabs,
        // so the cancel does not end the hold or show an error.
        var held=startupNavigations.ContainsKey(tab);var running=tab.Loading && !held;
        if(!held){tab.Loading=false;tab.Stopped=true;}
        WK.WKPageStopLoading(tab.Page);
        if(running || tab.Committed!=""){if(!held)tab.Error=UnretiredRestartText;changed(tab);return false;}
        changed(tab);return true;
    }
    // OF3, project decision (c): a page the engine could not retire that still got
    // a document is closed, only that tab; the plan stays in place. The close is
    // queued, never run inside the engine callback. The window removes the tab
    // without keeping it for "reopen closed tab"; without a window it is closed here.
    internal Action<EngineTab>? CloseRefusedTab;
    private readonly HashSet<EngineTab> refusedTabCloses=[];
    private void QueueRefusedTabClose(EngineTab tab)
    {
        if(!refusedTabCloses.Add(tab))return; // A second late commit: one close.
        if(Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread()?.TryEnqueue(()=>RunRefusedTabClose(tab))!=true){
            refusedTabCloses.Remove(tab);Log.Write("Refused page close could not be queued tab="+tab.Id);
        }
    }
    private void RunRefusedTabClose(EngineTab tab)
    {
        refusedTabCloses.Remove(tab);
        // Closed by the user or by Apply changes meanwhile (its page is then no
        // longer marked), or the browser is closing.
        if(disposed || startupProtectionDisposed || tab.Closed || !Unretired(tab))return;
        Log.Write("Closing a tab whose page loaded under the old extension setup tab="+tab.Id);
        if(CloseRefusedTab is {} close)close(tab);else CloseTab(tab);
    }
    // What an extension recycle must load again: the address of a held or failed
    // load. The committed address is restored without it.
    private string? UnfinishedUrl(EngineTab tab)
    {
        if(!tab.ResourceDiscardPending)return null;
        var url=startupNavigations.TryGetValue(tab,out var held)?held.Url
            :tab.Error!="" && Uri.TryCreate(tab.FailedUrl,UriKind.Absolute,out var uri) && uri.Scheme is "http" or "https" && uri.UserInfo.Length==0?tab.FailedUrl:null;
        return url==tab.Committed?null:url;
    }
    // The reason that the window shows for waiting tabs changed.
    internal void RefreshWaitingTabs(){foreach(var tab in startupNavigations.Keys.ToArray())if(!tab.Closed)changed(tab);}
    private bool HoldStartupNavigation(EngineTab tab,Action start,string? url=null)
    {
        if(!DeferStartupNavigation(tab,start,reason=>{
            if(disposed||tab.Closed)return;
            tab.Loading=false;tab.Stopped=true;tab.Error=reason;tab.FailedUrl=tab.Pending;changed(tab);
        },url:url))return false;
        tab.Editing=false;tab.Stopped=false;tab.Loading=true;tab.Error="";changed(tab);return true;
    }

    // Root calls on the owning UI thread after reconciling current package,
    // background epoch, parser and published native blocking-listener facts.
    internal void SetStartupProtectionPending(bool pending)
    {
        if(startupProtectionDisposed)return;
        if(startupProtectionPending==pending)return;
        startupProtectionPending=pending;
        if(pending)return;
        foreach(var pair in startupNavigations.ToArray()){
            // Remove before invoking native work: it can reenter navigation,
            // configuration invalidation or tab close. A new gate stops draining.
            if(startupProtectionPending||startupProtectionDisposed)break;
            if(Unretired(pair.Key) || !startupNavigations.Remove(pair.Key,out var work))continue;
            var tab=pair.Key;
            if(disposed||tab.Closed||tab.Page!=work.Page||tab.RendererTerminated){work.Reject("The page stopped loading while your extensions were starting.");continue;}
            try{work.Start();}catch(Exception error){work.Reject("Deferred navigation failed: "+error.GetType().Name);}
        }
    }
    // Call before any ordinary HTTP(S) native navigation/restore/history/reload.
    // Actions capture the actual URL or retained session-state object; they must
    // recheck their command-specific state when run. No guessed history URL is
    // substituted. Private extension pages use the initialization bypass.
    internal bool DeferStartupNavigation(EngineTab tab,Action start,Action<string> reject,IntPtr state=default,string? url=null)
    {
        if(tab.IsExtensionHost||!startupProtectionPending && !Unretired(tab))return false;
        if(startupProtectionDisposed||disposed||tab.Closed){reject("The browser tab has closed.");return true;}
        CancelStartupNavigation(tab,"A newer navigation replaced the pending request.");
        if(startupNavigations.Count>=512){reject("Too many pages are waiting for your extensions to start.");return true;}
        startupNavigations.Add(tab,new(tab.Page,start,reject,state,url));
        Log.Write("Navigation waiting for extension request protection tab="+tab.Id);return true;
    }
    // Root uses this on Stop, newer navigation, tab close and renderer loss.
    // Session-restore rejection callbacks release their retained native state.
    internal void CancelStartupNavigation(EngineTab tab,string reason)
    {
        if(startupNavigations.Remove(tab,out var work))work.Reject(reason);
    }
    internal void DisposeStartupProtection()
    {
        if(startupProtectionDisposed)return;startupProtectionDisposed=true;
        foreach(var tab in startupNavigations.Keys.ToArray())CancelStartupNavigation(tab,"The browser closed before extension protection became ready.");
    }
}
