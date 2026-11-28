using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace SakerBrowser;

// Origin is nullable by design: unknown source scope never means wildcard or a
// renderer grant. Source dates/count/provenance preserve genuine typed absence.
internal sealed record VaultFormValueMetadata(Guid Id,string FieldKey,string? Origin,
    DateTimeOffset? SourceCreatedUtc,DateTimeOffset? SourceLastUsedUtc,long? UseCount,string? SourceProvenance,
    DateTimeOffset CreatedUtc,DateTimeOffset ModifiedUtc);
internal sealed record VaultFormValueImportPreparation(WindowsDataVault Snapshot,int FormValuesImported,int DuplicatesSkipped);

internal sealed class VaultFormValueInput : IDisposable
{
    private readonly object gate=new();private byte[]? payload;
    internal string FieldKey {get;}internal string? Origin {get;}internal DateTimeOffset? SourceCreatedUtc {get;}
    internal DateTimeOffset? SourceLastUsedUtc {get;}internal long? UseCount {get;}internal string? SourceProvenance {get;}
    internal DateTimeOffset CreatedUtc {get;}internal DateTimeOffset ModifiedUtc {get;}
    internal VaultFormValueInput(string fieldKey,ReadOnlySpan<byte> valueUtf8,string? origin=null,
        DateTimeOffset? sourceCreatedUtc=null,DateTimeOffset? sourceLastUsedUtc=null,long? useCount=null,
        string? sourceProvenance=null,DateTimeOffset? createdUtc=null,DateTimeOffset? modifiedUtc=null)
    {
        FieldKey=FormValuePayload.FieldKey(fieldKey);Origin=FormValuePayload.Origin(origin);
        SourceCreatedUtc=sourceCreatedUtc?.ToUniversalTime();SourceLastUsedUtc=sourceLastUsedUtc?.ToUniversalTime();
        if(useCount<0)throw new ArgumentException("Invalid saved form metadata");UseCount=useCount;
        SourceProvenance=sourceProvenance==null?null:FormValuePayload.Metadata(sourceProvenance,1024);
        CreatedUtc=(createdUtc??DateTimeOffset.UtcNow).ToUniversalTime();ModifiedUtc=(modifiedUtc??CreatedUtc).ToUniversalTime();
        VaultEncoding.Field(valueUtf8,FormValuePayload.MaxValueBytes);
        payload=new byte[12+valueUtf8.Length];var cursor=0;
        VaultEncoding.Integer(payload,ref cursor,1);VaultEncoding.Integer(payload,ref cursor,4);VaultEncoding.Bytes(payload,ref cursor,valueUtf8);
    }
    internal byte[] Capture(){lock(gate)return(payload??throw new ObjectDisposedException(nameof(VaultFormValueInput))).ToArray();}
    public void Dispose(){lock(gate){if(payload!=null)CryptographicOperations.ZeroMemory(payload);payload=null;}}
}

// The lease owns a mutable UTF8 buffer. Span lifetime must not outlive the lease;
// no secret string conversion or automatic renderer exposure occurs here.
internal sealed class VaultFormValueReadLease : IDisposable
{
    private byte[]? payload;
    internal VaultFormValueReadLease(byte[] bytes){try{FormValuePayload.Validate(bytes);payload=bytes;}catch{CryptographicOperations.ZeroMemory(bytes);throw;}}
    internal ReadOnlySpan<byte> ValueUtf8=>(Volatile.Read(ref payload)??throw new ObjectDisposedException(nameof(VaultFormValueReadLease))).AsSpan(12);
    public void Dispose(){var bytes=Interlocked.Exchange(ref payload,null);if(bytes!=null)CryptographicOperations.ZeroMemory(bytes);}
}

internal static class FormValuePayload
{
    internal const int MaxValueBytes=16*1024;
    internal static string Metadata(string value,int maximum)
    {
        if(value==null || value.Length>maximum || value.Any(char.IsControl))throw new ArgumentException("Invalid saved form metadata");
        try{VaultEncoding.Utf8.GetByteCount(value);}catch(EncoderFallbackException){throw new ArgumentException("Invalid saved form metadata");}return value;
    }
    internal static string FieldKey(string value){Metadata(value,512);if(string.IsNullOrWhiteSpace(value))throw new ArgumentException("Invalid saved form metadata");return value;}
    internal static string? Origin(string? value)
    {
        if(value==null)return null;
        Metadata(value,32768);
        if(!Uri.TryCreate(value,UriKind.Absolute,out var uri) || uri.Scheme is not ("http" or "https") || uri.UserInfo.Length!=0 || uri.Host.Length==0 || uri.AbsolutePath!="/" || uri.Query.Length!=0 || uri.Fragment.Length!=0)throw new ArgumentException("Invalid saved form origin");
        var host=uri.IdnHost.ToLowerInvariant();if(uri.HostNameType==UriHostNameType.IPv6)host="["+host.Trim('[',']')+"]";
        var canonical=uri.Scheme+"://"+host+(uri.IsDefaultPort?"":":"+uri.Port);
        if(value!=canonical)throw new ArgumentException("Saved form origin must be canonical");return value;
    }
    internal static void Validate(byte[] bytes)
    {
        var reader=new VaultReader(bytes);if(reader.Integer()!=1 || reader.Integer()!=4)throw new VaultDataException("Encrypted record has an unsupported payload");
        var length=reader.Integer();if(length<0 || length>MaxValueBytes)throw new VaultDataException("Encrypted record field exceeds its limit");
        try{VaultEncoding.Field(reader.Take(length),MaxValueBytes);}catch(ArgumentException){throw new VaultDataException("Encrypted record field is invalid");}
        if(!reader.End)throw new VaultDataException("Encrypted record has trailing bytes");
    }
}

internal sealed partial class WindowsDataVault
{
    internal const int MaxFormValues=2000;
    private readonly FormValueRow[] formValueRows;
    private sealed record FormValueRow(VaultFormValueMetadata Metadata,byte[] Key,byte[] Sealed);
    internal IReadOnlyList<VaultFormValueMetadata> FormValues {get;}
    private static long FormValueSize(FormValueRow row)=>16+TextSize(row.Metadata.FieldKey)+4+(row.Metadata.Origin==null?0:TextSize(row.Metadata.Origin))+24+4+(row.Metadata.SourceProvenance==null?0:TextSize(row.Metadata.SourceProvenance))+16+32+4+row.Sealed.Length;
    internal Task<VaultFormValueReadLease> ReadFormValueAsync(Guid id,CancellationToken cancellation=default)
    {
        var row=formValueRows.SingleOrDefault(value=>value.Metadata.Id==id)??throw new KeyNotFoundException("Saved form record not found");
        return Work(token=>{token.ThrowIfCancellationRequested();var bytes=Unseal(id,4,row.Sealed);try{token.ThrowIfCancellationRequested();return new VaultFormValueReadLease(bytes);}catch{CryptographicOperations.ZeroMemory(bytes);throw;}},cancellation);
    }
    internal Task<WindowsDataVault> PrepareFormValueUpdateAsync(Guid id,VaultFormValueInput input,CancellationToken cancellation=default)
    {if(id==Guid.Empty)throw new ArgumentException("Choose an existing saved form record");return PrepareFormValueUpsertAsync(input,id,cancellation);}
    // One immutable aggregate candidate, never repeated upserts/encodes. Existing
    // keyed identities win intact, including their source dates/count/provenance.
    // The caller retains and disposes every input only AFTER this Task completes.
    internal Task<VaultFormValueImportPreparation> PrepareFormValueImportAsync(IReadOnlyList<VaultFormValueInput> inputs,CancellationToken cancellation=default)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        if(inputs.Count>MaxFormValues)throw new VaultDataException("Saved form import batch exceeds its record quota");
        var captured=inputs.ToArray();if(captured.Any(input=>input==null))throw new ArgumentException("Invalid saved form import input");
        return Work(token=>{
            var next=formValueRows.ToList();var keys=formValueRows.Select(row=>Convert.ToHexString(row.Key)).ToHashSet(StringComparer.Ordinal);
            var added=0;var duplicates=0;long size=36+passwordRows.Sum(PasswordSize)+paymentRows.Sum(PaymentSize)+addressRows.Sum(AddressSize)+formValueRows.Sum(FormValueSize);
            foreach(var input in captured){
                token.ThrowIfCancellationRequested();var plaintext=input.Capture();
                try{
                    var key=FormValueKey(input.FieldKey,input.Origin,plaintext);
                    if(!keys.Add(Convert.ToHexString(key))){duplicates++;continue;}
                    if(next.Count>=MaxFormValues)throw new VaultDataException("Saved form import exceeds the destination record quota");
                    var id=Guid.NewGuid();var metadata=new VaultFormValueMetadata(id,input.FieldKey,input.Origin,input.SourceCreatedUtc,input.SourceLastUsedUtc,input.UseCount,input.SourceProvenance,input.CreatedUtc,input.ModifiedUtc);
                    var row=new FormValueRow(metadata,key,Seal(id,4,plaintext));size+=FormValueSize(row);
                    if(size>MaxCatalogBytes)throw new VaultDataException("Saved form import exceeds the aggregate encrypted catalog quota");
                    next.Add(row);added++;
                }finally{CryptographicOperations.ZeroMemory(plaintext);}
            }
            token.ThrowIfCancellationRequested();
            return new VaultFormValueImportPreparation(added==0?this:Candidate(passwordRows,paymentRows,token,formValues:next.ToArray()),added,duplicates);
        },cancellation);
    }
    internal Task<WindowsDataVault> PrepareFormValueUpsertAsync(VaultFormValueInput input,Guid? replaceRecordId=null,CancellationToken cancellation=default)
    {
        ArgumentNullException.ThrowIfNull(input);if(replaceRecordId==Guid.Empty)throw new ArgumentException("Replacement ID must not be empty");
        return Work(token=>{
            token.ThrowIfCancellationRequested();var old=replaceRecordId.HasValue?formValueRows.SingleOrDefault(value=>value.Metadata.Id==replaceRecordId)??throw new KeyNotFoundException("Saved form record not found"):null;
            var plaintext=input.Capture();try{
                // Length-prefix identity components; null origin has a distinct
                // marker from every supplied exact origin. Metadata is never authority.
                var key=FormValueKey(input.FieldKey,input.Origin,plaintext);var collision=formValueRows.FirstOrDefault(value=>CryptographicOperations.FixedTimeEquals(value.Key,key));
                if(collision!=null && collision.Metadata.Id!=replaceRecordId)throw new VaultDuplicateKeyException(collision.Metadata.Id);
                if(old!=null){var previous=Unseal(old.Metadata.Id,4,old.Sealed);try{var m=old.Metadata;if(m.FieldKey==input.FieldKey && m.Origin==input.Origin && m.SourceCreatedUtc==input.SourceCreatedUtc && m.SourceLastUsedUtc==input.SourceLastUsedUtc && m.UseCount==input.UseCount && m.SourceProvenance==input.SourceProvenance && CryptographicOperations.FixedTimeEquals(previous,plaintext)){token.ThrowIfCancellationRequested();return this;}}finally{CryptographicOperations.ZeroMemory(previous);}}
                if(old==null && formValueRows.Length>=MaxFormValues)throw new VaultDataException("Saved form record quota exceeded");
                var id=old?.Metadata.Id??Guid.NewGuid();var metadata=new VaultFormValueMetadata(id,input.FieldKey,input.Origin,input.SourceCreatedUtc,input.SourceLastUsedUtc,input.UseCount,input.SourceProvenance,old?.Metadata.CreatedUtc??input.CreatedUtc,old==null?input.ModifiedUtc:DateTimeOffset.UtcNow);
                var row=new FormValueRow(metadata,key,Seal(id,4,plaintext));return Candidate(passwordRows,paymentRows,token,formValues:formValueRows.Where(value=>value.Metadata.Id!=id).Append(row).ToArray());
            }finally{CryptographicOperations.ZeroMemory(plaintext);}
        },cancellation);
    }
    private byte[] FormValueKey(string fieldKey,string? origin,ReadOnlySpan<byte> plaintext)
    {
        using var hash=IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256,entropy);hash.AppendData(new byte[]{4});
        void Text(string? value){Span<byte> length=stackalloc byte[4];var bytes=value==null?Array.Empty<byte>():VaultEncoding.Utf8.GetBytes(value);BinaryPrimitives.WriteInt32LittleEndian(length,value==null?-1:bytes.Length);hash.AppendData(length);hash.AppendData(bytes);}
        Text(fieldKey);Text(origin);hash.AppendData(plaintext);return hash.GetHashAndReset();
    }
}
