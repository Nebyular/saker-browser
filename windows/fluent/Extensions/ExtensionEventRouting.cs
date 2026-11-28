using System.Text.Json;

namespace SakerBrowser.Extensions;

internal sealed partial class ExtensionRuntimeCoordinator
{
    private IReadOnlyList<IntPtr> EventTargetPages(JsonElement envelope)
    {
        if(!envelope.TryGetProperty("target",out var target))return [];
        var id=Text(target,"id");var document=Text(target,"documentId");
        var session=Text(envelope,"area")=="session";
        if(session && !manager.Installed.Any(owner=>owner.Id==id && CurrentMemoryStorageOwner(owner)))return [];
        IEnumerable<Endpoint> receivers;
        if(document.Length!=0){
            if(!endpoints.TryGetValue(document,out var endpoint) || endpoint.Id!=id || endpoint.PageId!=Text(target,"pageId") || endpoint.FrameId!=Text(target,"frameId"))return [];
            receivers=[endpoint];
        }else{
            // Only storage change events intentionally address every live
            // document of one extension. Network/body/native-host messages
            // always have an exact authenticated document target.
            if(Text(envelope,"type")!="storage.changed" && !(session && Text(envelope,"type")=="storage.sessionChangedChunk"))return [];
            receivers=endpoints.Values.Where(endpoint=>endpoint.Id==id).ToArray();
        }
        var result=new HashSet<IntPtr>();
        foreach(var endpoint in receivers){
            // Session data is privileged by default. A per-owner broadcast
            // must never carry it through an ordinary content renderer.
            if(session && endpoint.Role is not ("background" or "popup" or "options"))continue;
            if(!bridge.IsCurrentNativeIdentity(endpoint.NativeCreation))continue;
            if(endpoint.Role!="content"){
                var page=bridge.OwnedEndpointPage(endpoint.DocumentId);if(page!=IntPtr.Zero)result.Add(page);
            }else{
                try{result.Add(host.ExtensionRequestTarget(endpoint.TabId).Page);}catch{/* The original ordinary page no longer exists. */}
            }
        }
        return result.ToArray();
    }
}
