using System.Text.Json;

namespace SakerBrowser.Extensions;

internal sealed partial class ExtensionRuntimeCoordinator
{
    private object ReadActionUserSettings(Endpoint sender,JsonElement args)
    {
        Keys(args);
        if(!actionsAttached || sender.Role is not ("background" or "popup" or "options") || sender.NativeCreation?.Role!=1
            || !bridge.IsCurrentNativeIdentity(sender.NativeCreation) || !endpoints.TryGetValue(sender.DocumentId,out var current) || current!=sender)throw new UnauthorizedAccessException("Action settings require a current privileged extension page.");
        var owner=EnabledExtension(sender.Id);if(owner.Action==null)throw new InvalidOperationException("No toolbar action was declared.");
        // Mozilla's setting describes the user's pin choice, not whether the
        // current narrow window has room to draw that pinned toolbar button.
        // Use exactly the same saved preference source as the native toolbar.
        return new{isOnToolbar=manager.IsToolbarPinned(owner.Id)};
    }
}
