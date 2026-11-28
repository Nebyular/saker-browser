using System.Runtime.InteropServices;
namespace SakerBrowser;

internal static class DocumentHandlingNative
{
    [DllImport("WebKit2.dll",CallingConvention=CallingConvention.Cdecl)] internal static extern IntPtr WKURLResponseCopyMIMEType(IntPtr response);
    [DllImport("WebKit2.dll",CallingConvention=CallingConvention.Cdecl)] internal static extern IntPtr WKNavigationResponseCopyFrameInfo(IntPtr response);
}
