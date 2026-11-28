using System.Runtime.InteropServices;
using System.Text;

namespace SakerBrowser;

internal static class WebsiteBrowserIdentity
{
    // Use the same WebKit-family tokens/order as upstream's desktop GLib port.
    // Its Version/60.5 value is a compatibility token, not a Safari product
    // version. Keep our actual Windows platform and Saker product identity;
    // advertising Chromium, Firefox or macOS would select the wrong code paths.
    internal static string DesktopUserAgent =>
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/60.5 Safari/605.1.15 Saker/"+SakerBrand.Version;
}

internal sealed partial class WebKitHost
{
    private static void ConfigureWebsiteBrowserIdentity(EngineTab tab)
    {
        // Change the engine's actual page UA before navigation, so its HTTP
        // headers and navigator.userAgent agree. Privileged provider pages keep
        // their established host identity; no DOM property replacement/injection.
        if(tab.IsExtensionHost)return;
        var value=WK.WKStringCreateWithUTF8CString(Encoding.UTF8.GetBytes(WebsiteBrowserIdentity.DesktopUserAgent+"\0"));
        try{BrowserCompatibilityNative.WKPageSetCustomUserAgent(tab.Page,value);}
        finally{WK.WKRelease(value);}
    }

    private static class BrowserCompatibilityNative
    {
        [DllImport("WebKit2.dll",CallingConvention=CallingConvention.Cdecl)]
        internal static extern void WKPageSetCustomUserAgent(IntPtr page,IntPtr userAgent);
    }
}
