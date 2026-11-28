using System.Runtime.InteropServices;
namespace SakerBrowser;

internal static class BrowserPrintingNative
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate void PDFCompleted(IntPtr borrowedData,uint status,IntPtr context);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate void PrintFrame(IntPtr page,IntPtr frame,IntPtr context);
    [DllImport("WebKit2.dll",CallingConvention=CallingConvention.Cdecl)] internal static extern void WKPageCreateBrowserPDFV1(IntPtr page,IntPtr frame,float width,float height,uint first,uint count,PDFCompleted callback,IntPtr context);
    [DllImport("WebKit2.dll",CallingConvention=CallingConvention.Cdecl)] internal static extern void WKPageCancelBrowserPDFV1(IntPtr page);
    [DllImport("WebKit2.dll",CallingConvention=CallingConvention.Cdecl)] internal static extern UIntPtr WKDataGetSize(IntPtr data);
    [DllImport("WebKit2.dll",CallingConvention=CallingConvention.Cdecl)] internal static extern IntPtr WKDataGetBytes(IntPtr data);
}
