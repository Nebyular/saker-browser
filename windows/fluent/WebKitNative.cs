using System;
using System.Runtime.InteropServices;
using System.Text;

namespace SakerBrowser;

// Deliberately narrow binding to the pinned Windows WebKit C API, not WebView2.
internal static class WK
{
    private const string Dll = "WebKit2.dll";
    // Pinned WKPage.h: error precedes opaque context; callback is Cdecl.
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate void ForceRepaintReturned(IntPtr error,IntPtr context);
    [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] internal static extern void WKPageForceRepaint(IntPtr page,IntPtr context,ForceRepaintReturned callback);
    [StructLayout(LayoutKind.Sequential)] internal struct Rect { public int Left, Top, Right, Bottom; }
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate void NavigationFailed(IntPtr page, IntPtr navigation, IntPtr error, IntPtr userData, IntPtr clientInfo);
    [StructLayout(LayoutKind.Sequential)] internal struct NavigationClient {
        public int Version; public IntPtr ClientInfo;
        // Pinned V1 preserves V0's21 slots and appends termination(reason) at21.
        [MarshalAs(UnmanagedType.ByValArray, SizeConst=22)] public IntPtr[] Callbacks;
    }
    [DllImport(Dll, CallingConvention=CallingConvention.Cdecl)] internal static extern void WKPageSetPageNavigationClient(IntPtr page, ref NavigationClient client);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate void StateChanged(IntPtr clientInfo);
    [StructLayout(LayoutKind.Sequential)] internal struct PageStateClient {
        public int Version; public IntPtr ClientInfo;
        // Pinned WKPageStateClientV0: base16 +21 callback pointers=184 bytes x64.
        // Unlike navigation/UI callbacks these receive ONLY clientInfo.
        [MarshalAs(UnmanagedType.ByValArray,SizeConst=21)] public IntPtr[] Callbacks;
    }
    [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] internal static extern void WKPageSetPageStateClient(IntPtr page,ref PageStateClient client);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate void TakeFocus(IntPtr page,uint direction,IntPtr clientInfo);
    [StructLayout(LayoutKind.Sequential)] internal struct UIClient {
        public int Version; public IntPtr ClientInfo;
        // Exact pinned V7: base16 +64 pointers=528 bytes x64. takeFocus remains3;
        // create57, alert58, confirm59, prompt60, async beforeunload62.
        [MarshalAs(UnmanagedType.ByValArray,SizeConst=64)] public IntPtr[] Callbacks;
    }
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate void PageSignal(IntPtr page,IntPtr clientInfo);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate void ProcessTerminated(IntPtr page,uint reason,IntPtr clientInfo);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate IntPtr CreatePage(IntPtr page,IntPtr configuration,IntPtr action,IntPtr features,IntPtr clientInfo);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate void ScriptDialog(IntPtr page,IntPtr message,IntPtr frame,IntPtr origin,IntPtr listener,IntPtr clientInfo);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate void ScriptPrompt(IntPtr page,IntPtr message,IntPtr defaultText,IntPtr frame,IntPtr origin,IntPtr listener,IntPtr clientInfo);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate void BeforeUnload(IntPtr page,IntPtr message,IntPtr frame,IntPtr listener,IntPtr clientInfo);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate void JavaScriptEvaluated(IntPtr value,IntPtr error,IntPtr context);
    [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] internal static extern IntPtr WKRetain(IntPtr value);
    [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] [return:MarshalAs(UnmanagedType.I1)] internal static extern bool WKPageTryClose(IntPtr page);
    [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] internal static extern void WKPageTerminate(IntPtr page);
    [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] [return:MarshalAs(UnmanagedType.I1)] internal static extern bool WKNavigationActionHasUnconsumedUserGesture(IntPtr action);
    [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] internal static extern IntPtr WKSecurityOriginCopyToString(IntPtr origin);
    [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] internal static extern IntPtr WKFrameCreateFrameInfo(IntPtr frame);
    [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] internal static extern IntPtr WKFrameInfoCopySecurityOrigin(IntPtr frameInfo);
    [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] internal static extern void WKPageRunJavaScriptAlertResultListenerCall(IntPtr listener);
    [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] internal static extern void WKPageRunJavaScriptConfirmResultListenerCall(IntPtr listener,[MarshalAs(UnmanagedType.I1)] bool result);
    [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] internal static extern void WKPageRunJavaScriptPromptResultListenerCall(IntPtr listener,IntPtr result);
    [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] internal static extern void WKPageRunBeforeUnloadConfirmPanelResultListenerCall(IntPtr listener,[MarshalAs(UnmanagedType.I1)] bool result);
    [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] internal static extern void WKPageCallAsyncJavaScriptWithoutUserGesture(IntPtr page,IntPtr script,IntPtr arguments,IntPtr frame,IntPtr context,JavaScriptEvaluated callback);
    [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] internal static extern IntPtr WKDictionaryCreate(IntPtr keys,IntPtr values,UIntPtr count);
    [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] internal static extern uint WKGetTypeID(IntPtr value);
    [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] internal static extern uint WKStringGetTypeID();
    [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] internal static extern void WKPageSetPageUIClient(IntPtr page,ref UIClient client);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate void FindFound(IntPtr page,IntPtr query,uint matchCount,IntPtr clientInfo);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate void FindMissing(IntPtr page,IntPtr query,IntPtr clientInfo);
    [StructLayout(LayoutKind.Sequential)] internal struct FindClient {
        public int Version; public IntPtr ClientInfo;
        // WKPageFindClientV0: base16 + three callback pointers =40 bytes on x64.
        public IntPtr DidFindString,DidFailToFindString,DidCountStringMatches;
    }
    internal const uint FindCaseInsensitive=1,FindBackwards=1<<3,FindWrapAround=1<<4,FindShowIndicator=1<<6,FindShowHighlight=1<<7;
    [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] internal static extern void WKPageSetPageFindClient(IntPtr page,ref FindClient client);
    [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] internal static extern void WKPageFindString(IntPtr page,IntPtr query,uint options,uint maxMatchCount);
    [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] internal static extern void WKPageCountStringMatches(IntPtr page,IntPtr query,uint options,uint maxMatchCount);
    [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] internal static extern void WKPageHideFindUI(IntPtr page);
    [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] internal static extern IntPtr WKStringCreateWithUTF8CString(byte[] value);
    [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] internal static extern double WKPageGetPageZoomFactor(IntPtr page);
    [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] internal static extern void WKPageSetPageZoomFactor(IntPtr page,double factor);
    // Null filter is intentionally passed as a raw function pointer: no managed
    // filter delegate is required. Context bit1 selects WKSessionState (not the
    // legacy WKData compatibility result) at the exact pinned implementation.
    [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] internal static extern IntPtr WKPageCopySessionState(IntPtr page,IntPtr context,IntPtr filter);
    [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] internal static extern void WKPageRestoreFromSessionState(IntPtr page,IntPtr state);
    [DllImport(Dll, CallingConvention=CallingConvention.Cdecl)] internal static extern int WKErrorGetErrorCode(IntPtr error);
    [DllImport(Dll, CallingConvention=CallingConvention.Cdecl)] internal static extern IntPtr WKErrorCopyLocalizedDescription(IntPtr error);
    [DllImport(Dll, CallingConvention=CallingConvention.Cdecl)] internal static extern IntPtr WKErrorCopyDomain(IntPtr error);
    [DllImport(Dll, CallingConvention=CallingConvention.Cdecl)] internal static extern IntPtr WKContextConfigurationCreate();
    [DllImport(Dll, CallingConvention=CallingConvention.Cdecl)] internal static extern IntPtr WKContextCreateWithConfiguration(IntPtr config);
    [DllImport(Dll, CallingConvention=CallingConvention.Cdecl)] internal static extern IntPtr WKWebsiteDataStoreConfigurationCreate();
    [DllImport(Dll, CallingConvention=CallingConvention.Cdecl)] internal static extern IntPtr WKWebsiteDataStoreCreateWithConfiguration(IntPtr config);
    [DllImport(Dll, CallingConvention=CallingConvention.Cdecl)] internal static extern IntPtr WKPreferencesCreate();
    [DllImport(Dll, CallingConvention=CallingConvention.Cdecl)] internal static extern void WKPreferencesSetExperimentalFeatureForKey(IntPtr preferences,[MarshalAs(UnmanagedType.I1)] bool enabled,IntPtr key);
    [DllImport(Dll, CallingConvention=CallingConvention.Cdecl)] internal static extern IntPtr WKPageConfigurationCreate();
    [DllImport(Dll, CallingConvention=CallingConvention.Cdecl)] internal static extern void WKPageConfigurationSetContext(IntPtr config, IntPtr context);
    [DllImport(Dll, CallingConvention=CallingConvention.Cdecl)] internal static extern void WKPageConfigurationSetWebsiteDataStore(IntPtr config, IntPtr store);
    [DllImport(Dll, CallingConvention=CallingConvention.Cdecl)] internal static extern void WKPageConfigurationSetPreferences(IntPtr config, IntPtr preferences);
    [DllImport(Dll, CallingConvention=CallingConvention.Cdecl)] internal static extern IntPtr WKViewCreate(Rect rect, IntPtr config, IntPtr parent);
    [DllImport(Dll, CallingConvention=CallingConvention.Cdecl)] internal static extern IntPtr WKViewCreateWithOffscreenRenderingV1(Rect rect, IntPtr config, IntPtr parent);
    [DllImport(Dll, CallingConvention=CallingConvention.Cdecl)] internal static extern void WKViewSetIsInWindow(IntPtr view, [MarshalAs(UnmanagedType.I1)] bool inWindow);
    [DllImport(Dll, CallingConvention=CallingConvention.Cdecl)] internal static extern IntPtr WKViewGetPage(IntPtr view);
    [DllImport(Dll, CallingConvention=CallingConvention.Cdecl)] internal static extern IntPtr WKURLCreateWithUTF8CString(byte[] url);
    [DllImport(Dll, CallingConvention=CallingConvention.Cdecl)] internal static extern void WKPageLoadURL(IntPtr page, IntPtr url);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate void SameDocumentChanged(IntPtr page,IntPtr navigation,int type,IntPtr userData,IntPtr clientInfo);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate void NavigationChanged(IntPtr page, IntPtr navigation, IntPtr userData, IntPtr clientInfo);
    [DllImport(Dll, CallingConvention=CallingConvention.Cdecl)] internal static extern void WKPageGoBack(IntPtr page);
    [DllImport(Dll, CallingConvention=CallingConvention.Cdecl)] internal static extern void WKPageGoForward(IntPtr page);
    [DllImport(Dll, CallingConvention=CallingConvention.Cdecl)] internal static extern void WKPageReload(IntPtr page);
    [DllImport(Dll, CallingConvention=CallingConvention.Cdecl)] internal static extern void WKPageStopLoading(IntPtr page);
    [DllImport(Dll, CallingConvention=CallingConvention.Cdecl)] [return:MarshalAs(UnmanagedType.I1)] internal static extern bool WKPageCanGoBack(IntPtr page);
    [DllImport(Dll, CallingConvention=CallingConvention.Cdecl)] [return:MarshalAs(UnmanagedType.I1)] internal static extern bool WKPageCanGoForward(IntPtr page);
    [DllImport(Dll, CallingConvention=CallingConvention.Cdecl)] internal static extern double WKPageGetEstimatedProgress(IntPtr page);
    [DllImport(Dll, CallingConvention=CallingConvention.Cdecl)] internal static extern IntPtr WKPageCopyActiveURL(IntPtr page);
    [DllImport(Dll, CallingConvention=CallingConvention.Cdecl)] internal static extern IntPtr WKPageCopyCommittedURL(IntPtr page);
    [DllImport(Dll, CallingConvention=CallingConvention.Cdecl)] internal static extern IntPtr WKURLCopyString(IntPtr url);
    [DllImport(Dll, CallingConvention=CallingConvention.Cdecl)] internal static extern void WKPageSetCustomBackingScaleFactor(IntPtr page, double factor);
    [DllImport("user32.dll")] internal static extern bool ShowWindow(IntPtr window, int command);
    [DllImport("user32.dll")] internal static extern bool DestroyWindow(IntPtr window);
    [DllImport("user32.dll")] internal static extern IntPtr SetFocus(IntPtr window);
    [DllImport("user32.dll")] internal static extern uint GetDpiForWindow(IntPtr window);
    [DllImport(Dll, CallingConvention=CallingConvention.Cdecl)] internal static extern IntPtr WKPageCopyTitle(IntPtr page);
    [DllImport(Dll, CallingConvention=CallingConvention.Cdecl)] internal static extern UIntPtr WKStringGetMaximumUTF8CStringSize(IntPtr value);
    [DllImport(Dll, CallingConvention=CallingConvention.Cdecl)] internal static extern UIntPtr WKStringGetUTF8CString(IntPtr value, byte[] buffer, UIntPtr size);
    [DllImport(Dll, CallingConvention=CallingConvention.Cdecl)] internal static extern void WKRelease(IntPtr value);
    [DllImport("user32.dll")] internal static extern bool MoveWindow(IntPtr window, int x, int y, int width, int height, bool repaint);
    [DllImport(Dll, CallingConvention=CallingConvention.Cdecl)] internal static extern IntPtr WKViewGetWindow(IntPtr view);
    internal static string TakeString(IntPtr value)
    {
        if(value==IntPtr.Zero) return "";
        try { return BorrowedString(value); } finally { WKRelease(value); }
    }
    internal static string BorrowedString(IntPtr value)
    {
        // Callback parameters are borrowed for the callback lifetime: copy their
        // text immediately and never release the native callback's WKStringRef.
        if(value==IntPtr.Zero)return "";
        var size=WKStringGetMaximumUTF8CStringSize(value);
        var bytes=new byte[checked((int)size.ToUInt64())];
        WKStringGetUTF8CString(value,bytes,size);
        return Encoding.UTF8.GetString(bytes).TrimEnd('\0');
    }
    internal static string CommittedUrl(IntPtr page) { return TakeUrl(WKPageCopyCommittedURL(page)); }
    private static string TakeUrl(IntPtr url)
    {
        if(url==IntPtr.Zero) return "";
        try { return TakeString(WKURLCopyString(url)); } finally { WKRelease(url); }
    }
    internal static string ActiveUrl(IntPtr page)
    {
        var url=WKPageCopyActiveURL(page);
        if(url==IntPtr.Zero) return "";
        try { return TakeString(WKURLCopyString(url)); } finally { WKRelease(url); }
    }
}

