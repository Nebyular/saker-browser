using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SakerBrowser.Extensions;

internal readonly record struct ExtensionThemeColor(byte R,byte G,byte B,byte A);
internal sealed record ExtensionThemeSnapshot(JsonElement Details,IReadOnlyDictionary<string,ExtensionThemeColor> Colors);
internal interface IExtensionThemeHost
{
    // Called only on the shell dispatcher, outside native synchronous IPC.
    // Null restores the original local values and system/Mica appearance.
    void ApplyTheme(ExtensionThemeSnapshot? snapshot);
    // Revocation is authoritative even if painting fails: future refresh must
    // not restore a disabled/uninstalled owner's previous desired snapshot.
    void RevokeTheme(ExtensionThemeSnapshot? snapshot);
}
internal static class ExtensionThemeModel
{
    internal const int MaximumDetailsBytes=16*1024;
    private static readonly HashSet<string> Colors=new(StringComparer.Ordinal){"accentcolor","frame","ntp_background","ntp_text","popup","popup_text","sidebar","sidebar_border","sidebar_text","tab_background_text","tab_loading","textcolor","toolbar","toolbar_text","toolbar_field","toolbar_field_text"};
    private static readonly Dictionary<string,string> Names=new(StringComparer.OrdinalIgnoreCase){["black"]="#000000",["silver"]="#c0c0c0",["gray"]="#808080",["grey"]="#808080",["white"]="#ffffff",["maroon"]="#800000",["red"]="#ff0000",["purple"]="#800080",["fuchsia"]="#ff00ff",["green"]="#008000",["lime"]="#00ff00",["olive"]="#808000",["yellow"]="#ffff00",["navy"]="#000080",["blue"]="#0000ff",["teal"]="#008080",["aqua"]="#00ffff",["orange"]="#ffa500",["transparent"]="#00000000"};
    // A documented CSS color subset: comma-separated byte rgb/rgba, with an
    // optional fractional alpha. No evaluation, browser DOM or locale parsing.
    private static readonly Regex Function=new(@"\A(rgb|rgba)\(\s*([0-9]{1,3})\s*,\s*([0-9]{1,3})\s*,\s*([0-9]{1,3})(?:\s*,\s*([0-9]+(?:\.[0-9]*)?|\.[0-9]+))?\s*\)\z",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant|RegexOptions.NonBacktracking,TimeSpan.FromMilliseconds(25));
    internal static ExtensionThemeSnapshot Parse(JsonElement details)
    {
        if(details.ValueKind!=JsonValueKind.Object || System.Text.Encoding.UTF8.GetByteCount(details.GetRawText())>MaximumDetailsBytes)throw new ArgumentException("Expected a bounded color-only theme object.");
        var result=new Dictionary<string,ExtensionThemeColor>(StringComparer.Ordinal);var fields=new HashSet<string>(StringComparer.Ordinal);
        foreach(var field in details.EnumerateObject()){
            if(!fields.Add(field.Name))throw new ArgumentException("Duplicate theme property.");
            if(field.Name!="colors")throw new NotSupportedException("Only color theme updates are implemented; images, properties and experiments are unavailable.");
            if(field.Value.ValueKind!=JsonValueKind.Object)throw new ArgumentException("Theme colors must be an object.");
            foreach(var item in field.Value.EnumerateObject()){
                if(!Colors.Contains(item.Name))throw new NotSupportedException("This theme color property is not implemented: "+item.Name);
                if(!result.TryAdd(item.Name,ParseColor(item.Value)))throw new ArgumentException("Duplicate theme color.");
            }
        }
        // Details are the caller's immutable declarative values. Dormant
        // sidebar fields and Firefox's deprecated ignored aliases are retained
        // without inventing a sidebar or extra visual behavior in the shell.
        return new(details.Clone(),new System.Collections.ObjectModel.ReadOnlyDictionary<string,ExtensionThemeColor>(result));
    }
    internal static ExtensionThemeColor ParseColor(JsonElement value)
    {
        static byte Byte(JsonElement item){if(!item.TryGetInt32(out var number) || number is <0 or >255)throw new ArgumentException("Theme RGB channels must be bytes.");return(byte)number;}
        static byte Alpha(double value){if(!double.IsFinite(value) || value is <0 or >1)throw new ArgumentException("Theme alpha must be between zero and one.");return(byte)Math.Round(value*255,MidpointRounding.AwayFromZero);}
        if(value.ValueKind==JsonValueKind.Array){var parts=value.EnumerateArray().ToArray();if(parts.Length is not (3 or 4))throw new ArgumentException("Expected RGB bytes or RGBA with fractional alpha.");return new(Byte(parts[0]),Byte(parts[1]),Byte(parts[2]),parts.Length==3?(byte)255:parts[3].ValueKind==JsonValueKind.Number && parts[3].TryGetDouble(out var alpha)?Alpha(alpha):throw new ArgumentException("Invalid theme alpha."));}
        if(value.ValueKind!=JsonValueKind.String || value.GetString() is not {Length:>0 and <=128} original || original.Any(char.IsControl))throw new ArgumentException("Invalid theme color.");
        var text=original.Trim();if(Names.TryGetValue(text,out var named))text=named;
        if(text.StartsWith('#')){
            var hex=text[1..];if(hex.Length is 3 or 4)hex=string.Concat(hex.Select(character=>new string(character,2)));
            if(hex.Length is not (6 or 8) || !hex.All(Uri.IsHexDigit))throw new ArgumentException("Invalid theme hex color.");
            return new(byte.Parse(hex[..2],NumberStyles.HexNumber,CultureInfo.InvariantCulture),byte.Parse(hex.Substring(2,2),NumberStyles.HexNumber,CultureInfo.InvariantCulture),byte.Parse(hex.Substring(4,2),NumberStyles.HexNumber,CultureInfo.InvariantCulture),hex.Length==8?byte.Parse(hex.Substring(6,2),NumberStyles.HexNumber,CultureInfo.InvariantCulture):(byte)255);
        }
        var match=Function.Match(text);
        if(match.Success){var rgba=match.Groups[1].Value.Equals("rgba",StringComparison.OrdinalIgnoreCase);if(rgba!=match.Groups[5].Success)throw new ArgumentException("Theme rgb/rgba channel count is invalid.");
            var channels=Enumerable.Range(2,3).Select(index=>int.Parse(match.Groups[index].Value,CultureInfo.InvariantCulture)).ToArray();if(channels.Any(channel=>channel>255))throw new ArgumentException("Theme RGB channels must be bytes.");
            return new((byte)channels[0],(byte)channels[1],(byte)channels[2],rgba?Alpha(double.Parse(match.Groups[5].Value,CultureInfo.InvariantCulture)):(byte)255);
        }
        throw new NotSupportedException("Use a supported named color, #RGB/#RGBA/#RRGGBB/#RRGGBBAA, comma-separated rgb/rgba, or RGB(A) channel array.");
    }
}
