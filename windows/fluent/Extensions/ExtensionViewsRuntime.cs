using System.Text.Json;

namespace SakerBrowser.Extensions;

internal sealed partial class ExtensionRuntimeCoordinator
{
    private object DispatchExtensionViews(Endpoint sender,JsonElement args)
    {
        if(sender.Role is not ("background" or "popup" or "options") || sender.NativeCreation is not {Role:1} native || !bridge.IsCurrentNativeIdentity(native))throw new UnauthorizedAccessException("Views require a current private extension root.");
        _=EnabledExtension(sender.Id);return bridge.ReadPrivateViewInventory(sender.Id,native,sender.DocumentId,args);
    }
}
