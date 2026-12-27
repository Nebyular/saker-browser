using System.Text.Json;

namespace SakerBrowser.Extensions;

// Metadata is detached from package files while holding the manager lock. The
// original installed-entry reference remains a mutation precondition: public
// Gecko IDs are labels, never authority to replace a different package instance.
internal sealed record ExtensionManagementEntry(InstalledExtension Package,bool IsTheme,JsonElement Info);

internal sealed partial class ExtensionManager
{
    private static string ManagementPublicId(InstalledExtension extension)=>extension.SourceId.Length==0?extension.Id:extension.SourceId;
    private void RequireManagementOwner(InstalledExtension owner,bool all)
    {
        if(!installed.Any(value=>ReferenceEquals(value,owner) && value.Enabled && value.Unsupported.Length==0))throw new UnauthorizedAccessException("The management caller changed.");
        // getSelf deliberately needs no management permission, matching Firefox.
        if(all && !HasPermission(owner,"management"))throw new UnauthorizedAccessException("The management permission is required.");
    }
    private ExtensionManagementEntry ManagementEntry(InstalledExtension package)
    {
        if(!localizedManifests.TryGetValue(package.Id,out var manifest))throw new InvalidOperationException("Installed extension metadata is unavailable.");
        static string String(JsonElement value,string name,string fallback="")
        {
            if(!value.TryGetProperty(name,out var field))return fallback;
            if(field.ValueKind!=JsonValueKind.String || field.GetString() is not {} text || text.Length>16384 || text.Contains('\0'))return fallback; // Optional text must not hide the add-on or break the list.
            return text;
        }
        // A theme only changes colours and images. Anything that runs or asks for
        // access is an extension, whatever its manifest also declares: other
        // extensions may turn themes off.
        var theme=manifest.TryGetProperty("theme",out var colours) && colours.ValueKind==JsonValueKind.Object && colours.EnumerateObject().Any()
            && package.Background==null && package.ContentScripts.Length==0 && package.Action==null && package.Options==null
            && package.Permissions.Length==0 && (package.HostPermissions??[]).Length==0
            && (package.OptionalPermissions??[]).Length==0 && (package.OptionalHostPermissions??[]).Length==0;
        var grants=OptionalGrants(package);
        var info=new Dictionary<string,object?>{
            ["id"]=ManagementPublicId(package),["name"]=package.Name,["shortName"]=String(manifest,"short_name",package.Name),
            ["description"]=String(manifest,"description"),["version"]=package.Version,["enabled"]=package.Enabled,
            ["type"]=theme?"theme":"extension",
            // Historical registry entries do not retain whether their source
            // was an unpacked directory or an XPI. Do not invent provenance.
            ["installType"]="other",["mayDisable"]=true,
            ["permissions"]=package.Permissions.Where(value=>!ValidPattern(value)).Concat(grants.Permissions).Distinct(StringComparer.Ordinal).ToArray(),
            ["hostPermissions"]=package.Permissions.Concat(package.HostPermissions??[]).Where(ValidPattern).Select(OriginPattern).Concat(grants.Origins).Distinct(StringComparer.Ordinal).ToArray(),
            ["offlineEnabled"]=manifest.TryGetProperty("offline_enabled",out var offline) && offline.ValueKind==JsonValueKind.True
        };
        if(!package.Enabled)info["disabledReason"]="unknown";
        foreach(var pair in new[]{("homepage_url","homepageUrl"),("version_name","versionName")}){
            var value=String(manifest,pair.Item1);if(value.Length!=0)info[pair.Item2]=value;
        }
        // Omit optional package-resource URLs until the UI-owned origin host
        // supplies a canonical, usable URL. A relative path or a legacy loopback
        // capability prefix must not escape as an ExtensionInfo resource URL.
        return new(package,theme,JsonSerializer.SerializeToElement(info));
    }
    internal ExtensionManagementEntry[] ReadManagement(InstalledExtension owner,bool all)
    {
        lock(gate){RequireManagementOwner(owner,all);return (all?installed:[owner]).Select(ManagementEntry).ToArray();}
    }
    internal ExtensionManagementEntry ResolveManagedTheme(InstalledExtension owner,string publicId)
    {
        lock(gate){
            RequireManagementOwner(owner,true);
            var matches=installed.Where(value=>ManagementPublicId(value)==publicId).ToArray();
            if(matches.Length!=1)throw new KeyNotFoundException(matches.Length==0?"The add-on is not installed.":"The add-on ID is ambiguous in this profile.");
            var target=ManagementEntry(matches[0]);
            // Firefox does not permit setEnabled on ordinary WebExtensions.
            if(!target.IsTheme)throw new NotSupportedException("Firefox management.setEnabled supports theme add-ons only.");
            return target;
        }
    }
    internal void SetManagedThemeEnabled(InstalledExtension owner,ExtensionManagementEntry target,bool enabled)
    {
        lock(gate){
            RequireManagementOwner(owner,true);
            if(!installed.Any(value=>ReferenceEquals(value,target.Package)) || !ManagementEntry(target.Package).IsTheme)throw new UnauthorizedAccessException("The theme package changed.");
            if(enabled && target.Package.Unsupported.Length!=0)throw new NotSupportedException("The installed theme requires unavailable browser capabilities.");
            // Reuse registry intent, configuration rebuild, atomic save,
            // rollback, grant revocation and the existing Changed lifecycle.
            // Caller is the owning UI dispatcher. Changed handlers synchronously
            // enqueue work and reentrant manager reads are allowed; never await
            // worker/native work or invoke asynchronous callbacks under gate.
            SetEnabled(target.Package.Id,enabled);
        }
    }
}
