using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SakerBrowser;

// Reads only an explicitly selected stored default, never an effective source
// PrefService value. Mirrors, account values, GUIDs and sibling files are not
// fallbacks. Definitions are pinned by chromium-search-import-scope-20261105:
// Chromium a733b5af… / public search_engines_data 5dc9f1af… . Source templates
// are compared, never expanded, executed, persisted or used for a network call.
internal static class ImportChromiumSearchPreferences
{
    private const string Field="default_search_provider_data.template_url_data";
    private const string GoogleTemplate="{google:baseURL}search?q={searchTerms}&{google:RLZ}{google:originalQueryForSuggestion}{google:assistedQueryStats}{google:searchFieldtrialParameter}{google:language}{google:prefetchSource}{google:searchClient}{google:sourceId}{google:searchSource}{google:contextualSearchVersion}ie={inputEncoding}";
    private static readonly (int Id,string Provider,string Keyword,string Url)[] Builtins=[
        (1,"Google","google.com",GoogleTemplate),
        (3,"Bing","bing.com","https://www.bing.com/search?q={searchTerms}"),
        (92,"DuckDuckGo","duckduckgo.com","https://duckduckgo.com/?q={searchTerms}"),
        (109,"Brave","search.brave.com","https://search.brave.com/search?q={searchTerms}")];
    private static readonly HashSet<string> Strings=["id","short_name","keyword","synced_guid","url","suggestions_url","image_url","image_translate_url","new_tab_url","contextual_search_url","favicon_url","logo_url","doodle_url","originating_url","search_url_post_params","suggestions_url_post_params","image_url_post_params","image_search_branding_label","image_translate_source_language_param_key","image_translate_target_language_param_key","date_created","last_modified","last_visited"];
    private static readonly HashSet<string> Integers=["prepopulate_id","starter_pack_id","policy_origin","usage_count","is_active"];
    private static readonly HashSet<string> Booleans=["safe_for_autoreplace","disabled_by_policy","created_from_play_api","featured_by_policy","require_shortcut","preconnect_to_search_url","prefetch_likely_navigations","send_x_geo_header","enforced_by_policy"];
    private static readonly HashSet<string> Lists=["input_encodings","alternate_urls","search_intent_params"];

    internal static ImportPreferencesResult Read(string path,CancellationToken cancellation=default)
    {
        using var input=ImportFiles.Open(path,ImportFiles.TextLimit);var bytes=ImportFiles.ReadSensitive(input,ImportFiles.TextLimit,cancellation);
        try {
            var result=Parse(bytes,cancellation);cancellation.ThrowIfCancellationRequested();ImportFiles.VerifyOpenPath(input,path);
            input.Position=0;var digest=SHA256.HashData(input);
            if(input.Length!=bytes.LongLength || !CryptographicOperations.FixedTimeEquals(digest,SHA256.HashData(bytes)))throw new InvalidDataException("Search preferences changed while being reviewed");
            ImportFiles.VerifyOpenPath(input,path);cancellation.ThrowIfCancellationRequested();return result;
        } finally {CryptographicOperations.ZeroMemory(bytes);}
    }
    internal static ImportPreferencesResult Parse(ReadOnlyMemory<byte> bytes,CancellationToken cancellation=default)
    {
        cancellation.ThrowIfCancellationRequested();if(bytes.Length>ImportFiles.TextLimit)throw new InvalidDataException("Search preferences exceeds 20 MiB");
        _=new UTF8Encoding(false,true).GetCharCount(bytes.Span);
        using var document=JsonDocument.Parse(bytes,new(){MaxDepth=32});var root=document.RootElement;
        if(root.ValueKind!=JsonValueKind.Object)throw new InvalidDataException("Search preferences must be a JSON object");
        JsonElement? One(JsonElement owner,string name){JsonElement? found=null;foreach(var property in owner.EnumerateObject()){cancellation.ThrowIfCancellationRequested();if(property.NameEquals(name)){if(found!=null)throw new InvalidDataException("Search preferences contains a duplicate reviewed field");found=property.Value;}}return found;}
        ImportPreferencesResult Omit(string reason)=>new(null,Array.AsReadOnly(new[]{new ImportPreferencesOmission(Field,reason)}));
        var parent=One(root,"default_search_provider_data");
        if(parent==null)return Omit("No explicit stored default search choice; mirrors, sync pointers and browser fallback are not inferred");
        if(parent.Value.ValueKind!=JsonValueKind.Object)throw new InvalidDataException("Stored search-provider section must be an object");
        var selected=One(parent.Value,"template_url_data");
        if(selected==null)return Omit("No primary stored default search choice in this file; a mirror is not used as a fallback");
        if(selected.Value.ValueKind!=JsonValueKind.Object)throw new InvalidDataException("Stored default search choice must be an object");
        var data=selected.Value;var names=new HashSet<string>(StringComparer.Ordinal);var unsupported=false;
        foreach(var property in data.EnumerateObject()) {
            cancellation.ThrowIfCancellationRequested();if(!names.Add(property.Name))throw new InvalidDataException("Stored search choice contains a duplicate field");
            if(Strings.Contains(property.Name))_=Text(property.Value,property.Name is "short_name" or "keyword"?512:8192);
            else if(Integers.Contains(property.Name)){if(property.Value.ValueKind!=JsonValueKind.Number || !property.Value.TryGetInt32(out _))throw new InvalidDataException("Stored search integer field is invalid");}
            else if(Booleans.Contains(property.Name)){if(property.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))throw new InvalidDataException("Stored search boolean field is invalid");}
            else if(Lists.Contains(property.Name)){if(property.Value.ValueKind!=JsonValueKind.Array || property.Value.GetArrayLength()>32)throw new InvalidDataException("Stored search list field is invalid");foreach(var item in property.Value.EnumerateArray())_=Text(item,8192);}
            else unsupported=true;
        }
        if(unsupported)return Omit("Unknown or extension-specific search-choice fields are unsupported");
        if(new[]{"short_name","keyword","url","prepopulate_id"}.Any(name=>!names.Contains(name)))return Omit("The stored default search choice is incomplete");
        var title=Text(data.GetProperty("short_name"),512);var keyword=Text(data.GetProperty("keyword"),512);var url=Text(data.GetProperty("url"),8192);var id=data.GetProperty("prepopulate_id").GetInt32();
        if(string.IsNullOrWhiteSpace(title) || keyword.Length==0 || url.Length==0)return Omit("The stored default search choice is incomplete");
        bool Flag(string name)=>data.TryGetProperty(name,out var flag) && flag.GetBoolean();
        int Number(string name)=>data.TryGetProperty(name,out var number)?number.GetInt32():0;
        if(Number("policy_origin")!=0 || Number("starter_pack_id")!=0 || new[]{"disabled_by_policy","enforced_by_policy","featured_by_policy","created_from_play_api","require_shortcut"}.Any(Flag))return Omit("Policy, disabled, starter-pack or regulatory search choices are unsupported");
        if(data.TryGetProperty("search_url_post_params",out var post) && Text(post,8192).Length!=0)return Omit("POST search requests are unsupported");
        if(data.TryGetProperty("input_encodings",out var encodings) && encodings.EnumerateArray().Any(value=>!string.Equals(value.GetString(),"UTF-8",StringComparison.OrdinalIgnoreCase)))return Omit("Customized input encodings are unsupported");
        var builtin=Builtins.FirstOrDefault(value=>value.Id==id && value.Keyword==keyword && value.Url==url);
        if(builtin.Provider==null)return Omit("Custom, changed or unrecognized search templates are unsupported; no provider is guessed from its name or ID");
        cancellation.ThrowIfCancellationRequested();
        return new(new ProfileImportSettingsPatch(null,builtin.Provider),Array.AsReadOnly(new[]{new ImportPreferencesOmission(Field,"Only this app's builtin provider is selected; source suggestions, images, new-tab behavior, parameters and protected/effective state are not imported or authenticated")}));
    }
    private static string Text(JsonElement value,int maximum)
    {
        if(value.ValueKind!=JsonValueKind.String || value.GetString() is not {} text || text.Length>maximum || text.Any(char.IsControl))throw new InvalidDataException("Stored search text field is invalid");
        try{_=new UTF8Encoding(false,true).GetByteCount(text);}catch(EncoderFallbackException){throw new InvalidDataException("Stored search text contains invalid Unicode");}return text;
    }
}
