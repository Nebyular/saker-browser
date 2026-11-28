using System.Runtime.InteropServices;

namespace SakerBrowser;

internal static class ResourceWK
{
    // WKPagePrivate.h at325461: uint32 media state, including playback plus
    // active AND muted capture devices. No suspend/resume C export exists here.
    [DllImport("WebKit2.dll",CallingConvention=CallingConvention.Cdecl)] internal static extern uint WKPageGetMediaState(IntPtr page);
}
