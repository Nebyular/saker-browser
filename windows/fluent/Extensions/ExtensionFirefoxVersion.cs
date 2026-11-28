using System.Text.Json;
using System.Text.RegularExpressions;

namespace SakerBrowser.Extensions;

// Project decision, 28 Nov 2026 ("Warn on the card"): an add-on whose
// browser_specific_settings.gecko (or MV2 applications.gecko) asks for a
// Firefox version beyond Saker's extension support is admitted, and its card
// and store review show a warning. It never disables the add-on and changes
// no protection or blocker state.
internal static partial class ExtensionFirefoxVersion
{
    // Internal only, for this comparison: never shown to pages, the user agent
    // or runtime.getBrowserInfo (D036). Raise it as Firefox APIs land in Saker.
    private const string ApiLevel="128.0";

    internal static string? Warning(JsonElement manifest,int manifestVersion)
    {
        JsonElement settings;
        if(manifest.TryGetProperty("browser_specific_settings",out var modern))settings=modern;
        else if(manifestVersion==2 && manifest.TryGetProperty("applications",out var legacy))settings=legacy;
        else return null;
        if(settings.ValueKind!=JsonValueKind.Object || !settings.TryGetProperty("gecko",out var gecko) || gecko.ValueKind!=JsonValueKind.Object)return null;
        string? Text(string key)=>gecko.TryGetProperty(key,out var value) && value.ValueKind==JsonValueKind.String?value.GetString():null;
        if(Text("strict_min_version") is {} min && Compare(min,ApiLevel)>0)
            return "This add-on asks for Firefox "+min+" or later, newer than Saker's extension support. Some of its features may not work.";
        if(Text("strict_max_version") is {} max && Compare(max,ApiLevel)<0)
            return "This add-on asks for Firefox "+max+" or earlier, older than Saker's extension support. Some of its features may not work.";
        return null;
    }

    // Firefox's toolkit version format: dot-separated parts, each a number, a
    // string, a number and a rest (for example 109.0a1); "*" is infinite and a
    // missing or empty part is 0. An empty string sorts after a non-empty one, so 1.0
    // is newer than 1.0a1; "+" after a number means the next number's "pre".
    // A malformed value gives null, and then no warning.
    internal static int? Compare(string a,string b)
    {
        if(Parse(a) is not {} left || Parse(b) is not {} right)return null;
        for(var index=0;index<Math.Max(left.Count,right.Count);index++){
            var x=index<left.Count?left[index]:Zero;var y=index<right.Count?right[index]:Zero;
            var order=x.A.CompareTo(y.A);if(order==0)order=CompareText(x.B,y.B);if(order==0)order=x.C.CompareTo(y.C);if(order==0)order=CompareText(x.D,y.D);
            if(order!=0)return Math.Sign(order);
        }
        return 0;
    }
    private readonly record struct Part(long A,string B,long C,string D);
    private static readonly Part Zero=new(0,"",0,"");
    private static int CompareText(string x,string y)=>x==y?0:x.Length==0?1:y.Length==0?-1:string.CompareOrdinal(x,y);
    [GeneratedRegex(@"^(\d{0,9})([A-Za-z+*-]*)(\d{0,9})([A-Za-z0-9+*-]*)$")]
    private static partial Regex PartPattern();
    private static List<Part>? Parse(string text)
    {
        if(text.Length is 0 or >64)return null;
        var parts=new List<Part>();
        foreach(var piece in text.Split('.')){
            if(parts.Count==16)return null;
            if(piece.Length==0){parts.Add(Zero);continue;} // As Firefox: an empty part is 0 ("129." = "129.0", FF9).
            if(piece=="*"){parts.Add(new(long.MaxValue,"",0,""));continue;}
            var match=PartPattern().Match(piece);if(!match.Success)return null;
            var a=match.Groups[1].Value.Length==0?0:long.Parse(match.Groups[1].Value,System.Globalization.CultureInfo.InvariantCulture);
            var b=match.Groups[2].Value;if(b=="+"){a++;b="pre";}
            var c=match.Groups[3].Value.Length==0?0:long.Parse(match.Groups[3].Value,System.Globalization.CultureInfo.InvariantCulture);
            parts.Add(new(a,b,c,match.Groups[4].Value));
        }
        return parts;
    }
}
