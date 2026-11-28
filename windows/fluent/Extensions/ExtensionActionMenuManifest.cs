namespace SakerBrowser.Extensions;

internal sealed partial class ExtensionManager
{
    // Cached validated manifest metadata only. Opening a native toolbar menu
    // must not reread a package, evaluate guest code or mint document authority.
    internal string ActionMenuContext(InstalledExtension owner)
    {
        lock(gate){
            if(!installed.Any(value=>ReferenceEquals(value,owner) && value.Enabled && value.Unsupported.Length==0) || owner.Action==null)throw new InvalidOperationException("The action owner is no longer current.");
            return localizedManifests[owner.Id].GetProperty("manifest_version").GetInt32()==3?"action":"browser_action";
        }
    }
}
