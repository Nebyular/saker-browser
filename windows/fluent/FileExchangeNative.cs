using System.Runtime.InteropServices;

namespace SakerBrowser;

// Exact C interfaces at WebKit 325461, separate from UI policy and disk state.
internal static class FileWK
{
    private const string Dll="WebKit2.dll";
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate void OpenPanel(IntPtr page,IntPtr frame,IntPtr parameters,IntPtr listener,IntPtr info);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate void Policy(IntPtr page,IntPtr response,IntPtr listener,IntPtr userData,IntPtr info);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate void BecameDownload(IntPtr page,IntPtr navigation,IntPtr download,IntPtr info);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate void ContextDownload(IntPtr page,IntPtr download,IntPtr info);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] [return:MarshalAs(UnmanagedType.I1)] internal delegate bool Redirect(IntPtr download,IntPtr response,IntPtr request,IntPtr info);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate IntPtr Destination(IntPtr download,IntPtr response,IntPtr suggested,IntPtr info);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate void DataWritten(IntPtr download,long bytes,long total,long expected,IntPtr info);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate void DownloadSignal(IntPtr download,IntPtr info);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate void DownloadFailure(IntPtr download,IntPtr error,IntPtr resumeData,IntPtr info);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate void Cancelled(IntPtr resumeData,IntPtr info);
    [StructLayout(LayoutKind.Sequential)] internal struct NavigationClient {
        internal int Version;internal IntPtr Info;
        [MarshalAs(UnmanagedType.ByValArray,SizeConst=27)] internal IntPtr[] Callbacks;
    }
    [StructLayout(LayoutKind.Sequential)] internal struct DownloadClient {
        internal int Version;internal IntPtr Info;
        [MarshalAs(UnmanagedType.ByValArray,SizeConst=6)] internal IntPtr[] Callbacks;
    }
    [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] internal static extern void WKPageSetPageNavigationClient(IntPtr page,ref NavigationClient client);
    [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] [return:MarshalAs(UnmanagedType.I1)] internal static extern bool WKOpenPanelParametersGetAllowsMultipleFiles(IntPtr parameters);
    [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] [return:MarshalAs(UnmanagedType.I1)] internal static extern bool WKOpenPanelParametersGetAllowsDirectories(IntPtr parameters);
    [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] internal static extern IntPtr WKOpenPanelParametersCopyAcceptedFileExtensions(IntPtr parameters);
    [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] internal static extern IntPtr WKOpenPanelParametersCopyAcceptedMIMETypes(IntPtr parameters);
    [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] internal static extern void WKOpenPanelResultListenerChooseFiles(IntPtr listener,IntPtr urls,IntPtr mimeTypes);
    [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] internal static extern void WKOpenPanelResultListenerCancel(IntPtr listener);
    [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] internal static extern IntPtr WKArrayCreate([In]IntPtr[] values,UIntPtr count);
    [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] internal static extern UIntPtr WKArrayGetSize(IntPtr array);
    [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] internal static extern IntPtr WKArrayGetItemAtIndex(IntPtr array,UIntPtr index);
    [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] internal static extern void WKDownloadSetClient(IntPtr download,ref DownloadClient client);
    [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] internal static extern IntPtr WKDownloadCopyRequest(IntPtr download);
    [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] internal static extern IntPtr WKURLRequestCopyURL(IntPtr request);
    [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] internal static extern IntPtr WKURLRequestCopyHTTPMethod(IntPtr request);
    [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] internal static extern IntPtr WKURLCopyScheme(IntPtr url);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate void BrowserDownloadStarted(IntPtr download,IntPtr info);
    [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] internal static extern IntPtr WKPageStartBrowserDownloadV1(IntPtr page,IntPtr url,IntPtr info,BrowserDownloadStarted callback);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,ExactSpelling=true)] private static extern IntPtr GetModuleHandleW(string name);
    internal static bool SupportsBrowserDownload {
        get{var module=GetModuleHandleW(Dll);return module!=IntPtr.Zero && NativeLibrary.TryGetExport(module,"WKPageStartBrowserDownloadV1",out _);}
    }
    [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] internal static extern IntPtr WKNavigationActionCopyRequest(IntPtr action);
    [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] internal static extern IntPtr WKNavigationActionCopyTargetFrameInfo(IntPtr action);
    [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] internal static extern IntPtr WKNavigationActionCopyExtensionSourceFrameInfoV1(IntPtr action);
    internal static bool SupportsSourceFrameInfo {get{var module=GetModuleHandleW(Dll);return module!=IntPtr.Zero && NativeLibrary.TryGetExport(module,"WKNavigationActionCopyExtensionSourceFrameInfoV1",out _);}}
    [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] [return:MarshalAs(UnmanagedType.I1)] internal static extern bool WKFrameInfoGetIsMainFrame(IntPtr frame);
    [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] [return:MarshalAs(UnmanagedType.I1)] internal static extern bool WKNavigationActionShouldPerformDownload(IntPtr action);
    [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] internal static extern void WKDownloadCancel(IntPtr download,IntPtr info,Cancelled? callback);
    [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] internal static extern IntPtr WKNavigationResponseCopyResponse(IntPtr navigationResponse);
    [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] internal static extern IntPtr WKURLResponseCopyURL(IntPtr response);
    [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] [return:MarshalAs(UnmanagedType.I1)] internal static extern bool WKNavigationResponseCanShowMIMEType(IntPtr navigationResponse);
    [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] [return:MarshalAs(UnmanagedType.I1)] internal static extern bool WKURLResponseIsAttachment(IntPtr response);
    // The pinned C header returns uint32_t, including UINT_MAX for unknown;
    // do not bind this export as the engine's internal 64-bit length type.
    [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] internal static extern uint WKURLResponseGetExpectedContentLength(IntPtr response);
    [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] internal static extern void WKFramePolicyListenerDownload(IntPtr listener);
    [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] internal static extern void WKFramePolicyListenerUse(IntPtr listener);
    [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] internal static extern void WKFramePolicyListenerIgnore(IntPtr listener);
    [DllImport("shell32.dll")] private static extern int SHGetKnownFolderPath(ref Guid folder,uint flags,IntPtr token,out IntPtr path);
    internal static string DownloadsDirectory() {
        var folder=new Guid("374DE290-123F-4565-9164-39C4925E467B");
        Marshal.ThrowExceptionForHR(SHGetKnownFolderPath(ref folder,0,IntPtr.Zero,out var pointer));
        try{return Marshal.PtrToStringUni(pointer)??throw new IOException("Downloads folder unavailable");}finally{Marshal.FreeCoTaskMem(pointer);}
    }
    internal static string[] CopyStrings(IntPtr array) {
        if(array==IntPtr.Zero)return [];
        try {return Enumerable.Range(0,checked((int)WKArrayGetSize(array).ToUInt64())).Select(index=>WK.BorrowedString(WKArrayGetItemAtIndex(array,(UIntPtr)(uint)index))).ToArray();}
        finally{WK.WKRelease(array);}
    }
}
