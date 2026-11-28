using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SakerBrowser.Extensions;

// A detached, lossless WebExtensions header field. Exactly one value form is
// serialized; byte values never pass through a replacement UTF-8 decoder.
internal sealed record ExtensionHttpHeader(
    [property:JsonPropertyName("name")]string Name,
    [property:JsonPropertyName("value"),JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]string? Value=null,
    [property:JsonPropertyName("binaryValue"),JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]int[]? BinaryValue=null)
{
    internal string BytesKey=>Value!=null?Convert.ToBase64String(Encoding.UTF8.GetBytes(Value)):Convert.ToBase64String((BinaryValue??[]).Select(value=>(byte)value).ToArray());
}

internal static class ExtensionWebRequestHeaders
{
    // Curl computes authentication challenge state before the response hook.
    // Preserve those fields until header edits can update the same native state.
    private static readonly HashSet<string> TransportProtected=new(StringComparer.OrdinalIgnoreCase)
        {"host","content-length","transfer-encoding","connection","proxy-connection","keep-alive","te","trailer","upgrade","expect",
         "www-authenticate","proxy-authenticate","authentication-info","proxy-authentication-info"};
    internal static ExtensionHttpHeader[] Read(JsonElement value)
    {
        if(value.ValueKind!=JsonValueKind.Array || value.GetArrayLength()>256)throw new ArgumentException("Expected at most256 HTTP headers.");
        var result=new List<ExtensionHttpHeader>();var bytes=0;
        foreach(var item in value.EnumerateArray()){
            if(item.ValueKind!=JsonValueKind.Object)throw new ArgumentException("Invalid HTTP header field.");
            var names=new HashSet<string>(StringComparer.Ordinal);foreach(var field in item.EnumerateObject())if(!names.Add(field.Name) || field.Name is not ("name" or "value" or "binaryValue"))throw new ArgumentException("Invalid or duplicate HTTP header property.");
            if(!item.TryGetProperty("name",out var nameValue) || nameValue.ValueKind!=JsonValueKind.String || nameValue.GetString() is not {Length:>0 and <=256} name
                || name.Any(symbol=>!char.IsAsciiLetterOrDigit(symbol) && !"!#$%&'*+-.^_`|~".Contains(symbol)))throw new ArgumentException("Invalid HTTP header name.");
            var hasText=item.TryGetProperty("value",out var textValue);var hasBinary=item.TryGetProperty("binaryValue",out var binaryValue);if(hasText==hasBinary)throw new ArgumentException("Specify exactly one HTTP header value form.");
            ExtensionHttpHeader header;
            if(hasText){
                if(textValue.ValueKind!=JsonValueKind.String || textValue.GetString() is not {Length:<=16384} text || text.Any(symbol=>symbol<32 && symbol!='\t' || symbol==127))throw new ArgumentException("Invalid HTTP header value.");
                bytes+=Encoding.UTF8.GetByteCount(text);header=new(name,text);
            }else{
                if(binaryValue.ValueKind!=JsonValueKind.Array || binaryValue.GetArrayLength()>16384)throw new ArgumentException("Invalid HTTP header byte value.");
                var data=binaryValue.EnumerateArray().Select(element=>element.TryGetInt32(out var number) && number is >=0 and <=255 && (number>=32 || number==9) && number!=127?number:throw new ArgumentException("Invalid HTTP header byte.")).ToArray();
                bytes+=data.Length;header=new(name,BinaryValue:data);
            }
            if((bytes+=name.Length+4)>65536)throw new ArgumentException("HTTP headers exceed64KiB.");result.Add(header);
        }
        return result.ToArray();
    }
    internal static void RequireTransportUnchanged(ExtensionHttpHeader[] before,ExtensionHttpHeader[] after)
    {
        static string[] Values(ExtensionHttpHeader[] headers,string name)=>headers.Where(value=>value.Name.Equals(name,StringComparison.OrdinalIgnoreCase)).Select(value=>value.BytesKey).ToArray();
        foreach(var name in TransportProtected)if(!Values(before,name).SequenceEqual(Values(after,name),StringComparer.Ordinal))throw new NotSupportedException("Transport-owned HTTP headers cannot be changed: "+name);
        // Curl's outgoing string encoder cannot preserve newly supplied
        // non-ASCII wire bytes. Reject that edit before consuming the UI stage,
        // while allowing untouched originals and removal of any original field.
        foreach(var field in after){
            var nonAscii=field.Value?.Any(value=>value>127)==true || field.BinaryValue?.Any(value=>value>127)==true;
            if(nonAscii && !before.Any(original=>original.Name.Equals(field.Name,StringComparison.OrdinalIgnoreCase) && original.BytesKey==field.BytesKey))
                throw new NotSupportedException("Only ASCII HTTP header edits are currently supported.");
        }
    }
    internal static bool Same(ExtensionHttpHeader[] before,ExtensionHttpHeader[] after)
        =>before.Length==after.Length && before.Zip(after).All(pair=>pair.First.Name.Equals(pair.Second.Name,StringComparison.OrdinalIgnoreCase) && pair.First.BytesKey==pair.Second.BytesKey);
    internal static ExtensionHttpHeader[] PreservePeerPolicies(ExtensionHttpHeader[] before,ExtensionHttpHeader[] proposed,string owner,Dictionary<string,ExtensionHttpHeader[]> contributions)
    {
        static bool IsPolicy(ExtensionHttpHeader header)=>header.Name.Equals("content-security-policy",StringComparison.OrdinalIgnoreCase);
        var old=before.Where(IsPolicy).ToArray();var next=proposed.Where(IsPolicy).ToArray();
        var introduced=next.Where(value=>!old.Any(previous=>previous.BytesKey==value.BytesKey)).ToArray();
        if(contributions.TryGetValue(owner,out var prior))introduced=prior.Where(value=>next.Any(current=>current.BytesKey==value.BytesKey)).Concat(introduced).DistinctBy(value=>value.BytesKey).ToArray();
        contributions[owner]=introduced;
        var peers=contributions.Where(pair=>pair.Key!=owner).SelectMany(pair=>pair.Value).ToArray();
        // One extension may remove the origin's CSP. It cannot remove a policy
        // another extension introduced: multiple enforcing policies combine.
        return proposed.Concat(peers.Where(peer=>!next.Any(value=>value.BytesKey==peer.BytesKey))).ToArray();
    }
}
