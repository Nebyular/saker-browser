using SakerBrowser.Extensions;

namespace SakerBrowser;

internal sealed partial class WebKitHost
{
    private static bool publicSuffixInitialized;
    private static ExtensionPublicSuffixNative? publicSuffixNative;
    // Engine construction has already selected/loaded this directory. Keep
    // libpsl's immutable builtin context beside that same process-wide engine.
    internal ExtensionPublicSuffixNative? PublicSuffix
    {
        get{
            if(!publicSuffixInitialized && nativeDirectory!=null){publicSuffixInitialized=true;publicSuffixNative=ExtensionPublicSuffixNative.TryCreate(nativeDirectory);}
            return publicSuffixNative;
        }
    }
}
