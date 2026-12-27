using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SakerBrowser;

internal sealed record InventoryImportResult(IReadOnlyList<ProfileImportExtension> Entries,int Skipped,IReadOnlyList<string> Warnings);

// Inert inventory only. Read the explicitly selected package manifests/default
// locale; never open Preferences, execute code, copy packages or enable add-ons.
internal static class ImportExtensionInventory
{
    private const int MaximumEntries=2000,MaximumManifestBytes=256*1024,MaximumTotalBytes=20*1024*1024;
    private static readonly Regex LocaleName=new(@"\A[A-Za-z]{2,3}(?:[_-][A-Za-z0-9]{2,8}){0,2}\z",RegexOptions.CultureInvariant,TimeSpan.FromMilliseconds(100));
    private static readonly Regex MessageName=new(@"__MSG_([A-Za-z0-9_@]+)__",RegexOptions.CultureInvariant,TimeSpan.FromMilliseconds(100));
    private sealed record Candidate(string Directory,Version Version,int Ordinal);
    private sealed class InventoryLimitException(string message):IOException(message);
    private sealed class Budget
    {
        private long bytes;
        internal byte[] Read(string path,CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            using var stream=ImportFiles.Open(path,MaximumManifestBytes);
            if(stream.Length>MaximumTotalBytes-bytes)throw new InventoryLimitException("Extension inventory exceeds its 20 MiB source budget; no inventory was returned.");
            var data=ImportFiles.Read(stream,MaximumManifestBytes,cancellation);bytes+=data.Length;
            return data;
        }
    }

    internal static InventoryImportResult ReadChromiumProfile(string profilePath,BrowserImportKind kind,CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if(kind is not (BrowserImportKind.Chrome or BrowserImportKind.Edge))throw new ArgumentException("Choose a Chrome or Edge profile.",nameof(kind));
        var profile=ImportFiles.Validate(profilePath,true);
        var sourceProfile=Path.GetFileName(Path.TrimEndingDirectorySeparator(profile));
        if(!ValidText(sourceProfile,1024,true))throw new InvalidDataException("The source profile name is invalid.");
        var root=Path.Combine(profile,"Extensions");var entries=new List<ProfileImportExtension>();var warnings=new HashSet<string>(StringComparer.Ordinal);var skipped=0;
        warnings.Add("The list shows the newest version of each extension that Saker could read. It doesn't say whether an extension was turned on or has a Firefox version, and extensions that exist only in browser sync aren't in it. Nothing is installed or turned on.");
        if(!Directory.Exists(root))return Result(entries,skipped,warnings);
        root=ImportFiles.Validate(root,true);var budget=new Budget();var identifiers=0;var versions=0;
        foreach(var directory in Directory.EnumerateDirectories(root)) {
            cancellation.ThrowIfCancellationRequested();
            if(++identifiers>MaximumEntries)throw new InventoryLimitException("Extension inventory exceeds 2,000 package directories; no inventory was returned.");
            var id=Path.GetFileName(directory);
            if(id.Length!=32 || id.Any(value=>value is <'a' or >'p')){skipped++;warnings.Add("Some extensions were skipped because their files are damaged.");continue;}
            var candidates=new List<Candidate>();
            try {
                ImportFiles.Validate(directory,true);
                foreach(var versionDirectory in Directory.EnumerateDirectories(directory)) {
                    cancellation.ThrowIfCancellationRequested();
                    if(++versions>MaximumEntries)throw new InventoryLimitException("Extension inventory exceeds 2,000 version entries; no inventory was returned.");
                    if(TryDirectoryVersion(Path.GetFileName(versionDirectory),out var version,out var ordinal))candidates.Add(new(versionDirectory,version!,ordinal));
                    else {skipped++;warnings.Add("Some extension versions were skipped because Saker can't read them.");}
                }
            } catch(Exception error) when(InvalidSource(error)) {skipped++;warnings.Add("Some extensions were skipped because their files are damaged.");continue;}
            if(candidates.Count>1)warnings.Add("Some extensions had several versions installed. The list shows the newest, which may not be the one in use.");
            foreach(var candidate in candidates.OrderByDescending(value=>value.Version).ThenByDescending(value=>value.Ordinal)) {
                try {
                    ImportFiles.Validate(candidate.Directory,true);
                    using var document=JsonDocument.Parse(ImportFiles.Text(budget.Read(Path.Combine(candidate.Directory,"manifest.json"),cancellation)),new(){MaxDepth=32});
                    var manifest=document.RootElement;
                    if(!DistinctObject(manifest) || !manifest.TryGetProperty("manifest_version",out var format) || format.ValueKind!=JsonValueKind.Number || !format.TryGetInt32(out var manifestVersion) || manifestVersion is not (2 or 3)
                        || !String(manifest,"version",128,true,out var rawVersion) || !TryVersion(rawVersion,out var version) || version!=candidate.Version
                        || !String(manifest,"name",512,true,out var name) || !String(manifest,"author",512,false,out var author))throw new InvalidDataException("Invalid extension manifest metadata.");
                    name=LocalizedName(manifest,name,candidate.Directory,budget,warnings,cancellation);
                    entries.Add(new(kind==BrowserImportKind.Chrome?"Chrome":"Edge",sourceProfile,id,name,rawVersion,author,new()));
                    break;
                } catch(Exception error) when(InvalidSource(error)) {skipped++;warnings.Add("Some extensions were skipped because their files are damaged.");}
            }
        }
        cancellation.ThrowIfCancellationRequested();return Result(entries,skipped,warnings);
    }

    // The caller validates Safari's metadata/schema and bounds the JSON input.
    // sourceProfile is the export entry's full name, not a filesystem path to open.
    internal static InventoryImportResult ReadSafari(JsonElement root,string sourceProfile,CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if(!ValidText(sourceProfile,1024,true) || root.ValueKind!=JsonValueKind.Object || !root.TryGetProperty("extensions",out var array) || array.ValueKind!=JsonValueKind.Array)throw new InvalidDataException("Safari extension inventory is invalid.");
        if(array.GetArrayLength()>MaximumEntries)throw new InventoryLimitException("Safari extension inventory exceeds 2,000 records; no inventory was returned.");
        var entries=new List<ProfileImportExtension>();var warnings=new HashSet<string>(StringComparer.Ordinal){"Safari extensions are listed for reference only. They come from the App Store and can't be installed here."};
        var seen=new HashSet<string>(StringComparer.Ordinal);var skipped=0;
        foreach(var item in array.EnumerateArray()) {
            cancellation.ThrowIfCancellationRequested();
            if(!DistinctObject(item) || !String(item,"composed_identifier",512,true,out var id) || !String(item,"display_name",512,true,out var name) || !String(item,"developer_name",512,false,out var developer)
                || !item.TryGetProperty("marketplace_lookup",out var lookup) || !DistinctObject(lookup)
                || !String(lookup,"store_identifier",512,false,out var store)
                || !String(lookup,"ios_extension_bundle_identifier",512,false,out var iosExtension)
                || !String(lookup,"ios_app_bundle_identifier",512,false,out var iosApp)
                || !String(lookup,"macos_extension_bundle_identifier",512,false,out var macExtension)
                || !String(lookup,"macos_app_bundle_identifier",512,false,out var macApp)
                || !seen.Add(id)) {skipped++;continue;}
            if(developer.Length==0 || store.Length==0)warnings.Add("Some Safari extensions have no developer or store details, so only their IDs were kept.");
            entries.Add(new("Safari",sourceProfile,id,name,"",developer,new(store,iosExtension,iosApp,macExtension,macApp)));
        }
        if(skipped!=0)warnings.Add("Safari extensions that were listed twice or couldn't be read were skipped.");
        cancellation.ThrowIfCancellationRequested();return Result(entries,skipped,warnings);
    }

    private static string LocalizedName(JsonElement manifest,string name,string directory,Budget budget,HashSet<string> warnings,CancellationToken cancellation)
    {
        if(!MessageName.IsMatch(name))return name;
        try {
            if(!String(manifest,"default_locale",64,true,out var locale) || !LocaleName.IsMatch(locale))throw new InvalidDataException();
            using var catalog=JsonDocument.Parse(ImportFiles.Text(budget.Read(Path.Combine(directory,"_locales",locale,"messages.json"),cancellation)),new(){MaxDepth=16});
            if(!DistinctObject(catalog.RootElement))throw new InvalidDataException();
            var messages=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
            foreach(var property in catalog.RootElement.EnumerateObject()) {
                cancellation.ThrowIfCancellationRequested();
                if(!DistinctObject(property.Value) || !String(property.Value,"message",512,false,out var message) || !messages.TryAdd(property.Name,message))throw new InvalidDataException();
            }
            var missing=false;
            var resolved=MessageName.Replace(name,match=>{if(messages.TryGetValue(match.Groups[1].Value,out var value))return value;missing=true;return match.Value;});
            if(missing || !ValidText(resolved,512,true))throw new InvalidDataException();
            warnings.Add("Extension names are shown in each extension's default language, which may not be the language the other browser uses.");
            return resolved;
        } catch(Exception error) when(InvalidSource(error)) {
            warnings.Add("One extension's name couldn't be found in its default language, so its internal name is shown.");return name;
        }
    }
    private static InventoryImportResult Result(List<ProfileImportExtension> entries,int skipped,HashSet<string> warnings)=>new(Array.AsReadOnly(entries.ToArray()),skipped,Array.AsReadOnly(warnings.Order(StringComparer.Ordinal).ToArray()));
    private static bool InvalidSource(Exception error)=>error is not InventoryLimitException && error is InvalidDataException or IOException or UnauthorizedAccessException or JsonException or ArgumentException;
    private static bool ValidText(string value,int maximum,bool required)=>value.Length<=maximum && (!required || !string.IsNullOrWhiteSpace(value)) && !value.Any(char.IsControl);
    private static bool String(JsonElement root,string key,int maximum,bool required,out string value)
    {
        value="";if(!root.TryGetProperty(key,out var field))return !required;
        if(field.ValueKind!=JsonValueKind.String)return false;value=field.GetString()!;return ValidText(value,maximum,required);
    }
    private static bool DistinctObject(JsonElement value)
    {
        if(value.ValueKind!=JsonValueKind.Object)return false;
        var names=new HashSet<string>(StringComparer.Ordinal);var count=0;
        foreach(var item in value.EnumerateObject())if(++count>4096 || !names.Add(item.Name))return false;
        return true;
    }
    private static bool TryDirectoryVersion(string text,out Version? version,out int ordinal)
    {
        ordinal=-1;var split=text.LastIndexOf('_');
        if(split>=0){var suffix=text[(split+1)..];if(suffix.Length is <1 or >2 || suffix.Length>1 && suffix[0]=='0' || !int.TryParse(suffix,NumberStyles.None,CultureInfo.InvariantCulture,out ordinal) || ordinal>99){version=null;return false;}text=text[..split];}
        return TryVersion(text,out version);
    }
    // Conservative documented package syntax, not every legacy/noncanonical
    // version tolerated by Chromium's installed-loader base::Version parser.
    private static bool TryVersion(string text,out Version? version)
    {
        version=null;var parts=text.Split('.');if(parts.Length is <1 or >4)return false;var values=new int[4];
        for(var i=0;i<parts.Length;i++)if(parts[i].Length==0 || parts[i].Length>1 && parts[i][0]=='0' || !ushort.TryParse(parts[i],NumberStyles.None,CultureInfo.InvariantCulture,out var number))return false;else values[i]=number;
        if(values.All(value=>value==0))return false;version=new(values[0],values[1],values[2],values[3]);return true;
    }
}
