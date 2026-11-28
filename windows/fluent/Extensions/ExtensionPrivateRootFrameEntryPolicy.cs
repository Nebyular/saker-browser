namespace SakerBrowser.Extensions;

internal sealed partial class ExtensionManager
{
    // A root's own private HTML is not a public WAR declaration. Only the
    // native-attested same-owner registry calls this route; it grants no file
    // to an ordinary page, another package or a URL-only caller.
    internal bool TrySelectPrivateRootFrameEntryMetadata(string address,InstalledExtension rootOwner,out ExtensionFrameEntrySelection? selection)
    {
        selection=null;
        if(!TrySplitPrivateFrameEntry(address,out var id,out var path) || id!=rootOwner.Id)return false;
        lock(gate){
            if(!CurrentPrivateRootFrameEntry(rootOwner,path,false))return false;
            selection=new(rootOwner,path);return true;
        }
    }
    internal bool IsCurrentPrivateRootFrameEntry(ExtensionFrameEntrySelection selection,bool inspectFile)
    {lock(gate)return CurrentPrivateRootFrameEntry(selection.Owner,selection.RelativePath,inspectFile);}
    private bool CurrentPrivateRootFrameEntry(InstalledExtension owner,string path,bool inspectFile)
    {
        if(!installed.Any(value=>ReferenceEquals(value,owner) && value.Enabled && value.Unsupported.Length==0)
            || !NativePrivateFrameEntryPath(path) || !localizedManifests.TryGetValue(owner.Id,out var manifest)
            || !manifest.TryGetProperty("manifest_version",out var version) || version.ValueKind!=System.Text.Json.JsonValueKind.Number || !version.TryGetInt32(out var number) || number!=2)return false;
        if(!inspectFile)return true;
        try{Files(owner).Require(path);return true;}
        catch(Exception error) when(error is IOException or UnauthorizedAccessException or InvalidDataException){return false;}
    }
}
