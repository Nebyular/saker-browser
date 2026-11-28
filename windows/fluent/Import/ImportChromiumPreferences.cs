using System.Security.Cryptography;
using System.Text.Json;

namespace SakerBrowser;

internal sealed record ImportPreferencesOmission(string Field,string Reason);
internal sealed record ImportPreferencesResult(ProfileImportSettingsPatch? Settings,IReadOnlyList<ImportPreferencesOmission> Omissions);

// This is an explicit stored-user-choice reader, not Chromium's effective-pref
// service. In particular startup may live in Secure Preferences; do not infer it
// from absence or consult another file. Only the selected file is opened.
internal static class ImportChromiumPreferences
{
    internal static ImportPreferencesResult Read(string path,CancellationToken cancellation=default)
    {
        using var input=ImportFiles.Open(path,ImportFiles.TextLimit);
        var bytes=ImportFiles.ReadSensitive(input,ImportFiles.TextLimit,cancellation);
        try {
            var result=Parse(bytes,cancellation);
            cancellation.ThrowIfCancellationRequested();
            ImportFiles.VerifyOpenPath(input,path);
            // Deny-write/delete is held throughout. Verify full source bytes as
            // well as final path before returning the detached immutable patch.
            input.Position=0;var digest=SHA256.HashData(input);
            if(input.Length!=bytes.LongLength || !CryptographicOperations.FixedTimeEquals(digest,SHA256.HashData(bytes)))throw new InvalidDataException("Preferences changed while being reviewed");
            ImportFiles.VerifyOpenPath(input,path);
            cancellation.ThrowIfCancellationRequested();
            return result;
        }finally{CryptographicOperations.ZeroMemory(bytes);}
    }

    internal static ImportPreferencesResult Parse(ReadOnlyMemory<byte> bytes,CancellationToken cancellation=default)
    {
        cancellation.ThrowIfCancellationRequested();
        if(bytes.Length>ImportFiles.TextLimit)throw new InvalidDataException("Preferences exceeds 20 MiB");
        _ = new System.Text.UTF8Encoding(false,true).GetCharCount(bytes.Span);
        using var document=JsonDocument.Parse(bytes,new(){MaxDepth=32});var root=document.RootElement;
        if(root.ValueKind!=JsonValueKind.Object)throw new InvalidDataException("Preferences must be a JSON object");
        JsonElement? One(JsonElement owner,string name){JsonElement? found=null;foreach(var property in owner.EnumerateObject()){cancellation.ThrowIfCancellationRequested();if(property.NameEquals(name)){if(found!=null)throw new InvalidDataException("Preferences contains a duplicate reviewed field");found=property.Value;}}return found;}
        var omissions=new List<ImportPreferencesOmission>();ProfileImportSettingsPatch? patch=null;
        var download=One(root,"download");
        if(download==null)omissions.Add(new("download.default_directory","No explicit stored download folder"));
        else if(download.Value.ValueKind!=JsonValueKind.Object)throw new InvalidDataException("Preferences download section must be an object");
        else {
            var directory=One(download.Value,"default_directory");
            if(directory==null)omissions.Add(new("download.default_directory","No explicit stored download folder"));
            else if(directory.Value.ValueKind!=JsonValueKind.String)omissions.Add(new("download.default_directory","Stored folder is not text"));
            else {try{patch=new(ProfileImportSettingsPatch.NormalizeDownloadDirectory(directory.Value.GetString()!));}catch(ArgumentException){omissions.Add(new("download.default_directory","Stored folder is not a supported local Windows drive path"));}catch(InvalidDataException){omissions.Add(new("download.default_directory","Stored folder is not a supported local Windows drive path"));}}
            if(One(download.Value,"prompt_for_download")!=null)omissions.Add(new("download.prompt_for_download","Download prompting has no supported destination setting"));
        }
        if(One(root,"session")!=null)omissions.Add(new("session","Startup choices are unsupported and may use a different protected store"));
        if(One(root,"default_search_provider_data")!=null || One(root,"default_search_provider")!=null)omissions.Add(new("default_search_provider","Effective search-provider selection is unsupported"));
        cancellation.ThrowIfCancellationRequested();
        return new(patch,Array.AsReadOnly(omissions.ToArray()));
    }
}
