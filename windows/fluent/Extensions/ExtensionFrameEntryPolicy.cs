using System.Text.Json;

namespace SakerBrowser.Extensions;

// A package/path selection is not a native frame principal. The navigation
// registry must also hold the actual creator/store owner and pass the retained
// native navigation action to RegisterEntryForNavigation before Use.
internal sealed record ExtensionFrameEntrySelection(InstalledExtension Owner,string RelativePath);

internal sealed partial class ExtensionManager
{
    // Do not normalize an arbitrary URL into an entry grant. Accept only the
    // concrete canonical subset implemented by native entryPath(), and check
    // the exact current manifest/package under the manager's existing lock.
    // Query and fragment remain navigation data, never part of the grant key.
    internal bool TrySelectPrivateFrameEntry(string address,out ExtensionFrameEntrySelection? selection)
        =>TrySelectPrivateFrameEntryCore(address,true,out selection);
    // Safe on the native policy callback: this branch examines only the
    // current cached package/manifest. It never opens or probes a file.
    internal bool TrySelectPrivateFrameEntryMetadata(string address,out ExtensionFrameEntrySelection? selection)
        =>TrySelectPrivateFrameEntryCore(address,false,out selection);
    private bool TrySelectPrivateFrameEntryCore(string address,bool inspectFile,out ExtensionFrameEntrySelection? selection)
    {
        selection=null;
        if(!TrySplitPrivateFrameEntry(address,out var id,out var path))return false;
        lock(gate){
            var owner=installed.SingleOrDefault(value=>value.Id==id && value.Enabled && value.Unsupported.Length==0);
            if(owner==null || !CurrentPrivateFrameEntry(owner,path,inspectFile))return false;
            selection=new(owner,path);return true;
        }
    }

    // A queued or asynchronous preparation must repeat this check; matching ID
    // text cannot keep a replaced InstalledExtension incarnation current.
    internal bool IsCurrentPrivateFrameEntry(ExtensionFrameEntrySelection selection)
    {
        lock(gate)return installed.Any(value=>ReferenceEquals(value,selection.Owner) && value.Enabled && value.Unsupported.Length==0)
            && CurrentPrivateFrameEntry(selection.Owner,selection.RelativePath);
    }

    internal bool IsCurrentPrivateFrameEntryMetadata(ExtensionFrameEntrySelection selection)
    {
        lock(gate)return installed.Any(value=>ReferenceEquals(value,selection.Owner) && value.Enabled && value.Unsupported.Length==0)
            && CurrentPrivateFrameEntry(selection.Owner,selection.RelativePath,false);
    }
    private bool CurrentPrivateFrameEntry(InstalledExtension owner,string path,bool inspectFile=true)
    {
        if(!NativePrivateFrameEntryPath(path)
            || !localizedManifests.TryGetValue(owner.Id,out var manifest)
            || !manifest.TryGetProperty("manifest_version",out var version)
            || version.ValueKind!=JsonValueKind.Number || !version.TryGetInt32(out var number) || number!=2
            || !(owner.WebAccessibleResources??[]).Any(group=>group.Resources.Any(pattern=>Wildcard(pattern,path))))return false;
        if(!inspectFile)return true;
        try{
            // Existing manager limits and package path/link checks apply. This
            // checks one actual file; it does not expand manifest wildcards,
            // read script bytes or give the caller a filesystem path.
            Files(owner).Require(path);return true;
        }catch(Exception error) when(error is IOException or UnauthorizedAccessException or InvalidDataException){return false;}
    }

    private static bool TrySplitPrivateFrameEntry(string address,out string id,out string path)
    {
        id=path="";
        const string prefix="moz-extension://";
        if(address.Length is <54 or >8192 || !address.StartsWith(prefix,StringComparison.Ordinal)
            || address.Any(char.IsControl))return false;
        var authorityEnd=address.IndexOf('/',prefix.Length);
        if(authorityEnd!=prefix.Length+32)return false;
        var candidate=address[prefix.Length..authorityEnd];
        if(candidate.Any(value=>value is not (>= '0' and <= '9') and not (>= 'a' and <= 'f')))return false;
        var suffix=address.IndexOfAny(['?','#'],authorityEnd+1);
        var relative=suffix<0?address[(authorityEnd+1)..]:address[(authorityEnd+1)..suffix];
        if(!NativePrivateFrameEntryPath(relative))return false;
        id=candidate;path=relative;return true;
    }

    private static bool NativePrivateFrameEntryPath(string path)
    {
        if(path.Length is <6 or >2048 || !path.EndsWith(".html",StringComparison.Ordinal)
            || path.StartsWith('/') || path.Contains("..",StringComparison.Ordinal)
            || path.Contains("//",StringComparison.Ordinal))return false;
        // The native helper compares the actual action's already-canonical
        // path. Reject dot segments here rather than granting an alternate key.
        if(path.Split('/').Any(part=>part is "" or "." or ".."))return false;
        return path.All(value=>value is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '-' or '_' or '.' or '/');
    }
}
