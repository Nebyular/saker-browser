using System.Security.Cryptography;
using System.Text;

namespace SakerBrowser;

internal enum SearchEngineOmissionReason { Builtin, PolicyOrRegulatory, Post, Encoding, Template }
internal sealed record SearchEngineOmission(long RowId,SearchEngineOmissionReason Reason);
internal sealed record SearchEngineImportPreview(IReadOnlyList<SearchEngineImportRecord> Records,IReadOnlyList<SearchEngineOmission> Omissions,IReadOnlyList<string> Warnings);

// Exact ordinary Web Data160 plaintext route, separate from contact161 and
// Preferences. The encrypted url_hash is neither selected nor authenticated.
internal static class ImportCustomSearchChromium
{
    static readonly UTF8Encoding Utf8=new(false,true);
    static InvalidDataException Bad()=>new("Unsupported Chromium Web Data160 search schema, storage type or size");
    internal static SearchEngineImportPreview Read(string path,CancellationToken cancellation=default)
    {
        using var memory=ImportPrivateSqliteMemory.Capture(path,cancellation,allowClosedCheckpointedWal:true);
        Shape(memory,"meta",[new("key","LONGVARCHAR",1,1),new("value","LONGVARCHAR",0,0)]);
        Shape(memory,"keywords",[
            new("id","INTEGER",0,1),new("short_name","VARCHAR",1,0),new("keyword","VARCHAR",1,0),new("favicon_url","VARCHAR",1,0),new("url","VARCHAR",1,0),
            new("safe_for_autoreplace","INTEGER",0,0),new("originating_url","VARCHAR",0,0),new("date_created","INTEGER",0,0),new("usage_count","INTEGER",0,0),new("input_encodings","VARCHAR",0,0),new("suggest_url","VARCHAR",0,0),new("prepopulate_id","INTEGER",0,0),new("created_by_policy","INTEGER",0,0),new("last_modified","INTEGER",0,0),new("sync_guid","VARCHAR",0,0),new("alternate_urls","VARCHAR",0,0),new("image_url","VARCHAR",0,0),new("search_url_post_params","VARCHAR",0,0),new("suggest_url_post_params","VARCHAR",0,0),new("image_url_post_params","VARCHAR",0,0),new("new_tab_url","VARCHAR",0,0),new("last_visited","INTEGER",0,0),new("created_from_play_api","INTEGER",0,0),new("is_active","INTEGER",0,0),new("starter_pack_id","INTEGER",0,0),new("enforced_by_policy","INTEGER",0,0),new("featured_by_policy","INTEGER",0,0),new("url_hash","BLOB",0,0)]);
        var version=false;var compatible=false;
        memory.Query("SELECT key,value FROM meta WHERE key IN ('version','last_compatible_version')",row=>{
            string key=Text(row,0,64),value=Text(row,1,32);if(value!="160")throw Bad();
            if(key=="version"){if(version)throw Bad();version=true;}else if(key=="last_compatible_version"){if(compatible)throw Bad();compatible=true;}else throw Bad();
        },3);
        if(!version||!compatible)throw Bad();
        var records=new List<SearchEngineImportRecord>();var omissions=new List<SearchEngineOmission>();var ids=new HashSet<long>();long retained=0;int count=0;
        var provenance=memory.SourceProvenance;
        memory.Query("SELECT id,short_name,keyword,url,input_encodings,search_url_post_params,prepopulate_id,created_by_policy,created_from_play_api,starter_pack_id,enforced_by_policy,featured_by_policy FROM keywords ORDER BY id LIMIT 10001",row=>{
            cancellation.ThrowIfCancellationRequested();if(++count>SearchEngineRegistry.MaxSourceRows)throw Bad();
            long id=row.Integer(0);if(id<=0||!ids.Add(id))throw Bad();
            string name=Text(row,1,512),keyword=Text(row,2,128),url=Text(row,3,8192),encoding=Text(row,4,1024,true),post=Text(row,5,8192,true);
            SearchEngineRegistry.Text(name,512);SearchEngineRegistry.Text(keyword,128);if(keyword.Any(char.IsWhiteSpace))throw Bad();
            long builtin=row.Integer(6),policy=row.Integer(7),play=row.Integer(8),starter=row.Integer(9),enforced=row.Integer(10),featured=row.Integer(11);
            if(builtin<0||starter<0||policy is <0 or >1||play is <0 or >1||enforced is <0 or >1||featured is <0 or >1)throw Bad();
            retained+=name.Length*2L+keyword.Length*2L+url.Length*2L+encoding.Length*2L+post.Length*2L+256;if(retained>16*1024*1024)throw Bad();
            void Omit(SearchEngineOmissionReason reason)=>omissions.Add(new(id,reason));
            if(builtin!=0){Omit(SearchEngineOmissionReason.Builtin);return;}
            if(policy!=0||play!=0||starter!=0||enforced!=0||featured!=0){Omit(SearchEngineOmissionReason.PolicyOrRegulatory);return;}
            if(post!=""){Omit(SearchEngineOmissionReason.Post);return;}
            var encodings=encoding.Split(';');if(!encodings.Any(e=>e!="")||encodings.Any(e=>e!=""&&!e.Equals("UTF-8",StringComparison.OrdinalIgnoreCase))){Omit(SearchEngineOmissionReason.Encoding);return;}
            string template;try{template=SearchTemplate.Canonicalize(url);}catch(InvalidDataException){Omit(SearchEngineOmissionReason.Template);return;}
            var citation=new SearchEngineCitation(160,SearchEngineRegistry.ChromiumRevision,"Chromium (unverified)",provenance.SourceFileName,provenance.SHA256,provenance.Bytes,id,name,provenance.FileIdentity,provenance.LastWriteUtc,provenance.CapturedUtc,provenance.ClosedWalHeaderNormalized);
            records.Add(new(new(name,keyword,template),Array.AsReadOnly(new[]{citation})));
        },10001);
        var copied=SearchEngineRegistry.CopyImports(records);memory.VerifySourceUnchanged();
        var warnings=new List<string>{"Saved custom search definitions from an explicitly selected Web Data160 plaintext snapshot. Origin and encrypted row hashes are unverified; this does not establish the source browser's active/default, account, extension or policy state. Import leaves your search selection unchanged. Choose imported engines in Settings for future submitted HTTPS GET searches. Fixed template text may include personal tokens; review the full endpoint. No import-time network requests are made."};
        if(memory.ClosedWalHeaderNormalized)warnings.Add("A stable closed WAL-header snapshot was captured without sidecars. Only the private memory image journal flags were normalized; live or sidecar-bearing sources are refused.");
        return new(copied,Array.AsReadOnly(omissions.ToArray()),Array.AsReadOnly(warnings.ToArray()));
    }
    static string Text(ImportPrivateSqliteMemory.Row row,int column,int limit,bool nullable=false,bool allowControls=false)
    {
        if(row.IsNull(column)&&!nullable)throw Bad();var bytes=row.Bytes(column,checked(limit*4));
        try{string value;try{value=Utf8.GetString(bytes);}catch(DecoderFallbackException){throw Bad();}if(value.Length>limit||(!allowControls&&value.Any(char.IsControl)))throw Bad();return value;}finally{CryptographicOperations.ZeroMemory(bytes);}
    }
    sealed record Column(string Name,string Type,long NotNull,long PrimaryKey);
    static void Shape(ImportPrivateSqliteMemory memory,string table,Column[] columns)
    {
        if(table is not ("meta" or "keywords"))throw Bad();bool found=false;
        memory.Query("SELECT type,sql FROM sqlite_schema WHERE name='"+table+"'",row=>{string type=Text(row,0,32),sql=Text(row,1,65536,allowControls:true);if(found||type!="table"||sql.Length==0||sql.Contains("VIRTUAL",StringComparison.OrdinalIgnoreCase))throw Bad();found=true;},2);if(!found)throw Bad();
        var expected=columns.ToDictionary(c=>c.Name,StringComparer.Ordinal);var seen=new HashSet<string>(StringComparer.Ordinal);
        memory.Query("PRAGMA table_xinfo('"+table+"')",row=>{string name=Text(row,1,128),type=Text(row,2,128);if(!expected.TryGetValue(name,out var col)||!seen.Add(name)||type!=col.Type||row.Integer(3)!=col.NotNull||row.Integer(5)!=col.PrimaryKey||row.Integer(6)!=0)throw Bad();},columns.Length+1);
        if(seen.Count!=columns.Length)throw Bad();
    }
}
