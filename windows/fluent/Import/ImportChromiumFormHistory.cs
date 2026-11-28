using System.Security.Cryptography;
using System.Text;

namespace SakerBrowser;

// Explicitly selected exact160/160 legacy reader. No source discovery, account
// export, schema161 fallback or active-profile opening is provided.
internal static class ImportChromiumFormHistory
{
    internal const string Revision="a733b5afbb3ba618844ff8876b89ad1a774b2f18";
    internal const int MaxSourceRows=20000;
    private static readonly UTF8Encoding Utf8=new(false,true);
    private static readonly SemaphoreSlim Readers=new(2,2);
    private sealed record Column(string Name,string Type,long NotNull,long PrimaryKey,string? Default=null);
    private sealed class Omitted(FormHistoryOmissionReason reason):Exception {internal FormHistoryOmissionReason Reason {get;}=reason;}
    private static InvalidDataException Bad()=>new("Unsupported Chromium Web Data160 form-history schema, encoding, size or storage type");

    internal static async Task<ChromiumFormHistoryPreview> ReadAsync(string path,FormHistoryDeclaredBrowser declaredBrowser,WindowsDataVault exactExpectedVault,CancellationToken cancellation=default)
    {
        ArgumentNullException.ThrowIfNull(exactExpectedVault);if(!Enum.IsDefined(declaredBrowser))throw new ArgumentException("Choose a declared source browser");
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(cancellation);deadline.CancelAfter(TimeSpan.FromSeconds(15));
        await Readers.WaitAsync(deadline.Token).ConfigureAwait(false);
        try{return await Task.Run(()=>ReadWorker(path,declaredBrowser,exactExpectedVault,deadline.Token),deadline.Token).ConfigureAwait(false);}
        finally{Readers.Release();}
    }
    private static ChromiumFormHistoryPreview ReadWorker(string path,FormHistoryDeclaredBrowser browser,WindowsDataVault expected,CancellationToken cancellation)
    {
        var inputs=new List<VaultFormValueInput>();
        try{
            using var memory=ImportPrivateSqliteMemory.Capture(path,cancellation,allowClosedCheckpointedWal:true,allowClosedEmptyRollbackJournal:true);
            RequireEncoding(memory);Shape(memory,"meta",[new("key","LONGVARCHAR",1,1),new("value","LONGVARCHAR",0,0)]);
            var version=false;var compatible=false;
            memory.Query("SELECT key,value FROM meta WHERE key IN ('version','last_compatible_version')",row=>{
                string key=Metadata(row,0,64),value=Metadata(row,1,32);if(value!="160")throw Bad();
                if(key=="version"&&!version)version=true;else if(key=="last_compatible_version"&&!compatible)compatible=true;else throw Bad();
            },3);
            if(!version||!compatible)throw Bad();
            Shape(memory,"autofill",[new("name","VARCHAR",0,1),new("value","VARCHAR",0,2),new("value_lower","VARCHAR",0,0),new("date_created","INTEGER",0,0,"0"),new("date_last_used","INTEGER",0,0,"0"),new("count","INTEGER",0,0,"1")]);
            var omissions=new Dictionary<(FormHistorySourceTable,FormHistoryOmissionReason),int>();
            void Omit(FormHistorySourceTable table,FormHistoryOmissionReason reason,int count=1){if(count>0)omissions[(table,reason)]=checked(omissions.GetValueOrDefault((table,reason))+count);}
            if(TableExists(memory,"autocomplete")){
                Shape(memory,"autocomplete",[new("name","VARCHAR",0,1),new("label","VARCHAR",0,2),new("label_normalized","VARCHAR",0,0),new("value","VARCHAR",0,3),new("value_lower","VARCHAR",0,0),new("date_created","INTEGER",0,0,"0"),new("date_last_used","INTEGER",0,0,"0"),new("count","INTEGER",0,0,"1")]);
                var count=-1L;memory.Query("SELECT count(*) FROM (SELECT 1 FROM autocomplete LIMIT 20001)",row=>count=row.Integer(0),1);if(count<0||count>MaxSourceRows)throw Bad();
                Omit(FormHistorySourceTable.LabelSensitiveAutocomplete,FormHistoryOmissionReason.LabelContextUnsupported,(int)count);
            }
            var captured=memory.SourceProvenance;var receipt=new FormHistorySourceReceipt(browser,160,160,Revision,captured.SHA256,captured.Bytes,captured.CapturedUtc,captured.ClosedWalHeaderNormalized,captured.ClosedEmptyRollbackJournal);
            var provenance=$"Declared {browser}; Chromium Web Data160 legacy-autofill; sha256={captured.SHA256}";
            if(captured.ClosedEmptyRollbackJournal is {} journal)provenance+=$"; stable empty rollback-journal retained; id={journal.FileIdentity}; bytes=0; sha256={journal.SHA256}";
            var rows=0;long retained=0;
            memory.Query("SELECT name,value,value_lower,date_created,date_last_used,count,typeof(name),typeof(value),typeof(value_lower),typeof(date_created),typeof(date_last_used),typeof(count) FROM autofill ORDER BY name,value LIMIT 20001",row=>{
                cancellation.ThrowIfCancellationRequested();if(++rows>MaxSourceRows)throw Bad();byte[]? name=null,value=null,lower=null;
                try{
                    for(var i=0;i<6;i++){if(row.IsNull(i))throw new Omitted(FormHistoryOmissionReason.RequiredNull);var type=Metadata(row,6+i,16);if(type!=(i<3?"text":"integer"))throw new Omitted(FormHistoryOmissionReason.StorageClass);}
                    name=Cell(row,0,2048,FormHistoryOmissionReason.FieldKey);value=Cell(row,1,16384,FormHistoryOmissionReason.Value);lower=Cell(row,2,65536,FormHistoryOmissionReason.DerivedValue);
                    string field;try{field=Utf8.GetString(name);FormValuePayload.FieldKey(field);}catch(Exception error) when(error is ArgumentException){throw new Omitted(FormHistoryOmissionReason.FieldKey);}
                    ValidateValue(value,FormHistoryOmissionReason.Value);ValidateValue(lower,FormHistoryOmissionReason.DerivedValue);
                    var created=Date(row.Integer(3));var used=Date(row.Integer(4));
                    var count=row.Integer(5);if(count<1||count>int.MaxValue)throw new Omitted(FormHistoryOmissionReason.UseCount);
                    if(inputs.Count>=WindowsDataVault.MaxFormValues || (retained+=value.Length)>19*1024*1024)throw new VaultDataException("Form-history batch exceeds the destination record or byte quota");
                    inputs.Add(new VaultFormValueInput(field,value,null,created,used,count,provenance));
                }catch(Omitted omitted){Omit(FormHistorySourceTable.LegacyAutofill,omitted.Reason);}
                finally{foreach(var bytes in new[]{name,value,lower})if(bytes!=null)CryptographicOperations.ZeroMemory(bytes);}
            },MaxSourceRows+1);
            // This synchronous worker keeps its deny-write/delete capture held
            // while separate bounded vault workers prepare one encrypted result.
            // No worker-confined connection or plaintext input reaches the UI.
            var prepared=expected.PrepareFormValueImportAsync(inputs,cancellation).GetAwaiter().GetResult();
            cancellation.ThrowIfCancellationRequested();memory.VerifySourceUnchanged();
            var warnings=new List<string>{"Only exact Web Data160/160 ordinary legacy form history is read. The declared browser is descriptive, not verified vendor provenance. Source origin is unknown; later fill still needs explicit one-use consent.","Exact destination duplicates retain their existing source dates, usage count and provenance. Counts are never summed and newer source metadata does not overwrite existing records."};
            if(omissions.ContainsKey((FormHistorySourceTable.LabelSensitiveAutocomplete,FormHistoryOmissionReason.LabelContextUnsupported)))warnings.Add("Label-sensitive autocomplete records were counted separately and omitted. Their label context is not retained; legacy entries do not make this a complete form-history import.");
            if(captured.ClosedWalHeaderNormalized)warnings.Add("A stable closed WAL-header source without sidecars was captured; only private memory-image journal flags were normalized.");
            if(captured.ClosedEmptyRollbackJournalCaptured)warnings.Add("A stable empty rollback-journal companion was retained with the closed rollback-header source. Both files stayed unchanged and held against writes/deletion; no journal was removed or checkpointed. Empty size does not establish the configured journal mode or database integrity. Nonempty journals and all WAL/SHM companions remain unsupported.");
            var result=new ChromiumFormHistoryPreview(expected,prepared,receipt,rows,inputs.Count,omissions.OrderBy(pair=>pair.Key.Item1).ThenBy(pair=>pair.Key.Item2).Select(pair=>new FormHistoryOmissionCount(pair.Key.Item1,pair.Key.Item2,pair.Value)).ToArray(),warnings);
            // Dispose before returning the count-only ciphertext preparation.
            foreach(var input in inputs)input.Dispose();inputs.Clear();return result;
        }finally{foreach(var input in inputs)input.Dispose();}
    }
    private static byte[] Cell(ImportPrivateSqliteMemory.Row row,int column,int maximum,FormHistoryOmissionReason reason)
    {try{return row.Bytes(column,maximum);}catch(InvalidDataException){throw new Omitted(reason);}}
    private static void ValidateValue(byte[] value,FormHistoryOmissionReason reason)
    {try{if(value.Contains((byte)0))throw new Omitted(reason);Utf8.GetCharCount(value);}catch(DecoderFallbackException){throw new Omitted(reason);}}
    // Source clocks are metadata, not a present-time or chronology policy.
    // Preserve every representable nonzero Unix second independently; zero alone
    // is the source unknown sentinel. Storage classes are checked before this.
    private static DateTimeOffset? Date(long seconds)
    {if(seconds==0)return null;try{return DateTimeOffset.FromUnixTimeSeconds(seconds);}catch(ArgumentOutOfRangeException){throw new Omitted(FormHistoryOmissionReason.Date);}}
    private static string Metadata(ImportPrivateSqliteMemory.Row row,int column,int maximum)
    {if(row.IsNull(column))throw Bad();var bytes=row.Bytes(column,maximum*4);try{var text=Utf8.GetString(bytes);if(text.Length>maximum||text.Contains('\0'))throw Bad();return text;}catch(DecoderFallbackException){throw Bad();}finally{CryptographicOperations.ZeroMemory(bytes);}}
    private static void RequireEncoding(ImportPrivateSqliteMemory memory)
    {var valid=false;memory.Query("PRAGMA encoding",row=>valid=Metadata(row,0,16)=="UTF-8",1);if(!valid)throw Bad();}
    private static bool TableExists(ImportPrivateSqliteMemory memory,string table)
    {
        if(table is not ("meta" or "autofill" or "autocomplete"))throw Bad();var found=false;
        memory.Query("SELECT type,tbl_name,rootpage FROM sqlite_schema WHERE name='"+table+"'",row=>{if(found||Metadata(row,0,16)!="table"||Metadata(row,1,128)!=table||row.Integer(2)<=0)throw Bad();found=true;},2);
        if(found){var ordinary=false;memory.Query("PRAGMA table_list('"+table+"')",row=>{if(ordinary||Metadata(row,0,16)!="main"||Metadata(row,1,128)!=table||Metadata(row,2,16)!="table")throw Bad();ordinary=true;},2);if(!ordinary)throw Bad();}return found;
    }
    private static void Shape(ImportPrivateSqliteMemory memory,string table,Column[] expected)
    {
        if(!TableExists(memory,table))throw Bad();var count=0;
        memory.Query("PRAGMA table_xinfo('"+table+"')",row=>{
            if(count>=expected.Length)throw Bad();var col=expected[count];
            if(row.Integer(0)!=count||Metadata(row,1,128)!=col.Name||Metadata(row,2,128)!=col.Type||row.Integer(3)!=col.NotNull||row.Integer(5)!=col.PrimaryKey||row.Integer(6)!=0)throw Bad();
            if(col.Default==null?!row.IsNull(4):row.IsNull(4)||Metadata(row,4,32)!=col.Default)throw Bad();count++;
        },expected.Length+1);if(count!=expected.Length)throw Bad();
    }
}
