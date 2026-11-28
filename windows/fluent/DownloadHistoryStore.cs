using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SakerBrowser;

internal sealed record DownloadHistoryRecord(Guid Id,ChromiumDownloadMetadata Metadata,string MetadataSHA256,
    DateTimeOffset ImportedUtc,IReadOnlyList<DownloadHistoryProvenance> Provenance);

internal sealed class DownloadHistorySnapshot
{
    internal IReadOnlyList<DownloadHistoryRecord> Records {get;}
    internal DownloadHistorySnapshot(IReadOnlyList<DownloadHistoryRecord> records,CancellationToken cancellation=default)=>Records=DownloadHistoryStore.CopyRecords(records,cancellation);
}
internal sealed record DownloadHistoryMerge(DownloadHistorySnapshot Snapshot,int Added,int Duplicates,bool Changed,int ProvenanceAdded=0);

// This boundary owns no filesystem, shell, network or native-transfer API. A
// source path/URL/danger flag is inert historical data, never a capability.
internal static class DownloadHistoryStore
{
    internal const int MaxRecords=10000,MaxProvenancePerRecord=8,MaxProvenanceLinks=20000,MaxRetainedBytes=16*1024*1024;
    const string Revision="a4a389ea3bf009efff920c3c77e3fac751354f5f";
    static readonly UTF8Encoding Utf8=new(false,true);
    static readonly JsonSerializerOptions Canonical=new(){PropertyNamingPolicy=JsonNamingPolicy.CamelCase};
    static InvalidDataException Bad()=>new("Invalid or oversized imported download history");
    static IReadOnlyList<T> Frozen<T>(IEnumerable<T> values)=>Array.AsReadOnly(values.ToArray());
    static string Text(string? value,int maximum,bool required=false)
    {
        if(value==null||value.Length>maximum||(required&&string.IsNullOrWhiteSpace(value))||value.Any(char.IsControl))throw Bad();
        try{if(Utf8.GetByteCount(value)>maximum*4L)throw Bad();}catch(EncoderFallbackException){throw Bad();}return value;
    }

    internal static ChromiumDownloadMetadata CopyMetadata(ChromiumDownloadMetadata d)
    {
        if(d==null||d.SourceId==0||!System.Guid.TryParseExact(Text(d.Guid,36,true),"D",out var guid)||guid==System.Guid.Empty||d.ReceivedBytes<0||d.TotalBytes<0||d.State is not (0 or 1 or 2 or 4)||d.DangerType<0||d.DangerType>25||d.UrlChain==null||d.UrlChain.Count==0||d.UrlChain.Count>64||d.Slices==null||d.Slices.Count>1024||d.Omissions==null||d.Omissions.Count>69)throw Bad();
        Text(d.CurrentPath,32768);Text(d.TargetPath,32768);Text(d.HttpMethod,64);Text(d.ByExtensionId,4096);Text(d.ByExtensionName,4096);Text(d.ByWebAppId,4096);Text(d.Etag,4096);Text(d.LastModified,4096);Text(d.MimeType,4096);Text(d.OriginalMimeType,4096);
        // Raw source time integers remain exact. The raw model's ignored UTC
        // views can report null for sentinel/overflow without rewriting data.
        Text(d.HashBase64,44);if(d.HashBase64.Length!=0){byte[] hash;try{hash=Convert.FromBase64String(d.HashBase64);}catch(FormatException){throw Bad();}try{if(hash.Length!=32||Convert.ToBase64String(hash)!=d.HashBase64)throw Bad();}finally{CryptographicOperations.ZeroMemory(hash);}}
        var omissions=new List<DownloadMetadataOmission>();var omissionKeys=new HashSet<(DownloadMetadataField,int?)>();
        foreach(var o in d.Omissions){
            if(o==null||!Enum.IsDefined(o.Field)||!Enum.IsDefined(o.Reason)||o.OriginalByteLength<0||o.OriginalByteLength>128*1024||!omissionKeys.Add((o.Field,o.Index)))throw Bad();
            if(o.Field==DownloadMetadataField.UrlChain){if(o.Index==null||o.Index<0||o.Index>=d.UrlChain.Count)throw Bad();}else if(o.Index!=null)throw Bad();
            if(o.Field==DownloadMetadataField.EmbedderDownloadData){if(o.Reason!=DownloadMetadataOmissionReason.OpaqueEmbedderData)throw Bad();}
            else if(o.Reason is not (DownloadMetadataOmissionReason.CredentialBearingUrl or DownloadMetadataOmissionReason.InlineDataUrl)||o.OriginalByteLength==0)throw Bad();
            omissions.Add(o with{});
        }
        if(!omissionKeys.Contains((DownloadMetadataField.EmbedderDownloadData,null)))throw Bad();
        void Url(string? url,DownloadMetadataField field,int? index=null)
        {
            bool omitted=omissionKeys.Contains((field,index));
            if(url==null){if(!omitted)throw Bad();return;}if(omitted)throw Bad();Text(url,32768);
            if(url.Length!=0&&(!Uri.TryCreate(url,UriKind.Absolute,out _)||ImportDownloadUrlPolicy.OmissionReason(url)!=null))throw Bad();
        }
        Url(d.Referrer,DownloadMetadataField.Referrer);Url(d.SiteUrl,DownloadMetadataField.SiteUrl);Url(d.TabUrl,DownloadMetadataField.TabUrl);Url(d.TabReferrerUrl,DownloadMetadataField.TabReferrerUrl);
        var chain=new List<ChromiumDownloadUrlChain>();foreach(var c in d.UrlChain){if(c==null||c.Index!=chain.Count||chain.Count>=64)throw Bad();Url(c.Url,DownloadMetadataField.UrlChain,c.Index);chain.Add(c with{});}
        var slices=new List<ChromiumDownloadSlice>();long previous=-1;
        foreach(var s in d.Slices){if(s==null||s.Offset<0||s.ReceivedBytes<0||s.Offset<=previous||s.Offset>long.MaxValue-s.ReceivedBytes||slices.Count>=1024)throw Bad();previous=s.Offset;slices.Add(s with{});}
        return d with{UrlChain=Frozen(chain),Slices=Frozen(slices),Omissions=Frozen(omissions.OrderBy(o=>o.Field).ThenBy(o=>o.Index))};
    }
    internal static string Fingerprint(ChromiumDownloadMetadata data)
    {
        var d=CopyMetadata(data);using var stream=new MemoryStream();
        try{
            // Versioned length-prefixed binary prevents JSON escaping/formatting
            // or runtime encoder changes from changing persisted identities.
            using(var w=new BinaryWriter(stream,Utf8,true)){
                void S(string s){byte[] bytes=Utf8.GetBytes(s);try{w.Write(bytes.Length);w.Write(bytes);}finally{CryptographicOperations.ZeroMemory(bytes);}}
                void N(string? s){w.Write(s!=null);if(s!=null)S(s);}
                S("FluentWebKit.DownloadMetadata.v1");w.Write(d.SourceId);S(d.Guid);S(d.CurrentPath);S(d.TargetPath);
                w.Write(d.StartTimeMicroseconds);w.Write(d.EndTimeMicroseconds);w.Write(d.LastAccessTimeMicroseconds);w.Write(d.ReceivedBytes);w.Write(d.TotalBytes);w.Write(d.State);w.Write(d.DangerType);w.Write(d.InterruptReason);S(d.HashBase64);w.Write(d.Opened);w.Write(d.Transient);
                N(d.Referrer);N(d.SiteUrl);N(d.TabUrl);N(d.TabReferrerUrl);S(d.HttpMethod);S(d.ByExtensionId);S(d.ByExtensionName);S(d.ByWebAppId);S(d.Etag);S(d.LastModified);S(d.MimeType);S(d.OriginalMimeType);
                w.Write(d.UrlChain.Count);foreach(var c in d.UrlChain){w.Write(c.Index);N(c.Url);}w.Write(d.Slices.Count);foreach(var s in d.Slices){w.Write(s.Offset);w.Write(s.ReceivedBytes);w.Write(s.Finished);}
                w.Write(d.Omissions.Count);foreach(var o in d.Omissions){w.Write((int)o.Field);w.Write(o.Index.HasValue);if(o.Index is int index)w.Write(index);w.Write((int)o.Reason);w.Write(o.OriginalByteLength);}
                w.Flush();
            }
            return Convert.ToHexStringLower(SHA256.HashData(stream.GetBuffer().AsSpan(0,checked((int)stream.Length))));
        }finally{CryptographicOperations.ZeroMemory(stream.GetBuffer());}
    }
    static DownloadHistoryProvenance CopySource(DownloadHistoryProvenance p)
    {
        if(p==null||p.SourceBrowser is not ("Chrome" or "Edge")||p.SourceFileName!="History"||p.Bytes<512||p.Bytes>512L*1024*1024||p.HistoryVersion!=70||p.HistoryCompatibleVersion!=16||p.ChromiumRevision!=Revision||p.LastWriteUtc==DateTimeOffset.MinValue||p.CapturedUtc==DateTimeOffset.MinValue||p.CapturedUtc>DateTimeOffset.UtcNow.AddDays(1))throw Bad();
        Text(p.SourceProfile,1024,true);if(p.SourceProfile.IndexOfAny(['\\','/',':'])>=0)throw Bad();
        if(!Regex.IsMatch(Text(p.SHA256,64,true),@"\A[0-9a-f]{64}\z",RegexOptions.CultureInvariant)||!Regex.IsMatch(Text(p.FileIdentity,25,true),@"\A[0-9a-f]{8}:[0-9a-f]{16}\z",RegexOptions.CultureInvariant))throw Bad();
        return p with{LastWriteUtc=p.LastWriteUtc.ToUniversalTime(),CapturedUtc=p.CapturedUtc.ToUniversalTime()};
    }
    static string SourceKey(DownloadHistoryProvenance p)=>JsonSerializer.Serialize(p with{CapturedUtc=DateTimeOffset.MinValue},Canonical);
    static IReadOnlyList<DownloadHistoryProvenance> Sources(IReadOnlyList<DownloadHistoryProvenance> source,bool rejectDuplicates)
    {
        if(source==null||source.Count==0||source.Count>MaxProvenancePerRecord)throw Bad();var output=new List<DownloadHistoryProvenance>();var keys=new HashSet<string>(StringComparer.Ordinal);
        foreach(var s in source){var copy=CopySource(s);if(!keys.Add(SourceKey(copy))){if(rejectDuplicates)throw Bad();continue;}output.Add(copy);}
        return Frozen(output);
    }
    internal static IReadOnlyList<DownloadHistoryRecord> CopyRecords(IReadOnlyList<DownloadHistoryRecord> records,CancellationToken cancellation=default)
    {
        if(records==null||records.Count>MaxRecords)throw Bad();var ids=new HashSet<Guid>();var fingerprints=new HashSet<string>(StringComparer.Ordinal);var output=new List<DownloadHistoryRecord>();long bytes=0;int links=0,chains=0,slices=0;
        foreach(var r in records){
            cancellation.ThrowIfCancellationRequested();
            if(r==null||r.Id==System.Guid.Empty||!ids.Add(r.Id)||r.ImportedUtc==DateTimeOffset.MinValue||r.ImportedUtc>DateTimeOffset.UtcNow.AddDays(1))throw Bad();
            var data=CopyMetadata(r.Metadata);var fingerprint=Fingerprint(data);if(r.MetadataSHA256!=fingerprint||!fingerprints.Add(fingerprint))throw Bad();
            var copy=r with{Metadata=data,Provenance=Sources(r.Provenance,true),ImportedUtc=r.ImportedUtc.ToUniversalTime()};
            links+=copy.Provenance.Count;chains+=data.UrlChain.Count;slices+=data.Slices.Count;
            byte[] encoded=JsonSerializer.SerializeToUtf8Bytes(copy,Canonical);try{bytes+=encoded.Length;}finally{CryptographicOperations.ZeroMemory(encoded);}
            if(bytes>MaxRetainedBytes||links>MaxProvenanceLinks||chains>200000||slices>100000||output.Count>=MaxRecords)throw Bad();output.Add(copy);
        }
        return Frozen(output);
    }
    static int Size(DownloadHistoryRecord r)
    {
        byte[] bytes=JsonSerializer.SerializeToUtf8Bytes(r,Canonical);try{return bytes.Length;}finally{CryptographicOperations.ZeroMemory(bytes);}
    }
    internal static DownloadHistoryMerge Merge(DownloadHistorySnapshot current,IReadOnlyList<DownloadHistoryImportRecord> imports,CancellationToken cancellation)
    {
        if(imports==null||imports.Count>MaxRecords)throw Bad();if(imports.Count==0)return new(current,0,0,false);
        var records=current.Records.ToList();int existingRecords=records.Count;var indexes=records.Select((r,i)=>(r.MetadataSHA256,i)).ToDictionary(x=>x.MetadataSHA256,x=>x.i,StringComparer.Ordinal);int added=0,duplicates=0,provenanceAdded=0;bool changed=false;
        var sizes=records.Select(Size).ToList();long retained=sizes.Sum(n=>(long)n);int links=records.Sum(r=>r.Provenance.Count),chains=records.Sum(r=>r.Metadata.UrlChain.Count),slices=records.Sum(r=>r.Metadata.Slices.Count);
        foreach(var input in imports){
            cancellation.ThrowIfCancellationRequested();if(input==null)throw Bad();var data=CopyMetadata(input.Metadata);var hash=Fingerprint(data);var sources=Sources(input.Provenance,false);
            if(indexes.TryGetValue(hash,out int index)){
                duplicates++;var previous=records[index];var keys=previous.Provenance.Select(SourceKey).ToHashSet(StringComparer.Ordinal);var union=previous.Provenance.ToList();foreach(var source in sources)if(keys.Add(SourceKey(source)))union.Add(source);
                if(union.Count>MaxProvenancePerRecord)throw Bad();if(union.Count!=previous.Provenance.Count){var candidate=previous with{Provenance=Frozen(union)};int size=Size(candidate);retained+=size-sizes[index];links+=union.Count-previous.Provenance.Count;if(retained>MaxRetainedBytes||links>MaxProvenanceLinks)throw Bad();if(index<existingRecords)provenanceAdded+=union.Count-previous.Provenance.Count;records[index]=candidate;sizes[index]=size;changed=true;}
            }else{if(records.Count>=MaxRecords)throw Bad();var candidate=new DownloadHistoryRecord(System.Guid.NewGuid(),data,hash,DateTimeOffset.UtcNow,sources);int size=Size(candidate);retained+=size;links+=sources.Count;chains+=data.UrlChain.Count;slices+=data.Slices.Count;if(retained>MaxRetainedBytes||links>MaxProvenanceLinks||chains>200000||slices>100000)throw Bad();indexes.Add(hash,records.Count);records.Add(candidate);sizes.Add(size);added++;changed=true;}
        }
        cancellation.ThrowIfCancellationRequested();var next=changed?new DownloadHistorySnapshot(records,cancellation):current;cancellation.ThrowIfCancellationRequested();return new(next,added,duplicates,changed,provenanceAdded);
    }
}
