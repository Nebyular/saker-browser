using System.Text.Json;

namespace SakerBrowser;

internal sealed record PasswordManagerChoice(string Outcome,string? ProviderId,DateTimeOffset CompletedUtc);
internal sealed class PasswordManagerChoiceVersionException():IOException("The saved password manager choice requires a newer browser version.");

// Non-secret UI intent lives beside profile.json, under its existing exclusive
// profile.lock. It does not migrate schema8 or open/modify the secure envelope.
// The UI's commit guard keeps profile ownership until the atomic write settles.
internal sealed class PasswordManagerOnboardingStore
{
    internal const string FileName="password-manager-choice.json";
    private const int MaximumBytes=16*1024;
    private readonly string path;
    internal PasswordManagerOnboardingStore(string profileDirectory)
        =>path=Path.Combine(Path.GetFullPath(profileDirectory),FileName);

    internal Task<PasswordManagerChoice?> ReadAsync(CancellationToken cancellation)=>Task.Run(()=>{
        cancellation.ThrowIfCancellationRequested();
        FileStream input;
        try{input=new(path,FileMode.Open,FileAccess.Read,FileShare.Read);}
        catch(FileNotFoundException){return null;}
        using(input){
            if(input.Length is <=0 or >MaximumBytes)throw new InvalidDataException("Invalid password manager choice size.");
            var bytes=new byte[checked((int)input.Length)];input.ReadExactly(bytes);
            if(input.ReadByte()!=-1)throw new InvalidDataException("Password manager choice changed while reading.");
            cancellation.ThrowIfCancellationRequested();
            using var parsed=JsonDocument.Parse(bytes,new JsonDocumentOptions{MaxDepth=4});var value=parsed.RootElement;
            if(value.ValueKind!=JsonValueKind.Object)throw new InvalidDataException("Invalid password manager choice.");
            if(!value.TryGetProperty("version",out var version) || version.ValueKind!=JsonValueKind.Number || !version.TryGetInt32(out var number))throw new InvalidDataException("Missing password manager choice version.");
            if(number!=1)throw new PasswordManagerChoiceVersionException();
            var keys=new HashSet<string>(StringComparer.Ordinal);
            foreach(var field in value.EnumerateObject())if(!keys.Add(field.Name) || field.Name is not ("version" or "outcome" or "providerId" or "completedUtc"))throw new InvalidDataException("Invalid password manager choice fields.");
            if(!value.TryGetProperty("outcome",out var outcome) || outcome.ValueKind!=JsonValueKind.String
                || !value.TryGetProperty("providerId",out var provider) || provider.ValueKind is not (JsonValueKind.String or JsonValueKind.Null)
                || !value.TryGetProperty("completedUtc",out var completed) || completed.ValueKind!=JsonValueKind.String || !completed.TryGetDateTimeOffset(out var timestamp))throw new InvalidDataException("Incomplete password manager choice.");
            var choice=new PasswordManagerChoice(outcome.GetString()!,provider.GetString(),timestamp);Validate(choice);return choice;
        }
    },cancellation);

    internal Task SaveAsync(string outcome,string? providerId,CancellationToken cancellation)=>Task.Run(()=>{
        var choice=new PasswordManagerChoice(outcome,providerId,DateTimeOffset.UtcNow);Validate(choice);
        var bytes=JsonSerializer.SerializeToUtf8Bytes(new{version=1,outcome=choice.Outcome,providerId=choice.ProviderId,completedUtc=choice.CompletedUtc});
        if(bytes.Length>MaximumBytes)throw new InvalidDataException("Password manager choice exceeds its limit.");
        var temporary=Path.Combine(Path.GetDirectoryName(path)!,".password-manager-choice-"+Guid.NewGuid().ToString("N")+".tmp");
        try{
            cancellation.ThrowIfCancellationRequested();
            using(var output=new FileStream(temporary,FileMode.CreateNew,FileAccess.Write,FileShare.None,4096,FileOptions.WriteThrough)){
                output.Write(bytes);output.Flush(true);
            }
            cancellation.ThrowIfCancellationRequested();
            File.Move(temporary,path,true);
        }finally{try{if(File.Exists(temporary))File.Delete(temporary);}catch{/* Preserve the actual write result. */}}
    },cancellation);

    private static void Validate(PasswordManagerChoice choice)
    {
        if(choice.Outcome is not ("choice" or "later" or "store") || choice.CompletedUtc==DateTimeOffset.MinValue || choice.CompletedUtc.Offset!=TimeSpan.Zero
            || (choice.Outcome=="choice"?PasswordManagerCatalog.Find(choice.ProviderId)==null:choice.ProviderId!=null))throw new InvalidDataException("Invalid password manager choice state.");
    }
}
