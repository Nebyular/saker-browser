using System.Security.Cryptography;
using SakerBrowser.Extensions;

namespace SakerBrowser;

// Explicit copied-build configuration. Existing constructor calls stay OFF.
// DNR is independently selected only for the root/ordinary native route; this
// option does not grant networking to an OOP extension-frame connection.
internal sealed record ExtensionRootPolicyOptions(string ReviewedWebKit2SHA256,bool DeclarativeHeaders=false);
internal sealed partial class WebKitHost
{
    private ExtensionOriginalPolicyStore? extensionOriginalPolicies;
    private ExtensionConnectPolicyNative? extensionConnectPolicy;
    private bool extensionDeclarativeHeadersRequested;
    internal bool SupportsOriginalExtensionPolicy=>!disposed && extensionOriginalPolicies!=null && extensionConnectPolicy!=null;
    internal bool SupportsExtensionDeclarativeHeaders=>SupportsOriginalExtensionPolicy && extensionDeclarativeHeadersRequested && SupportsExtensionNetworkFiltering;
    private void ConfigureOriginalExtensionPolicies(string runtime,ExtensionManager? manager,ExtensionRootPolicyOptions? options)
    {
        if(options==null)return;
        if(manager==null || extensionBridge?.SupportsAuthenticatedOwnedPages!=true)throw new NotSupportedException("Original extension policy requires the admitted native owned-page backend.");
        var expected=options.ReviewedWebKit2SHA256;
        if(expected.Length!=64 || expected.Any(value=>value is not (>= '0' and <= '9') and not (>= 'a' and <= 'f')))throw new ArgumentException("An exact reviewed engine SHA256 is required.");
        using(var input=File.OpenRead(Path.Combine(runtime,"WebKit2.dll"))){if(Convert.ToHexStringLower(SHA256.HashData(input))!=expected)throw new UnauthorizedAccessException("The reviewed original-policy engine differs.");}
        extensionConnectPolicy=ExtensionConnectPolicyNative.TryCreate(nativeModule)??throw new NotSupportedException("The real native CSP checker is unavailable.");
        extensionOriginalPolicies=new(manager);extensionDeclarativeHeadersRequested=options.DeclarativeHeaders;
    }
    internal Task<ExtensionFrameManifestPolicy> ReadOriginalExtensionPolicyAsync(InstalledExtension package,CancellationToken cancellation)
        =>(extensionOriginalPolicies??throw new NotSupportedException("Original extension policy is unavailable.")).ReadAsync(package,cancellation);
    internal bool OriginalExtensionConnectAllowed(string policy,string actualOwnedDocument,Uri destination,bool redirected)
        =>SupportsOriginalExtensionPolicy && extensionConnectPolicy!.Allows(policy,actualOwnedDocument,destination,redirected);
    private void DisposeOriginalExtensionPolicies(){extensionOriginalPolicies?.Dispose();extensionOriginalPolicies=null;extensionConnectPolicy=null;}
}
