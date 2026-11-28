using System.Globalization;
using System.Text.RegularExpressions;

namespace SakerBrowser.Extensions;

internal static class ExtensionPopupContentLayout
{
    // Only a computed, browser-read paint value reaches this parser. Parsing a
    // small rgb/rgba value cannot inject CSS into the extension document.
    internal static Windows.UI.Color? Background(string value)
    {
        if(value.Length>128)return null;
        var match=Regex.Match(value,@"\Argb(a)?\(\s*(\d{1,3})\s*,\s*(\d{1,3})\s*,\s*(\d{1,3})(?:\s*,\s*([01](?:\.\d{1,8})?))?\s*\)\z",RegexOptions.CultureInvariant,TimeSpan.FromMilliseconds(20));
        if(!match.Success)return null;
        if(!byte.TryParse(match.Groups[2].Value,out var red) || !byte.TryParse(match.Groups[3].Value,out var green) || !byte.TryParse(match.Groups[4].Value,out var blue))return null;
        var alpha=1.0;
        if(match.Groups[5].Success && (!double.TryParse(match.Groups[5].Value,NumberStyles.AllowDecimalPoint,CultureInfo.InvariantCulture,out alpha) || alpha<0 || alpha>1))return null;
        return Windows.UI.Color.FromArgb((byte)Math.Round(alpha*255),red,green,blue);
    }
}
