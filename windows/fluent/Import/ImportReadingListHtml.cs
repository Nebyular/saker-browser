using System.Globalization;
using System.Net;
using System.Text;

namespace SakerBrowser;

internal sealed record ReadingListHtmlImport(IReadOnlyList<ProfileImportReadingList> Entries,int Skipped);

// This deliberately selected data format is an inert list of Netscape-style A
// entries, not a rendered DOM or an automatic classification of bookmark folders.
// No base resolution, resource loading, read-state inference or script runs here.
internal static class ImportReadingListHtml
{
    private sealed record Tag(string Name,bool Closing,bool SelfClosing,string Attributes,int End);
    private static readonly HashSet<string> Inline=new(StringComparer.OrdinalIgnoreCase){"b","strong","em","i","span","u","s","small","code","br"};
    private static bool NameStart(char c)=>char.IsAsciiLetter(c) || c is '_' or ':';
    private static bool NamePart(char c)=>NameStart(c) || char.IsAsciiDigit(c) || c is '-' or '.';
    private static bool Raw(string name)=>name is "script" or "style" or "noscript" or "title" or "textarea" or "xmp" or "iframe" or "noembed";
    private static InvalidDataException Malformed()=>new("Unsupported or malformed Reading List HTML; choose a complete Netscape-style link export.");

    internal static ReadingListHtmlImport Parse(string html,CancellationToken cancellation=default)
    {
        if(html.Length>ImportFiles.TextLimit || html.Contains('\0'))throw new InvalidDataException("Reading List HTML exceeds its text limit or contains NUL.");
        var entries=new List<ProfileImportReadingList>();var skipped=0;var candidates=0;var position=0;var lists=0;
        Dictionary<string,string?>? attributes=null;StringBuilder? title=null;var inline=new Stack<string>();
        while(position<html.Length){
            cancellation.ThrowIfCancellationRequested();var start=html.IndexOf('<',position);
            if(start<0){if(title!=null)AppendTitle(title,html.AsSpan(position));position=html.Length;break;}
            if(title!=null)AppendTitle(title,html.AsSpan(position,start-position));
            if(html.AsSpan(start).StartsWith("<!--",StringComparison.Ordinal)){position=CommentEnd(html,start);continue;}
            var tag=ReadTag(html,start);position=tag.End;
            if(tag.Name==""){if(title!=null)throw Malformed();continue;}
            if(tag.Name is "plaintext" or "svg" or "math" or "object")throw Malformed();
            if(Raw(tag.Name) || tag.Name=="template"){
                if(title!=null || tag.Closing || tag.SelfClosing)throw Malformed();
                position=tag.Name=="template"?TemplateEnd(html,tag.End,cancellation):RawEnd(html,tag.End,tag.Name,cancellation);continue;
            }
            if(tag.Name=="a"){
                if(tag.SelfClosing)throw Malformed();
                if(!tag.Closing){
                    if(title!=null || ++candidates>50000)throw new InvalidDataException("Nested anchors or more than 50,000 Reading List entries are unsupported.");
                    attributes=Attributes(tag.Attributes);title=new();continue;
                }
                if(title==null || inline.Count!=0)throw Malformed();
                var text=Title(WebUtility.HtmlDecode(title.ToString()));
                if(attributes!=null && attributes.TryGetValue("href",out var href) && href!=null && href.Length<=32768 && !href.Any(char.IsControl) && Uri.TryCreate(href,UriKind.Absolute,out var uri) && uri.Scheme is "http" or "https" && uri.UserInfo=="" && text!=null){
                    entries.Add(new(text,uri.AbsoluteUri,null,Date(attributes,"add_date"),Date(attributes,"last_modified"),null,"Reading List HTML"));
                }else skipped++;
                attributes=null;title=null;continue;
            }
            if(title!=null){
                if(!Inline.Contains(tag.Name))throw Malformed();
                if(tag.Name=="br"){if(tag.Closing)throw Malformed();AppendTitle(title," ");continue;}
                if(tag.Closing){if(inline.Count==0 || inline.Pop()!=tag.Name)throw Malformed();}
                else if(!tag.SelfClosing){if(inline.Count>=64)throw Malformed();inline.Push(tag.Name);}
            }else if(tag.Name=="dl"){
                if(tag.SelfClosing)throw Malformed();
                if(tag.Closing){if(lists==0)throw Malformed();lists--;}
                else if(++lists>64)throw new InvalidDataException("Reading List HTML containers exceed 64 levels.");
            }
        }
        if(title!=null || lists!=0)throw Malformed();
        return new(Array.AsReadOnly(entries.ToArray()),skipped);
    }

    private static void AppendTitle(StringBuilder value,ReadOnlySpan<char> text)
    {
        // A bounded raw title allows entity spelling without accepting an
        // unbounded single anchor before the 4096-character metadata check.
        if(text.Length>65536-value.Length)throw new InvalidDataException("Reading List HTML link text is too long.");
        value.Append(text);
    }
    private static string? Title(string text)
    {
        var result=new StringBuilder();var space=false;
        foreach(var c in text){
            if(char.IsWhiteSpace(c)){space=result.Length>0;continue;}
            if(char.IsControl(c))return null;
            if(space){result.Append(' ');space=false;}result.Append(c);
            if(result.Length>4096)return null;
        }
        return result.ToString();
    }
    private static DateTimeOffset? Date(Dictionary<string,string?> attributes,string name)
    {
        if(!attributes.TryGetValue(name,out var text) || !long.TryParse(text,NumberStyles.None,CultureInfo.InvariantCulture,out var seconds))return null;
        try{var result=DateTimeOffset.FromUnixTimeSeconds(seconds);return result>DateTimeOffset.UtcNow.AddDays(1)?null:result;}catch(ArgumentOutOfRangeException){return null;}
    }

    private static int CommentEnd(string html,int start)
    {
        var end=html.IndexOf("-->",start+4,StringComparison.Ordinal);if(end<0)throw Malformed();return end+3;
    }
    private static Tag ReadTag(string html,int start)
    {
        var at=start+1;var closing=false;
        if(at>=html.Length)throw Malformed();
        if(html[at]=='/'){closing=true;if(++at>=html.Length)throw Malformed();}
        var declaration=!closing && html[at]=='!';
        var begin=at;
        if(declaration)at++;else{
            if(!NameStart(html[at]))throw Malformed();
            while(at<html.Length && NamePart(html[at]))at++;
        }
        var name=declaration?"":html[begin..at].ToLowerInvariant();var attributes=at;char quote='\0';
        for(;at<html.Length;at++){
            if(at-start>131072)throw new InvalidDataException("Reading List HTML tag text exceeds 128 KiB.");
            var c=html[at];if(quote!='\0'){if(c==quote)quote='\0';continue;}
            if(c is '\'' or '"'){quote=c;continue;}
            if(c=='<' || declaration && c is '[' or ']')throw Malformed();
            if(c!='>')continue;
            var last=at-1;while(last>=attributes && char.IsWhiteSpace(html[last]))last--;
            var self=last>=attributes && html[last]=='/';var text=html[attributes..(self?last:at)];
            if(closing && (!string.IsNullOrWhiteSpace(text) || self))throw Malformed();
            return new(name,closing,self,text,at+1);
        }
        throw Malformed();
    }
    private static Dictionary<string,string?>? Attributes(string text)
    {
        var result=new Dictionary<string,string?>(StringComparer.OrdinalIgnoreCase);var at=0;var count=0;var duplicate=false;
        while(at<text.Length){
            if(!char.IsWhiteSpace(text[at]))throw Malformed();
            while(at<text.Length && char.IsWhiteSpace(text[at]))at++;if(at==text.Length)break;
            if(++count>128)throw new InvalidDataException("Reading List HTML anchor has too many attributes.");
            var begin=at;if(!NameStart(text[at]))throw Malformed();while(at<text.Length && NamePart(text[at]))at++;
            var name=text[begin..at];var afterName=at;while(at<text.Length && char.IsWhiteSpace(text[at]))at++;
            string? value=null;
            if(at<text.Length && text[at]=='='){
                at++;while(at<text.Length && char.IsWhiteSpace(text[at]))at++;if(at==text.Length)throw Malformed();
                if(text[at] is '\'' or '"'){
                    var quote=text[at++];begin=at;while(at<text.Length && text[at]!=quote)at++;if(at==text.Length)throw Malformed();value=text[begin..at++];
                }else{
                    begin=at;while(at<text.Length && !char.IsWhiteSpace(text[at])){if(text[at] is '\'' or '"' or '=' or '<' or '>' or '`')throw Malformed();at++;}
                    if(begin==at)throw Malformed();value=text[begin..at];
                }
            }else at=afterName;
            if(!result.TryAdd(name,value==null?null:WebUtility.HtmlDecode(value)))duplicate=true;
        }
        return duplicate?null:result;
    }
    private static int RawEnd(string html,int start,string name,CancellationToken cancellation)
    {
        var at=start;
        while((at=html.IndexOf("</"+name,at,StringComparison.OrdinalIgnoreCase))>=0){
            cancellation.ThrowIfCancellationRequested();var after=at+name.Length+2;
            if(after<html.Length && !char.IsWhiteSpace(html[after]) && html[after]!='>'){at=after;continue;}
            var tag=ReadTag(html,at);if(tag.Closing && tag.Name==name)return tag.End;at=tag.End;
        }
        throw Malformed();
    }
    private static int TemplateEnd(string html,int start,CancellationToken cancellation)
    {
        var depth=1;var at=start;
        while((at=html.IndexOf('<',at))>=0){
            cancellation.ThrowIfCancellationRequested();
            if(html.AsSpan(at).StartsWith("<!--",StringComparison.Ordinal)){at=CommentEnd(html,at);continue;}
            var tag=ReadTag(html,at);at=tag.End;
            if(Raw(tag.Name) && !tag.Closing){if(tag.SelfClosing)throw Malformed();at=RawEnd(html,at,tag.Name,cancellation);}
            else if(tag.Name=="template"){
                if(tag.SelfClosing)throw Malformed();
                if(tag.Closing){if(--depth==0)return at;}else if(++depth>64)throw Malformed();
            }
        }
        throw Malformed();
    }
}
