using System.Runtime.InteropServices;
using SakerBrowser.Extensions;

namespace SakerBrowser;

internal sealed partial class EngineTab
{
    internal InstalledExtension? PrivateViewOwner;
    internal NativeCreationLease? PrivateViewLease;
    internal IntPtr PrivateViewStore;
    internal string? PrivateViewRole;
}

internal sealed partial class WebKitHost
{
    private sealed class PrivateViewFamily(WebKitHost host,InstalledExtension owner,NativeCreationLease lease,IntPtr store,string role):IDisposable
    {
        internal readonly InstalledExtension Owner=owner;
        internal readonly NativeCreationLease Lease=lease;
        internal readonly IntPtr Store=store;
        internal readonly string Role=role;
        private bool pending=true;
        internal void Complete(){if(!pending)return;pending=false;host.EndPrivateViewCreation(Owner.Id);}
        public void Dispose()=>Complete();
    }
    private readonly Dictionary<string,int> privateViewCreations=[];
    private PrivateViewFamily ReservePrivateViewFamily(string id,string role)
    {
        var bridge=extensionBridge??throw new InvalidOperationException("The extension bridge is unavailable.");
        var owner=bridge.CapturePrivateViewOwner(id);var lease=bridge.CaptureCreationLease()??throw new UnauthorizedAccessException();
        if(role is not ("background" or "popup" or "options"))throw new ArgumentException("Unknown private view role.");
        privateViewCreations[id]=privateViewCreations.GetValueOrDefault(id)+1;
        try{return new(this,owner,lease,ExtensionWebsiteDataStore(id),role);}
        catch{EndPrivateViewCreation(id);throw;}
    }
    private void EndPrivateViewCreation(string id)
    {
        var count=privateViewCreations.GetValueOrDefault(id);if(count<=1)privateViewCreations.Remove(id);else privateViewCreations[id]=count-1;
    }
    private IntPtr PrivateViewAnchor(PrivateViewFamily family)
    {
        var candidates=tabs.Where(tab=>tab.IsExtensionHost && !tab.Closed && !tab.RendererTerminated && !tab.ExtensionSurfaceRetired
            && !tab.ExtensionSurfaceRetirementPending && tab.Page!=IntPtr.Zero && ReferenceEquals(tab.PrivateViewOwner,family.Owner)
            && tab.PrivateViewLease==family.Lease && tab.PrivateViewStore==family.Store).ToArray();
        if(candidates.Length==0)return IntPtr.Zero;
        var anchor=candidates.FirstOrDefault(tab=>extensionBridge?.CanAnchorPrivateView(tab.Page,family.Owner,family.Lease)==true);
        // Creating an unrelated BCG while the intended anchor is half-built
        // would make a future synchronous Window query silently incomplete.
        return anchor?.Page??throw new InvalidOperationException("The extension view family is not ready.");
    }
    private IReadOnlyList<ExtensionPrivateViewRoot> PrivateViewRoots(InstalledExtension owner,NativeCreationLease lease)
    {
        if(disposed || extensionBridge?.IsCurrentCreationLease(lease)!=true || privateViewCreations.GetValueOrDefault(owner.Id)!=0)throw new InvalidOperationException("The extension view inventory is changing.");
        var selected=tabs.Where(tab=>tab.IsExtensionHost && tab.ExtensionOwnerId==owner.Id && !tab.Closed && !tab.RendererTerminated
            && !tab.ExtensionSurfaceRetired && !tab.ExtensionSurfaceRetirementPending && tab.Page!=IntPtr.Zero).ToArray();
        if(selected.Length>128)throw new InvalidOperationException("The extension view inventory exceeds its limit.");
        if(!extensionWebsiteDataStores.TryGetValue(owner.Id,out var store)){if(selected.Length==0)return [];throw new InvalidOperationException("A live private view has no current owner store.");}
        List<ExtensionPrivateViewRoot> result=[];
        foreach(var tab in selected){
            if(!ReferenceEquals(tab.PrivateViewOwner,owner) || tab.PrivateViewLease!=lease || tab.PrivateViewStore!=store || tab.PrivateViewRole is not ("background" or "popup" or "options"))throw new UnauthorizedAccessException("A private view belongs to an obsolete family.");
            var role=tab.PrivateViewRole;
            var type=role=="background"?"background":role=="popup"?"popup":"tab";
            int? windowId=role=="popup"?1:role=="background"?null:tab.ExtensionWindowId>0?tab.ExtensionWindowId:null;
            result.Add(new(tab.Page,role,type,windowId,tab.ExtensionTabId>0?tab.ExtensionTabId:null,owner,lease));
        }
        return result;
    }
    private static class PrivateViewNative
    {
        [DllImport("WebKit2.dll",CallingConvention=CallingConvention.Cdecl)] internal static extern void WKPageConfigurationSetRelatedPage(IntPtr configuration,IntPtr relatedPage);
    }
}
