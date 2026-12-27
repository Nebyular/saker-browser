using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace SakerBrowser.Extensions;

internal sealed record ExtensionLocaleMessage(string Message,IReadOnlyDictionary<string,string> Placeholders);
internal sealed record ExtensionLocaleSnapshot(string UiLanguage,string[] AcceptLanguages,IReadOnlyDictionary<string,ExtensionLocaleMessage> Messages);

// Immutable per-package data, loaded before content/owned pages bootstrap.
// No catalog IO or browser IPC is needed for each localized UI string. Locale
// names never become arbitrary paths; only a bounded fallback chain is parsed.
internal sealed class ExtensionLocaleCatalog
{
    private const int CatalogBytes=512*1024,SnapshotBytes=1024*1024,MaximumMessages=16384;
    private static readonly Regex LocaleName=new("\\A[A-Za-z]{2,3}(?:[_-][A-Za-z0-9]{2,8}){0,2}\\z",RegexOptions.CultureInvariant);
    private static readonly Regex MessageName=new("\\A[A-Za-z0-9_@]{1,256}\\z",RegexOptions.CultureInvariant);
    private static readonly Regex ManifestToken=new("__MSG_([A-Za-z0-9_@]+)__",RegexOptions.CultureInvariant|RegexOptions.IgnoreCase);
    private static readonly Regex NamedToken=new(@"\$([A-Za-z0-9@_]+)\$",RegexOptions.CultureInvariant);
    private static readonly Regex PositionalToken=new(@"\$(?:([1-9]\d*)|(\$+))",RegexOptions.CultureInvariant);
    private static readonly UTF8Encoding StrictUtf8=new(false,true);
    internal ExtensionLocaleSnapshot Snapshot {get;}
    private ExtensionLocaleCatalog(ExtensionLocaleSnapshot snapshot)=>Snapshot=snapshot;
    // Where catalog bytes come from. The disk source keeps the original checks;
    // the manager supplies a verified source for sealed packages (D108).
    internal interface IFiles
    {
        bool LocalesExist();
        string[] LocaleNames();
        byte[] ReadMessages(string locale,int maximum);
    }
    private sealed class DiskFiles : IFiles
    {
        private readonly string root;
        internal DiskFiles(string packageDirectory){root=Path.GetFullPath(packageDirectory);CheckPlain(root);}
        public bool LocalesExist()=>Directory.Exists(Path.Combine(root,"_locales"));
        public string[] LocaleNames()
        {
            var locales=Path.Combine(root,"_locales");CheckPlain(locales);
            return Directory.GetDirectories(locales).Select(directory=>{CheckPlain(directory);return Path.GetFileName(directory);}).ToArray();
        }
        public byte[] ReadMessages(string locale,int maximum)
        {
            var path=Path.Combine(root,"_locales",locale,"messages.json");CheckPlain(path);var file=new FileInfo(path);
            if(!file.Exists || file.Length>maximum)throw new InvalidDataException("Missing or oversized locale catalog.");
            return File.ReadAllBytes(path);
        }
    }
    internal static ExtensionLocaleCatalog Load(string packageDirectory,string extensionId,string? defaultLocale,string? uiLanguage=null,IReadOnlyList<string>? acceptLanguages=null)
        =>Load(new DiskFiles(packageDirectory),extensionId,defaultLocale,uiLanguage,acceptLanguages);
    internal static ExtensionLocaleCatalog Load(IFiles files,string extensionId,string? defaultLocale,string? uiLanguage=null,IReadOnlyList<string>? acceptLanguages=null)
    {
        var language=string.IsNullOrWhiteSpace(uiLanguage)?CultureInfo.CurrentUICulture.Name:uiLanguage;
        if(language=="" || !LocaleName.IsMatch(language))language="en-US";
        language=language.Replace('_','-');
        var accepted=(acceptLanguages??new[]{language}).Where(value=>value!=null && LocaleName.IsMatch(value)).Select(value=>value.Replace('_','-')).Distinct(StringComparer.OrdinalIgnoreCase).Take(32).ToArray();
        if(accepted.Length==0)accepted=[language];
        var messages=new Dictionary<string,ExtensionLocaleMessage>(StringComparer.OrdinalIgnoreCase);
        if(defaultLocale==null && files.LocalesExist())throw new InvalidDataException("Packages with _locales require default_locale.");
        if(defaultLocale!=null) {
            if(!LocaleName.IsMatch(defaultLocale))throw new InvalidDataException("Invalid extension default_locale.");
            if(!files.LocalesExist())throw new InvalidDataException("Default locale catalog is missing.");
            var directories=files.LocaleNames();if(directories.Length>256)throw new InvalidDataException("Too many extension locales.");
            var available=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
            foreach(var name in directories){if(!LocaleName.IsMatch(name))throw new InvalidDataException("Invalid extension locale directory.");if(!available.TryAdd(name.Replace('-','_'),name))throw new InvalidDataException("Duplicate extension locales.");}
            var fallback=defaultLocale.Replace('-','_');if(!available.ContainsKey(fallback))throw new InvalidDataException("Default locale catalog is missing.");
            var requested=language.Replace('-','_');var baseLanguage=requested.Split('_')[0];
            // Later, more specific catalogs replace whole message entries.
            // Missing keys retain the declared default translation.
            foreach(var locale in new[]{fallback,baseLanguage,requested}.Reverse().Distinct(StringComparer.OrdinalIgnoreCase).Reverse()) {
                if(!available.TryGetValue(locale,out var directory))continue;
                foreach(var pair in ReadCatalog(files.ReadMessages(directory,CatalogBytes)))messages[pair.Key]=pair.Value;
            }
        }
        var rtl=false;try{rtl=CultureInfo.GetCultureInfo(language).TextInfo.IsRightToLeft;}catch(CultureNotFoundException) { }
        void Reserved(string name,string text)=>messages[name]=new(text,new Dictionary<string,string>());
        Reserved("@@extension_id",extensionId);Reserved("@@ui_locale",language.Replace('-','_'));Reserved("@@bidi_dir",rtl?"rtl":"ltr");Reserved("@@bidi_reversed_dir",rtl?"ltr":"rtl");Reserved("@@bidi_start_edge",rtl?"right":"left");Reserved("@@bidi_end_edge",rtl?"left":"right");
        var snapshot=new ExtensionLocaleSnapshot(language,accepted,messages.ToDictionary(pair=>pair.Key.ToLowerInvariant(),pair=>pair.Value,StringComparer.Ordinal));
        if(JsonSerializer.SerializeToUtf8Bytes(snapshot).Length>SnapshotBytes)throw new InvalidDataException("Localized extension snapshot exceeds quota.");
        return new(snapshot);
    }
    private static Dictionary<string,ExtensionLocaleMessage> ReadCatalog(byte[] bytes)
    {
        if(bytes.Length>CatalogBytes)throw new InvalidDataException("Missing or oversized locale catalog.");
        using var parsed=JsonDocument.Parse(StrictUtf8.GetString(bytes),new JsonDocumentOptions{MaxDepth=16});
        if(parsed.RootElement.ValueKind!=JsonValueKind.Object)throw new InvalidDataException("Invalid locale catalog.");
        var result=new Dictionary<string,ExtensionLocaleMessage>(StringComparer.OrdinalIgnoreCase);
        foreach(var entry in parsed.RootElement.EnumerateObject()) {
            if(result.Count>=MaximumMessages || !MessageName.IsMatch(entry.Name) || entry.Name.StartsWith("@@",StringComparison.Ordinal))throw new InvalidDataException("Invalid localized message name or quota.");
            if(entry.Value.ValueKind!=JsonValueKind.Object || !entry.Value.TryGetProperty("message",out var value) || value.ValueKind!=JsonValueKind.String || value.GetString() is not {} message || message.Length>65536 || message.Contains('\0'))throw new InvalidDataException("Invalid localized message.");
            var placeholders=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
            if(entry.Value.TryGetProperty("placeholders",out var declared)) {
                if(declared.ValueKind!=JsonValueKind.Object)throw new InvalidDataException("Invalid localized placeholders.");
                foreach(var pair in declared.EnumerateObject()) {
                    if(placeholders.Count>=64 || !MessageName.IsMatch(pair.Name) || pair.Value.ValueKind!=JsonValueKind.Object || !pair.Value.TryGetProperty("content",out var content) || content.ValueKind!=JsonValueKind.String || content.GetString() is not {} text || text.Length>8192 || text.Contains('\0') || !placeholders.TryAdd(pair.Name.ToLowerInvariant(),text))throw new InvalidDataException("Invalid localized placeholder.");
                }
            }
            if(!result.TryAdd(entry.Name.ToLowerInvariant(),new(message,placeholders)))throw new InvalidDataException("Duplicate localized message.");
        }
        return result;
    }
    private static void CheckPlain(string path)
    {
        if(!File.Exists(path) && !Directory.Exists(path))throw new InvalidDataException("Locale resource is missing.");
        if((File.GetAttributes(path)&FileAttributes.ReparsePoint)!=0)throw new InvalidDataException("Locale resources cannot be links.");
    }
    internal string GetMessage(string name,IReadOnlyList<string>? substitutions=null)
    {
        if(name==null || !Snapshot.Messages.TryGetValue(name.ToLowerInvariant(),out var entry))return "";
        substitutions??=[];if(substitutions.Count>256 || substitutions.Any(value=>value==null || value.Length>65536))throw new ArgumentException("Invalid localized substitutions.");
        // Firefox compiles named references first, then positive positions and
        // dollar runs. Each run loses one dollar; $0 stays literal. Do not apply
        // either phase to the caller's replacement data (Firefox 2b71df5b...).
        string Replace(string text,Regex pattern,Func<Match,string> replacement) {
            var output=new StringBuilder();var position=0;
            void Append(string value){if(output.Length+value.Length>SnapshotBytes)throw new InvalidDataException("Localized message exceeds quota.");output.Append(value);}
            foreach(Match match in pattern.Matches(text)){Append(text[position..match.Index]);Append(replacement(match));position=match.Index+match.Length;}
            Append(text[position..]);return output.ToString();
        }
        var named=Replace(entry.Message,NamedToken,match=>entry.Placeholders.TryGetValue(match.Groups[1].Value.ToLowerInvariant(),out var content)?content:"");
        return Replace(named,PositionalToken,match=>match.Groups[2].Success?match.Groups[2].Value:int.TryParse(match.Groups[1].Value,out var slot) && slot<=substitutions.Count?substitutions[slot-1]:"");
    }
    internal JsonElement LocalizeManifest(JsonElement raw)
    {
        var manifest=JsonNode.Parse(raw.GetRawText()) as JsonObject??throw new InvalidDataException("Invalid manifest.");
        var manifestBudget=Encoding.UTF8.GetByteCount(raw.GetRawText());
        // Each message is expanded once, however often the manifest repeats it.
        var resolved=new Dictionary<string,string>(StringComparer.Ordinal);
        string Translate(string text) {
            var output=new StringBuilder();var position=0;
            void Append(string value){if(output.Length+value.Length>65536)throw new InvalidDataException("Localized manifest field exceeds quota.");output.Append(value);}
            foreach(Match match in ManifestToken.Matches(text)) {
                Append(text[position..match.Index]);var name=match.Groups[1].Value;var key=name.ToLowerInvariant();if(!Snapshot.Messages.ContainsKey(key))throw new InvalidDataException("Manifest localization message is missing: "+name);
                if(!resolved.TryGetValue(key,out var message))resolved[key]=message=GetMessage(key);Append(message);position=match.Index+match.Length;
            }
            Append(text[position..]);return output.ToString();
        }
        void Field(JsonObject obj,string field){if(obj[field] is JsonValue value && value.TryGetValue<string>(out var text)){var localized=Translate(text);manifestBudget+=Encoding.UTF8.GetByteCount(localized)-Encoding.UTF8.GetByteCount(text);if(manifestBudget>SnapshotBytes)throw new InvalidDataException("Localized manifest exceeds quota.");obj[field]=localized;}}
        void Icons(JsonObject obj,string field){if(obj[field] is JsonObject icons){foreach(var key in icons.Select(pair=>pair.Key).ToArray())Field(icons,key);}else Field(obj,field);}
        foreach(var field in new[]{"name","short_name","description","homepage_url","options_page"})Field(manifest,field);
        Icons(manifest,"icons");
        foreach(var key in new[]{"action","browser_action","page_action"})if(manifest[key] is JsonObject action){Field(action,"default_title");Field(action,"default_popup");Icons(action,"default_icon");}
        if(manifest["options_ui"] is JsonObject options)Field(options,"page");
        if(manifest["commands"] is JsonObject commands)foreach(var command in commands.Select(pair=>pair.Value).OfType<JsonObject>())Field(command,"description");
        // Permissions, match patterns, script arrays and object keys are not
        // localized implicitly. Actual localized resource paths still pass the
        // manager's ordinary containment/existence checks before execution.
        var result=JsonSerializer.SerializeToElement(manifest);if(Encoding.UTF8.GetByteCount(result.GetRawText())>SnapshotBytes)throw new InvalidDataException("Localized manifest exceeds quota.");return result;
    }
}
