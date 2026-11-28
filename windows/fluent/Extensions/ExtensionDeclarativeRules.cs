using System.Net;
using System.Text;
using System.Text.Json;

namespace SakerBrowser.Extensions;

// Unintegrated candidate: only the original 1Password header-rule subset.
// Unsupported schema members fail validation; they are never silently ignored.
internal sealed record DnrHeaderEdit(string Header,string Operation,string? Value);
internal sealed record DnrStaticRuleset(string Id,bool Enabled,string Path,IReadOnlyList<DnrHeaderRule> Rules);
internal sealed record DnrRequestContext(Uri Url,string ResourceType,Uri? Initiator,bool NativeNavigation,object? InitiatingPackage);

// The admitted urlFilter subset is ASCII literals and '*', with substring
// semantics. It does not need a regex engine or a wall-clock regex deadline.
// Ordered literal segments preserve the admitted grammar without a timer or
// input/pattern backtracking; this is not a general regular-expression matcher.
internal sealed class DnrLiteralUrlFilter
{
    private sealed record Segment(char[] Text,int[] Prefix);
    private readonly Segment[] segments;private readonly bool sensitive;
    internal DnrLiteralUrlFilter(string pattern,bool sensitive)
    {
        this.sensitive=sensitive;
        segments=pattern.Split('*',StringSplitOptions.RemoveEmptyEntries).Select(part=>{
            var text=part.Select(character=>sensitive?character:Fold(character)).ToArray();var prefix=new int[text.Length];
            for(int index=1,matched=0;index<text.Length;index++){
                while(matched>0 && text[index]!=text[matched])matched=prefix[matched-1];
                if(text[index]==text[matched])matched++;prefix[index]=matched;
            }
            return new Segment(text,prefix);
        }).ToArray();
    }
    private static char Fold(char value)=>value is >= 'A' and <= 'Z'?(char)(value+('a'-'A')):value;
    internal bool IsMatch(string value)
    {
        // RequestUrl already canonicalizes IDN and escaped URI text. Literal
        // patterns are ASCII; ASCII folding is independent of user culture.
        // Each character is consumed at most once between successive segments;
        // KMP prefix fallback makes total work linear in URL + pattern length.
        var cursor=0;
        foreach(var segment in segments){
            var matched=0;
            while(cursor<value.Length){
                var character=value[cursor++];if(!sensitive)character=Fold(character);
                while(matched>0 && character!=segment.Text[matched])matched=segment.Prefix[matched-1];
                if(character==segment.Text[matched])matched++;
                if(matched==segment.Text.Length)break;
            }
            if(matched!=segment.Text.Length)return false;
        }
        return true;
    }
}

internal sealed class DnrHeaderRule(int id,int priority,string ruleset,bool session,JsonElement original,DnrLiteralUrlFilter? filter,
    string[] domains,string[] types,DnrHeaderEdit[] request,DnrHeaderEdit[] response)
{
    internal int Id {get;}=id;
    internal int Priority {get;}=priority;
    internal string Ruleset {get;}=ruleset;
    internal bool Session {get;}=session;
    internal JsonElement Original {get;}=original.Clone();
    internal IReadOnlyList<DnrHeaderEdit> Request {get;}=Array.AsReadOnly(request);
    internal IReadOnlyList<DnrHeaderEdit> Response {get;}=Array.AsReadOnly(response);
    internal bool Matches(DnrRequestContext context)
    {
        if(!DnrRuleParser.HttpUrl(context.Url) || !types.Contains(context.ResourceType,StringComparer.Ordinal))return false;
        var host=context.Url.IdnHost.ToLowerInvariant();
        static bool DomainMatches(string host,string domain)=>host==domain || !IPAddress.TryParse(domain.Trim('[',']'),out _) && host.EndsWith("."+domain,StringComparison.Ordinal);
        return (domains.Length==0 || domains.Any(domain=>DomainMatches(host,domain))) && (filter==null || filter.IsMatch(DnrRuleParser.RequestUrl(context.Url)));
    }
}

internal static class DnrRuleParser
{
    internal const int MaximumJsonBytes=1024*1024,MaximumStaticRules=1024,MaximumSessionRules=512,MaximumRulesets=16;
    internal static readonly string[] Types=["main_frame","sub_frame","stylesheet","script","image","font","xmlhttprequest","media","other"];
    private static readonly HashSet<string> RequestHeaders=new(StringComparer.Ordinal){"user-agent","accept-language","origin","sec-fetch-site"};
    private static readonly HashSet<string> ResponseHeaders=new(StringComparer.Ordinal){"access-control-allow-origin"};
    internal static bool HttpUrl(Uri url)=>url.IsAbsoluteUri && (url.Scheme is "http" or "https") && url.UserInfo.Length==0 && url.AbsoluteUri.Length<=8192;
    internal static string RequestUrl(Uri url)
    {
        if(!HttpUrl(url))throw new ArgumentException("A bounded native HTTP(S) URL is required.");
        return new UriBuilder(url){Host=url.IdnHost,Fragment=""}.Uri.GetComponents(UriComponents.HttpRequestUrl,UriFormat.UriEscaped);
    }
    internal static void Object(JsonElement value,params string[] allowed)
    {
        if(value.ValueKind!=JsonValueKind.Object)throw new InvalidDataException("Expected a declarative-rule object.");
        var seen=new HashSet<string>(StringComparer.Ordinal);
        foreach(var property in value.EnumerateObject())if(!seen.Add(property.Name) || !allowed.Contains(property.Name,StringComparer.Ordinal))throw new NotSupportedException("Unsupported or duplicate declarative-rule member: "+property.Name);
    }
    internal static string Text(JsonElement value,string key,int maximum=2048)
    {
        if(!value.TryGetProperty(key,out var field) || field.ValueKind!=JsonValueKind.String || field.GetString() is not {Length:>0} text
            || text.Length>maximum || text.Any(character=>character<32 || character>126))throw new InvalidDataException("Invalid declarative-rule text: "+key);
        return text;
    }
    internal static int Positive(JsonElement value,string key)
        =>value.TryGetProperty(key,out var field) && field.ValueKind==JsonValueKind.Number && field.TryGetInt32(out var number) && number>0?number:throw new InvalidDataException("Invalid positive rule identifier/priority.");
    internal static JsonElement Parse(byte[] bytes)
    {
        if(bytes.Length>MaximumJsonBytes)throw new InvalidDataException("Declarative rules exceed1MiB.");
        using var document=JsonDocument.Parse(bytes,new JsonDocumentOptions{MaxDepth=12});return document.RootElement.Clone();
    }
    internal static IReadOnlyList<DnrStaticRuleset> Static(JsonElement declaration,Func<string,byte[]> readOwnedResource)
    {
        Object(declaration,"rule_resources");
        if(!declaration.TryGetProperty("rule_resources",out var resources) || resources.ValueKind!=JsonValueKind.Array || resources.GetArrayLength()>MaximumRulesets)throw new InvalidDataException("Invalid static ruleset list.");
        var sets=new List<DnrStaticRuleset>();var ids=new HashSet<string>(StringComparer.Ordinal);var total=0;
        foreach(var resource in resources.EnumerateArray()){
            Object(resource,"id","enabled","path");var id=Text(resource,"id",128);var path=Text(resource,"path",1024);
            if(id[0]=='_' || id.Any(character=>!char.IsAsciiLetterOrDigit(character) && character!='_') || !ids.Add(id)
                || path.StartsWith('/') || path.Contains('\\') || path.Contains(':') || path.Split('/').Any(part=>part is "" or "." or "..") || !path.EndsWith(".json",StringComparison.OrdinalIgnoreCase))throw new InvalidDataException("Invalid static ruleset identity/path.");
            if(!resource.TryGetProperty("enabled",out var enabled) || enabled.ValueKind is not (JsonValueKind.True or JsonValueKind.False))throw new InvalidDataException("Missing static ruleset enabled state.");
            // The supplied browser-owned reader must enforce the current exact
            // package/path incarnation. No filesystem/URL access lives here.
            var rules=Rules(Parse(readOwnedResource(path)),id,false,MaximumStaticRules);
            if((total+=rules.Count)>MaximumStaticRules)throw new InvalidDataException("Static rule quota exceeded.");
            sets.Add(new(id,enabled.GetBoolean(),path,rules));
        }
        return sets.AsReadOnly();
    }
    internal static IReadOnlyList<DnrHeaderRule> Rules(JsonElement array,string ruleset,bool session,int maximum)
    {
        if(array.ValueKind!=JsonValueKind.Array || array.GetArrayLength()>maximum || Encoding.UTF8.GetByteCount(array.GetRawText())>MaximumJsonBytes)throw new InvalidDataException("Invalid declarative rule array/quota.");
        var ids=new HashSet<int>();var result=new List<DnrHeaderRule>();
        foreach(var value in array.EnumerateArray()){
            Object(value,"id","priority","action","condition");var id=Positive(value,"id");var priority=value.TryGetProperty("priority",out _)?Positive(value,"priority"):1;
            if(!ids.Add(id))throw new InvalidDataException("Duplicate declarative rule identifier.");
            var action=value.GetProperty("action");Object(action,"type","requestHeaders","responseHeaders");
            if(Text(action,"type")!="modifyHeaders")throw new NotSupportedException("Only the original modifyHeaders actions are implemented in this candidate.");
            var request=Headers(action,"requestHeaders",RequestHeaders);var response=Headers(action,"responseHeaders",ResponseHeaders);
            if(request.Length+response.Length==0)throw new InvalidDataException("A header rule must change at least one header.");
            var condition=value.GetProperty("condition");Object(condition,"urlFilter","isUrlFilterCaseSensitive","requestDomains","resourceTypes");
            var domains=Strings(condition,"requestDomains",128);foreach(var domain in domains)ValidateDomain(domain);
            var types=Strings(condition,"resourceTypes",Types.Length);if(types.Any(type=>!Types.Contains(type,StringComparer.Ordinal)))throw new NotSupportedException("Unsupported declarative resource type.");
            if(types.Length==0)types=Types.Where(type=>type!="main_frame").ToArray();
            var sensitive=false;if(condition.TryGetProperty("isUrlFilterCaseSensitive",out var caseValue)){
                if(caseValue.ValueKind is not (JsonValueKind.True or JsonValueKind.False))throw new InvalidDataException("Invalid URL-filter case flag.");sensitive=caseValue.GetBoolean();
            }
            DnrLiteralUrlFilter? filter=null;
            if(condition.TryGetProperty("urlFilter",out _)){
                var pattern=Text(condition,"urlFilter");
                if(pattern.Contains('|') || pattern.Contains('^'))throw new NotSupportedException("Anchor/separator URL filters are outside the original-package candidate.");
                // DNR filters are substring patterns unless explicitly anchored.
                // The original package uses only literals and '*'. No regex
                // supplied by an extension is executed or accepted implicitly.
                filter=new(pattern,sensitive);
            }
            result.Add(new(id,priority,ruleset,session,value,filter,domains,types,request,response));
        }
        return result.AsReadOnly();
    }
    private static string[] Strings(JsonElement value,string key,int maximum)
    {
        if(!value.TryGetProperty(key,out var array))return [];
        if(array.ValueKind!=JsonValueKind.Array || array.GetArrayLength() is <1 || array.GetArrayLength()>maximum)throw new InvalidDataException("Invalid declarative condition list.");
        var result=array.EnumerateArray().Select(field=>field.ValueKind==JsonValueKind.String && field.GetString() is {Length:>0 and <=253} text && text.All(character=>character>=33 && character<=126)?text:throw new InvalidDataException("Invalid declarative condition value.")).ToArray();
        if(result.Distinct(StringComparer.Ordinal).Count()!=result.Length)throw new InvalidDataException("Duplicate declarative condition value.");return result;
    }
    private static void ValidateDomain(string domain)
    {
        if(domain!=domain.ToLowerInvariant() || domain.Length>253)throw new InvalidDataException("A canonical lowercase ASCII domain is required.");
        if(IPAddress.TryParse(domain.Trim('[',']'),out var address)){
            var expected=address.AddressFamily==System.Net.Sockets.AddressFamily.InterNetworkV6?"["+address+"]":address.ToString();
            if(domain!=expected)throw new InvalidDataException("A canonical IP domain is required.");return;
        }
        if(domain.Split('.').Any(label=>label.Length is <1 or >63 || label[0]=='-' || label[^1]=='-' || label.Any(character=>!char.IsAsciiLetterOrDigit(character) && character!='-')))throw new InvalidDataException("Invalid canonical request domain.");
    }
    private static DnrHeaderEdit[] Headers(JsonElement action,string key,HashSet<string> allowed)
    {
        if(!action.TryGetProperty(key,out var headers))return [];
        if(headers.ValueKind!=JsonValueKind.Array || headers.GetArrayLength()>16)throw new InvalidDataException("Invalid header operation list.");
        var result=new List<DnrHeaderEdit>();var seen=new HashSet<string>(StringComparer.Ordinal);
        foreach(var header in headers.EnumerateArray()){
            Object(header,"header","operation","value");var name=Text(header,"header",256).ToLowerInvariant();var operation=Text(header,"operation",16);
            if(!allowed.Contains(name))throw new NotSupportedException("This candidate does not support the declared header: "+name);
            if(!seen.Add(name) || operation is not ("set" or "remove"))throw new NotSupportedException("Unsupported/duplicate header operation.");
            string? text=null;
            if(operation=="remove"){if(header.TryGetProperty("value",out _))throw new InvalidDataException("remove cannot specify value.");}
            else if(!header.TryGetProperty("value",out var field) || field.ValueKind!=JsonValueKind.String || (text=field.GetString()) is not {Length:>0 and <=8192} || text.Any(character=>character<32 || character>126))throw new InvalidDataException("Invalid/nonempty ASCII header value.");
            result.Add(new(name,operation,text));
        }
        return result.ToArray();
    }
}
