using System.Text.Json;

namespace SakerBrowser.Extensions;

// Rebuilt from the package manifest, never trusted from a persisted registry.
// Public resources are content, not extension documents or API principals.
internal sealed record ExtensionWebAccessibleResource(string[] Resources,string[] Matches,string[] ExtensionIds,bool UseDynamicUrl=false);

internal sealed partial class ExtensionManager
{
    internal static ExtensionWebAccessibleResource[] ReadWebAccessibleResources(JsonElement manifest,int manifestVersion,List<string> unsupported)
    {
        if(!manifest.TryGetProperty("web_accessible_resources",out var declaration))return [];
        if(declaration.ValueKind!=JsonValueKind.Array || declaration.GetArrayLength()>256)throw new InvalidDataException("Invalid web_accessible_resources declaration.");
        static string ResourcePattern(string value)
        {
            if(value.Any(char.IsControl) || value.IndexOfAny(['?','#','%'])>=0)throw new InvalidDataException("Invalid web-accessible resource pattern.");
            var normalized=NormalizeResourcePath(value);
            if(normalized.Length==0 || normalized.EndsWith('/'))throw new InvalidDataException("A web-accessible resource file or wildcard is required.");
            return normalized;
        }
        if(manifestVersion==2){
            var resources=declaration.EnumerateArray().Select(value=>value.ValueKind==JsonValueKind.String && value.GetString() is {Length:>0 and <=2048} text?ResourcePattern(text):throw new InvalidDataException("Invalid Manifest V2 web-accessible resource.")).Distinct(StringComparer.Ordinal).ToArray();
            return resources.Length==0?[]:[new(resources,["<all_urls>"],[])];
        }
        var result=new List<ExtensionWebAccessibleResource>();var total=0;
        foreach(var value in declaration.EnumerateArray()){
            if(value.ValueKind!=JsonValueKind.Object)throw new InvalidDataException("Invalid Manifest V3 web-accessible resource entry.");
            var names=new HashSet<string>(StringComparer.Ordinal);
            foreach(var field in value.EnumerateObject()){
                if(!names.Add(field.Name))throw new InvalidDataException("Duplicate web-accessible resource field.");
                if(field.Name is not ("resources" or "matches" or "extension_ids" or "use_dynamic_url"))unsupported.Add("web_accessible_resources."+field.Name);
            }
            var resources=Strings(value,"resources").Select(ResourcePattern).Distinct(StringComparer.Ordinal).ToArray();
            var matches=Strings(value,"matches").Distinct(StringComparer.Ordinal).ToArray();
            var peers=Strings(value,"extension_ids").Distinct(StringComparer.Ordinal).ToArray();
            if(resources.Length==0 || matches.Length==0 && peers.Length==0 || (total+=resources.Length+matches.Length+peers.Length)>4096)throw new InvalidDataException("Missing or oversized web-accessible resource entry.");
            foreach(var match in matches)if(match.Any(char.IsControl) || !DeclaredPattern(match))throw new InvalidDataException("Invalid web-accessible resource website pattern.");
            foreach(var peer in peers)if(peer.Length>256 || peer.Any(char.IsControl))throw new InvalidDataException("Invalid web-accessible resource extension ID.");
            // A loopback Origin cannot authenticate another extension ID.
            // Retain this requirement until a native peer-resource route exists.
            if(peers.Length!=0)unsupported.Add("web_accessible_resources.extension_ids");
            var dynamicUrl=false;
            if(value.TryGetProperty("use_dynamic_url",out var dynamicValue))dynamicUrl=dynamicValue.ValueKind is JsonValueKind.True or JsonValueKind.False?dynamicValue.GetBoolean():throw new InvalidDataException("Invalid use_dynamic_url value.");
            result.Add(new(resources,matches,peers,dynamicUrl));
        }
        return result.ToArray();
    }

    internal bool HasWebAccessibleResourcePath(string id,string path)
    {
        path=NormalizeResourcePath(path);
        lock(gate)return installed.SingleOrDefault(value=>value.Id==id && value.Enabled && value.Unsupported.Length==0) is {} owner
            && (owner.WebAccessibleResources??[]).Any(entry=>entry.Resources.Any(pattern=>Wildcard(pattern,path)));
    }

    internal bool CanReadWebAccessibleResource(string id,string path,string websiteOrigin)
    {
        path=NormalizeResourcePath(path);
        if(!Uri.TryCreate(websiteOrigin,UriKind.Absolute,out var origin) || origin.Scheme is not ("http" or "https") || origin.UserInfo!="")return false;
        // Firefox WAR matches ignore the pattern path; only scheme/host matter.
        static string OriginPattern(string pattern){if(pattern=="<all_urls>")return pattern;var split=pattern.IndexOf("://",StringComparison.Ordinal);var slash=pattern.IndexOf('/',split+3);return pattern[..slash]+"/*";}
        lock(gate)return installed.SingleOrDefault(value=>value.Id==id && value.Enabled && value.Unsupported.Length==0) is {} owner
            && (owner.WebAccessibleResources??[]).Any(entry=>entry.Resources.Any(pattern=>Wildcard(pattern,path)) && entry.Matches.Any(pattern=>Matches(OriginPattern(pattern),origin.GetLeftPart(UriPartial.Authority)+"/")));
    }

    // Only the dedicated native resource transport calls this, after checking
    // actual requesting-frame facts. Read outside the UI thread, hold the file
    // unchanged, and repeat package ownership/path checks after asynchronous I/O.
    internal async Task<byte[]> ReadPublicResourceAsync(InstalledExtension owner,string relative,CancellationToken cancellation)
    {
        string path;PackageFiles files;
        lock(gate){
            if(!installed.Any(value=>ReferenceEquals(value,owner) && value.Enabled && value.Unsupported.Length==0))throw new UnauthorizedAccessException("The public resource owner changed.");
            path=SafeFile(PackagePath(owner.Id),relative);files=Files(owner);
        }
        // Bounded read outside the gate; sealed packages verify the digest.
        var bytes=await files.ReadAsync(relative,MaximumFileBytes,cancellation).ConfigureAwait(false);
        cancellation.ThrowIfCancellationRequested();
        lock(gate){
            if(!installed.Any(value=>ReferenceEquals(value,owner) && value.Enabled && value.Unsupported.Length==0)
                || !SafeFile(PackagePath(owner.Id),relative).Equals(path,StringComparison.OrdinalIgnoreCase))throw new UnauthorizedAccessException("The public resource owner changed.");
        }
        return bytes;
    }
}
