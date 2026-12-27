using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;

namespace SakerBrowser;

// Pinned Chromium WebDatabase161 adapter. No browser keys, encrypted card data,
// generic form history, source migrations, or SQL supplied by the file are used.
internal static class ImportAddressChromium
{
    private const int MaxPayloadBytes=16*1024*1024,MaxTokens=200000;
    private sealed class Contact(Guid id,List<AddressPropertyInput> properties,DateTimeOffset? modified)
    {internal readonly Guid Id=id;internal readonly List<AddressPropertyInput> Properties=properties;internal readonly HashSet<long> Types=[];internal readonly DateTimeOffset? Modified=modified;}
    internal static AddressImportBatch Read(string webDataPath,string sourceBrowser,CancellationToken cancellation=default,bool allowClosedCheckpointedWal=false)
    {
        if(sourceBrowser is not ("Chrome" or "Edge"))throw new ArgumentException("Choose an explicitly supported source browser");
        using var memory=ImportPrivateSqliteMemory.Capture(webDataPath,cancellation,allowClosedCheckpointedWal);var contacts=new Dictionary<Guid,Contact>();var records=new List<AddressRecordInput>();var warnings=new List<string>();long aggregate=0;
        void Add(Contact contact,AddressPropertyInput property){try{var copy=property.Capture();try{aggregate+=copy.Length;if(aggregate>MaxPayloadBytes || contact.Properties.Count>=256)throw new InvalidDataException("Address payload exceeds its aggregate or per-record limit");}finally{CryptographicOperations.ZeroMemory(copy);}contact.Properties.Add(property);}catch{property.Dispose();throw;}}
        try{
            Shape(memory,"meta",[new("key","LONGVARCHAR",1,1),new("value","LONGVARCHAR",0,0)]);
            Shape(memory,"addresses",[new("guid","VARCHAR",0,1),new("use_count","INTEGER",1,0),new("use_date","INTEGER",1,0),new("date_modified","INTEGER",1,0),new("language_code","VARCHAR",0,0),new("label","VARCHAR",0,0),new("initial_creator_id","INTEGER",0,0),new("record_type","INTEGER",0,0)]);
            Shape(memory,"address_type_tokens",[new("guid","VARCHAR",0,1),new("type","INTEGER",0,2),new("value","VARCHAR",0,0),new("verification_status","INTEGER",0,0),new("observations","BLOB",0,0)]);
            var version=false;var compatible=false;
            memory.Query("SELECT key,value FROM meta WHERE key IN ('version','last_compatible_version')",row=>{var key=row.Bytes(0,64);var value=row.Bytes(1,32);try{if(key.AsSpan().SequenceEqual("version"u8)){if(version || !value.AsSpan().SequenceEqual("161"u8))throw Invalid();version=true;}else if(key.AsSpan().SequenceEqual("last_compatible_version"u8)){if(compatible || !value.AsSpan().SequenceEqual("160"u8))throw Invalid();compatible=true;}else throw Invalid();}finally{CryptographicOperations.ZeroMemory(key);CryptographicOperations.ZeroMemory(value);}},2);
            if(!version||!compatible)throw Invalid();
            memory.Query("SELECT guid,use_count,use_date,date_modified,language_code,label,initial_creator_id,record_type FROM addresses ORDER BY guid",row=>{
                cancellation.ThrowIfCancellationRequested();byte[] guid=[],language=[],label=[];
                try{
                    guid=row.Bytes(0,36);language=row.Bytes(4,4096);label=row.Bytes(5,4096);
                    var id=GuidValue(guid);var count=row.Integer(1);var used=row.Integer(2);var modified=row.Integer(3);long? recordType=row.IsNull(7)?null:row.Integer(7);if(count<0 || used<0 || modified<0 || recordType is <0 or >4 || contacts.ContainsKey(id))throw Invalid();
                    var sourceModified=Time(modified);if(used!=0)_=Time(used);var contact=new Contact(id,[],sourceModified);contacts.Add(id,contact);aggregate+=128;if(aggregate>MaxPayloadBytes)throw Invalid();
                    Add(contact,Text("","X-CHROMIUM-BROWSER",Encoding.ASCII.GetBytes(sourceBrowser)));
                    Add(contact,Binary("","X-CHROMIUM-GUID",guid));Add(contact,Integer("X-CHROMIUM-USE-COUNT",count));Add(contact,Integer("X-CHROMIUM-USE-DATE",used));Add(contact,Integer("X-CHROMIUM-DATE-MODIFIED",modified));
                    Add(contact,Binary("","X-CHROMIUM-LANGUAGE-CODE",language,row.IsNull(4)));Add(contact,Binary("","X-CHROMIUM-LABEL",label,row.IsNull(5)));
                    Add(contact,row.IsNull(6)?Binary("","X-CHROMIUM-INITIAL-CREATOR-ID",[],true):Integer("X-CHROMIUM-INITIAL-CREATOR-ID",row.Integer(6)));Add(contact,recordType==null?Binary("","X-CHROMIUM-RECORD-TYPE",[],true):Integer("X-CHROMIUM-RECORD-TYPE",recordType.Value));
                }finally{CryptographicOperations.ZeroMemory(guid);CryptographicOperations.ZeroMemory(language);CryptographicOperations.ZeroMemory(label);}
            },2000);
            memory.Query("SELECT guid,type,value,verification_status,observations FROM address_type_tokens ORDER BY guid,type",row=>{
                cancellation.ThrowIfCancellationRequested();byte[] guid=[],value=[],observations=[];
                try{
                    guid=row.Bytes(0,36);value=row.Bytes(2,32768);observations=row.Bytes(4,65536,4);
                    var id=GuidValue(guid);var type=row.Integer(1);if(type<0 || type>int.MaxValue || !contacts.TryGetValue(id,out var contact) || !contact.Types.Add(type))throw Invalid();var group="token"+type.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    byte[]? status=null;var typeBytes=Number(type);
                    try{if(!row.IsNull(3))status=Number(row.Integer(3));using var typeParameter=new AddressParameterInput("X-TYPE",typeBytes);using var verified=new AddressParameterInput("X-VERIFICATION-STATUS",status??[]);using var isNull=new AddressParameterInput("X-STATUS-IS-NULL",row.IsNull(3)?"1"u8:"0"u8);
                        Add(contact,Binary(group,"X-CHROMIUM-TOKEN",value,row.IsNull(2),[typeParameter,verified,isNull]));
                    }finally{CryptographicOperations.ZeroMemory(typeBytes);if(status!=null)CryptographicOperations.ZeroMemory(status);}
                    Add(contact,Binary(group,"X-CHROMIUM-OBSERVATIONS",observations,row.IsNull(4)));
                    if(!row.IsNull(2))AddressPayload.Utf8.GetCharCount(value);
                }finally{CryptographicOperations.ZeroMemory(guid);CryptographicOperations.ZeroMemory(value);CryptographicOperations.ZeroMemory(observations);}
            },MaxTokens);
            foreach(var contact in contacts.Values){
                cancellation.ThrowIfCancellationRequested();if(contact.Types.Count==0)throw new InvalidDataException("Address metadata without token data is not imported");
                AddressRecordInput? record=new("Chromium161",contact.Properties,contact.Modified);byte[]? encoded=null;
                try{
                    // Recognized fields must pass the SAME edit/read policy
                    // before a batch can be sealed. Unknowns remain opaque.
                    encoded=AddressRecordCodec.Encode(record);using var lease=AddressRecordCodec.Open(encoded);
                    foreach(var property in lease.Properties){cancellation.ThrowIfCancellationRequested();AddressChromiumSemantics.TryDescribe(lease.SourceFormat,property,out _);}
                    records.Add(record);record=null;
                }finally{if(encoded!=null)CryptographicOperations.ZeroMemory(encoded);record?.Dispose();}
            }
            memory.VerifySourceUnchanged();if(memory.ClosedWalHeaderNormalized)warnings.Add("Saker read a private copy of the database, and the original isn't changed. It can't read a database that the other browser is still using or left temporary files beside.");
            warnings.Add("You can see and edit the imported contacts in Saved addresses and contacts. Extra fields and a record of where they came from are kept. Importing doesn't turn on syncing with your browser account or filling in addresses.");
            return new(records,warnings);
        }catch{foreach(var record in records)record.Dispose();throw;}
        finally{foreach(var contact in contacts.Values)foreach(var property in contact.Properties)property.Dispose();}
    }
    private static InvalidDataException Invalid()=>new("Unsupported Chromium161 address schema, identity or provenance");
    private static Guid GuidValue(ReadOnlySpan<byte> value){if(value.Length!=36 || !Utf8Parser.TryParse(value,out Guid id,out var read,'D') || read!=36 || id==Guid.Empty)throw Invalid();return id;}
    private static DateTimeOffset? Time(long seconds){if(seconds==0)return null;try{var value=DateTimeOffset.FromUnixTimeSeconds(seconds);if(value>DateTimeOffset.UtcNow.AddDays(1))throw Invalid();return value;}catch(ArgumentOutOfRangeException){throw Invalid();}}
    private static byte[] Number(long value){Span<byte> buffer=stackalloc byte[32];if(!Utf8Formatter.TryFormat(value,buffer,out var count))throw Invalid();return buffer[..count].ToArray();}
    private static AddressPropertyInput Integer(string name,long value){var bytes=Number(value);try{return Text("",name,bytes);}finally{CryptographicOperations.ZeroMemory(bytes);}}
    private static AddressPropertyInput Binary(string group,string name,ReadOnlySpan<byte> value,bool isNull=false,IReadOnlyList<AddressParameterInput>? parameters=null)
    {
        var encoded=new byte[System.Buffers.Text.Base64.GetMaxEncodedToUtf8Length(value.Length)];
        try{System.Buffers.Text.Base64.EncodeToUtf8(value,encoded,out _,out var count);using var nullParameter=new AddressParameterInput("X-IS-NULL",isNull?"1"u8:"0"u8);return new(group,name,(parameters??[]).Append(nullParameter).ToArray(),encoded.AsSpan(0,count),AddressValueKind.Binary);}finally{CryptographicOperations.ZeroMemory(encoded);}
    }
    private static AddressPropertyInput Text(string group,string name,ReadOnlySpan<byte> value)
    {
        AddressPayload.Utf8.GetCharCount(value);using var stream=new MemoryStream();
        try{for(var i=0;i<value.Length;i++){var b=value[i];if(b is (byte)'\r' or (byte)'\n'){if(b=='\r' && i+1<value.Length && value[i+1]=='\n')i++;stream.Write("\\n"u8);}else if(b is (byte)'\\' or (byte)',' or (byte)';'){stream.WriteByte((byte)'\\');stream.WriteByte(b);}else stream.WriteByte(b);}return new(group,name,[],stream.GetBuffer().AsSpan(0,(int)stream.Length),AddressValueKind.Text);}finally{CryptographicOperations.ZeroMemory(stream.GetBuffer());}
    }
    private sealed record Column(string Name,string Type,long NotNull,long PrimaryKey);
    private static void Shape(ImportPrivateSqliteMemory memory,string table,Column[] columns)
    {
        if(table is not ("meta" or "addresses" or "address_type_tokens"))throw Invalid();var found=false;
        memory.Query("SELECT type,sql FROM sqlite_schema WHERE name='"+table+"'",row=>{var type=row.Bytes(0,32);var sql=row.Bytes(1,65536);try{if(found || !type.AsSpan().SequenceEqual("table"u8) || sql.Length==0 || Contains(sql,"VIRTUAL"u8))throw Invalid();found=true;}finally{CryptographicOperations.ZeroMemory(type);CryptographicOperations.ZeroMemory(sql);}},1);if(!found)throw Invalid();
        var index=0;memory.Query("PRAGMA table_xinfo('"+table+"')",row=>{var name=row.Bytes(1,128);var type=row.Bytes(2,128);try{if(index>=columns.Length || row.Integer(0)!=index || !name.AsSpan().SequenceEqual(Encoding.ASCII.GetBytes(columns[index].Name)) || !type.AsSpan().SequenceEqual(Encoding.ASCII.GetBytes(columns[index].Type)) || row.Integer(3)!=columns[index].NotNull || row.Integer(5)!=columns[index].PrimaryKey || row.Integer(6)!=0)throw Invalid();index++;}finally{CryptographicOperations.ZeroMemory(name);CryptographicOperations.ZeroMemory(type);}},columns.Length+1);if(index!=columns.Length)throw Invalid();
    }
    private static bool Contains(ReadOnlySpan<byte> haystack,ReadOnlySpan<byte> needle){for(var i=0;i<=haystack.Length-needle.Length;i++){var same=true;for(var j=0;j<needle.Length;j++)if(char.ToUpperInvariant((char)haystack[i+j])!=needle[j]){same=false;break;}if(same)return true;}return false;}
}
