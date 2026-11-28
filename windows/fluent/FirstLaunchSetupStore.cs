using System.Text.Json;

namespace SakerBrowser;

internal sealed record FirstLaunchSetupState(int Step=0,bool Completed=false,bool Deferred=false,string? PasswordManagerId=null,string? AdBlockerId=null,
    IReadOnlyList<string>? UtilityIds=null,IReadOnlyDictionary<string,string>? Outcomes=null)
{
    internal IReadOnlyList<string> SelectedUtilities=>UtilityIds??Array.Empty<string>();
    internal IReadOnlyDictionary<string,string> ReviewedOutcomes=>Outcomes??new Dictionary<string,string>();
}
internal sealed class FirstLaunchSetupVersionException():IOException("Your saved setup needs a newer browser version.");

// Progress is non-secret, profile-owned sidecar metadata. This deliberately
// does not add fields to profile.json's closed schema or touch the secure vault.
internal sealed class FirstLaunchSetupStore
{
    internal const string FileName="first-launch-setup.json";
    private readonly string path;
    internal FirstLaunchSetupStore(string directory)=>path=Path.Combine(Path.GetFullPath(directory),FileName);

    internal Task<FirstLaunchSetupState?> ReadAsync(CancellationToken cancellation)=>Task.Run(()=>{
        cancellation.ThrowIfCancellationRequested();
        if(!File.Exists(path))return null;
        if((File.GetAttributes(path)&FileAttributes.ReparsePoint)!=0)throw new InvalidDataException("Setup metadata is linked.");
        using var input=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);
        if(input.Length is <=0 or >32768)throw new InvalidDataException("Invalid setup metadata size.");
        var bytes=new byte[(int)input.Length];input.ReadExactly(bytes);if(input.ReadByte()!=-1)throw new InvalidDataException("Setup metadata changed.");
        using var document=JsonDocument.Parse(bytes,new JsonDocumentOptions{MaxDepth=5});var root=document.RootElement;
        if(root.ValueKind!=JsonValueKind.Object || !root.TryGetProperty("version",out var version) || !version.TryGetInt32(out var number))throw new InvalidDataException("Invalid setup metadata.");
        if(number!=1)throw new FirstLaunchSetupVersionException();
        var names=new HashSet<string>(StringComparer.Ordinal);
        foreach(var field in root.EnumerateObject())if(!names.Add(field.Name))throw new InvalidDataException("Duplicate setup field.");
        if(!names.SetEquals(new[]{"version","step","completed","deferred","passwordManagerId","adBlockerId","utilityIds","outcomes"}))throw new InvalidDataException("Unexpected setup fields.");
        var utilities=root.GetProperty("utilityIds");var outcomes=root.GetProperty("outcomes");
        if(utilities.ValueKind!=JsonValueKind.Array || utilities.GetArrayLength()>4 || outcomes.ValueKind!=JsonValueKind.Object)throw new InvalidDataException("Invalid setup selections.");
        var resultOutcomes=new Dictionary<string,string>(StringComparer.Ordinal);
        foreach(var field in outcomes.EnumerateObject())if(field.Value.ValueKind!=JsonValueKind.String || !resultOutcomes.TryAdd(field.Name,field.Value.GetString()!))throw new InvalidDataException("Invalid setup review result.");
        string? Optional(string key){var value=root.GetProperty(key);if(value.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))throw new InvalidDataException("Invalid setup choice.");return value.GetString();}
        var state=new FirstLaunchSetupState(root.GetProperty("step").GetInt32(),root.GetProperty("completed").GetBoolean(),root.GetProperty("deferred").GetBoolean(),Optional("passwordManagerId"),Optional("adBlockerId"),utilities.EnumerateArray().Select(value=>value.GetString()??throw new InvalidDataException("Invalid utility choice.")).ToArray(),resultOutcomes);
        Validate(state);cancellation.ThrowIfCancellationRequested();return state;
    },cancellation);

    internal Task SaveAsync(FirstLaunchSetupState state,CancellationToken cancellation)=>Task.Run(()=>{
        Validate(state);
        var bytes=JsonSerializer.SerializeToUtf8Bytes(new{version=1,step=state.Step,completed=state.Completed,deferred=state.Deferred,passwordManagerId=state.PasswordManagerId,adBlockerId=state.AdBlockerId,utilityIds=state.SelectedUtilities,outcomes=state.ReviewedOutcomes});
        if(bytes.Length>32768)throw new InvalidDataException("Setup metadata exceeds its limit.");
        if(File.Exists(path) && (File.GetAttributes(path)&FileAttributes.ReparsePoint)!=0)throw new InvalidDataException("Setup metadata is linked.");
        var temporary=Path.Combine(Path.GetDirectoryName(path)!,".first-launch-setup-"+Guid.NewGuid().ToString("N")+".tmp");
        try{
            cancellation.ThrowIfCancellationRequested();
            using(var output=new FileStream(temporary,FileMode.CreateNew,FileAccess.Write,FileShare.None,4096,FileOptions.WriteThrough)){output.Write(bytes);output.Flush(true);}
            cancellation.ThrowIfCancellationRequested();File.Move(temporary,path,true);
        }finally{try{if(File.Exists(temporary))File.Delete(temporary);}catch{/* Only this write's temporary file is owned here. */}}
    },cancellation);

    private static void Validate(FirstLaunchSetupState state)
    {
        if(state.Step is <0 or >7 || state.Completed && state.Step!=7
            || state.PasswordManagerId!=null && !FirstLaunchSetupCatalog.PasswordManagers.Any(value=>value.Id==state.PasswordManagerId)
            || state.AdBlockerId!=null && !FirstLaunchSetupCatalog.AdBlockers.Any(value=>value.Id==state.AdBlockerId)
            || state.SelectedUtilities.Count>4 || state.SelectedUtilities.Distinct(StringComparer.Ordinal).Count()!=state.SelectedUtilities.Count
            || state.SelectedUtilities.Any(id=>!FirstLaunchSetupCatalog.Utilities.Any(value=>value.Id==id))
            || state.ReviewedOutcomes.Count>11 || state.ReviewedOutcomes.Any(pair=>FirstLaunchSetupCatalog.Find(pair.Key)==null || !FirstLaunchSetupCatalog.IsOutcome(pair.Value)))throw new InvalidDataException("Invalid saved setup state.");
    }
}
