using System.Runtime.InteropServices;

namespace SakerBrowser;

internal sealed partial class EngineTab
{
    // Root both delegates until the client is detached and the view destroyed.
    internal WK.StateChanged? StateChangedCallback,TitleChangedCallback;
    internal bool TitleNeedsRefresh;
}

internal sealed partial class WebKitHost
{
    private readonly HashSet<EngineTab> dirtyStateTabs=[];
    private bool polling;
    internal Action? ActivityChanged;
    internal long PollCount {get;private set;}
    internal long StateNotificationCount {get;private set;}
    internal long TitleReadCount {get;private set;}
    internal long ChromeNotificationCount {get;private set;}

    // Loading retains a conservative maintenance lane. Native state callbacks
    // carry progress/title updates; settled pages need no periodic native reads.
    // The shell separately includes its active dialogs/close negotiation.
    internal bool NeedsMaintenance=>!disposed && (dirtyStateTabs.Count!=0
        || tabs.Any(tab=>!tab.Closed && (tab.Loading || tab.ActiveFind!=null))
        || evaluations.Any(pair=>ReferenceEquals(pair.Value.Host,this)));

    private void AttachStateClient(EngineTab tab)
    {
        if(Marshal.SizeOf<WK.PageStateClient>()!=184)
            throw new PlatformNotSupportedException("The pinned page-state ABI requires the validated x64 layout");
        tab.StateChangedCallback=_=>Safe(tab,()=>MarkStateChanged(tab,false));
        tab.TitleChangedCallback=_=>Safe(tab,()=>MarkStateChanged(tab,true));
        var callbacks=new IntPtr[21];
        var ordinary=Marshal.GetFunctionPointerForDelegate(tab.StateChangedCallback);
        // Only did-change slots: loading1/title3/activeURL5/secure7/progress9,
        // back11/forward13/network15/certificate17/responsive19/processSwap20.
        foreach(var slot in new[]{1,5,7,9,11,13,15,17,19,20})callbacks[slot]=ordinary;
        callbacks[3]=Marshal.GetFunctionPointerForDelegate(tab.TitleChangedCallback);
        var client=new WK.PageStateClient {Version=0,Callbacks=callbacks};
        WK.WKPageSetPageStateClient(tab.Page,ref client);
        // A supplied related-page configuration may already have a title before
        // this observer is installed. Read once, then only on title changes.
        MarkStateChanged(tab,true);
    }

    private void MarkStateChanged(EngineTab tab,bool titleChanged)
    {
        if(disposed || tab.Closed)return;
        StateNotificationCount++;
        tab.TitleNeedsRefresh|=titleChanged;
        dirtyStateTabs.Add(tab);
        // Never query/repaint synchronously inside PageLoadState's transaction.
        // The shell schedules one dispatcher drain for a burst of callbacks.
        ActivityChanged?.Invoke();
    }

    private void DrainStateNotifications()
    {
        if(dirtyStateTabs.Count==0)return;
        foreach(var tab in dirtyStateTabs.ToArray()) {
            dirtyStateTabs.Remove(tab);
            if(tab.Closed || tab.Page==IntPtr.Zero)continue;
            Safe(tab,()=> {
                // The refused document of an unretired page gives the tab no title (OF10).
                if(tab.TitleNeedsRefresh && tab.DeferredRestoreUrl==null && !Unretired(tab)) {
                    tab.TitleNeedsRefresh=false;TitleReadCount++;
                    var title=WK.TakeString(WK.WKPageCopyTitle(tab.Page));
                    // Before a first page, or when it can't be loaded: the title the tab was saved with, or its address.
                    if(title=="")title=tab.Committed!=""?Fallback(tab.Committed):tab.Title is "" or "New tab"?Fallback(RecoverableUrl(tab)):tab.Title;
                    if(title!=tab.Title) {
                        tab.Title=title;Log.Write("Page title updated tab="+tab.Id);
                        Log.Write("Native parent "+NativeWindow.Describe(window));
                        Log.Write("Native container "+NativeWindow.Describe(container));
                        Log.Write("Native page "+NativeWindow.Describe(WK.WKViewGetWindow(tab.View)));
                        var sibling=NativeWindow.GetWindow(container,0);
                        for(var count=0;sibling!=IntPtr.Zero && count<8;count++,sibling=NativeWindow.GetWindow(sibling,2))Log.Write("Native sibling "+NativeWindow.Describe(sibling));
                        // WC accelerated views discard their GDI backing store.
                        // Forcing WM_PAINT there can cover a GPU frame in black.
                        if(tab.UsesOffscreenRendering)NativeWindow.RedrawWindow(WK.WKViewGetWindow(tab.View),IntPtr.Zero,IntPtr.Zero,0x1|0x4|0x80|0x100);
                    }
                }
                changed(tab);
            });
        }
    }

    private static void DetachStateClient(EngineTab tab)
    {
        var empty=new WK.PageStateClient {Version=0,Callbacks=new IntPtr[21]};
        WK.WKPageSetPageStateClient(tab.Page,ref empty);
    }
}
