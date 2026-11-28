using System.Text.Json;
using System.Text.Json.Serialization;

namespace SakerBrowser.Extensions;

// Shortcut preferences belong to the profile, not the package manifest or the
// InstalledExtension record. Changing a shortcut must not replace live owners
// or restart their background page/native channels.
internal sealed partial class ExtensionManager
{
    private sealed record CommandPreference(
        [property:JsonPropertyName("description")]string? Description,
        [property:JsonPropertyName("shortcut")]string? Shortcut);
    private sealed record CommandPreferences(InstalledExtension Owner,Dictionary<string,CommandPreference> Values);
    private readonly Dictionary<string,CommandPreferences> commandPreferences=[];
    private Dictionary<string,CommandPreference> ReadCommandPreferences(InstalledExtension owner)
    {
        if(commandPreferences.TryGetValue(owner.Id,out var cached) && ReferenceEquals(cached.Owner,owner))return cached.Values;
        var path=Path.Combine(root,owner.Id+".commands.json");ExtensionStoreService.PlainPath(path);
        Dictionary<string,CommandPreference> values=new(StringComparer.Ordinal);
        if(File.Exists(path)){
            using var file=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);
            if(file.Length>128*1024)throw new InvalidDataException("Command preferences exceed their limit.");
            var bytes=new byte[checked((int)file.Length)];file.ReadExactly(bytes);
            using var document=JsonDocument.Parse(bytes,new(){MaxDepth=8});var data=document.RootElement;
            CommandFields(data,"schemaVersion","id","sourceId","commands");
            if(!data.TryGetProperty("schemaVersion",out var schema) || !schema.TryGetInt32(out var version) || version!=1
                || !data.TryGetProperty("id",out var id) || id.GetString()!=owner.Id
                || !data.TryGetProperty("sourceId",out var source) || source.GetString()!=owner.SourceId
                || !data.TryGetProperty("commands",out var commands) || commands.ValueKind!=JsonValueKind.Object)throw new InvalidDataException("Unsupported command preferences; existing file preserved.");
            foreach(var pair in commands.EnumerateObject()){
                if(values.Count>=64 || pair.Name.Length is <1 or >128 || pair.Name.Any(char.IsControl) || values.ContainsKey(pair.Name))throw new InvalidDataException("Invalid command preference identity.");
                CommandFields(pair.Value,"description","shortcut");
                var description=CommandPreferenceText(pair.Value,"description",1024);
                var shortcut=CommandPreferenceText(pair.Value,"shortcut",128);
                if(shortcut is {Length:>0})_ = ParseUpdatedShortcut(shortcut);
                values.Add(pair.Name,new(description,shortcut));
            }
        }else if(Directory.Exists(path))throw new IOException("Command preferences path is not a file.");
        commandPreferences[owner.Id]=new(owner,values);return values;
    }
    private static void CommandFields(JsonElement value,params string[] allowed)
    {
        if(value.ValueKind!=JsonValueKind.Object)throw new InvalidDataException("Invalid command preference object.");
        HashSet<string> names=new(StringComparer.Ordinal);
        foreach(var field in value.EnumerateObject())if(!allowed.Contains(field.Name,StringComparer.Ordinal) || !names.Add(field.Name))throw new InvalidDataException("Unknown or duplicate command preference field.");
    }
    private static string? CommandPreferenceText(JsonElement value,string name,int maximum)
    {
        if(!value.TryGetProperty(name,out var field) || field.ValueKind==JsonValueKind.Null)return null;
        if(field.ValueKind!=JsonValueKind.String || field.GetString() is not {} text || text.Length>maximum || text.Contains('\0'))throw new InvalidDataException("Invalid command preference text.");return text;
    }
    private static (string Text,ExtensionCommandKey Key) ParseUpdatedShortcut(string shortcut)
    {
        var parts=shortcut.Split('+').Select(part=>part.Trim()).ToArray();var key=parts[^1];
        // Firefox135+ accepts F13..F19 dynamically, while manifest parsing
        // retains its narrower grammar. Reuse its modifier validation.
        if(key.Length==3 && key[0]=='F' && int.TryParse(key[1..],out var function) && function is >=13 and <=19 && key=="F"+function){
            parts[^1]="F1";var parsed=ExtensionCommandManifest.ParseShortcut(string.Join('+',parts));parts[^1]=key;
            return (string.Join('+',parts),parsed.Key with{Key=(uint)(0x70+function-1)});
        }
        return ExtensionCommandManifest.ParseShortcut(shortcut);
    }
    internal static void ValidateCommandPreferenceUpdate(JsonElement details)
    {
        CommandFields(details,"name","description","shortcut");
        foreach(var field in details.EnumerateObject()){
            if(field.Value.ValueKind!=JsonValueKind.String || field.Value.GetString() is not {} text || text.Contains('\0')
                || text.Length>(field.Name=="description"?1024:128))throw new ArgumentException("Invalid command update text.");
            if(field.Name=="shortcut" && text.Length!=0)_ = ParseUpdatedShortcut(text);
        }
    }
    internal IReadOnlyList<ExtensionCommand> EffectiveCommands(InstalledExtension owner)
    {
        lock(gate){
            if(!installed.Any(value=>ReferenceEquals(value,owner)))throw new UnauthorizedAccessException("The command package was replaced.");
            var values=ReadCommandPreferences(owner);
            return (owner.Commands??[]).Select(command=>{
                if(!values.TryGetValue(command.Name,out var preference))return command;
                var shortcut=preference.Shortcut??command.Shortcut;
                return command with{Description=preference.Description??command.Description,Shortcut=shortcut,Key=shortcut.Length==0?null:ParseUpdatedShortcut(shortcut).Key};
            }).ToArray();
        }
    }
    internal void UpdateCommandPreference(InstalledExtension owner,string name,JsonElement details,bool reset)
    {
        lock(gate){
            if(!installed.Any(value=>ReferenceEquals(value,owner) && value.Enabled && value.Unsupported.Length==0) || owner.Commands?.Any(command=>command.Name==name)!=true)throw new UnauthorizedAccessException("The command does not exist in the current enabled package.");
            Dictionary<string,CommandPreference> next=new(ReadCommandPreferences(owner),StringComparer.Ordinal);
            if(reset)next.Remove(name);
            else{
                ValidateCommandPreferenceUpdate(details);var previous=next.GetValueOrDefault(name)??new(null,null);
                var description=details.TryGetProperty("description",out _)?CommandPreferenceText(details,"description",1024)??throw new ArgumentException("Description must be a string."):previous.Description;
                var shortcut=details.TryGetProperty("shortcut",out _)?CommandPreferenceText(details,"shortcut",128)??throw new ArgumentException("Shortcut must be a string."):previous.Shortcut;
                if(shortcut is {Length:>0})shortcut=ParseUpdatedShortcut(shortcut).Text;
                next[name]=new(description,shortcut);
            }
            if(next.Count>64)throw new InvalidOperationException("Command preferences exceed their entry limit.");
            var contents=JsonSerializer.Serialize(new{schemaVersion=1,id=owner.Id,sourceId=owner.SourceId,commands=next});
            if(System.Text.Encoding.UTF8.GetByteCount(contents)>128*1024)throw new InvalidOperationException("Command preferences exceed their limit.");
            var path=Path.Combine(root,owner.Id+".commands.json");ExtensionStoreService.PlainPath(path);
            AtomicWrite(path,contents);commandPreferences[owner.Id]=new(owner,next);
        }
    }
}
