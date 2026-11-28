using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace SakerBrowser;

internal sealed record SearchEngineDefinition(string Name,string Keyword,string Template,string Encoding="UTF-8");
internal sealed record SearchEngineCitation(int SchemaVersion,string ChromiumRevision,string DeclaredBrowser,string FileName,[property:JsonPropertyName("sha256")] string SHA256,long Bytes,long RowId,string SourceName,string FileIdentity,DateTimeOffset LastWriteUtc,DateTimeOffset CapturedUtc,bool ClosedWalHeaderNormalized,string Integrity="UnverifiedPlaintext");
internal sealed record SearchEngineImportRecord(SearchEngineDefinition Definition,IReadOnlyList<SearchEngineCitation> Sources);
internal sealed record CustomSearchEngineRecord(Guid Id,SearchEngineDefinition Definition,string DefinitionSHA256,DateTimeOffset ImportedUtc,IReadOnlyList<SearchEngineCitation> Sources);
internal sealed class SearchEngineSnapshot
{
    internal IReadOnlyList<CustomSearchEngineRecord> Records {get;}
    internal SearchEngineSnapshot(IReadOnlyList<CustomSearchEngineRecord> records,CancellationToken cancellation=default)=>Records=SearchEngineRegistry.CopyRecords(records,cancellation);
}
internal sealed record SearchEngineMerge(SearchEngineSnapshot Snapshot,int Added,int Duplicates,int CitationsAdded,bool Changed);

// Pure immutable registry: no network, source handles or selection side effects.
// Source row IDs and descriptive labels never become destination capabilities.
internal static class SearchEngineRegistry
{
    internal const int MaxEngines=500,MaxSourceRows=10000,MaxCitationsPerEngine=8,MaxCitations=2000,MaxMetadataBytes=4*1024*1024;
    internal const string ChromiumRevision="a733b5afbb3ba618844ff8876b89ad1a774b2f18";
    static readonly UTF8Encoding Utf8=new(false,true);
    static readonly JsonSerializerOptions Json=new(){PropertyNamingPolicy=JsonNamingPolicy.CamelCase};
    static InvalidDataException Bad()=>new("Invalid or oversized custom search registry");
    static IReadOnlyList<T> Frozen<T>(IEnumerable<T> values)=>Array.AsReadOnly(values.ToArray());
    internal static string Text(string? value,int limit,bool required=true)
    {
        if(value==null||value.Length>limit||(required&&string.IsNullOrWhiteSpace(value))||value.Any(char.IsControl))throw Bad();
        try{Utf8.GetByteCount(value);}catch(EncoderFallbackException){throw Bad();}return value;
    }
    internal static SearchEngineDefinition CopyDefinition(SearchEngineDefinition d)
    {
        if(d==null||d.Encoding!="UTF-8")throw Bad();Text(d.Name,512);Text(d.Keyword,128);if(d.Keyword.Any(char.IsWhiteSpace))throw Bad();
        return d with{Template=SearchTemplate.Canonicalize(d.Template)};
    }
    internal static string Fingerprint(SearchEngineDefinition definition)
    {
        var d=CopyDefinition(definition);using var stream=new MemoryStream();
        using(var w=new BinaryWriter(stream,Utf8,true)){
            foreach(var value in new[]{"FluentWebKit.SearchEngine.v1",SearchTemplate.Revision,d.Template,d.Keyword,d.Encoding}){byte[] bytes=Utf8.GetBytes(value);w.Write(bytes.Length);w.Write(bytes);}w.Flush();
        }
        return Convert.ToHexStringLower(SHA256.HashData(stream.GetBuffer().AsSpan(0,(int)stream.Length)));
    }
    static SearchEngineCitation CopyCitation(SearchEngineCitation c)
    {
        if(c==null||c.SchemaVersion!=160||c.ChromiumRevision!=ChromiumRevision||c.RowId<=0||c.Bytes<512||c.Bytes>64L*1024*1024||c.Integrity!="UnverifiedPlaintext"||c.LastWriteUtc==DateTimeOffset.MinValue||c.CapturedUtc==DateTimeOffset.MinValue||c.CapturedUtc>DateTimeOffset.UtcNow.AddDays(1))throw Bad();
        Text(c.DeclaredBrowser,128);Text(c.FileName,255);Text(c.SourceName,512);if(c.FileName.IndexOfAny(['\\','/',':'])>=0)throw Bad();
        if(!Regex.IsMatch(Text(c.SHA256,64),@"\A[0-9a-f]{64}\z",RegexOptions.CultureInvariant)||!Regex.IsMatch(Text(c.FileIdentity,25),@"\A[0-9a-f]{8}:[0-9a-f]{16}\z",RegexOptions.CultureInvariant))throw Bad();
        return c with{LastWriteUtc=c.LastWriteUtc.ToUniversalTime(),CapturedUtc=c.CapturedUtc.ToUniversalTime()};
    }
    // Capture time/path/identity are deliberately excluded: the same selected
    // bytes copied elsewhere are not a new citation on every review.
    static (int,string,long,string) CitationKey(SearchEngineCitation c)=>(c.SchemaVersion,c.SHA256,c.RowId,c.DeclaredBrowser);
    // Current-format fields are all required, including false/empty-looking
    // metadata. Serializer defaults must not repair a damaged schema7 record.
    internal static void ValidateJson(JsonElement array)
    {
        void Keys(JsonElement value,params string[] names){if(value.ValueKind!=JsonValueKind.Object)throw Bad();var expected=names.ToHashSet(StringComparer.Ordinal);foreach(var p in value.EnumerateObject())if(!expected.Remove(p.Name))throw Bad();if(expected.Count!=0)throw Bad();}
        if(array.ValueKind!=JsonValueKind.Array||array.GetArrayLength()>MaxEngines)throw Bad();
        foreach(var r in array.EnumerateArray()){
            Keys(r,"id","definition","definitionSHA256","importedUtc","sources");
            Keys(r.GetProperty("definition"),"name","keyword","template","encoding");
            var sources=r.GetProperty("sources");if(sources.ValueKind!=JsonValueKind.Array||sources.GetArrayLength()>MaxCitationsPerEngine)throw Bad();
            foreach(var s in sources.EnumerateArray())Keys(s,"schemaVersion","chromiumRevision","declaredBrowser","fileName","sha256","bytes","rowId","sourceName","fileIdentity","lastWriteUtc","capturedUtc","closedWalHeaderNormalized","integrity");
        }
    }
    static IReadOnlyList<SearchEngineCitation> Sources(IReadOnlyList<SearchEngineCitation> sources,bool rejectDuplicates)
    {
        if(sources==null||sources.Count==0||sources.Count>MaxCitationsPerEngine)throw Bad();var keys=new HashSet<(int,string,long,string)>();var output=new List<SearchEngineCitation>();
        foreach(var source in sources){var c=CopyCitation(source);if(!keys.Add(CitationKey(c))){if(rejectDuplicates)throw Bad();continue;}output.Add(c);}return Frozen(output);
    }
    internal static IReadOnlyList<SearchEngineImportRecord> CopyImports(IReadOnlyList<SearchEngineImportRecord> inputs)
    {
        if(inputs==null||inputs.Count>MaxSourceRows)throw Bad();var result=new List<SearchEngineImportRecord>();long bytes=2;
        foreach(var input in inputs){if(input==null)throw Bad();var copy=new SearchEngineImportRecord(CopyDefinition(input.Definition),Sources(input.Sources,true));bytes+=JsonSerializer.SerializeToUtf8Bytes(copy,Json).Length+(result.Count==0?0:1);if(bytes>MaxMetadataBytes)throw Bad();result.Add(copy);}return Frozen(result);
    }
    internal static IReadOnlyList<CustomSearchEngineRecord> CopyRecords(IReadOnlyList<CustomSearchEngineRecord> records,CancellationToken cancellation=default)
    {
        if(records==null||records.Count>MaxEngines)throw Bad();var ids=new HashSet<Guid>();var hashes=new HashSet<string>(StringComparer.Ordinal);var output=new List<CustomSearchEngineRecord>();long bytes=2;int links=0;
        foreach(var r in records){
            cancellation.ThrowIfCancellationRequested();if(r==null||r.Id==Guid.Empty||!ids.Add(r.Id)||r.ImportedUtc==DateTimeOffset.MinValue||r.ImportedUtc>DateTimeOffset.UtcNow.AddDays(1))throw Bad();
            var d=CopyDefinition(r.Definition);var hash=Fingerprint(d);if(hash!=r.DefinitionSHA256||d.Template!=r.Definition.Template||!hashes.Add(hash))throw Bad();
            var copy=r with{Definition=d,Sources=Sources(r.Sources,true),ImportedUtc=r.ImportedUtc.ToUniversalTime()};links+=copy.Sources.Count;bytes+=JsonSerializer.SerializeToUtf8Bytes(copy,Json).Length+(output.Count==0?0:1);if(links>MaxCitations||bytes>MaxMetadataBytes)throw Bad();output.Add(copy);
        }return Frozen(output);
    }
    internal static SearchEngineMerge Merge(SearchEngineSnapshot current,IReadOnlyList<SearchEngineImportRecord> inputs,CancellationToken cancellation)
    {
        if(inputs==null||inputs.Count>MaxSourceRows)throw Bad();if(inputs.Count==0)return new(current,0,0,0,false);
        var records=current.Records.ToList();var indexes=records.Select((r,i)=>(r.DefinitionSHA256,i)).ToDictionary(v=>v.DefinitionSHA256,v=>v.i,StringComparer.Ordinal);int added=0,duplicates=0,citations=0;bool changed=false;
        foreach(var input in CopyImports(inputs)){
            cancellation.ThrowIfCancellationRequested();var hash=Fingerprint(input.Definition);
            if(indexes.TryGetValue(hash,out int index)){
                duplicates++;var previous=records[index];var sources=previous.Sources.ToList();var keys=sources.Select(CitationKey).ToHashSet();foreach(var source in input.Sources)if(keys.Add(CitationKey(source))){sources.Add(source);citations++;}
                if(sources.Count!=previous.Sources.Count){if(sources.Count>MaxCitationsPerEngine)throw Bad();records[index]=previous with{Sources=Frozen(sources)};changed=true;}
            }else{
                if(records.Count>=MaxEngines)throw Bad();indexes.Add(hash,records.Count);records.Add(new(Guid.NewGuid(),input.Definition,hash,DateTimeOffset.UtcNow,input.Sources));added++;changed=true;
            }
        }
        cancellation.ThrowIfCancellationRequested();var next=changed?new SearchEngineSnapshot(records,cancellation):current;return new(next,added,duplicates,citations,changed);
    }
}
