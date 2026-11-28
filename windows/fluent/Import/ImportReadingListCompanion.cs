using System.Text;
using System.Text.Json;

namespace SakerBrowser;

internal sealed record ReadingListCompanionImport(IReadOnlyList<ProfileImportReadingList> Entries,int Skipped);

// Project companion format, deliberately selected by the user. Descriptive
// browser/version metadata is not authenticated vendor provenance. This parser
// never opens URLs, reads native browser stores or infers a first-read time.
internal static class ImportReadingListCompanion
{
    private static readonly UTF8Encoding StrictUtf8=new(false,true);
    private static readonly string[] RootKeys=["format","version","source","entries"];
    private static readonly string[] SourceKeys=["browser","version"];
    private static readonly string[] EntryKeys=["url","title","hasBeenRead","creationTime","lastUpdateTime"];

    internal static ReadingListCompanionImport Parse(byte[] bytes,CancellationToken cancellation=default)
    {
        cancellation.ThrowIfCancellationRequested();
        if(bytes.Length>ImportFiles.TextLimit)throw new InvalidDataException("Reading List companion JSON exceeds 20 MiB.");
        // Text rejects invalid UTF-8 and raw NUL; JsonDocument separately checks
        // complete JSON, depth, comments and trailing data without evaluation.
        using var document=JsonDocument.Parse(ImportFiles.Text(bytes),new(){MaxDepth=8});
        var root=document.RootElement;
        ValidateUniqueKeys(root,cancellation);
        if(!ExactKeys(root,RootKeys) || root.GetProperty("format").ValueKind!=JsonValueKind.String || root.GetProperty("format").GetString()!="browser-reading-list-transfer" || root.GetProperty("version").ValueKind!=JsonValueKind.Number || !root.GetProperty("version").TryGetInt32(out var version) || version!=1)
            throw new InvalidDataException("Choose a version 1 Reading List companion JSON export.");
        var source=root.GetProperty("source");
        if(!ExactKeys(source,SourceKeys) || !Metadata(source.GetProperty("browser"),out var browser) || !Metadata(source.GetProperty("version"),out var sourceVersion))
            throw new InvalidDataException("Reading List companion source metadata is incomplete or unsupported.");
        var input=root.GetProperty("entries");
        if(input.ValueKind!=JsonValueKind.Array || input.GetArrayLength()>50000)throw new InvalidDataException("Reading List companion entries must be an array of at most 50,000 records.");
        var entries=new List<ProfileImportReadingList>();var skipped=0;
        var latest=DateTimeOffset.UtcNow.AddDays(1);
        var label="Reading List companion — "+browser+" "+sourceVersion;
        foreach(var item in input.EnumerateArray()){
            cancellation.ThrowIfCancellationRequested();
            if(!ExactKeys(item,EntryKeys) || !Text(item.GetProperty("title"),4096,out var title) || !Text(item.GetProperty("url"),8192,out var url)
                || url!=url.Trim() || !Uri.TryCreate(url,UriKind.Absolute,out var uri) || uri.Scheme is not ("http" or "https") || uri.Host=="" || uri.UserInfo!="" || uri.AbsoluteUri.Length>8192
                || item.GetProperty("hasBeenRead").ValueKind is not (JsonValueKind.True or JsonValueKind.False)
                || !Timestamp(item.GetProperty("creationTime"),latest,out var created) || !Timestamp(item.GetProperty("lastUpdateTime"),latest,out var modified)){
                skipped++;continue;
            }
            // The API's two dates are independent wall-clock observations;
            // clock correction can make modification earlier than creation.
            entries.Add(new(title,uri.AbsoluteUri,item.GetProperty("hasBeenRead").GetBoolean(),created,modified,null,label));
        }
        return new(Array.AsReadOnly(entries.ToArray()),skipped);
    }

    private static bool ExactKeys(JsonElement value,string[] expected)
    {
        if(value.ValueKind!=JsonValueKind.Object)return false;
        var count=0;
        foreach(var property in value.EnumerateObject()){if(!expected.Contains(property.Name,StringComparer.Ordinal))return false;count++;}
        return count==expected.Length;
    }
    private static bool Text(JsonElement value,int maximum,out string text)
    {
        text="";if(value.ValueKind!=JsonValueKind.String)return false;
        try{text=value.GetString()!;if(text.Length>maximum || text.Any(char.IsControl))return false;StrictUtf8.GetByteCount(text);return true;}
        catch(Exception error)when(error is EncoderFallbackException or InvalidOperationException){return false;}
    }
    private static bool Metadata(JsonElement value,out string text)=>Text(value,128,out text) && !string.IsNullOrWhiteSpace(text);
    private static bool Timestamp(JsonElement value,DateTimeOffset latest,out DateTimeOffset time)
    {
        time=default;
        // The Chrome API emits integer Unix milliseconds. No floating-point
        // rounding, missing-date substitution or update→read inference occurs.
        if(value.ValueKind!=JsonValueKind.Number || !value.TryGetInt64(out var milliseconds) || milliseconds<0 || milliseconds>9007199254740991)return false;
        try{time=DateTimeOffset.FromUnixTimeMilliseconds(milliseconds);return time<=latest;}catch(ArgumentOutOfRangeException){return false;}
    }
    private static void ValidateUniqueKeys(JsonElement value,CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if(value.ValueKind==JsonValueKind.Object){
            var keys=new HashSet<string>(StringComparer.Ordinal);
            foreach(var property in value.EnumerateObject()){
                if(property.Name.Length>128 || keys.Count>=128 || !keys.Add(property.Name))throw new InvalidDataException("Reading List companion JSON has duplicate or excessive object fields.");
                ValidateUniqueKeys(property.Value,cancellation);
            }
        }else if(value.ValueKind==JsonValueKind.Array)foreach(var item in value.EnumerateArray())ValidateUniqueKeys(item,cancellation);
    }
}
