using System.Text;
using System.Text.Json;

namespace SakerBrowser;

internal sealed record BrowserProfileEntry(string Id,string Name,bool IsDefault,bool IsCurrent);

// Small metadata sidecar only. Profile contents are neither imported, renamed
// nor copied. Every mutation reloads under a cross-process exclusive file lock
// and atomically replaces one bounded document while its ancestry is held.
internal sealed class BrowserProfileCatalog
{
    private const int MaximumEntries=32;
    private readonly NativeProfileSelection selection;
    private readonly SemaphoreSlim operations=new(1,1);
    private readonly object gate=new();
    private BrowserProfileEntry[] entries=[];
    private sealed record Item(string Id,string Name);
    private sealed class State {internal long Revision;internal bool Changed;internal List<Item> Items=[];}
    private BrowserProfileCatalog(NativeProfileSelection selection)=>this.selection=selection;
    internal IReadOnlyList<BrowserProfileEntry> Entries {get {lock(gate)return entries.ToArray();}}
    internal BrowserProfileEntry CurrentEntry {get {lock(gate)return entries.Single(entry=>entry.IsCurrent);}}
    internal string CurrentId=>selection.CurrentId;

    internal static async Task<BrowserProfileCatalog> OpenAsync(string currentDirectory)
    {
        var catalog=await Task.Run(()=>new BrowserProfileCatalog(NativeProfileSelection.ForCurrentProfile(currentDirectory)));
        await catalog.TransactionAsync(state=>Task.FromResult(true));return catalog;
    }
    internal static Task<BrowserProfileCatalog> ForCurrentProfile(string currentDirectory)=>OpenAsync(currentDirectory);
    internal Task RenameCurrentAsync(string name)=>RenameAsync(CurrentId,name);
    internal Task RenameAsync(string id,string name)
    {
        if(id!=CurrentId)throw new InvalidOperationException("Only the current profile can be renamed.");
        name=Name(name);
        return TransactionAsync(state=>{
            UniqueName(state,name,id);int index=state.Items.FindIndex(entry=>entry.Id==id);
            if(state.Items[index].Name!=name){state.Items[index]=new(id,name);state.Changed=true;}
            return Task.FromResult(true);
        });
    }
    internal async Task<BrowserProfileEntry> CreateAsync(string name)
    {
        name=Name(name);
        string id=await TransactionAsync(async state=>{
            if(state.Items.Count>=MaximumEntries)throw new InvalidOperationException("This development version supports up to 32 browser profiles.");
            UniqueName(state,name,null);string created=Guid.NewGuid().ToString("N");
            // Explicit native creation must finish before catalog publication.
            // A failed metadata commit preserves a new empty owned directory;
            // it never aliases/replaces the default or an existing profile.
            await selection.CreateAsync(created);
            state.Items.Add(new(created,name));state.Changed=true;return created;
        });
        return Entries.Single(entry=>entry.Id==id);
    }
    internal Task<BrowserTaskbarRelaunch> CreateRelaunchAsync(string id,bool restore=true)
    {
        NativeProfileSelection.RequireId(id);
        if(!Entries.Any(entry=>entry.Id==id))throw new InvalidDataException("Choose a known browser profile.");
        return Task.Run(()=>selection.Relaunch(id,restore));
    }

    private async Task<T> TransactionAsync<T>(Func<State,Task<T>> operation)
    {
        await operations.WaitAsync();
        try{return await Task.Run(async()=>{
            using var ancestry=ProfileMetadataLease.Open(selection.CatalogDirectory,true);
            using var ownership=await AcquireLockAsync(Path.Combine(selection.CatalogDirectory,"profile-catalog.lock"));
            string path=Path.Combine(selection.CatalogDirectory,"profile-catalog.json");
            var state=Read(path);
            if(!state.Items.Any(item=>item.Id==CurrentId)){
                selection.ValidateExisting(CurrentId);
                if(state.Items.Count>=MaximumEntries)throw new InvalidDataException("Profile catalog is full.");
                string label="Profile "+CurrentId[..8];int suffix=1;
                while(state.Items.Any(item=>StringComparer.OrdinalIgnoreCase.Equals(item.Name,label)))label="Profile "+CurrentId[..8]+" ("+(suffix++)+")";
                state.Items.Add(new(CurrentId,label));state.Changed=true;
            }
            T result=await operation(state);
            if(state.Changed){state.Revision=checked(state.Revision+1);Write(path,state);}
            lock(gate)entries=state.Items.Select(item=>new BrowserProfileEntry(item.Id,item.Name,item.Id==NativeProfileSelection.DefaultId,item.Id==CurrentId)).ToArray();
            return result;
        });}finally{operations.Release();}
    }
    private State Read(string path)
    {
        if(!File.Exists(path))return new(){Changed=true,Items=[new(NativeProfileSelection.DefaultId,"Personal")]};
        using var json=JsonDocument.Parse(ProfileMetadataLease.Read(path));var root=json.RootElement;
        Object(root,["Kind","Version","NamespaceSHA256","Revision","Entries"]);
        if(root.GetProperty("Kind").GetString()!="browser-profile-catalog"||root.GetProperty("Version").GetInt32()!=1||root.GetProperty("NamespaceSHA256").GetString()!=selection.NamespaceIdentity)throw new InvalidDataException("Profile catalog identity differs.");
        long revision=root.GetProperty("Revision").GetInt64();if(revision<0||revision==long.MaxValue)throw new InvalidDataException("Profile catalog revision is invalid.");
        var values=root.GetProperty("Entries");if(values.ValueKind!=JsonValueKind.Array||values.GetArrayLength() is <1 or >MaximumEntries)throw new InvalidDataException("Profile catalog size is invalid.");
        var state=new State{Revision=revision};var ids=new HashSet<string>(StringComparer.Ordinal);var names=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach(var value in values.EnumerateArray()){
            Object(value,["Id","Name"]);string id=NativeProfileSelection.RequireId(value.GetProperty("Id").GetString()??"");
            string name=value.GetProperty("Name").GetString()??"";
            if(Name(name)!=name||!ids.Add(id)||!names.Add(name))throw new InvalidDataException("Profile catalog contains duplicate or invalid entries.");
            state.Items.Add(new(id,name));
        }
        if(!ids.Contains(NativeProfileSelection.DefaultId))throw new InvalidDataException("The original default profile is missing from the catalog.");
        return state;
    }
    private void Write(string path,State state)
    {
        using var stream=new MemoryStream();
        using(var writer=new Utf8JsonWriter(stream)){
            writer.WriteStartObject();writer.WriteString("Kind","browser-profile-catalog");writer.WriteNumber("Version",1);writer.WriteString("NamespaceSHA256",selection.NamespaceIdentity);writer.WriteNumber("Revision",state.Revision);
            writer.WriteStartArray("Entries");foreach(var item in state.Items){writer.WriteStartObject();writer.WriteString("Id",item.Id);writer.WriteString("Name",item.Name);writer.WriteEndObject();}writer.WriteEndArray();writer.WriteEndObject();
        }
        ProfileMetadataLease.Replace(path,stream.ToArray());
    }
    private static async Task<FileStream> AcquireLockAsync(string path)
    {
        // A second profile can edit the same catalog. Bounded wait, reload and
        // revision under this exclusive lock avoid lost cross-process updates.
        for(int attempt=0;;++attempt){try{return ProfileMetadataLease.Lock(path);}catch(IOException)when(attempt<79){await Task.Delay(25);}}
    }
    private static void Object(JsonElement value,string[] fields)
    {
        if(value.ValueKind!=JsonValueKind.Object)throw new InvalidDataException("Profile catalog object required.");
        var names=value.EnumerateObject().Select(field=>field.Name).ToArray();
        if(names.Length!=fields.Length||names.Distinct(StringComparer.OrdinalIgnoreCase).Count()!=names.Length||!new HashSet<string>(names,StringComparer.Ordinal).SetEquals(fields))throw new InvalidDataException("Profile catalog fields are unsupported.");
    }
    private static string Name(string value)
    {
        string normalized=value.Trim().Normalize(NormalizationForm.FormC);
        if(normalized.Length is <1 or >80||normalized.Any(char.IsControl)||new UTF8Encoding(false,true).GetByteCount(normalized)>320)throw new InvalidDataException("Use a profile name of 1 to 80 characters without control characters.");
        return normalized;
    }
    private static void UniqueName(State state,string name,string? except)
    {
        if(state.Items.Any(item=>item.Id!=except&&StringComparer.OrdinalIgnoreCase.Equals(item.Name,name)))throw new InvalidDataException("A browser profile already uses that name.");
    }
}
