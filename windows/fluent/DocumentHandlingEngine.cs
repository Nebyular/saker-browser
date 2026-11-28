namespace SakerBrowser;

internal sealed partial class WebKitHost
{
    private static bool DownloadOrdinaryPDFResponse(EngineTab tab,IntPtr navigationResponse,IntPtr response)
    {
        if(tab.IsExtensionHost)return false;
        var mime=WK.TakeString(DocumentHandlingNative.WKURLResponseCopyMIMEType(response));
        if(!mime.Equals("application/pdf",StringComparison.OrdinalIgnoreCase) && !mime.Equals("text/pdf",StringComparison.OrdinalIgnoreCase))return false;
        var frame=DocumentHandlingNative.WKNavigationResponseCopyFrameInfo(navigationResponse);
        try {
            // This pin has PDF_PLUGIN=0. Force the ordinary main navigation
            // through the real download broker even if a generic MIME query
            // claims it is displayable. No extension/private page is rerouted,
            // and registered Windows opening retains its separate consent.
            return frame!=IntPtr.Zero && FileWK.WKFrameInfoGetIsMainFrame(frame);
        }finally{if(frame!=IntPtr.Zero)WK.WKRelease(frame);}
    }
}
