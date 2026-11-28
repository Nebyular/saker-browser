using System.Runtime.InteropServices;

namespace SakerBrowser;

internal static class SiteInformationNative
{
    [DllImport("WebKit2.dll",CallingConvention=CallingConvention.Cdecl)] internal static extern IntPtr WKPageCopyBrowserConnectionInfoV1(IntPtr page);
}
