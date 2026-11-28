using System.Runtime.InteropServices;

namespace SakerBrowser;

internal sealed partial class EngineTab
{
    // This records the browser's exact URL intent, not an open native handle.
    // Every reopen must acquire a fresh held object through the UI/NP broker.
    internal string? BrowserFileIntentUrl;
}

internal sealed partial class WebKitHost
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr LoadExplicitFileURL(IntPtr page,IntPtr url);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr BrowserReferenceResult(IntPtr page);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr RestoreBrowserSession(IntPtr page,IntPtr state);
    private LoadExplicitFileURL? loadExplicitFileURL;
    internal string? BrowserFileIntentSnapshot(EngineTab tab,string url)=>BrowserFileIntentForSnapshot(tab,url);
    private string? BrowserFileIntentForSnapshot(EngineTab tab,string url)
    {
        if(!url.StartsWith("file:",StringComparison.OrdinalIgnoreCase))return null;
        if(nativeModule!=IntPtr.Zero && NativeLibrary.TryGetExport(nativeModule,"WKPageCopyBrowserFileIntentURLV1",out var address)){
            var proof=Marshal.GetDelegateForFunctionPointer<BrowserReferenceResult>(address)(tab.Page);
            if(proof!=IntPtr.Zero){
                try{
                    if(WK.WKGetTypeID(proof)==WK.WKStringGetTypeID() && WK.WKStringGetMaximumUTF8CStringSize(proof).ToUInt64()<=3*8192+1
                        && BrowserFileNavigation.IntentFor(url,WK.BorrowedString(proof)) is {} approved){tab.BrowserFileIntentUrl=approved;return approved;}
                }finally{WK.WKRelease(proof);}
            }
            // A live committed URL cannot override the browser's negative
            // proof, including a canceled/replaced file navigation. Deferred
            // records may retain an already captured exact browser intent.
            return tab.DeferredRestoreUrl!=null?BrowserFileNavigation.IntentFor(url,tab.BrowserFileIntentUrl):null;
        }
        // Only browser intent or the native proof above sets this field. A raw
        // committed/pending website URL cannot manufacture a file approval.
        return BrowserFileNavigation.IntentFor(url,tab.BrowserFileIntentUrl);
    }
    private bool LoadBrowserChosenFile(EngineTab tab,IntPtr url)
    {
        ObjectDisposedException.ThrowIf(disposed,this);
        if(loadExplicitFileURL==null){
            if(nativeModule==IntPtr.Zero || !NativeLibrary.TryGetExport(nativeModule,"WKPageLoadExplicitFileURLV1",out var entry))return false;
            loadExplicitFileURL=Marshal.GetDelegateForFunctionPointer<LoadExplicitFileURL>(entry);
        }
        var navigation=loadExplicitFileURL(tab.Page,url);
        // This says only that the native browser-intent entry accepted dispatch;
        // asynchronous grant/commit callbacks still decide whether it can load.
        Log.Write(navigation==IntPtr.Zero?"Browser file navigation was not armed.":"Browser file navigation dispatched; awaiting native grant and commit.");
        if(navigation==IntPtr.Zero)return false;
        // The V1 entry returns +1. Grant/load failures after dispatch use the
        // ordinary callbacks for this exact UI-created navigation.
        WK.WKRelease(navigation);return true;
    }
    private bool BrowserHistoryCommand(EngineTab tab,string entry,Action legacy)
    {
        if(nativeModule==IntPtr.Zero || !NativeLibrary.TryGetExport(nativeModule,entry,out var address)){legacy();return true;}
        var navigation=Marshal.GetDelegateForFunctionPointer<BrowserReferenceResult>(address)(tab.Page);
        if(navigation==IntPtr.Zero){BrowserFileNavigationRejected(tab);return false;}
        WK.WKRelease(navigation);return true;
    }
    private IntPtr CopyBrowserSessionState(EngineTab tab)
    {
        if(nativeModule==IntPtr.Zero || !NativeLibrary.TryGetExport(nativeModule,"WKPageCopySessionStateFromBrowserV1",out var address))
            return WK.WKPageCopySessionState(tab.Page,new IntPtr(1),IntPtr.Zero);
        // This +1 API object carries UI-only file provenance, never renderer or
        // serialized session assertions. ClosedTabSnapshot takes its ownership.
        return Marshal.GetDelegateForFunctionPointer<BrowserReferenceResult>(address)(tab.Page);
    }
    private void RestoreBrowserSessionState(EngineTab tab,IntPtr state)
    {
        if(nativeModule==IntPtr.Zero || !NativeLibrary.TryGetExport(nativeModule,"WKPageRestoreFromSessionStateFromBrowserV1",out var address)){
            WK.WKPageRestoreFromSessionState(tab.Page,state);return;
        }
        var navigation=Marshal.GetDelegateForFunctionPointer<RestoreBrowserSession>(address)(tab.Page,state);
        if(navigation==IntPtr.Zero){BrowserFileNavigationRejected(tab);return;}
        WK.WKRelease(navigation);
    }
    private void BrowserFileNavigationRejected(EngineTab tab)
    {
        tab.Loading=false;tab.Stopped=true;tab.Editing=false;tab.FailedUrl="";
        tab.Error="This navigation could not be reopened securely. To open a local file, enter its address or choose Open file.";
        changed(tab);
    }
}
