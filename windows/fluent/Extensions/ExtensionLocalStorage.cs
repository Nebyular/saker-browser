using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SakerBrowser.Extensions;

internal sealed record ExtensionLocalStorageResult(JsonElement Result,JsonElement Changes,bool Notify);

internal sealed partial class ExtensionManager
{
    private static readonly JsonElement LocalStorageNull=JsonSerializer.SerializeToElement<object?>(null);
    private static readonly JsonElement LocalStorageEmpty=JsonSerializer.SerializeToElement(new Dictionary<string,object>());

    // Match the ordinary Dispatch document checks under the same manager gate.
    // Only the coordinator supplies these authenticated native access facts;
    // this entry does not grant extension-page or content access on its own.
    internal ExtensionLocalStorageResult DispatchLocalMutation(string id,string url,string method,JsonElement arguments,bool trusted=false,bool dynamic=false,string? effectiveUrl=null,bool registered=false,bool nativeInheritedStatic=false,int grantTabId=-1)
    {
        lock(gate) {
            Dispatch(id,url,"runtime.id",LocalStorageNull,trusted,dynamic,effectiveUrl,registered,nativeInheritedStatic,grantTabId);
            var owner=installed.Single(value=>value.Id==id);
            if(!method.StartsWith("storage.local.",StringComparison.Ordinal) || !HasPermission(owner,"storage"))throw new UnauthorizedAccessException("Unsupported extension API or missing permission.");
            return MutateLocalStorage(Path.Combine(root,id+".storage.json"),method,arguments,LocalStorageLimit(owner));
        }
    }

    private static JsonObject ReadLocalStorage(string path)
    {
        if(File.Exists(path) && new FileInfo(path).Length>64L*1024*1024)throw new InvalidDataException("Extension storage exceeds its operational limit.");
        return File.Exists(path)?JsonNode.Parse(File.ReadAllText(path))!.AsObject():new JsonObject();
    }

    // One owned-file read supplies both the candidate and exact notification.
    // Keep only touched old nodes, in original store order; nodes are private
    // to this call and never cached or exposed. New keys retain insertion order,
    // including set requests whose duplicate names use their final value.
    private static ExtensionLocalStorageResult MutateLocalStorage(string path,string method,JsonElement arguments,long limit,bool captureChanges=true)
    {
        var data=ReadLocalStorage(path);
        var old=new Dictionary<string,JsonNode?>(StringComparer.Ordinal);
        var added=new List<string>();
        switch(method) {
            case "storage.local.set": {
                if(arguments.ValueKind!=JsonValueKind.Object)throw new InvalidDataException("Storage values must be an object.");
                if(captureChanges) {
                    var keys=arguments.EnumerateObject().Select(pair=>pair.Name).ToHashSet(StringComparer.Ordinal);
                    foreach(var pair in data)if(keys.Contains(pair.Key))old.Add(pair.Key,pair.Value);
                }
                foreach(var pair in arguments.EnumerateObject()) {
                    if(captureChanges && !data.ContainsKey(pair.Name))added.Add(pair.Name);
                    data[pair.Name]=JsonNode.Parse(pair.Value.GetRawText());
                }
                break;
            }
            case "storage.local.remove": {
                string[] keys=arguments.ValueKind==JsonValueKind.String?[arguments.GetString()!]:arguments.ValueKind==JsonValueKind.Array?arguments.EnumerateArray().Select(value=>value.GetString()??throw new InvalidDataException()).ToArray():throw new InvalidDataException("Invalid storage keys.");
                if(captureChanges) {
                    var selected=keys.ToHashSet(StringComparer.Ordinal);
                    foreach(var pair in data)if(selected.Contains(pair.Key))old.Add(pair.Key,pair.Value);
                }
                foreach(var key in keys)data.Remove(key);
                break;
            }
            case "storage.local.clear":
                if(captureChanges)foreach(var pair in data)old.Add(pair.Key,pair.Value);
                data.Clear();break;
            default:throw new NotSupportedException("This API is not implemented.");
        }
        var serialized=data.ToJsonString();
        if(Encoding.UTF8.GetByteCount(serialized)>limit)throw new InvalidDataException("Extension storage limit exceeded.");
        var changes=new JsonObject();
        foreach(var pair in old) {
            var has=data.TryGetPropertyValue(pair.Key,out var next);
            if(has && (pair.Value?.ToJsonString()??"null")== (next?.ToJsonString()??"null"))continue;
            var change=new JsonObject{["oldValue"]=pair.Value?.DeepClone()};
            if(has)change["newValue"]=next?.DeepClone();
            changes.Add(pair.Key,change);
        }
        foreach(var key in added)changes.Add(key,new JsonObject{["newValue"]=data[key]?.DeepClone()});
        // All serialization/detachment and result construction precede commit.
        // No observer, disk reread or new fallible result work follows it. Keep
        // even no-op writes: the existing local API's publication is unchanged.
        // Direct legacy Dispatch has no event consumer. Preserve that wrapper's
        // existing validation/publication without imposing diff serialization.
        var result=new ExtensionLocalStorageResult(LocalStorageNull,captureChanges?JsonSerializer.SerializeToElement(changes):LocalStorageEmpty,changes.Count!=0);
        AtomicWrite(path,serialized);
        return result;
    }
}
