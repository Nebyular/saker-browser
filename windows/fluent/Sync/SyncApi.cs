using System.Globalization;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;

namespace SakerBrowser;

// What travels between Saker and the server (spec section 7).

internal sealed record SyncLimits(int RecordBytes=262_144,int BatchRecords=500,int BatchBytes=4_194_304,long AccountBytes=1_073_741_824);
internal sealed record SyncInfo(string Server,string Version,IReadOnlyList<int> Protocol,string Registration,SyncLimits Limits);
internal sealed record SyncKdf(byte[] Salt,int Memory,int Iterations);
internal sealed record SyncWrappedBundle(byte[] Nonce,byte[] Ciphertext,long Revision);
internal sealed record SyncSignedIn(string Device,string Token);
internal sealed record SyncDevice(string Id,string Name,string Platform,DateTimeOffset? Created,DateTimeOffset? LastSeen,bool Current);
internal sealed record SyncProof(byte[] Challenge,string Host,byte[] Spki,byte[] Signature);

// One record as the server stores it. `IfCursor` is only sent: store it only if the server's copy still has this cursor, or for 0 only
// if it has none.
internal sealed record SyncEnvelope(string Space,string Collection,string Id,byte[]? Nonce,byte[]? Ciphertext,bool Deleted,long Cursor=0,long? IfCursor=null)
{
    // What the record takes in memory, near enough: all of it, not just what is encrypted.
    internal long Size=>(Ciphertext?.Length??0)+(Nonce?.Length??0)+Space.Length+Collection.Length+Id.Length+64;
    // What it takes in a request.
    internal int WireSize=>(Ciphertext?.Length??0)*4/3+256;
}

internal sealed record SyncPage(IReadOnlyList<SyncEnvelope> Records,long Cursor,bool More,long BundleRevision,long Oldest);

// Limits on reading records page by page, fixed here: what the server says of itself doesn't count.
internal sealed class SyncReadLimit(int maxRecords=SyncReadLimit.Records,long maxBytes=1L<<30)
{
    // The most a sync downloads; a server sending more is refused rather than filling the memory or the disk.
    internal const int Records=250_000,Pages=10_000;
    private long count,size,pages;

    internal void Take(SyncPage page,long since)
    {
        // Pages that lead nowhere: empty, or a cursor that stands still, with more to come.
        if(page.More&&(page.Records.Count==0||page.Cursor<=since))throw new SyncException(SyncError.BadResponse);
        count+=page.Records.Count;size+=page.Records.Sum(r=>r.Size);pages++;
        if(count>maxRecords||size>maxBytes||pages>Pages)throw new SyncException(SyncError.TooMuchData);
    }
}

// The certificate a server presented.
internal sealed record SyncCertificate(byte[] Spki,string Subject,DateTimeOffset? ValidUntil)
{
    // Lower-case hex SHA-256 of the SubjectPublicKeyInfo: what Saker pins and the server's admin pages show.
    internal string Pin=>Convert.ToHexStringLower(Spki);
    // In groups of four, easier to compare by eye.
    internal string Grouped=>string.Join(' ',Pin.Chunk(4).Select(c=>new string(c)));

    internal static SyncCertificate From(X509Certificate certificate)
    {
        using var full=X509CertificateLoader.LoadCertificate(certificate.GetRawCertData());
        // The subject is whatever the certificate's maker wrote, shown before anyone trusts it: one short, clean line.
        return new(SHA256.HashData(PublicKeyInfo(full.RawData)),SyncText.Clean(full.GetNameInfo(X509NameType.SimpleName,false),64)??"Unknown",new DateTimeOffset(full.NotAfter));
    }

    // The SubjectPublicKeyInfo exactly as the certificate has it: the seventh part of tbsCertificate, counting the optional version.
    internal static byte[] PublicKeyInfo(byte[] der)
    {
        var body=new System.Formats.Asn1.AsnReader(der,System.Formats.Asn1.AsnEncodingRules.DER).ReadSequence().ReadSequence();
        if(body.PeekTag().TagClass==System.Formats.Asn1.TagClass.ContextSpecific)body.ReadEncodedValue();
        for(int i=0;i<5;i++)body.ReadEncodedValue();
        return body.ReadEncodedValue().ToArray();
    }
}

// Where the server is, and the pin when the user confirmed a certificate Windows doesn't trust.
internal sealed record SyncServerAddress(Uri Url,string? Pin=null)
{
    internal enum Check {Use,Ask,Refuse}

    // An https:// address with a host, and nothing after the path. Plain http is refused.
    internal static Uri Parse(string text)
    {
        text=text.Trim();if(!text.Contains("://"))text="https://"+text;
        if(text.Length>2048||!Uri.TryCreate(text,UriKind.Absolute,out var uri))throw new SyncException(SyncError.InvalidAddress);
        if(uri.Scheme!="https")throw new SyncException(SyncError.InsecureAddress);
        if(uri.Host==""||uri.UserInfo!=""||text.Contains('@')||uri.Query!=""||uri.Fragment!=""||text.Contains('?')||text.Contains('#'))throw new SyncException(SyncError.InvalidAddress);
        _=SyncCrypto.ProofHost(uri);
        string host=uri.IdnHost.ToLowerInvariant();if(uri.HostNameType==UriHostNameType.IPv6)host="["+host.Trim('[',']')+"]";
        return new Uri("https://"+host+(uri.IsDefaultPort?"":":"+uri.Port.ToString(CultureInfo.InvariantCulture))+uri.AbsolutePath.TrimEnd('/')+"/");
    }

    // The pin from an invite link (sha256/<hex>) or typed hex, with or without colons.
    internal static string? ParsePin(string text)
    {
        string hex=text.Trim().ToLowerInvariant();if(hex.StartsWith("sha256/",StringComparison.Ordinal))hex=hex[7..];
        hex=hex.Replace(":","",StringComparison.Ordinal).Replace(" ","",StringComparison.Ordinal);
        return hex.Length==64&&hex.All(char.IsAsciiHexDigit)?hex:null;
    }

    // What to do with the certificate a server presented when its address was checked. An invite's pin counts only for the server the
    // invite is for, and there it must match, whether or not Windows trusts the certificate.
    internal static (Check Result,SyncServerAddress Address) Decide(Uri url,SyncCertificate certificate,bool trusted,SyncInvite? invite)
    {
        if(invite?.Pin is {} pin&&invite.Server==url)return certificate.Pin==pin?(Check.Use,new(url,pin)):(Check.Refuse,new(url));
        return (trusted?Check.Use:Check.Ask,new(url));
    }
}

// saker-sync://join?server=<address>&invite=<code>[&pin=sha256/<hex>]
internal sealed record SyncInvite(Uri Server,string Code,string? Pin)
{
    internal static SyncInvite? Parse(string text)
    {
        if(text.Length>4096||!Uri.TryCreate(text.Trim(),UriKind.Absolute,out var uri)||uri.Scheme!="saker-sync"||uri.Host!="join")return null;
        var fields=new Dictionary<string,string>(StringComparer.Ordinal);
        foreach(string part in uri.Query.TrimStart('?').Split('&')){int eq=part.IndexOf('=');if(eq>0)fields.TryAdd(part[..eq],Uri.UnescapeDataString(part[(eq+1)..]));}
        if(!fields.TryGetValue("server",out var server)||!fields.TryGetValue("invite",out var code)||code.Length is 0 or >64)return null;
        string? pin=null;
        if(fields.TryGetValue("pin",out var given)&&(pin=SyncServerAddress.ParsePin(given))==null)return null;
        try{return new(SyncServerAddress.Parse(server),code,pin);}catch(SyncException){return null;}
    }
}
