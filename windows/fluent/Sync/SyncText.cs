using System.Globalization;
using System.Text;

namespace SakerBrowser;

// Checks on text and values that come from other devices or the server.
internal static class SyncText
{
    // Control characters, line and paragraph separators, and the bidirectional marks, embeddings, overrides and isolates that
    // can disguise text. Other format characters stay, such as the joiners Persian, Arabic and Indic names and emoji need.
    internal static bool IsUnsafe(Rune rune)=>rune.Value is 0x2028 or 0x2029 or 0x200E or 0x200F or 0x061C or >=0x202A and <=0x202E or >=0x2066 and <=0x2069||Rune.GetUnicodeCategory(rune)==UnicodeCategory.Control;
    internal static bool HasUnsafe(string text)=>text.EnumerateRunes().Any(IsUnsafe);

    // Characters as people count them (grapheme clusters), as Saker for macOS counts them.
    internal static int Length(string text)=>new StringInfo(text).LengthInTextElements;
    internal static string Prefix(string text,int max)
    {
        if(text.Length<=max)return text;
        int at=0;
        for(int i=0;i<max&&at<text.Length;i++)at+=StringInfo.GetNextTextElementLength(text,at);
        return text[..at];
    }

    // Text received for showing: unsafe characters removed, at most `max` characters; null when empty.
    internal static string? Clean(string? text,int max)
    {
        if(text==null)return null;
        var output=new StringBuilder();int kept=0;
        foreach(var rune in text.EnumerateRunes()){if(IsUnsafe(rune))continue;if(kept++>=max*2)break;output.Append(rune.ToString());}
        string clean=Prefix(output.ToString().Trim(),max);
        return clean==""?null:clean;
    }

    // http or https with a host, no user information, at most 8192 bytes (spec 5.3).
    internal static bool ValidUrl(string? text)
    {
        if(text==null||text.Length>8192||Encoding.UTF8.GetByteCount(text)>8192)return false;
        if(!text.StartsWith("http://",StringComparison.OrdinalIgnoreCase)&&!text.StartsWith("https://",StringComparison.OrdinalIgnoreCase))return false;
        string rest=text[(text.IndexOf("://",StringComparison.Ordinal)+3)..];int end=rest.AsSpan().IndexOfAny("/?#\\");
        return !(end<0?rest:rest[..end]).Contains('@')&&Uri.TryCreate(text,UriKind.Absolute,out var uri)&&uri.Scheme is "http" or "https"&&uri.Host!=""&&uri.UserInfo=="";
    }

    // A received address as Saker stores and shows it: plain ASCII, with the host's encoded form, so a look-alike host or a
    // text-direction mark can't hide in a list. Null when it isn't an address Saker takes.
    internal static string? ReceivedUrl(string? text)
    {
        if(!ValidUrl(text))return null;
        if(Plain(text!))return text;
        var uri=new Uri(text!);
        try{
            string host=uri.HostNameType==UriHostNameType.IPv6?"["+uri.IdnHost.Trim('[',']')+"]":uri.IdnHost;
            string encoded=uri.Scheme+"://"+host+(uri.IsDefaultPort?"":":"+uri.Port.ToString(CultureInfo.InvariantCulture))+uri.GetComponents(UriComponents.PathAndQuery|UriComponents.Fragment,UriFormat.UriEscaped);
            return Plain(encoded)&&ValidUrl(encoded)?encoded:null;
        }catch(UriFormatException){return null;}
        static bool Plain(string text)=>text.All(c=>c is >='!' and <='~');
    }

    // The one form a profile may keep an address in (Uri's own), to tell whether two are the same.
    internal static string CanonicalUrl(string text)=>Uri.TryCreate(ReceivedUrl(text)??text,UriKind.Absolute,out var uri)?uri.AbsoluteUri:text;
    internal static bool SameUrl(string a,string b)=>a==b||CanonicalUrl(a)==CanonicalUrl(b);

    // A title keeps its address where it has none of its own.
    internal static string Title(string? text)=>Clean(text,4096)??"";

    internal static string Date(DateTimeOffset date)=>date.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'",CultureInfo.InvariantCulture);
    internal static string Date(long seconds)=>Date(DateTimeOffset.FromUnixTimeSeconds(Math.Clamp(seconds,-62_135_596_800,253_402_300_799)));
    private static readonly string[] DateFormats=["yyyy-MM-dd'T'HH:mm:ssK","yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK"];
    internal static DateTimeOffset? Date(string? text)=>text!=null&&(text.EndsWith('Z')||text.Length>6&&text[^6] is '+' or '-')
        &&DateTimeOffset.TryParseExact(text,DateFormats,CultureInfo.InvariantCulture,DateTimeStyles.AssumeUniversal,out var date)?date.ToUniversalTime():null;

    // A lower-case UUID exactly as spec 3.4 writes them, or null.
    internal static Guid? Uuid(string? text)=>text is {Length:36}&&Guid.TryParseExact(text,"D",out var id)&&id.ToString("D")==text?id:null;

    internal static bool ValidPlatform(string? text)=>text is {Length:>=1 and <=32}&&text.All(c=>char.IsAsciiLetterLower(c)||char.IsAsciiDigit(c)||c=='-');
    internal static bool ValidUsername(string text)=>text.Length is >=1 and <=64&&char.IsAsciiLetterOrDigit(text[0])&&text.All(c=>char.IsAsciiLetterOrDigit(c)||"._@+-".Contains(c));
    internal static bool ValidColour(string? text)=>text is {Length:7}&&text[0]=='#'&&text.Skip(1).All(char.IsAsciiHexDigitLower);
    internal static readonly string[] ProfileColours=["blue","purple","pink","red","orange","yellow","green","graphite"];

    // The Firefox id of an add-on: {<UUID>} or <name>@<domain>.
    internal static bool ValidFirefoxId(string id)
    {
        if(id.Length is <3 or >255||!id.All(char.IsAscii))return false;
        if(id[0]=='{'&&id[^1]=='}')return id.Length==38&&Guid.TryParseExact(id[1..^1],"D",out _);
        var parts=id.Split('@');
        static bool Allowed(char c)=>char.IsAsciiLetterOrDigit(c)||c is '-' or '.' or '_';
        return parts.Length==2&&parts[1]!=""&&parts[0].All(c=>Allowed(c)||c=='+')&&parts[1].All(Allowed);
    }
    internal static bool ValidBundleId(string id)=>id.Length is >=3 and <=255&&id.Split('.') is {Length:>=2} parts&&parts.All(p=>p!=""&&p.All(c=>char.IsAsciiLetterOrDigit(c)||c=='-'));
}
