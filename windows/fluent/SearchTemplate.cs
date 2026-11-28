using System.Text;

namespace SakerBrowser;

// Deliberately smaller than Chromium TemplateURL: one UTF-8 GET query value,
// with fixed HTTPS authority. Import and submission use this same policy.
internal static class SearchTemplate
{
    internal const string Revision="https-query-slot-v1",Slot="{searchTerms}";
    static readonly UTF8Encoding Utf8=new(false,true);
    static InvalidDataException Bad()=>new("Unsupported search template: use an HTTPS URL with one complete {searchTerms} query value, UTF-8 GET and no other macros or credentials");
    static bool Hex(char c)=>char.IsAsciiHexDigit(c);
    static bool Unreserved(char c)=>char.IsAsciiLetterOrDigit(c)||c is '-' or '.' or '_' or '~';
    internal static string Canonicalize(string template)
    {
        if(string.IsNullOrEmpty(template)||template.Length>8192||!template.StartsWith("https://",StringComparison.OrdinalIgnoreCase))throw Bad();
        int slot=template.IndexOf(Slot,StringComparison.Ordinal);
        if(slot<0||template.IndexOf(Slot,slot+Slot.Length,StringComparison.Ordinal)>=0)throw Bad();
        var literal=template.Remove(slot,Slot.Length);
        for(int i=0;i<literal.Length;i++){
            char c=literal[i];
            if(c<33||c>126||!(Unreserved(c)||":/?[]@!$&'()*+,;=%".Contains(c)))throw Bad();
            if(c=='%'){
                if(i+2>=literal.Length||!Hex(literal[i+1])||!Hex(literal[i+2]))throw Bad();
                int b=Convert.ToInt32(literal.Substring(i+1,2),16);
                if(b<32||b==127||b is 123 or 125)throw Bad();i+=2;
            }
        }
        if(literal.Contains("%s",StringComparison.OrdinalIgnoreCase))throw Bad();
        int query=template.IndexOf('?');if(query<8||slot<=query)throw Bad();
        string beforeQuery=template[..query];int slash=beforeQuery.IndexOf('/',8);
        string authority=slash<0?beforeQuery[8..]:beforeQuery[8..slash];
        if(authority.Contains('%')||authority.Contains('@')||authority.Length==0)throw Bad();
        string path=slash<0?"/":beforeQuery[slash..];
        foreach(string segment in path.Split('/')){
            string dots=segment.Replace("%2e",".",StringComparison.OrdinalIgnoreCase);
            if(dots is "." or "..")throw Bad();
        }
        var pairs=template[(query+1)..].Split('&');if(pairs.Length>16)throw Bad();
        var keys=new HashSet<string>(StringComparer.Ordinal);int slots=0;
        foreach(string pair in pairs){
            int eq=pair.IndexOf('=');if(eq<1||eq>64)throw Bad();string key=pair[..eq],value=pair[(eq+1)..];
            if(key.Any(c=>!Unreserved(c))||!keys.Add(key))throw Bad();
            if(value.Contains(Slot,StringComparison.Ordinal)){if(value!=Slot)throw Bad();slots++;}
        }
        if(slots!=1||!Uri.TryCreate(template.Replace(Slot,"query",StringComparison.Ordinal),UriKind.Absolute,out var uri)||uri.Scheme!="https"||uri.UserInfo!=""||uri.Fragment!=""||uri.HostNameType==UriHostNameType.Unknown||uri.Host.EndsWith('.'))throw Bad();
        string host=uri.IdnHost.ToLowerInvariant();if(uri.HostNameType==UriHostNameType.IPv6)host="["+host.Trim('[',']')+"]";
        return "https://"+host+(uri.IsDefaultPort?"":":"+uri.Port.ToString(System.Globalization.CultureInfo.InvariantCulture))+path+"?"+template[(query+1)..];
    }
    internal static string Authority(string template)=>new Uri(Canonicalize(template).Replace(Slot,"query",StringComparison.Ordinal)).Authority;
    internal static bool TryResolveQuery(BrowserSettings settings,SearchEngineSnapshot engines,string query,out string url,out string error)
    {
        url="";error="Choose a search provider in Settings before submitting a search.";
        string? template=settings.SearchProvider switch{
            "Bing"=>"https://www.bing.com/search?q={searchTerms}","Google"=>"https://www.google.com/search?q={searchTerms}",
            "DuckDuckGo"=>"https://duckduckgo.com/?q={searchTerms}","Brave"=>"https://search.brave.com/search?q={searchTerms}",
            "Custom"=>engines.Records.FirstOrDefault(r=>r.Id==settings.CustomSearchEngineId)?.Definition.Template,_=>null};
        if(template==null){if(settings.SearchProvider=="Custom")error="The selected custom search engine is unavailable. Review Settings.";return false;}
        return TryResolve(template,query,out url,out error);
    }
    internal static bool TryResolve(string template,string query,out string url,out string error)
    {
        url="";error="";
        try{
            var canonical=Canonicalize(template);
            if(string.IsNullOrWhiteSpace(query)||query.Length>2048||query.Any(char.IsControl))throw new InvalidDataException("Search text must contain 1–2048 characters without control characters");
            try{Utf8.GetByteCount(query);}catch(EncoderFallbackException){throw new InvalidDataException("Search text contains invalid Unicode");}
            int slot=canonical.IndexOf(Slot,StringComparison.Ordinal);var result=canonical[..slot]+Uri.EscapeDataString(query)+canonical[(slot+Slot.Length)..];
            if(result.Length>32768||!Uri.TryCreate(result,UriKind.Absolute,out var uri)||uri.Scheme!="https"||uri.UserInfo!=""||uri.Fragment!=""||uri.Authority!=new Uri(canonical.Replace(Slot,"query",StringComparison.Ordinal)).Authority)throw Bad();
            url=result;return true;
        }catch(InvalidDataException e){error=e.Message;return false;}
    }
}
