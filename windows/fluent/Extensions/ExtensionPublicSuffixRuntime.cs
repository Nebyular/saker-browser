using System.Text.Json;

namespace SakerBrowser.Extensions;

internal sealed partial class ExtensionRuntimeCoordinator
{
    private object? DispatchPublicSuffix(Endpoint sender,string method,JsonElement args)
    {
        // Authorize already proves the exact document/creation lifetime. This
        // local-only family is confined to privileged extension pages, matching
        // Firefox; content worlds must message their own background instead.
        if(sender.Role is not ("background" or "popup" or "options") || !bridge.IsCurrentNativeIdentity(sender.NativeCreation))throw new UnauthorizedAccessException("publicSuffix requires a current extension page.");
        var owner=EnabledExtension(sender.Id);
        var granted=manager.HasPermission(owner,"publicSuffix");
        if(method=="publicSuffix.available"){Keys(args);return granted && host.PublicSuffix!=null;}
        if(!granted)throw new UnauthorizedAccessException("The publicSuffix permission is not granted.");
        var service=host.PublicSuffix??throw new PlatformNotSupportedException("The public suffix service is unavailable.");
        return service.Lookup(method["publicSuffix.".Length..],args);
    }
}
