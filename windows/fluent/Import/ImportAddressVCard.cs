using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace SakerBrowser;

internal sealed class AddressImportBatch : IDisposable
{
    internal IReadOnlyList<AddressRecordInput> Records {get;}
    internal IReadOnlyList<string> Warnings {get;}
    internal AddressImportBatch(IEnumerable<AddressRecordInput> records,IEnumerable<string> warnings){Records=Array.AsReadOnly(records.ToArray());Warnings=Array.AsReadOnly(warnings.Distinct().ToArray());}
    public void Dispose(){foreach(var record in Records)record.Dispose();}
}
// Genuine standalone UTF8 vCard3 subset, not Safari ZIP or a custom JSON format.
// All values are copied into disposable byte owners; URI data is never fetched.
internal static class ImportAddressVCard
{
    internal const int MaxFileBytes=16*1024*1024,MaxRecords=2000;
    internal static AddressImportBatch Parse(ReadOnlySpan<byte> source,CancellationToken cancellation=default)
    {
        if(source.Length==0 || source.Length>MaxFileBytes)throw new InvalidDataException("Contact file exceeds its limit");
        var lines=new List<byte[]>();var records=new List<AddressRecordInput>();var properties=new List<AddressPropertyInput>();var warnings=new List<string>();
        var inCard=false;var versions=0;var hasName=false;var hasStructuredName=false;DateTimeOffset? modified=null;var revisions=0;
        try{
            if(source.StartsWith(new byte[]{0xef,0xbb,0xbf}))source=source[3..];
            // Unfold bytes BEFORE strict UTF8 validation: a fold can split a
            // multibyte codepoint. Bare LF/CR and orphan continuations reject.
            using(var line=new MemoryStream()){
                try{
                    for(var position=0;position<source.Length;){
                        cancellation.ThrowIfCancellationRequested();var end=source[position..].IndexOf((byte)'\r');if(end<0 || position+end+1>=source.Length || source[position+end+1]!='\n')throw new InvalidDataException("Contact file requires CRLF content lines");
                        var raw=source.Slice(position,end);if(raw.Contains((byte)'\n'))throw new InvalidDataException("Invalid contact content line");var continuation=raw.Length>0 && raw[0] is (byte)' ' or (byte)'\t';
                        if(continuation){if(line.Length==0)throw new InvalidDataException("Invalid contact line fold");raw=raw[1..];}
                        else if(line.Length!=0){lines.Add(line.ToArray());line.SetLength(0);}
                        if(line.Length+raw.Length>AddressRecordCodec.MaxRecordBytes || lines.Count>=520000)throw new InvalidDataException("Contact content line exceeds its limit");line.Write(raw);position+=end+2;
                    }
                    if(line.Length!=0)lines.Add(line.ToArray());
                }finally{CryptographicOperations.ZeroMemory(line.GetBuffer());}
            }
            foreach(var bytes in lines){
                cancellation.ThrowIfCancellationRequested();if(bytes.Length==0)continue;AddressPayload.Raw(bytes);
                if(Equal(bytes,"BEGIN:VCARD"u8)){
                    if(inCard || records.Count>=MaxRecords)throw new InvalidDataException("Invalid contact record boundary or count");inCard=true;versions=0;hasName=hasStructuredName=false;modified=null;revisions=0;continue;
                }
                if(Equal(bytes,"END:VCARD"u8)){
                    if(!inCard || versions!=1 || !hasName || !hasStructuredName)throw new InvalidDataException("Contact requires VERSION3.0, FN and N");
                    records.Add(new("vCard3-0",properties,revisions==1?modified:null));foreach(var property in properties)property.Dispose();properties.Clear();inCard=false;continue;
                }
                if(!inCard)throw new InvalidDataException("Contact property outside record");if(properties.Count>=256)throw new InvalidDataException("Contact property count exceeds its limit");
                var colon=Find(bytes,(byte)':');if(colon<0)throw new InvalidDataException("Invalid contact content line");var header=bytes.AsSpan(0,colon);var rawValue=bytes.AsSpan(colon+1);var sections=Split(header,(byte)';');
                var identity=Ascii(header[sections[0].Start..sections[0].End]);var dot=identity.IndexOf('.');var group=dot<0?"":identity[..dot];var name=dot<0?identity:identity[(dot+1)..];AddressPayload.Name(group,true);AddressPayload.Name(name);
                var parameters=new List<AddressParameterInput>();AddressValueKind kind=DefaultKind(name);string? encoding=null;string? explicitValue=null;string? charset=null;
                try{
                    foreach(var section in sections.Skip(1)){
                        if(parameters.Count>=32)throw new InvalidDataException("Contact parameter count exceeds its limit");var raw=header[section.Start..section.End];var equals=raw.IndexOf((byte)'=');if(equals<=0)throw new InvalidDataException("Contact parameters require explicit names");
                        var parameter=Ascii(raw[..equals]);var value=raw[(equals+1)..];AddressPayload.Name(parameter);ValidateParameter(value);parameters.Add(new(parameter,value));
                        if(parameter.Equals("ENCODING",StringComparison.OrdinalIgnoreCase)){if(encoding!=null)throw new InvalidDataException("Repeated contact encoding");encoding=Token(value);}
                        if(parameter.Equals("VALUE",StringComparison.OrdinalIgnoreCase)){if(explicitValue!=null)throw new InvalidDataException("Repeated contact value type");explicitValue=Token(value);}
                        if(parameter.Equals("CHARSET",StringComparison.OrdinalIgnoreCase)){if(charset!=null)throw new InvalidDataException("Repeated contact charset");charset=Token(value);}
                    }
                    if(charset!=null && !charset.Equals("UTF-8",StringComparison.OrdinalIgnoreCase))throw new InvalidDataException("Unsupported contact charset");
                    if(encoding!=null && !encoding.Equals("b",StringComparison.OrdinalIgnoreCase))throw new InvalidDataException("Unsupported contact encoding");
                    if(encoding!=null){if(explicitValue!=null && !explicitValue.Equals("binary",StringComparison.OrdinalIgnoreCase))throw new InvalidDataException("Conflicting contact value encoding");kind=AddressValueKind.Binary;}
                    else if(explicitValue!=null){kind=explicitValue.ToUpperInvariant() switch{"URI"=>AddressValueKind.Uri,"TEXT" or "PTEXT"=>kind==AddressValueKind.Opaque?AddressValueKind.Text:kind,"BINARY"=>throw new InvalidDataException("Inline binary requires base64 encoding"),_=>AddressValueKind.Opaque};}
                    if(name.Equals("VERSION",StringComparison.OrdinalIgnoreCase)){if(++versions!=1 || group!="" || parameters.Count!=0 || !rawValue.SequenceEqual("3.0"u8))throw new InvalidDataException("Only genuine vCard3.0 is supported");}
                    if(name.Equals("FN",StringComparison.OrdinalIgnoreCase))hasName=true;if(name.Equals("N",StringComparison.OrdinalIgnoreCase))hasStructuredName=true;
                    if(name.Equals("REV",StringComparison.OrdinalIgnoreCase)){
                        revisions++;modified=Revision(rawValue);if(modified==null || revisions>1)warnings.Add("A source revision has no unambiguous UTC timestamp; its raw value is retained.");
                    }
                    if(kind==AddressValueKind.Opaque)warnings.Add("Additional source fields are retained as opaque data; they are not autofill permissions.");
                    properties.Add(new(group,name,parameters,rawValue,kind));
                }finally{foreach(var parameter in parameters)parameter.Dispose();}
            }
            if(inCard || records.Count==0)throw new InvalidDataException("Incomplete or empty contact export");return new(records,warnings);
        }catch{foreach(var record in records)record.Dispose();throw;}
        finally{foreach(var property in properties)property.Dispose();foreach(var line in lines)CryptographicOperations.ZeroMemory(line);}
    }
    private static AddressValueKind DefaultKind(string name)=>name.ToUpperInvariant() switch{"N" or "ADR" or "ORG"=>AddressValueKind.StructuredText,"CATEGORIES" or "NICKNAME"=>AddressValueKind.TextList,"FN" or "EMAIL" or "TEL" or "NOTE" or "UID" or "TITLE" or "ROLE" or "VERSION" or "PRODID" or "SORT-STRING" or "LABEL"=>AddressValueKind.Text,"URL" or "SOURCE"=>AddressValueKind.Uri,_=>AddressValueKind.Opaque};
    private static bool Equal(ReadOnlySpan<byte> a,ReadOnlySpan<byte> b){if(a.Length!=b.Length)return false;for(var i=0;i<a.Length;i++)if(char.ToUpperInvariant((char)a[i])!=b[i])return false;return true;}
    private static string Ascii(ReadOnlySpan<byte> value){if(value.Length>128 || value.IndexOfAnyInRange((byte)128,byte.MaxValue)>=0)throw new InvalidDataException("Invalid contact field name");return Encoding.ASCII.GetString(value);}
    private static string Token(ReadOnlySpan<byte> value){if(value.Length>=2 && value[0]=='"' && value[^1]=='"')value=value[1..^1];return Ascii(value);}
    private static void ValidateParameter(ReadOnlySpan<byte> value)
    {
        AddressPayload.Raw(value);var index=0;
        while(index<value.Length){
            if(value[index]=='"'){
                index++;while(index<value.Length && value[index]!='"'){if(value[index]<32)throw new InvalidDataException("Invalid contact parameter");index++;}
                if(index==value.Length)throw new InvalidDataException("Unclosed contact parameter quote");index++;
                if(index<value.Length && value[index]!=',')throw new InvalidDataException("Invalid contact parameter quoting");
            }else while(index<value.Length && value[index]!=','){if(value[index] is (byte)'"' or (byte)';' or (byte)':' || value[index]<32)throw new InvalidDataException("Invalid contact parameter");index++;}
            if(index<value.Length)index++;
        }
    }
    private static int Find(ReadOnlySpan<byte> value,byte separator){var quote=false;for(var i=0;i<value.Length;i++){if(value[i]=='"')quote=!quote;else if(value[i]==separator&&!quote)return i;}return -1;}
    private readonly record struct Part(int Start,int End);
    private static List<Part> Split(ReadOnlySpan<byte> value,byte separator){var parts=new List<Part>();var start=0;while(start<=value.Length){var index=Find(value[start..],separator);if(index<0){parts.Add(new(start,value.Length));break;}parts.Add(new(start,start+index));start+=index+1;}return parts;}
    private static DateTimeOffset? Revision(ReadOnlySpan<byte> value)
    {
        // Only explicit UTC date-times get an instant. Date-only, local-zone or
        // malformed values remain raw; they are never a fabricated created date.
        if(value.Length is not (16 or 20) || value[^1]!='Z')return null;Span<char> text=stackalloc char[value.Length];for(var i=0;i<value.Length;i++){if(value[i]>127)return null;text[i]=(char)value[i];}
        return DateTimeOffset.TryParseExact(text,value.Length==16?"yyyyMMdd'T'HHmmss'Z'":"yyyy-MM-dd'T'HH:mm:ss'Z'",CultureInfo.InvariantCulture,DateTimeStyles.AssumeUniversal|DateTimeStyles.AdjustToUniversal,out var date)?date:null;
    }
}
