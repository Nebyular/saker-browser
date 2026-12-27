using System.Globalization;
using System.Text;
using System.Text.Json;

namespace SakerBrowser.Extensions;

internal sealed record ExtensionSyncStorageResult(JsonElement Result,JsonElement Changes,bool Notify=false);

// Durable local replica for the sync API's offline behavior. There is no account
// provider or remote sync operation here. The manager supplies an owned path and
// serializes calls under its profile gate; this stateless helper never calls an
// observer, aliases storage.local, or caches a mutable extension-owned value.
internal static class ExtensionSyncStorage
{
    internal const int QuotaBytes=102400,QuotaBytesPerItem=8192,MaxItems=512;
    private const int MaximumFileBytes=QuotaBytes+4096,MaximumRequestBytes=1024*1024,MaximumDepth=64;
    private static readonly UTF8Encoding Utf8=new(false,true);
    private static readonly JsonElement Null=JsonSerializer.SerializeToElement<object?>(null);
    private static readonly JsonElement Empty=JsonSerializer.SerializeToElement(new Dictionary<string,object>());
    private sealed record Snapshot(Dictionary<string,JsonElement> Items,byte[]? Original);

    internal static ExtensionSyncStorageResult Execute(string ownedPath,string operation,JsonElement arguments)
    {
        var path=OwnedPath(ownedPath);
        if(operation.StartsWith("storage.sync.",StringComparison.Ordinal))operation=operation["storage.sync.".Length..];
        if(operation is not ("get" or "set" or "remove" or "clear" or "getBytesInUse" or "getKeys"))throw new NotSupportedException("Unsupported sync storage operation.");
        // This bounds hostile direct callers as well as the already bounded
        // native JSON transport. Quotas apply to stored data, not get defaults.
        if(arguments.ValueKind!=JsonValueKind.Undefined && Utf8.GetByteCount(Json(arguments))>MaximumRequestBytes)throw new InvalidDataException("Sync storage request exceeds its transport limit.");
        var snapshot=Read(path);
        var data=snapshot.Items;
        if(operation=="get")return new(Get(data,arguments),Empty);
        if(operation=="getBytesInUse") {
            IEnumerable<string> selected=arguments.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined?data.Keys:Keys(arguments);
            // The Firefox backend counts every requested occurrence here;
            // unlike a get result map, duplicate selections are not collapsed.
            long bytes=0;var sizes=new Dictionary<string,long>(StringComparer.Ordinal);
            foreach(var key in selected)if(data.TryGetValue(key,out var value)){
                if(!sizes.TryGetValue(key,out var size))sizes[key]=size=ItemBytes(key,value);
                bytes+=size;
            }
            return new(JsonSerializer.SerializeToElement(bytes),Empty);
        }
        if(operation=="getKeys")return new(JsonSerializer.SerializeToElement(data.Keys.Order(StringComparer.Ordinal).ToArray()),Empty);

        var next=new Dictionary<string,JsonElement>(data,StringComparer.Ordinal);
        HashSet<string>? setKeys=null;
        switch(operation) {
            case "set":
                if(arguments.ValueKind!=JsonValueKind.Object)throw new InvalidDataException("Sync storage values must be an object.");
                setKeys=new HashSet<string>(StringComparer.Ordinal);
                foreach(var pair in arguments.EnumerateObject()) {
                    CheckString(pair.Name);
                    if(!setKeys.Add(pair.Name))throw new InvalidDataException("Duplicate sync storage key.");
                    next[pair.Name]=Clone(pair.Value);
                }
                break;
            case "remove":foreach(var key in Keys(arguments))next.Remove(key);break;
            case "clear":next.Clear();break;
        }
        ValidateQuota(next);
        // Firefox reports every explicitly set key, including equal values, and
        // notifies after successful empty mutations too. Publication is a
        // separate decision so these events do not force redundant disk writes.
        var changes=Changes(data,next,setKeys);
        // Prepare all returned state before the publication boundary. No observer
        // exception or post-commit serialization can turn a saved write into a
        // reported failure. Caller queues areaName="sync" after this returns.
        var result=new ExtensionSyncStorageResult(Null,changes,true);
        var itemsJson=ObjectJson(next);
        if(ObjectJson(data)==itemsJson)return result;
        var contents=Utf8.GetBytes("{\"schemaVersion\":1,\"items\":"+itemsJson+"}");
        Publish(path,contents,snapshot.Original);
        return result;
    }

    private static string OwnedPath(string path)
    {
        if(!Path.IsPathFullyQualified(path))throw new InvalidDataException("Sync storage path must be profile-owned and absolute.");
        path=Path.GetFullPath(path);
        var name=Path.GetFileName(path);const string suffix=".sync-storage.json";
        if(name.Length!=32+suffix.Length || !name.EndsWith(suffix,StringComparison.Ordinal) || !name[..32].All(Uri.IsHexDigit))throw new InvalidDataException("Invalid extension sync storage identity.");
        return path;
    }
    private static byte[] Capture(string path)
    {
        using var stream=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);
        if(stream.Length>MaximumFileBytes)throw new InvalidDataException("Sync storage file exceeds its bound.");
        var bytes=new byte[checked((int)stream.Length)];stream.ReadExactly(bytes);
        if(stream.ReadByte()!=-1)throw new IOException("Sync storage changed during capture.");
        return bytes;
    }
    private static Snapshot Read(string path)
    {
        if(!File.Exists(path)) {
            if(Directory.Exists(path))throw new IOException("The sync storage path is not a file.");
            return new(new(StringComparer.Ordinal),null);
        }
        var bytes=Capture(path);
        try {
            var text=Utf8.GetString(bytes);if(text.StartsWith('\uFEFF'))text=text[1..];
            using var document=JsonDocument.Parse(text,new JsonDocumentOptions{MaxDepth=MaximumDepth+4});
            var root=document.RootElement;
            if(root.ValueKind!=JsonValueKind.Object)throw new InvalidDataException("Invalid sync storage envelope.");
            var fields=root.EnumerateObject().ToArray();
            if(fields.Length!=2 || fields.Select(p=>p.Name).Distinct(StringComparer.Ordinal).Count()!=2 || !root.TryGetProperty("schemaVersion",out var schema) || !schema.TryGetInt32(out var version) || version!=1 || !root.TryGetProperty("items",out var items) || items.ValueKind!=JsonValueKind.Object)throw new InvalidDataException("Unsupported sync storage schema; existing data was preserved.");
            var data=new Dictionary<string,JsonElement>(StringComparer.Ordinal);
            foreach(var pair in items.EnumerateObject()) {
                CheckString(pair.Name);if(!data.TryAdd(pair.Name,Clone(pair.Value)))throw new InvalidDataException("Duplicate stored sync key.");
            }
            ValidateQuota(data);
            return new(data,bytes);
        }catch(Exception error)when(error is JsonException or DecoderFallbackException or EncoderFallbackException or InvalidOperationException or FormatException) {
            throw new InvalidDataException("Invalid sync storage data; existing bytes were preserved.",error);
        }
    }
    private static void Publish(string path,byte[] bytes,byte[]? original)
    {
        if(bytes.Length>MaximumFileBytes)throw new InvalidDataException("Sync storage envelope exceeds its bound.");
        // This detects ordinary competing changes, not a hostile same-user path
        // replacement between this check and rename. The profile owner/gate is
        // the concurrency contract; no cross-process transaction is claimed.
        if(original==null) {if(File.Exists(path) || Directory.Exists(path))throw new IOException("Sync storage appeared during the operation.");}
        else if(!File.Exists(path) || !Capture(path).AsSpan().SequenceEqual(original))throw new IOException("Sync storage changed before publication.");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary=path+"."+Guid.NewGuid().ToString("N")+".tmp";
        try {
            using(var stream=new FileStream(temporary,FileMode.CreateNew,FileAccess.Write,FileShare.None,4096,FileOptions.WriteThrough)) {stream.Write(bytes);stream.Flush(true);}
            if(original==null)File.Move(temporary,path);else File.Replace(temporary,path,null,false);
        }finally {
            // Cleanup is only for our fresh temporary file and must not mask a
            // successful publication or the original failed-write exception.
            try{if(File.Exists(temporary))File.Delete(temporary);}catch(IOException){}catch(UnauthorizedAccessException){}
        }
    }
    private static JsonElement Get(Dictionary<string,JsonElement> data,JsonElement keys)
    {
        if(keys.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)return Element(ObjectJson(data));
        var result=new Dictionary<string,JsonElement>(StringComparer.Ordinal);
        if(keys.ValueKind==JsonValueKind.Object) {
            foreach(var pair in keys.EnumerateObject()) {
                CheckString(pair.Name);if(result.ContainsKey(pair.Name))throw new InvalidDataException("Duplicate storage default key.");
                result[pair.Name]=data.TryGetValue(pair.Name,out var value)?value:Clone(pair.Value);
            }
        }else foreach(var key in Keys(keys))if(data.TryGetValue(key,out var value))result[key]=value;
        return Element(ObjectJson(result));
    }
    private static string[] Keys(JsonElement keys)
    {
        if(keys.ValueKind==JsonValueKind.String) {var key=keys.GetString()!;CheckString(key);return [key];}
        if(keys.ValueKind!=JsonValueKind.Array)throw new InvalidDataException("Storage keys must be a string or array of strings.");
        var result=new List<string>();
        foreach(var value in keys.EnumerateArray()) {
            if(value.ValueKind!=JsonValueKind.String)throw new InvalidDataException("Storage key arrays contain strings only.");
            var key=value.GetString()!;CheckString(key);result.Add(key);
        }
        return result.ToArray();
    }
    private static void ValidateQuota(Dictionary<string,JsonElement> data)
    {
        if(data.Count>MaxItems)throw new InvalidDataException("MAX_ITEMS quota exceeded for storage.sync.");
        foreach(var pair in data)if(ItemBytes(pair.Key,pair.Value)>QuotaBytesPerItem)throw new InvalidDataException("QUOTA_BYTES_PER_ITEM exceeded for storage.sync.");
        // Firefox's Rust backend additionally bounds the entire serialized map,
        // including punctuation. getBytesInUse itself sums key+value sizes.
        if(Utf8.GetByteCount(ObjectJson(data))>QuotaBytes)throw new InvalidDataException("QUOTA_BYTES exceeded for storage.sync.");
    }
    private static long ItemBytes(string key,JsonElement value)=>checked((long)Utf8.GetByteCount(key)+Utf8.GetByteCount(Json(value)));
    private static JsonElement Changes(Dictionary<string,JsonElement> before,Dictionary<string,JsonElement> after,IReadOnlySet<string>? setKeys)
    {
        var builder=new StringBuilder("{");var comma=false;
        foreach(var key in before.Keys.Union(after.Keys,StringComparer.Ordinal).Order(StringComparer.Ordinal)) {
            var had=before.TryGetValue(key,out var oldValue);var has=after.TryGetValue(key,out var newValue);
            if(had && has && Json(oldValue)==Json(newValue) && setKeys?.Contains(key)!=true)continue;
            if(comma)builder.Append(',');comma=true;AppendString(builder,key);builder.Append(":{");
            if(had){builder.Append("\"oldValue\":");Append(builder,oldValue,0);}
            if(has){if(had)builder.Append(',');builder.Append("\"newValue\":");Append(builder,newValue,0);}
            builder.Append('}');
        }
        return Element(builder.Append('}').ToString());
    }
    private static JsonElement Clone(JsonElement value)=>Element(Json(value));
    private static JsonElement Element(string json){using var document=JsonDocument.Parse(json,new JsonDocumentOptions{MaxDepth=MaximumDepth+4});return document.RootElement.Clone();}
    private static string ObjectJson(Dictionary<string,JsonElement> data)
    {
        var builder=new StringBuilder("{");var comma=false;
        foreach(var pair in data.OrderBy(p=>p.Key,StringComparer.Ordinal)) {if(comma)builder.Append(',');comma=true;AppendString(builder,pair.Key);builder.Append(':');Append(builder,pair.Value,0);}
        return builder.Append('}').ToString();
    }
    private static string Json(JsonElement value){var builder=new StringBuilder();Append(builder,value,0);return builder.ToString();}
    private static void Append(StringBuilder builder,JsonElement value,int depth)
    {
        if(depth>MaximumDepth || builder.Length>MaximumRequestBytes*2)throw new InvalidDataException("Sync storage JSON exceeds its structural bound.");
        switch(value.ValueKind) {
            case JsonValueKind.Null:builder.Append("null");break;
            case JsonValueKind.True:builder.Append("true");break;
            case JsonValueKind.False:builder.Append("false");break;
            case JsonValueKind.String:AppendString(builder,value.GetString()!);break;
            case JsonValueKind.Number:builder.Append(Number(value));break;
            case JsonValueKind.Array:
                builder.Append('[');var comma=false;foreach(var item in value.EnumerateArray()){if(comma)builder.Append(',');comma=true;Append(builder,item,depth+1);}builder.Append(']');break;
            case JsonValueKind.Object:
                builder.Append('{');var names=new HashSet<string>(StringComparer.Ordinal);var first=true;
                foreach(var pair in value.EnumerateObject().OrderBy(p=>p.Name,StringComparer.Ordinal)) {if(!names.Add(pair.Name))throw new InvalidDataException("Duplicate JSON object member.");if(!first)builder.Append(',');first=false;AppendString(builder,pair.Name);builder.Append(':');Append(builder,pair.Value,depth+1);}builder.Append('}');break;
            default:throw new InvalidDataException("Only JSON storage values are supported.");
        }
    }
    private static void CheckString(string value)
    {
        for(var i=0;i<value.Length;i++)if(char.IsSurrogate(value[i])) {if(!char.IsHighSurrogate(value[i]) || i+1==value.Length || !char.IsLowSurrogate(value[++i]))throw new InvalidDataException("Unpaired UTF-16 surrogates cannot be stored in the UTF-8 sync replica.");}
    }
    private static void AppendString(StringBuilder builder,string value)
    {
        CheckString(value);builder.Append('"');
        foreach(var character in value)switch(character) {
            case '"':builder.Append("\\\"");break;case '\\':builder.Append("\\\\");break;
            case '\b':builder.Append("\\b");break;case '\f':builder.Append("\\f");break;case '\n':builder.Append("\\n");break;case '\r':builder.Append("\\r");break;case '\t':builder.Append("\\t");break;
            default:if(character<0x20)builder.Append("\\u").Append(((int)character).ToString("x4",CultureInfo.InvariantCulture));else builder.Append(character);break;
        }
        builder.Append('"');
    }
    private static string Number(JsonElement value)
    {
        // serde_json retains in-range integer tokens, and represents other
        // finite numbers as binary64. Its Ryu pretty format uses these decimal
        // thresholds; .NET's round-trip formatter supplies the shortest digits,
        // not its different exponent/HTML/Unicode serialization policy.
        var raw=value.GetRawText();var integer=raw.IndexOfAny(['.','e','E'])<0;
        if(integer && raw!="-0") {
            if(value.TryGetInt64(out var signed))return signed.ToString(CultureInfo.InvariantCulture);
            if(value.TryGetUInt64(out var unsigned))return unsigned.ToString(CultureInfo.InvariantCulture);
        }
        if(!value.TryGetDouble(out var number) || !double.IsFinite(number))throw new InvalidDataException("Sync storage numbers must be finite binary64 or int64/uint64 JSON values.");
        var negative=BitConverter.DoubleToInt64Bits(number)<0;var sign=negative?"-":"";
        if(number==0)return sign+"0.0";
        var shortest=Math.Abs(number).ToString("R",CultureInfo.InvariantCulture);var exponent=0;
        var e=shortest.IndexOf('E');if(e<0)e=shortest.IndexOf('e');if(e>=0){exponent=int.Parse(shortest[(e+1)..],CultureInfo.InvariantCulture);shortest=shortest[..e];}
        var dot=shortest.IndexOf('.');if(dot>=0){exponent-=shortest.Length-dot-1;shortest=shortest.Remove(dot,1);}
        var digits=shortest.TrimStart('0');while(digits.Length>1 && digits[^1]=='0'){digits=digits[..^1];exponent++;}
        var position=digits.Length+exponent;
        if(exponent>=0 && position<=16)return sign+digits+new string('0',exponent)+".0";
        if(position>0 && position<=16)return sign+digits.Insert(position,".");
        if(position>-5 && position<=0)return sign+"0."+new string('0',-position)+digits;
        return sign+digits[0]+(digits.Length>1?"."+digits[1..]:"")+"e"+(position-1).ToString(CultureInfo.InvariantCulture);
    }
}
