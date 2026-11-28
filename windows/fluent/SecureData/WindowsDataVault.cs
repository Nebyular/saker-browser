using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace SakerBrowser;

// Immutable ciphertext snapshot. It owns no file, lock, timer, renderer API or
// autofill policy. ProfileStore owns one stable ProfileId and atomically commits
// this blob WITH the other selected import categories using its existing writer.
internal sealed partial class WindowsDataVault
{
    internal const int MaxPasswords=10000,MaxPayments=2000,MaxEncryptedBlobBytes=20*1024*1024;
    private const int MaxCatalogBytes=19*1024*1024,MaxSealedRecordBytes=128*1024;
    private static readonly byte[] Magic="WFWVAULT"u8.ToArray();
    private static readonly SemaphoreSlim Workers=new(2,2);
    private readonly byte[] entropy,encrypted;
    private readonly PasswordRow[] passwordRows;
    private readonly PaymentRow[] paymentRows;
    internal Guid ProfileId {get;}
    internal IReadOnlyList<VaultPasswordMetadata> Passwords {get;}
    internal IReadOnlyList<VaultPaymentMetadata> Payments {get;}
    private sealed record PasswordRow(VaultPasswordMetadata Metadata,byte[] Key,byte[] Sealed);
    private sealed record PaymentRow(VaultPaymentMetadata Metadata,byte[] Key,byte[] Sealed);

    private WindowsDataVault(Guid profileId,byte[] purposeEntropy,byte[] blob,PasswordRow[] passwords,PaymentRow[] payments,AddressRow[]? addresses=null,FormValueRow[]? formValues=null)
    {
        ProfileId=profileId;entropy=purposeEntropy;encrypted=blob;passwordRows=passwords;paymentRows=payments;
        Passwords=Array.AsReadOnly(passwords.Select(value=>value.Metadata).ToArray());Payments=Array.AsReadOnly(payments.Select(value=>value.Metadata).ToArray());
        addressRows=addresses??[];Addresses=Array.AsReadOnly(addressRows.Select(value=>value.Metadata).ToArray());
        formValueRows=formValues??[];FormValues=Array.AsReadOnly(formValueRows.Select(value=>value.Metadata).ToArray());
    }
    internal static WindowsDataVault Empty(Guid profileId)=>Empty(profileId,ReadOnlyMemory<byte>.Empty);
    internal static WindowsDataVault Empty(Guid profileId,ReadOnlyMemory<byte> optionalEntropy)=>new(profileId,PurposeEntropy(profileId,optionalEntropy.Span),[],[],[]);
    internal static WindowsDataVault OpenSnapshot(Guid profileId,ReadOnlyMemory<byte> encryptedBlob)=>OpenSnapshot(profileId,encryptedBlob,ReadOnlyMemory<byte>.Empty);
    internal static WindowsDataVault OpenSnapshot(Guid profileId,ReadOnlyMemory<byte> encryptedBlob,ReadOnlyMemory<byte> optionalEntropy)
    {
        var purpose=PurposeEntropy(profileId,optionalEntropy.Span);
        if(encryptedBlob.Length==0)return new(profileId,purpose,[],[],[]);
        if(encryptedBlob.Length<16 || encryptedBlob.Length>MaxEncryptedBlobBytes)throw new VaultDataException("Encrypted vault size is invalid");
        var bytes=encryptedBlob.ToArray();
        if(!bytes.AsSpan(0,8).SequenceEqual(Magic))throw new VaultDataException("Encrypted vault header is invalid");
        var version=BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(8));if(version is not (1 or 2 or 3))throw new VaultUnsupportedVersionException();
        if(BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(12))!=bytes.Length-16)throw new VaultDataException("Encrypted vault length is invalid");
        var protectedCatalog=bytes.AsSpan(16).ToArray();byte[]? catalog=null;
        try {
            catalog=WindowsDpapi.Unprotect(protectedCatalog,purpose);
            if(catalog.Length>MaxCatalogBytes)throw new VaultDataException("Encrypted catalog exceeds its limit");
            var reader=new VaultReader(catalog);
            if(reader.Integer()!=version)throw new VaultUnsupportedVersionException();
            if(new Guid(reader.Take(16))!=profileId)throw new VaultDataException("Encrypted catalog belongs to another profile");
            var passwordCount=reader.Integer();var paymentCount=reader.Integer();var addressCount=version>=2?reader.Integer():0;var formValueCount=version>=3?reader.Integer():0;
            if(passwordCount<0 || passwordCount>MaxPasswords || paymentCount<0 || paymentCount>MaxPayments || addressCount<0 || addressCount>MaxAddresses || formValueCount<0 || formValueCount>MaxFormValues)throw new VaultDataException("Encrypted catalog record quota is invalid");
            var passwords=new PasswordRow[passwordCount];var payments=new PaymentRow[paymentCount];var ids=new HashSet<Guid>();var keys=new HashSet<string>(StringComparer.Ordinal);
            byte[] Sealed(ref VaultReader source,int maximum=MaxSealedRecordBytes){var length=source.Integer();if(length<=0 || length>maximum)throw new VaultDataException("Encrypted record size is invalid");return source.Take(length).ToArray();}
            Guid Identifier(ref VaultReader source){var id=new Guid(source.Take(16));if(id==Guid.Empty || !ids.Add(id))throw new VaultDataException("Encrypted catalog record ID is invalid or duplicated");return id;}
            byte[] Key(ref VaultReader source,int kind){var key=source.Take(32).ToArray();if(!keys.Add(kind+":"+Convert.ToHexString(key)))throw new VaultDataException("Encrypted catalog contains duplicate keys");return key;}
            for(var i=0;i<passwordCount;i++){
                var id=Identifier(ref reader);var label=VaultEncoding.Label(reader.Text(512));var url=reader.Text(32768);var origin=reader.Text(32768);var canonical=VaultEncoding.Url(url);
                if(canonical.Url!=url || canonical.Origin!=origin)throw new VaultDataException("Encrypted password site metadata is invalid");
                var created=VaultEncoding.Time(reader.Long());var modified=VaultEncoding.Time(reader.Long());var key=Key(ref reader,1);var secret=Sealed(ref reader);
                passwords[i]=new(new(id,label,url,origin,created,modified),key,secret);
            }
            for(var i=0;i<paymentCount;i++){
                var id=Identifier(ref reader);var label=VaultEncoding.Label(reader.Text(512));var last=reader.Text(4);if(last.Length!=4 || last.Any(value=>value is <'0' or >'9'))throw new VaultDataException("Encrypted payment display metadata is invalid");
                var ticks=reader.Long();var used=ticks==-1 ? (DateTimeOffset?)null : VaultEncoding.Time(ticks);var created=VaultEncoding.Time(reader.Long());var modified=VaultEncoding.Time(reader.Long());var key=Key(ref reader,2);var secret=Sealed(ref reader);
                payments[i]=new(new(id,label,last,used,created,modified),key,secret);
            }
            var addresses=new AddressRow[addressCount];
            for(var i=0;i<addressCount;i++){
                var id=Identifier(ref reader);var label=VaultEncoding.Label(reader.Text(512));var format=AddressPayload.Name(reader.Text(64));var ticks=reader.Long();var sourceModified=ticks==-1?(DateTimeOffset?)null:VaultEncoding.Time(ticks);var created=VaultEncoding.Time(reader.Long());var modified=VaultEncoding.Time(reader.Long());
                addresses[i]=new(new(id,label,format,sourceModified,created,modified),Key(ref reader,3),Sealed(ref reader,MaxSealedAddressBytes));
            }
            var formValues=new FormValueRow[formValueCount];
            string? OptionalText(ref VaultReader source,int maximum){var present=source.Integer();if(present is not (0 or 1))throw new VaultDataException("Encrypted metadata presence is invalid");return present==0?null:source.Text(maximum);}
            DateTimeOffset? OptionalTime(ref VaultReader source){var ticks=source.Long();return ticks==-1?null:VaultEncoding.Time(ticks);}
            for(var i=0;i<formValueCount;i++){
                var id=Identifier(ref reader);var fieldKey=FormValuePayload.FieldKey(reader.Text(512));var origin=FormValuePayload.Origin(OptionalText(ref reader,32768));
                var sourceCreated=OptionalTime(ref reader);var sourceUsed=OptionalTime(ref reader);var rawCount=reader.Long();if(rawCount < -1)throw new VaultDataException("Encrypted metadata count is invalid");long? count=rawCount==-1?null:rawCount;
                var provenance=OptionalText(ref reader,1024);if(provenance!=null)FormValuePayload.Metadata(provenance,1024);
                var created=VaultEncoding.Time(reader.Long());var modified=VaultEncoding.Time(reader.Long());
                formValues[i]=new(new(id,fieldKey,origin,sourceCreated,sourceUsed,count,provenance,created,modified),Key(ref reader,4),Sealed(ref reader));
            }
            if(!reader.End)throw new VaultDataException("Encrypted catalog has trailing data");
            return new(profileId,purpose,bytes,passwords,payments,addresses,formValues);
        }catch(ArgumentException){throw new VaultDataException("Encrypted catalog metadata is invalid");}
        finally {if(catalog!=null)CryptographicOperations.ZeroMemory(catalog);CryptographicOperations.ZeroMemory(protectedCatalog);}
    }
    internal byte[] ExportEncryptedBlob()=>encrypted.ToArray();

    // Clearing filters sealed rows only: it never decrypts secret fields. The
    // profile owner must compare the old snapshot before committing this new
    // one and redact its recovery copy before publishing the cleared primary.
    internal Task<WindowsDataVault> PrepareClearAsync(bool passwords,bool payments,CancellationToken cancellation=default)=>PrepareClearAsync(passwords,payments,false,cancellation);
    internal Task<WindowsDataVault> PrepareClearAsync(bool passwords,bool payments,bool addresses,CancellationToken cancellation=default)=>PrepareClearAsync(passwords,payments,addresses,false,cancellation);
    internal Task<WindowsDataVault> PrepareClearAsync(bool passwords,bool payments,bool addresses,bool formValues,CancellationToken cancellation=default)=>Work(token=>{
        token.ThrowIfCancellationRequested();
        if((!passwords || passwordRows.Length==0) && (!payments || paymentRows.Length==0) && (!addresses || addressRows.Length==0) && (!formValues || formValueRows.Length==0))return this;
        return Candidate(passwords?[]:passwordRows,payments?[]:paymentRows,token,addresses?[]:addressRows,formValues?[]:formValueRows);
    },cancellation);

    internal Task<WindowsDataVault> PrepareRemoveAsync(VaultRecordKind kind,Guid id,CancellationToken cancellation=default)
    {
        if(id==Guid.Empty || !Enum.IsDefined(kind))throw new ArgumentException("Choose an existing saved record");
        return Work(token=>{
            token.ThrowIfCancellationRequested();
            if(kind==VaultRecordKind.FormValue){if(!formValueRows.Any(value=>value.Metadata.Id==id))throw new KeyNotFoundException("Saved form record not found");return Candidate(passwordRows,paymentRows,token,formValues:formValueRows.Where(value=>value.Metadata.Id!=id).ToArray());}
            if(kind==VaultRecordKind.Address){if(!addressRows.Any(value=>value.Metadata.Id==id))throw new KeyNotFoundException("Address record not found");return Candidate(passwordRows,paymentRows,token,addressRows.Where(value=>value.Metadata.Id!=id).ToArray());}
            if(kind==VaultRecordKind.Password){if(!passwordRows.Any(value=>value.Metadata.Id==id))throw new KeyNotFoundException("Password record not found");return Candidate(passwordRows.Where(value=>value.Metadata.Id!=id).ToArray(),paymentRows,token);}
            if(!paymentRows.Any(value=>value.Metadata.Id==id))throw new KeyNotFoundException("Payment record not found");return Candidate(passwordRows,paymentRows.Where(value=>value.Metadata.Id!=id).ToArray(),token);
        },cancellation);
    }
    internal Task<WindowsDataVault> PreparePasswordUpdateAsync(Guid id,VaultPasswordInput input,CancellationToken cancellation=default)
    {if(id==Guid.Empty)throw new ArgumentException("Choose an existing password record");return PreparePasswordUpsertAsync(input,id,cancellation);}
    internal Task<WindowsDataVault> PreparePaymentUpdateAsync(Guid id,VaultPaymentInput input,CancellationToken cancellation=default)
    {if(id==Guid.Empty)throw new ArgumentException("Choose an existing payment record");return PreparePaymentUpsertAsync(input,id,cancellation);}

    // Null replacement ID is ADD ONLY. A collision never silently overwrites.
    // Explicit replace retains ID/creation date, advances modification time only
    // on actual change, and still rejects collisions with any OTHER record.
    internal Task<WindowsDataVault> PreparePasswordUpsertAsync(VaultPasswordInput input,Guid? replaceRecordId=null,CancellationToken cancellation=default)
    {
        ArgumentNullException.ThrowIfNull(input);if(replaceRecordId==Guid.Empty)throw new ArgumentException("Replacement ID must not be empty");
        return Work(token=>{
            token.ThrowIfCancellationRequested();var old=replaceRecordId.HasValue ? passwordRows.SingleOrDefault(value=>value.Metadata.Id==replaceRecordId.Value)??throw new KeyNotFoundException("Password record not found") : null;
            var plaintext=input.Capture();
            try {
                var fields=VaultEncoding.ParseSecret(plaintext,1).Fields;var key=DuplicateKey(1,input.Url,plaintext.AsSpan(fields[0].Offset,fields[0].Length));
                var collision=passwordRows.FirstOrDefault(value=>CryptographicOperations.FixedTimeEquals(value.Key,key));
                if(collision!=null && collision.Metadata.Id!=replaceRecordId)throw new VaultDuplicateKeyException(collision.Metadata.Id);
                if(old!=null){var previous=Unseal(old.Metadata.Id,1,old.Sealed);try{if(old.Metadata.Label==input.Label && old.Metadata.Url==input.Url && old.Metadata.Origin==input.Origin && CryptographicOperations.FixedTimeEquals(previous,plaintext)){token.ThrowIfCancellationRequested();return this;}}finally{CryptographicOperations.ZeroMemory(previous);}}
                if(old==null && passwordRows.Length>=MaxPasswords)throw new VaultDataException("Password quota exceeded");
                var id=old?.Metadata.Id??Guid.NewGuid();var metadata=new VaultPasswordMetadata(id,input.Label,input.Url,input.Origin,old?.Metadata.CreatedUtc??input.CreatedUtc,old==null ? input.ModifiedUtc : DateTimeOffset.UtcNow);
                var row=new PasswordRow(metadata,key,Seal(id,1,plaintext));var next=passwordRows.Where(value=>value.Metadata.Id!=id).Append(row).ToArray();
                return Candidate(next,paymentRows,token);
            }finally{CryptographicOperations.ZeroMemory(plaintext);}
        },cancellation);
    }
    internal Task<WindowsDataVault> PreparePaymentUpsertAsync(VaultPaymentInput input,Guid? replaceRecordId=null,CancellationToken cancellation=default)
    {
        ArgumentNullException.ThrowIfNull(input);if(replaceRecordId==Guid.Empty)throw new ArgumentException("Replacement ID must not be empty");
        return Work(token=>{
            token.ThrowIfCancellationRequested();var old=replaceRecordId.HasValue ? paymentRows.SingleOrDefault(value=>value.Metadata.Id==replaceRecordId.Value)??throw new KeyNotFoundException("Payment record not found") : null;
            var plaintext=input.Capture();
            try {
                var fields=VaultEncoding.ParseSecret(plaintext,2).Fields;var key=DuplicateKey(2,"",plaintext.AsSpan(fields[0].Offset,fields[0].Length));
                var collision=paymentRows.FirstOrDefault(value=>CryptographicOperations.FixedTimeEquals(value.Key,key));
                if(collision!=null && collision.Metadata.Id!=replaceRecordId)throw new VaultDuplicateKeyException(collision.Metadata.Id);
                if(old!=null){var previous=Unseal(old.Metadata.Id,2,old.Sealed);try{if(old.Metadata.Label==input.Label && CryptographicOperations.FixedTimeEquals(previous,plaintext)){token.ThrowIfCancellationRequested();return this;}}finally{CryptographicOperations.ZeroMemory(previous);}}
                if(old==null && paymentRows.Length>=MaxPayments)throw new VaultDataException("Payment quota exceeded");
                var id=old?.Metadata.Id??Guid.NewGuid();var metadata=new VaultPaymentMetadata(id,input.Label,input.LastFour,input.LastUsedUtc,old?.Metadata.CreatedUtc??input.CreatedUtc,old==null ? input.ModifiedUtc : DateTimeOffset.UtcNow);
                var row=new PaymentRow(metadata,key,Seal(id,2,plaintext));var next=paymentRows.Where(value=>value.Metadata.Id!=id).Append(row).ToArray();
                return Candidate(passwordRows,next,token);
            }finally{CryptographicOperations.ZeroMemory(plaintext);}
        },cancellation);
    }
    private WindowsDataVault Candidate(PasswordRow[] passwords,PaymentRow[] payments,CancellationToken cancellation,AddressRow[]? addresses=null,FormValueRow[]? formValues=null)
    {
        cancellation.ThrowIfCancellationRequested();
        addresses??=addressRows;formValues??=formValueRows;
        if(passwords.Length>MaxPasswords || payments.Length>MaxPayments || addresses.Length>MaxAddresses || formValues.Length>MaxFormValues || 36+passwords.Sum(PasswordSize)+payments.Sum(PaymentSize)+addresses.Sum(AddressSize)+formValues.Sum(FormValueSize)>MaxCatalogBytes)throw new VaultDataException("Saved data exceeds its record or byte quota");
        var next=new WindowsDataVault(ProfileId,entropy.ToArray(),[],passwords,payments,addresses,formValues);var blob=next.Encode();cancellation.ThrowIfCancellationRequested();return new(ProfileId,entropy.ToArray(),blob,passwords,payments,addresses,formValues);
    }

    internal Task<VaultImportPreparation> PrepareImportAsync(IReadOnlyList<VaultPasswordInput> passwords,IReadOnlyList<VaultPaymentInput> payments,CancellationToken cancellation=default)
        =>PrepareImportAsync(passwords,payments,Array.Empty<VaultAddressInput>(),cancellation);
    internal Task<VaultImportPreparation> PrepareImportAsync(IReadOnlyList<VaultPasswordInput> passwords,IReadOnlyList<VaultPaymentInput> payments,IReadOnlyList<VaultAddressInput> addresses,CancellationToken cancellation=default)
    {
        if(passwords.Count>MaxPasswords || payments.Count>MaxPayments || addresses.Count>MaxAddresses)throw new VaultDataException("Vault import batch exceeds its record quota");
        var passwordInputs=passwords.ToArray();var paymentInputs=payments.ToArray();var addressInputs=addresses.ToArray();
        return Work(token=>{
            var nextPasswords=passwordRows.ToList();var nextPayments=paymentRows.ToList();var nextAddresses=addressRows.ToList();var keys=passwordRows.Select(value=>"1:"+Convert.ToHexString(value.Key)).Concat(paymentRows.Select(value=>"2:"+Convert.ToHexString(value.Key))).Concat(addressRows.Select(value=>"3:"+Convert.ToHexString(value.Key))).ToHashSet(StringComparer.Ordinal);
            var duplicates=0;var passwordAdded=0;var paymentAdded=0;var addressAdded=0;
            long catalogSize=36+passwordRows.Sum(PasswordSize)+paymentRows.Sum(PaymentSize)+addressRows.Sum(AddressSize)+formValueRows.Sum(FormValueSize);
            foreach(var input in passwordInputs){
                token.ThrowIfCancellationRequested();var plaintext=input.Capture();
                try {
                    var fields=VaultEncoding.ParseSecret(plaintext,1).Fields;var username=plaintext.AsSpan(fields[0].Offset,fields[0].Length);var key=DuplicateKey(1,input.Url,username);
                    if(!keys.Add("1:"+Convert.ToHexString(key))){duplicates++;continue;}
                    if(nextPasswords.Count>=MaxPasswords)throw new VaultDataException("Password quota exceeded; no vault snapshot was changed");
                    var id=Guid.NewGuid();var row=new PasswordRow(new(id,input.Label,input.Url,input.Origin,input.CreatedUtc,input.ModifiedUtc),key,Seal(id,1,plaintext));
                    catalogSize+=PasswordSize(row);if(catalogSize>MaxCatalogBytes)throw new VaultDataException("Encrypted vault exceeds its byte quota");nextPasswords.Add(row);passwordAdded++;
                }finally{CryptographicOperations.ZeroMemory(plaintext);}
            }
            foreach(var input in paymentInputs){
                token.ThrowIfCancellationRequested();var plaintext=input.Capture();
                try {
                    var fields=VaultEncoding.ParseSecret(plaintext,2).Fields;var number=plaintext.AsSpan(fields[0].Offset,fields[0].Length);var key=DuplicateKey(2,"",number);
                    if(!keys.Add("2:"+Convert.ToHexString(key))){duplicates++;continue;}
                    if(nextPayments.Count>=MaxPayments)throw new VaultDataException("Payment quota exceeded; no vault snapshot was changed");
                    var id=Guid.NewGuid();var row=new PaymentRow(new(id,input.Label,input.LastFour,input.LastUsedUtc,input.CreatedUtc,input.ModifiedUtc),key,Seal(id,2,plaintext));
                    catalogSize+=PaymentSize(row);if(catalogSize>MaxCatalogBytes)throw new VaultDataException("Encrypted vault exceeds its byte quota");nextPayments.Add(row);paymentAdded++;
                }finally{CryptographicOperations.ZeroMemory(plaintext);}
            }
            foreach(var input in addressInputs){token.ThrowIfCancellationRequested();var plaintext=input.Capture();try{
                var key=DuplicateKey(3,"",plaintext);if(!keys.Add("3:"+Convert.ToHexString(key))){duplicates++;continue;}
                if(nextAddresses.Count>=MaxAddresses)throw new VaultDataException("Address quota exceeded");var id=Guid.NewGuid();var row=new AddressRow(new(id,input.Label,input.SourceFormat,input.SourceModifiedUtc,input.CreatedUtc,input.ModifiedUtc),key,Seal(id,3,plaintext));catalogSize+=AddressSize(row);if(catalogSize>MaxCatalogBytes)throw new VaultDataException("Encrypted vault exceeds its byte quota");nextAddresses.Add(row);addressAdded++;
            }finally{CryptographicOperations.ZeroMemory(plaintext);}}
            token.ThrowIfCancellationRequested();if(passwordAdded==0 && paymentAdded==0 && addressAdded==0)return new VaultImportPreparation(this,0,0,duplicates);
            var next=new WindowsDataVault(ProfileId,entropy.ToArray(),[],nextPasswords.ToArray(),nextPayments.ToArray(),nextAddresses.ToArray(),formValueRows);
            var blob=next.Encode();token.ThrowIfCancellationRequested();
            return new VaultImportPreparation(new(ProfileId,entropy.ToArray(),blob,next.passwordRows,next.paymentRows,next.addressRows,next.formValueRows),passwordAdded,paymentAdded,duplicates,addressAdded);
        },cancellation);
    }
    internal Task<VaultPasswordReadLease> ReadPasswordAsync(Guid id,CancellationToken cancellation=default)
    {var row=passwordRows.SingleOrDefault(value=>value.Metadata.Id==id)??throw new KeyNotFoundException("Password record not found");return Work(token=>{token.ThrowIfCancellationRequested();var bytes=Unseal(id,1,row.Sealed);try{token.ThrowIfCancellationRequested();return new VaultPasswordReadLease(bytes);}catch{CryptographicOperations.ZeroMemory(bytes);throw;}},cancellation);}
    internal Task<VaultPaymentReadLease> ReadPaymentAsync(Guid id,CancellationToken cancellation=default)
    {var row=paymentRows.SingleOrDefault(value=>value.Metadata.Id==id)??throw new KeyNotFoundException("Payment record not found");return Work(token=>{token.ThrowIfCancellationRequested();var bytes=Unseal(id,2,row.Sealed);try{token.ThrowIfCancellationRequested();return new VaultPaymentReadLease(bytes);}catch{CryptographicOperations.ZeroMemory(bytes);throw;}},cancellation);}

    private byte[] DuplicateKey(int kind,string url,ReadOnlySpan<byte> value)
    {using var hash=IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256,entropy);hash.AppendData(new[]{(byte)kind});hash.AppendData(VaultEncoding.Utf8.GetBytes(url));hash.AppendData(new byte[]{0});hash.AppendData(value);return hash.GetHashAndReset();}
    private byte[] RecordEntropy(Guid id,int kind)
    {using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);hash.AppendData(entropy);hash.AppendData("record-v1"u8);hash.AppendData(id.ToByteArray());hash.AppendData(new[]{(byte)kind});return hash.GetHashAndReset();}
    private byte[] Seal(Guid id,int kind,byte[] bytes){var key=RecordEntropy(id,kind);try{var result=WindowsDpapi.Protect(bytes,key);if(result.Length>(kind==3?MaxSealedAddressBytes:MaxSealedRecordBytes))throw new VaultDataException("Encrypted record exceeds its byte limit");return result;}finally{CryptographicOperations.ZeroMemory(key);}}
    private byte[] Unseal(Guid id,int kind,byte[] bytes){var key=RecordEntropy(id,kind);try{return WindowsDpapi.Unprotect(bytes,key);}finally{CryptographicOperations.ZeroMemory(key);}}
    private static byte[] PurposeEntropy(Guid id,ReadOnlySpan<byte> additional)
    {if(id==Guid.Empty || additional.Length>1024)throw new ArgumentException("A stable nonempty profile ID and bounded optional entropy are required");using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);hash.AppendData("WebKitForWindows.WindowsDataVault.CurrentUser.v1"u8);hash.AppendData(id.ToByteArray());hash.AppendData(additional);return hash.GetHashAndReset();}
    private static long TextSize(string value)=>4+VaultEncoding.Utf8.GetByteCount(value);
    private static long PasswordSize(PasswordRow value)=>16+TextSize(value.Metadata.Label)+TextSize(value.Metadata.Url)+TextSize(value.Metadata.Origin)+16+32+4+value.Sealed.Length;
    private static long PaymentSize(PaymentRow value)=>16+TextSize(value.Metadata.Label)+TextSize(value.Metadata.LastFour)+24+32+4+value.Sealed.Length;
    private byte[] Encode()
    {
        using var memory=new MemoryStream();
        try {
            using(var writer=new BinaryWriter(memory,VaultEncoding.Utf8,true)){
                writer.Write(3);writer.Write(ProfileId.ToByteArray());writer.Write(passwordRows.Length);writer.Write(paymentRows.Length);writer.Write(addressRows.Length);writer.Write(formValueRows.Length);
                void Text(string value){var bytes=VaultEncoding.Utf8.GetBytes(value);writer.Write(bytes.Length);writer.Write(bytes);}
                void Secret(byte[] key,byte[] ciphertext){writer.Write(key);writer.Write(ciphertext.Length);writer.Write(ciphertext);if(memory.Length>MaxCatalogBytes)throw new VaultDataException("Encrypted catalog exceeds its byte quota");}
                foreach(var value in passwordRows){var meta=value.Metadata;writer.Write(meta.Id.ToByteArray());Text(meta.Label);Text(meta.Url);Text(meta.Origin);writer.Write(meta.CreatedUtc.UtcTicks);writer.Write(meta.ModifiedUtc.UtcTicks);Secret(value.Key,value.Sealed);}
                foreach(var value in paymentRows){var meta=value.Metadata;writer.Write(meta.Id.ToByteArray());Text(meta.Label);Text(meta.LastFour);writer.Write(meta.LastUsedUtc?.UtcTicks??-1);writer.Write(meta.CreatedUtc.UtcTicks);writer.Write(meta.ModifiedUtc.UtcTicks);Secret(value.Key,value.Sealed);}
                foreach(var value in addressRows){var meta=value.Metadata;writer.Write(meta.Id.ToByteArray());Text(meta.Label);Text(meta.SourceFormat);writer.Write(meta.SourceModifiedUtc?.UtcTicks??-1);writer.Write(meta.CreatedUtc.UtcTicks);writer.Write(meta.ModifiedUtc.UtcTicks);Secret(value.Key,value.Sealed);}
                void OptionalText(string? value){writer.Write(value==null?0:1);if(value!=null)Text(value);}
                foreach(var value in formValueRows){var meta=value.Metadata;writer.Write(meta.Id.ToByteArray());Text(meta.FieldKey);OptionalText(meta.Origin);writer.Write(meta.SourceCreatedUtc?.UtcTicks??-1);writer.Write(meta.SourceLastUsedUtc?.UtcTicks??-1);writer.Write(meta.UseCount??-1);OptionalText(meta.SourceProvenance);writer.Write(meta.CreatedUtc.UtcTicks);writer.Write(meta.ModifiedUtc.UtcTicks);Secret(value.Key,value.Sealed);}
            }
            var plaintext=memory.ToArray();byte[]? ciphertext=null;
            try{ciphertext=WindowsDpapi.Protect(plaintext,entropy);if(ciphertext.Length+16>MaxEncryptedBlobBytes)throw new VaultDataException("Encrypted vault exceeds its byte quota");var result=new byte[ciphertext.Length+16];Magic.CopyTo(result,0);BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(8),3);BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(12),ciphertext.Length);ciphertext.CopyTo(result,16);return result;}
            finally{CryptographicOperations.ZeroMemory(plaintext);if(ciphertext!=null)CryptographicOperations.ZeroMemory(ciphertext);}
        }finally{if(memory.TryGetBuffer(out var buffer))CryptographicOperations.ZeroMemory(buffer.AsSpan());}
    }
    private static async Task<T> Work<T>(Func<CancellationToken,T> action,CancellationToken cancellation)
    {
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(cancellation);deadline.CancelAfter(TimeSpan.FromSeconds(30));
        await Workers.WaitAsync(deadline.Token).ConfigureAwait(false);
        try{return await Task.Run(()=>action(deadline.Token),deadline.Token).ConfigureAwait(false);}catch(Exception) when(deadline.IsCancellationRequested){deadline.Token.ThrowIfCancellationRequested();throw;}finally{Workers.Release();}
    }
}
