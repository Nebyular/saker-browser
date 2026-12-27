using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SakerBrowser;

// Exact pinned History70/compatible16 reader. No upstream QueryDownloads call:
// that routine repairs/deletes source records. All SQL here is fixed READONLY
// against one held private image; imported file paths are never used for IO.
internal static class ImportDownloadChromium
{
    internal const string Revision="a4a389ea3bf009efff920c3c77e3fac751354f5f";
    internal const int MaxRecords=10000,MaxChains=200000,MaxSlices=100000,MaxRetainedBytes=16*1024*1024;
    private static readonly UTF8Encoding Utf8=new(false,true);
    private static readonly JsonSerializerOptions RetainedJson=new(){PropertyNamingPolicy=JsonNamingPolicy.CamelCase};
    private sealed class Candidate(ChromiumDownloadMetadata metadata)
    {internal ChromiumDownloadMetadata Metadata=metadata;internal List<ChromiumDownloadUrlChain> Chains=[];internal List<ChromiumDownloadSlice> Slices=[];internal List<DownloadMetadataOmission> Omissions=metadata.Omissions.ToList();}
    internal static DownloadHistoryImportSnapshot Read(string historyPath,string sourceBrowser,CancellationToken cancellation=default)
        =>ReadCombined(historyPath,sourceBrowser,false,cancellation);
    internal static DownloadHistoryImportSnapshot ReadCombined(string historyPath,string sourceBrowser,bool includeVisits,CancellationToken cancellation=default)
    {
        if(sourceBrowser is not ("Chrome" or "Edge"))throw new ArgumentException("Choose Chrome or Edge explicitly");
        var path=ImportFiles.Validate(historyPath);if(Path.GetFileName(path)!="History")throw new InvalidDataException("Choose the selected profile's History database");
        var profile=Path.GetFileName(Path.GetDirectoryName(path)!);if(string.IsNullOrWhiteSpace(profile)||profile.Length>1024||profile.Any(char.IsControl))throw Invalid();
        using var memory=ImportPrivateSqliteMemory.CaptureHistory(path,cancellation,allowClosedCheckpointedWal:true);
        Schema(memory);
        var p=memory.SourceProvenance;
        var provenance=new DownloadHistoryProvenance(sourceBrowser,profile,p.SourceFileName,p.SHA256,p.Bytes,p.LastWriteUtc,p.CapturedUtc,p.FileIdentity,p.ClosedWalHeaderNormalized,70,16,Revision);
        var rows=new Dictionary<uint,Candidate>();long retained=0;int omissionCount=0;
        void Charge(long bytes){retained=checked(retained+bytes);if(retained>MaxRetainedBytes)throw new InvalidDataException("Download history exceeds its 16 MiB retained metadata limit");}
        memory.Query("SELECT id,guid,current_path,target_path,start_time,end_time,last_access_time,received_bytes,total_bytes,state,danger_type,interrupt_reason,hash,opened,transient,referrer,site_url,tab_url,tab_referrer_url,http_method,by_ext_id,by_ext_name,by_web_app_id,etag,last_modified,mime_type,original_mime_type,typeof(embedder_download_data),length(CAST(embedder_download_data AS BLOB)) FROM downloads ORDER BY id LIMIT 10001",row=>{
            cancellation.ThrowIfCancellationRequested();var id=Id(row.Integer(0));if(rows.Count>=MaxRecords||rows.ContainsKey(id))throw Invalid();
            var guid=Text(row,1,36);if(!System.Guid.TryParseExact(guid,"D",out var parsedGuid)||parsedGuid==System.Guid.Empty)throw Invalid();
            var received=row.Integer(7);var total=row.Integer(8);var state=Int(row.Integer(9));var danger=Int(row.Integer(10));if(received<0||total<0||state is not (0 or 1 or 2 or 4)||danger is <0 or >25)throw Invalid();
            var omissions=new List<DownloadMetadataOmission>();
            string? Url(int column,DownloadMetadataField field){var value=Text(row,column,32768);var reason=ImportDownloadUrlPolicy.OmissionReason(value);if(reason!=null){omissions.Add(new(field,null,reason.Value,Utf8.GetByteCount(value)));return null;}if(value.Length!=0&&!Uri.TryCreate(value,UriKind.Absolute,out _))throw Invalid();return value;}
            if(Text(row,27,8)!="text")throw Invalid();var opaque=row.Integer(28);if(opaque<0||opaque>128*1024)throw new InvalidDataException("Opaque download metadata exceeds its omission limit");
            omissions.Add(new(DownloadMetadataField.EmbedderDownloadData,null,DownloadMetadataOmissionReason.OpaqueEmbedderData,(int)opaque));
            if(row.IsNull(12))throw Invalid();var hash=row.Bytes(12,32,4);string encoded;try{if(hash.Length is not (0 or 32))throw Invalid();encoded=Convert.ToBase64String(hash);}finally{CryptographicOperations.ZeroMemory(hash);}
            var data=new ChromiumDownloadMetadata(id,guid,Text(row,2,32768),Text(row,3,32768),row.Integer(4),row.Integer(5),row.Integer(6),received,total,state,danger,Int(row.Integer(11)),encoded,Bool(row.Integer(13)),Bool(row.Integer(14)),Url(15,DownloadMetadataField.Referrer),Url(16,DownloadMetadataField.SiteUrl),Url(17,DownloadMetadataField.TabUrl),Url(18,DownloadMetadataField.TabReferrerUrl),Text(row,19,64),Text(row,20,4096),Text(row,21,4096),Text(row,22,4096),Text(row,23,4096),Text(row,24,4096),Text(row,25,4096),Text(row,26,4096),[],[],Array.AsReadOnly(omissions.ToArray()));
            foreach(var text in new[]{data.Guid,data.CurrentPath,data.TargetPath,data.HashBase64,data.Referrer,data.SiteUrl,data.TabUrl,data.TabReferrerUrl,data.HttpMethod,data.ByExtensionId,data.ByExtensionName,data.ByWebAppId,data.Etag,data.LastModified,data.MimeType,data.OriginalMimeType})if(text!=null)Charge(Utf8.GetByteCount(text));Charge(128+data.Omissions.Count*32);rows.Add(id,new(data));
        },MaxRecords+1);
        memory.Query("SELECT id,chain_index,url FROM downloads_url_chains ORDER BY id,chain_index LIMIT 200001",row=>{
            cancellation.ThrowIfCancellationRequested();var id=Id(row.Integer(0));if(!rows.TryGetValue(id,out var target))throw new InvalidDataException("Orphan download URL chain");var index=row.Integer(1);if(index!=target.Chains.Count||target.Chains.Count>=64)throw new InvalidDataException("Download URL chains must be contiguous and bounded");
            var value=Text(row,2,32768);if(value.Length==0)throw Invalid();var reason=ImportDownloadUrlPolicy.OmissionReason(value);
            if(reason!=null){target.Omissions.Add(new(DownloadMetadataField.UrlChain,(int)index,reason.Value,Utf8.GetByteCount(value)));value=null;Charge(64);}
            else if(!Uri.TryCreate(value,UriKind.Absolute,out _))throw Invalid();
            else Charge(Utf8.GetByteCount(value)+32);
            target.Chains.Add(new((int)index,value));
        },MaxChains);
        memory.Query("SELECT download_id,offset,received_bytes,finished FROM downloads_slices ORDER BY download_id,offset LIMIT 100001",row=>{
            cancellation.ThrowIfCancellationRequested();var id=Id(row.Integer(0));if(!rows.TryGetValue(id,out var target))throw new InvalidDataException("Orphan download slice");var offset=row.Integer(1);var received=row.Integer(2);
            if(target.Slices.Count>=1024||offset<0||received<0||offset>long.MaxValue-received||target.Slices.Count!=0&&offset<=target.Slices[^1].Offset)throw Invalid();Charge(48);target.Slices.Add(new(offset,received,Bool(row.Integer(3))));
        },MaxSlices);
        var records=new List<DownloadHistoryImportRecord>();using var encodedSize=new MetadataSizeStream();
        foreach(var row in rows.Values){
            cancellation.ThrowIfCancellationRequested();if(row.Chains.Count==0)throw new InvalidDataException("Download has no URL chain; source data was not repaired");
            var data=row.Metadata with{UrlChain=Array.AsReadOnly(row.Chains.ToArray()),Slices=Array.AsReadOnly(row.Slices.ToArray()),Omissions=Array.AsReadOnly(row.Omissions.OrderBy(o=>o.Field).ThenBy(o=>o.Index).ToArray())};
            var record=new DownloadHistoryImportRecord(data,Array.AsReadOnly(new[]{provenance}));JsonSerializer.Serialize(encodedSize,record,RetainedJson);
            omissionCount+=data.Omissions.Count;records.Add(record);
        }
        var skipped=0;var visits=includeVisits?ImportSqlite.ReadChromium(memory,cancellation,out skipped):new List<ProfileImportVisit>();
        memory.VerifySourceUnchanged();
        var warnings=new List<string>{"This is only a list of past downloads. The files aren't copied, opened, checked or resumed. The other browser's status and warnings don't tell you whether a file is safe or still there.","The other browser's internal download data is left out, and only its size is recorded. Addresses that contain sign-in details or the file's own data are left out too, so this isn't a complete copy."};
        warnings.Add($"Found {records.Count} download records, with {omissionCount} fields left out. The file locations and addresses that remain may contain private details.");
        if(memory.ClosedWalHeaderNormalized)warnings.Add("Saker read a private copy of the database, and the original isn't changed. It refuses one that the other browser is still using or left temporary files beside.");
        return new(Array.AsReadOnly(records.ToArray()),Array.AsReadOnly(visits.ToArray()),skipped,provenance,Array.AsReadOnly(warnings.ToArray()),omissionCount);
    }
    private static InvalidDataException Invalid()=>new("Unsupported or malformed Chromium History70 download metadata");
    private static uint Id(long value){if(value<=0||value>uint.MaxValue)throw Invalid();return (uint)value;}
    private static int Int(long value){if(value<int.MinValue||value>int.MaxValue)throw Invalid();return (int)value;}
    private static bool Bool(long value)=>value switch{0=>false,1=>true,_=>throw Invalid()};
    private static string Text(ImportPrivateSqliteMemory.Row row,int column,int maximum)
    {
        if(row.IsNull(column))throw Invalid();var bytes=row.Bytes(column,checked(maximum*4));try{var text=Utf8.GetString(bytes);if(text.Length>maximum||text.Any(char.IsControl))throw Invalid();return text;}finally{CryptographicOperations.ZeroMemory(bytes);}
    }
    private sealed record Column(string Name,string Type,long NotNull,long PrimaryKey);
    private sealed class MetadataSizeStream:Stream
    {
        long length;public override bool CanRead=>false;public override bool CanSeek=>false;public override bool CanWrite=>true;public override long Length=>length;public override long Position{get=>length;set=>throw new NotSupportedException();}
        public override void Write(byte[] buffer,int offset,int count)=>Write(buffer.AsSpan(offset,count));
        public override void Write(ReadOnlySpan<byte> buffer){length=checked(length+buffer.Length);if(length>MaxRetainedBytes)throw new InvalidDataException("Download history exceeds its 16 MiB serialized metadata limit");}
        public override void Flush(){}public override int Read(byte[] buffer,int offset,int count)=>throw new NotSupportedException();public override long Seek(long offset,SeekOrigin origin)=>throw new NotSupportedException();public override void SetLength(long value)=>throw new NotSupportedException();
    }
    private static void Shape(ImportPrivateSqliteMemory memory,string table,Column[] columns)
    {
        if(table is not ("meta" or "downloads" or "downloads_url_chains" or "downloads_slices"))throw Invalid();var found=false;
        memory.Query("SELECT type,sql FROM sqlite_schema WHERE name='"+table+"'",row=>{var type=Text(row,0,32);var bytes=row.Bytes(1,65536);try{var sql=Utf8.GetString(bytes);if(found||type!="table"||sql.Length==0||sql.Contains('\0')||sql.Contains("VIRTUAL",StringComparison.OrdinalIgnoreCase))throw Invalid();found=true;}finally{CryptographicOperations.ZeroMemory(bytes);}},1);if(!found)throw Invalid();
        // Explicit SELECT columns make migrated physical column order irrelevant.
        var expected=columns.ToDictionary(c=>c.Name,StringComparer.Ordinal);var seen=new HashSet<string>(StringComparer.Ordinal);
        memory.Query("PRAGMA table_xinfo('"+table+"')",row=>{var name=Text(row,1,128);var type=Text(row,2,128);if(!expected.TryGetValue(name,out var c)||!seen.Add(name)||!string.Equals(type,c.Type,StringComparison.OrdinalIgnoreCase)||row.Integer(3)!=c.NotNull||row.Integer(5)!=c.PrimaryKey||row.Integer(6)!=0)throw Invalid();},columns.Length+1);if(seen.Count!=columns.Length)throw Invalid();
    }
    private static void Schema(ImportPrivateSqliteMemory memory)
    {
        Shape(memory,"meta",[new("key","LONGVARCHAR",1,1),new("value","LONGVARCHAR",0,0)]);
        Shape(memory,"downloads",[new("id","INTEGER",0,1),new("guid","VARCHAR",1,0),new("current_path","LONGVARCHAR",1,0),new("target_path","LONGVARCHAR",1,0),new("start_time","INTEGER",1,0),new("received_bytes","INTEGER",1,0),new("total_bytes","INTEGER",1,0),new("state","INTEGER",1,0),new("danger_type","INTEGER",1,0),new("interrupt_reason","INTEGER",1,0),new("hash","BLOB",1,0),new("end_time","INTEGER",1,0),new("opened","INTEGER",1,0),new("last_access_time","INTEGER",1,0),new("transient","INTEGER",1,0),new("referrer","VARCHAR",1,0),new("site_url","VARCHAR",1,0),new("embedder_download_data","VARCHAR",1,0),new("tab_url","VARCHAR",1,0),new("tab_referrer_url","VARCHAR",1,0),new("http_method","VARCHAR",1,0),new("by_ext_id","VARCHAR",1,0),new("by_ext_name","VARCHAR",1,0),new("by_web_app_id","VARCHAR",1,0),new("etag","VARCHAR",1,0),new("last_modified","VARCHAR",1,0),new("mime_type","VARCHAR(255)",1,0),new("original_mime_type","VARCHAR(255)",1,0)]);
        Shape(memory,"downloads_url_chains",[new("id","INTEGER",1,1),new("chain_index","INTEGER",1,2),new("url","LONGVARCHAR",1,0)]);
        Shape(memory,"downloads_slices",[new("download_id","INTEGER",1,1),new("offset","INTEGER",1,2),new("received_bytes","INTEGER",1,0),new("finished","INTEGER",1,0)]);
        bool version=false,compatible=false;memory.Query("SELECT key,value FROM meta WHERE key IN ('version','last_compatible_version')",row=>{var key=Text(row,0,32);var value=Text(row,1,32);if(key=="version"){if(version||value!="70")throw Invalid();version=true;}else if(key=="last_compatible_version"){if(compatible||value!="16")throw Invalid();compatible=true;}else throw Invalid();},2);if(!version||!compatible)throw Invalid();
    }
}
