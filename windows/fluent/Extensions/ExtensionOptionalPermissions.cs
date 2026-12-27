using System.Text.Json;

namespace SakerBrowser.Extensions;

internal sealed record ExtensionPermissionSet(string[] Permissions,string[] Origins)
{
    internal object Wire=>new {permissions=Permissions,origins=Origins};
    internal bool Empty=>Permissions.Length==0 && Origins.Length==0;
}
internal sealed record ExtensionPermissionReview(string ExtensionId,string Name,string SourceId,ExtensionPermissionSet Requested);

internal sealed partial class ExtensionManager
{
    private sealed record OptionalGrantFile(string ExtensionId,string SourceId,string[] Permissions,string[] Origins);
    private readonly Dictionary<string,ExtensionPermissionSet> optionalGrants=new(StringComparer.Ordinal);
    internal event Action<InstalledExtension,ExtensionPermissionSet,bool>? OptionalPermissionsChanged;
    private static string OriginPattern(string pattern)=>pattern=="<all_urls>"?"*://*/*":pattern;

    // Grants belong to the installed package identity and survive disable/restart.
    // Re-reading the owned manifest always intersects them with current optional
    // declarations, so an update cannot inherit access it no longer declares.
    private ExtensionPermissionSet OptionalGrants(InstalledExtension owner)
    {
        if(!optionalGrants.TryGetValue(owner.Id,out var value)){
            var path=Path.Combine(root,owner.Id+".permissions.json");
            value=new([],[]);
            // A damaged or unreadable file grants nothing and puts only its own
            // package out of service (P5); the file is kept. Callers hold the gate.
            try{
                if(File.Exists(path)){
                    if(new FileInfo(path).Length>1024*1024)throw new InvalidDataException("Extension permissions file exceeds its limit.");
                    var saved=JsonSerializer.Deserialize<OptionalGrantFile>(RetryShared(()=>File.ReadAllText(path),4))??throw new InvalidDataException("Invalid extension permissions file.");
                    if(saved.ExtensionId!=owner.Id || saved.SourceId!=owner.SourceId || saved.Permissions==null || saved.Origins==null
                        || saved.Permissions.Length>256 || saved.Origins.Length>256
                        || saved.Permissions.Concat(saved.Origins).Any(item=>item==null || item.Length is <1 or >2048 || item.Any(char.IsControl)))throw new InvalidDataException("Invalid extension permission owner or grant.");
                    value=new(saved.Permissions,saved.Origins);
                }
            }catch(Exception error) when(PackageFailure(error)){MarkUnavailable(owner.Id,error);}
            optionalGrants.Add(owner.Id,value);
        }
        return Effective(owner,value);
    }
    private ExtensionPermissionSet Effective(InstalledExtension owner,ExtensionPermissionSet value)
    {
        var declared=DeclaredOptionalPermissions(owner);
        var budget=250_000;
        return new(value.Permissions.Where(permission=>declared.Permissions.Contains(permission,StringComparer.Ordinal)).Distinct(StringComparer.Ordinal).ToArray(),
            value.Origins.Where(origin=>ValidPattern(origin) && PermissionPatternCovered(origin,declared.Origins,ref budget)).Distinct(StringComparer.Ordinal).ToArray());
    }
    internal ExtensionPermissionSet DeclaredOptionalPermissions(InstalledExtension owner)
        =>new((owner.OptionalPermissions??[]).Where(value=>!ValidPattern(value)).Distinct(StringComparer.Ordinal).ToArray(),
            (owner.OptionalPermissions??[]).Concat(owner.OptionalHostPermissions??[]).Where(ValidPattern).Select(OriginPattern).Distinct(StringComparer.Ordinal).ToArray());
    internal ExtensionPermissionSet GrantedOptionalPermissions(InstalledExtension owner)
    {lock(gate){CheckOptionalOwner(owner);return OptionalGrants(owner);}}
    internal string[] GrantedOptionalHostPatterns(InstalledExtension owner)
    {lock(gate)return OptionalGrants(owner).Origins;}
    internal string[] EffectiveHostPatterns(InstalledExtension owner)
    {lock(gate)return owner.Permissions.Concat(owner.HostPermissions??[]).Where(ValidPattern).Select(OriginPattern).Concat(OptionalGrants(owner).Origins).Distinct(StringComparer.Ordinal).ToArray();}
    internal bool HasPermission(InstalledExtension owner,string permission)
    {lock(gate)return owner.Permissions.Contains(permission,StringComparer.Ordinal) || OptionalGrants(owner).Permissions.Contains(permission,StringComparer.Ordinal);}
    internal bool CanRequestOptionalPermission(string permission)
    {lock(gate)return (permission is "storage" or "unlimitedStorage" or "scripting" or "tabs" or "nativeMessaging" or "webRequest" or "webRequestBlocking" or "webRequestFilterResponse" or "dns" or "publicSuffix" or "privacy" or "webNavigation" or "management" or "notifications" or "idle" or "clipboardWrite") && (permission=="storage" || runtimeCapabilities.Contains("permission:"+permission));}
    private void CheckOptionalOwner(InstalledExtension owner)
    {if(!installed.Any(value=>ReferenceEquals(value,owner)))throw new UnauthorizedAccessException("The extension package has changed.");}

    private static ExtensionPermissionSet ParsePermissionSet(JsonElement request)
    {
        if(request.ValueKind!=JsonValueKind.Object)throw new ArgumentException("Expected a permissions object.");
        string[] permissions=[],origins=[];var seen=new HashSet<string>(StringComparer.Ordinal);
        foreach(var property in request.EnumerateObject()){
            if(!seen.Add(property.Name) || property.Name is not ("permissions" or "origins") || property.Value.ValueKind!=JsonValueKind.Array || property.Value.GetArrayLength()>256)throw new ArgumentException("Invalid permission request.");
            var values=property.Value.EnumerateArray().Select(item=>item.ValueKind==JsonValueKind.String && item.GetString() is {Length:>0 and <=2048} value && !value.Any(char.IsControl)?value:throw new ArgumentException("Invalid permission item.")).Distinct(StringComparer.Ordinal).ToArray();
            if(property.Name=="permissions")permissions=values;else origins=values;
        }
        if(permissions.Any(ValidPattern) || origins.Any(origin=>!ValidPattern(origin)))throw new ArgumentException("Expected browser permissions and supported HTTP(S) origin patterns.");
        return new(permissions,origins.Select(OriginPattern).Distinct(StringComparer.Ordinal).ToArray());
    }
    internal ExtensionPermissionSet PrepareOptionalRequest(InstalledExtension owner,JsonElement request)
    {
        lock(gate){CheckOptionalOwner(owner);var wanted=ParsePermissionSet(request);var declared=DeclaredOptionalPermissions(owner);
            if(wanted.Permissions.Any(permission=>!declared.Permissions.Contains(permission,StringComparer.Ordinal)))throw new UnauthorizedAccessException("The extension did not declare this optional browser permission.");
            if(wanted.Permissions.Any(permission=>!CanRequestOptionalPermission(permission)))throw new NotSupportedException("A requested optional browser permission is not supported yet.");
            var budget=250_000;foreach(var origin in wanted.Origins)if(!PermissionPatternCovered(origin,declared.Origins,ref budget))throw new UnauthorizedAccessException("The extension did not declare this optional website access.");
            var held=OptionalGrants(owner);var required=owner.Permissions.Concat(owner.HostPermissions??[]).Where(ValidPattern).Select(OriginPattern).Concat(held.Origins).ToArray();
            var additions=new List<string>();foreach(var origin in wanted.Origins)if(!PermissionPatternCovered(origin,required,ref budget))additions.Add(origin);
            return new(wanted.Permissions.Where(permission=>!HasPermission(owner,permission)).ToArray(),additions.ToArray());}
    }
    internal bool ChangeOptionalPermissions(InstalledExtension owner,ExtensionPermissionSet requested,bool add)
    {
        ExtensionPermissionSet changed;
        lock(gate){CheckOptionalOwner(owner);var held=OptionalGrants(owner);
            // Revalidate at commit, after a potentially long native prompt.
            if(add)requested=PrepareOptionalRequest(owner,JsonSerializer.SerializeToElement(requested.Wire));
            var permissions=add?held.Permissions.Union(requested.Permissions,StringComparer.Ordinal).ToArray():held.Permissions.Except(requested.Permissions,StringComparer.Ordinal).ToArray();
            string[] origins;
            if(add)origins=held.Origins.Union(requested.Origins,StringComparer.Ordinal).ToArray();
            else{
                var selectors=requested.Origins.Select(OriginPattern).ToArray();var budget=250_000;var remaining=new List<string>();
                foreach(var origin in held.Origins){
                    if(PermissionPatternCovered(origin,selectors,ref budget))continue;
                    // A narrower subtraction would require splitting a granted
                    // glob language. Reject rather than claiming it was revoked.
                    foreach(var selector in selectors)if(PermissionPatternCovered(selector,[origin],ref budget))throw new NotSupportedException("Remove the full granted website pattern, or change access in Extensions.");
                    remaining.Add(origin);
                }
                origins=remaining.ToArray();
            }
            changed=add?requested:new(held.Permissions.Except(permissions,StringComparer.Ordinal).ToArray(),held.Origins.Except(origins,StringComparer.Ordinal).ToArray());
            if(changed.Empty)return true;
            if(permissions.Length>256 || origins.Length>256)throw new InvalidOperationException("Too many optional permission grants.");
            SaveOptionalGrants(owner,permissions,origins,add);
        }
        // A separate event avoids retiring every native extension Document just
        // because the user granted/revoked one website. Native host vectors and
        // active operations are refreshed by the coordinator before API events.
        OptionalPermissionsChanged?.Invoke(owner,changed,add);return true;
    }
    // Added access can enlarge the published package, so it is validated first.
    // It must also pass the checks made when it is read again. Access removed
    // alone is not refused for that.
    private void SaveOptionalGrants(InstalledExtension owner,string[] permissions,string[] origins,bool added)
    {
        var json=JsonSerializer.Serialize(new OptionalGrantFile(owner.Id,owner.SourceId,permissions,origins));
        var prior=optionalGrants[owner.Id];var next=new ExtensionPermissionSet(permissions,origins);
        if(added && IsOutOfService(owner.Id))throw new InvalidOperationException(IsTampered(owner.Id)?IntegrityFailureMessage:UnavailableText(owner.Id));
        if(added){if(registrationUtf8.GetByteCount(json)>1024*1024)throw new InvalidOperationException("Too many optional permission grants.");_=Effective(owner,next);}
        optionalGrants[owner.Id]=next;
        try{
            if(added && owner.Enabled && owner.Unsupported.Length==0)BuildConfiguration(owner.Id,publish:false);
            AtomicWrite(Path.Combine(root,owner.Id+".permissions.json"),json);
        }catch{optionalGrants[owner.Id]=prior;throw;}
        styleReadGeneration++;
    }
    internal bool RemoveOptionalPermissions(InstalledExtension owner,JsonElement request)
    {
        var requested=ParsePermissionSet(request);ChangeOptionalPermissions(owner,requested,false);
        lock(gate){var budget=250_000;var hosts=EffectiveHostPatterns(owner);
            return requested.Permissions.All(permission=>!HasPermission(owner,permission)) && requested.Origins.All(origin=>!PermissionPatternCovered(origin,hosts,ref budget));}
    }
    internal void ReplaceOptionalPermissions(InstalledExtension owner,ExtensionPermissionSet selected)
    {
        ExtensionPermissionSet added,removed;Exception? refused=null;
        lock(gate){CheckOptionalOwner(owner);var held=OptionalGrants(owner);
            var permissions=selected.Permissions.Distinct(StringComparer.Ordinal).ToArray();var origins=selected.Origins.Select(OriginPattern).Distinct(StringComparer.Ordinal).ToArray();
            if(permissions.Length>256 || origins.Length>256)throw new ArgumentException("Too many optional permissions.");
            added=new(permissions.Except(held.Permissions,StringComparer.Ordinal).ToArray(),origins.Except(held.Origins,StringComparer.Ordinal).ToArray());
            removed=new(held.Permissions.Except(permissions,StringComparer.Ordinal).ToArray(),held.Origins.Except(origins,StringComparer.Ordinal).ToArray());
            if(added.Empty && removed.Empty)return;
            if(!removed.Empty)SaveOptionalGrants(owner,held.Permissions.Except(removed.Permissions,StringComparer.Ordinal).ToArray(),held.Origins.Except(removed.Origins,StringComparer.Ordinal).ToArray(),added:false);
            // Only the added access is checked, so that nothing about the access
            // already held can stop a removal.
            if(!added.Empty)try{_=PrepareOptionalRequest(owner,JsonSerializer.SerializeToElement(added.Wire));SaveOptionalGrants(owner,permissions,origins,added:true);}catch(Exception error) when(!removed.Empty){refused=error;}
        }
        if(!removed.Empty)OptionalPermissionsChanged?.Invoke(owner,removed,false);
        // The dialog shows this text: say that the removal itself was saved (H4).
        if(refused!=null)throw new InvalidOperationException("The removed access was saved. The added access was refused: "+refused.Message,refused);
        if(!added.Empty)OptionalPermissionsChanged?.Invoke(owner,added,true);
    }
    private long LocalStorageLimit(InstalledExtension owner)=>HasPermission(owner,"unlimitedStorage")?64L*1024*1024:10L*1024*1024;
}
