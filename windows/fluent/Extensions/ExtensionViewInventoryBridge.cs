using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SakerBrowser.Extensions;

internal sealed partial class ExtensionHostBridge
{
    private sealed record MainViewDocument(string Id,string Role,string Epoch,string DocumentId,string PageId,string FrameId,NativeCreationIdentity Native,InstalledExtension Owner,uint Process);
    private readonly Dictionary<IntPtr,MainViewDocument> mainViewDocuments=[];
    internal Func<InstalledExtension,NativeCreationLease,IReadOnlyList<ExtensionPrivateViewRoot>>? PrivateViewInventory;
    internal InstalledExtension CapturePrivateViewOwner(string id)
    {
        RequireCurrentCreationWork();return manager.Installed.SingleOrDefault(owner=>owner.Id==id && owner.Enabled && owner.Unsupported.Length==0)??throw new UnauthorizedAccessException("The extension is not enabled.");
    }
    internal bool CanAnchorPrivateView(IntPtr page,InstalledExtension owner,NativeCreationLease lease)
    {
        return IsCurrentCreationLease(lease) && manager.Installed.Any(value=>ReferenceEquals(value,owner) && value.Enabled && value.Unsupported.Length==0)
            && ownedPageChannels.TryGetValue(page,out var channel) && channel.Id==owner.Id && channel.Lease==lease && CanUseOwnedPage(page,channel);
    }
    internal void ObservePrivateViewState(IntPtr page,bool retired)
    {
        if(retired){mainViewDocuments.Remove(page);verifiedOwnedProcesses.Remove(page);return;}
        // Normal page-change callbacks refresh the cached process observation.
        // Inventory itself never calls into WebKit, and reentrant sync dispatch
        // cannot turn this observer into a renderer query.
        if(authenticatedOwnedPage==IntPtr.Zero && ownedPageChannels.TryGetValue(page,out var channel) && !CanUseOwnedPage(page,channel))mainViewDocuments.Remove(page);
    }
    private static string ViewNativeKey(NativeCreationIdentity identity)=>string.Join('\n',identity.Owner,identity.OwnerGeneration,identity.ConfigurationGeneration,
        identity.NativePageProxyId,identity.TargetPageId,identity.TargetFrameId,identity.TargetDocumentProcessId,identity.TargetGeneration,identity.TargetDocumentId);
    private object RegisterPrivateMainView(JsonElement root,NativeCreationIdentity native)
    {
        // The native adapter guards this reserved method with the actual main
        // Frame and current context. No JS argument supplies isMainFrame.
        var args=root.GetProperty("args");if(args.ValueKind!=JsonValueKind.Object || args.EnumerateObject().Any())throw new ArgumentException("Unexpected view registration arguments.");
        var id=root.GetProperty("id").GetString()!;var owner=CapturePrivateViewOwner(id);
        if(native.Role!=1 || authenticatedOwnedPage==IntPtr.Zero || !ownedPageChannels.TryGetValue(authenticatedOwnedPage,out var channel)
            || channel.Id!=id || channel.Role is not ("background" or "popup" or "options") || !IsCurrentCreationLease(channel.Lease)
            || !verifiedOwnedProcesses.TryGetValue(authenticatedOwnedPage,out var process) || process==0)throw new UnauthorizedAccessException("The native private view is unavailable.");
        var document=NativeCreationIdentity.RequiredString(root,"documentId",128);
        mainViewDocuments[authenticatedOwnedPage]=new(id,channel.Role,channel.Epoch,document,NativeCreationIdentity.RequiredString(root,"pageId",128),NativeCreationIdentity.RequiredString(root,"frameId",128),native,owner,process);
        return new{registered=true};
    }
    internal object ReadPrivateViewInventory(string id,NativeCreationIdentity caller,string documentId,JsonElement args)
    {
        if(!dispatcher.HasThreadAccess || disposed || caller.Role!=1 || !IsCurrentNativeIdentity(caller) || authenticatedOwnedPage==IntPtr.Zero
            || !mainViewDocuments.TryGetValue(authenticatedOwnedPage,out var source) || source.DocumentId!=documentId || source.Id!=id || source.Native.AuthorityKey!=caller.AuthorityKey)throw new UnauthorizedAccessException("A current private root view is required.");
        string? type=null;HashSet<string> names=[];
        if(args.ValueKind!=JsonValueKind.Object)throw new ArgumentException("Expected view filters.");
        foreach(var field in args.EnumerateObject()){
            if(!names.Add(field.Name))throw new ArgumentException("Duplicate view filter.");
            if(field.Name is "windowId" or "tabId")throw new NotSupportedException("Tab and window filters are not implemented for every private view.");
            if(field.Name!="type" || field.Value.ValueKind!=JsonValueKind.String || field.Value.GetString() is not ("tab" or "popup" or "sidebar"))throw new ArgumentException("Unknown view filter.");type=field.Value.GetString();
        }
        var owner=CapturePrivateViewOwner(id);if(!ReferenceEquals(owner,source.Owner))throw new UnauthorizedAccessException("The view owner changed.");
        var roots=PrivateViewInventory?.Invoke(owner,caller.CreationLease)??throw new NotSupportedException("The complete private view inventory is unavailable.");
        var rows=new List<object>();HashSet<IntPtr> pages=[];
        foreach(var view in roots.Where(view=>type==null || view.Type==type)){
            if(!pages.Add(view.Page) || !ReferenceEquals(view.Owner,owner) || view.Lease!=caller.CreationLease || !ownedPageChannels.TryGetValue(view.Page,out var channel) || channel.Id!=id
                || channel.Role!=view.Role || channel.Lease!=view.Lease || !mainViewDocuments.TryGetValue(view.Page,out var target)
                || !ReferenceEquals(target.Owner,owner) || target.Id!=id || target.Role!=view.Role || target.Epoch!=channel.Epoch
                || !ownedDocumentPages.TryGetValue(target.DocumentId,out var currentPage) || currentPage!=view.Page || !IsCurrentNativeIdentity(target.Native)
                || !verifiedOwnedProcesses.TryGetValue(view.Page,out var currentProcess) || currentProcess!=target.Process)throw new InvalidOperationException("A selected private view has no current native Document.");
            rows.Add(new{documentId=target.DocumentId,pageId=target.PageId,frameId=target.FrameId,epoch=target.Epoch,role=target.Role,type=view.Type,nativeKey=ViewNativeKey(target.Native),processId=target.Process.ToString(CultureInfo.InvariantCulture)});
        }
        // Stable data-only stamp; context getters can reenter and change any
        // selected native Document, so the renderer repeats this query later.
        var payload=JsonSerializer.SerializeToElement(rows.OrderBy(row=>JsonSerializer.Serialize(row),StringComparer.Ordinal).ToArray());
        var stamp=Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(payload.GetRawText())));
        return new{stamp,views=payload};
    }
}
