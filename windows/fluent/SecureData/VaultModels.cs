using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace SakerBrowser;

internal sealed record VaultPasswordMetadata(Guid Id,string Label,string Url,string Origin,DateTimeOffset CreatedUtc,DateTimeOffset ModifiedUtc);
internal sealed record VaultPaymentMetadata(Guid Id,string Label,string LastFour,DateTimeOffset? LastUsedUtc,DateTimeOffset CreatedUtc,DateTimeOffset ModifiedUtc);
internal sealed record VaultAddressMetadata(Guid Id,string Label,string SourceFormat,DateTimeOffset? SourceModifiedUtc,DateTimeOffset CreatedUtc,DateTimeOffset ModifiedUtc);
internal sealed record VaultImportPreparation(WindowsDataVault Snapshot,int PasswordsImported,int PaymentsImported,int DuplicatesSkipped,int AddressesImported=0,int FormValuesImported=0);
internal enum VaultRecordKind { Password, Payment, Address, FormValue }
internal class VaultDataException(string message,Exception? inner=null):IOException(message,inner);
internal sealed class VaultUnsupportedVersionException():VaultDataException("The encrypted vault version is not supported; its bytes were not changed");
internal sealed class VaultDuplicateKeyException(Guid existingRecordId):VaultDataException("An equivalent saved record already exists; choose that exact record explicitly to replace it")
{
    internal Guid ExistingRecordId {get;}=existingRecordId;
}

// Inputs own only bounded mutable UTF8 buffers. Importers must dispose them in
// finally AFTER PrepareImportAsync completes; no secret immutable strings are
// created here. Labels/site URLs are non-secret caller-supplied metadata.
internal sealed class VaultPasswordInput : IDisposable
{
    private readonly object gate=new();private byte[]? payload;
    internal string Label {get;} internal string Url {get;} internal string Origin {get;}
    internal DateTimeOffset CreatedUtc {get;} internal DateTimeOffset ModifiedUtc {get;}
    internal VaultPasswordInput(string label,string url,ReadOnlySpan<byte> usernameUtf8,ReadOnlySpan<byte> passwordUtf8,ReadOnlySpan<byte> notesUtf8=default,ReadOnlySpan<byte> otpAuthUtf8=default,DateTimeOffset? createdUtc=null,DateTimeOffset? modifiedUtc=null)
    {
        Label=VaultEncoding.Label(label);(Url,Origin)=VaultEncoding.Url(url);CreatedUtc=(createdUtc??DateTimeOffset.UtcNow).ToUniversalTime();ModifiedUtc=(modifiedUtc??CreatedUtc).ToUniversalTime();
        VaultEncoding.Field(usernameUtf8,4096);VaultEncoding.Field(passwordUtf8,16384);VaultEncoding.Field(notesUtf8,65536);VaultEncoding.Field(otpAuthUtf8,16384);
        payload=new byte[checked(24+usernameUtf8.Length+passwordUtf8.Length+notesUtf8.Length+otpAuthUtf8.Length)];var cursor=0;
        VaultEncoding.Integer(payload,ref cursor,1);VaultEncoding.Integer(payload,ref cursor,1);
        VaultEncoding.Bytes(payload,ref cursor,usernameUtf8);VaultEncoding.Bytes(payload,ref cursor,passwordUtf8);VaultEncoding.Bytes(payload,ref cursor,notesUtf8);VaultEncoding.Bytes(payload,ref cursor,otpAuthUtf8);
    }
    internal byte[] Capture(){lock(gate)return (payload??throw new ObjectDisposedException(nameof(VaultPasswordInput))).ToArray();}
    public void Dispose(){lock(gate){if(payload!=null)CryptographicOperations.ZeroMemory(payload);payload=null;}}
}

internal sealed class VaultPaymentInput : IDisposable
{
    private readonly object gate=new();private byte[]? payload;
    internal string Label {get;} internal string LastFour {get;} internal DateTimeOffset? LastUsedUtc {get;}
    internal DateTimeOffset CreatedUtc {get;} internal DateTimeOffset ModifiedUtc {get;}
    internal VaultPaymentInput(string label,ReadOnlySpan<byte> numberUtf8,ReadOnlySpan<byte> cardholderUtf8,int? expiryMonth=null,int? expiryYear=null,ReadOnlySpan<byte> notesUtf8=default,DateTimeOffset? lastUsedUtc=null,DateTimeOffset? createdUtc=null,DateTimeOffset? modifiedUtc=null)
    {
        Label=VaultEncoding.Label(label);LastUsedUtc=lastUsedUtc?.ToUniversalTime();CreatedUtc=(createdUtc??DateTimeOffset.UtcNow).ToUniversalTime();ModifiedUtc=(modifiedUtc??CreatedUtc).ToUniversalTime();
        if(expiryMonth is <1 or >12 || expiryYear is <1 or >9999 || numberUtf8.Length>128)throw new ArgumentException("Invalid payment record fields");
        VaultEncoding.Field(cardholderUtf8,4096);VaultEncoding.Field(notesUtf8,65536);
        var number=new byte[19];var length=0;
        try {
            foreach(var digit in numberUtf8){if(digit is (byte)' ' or (byte)'-')continue;if(digit is <(byte)'0' or >(byte)'9' || length==19)throw new ArgumentException("Payment number must contain12–19 digits");number[length++]=digit;}
            if(length<12)throw new ArgumentException("Payment number must contain12–19 digits");
            LastFour=Encoding.ASCII.GetString(number.AsSpan(length-4,4));
            payload=new byte[checked(36+length+cardholderUtf8.Length+notesUtf8.Length)];var cursor=0;
            VaultEncoding.Integer(payload,ref cursor,1);VaultEncoding.Integer(payload,ref cursor,2);
            VaultEncoding.Bytes(payload,ref cursor,number.AsSpan(0,length));VaultEncoding.Bytes(payload,ref cursor,cardholderUtf8);VaultEncoding.Bytes(payload,ref cursor,notesUtf8);
            VaultEncoding.Integer(payload,ref cursor,expiryMonth??0);VaultEncoding.Integer(payload,ref cursor,expiryYear??0);BinaryPrimitives.WriteInt64LittleEndian(payload.AsSpan(cursor),LastUsedUtc?.UtcTicks??-1);
        }finally{CryptographicOperations.ZeroMemory(number);}
    }
    internal byte[] Capture(){lock(gate)return (payload??throw new ObjectDisposedException(nameof(VaultPaymentInput))).ToArray();}
    public void Dispose(){lock(gate){if(payload!=null)CryptographicOperations.ZeroMemory(payload);payload=null;}}
}

internal sealed class VaultPasswordReadLease : IDisposable
{
    private byte[]? payload;private readonly (int Offset,int Length)[] fields;
    internal VaultPasswordReadLease(byte[] value){try{fields=VaultEncoding.ParseSecret(value,1).Fields;payload=value;}catch{CryptographicOperations.ZeroMemory(value);throw;}}
    private ReadOnlySpan<byte> Field(int index){var bytes=Volatile.Read(ref payload)??throw new ObjectDisposedException(nameof(VaultPasswordReadLease));return bytes.AsSpan(fields[index].Offset,fields[index].Length);}
    internal ReadOnlySpan<byte> UsernameUtf8=>Field(0);internal ReadOnlySpan<byte> PasswordUtf8=>Field(1);internal ReadOnlySpan<byte> NotesUtf8=>Field(2);internal ReadOnlySpan<byte> OtpAuthUtf8=>Field(3);
    public void Dispose(){var bytes=Interlocked.Exchange(ref payload,null);if(bytes!=null)CryptographicOperations.ZeroMemory(bytes);}
}
internal sealed class VaultPaymentReadLease : IDisposable
{
    private byte[]? payload;private readonly (int Offset,int Length)[] fields;private int? month,year;private DateTimeOffset? lastUsed;
    internal VaultPaymentReadLease(byte[] value){try{var parsed=VaultEncoding.ParseSecret(value,2);fields=parsed.Fields;month=parsed.Month;year=parsed.Year;lastUsed=parsed.LastUsed;payload=value;}catch{CryptographicOperations.ZeroMemory(value);throw;}}
    private ReadOnlySpan<byte> Field(int index){var bytes=Volatile.Read(ref payload)??throw new ObjectDisposedException(nameof(VaultPaymentReadLease));return bytes.AsSpan(fields[index].Offset,fields[index].Length);}
    private void Alive(){if(Volatile.Read(ref payload)==null)throw new ObjectDisposedException(nameof(VaultPaymentReadLease));}
    internal ReadOnlySpan<byte> NumberUtf8=>Field(0);internal ReadOnlySpan<byte> CardholderUtf8=>Field(1);internal ReadOnlySpan<byte> NotesUtf8=>Field(2);
    internal int? ExpiryMonth{get{Alive();return month;}}internal int? ExpiryYear{get{Alive();return year;}}internal DateTimeOffset? LastUsedUtc{get{Alive();return lastUsed;}}
    public void Dispose(){var bytes=Interlocked.Exchange(ref payload,null);if(bytes!=null)CryptographicOperations.ZeroMemory(bytes);month=year=null;lastUsed=null;}
}

internal static class VaultEncoding
{
    internal static readonly UTF8Encoding Utf8=new(false,true);
    internal static string Label(string value){if(value==null || value.Length>512 || value.Any(char.IsControl))throw new ArgumentException("Invalid vault label");return value;}
    internal static (string Url,string Origin) Url(string value){if(value==null || value.Length>32768 || !Uri.TryCreate(value,UriKind.Absolute,out var url) || url.Scheme is not ("http" or "https") || url.UserInfo!="")throw new ArgumentException("Password site must be an HTTP(S) URL without embedded credentials");var canonical=url.AbsoluteUri;var origin=url.GetLeftPart(UriPartial.Authority);if(canonical.Length>32768 || origin.Length>32768)throw new ArgumentException("Canonical password site exceeds the vault URL limit");return(canonical,origin);}
    internal static void Field(ReadOnlySpan<byte> value,int maximum){if(value.Length>maximum || value.Contains((byte)0))throw new ArgumentException("Secret field is invalid or exceeds its byte limit");try{Utf8.GetCharCount(value);}catch(DecoderFallbackException){throw new ArgumentException("Secret field is not valid UTF8");}}
    internal static void Integer(byte[] target,ref int cursor,int value){BinaryPrimitives.WriteInt32LittleEndian(target.AsSpan(cursor),value);cursor+=4;}
    internal static void Bytes(byte[] target,ref int cursor,ReadOnlySpan<byte> value){Integer(target,ref cursor,value.Length);value.CopyTo(target.AsSpan(cursor));cursor+=value.Length;}
    internal static ((int Offset,int Length)[] Fields,int? Month,int? Year,DateTimeOffset? LastUsed) ParseSecret(byte[] bytes,int kind)
    {
        var reader=new VaultReader(bytes);if(reader.Integer()!=1 || reader.Integer()!=kind)throw new VaultDataException("Encrypted record has an unsupported payload");
        var limits=kind==1 ? new[]{4096,16384,65536,16384} : new[]{19,4096,65536};var fields=new (int,int)[limits.Length];
        for(var i=0;i<limits.Length;i++){var length=reader.Integer();if(length<0 || length>limits[i])throw new VaultDataException("Encrypted record field exceeds its limit");var offset=reader.Position;var field=reader.Take(length);try{Field(field,limits[i]);}catch(ArgumentException){throw new VaultDataException("Encrypted record field is invalid");}fields[i]=(offset,length);}
        int? month=null,year=null;DateTimeOffset? last=null;
        if(kind==2){var m=reader.Integer();var y=reader.Integer();var ticks=reader.Long();if(m is <0 or >12 || y is <0 or >9999)throw new VaultDataException("Encrypted payment expiry is invalid");month=m==0 ? null : m;year=y==0 ? null : y;if(ticks!=-1)last=Time(ticks);var number=bytes.AsSpan(fields[0].Item1,fields[0].Item2);if(number.Length<12 || number.IndexOfAnyExceptInRange((byte)'0',(byte)'9')>=0)throw new VaultDataException("Encrypted payment number is invalid");}
        if(!reader.End)throw new VaultDataException("Encrypted record has trailing bytes");return(fields,month,year,last);
    }
    internal static DateTimeOffset Time(long ticks){try{return new(ticks,TimeSpan.Zero);}catch(ArgumentOutOfRangeException){throw new VaultDataException("Encrypted record date is invalid");}}
}
internal ref struct VaultReader(ReadOnlySpan<byte> bytes)
{
    private readonly ReadOnlySpan<byte> data=bytes;private int cursor;
    internal int Position=>cursor;internal bool End=>cursor==data.Length;
    internal ReadOnlySpan<byte> Take(int length){if(length<0 || length>data.Length-cursor)throw new VaultDataException("Encrypted vault payload is truncated");var value=data.Slice(cursor,length);cursor+=length;return value;}
    internal int Integer()=>BinaryPrimitives.ReadInt32LittleEndian(Take(4));internal long Long()=>BinaryPrimitives.ReadInt64LittleEndian(Take(8));
    internal string Text(int maximum){var length=Integer();if(length<0 || length>maximum*4)throw new VaultDataException("Encrypted metadata exceeds its limit");try{var text=VaultEncoding.Utf8.GetString(Take(length));if(text.Length>maximum)throw new VaultDataException("Encrypted metadata exceeds its limit");return text;}catch(DecoderFallbackException){throw new VaultDataException("Encrypted metadata is invalid UTF8");}}
}
