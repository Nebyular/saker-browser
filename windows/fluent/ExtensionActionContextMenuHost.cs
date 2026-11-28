using SakerBrowser.Extensions;

namespace SakerBrowser;

internal sealed partial class WebKitHost
{
    internal ExtensionActionMenuSession? OpenExtensionActionMenu(string ownerId,EngineTab? selectedTab,Func<bool> stillCurrent)
    {
        if(disposed || extensionRuntime==null || !SupportsExtensionContextMenus)return null;
        // A toolbar menu is browser chrome. It never receives a hit-test token
        // or private page principal; foreign/private tabs are not projected.
        var tab=selectedTab!=null && tabs.Contains(selectedTab) && !selectedTab.IsExtensionHost?selectedTab:null;
        return extensionRuntime.OpenActionMenu(ownerId,tab,()=>!disposed && stillCurrent() && (tab==null || tabs.Contains(tab)));
    }
    internal IReadOnlyList<ExtensionActionMenuSession> OpenExtensionTabMenus(EngineTab clickedTab,Func<bool> stillCurrent)
    {
        if(disposed || extensionRuntime==null || !SupportsExtensionContextMenus || !tabs.Contains(clickedTab) || clickedTab.IsExtensionHost)return [];
        return extensionRuntime.OpenTabMenus(clickedTab,()=>!disposed && tabs.Contains(clickedTab) && stillCurrent());
    }
    internal void MarkExtensionActionMenuShown(ExtensionActionMenuSession session)=>extensionRuntime?.ShowActionMenu(session);
    internal void CloseExtensionActionMenu(ExtensionActionMenuSession session,ExtensionMenuItem? selectedItem,IReadOnlyList<string> modifiers)=>extensionRuntime?.CloseActionMenu(session,selectedItem,modifiers);
}
