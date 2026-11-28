namespace SakerBrowser.Extensions;

internal sealed partial class ExtensionManager
{
    private sealed record ActiveTabGrant(InstalledExtension Owner,EngineTab Tab,IntPtr Page,long Generation,string Origin);
    private readonly Dictionary<(string Id,int Tab),ActiveTabGrant> activeTabGrants=[];

    // Only the coordinator's explicit toolbar/command/menu input path calls
    // this. A permission declaration, query or programmatic popup is no grant.
    internal bool GrantActiveTab(string id,EngineTab tab)
    {
        lock(gate){
            var owner=installed.SingleOrDefault(value=>value.Id==id && value.Enabled && value.Unsupported.Length==0);
            if(owner==null || !HasPermission(owner,"activeTab") || !runtimeCapabilities.Contains("permission:activeTab")
                || tab.IsExtensionHost || tab.Closed || tab.RendererTerminated || tab.Loading || tab.Page==IntPtr.Zero
                || !TryActiveTabOrigin(tab.Committed,out var origin))return false;
            var key=(id,tab.ExtensionTabId);
            if(key.Item2<=0 || activeTabGrants.Count>=4096 && !activeTabGrants.ContainsKey(key))return false;
            activeTabGrants[key]=new(owner,tab,tab.Page,tab.DocumentGeneration,origin);return true;
        }
    }
    private static bool TryActiveTabOrigin(string url,out string origin)
    {
        origin="";
        if(!Uri.TryCreate(url,UriKind.Absolute,out var uri) || uri.Scheme is not ("http" or "https") || uri.UserInfo!="")return false;
        origin=uri.GetLeftPart(UriPartial.Authority);return true;
    }
    private bool ActiveTabAllows(InstalledExtension owner,string url,int tabId)
    {
        if(tabId<=0 || !activeTabGrants.TryGetValue((owner.Id,tabId),out var grant))return false;
        if(!ReferenceEquals(owner,grant.Owner) || grant.Tab.Closed || grant.Tab.RendererTerminated || grant.Tab.IsExtensionHost
            || grant.Tab.Page!=grant.Page || grant.Tab.DocumentGeneration!=grant.Generation){activeTabGrants.Remove((owner.Id,tabId));return false;}
        return TryActiveTabOrigin(url,out var origin) && origin.Equals(grant.Origin,StringComparison.OrdinalIgnoreCase);
    }
    internal void RevokeActiveTab(EngineTab tab)
    {lock(gate){foreach(var key in activeTabGrants.Keys.Where(key=>key.Tab==tab.ExtensionTabId).ToArray())activeTabGrants.Remove(key);}}
    private void RevokeActiveTab(string id)
    {foreach(var key in activeTabGrants.Keys.Where(key=>key.Id==id).ToArray())activeTabGrants.Remove(key);}
    internal void ClearActiveTabGrants(){lock(gate)activeTabGrants.Clear();}
}

internal sealed partial class ExtensionRuntimeCoordinator
{
    private void GrantUserActiveTab(string id,int tabId)
    {
        if(!bridge.CreationWorkIsCurrent || tabId<=0)return;
        EngineTab tab;try{tab=host.ExtensionScriptTarget(tabId);}catch{return;}
        if(!manager.GrantActiveTab(id,tab))return;
        // Browser-only IPC asks the native adapter to bind the actual current
        // main Document and origin, never a URL or grant supplied by JS. Native
        // execution checks that independent binding again for each frame.
        try{bridge.SendToPage(tab.Page,"FluentExtensions.GrantActiveTab",new {id,url=tab.Committed});}
        catch{manager.RevokeActiveTab(tab);throw;}
    }
    internal void RevokeActiveTab(EngineTab tab)=>manager.RevokeActiveTab(tab);
}
