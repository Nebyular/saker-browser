using System.Globalization;
using System.Text;

namespace SakerBrowser;

// One filter for text that a website, server or extension chose and that the
// browser shows in its own interface or uses in a file name.
internal static class DisplayText
{
    // Removes control, format (bidirectional overrides, zero-width), line and
    // paragraph separator characters and unpaired surrogates, joins runs of
    // white space, and shortens the result to a maximum number of characters.
    internal static string Clean(string? value,int maximum=128)
    {
        if(string.IsNullOrEmpty(value))return "";
        var result=new StringBuilder(Math.Min(value.Length,maximum));var space=false;
        for(var index=0;index<value.Length;index++){
            var size=1;
            if(char.IsHighSurrogate(value[index]) && index+1<value.Length && char.IsLowSurrogate(value[index+1]))size=2;
            else if(char.IsSurrogate(value[index]))continue;
            var category=CharUnicodeInfo.GetUnicodeCategory(value,index);
            if(category is UnicodeCategory.Control or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator or UnicodeCategory.SpaceSeparator){space=true;continue;}
            if(category==UnicodeCategory.Format){index+=size-1;continue;}
            var gap=space && result.Length!=0?1:0;
            if(result.Length+gap+size>maximum){if(result.Length!=0 && maximum>1){if(result.Length>=maximum)result.Length=maximum-1;if(char.IsHighSurrogate(result[^1]))result.Length--;result.Append('…');}break;}
            if(gap!=0)result.Append(' ');
            space=false;result.Append(value,index,size);index+=size-1;
        }
        return result.ToString();
    }
}
