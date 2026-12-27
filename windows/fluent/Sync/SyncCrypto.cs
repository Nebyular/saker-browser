using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace SakerBrowser;

// Saker Sync's keys and encryption, protocol version 2 (saker-sync-server: docs/sync/saker-sync-v2.md and -v1.md, section 3).
// Nothing here touches the network, the disk or the profile, so it is checked directly against the spec's test vectors.
internal static class SyncCrypto
{
    internal static readonly byte[] BundleAad="saker-sync v2 bundle"u8.ToArray();
    // Parameters for new accounts and passphrase changes.
    internal const int DefaultMemoryKiB=65_536,DefaultIterations=3,SaltBytes=16,MinimumPassphraseLength=12;
    private static readonly byte[] Order=Convert.FromHexString("ffffffff00000000ffffffffffffffffbce6faada7179e84f3b9cac2fc632551");

    // What Saker accepts from a server: nothing weaker than the defaults, so a hostile one can't make guessing the passphrase
    // cheaper, and a salt of exactly 16 bytes, so it can't hand every account one short salt.
    internal static bool Acceptable(int memoryKiB,int iterations,byte[] salt)=>
        memoryKiB is >=DefaultMemoryKiB and <=1_048_576&&iterations is >=DefaultIterations and <=10&&salt.Length==SaltBytes;

    internal static int PassphraseLength(string passphrase)=>new System.Globalization.StringInfo(passphrase.Normalize(NormalizationForm.FormC)).LengthInTextElements;

    // Slow on purpose (about a second): call it off the UI thread.
    internal static SyncKeys DeriveKeys(string username,string passphrase,byte[] kdfSalt,int memoryKiB,int iterations,CancellationToken cancellation=default)
    {
        if(!Acceptable(memoryKiB,iterations,kdfSalt))throw new SyncException(SyncError.WeakParameters);
        var password=GC.AllocateArray<byte>(Encoding.UTF8.GetMaxByteCount(passphrase.Length*3),pinned:true);byte[]? stretched=null;
        try{
            int length=Encoding.UTF8.GetBytes(passphrase.Normalize(NormalizationForm.FormC),password);
            stretched=SyncArgon2.Id(password.AsSpan(0,length),AccountSalt(username,kdfSalt),memoryKiB,iterations,32,cancellation);
            return new(Hkdf(stretched,"saker-sync v2 master",32),SigningKey(stretched));
        }finally{CryptographicOperations.ZeroMemory(password);if(stretched!=null)CryptographicOperations.ZeroMemory(stretched);}
    }

    // The username is in the salt, so a server can't prepare guesses once for all its accounts.
    internal static byte[] AccountSalt(string username,byte[] kdfSalt)=>Hkdf(kdfSalt,"saker-sync v2 salt|"+username.ToLowerInvariant(),16);

    internal static byte[] SigningKey(byte[] stretched)
    {
        for(int n=0;;n++){
            var candidate=Hkdf(stretched,"saker-sync v2 sign|"+n.ToString(System.Globalization.CultureInfo.InvariantCulture),32);
            if(ValidSigningKey(candidate))return candidate;
        }
    }

    internal static bool ValidSigningKey(ReadOnlySpan<byte> key)=>key.Length==32&&key.IndexOfAnyExcept((byte)0)>=0&&key.SequenceCompareTo(Order)<0;

    internal static byte[] Hkdf(byte[] input,string info,int length)=>HKDF.DeriveKey(HashAlgorithmName.SHA256,input,length,info:Encoding.UTF8.GetBytes(info));

    // MARK: Proofs (section 7.3)

    internal static byte[] ProofMessage(string purpose,string username,string host,byte[] spki,byte[] challenge,byte[] detail)
    {
        using var output=new MemoryStream();Span<byte> size=stackalloc byte[4];
        foreach(byte[] part in (byte[][])["saker-sync v2 proof"u8.ToArray(),Encoding.UTF8.GetBytes(purpose),Encoding.UTF8.GetBytes(username.ToLowerInvariant()),Encoding.UTF8.GetBytes(host),spki,challenge,detail]){
            BinaryPrimitives.WriteInt32BigEndian(size,part.Length);output.Write(size);output.Write(part);
        }
        return output.ToArray();
    }

    // The host and port a proof names, from the address the user gave.
    internal static string ProofHost(Uri address)
    {
        string host=address.IdnHost.ToLowerInvariant().Trim('[',']');
        if(IPAddress.TryParse(host,out var ip)&&address.HostNameType is UriHostNameType.IPv4 or UriHostNameType.IPv6){
            // An address with a scope means something only on this device.
            if(ip.AddressFamily==AddressFamily.InterNetworkV6&&(ip.ScopeId!=0||host.Contains('%')))throw new SyncException(SyncError.InvalidAddress);
            host=ip.AddressFamily==AddressFamily.InterNetworkV6?"["+ip+"]":ip.ToString();
        }
        return host+":"+address.Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    // MARK: AES-256-GCM

    internal readonly record struct Sealed(byte[] Nonce,byte[] Ciphertext);

    // The ciphertext ends with the 16-byte tag.
    internal static Sealed Seal(ReadOnlySpan<byte> plaintext,byte[] key,byte[] aad,byte[]? nonce=null)
    {
        nonce??=RandomNumberGenerator.GetBytes(12);
        var output=new byte[plaintext.Length+16];
        using var aes=new AesGcm(key,16);
        aes.Encrypt(nonce,plaintext,output.AsSpan(0,plaintext.Length),output.AsSpan(plaintext.Length),aad);
        return new(nonce,output);
    }

    // Null when it doesn't open.
    internal static byte[]? Open(byte[]? nonce,byte[]? ciphertext,byte[] key,byte[] aad)
    {
        if(key.Length!=32||nonce is not {Length:12}||ciphertext is not {Length:>=16})return null;
        var output=new byte[ciphertext.Length-16];
        try{
            using var aes=new AesGcm(key,16);
            aes.Decrypt(nonce,ciphertext.AsSpan(0,output.Length),ciphertext.AsSpan(output.Length),output,aad);
            return output;
        }catch(AuthenticationTagMismatchException){return null;}
    }

    // Binds a payload to its space, collection and id. Version 2 keeps version 1's label.
    internal static byte[] RecordAad(string space,string collection,string id)=>Encoding.UTF8.GetBytes("saker-sync v1|"+space+"|"+collection+"|"+id);

    // MARK: Record ids (section 3.4)

    internal static string RecordId(byte[] idKey,string collection,string naturalKey)=>
        Base32(HMACSHA256.HashData(idKey,Encoding.UTF8.GetBytes(collection+"\n"+naturalKey)))[..26];

    // RFC 4648 base32, lower case, without padding.
    internal static string Base32(ReadOnlySpan<byte> data)
    {
        const string alphabet="abcdefghijklmnopqrstuvwxyz234567";
        var output=new StringBuilder(data.Length*8/5+1);int buffer=0,bits=0;
        foreach(byte value in data){
            buffer=(buffer<<8|value)&0xFFFF;bits+=8;
            while(bits>=5){output.Append(alphabet[buffer>>(bits-5)&31]);bits-=5;}
        }
        if(bits>0)output.Append(alphabet[buffer<<(5-bits)&31]);
        return output.ToString();
    }

    // Section 5.4: scheme and host in lower case, default port and fragment removed, an empty path becomes "/"; the path and query
    // are otherwise kept as they are. Null for anything but http(s) with a host.
    internal static string? NormalisedUrl(string text)
    {
        int schemeEnd=text.IndexOf("://",StringComparison.Ordinal);if(schemeEnd<0)return null;
        string scheme=text[..schemeEnd].ToLowerInvariant();if(scheme is not ("http" or "https"))return null;
        string rest=text[(schemeEnd+3)..];int hash=rest.IndexOf('#');if(hash>=0)rest=rest[..hash];
        int end=rest.AsSpan().IndexOfAny('/','?');if(end<0)end=rest.Length;
        string host=rest[..end],tail=rest[end..],port="";
        host=host[(host.LastIndexOf('@')+1)..];
        int colon=host.LastIndexOf(':');
        if(colon>=0&&!host[colon..].Contains(']')){port=host[(colon+1)..];host=host[..colon];}
        if(host.Length==0)return null;
        if(scheme=="http"&&port=="80"||scheme=="https"&&port=="443")port="";
        return scheme+"://"+host.ToLowerInvariant()+(port==""?"":":"+port)+(tail.StartsWith('/')?"":"/")+tail;
    }

    // The first 16 bytes of the SHA-256.
    internal static UInt128 Digest(ReadOnlySpan<byte> data)
    {
        Span<byte> hash=stackalloc byte[32];SHA256.HashData(data,hash);
        return BinaryPrimitives.ReadUInt128BigEndian(hash);
    }
}

// What a passphrase gives. The signing key is needed only while signing in or changing the passphrase, and is never stored.
internal sealed class SyncKeys(byte[] masterKey,byte[] signingKey) : IDisposable
{
    internal byte[] MasterKey {get;}=masterKey;
    private readonly ECDsa signing=ECDsa.Create(new ECParameters{Curve=ECCurve.NamedCurves.nistP256,D=signingKey});
    internal ReadOnlySpan<byte> SigningKey=>signingKey;

    // 65 bytes: 0x04, x, y.
    internal byte[] PublicKey()
    {
        var q=signing.ExportParameters(false).Q;var output=new byte[65];
        output[0]=4;byte[] x=q.X!,y=q.Y!;x.CopyTo(output,33-x.Length);y.CopyTo(output,65-y.Length);
        return output;
    }

    // r then s, 32 bytes each.
    internal byte[] Sign(byte[] message)=>signing.SignData(message,HashAlgorithmName.SHA256,DSASignatureFormat.IeeeP1363FixedFieldConcatenation);

    internal static bool Verify(byte[] publicKey,byte[] message,byte[] signature)
    {
        using var key=ECDsa.Create(new ECParameters{Curve=ECCurve.NamedCurves.nistP256,Q=new(){X=publicKey[1..33],Y=publicKey[33..]}});
        return key.VerifyData(message,signature,HashAlgorithmName.SHA256,DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
    }

    // The master key lives on in the session's secrets; only the signing key goes.
    public void Dispose(){signing.Dispose();CryptographicOperations.ZeroMemory(signingKey);}
}
