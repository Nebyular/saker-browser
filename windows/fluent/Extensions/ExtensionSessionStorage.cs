using System.Text;
using System.Text.Json;

namespace SakerBrowser.Extensions;

internal sealed record ExtensionSessionStorageResult(long Revision,JsonElement Result,JsonElement Changes,Dictionary<string,JsonElement>? Next=null)
{
    internal bool Notify=>Changes.ValueKind==JsonValueKind.Object && Changes.EnumerateObject().Any();
}

// One owner's memory-only JSON bucket. There is deliberately no path, file,
// sync backend, profile serialization or enterprise/vendor-data lookup here.
// The coordinator serializes access and owns installed-package lifetime.
internal sealed class ExtensionSessionStorage
{
    internal const int QuotaBytes=10*1024*1024,MaximumItems=65536;
    private static readonly JsonElement Empty=JsonSerializer.SerializeToElement(new Dictionary<string,object>());
    private static readonly JsonElement Null=JsonSerializer.SerializeToElement<object?>(null);
    private Dictionary<string,JsonElement> items=new(StringComparer.Ordinal);
    private long revision;
    internal long Bytes=>items.Sum(pair=>ItemBytes(pair.Key,pair.Value));
    internal ExtensionSessionStorageResult Prepare(string method,JsonElement args)
    {
        if(method.StartsWith("storage.session.",StringComparison.Ordinal))method=method["storage.session.".Length..];
        if(method=="get")return new(revision,Get(args),Empty);
        if(method=="getKeys")return new(revision,JsonSerializer.SerializeToElement(items.Keys.ToArray()),Empty);
        if(method=="getBytesInUse"){
            long result=0;foreach(var key in SelectKeys(args,true))if(items.TryGetValue(key,out var value))result+=ItemBytes(key,value);
            return new(revision,JsonSerializer.SerializeToElement(result),Empty);
        }
        if(method=="setAccessLevel")throw new NotSupportedException("Session storage access levels are not implemented; content access remains disabled.");
        if(method is not ("set" or "remove" or "clear"))throw new NotSupportedException("Unknown session storage method.");
        var next=new Dictionary<string,JsonElement>(items,StringComparer.Ordinal);
        var changes=new Dictionary<string,Dictionary<string,JsonElement>>(StringComparer.Ordinal);
        if(method=="set"){
            if(args.ValueKind!=JsonValueKind.Object)throw new ArgumentException("Session storage set requires an object.");
            var names=new HashSet<string>(StringComparer.Ordinal);
            foreach(var pair in args.EnumerateObject()){
                if(!names.Add(pair.Name))throw new ArgumentException("Duplicate session storage key.");
                CheckString(pair.Name);Validate(pair.Value,0);var value=JsonSerializer.SerializeToElement(pair.Value);
                var change=new Dictionary<string,JsonElement>(StringComparer.Ordinal);
                if(items.TryGetValue(pair.Name,out var old))change["oldValue"]=old;
                change["newValue"]=value;changes[pair.Name]=change;next[pair.Name]=value;
            }
        }else{
            foreach(var key in method=="clear"?items.Keys.ToArray():SelectKeys(args,false).Distinct(StringComparer.Ordinal)){
                if(!next.Remove(key,out var old))continue;
                changes[key]=new(StringComparer.Ordinal){{"oldValue",old}};
            }
        }
        if(next.Count>MaximumItems || next.Sum(pair=>ItemBytes(pair.Key,pair.Value))>QuotaBytes)throw new InvalidOperationException("QUOTA_BYTES exceeded for storage.session.");
        return new(revision,Null,JsonSerializer.SerializeToElement(changes),next);
    }
    internal void Commit(ExtensionSessionStorageResult result)
    {
        if(result.Revision!=revision)throw new InvalidOperationException("The session snapshot changed before commit.");
        if(result.Next==null)return;items=result.Next;revision++;
    }
    internal void Clear(){items.Clear();revision++;}
    private JsonElement Get(JsonElement keys)
    {
        if(keys.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)return JsonSerializer.SerializeToElement(items);
        var result=new Dictionary<string,JsonElement>(StringComparer.Ordinal);
        if(keys.ValueKind==JsonValueKind.Object){
            foreach(var pair in keys.EnumerateObject()){
                if(result.ContainsKey(pair.Name))throw new ArgumentException("Duplicate session default key.");
                CheckString(pair.Name);Validate(pair.Value,0);result[pair.Name]=items.TryGetValue(pair.Name,out var stored)?stored:JsonSerializer.SerializeToElement(pair.Value);
            }
        }else foreach(var key in SelectKeys(keys,false))if(items.TryGetValue(key,out var value))result[key]=value;
        return JsonSerializer.SerializeToElement(result);
    }
    private IEnumerable<string> SelectKeys(JsonElement keys,bool allWhenNull)
    {
        if(allWhenNull && keys.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)return items.Keys;
        return Keys(keys);
    }
    internal static string[] Keys(JsonElement keys)
    {
        if(keys.ValueKind==JsonValueKind.String){var single=keys.GetString()!;CheckString(single);return [single];}
        if(keys.ValueKind!=JsonValueKind.Array || keys.GetArrayLength()>MaximumItems)throw new ArgumentException("Storage keys require a string or bounded string array.");
        return keys.EnumerateArray().Select(item=>{if(item.ValueKind!=JsonValueKind.String)throw new ArgumentException("Storage keys must be strings.");var value=item.GetString()!;CheckString(value);return value;}).ToArray();
    }
    // Charge the actual canonical ASCII JSON representation used by this host,
    // including escapes; keys exclude their surrounding quotes. This is stable
    // and bounded, not Firefox's platform-dependent structured-clone heap size.
    private static long ItemBytes(string key,JsonElement value)=>checked((long)Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(key))-2+Encoding.UTF8.GetByteCount(value.GetRawText()));
    private static void CheckString(string value)
    {
        for(var index=0;index<value.Length;index++)if(char.IsSurrogate(value[index]) && (!char.IsHighSurrogate(value[index]) || index+1==value.Length || !char.IsLowSurrogate(value[++index])))throw new ArgumentException("Unpaired UTF-16 storage strings are not supported.");
    }
    private static void Validate(JsonElement value,int depth)
    {
        if(depth>32)throw new ArgumentException("Session storage JSON is too deep.");
        switch(value.ValueKind){
            case JsonValueKind.Null:case JsonValueKind.True:case JsonValueKind.False:return;
            case JsonValueKind.String:CheckString(value.GetString()!);return;
            case JsonValueKind.Number:if(!value.TryGetDouble(out var number) || !double.IsFinite(number))throw new ArgumentException("Session storage numbers must be finite.");return;
            case JsonValueKind.Array:foreach(var item in value.EnumerateArray())Validate(item,depth+1);return;
            case JsonValueKind.Object:
                var seen=new HashSet<string>(StringComparer.Ordinal);foreach(var pair in value.EnumerateObject()){CheckString(pair.Name);if(!seen.Add(pair.Name))throw new ArgumentException("Duplicate storage JSON member.");Validate(pair.Value,depth+1);}return;
            default:throw new ArgumentException("Only JSON session storage values are implemented.");
        }
    }
}
