using SakerBrowser.Extensions;

namespace SakerBrowser;

internal sealed partial class WebKitHost
{
    internal void AttachExtensionNotifications(IExtensionNotificationHost value)=>extensionRuntime?.AttachNotifications(value);
}
