using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SakerBrowser;

// Explicit portable exports only. These buffers are short-lived worker-owned
// inputs; previews retain DPAPI ciphertext, never CSV/JSON secret strings.
internal sealed class ImportPortableSecrets : IDisposable
{
    internal List<VaultPasswordInput> Passwords {get;}=[];
    internal List<VaultPaymentInput> Payments {get;}=[];
    internal int Skipped {get;private set;}
    private static readonly UTF8Encoding Utf8=new(false,true);

    internal void ReadPasswords(ReadOnlySpan<byte> input,CancellationToken cancellation)
    {
        if(input.Length>ImportFiles.TextLimit)throw new InvalidDataException("Password CSV exceeds its size limit");
        var rows=ReadCsv(input,cancellation);Dictionary<string,int>? columns=null;
        try {
            foreach(var row in rows){
                cancellation.ThrowIfCancellationRequested();
                if(columns==null){
                    columns=new(StringComparer.OrdinalIgnoreCase);
                    for(var index=0;index<row.Count;index++){
                        if(row[index].Length>128)throw new InvalidDataException("Password CSV header is invalid");
                        var name=Decode(row[index]).Trim();if(!columns.TryAdd(name,index))throw new InvalidDataException("Password CSV has duplicate columns");
                    }
                    if(!columns.ContainsKey("url") || !columns.ContainsKey("username") || !columns.ContainsKey("password"))throw new InvalidDataException("Choose a Safari, Chrome or Edge password CSV export");
                    continue;
                }
                if(row.Count==1 && row[0].Length==0)continue;
                if(row.Count!=columns.Count){Skipped++;continue;}
                byte[] Field(params string[] names){foreach(var name in names)if(columns.TryGetValue(name,out var index))return row[index];return [];}
                try {
                    var label=Field("Title","name");var url=Field("URL");
                    if(label.Length>2048 || url.Length>32768){Skipped++;continue;}
                    if(Passwords.Count>=10000)throw new InvalidDataException("Password import exceeds 10,000 records");
                    Passwords.Add(new(Decode(label),Decode(url),Field("Username"),Field("Password"),Field("Notes","note"),Field("OTPAuth")));
                }catch(ArgumentException){Skipped++;}catch(InvalidDataException){throw;}
            }
            if(columns==null)throw new InvalidDataException("Password CSV is empty");
        }finally{foreach(var row in rows)foreach(var field in row)CryptographicOperations.ZeroMemory(field);}
    }

    internal void ReadPayments(ReadOnlySpan<byte> input,CancellationToken cancellation)
    {
        if(input.StartsWith(new byte[]{0xef,0xbb,0xbf}))input=input[3..];
        var reader=new Utf8JsonReader(input,new JsonReaderOptions{MaxDepth=64});
        if(!reader.Read() || reader.TokenType!=JsonTokenType.StartObject)throw new InvalidDataException("Payment export is invalid");
        var found=false;
        while(reader.Read() && reader.TokenType!=JsonTokenType.EndObject){
            if(reader.TokenType!=JsonTokenType.PropertyName)throw new InvalidDataException("Payment export is invalid");
            var cards=reader.ValueTextEquals("payment_cards"u8);if(!reader.Read())throw new InvalidDataException("Payment export is incomplete");
            if(!cards){reader.Skip();continue;}
            if(found || reader.TokenType!=JsonTokenType.StartArray)throw new InvalidDataException("Payment card array is invalid");found=true;
            var records=0;
            while(reader.Read() && reader.TokenType!=JsonTokenType.EndArray){
                cancellation.ThrowIfCancellationRequested();if(++records>2000)throw new InvalidDataException("Payment import exceeds 2,000 records");
                if(reader.TokenType!=JsonTokenType.StartObject)throw new InvalidDataException("Payment card record is invalid");
                byte[] number=[],holder=[];string label="";int? month=null,year=null;DateTimeOffset? used=null;bool invalid=false;
                var seen=new HashSet<int>();
                try {
                    while(reader.Read() && reader.TokenType!=JsonTokenType.EndObject){
                        if(reader.TokenType!=JsonTokenType.PropertyName)throw new InvalidDataException("Payment card record is invalid");
                        var key=reader.ValueTextEquals("card_number"u8)?1:reader.ValueTextEquals("cardholder_name"u8)?2:reader.ValueTextEquals("card_name"u8)?3:reader.ValueTextEquals("card_expiration_month"u8)?4:reader.ValueTextEquals("card_expiration_year"u8)?5:reader.ValueTextEquals("card_last_used_time_usec"u8)?6:0;
                        if(!reader.Read())throw new InvalidDataException("Payment card record is incomplete");
                        if(key==0){reader.Skip();continue;}if(!seen.Add(key)){invalid=true;reader.Skip();continue;}
                        if(key<=3){
                            if(reader.TokenType!=JsonTokenType.String){invalid=true;reader.Skip();continue;}
                            var bytes=CopyString(ref reader,key==1?128:key==2?4096:2048);
                            if(key==1)number=bytes;else if(key==2)holder=bytes;else {try{label=Decode(bytes);}finally{CryptographicOperations.ZeroMemory(bytes);}}
                        }else if(key is 4 or 5){if(reader.TokenType!=JsonTokenType.Number || !reader.TryGetInt32(out var value)){invalid=true;reader.Skip();}else if(key==4)month=value;else year=value;}
                        else {if(reader.TokenType!=JsonTokenType.Number || !reader.TryGetInt64(out var micros) || micros<=0){invalid=true;reader.Skip();}else try{used=DateTimeOffset.UnixEpoch.AddTicks(checked(micros*10));}catch(ArgumentOutOfRangeException){invalid=true;}catch(OverflowException){invalid=true;}}
                    }
                    if(invalid || number.Length==0){Skipped++;continue;}
                    try{Payments.Add(new(label,number,holder,month,year,lastUsedUtc:used));}catch(ArgumentException){Skipped++;}
                }finally{CryptographicOperations.ZeroMemory(number);CryptographicOperations.ZeroMemory(holder);}
            }
        }
        if(!found)throw new InvalidDataException("Payment card array is missing");
        if(reader.Read())throw new InvalidDataException("Payment export has trailing data");
    }

    // JSON is sniffed without decoding unrelated values into CLR strings. In
    // particular selecting history must not materialize payment numbers.
    internal static string SafariDataType(ReadOnlySpan<byte> bytes,bool validate=true)
    {
        if(bytes.StartsWith(new byte[]{0xef,0xbb,0xbf}))bytes=bytes[3..];
        var reader=new Utf8JsonReader(bytes,new JsonReaderOptions{MaxDepth=64});
        if(!reader.Read() || reader.TokenType!=JsonTokenType.StartObject)throw new InvalidDataException("Safari JSON export is invalid");
        string? type=null,browser=null,version=null;int? schema=null;long? time=null;bool found=false;
        while(reader.Read() && reader.TokenType!=JsonTokenType.EndObject){
            if(reader.TokenType!=JsonTokenType.PropertyName)throw new InvalidDataException("Safari JSON export is invalid");
            var metadata=reader.ValueTextEquals("metadata"u8);if(!reader.Read())throw new InvalidDataException("Safari JSON export is incomplete");
            if(!metadata){reader.Skip();continue;}
            if(found || reader.TokenType!=JsonTokenType.StartObject)throw new InvalidDataException("Safari export metadata is invalid");found=true;
            var seen=new HashSet<int>();
            while(reader.Read() && reader.TokenType!=JsonTokenType.EndObject){
                if(reader.TokenType!=JsonTokenType.PropertyName)throw new InvalidDataException("Safari export metadata is invalid");
                var key=reader.ValueTextEquals("data_type"u8)?1:reader.ValueTextEquals("browser_name"u8)?2:reader.ValueTextEquals("browser_version"u8)?3:reader.ValueTextEquals("schema_version"u8)?4:reader.ValueTextEquals("export_time_usec"u8)?5:0;
                if(!reader.Read())throw new InvalidDataException("Safari export metadata is incomplete");if(key==0 || !validate && key!=1){reader.Skip();continue;}
                if(!seen.Add(key))throw new InvalidDataException("Safari export metadata has duplicate fields");
                if(key<=3){if(reader.TokenType!=JsonTokenType.String || reader.ValueSpan.Length>512)throw new InvalidDataException("Safari export metadata is invalid");var value=reader.GetString();if(key==1)type=value;else if(key==2)browser=value;else version=value;}
                else if(key==4){if(reader.TokenType!=JsonTokenType.Number || !reader.TryGetInt32(out var value))throw new InvalidDataException("Safari schema version is invalid");schema=value;}
                else {if(reader.TokenType!=JsonTokenType.Number || !reader.TryGetInt64(out var value))throw new InvalidDataException("Safari export time is invalid");time=value;}
            }
        }
        if(reader.Read())throw new InvalidDataException("Safari export has trailing data");
        if(!found)return "";if(!validate)return type??"";
        if(schema!=1)throw new InvalidDataException("Unsupported Safari export schema; only provisional version 1 is recognized");
        if(string.IsNullOrWhiteSpace(browser) || string.IsNullOrWhiteSpace(version) || time is not >0 || type==null)throw new InvalidDataException("Safari export metadata is incomplete");
        return type;
    }

    private static byte[] CopyString(ref Utf8JsonReader reader,int maximum)
    {
        if(reader.HasValueSequence || reader.ValueSpan.Length>maximum*6)throw new InvalidDataException("Portable data field exceeds its limit");
        var buffer=new byte[reader.ValueSpan.Length];
        try{var count=reader.CopyString(buffer);if(count>maximum)throw new InvalidDataException("Portable data field exceeds its limit");return buffer.AsSpan(0,count).ToArray();}
        finally{CryptographicOperations.ZeroMemory(buffer);}
    }
    private static string Decode(ReadOnlySpan<byte> bytes)
    {try{return Utf8.GetString(bytes);}catch(DecoderFallbackException){throw new InvalidDataException("Portable export contains invalid UTF-8");}}

    private static List<List<byte[]>> ReadCsv(ReadOnlySpan<byte> input,CancellationToken cancellation)
    {
        var rows=new List<List<byte[]>>();var row=new List<byte[]>();var field=new byte[65536];int fieldLength=0;bool quoted=false,afterQuote=false,atStart=true;
        var start=input.StartsWith(new byte[]{0xef,0xbb,0xbf})?3:0;
        // Each record is bounded; all returned field arrays are cleared by the
        // caller. The temporary list backing is cleared before releasing it.
        void Add(byte value){if(fieldLength==field.Length)throw new InvalidDataException("Password CSV field exceeds its limit");field[fieldLength++]=value;}
        void EndField(){row.Add(field.AsSpan(0,fieldLength).ToArray());CryptographicOperations.ZeroMemory(field.AsSpan(0,fieldLength));fieldLength=0;atStart=true;afterQuote=false;if(row.Count>64)throw new InvalidDataException("Password CSV has too many columns");}
        void EndRow(){EndField();rows.Add(row);row=[];if(rows.Count>10001)throw new InvalidDataException("Password CSV exceeds its record limit");}
        try {
            for(var index=start;index<input.Length;index++){
                cancellation.ThrowIfCancellationRequested();var value=input[index];
                if(value==0)throw new InvalidDataException("Password CSV contains a NUL byte");
                if(quoted){if(value==34){if(index+1<input.Length && input[index+1]==34){Add(34);index++;}else{quoted=false;afterQuote=true;}}else Add(value);}
                else if(value==44)EndField();
                else if(value is 10 or 13){if(value==13 && index+1<input.Length && input[index+1]==10)index++;EndRow();}
                else if(value==34 && atStart){quoted=true;atStart=false;}
                else {if(afterQuote || value==34)throw new InvalidDataException("Password CSV quoting is invalid");Add(value);atStart=false;}
            }
            if(quoted)throw new InvalidDataException("Password CSV has an unterminated quoted field");
            if(fieldLength>0 || row.Count>0 || afterQuote)EndRow();return rows;
        }catch{foreach(var completed in rows)foreach(var bytes in completed)CryptographicOperations.ZeroMemory(bytes);foreach(var bytes in row)CryptographicOperations.ZeroMemory(bytes);throw;}
        finally{CryptographicOperations.ZeroMemory(field);}
    }
    public void Dispose(){foreach(var value in Passwords)value.Dispose();foreach(var value in Payments)value.Dispose();Passwords.Clear();Payments.Clear();}
}
