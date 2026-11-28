using System.Text.Json;

namespace SakerBrowser.Extensions;

internal sealed partial class ExtensionRuntimeCoordinator
{
    private object? ReadNavigationFrames(InstalledExtension owner,string method,JsonElement args)
    {
        if(method=="webNavigation.getFrame")WebRequestKeys(args,"tabId","frameId");else WebRequestKeys(args,"tabId");
        var tabId=Integer(args,"tabId",-1);if(tabId<=0)throw new ArgumentException("A positive tabId is required.");
        var wanted=method=="webNavigation.getFrame"?Integer(args,"frameId",-1):-1;
        if(method=="webNavigation.getFrame" && wanted<0)throw new ArgumentException("A nonnegative frameId is required.");
        var owned=OwnedTab(tabId);
        if(owned!=null && (owned.Owner.Id!=owner.Id || !LiveOwnedBrowserTab(owned)))throw new UnauthorizedAccessException("The navigation tab is not available to this extension.");
        var frames=host.ExtensionNavigationFrames(owner,tabId);
        if(!NavigationOwnerCurrent(owner) || owned!=null && (!ReferenceEquals(OwnedTab(tabId),owned) || !LiveOwnedBrowserTab(owned)))throw new OperationCanceledException("The extension navigation authority changed.");

        bool OwnResource(string value)
        {
            if(resources.TryGetValue(owner.Id,out var server) && value.StartsWith(server.BaseUrl,StringComparison.Ordinal))return true;
            return host.SupportsNativeExtensionOrigins && value.StartsWith(host.PrivateExtensionOriginUrl(owner.Id),StringComparison.Ordinal);
        }
        bool CanRead(BrowserNavigationFrame frame)
        {
            if(OwnResource(frame.Url))return true;
            if(NavigationWebsite(frame.Url,out var website))return manager.HasHostPermission(owner.Id,website.AbsoluteUri,tabId);
            // about:blank/srcdoc and blob frames keep their real URL. Only a
            // native committed inherited principal can provide host authority.
            if(frame.Url is "about:blank" or "about:srcdoc" || Uri.TryCreate(frame.Url,UriKind.Absolute,out var indirect) && indirect.Scheme is "blob" or "data"){
                if(OwnResource(frame.Origin.TrimEnd('/')+"/"))return true;
                return NavigationWebsite(frame.Origin.TrimEnd('/')+"/",out var principal) && manager.HasHostPermission(owner.Id,principal.AbsoluteUri,tabId);
            }
            return false;
        }
        if(method=="webNavigation.getFrame"){
            var frame=frames.SingleOrDefault(value=>value.FrameId==wanted);
            return frame!=null && CanRead(frame)?new {url=frame.Url,parentFrameId=frame.ParentFrameId,errorOccurred=frame.ErrorOccurred}:null;
        }
        return frames.Where(CanRead).OrderBy(value=>value.FrameId).Select(frame=>new {frameId=frame.FrameId,parentFrameId=frame.ParentFrameId,url=frame.Url,errorOccurred=frame.ErrorOccurred}).ToArray();
    }
}
