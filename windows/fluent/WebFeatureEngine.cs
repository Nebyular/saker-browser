using System.Runtime.InteropServices;
using System.Text;

namespace SakerBrowser;

// Features this WebKit build contains but leaves off, and storage that keeps
// embedded sites apart, for every page.
internal sealed partial class WebKitHost
{
    // An embedded site gets its own temporary storage on each site, not what it
    // saved when it was open itself.
    private const uint BlockThirdPartyStorage=1;
    private static readonly string[] WebFeatures=["StorageAPIEnabled","StorageAPIEstimateEnabled"];

    // Pages follow the window's light or dark theme (prefers-color-scheme). The
    // engine doesn't read it from Windows and starts each page process light, so
    // a dark window repeats it for every load.
    private bool darkPages;
    internal void SetDarkPages(bool dark)
    {
        if(disposed || darkPages==dark)return;
        darkPages=dark;foreach(var tab in tabs)if(!tab.Closed && tab.Page!=IntPtr.Zero)WKPageSetUseDarkAppearanceForTesting(tab.Page,dark);
    }
    private void ApplyDarkPage(EngineTab tab){if(darkPages && !tab.Closed && tab.Page!=IntPtr.Zero)WKPageSetUseDarkAppearanceForTesting(tab.Page,true);}

    private void ConfigureWebFeatures()
    {
        WKPreferencesSetStorageBlockingPolicy(preferences,BlockThirdPartyStorage);
        foreach(var feature in WebFeatures){
            var name=WK.WKStringCreateWithUTF8CString(Encoding.UTF8.GetBytes(feature+"\0"));
            try{WK.WKPreferencesSetExperimentalFeatureForKey(preferences,true,name);}finally{WK.WKRelease(name);}
        }
    }
    [DllImport("WebKit2.dll",CallingConvention=CallingConvention.Cdecl)] private static extern void WKPageSetUseDarkAppearanceForTesting(IntPtr page,[MarshalAs(UnmanagedType.I1)] bool dark);
    [DllImport("WebKit2.dll",CallingConvention=CallingConvention.Cdecl)] private static extern void WKPreferencesSetStorageBlockingPolicy(IntPtr preferences,uint policy);
}
