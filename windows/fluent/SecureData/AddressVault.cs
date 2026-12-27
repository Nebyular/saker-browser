using System.Security.Cryptography;

namespace SakerBrowser;

internal sealed class VaultAddressInput : IDisposable
{
    private readonly object gate=new();private byte[]? payload;
    internal string Label {get;}internal string SourceFormat {get;}internal DateTimeOffset? SourceModifiedUtc {get;}
    internal DateTimeOffset CreatedUtc {get;}internal DateTimeOffset ModifiedUtc {get;}
    internal VaultAddressInput(string label,AddressRecordInput record,DateTimeOffset? createdUtc=null,DateTimeOffset? modifiedUtc=null)
    {
        Label=VaultEncoding.Label(label);var bytes=AddressRecordCodec.Encode(record);
        try{using var lease=AddressRecordCodec.Open(bytes);SourceFormat=lease.SourceFormat;SourceModifiedUtc=lease.SourceModifiedUtc;CreatedUtc=(createdUtc??DateTimeOffset.UtcNow).ToUniversalTime();ModifiedUtc=(modifiedUtc??CreatedUtc).ToUniversalTime();payload=bytes;bytes=null!;}
        finally{if(bytes!=null)CryptographicOperations.ZeroMemory(bytes);}
    }
    internal byte[] Capture(){lock(gate)return(payload??throw new ObjectDisposedException(nameof(VaultAddressInput))).ToArray();}
    public void Dispose(){lock(gate){if(payload!=null)CryptographicOperations.ZeroMemory(payload);payload=null;}}
}
internal sealed partial class WindowsDataVault
{
    internal const int MaxAddresses=2000;
    private const int MaxSealedAddressBytes=272*1024;
    private readonly AddressRow[] addressRows;
    private sealed record AddressRow(VaultAddressMetadata Metadata,byte[] Key,byte[] Sealed);
    internal IReadOnlyList<VaultAddressMetadata> Addresses {get;}
    private static long AddressSize(AddressRow value)=>16+TextSize(value.Metadata.Label)+TextSize(value.Metadata.SourceFormat)+24+32+4+value.Sealed.Length;
    internal Task<AddressRecordReadLease> ReadAddressAsync(Guid id,CancellationToken cancellation=default)
    {
        var row=addressRows.SingleOrDefault(value=>value.Metadata.Id==id)??throw new KeyNotFoundException("Address record not found");
        return Work(token=>{token.ThrowIfCancellationRequested();var bytes=Unseal(id,3,row.Sealed);try{token.ThrowIfCancellationRequested();var lease=AddressRecordCodec.Open(bytes);if(lease.SourceFormat!=row.Metadata.SourceFormat || lease.SourceModifiedUtc!=row.Metadata.SourceModifiedUtc){lease.Dispose();throw new VaultDataException("Encrypted address metadata does not match its payload");}return lease;}finally{CryptographicOperations.ZeroMemory(bytes);}},cancellation);
    }
    internal Task<WindowsDataVault> PrepareAddressUpdateAsync(Guid id,VaultAddressInput input,CancellationToken cancellation=default)
    {if(id==Guid.Empty)throw new ArgumentException("Choose an existing address record");return PrepareAddressUpsertAsync(input,id,cancellation);}
    internal Task<WindowsDataVault> PrepareAddressUpsertAsync(VaultAddressInput input,Guid? replaceRecordId=null,CancellationToken cancellation=default,Guid? newId=null)
    {
        ArgumentNullException.ThrowIfNull(input);if(replaceRecordId==Guid.Empty)throw new ArgumentException("Replacement ID must not be empty");
        // `newId`: a new record that has its ID already, from another device.
        if(newId is {} given && (given==Guid.Empty || replaceRecordId.HasValue || addressRows.Any(value=>value.Metadata.Id==given)))throw new ArgumentException("A new record needs an ID of its own");
        return Work(token=>{
            token.ThrowIfCancellationRequested();var old=replaceRecordId.HasValue?addressRows.SingleOrDefault(value=>value.Metadata.Id==replaceRecordId)??throw new KeyNotFoundException("Address record not found"):null;
            var plaintext=input.Capture();try{
                var key=DuplicateKey(3,"",plaintext);var collision=addressRows.FirstOrDefault(value=>CryptographicOperations.FixedTimeEquals(value.Key,key));if(collision!=null && collision.Metadata.Id!=replaceRecordId)throw new VaultDuplicateKeyException(collision.Metadata.Id);
                if(old!=null){var previous=Unseal(old.Metadata.Id,3,old.Sealed);try{if(old.Metadata.Label==input.Label && CryptographicOperations.FixedTimeEquals(previous,plaintext)){token.ThrowIfCancellationRequested();return this;}}finally{CryptographicOperations.ZeroMemory(previous);}}
                if(old==null && addressRows.Length>=MaxAddresses)throw new VaultDataException("Address quota exceeded");
                var id=old?.Metadata.Id??newId??Guid.NewGuid();var metadata=new VaultAddressMetadata(id,input.Label,input.SourceFormat,input.SourceModifiedUtc,old?.Metadata.CreatedUtc??input.CreatedUtc,old==null?input.ModifiedUtc:DateTimeOffset.UtcNow);
                var row=new AddressRow(metadata,key,Seal(id,3,plaintext));return Candidate(passwordRows,paymentRows,token,addressRows.Where(value=>value.Metadata.Id!=id).Append(row).ToArray());
            }finally{CryptographicOperations.ZeroMemory(plaintext);}
        },cancellation);
    }
}
